using Forge.Logging;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Forge.Abstractions;
using Forge.Core.Providers;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;

namespace Forge.Core.Agents;

/// <summary>
/// Composition of a host: which providers to use per model, which tools and agent kinds exist, how
/// prompts are layered, and where sessions and retained tool outputs live. Everything except
/// <see cref="Providers"/> and <see cref="Layers"/> is optional.
/// </summary>
public sealed record AgentHostOptions
{
    public required Func<ModelSettings, IChatProvider> Providers { get; init; }

    /// <summary>
    /// Optional instance-aware provider factory: when set, <see cref="AgentLoop"/> resolves providers per
    /// <see cref="AgentInstance"/> so a loop-owning (ACP) provider can multiplex sub-agent sessions inside the root
    /// session's shared channel without spawning a second agent process.
    /// </summary>
    public Func<AgentInstance, ModelSettings, IChatProvider>? InstanceProviders { get; init; }

    public required IEnumerable<ITool> Tools { get; init; }

    /// <summary>
    /// The same tools grouped into the three tool-array segments (see <see cref="ExternalTools"/>). When set it is what the host
    /// publishes and <see cref="Tools"/> is ignored; when null every tool of <see cref="Tools"/> lands in the conditional segment.
    /// </summary>
    public ExternalTools? ToolSegments { get; init; }

    /// <summary>Extra agent kinds layered on top of <see cref="BuiltInAgents"/>; same name replaces the built-in.</summary>
    public IEnumerable<AgentDefinition>? Agents { get; init; }

    /// <summary>
    /// Resolves <c>spawn_agent</c>'s optional per-spawn model override (<c>model</c>, <c>provider</c>, <c>thinking</c>).
    /// The model catalogue belongs to the app, so Core carries the request and the app answers it; a refusal is an error
    /// result the model can act on. Null = the tool carries no override parameters at all, which is what a host without
    /// an app behind it (a script, a test) gets, and its definition bytes stay as they were.
    /// </summary>
    public Func<SpawnModelRequest, SpawnModelChoice>? SpawnModels { get; init; }

    /// <summary>
    /// Answers the replacement model for a model-spawned sub-agent or a review whose request failed because its configured
    /// model is unavailable (forge-core-loop「轮内模型回退」). Core has no model catalogue, so it hands over the instance's
    /// current definition - name for the kind, <see cref="AgentDefinition.Model"/> for the model that just failed - and the
    /// app decides the fallback model and the clamped thinking step. Null = no fallback: the provider error stands.
    /// </summary>
    public Func<AgentDefinition, ModelSettings?>? ModelFallback { get; init; }

    public required PromptLayers Layers { get; init; }

    public IPromptComposer Composer { get; init; } = new PromptComposer();

    public IApprovalPolicy Policy { get; init; } = new DefaultApprovalPolicy();

    public IApprovalHandler? ApprovalHandler { get; init; }

    /// <summary>The UI side of <c>ask_user_question</c>; the tool is registered only when this is set.</summary>
    public IUserQuestionHandler? QuestionHandler { get; init; }

    public ISessionStore? Store { get; init; }

    /// <summary>
    /// Where an oversized tool result or session report is saved (its full text, referenced by path from the cut note).
    /// Null still bounds the text and names the save failure in the cut note.
    /// </summary>
    public IToolOutputStore? ToolOutputs { get; init; }

    /// <summary>Registers the todo tools when set; the same store backs the TODO panel.</summary>
    public ITodoStore? Todos { get; init; }

    /// <summary>
    /// Commits a checklist step when a todo tool marks it done (only used together with <see cref="Todos"/>).
    /// Null leaves step commits to the host application, such as the TODO panel.
    /// </summary>
    public IStepCommitter? StepCommitter { get; init; }

    /// <summary>
    /// The working tree's changed files, read around every call that runs a command, so files a command changed are pinned in
    /// the turn's evidence (Core has no git; the app implements it). Null = only argument-named files are pinned.
    /// </summary>
    public IWorkingTreeChanges? WorkingTree { get; init; }

    /// <summary>
    /// Records the paths each batch of a session's own tool calls changed, so the app can keep another session's edits in a
    /// shared worktree out of this session's commit scope and review narrowing (Core has no storage; the app
    /// implements it). Null records nothing.
    /// </summary>
    public ISessionWriteJournal? SessionWrites { get; init; }

    /// <summary>
    /// Snapshots the worktree around a model-spawned sub-agent run that can modify files (Core has no git; the app implements
    /// it over <c>TurnCheckpointService</c>). Null skips child checkpointing, which is what a host without git wants.
    /// </summary>
    public ISubAgentCheckpoint? SubAgentCheckpoint { get; init; }

    /// <summary>The auto-fix loop settings the review pipeline reads on every result; null = defaults. Only used together with <see cref="Reviews"/>.</summary>
    public Func<ReviewFixPolicy>? ReviewFix { get; init; }

    /// <summary>Commits outside the plan: the app reads them over git so the plan panel can list them and a review can resolve a <c>commit:&lt;sha&gt;</c> id. Null = no adopted commits.</summary>
    public IAdoptedCommitSource? AdoptedCommits { get; init; }

    /// <summary>Provides the review pipeline when set; the app implements it over its git layer (Core has no git).</summary>
    /// <remarks>
    /// The pipeline behind <c>spawn_agent</c>'s Reviewer kind: a host without it offers no Reviewer at all. Whether the model
    /// gets <c>review.stepId</c> is <see cref="AgentReview"/>.
    /// </remarks>
    public IReviewChangeSetSource? Reviews { get; init; }

    /// <summary>
    /// Initial value of whether the agent is offered <c>review.stepId</c> - agent-triggered step reviews - on
    /// <c>spawn_agent</c> (<c>preferences.agentReviewEnabled</c>). Null means on for Core hosts; the app supplies the setting
    /// and updates it live through <see cref="AgentHost.SetAgentReview"/>.
    /// </summary>
    public Func<bool>? AgentReview { get; init; }

    /// <summary>
    /// Where the review pipeline records each finished review (wave W17b); the app writes the rows into <c>reviews.db</c>.
    /// Null (no store) records nothing and changes no tool result. Only used together with <see cref="Reviews"/>.
    /// </summary>
    public IReviewConclusionStore? ReviewConclusions { get; init; }

    /// <summary>
    /// The step's unresolved blocking review findings, read by the review pipeline before it records an approving verdict
    /// (a narrow seam: Core has no database, so the app answers it over <c>reviews.db</c>). A non-empty answer keeps the
    /// approval from being recorded - the verdict proves somebody read the content, the findings prove the problems that
    /// reading reported are closed - and the report says so. Null means this condition does not exist, which is what a host
    /// without the store (a script, a test) gets.
    /// </summary>
    public IReviewFindings? ReviewFindings { get; init; }

    /// <summary>
    /// Where the review pipeline writes the reviewer's structured findings, so each one exists as an ordinary review
    /// comment of the session (the review panel and <c>review_comments</c>) before the verdict that reports it is recorded.
    /// Null records no findings: the verdict is still recorded and the tool result says they were not.
    /// </summary>
    public IReviewFindingWriter? ReviewFindingWriter { get; init; }

    /// <summary>
    /// Where the review pipeline stores the reviewer's guide - its one-paragraph summary of the change and the order that
    /// makes it readable - so the next person who opens the review starts where the reviewer says. Null stores no guide; the
    /// verdict and the findings are unaffected.
    /// </summary>
    public IReviewGuideWriter? ReviewGuideWriter { get; init; }

    /// <summary>
    /// One finished step review, for the window: the notice a person sees without opening the panel. Null says nothing to
    /// anybody, which is what a host without a shell wants.
    /// </summary>
    public Action<ReviewCompletion>? ReviewCompleted { get; init; }

    /// <summary>The workspace-scoped review writer lock shared with the app's review panel; null creates a private one.</summary>
    public IReviewWorkspaceLock? ReviewLock { get; init; }

    /// <summary>
    /// Raised with a session id when a step's in-flight review mark is set or cleared, so the plan panel can show or drop
    /// "Checking…" without polling. Null says nothing to anybody.
    /// </summary>
    public Action<string>? ReviewPendingChanged { get; init; }

    /// <summary>
    /// Where the step review ledger keeps its verdicts across restarts; the app writes them into <c>reviews.db</c>. Null keeps
    /// them in memory only (a restarted host asks for new reviews).
    /// </summary>
    public IStepReviewStore? StepReviewStore { get; init; }

    public AgentOptions Options { get; init; } = new();

    /// <summary>
    /// Text that belongs in the stable cached prompt prefix but can change between requests (the MCP server instructions,
    /// when a server supplies any). The loop checks it before each request and recomposes the instance prefix only when the
    /// text changes, so an ordinary tool loop keeps one byte-identical prefix with no per-request tail message.
    /// </summary>
    public Func<AgentInstance, string?>? StableContext { get; init; }

    /// <summary>
    /// Registers the retrieval tools whose backing store is available: <c>session_search</c> and <c>session_read</c> need a
    /// store implementing <see cref="ISessionSearchStore"/>.
    /// </summary>
    public bool IncludeRetrievalTools { get; init; } = true;

    /// <summary>
    /// Tool names switched off from the start (built-in or external); <see cref="AgentHost.SetDisabledTools"/> changes the
    /// set later. A disabled tool is neither offered to the model nor callable through the host.
    /// </summary>
    public IEnumerable<string>? DisabledTools { get; init; }

    /// <summary>
    /// Receives the usage of each instance's first model request in this process (section 8.3.5). Null writes
    /// <see cref="FirstRequestCacheReport.ToString"/> to <see cref="System.Diagnostics.Trace"/>, the host's diagnostics channel.
    /// </summary>
    public Action<FirstRequestCacheReport>? CacheDiagnostics { get; init; }

    /// <summary>
    /// The app's side of session-to-session delivery (forge-core "会话间投递"): running a root session's turn, the checkpoint
    /// numbering of a user session's delivered turn, and the receipt's way back into a transcript.
    /// Core cannot do any of those itself, so <c>message_session</c> reaches them through this seam. Read at delivery time
    /// (the window installs it after the host settings are built); null leaves the tool answering that nothing is connected,
    /// which is what a host without an app behind it - a script or a test - looks like.
    /// </summary>
    public Func<ISessionMessageEndpoint?>? SessionMessages { get; init; }

    /// <summary>
    /// The session's own event sink for runs that outlive the turn that started them - every <c>spawn_agent</c> does, since it never
    /// waits. The starting turn's channel is completed when that turn ends, so without this a child's started/finished events would
    /// never reach the tab that shows it: the roster would keep it running forever. The shell owns the session, so it hands its own
    /// long-lived sink here; null (a script, a test) just means nobody watches.
    /// </summary>
    public Action<AgentEvent>? SessionEvents { get; init; }

    /// <summary>
    /// Raised (on any thread) whenever <see cref="AgentHost.HasLiveSubAgents"/> may have changed, so a window waiting for a
    /// session to settle can re-check instead of relying on a one-shot signal.
    /// </summary>
    public Action? LiveRunsChanged { get; init; }

    /// <summary>
    /// The shared background-job tracker when a session runtime owns it across host rebuilds; null creates and owns one for
    /// this host alone (scripts and tests).
    /// </summary>
    public BackgroundJobTracker? BackgroundJobs { get; init; }
}

/// <summary>
/// Facade over one agent runtime: builds the loop, the tool set and the sub-agent scheduler, and exposes
/// a run as one interleaved event stream of the root and every sub-agent it spawns.
/// </summary>
public sealed class AgentHost : IDisposable
{
    /// <summary>Raised after the scheduler drops an idle or non-reusable sub-agent instance from memory.</summary>
    public event Action<AgentInstance>? SubAgentEvicted;

    private readonly AgentOptions options;
    private AgentCatalog catalog;
    private readonly PromptLayers layers;
    private readonly IPromptComposer composer;
    private readonly Func<AgentInstance, string?>? stableContext;
    private readonly SubAgentScheduler scheduler;
    private readonly Action? liveRunsChanged;
    private readonly ToolSurface toolSurface;
    private readonly AgentLoop loop;
    private readonly ISessionStore? store;
    private readonly IMediaStore? mediaStore;
    private readonly ISessionMessageOutbox? messageOutbox;
    private readonly SessionMessenger messenger;
    private readonly BackgroundJobTracker backgroundJobs;
    private readonly bool ownsBackgroundJobs;

    private readonly StepReviewLedger? stepLedger;
    private readonly ReviewRunner? reviewRunner;
    private readonly SpawnAgentTool? spawnAgentTool;
    private readonly bool hasReviewPipeline;
    private int liveAutoReviews;

    /// <summary>
    /// The root session this host belongs to, recorded when the root agent is created or resumed: user-driven sessions
    /// start under it, and their start events name it as the parent. One host carries one main session.
    /// </summary>
    private RootSession? rootSession;

    /// <summary>
    /// The root instance itself, kept so a message that arrives outside a turn (a receipt) can join the history the next
    /// turn sends. Null until the root is created or resumed.
    /// </summary>
    private AgentInstance? rootInstance;

    /// <summary>
    /// How many root turns are running on this host right now. A root instance has no <see cref="AgentInstance.Control"/> (only runs of
    /// sub-agents do), so its own <c>IsRunning</c> is always false - this counter is what tells a message aimed at the root whether a
    /// turn is there to take it at a tool-batch boundary or whether it belongs in the history.
    /// </summary>
    private int rootRunning;

    /// <summary>Serializes the "is the root running" decision, idle store append + history add, and root turn start/end.</summary>
    private readonly SemaphoreSlim deliveryGate = new(1, 1);

    /// <summary>Whether <see cref="Dispose"/> already ran; the exchange makes it idempotent.</summary>
    private int disposed;

    public AgentHost(AgentHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Options.Compaction.Validate();
        if (options.BackgroundJobs is { } sharedJobs)
        {
            backgroundJobs = sharedJobs;
            ownsBackgroundJobs = false;
        }
        else
        {
            backgroundJobs = new BackgroundJobTracker(
                options.SessionEvents,
                DeliverBackgroundJobResultAsync,
                options.Store as IBackgroundJobStore,
                options.ToolOutputs,
                options.Options.Budget);
            ownsBackgroundJobs = true;
        }
        this.options = options.Options with
        {
            BackgroundJobFactory = (sessionId, ownerSessionId, agentId) =>
                backgroundJobs.SinkFor(sessionId, ownerSessionId, agentId),
        };
        catalog = new AgentCatalog(options.Agents?.Select(BuiltInAgents.WithFixedReviewerRole));
        layers = options.Layers;
        composer = options.Composer;
        stableContext = options.StableContext;
        store = options.Store;
        mediaStore = options.Store as IMediaStore;
        messageOutbox = options.Store as ISessionMessageOutbox;

        var builtIns = new List<ITool>();
        if (options.IncludeRetrievalTools && options.Store is ISessionSearchStore searchStore)
        {
            builtIns.Add(new SessionSearchTool(options.Store, searchStore));
            builtIns.Add(new SessionReadTool(searchStore));
        }

        StepReviewLedger? stepReviews = null;
        ReviewRunner? runner = null;
        // Whether the agent is offered agent-triggered step reviews, read once: the tool definition is bytes of the cached
        // prefix. A host without the pipeline has no tool either, whatever the preference says.
        var agentReview = options.Reviews is not null && (options.AgentReview?.Invoke() ?? true);
        if (options.Todos is { } todos)
        {
            // One ledger per host: the review pipeline writes a step's verdict into it and the panel reads it back, so both
            // tools must hold the same instance. Without a store it is in memory only, so a restarted host asks for new reviews.
            stepReviews = new StepReviewLedger(options.StepReviewStore);
            stepLedger = stepReviews;
            if (options.ReviewPendingChanged is { } reviewPendingChanged)
            {
                stepReviews.ReviewingChanged += sessionId => reviewPendingChanged(sessionId);
            }
            var todoBudget = options.Options.Budget;
            builtIns.Add(new TodoListTool(todos, todoBudget));
            builtIns.Add(new TodoAddTool(todos));
            builtIns.Add(new TodoUpdateTool(
                todos,
                options.StepCommitter,
                stepReviews,
                (context, step, _) =>
                {
                    RequestAutoStepReview(context, step);
                    return ValueTask.CompletedTask;
                },
                // Read live: SetAgentReview flips the same switch on the spawn tool, and the reminder follows it.
                () => spawnAgentTool?.OffersStepReviews == true));
            builtIns.Add(new TodoPromoteTool(todos));
            builtIns.Add(new TodoRemoveTool(todos, stepReviews, options.StepCommitter));
            builtIns.Add(new TodoWriteTool(todos, options.StepCommitter));
            builtIns.Add(new TodoPlanSummaryTool(todos));
        }

        if (options.QuestionHandler is { } questionHandler)
        {
            builtIns.Add(new AskUserTool(questionHandler));
        }

        scheduler = new SubAgentScheduler(catalog, layers, composer, options.Store, this.options);
        liveRunsChanged = options.LiveRunsChanged;
        if (liveRunsChanged is not null)
        {
            scheduler.LiveRunsChanged += liveRunsChanged;
        }

        // A background child outlives the turn that started it, so its events go to the session that shows it - the same seam
        // every other session event takes - instead of a turn channel that may already be gone.
        scheduler.SessionEvents = options.SessionEvents;
        scheduler.SubAgentCheckpoint = options.SubAgentCheckpoint;
        scheduler.CanMutateWorkspace = instance => CanMutateWorkspace(instance.Definition, instance.Depth);
        scheduler.PromptProfile = (definition, depth) => PromptProfileOf(definition, depth);

        // One runner behind the model's spawn_agent Reviewer kind. The package, the delta base, the ledger rule and the report
        // text live there once. Built here so SpawnAgentTool can hold it: a spawn that names the reviewer kind must run this
        // pipeline, never a bare read-only child whose text nobody would parse.
        if (options.Reviews is { } reviews)
        {
            runner = new ReviewRunner(
                scheduler,
                reviews,
                options.Todos,
                options.ReviewConclusions,
                stepReviews,
                options.ReviewFix,
                options.ReviewFindingWriter,
                options.ReviewGuideWriter,
                options.ReviewCompleted,
                options.ReviewFindings,
                options.AdoptedCommits,
                options.ReviewLock);
            reviewRunner = runner;
        }

        // No pipeline, no runner: a spawned reviewer has nothing to run through and is refused rather than started bare.
        // Agent-triggered step reviews (<c>review.stepId</c>) are a second, independent capability: with them off the Reviewer
        // still reviews any scope the user asks for, and the definition keeps the bytes of a host that never had step reviews.
        hasReviewPipeline = runner is not null;
        spawnAgentTool = new SpawnAgentTool(scheduler, catalog.All, options.SpawnModels, runner, stepReviews: agentReview);
        builtIns.Add(spawnAgentTool);
        builtIns.Add(new SubAgentControlTool(scheduler.ModelControl));

        // The one channel between the sessions of one workspace: its dispatch queues and its receipts. The tool is part of
        // every root's fixed segment (a constant cost in the cached prefix) and answers by itself for a host whose app seam
        // is missing.
        messenger = new SessionMessenger(
            () => Volatile.Read(ref rootSession) is { } root ? new SessionAnchor(root.SessionId, root.WorkingDirectory) : null,
            store,
            options.ToolOutputs,
            options.SessionMessages ?? (static () => null),
            // A receipt the app can no longer take is kept here: the same route a background child's report falls back to, so a
            // delivery answer is never lost just because the window was closing when it arrived.
            AppendSessionMessageAsync);
        builtIns.Add(new MessageSessionTool(messenger));
        builtIns.Add(new CancelTool());
        // A spawned child ends after the turn that started it (spawn_agent never waits), so its report comes back as a reply
        // message to the parent's conversation instead of as that turn's tool result (forge-core "后台子 Agent").
        scheduler.BackgroundReports = DeliverBackgroundReportAsync;

        toolSurface = new ToolSurface(builtIns);
        if (options.ToolSegments is { } segments)
        {
            toolSurface.ReplaceExternal(segments);
        }
        else
        {
            toolSurface.ReplaceExternal(options.Tools);
        }
        if (options.DisabledTools is { } disabledTools)
        {
            toolSurface.SetDisabled(disabledTools);
        }

        loop = new AgentLoop(new AgentLoopServices(
            options.Providers,
            toolSurface,
            options.Policy,
            options.ApprovalHandler,
            options.Store,
            SessionCatalogs.From(options.Store),
            options.ToolOutputs,
            this.options,
            options.CacheDiagnostics,
            options.WorkingTree,
            options.SessionWrites,
            options.ModelFallback,
            options.StableContext,
            options.InstanceProviders));
        scheduler.Runner = loop.RunAsync;
        scheduler.PersistedRunner = loop.RunPersistedAsync;
        scheduler.InstanceEvicted = instance =>
        {
            loop.CancelHeldCompactionForSession(instance.SessionId);
            SubAgentEvicted?.Invoke(instance);
        };
        scheduler.HasOutstandingBackgroundWork = backgroundJobs.HasOutstanding;
        loop.HasOutstandingBackground = sessionId =>
            scheduler.HasOutstandingBackground(sessionId) || backgroundJobs.HasOutstanding(sessionId);
        loop.CompactionMetadata = async (sessionId, ct) =>
        {
            var subagents = await scheduler.CompactionMetadataAsync(sessionId, ct).ConfigureAwait(false);
            var background = backgroundJobs.CompactionMetadata(sessionId);
            if (background is null)
            {
                return subagents.Length > 0 ? subagents : null;
            }

            if (subagents.Length == 0)
            {
                return background;
            }

            return string.Concat(subagents.AsSpan(0, subagents.Length - 1), ",", background.AsSpan(1));
        };
    }

    /// <summary>
    /// Releases the primitives this host owns outright: the loop's approval gate and the messenger's stop gate. It stops
    /// nothing - ending runs is the stop paths' job (<see cref="StopBackgroundChildren"/>, the app's released approval
    /// handler) - and both gates hand themselves over only once the last turn that touches
    /// them has unwound, so a run that is still draining sees what a stopped host shows today: approvals are denied,
    /// deliveries keep their token and finish. Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        if (liveRunsChanged is not null)
        {
            scheduler.LiveRunsChanged -= liveRunsChanged;
        }

        // The loop first: a delivery that is still unwinding on the messenger holds the loop's approval gate while it
        // runs, so the gate it shares with the whole tree is closed before the one only its own workers hold.
        loop.Dispose();
        messenger.Dispose();
        if (ownsBackgroundJobs)
        {
            backgroundJobs.Dispose();
        }
    }

    /// <summary>
    /// The options the host was built with. <see cref="AgentOptions.Compaction"/> there is the initial policy; the one in
    /// force is <see cref="CompactionPolicy"/>.
    /// </summary>
    public AgentOptions Options => options;

    /// <summary>The compaction policy in force for the root and every sub-agent of this host.</summary>
    public CompactionPolicy CompactionPolicy => loop.CurrentCompaction;

    internal Task? BackgroundSummaryTask(string sessionId) => loop.BackgroundSummaryTask(sessionId);

    /// <summary>The scheduled idle timer task for a session, or null; lets tests await its decision deterministically.</summary>
    internal Task? IdleTimerTask(string sessionId) => loop.IdleTimerTask(sessionId);

    /// <summary>
    /// Replaces the compaction policy (auto/background, keep tokens and buffer, and the window/output resolvers). Validated
    /// first: an invalid policy throws and the current one stays. Thread-safe; running loops read it before their next model
    /// request. It changes no request, so the prompt cache is untouched.
    /// </summary>
    public void SetCompactionPolicy(CompactionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        policy.Validate();
        loop.CurrentCompaction = policy;
    }

    /// <summary>
    /// The kind definitions future spawns and resumes resolve. A changed agent default (its model or thinking step) is applied
    /// through <see cref="SetAgentDefinitions"/> so the next spawn runs it without a host rebuild; the tool definitions, which
    /// are bytes of the cached prefix, are not touched by that swap.
    /// </summary>
    public AgentCatalog Catalog => Volatile.Read(ref catalog);

    /// <summary>
    /// Replaces the kind definitions future spawns and resumes resolve. Running instances keep the definition they started
    /// with (a continued conversation keeps its model, like <c>resumeId</c>), and the tool surface is untouched: only the model
    /// a kind runs next is expected to move, so the cached prompt prefix does not change. Called by the app when the settings
    /// page saves an agent default; a spawn reads one whole catalog, never a half-applied set.
    /// </summary>
    public void SetAgentDefinitions(IReadOnlyList<AgentDefinition> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        var replacement = new AgentCatalog(agents.Select(BuiltInAgents.WithFixedReviewerRole));
        Volatile.Write(ref catalog, replacement);
        scheduler.SetCatalog(replacement);
    }

    public SubAgentScheduler SubAgents => scheduler;

    /// <summary>
    /// Rebuilds the sub-agents a previous process left continuable, so a restarted session can hand a task to the child that
    /// already did it instead of starting a fresh one (see <see cref="SubAgentScheduler.RestoreAsync"/>). Called once per
    /// host, before the first turn.
    /// </summary>
    public Task RestoreSubAgentsAsync(string rootSessionId, CancellationToken ct) => scheduler.RestoreAsync(rootSessionId, ct);

    /// <summary>
    /// Loads only the stored sub-agent bookkeeping (id counters and finished markers) without rebuilding idle child
    /// histories: a restart keeps ids collision-free and control answers intact while a child is rebuilt from the store
    /// only when a spawn or resume actually picks it.
    /// </summary>
    public Task RestoreSubAgentIndexAsync(string rootSessionId, CancellationToken ct) => scheduler.RestoreIndexAsync(rootSessionId, ct);

    /// <summary>Control surface over the live sub-agents of this host; the UI stop button uses the same path as the tools.</summary>
    public ISubAgentControl SubAgentControl => scheduler;

    /// <summary>
    /// Releases idle sub-agents beyond <paramref name="keepPerSession"/> most recently finished per owning session when the
    /// process is under memory pressure. A user-driven session and a running child stay, and a dropped child stays
    /// continuable from its stored state: the next <c>spawn_agent</c> or an explicit <c>resumeId</c> rebuilds it on demand.
    /// Returns how many idle instances were dropped.
    /// </summary>
    public int TrimIdleSubAgents(int keepPerSession = 0) => scheduler.TrimIdleModelSubAgents(keepPerSession);

    /// <summary>Whether the scheduler still holds this idle model-owned child for reuse within its window.</summary>
    public bool IsSubAgentResumable(string agentId) => scheduler.IsSubAgentResumable(agentId);

    /// <summary>
    /// Some run of this session's agent tree is still executing, waiting for a run slot, or has not reported back yet. A host
    /// that is about to be replaced asks this first: disposing it closes the approval gate a still-running child would then be
    /// denied by, and the new host's own state (step reviews among it) knows nothing about a run only the old one can finish.
    /// </summary>
    public bool HasLiveSubAgents => scheduler.HasLiveRuns || Volatile.Read(ref liveAutoReviews) > 0;

    public ToolRegistry Tools => toolSurface.Tools;

    /// <summary>
    /// This host's session-to-session mailboxes (forge-core "会话间投递"): the per-target dispatch queues and the reply receipts.
    /// Nothing is authorized per pair - a target only has to be an <c>Active</c> session of the same tree whose name resolves
    /// to it alone.
    /// </summary>
    public SessionMessenger SessionMessaging => messenger;

    /// <summary>
    /// Stops one running tool call of this host's tree - the root's or any sub-agent's, keyed by the agent id and call id of
    /// its <see cref="AgentToolStarted"/> - without stopping the turn: a shell command's process tree is killed, a spawned
    /// child is cancelled, and the model receives an error result saying the user cancelled the call, then continues.
    /// Thread-safe and non-blocking (the cancellation callbacks run on the thread pool). False when no such call is running.
    /// </summary>
    public bool CancelToolCall(string agentId, string callId) =>
        !string.IsNullOrEmpty(agentId) && !string.IsNullOrEmpty(callId) && loop.CancelToolCall(agentId, callId);

    /// <summary>
    /// Host side of <c>spawn_agent</c>: starts a <paramref name="kind"/> sub-agent under <paramref name="root"/> outside a
    /// model turn (automations). The child takes a run slot from the same per-tree pool, gets its own sub-agent session
    /// and reports through <paramref name="sink"/> exactly like a tool-spawned child (<see cref="AgentSubAgentStarted"/>
    /// with the root as parent, then the child's events). Returns the child's final text and its usage for this run.
    /// </summary>
    public async Task<ChildAgentResult> SpawnChildAsync(
        AgentInstance root,
        string kind,
        string task,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(sink);
        var context = new ToolContext(root.SessionId, root.WorkingDirectory, root.Depth);
        // An automation is not the parent conversation: its child is nobody's next task, so it never joins the reuse
        // roster a later spawn_agent picks from.
        var outcome = await scheduler.SpawnAsync(kind, task, null, context, sink, root.Id, ct, reuse: false).ConfigureAwait(false);
        if (scheduler.TryGetInstance(outcome.AgentId, out var child))
        {
            return new ChildAgentResult(child.SessionId, outcome.Text, outcome.IsError, child.Usage);
        }

        return new ChildAgentResult(string.Empty, outcome.Text, outcome.IsError, TokenUsage.Empty);
    }

    /// <summary>
    /// Drops a step's verdict, watermark and in-flight review mark from this host's ledger while keeping its auto-fix round
    /// counts; used when a path-list fallback invalidates the commit-based watermark outside a todo tool call.
    /// </summary>
    public async Task DropStepReviewVerdictAsync(string sessionId, string stepId, CancellationToken ct = default)
    {
        if (stepLedger is null)
        {
            return;
        }

        await stepLedger.EnsureLoadedAsync(sessionId, ct).ConfigureAwait(false);
        stepLedger.DropVerdict(sessionId, stepId);
        await stepLedger.FlushAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes all review state of a step removed from the plan, flushing the ledger write first.</summary>
    public async Task ForgetStepReviewAsync(string sessionId, string stepId, CancellationToken ct = default)
    {
        if (stepLedger is null)
        {
            return;
        }

        stepLedger.Forget(sessionId, stepId);
        await stepLedger.FlushAsync().WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues the host-driven re-review of a step whose completed fix belongs to a delivered auto-fix round. The check runs
    /// off the caller's thread so marking a step done never waits on another review of the same content; while it waits the
    /// host counts as carrying live work.
    /// </summary>
    public void RequestAutoStepReview(ToolContext context, TodoItem step)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(step);
        var root = Volatile.Read(ref rootSession);
        var workingDirectory = string.IsNullOrWhiteSpace(context.WorkingDirectory)
            ? root?.WorkingDirectory
            : context.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(context.SessionId) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return;
        }

        var parentAgentId = string.IsNullOrWhiteSpace(context.AgentId) ? "root" : context.AgentId;
        QueueAutoStepReview(context.SessionId, workingDirectory, step.Id, parentAgentId);
    }

    /// <summary>Host-driven step re-review for a step completed outside a tool call (the plan panel's done toggle).</summary>
    public void RequestAutoStepReview(string sessionId, string workingDirectory, string stepId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        QueueAutoStepReview(sessionId, workingDirectory, stepId, "root");
    }

    internal Task RunAutoStepReviewForTestAsync(string sessionId, string workingDirectory, string stepId, string parentAgentId = "root") =>
        AutoStepReviewAsync(sessionId, workingDirectory, stepId, parentAgentId);

    private void QueueAutoStepReview(string sessionId, string workingDirectory, string stepId, string parentAgentId)
    {
        if (reviewRunner is null || stepLedger is null)
        {
            return;
        }

        Interlocked.Increment(ref liveAutoReviews);
        liveRunsChanged?.Invoke();
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await AutoStepReviewAsync(sessionId, workingDirectory, stepId, parentAgentId).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("review", $"automatic re-review of step '{stepId}' could not be started: {exception.Message}");
                }
                finally
                {
                    Interlocked.Decrement(ref liveAutoReviews);
                    liveRunsChanged?.Invoke();
                }
            },
            CancellationToken.None);
    }

    private async Task AutoStepReviewAsync(string sessionId, string workingDirectory, string stepId, string parentAgentId)
    {
        if (reviewRunner is null || stepLedger is null)
        {
            return;
        }

        while (true)
        {
            await stepLedger.EnsureLoadedAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            if (stepLedger.TryGetReviewPending(sessionId, stepId, out _))
            {
                // A review is already in flight for this step; wait for its pending mark to clear instead of silently
                // dropping the re-review the completed fix just earned, then decide against the verdict it recorded.
                await stepLedger.WaitForReviewPendingClearedAsync(sessionId, stepId, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            var root = Volatile.Read(ref rootSession);
            if (root is null || !string.Equals(root.SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            var step = await reviewRunner
                .FindStepAsync(sessionId, stepId, workingDirectory, CancellationToken.None)
                .ConfigureAwait(false);
            if (step is not { Status: TodoStatus.Done } || !stepLedger.CanAutoRereview(sessionId, step))
            {
                return;
            }

            var context = new ToolContext(sessionId, workingDirectory) { AgentId = parentAgentId, AgentName = "root" };
            var request = ReviewRunner.StepReview(context, parentAgentId, NullEventSink.Instance, step);
            var result = await reviewRunner
                .RunAsync(request with { AllowAutoReuse = false }, CancellationToken.None)
                .ConfigureAwait(false);
            if (result.Status == ReviewRunStatus.Busy)
            {
                // Another review of this step's content is reading right now - a scope review naming this step among its
                // steps, which takes no pending mark of its own. Wait for that content to be released and judge again,
                // instead of dropping a re-review the completed fix earned.
                await reviewRunner
                    .WaitForStepFreeAsync(sessionId, workingDirectory, step, CancellationToken.None)
                    .ConfigureAwait(false);
                continue;
            }

            if (result.Status == ReviewRunStatus.Failed)
            {
                if (stepLedger.TryGetReviewPending(sessionId, stepId, out _))
                {
                    // Another review reserved the step between the check above and this call: wait for it like any other
                    // pending review and evaluate again once its report lands.
                    continue;
                }

                ForgeLog.Warn("review", $"automatic re-review of step '{stepId}' failed: {result.Text}");
            }

            return;
        }
    }

    /// <summary>Step ids of <paramref name="sessionId"/> that currently have a review in flight (the plan row shows "Checking…").</summary>
    public IReadOnlyList<string> ReviewingStepIds(string sessionId) =>
        stepLedger?.ReviewingStepIds(sessionId) ?? [];

    /// <summary>
    /// Reports the background jobs a previous process left running to the resumed root session as restart-cancelled
    /// receipts, then removes their stored rows. A store failure is logged and leaves the row for the next resume; it must
    /// not stop the session from opening.
    /// </summary>
    private async Task RecoverBackgroundJobsAsync(AgentInstance root, string sessionId, CancellationToken ct)
    {
        if (store is not IBackgroundJobStore jobs)
        {
            return;
        }

        IReadOnlyList<BackgroundJobRecord> pending;
        try
        {
            pending = await jobs.ListBackgroundJobsAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("background-job", $"stored background jobs of '{sessionId}' could not be read: {exception.Message}");
            return;
        }

        foreach (var record in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (backgroundJobs.IsLive(record.Id))
            {
                continue;
            }

            var message = BackgroundJobTracker.RecoveredReceipt(record);
            long? seq;
            try
            {
                seq = await jobs.RecoverBackgroundJobAsync(record, message, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                ForgeLog.Warn("background-job", $"restart receipt for '{record.Id}' could not be stored: {exception.Message}");
                continue;
            }

            // A child's job row lands in that child's own history, which the restored child reads; only the root's own
            // jobs are added to the live root here.
            if (seq is { } stored && string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
            {
                root.Add(message, stored);
            }
        }
    }

    /// <summary>
    /// Delivers one message to the session outside a delivery's own turn (forge-core "reply receipt": a receipt that arrived
    /// while the session was idle lands in the transcript as an unread message). It never runs a turn: an idle session gets
    /// the message appended to its history - written to the store and to the live instance's context, so the very next turn
    /// reads it exactly like a message the user typed - and a session that is inside a turn gets it through
    /// <see cref="AgentInstance.Interject(ChatMessage, string?)"/>, which the loop delivers at that turn's next tool-batch
    /// boundary while keeping the message's kind, source and label. The running loop owns the history, so nothing is appended
    /// behind its back.
    /// </summary>
    public async Task AppendSessionMessageAsync(string sessionId, ChatMessage message, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(message);
        await AppendMessageToSessionAsync(sessionId, message, ct).ConfigureAwait(false);
    }

    /// <summary>Appends one message to a stored session, or injects it into the root's running turn; see <see cref="deliveryGate"/>.</summary>
    private async Task AppendMessageToSessionAsync(string sessionId, ChatMessage message, CancellationToken ct)
    {
        await deliveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var root = Volatile.Read(ref rootSession);
            var instance = root is not null && string.Equals(root.SessionId, sessionId, StringComparison.Ordinal)
                ? Volatile.Read(ref rootInstance)
                : null;
            if (mediaStore is not null)
            {
                message = await MessageMedia.ExternalizeAsync(mediaStore, message, ct).ConfigureAwait(false);
            }

            if (instance is not null && Volatile.Read(ref rootRunning) > 0)
            {
                instance.Interject(message);
                return;
            }

            var seq = store is null
                ? 0
                : await store.AppendAsync(sessionId, message, null, ct).ConfigureAwait(false);
            instance?.Add(message, seq);
        }
        finally
        {
            deliveryGate.Release();
        }
    }

    /// <summary>
    /// Delivers one completed background tool job's receipt to its owning session. The app's receipt path takes it
    /// when a view exists; otherwise it lands in the root's memory and the store so the next turn reads it like any
    /// other user message.
    /// </summary>
    public ValueTask DeliverBackgroundJobResultAsync(string sessionId, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return DeliverSyntheticAsync(
            sessionId,
            message,
            null,
            () => DeliverBackgroundJobResultNowAsync(sessionId, message),
            $"job result of session '{sessionId}'");
    }

    private async ValueTask<bool> DeliverBackgroundJobResultNowAsync(string sessionId, ChatMessage message)
    {
        if (await scheduler.TryDeliverSyntheticToChildAsync(sessionId, message).ConfigureAwait(false))
        {
            return true;
        }

        if (await messenger.TryDeliverReceiptAsync(sessionId, message, null).ConfigureAwait(false))
        {
            return true;
        }

        if (messenger.HasEndpoint)
        {
            // The app could not take it right now (its turn is closing or the window is gone): the durable outbox keeps
            // it and the idle/startup flush retries instead of burying it in history with no turn to read it.
            return false;
        }

        await AppendMessageToSessionAsync(sessionId, message, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Delivers one background child's report into the parent's conversation. The app's seam owns the sessions it shows (it puts a
    /// receipt at the next tool-batch boundary of a running turn, or stores and draws it when the tab is idle); a child of the
    /// model's own, which has no tab, is updated here - interjected while it runs, appended to its memory and the store when it is
    /// idle. With no seam at all (a script, a test) the message still lands in the parent's memory and the store, never dropped.
    /// </summary>
    internal async ValueTask DeliverBackgroundReportAsync(BackgroundChildReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var running = backgroundJobs.RunningLines(report.ChildSessionId, report.ParentSessionId);
        var nested = scheduler.RunningBackgroundLines(report.ChildSessionId);
        if (nested.Count > 0)
        {
            var combined = new List<string>(running.Count + nested.Count);
            combined.AddRange(running);
            combined.AddRange(nested);
            running = combined;
        }

        if (running.Count > 0)
        {
            var outstanding = "Background work still running:\n" + string.Join('\n', running);
            report = report with
            {
                Report = string.IsNullOrWhiteSpace(report.Report) ? outstanding : report.Report + "\n\n" + outstanding,
                Running = true,
            };
        }

        var text = await messenger.BuildBackgroundReportAsync(report).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var message = ChatMessage.Synthetic(text, description: report.Kind, source: SyntheticSources.Subagent);
        await DeliverSyntheticAsync(
                report.ParentSessionId,
                message,
                null,
                () => DeliverBackgroundReportNowAsync(report, message),
                $"report of '{report.AgentId}'")
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Enqueues the message first and then attempts immediate delivery under the outbox's process-wide gate, so a concurrent
    /// idle/startup flush cannot pick the same row and deliver it twice. A refused delivery stays queued; a row whose
    /// delete fails after delivery stays marked delivered, so the next flush retries the delete rather than redelivering.
    /// </summary>
    private async ValueTask DeliverSyntheticAsync(
        string sessionId,
        ChatMessage message,
        string? fromSessionId,
        Func<ValueTask<bool>> deliverNow,
        string label)
    {
        if (messageOutbox is null)
        {
            if (!await deliverNow().ConfigureAwait(false))
            {
                await AppendMessageToSessionAsync(sessionId, message, CancellationToken.None).ConfigureAwait(false);
            }

            return;
        }

        using var lease = await SessionMessageOutboxGate.LockAsync(messageOutbox, CancellationToken.None).ConfigureAwait(false);
        var outboxId = await TryEnqueueOutboxAsync(sessionId, message, fromSessionId).ConfigureAwait(false);
        try
        {
            if (await deliverNow().ConfigureAwait(false))
            {
                if (outboxId is not null)
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(messageOutbox, outboxId).ConfigureAwait(false);
                }

                return;
            }

            if (outboxId is null)
            {
                await AppendMessageToSessionAsync(sessionId, message, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (outboxId is null)
            {
                throw;
            }

            // The durable outbox already holds the message; flushPendingMessages retries it after a crash or when the
            // session is idle again.
            ForgeLog.Warn("message-outbox", $"{label} could not be delivered now; it stays queued: {exception.Message}");
        }
    }

    private async ValueTask<bool> DeliverBackgroundReportNowAsync(BackgroundChildReport report, ChatMessage message)
    {
        var root = Volatile.Read(ref rootSession);
        // The host's depth-0 agent is not in the scheduler's instances: its turns are driven by the app's session runtime
        // (the tab's receipt seam), so a report addressed to it routes there. Every other parent is a nested child instance.
        var parentIsRoot = root is not null
            && string.Equals(report.ParentSessionId, root.SessionId, StringComparison.Ordinal);

        // A session the app has a view of: its own receipt path is the complete one (boundary delivery, transcript card, unread).
        if (parentIsRoot)
        {
            if (await messenger.TryDeliverReceiptAsync(report.ParentSessionId, message, null).ConfigureAwait(false))
            {
                return true;
            }

            if (messenger.HasEndpoint)
            {
                // The app was busy closing a turn (or its window is gone): keep the durable outbox row for the idle flush.
                return false;
            }

            await AppendMessageToSessionAsync(report.ParentSessionId, message, CancellationToken.None).ConfigureAwait(false);
            return true;
        }

        // The parent is another sub-agent instance (nested delegation): a running one takes it at its next boundary, an idle one
        // is woken for another round just like a session that went idle with background work.
        if (await scheduler.TryDeliverSyntheticToChildAsync(report.ParentSessionId, message).ConfigureAwait(false))
        {
            return true;
        }

        var parent = scheduler.TryGetInstance(report.ParentAgentId, out var held) ? held : null;
        // A turn is there to take it: delivered at its next tool-batch boundary, exactly like a user's interjection.
        if (parent is not null && parent.IsRunning)
        {
            parent.Interject(message);
            return true;
        }

        // Idle, or an instance this host no longer holds: the next turn - and a reopened session - reads it from history.
        if (mediaStore is not null)
        {
            message = await MessageMedia.ExternalizeAsync(mediaStore, message, CancellationToken.None).ConfigureAwait(false);
        }

        var seq = store is null
            ? 0
            : await store.AppendAsync(report.ParentSessionId, message, null, CancellationToken.None).ConfigureAwait(false);
        parent?.Add(message, seq);
        return true;
    }

    private async ValueTask<string?> TryEnqueueOutboxAsync(string sessionId, ChatMessage message, string? fromSessionId)
    {
        if (messageOutbox is null)
        {
            return null;
        }

        try
        {
            var pending = await messageOutbox.EnqueueAsync(sessionId, message, fromSessionId, CancellationToken.None).ConfigureAwait(false);
            return pending.Id;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("message-outbox", $"a message for session '{sessionId}' could not be queued durably: {exception.Message}");
            return null;
        }
    }

    /// <summary>Replays durable synthetic messages for <paramref name="sessionId"/> (all sessions when null), removing each row only once accepted.</summary>
    public async Task FlushPendingMessagesAsync(string? sessionId = null, CancellationToken ct = default)
    {
        if (messageOutbox is null)
        {
            return;
        }

        using var lease = await SessionMessageOutboxGate.LockAsync(messageOutbox, ct).ConfigureAwait(false);
        IReadOnlyList<PendingSessionMessage> pending;
        try
        {
            pending = sessionId is null
                ? await messageOutbox.ListAllPendingAsync(ct).ConfigureAwait(false)
                : await messageOutbox.ListPendingAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            ForgeLog.Warn("message-outbox", $"pending messages of session '{sessionId ?? "(all)"}' could not be read: {exception.Message}");
            return;
        }

        foreach (var item in pending)
        {
            try
            {
                if (SessionMessageOutboxGate.WasDelivered(messageOutbox, item.Id))
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(messageOutbox, item.Id).ConfigureAwait(false);
                    continue;
                }

                if (store is not null)
                {
                    var session = await store.GetSessionAsync(item.SessionId, ct).ConfigureAwait(false);
                    if (session is not { Status: SessionStatus.Active })
                    {
                        await SessionMessageOutboxGate.TryRemoveAsync(messageOutbox, item.Id, delivered: false).ConfigureAwait(false);
                        continue;
                    }
                }

                if (await scheduler.TryDeliverSyntheticToChildAsync(item.SessionId, item.Message).ConfigureAwait(false))
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(messageOutbox, item.Id).ConfigureAwait(false);
                    continue;
                }

                if (await messenger.TryDeliverReceiptAsync(item.SessionId, item.Message, item.FromSessionId).ConfigureAwait(false))
                {
                    await SessionMessageOutboxGate.TryRemoveAsync(messageOutbox, item.Id).ConfigureAwait(false);
                    continue;
                }

                if (messenger.HasEndpoint)
                {
                    // The endpoint refused it right now: leave the row for the next idle flush or startup.
                    continue;
                }

                await AppendMessageToSessionAsync(item.SessionId, item.Message, CancellationToken.None).ConfigureAwait(false);
                await SessionMessageOutboxGate.TryRemoveAsync(messageOutbox, item.Id).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("message-outbox", $"pending message '{item.Id}' of session '{item.SessionId}' could not be delivered: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// Interjects a message into the root turn only while that turn is actually running. Delivery callers race with the
    /// turn's final inbox read: once the turn has ended, false sends the message down the store/history path instead of
    /// leaving it stranded in an inbox nobody will read again.
    /// </summary>
    public bool TryInterjectRoot(string sessionId, ChatMessage message, string? fromSessionId)
    {
        ArgumentNullException.ThrowIfNull(message);
        deliveryGate.Wait();
        try
        {
            var root = Volatile.Read(ref rootSession);
            var instance = root is not null && string.Equals(root.SessionId, sessionId, StringComparison.Ordinal)
                ? Volatile.Read(ref rootInstance)
                : null;
            if (instance is null || Volatile.Read(ref rootRunning) <= 0)
            {
                return false;
            }

            try
            {
                if (fromSessionId is { Length: > 0 } from)
                {
                    instance.InterjectReply(message, from);
                }
                else
                {
                    instance.Interject(message);
                }

                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        finally
        {
            deliveryGate.Release();
        }
    }

    public Interjection? InterjectRoot(string sessionId, IReadOnlyList<ContentBlock> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        deliveryGate.Wait();
        try
        {
            var root = Volatile.Read(ref rootSession);
            var instance = root is not null && string.Equals(root.SessionId, sessionId, StringComparison.Ordinal)
                ? Volatile.Read(ref rootInstance)
                : null;
            if (instance is null || Volatile.Read(ref rootRunning) <= 0)
            {
                return null;
            }

            try
            {
                return instance.Interject(content);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        finally
        {
            deliveryGate.Release();
        }
    }

    public Interjection? InterjectRoot(string sessionId, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        deliveryGate.Wait();
        try
        {
            var root = Volatile.Read(ref rootSession);
            var instance = root is not null && string.Equals(root.SessionId, sessionId, StringComparison.Ordinal)
                ? Volatile.Read(ref rootInstance)
                : null;
            if (instance is null || Volatile.Read(ref rootRunning) <= 0)
            {
                return null;
            }

            try
            {
                return instance.Interject(message);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
        finally
        {
            deliveryGate.Release();
        }
    }

    /// <summary>
    /// Stops the background children spawned from <paramref name="parentSessionId"/> - every one of them when it is null, which is
    /// what a root's stop means (the whole tree). A background run is not linked to the turn that started it, so this is the walk
    /// that ends it; the host keeps taking background spawns afterwards.
    /// </summary>
    public int StopBackgroundChildren(string? parentSessionId, string? reason = null)
    {
        // The root's stop also cancels queued/in-flight message_session deliveries this host owes, so a stopped session
        // does not later start a delivery turn whose stop token was never fired. Background tool jobs are independent work:
        // the stop button ends the current turn and its sub-agents, never the job panel's jobs.
        return messenger.CancelPending(reason)
               + scheduler.StopBackgroundRuns(parentSessionId, reason);
    }

    /// <summary>Stops background tool jobs in the scope; <paramref name="ownerSessionId"/> null cancels every job.</summary>
    public int StopBackgroundJobs(string? ownerSessionId, string? reason = null) =>
        backgroundJobs.Stop(ownerSessionId, deliver: true);

    /// <summary>
    /// Stops every background child of this host and refuses new ones: the session's runtime is being torn down, so a run that nobody
    /// can stop any more must not start (or keep going). Deliberately does not wait: this is called from a synchronous teardown on the
    /// UI thread, and everything a straggling run still touches - the store the shell owns, the workspace - outlives the runtime. What
    /// the runtime itself owns (the tool router, the approval handlers) is not used by a run that is already stopping, and a report that
    /// arrives after the window is closing is kept by the host itself (the seam refuses it).
    /// </summary>
    public int CloseBackgroundChildren(string? reason = null)
    {
        return backgroundJobs.Stop(null, deliver: false) + scheduler.CloseBackgroundRuns(reason);
    }

    /// <summary>
    /// Replaces the externally supplied tools (the <see cref="AgentHostOptions.Tools"/> part; built-in tools such as
    /// retrieval, the todo tools and the sub-agent tools stay). Thread-safe. Running loops pick the new set up before their next
    /// model request, so a tool approved mid-turn is callable in the same turn; the changed definitions break the prompt
    /// cache once. Same-named external tools never shadow a built-in tool.
    /// </summary>
    public void ReplaceExternalTools(IEnumerable<ITool> tools)
    {
        toolSurface.ReplaceExternal(tools);
        RefreshStableContext();
    }

    /// <summary>Replaces the externally supplied tools, keeping their three segments (see <see cref="ExternalTools"/>).</summary>
    public void ReplaceExternalTools(ExternalTools tools)
    {
        toolSurface.ReplaceExternal(tools);
        RefreshStableContext();
    }

    /// <summary>
    /// Switches the named tools off and every other name back on; a no-op when the set is unchanged, so the prompt cache only
    /// breaks when a switch really moved. Applies to the root and every sub-agent of this host from their next model request.
    /// </summary>
    public void SetDisabledTools(IEnumerable<string> names)
    {
        toolSurface.SetDisabled(names);
        RefreshStableContext();
    }

    /// <summary>
    /// Enables or disables the step-review field (<c>review.stepId</c>) and its description on <c>spawn_agent</c> on a live
    /// host. The tool surface
    /// is republished only when the effective value changes, so the next model request receives the updated definition (and
    /// the prompt fingerprint moves). A host without a review pipeline stays off.
    /// </summary>
    public void SetAgentReview(bool enabled)
    {
        if (spawnAgentTool is null || !hasReviewPipeline)
        {
            return;
        }

        var next = enabled && hasReviewPipeline;
        if (spawnAgentTool.OffersStepReviews == next)
        {
            return;
        }

        spawnAgentTool.SetStepReviews(next);
        toolSurface.RefreshDefinitions();
        RefreshStableContext();
    }

    /// <summary>
    /// Re-applies the root's prompt to the live root instance: first the role's tool-gated guidance blocks
    /// (<see cref="RoleWithGuidance"/>, which depend on the tools the root currently holds), then the host's stable suffix
    /// (the current step-review guidance and MCP instructions). Each step replaces the composed prefix only when the text
    /// changed, so a tool-surface or setting change reaches the next model request while an unchanged surface keeps the
    /// cached bytes.
    /// </summary>
    public void RefreshStableContext()
    {
        if (rootInstance is not { } root)
        {
            return;
        }

        root.SetBasePrompt(ComposePrompt(RoleWithGuidance(root.Definition, root.Depth), root.Definition, root.Depth));
        if (stableContext is not null)
        {
            root.SetStableSuffix(stableContext(root));
        }
    }

    /// <summary>
    /// Replaces the cap on how many agents of this host run at once (the <c>agents</c> settings section, read before every
    /// turn). A raise lets agents that are already queued start at once, a lower cap only stops new ones from starting until
    /// the running tree is back under it: nothing is interrupted, and no request or tool set changes, so the prompt cache
    /// holds. Thread-safe; a no-op when the cap did not move.
    /// </summary>
    /// <returns>Whether the cap moved.</returns>
    public bool SetMaxParallelSubAgents(int limit) => loop.SetMaxParallelSubAgents(limit);

    /// <summary>
    /// The cap in force on how many agents of this host run at once. For diagnostics: the settings page edits the
    /// value, no product code reads it back.
    /// </summary>
    public int MaxParallelSubAgents => loop.MaxParallelSubAgents;

    /// <summary>Every tool registered with this host, disabled ones included: the Core built-ins, then the external tools.</summary>
    public (IReadOnlyList<ITool> BuiltIns, IReadOnlyList<ITool> External) AllTools => (toolSurface.BuiltIns, toolSurface.External);

    /// <summary>
    /// The tool registry one agent of this tree would be sent: its permission policy, model and depth decide what
    /// survives (see <see cref="ToolRegistry.Select"/>). These rules live here only, so a caller that has to *describe*
    /// an agent's tool surface (the resource window) reads the answer the next request will carry, and needs no live
    /// instance - a definition and a depth are enough.
    /// </summary>
    public ToolRegistry SelectTools(AgentDefinition? definition, int depth) =>
        toolSurface.Tools.Select(
            definition?.Permissions,
            definition?.Model ?? options.DefaultModel,
            CanSpawnSubAgent(depth, options.MaxSubAgentDepth),
            depth == 0,
            options.ScriptToolVisible);

    /// <summary>
    /// Whether an agent at <paramref name="depth"/> may delegate: only a session's own top agent does - the root's (depth 0)
    /// within <paramref name="maxSubAgentDepth"/>. A model-spawned child is the bottom of the tree; there are no
    /// grandchildren, and it holds no spawn or control tools. One place computes this, because the resource window and the
    /// request that reaches the model have to agree (see <see cref="AgentLoop"/>).
    /// </summary>
    public static bool CanSpawnSubAgent(int depth, int maxSubAgentDepth) =>
        depth == 0 && depth < maxSubAgentDepth;

    /// <summary>
    /// <c>prefix_fingerprint</c> of what <paramref name="instance"/>'s next request would send ahead of its messages: its
    /// stable system prompt and the tool definitions it sees right now. Equal fingerprints mean the prompt cache of one
    /// session can serve the other; the loop writes the same value back to the session whenever it changes.
    /// </summary>
    public string PrefixFingerprint(AgentInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var registry = SelectTools(instance.Definition, instance.Depth);
        return PromptFingerprint.Compute(instance.Prompt.StablePrefix, registry.Definitions);
    }

    /// <summary>Root agent of a session: no depth limit in practice, every tool its definition allows.</summary>
    public AgentInstance CreateRoot(string sessionId, string workingDirectory, AgentDefinition? definition = null, string id = "root")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var root = NewRoot(id, sessionId, workingDirectory, definition);
        PublishRoot(root);
        return root;
    }

    private AgentInstance NewRoot(string id, string sessionId, string workingDirectory, AgentDefinition? definition)
    {
        var kind = definition ?? new AgentDefinition("Root", "Main coding agent.", string.Empty, options.DefaultModel);
        var directory = Path.GetFullPath(workingDirectory);
        return new AgentInstance(
            id,
            kind,
            sessionId,
            directory,
            0,
            ComposePrompt(RoleWithGuidance(kind, 0), kind, 0))
        {
            OwningSession = sessionId,
        };
    }

    private void PublishRoot(AgentInstance root)
    {
        // The host now knows its main session: a user-driven child session is started under this one, and the scheduler scopes
        // its reuse pool to the trees this id is the top of.
        Volatile.Write(ref rootSession, new RootSession(root.SessionId, root.WorkingDirectory));
        Volatile.Write(ref rootInstance, root);
        scheduler.RootSessionId = root.SessionId;
        scheduler.RootAgentId = root.Id;
    }

    public bool IsRootReusable(AgentInstance candidate) =>
        ReferenceEquals(Volatile.Read(ref rootInstance), candidate) && candidate.CompactionsSettled;

    public AgentInstance CreateRoot(string sessionId, string workingDirectory, string kind, string id = "root")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return CreateRoot(sessionId, workingDirectory, Catalog.Get(kind), id);
    }

    /// <summary>The prompt of one agent of this tree: the host's layers and role, through the host's own composer.</summary>
    private ComposedPrompt ComposePrompt(string? role, AgentDefinition definition, int depth) =>
        composer.Compose(new PromptInput(layers, role, PromptProfileOf(definition, depth)));

    /// <summary>The prompt profile one agent of this tree runs with, classified from the effective tools it is offered at its depth.</summary>
    internal PromptProfile PromptProfileOf(AgentDefinition? definition, int depth)
    {
        var selected = SelectTools(definition, depth);
        return PromptProfiles.Of(selected.Tools, selected.Scripted);
    }

    /// <summary>
    /// Appends the root-only guidance blocks to the role of a root: <see cref="BuiltInPrompts.Delegation"/> while
    /// <c>spawn_agent</c> is in its selected tools, and <see cref="SemanticGuidance.Prompt"/> while it holds any
    /// code-intelligence tool (a workspace with a language server). Model-spawned sub-agents never receive them: they cannot
    /// delegate, and the built-in kinds already route semantic questions in their own prompt.
    /// </summary>
    private string? RoleWithGuidance(AgentDefinition kind, int depth)
    {
        var role = kind.Prompt;
        if (depth != 0)
        {
            return role;
        }

        var selected = SelectTools(kind, depth);
        var blocks = new List<string>(2);
        if (selected.TryGet(SpawnAgentTool.Name, out _))
        {
            blocks.Add(BuiltInPrompts.Delegation);
        }

        if (HasAnyCodeTool(selected))
        {
            blocks.Add(SemanticGuidance.Prompt);
        }

        if (blocks.Count == 0)
        {
            return role;
        }

        var guidance = string.Join("\n\n", blocks);
        return string.IsNullOrWhiteSpace(role) ? guidance : role + "\n\n" + guidance;
    }

    private static bool HasAnyCodeTool(ToolRegistry selected)
    {
        foreach (var name in CodeToolNames.All)
        {
            if (selected.TryGet(name, out _))
            {
                return true;
            }
        }

        return false;
    }

    private bool CanMutateWorkspace(AgentDefinition? definition, int depth)
    {
        // The same classification as the prompt profile (holding shell or the cancel/subagent handles is no workspace
        // capability), so a read-only child never disagrees with the tools it is sent.
        var selected = SelectTools(definition, depth);
        return PromptProfiles.Of(selected.Tools, selected.Scripted) == PromptProfile.Coding;
    }

    /// <summary>
    /// Root agent of a stored session, with its history rebuilt from the store the way the compactor leaves it
    /// (summary view plus the unsummarized tail), so a conversation continues with its context after a restart.
    /// A session created with full inheritance starts with its ancestors' context cut at their inheritance points.
    /// </summary>
    public async Task<AgentInstance> ResumeRootAsync(
        string sessionId,
        string workingDirectory,
        CancellationToken ct,
        AgentDefinition? definition = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        var root = NewRoot("root", sessionId, workingDirectory, definition);
        if (store is not { } sessionStore)
        {
            PublishRoot(root);
            return root;
        }

        // Messages may arrive for this session while its history and recovered receipts are being loaded: hold the
        // delivery gate until the loaded root is published, so no append lands only in the store behind the live history.
        await deliveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var loaded = await SessionHistory.LoadForResumeAsync(
                    sessionStore,
                    sessionId,
                    root.Definition.Model,
                    ct,
                    options.CredentialId?.Invoke(root.Definition.Model))
                .ConfigureAwait(false);
            root.ReplaceHistory(loaded.History, loaded.State);
            root.CompactionsSettled = loaded.CompactionsSettled;
            await RecoverBackgroundJobsAsync(root, sessionId, ct).ConfigureAwait(false);
            PublishRoot(root);
        }
        finally
        {
            deliveryGate.Release();
        }

        return root;
    }

    /// <summary>
    /// Manual compaction of <paramref name="instance"/> (the <c>/compact</c> command): ignores the automatic-compaction
    /// switch and summarizes everything but the newest kept tail into a checkpoint. Routes through the idempotent manual
    /// admission path, so it also merges with a pending compaction and never waits out a running turn on the root gate.
    /// Null when nothing could be compacted; <see cref="AgentCompactionStarted"/>, <see cref="AgentCompactionDelta"/> and
    /// <see cref="AgentCompactionEnded"/> are reported through <paramref name="sink"/>, and
    /// <see cref="CompactionFailedException"/> is thrown when no usable summary came back.
    /// </summary>
    public async Task<CompactionResult?> CompactAsync(AgentInstance instance, IAgentEventSink? sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var request = await loop
            .RequestManualCompactionAsync(instance, sink ?? NullEventSink.Instance, inputId: null, delivery: "steer", ct)
            .ConfigureAwait(false);
        ManualCompactionOutcome outcome;
        try
        {
            outcome = await request.Completion.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation is honored while the caller waits, except when the durable row already committed: the loop
            // has applied that checkpoint and the caller receives its outcome instead of losing a committed result. The
            // row may have been re-sequenced at the execution boundary, so the request id is the stable identity.
            if (!await CompactionCommittedAsync(instance.SessionId, request.Id).ConfigureAwait(false))
            {
                throw;
            }

            outcome = await request.Completion.ConfigureAwait(false);
        }

        if (outcome.Status == CompactionStatus.Failed)
        {
            throw new CompactionFailedException(outcome.Error ?? "Compaction failed", errorType: outcome.ErrorType);
        }

        return outcome.Result;
    }

    private async Task<bool> CompactionCommittedAsync(string sessionId, string inputId)
    {
        if (store is not { } sessionStore)
        {
            return false;
        }

        try
        {
            return await sessionStore.FindCompactionByInputIdAsync(inputId, CancellationToken.None).ConfigureAwait(false)
                       is { Status: CompactionStatus.Completed } record
                   && string.Equals(record.SessionId, sessionId, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("agent.compaction", $"could not check committed row {inputId} of session {sessionId}: {exception.Message}");
        }

        return false;
    }

    private sealed class NullEventSink : IAgentEventSink
    {
        public static readonly NullEventSink Instance = new();

        public void Emit(AgentEvent value)
        {
        }
    }

    /// <summary>
    /// Admits one manual compaction request idempotently. An existing input id returns its original row, another
    /// pending compaction for the same session returns that pending item, and an id owned elsewhere is a conflict.
    /// The request runs between model steps of a running turn, or immediately when the session is idle.
    /// </summary>
    public Task<ManualCompactionRequest> RequestCompactionAsync(
        AgentInstance instance,
        IAgentEventSink sink,
        string? inputId = null,
        string? delivery = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(sink);
        return loop.RequestManualCompactionAsync(instance, sink, inputId, delivery, ct);
    }

    /// <summary>
    /// Runs one user turn of <paramref name="root"/> and yields every event of the root and of the
    /// sub-agents it spawns. Abandoning the enumeration cancels the run; failures arrive as
    /// <see cref="AgentFailed"/>, cancellation just ends the stream.
    /// </summary>
    public IAsyncEnumerable<AgentEvent> RunAsync(
        AgentInstance root,
        string userText,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(userText);
        return RunAsync(root, ChatMessage.User(userText), ct);
    }

    /// <summary>
    /// Runs one user turn whose message is already built (text plus attached images); otherwise the same as the text
    /// overload.
    /// </summary>
    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentInstance root,
        ChatMessage userMessage,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(userMessage);
        if (mediaStore is not null && MessageMedia.HasInlineMedia(userMessage.Content))
        {
            userMessage = await MessageMedia.ExternalizeAsync(mediaStore, userMessage, ct).ConfigureAwait(false);
        }

        await foreach (var value in StreamAsync(
                           root.Id,
                           root.Definition.Model,
                           (sink, token) => loop.RunAsync(root, userMessage, sink, token),
                           ct,
                           countsAsRoot: true).ConfigureAwait(false))
        {
            yield return value;
        }

        // A host with no app behind it has nobody to hand leftover interjections to, so they are persisted here. With the app
        // endpoint, typed interjections are the composer queue's own and the synthetic reports/receipts that landed after the
        // turn's last inbox read go to the durable outbox, which the window flushes once the turn reads idle.
        if (messenger.HasEndpoint)
        {
            await PersistSyntheticRootLeftoversAsync(root).ConfigureAwait(false);
        }
        else
        {
            await scheduler.PersistLeftoverInterjectionsAsync(root).ConfigureAwait(false);
        }
    }

    private async ValueTask PersistSyntheticRootLeftoversAsync(AgentInstance root)
    {
        var leftovers = root.TakeInterjections();
        if (leftovers.Count == 0)
        {
            return;
        }

        for (var index = 0; index < leftovers.Count; index++)
        {
            var item = leftovers[index];
            if (item.Kind != MessageKind.Synthetic)
            {
                // Typed user interjections belong to the window's composer queue, which turns an undelivered one back
                // into the next queued prompt; keeping the host's copy too would submit it twice.
                continue;
            }

            var message = item.ToMessage();
            if (messageOutbox is not null)
            {
                try
                {
                    await messageOutbox.EnqueueAsync(root.SessionId, message, item.FromSessionId, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn("message-outbox", $"leftover report of '{root.SessionId}' could not be queued durably: {exception.Message}");
                }
            }

            try
            {
                await AppendMessageToSessionAsync(root.SessionId, message, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("message-outbox", $"leftover report of '{root.SessionId}' could not be stored: {exception.Message}");
                root.Interject(message, item.FromSessionId);
            }
        }
    }

    /// <summary>
    /// One run's events as a stream: <paramref name="body"/> runs off the caller's thread into a sink that feeds the channel,
    /// failures arrive as <see cref="AgentFailed"/> (with the account's windows when a provider rejected the request), and
    /// abandoning the enumeration cancels the run. Shared by the root, user-session and any other run of this host.
    /// </summary>
    private async IAsyncEnumerable<AgentEvent> StreamAsync(
        string agentId,
        ModelSettings model,
        Func<IAgentEventSink, CancellationToken, Task> body,
        [EnumeratorCancellation] CancellationToken ct,
        bool countsAsRoot = false)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        var sink = new ChannelEventSink(channel.Writer);
        var token = cancellation.Token;
        var run = Task.Run(
            async () =>
            {
                if (countsAsRoot)
                {
                    await deliveryGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        Interlocked.Increment(ref rootRunning);
                    }
                    finally
                    {
                        deliveryGate.Release();
                    }
                }

                try
                {
                    await body(sink, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    // A rejected request still carries the account's windows; report them before the failure so the shell
                    // shows what is actually exhausted instead of only that something failed.
                    if (exception is ProviderException { RateLimit: { } rateLimit })
                    {
                        sink.Emit(new AgentRateLimitUpdated(agentId, rateLimit));
                    }

                    if (exception is ProviderException provider
                        && ProviderQuota.Classify(provider, model, DateTimeOffset.UtcNow) is { } quota)
                    {
                        sink.Emit(new AgentQuotaExhausted(agentId, quota));
                    }

                    sink.Emit(new AgentFailed(agentId, exception.Message));
                }
                finally
                {
                    if (countsAsRoot)
                    {
                        await deliveryGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            Interlocked.Decrement(ref rootRunning);
                        }
                        finally
                        {
                            deliveryGate.Release();
                        }
                    }

                    channel.Writer.TryComplete();
                }
            },
            CancellationToken.None);

        try
        {
            await foreach (var value in channel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                yield return value;
            }
        }
        finally
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            channel.Writer.TryComplete();
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>The main session this host was built for; see <see cref="rootSession"/>.</summary>
    private sealed record RootSession(string SessionId, string WorkingDirectory);
}
