using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>One message of an instance's context; <see cref="Seq"/> is its session store sequence, 0 when unpersisted.</summary>
internal readonly record struct AgentMessage(ChatMessage Message, long Seq, string? ModelKey = null);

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
    private List<string>? followUpSegments;
    private bool runRequestSpoke;
    private readonly Lock interjectionGate = new();
    private List<Interjection>? interjections;
    private int pendingInterjections;
    private int pendingInputInterrupts;
    private TaskCompletionSource inputSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HashSet<string>? answeredSessions;
    private string lastText = string.Empty;
    private int running;
    private readonly Lock idleGate = new();
    private TaskCompletionSource? idle;
    private DateTimeOffset? lastRequestAt;
    private string? cacheTtlInUse;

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
    /// True for the one turn a receipt opened. A receipt is a task like any other, but the session that answers it must not
    /// deliver again: A delivers, B answers, A's receipt turn delivers, and nobody is watching the loop. The tool stays part of
    /// this turn's surface (dropping it would rewrite the cached tools block) and refuses the call instead. Turn-scoped: the
    /// loop clears it when the turn ends.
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
        promptPrefix = prompt.StablePrefix;
        this.prompt = prompt;
    }

    private readonly string promptPrefix;
    private ComposedPrompt prompt;
    private string? stableSuffix;

    public string Id { get; }

    public AgentDefinition Definition { get; private set; }

    /// <summary>
    /// Swaps this instance's model for <paramref name="model"/> (the loop's one model fallback when the configured model turns
    /// out unavailable, forge-core-loop「轮内模型回退」). Only the model changes: the kind, its prompt and its tools stay.
    /// </summary>
    internal void SwitchModel(ModelSettings model) => Definition = Definition with { Model = model };

    public string SessionId { get; }

    /// <summary>
    /// The session whose tab owns this instance and everything it spawns: the root session for the root and the agents it
    /// derived, a user-driven session's own id for that session and the agents it derived. Reuse, continuation by id and the
    /// model's steer/follow-up/stop never cross it - one host holds both trees, but they are two conversations.
    /// </summary>
    public string OwningSession { get; init; } = string.Empty;

    /// <summary>
    /// The scheduler's all-tree wake epoch when this instance's last run started. A whole-tree stop bumping that epoch
    /// makes a later automatic synthetic wake queue its notice in history instead of driving another round.
    /// </summary>
    internal long BackgroundGeneration { get; set; }

    /// <summary>
    /// The direct parent session's wake epoch when this instance's last run started. A stop scoped to that parent
    /// session suppresses later automatic synthetic wakes for its children without silencing every other session's children.
    /// </summary>
    internal long BackgroundSessionGeneration { get; set; }

    public string WorkingDirectory { get; }

    public int Depth { get; }

    /// <summary>The composed prompt prefix currently in force; published volatile so background compaction reads one whole value.</summary>
    public ComposedPrompt Prompt
    {
        get => Volatile.Read(ref prompt);
        private set => Volatile.Write(ref prompt, value);
    }

    /// <summary>
    /// Replaces the changing stable-prefix suffix (see <see cref="AgentHostOptions.StableContext"/>) without rebuilding
    /// the base prompt; the composed prefix is replaced only when the text actually changes, so the cached bytes stay
    /// identical across an ordinary tool loop.
    /// </summary>
    internal void SetStableSuffix(string? suffix)
    {
        if (ReferenceEquals(stableSuffix, suffix) || string.Equals(stableSuffix, suffix, StringComparison.Ordinal))
        {
            return;
        }

        stableSuffix = suffix;
        Prompt = new ComposedPrompt(
            suffix is { Length: > 0 } ? promptPrefix + "\n\n" + suffix : promptPrefix);
    }

    public TokenUsage Usage
    {
        get => counters.Usage;
        internal set
        {
            while (true)
            {
                var read = counters;
                if (ReferenceEquals(Interlocked.CompareExchange(ref counters, new Counters(value, read.Stream), read), read))
                {
                    return;
                }
            }
        }
    }

    /// <summary>Adds usage from the run thread or a background compaction task without losing a concurrent update.</summary>
    internal void AddUsage(TokenUsage delta)
    {
        if (delta == TokenUsage.Empty)
        {
            return;
        }

        while (true)
        {
            var read = counters;
            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref counters, new Counters(read.Usage + delta, read.Stream), read),
                    read))
            {
                return;
            }
        }
    }

    /// <summary>Adds streaming time from the run thread or a background compaction task without losing a concurrent update.</summary>
    internal void AddStream(TimeSpan delta)
    {
        if (delta <= TimeSpan.Zero)
        {
            return;
        }

        while (true)
        {
            var read = counters;
            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref counters, new Counters(read.Usage, read.Stream + delta), read),
                    read))
            {
                return;
            }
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
            while (true)
            {
                var read = counters;
                if (ReferenceEquals(Interlocked.CompareExchange(ref counters, new Counters(read.Usage, value), read), read))
                {
                    return;
                }
            }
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

    /// <summary>Control state of the run driving this instance right now; null for a root agent or a finished sub-agent.</summary>
    internal SubAgentRun? Control { get; set; }

    /// <summary>
    /// A run is driving this instance right now. Roots have no <see cref="Control"/> and a finished sub-agent has none either,
    /// so this answers for the instances that carry a run. It is attached a moment after the run takes the instance, so a caller
    /// that has to wait for a run uses the gate itself (<see cref="IsAcquired"/>) - <see cref="SessionMessenger"/> does.
    /// </summary>
    internal bool IsRunning => Control is not null;

    /// <summary>Text produced by this instance so far: the turn in progress when it is streaming, else the last finished turn.</summary>
    internal string PartialText => CombineWithFollowUp(streaming.Length > 0 ? streaming.ToString() : lastText);

    /// <summary>
    /// What the run last said: the text of the newest model request of this run that produced any, so a request that only
    /// called tools leaves the one before it standing. The display buffers are cleared between requests
    /// (<see cref="BeginText"/>) and fall back to the previous turn's reply, so this is the only copy that is this run's own.
    /// A settle of a turn the harness ended answers it, and a normal end never does - the reply the run ended on is its answer.
    /// </summary>
    internal string RunText => CombineWithFollowUp(runText.ToString());

    /// <summary>Snapshot of the persisted context, for diagnostics and retrieval.</summary>
    public IReadOnlyList<ChatMessage> History
    {
        get
        {
            lock (historyGate)
            {
                return [.. history.Select(static entry => entry.Message)];
            }
        }
    }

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
    /// Queues a typed message (a background receipt or sub-agent report as well as user text) for the run driving this
    /// instance. Its kind, source and label survive the boundary into history and compaction.
    /// </summary>
    public Interjection Interject(ChatMessage message, string? fromSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        return Enqueue(Interjection.Create(message.Content, fromSessionId, message.Kind, message.Source, message.Description));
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

    /// <summary>The typed-message form of <see cref="InterjectReply(string, string)"/>.</summary>
    public Interjection InterjectReply(ChatMessage message, string fromSessionId)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromSessionId);
        return Interject(message, fromSessionId);
    }

    /// <summary>
    /// Queues a user message with attachments and mentions: typed text as <see cref="TextBlock"/>s, attachments as
    /// <see cref="ImageBlock"/>, <see cref="FileBlock"/> or an inlined text file (<see cref="Storage.TextAttachment"/>), and
    /// the structured mention blocks, in the order they should reach the model. It must carry typed text, an attachment or
    /// a content-bearing mention; other block kinds are refused. Delivered like <see cref="Interject(string)"/>.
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
            if (InterruptsWait(interjection) && pendingInputInterrupts > 0)
            {
                pendingInputInterrupts--;
            }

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
            if (taken is not null)
            {
                foreach (var interjection in taken)
                {
                    if (InterruptsWait(interjection) && pendingInputInterrupts > 0)
                    {
                        pendingInputInterrupts--;
                    }
                }

                if (pendingInputInterrupts == 0)
                {
                    inputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            return taken is null ? [] : taken;
        }
    }

    /// <summary>
    /// Puts interjections this instance had already handed over back at the front of its inbox: the caller took them and
    /// could not persist them, so they wait for the next tool-batch boundary instead of being lost, in front of anything
    /// that arrived meanwhile. Thread-safe.
    /// </summary>
    internal void ReturnInterjections(IReadOnlyList<Interjection> items, int start)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (start >= items.Count)
        {
            return;
        }

        lock (interjectionGate)
        {
            var returned = new Interjection[items.Count - start];
            for (var index = 0; index < returned.Length; index++)
            {
                returned[index] = items[start + index];
            }

            if (interjections is null)
            {
                interjections = [.. returned];
            }
            else
            {
                interjections.InsertRange(0, returned);
            }

            Volatile.Write(ref pendingInterjections, interjections.Count);
            foreach (var interjection in returned)
            {
                if (!InterruptsWait(interjection))
                {
                    continue;
                }

                pendingInputInterrupts++;
                var previous = inputSignal;
                inputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                previous.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Completes when a person's message (or an automation prompt) has been queued for this instance; a synthetic background
    /// receipt does not count. A waiting tool returns early on it so the message can be delivered at the next boundary.
    /// </summary>
    public Task WaitForInputAsync(CancellationToken ct)
    {
        Task signal;
        lock (interjectionGate)
        {
            signal = pendingInputInterrupts > 0 ? Task.CompletedTask : inputSignal.Task;
        }

        return signal.WaitAsync(ct);
    }

    private Interjection Enqueue(Interjection interjection)
    {
        lock (interjectionGate)
        {
            (interjections ??= []).Add(interjection);
            Volatile.Write(ref pendingInterjections, interjections.Count);
            if (InterruptsWait(interjection))
            {
                pendingInputInterrupts++;
                var previous = inputSignal;
                inputSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                previous.TrySetResult();
            }

            return interjection;
        }
    }

    private static bool InterruptsWait(Interjection interjection) =>
        interjection.Kind == MessageKind.Standard
        || (interjection.Kind == MessageKind.Synthetic
            && string.Equals(interjection.Source, SyntheticSources.Automation, StringComparison.Ordinal));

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

    internal void Add(
        ChatMessage message,
        long seq,
        TokenUsage? usage = null,
        string? modelKey = null,
        int? prefixTokens = null)
    {
        // Guarded: a delivery can append to an idle instance while a spawn reads its history to judge reuse, and the two
        // must not see each other's half-written list.
        lock (historyGate)
        {
            history.Add(new AgentMessage(message, seq, modelKey));
            if (SystemUpdates.DynamicContextState(message) is { } state)
            {
                activeDynamicContext = state;
            }

            CompactionState?.Add(seq, message, usage, DateTimeOffset.UtcNow, modelKey, prefixTokens);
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
    public long LastPersistedSeq
    {
        get
        {
            lock (historyGate)
            {
                return history is [.., var last] && last.Seq > 0 ? last.Seq : 0;
            }
        }
    }

    /// <summary>Bumped whenever the history is replaced rather than appended to, so recorded positions stop matching.</summary>
    internal int HistoryVersion { get; private set; }

    private SessionCompactionState? compactionState;
    private int lastReportedContextTokens = -1;

    /// <summary>The loaded active transcript entries when this instance is driven by a compaction-aware loop; null until loaded.</summary>
    internal SessionCompactionState? CompactionState
    {
        get => Volatile.Read(ref compactionState);
        set => Volatile.Write(ref compactionState, value);
    }

    /// <summary>Media budgets learned from provider rejections for this session's current model routes.</summary>
    internal MediaLimits MediaLimits { get; } = new();

    /// <summary>Attaches the loaded compaction state under the history lock so an append cannot race the attach.</summary>
    internal void AttachCompactionState(SessionCompactionState state)
    {
        lock (historyGate)
        {
            CompactionState = state;
            ScanDynamicContext(state.Snapshot());
        }
    }

    /// <summary>
    /// The context size this instance last reported. A provider-native compaction has no locally measurable new size, so
    /// its report reuses this reading instead of replacing it with a prompt-only estimate.
    /// </summary>
    internal int? LastReportedContextTokens
    {
        get
        {
            var value = Volatile.Read(ref lastReportedContextTokens);
            return value < 0 ? null : value;
        }
        set => Volatile.Write(ref lastReportedContextTokens, value ?? -1);
    }

    /// <summary>Whether this instance already settled any compaction row a previous process left running.</summary>
    internal bool CompactionsSettled { get; set; }

    /// <summary>
    /// The dynamic-context state represented by the active history: the text of the newest dynamic-context system update
    /// still present after the latest compaction checkpoint, or empty when none is. Kept under the history lock with the
    /// history it describes, so the next request appends only a real change and a checkpoint that dropped the update is
    /// noticed.
    /// </summary>
    internal string ActiveDynamicContext
    {
        get
        {
            lock (historyGate)
            {
                return activeDynamicContext;
            }
        }
    }

    private string activeDynamicContext = string.Empty;

    /// <summary>Recomputes <see cref="activeDynamicContext"/> from <paramref name="messages"/>, called under the history lock.</summary>
    private void ScanDynamicContext(IReadOnlyList<AgentMessage> messages)
    {
        activeDynamicContext = string.Empty;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (SystemUpdates.DynamicContextState(messages[index].Message) is { } state)
            {
                activeDynamicContext = state;
                return;
            }
        }
    }

    /// <summary>Recomputes <see cref="activeDynamicContext"/> from the active compaction entries, called under the history lock.</summary>
    private void ScanDynamicContext(IReadOnlyList<CompactionEntry> entries)
    {
        activeDynamicContext = string.Empty;
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            if (entries[index].Message is { } message && SystemUpdates.DynamicContextState(message) is { } state)
            {
                activeDynamicContext = state;
                return;
            }
        }
    }

    private const int TrimBufferThreshold = 16 * 1024;

    internal void BeginText() => ClearAndTrim(streaming);

    /// <summary>Empties <see cref="RunText"/>: a run starts with no text of its own, never the previous run's.</summary>
    internal void BeginRunText()
    {
        ClearAndTrim(runText);
        followUpSegments?.Clear();
        runRequestSpoke = false;
    }

    internal void RecordFollowUpSegment(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            (followUpSegments ??= []).Add(text.Trim());
            ClearAndTrim(runText);
            runRequestSpoke = false;
        }
    }

    internal string CombineWithFollowUp(string current)
    {
        if (followUpSegments is not { Count: > 0 })
        {
            return current;
        }

        return string.IsNullOrWhiteSpace(current)
            ? string.Join("\n\n", followUpSegments)
            : string.Join("\n\n", [.. followUpSegments, current.Trim()]);
    }

    internal string FinalizeFollowUpText(string finalSegment)
    {
        var combined = CombineWithFollowUp(finalSegment);
        if (followUpSegments is { Count: > 0 })
        {
            followUpSegments.Clear();
            CommitText(combined);
        }

        return combined;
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
        if (text.Length > 0)
        {
            ClearAndTrim(runText);
            runText.Append(text);
            runRequestSpoke = true;
        }
    }

    internal void ResetText()
    {
        lastText = string.Empty;
        ClearAndTrim(streaming);
        BeginRunText();
    }

    private static void ClearAndTrim(StringBuilder buffer)
    {
        buffer.Clear();
        if (buffer.Capacity > TrimBufferThreshold)
        {
            buffer.Capacity = 0;
        }
    }

    internal void ReplaceHistory(IEnumerable<AgentMessage> messages, SessionCompactionState? compaction = null)
    {
        lock (historyGate)
        {
            history.Clear();
            history.AddRange(messages);
            ScanDynamicContext(history);
            CompactionState = compaction;
            HistoryVersion++;
        }
    }

    /// <summary>
    /// Applies a completed compaction checkpoint atomically: the live state keeps every entry persisted after the
    /// checkpoint sequence (messages appended while the summary was generated), and history is rebuilt from that same set
    /// under the history lock so an append can neither be dropped nor leave state and history disagreeing.
    /// </summary>
    internal CompactionEntry[] CommitCompaction(CompactionEntry checkpoint, ModelSettings model, string? credentialId)
    {
        lock (historyGate)
        {
            var state = CompactionState ?? new SessionCompactionState([]);
            var current = state.Snapshot();
            var next = new List<CompactionEntry>(current.Length + 1) { checkpoint };
            foreach (var entry in current)
            {
                if (entry.Seq > checkpoint.Seq)
                {
                    next.Add(entry);
                }
            }

            state.Replace(next);
            CompactionState = state;
            history.Clear();
            history.AddRange(SessionProjection.ToHistory(next, model, credentialId));
            ScanDynamicContext(history);
            HistoryVersion++;
            return [.. next];
        }
    }

    /// <summary>One instance's cumulative counters, replaced as a whole: an instance's usage and streaming time never mix two requests.</summary>
    private sealed record Counters(TokenUsage Usage, TimeSpan Stream);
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

    /// <summary>Composed prompt instance the fingerprint was last computed for; a stable-context change replaces it.</summary>
    public object? FingerprintPrompt { get; set; }

    public string? Fingerprint { get; set; }

    public bool FirstRequestReported { get; set; }
}
