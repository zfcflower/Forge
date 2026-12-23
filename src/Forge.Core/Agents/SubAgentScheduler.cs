using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;

using Forge.Logging;

namespace Forge.Core.Agents;

/// <summary>Result of one spawn: the child's final text, or the reason it could not run.</summary>
public sealed record SubAgentOutcome(string AgentId, string Text, bool IsError)
{
    /// <summary>
    /// The child was stopped (stop tool or the UI) before it finished: <see cref="Text"/> is the stop notice plus whatever
    /// it had written so far, not a finished answer. A caller that reads a contract out of the text (a review's verdict
    /// line) must not trust it.
    /// </summary>
    public bool Stopped { get; init; }

    /// <summary>
    /// The scheduler picked an idle same-kind child instead of starting a new one, so this spawn continues that child's
    /// conversation (and its prompt cache). The tool reports it to the model: the answer's id is not a fresh agent.
    /// </summary>
    public bool Resumed { get; init; }

    /// <summary>
    /// Why a stopped or failed run ended, in the run's own words (the stop note or the exception). Null for a run that finished;
    /// the receipt's status line has to name it rather than say the reason is unknown.
    /// </summary>
    public string? Reason { get; init; }

}

/// <summary>
/// How one background child ended (<see cref="SubAgentScheduler.StartBackgroundAsync"/>): the parent session it was spawned
/// from, which child finished, and the report its blocking counterpart would have returned as the tool's result. It is what
/// the parent reads when the child ends, as a reply message - never as a turn of its own.
/// </summary>
public sealed record BackgroundChildReport(
    string ParentSessionId,
    string ParentAgentId,
    string AgentId,
    string ChildSessionId,
    string Kind,
    SessionReplyStatus Status,
    string? Reason,
    string Report)
{
    /// <summary>
    /// The child went idle with background work of its own still running: the report's state says <c>running</c> and its body
    /// lists what is left, and a later report follows once that work finishes.
    /// </summary>
    public bool Running { get; init; }
}

/// <summary>
/// Owns sub-agent instances: id allocation, the run gate per instance, the depth limit and the control surface
/// (<see cref="ISubAgentControl"/>) the parent tools and the UI stop button share. Each spawn is one run with
/// its own cancellation source, so stopping a child never reaches the caller or its siblings.
/// </summary>
public sealed class SubAgentScheduler : ISubAgentControl
{
    private const int TitleLimit = 80;
    private const string ParentCancelled = "parent cancelled";
    private const string StoppedBeforeStart = "stopped before it started";

    private AgentCatalog catalog;
    private readonly PromptLayers layers;
    private readonly IPromptComposer composer;
    private readonly ISessionStore? store;
    private readonly ISessionCatalog? sessions;
    private readonly AgentOptions options;
    private readonly Dictionary<string, AgentInstance> instances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SubAgentRun> runs = new(StringComparer.Ordinal);
    /// <summary>
    /// Ended child ids (the agent id and the child session id) and the owning session whose tree may hear "already finished":
    /// the id of a child whose idle instance was dropped still answers <see cref="SubAgentControlResult.AlreadyFinished"/> to
    /// its own tree, and keeps answering <see cref="SubAgentControlResult.NotFound"/> to everyone else.
    /// </summary>
    private readonly Dictionary<string, string> finished = new(StringComparer.Ordinal);

    /// <summary>
    /// The background runs (<see cref="StartBackgroundAsync"/>) still in flight, by agent id, with the parent session each was
    /// spawned from. A background child is not linked to the turn it was spawned from, so this map - not a caller's token - is
    /// what a stop and a host shutdown walk; the session is what makes a stop scoped (one agent session's tab stops its own
    /// children, a root's tab stops the whole tree). The sequence keeps two runs of one child apart: a child is reusable the
    /// moment its run ends, so the second run's registration may already be here when the first one cleans up, and the first one
    /// must not delete it. Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly Dictionary<string, BackgroundRun> backgroundRuns = new(StringComparer.Ordinal);

    /// <summary>One run's registration in <see cref="backgroundRuns"/>: whose stop reaches it, and which run it is.</summary>
    private readonly record struct BackgroundRun(string SessionId, long Sequence);

    /// <summary>Hands every background run its own number; only touched under <see cref="gate"/>.</summary>
    private long backgroundRunSequence;

    /// <summary>
    /// Spawn calls still waiting for a run slot or preparing their instance (<see cref="SpawnAsync"/> and
    /// <see cref="StartBackgroundAsync"/>): the run is not registered yet, but the work is already the session's. Bumped
    /// and dropped on any thread; <see cref="HasLiveRuns"/> reads it.
    /// </summary>
    private int liveSpawns;

    /// <summary>
    /// Raised (on any thread) whenever <see cref="HasLiveRuns"/> may have changed: a spawn call starts or ends, or a run is
    /// attached, detached, or has its background report handed over.
    /// </summary>
    public event Action? LiveRunsChanged;

    /// <summary>
    /// Every background run whose report has not been handed over yet, keyed by its own run number rather than by the agent's id:
    /// a child becomes reusable the moment its run ends, so a second run of the same child can finish and be forgotten while the
    /// first one's report is still being shaped. Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly HashSet<long> liveBackgroundRuns = [];

    /// <summary>
    /// Child instances whose run ended and whose report is being shaped and delivered right now, by agent id. A synthetic
    /// notice arriving in that window queues in <see cref="pendingDuringReport"/> instead of driving a second round ahead of
    /// the report that round is still owed. Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly HashSet<string> reporting = new(StringComparer.Ordinal);

    /// <summary>Notices that arrived while the child's report was being delivered, in arrival order. Guarded by <see cref="gate"/>.</summary>
    private readonly Dictionary<string, List<ChatMessage>> pendingDuringReport = new(StringComparer.Ordinal);

    /// <summary>
    /// The report shaper a background spawn handed in (the Reviewer's verdict parser), kept until the child has no
    /// outstanding background work of its own so an interim still-running report does not record a verdict early.
    /// Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly Dictionary<string, Func<SubAgentOutcome, ValueTask<string?>>> deferredShapeReports = new(StringComparer.Ordinal);

    /// <summary>
    /// Bumped by every stop: one number for all sessions (teardown, a root's whole-tree stop) and one per parent session (an agent
    /// session's own stop). A spawn that read them before its (awaited) preparation can tell afterwards that a stop covering it ran
    /// meanwhile, and ends itself instead of starting a run the stop never saw.
    /// </summary>
    private long backgroundEpochAll;

    /// <summary>
    /// Bumped by a whole-tree stop: a synthetic notice arriving after its child's last run started under an older epoch
    /// is stored in that child's history instead of automatically waking it for another round.
    /// </summary>
    private long wakeEpochAll;

    /// <summary>
    /// Bumped by a stop scoped to one parent session, so only that session's children suppress their later automatic
    /// synthetic wakes; guarded by <see cref="gate"/>.
    /// </summary>
    private readonly Dictionary<string, long> wakeEpochs = new(StringComparer.Ordinal);

    private readonly Dictionary<string, long> backgroundEpochs = new(StringComparer.Ordinal);

    /// <summary>
    /// Runs a stop named before their <see cref="SubAgentRun"/> existed, so they are stopped the moment they attach one. Guarded by
    /// <see cref="gate"/>.
    /// </summary>
    private readonly HashSet<string> backgroundStopPending = new(StringComparer.Ordinal);


    /// <summary>
    /// Set by <see cref="CloseBackgroundRuns"/> only (the runtime is being torn down): this host then takes no new background
    /// child at all. An ordinary stop does not set it - the session keeps working, and its next turn may spawn again.
    /// </summary>
    private bool backgroundClosed;

    /// <summary>
    /// When each child's last run ended, for the reuse window only: a child is a candidate while its last run ended less
    /// than <see cref="AgentOptions.SubAgentReuseWindow"/> ago. Kept beside <see cref="finished"/> rather than on the
    /// instance because it is scheduling state - the instance itself does not care when it last ran.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> lastFinishedAt = new(StringComparer.Ordinal);

    /// <summary>
    /// The task each in-memory child last ran, for the list a parent asks for before spawning. Scheduling state like
    /// <see cref="lastFinishedAt"/>; an evicted child's task comes back with its stored state row. Guarded by <see cref="gate"/>.
    /// </summary>
    private readonly Dictionary<string, string> lastTask = new(StringComparer.Ordinal);

    /// <summary>
    /// Children a <c>reuse: false</c> spawn created - an automation's child. Its run is not the parent conversation's work,
    /// so the scheduler never hands it a later <c>spawn_agent</c> task on its own; an explicit <c>resumeId</c> still can.
    /// </summary>
    private readonly HashSet<string> notReusable = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> counters = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    /// <summary>
    /// The session this host's root runs as, which is the owning session of everything the root derived. Set when the host
    /// creates its root; empty only for a scheduler driven without one.
    /// </summary>
    internal string RootSessionId { get; set; } = string.Empty;

    /// <summary>
    /// The agent id this host's root answers to (<see cref="AgentHost.CreateRoot"/> may name it something other than
    /// <c>root</c>). The root is not in <see cref="instances"/>, so this is what tells a calling root apart from a child whose
    /// start this scheduler never saw.
    /// </summary>
    internal string RootAgentId { get; set; } = "root";

    /// <summary>Where a child's id, kind, model and run end outlive the process; null when the store has no such table.</summary>
    private readonly ISubAgentStateStore? stateStore;

    public SubAgentScheduler(
        AgentCatalog catalog,
        PromptLayers layers,
        IPromptComposer composer,
        ISessionStore? store,
        AgentOptions options)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(composer);
        ArgumentNullException.ThrowIfNull(options);
        this.catalog = catalog;
        this.layers = layers;
        this.composer = composer;
        this.store = store;
        stateStore = store as ISubAgentStateStore;
        sessions = SessionCatalogs.From(store);
        this.options = options;
        ModelControl = new OwnerScopedControl(this);
    }

    /// <summary>
    /// The control surface the model's tools get: an instance the user owns does not exist for it (<c>NotFound</c>, the same
    /// answer an unknown id gets), while <see cref="ISubAgentControl"/> on the host stays the full surface the UI stop button
    /// uses for both owners.
    /// </summary>
    public ISubAgentControl ModelControl { get; }

    internal Func<AgentInstance, ChatMessage, IAgentEventSink, CancellationToken, Task<AgentRunResult>> Runner { get; set; } =
        static (_, _, _, _) => Task.FromException<AgentRunResult>(new InvalidOperationException("No sub-agent runner is configured."));

    /// <summary>
    /// Runs one round whose input was already appended to the session store: the app's loop adds it to history without
    /// storing it a second time. Null for a scheduler without the app loop (tests, benches), which uses <see cref="Runner"/>.
    /// </summary>
    internal Func<AgentInstance, ChatMessage, long, IAgentEventSink, CancellationToken, Task<AgentRunResult>>? PersistedRunner { get; set; }

    /// <summary>
    /// The session whose tree <paramref name="callerAgentId"/> spawns into: the root session, a user-driven session's own id
    /// when the caller is one, and otherwise what the caller itself belongs to. <paramref name="callerSessionId"/> is the
    /// caller's own session - the root's answer when <see cref="RootSessionId"/> was never set (a scheduler without a host).
    /// </summary>
    private string OwningSessionOf(string callerAgentId, string callerSessionId) =>
        OwningSessionOrNull(callerAgentId, callerSessionId) ?? callerSessionId;

    /// <summary>
    /// The same answer for a caller whose own session id is unknown (the model's control tools see only its agent id): null
    /// when nothing resolves it, which is what makes an unknown caller reach nothing rather than everything.
    /// </summary>
    private string? OwningSessionOrNull(string callerAgentId, string? callerSessionId)
    {
        if (string.Equals(callerAgentId, RootAgentId, StringComparison.Ordinal))
        {
            return RootSessionId.Length > 0 ? RootSessionId : callerSessionId;
        }

        lock (gate)
        {
            if (instances.TryGetValue(callerAgentId, out var caller))
            {
                return caller.OwningSession;
            }
        }

        return callerSessionId;
    }

    public IReadOnlyList<AgentDefinition> Kinds => Catalog.All;

    /// <summary>
    /// The kind definitions future spawns and resumes resolve. A host replaces it when a configured agent default changes, so
    /// the next spawn reads the new model without a host rebuild; instances already running keep the definition they started
    /// with. The reference swap is atomic, so a spawn reads one whole catalog - never a half-applied set.
    /// </summary>
    internal AgentCatalog Catalog => Volatile.Read(ref catalog);

    /// <summary>Swaps the definitions future spawns resolve; running instances are untouched (see <see cref="Catalog"/>).</summary>
    internal void SetCatalog(AgentCatalog replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        Volatile.Write(ref catalog, replacement);
    }

    public IReadOnlyList<AgentInstance> Instances
    {
        get
        {
            lock (gate)
            {
                return [.. instances.Values.OrderBy(static instance => instance.Id, StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>
    /// Whether a run of this tree is executing, waiting for a run slot, or has not handed its report over yet. A run stays
    /// counted until its report has been shaped and delivered, so the moment between "the child ended" and "its report landed"
    /// is covered too - by its own run number, so a second run of the same child cannot end its predecessor's count early. What a
    /// caller that must not pull the host out from under a child asks (<see cref="AgentHost.HasLiveSubAgents"/>: a prompt hot
    /// reload refuses while this is true) instead of looking at the instance roster - an idle child kept for reuse is not a run,
    /// and a child whose run ended a moment ago still is.
    /// </summary>
    public bool HasLiveRuns
    {
        get
        {
            if (Volatile.Read(ref liveSpawns) > 0)
            {
                return true;
            }

            lock (gate)
            {
                return runs.Count > 0 || liveBackgroundRuns.Count > 0;
            }
        }
    }

    /// <summary>Announces that <see cref="HasLiveRuns"/> may have changed; called after the state change, outside the lock.</summary>
    private void NotifyLiveRunsChanged() => LiveRunsChanged?.Invoke();

    /// <summary>Whether a background run of <paramref name="sessionId"/> or of a descendant it owns has not finished and reported yet.</summary>
    internal bool HasOutstandingBackground(string sessionId)
    {
        lock (gate)
        {
            // The root owns every tree under it, including background work spawned from its user-driven agent sessions.
            if (RootSessionId.Length > 0
                && string.Equals(sessionId, RootSessionId, StringComparison.Ordinal)
                && (backgroundRuns.Count > 0 || liveBackgroundRuns.Count > 0))
            {
                return true;
            }

            foreach (var (agentId, run) in backgroundRuns)
            {
                if (string.Equals(run.SessionId, sessionId, StringComparison.Ordinal))
                {
                    return true;
                }

                if (instances.TryGetValue(agentId, out var instance)
                    && string.Equals(instance.OwningSession, sessionId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// The OpenCode <c>compaction_jobs</c> metadata for a checkpoint: this session's direct active child sessions, with
    /// running children listed first, freshly cleaned titles cut to 120 characters, and idle children limited to the 10 most
    /// recently active within 20 entries overall. Automation sessions are left out unless they are currently delegated as a
    /// background subagent; the host merges the running shell/Code Mode job list beside this block.
    /// </summary>
    /// <summary>Whether a background tool job is running for a session (or its owning main session); blocks a subagent from reading as idle.</summary>
    internal Func<string, bool>? HasOutstandingBackgroundWork { get; set; }

    internal async Task<string> CompactionMetadataAsync(string sessionId, CancellationToken ct)
    {
        if (sessions is null || store is not { } sessionStore)
        {
            return string.Empty;
        }

        var activeSessions = new HashSet<string>(StringComparer.Ordinal);
        var delegated = new HashSet<string>(StringComparer.Ordinal);
        lock (gate)
        {
            foreach (var (id, instance) in instances)
            {
                if (runs.ContainsKey(id) || instance.IsRunning || instance.IsAcquired || backgroundRuns.ContainsKey(id))
                {
                    activeSessions.Add(instance.SessionId);
                }
            }

            foreach (var (agentId, run) in backgroundRuns)
            {
                activeSessions.Add(run.SessionId);
                if (!instances.TryGetValue(agentId, out var instance))
                {
                    continue;
                }

                activeSessions.Add(instance.SessionId);
                if (string.Equals(run.SessionId, sessionId, StringComparison.Ordinal))
                {
                    delegated.Add(instance.SessionId);
                }
            }
        }

        var children = await sessions
            .QueryAsync(new SessionQuery { ParentSessionId = sessionId, Status = SessionStatus.Active }, ct)
            .ConfigureAwait(false);
        if (children.Count == 0)
        {
            return string.Empty;
        }

        var directChildren = children.Select(static child => child.Id).ToHashSet(StringComparer.Ordinal);
        var working = new HashSet<string>(StringComparer.Ordinal);
        if (activeSessions.Count > 0)
        {
            var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var source in activeSessions)
            {
                if (await DirectChildAsync(source, sessionId, directChildren, sessionStore, parents, ct).ConfigureAwait(false) is { } direct)
                {
                    working.Add(direct);
                }
            }
        }

        var running = new List<Entry>();
        var idle = new List<Entry>();
        foreach (var child in children)
        {
            var isDelegated = delegated.Contains(child.Id);
            if ((!string.IsNullOrEmpty(child.AutomationId) || !string.IsNullOrEmpty(child.AutomationRunId)) && !isDelegated)
            {
                continue;
            }

            var isRunning = working.Contains(child.Id)
                            || HasOutstandingBackgroundWork?.Invoke(child.Id) == true;
            var entry = new Entry(
                child.Id,
                child.AgentKind,
                TruncateTitle(CleanTitle(child.Title), JobTitleChars),
                isRunning ? RunningStatus : IdleStatus);
            if (isRunning)
            {
                running.Add(entry);
            }
            else if (idle.Count < JobMaxIdle)
            {
                idle.Add(entry);
            }
        }

        var listed = running.Concat(idle).Take(JobMax).ToList();
        if (listed.Count == 0)
        {
            return string.Empty;
        }

        using var buffer = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("subagents");
            foreach (var entry in listed)
            {
                writer.WriteStartObject();
                writer.WriteString("id", entry.Id);
                if (!string.IsNullOrEmpty(entry.Agent))
                {
                    writer.WriteString("agent", entry.Agent);
                }

                if (entry.Title.Length > 0)
                {
                    writer.WriteString("title", entry.Title);
                }

                writer.WriteString("status", entry.Status);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>One line per background child sub-agent still running for <paramref name="sessionId"/>, for a parent report's
    /// still-running list.</summary>
    internal IReadOnlyList<string> RunningBackgroundLines(string sessionId)
    {
        List<string>? lines = null;
        lock (gate)
        {
            foreach (var (agentId, run) in backgroundRuns)
            {
                if (!string.Equals(run.SessionId, sessionId, StringComparison.Ordinal)
                    || !instances.TryGetValue(agentId, out var instance)
                    || (!instance.IsAcquired && instance.Control is null))
                {
                    continue;
                }

                (lines ??= []).Add(string.Concat("- subagent (", instance.Definition.Name, ", sessionID: ", instance.SessionId, ")"));
            }
        }

        return lines is null ? [] : lines;
    }

    /// <summary>The direct child of <paramref name="root"/> that <paramref name="from"/> is or descends from; null for the root itself or outside its tree.</summary>
    private static async Task<string?> DirectChildAsync(
        string from,
        string root,
        HashSet<string> directChildren,
        ISessionStore store,
        Dictionary<string, string?> parents,
        CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = from;
        while (!string.Equals(current, root, StringComparison.Ordinal) && seen.Add(current))
        {
            if (directChildren.Contains(current))
            {
                return current;
            }

            if (!parents.TryGetValue(current, out var parent))
            {
                parent = (await store.GetSessionAsync(current, ct).ConfigureAwait(false))?.ParentSessionId;
                parents[current] = parent;
            }

            if (string.Equals(parent, root, StringComparison.Ordinal))
            {
                return current;
            }

            if (parent is null)
            {
                return null;
            }

            current = parent;
        }

        return null;
    }
    private const int JobMaxIdle = 10;
    private const int JobMax = 20;
    private const int JobTitleChars = 120;
    private const string RunningStatus = "running";
    private const string IdleStatus = "idle";

    private sealed record Entry(string Id, string? Agent, string Title, string Status);

    private static string CleanTitle(string? title) =>
        string.Join(' ', (title ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string TruncateTitle(string title, int maxChars)
    {
        if (title.Length == 0)
        {
            return string.Empty;
        }

        var count = 0;
        foreach (var _ in title.EnumerateRunes())
        {
            count++;
        }

        if (count <= maxChars)
        {
            return title;
        }

        var builder = new StringBuilder((maxChars * 2) + 1);
        var index = 0;
        var kept = 0;
        foreach (var rune in title.EnumerateRunes())
        {
            if (kept >= maxChars - 1)
            {
                break;
            }

            builder.Append(title.AsSpan(index, rune.Utf16SequenceLength));
            index += rune.Utf16SequenceLength;
            kept++;
        }

        return builder.Append('…').ToString();
    }
    public bool TryGetInstance(string id, out AgentInstance instance)
    {
        lock (gate)
        {
            return TryResolveInstanceLocked(id, out instance);
        }
    }

    /// <summary>Resolves a child by its agentId or by its child sessionID (the id a background-result report names).</summary>
    private bool TryResolveInstanceLocked(string id, out AgentInstance instance)
    {
        if (instances.TryGetValue(id, out instance!))
        {
            return true;
        }

        foreach (var candidate in instances.Values)
        {
            if (string.Equals(candidate.SessionId, id, StringComparison.Ordinal))
            {
                instance = candidate;
                return true;
            }
        }

        instance = null!;
        return false;
    }

    /// <summary>
    /// Resolves the child a <c>resumeId</c> names, and only that path: the exact agentId, then the exact child sessionID,
    /// then either id written with other case - a model types the id, and kinds already compare case-insensitively. The
    /// control surface keeps the exact resolution: an id it half-matched would disagree with the run and finished tables
    /// it looks up next.
    /// </summary>
    private bool TryResolveResumeInstanceLocked(string id, out AgentInstance instance)
    {
        if (TryResolveInstanceLocked(id, out instance))
        {
            return true;
        }

        foreach (var candidate in instances.Values)
        {
            if (string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.SessionId, id, StringComparison.OrdinalIgnoreCase))
            {
                instance = candidate;
                return true;
            }
        }

        instance = null!;
        return false;
    }

    /// <summary>
    /// Takes over the living children of a scheduler whose host was replaced for the same session: a prompt reload builds a
    /// new <see cref="AgentHost"/>, and its scheduler would otherwise start from an empty roster and hand out fresh children
    /// of kinds that are still sitting idle. The instances, their finish times and not-reusable marks move here,
    /// and the id counters move with them so a new child cannot take an id a living one still holds.
    /// <para>A child still running stays behind: its run ends, and reports, in the scheduler that started it (a reload refuses
    /// to rebuild while any child runs, so this is the defensive half of the same rule).</para>
    /// </summary>
    public void TakeOverFrom(SubAgentScheduler previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (ReferenceEquals(previous, this))
        {
            return;
        }

        lock (previous.gate)
        {
            lock (gate)
            {
                var now = options.SubAgentReuseClock.GetUtcNow();
                var taken = new List<string>(previous.instances.Count);
                foreach (var (id, instance) in previous.instances)
                {
                    if (instance.IsAcquired)
                    {
                        continue;
                    }

                    taken.Add(id);
                    // Drop idle reusable model children whose reuse window already elapsed instead of carrying stale
                    // histories forward across prompt reloads (mirrors RestoreAsync's window). Their ids move into the
                    // finished table with the owning session, so control calls keep answering AlreadyFinished - an
                    // instance restored from the store and never run again never wrote that entry before.
                    if (!previous.notReusable.Contains(id)
                        && previous.lastFinishedAt.TryGetValue(id, out var expiredAt)
                        && now - expiredAt > options.SubAgentReuseWindow)
                    {
                        finished[id] = instance.OwningSession;
                        finished[instance.SessionId] = instance.OwningSession;
                        continue;
                    }

                    instances[id] = instance;
                    if (previous.finished.TryGetValue(id, out var owner))
                    {
                        finished[id] = owner;
                        finished[instance.SessionId] = owner;
                    }

                    if (previous.lastFinishedAt.TryGetValue(id, out var finishedAt))
                    {
                        lastFinishedAt[id] = finishedAt;
                    }

                    if (previous.lastTask.TryGetValue(id, out var task))
                    {
                        lastTask[id] = task;
                    }

                    if (previous.notReusable.Contains(id))
                    {
                        notReusable.Add(id);
                    }
                }

                foreach (var (prefix, current) in previous.counters)
                {
                    counters[prefix] = Math.Max(current, counters.GetValueOrDefault(prefix));
                }

                // Taken instances carry generation numbers from the previous scheduler's coordinate system: adopt its
                // wake epochs so a stop before the handover keeps suppressing and a stop that preceded a run does not
                // silence that child forever under a fresh zero epoch.
                wakeEpochAll = Math.Max(wakeEpochAll, previous.wakeEpochAll);
                foreach (var (session, epoch) in previous.wakeEpochs)
                {
                    wakeEpochs[session] = Math.Max(wakeEpochs.GetValueOrDefault(session), epoch);
                }

                // Carry compact finished markers for ids already pruned earlier in the replaced scheduler.
                foreach (var (id, owner) in previous.finished)
                {
                    if (!previous.instances.ContainsKey(id))
                    {
                        finished[id] = owner;
                    }
                }

                // The replaced host is going away, so it must not answer for an id this scheduler now drives.
                foreach (var id in taken)
                {
                    previous.instances.Remove(id);
                    previous.finished.Remove(id);
                    previous.lastFinishedAt.Remove(id);
                    previous.lastTask.Remove(id);
                    previous.notReusable.Remove(id);
                }
            }
        }
    }

    public SubAgentControlResult Steer(string agentId, string instruction)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        return TryGetRun(agentId, out var run) ? run.Steer(instruction) : Missing(agentId);
    }

    public SubAgentControlResult FollowUp(string agentId, string instruction)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        return TryGetRun(agentId, out var run) ? run.FollowUp(instruction) : Missing(agentId);
    }

    public SubAgentControlResult Stop(string agentId, string? reason) =>
        TryGetRun(agentId, out var run) ? run.Stop(reason) : Missing(agentId);

    private SubAgentControlResult Missing(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return SubAgentControlResult.NotFound;
        }

        lock (gate)
        {
            return finished.ContainsKey(agentId) ? SubAgentControlResult.AlreadyFinished : SubAgentControlResult.NotFound;
        }
    }

    /// <summary>
    /// Runs a sub-agent and waits for it. This is the path for work that runs outside a model turn and needs the child's answer
    /// before it can go on - an automation's child (<see cref="AgentHost.SpawnChildAsync"/>), a nested spawn inside another child.
    /// No tool of the model's uses it: a spawn from a model turn is always asynchronous (see <see cref="StartBackgroundAsync"/>),
    /// so a parent's turn is never parked on a child and the user can always hand it something else.
    /// </summary>
    public async Task<SubAgentOutcome> SpawnAsync(
        string kind,
        string task,
        string? resumeId,
        ToolContext context,
        IAgentEventSink sink,
        string parentId,
        CancellationToken ct,
        ModelSettings? model = null,
        bool reuse = true)
    {
        // The whole call counts as live work, from the slot wait in preparation until the child has ended and reported: the
        // run counters only start once the instance is attached, and a blocking spawn has no background report to cover its
        // tail, so without this a waiting child would read as no work at all.
        Interlocked.Increment(ref liveSpawns);
        NotifyLiveRunsChanged();
        try
        {
            return await SpawnCoreAsync(kind, task, resumeId, context, sink, parentId, ct, model, reuse).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref liveSpawns);
            NotifyLiveRunsChanged();
        }
    }

    private async Task<SubAgentOutcome> SpawnCoreAsync(
        string kind,
        string task,
        string? resumeId,
        ToolContext context,
        IAgentEventSink sink,
        string parentId,
        CancellationToken ct,
        ModelSettings? model = null,
        bool reuse = true)
    {
        var prepared = await PrepareAsync(kind, task, resumeId, context, sink, parentId, model, reuse, allowAutoReuse: true, ct).ConfigureAwait(false);
        if (prepared.Refusal is { } refusal)
        {
            return refusal;
        }

        var instance = prepared.Instance!;
        var (outcome, continuation) = await DriveToEndAsync(instance, task, sink, parentId, context.SessionId, prepared.Watch, prepared.Reused, reports: false, ct)
            .ConfigureAwait(false);
        if (continuation is not null)
        {
            await ScheduleContinuation(instance, continuation, context.SessionId).ConfigureAwait(false);
        }

        return outcome;
    }

    /// <summary>
    /// Starts a spawn that does <b>not</b> wait for the child: the parent's tool call returns at once and goes on working, and the
    /// child's finish is reported to <see cref="BackgroundReports"/> instead of coming back as the tool's result. The run is not
    /// linked to the caller's token - that token dies with the turn the spawn came from, which is exactly what must not happen
    /// to a child that is meant to outlive it - so it ends by itself, or through <see cref="Stop"/>. Everything a blocking spawn
    /// does (depth limit, catalog, tool list, model override, reuse, slot pool, session row, start/finish events) happens here
    /// first and unchanged; only the waiting moves out.
    /// <para>The child's events go through <see cref="SessionEvents"/> when the host has a session seam, so its tab shows it after
    /// the starting turn's own channel is gone; the sink is only the fallback.</para>
    /// </summary>
    /// <param name="shapeReport">
    /// Read when the child ends, before the report is delivered: the tool that started it says what the parent is handed - the
    /// text the receipt carries, which is where a tool puts its own contract lines and where it records what the report has to be
    /// read against. Returning null suppresses the background report entirely (the shaper already delivered its own message);
    /// null delegate delivers the child's own text.
    /// </param>
    public async Task<BackgroundSpawn> StartBackgroundAsync(
        string kind,
        string task,
        string? resumeId,
        ToolContext context,
        IAgentEventSink sink,
        string parentId,
        ModelSettings? model = null,
        bool reuse = true,
        Func<SubAgentOutcome, ValueTask<string?>>? shapeReport = null,
        Action? onCompleted = null,
        bool allowAutoReuse = true,
        CancellationToken ct = default)
    {
        // Live from the preparation wait on (the slot may be held by another child) until this call has registered the
        // background run that then keeps <see cref="HasLiveRuns"/> true through its report.
        Interlocked.Increment(ref liveSpawns);
        NotifyLiveRunsChanged();
        try
        {
            return await StartBackgroundCoreAsync(
                    kind,
                    task,
                    resumeId,
                    context,
                    sink,
                    parentId,
                    model,
                    reuse,
                    shapeReport,
                    onCompleted,
                    allowAutoReuse,
                    ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref liveSpawns);
            NotifyLiveRunsChanged();
        }
    }

    private async Task<BackgroundSpawn> StartBackgroundCoreAsync(
        string kind,
        string task,
        string? resumeId,
        ToolContext context,
        IAgentEventSink sink,
        string parentId,
        ModelSettings? model = null,
        bool reuse = true,
        Func<SubAgentOutcome, ValueTask<string?>>? shapeReport = null,
        Action? onCompleted = null,
        bool allowAutoReuse = true,
        CancellationToken ct = default)
    {
        // Normalized before anything here can echo it back: a stop that lands while the spawn is still being prepared answers
        // with the id this spawn was given, and that id has to read the same as the one the preparation resolves.
        resumeId = string.IsNullOrWhiteSpace(resumeId) ? null : resumeId.Trim();
        // One event, one route: a background child outlives the turn that started it, so the session that owns it - not that
        // turn's channel - is what its events are for.
        var events = SessionEvents is { } owned ? new SessionOwnedSink(sink, owned) : sink;
        // A stop of this parent session is captured as an epoch: the preparation below waits on the store, so a stop may run while
        // this spawn has no run to stop yet. The check when it registers is what refuses it then. Keyed by parent session, because a
        // stop of one session must not cancel another session's spawn; the all-sessions number is the teardown's and a root's.
        long epochAll;
        long epochSession;
        lock (gate)
        {
            if (backgroundClosed)
            {
                return new BackgroundSpawn(null, StoppedStarting(resumeId), Reused: false);
            }

            epochAll = backgroundEpochAll;
            epochSession = backgroundEpochs.GetValueOrDefault(context.SessionId);
        }

        var prepared = await PrepareAsync(kind, task, resumeId, context, events, parentId, model, reuse, allowAutoReuse, ct)
            .ConfigureAwait(false);
        if (prepared.Refusal is { } refusal)
        {
            return new BackgroundSpawn(null, refusal, Reused: false);
        }

        var instance = prepared.Instance!;
        bool stale;
        long run;
        lock (gate)
        {
            // The preparation waited on the store, so a stop - or the cancellation of the tool call that asked for this - may have
            // happened while this spawn had no run to stop. The run is in the map a stop walks from here on, and one that already
            // happened is honoured by refusing to start at all.
            stale = ct.IsCancellationRequested
                || backgroundClosed
                || epochAll != backgroundEpochAll
                || epochSession != backgroundEpochs.GetValueOrDefault(context.SessionId);
            run = ++backgroundRunSequence;
            if (!stale)
            {
                backgroundRuns[instance.Id] = new BackgroundRun(context.SessionId, run);
                liveBackgroundRuns.Add(run);
                if (shapeReport is not null)
                {
                    deferredShapeReports[instance.Id] = shapeReport;
                }
            }
        }

        NotifyLiveRunsChanged();

        if (stale)
        {
            // Nothing was run. The instance keeps its gate free and is barred from the reuse pool, so a later spawn cannot pick up a
            // child that never had a turn; its (empty) session row stays, the way any spawn that failed before its first turn leaves one.
            lock (gate)
            {
                notReusable.Add(instance.Id);
            }

            instance.Release();
            return new BackgroundSpawn(null, StoppedStarting(resumeId), Reused: false);
        }
        // No await between the registration above and this call, and CompleteInBackgroundAsync reaches DriveAsync (which attaches
        // the run the stop control needs) before its first await: a stop that saw the registration can always stop it.
        // The caller's cancellation is live only across the start itself: if it fires before this method has answered, the child is
        // stopped again (the model never learns its id, so nothing could ever steer or stop it). Once the start is reported, the
        // background run belongs to the session, not to that turn, and this lease is gone.
        using var lease = ct.Register(static state =>
        {
            var (owner, id) = ((SubAgentScheduler, string))state!;
            owner.Stop(id, "the tool call that started it was cancelled");
        }, (this, instance.Id));

        _ = CompleteInBackgroundAsync(instance, task, events, parentId, prepared.Watch, prepared.Reused, context, run, onCompleted);

        if (!ct.IsCancellationRequested)
        {
            return new BackgroundSpawn(instance, Refusal: null, prepared.Reused) { Restored = prepared.Restored };
        }

        // The cancellation landed after the run was registered but before this call answers: the model will never learn the child's
        // id, so it must not keep running. The lease may have stopped it already (the run attaches synchronously); Stop is idempotent.
        // The instance travels with the answer so the caller can tell this from a spawn that never started: the run is live, its
        // report still arrives, and nothing else may record that child's outcome.
        Stop(instance.Id, "the tool call that started it was cancelled");
        return new BackgroundSpawn(
            instance,
            new SubAgentOutcome(instance.Id, "The call was cancelled after the sub-agent was started, so it is being stopped.", IsError: true)
            {
                Stopped = true,
                Reason = "the tool call that started it was cancelled",
            },
            prepared.Reused)
        {
            Restored = prepared.Restored,
        };
    }

    /// <summary>
    /// The child of one <see cref="StartBackgroundAsync"/>: what the spawn's tool call names (its id and session) and nothing
    /// else - it is still running when the call returns. <see cref="Refusal"/> is set instead when the spawn never started;
    /// with <see cref="Instance"/> also set it did start and is being stopped (the call was cancelled after the child went live),
    /// so its report still arrives and the caller has nothing left to record.
    /// </summary>
    public sealed record BackgroundSpawn(AgentInstance? Instance, SubAgentOutcome? Refusal, bool Reused = false)
    {
        public string AgentId => Instance?.Id ?? Refusal?.AgentId ?? string.Empty;

        public string ChildSessionId => Instance?.SessionId ?? string.Empty;

        /// <summary>The reused child was rebuilt from its stored conversation because its idle instance had left memory.</summary>
        public bool Restored { get; init; }
    }

    /// <summary>
    /// Where a background child's end is reported: the parent session it belongs to, the child that finished, and the report its
    /// blocking counterpart would have returned as the tool's result. Null drops the report (a scheduler without a host), which is
    /// what a bench or a bare unit test looks like.
    /// </summary>
    public Func<BackgroundChildReport, ValueTask>? BackgroundReports { get; set; }

    /// <summary>
    /// The host's session channel for child events (<see cref="AgentHostOptions.SessionEvents"/>); null for a host with no shell,
    /// which leaves every child's events on the sink of the turn that spawned it.
    /// </summary>
    internal Action<AgentEvent>? SessionEvents { get; set; }

    /// <summary>
    /// Snapshots the worktree around a model-spawned child run that can modify files (<see cref="AgentHostOptions.SubAgentCheckpoint"/>).
    /// </summary>
    internal ISubAgentCheckpoint? SubAgentCheckpoint { get; set; }

    /// <summary>Whether a child instance holds any mutating tool beyond <c>run_code</c>; read-only children skip git snapshots.</summary>
    internal Func<AgentInstance, bool>? CanMutateWorkspace { get; set; }

    /// <summary>Classifies one kind's prompt from the host's effective tool selection at the given depth.</summary>
    internal Func<AgentDefinition, int, PromptProfile> PromptProfile { get; set; } =
        static (definition, _) => PromptProfiles.Of(definition);

    /// <summary>
    /// Stops the background children spawned from <paramref name="parentSessionId"/> - every one of them when it is null, which is
    /// what a root's stop means (the whole tree). A background run no longer dies with the turn that started it, so this registry
    /// walk is what ends it; the same control surface the model's stop tool and a sub-agent's own stop button use, so each run
    /// ends the way a stop always ends (partial text kept and reported).
    /// <para>The host keeps working afterwards: a new turn may spawn again. Only <see cref="CloseBackgroundRuns"/> refuses.</para>
    /// <para>Deliberately driven from this registry rather than from the app's sub-agent rows: a background child can be running
    /// before its start event has travelled through the frame coalescer, and a stop that trusted the rows would leave exactly
    /// that child behind.</para>
    /// </summary>
    public int StopBackgroundRuns(string? parentSessionId, string? reason = null)
    {
        string[] ids;
        lock (gate)
        {
            if (parentSessionId is null)
            {
                backgroundEpochAll++;
                wakeEpochAll++;
            }
            else
            {
                backgroundEpochs[parentSessionId] = backgroundEpochs.GetValueOrDefault(parentSessionId) + 1;
                wakeEpochs[parentSessionId] = wakeEpochs.GetValueOrDefault(parentSessionId) + 1;
            }

            ids = [.. backgroundRuns
                .Where(entry => parentSessionId is null || string.Equals(entry.Value.SessionId, parentSessionId, StringComparison.Ordinal))
                .Select(static entry => entry.Key)];
            foreach (var id in ids)
            {
                // A run whose SubAgentRun is not attached yet takes the stop when it is (see Attach).
                backgroundStopPending.Add(id);
            }
        }

        var stopped = 0;
        foreach (var id in ids)
        {
            if (Stop(id, reason) is SubAgentControlResult.Accepted or SubAgentControlResult.NotFound)
            {
                stopped++;
            }
        }

        return stopped;
    }

    /// <summary>
    /// The runtime is going away: every background child stops and this host takes no new one. Called only from the teardown of a
    /// session runtime - an ordinary stop goes through <see cref="StopBackgroundRuns"/>, which leaves the host usable.
    /// </summary>
    public int CloseBackgroundRuns(string? reason = null)
    {
        lock (gate)
        {
            backgroundClosed = true;
        }

        return StopBackgroundRuns(parentSessionId: null, reason);
    }

    private static SubAgentOutcome StoppedStarting(string? resumeId) => new(
        resumeId ?? string.Empty,
        "This session stopped while the background sub-agent was starting, so it was not run.",
        IsError: true);

    /// <summary>The receipt's reason line for a child that ended without any text of its own.</summary>
    private const string EndedWithoutTextReason = "the sub-agent ended without any text";

    /// <summary>What a run that finished with a blank answer reads as: an error the receipt names, never a completed run with an empty report.</summary>
    private static string EndedWithoutText(string id) =>
        $"Sub-agent '{id}' ended without any text: it produced nothing to report. Start it again, or give it a narrower task.";

    /// <summary>
    /// The run itself, once an instance has been acquired: drive it, hand any leftover interjections to the store, and free the
    /// instance for the next turn. Shared by the tool's spawn (which never waits) and by the caller that waits for its result - a
    /// step or change review - so both drive and clean up identically.
    /// </summary>
    private async Task<(SubAgentOutcome Outcome, ChatMessage? Continuation)> DriveToEndAsync(
        AgentInstance instance,
        string task,
        IAgentEventSink sink,
        string parentId,
        string parentSessionId,
        Stopwatch watch,
        bool reused,
        bool reports,
        CancellationToken ct) =>
        await DriveMessageToEndAsync(instance, ChatMessage.User(task), task, sink, parentId, parentSessionId, watch, reused, reports, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Drives one child run and reports whether a synthetic interjection that arrived after the run's last boundary must
    /// become the input of a continuation round. The last leftover is returned unpersisted to the caller, which stores it
    /// once before any continuation wake round starts (or appends it quietly when no round runs).
    /// </summary>
    private async Task<(SubAgentOutcome Outcome, ChatMessage? Continuation)> DriveMessageToEndAsync(
        AgentInstance instance,
        ChatMessage message,
        string task,
        IAgentEventSink sink,
        string parentId,
        string parentSessionId,
        Stopwatch watch,
        bool reused,
        bool reports,
        CancellationToken ct,
        long? persistedInputSeq = null)
    {
        SubAgentOutcome? outcome = null;
        ChatMessage? continuation = null;
        ExceptionDispatchInfo? cancelled = null;
        try
        {
            var driven = await DriveAsync(instance, message, task, sink, string.IsNullOrEmpty(parentId) ? null : parentId, parentSessionId, watch, ct, captureCheckpoint: true, persistedInputSeq: persistedInputSeq).ConfigureAwait(false);
            // A run that finished with no text of its own is a failure the receipt names: the run's own finished event already went
            // out as Completed (the drive itself was ordinary), so the error lives in the outcome the caller reads, not in a
            // re-classified event.
            if (!driven.Stopped && !driven.IsError && string.IsNullOrWhiteSpace(driven.Text))
            {
                var reason = EndedWithoutText(instance.Id);
                sink.Emit(new AgentFailed(instance.Id, EndedWithoutTextReason));
                outcome = new SubAgentOutcome(instance.Id, reason, IsError: true) { Reason = EndedWithoutTextReason };
            }
            else
            {
                outcome = reused ? driven with { Resumed = true } : driven;
            }
        }
        catch (OperationCanceledException exception)
        {
            // The caller's token was cancelled: that is not the child failing, and the caller (the tool loop) turns it into the
            // "cancelled by the user" result every other tool gets. Swallowing it here would record a review as failed when the
            // user only stopped it.
            cancelled = ExceptionDispatchInfo.Capture(exception);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            outcome = new SubAgentOutcome(instance.Id, FailedText(instance, exception), IsError: true)
            {
                Reason = exception.Message,
            };
        }
        finally
        {
            if (reports)
            {
                lock (gate)
                {
                    reporting.Add(instance.Id);
                }
            }

            // Order matters: the leftovers are taken while this run still owns the instance (a new turn cannot start under the
            // write), and the gate is released only after they are in the history. A failed leftover write must still release
            // the instance and let the run's report go out.
            try
            {
                continuation = await TakeFollowUpAsync(instance).ConfigureAwait(false);
                if (cancelled is not null && continuation is not null)
                {
                    if (!await QuietAppendAsync(instance, continuation).ConfigureAwait(false))
                    {
                        instance.Interject(continuation);
                    }

                    continuation = null;
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("sub-agent", $"leftover interjections of '{instance.Id}' could not be persisted: {exception.Message}");
                continuation = null;
            }
            finally
            {
                instance.Release();
            }
        }

        if (cancelled is not null)
        {
            cancelled.Throw();
        }

        return (outcome!, continuation);
    }

    /// <summary>One background child's run: drive it, then say how it ended.</summary>
    private async Task CompleteInBackgroundAsync(
        AgentInstance instance,
        string task,
        IAgentEventSink sink,
        string parentId,
        Stopwatch watch,
        bool reused,
        ToolContext context,
        long run,
        Action? onCompleted)
    {
        ChatMessage? continuation = null;
        try
        {
            // A background run's token is nobody's: DriveAsync converts a stop into a Stopped outcome, so the only cancellation
            // that can surface here is a run torn down under it. Every failure still owes the parent a report: log the fault and
            // synthesize a failed outcome instead of losing the receipt with a discarded task.
            SubAgentOutcome outcome;
            var reported = false;
            try
            {
                (outcome, continuation) = await DriveToEndAsync(instance, task, sink, parentId, context.SessionId, watch, reused, reports: true, CancellationToken.None)
                    .ConfigureAwait(false);
                await ReportAsync(instance, outcome, parentId, context).ConfigureAwait(false);
                reported = true;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("sub-agent", $"background sub-agent '{instance.Id}' failed while reporting: {exception.Message}");
                if (!reported)
                {
                    var failed = new SubAgentOutcome(instance.Id, FailedText(instance, exception), IsError: true)
                    {
                        Reason = exception.Message,
                    };
                    try
                    {
                        await ReportAsync(instance, failed, parentId, context).ConfigureAwait(false);
                    }
                    catch (Exception reportException) when (reportException is not OutOfMemoryException)
                    {
                        ForgeLog.Error("sub-agent", $"background sub-agent '{instance.Id}' could not report its failure", reportException);
                    }
                }
            }
        }
        finally
        {
            try
            {
                // Runs on every path, including a cancellation that never shapes a report: a caller holding a "one at a time" slot
                // must not be left waiting on a run that is already over.
                onCompleted?.Invoke();
            }
            finally
            {
                lock (gate)
                {
                    // Its own count goes whatever happened, by its own number: this run's report is over, and no other run can have
                    // taken this entry over.
                    RemoveBackgroundRunLocked(instance, run);
                }

                // The run just left the live set; announce it before the report's continuation decides whether another run
                // starts, so no quiet-append window is mistaken for the end of the work.
                NotifyLiveRunsChanged();

                // Only after this round's report: notices queued while reporting (and a leftover from this run's end) drive the
                // child's next round in arrival order instead of overtaking the report that round is still owed.
                try
                {
                    await FinishReportingAsync(instance, continuation, context.SessionId).ConfigureAwait(false);
                }
                finally
                {
                    NotifyLiveRunsChanged();
                }
            }
        }
    }

    /// <summary>Whether no stop covering <paramref name="instance"/> landed since its last run started. Caller holds <see cref="gate"/>.</summary>
    private bool IsWakeGenerationCurrentLocked(AgentInstance instance, string parentSessionId) =>
        instance.BackgroundGeneration == wakeEpochAll
        && instance.BackgroundSessionGeneration == wakeEpochs.GetValueOrDefault(parentSessionId);

    private static string WakeParentSessionId(string? parentSessionId, AgentInstance instance) =>
        string.IsNullOrEmpty(parentSessionId) ? instance.OwningSession : parentSessionId;

    private void RemoveBackgroundRunLocked(AgentInstance instance, long run)
    {
        liveBackgroundRuns.Remove(run);
        if (backgroundRuns.TryGetValue(instance.Id, out var current) && current.Sequence == run)
        {
            backgroundRuns.Remove(instance.Id);
            backgroundStopPending.Remove(instance.Id);
        }
    }

    private void StartWakeChild(AgentInstance instance, ChatMessage message, string parentSessionId, long run, long? inputSeq)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await CompleteWakeChildAsync(instance, message, parentSessionId, run, inputSeq).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Error("sub-agent", $"background wake task of '{instance.Id}' failed unexpectedly", exception);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Delivers a synthetic completion notice to the sub-agent session that produced it. A running child takes it as an
    /// interjection at its next tool-batch boundary; an idle child is woken for another round, and when that round ends its
    /// report goes back to the parent session. A child dropped from the roster is rebuilt from its stored state first; a stop
    /// that landed since its last run started makes this a quiet history append instead of a new round. False when no stored or
    /// live child owns the session, so the caller keeps its fallback.
    /// </summary>
    internal async Task<bool> TryDeliverSyntheticToChildAsync(string sessionId, ChatMessage message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(message);

        AgentInstance? target;
        lock (gate)
        {
            if (backgroundClosed)
            {
                return false;
            }

            target = FindInstanceBySessionLocked(sessionId);
            if (target is not null && reporting.Contains(target.Id))
            {
                QueuePendingLocked(target.Id, message);
                return true;
            }
        }

        target ??= await RestoreDroppedChildAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        if (target is null)
        {
            return false;
        }

        var parentSessionId = await ParentSessionOfAsync(target).ConfigureAwait(false);
        var acquired = false;
        var wake = false;
        var run = 0L;
        lock (gate)
        {
            if (backgroundClosed)
            {
                return false;
            }

            var candidate = FindInstanceBySessionLocked(sessionId);
            if (candidate is null)
            {
                return false;
            }

            target = candidate;
            if (reporting.Contains(candidate.Id))
            {
                QueuePendingLocked(candidate.Id, message);
                return true;
            }

            if (candidate.Control is null && candidate.TryAcquire())
            {
                acquired = true;
                if (IsWakeGenerationCurrentLocked(candidate, parentSessionId))
                {
                    wake = true;
                    run = ++backgroundRunSequence;
                    backgroundRuns[candidate.Id] = new BackgroundRun(parentSessionId, run);
                    liveBackgroundRuns.Add(run);
                }
            }
        }

        if (wake)
        {
            NotifyLiveRunsChanged();
        }

        if (!acquired)
        {
            target.Interject(message);
            NotifyLiveRunsChanged();
            return true;
        }

        if (!wake)
        {
            Interlocked.Increment(ref liveSpawns);
            NotifyLiveRunsChanged();
            var stored = false;
            try
            {
                stored = await QuietAppendAsync(target, message).ConfigureAwait(false);
            }
            finally
            {
                target.Release();
                Interlocked.Decrement(ref liveSpawns);
                NotifyLiveRunsChanged();
            }

            return stored;
        }

        // Store the synthetic notice before the wake task is scheduled: a crash between scheduling and the loop's own
        // persist cannot lose it, and the app loop adds this already-stored row to history instead of storing it twice.
        try
        {
            var inputSeq = await PersistWakeInputAsync(target, message).ConfigureAwait(false);
            StartWakeChild(target, message, parentSessionId, run, inputSeq);
        }
        catch
        {
            lock (gate)
            {
                RemoveBackgroundRunLocked(target, run);
            }

            NotifyLiveRunsChanged();
            target.Release();
            throw;
        }

        return true;
    }

    private async Task CompleteWakeChildAsync(AgentInstance instance, ChatMessage message, string parentSessionId, long run, long? inputSeq)
    {
        var driven = false;
        ChatMessage? continuation = null;
        try
        {
            var parentId = ResolveParentAgentId(parentSessionId);
            IAgentEventSink sink = SessionEvents is { } events ? new SessionOwnedSink(DropSink.Instance, events) : DropSink.Instance;
            var watch = Stopwatch.StartNew();
            var context = new ToolContext(parentSessionId, instance.WorkingDirectory, Math.Max(0, instance.Depth - 1));
            var task = TextOf(message);
            SubAgentOutcome outcome;
            try
            {
                driven = true;
                (outcome, continuation) = await DriveMessageToEndAsync(instance, message, task, sink, parentId, parentSessionId, watch, reused: false, reports: true, CancellationToken.None, inputSeq)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                outcome = new SubAgentOutcome(instance.Id, FailedText(instance, exception), IsError: true)
                {
                    Reason = exception.Message,
                };
            }

            await ReportAsync(instance, outcome, parentId, context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"background wake of '{instance.Id}' failed: {exception.Message}");
        }
        finally
        {
            if (!driven)
            {
                instance.Release();
            }

            lock (gate)
            {
                RemoveBackgroundRunLocked(instance, run);
            }

            NotifyLiveRunsChanged();

            try
            {
                if (driven)
                {
                    await FinishReportingAsync(instance, continuation, parentSessionId).ConfigureAwait(false);
                }
            }
            finally
            {
                NotifyLiveRunsChanged();
            }
        }
    }

    /// <summary>
    /// Clears the report-in-flight marker and drives one continuation round for the notices that arrived while the report
    /// was being delivered (plus any leftover from the run itself), keeping per-child reports in round order. Earlier notices
    /// of a batch are appended to history and the last becomes the continuation's input.
    /// </summary>
    private async Task FinishReportingAsync(AgentInstance instance, ChatMessage? continuation, string parentSessionId)
    {
        List<ChatMessage>? messages = null;
        bool acquired;
        lock (gate)
        {
            reporting.Remove(instance.Id);
            if (continuation is not null)
            {
                (messages ??= []).Add(continuation);
            }

            if (pendingDuringReport.Remove(instance.Id, out var pending))
            {
                (messages ??= []).AddRange(pending);
            }

            // Taking the gate in the same critical section that drops the reporting marker keeps a notice arriving right
            // now from starting a wake of its own ahead of the messages collected here.
            acquired = messages is not null && instance.TryAcquire();
        }

        if (messages is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(parentSessionId))
        {
            parentSessionId = instance.OwningSession;
        }

        if (!acquired)
        {
            foreach (var message in messages)
            {
                instance.Interject(message);
            }

            NotifyLiveRunsChanged();
            return;
        }

        var wake = false;
        var run = 0L;
        lock (gate)
        {
            if (!backgroundClosed && IsWakeGenerationCurrentLocked(instance, parentSessionId))
            {
                wake = true;
                run = ++backgroundRunSequence;
                backgroundRuns[instance.Id] = new BackgroundRun(parentSessionId, run);
                liveBackgroundRuns.Add(run);
            }
        }

        if (wake)
        {
            NotifyLiveRunsChanged();
        }

        if (!wake)
        {
            try
            {
                foreach (var message in messages)
                {
                    if (!await QuietAppendAsync(instance, message).ConfigureAwait(false))
                    {
                        instance.Interject(message);
                    }
                }
            }
            finally
            {
                instance.Release();
            }

            NotifyLiveRunsChanged();
            return;
        }

        try
        {
            for (var index = 0; index < messages.Count - 1; index++)
            {
                if (!await QuietAppendAsync(instance, messages[index]).ConfigureAwait(false))
                {
                    instance.Interject(messages[index]);
                }
            }

            var last = messages[^1];
            var inputSeq = await PersistWakeInputAsync(instance, last).ConfigureAwait(false);
            StartWakeChild(instance, last, parentSessionId, run, inputSeq);
        }
        catch
        {
            lock (gate)
            {
                RemoveBackgroundRunLocked(instance, run);
            }

            NotifyLiveRunsChanged();
            instance.Release();
            throw;
        }
    }

    private bool HasOutstandingChildWorkLocked(string sessionId)
    {
        foreach (var (agentId, run) in backgroundRuns)
        {
            if (string.Equals(run.SessionId, sessionId, StringComparison.Ordinal)
                && instances.TryGetValue(agentId, out var instance)
                && (instance.IsAcquired || instance.Control is not null))
            {
                return true;
            }
        }

        return false;
    }

    private void QueuePendingLocked(string instanceId, ChatMessage message)
    {
        if (pendingDuringReport.TryGetValue(instanceId, out var pending))
        {
            pending.Add(message);
        }
        else
        {
            pendingDuringReport[instanceId] = [message];
        }
    }

    /// <summary>Schedules the next automatic round for a child that just finished one and still has a synthetic input.</summary>
    private async Task ScheduleContinuation(AgentInstance instance, ChatMessage message, string parentSessionId)
    {
        if (string.IsNullOrEmpty(parentSessionId))
        {
            parentSessionId = instance.OwningSession;
        }

        if (!instance.TryAcquire())
        {
            instance.Interject(message);
            return;
        }

        var wake = false;
        var run = 0L;
        lock (gate)
        {
            if (!backgroundClosed && IsWakeGenerationCurrentLocked(instance, parentSessionId))
            {
                wake = true;
                run = ++backgroundRunSequence;
                backgroundRuns[instance.Id] = new BackgroundRun(parentSessionId, run);
                liveBackgroundRuns.Add(run);
            }
        }

        if (!wake)
        {
            _ = PersistQuietlyAndReleaseTrackedAsync(instance, message);
            return;
        }

        NotifyLiveRunsChanged();

        try
        {
            var inputSeq = await PersistWakeInputAsync(instance, message).ConfigureAwait(false);
            StartWakeChild(instance, message, parentSessionId, run, inputSeq);
        }
        catch
        {
            lock (gate)
            {
                RemoveBackgroundRunLocked(instance, run);
            }

            NotifyLiveRunsChanged();
            instance.Release();
            throw;
        }
    }

    /// <summary>
    /// The quiet continuation with the live-spawn count held for its lifetime: no background run is registered for it, so
    /// without this the session would read quiet between acquiring the child and its appended notice landing.
    /// </summary>
    private async Task PersistQuietlyAndReleaseTrackedAsync(AgentInstance instance, ChatMessage message)
    {
        Interlocked.Increment(ref liveSpawns);
        NotifyLiveRunsChanged();
        try
        {
            await PersistQuietlyAndReleaseAsync(instance, message).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref liveSpawns);
            NotifyLiveRunsChanged();
        }
    }

    private async Task PersistQuietlyAndReleaseAsync(AgentInstance instance, ChatMessage message)
    {
        try
        {
            if (!await QuietAppendAsync(instance, message).ConfigureAwait(false))
            {
                instance.Interject(message);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"synthetic notice of '{instance.SessionId}' could not be persisted: {exception.Message}");
            instance.Interject(message);
        }
        finally
        {
            instance.Release();
        }
    }

    /// <summary>
    /// Appends one wake notice to the child's stored session and live history before a round starts, so a crash or a
    /// stopped-before-start run cannot leave the store and the instance disagreeing. Answers null when the store refused
    /// it, so the loop falls back to its normal persist; 0 means the scheduler has no store and the notice is memory-only.
    /// </summary>
    private async Task<long?> PersistWakeInputAsync(AgentInstance instance, ChatMessage message)
    {
        if (store is null)
        {
            instance.Add(message, 0);
            return 0;
        }

        try
        {
            var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
            instance.Add(message, seq);
            return seq;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"wake notice for '{instance.SessionId}' could not be stored: {exception.Message}");
            return null;
        }
    }

    /// <summary>Appends one synthetic notice to the child's stored and in-memory history without driving a round.</summary>
    private async Task<bool> QuietAppendAsync(AgentInstance instance, ChatMessage message)
    {
        if (store is null)
        {
            instance.Add(message, 0);
            return true;
        }

        try
        {
            var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
            instance.Add(message, seq);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"synthetic notice for '{instance.SessionId}' could not be stored: {exception.Message}");
            return false;
        }
    }

    /// <summary>The direct parent session of <paramref name="instance"/>, or its owning session when the row cannot be read.</summary>
    private async Task<string> ParentSessionOfAsync(AgentInstance instance)
    {
        var parent = instance.OwningSession;
        if (store is null)
        {
            return parent;
        }

        try
        {
            return (await store.GetSessionAsync(instance.SessionId, CancellationToken.None).ConfigureAwait(false))?.ParentSessionId ?? parent;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"parent of background child '{instance.SessionId}' could not be read: {exception.Message}");
            return parent;
        }
    }

    /// <summary>Rebuilds a child dropped by memory pressure, reuse pruning or a restart when its synthetic notice arrives.</summary>
    private async Task<AgentInstance?> RestoreDroppedChildAsync(string sessionId, CancellationToken ct)
    {
        if (stateStore is null || RootSessionId.Length == 0)
        {
            return null;
        }

        RestorableSubAgent? candidate;
        try
        {
            candidate = await stateStore.FindSubAgentStateAsync(RootSessionId, sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("sub-agent", $"state of background child '{sessionId}' could not be read: {exception.Message}");
            return null;
        }

        if (candidate is null || !string.Equals(candidate.State.SessionId, sessionId, StringComparison.Ordinal))
        {
            return null;
        }

        var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
        if (instance is null)
        {
            return null;
        }

        lock (gate)
        {
            if (backgroundClosed)
            {
                return null;
            }

            if (instances.TryGetValue(candidate.State.AgentId, out var present))
            {
                return string.Equals(present.SessionId, sessionId, StringComparison.Ordinal) ? present : null;
            }

            instances[candidate.State.AgentId] = instance;
            Account(candidate.State, instance);
        }

        return instance;
    }

    private AgentInstance? FindInstanceBySessionLocked(string sessionId)
    {
        // Session ids are globally unique and one live instance owns a session, so the first match is the only match.
        foreach (var candidate in instances.Values)
        {
            if (string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private string ResolveParentAgentId(string parentSessionId)
    {
        if (RootSessionId.Length > 0 && string.Equals(parentSessionId, RootSessionId, StringComparison.Ordinal))
        {
            return RootAgentId;
        }

        lock (gate)
        {
            foreach (var instance in instances.Values)
            {
                if (string.Equals(instance.SessionId, parentSessionId, StringComparison.Ordinal))
                {
                    return instance.Id;
                }
            }
        }

        return string.Empty;
    }

    private sealed class DropSink : IAgentEventSink
    {
        public static readonly DropSink Instance = new();

        public void Emit(AgentEvent value)
        {
        }
    }

    /// <summary>How one finished child is reported to the session that spawned it (see <see cref="BackgroundReports"/>).</summary>
    private async Task ReportAsync(
        AgentInstance instance,
        SubAgentOutcome outcome,
        string parentId,
        ToolContext context)
    {
        // Shaped once per spawn: what the tool records about its child (a review's verdict, the step ledger) is the tool's
        // business, not the delivery's. While the child still has background work of its own the shaper is kept back: the interim
        // still-running report must not record an early verdict, and the wake round that finishes that work uses it instead.
        string? text = outcome.Text;
        Func<SubAgentOutcome, ValueTask<string?>>? shapeReport = null;
        bool deferred;
        lock (gate)
        {
            deferred = deferredShapeReports.ContainsKey(instance.Id);
        }

        if (deferred)
        {
            var jobsRunning = HasOutstandingBackgroundWork?.Invoke(instance.SessionId) == true;
            lock (gate)
            {
                if (deferredShapeReports.TryGetValue(instance.Id, out var stored)
                    && (!(jobsRunning || HasOutstandingChildWorkLocked(instance.SessionId)) || outcome.IsError || outcome.Stopped))
                {
                    deferredShapeReports.Remove(instance.Id);
                    shapeReport = stored;
                }
            }
        }

        if (shapeReport is not null)
        {
            try
            {
                text = await shapeReport(outcome).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The tool that started this child could not say what its report should read: the child's own text still gets
                // delivered, so a review never disappears because its report block could not be read.
                ForgeLog.Warn("sub-agent", $"the report of background sub-agent '{instance.Id}' could not be shaped: {exception.Message}");
            }
        }

        if (text is null || BackgroundReports is not { } reports)
        {
            return;
        }

        var report = new BackgroundChildReport(
            context.SessionId,
            parentId,
            instance.Id,
            instance.SessionId,
            instance.Definition.Name,
            StatusOf(outcome),
            outcome.Reason,
            text);
        try
        {
            await reports(report).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("sub-agent", $"background sub-agent report failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Takes the interjections a child run never reached a boundary for. All but the last are persisted into its stored and
    /// in-memory history; the last is handed back to the caller, which stores it once before any continuation wake round
    /// starts (or appends it quietly when no round runs).
    /// </summary>
    private async Task<ChatMessage?> TakeFollowUpAsync(AgentInstance instance)
    {
        var leftovers = instance.TakeInterjections();
        if (leftovers.Count == 0)
        {
            return null;
        }

        if (store is null)
        {
            for (var index = 0; index < leftovers.Count - 1; index++)
            {
                instance.Add(leftovers[index].ToMessage(), 0);
            }

            return leftovers[^1].ToMessage();
        }

        for (var index = 0; index < leftovers.Count - 1; index++)
        {
            var message = leftovers[index].ToMessage();
            try
            {
                var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
                instance.Add(message, seq);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                instance.ReturnInterjections(leftovers, index);
                ForgeLog.Warn("sub-agent", $"a leftover interjection could not be stored: {exception.Message}");
                return null;
            }
        }

        return leftovers[^1].ToMessage();
    }

    /// <summary>
    /// Persists the interjections a child's run never reached a boundary for. A child has no tab and no guaranteed next
    /// turn, so an interjected message would otherwise sit in memory and vanish with the instance. The store is the one
    /// place the next turn - or a reopened session - reads it from.
    /// </summary>
    internal async Task PersistLeftoverInterjectionsAsync(AgentInstance instance)
    {
        if (store is null)
        {
            return;
        }

        var leftovers = instance.TakeInterjections();
        for (var index = 0; index < leftovers.Count; index++)
        {
            var interjection = leftovers[index];
            var message = interjection.ToMessage();
            try
            {
                var seq = await store.AppendAsync(instance.SessionId, message, null, CancellationToken.None).ConfigureAwait(false);
                instance.Add(message, seq);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The store could not take it: this one and everything behind it go back to the inbox in their original order, so
                // nothing is dropped and nothing overtakes what was typed before it.
                instance.ReturnInterjections(leftovers, index);

                ForgeLog.Warn("sub-agent", $"a leftover interjection could not be stored: {exception.Message}");
                return;
            }
        }
    }

    /// <summary>How one finished background child ended, in the terms the reply receipt's status line uses.</summary>
    private static SessionReplyStatus StatusOf(SubAgentOutcome outcome) => outcome switch
    {
        { Stopped: true } => SessionReplyStatus.Stopped,
        { IsError: true } => SessionReplyStatus.Failed,
        _ => SessionReplyStatus.Completed,
    };

    /// <summary>
    /// Everything both kinds of spawn do before a turn runs: validation, the instance to run (a resumed one, a reused idle one, or
    /// a freshly created session), and the gate held for the drive. A refusal is returned instead of throwing, exactly as it was
    /// returned from <see cref="SpawnAsync"/> before the waiting moved out of it.
    /// </summary>
    private async Task<Prepared> PrepareAsync(
        string kind,
        string task,
        string? resumeId,
        ToolContext context,
        IAgentEventSink sink,
        string parentId,
        ModelSettings? model,
        bool reuse,
        bool allowAutoReuse,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(task);

        // An id is text a model or an automation wrote, not one this scheduler typed: whitespace around it is nobody's, and a
        // blank one names no child. Normalizing it here gives every entry the rule the tool already applies.
        resumeId = string.IsNullOrWhiteSpace(resumeId) ? null : resumeId.Trim();

        // Only a session's own root agent (depth 0) delegates; a model-spawned child is the bottom of the tree and holds no
        // spawn tool, and this refusal answers any caller that still reaches the scheduler.
        if (!AgentHost.CanSpawnSubAgent(context.AgentDepth, options.MaxSubAgentDepth))
        {
            return new SubAgentOutcome(
                resumeId ?? string.Empty,
                "Sub-agents cannot spawn sub-agents: only a session's own agent delegates. Do this task yourself, or report back what needs delegating.",
                IsError: true);
        }

        if (!Catalog.TryGet(kind, out var definition))
        {
            return new SubAgentOutcome(resumeId ?? string.Empty, $"Unknown agent kind '{kind}'.", IsError: true);
        }

        if (model is not null)
        {
            // A resume continues an instance that already carries its model: changing it would swap the prefix under a
            // conversation that is being continued, so the override is refused rather than silently dropped.
            if (resumeId is not null)
            {
                return new SubAgentOutcome(
                    resumeId,
                    "A resumed sub-agent keeps the model it started with; start a new spawn to change it.",
                    IsError: true);
            }

            definition = definition with { Model = model };
        }

        AgentInstance? instance = null;
        var reused = false;
        var restored = false;
        var watch = Stopwatch.StartNew();
        // Each host serves one session's tree: which conversation this spawn belongs to decides what it may continue.
        var owningSession = OwningSessionOf(parentId, context.SessionId);
        try
        {
            if (resumeId is not null)
            {
                var (acquired, refusal, rebuilt) = await AcquireResumeAsync(resumeId, owningSession, definition.Name, ct)
                    .ConfigureAwait(false);
                if (refusal is not null)
                {
                    return refusal;
                }

                instance = acquired;
                restored = rebuilt;
            }

            if (instance is null && resumeId is null && reuse && allowAutoReuse)
            {
                // Nobody named an id, so the scheduler hands the task to an idle child of this session that already ran on
                // this kind and model: its conversation and its cached prompt prefix are exactly what a fresh child would
                // have to rebuild. An idle child dropped from memory to free its history is still the same candidate: the
                // stored state names it, and the chosen one is rebuilt from the store on demand instead of being lost.
                // The default provider is read once for the whole pick, so every candidate is judged against one answer.
                var defaultProviderId = options.DefaultProviderId?.Invoke();
                foreach (var candidate in Reusable(definition.Name, owningSession, definition.Model, defaultProviderId))
                {
                    lock (gate)
                    {
                        if (!instances.TryGetValue(candidate.Id, out var current)
                            || !ReferenceEquals(current, candidate)
                            || reporting.Contains(candidate.Id)
                            || !candidate.TryAcquire())
                        {
                            continue;
                        }
                    }

                    instance = candidate;
                    reused = true;
                    break;
                }

                if (instance is null)
                {
                    instance = await RestoreAutoCandidateAsync(definition, owningSession, defaultProviderId, ct).ConfigureAwait(false);
                    if (instance is not null)
                    {
                        reused = true;
                        restored = true;
                    }
                }
            }

            if (instance is null)
            {
                var sessionId = await CreateSessionAsync(definition, task, context, ct).ConfigureAwait(false);
                instance = NewInstance(definition, sessionId, context.WorkingDirectory, context.AgentDepth + 1, owningSession);
                Register(instance);
                if (!reuse)
                {
                    // The caller opted out (an automation's child, which is nobody's next task): its child must not be picked
                    // up by a later spawn either.
                    lock (gate)
                    {
                        notReusable.Add(instance.Id);
                    }
                }

                // The id and the model it starts with are what the next process needs to continue this child at all. No caller
                // token: a stop that arrives now would otherwise abandon a child whose session row is already written, and the
                // bookkeeping must not turn a spawn into a failure.
                await SaveStateAsync(instance, reuse, finishedAt: null, task, CancellationToken.None).ConfigureAwait(false);

                instance.TryAcquire();
                lock (gate)
                {
                    lastTask[instance.Id] = task;
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The run never started, so no finish event is due; report it the way a failed run would.
            var id = instance?.Id ?? resumeId ?? string.Empty;
            return new SubAgentOutcome(id, $"Sub-agent '{id}' failed: {exception.Message}", IsError: true);
        }

        return new Prepared(instance, Refusal: null, reused, restored, watch);
    }

    /// <summary>
    /// What <see cref="PrepareAsync"/> hands back: the instance whose gate is held for the run, or the refusal that ended the
    /// spawn before it started. A bare <see cref="SubAgentOutcome"/> converts, so a refusal reads exactly as it did when the
    /// whole spawn lived in one method.
    /// </summary>
    private readonly record struct Prepared(
        AgentInstance? Instance,
        SubAgentOutcome? Refusal,
        bool Reused,
        bool Restored,
        Stopwatch Watch)
    {
        public static implicit operator Prepared(SubAgentOutcome refusal) =>
            new(null, refusal, Reused: false, Restored: false, Stopwatch.StartNew());
    }

    /// <summary>
    /// The children a spawn of <paramref name="kind"/> may continue, best first: same kind, the same model, owned by the model, in
    /// <paramref name="owningSession"/>'s tree, idle, and with their last run ended inside the reuse window - the most
    /// recently finished first. The gate is still taken by the caller, so two spawns racing for one child cannot both win it.
    /// <para>The model comparison is what keeps a changed agent default from being handed to a child that already ran under the
    /// old one: a continued instance keeps its model, so it may only continue work meant for that model.</para>
    /// </summary>
    private List<AgentInstance> Reusable(string kind, string owningSession, ModelSettings model, string? defaultProviderId)
    {
        var now = options.SubAgentReuseClock.GetUtcNow();
        var candidates = new List<(AgentInstance Instance, DateTimeOffset FinishedAt)>();
        lock (gate)
        {
            PruneExpiredModelSubAgentsLocked(now);
            foreach (var instance in instances.Values)
            {
                if (!string.Equals(instance.Definition.Name, kind, StringComparison.OrdinalIgnoreCase)
                    || !SameModel(instance.Definition.Model, model, defaultProviderId)
                    || instance.IsAcquired
                    || reporting.Contains(instance.Id)
                    || notReusable.Contains(instance.Id)
                    || !string.Equals(instance.OwningSession, owningSession, StringComparison.Ordinal)
                    || !lastFinishedAt.TryGetValue(instance.Id, out var finishedAt)
                    || now - finishedAt > options.SubAgentReuseWindow)
                {
                    continue;
                }

                candidates.Add((instance, finishedAt));
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        candidates.Sort(static (left, right) => right.FinishedAt.CompareTo(left.FinishedAt));
        var ordered = new List<AgentInstance>(candidates.Count);
        foreach (var candidate in candidates)
        {
            ordered.Add(candidate.Instance);
        }

        return ordered;
    }

    /// <summary>
    /// Whether two model settings name the same sub-agent reuse identity: the same provider (a null
    /// <see cref="ModelSettings.ProviderId"/> counts as <paramref name="defaultProviderId"/>), model id and thinking
    /// step. The output cap is not part of it - a changed wire cap does not make a continued conversation the wrong
    /// model, and the resumed child keeps the settings it started with.
    /// </summary>
    private static bool SameModel(ModelSettings left, ModelSettings right, string? defaultProviderId) =>
        left.Thinking == right.Thinking
        && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
        && string.Equals(ProviderIdentity(left.ProviderId, defaultProviderId), ProviderIdentity(right.ProviderId, defaultProviderId), StringComparison.OrdinalIgnoreCase);

    private static string? ProviderIdentity(string? providerId, string? defaultProviderId) =>
        string.IsNullOrWhiteSpace(providerId) ? defaultProviderId : providerId.Trim();

    /// <summary>
    /// The idle child a spawn of <paramref name="definition"/> continues when the in-memory roster holds none: idle children
    /// dropped from memory (the idle cap, memory-pressure trim, a restart that did not pre-load them) still live in the
    /// stored state, and the most recently finished matching one is rebuilt from its saved conversation on demand.
    /// <para>Only a row that is reusable, of the same kind and model identity, in this owning session's tree and finished
    /// inside the reuse window can be picked; a child still in <see cref="instances"/> (running, reporting, or simply idle
    /// and already considered by the caller) is never rebuilt alongside it. The rebuild happens outside the gate, so the
    /// registration re-checks under it and another spawn that won the race makes this call fall through to the next
    /// candidate.</para>
    /// </summary>
    private async Task<AgentInstance?> RestoreAutoCandidateAsync(
        AgentDefinition definition,
        string owningSession,
        string? defaultProviderId,
        CancellationToken ct)
    {
        if (stateStore is null || string.IsNullOrWhiteSpace(owningSession))
        {
            return null;
        }

        IReadOnlyList<RestorableSubAgent> stored;
        try
        {
            stored = await stateStore.LoadSubAgentStatesAsync(owningSession, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"stored sub-agent states could not be read for reuse: {exception.Message}");
            return null;
        }

        var now = options.SubAgentReuseClock.GetUtcNow();
        var candidates = new List<(RestorableSubAgent Candidate, DateTimeOffset FinishedAt)>();
        lock (gate)
        {
            foreach (var candidate in stored)
            {
                var state = candidate.State;
                if (!string.Equals(candidate.OwningSession, owningSession, StringComparison.Ordinal)
                    || !string.Equals(state.Kind, definition.Name, StringComparison.OrdinalIgnoreCase)
                    || !SameModel(state.Model, definition.Model, defaultProviderId)
                    || !state.Reusable
                    || state.FinishedAt is not { } finishedAt
                    || finishedAt > now
                    || now - finishedAt > options.SubAgentReuseWindow
                    || notReusable.Contains(state.AgentId)
                    || instances.ContainsKey(state.AgentId))
                {
                    continue;
                }

                candidates.Add((candidate, finishedAt));
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        candidates.Sort(static (left, right) => right.FinishedAt.CompareTo(left.FinishedAt));
        foreach (var (candidate, _) in candidates)
        {
            var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
            if (instance is null)
            {
                continue;
            }

            lock (gate)
            {
                if (instances.ContainsKey(candidate.State.AgentId)
                    || notReusable.Contains(candidate.State.AgentId)
                    || !instance.TryAcquire())
                {
                    continue;
                }

                instances[instance.Id] = instance;
                Account(candidate.State, instance);
            }

            return instance;
        }

        return null;
    }

    private static SubAgentOutcome Refuse(string id, string reason, IAgentEventSink sink)
    {
        sink.Emit(new AgentFailed(id, reason));
        return new SubAgentOutcome(id, reason, IsError: true);
    }

    /// <summary>
    /// Runs one turn of an instance under the lifecycle every child run shares: it joins the cancellation table, queues for a
    /// tree slot, announces itself when <paramref name="parentId"/> is known, and ends with exactly one
    /// <see cref="AgentSubAgentFinished"/> carrying this run's usage and elapsed time (measured from <paramref name="watch"/>,
    /// so queueing is included).
    /// </summary>
    private async Task<SubAgentOutcome> DriveAsync(
        AgentInstance instance,
        ChatMessage message,
        string task,
        IAgentEventSink sink,
        string? parentId,
        string parentSessionId,
        Stopwatch watch,
        CancellationToken ct,
        bool captureCheckpoint = false,
        long? persistedInputSeq = null)
    {
        SubAgentRun? run = null;
        var usageBefore = instance.Usage;
        var seqBefore = instance.LastPersistedSeq;
        var completed = false;
        string? failure = null;
        var checkpointTurn = 0;
        var checkpoint = captureCheckpoint ? SubAgentCheckpoint : null;
        try
        {
            var wakeParent = WakeParentSessionId(parentSessionId, instance);
            lock (gate)
            {
                instance.BackgroundGeneration = wakeEpochAll;
                instance.BackgroundSessionGeneration = wakeEpochs.GetValueOrDefault(wakeParent);
            }

            instance.ResetText();
            run = Attach(instance, sink, ct);
            if (parentId is not null)
            {
                sink.Emit(new AgentSubAgentStarted(
                    parentId,
                    instance.Id,
                    instance.Definition.Name,
                    task,
                    instance.Definition.Model.Model,
                    instance.SessionId,
                    DateTimeOffset.UtcNow,
                    instance.Definition.Model.ProviderId,
                    instance.Definition.Model.Thinking)
                {
                    MessageKind = message.Kind,
                    Source = message.Source,
                    Description = message.Description,
                });
            }

            if (checkpoint is not null && (CanMutateWorkspace?.Invoke(instance) ?? false))
            {
                checkpointTurn = await checkpoint
                    .BeginAsync(instance.SessionId, instance.OwningSession, instance.WorkingDirectory, run.Token)
                    .ConfigureAwait(false);
            }

            var result = persistedInputSeq is { } inputSeq && PersistedRunner is { } persistedRunner
                ? await persistedRunner(instance, message, inputSeq, sink, run.Token).ConfigureAwait(false)
                : await Runner(instance, message, sink, run.Token).ConfigureAwait(false);
            completed = true;
            return new SubAgentOutcome(instance.Id, result.Text, IsError: false);
        }
        catch (OperationCanceledException) when (run is not null && run.StopRequested)
        {
            return new SubAgentOutcome(instance.Id, StoppedText(instance, run), IsError: false) { Stopped = true, Reason = run.StopReason };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            failure = exception.Message;
            sink.Emit(new AgentFailed(instance.Id, exception.Message));
            return new SubAgentOutcome(instance.Id, FailedText(instance, exception), IsError: true) { Reason = exception.Message };
        }
        finally
        {
            if (checkpointTurn > 0 && checkpoint is not null)
            {
                try
                {
                    await checkpoint
                        .CompleteAsync(instance.SessionId, checkpointTurn, instance.WorkingDirectory, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("sub-agent", $"checkpoint completion failed for '{instance.Id}': {exception.Message}");
                }
            }

            if (run is not null)
            {
                var (status, error) = FinishState(completed, run, failure, ct);
                // Only a position this run actually wrote may name its row: an unchanged tail is the previous run's last
                // message, and naming it would pair this failed card with the wrong one on replay.
                run.Finish(
                    status,
                    UsageOf(instance, usageBefore),
                    watch.Elapsed,
                    error,
                    instance.LastPersistedSeq > seqBefore ? instance.LastPersistedSeq : 0);
                instance.Control = null;
                Detach(instance, run);
                run.Dispose();
                var finishedAt = options.SubAgentReuseClock.GetUtcNow();
                bool reusable;
                lock (gate)
                {
                    var registered = instances.TryGetValue(instance.Id, out var current) && ReferenceEquals(current, instance);
                    if (registered)
                    {
                        lastFinishedAt[instance.Id] = finishedAt;
                        lastTask[instance.Id] = task;
                    }

                    reusable = registered && !notReusable.Contains(instance.Id);
                    PruneExpiredModelSubAgentsLocked(finishedAt);
                }

                // Written as the run ends, not at shutdown: a graceful close that follows already has the row, and it is the
                // only thing the next process needs to continue this child.
                await SaveStateAsync(instance, reusable, finishedAt, task, CancellationToken.None).ConfigureAwait(false);

                // The idle pool keeps only the most recently finished children per owning session; older idle histories are
                // released here and stay continuable from the state just stored. This run's own instance still holds its
                // gate until its caller releases it, so it counts against the limit itself: the others may fill only what
                // the limit leaves after it. A host without a store has nowhere to rebuild an evicted history from, so it
                // keeps them until the reuse window closes.
                if (stateStore is not null)
                {
                    var keepOthers = Math.Max(0, options.SubAgentIdleLimit - (reusable ? 1 : 0));
                    lock (gate)
                    {
                        EvictIdleOverLimitLocked(keepOthers, finishedAt, includeNotReusable: false);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Drops idle reusable model-owned children whose <see cref="AgentOptions.SubAgentReuseWindow"/> has elapsed so
    /// long-running sessions do not accumulate every past sub-agent history in memory (mirroring
    /// <see cref="RestoreAsync"/>). Id counters stay untouched, and the evicted ids move into the compact
    /// <see cref="finished"/> table with their owning session, so they are never reused and control calls still answer
    /// <see cref="SubAgentControlResult.AlreadyFinished"/> to their own tree.
    /// Called under <see cref="gate"/>.
    /// </summary>
    private void PruneExpiredModelSubAgentsLocked(DateTimeOffset now)
    {
        List<AgentInstance>? expired = null;
        foreach (var (id, instance) in instances)
        {
            if (instance.IsAcquired
                || notReusable.Contains(id)
                || !lastFinishedAt.TryGetValue(id, out var finishedAt)
                || now - finishedAt <= options.SubAgentReuseWindow)
            {
                continue;
            }

            (expired ??= []).Add(instance);
        }

        if (expired is null)
        {
            return;
        }

        foreach (var instance in expired)
        {
            finished[instance.Id] = instance.OwningSession;
            finished[instance.SessionId] = instance.OwningSession;
            instances.Remove(instance.Id);
            lastFinishedAt.Remove(instance.Id);
            lastTask.Remove(instance.Id);
            notReusable.Remove(instance.Id);
        }
    }

    /// <summary>
    /// Lists this scheduler's sub-agents: every running child plus every idle child it can still continue inside the reuse
    /// window, in memory or rebuilt from its stored state on demand (see <see cref="ISubAgentControl.ListAsync"/>). The
    /// model's tool reaches the tree-scoped view (<see cref="ModelControl"/>); this host-wide surface is what a caller that
    /// already scopes itself - the UI - reads.
    /// </summary>
    public Task<IReadOnlyList<SubAgentSummary>> ListAsync(CancellationToken ct = default) =>
        ListForAsync(owningSession: null, ct);

    private async Task<IReadOnlyList<SubAgentSummary>> ListForAsync(string? owningSession, CancellationToken ct)
    {
        var now = options.SubAgentReuseClock.GetUtcNow();
        var summaries = new Dictionary<string, SubAgentSummary>(StringComparer.Ordinal);
        lock (gate)
        {
            PruneExpiredModelSubAgentsLocked(now);
            foreach (var instance in instances.Values)
            {
                if (owningSession is not null
                    && !string.Equals(instance.OwningSession, owningSession, StringComparison.Ordinal))
                {
                    continue;
                }

                var running = instance.IsAcquired;
                DateTimeOffset? finishedAt = null;
                if (!running)
                {
                    if (notReusable.Contains(instance.Id)
                        || !lastFinishedAt.TryGetValue(instance.Id, out var ended)
                        || now - ended > options.SubAgentReuseWindow)
                    {
                        continue;
                    }

                    finishedAt = ended;
                }

                summaries[instance.Id] = new SubAgentSummary(
                    instance.Id,
                    instance.SessionId,
                    instance.Definition.Name,
                    instance.Definition.Model,
                    running,
                    InMemory: true,
                    finishedAt,
                    lastTask.GetValueOrDefault(instance.Id));
            }
        }

        var scope = owningSession ?? (RootSessionId.Length > 0 ? RootSessionId : null);
        if (stateStore is not null && scope is not null)
        {
            IReadOnlyList<RestorableSubAgent> stored;
            try
            {
                stored = await stateStore.LoadSubAgentStatesAsync(scope, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ForgeLog.Warn("sub-agent", $"stored sub-agent states could not be listed: {exception.Message}");
                stored = [];
            }

            foreach (var candidate in stored)
            {
                var state = candidate.State;
                if (!string.Equals(candidate.OwningSession, scope, StringComparison.Ordinal)
                    || !state.Reusable
                    || state.FinishedAt is not { } finishedAt
                    || finishedAt > now
                    || now - finishedAt > options.SubAgentReuseWindow)
                {
                    continue;
                }

                bool listed;
                lock (gate)
                {
                    listed = summaries.ContainsKey(state.AgentId) || notReusable.Contains(state.AgentId);
                }

                if (listed)
                {
                    continue;
                }

                summaries[state.AgentId] = new SubAgentSummary(
                    state.AgentId,
                    state.SessionId,
                    state.Kind,
                    state.Model,
                    Running: false,
                    InMemory: false,
                    finishedAt,
                    state.Task);
            }
        }

        return [.. summaries.Values
            .OrderByDescending(static summary => summary.Running)
            .ThenByDescending(static summary => summary.FinishedAt ?? DateTimeOffset.MinValue)];
    }

    /// <summary>
    /// Whether the scheduler still holds this idle model-owned child in memory inside its window, so a later spawn may
    /// continue it without reloading its history (explicitly by id or automatically). A child it dropped to the idle
    /// quota or under memory pressure is no longer held here but stays continuable from its stored state - a spawn or an
    /// explicit <c>resumeId</c> rebuilds the chosen one. The UI reads this before dropping a finished child's transcript:
    /// a resumed run continues its rounds and must not start over against the stored metrics of the earlier ones.
    /// </summary>
    public bool IsSubAgentResumable(string agentId)
    {
        var now = options.SubAgentReuseClock.GetUtcNow();
        lock (gate)
        {
            PruneExpiredModelSubAgentsLocked(now);
            return TryResolveInstanceLocked(agentId, out var instance)
                && !instance.IsAcquired
                && lastFinishedAt.TryGetValue(instance.Id, out var finishedAt)
                && now - finishedAt <= options.SubAgentReuseWindow;
        }
    }

    /// <summary>
    /// Drops idle model-owned children beyond <paramref name="keepPerSession"/> most recently finished per owning session
    /// (memory pressure): their conversation history is the bulk of what the scheduler holds for a finished child. A
    /// dropped child stays continuable - nothing is written to its stored state, which still names it as reusable while its
    /// reuse window lasts, and a later spawn or an explicit <c>resumeId</c> rebuilds the chosen one from the store. The
    /// ids stay in <see cref="finished"/> so control calls still answer
    /// <see cref="SubAgentControlResult.AlreadyFinished"/> to their own tree. Running children are untouched; an idle
    /// child a <c>reuse: false</c> spawn created is never continued anyway, so it is always dropped.
    /// </summary>
    public int TrimIdleModelSubAgents(int keepPerSession = 0)
    {
        var now = options.SubAgentReuseClock.GetUtcNow();
        lock (gate)
        {
            PruneExpiredModelSubAgentsLocked(now);
            return EvictIdleOverLimitLocked(Math.Max(0, keepPerSession), now, includeNotReusable: true);
        }
    }

    /// <summary>
    /// Evicts idle instances from memory, keeping the <paramref name="keepPerSession"/> most recently finished reusable
    /// children of each owning session. The dropped histories are released and their ids move into
    /// <see cref="finished"/>, but nothing is written to the store: the row a child ended with still names it, so it stays
    /// continuable at the cost of rebuilding its history when a spawn picks it again. Called under <see cref="gate"/>.
    /// </summary>
    private int EvictIdleOverLimitLocked(int keepPerSession, DateTimeOffset now, bool includeNotReusable)
    {
        List<(AgentInstance Instance, DateTimeOffset FinishedAt)>? dropped = null;
        Dictionary<string, List<(AgentInstance Instance, DateTimeOffset FinishedAt)>>? bySession = null;
        foreach (var (id, instance) in instances)
        {
            if (instance.IsAcquired
                || reporting.Contains(id)
                || !lastFinishedAt.TryGetValue(id, out var finishedAt))
            {
                continue;
            }

            if (notReusable.Contains(id))
            {
                if (includeNotReusable)
                {
                    (dropped ??= []).Add((instance, finishedAt));
                }

                continue;
            }

            bySession ??= new Dictionary<string, List<(AgentInstance Instance, DateTimeOffset FinishedAt)>>(StringComparer.Ordinal);
            if (!bySession.TryGetValue(instance.OwningSession, out var list))
            {
                list = [];
                bySession[instance.OwningSession] = list;
            }

            list.Add((instance, finishedAt));
        }

        if (bySession is not null)
        {
            foreach (var (_, list) in bySession)
            {
                if (list.Count <= keepPerSession)
                {
                    continue;
                }

                list.Sort(static (left, right) => right.FinishedAt.CompareTo(left.FinishedAt));
                for (var index = keepPerSession; index < list.Count; index++)
                {
                    (dropped ??= []).Add(list[index]);
                }
            }
        }

        if (dropped is null)
        {
            return 0;
        }

        foreach (var (instance, _) in dropped)
        {
            var id = instance.Id;
            instances.Remove(id);
            lastFinishedAt.Remove(id);
            lastTask.Remove(id);
            notReusable.Remove(id);
            finished[id] = instance.OwningSession;
            finished[instance.SessionId] = instance.OwningSession;
        }

        return dropped.Count;
    }

    private static (SubAgentStatus Status, string? Error) FinishState(
        bool completed,
        SubAgentRun run,
        string? failure,
        CancellationToken parentToken)
    {
        if (completed)
        {
            return (SubAgentStatus.Completed, null);
        }

        if (run.StopRequested)
        {
            return (SubAgentStatus.Stopped, run.StopReason);
        }

        if (failure is not null)
        {
            return (SubAgentStatus.Failed, failure);
        }

        return parentToken.IsCancellationRequested
            ? (SubAgentStatus.Stopped, ParentCancelled)
            : (SubAgentStatus.Failed, "cancelled");
    }

    private static TokenUsage UsageOf(AgentInstance instance, TokenUsage before)
    {
        var total = instance.Usage;
        return new TokenUsage(
            total.InputTokens - before.InputTokens,
            total.OutputTokens - before.OutputTokens,
            total.CacheReadTokens - before.CacheReadTokens,
            total.CacheWriteTokens - before.CacheWriteTokens,
            total.CacheWrite1hTokens - before.CacheWrite1hTokens);
    }

    /// <summary>The typed text of a message, which the started event carries as that run's task.</summary>
    private static string TextOf(ChatMessage message)
    {
        StringBuilder? builder = null;
        foreach (var block in message.Content)
        {
            if (block is TextBlock text)
            {
                builder ??= new StringBuilder(text.Text.Length + 32);
                builder.Append(text.Text);
            }
        }

        return builder?.ToString() ?? string.Empty;
    }

    private static string FailedText(AgentInstance instance, Exception exception)
    {
        var partial = instance.RunText;
        var header = $"Sub-agent '{instance.Id}' failed: {exception.Message}";
        return string.IsNullOrWhiteSpace(partial)
            ? header
            : $"{header}\nPartial output before failure:\n{partial}";
    }

    private static string StoppedText(AgentInstance instance, SubAgentRun run)
    {
        var partial = instance.RunText;
        var builder = new StringBuilder(partial.Length + 96);
        builder.Append("Sub-agent '").Append(instance.Id).Append("' was stopped (").Append(run.StopReason).Append("). Partial output:\n");
        builder.Append(partial.Length == 0 ? "(nothing was produced before it stopped)" : partial);
        return builder.ToString();
    }

    private SubAgentRun Attach(AgentInstance instance, IAgentEventSink sink, CancellationToken parentToken)
    {
        var run = new SubAgentRun(instance.Id, sink, parentToken);
        lock (gate)
        {
            runs[instance.Id] = run;
            finished.Remove(instance.Id);
            finished.Remove(instance.SessionId);
            // A stop that named this background run before it had one to stop: it is honoured here, inside the same lock the stop
            // takes, so a stop landing between "is it pending?" and "attach" cannot be lost.
            if (backgroundStopPending.Remove(instance.Id))
            {
                run.Stop(StoppedBeforeStart);
            }
        }

        instance.Control = run;
        NotifyLiveRunsChanged();
        return run;
    }

    private void Detach(AgentInstance instance, SubAgentRun run)
    {
        lock (gate)
        {
            if (runs.TryGetValue(instance.Id, out var current) && ReferenceEquals(current, run))
            {
                runs.Remove(instance.Id);
                finished[instance.Id] = instance.OwningSession;
                finished[instance.SessionId] = instance.OwningSession;
            }
        }

        NotifyLiveRunsChanged();
    }

    private bool TryGetRun(string agentId, out SubAgentRun run)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            run = null!;
            return false;
        }

        lock (gate)
        {
            if (runs.TryGetValue(agentId, out run!))
            {
                return true;
            }

            foreach (var instance in instances.Values)
            {
                if (string.Equals(instance.SessionId, agentId, StringComparison.Ordinal)
                    && runs.TryGetValue(instance.Id, out run!))
                {
                    return true;
                }
            }

            run = null!;
            return false;
        }
    }

    private void Register(AgentInstance instance)
    {
        lock (gate)
        {
            instances[instance.Id] = instance;
        }
    }

    /// <summary>An instance with a fresh id of its kind and its own prompt prefix.</summary>
    private AgentInstance NewInstance(
        AgentDefinition definition,
        string sessionId,
        string workingDirectory,
        int depth,
        string owningSession) =>
        new(
            NextId(definition.Name),
            definition,
            sessionId,
            workingDirectory,
            depth,
            composer.Compose(new PromptInput(layers, definition.Prompt, PromptProfile(definition, depth))))
        {
            OwningSession = owningSession,
        };
    private string NextId(string kind)
    {
        var prefix = Identifier(kind);
        lock (gate)
        {
            var next = counters.TryGetValue(prefix, out var current) ? current + 1 : 1;
            counters[prefix] = next;
            return string.Concat(prefix, "-", next.ToString(CultureInfo.InvariantCulture));
        }
    }
    private async Task<string> CreateSessionAsync(
        AgentDefinition definition,
        string task,
        ToolContext context,
        CancellationToken ct)
    {
        if (store is null)
        {
            return Guid.NewGuid().ToString("n");
        }

        var full = string.Concat(definition.Name, ": ", task.Length <= TitleLimit ? task : task[..TitleLimit]);
        if (sessions is null)
        {
            var created = await store.CreateSessionAsync(context.WorkingDirectory, full, ct).ConfigureAwait(false);
            return created.Id;
        }

        var parent = string.IsNullOrWhiteSpace(context.SessionId)
            ? null
            : await store.GetSessionAsync(context.SessionId, ct).ConfigureAwait(false);
        var session = await sessions
            .CreateAsync(
                new SessionCreate(context.WorkingDirectory, full)
                {
                    ParentSessionId = context.SessionId,
                    LineageRootId = parent is null
                        ? null
                        : string.IsNullOrEmpty(parent.LineageRootId) ? parent.Id : parent.LineageRootId,
                    AgentKind = definition.Name,
                    Task = task,
                    WorktreePath = parent?.WorktreePath,
                    ProjectId = parent?.ProjectId,
                },
                ct)
            .ConfigureAwait(false);
        return session.Id;
    }

    /// <summary>
    /// Writes one child's state for the next process. Best effort: a store that fails must not fail the spawn or the run that
    /// just ended - the reusable window is a convenience, the report is the result.
    /// </summary>
    private async Task SaveStateAsync(
        AgentInstance instance,
        bool reusable,
        DateTimeOffset? finishedAt,
        string? task,
        CancellationToken ct)
    {
        if (stateStore is null)
        {
            return;
        }

        try
        {
            await stateStore.SaveSubAgentStateAsync(
                new SubAgentState(instance.SessionId, instance.Id, instance.Definition.Name, instance.Definition.Model, finishedAt)
                {
                    Reusable = reusable,
                    Task = task,
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent state of '{instance.Id}' was not stored: {exception.Message}");
        }
    }

    /// <summary>
    /// Rebuilds the children a previous process left continuable: the same agent id and conversation, the model the child
    /// started with, and a window counted from the run end the store recorded. Only what
    /// <see cref="AgentOptions.SubAgentReuseWindow"/> still covers is restored; a kind that no longer exists, a child marked
    /// not reusable, and an id this scheduler already holds are skipped. Per owning session only the
    /// <see cref="AgentOptions.SubAgentIdleLimit"/> most recently finished children are rebuilt into the in-memory roster:
    /// the remaining rows keep their stored reuse state and are rebuilt on demand when a spawn or a resume picks them.
    /// Nothing is announced here: the app places its rows from the store itself, and a run announces itself when it starts.
    /// </summary>
    public async Task RestoreAsync(string rootSessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootSessionId);
        if (stateStore is null || store is null)
        {
            return;
        }

        IReadOnlyList<RestorableSubAgent> restorable;
        try
        {
            restorable = await stateStore.LoadSubAgentStatesAsync(rootSessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent state could not be read: {exception.Message}");
            return;
        }

        var now = options.SubAgentReuseClock.GetUtcNow();
        var eligible = new List<(RestorableSubAgent Candidate, DateTimeOffset FinishedAt)>();
        foreach (var candidate in restorable)
        {
            var state = candidate.State;
            if (!state.Reusable
                || state.FinishedAt is not { } finishedAt
                || finishedAt > now
                || now - finishedAt > options.SubAgentReuseWindow)
            {
                continue;
            }

            eligible.Add((candidate, finishedAt));
        }

        if (eligible.Count == 0)
        {
            return;
        }

        eligible.Sort(static (left, right) => right.FinishedAt.CompareTo(left.FinishedAt));
        var loadedBySession = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (candidate, finishedAt) in eligible)
        {
            var state = candidate.State;
            lock (gate)
            {
                if (instances.ContainsKey(state.AgentId))
                {
                    continue;
                }

                if (loadedBySession.GetValueOrDefault(candidate.OwningSession) >= options.SubAgentIdleLimit)
                {
                    // Beyond the idle cap for this owning session: the row stays reusable in the store and is rebuilt
                    // lazily when a spawn or an explicit resume picks it. Seed the finished marker a restored child gets,
                    // so control calls still answer AlreadyFinished for its own tree.
                    finished[state.AgentId] = candidate.OwningSession;
                    finished[state.SessionId] = candidate.OwningSession;
                    BumpCounterLocked(state.Kind, state.AgentId);
                    continue;
                }
            }

            var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
            if (instance is null)
            {
                continue;
            }

            lock (gate)
            {
                if (!instances.TryAdd(state.AgentId, instance))
                {
                    continue;
                }

                loadedBySession[candidate.OwningSession] = loadedBySession.GetValueOrDefault(candidate.OwningSession) + 1;
                lastFinishedAt[state.AgentId] = finishedAt;
                if (state.Task is { Length: > 0 } task)
                {
                    lastTask[state.AgentId] = task;
                }

                // A restored child has not run in this process, so Detach never wrote its finished entry: seed it here the
                // way Detach would, so its own tree keeps hearing AlreadyFinished (and everyone else keeps hearing unknown)
                // before and after the idle instance is evicted again.
                finished[instance.Id] = instance.OwningSession;
                finished[instance.SessionId] = instance.OwningSession;
                BumpCounterLocked(instance.Definition.Name, state.AgentId);
            }
        }
    }

    /// <summary>
    /// Resolves the child <paramref name="resumeId"/> names and takes its run gate. The roster is consulted first; a child
    /// it no longer holds - its reuse window closed, memory pressure dropped its history, a restart never restored it - is
    /// rebuilt from the store, which is what an id its parent names still continues. Resolution, ownership, kind and
    /// <see cref="AgentInstance.TryAcquire"/> are decided under one gate, so a concurrent prune or memory trim cannot drop
    /// the instance between the lookup and its run gate; a rebuilt instance is re-checked against the roster for the same
    /// reason and read again if it was trimmed while its history was loading.
    /// </summary>
    private async Task<(AgentInstance? Instance, SubAgentOutcome? Refusal, bool Restored)> AcquireResumeAsync(
        string resumeId,
        string owningSession,
        string kind,
        CancellationToken ct)
    {
        AgentInstance? existing = null;
        var restores = 0;
        var rebuilt = false;
        while (true)
        {
            AgentInstance? acquired = null;
            SubAgentOutcome? refusal = null;
            lock (gate)
            {
                if (existing is null)
                {
                    if (restores == 0)
                    {
                        PruneExpiredModelSubAgentsLocked(options.SubAgentReuseClock.GetUtcNow());
                        if (TryResolveResumeInstanceLocked(resumeId, out var held))
                        {
                            existing = held;
                        }
                    }
                }
                else if (!instances.TryGetValue(existing.Id, out var current) || !ReferenceEquals(current, existing))
                {
                    // Trimmed while its history was loading: a run gate is taken on a roster entry, not on a reference.
                    existing = null;
                }

                if (existing is not null)
                {
                    refusal = ResumeRefusal(resumeId, existing, owningSession, kind);
                    if (refusal is null)
                    {
                        if (existing.TryAcquire())
                        {
                            acquired = existing;
                        }
                        else
                        {
                            refusal = new SubAgentOutcome(resumeId, $"Sub-agent '{resumeId}' is still running.", IsError: true);
                        }
                    }
                }
            }

            if (refusal is not null)
            {
                return (null, refusal, rebuilt);
            }

            if (acquired is not null)
            {
                return (acquired, null, rebuilt);
            }

            if (restores >= 2)
            {
                // The roster keeps dropping it (memory pressure running hot): stop here rather than spin on the store.
                break;
            }

            restores++;
            var restored = await RestoreInstanceAsync(owningSession, resumeId, kind, ct).ConfigureAwait(false);
            if (restored.Refusal is not null)
            {
                return (null, restored.Refusal, rebuilt);
            }

            if (restored.Instance is null)
            {
                break;
            }

            existing = restored.Instance;
            rebuilt = true;
        }

        return (null, new SubAgentOutcome(resumeId, $"No sub-agent with id '{resumeId}' exists.", IsError: true), rebuilt);
    }

    /// <summary>The refusals a resolved resume answers before its run gate is taken; null when the child may be run.</summary>
    private static SubAgentOutcome? ResumeRefusal(string resumeId, AgentInstance existing, string owningSession, string kind)
    {
        if (!string.Equals(existing.OwningSession, owningSession, StringComparison.Ordinal))
        {
            return new SubAgentOutcome(resumeId, $"No sub-agent with id '{resumeId}' exists.", IsError: true);
        }

        if (!string.Equals(existing.Definition.Name, kind, StringComparison.OrdinalIgnoreCase))
        {
            return new SubAgentOutcome(
                resumeId,
                $"Sub-agent '{resumeId}' is a {existing.Definition.Name}, not a {kind}.",
                IsError: true);
        }

        return null;
    }

    /// <summary>
    /// Rebuilds one child by id from the store when the roster no longer holds it - its reuse window closed, memory pressure
    /// dropped its history, or a restart never restored it - so a <c>resumeId</c> its parent names still continues that
    /// conversation. Only a child of <paramref name="owningSession"/>'s tree resolves, and the stored row decides the model
    /// the way a restart restores it. A row of another kind than <paramref name="kind"/> answers as the roster does, without
    /// the history being read for a restore that is refused anyway. Null instance with no refusal means no such child - an
    /// id nobody stored, a row with nothing to read back, or an id another conversation already holds.
    /// </summary>
    private async Task<(AgentInstance? Instance, SubAgentOutcome? Refusal)> RestoreInstanceAsync(
        string owningSession,
        string id,
        string kind,
        CancellationToken ct)
    {
        if (stateStore is null || string.IsNullOrWhiteSpace(owningSession))
        {
            return (null, null);
        }

        RestorableSubAgent? candidate;
        try
        {
            candidate = await stateStore.FindSubAgentStateAsync(owningSession, id, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent state could not be read: {exception.Message}");
            return (null, null);
        }

        if (candidate is null)
        {
            return (null, null);
        }

        var state = candidate.State;
        if (!Catalog.TryGet(state.Kind, out var stored))
        {
            return (null, null);
        }

        if (!string.Equals(stored.Name, kind, StringComparison.OrdinalIgnoreCase))
        {
            return (null, new SubAgentOutcome(id, $"Sub-agent '{id}' is a {stored.Name}, not a {kind}.", IsError: true));
        }

        var instance = await BuildRestoredInstanceAsync(candidate, ct).ConfigureAwait(false);
        if (instance is null)
        {
            return (null, null);
        }

        lock (gate)
        {
            if (instances.TryGetValue(state.AgentId, out var present))
            {
                // Another resume won the race, or a fresh child took the id while this row was being read. Only the
                // conversation the row names may answer for that id: continuing anything else would silently drop it.
                if (!string.Equals(present.SessionId, state.SessionId, StringComparison.Ordinal))
                {
                    return (null, null);
                }

                Account(state, present);
                return (present, null);
            }

            instances[state.AgentId] = instance;
            Account(state, instance);
        }

        return (instance, null);
    }

    /// <summary>
    /// Brings a restored instance's scheduling state in line with its stored row: the row's own end decides what a later
    /// plain spawn may pick up - a child a <c>reuse: false</c> spawn created stays out of the automatic pick, one the store
    /// marks reusable keeps its place in it - and the id counter moves past the restored id. Called under
    /// <see cref="gate"/>.
    /// </summary>
    private void Account(SubAgentState state, AgentInstance instance)
    {
        if (state.FinishedAt is { } finishedAt)
        {
            lastFinishedAt.TryAdd(state.AgentId, finishedAt);
            // The stored row says this child ended, and nothing in this process wrote that end into the finished table:
            // seed it the way Detach would, so the model's own tree hears AlreadyFinished for it too.
            finished[instance.Id] = instance.OwningSession;
            finished[instance.SessionId] = instance.OwningSession;
        }

        if (state.Task is { Length: > 0 } task)
        {
            lastTask[state.AgentId] = task;
        }

        if (!state.Reusable)
        {
            notReusable.Add(state.AgentId);
        }

        BumpCounterLocked(instance.Definition.Name, state.AgentId);
    }

    /// <summary>
    /// Builds one child from its stored state: the model it started with, the directory and depth it ran at, and the
    /// conversation the store kept. Null when there is nothing to continue - a kind the catalog no longer carries with
    /// tools.
    /// </summary>
    private async Task<AgentInstance?> BuildRestoredInstanceAsync(
        RestorableSubAgent candidate,
        CancellationToken ct)
    {
        if (store is not { } sessionStore)
        {
            return null;
        }

        var state = candidate.State;
        if (!Catalog.TryGet(state.Kind, out var definition))
        {
            return null;
        }

        definition = definition with { Model = state.Model };
        try
        {
            var instance = new AgentInstance(
                state.AgentId,
                definition,
                state.SessionId,
                Path.GetFullPath(candidate.WorkingDirectory),
                candidate.Depth,
                composer.Compose(new PromptInput(layers, definition.Prompt, PromptProfile(definition, candidate.Depth))))
            {
                OwningSession = candidate.OwningSession,
            };
            var loaded = await SessionHistory.LoadForResumeAsync(
                    sessionStore,
                    state.SessionId,
                    definition.Model,
                    ct,
                    options.CredentialId?.Invoke(definition.Model))
                .ConfigureAwait(false);

            instance.ReplaceHistory(loaded.History, loaded.State);
            instance.CompactionsSettled = loaded.CompactionsSettled;
            return instance;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ForgeLog.Warn("sub-agent", $"sub-agent '{state.AgentId}' was not restored: {exception.Message}");
            return null;
        }
    }


    /// <summary>
    /// Moves the id counter past a restored id, so the next spawn of that kind cannot hand out a number a living child still
    /// holds. Called under <see cref="gate"/>.
    /// </summary>
    private void BumpCounterLocked(string kind, string agentId)
    {
        var prefix = Identifier(kind);
        if (!agentId.StartsWith(prefix + "-", StringComparison.Ordinal)
            || !int.TryParse(agentId.AsSpan(prefix.Length + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return;
        }

        if (number > counters.GetValueOrDefault(prefix))
        {
            counters[prefix] = number;
        }
    }

    private static string Identifier(string kind)
    {
        var builder = new StringBuilder(kind.Length);
        foreach (var ch in kind)
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        }

        return builder.Length == 0 ? "agent" : builder.ToString();
    }

    /// <summary>
    /// The model's view of the control surface: ids the user owns answer <see cref="SubAgentControlResult.NotFound"/>,
    /// indistinguishable from an id that never existed, so the model can neither steer nor stop a session the user drives.
    /// The UI uses the scheduler itself and is unaffected.
    /// </summary>
    private sealed class OwnerScopedControl(SubAgentScheduler scheduler) : ISubAgentControl
    {
        public SubAgentControlResult Steer(string agentId, string instruction) =>
            Reach(agentId) ? scheduler.Steer(agentId, instruction) : SubAgentControlResult.NotFound;

        public SubAgentControlResult FollowUp(string agentId, string instruction) =>
            Reach(agentId) ? scheduler.FollowUp(agentId, instruction) : SubAgentControlResult.NotFound;

        public SubAgentControlResult Stop(string agentId, string? reason) =>
            Reach(agentId) ? scheduler.Stop(agentId, reason) : SubAgentControlResult.NotFound;

        /// <summary>
        /// The caller's own tree only: the root of a session sees what it spawned, an agent session's own root sees its
        /// children, and a caller that resolves to no tree sees nothing.
        /// </summary>
        public Task<IReadOnlyList<SubAgentSummary>> ListAsync(CancellationToken ct = default) =>
            AgentScope.Current is { } scope
            && scheduler.OwningSessionOrNull(scope.AgentId, callerSessionId: null) is { } owningSession
                ? scheduler.ListForAsync(owningSession, ct)
                : Task.FromResult<IReadOnlyList<SubAgentSummary>>([]);

        /// <summary>
        /// Whether the model's own tools may reach <paramref name="agentId"/>: a model's child in the caller's own tree. A
        /// user-driven session, and anything another conversation derived, answers like an unknown id. The caller is the run
        /// on this execution context - every tool the model calls runs inside one (see <see cref="AgentScope"/>).
        /// An ended child whose idle instance was dropped is gone from <see cref="instances"/>, so its id is resolved through
        /// the finished table with the same owning-session comparison: its own tree still hears "already finished", and
        /// every other caller still hears "unknown".
        /// </summary>
        private bool Reach(string agentId)
        {
            if (AgentScope.Current is not { } scope
                || scheduler.OwningSessionOrNull(scope.AgentId, callerSessionId: null) is not { } owningSession)
            {
                return false;
            }

            if (scheduler.TryGetInstance(agentId, out var target))
            {
                return string.Equals(target.OwningSession, owningSession, StringComparison.Ordinal);
            }

            lock (scheduler.gate)
            {
                return scheduler.finished.TryGetValue(agentId, out var finishedOwner)
                    && string.Equals(finishedOwner, owningSession, StringComparison.Ordinal);
            }
        }
    }
}
