using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>One message of an instance's context; <see cref="Seq"/> is its session store sequence, 0 when unpersisted.</summary>
internal readonly record struct AgentMessage(ChatMessage Message, long Seq);

/// <summary>
/// A live agent: a definition (shared, immutable) plus the context of this instance (history, usage)
/// and the exclusive-run gate that stops two spawns from driving it at once.
/// </summary>
public sealed class AgentInstance
{
    private readonly List<AgentMessage> history = [];
    private readonly Lock historyGate = new();
    private readonly StringBuilder streaming = new();
    private readonly StringBuilder runText = new();
    private bool runRequestSpoke;
    private readonly Lock interjectionGate = new();
    private List<Interjection>? interjections;
    private int pendingInterjections;
    private HashSet<string>? answeredSessions;
    private string lastText = string.Empty;
    private int running;
    private readonly Lock idleGate = new();
    private TaskCompletionSource? idle;
    private DateTimeOffset? lastRequestAt;
    private string? cacheTtlInUse;
    private TurnPins? turnPins;
    private int lastReplyChars;
    private bool lastTurnHasFolded;
    private int lastTurnElidedCount;

    /// <summary>
    /// The two cumulative counters as one immutable value: the run driving this instance moves them on its own thread while
    /// the shell reads them for the usage bar, so they are published and read as a whole (see <see cref="ReadCounters"/>).
    /// </summary>
    private volatile Counters counters = new(TokenUsage.Empty, TimeSpan.Zero);

    /// <summary>
    /// The gap since this instance's previous model request, then records this one. The cache-lifetime policy reads the gap; the
    /// state belongs to the instance because what it measures is the pause between two turns of one agent, not of one request.
    /// </summary>
    internal TimeSpan? TakeRequestGap(DateTimeOffset now)
    {
        var previous = lastRequestAt;
        lastRequestAt = now;
        return previous is { } at ? now - at : null;
    }

    /// <summary>Moves this instance to the hour-long cache for good; never reversed, since reversing it would force a write.</summary>
    internal void PromoteCacheTtl() => cacheTtlInUse = "1h";

    /// <summary>The lifetime the last request asked for, reported to the shell so the strip can show which one is in force.</summary>
    internal string? CacheTtlInUse => cacheTtlInUse;

    /// <summary>
    /// One instruction for the turn about to run - the app's mention directive, say, naming the session the user pointed at.
    /// It rides every request of that turn as the last message (a user message, so it stays out of the provider's cached
    /// system prefix) and is never persisted: the stored conversation, the transcript and a replay know nothing of it. The loop
    /// clears it when the turn ends, so an instance reused by the next turn (and one whose turn was cancelled) cannot inherit it.
    /// </summary>
    public string? TurnNote { get; set; }

    /// <summary>
    /// True for the one turn a receipt opened. A receipt is a task like any other, but the session that answers it must not
    /// deliver again: A delivers, B answers, A's receipt turn delivers, and nobody is watching the loop. The tool stays part of
    /// this turn's surface (dropping it would rewrite the cached tools block) and refuses the call instead. Turn-scoped like
    /// <see cref="TurnNote"/>; the loop clears it when the turn ends.
    /// </summary>
    public bool ReceiptTurn { get; set; }

    /// <summary>
    /// The sessions whose receipts this turn has taken off its inbox, or null when it took none. A receipt folded into a
    /// running turn is answered by that turn, so delivering straight back to the same session would let two sessions
    /// ping-pong with nobody reading in between: the delivery tool refuses that one target and leaves every other session
    /// deliverable (the fan-out case). Turn-scoped like <see cref="ReceiptTurn"/>; the loop clears it when the turn ends.
    /// </summary>
    internal IReadOnlySet<string>? AnsweredSessionIds
    {
        get
        {
            lock (interjectionGate)
            {
                return answeredSessions is { Count: > 0 } answered ? new HashSet<string>(answered, StringComparer.Ordinal) : null;
            }
        }
    }

    /// <summary>Records that this turn took a receipt from <paramref name="sessionId"/>; thread-safe (any tool thread may answer).</summary>
    internal void NoteAnsweredSession(string sessionId)
    {
        lock (interjectionGate)
        {
            (answeredSessions ??= new(StringComparer.Ordinal)).Add(sessionId);
        }
    }

    internal void ClearAnsweredSessions()
    {
        lock (interjectionGate)
        {
            answeredSessions = null;
        }
    }

    internal void NoteCacheTtl(string ttl) => cacheTtlInUse = ttl;

    internal AgentInstance(
        string id,
        AgentDefinition definition,
        string sessionId,
        string workingDirectory,
        int depth,
        ComposedPrompt prompt)
    {
        Id = id;
        Definition = definition;
        SessionId = sessionId;
        WorkingDirectory = workingDirectory;
        Depth = depth;
        Prompt = prompt;
    }

    public string Id { get; }

    public AgentDefinition Definition { get; }

    public string SessionId { get; }

    /// <summary>
    /// The session whose tab owns this instance and everything it spawns: the root session for the root and the agents it
    /// derived, a user-driven session's own id for that session and the agents it derived. Reuse, continuation by id and the
    /// model's steer/follow-up/stop never cross it - one host holds both trees, but they are two conversations.
    /// </summary>
    public string OwningSession { get; init; } = string.Empty;

    public string WorkingDirectory { get; }

    public int Depth { get; }

    public ComposedPrompt Prompt { get; }

    public TokenUsage Usage
    {
        get => counters.Usage;
        internal set
        {
            // One read of the pair, republished with the new half: a run moves these on its own thread, so a setter never reads
            // the pair twice and never loses what the other half says.
            var read = counters;
            counters = new Counters(value, read.Stream);
        }
    }

    /// <summary>
    /// The files this instance has read, which <c>write</c> consults before it replaces an existing file (see
    /// <see cref="IFileVersionLedger"/>): in memory, cleared when the instance goes away, and one table per instance
    /// rather than per session id - a rebuilt agent has not seen what its predecessor read.
    /// </summary>
    public IFileVersionLedger FileVersions { get; } = new FileVersionLedger();

    /// <summary>
    /// How long the model spent streaming this instance's answers so far: the sum of every completed call's
    /// first-output-increment-to-stream-end measurement (<see cref="MessageCompleted.StreamElapsed"/>), an
    /// instance-cumulative counter exactly like <see cref="Usage"/> - a turn's own share is the difference against
    /// its start snapshot. An attempt that failed or was cancelled before its completion carries no measurement and
    /// adds nothing, which is why this never needs an "unknown" fallback.
    /// </summary>
    public TimeSpan StreamElapsed
    {
        get => counters.Stream;
        internal set
        {
            var read = counters;
            counters = new Counters(read.Usage, value);
        }
    }

    /// <summary>
    /// Both cumulative counters as one reading. The run moves them on its own thread, so a reader elsewhere must not see a
    /// token count of one request beside the streaming time of another, nor a half-written <see cref="TimeSpan"/>: the pair
    /// travels as one reference, and one read of it is a point in time this instance really had.
    /// </summary>
    public (TokenUsage Usage, TimeSpan StreamElapsed) ReadCounters()
    {
        var read = counters;
        return (read.Usage, read.Stream);
    }

    /// <summary>Prompt-cache bookkeeping of this instance (routing key, last fingerprint, first-request report); loop-owned.</summary>
    internal PromptCacheState CacheState { get; } = new();

    /// <summary>Usage and hysteresis bookkeeping for automatic compaction; loop-owned.</summary>
    internal CompactionState Compaction { get; } = new();

    /// <summary>Control state of the run driving this instance right now; null for a root agent or a finished sub-agent.</summary>
    internal SubAgentRun? Control { get; set; }

    /// <summary>
    /// This turn's number in the session's turn ledger, set by the caller that allocated it (the App's root turn, a
    /// delivered user-session turn) before the run starts; null when the caller has no number of its own, and the loop
    /// then takes the store's own next one. The ledger's <c>(session_id, turn_sequence)</c> is the one row one turn
    /// guarantee, so two turns of one session must never share a number - whoever provides it owns its correctness.
    /// </summary>
    public long? TurnSequence { get; set; }

    /// <summary>
    /// A run is driving this instance right now. Roots have no <see cref="Control"/> and a finished sub-agent has none either,
    /// so this answers for the instances that carry a run. It is attached a moment after the run takes the instance, so a caller
    /// that has to wait for a run uses the gate itself (<see cref="IsAcquired"/>) - <see cref="SessionMessenger"/> does.
    /// </summary>
    internal bool IsRunning => Control is not null;

    /// <summary>
    /// True for a session the user opened under a root (forge-core "Agent 会话"): such a session gets the session-messaging
    /// tool, while a child the model spawned with <c>spawn_agent</c> does not (depth 2 inherits no authorization either).
    /// </summary>
    internal bool IsUserSession { get; init; }

    /// <summary>Text produced by this instance so far: the turn in progress when it is streaming, else the last finished turn.</summary>
    internal string PartialText => streaming.Length > 0 ? streaming.ToString() : lastText;

    /// <summary>
    /// What the run last said: the text of the newest model request of this run that produced any, so a request that only
    /// called tools leaves the one before it standing. The display buffers are cleared between requests
    /// (<see cref="BeginText"/>) and fall back to the previous turn's reply, so this is the only copy that is this run's own.
    /// A settle of a turn the harness ended answers it, and a normal end never does - the reply the run ended on is its answer.
    /// </summary>
    internal string RunText => runText.ToString();

    /// <summary>
    /// How many leading messages of <see cref="Messages"/> are the managed history - the fold block and the finished turns'
    /// entries - rebuilt from the ledger. Everything after them is the turn in flight. The request puts a cache breakpoint on
    /// this boundary, so the part that never changes is the part that is always re-read.
    /// </summary>
    internal int ManagedCount { get; set; }

    /// <summary>The last seq the managed history covers (the newest settled turn's end), 0 before any turn settled: the next
    /// turn's range starts right after it, so what was delivered in between belongs to that turn.</summary>
    internal long SettledSeq { get; set; }

    /// <summary>What the in-turn collapse moved out of the open tail so far (see <see cref="TurnResultElision.Collapse"/>), so a reload
    /// moves it out again under the same note instead of carrying it back; null once the tail it belonged to has closed.</summary>
    internal CollapsedRange? Collapsed { get; set; }

    /// <summary>True when the managed view currently carries a <c>compacted</c> folded block.</summary>
    internal bool HasFoldedBlock { get; set; }

    /// <summary>Character length of this instance's latest settled reply (<c>conclusion_text</c>).</summary>
    public int LastReplyChars
    {
        get => Volatile.Read(ref lastReplyChars);
        internal set => Volatile.Write(ref lastReplyChars, value);
    }

    /// <summary>True when the first request of this instance's latest turn carried a <c>compacted</c> folded block.</summary>
    public bool LastTurnHasFolded
    {
        get => Volatile.Read(ref lastTurnHasFolded);
        internal set => Volatile.Write(ref lastTurnHasFolded, value);
    }

    /// <summary>Number of in-turn elision/collapse items moved out during this instance's latest turn.</summary>
    public int LastTurnElidedCount
    {
        get => Volatile.Read(ref lastTurnElidedCount);
        internal set => Volatile.Write(ref lastTurnElidedCount, value);
    }

    /// <summary>Turn-scoped pinned context (lazy: null until <see cref="PinContextTool"/> is actually used in a turn).</summary>
    internal TurnPins? TryTurnPins => Volatile.Read(ref turnPins);

    internal TurnPins GetOrCreateTurnPins()
    {
        if (Volatile.Read(ref turnPins) is { } existing)
        {
            return existing;
        }

        var created = new TurnPins();
        return Interlocked.CompareExchange(ref turnPins, created, null) ?? created;
    }

    internal void ClearTurnPins() => Volatile.Read(ref turnPins)?.Clear();

    /// <summary>
    /// Finds the stored sequence number of the in-flight tool message carrying <paramref name="callId"/>; returns null when
    /// no tool result with that id exists in this turn, or 0 when the message was never persisted.
    /// </summary>
    internal long? FindToolResultSeq(string callId)
    {
        lock (historyGate)
        {
            var start = Math.Clamp(ManagedCount, 0, history.Count);
            for (var index = history.Count - 1; index >= start; index--)
            {
                var entry = history[index];
                if (entry.Message.Role != MessageRole.Tool)
                {
                    continue;
                }

                foreach (var block in entry.Message.Content)
                {
                    if (block is ToolResultBlock result && string.Equals(result.CallId, callId, StringComparison.Ordinal))
                    {
                        return entry.Seq;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>True when <paramref name="seq"/> names an in-flight non-user message of the current turn.</summary>
    internal bool ContainsInFlightSeq(long seq)
    {
        if (seq <= 0)
        {
            return false;
        }

        lock (historyGate)
        {
            var start = Math.Clamp(ManagedCount, 0, history.Count);
            for (var index = history.Count - 1; index >= start; index--)
            {
                var entry = history[index];
                if (entry.Seq == seq && entry.Message.Role != MessageRole.User)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Snapshot of the persisted context, for diagnostics and retrieval; the loop reads <see cref="Messages"/>.</summary>
    public IReadOnlyList<ChatMessage> History => [.. history.Select(static entry => entry.Message)];

    internal List<AgentMessage> Messages => history;

    /// <summary>True while at least one interjection waits for the next tool-batch boundary.</summary>
    public bool HasInterjections => Volatile.Read(ref pendingInterjections) > 0;

    /// <summary>
    /// Queues a user message for the run driving this instance. The loop delivers it at the next tool-batch boundary, after
    /// the batch's results, without dropping any call; a run that ends without another batch leaves it pending, and the
    /// host takes it back with <see cref="TakeInterjections"/> (typically to send it as the next turn). Thread-safe.
    /// </summary>
    /// <returns>
    /// The queued message, so the caller can take it back with <see cref="Withdraw"/> while it is still waiting (the user
    /// withdraws an interjection to edit it).
    /// </returns>
    public Interjection Interject(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Enqueue(new Interjection([new TextBlock(text)], null));
    }

    /// <summary>
    /// Queues one session's receipt for the run driving this instance: delivered exactly like <see cref="Interject(string)"/>
    /// (the next tool-batch boundary), but once it reaches the model the turn records the session it answered and refuses to
    /// deliver straight back to it (see <see cref="AnsweredSessionIds"/>).
    /// </summary>
    public Interjection InterjectReply(string text, string fromSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromSessionId);
        return Enqueue(new Interjection([new TextBlock(text)], fromSessionId));
    }

    /// <summary>
    /// Queues a user message with attachments: typed text as <see cref="TextBlock"/>s, attachments as
    /// <see cref="ImageBlock"/>, <see cref="FileBlock"/> or an inlined text file (<see cref="Storage.TextAttachment"/>), in
    /// the order they should reach the model. It must carry typed text or at least one attachment; other block kinds are
    /// refused. Delivered like <see cref="Interject(string)"/>.
    /// </summary>
    public Interjection Interject(IReadOnlyList<ContentBlock> content) => Enqueue(Interjection.Create(content));

    /// <summary>
    /// Takes back one interjection that has not reached the model yet, so the user can edit what they sent while the turn
    /// runs on. False once the loop has taken them (all pending ones leave together at a tool-batch boundary): the message is
    /// part of the history then and cannot be undone. Thread-safe.
    /// </summary>
    public bool Withdraw(Interjection interjection)
    {
        ArgumentNullException.ThrowIfNull(interjection);
        lock (interjectionGate)
        {
            if (interjections is not { } pending)
            {
                return false;
            }

            var index = pending.IndexOf(interjection);
            if (index < 0)
            {
                return false;
            }

            pending.RemoveAt(index);
            Volatile.Write(ref pendingInterjections, pending.Count);
            return true;
        }
    }

    /// <summary>Removes and returns the interjections not delivered yet, oldest first, with their blocks; empty when none.</summary>
    public IReadOnlyList<Interjection> TakeInterjections()
    {
        if (Volatile.Read(ref pendingInterjections) == 0)
        {
            return [];
        }

        lock (interjectionGate)
        {
            var taken = interjections;
            interjections = null;
            Volatile.Write(ref pendingInterjections, 0);
            return taken is null ? [] : taken;
        }
    }

    /// <summary>
    /// Puts an interjection this instance had already handed over back into its inbox: the caller took it and could not keep it
    /// (a store write failed), so it waits for the next tool-batch boundary instead of being lost. Thread-safe.
    /// </summary>
    internal void Requeue(Interjection interjection) => Enqueue(interjection);

    private Interjection Enqueue(Interjection interjection)
    {
        lock (interjectionGate)
        {
            (interjections ??= []).Add(interjection);
            Volatile.Write(ref pendingInterjections, interjections.Count);
            return interjection;
        }
    }

    internal bool TryAcquire()
    {
        lock (idleGate)
        {
            if (running != 0)
            {
                return false;
            }

            // A fresh source per run, taken with the gate itself and never reused: the source this run ends on belongs to it
            // alone, so a waiter can never be handed one that a release is about to complete (which would spin on a completed
            // task) or a stale one it never hears from again.
            idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref running, 1);
            return true;
        }
    }

    internal void Release()
    {
        lock (idleGate)
        {
            // Released and signalled as one step: a waiter that wakes re-reads <see cref="IsAcquired"/> and must see the run
            // gone, and a run taking the instance right now must not end on this release's source. The continuations run on the
            // pool (RunContinuationsAsynchronously), so completing under the lock runs no user code here.
            Volatile.Write(ref running, 0);
            idle?.TrySetResult();
            idle = null;
        }
    }

    /// <summary>
    /// Completes when the run holding this instance ends, so a caller that has to wait for the user's own turn - a mailbox
    /// delivery (see <see cref="SessionMessenger"/>) - is woken by the end of that turn instead of polling for it. Read it and
    /// then check <see cref="IsAcquired"/> again: a source that was already completed only means "look again", which is what
    /// keeps a wake-up raised between the check and the read from being lost.
    /// </summary>
    internal Task Idle
    {
        get
        {
            lock (idleGate)
            {
                return idle?.Task ?? Task.CompletedTask;
            }
        }
    }

    /// <summary>
    /// A run holds this instance right now, read from the gate itself rather than from <see cref="Control"/>: the control
    /// object is attached a moment later (after the run is created and the text reset), so a scheduler picking a reuse
    /// candidate from the control would briefly see an instance that is already running as idle - and scan its history
    /// while the new run appends to it.
    /// </summary>
    internal bool IsAcquired => Volatile.Read(ref running) != 0;

    internal void Add(ChatMessage message, long seq)
    {
        // Guarded: a delivery can append to an idle instance while a spawn reads its history to judge reuse, and the two
        // must not see each other's half-written list.
        lock (historyGate)
        {
            history.Add(new AgentMessage(message, seq));
        }
    }

    /// <summary>
    /// A point-in-time copy of the context, for a reader outside the run that owns the instance (the reuse scan): it walks a
    /// snapshot instead of the live list, so a delivery appending meanwhile cannot make the walk throw.
    /// </summary>
    internal AgentMessage[] SnapshotHistory()
    {
        lock (historyGate)
        {
            return [.. history];
        }
    }

    /// <summary>
    /// The seq of the last message this instance persisted in its own session, 0 when nothing did. The run-end event and
    /// the shell's counters read this: it is the turn's exact stream position, the one key a replay pairs the turn's
    /// metrics row by.
    /// </summary>
    public long LastPersistedSeq => history is [.., var last] && last.Seq > 0 ? last.Seq : 0;

    /// <summary>Bumped whenever the history is replaced rather than appended to, so recorded positions stop matching.</summary>
    internal int HistoryVersion { get; private set; }

    private const int TrimBufferThreshold = 16 * 1024;

    internal void BeginText() => ClearAndTrim(streaming);

    /// <summary>Empties <see cref="RunText"/>: a run starts with no text of its own, never the previous run's.</summary>
    internal void BeginRunText()
    {
        ClearAndTrim(runText);
        runRequestSpoke = false;
    }

    /// <summary>A model request starts: its first delta replaces <see cref="RunText"/>, a request without text leaves it be.</summary>
    internal void BeginRunRequest() => runRequestSpoke = false;

    internal void AppendRunText(string text)
    {
        if (!runRequestSpoke)
        {
            ClearAndTrim(runText);
            runRequestSpoke = true;
        }

        runText.Append(text);
    }

    internal void AppendText(string text) => streaming.Append(text);

    internal void CommitText(string text)
    {
        lastText = text;
        ClearAndTrim(streaming);
    }

    internal void ResetText()
    {
        lastText = string.Empty;
        ClearAndTrim(streaming);
    }

    private static void ClearAndTrim(StringBuilder buffer)
    {
        buffer.Clear();
        if (buffer.Capacity > TrimBufferThreshold)
        {
            buffer.Capacity = 0;
        }
    }

    internal void ReplaceHistory(IEnumerable<AgentMessage> messages)
    {
        lock (historyGate)
        {
            history.Clear();
            history.AddRange(messages);
            HistoryVersion++;
        }
    }

    /// <summary>One instance's cumulative counters, replaced as a whole: an instance's usage and streaming time never mix two requests.</summary>
    private sealed record Counters(TokenUsage Usage, TimeSpan Stream);
}

/// <summary>
/// Per-instance compaction bookkeeping, touched only by the run that holds the instance (or a manual compaction, which
/// the host runs only while no turn does).
/// </summary>
internal sealed class CompactionState
{
    /// <summary>Model the recorded usage belongs to (provider and model id); null when nothing was recorded.</summary>
    public string? ModelKey { get; set; }

    /// <summary>Real prompt size of the last request (input tokens, which include cached ones), 0 when unknown.</summary>
    public int LastPromptTokens { get; set; }

    /// <summary>How many messages the history held when that request was built.</summary>
    public int MessagesAtRequest { get; set; }

    /// <summary><see cref="AgentInstance.HistoryVersion"/> at that request.</summary>
    public int HistoryVersionAtRequest { get; set; }

    /// <summary>Published tool-set version <see cref="ToolTokens"/> was counted for; -1 before the first count.</summary>
    public int ToolTokensVersion { get; set; } = -1;

    /// <summary>Estimated tokens of the tool definitions this instance is offered at <see cref="ToolTokensVersion"/>.</summary>
    public int ToolTokens { get; set; }

    /// <summary>
    /// The window a provider's refusal stated for one model (provider and model id), in the units this instance measures its
    /// context in; null until a refusal says. It only ever narrows the catalog's window, never widens it.
    /// </summary>
    public (string Model, int Tokens)? RefusedWindow { get; set; }

    public void ForgetUsage()
    {
        LastPromptTokens = 0;
        MessagesAtRequest = 0;
    }
}

/// <summary>Per-instance prompt-cache state, touched only by the run that holds the instance.</summary>
internal sealed class PromptCacheState
{
    /// <summary>True once the session row was read (successfully or not); the values below come from it.</summary>
    public bool Resolved { get; set; }

    /// <summary><see cref="ChatRequest.CacheRoutingKey"/>: the session's lineage root, else its own id.</summary>
    public string? RoutingKey { get; set; }

    public SessionOrigin? Origin { get; set; }

    /// <summary>Tool registry the fingerprint was last computed for; the same reference means the same definitions.</summary>
    public object? FingerprintTools { get; set; }

    public string? Fingerprint { get; set; }

    public bool FirstRequestReported { get; set; }
}
