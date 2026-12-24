using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Automations;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>Why the turn-start check refused a turn; <see cref="None"/> lets it start.</summary>
internal enum TurnRejection
{
    None,

    /// <summary>The store no longer has the session as active: it was taken over (or archived) elsewhere.</summary>
    TakenOver,

    /// <summary>The store has the session as removed (<see cref="SessionStatus.Deleted"/>) or no longer has it at all.</summary>
    Removed,

    /// <summary>The session's workspace has a merge in progress (<c>MERGE_HEAD</c>).</summary>
    MergeConflict,

    /// <summary>The session's workspace is in the "operation in progress" state (a merge back / sync is running in it).</summary>
    WorkspaceOperating,
}

/// <summary>
/// One open main session: its transcript, its sub-agent tabs, the turn loop and the turn checkpoints. All agent events
/// are routed by <see cref="AgentEvent.AgentId"/>, so a child's text never reaches the parent's bubble.
/// <para>This is the long-lived owner of everything the session shows, so it is also the one subscriber of
/// <see cref="Loc.LanguageChanged"/>: the cards, tool rows, notices and sub-agent labels re-derive their texts when the
/// language changes and are told to re-raise them from here, and the subscription ends with <see cref="Dispose"/>.</para>
/// </summary>
internal sealed partial class SessionWorkspaceViewModel : NotifyingObject, IDisposable, IAutomationSession, IAgentMessageHost
{
    /// <summary>How much text of a child agent is parked while its start event is still in flight.</summary>
    private const int EarlyDeltaLimit = 8192;

    /// <summary>Null for a read-only view (a non-active session, or one that was taken over): no turn can start.</summary>
    private SessionRuntime? runtime;
    private readonly TurnCheckpointService? checkpoints;
    private readonly ISessionStore? store;
    private readonly ProviderServices providers;
    private readonly Action<SubAgentViewModel>? subAgentOpened;
    private readonly Action? openSession;
    private readonly string providerModel;
    private readonly Action<string>? saveAsInstruction;

    /// <summary>The live preferences this session reads values from (the inspector's line limit); null lists the defaults.</summary>
    private readonly AppPreferences? appPreferences;
    private readonly ObservableCollection<SubAgentViewModel> subAgents = [];
    private readonly ConcurrentDictionary<string, SubAgentViewModel> subAgentById = new(StringComparer.Ordinal);

    /// <summary>
    /// Ids of the children <see cref="LaunchChildAsync"/> started outside a turn (the CI chain's Scout, a prompt automation).
    /// Written from the launching thread before the start event reaches the UI, read when the row is created.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> automationChildIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TokenUsage> agentUsage = new(StringComparer.Ordinal);

    /// <summary>
    /// What each agent's readings (the strip, or a child's tab) have been told so far. Every observation of an instance's
    /// cumulative counters moves them by the difference — <c>AgentContextMeasured.Usage</c> after each request, the turn's
    /// completion, a run's remainder — so the numbers follow a turn as it spends instead of jumping at its end. Kept apart
    /// from <see cref="agentUsage"/> because the cards take their amount at the turn's end and neither side may consume the
    /// other's number.
    /// </summary>
    private readonly Dictionary<string, TokenUsage> liveUsage = new(StringComparer.Ordinal);

    /// <summary>
    /// The same per-agent accumulation for the model's streaming time, kept beside <see cref="agentUsage"/> and updated at
    /// the same moment: an <c>AgentTurnCompleted</c> carries the instance's cumulative stream time, so the difference to the
    /// previous event of that agent is what its card adds (see <see cref="AddTurnUsage"/>). Written and read on the UI
    /// thread only, like the token dictionary; cleared where that one is cleared.
    /// </summary>
    private readonly Dictionary<string, TimeSpan> agentStream = new(StringComparer.Ordinal);
    private readonly ObservableCollection<SubAgentViewModel> finished = [];
    private readonly FinishedSubAgentsViewModel finishedMenu = new();
    /// <summary>Set when a live view turns read-only; queued background-job events after that must not revive live rows.</summary>
    private bool backgroundJobsClosed;

    private readonly ObservableCollection<BackgroundJobViewModel> backgroundJobs = [];
    private readonly Dictionary<string, BackgroundJobViewModel> backgroundJobsById = new(StringComparer.Ordinal);
    private readonly Dictionary<(string AgentId, string CallId), BackgroundJobViewModel> backgroundJobLinks = new();
    private long backgroundJobSequence;
    private readonly BackgroundJobsPanelViewModel backgroundJobsPanel;
    private readonly FrameCoalescer<AgentEvent> coalescer;

    /// <summary>Text of a child agent that arrived before its <c>AgentSubAgentStarted</c> reached the dispatcher.</summary>
    private readonly ConcurrentDictionary<string, StringBuilder> earlyDeltas = new(StringComparer.Ordinal);

    /// <summary>Reasoning of a child agent parked for the same reason as <see cref="earlyDeltas"/>.</summary>
    private readonly ConcurrentDictionary<string, StringBuilder> earlyThinking = new(StringComparer.Ordinal);
    private readonly ObservableCollection<QueuedMessageViewModel> queued = [];
    private string draft = string.Empty;
    private bool isRunning;

    /// <summary>The message a redirect sends once the cancelled turn has wound down.</summary>
    private ComposerPrompt? redirectText;

    /// <summary>Set by Stop: the queue waits until the user sends again.</summary>
    private bool queuePaused;
    private readonly ConditionalWeakTable<QueuedMessageViewModel, Action> reviewWithdrawn = new();


    /// <summary>The root agent is rebuilt for the next turn, so its accumulated usage starts again from zero.</summary>
    private bool rootRebuilt;
    private bool subAgentsCollapsed;
    private bool subAgentRegionOpen;
    private readonly SemaphoreSlim turnGate = new(1, 1);
    private CancellationTokenSource? turn;
    private int turnNumber;
    private bool turnExecuting;
    private TaskCompletionSource? turnIdle;

    /// <summary>Next-turn actions posted to the dispatcher whose turn has not started yet; a session that owes one is not quiescent.</summary>
    private int scheduledNext;

    /// <summary>What the last quiescence check read; <see cref="BecameQuiescent"/> is the false → true edge only.</summary>
    private bool wasQuiescent = true;

    private bool stopPending;
    private int stopAttempt;
    private CancellationTokenSource? stopTimeout;
    private TurnCardViewModel? stoppingCard;

    /// <summary>Set by an explicit Stop when the stopped turn may be handed back to the composer.</summary>
    private bool takeBackRequested;

    /// <summary>Set on the event thread when the root's stopped turn produced a tool call, reply text, compaction or interjection.</summary>
    private volatile bool turnSawAnswer;

    /// <summary>The seq the root's turn-opening user message was stored under, written on the event thread.</summary>
    private long turnUserMessageSeq;

    /// <summary>How long a pressed Stop waits for the running turn to confirm its end before the run shows again.</summary>
    internal TimeSpan StopConfirmTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The full-prefix rewrites of this session inside the last hour, and whether the user was already told.</summary>
    private readonly List<(DateTimeOffset At, int Tokens)> cacheRewrites = [];
    private bool cacheRewriteNotified;
    private const int CacheRewriteNoticeThreshold = 3;
    private DateTimeOffset turnStartedAt;

    /// <summary>
    /// The app's turn-metrics writer, reached through <see cref="ISessionInstrumentSources"/> (the shell's one app-level
    /// service block); null for a view built without one, which then records nothing.
    /// </summary>
    private readonly TurnMetricsRecorder? metricsRecorder;

    /// <summary>Tool calls of each live sub-agent's current turn, counted on the dispatcher where the events are ordered;
    /// exchanged into that turn's metrics row when the turn completes.</summary>
    private readonly ConcurrentDictionary<string, int> subAgentToolCalls = new();

    /// <summary>The card each live sub-agent's last completed turn closed: the run-end flush may still owe it usage.</summary>
    private readonly ConcurrentDictionary<string, TurnCardViewModel> subAgentLastCards = new();

    /// <summary>
    /// Each run's two usage baselines, as the instance counter stood when the run's <c>AgentSubAgentStarted</c> arrived: the
    /// cards' (<c>Card</c>, written only at turn completions) and the reading's (<c>Live</c>, moved by every observation). Both
    /// are needed because each run's remainder - what <c>AgentSubAgentFinished.Usage</c> carries, itself a per-run difference
    /// Core took - is measured against the ledger that will receive it; a resumed child keeps its entries across runs.
    /// </summary>
    private readonly ConcurrentDictionary<string, (TokenUsage Card, TokenUsage Live)> subAgentRunStart = new();

    /// <summary>
    /// The session's sources, kept for the replay seeding only: the metrics table the dividers seed from and the model
    /// metadata the cost line prices with. Live turns never read through it.
    /// </summary>
    private readonly ISessionInstrumentSources instrumentSources;

    /// <summary>Session catalog for persisting the selected model and agent kind; null in a standalone view.</summary>
    private readonly ISessionCatalog? catalog;

    /// <summary>The ui_state store for the composer draft; null in a standalone view or test that does not persist drafts.</summary>
    private readonly IUiStateStore? uiState;

    /// <summary>The selection waiting to be written with the session it belongs to, and whether a writer is already draining it.</summary>
    private readonly Lock selectionGate = new();
    private (ModelSettings Model, string? AgentKind, string SessionId)? pendingSelection;
    private bool savingSelection;
    private bool restoringComposer = true;
    private bool restoringDraft;
    private Task? selectionSave;
    private DispatcherTimer? draftSaveTimer;
    private (string Key, string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions)? pendingDraft;
    private bool savingDraft;
    private Task? draftSave;
    private readonly Lock draftSaveGate = new();

    /// <summary>How long a closing tab waits for its last selection write: one upsert on the store's writer, like the layout save at shutdown.</summary>
    private static readonly TimeSpan SelectionFlushTimeout = TimeSpan.FromSeconds(2);

    private const int DraftStateVersion = 1;
    private static readonly TimeSpan DraftSaveDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DraftFlushTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// <summary>Tool calls the root agent started during this turn; incremented on the event thread, reset when the turn
    /// begins. Counted there — not in TrackTool — so a Background flush landing after the turn's finally cannot miss a
    /// call.</summary>
    private int turnToolCalls;

    /// <summary>Characters of tool result text the root agent's calls returned this turn: what entered the conversation.
    /// Kept apart from <see cref="turnToolCalls"/> because the two answer different questions — a turn with two calls that
    /// returned 30,000 bytes each cost far more context than five that returned 200 — and because shaping in the file
    /// tools is judged on bytes, not on call counts.</summary>
    private long turnResultBytes;

    /// <summary>This turn's <c>run_code</c> calls. The point of the count is the ratio to <see cref="turnToolCalls"/>: a
    /// session that investigates with scripts and one that investigates with typed calls look identical in a total.</summary>
    private int turnScriptCalls;

    /// <summary>The tool calls this turn's scripts made. With scripts doing the work, <see cref="turnToolCalls"/> counts
    /// the scripts, not the reads and edits inside them; this is the other half of the same total.</summary>
    private int turnInnerCalls;

    /// <summary>Results the loop moved into a retained file this turn, and the bytes it moved. Together with
    /// <see cref="turnResultBytes"/> (what stayed inline) this is the only per-turn measurement of the problem the per-turn
    /// output budget exists for - the session totals in the usage popover cannot say whether one turn carried the weight.</summary>
    private int turnSpillCalls;

    private long turnSpilledBytes;

    /// <summary>This turn's <c>session_read</c> calls by the root agent, failed ones included: the retrieval counter beside the
    /// spill numbers, telling how often the model had to go back to older stored messages.</summary>
    private int turnHistoryReads;

    /// <summary>This turn's <c>session_search</c> calls by the root agent: one count, because search is the step before
    /// reading a message back.</summary>
    private int turnSearchReads;

    /// <summary>
    /// Executed tool calls of this session's tree by tool name: top-level calls and the calls a <c>run_code</c> script made
    /// inside it. Seeded once from the session's stored tally when the history loads and kept current from the event funnel
    /// (the same events the store's tally is written from, so a reopened tab shows what the live one counted). The figure is
    /// the session's, not an agent scope's - the resources window labels it as such rather than splitting it by guesswork.
    /// </summary>
    private readonly ConcurrentDictionary<string, int> toolCallsByName = new(StringComparer.Ordinal);


    /// <summary>The card of the turn now running (or just ended). The root's usage lands on the card the turn used, not on
    /// whatever <c>Transcript.Current</c> happens to be when the coalescer's Background flush arrives — a quick next
    /// message would otherwise hand the previous turn's tokens to the new card.</summary>
    private TurnCardViewModel? turnCard;

    /// <summary>The live compaction row of each agent, while a compaction is running; UI thread only.</summary>
    private readonly Dictionary<string, CompactionViewModel> activeCompactions = new(StringComparer.Ordinal);
    private readonly HashSet<CompactionViewModel> pendingCompactionViews = [];

    /// <summary>
    /// What this turn's message owes the sessions the user pointed at with the <c>@</c> picker: the note the model gets, the
    /// marks a delivery leaves on the bubble and, at the turn's end, the targets nothing was sent to. Null for a turn whose
    /// message pointed at nothing; replaced (and cleared) per turn.
    /// </summary>
    private MentionDelivery? mentionDelivery;

    private bool disposed;

    /// <summary>The thread the session was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <summary>The shell's notification entry; null (a standalone session) means the session says nothing outside its own transcript.</summary>
    private readonly INotifications? notifications;

    /// <summary>Set while the turn-start check reads the store, so a second send cannot slip in before the turn starts.</summary>
    private bool gating;

    // Automation turns (see RunAutomationTurnAsync): set only on the UI thread.
    private volatile bool automationTurn;

    /// <summary>
    /// The wake-up a delivery waiting for this tab holds (see <see cref="IdleSignal"/>); null while nobody waits. Created on
    /// demand, completed by <see cref="PulseIdle"/>. UI thread only.
    /// </summary>
    private TaskCompletionSource? idleSignal;

    /// <summary>
    /// The model an automation's own turn runs on when its agent overrides the composer's pick, and null otherwise: the turn
    /// card and its metrics row both name the model and the reasoning step that actually ran, not the chip the user left behind.
    /// </summary>
    private ModelSettings? automationModel;

    /// <summary>
    /// The model the turn now running (or just ended) was started with. Stamped on the card and written into its metrics row, so
    /// a chip change in the middle of a turn cannot relabel the turn it did not run.
    /// </summary>
    private ModelSettings turnModel = new(string.Empty);

    // Root failure of the running turn as the worker thread saw it: the coalesced UI copy can land after the turn's await.
    private volatile string? turnRootFailure;

    /// <summary>
    /// How many attempts of this turn were sent again, and how long those waits added up to. Counted on the worker thread as
    /// the retry events arrive (the coalesced UI copy can land after the turn's await), so the failure the turn ends with can
    /// say how much of the ladder was spent instead of looking like a request that failed at once.
    /// </summary>
    private int turnRetries;
    private long turnRetryWaitMs;

    private bool turnRan;
    private volatile ProviderQuotaExhausted? turnRootQuota;
    private string? automationBanner;
    private Action? cancelAutomation;
    private RelayCommand? cancelAutomationCommand;
    private long lastActivityTicks = DateTimeOffset.UtcNow.UtcTicks;

    // ---------------------------------------------------------------- automatic continue after an overloaded endpoint

    /// <summary>
    /// How many rounds of an automatic continue this failure chain has already spent. Reset by a turn that ends without the
    /// root failing, so the budget belongs to one episode of overload rather than to the session's lifetime.
    /// </summary>
    private int autoResumeRounds;
    private CancellationTokenSource? autoResumePending;

    /// <summary>
    /// What the last retried attempt of the running turn failed with. An overloaded endpoint and a per-minute limit both come
    /// back in about a minute, so those two earn the automatic continue; a 429 that was never retried (a spent window, a delay
    /// longer than one request may sleep) leaves this null, and the footnote's buttons or the quota flow own it instead.
    /// </summary>
    private RetryReason? turnRetryReason;

    /// <summary>
    /// How many times one failure chain may be continued by itself. Three rounds span about three minutes, which is the scale
    /// an overload that outlives the whole retry ladder works on; past it the footnote's buttons are the honest answer.
    /// </summary>
    private const int MaxAutoResumeRounds = 3;

    /// <summary>
    /// How long a failed turn waits before continuing on its own. A settable field rather than a constant because it is the one
    /// part of this feature a test cannot spend: a deterministic case drives the round with zero delay instead of sleeping.
    /// </summary>
    internal TimeSpan AutoResumeDelay { get; set; } = TimeSpan.FromSeconds(60);
    private int runningTools;
    private bool automationRejected;
    private string? rootFailure;
    private LocText? lastTurnError;
    private bool isReadOnlyView;
    private Task? historyLoad;
    private bool historyLoaded;
    private bool historySeeded;
    private bool subAgentsRestored;
    private LocText providerMissingNotice;
    private bool isHistoryLoading;
    private long historyBeforeSeq = long.MaxValue;
    /// <summary>Turns the store holds above the oldest loaded round: the count the next page is numbered from.</summary>
    private long historyTurnsBefore;
    /// <summary>Pages currently replayed into the transcript (the initial newest page counts as one).</summary>
    private int historyPagesLoaded;
    /// <summary>Bumped when the replayed history is dropped; an older-page read that started before it must not prepend.</summary>
    private int historyGeneration;
    /// <summary>The metrics rows read when the tab opened; older pages reuse them instead of re-reading the table.</summary>
    private IReadOnlyList<TurnMetric> historyMetrics = [];
    private bool hasOlderHistory;
    private bool loadingOlderHistory;
    private bool olderLoadFailed;
    private bool isHandingOver;
    private AsyncRelayCommand? compactCommand;
    private bool unread;

    /// <summary>Whether a response arrived while this session was not on screen; the tab and tree row show a mark.</summary>
    public bool HasUnread
    {
        get => unread;
        internal set
        {
            if (unread == value)
            {
                return;
            }

            unread = value;
            OnPropertyChanged(nameof(HasUnread));
            OnPropertyChanged(nameof(TabTitle));
            TabTitleChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The session is on screen again: the unread mark goes.</summary>
    internal void MarkSeen()
    {
        HasUnread = false;
    }

    /// <summary>Applies a title written elsewhere with its source, without echoing it back to the tree.</summary>
    internal void ApplyStoredTitle(string title, string? titleSource)
    {
        Info = Info with { Title = title, TitleSource = titleSource ?? Info.TitleSource };
        if (titleSource is not null)
        {
            runtime?.NoteNamed(titleSource, title);
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(TabTitle));
        TabTitleChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <param name="runtime">The live runtime, or <see langword="null"/> for a read-only view of a session that is not
    /// <see cref="SessionStatus.Active"/>: the transcript is replayed from the store and nothing can be sent.</param>
    /// <param name="preferences">The live preferences the composer filters hidden models with and the inspector reads its
    /// output-tail limit from; <see langword="null"/> (a standalone view) lists every model and uses the defaults.</param>
    /// <param name="openInspector">Opens the resource window for this session (the strip's resource button);
    /// <see langword="null"/> (a standalone view) leaves the button disabled instead of offering a dead entry.</param>
    /// <param name="openSession">Brings this session's own tab to the front; the sub-agent breadcrumb's way back to its
    /// parent, and <see langword="null"/> hides that action.</param>
    public SessionWorkspaceViewModel(
        SessionInfo session,
        SessionRuntime? runtime,
        TurnCheckpointService? checkpoints,
        ISessionStore? store,
        ProviderServices providers,
        Action<SubAgentViewModel>? subAgentOpened = null,
        ComposerPreferences? composerPreferences = null,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? fileSource = null,
        Func<IReadOnlyList<SlashEntry>>? skillSource = null,
        ISessionInstrumentSources? instrumentSources = null,
        INotifications? notifications = null,
        AppPreferences? preferences = null,
        Action? openInspector = null,
        Action? openSession = null,
        Func<IReadOnlyList<SessionMentionTarget>>? sessionMentions = null,
        Action<string>? saveAsInstruction = null,
        ISessionCatalog? catalog = null,
        IUiStateStore? uiState = null,
        SessionRevertService? sessionReverts = null)
    {
        Info = session;
        this.runtime = runtime;
        backgroundJobsPanel = new BackgroundJobsPanelViewModel(this);
        isReadOnlyView = runtime is null;
        this.checkpoints = checkpoints;
        this.store = store;
        this.uiState = uiState;
        historyStore = store as ISessionHistoryStore;
        sessionCatalog = catalog ?? store as ISessionCatalog;
        this.sessionReverts = sessionReverts
            ?? (historyStore is ISessionRevertStore revertStore
                ? new SessionRevertService(revertStore, historyStore, checkpoints)
                : null);
        this.notifications = notifications;
        this.subAgentOpened = subAgentOpened;
        this.openSession = openSession;
        appPreferences = preferences;
        this.providers = providers;
        providerModel = providers.Catalog.Default?.DefaultModel ?? string.Empty;
        var instrumentSourcesResolved = instrumentSources ?? EmptySessionInstrumentSources.Instance;
        metricsRecorder = instrumentSourcesResolved.TurnMetricsRecorder;
        this.instrumentSources = instrumentSourcesResolved;
        this.catalog = catalog;
        this.saveAsInstruction = saveAsInstruction;
        Transcript = new TranscriptViewModel(collapseOlderTurns: false)
        {
            Workspace = WorkingDirectoryOf(session),
            MessageSource = TranscriptMessageSource.Create(store, SessionId),
        };
        WireUserActions();
        ComposerHistory = new ComposerHistoryViewModel(() => Transcript);

        // A failed turn that ran no tool is replayed through this session's own turn entry. The button itself lives on the
        // transcript's footnote row, so it belongs to every transcript; these two hooks are the whole of what a session
        // contributes — a session kind driven another way (a hand-created agent session) installs its own and gets the same
        // button with no transcript change.
        Transcript.CanRetryTurn = _ => IsRetryableTurn();
        Transcript.RetryTurn = RetryTurnAsync;

        // A failed turn that had already run a tool cannot be replayed (shell/write would run twice), so it is continued
        // instead: one message into the same history. Same live gate — idle, writable, no resume already waiting.
        Transcript.CanResumeTurn = _ => IsRetryableTurn();
        Transcript.ResumeTurn = ResumeTurnAsync;
        coalescer = new FrameCoalescer<AgentEvent>(HandleOnUi, FlushAllPendingText);
        SubAgents = new ReadOnlyObservableCollection<SubAgentViewModel>(subAgents);
        Finished = new ReadOnlyObservableCollection<SubAgentViewModel>(finished);
        SendCommand = new AsyncRelayCommand(SendAsync, EvaluateCanSend, OnSendFailed);
        CancelCommand = new RelayCommand(Cancel, () => isRunning || localCommandRunning || IsCompacting);
        QueueCommand = new RelayCommand(Queue, CanSendWhileRunning);
        InterjectCommand = new RelayCommand(Interject, CanSendWhileRunning);
        RedirectCommand = new RelayCommand(Redirect, CanSendWhileRunning);
        Queued = new ReadOnlyObservableCollection<QueuedMessageViewModel>(queued);
        Composer = new ComposerViewModel(
            providers,
            ApplyRootDefinition,
            composerPreferences ?? ComposerPreferences.Shared,
            WorkingDirectoryOf(session),
            fileSource,
            // The picker offers the sets the session's host gated its prompt index with: a root tab its root set, an
            // agent-session tab its kind's set (empty when the kind no longer exists). A read-only tab has no host and falls
            // back to the ungated discovery.
            skillSource ?? (runtime is null ? null : () => runtime.ComposerSkills(null)),
            notifications: notifications,
            notificationScope: session.Id,
            appPreferences: preferences,
            // The same settings.json defaults the session's agent hosts resolve a kind's model with, so the agent chip names
            // the model the instance runs on rather than the session's own.
            agentDefaults: runtime?.AgentDefaults,
            // Every session tab is a main session and may pick any connected provider, ACP included.
            allowAcp: true);
        Composer.AttachmentsChanged += OnComposerAttachmentsChanged;
        // A model, step or agent the user picks is the session's persisted selection whether or not a turn follows it.
        Composer.PropertyChanged += OnComposerSelectionChanged;
        Composer.RestoreAgentKind(session.AgentKind);
        restoringComposer = false;

        // Expanding cannot be a bare flag write: a group with nothing docked folds its own body right back, so the
        // chip hands the ask to the shell, which opens the region - the empty state included - exactly as the group's
        // own restore button does. Without a shell attached (a standalone view, a test) the flag is all there is.
        ToggleSubAgentsCommand = new RelayCommand(() =>
        {
            if (SubAgentsCollapsed)
            {
                if (SubAgentRegionRevealRequested is null)
                {
                    SubAgentsCollapsed = false;
                }
                else
                {
                    SubAgentRegionRevealRequested(this);
                }
            }
            else
            {
                SubAgentsCollapsed = true;
            }
        });
        Instruments = new SessionInstrumentsViewModel(
            session,
            instrumentSourcesResolved,
            () => Composer.Model,
            () => Composer.ProviderId,
            openInspector);
        if (!providers.IsConfigured)
        {
            var missing = SessionStrings.SessionProviderMissingText(providers.StatusText.Resolve());
            providerMissingNotice = missing;
            Transcript.AddNotice(missing, isError: true);
            notifications.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleProviderMissingText(),
                missing,
                "provider-missing:" + Info.Id);
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
        AttachRuntime(runtime);

        // The @ picker's session group (forge-core "session messaging"): what this tab may address, owned by the shell because it is
        // the side that knows every open and stored session of the root.
        SetSessionMentionSource(sessionMentions);
        // The shell's receipt path (forge-core "reply receipt"): a receipt that arrives at a turn boundary it never reached is
        // stored and drawn through the very path a delivered one takes, never drawn alone.
    }

    public SessionInfo Info { get; private set; }

    /// <summary>True when a prompt source changed after this session's agent host took its snapshot (and no reload was asked for since).</summary>
    public bool PromptsStale => runtime?.PromptsStale == true;

    /// <summary>Whether the prompt reload button applies: a live session, not a read-only view.</summary>
    public bool CanReloadPrompts => !disposed && !isReadOnlyView && runtime is not null;

    /// <summary>Hot reload: the next turn runs on freshly read prompts (see <see cref="SessionRuntime.HotReloadPrompts"/>).</summary>
    internal bool HotReloadPrompts() => runtime?.HotReloadPrompts() ?? false;

    /// <summary>
    /// A runtime-admitted compaction (manual UI or local API) starts or settles off the UI thread: refresh every state that
    /// treats it as busy (send, Stop, automation idle, handover reasons, hot reload), let queued work run once it settles,
    /// and tell the resource window so its reload button re-reads the runtime's answer.
    /// </summary>
    private void OnRuntimeCompactionChanged() => Forge.App.Approval.UiThreadDispatcher.Instance.Post(() =>
    {
        if (disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(IsCompacting));
        RefreshCanSend();
        PulseIdle();
        RunningResourcesChanged?.Invoke(this, EventArgs.Empty);
        if (!IsCompacting)
        {
            // The compaction's own row arrives through the Background coalescer; let that flush draw it before a queued
            // next turn opens a card after it.
            Dispatcher.UIThread.Post(ScheduleNext, DispatcherPriority.Background);
        }
    });

    private void OnRuntimePromptsStaleChanged() => Forge.App.Approval.UiThreadDispatcher.Instance.Post(() =>
    {
        if (disposed)
        {
            return;
        }

        // The host's skill set may have been rebuilt: the / picker reads it on its next open, not from a stale cache.
        Composer.InvalidateSkills();
        OnPropertyChanged(nameof(PromptsStale));
        // The strip's resource chip is the way to the window that holds the reload button, so it carries the same dot.
        Instruments.NotePromptsStale(PromptsStale);
        RunningResourcesChanged?.Invoke(this, EventArgs.Empty);
        if (PromptsStale)
        {
            // Said once per change: the flag only rises again after a reload (or a new host) cleared it.
            notifications.Notify(
                NotificationLevel.Info,
                SessionStrings.SessionPromptsChangedTitleText(),
                SessionStrings.SessionPromptsChangedBodyText(Title),
                "prompts-stale:" + Info.Id);
        }
    });

    public string SessionId => Info.Id;

    /// <summary>
    /// The tab's label: the session's own name. An agent-session tab is titled by its child's name alone - the root it hangs
    /// under is the tree's business, and a composed "root › child" spent the whole 180px label on the root, so the one word
    /// that told two children of the same root apart was cut away. <see cref="AgentFullTitle"/> carries both for the tip.
    /// </summary>
    public string Title => SessionTitles.Name(Info.Title) ?? Info.Title;

    /// <summary>The whole "root › child" label, for the tab's tooltip: the label itself shows only the child's name.</summary>
    public string AgentFullTitle => Info.Title;

    /// <summary>
    /// The tab's label. The session tab's marker is not part of it: the tab strip draws that one as a chat bubble icon for
    /// session tabs, so the title stays plain text for tooltips, automation and window titles. The unread mark goes in front
    /// of any session's label: an agent session's ended turn and a receipt another session delivered to this one raise the
    /// same one, and <see cref="Title"/> already spells an agent session's own label.
    /// </summary>
    public string TabTitle => (unread ? AgentSessionLabel.UnreadMark : string.Empty) + Title;

    public string WorkDir => WorkingDirectoryOf(Info);

    private static string WorkingDirectoryOf(SessionInfo session) =>
        string.IsNullOrWhiteSpace(session.WorkingDirectory) ? session.WorkspacePath : session.WorkingDirectory;

    public string BranchText => string.IsNullOrEmpty(Info.Branch) ? string.Empty : Info.Branch;

    public TranscriptViewModel Transcript { get; }

    private UserQuestionCardViewModel? pendingQuestion;

    /// <summary>The question card docked above this session's composer, or null when no question awaits this session.</summary>
    public UserQuestionCardViewModel? PendingQuestion => pendingQuestion;

    public bool HasPendingQuestion => pendingQuestion is not null;

    /// <summary>Raised when the question card asks the composer to take the keyboard back.</summary>
    public event Action? FocusComposerRequested;

    /// <summary>Raised when the transcript stub of a pending question is clicked: expand and focus the docked card.</summary>
    public event Action? FocusQuestionRequested;

    internal void RequestFocusComposer() => FocusComposerRequested?.Invoke();

    internal void RequestFocusQuestion() => FocusQuestionRequested?.Invoke();

    internal void SetPendingQuestion(UserQuestionCardViewModel? card)
    {
        if (ReferenceEquals(pendingQuestion, card))
        {
            return;
        }

        pendingQuestion = card;
        if (card is not null)
        {
            card.CanClaimFocus = () => !HasDraft();
            card.FocusComposer = RequestFocusComposer;
            card.FocusQuestion = RequestFocusQuestion;
        }

        OnPropertyChanged(nameof(PendingQuestion));
        OnPropertyChanged(nameof(HasPendingQuestion));
    }

    /// <summary>
    /// The composer's Chat History: the session's messages as one searchable list. It reads the transcript when the flyout
    /// opens, so it holds no copy of its own between opens.
    /// </summary>
    public ComposerHistoryViewModel ComposerHistory { get; }

    /// <summary>
    /// Writes one message of the history back into the composer, after whatever the user already typed - the same append the
    /// withdrawal of a queued message performs, so taking a message back never overwrites a half-written draft.
    /// </summary>
    internal void FillFromHistory(ComposerHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Composer.ClearSlotSession();
        Draft = ComposerDraft.Append(Draft, entry.Text);
    }

    /// <summary>Turns one message into a new prompt template: the shell opens the prompts settings with it prefilled.</summary>
    internal void SaveHistoryAsInstruction(ComposerHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        saveAsInstruction?.Invoke(entry.Text);
    }

    public ReadOnlyObservableCollection<SubAgentViewModel> SubAgents { get; }

    public ReadOnlyObservableCollection<SubAgentViewModel> Finished { get; }

    public FinishedSubAgentsViewModel FinishedMenu => finishedMenu;

    /// <summary>Re-binds the finished dropdown to this session after a start, a finish or a history load.</summary>
    public void SyncFinishedMenu() => finishedMenu.Bind(finished, OpenFinished);

    public AsyncRelayCommand SendCommand { get; }

    public RelayCommand CancelCommand { get; }

    /// <summary>While a turn runs: keep the draft in the queue; it is sent when the turn (and the ones before it) ends.</summary>
    public RelayCommand QueueCommand { get; }

    /// <summary>While a turn runs: hand the draft to the running agent at its next tool batch, else put it first in the queue.</summary>
    public RelayCommand InterjectCommand { get; }

    /// <summary>While a turn runs: stop it and send the draft right after.</summary>
    public RelayCommand RedirectCommand { get; }

    /// <summary>
    /// The context gauge's click: the same manual compaction as <c>/compact</c>. It is offered while
    /// <see cref="CanCompactNow"/> holds (re-evaluated with every send-state change); a click during a running turn or
    /// turn-start gate is queued and merged with any pending request until the tab reaches its next safe point.
    /// </summary>
    public AsyncRelayCommand CompactCommand => compactCommand ??= new AsyncRelayCommand(_ => CompactNowAsync(), () => CanCompactNow);

    /// <summary>Messages waiting for the running turn: interjections not yet delivered, then the queue in sending order.</summary>
    public ReadOnlyObservableCollection<QueuedMessageViewModel> Queued { get; }

    public bool HasQueued => queued.Count > 0;

    /// <summary>
    /// Whether the strip above the input has anything in it: the session-messaging marks and then the waiting messages. It is
    /// one strip (they share the composer card's top edge), so a collapsed one hides them all - and, with nothing to show, the
    /// strip is not measured at all, whose negative top margin would otherwise pull the input up by 8px.
    /// </summary>
    public bool HasComposerStrip => queued.Count > 0;

    /// <summary>True while waiting messages are held back (a restored queue): the queue resumes with the next send.</summary>
    public bool QueuePaused => queuePaused && queued.Count > 0 && !isRunning;

    public ComposerViewModel Composer { get; }

    /// <summary>The readout above the input: usage, the resource button, the project and the git markers.</summary>
    public SessionInstrumentsViewModel Instruments { get; }

    /// <summary>
    /// The dynamic context value for this view: a line when another session is running in the same worktree. Only this
    /// view's own root turn answers it: a model-spawned child shares the worktree through its parent, and repeating the line
    /// on every Reviewer/Scout request would only add noise to a read-only run.
    /// </summary>
    private string? DynamicContext(string agentId)
    {
        if (!string.Equals(agentId, "root", StringComparison.Ordinal))
        {
            return null;
        }

        // Shared-worktree visibility: the model never sees the other tab, so the request says another session is running in
        // this same tree. Read live (once per request), not captured at turn start - a session that joined after this turn
        // began is exactly the one that surprises it.
        var sessionId = runtime?.SessionId;
        return sessionId is { Length: > 0 } id
            ? WorktreeActivity.Notice(WorktreeKey(), id)
            : null;
    }

    /// <summary>
    /// The occupancy key of the worktree this view's turns run in. A root tab and an agent-session tab share the root runtime,
    /// so both read the root session's paths - the child's own row may carry the same tree under a different spelling, and two
    /// spellings of one key would make the shared-worktree line invisible.
    /// </summary>
    private string WorktreeKey() =>
        runtime?.Session is { } session
            ? OccupancyKey.Compute(session.WorktreePath, session.WorkspacePath)
            : OccupancyKey.Compute(Info.WorktreePath, Info.WorkspacePath);

    /// <summary>
    /// True for a session that is not the active session of its workspace: opened from history or the recycled rows, or
    /// turned read-only when the turn-start check found it taken over. Nothing can be sent and the tab shows no input area;
    /// "restore session" lives in the project tree's menu.
    /// </summary>
    public bool IsReadOnlyView => isReadOnlyView;

    /// <summary>
    /// A read-only view that still holds an unsent draft or queued messages (a turn rejected at its start, R6): the delivery
    /// seam treats it as busy, and a restore carries them into the live view. No text is shown for it any more - a read-only
    /// tab has no input area.
    /// </summary>
    public bool HasPendingComposer => isReadOnlyView && (!string.IsNullOrWhiteSpace(draft) || queued.Count > 0);

    /// <summary>
    /// Takes the unsent draft and the queued (not interjected) messages out of this view, for the live view that replaces
    /// it ("continue"). Interjections of a read-only view were already turned into queued messages when its turn ended.
    /// </summary>
    internal ComposerCarry TakeComposerState()
    {
        var taken = new ComposerCarry(
            draft,
            [.. queued.Select(static message => message.Prompt)],
            Composer.TakeAttachments())
        {
            DraftMentions = Composer.TakePickedMentions(draft),
            InboxIds = DetachInboxBindingsForCarry(),
        };
        queued.Clear();
        reviewWithdrawn.Clear();
        Composer.ClearSlotSession();
        Draft = string.Empty;
        OnQueueChanged();
        return taken;
    }

    /// <summary>Text-only form of <see cref="RestoreComposerState(ComposerCarry)"/>.</summary>
    internal void RestoreComposerState((string Draft, IReadOnlyList<string> Queued) state) =>
        RestoreComposerState(new ComposerCarry(state.Draft, [.. state.Queued.Select(ComposerPrompt.FromText)], []));

    /// <summary>Puts a carried draft and queue back (the counterpart of <see cref="TakeComposerState"/>); the queue stays paused.</summary>
    internal void RestoreComposerState(ComposerCarry state)
    {
        ArgumentNullException.ThrowIfNull(state);
        Composer.ClearSlotSession();
        if (!string.IsNullOrWhiteSpace(state.Draft))
        {
            Draft = state.Draft;
        }

        Composer.RestoreAttachments(state.DraftAttachments);
        Composer.RestorePickedMentions(state.DraftMentions, Draft);
        for (var index = 0; index < state.Queued.Count; index++)
        {
            var prompt = state.Queued[index];
            var message = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            queued.Add(message);
            var inboxId = state.InboxIds is { } ids && index < ids.Count ? ids[index] : null;
            if (inboxId is not null)
            {
                RebindCarriedInbox(message, inboxId, SessionInboxDelivery.Queue);
            }
            else
            {
                TrackNewInboxMessage(message, prompt, SessionInboxDelivery.Queue);
            }
        }

        if (state.Queued.Count > 0)
        {
            queuePaused = true;
        }

        OnQueueChanged();
    }

    /// <summary>
    /// Read before every turn starts (6.3): the store still has this session as <see cref="SessionStatus.Active"/>, and its
    /// workspace is not in a merge conflict. Null (a headless host) lets every turn start.
    /// </summary>
    internal Func<CancellationToken, Task<TurnRejection>>? TurnGate { get; set; }

    /// <summary>Children of a stored session for the read-only view, which has no runtime to ask; null means none.</summary>
    internal Func<string, CancellationToken, Task<IReadOnlyList<SessionInfo>>>? ChildQuery { get; init; }

    private Task WaitForTurnIdleAsync() => turnIdle?.Task ?? Task.CompletedTask;

    private void AttachRuntime(SessionRuntime? runtime)
    {
        if (runtime is null)
        {
            return;
        }

        // The suffix is per instance: the root tab answers for the root, an agent-session tab for its own child. It never
        // enters the cached prefix.
        runtime.SetDynamicContext(this, DynamicContext);
        runtime.SetSessionSink(OnAgentEvent);
        SeedBackgroundJobsFromRuntime();
        // The write finishes on a store thread and the model's own call runs on the agent's: the tab, the tree and the @
        // popup this lands in are all UI-owned collections.
        runtime.TitleNamed += OnTitleNamed;
        runtime.TitleUsageRecorded += OnTitleUsageRecorded;
        runtime.AcpContextMeasured += OnAcpContextMeasured;
        runtime.PromptsStaleChanged += OnRuntimePromptsStaleChanged;
        runtime.CompactionChanged += OnRuntimeCompactionChanged;
        runtime.BackgroundJobsChanged += RecheckQuiescenceOnUiThread;
        runtime.LiveSubAgentsChanged += RecheckQuiescenceOnUiThread;
        // A host picked up after its files already changed (a tab reopened onto a runtime that outlived it) is stale before
        // the first event: the strip's dot is seeded from the runtime, not only from changes that arrive later.
        Instruments.NotePromptsStale(runtime.PromptsStale);
        // The reopened runtime may already be carrying work: quiescence starts from what it holds, not from the fresh view's
        // empty default, so a job that settles later is still seen as the end of it.
        RecheckQuiescence();
    }

    /// <summary>Withdraws everything <see cref="AttachRuntime"/> installed; a no-op on a runtime this view is not hooked to.</summary>
    private void DetachRuntime(SessionRuntime? runtime)
    {
        if (runtime is null)
        {
            return;
        }

        runtime.ClearDynamicContext(this);
        runtime.TitleNamed -= OnTitleNamed;
        runtime.TitleUsageRecorded -= OnTitleUsageRecorded;
        runtime.AcpContextMeasured -= OnAcpContextMeasured;
        runtime.PromptsStaleChanged -= OnRuntimePromptsStaleChanged;
        runtime.CompactionChanged -= OnRuntimeCompactionChanged;
        runtime.BackgroundJobsChanged -= RecheckQuiescenceOnUiThread;
        runtime.LiveSubAgentsChanged -= RecheckQuiescenceOnUiThread;
        // The funnel this tab registered from its runs: closed, read-only or taken over means no view to deliver to, and a
        // background child's next event must not reach a released view model. A draft never registered its own id; an agent
        // session registers its row's id, which is what both of these cover.
        runtime.ClearSessionSink();
    }

    /// <summary>Raised when a prompt or a turn is attempted while no provider is configured: the shell opens the provider prompt.</summary>
    internal event Action? ProviderConfigurationRequested;

    /// <summary>Raised once when a live session turns read-only (taken over): the owner releases its runtime.</summary>
    public event Action<SessionWorkspaceViewModel>? BecameReadOnly;

    /// <summary>
    /// Turns a live session into a read-only view in place: the transcript and the draft stay, the runtime is dropped
    /// (its owner releases it on <see cref="BecameReadOnly"/>) and nothing can be sent any more.
    /// </summary>
    internal void EnterReadOnly(SessionInfo current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (isReadOnlyView || disposed)
        {
            return;
        }

        Info = current;
        isReadOnlyView = true;
        backgroundJobsClosed = true;
        DetachRuntime(runtime);
        runtime = null;
        CancelLiveBackgroundJobsForReadOnly();
        OnPropertyChanged(nameof(IsReadOnlyView));
        Transcript.RefreshUserActions();
        RefreshCanSend();
        // This tab can never take a delivered turn again: a delivery waiting on it must look now and see there is no view.
        PulseIdle();
        BecameReadOnly?.Invoke(this);
    }

    /// <summary>Marks this view's running jobs cancelled before its runtime is released, so no stale live controls remain.</summary>
    private void CancelLiveBackgroundJobsForReadOnly()
    {
        var changed = false;
        var now = DateTimeOffset.Now;
        foreach (var job in backgroundJobs)
        {
            if (!job.IsRunning)
            {
                continue;
            }

            var elapsed = now > job.StartedAt ? now - job.StartedAt : TimeSpan.Zero;
            job.ApplyFinished(
                BackgroundJobState.Cancelled,
                elapsed > job.Elapsed ? elapsed : job.Elapsed,
                finalBody: null);
            changed = true;
        }

        if (changed)
        {
            OrderBackgroundJobs();
            backgroundJobsPanel.NotifyJobStateChanged();
            RaiseBackgroundJobsChanged();
        }
    }

    public RelayCommand ToggleSubAgentsCommand { get; }

    /// <summary>The active session's live runtime; null for a read-only view. The shell asks it when a closed tab defers release for running jobs.</summary>
    internal SessionRuntime? Runtime => runtime;

    /// <summary>The tab label (title plus unread mark) changed; the shell updates the tab header alone.</summary>
    public event EventHandler? TabTitleChanged;

    /// <summary>The session's own stored title or its source changed through this view; the shell retitles the tree and @ mentions.</summary>
    public event EventHandler? TitleChanged;

    /// <summary>Raised after <c>/cd</c> persists and applies a new working directory, so the shell rebinds panels and terminals.</summary>
    internal event Action<SessionWorkspaceViewModel>? WorkspaceDirectoryChanged;

    public event Action<SessionWorkspaceViewModel>? TurnCompleted;

    /// <summary>
    /// Raised on the UI thread when the session's last piece of work ends: every turn, queued prompt, sub-agent, background
    /// job and scheduled continuation is gone (see <see cref="IsQuiescent"/>). Fires on the edge only - a later work source
    /// that starts and ends raises it again, while a session nothing was running on never raises it at all.
    /// </summary>
    internal event Action<SessionWorkspaceViewModel>? BecameQuiescent;

    /// <summary>A turn passed the gate and started; the flag is true for a turn an automation delivered.</summary>
    public event Action<SessionWorkspaceViewModel, bool>? TurnStarted;

    /// <summary>The root agent's turn failed because a provider quota is used up (raised on the UI thread).</summary>
    public event Action<SessionWorkspaceViewModel, ProviderQuotaExhausted>? QuotaExhausted;

    /// <summary>The running (or just-ended) turn was delivered by an automation; read by <see cref="TurnCompleted"/> handlers.</summary>
    public bool IsAutomationTurn => automationTurn;

    /// <summary>The automation run attached to this session (the banner above the composer); null hides the banner.</summary>
    public string? AutomationBanner
    {
        get => automationBanner;
        private set => SetAndNotify(ref automationBanner, value, nameof(HasAutomationBanner));
    }

    public bool HasAutomationBanner => automationBanner is not null;

    /// <summary>Cancels the attached run; set by the main window together with the banner text.</summary>
    public RelayCommand CancelAutomationCommand => cancelAutomationCommand ??= new RelayCommand(() => cancelAutomation?.Invoke());

    /// <summary>Shows (or with a null text hides) the automation banner; <paramref name="cancel"/> backs its cancel button.</summary>
    public void SetAutomationBanner(string? text, Action? cancel)
    {
        cancelAutomation = cancel;
        AutomationBanner = text;
        Transcript.RefreshRetry();
    }

    public event Action? SubAgentsChanged;

    /// <summary>
    /// The user asked the shell to open the sub-agent region from the composer's chip (the expand half of its toggle).
    /// Writing <see cref="SubAgentsCollapsed"/> alone cannot open a group with nothing docked - its body folds on its
    /// own - so the chip raises this instead, carrying the asking session, and the shell opens the body the way the
    /// title bar's restore button does.
    /// </summary>
    public event Action<SessionWorkspaceViewModel>? SubAgentRegionRevealRequested;

    /// <summary>Raised when the agent hierarchy or one agent's run state changed; the left panel rebuilds its agent rows.</summary>
    public event Action? AgentTreeChanged;

    public string Draft
    {
        get => draft;
        set
        {
            if (Set(ref draft, value))
            {
                RefreshCanSend();
                ScheduleDraftSave();
            }
        }
    }

    /// <summary>The key one session's composer draft lives under in ui_state.</summary>
    private static string DraftKeyOf(string sessionId) => "draft:" + sessionId;

    /// <summary>A live tab of a real stored session: a draft/new session with no row yet has nothing to persist under.</summary>
    private bool CanPersistDraft =>
        uiState is not null && store is not null && runtime is not null && !isReadOnlyView && !disposed
        && !string.IsNullOrWhiteSpace(SessionId);

    private void OnComposerAttachmentsChanged()
    {
        RefreshCanSend();
        ScheduleDraftSave();
    }

    private void ScheduleDraftSave()
    {
        if (restoringDraft || !CanPersistDraft)
        {
            return;
        }

        // An emptied composer clears its stored draft at once, so a sent message cannot come back as a draft after a restart.
        if (string.IsNullOrWhiteSpace(draft) && !Composer.HasAttachments)
        {
            draftSaveTimer?.Stop();
            QueueDraftSave();
            return;
        }

        draftSaveTimer ??= CreateDraftSaveTimer();
        draftSaveTimer.Stop();
        draftSaveTimer.Start();
    }

    private DispatcherTimer CreateDraftSaveTimer()
    {
        var timer = new DispatcherTimer { Interval = DraftSaveDelay };
        timer.Tick += OnDraftSaveTick;
        return timer;
    }

    private void OnDraftSaveTick(object? sender, EventArgs e)
    {
        draftSaveTimer?.Stop();
        QueueDraftSave();
    }

    private void QueueDraftSave()
    {
        if (uiState is not { } state || disposed || !CanPersistDraft)
        {
            return;
        }

        var work = (DraftKeyOf(SessionId), draft, SnapshotAttachments(), Composer.SnapshotMentions(draft));
        bool start;
        lock (draftSaveGate)
        {
            pendingDraft = work;
            start = !savingDraft;
            if (start)
            {
                savingDraft = true;
            }
        }

        if (start)
        {
            draftSave = SaveDraftLoopAsync(state);
        }
    }

    private async Task SaveDraftLoopAsync(IUiStateStore state)
    {
        while (true)
        {
            (string Key, string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions) work;
            lock (draftSaveGate)
            {
                if (pendingDraft is not { } next)
                {
                    savingDraft = false;
                    return;
                }

                work = next;
                pendingDraft = null;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(work.Text) && work.Attachments.Count == 0 && work.Mentions.Count == 0)
                {
                    await BackgroundRead
                        .RunAsync(
                            async token =>
                            {
                                await state.DeleteAsync(work.Key, token).ConfigureAwait(false);
                            },
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                else
                {
                    await BackgroundRead
                        .RunAsync(
                            async token =>
                            {
                                var json = SerializeDraft(work.Text, work.Attachments, work.Mentions);
                                await state.PutAsync(work.Key, DraftStateVersion, json, token).ConfigureAwait(false);
                            },
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"draft save failed for {work.Key}: {exception.Message}");
            }
        }
    }

    private IReadOnlyList<ContentBlock> SnapshotAttachments()
    {
        if (!Composer.HasAttachments)
        {
            return [];
        }

        var blocks = new List<ContentBlock>(Composer.Attachments.Count + Composer.Files.Count);
        foreach (var image in Composer.Attachments)
        {
            blocks.Add(image.Block);
        }

        foreach (var file in Composer.Files)
        {
            blocks.Add(file.Block);
        }

        return blocks;
    }

    private static string SerializeDraft(
        string text,
        IReadOnlyList<ContentBlock> attachments,
        IReadOnlyList<PickedMention> mentions)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("text"u8, text);
            if (attachments.Count > 0)
            {
                writer.WritePropertyName("attachments"u8);
                MessageJson.WriteMessage(writer, new ChatMessage(MessageRole.User, attachments));
            }

            if (mentions.Count > 0)
            {
                writer.WriteStartArray("mentions"u8);
                foreach (var mention in mentions)
                {
                    writer.WriteStartObject();
                    writer.WriteString("kind"u8, MentionKindName(mention.Kind));
                    writer.WriteNumber("start"u8, mention.Start);
                    writer.WriteNumber("end"u8, mention.End);
                    writer.WriteString("token"u8, mention.Token);
                    writer.WriteString("id"u8, mention.Id);
                    writer.WriteString("name"u8, mention.Name);
                    if (mention.LineStart > 0)
                    {
                        writer.WriteNumber("lineStart"u8, mention.LineStart);
                        writer.WriteNumber("lineEnd"u8, mention.LineEnd);
                    }

                    if (mention.Path is not null)
                    {
                        writer.WriteString("path"u8, mention.Path);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static (string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions)? ParseDraft(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var text = root.TryGetProperty("text"u8, out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString() ?? string.Empty
            : string.Empty;
        IReadOnlyList<ContentBlock> attachments = [];
        if (root.TryGetProperty("attachments"u8, out var attachmentsElement))
        {
            attachments = MessageJson.Deserialize(attachmentsElement.GetRawText()).Content;
        }

        List<PickedMention>? mentions = null;
        if (root.TryGetProperty("mentions"u8, out var mentionsElement))
        {
            if (mentionsElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("Property 'mentions' is not an array.");
            }

            foreach (var item in mentionsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("A draft mention must be an object.");
                }

                var kind = MentionKindFromName(OptionalString(item, "kind"u8));
                var start = OptionalInt(item, "start"u8);
                var end = OptionalInt(item, "end"u8);
                var token = OptionalString(item, "token"u8);
                var id = OptionalString(item, "id"u8);
                var name = OptionalString(item, "name"u8);
                if (token is null || id is null || name is null)
                {
                    throw new JsonException("A draft mention is missing its token, id or name.");
                }

                (mentions ??= []).Add(new PickedMention(
                    kind,
                    start,
                    end,
                    token,
                    id,
                    name,
                    OptionalInt(item, "lineStart"u8),
                    OptionalInt(item, "lineEnd"u8),
                    OptionalString(item, "path"u8)));
            }
        }

        return (text, attachments, mentions ?? []);
    }

    private static string MentionKindName(PickedMentionKind kind) => kind switch
    {
        PickedMentionKind.Session => "session",
        PickedMentionKind.File => "file",
        PickedMentionKind.Skill => "skill",
        PickedMentionKind.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static PickedMentionKind MentionKindFromName(string? name) => name switch
    {
        "session" => PickedMentionKind.Session,
        "file" => PickedMentionKind.File,
        "skill" => PickedMentionKind.Skill,
        "agent" => PickedMentionKind.Agent,
        _ => throw new JsonException($"Unknown draft mention kind '{name}'."),
    };

    private static string? OptionalString(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int OptionalInt(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;

    private async Task RestoreDraftAsync(CancellationToken ct)
    {
        if (!CanPersistDraft || uiState is not { } state)
        {
            return;
        }

        // A carried draft and its attachments from a role rebuild win over the stored copy.
        if (!string.IsNullOrWhiteSpace(draft) || Composer.HasAttachments)
        {
            return;
        }

        var key = DraftKeyOf(SessionId);
        UiStateEntry? entry;
        try
        {
            entry = await BackgroundRead.RunAsync(token => state.GetAsync(key, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            AppLogs.Session.ZLogWarning($"draft read failed for {key}: {exception.Message}");
            return;
        }

        if (entry is not { Version: DraftStateVersion } stored
            || disposed || isReadOnlyView || !string.IsNullOrWhiteSpace(draft) || Composer.HasAttachments)
        {
            return;
        }

        (string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions)? restored;
        try
        {
            restored = await BackgroundRead
                .RunAsync(_ => Task.FromResult(ParseDraft(stored.Json)), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            AppLogs.Session.ZLogWarning($"ignoring stored draft {key}: {exception.Message}");
            return;
        }

        if (disposed || restored is not { } value
            || (value.Text.Length == 0 && value.Attachments.Count == 0 && value.Mentions.Count == 0))
        {
            return;
        }

        restoringDraft = true;
        try
        {
            Composer.ClearSlotSession();
            if (value.Text.Length > 0)
            {
                Draft = value.Text;
            }

            if (value.Attachments.Count > 0)
            {
                Composer.RestoreAttachments(value.Attachments);
            }

            Composer.RestorePickedMentions(value.Mentions, value.Text);
        }
        finally
        {
            restoringDraft = false;
        }
    }

    /// <summary>Writes the current draft and waits out an in-flight save when the tab closes, best effort and bounded.</summary>
    private void FlushDraft()
    {
        var timer = draftSaveTimer;
        if (timer is { IsEnabled: true })
        {
            timer.Stop();
            QueueDraftSave();
        }

        var save = draftSave;
        if (save is not { IsCompleted: false })
        {
            return;
        }

        try
        {
            if (!save.Wait(DraftFlushTimeout))
            {
                AppLogs.Session.ZLogWarning($"draft flush timed out after {DraftFlushTimeout.TotalSeconds}s for {SessionId}");
            }
        }
        catch (AggregateException exception)
        {
            // What Wait rethrows from a faulted writer; the writer itself already logged it.
            AppLogs.Session.ZLogWarning($"draft flush skipped: {exception.InnerExceptions.Count} fault(s)");
        }
    }

    /// <summary>Immediate save for a test that must not wait on the debounce timer; returns once the newest write has landed.</summary>
    internal Task FlushDraftAsync()
    {
        draftSaveTimer?.Stop();
        QueueDraftSave();
        return draftSave ?? Task.CompletedTask;
    }

    public bool IsRunning
    {
        get => isRunning;
        private set
        {
            if (SetAndNotify(ref isRunning, value, nameof(IsIdle)))
            {
                RefreshCanSend();
                // The window's prompt reload button follows the turn: it is refused while one runs.
                RunningResourcesChanged?.Invoke(this, EventArgs.Empty);
                // A turn boundary is one of this tab's busy sources changing: a delivery waiting for this tab looks again
                // (see IdleSignal) and re-reads the whole state after waking, so pulsing on the way in is as safe as on
                // the way out.
                PulseIdle();

                // Either turn boundary drops what this agent left behind: at the end because a cancelled call never reports a
                // finish of its own, at the start so a snapshot parked for the previous turn cannot seed a row of this one. A
                // live child's entries are left alone - it may be streaming outside the turn (see ClearTurnTools).
                ClearTurnTools();
            }
        }
    }

    /// <summary>
    /// Completes when this tab may have become able to run a delivered turn - already complete while the tab is idle (or
    /// closed to deliveries for good, which the look that follows sees), otherwise woken by <see cref="PulseIdle"/>, which
    /// every busy source calls: the tab's own turn, its queued messages, a compaction, the turn-start gate, a handover, the
    /// sub-agent roster and each agent's status, and the read-only / disposed transitions. One signal and no timers: a
    /// delivery waits as long as the target needs, so a busy source that raises nothing must not exist. UI thread only - the
    /// delivery takes it on the UI thread, in the same stretch that read the busy state (so a transition cannot slip between
    /// the two), and awaits the task off it.
    /// </summary>
    internal Task IdleSignal =>
        IsAutomationIdle || IsAutomationClosed
            ? Task.CompletedTask
            : (idleSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>
    /// Wakes every delivery waiting for this tab (see <see cref="IdleSignal"/>). Called wherever a busy source changed, busy
    /// or not: the waiter re-reads the whole state after waking, so a pulse that arrives while still busy costs one extra
    /// look, while a missing pulse would be a delivery that waits for good. The same call re-reads quiescence for the edge
    /// <see cref="BecameQuiescent"/> reports, so a source that changes has to pulse once whether or not a delivery waits.
    /// </summary>
    private void PulseIdle()
    {
        var signal = idleSignal;
        idleSignal = null;
        signal?.TrySetResult();
        RecheckQuiescence();
    }

    /// <summary>
    /// True when this session has no work left: no turn in flight or scheduled next, no queued or undelivered prompt, no
    /// running or queued sub-agent (nor an agent-tree run still delivering its report - see
    /// <see cref="SessionRuntime.HasLiveSubAgents"/>), no outstanding background job, and no compaction, rewind, handover,
    /// local command or automatic continue under way. Derived, never stored.
    /// </summary>
    internal bool IsQuiescent =>
        !disposed && !isReadOnlyView
        && CurrentBusySources() == BusySources.None
        && scheduledNext == 0
        && autoResumePending is null
        && runtime is { HasOutstandingBackgroundJobs: false, HasLiveSubAgents: false };

    /// <summary>
    /// Reads <see cref="IsQuiescent"/> and raises <see cref="BecameQuiescent"/> on the false → true edge; called on the UI
    /// thread wherever a work source changes.
    /// </summary>
    private void RecheckQuiescence()
    {
        var quiescent = IsQuiescent;
        if (quiescent && !wasQuiescent)
        {
            wasQuiescent = true;
            BecameQuiescent?.Invoke(this);
            return;
        }

        wasQuiescent = quiescent;
    }

    /// <summary>
    /// The runtime's background-job set or live-sub-agent set changed, on whatever thread the job or child ran on: read
    /// quiescence again on the UI thread.
    /// </summary>
    private void RecheckQuiescenceOnUiThread()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RecheckQuiescence();
        }
        else
        {
            Dispatcher.UIThread.Post(RecheckQuiescence);
        }
    }

    public bool IsIdle => !isRunning;

    /// <summary>
    /// Whether a turn is executing or a pending stop is still waiting for it to settle. A stop press leaves
    /// <see cref="IsRunning"/> at once, while the old run keeps unwinding until its cancellation is confirmed.
    /// </summary>
    internal bool HasActiveTurn => isRunning || turnExecuting || turnIdle is not null || gating;

    /// <summary>A staged rewind is waiting for Undo or its committing send; automations and handovers must not start a turn.</summary>
    internal bool HasPendingRevert => pendingRevert is not null;

    /// <summary>Whether the composer's Stop button can stop the running turn, local command or compaction.</summary>
    public bool CanStop => isRunning || localCommandRunning || IsCompacting;

    /// <summary>True while a runtime-admitted compaction (manual UI or local API) is pending or running.</summary>
    public bool IsCompacting => runtime?.IsCompacting == true;

    public bool CanSendNow => EvaluateCanSend();

    /// <summary>Set when the user collapses the sub-agent region; this session then never pops it up automatically.</summary>
    public bool SubAgentsCollapsed
    {
        get => subAgentsCollapsed;
        set
        {
            if (Set(ref subAgentsCollapsed, value))
            {
                SubAgentsChanged?.Invoke();
            }
        }
    }

    public bool HasSubAgents => subAgents.Count > 0;

    /// <summary>
    /// Whether the workbench's bottom group is showing its body for this session. The shell mirrors it from the layout, which
    /// folds a group with nothing docked on its own; the composer's chip paints its accent from here, so it never claims an
    /// open area the user cannot see, and <see cref="SubAgentsCollapsed"/> stays this session's own wish.
    /// </summary>
    public bool SubAgentRegionOpen
    {
        get => subAgentRegionOpen;
        internal set => Set(ref subAgentRegionOpen, value);
    }

    /// <summary>
    /// Whether the composer's sub-agent chip is drawn: the bottom group serves whichever session is on screen - a root
    /// conversation or an agent session's own children - so both views draw the toggle as soon as either has a live
    /// sub-agent or a finished one in the dropdown.
    /// </summary>
    public bool ShowsSubAgentToggle => subAgents.Count > 0 || finished.Count > 0;

    /// <summary>
    /// The agent hierarchy of this session as flat rows with parent links: the main agent, its sub-agents and their own
    /// children. A session without sub-agents has no agent rows.
    /// </summary>
    public IReadOnlyList<AgentNodeSnapshot> AgentSnapshots()
    {
        if (subAgents.Count == 0 && finished.Count == 0)
        {
            return [];
        }

        var snapshot = new List<AgentNodeSnapshot>(subAgents.Count + finished.Count + 1)
        {
            new(
                "root",
                null,
                SessionStrings.SubagentMainAgent,
                IsRunning ? SessionStrings.SubagentRunning : string.Empty,
                IsRunning,
                true),
        };
        foreach (var agent in subAgents)
        {
            snapshot.Add(SnapshotOf(agent));
        }

        foreach (var agent in finished)
        {
            snapshot.Add(SnapshotOf(agent));
        }

        return snapshot;
    }

    internal static AgentNodeSnapshot SnapshotOf(SubAgentViewModel agent) => new(
        agent.AgentId,
        agent.ParentAgentId,
        agent.DisplayName,
        agent.StatusText,
        agent.IsLive,
        false);

    private void OnAgentStateChanged()
    {
        AgentTreeChanged?.Invoke();
        // The sub-agent roster and each agent's status are one of this tab's busy sources: a delivery waiting behind a
        // running or queued child looks again when that changes.
        PulseIdle();
    }

    /// <summary>The chip's label: just the noun. The count is the badge's job, so the label never repeats a number.</summary>
    public string SubAgentLabel => SessionStrings.SubagentToggle;

    /// <summary>
    /// Sub-agents that hold a run slot right now. A queued child is waiting for one and a finished one has left the live
    /// list, so neither is counted: the badge answers "how many are working", not "how many exist".
    /// </summary>
    public int RunningSubAgentCount
    {
        get
        {
            var running = 0;
            foreach (var agent in subAgents)
            {
                if (agent.Status == SubAgentStatus.Running)
                {
                    running++;
                }
            }

            return running;
        }
    }

    /// <summary>The badge is drawn only while something runs; an idle session shows the bare label.</summary>
    public bool HasRunningSubAgents => RunningSubAgentCount > 0;

    /// <summary>
    /// The chip's accessible name. Assistive technology replaces the button's content with this name, so the badge's number
    /// has to appear here or the count would be invisible to it.
    /// </summary>
    public string SubAgentToggleName => RunningSubAgentCount > 0
        ? SessionStrings.SubagentRunningName(RunningSubAgentCount)
        : SessionStrings.SubagentToggleName;

    public string SubAgentToggleTooltip => SessionStrings.SubagentToggleTooltip;

    /// <summary>
    /// Re-raises the chip's badge reading. A status change is not a layout change, so this deliberately does not touch
    /// <see cref="SubAgentsChanged"/>: a queued child acquiring a slot must not rebuild the bottom group.
    /// </summary>
    private void RaiseSubAgentCounters()
    {
        OnPropertyChanged(nameof(RunningSubAgentCount));
        OnPropertyChanged(nameof(HasRunningSubAgents));
        OnPropertyChanged(nameof(SubAgentToggleName));
        RaiseRunningResources();
    }

    /// <summary>
    /// A title the runtime generated or regenerated, applied on the UI thread unless a newer write (a person's rename)
    /// landed after it: the runtime's cached pair names the latest accepted write.
    /// </summary>
    private void OnTitleNamed(string sessionId, string title, string source) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (disposed || !string.Equals(sessionId, SessionId, StringComparison.Ordinal))
                {
                    return;
                }

                if (runtime is not null
                    && (!string.Equals(runtime.CurrentTitle, title, StringComparison.Ordinal)
                        || !string.Equals(runtime.CurrentTitleSource, source, StringComparison.Ordinal)))
                {
                    return;
                }

                Rename(title, source);
            });

    /// <summary>A hidden title model call reported its tokens: the session's own usage adds them without a turn card.</summary>
    private void OnTitleUsageRecorded(string sessionId, TokenUsage usage) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!disposed && string.Equals(sessionId, SessionId, StringComparison.Ordinal))
                {
                    Instruments.AddTurn("root", usage);
                }
            });

    private void OnAcpContextMeasured(int usedTokens, int? sizeTokens) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!disposed)
                {
                    Instruments.NoteContext("root", usedTokens, sizeTokens, triggerTokens: null);
                }
            });

    public void Rename(string title, string? titleSource = null)
    {
        var source = titleSource ?? Info.TitleSource;
        var changed = !string.Equals(Info.Title, title, StringComparison.Ordinal) || Info.TitleSource != source;
        Info = Info with { Title = title, TitleSource = source };
        if (titleSource is not null)
        {
            runtime?.NoteNamed(titleSource, title);
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(TabTitle));
        TabTitleChanged?.Invoke(this, EventArgs.Empty);
        if (changed)
        {
            TitleChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Replays the stored history and the agent roster at most once, and never throws. Both entry points - this one on first
    /// activation and <see cref="LoadHistoryAsync"/> for a tab the shell is about to show - share that one pass.
    /// <para>Only a read-only tab can be restored without it: the window used to replay every remembered session's whole
    /// transcript on the UI thread before it was usable, while only the tab on screen was ever looked at. Those tabs are
    /// loaded by the first activation (the shell calls this from <c>ActiveSession</c>), which shows the waiting state of
    /// <see cref="IsHistoryLoading"/> while it runs. A tab that can run turns is never deferred: a live turn would append rows
    /// under a replay that is still to come.</para>
    /// </summary>
    public Task EnsureHistoryAsync(CancellationToken ct) =>
        disposed || historyLoaded ? Task.CompletedTask : historyLoad ??= ReplayHistoryAsync(ct);

    /// <summary>
    /// Drops the replayed transcript of an inactive read-only tab under memory pressure. Nothing is lost: the messages stay
    /// in the store, the next activation calls <see cref="EnsureHistoryAsync"/> and replays the newest page again (the
    /// sub-agent roster and the seeded usage are kept, so they are not restored or counted twice). A live or writable tab
    /// never unloads: a turn in flight appends to the transcript it draws.
    /// </summary>
    internal bool UnloadHistoryForReuse()
    {
        if (!isReadOnlyView || disposed || !historyLoaded || isHistoryLoading || loadingOlderHistory || isRunning || Transcript.IsEmpty)
        {
            return false;
        }

        historyGeneration++;
        Transcript.Clear();
        if (!providerMissingNotice.IsEmpty)
        {
            Transcript.AddNotice(providerMissingNotice, isError: true);
        }

        historyLoad = null;
        historyLoaded = false;
        historyMetrics = [];
        historyPagesLoaded = 0;
        historyBeforeSeq = long.MaxValue;
        historyTurnsBefore = 0;
        HasOlderHistory = false;
        OlderLoadFailed = false;
        return true;
    }

    /// <summary>True while the deferred replay of a restored tab is running; the transcript shows its waiting state.</summary>
    public bool IsHistoryLoading
    {
        get => isHistoryLoading;
        private set => Set(ref isHistoryLoading, value);
    }

    /// <summary>What a request for the older page did, so the reader's scroll behaviour can tell "nothing more" (stop asking)
    /// from "not now" (ask again later).</summary>
    internal enum OlderPageLoad
    {
        /// <summary>A page was read and put in front of the transcript.</summary>
        Loaded,

        /// <summary>The store holds nothing older: never ask again for this tab.</summary>
        Exhausted,

        /// <summary>The history has not been replayed yet, or a read is already in flight.</summary>
        NotReady,

        /// <summary>The read failed; the transcript shows the retry line and the scroll behaviour stops asking.</summary>
        Failed,
    }

    /// <summary>Whether the store still holds turns older than the page on screen.</summary>
    public bool HasOlderHistory
    {
        get => hasOlderHistory;
        private set => Set(ref hasOlderHistory, value);
    }

    /// <summary>
    /// Whether the last read of an older page failed. The transcript shows a red line at the top while it is set and does
    /// not retry on its own: a wedged store must not be hammered by a prefetch loop. A successful read clears it.
    /// </summary>
    public bool OlderLoadFailed
    {
        get => olderLoadFailed;
        private set => Set(ref olderLoadFailed, value);
    }

    /// <summary>
    /// Reads the page before the oldest round on screen and puts it in front of the transcript, which holds the reader's
    /// place (the panel arranges from the first visible round; the content anchor restores it if the panel had to guess).
    /// The page is numbered from the turns already counted above it and reuses the metrics rows read at open, so paging back
    /// costs a page rather than a pass over the session.
    /// </summary>
    public async Task<OlderPageLoad> LoadOlderHistoryAsync(CancellationToken ct)
    {
        if (!historyLoaded)
        {
            return OlderPageLoad.NotReady;
        }

        if (store is null || !HasOlderHistory)
        {
            return OlderPageLoad.Exhausted;
        }

        if (loadingOlderHistory)
        {
            return OlderPageLoad.NotReady;
        }

        if (historyPagesLoaded >= HistoryPageLimit)
        {
            // The active transcript keeps a bounded window: releasing older pages needs forward paging this list does not
            // have, so the transcript stops growing here and the store keeps the rest for search/reopen.
            HasOlderHistory = false;
            historyMetrics = [];
            AppLogs.Session.ZLogInformation(
                $"older history capped at {HistoryPageLimit} pages for session {SessionId}");
            return OlderPageLoad.Exhausted;
        }

        loadingOlderHistory = true;
        var generation = historyGeneration;
        try
        {
            var load = await TranscriptReplay
                .ReadPageAsync(
                    store,
                    null,
                    SessionId,
                    historyBeforeSeq,
                    HistoryPageMessages,
                    ct,
                    historyMetrics,
                    historyTurnsBefore)
                .ConfigureAwait(true);
            if (disposed || !historyLoaded || generation != historyGeneration)
            {
                // The tab unloaded or closed while the read ran: its transcript no longer belongs to this page.
                return OlderPageLoad.NotReady;
            }

            OlderLoadFailed = false;
            if (load.Page.Messages.Count == 0)
            {
                HasOlderHistory = false;
                return OlderPageLoad.Exhausted;
            }

            // The older page pairs its own rows inside the replay, before it joins the transcript: pairing through the
            // merged transcript could also stamp a run in progress.
            var (older, _) = TranscriptReplay.ReplayPage(load, messageSource: Transcript.MessageSource);
            Transcript.PrependRounds(older);
            historyPagesLoaded++;
            historyBeforeSeq = load.Page.Messages[0].Seq;
            historyTurnsBefore = load.Page.TurnsBefore;
            HasOlderHistory = load.Page.HasMore && historyPagesLoaded < HistoryPageLimit;
            if (load.Page.HasMore && historyPagesLoaded >= HistoryPageLimit)
            {
                historyMetrics = [];
                AppLogs.Session.ZLogInformation(
                    $"older history capped at {HistoryPageLimit} pages for session {SessionId}");
            }

            return OlderPageLoad.Loaded;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            AppLogs.Session.ZLogWarning($"older history read failed: {exception.Message}");
            OlderLoadFailed = true;
            return OlderPageLoad.Failed;
        }
        finally
        {
            loadingOlderHistory = false;
        }
    }

    /// <summary>Messages per history page: a page is the unit the transcript loads, reads and prepends.</summary>
    internal const int HistoryPageMessages = 100;

    /// <summary>
    /// Most pages one active transcript keeps replayed at once (the newest page plus seven older ones, 800 messages). A
    /// session longer than this keeps the rest in the store; the transcript stops prefetching older pages instead of growing
    /// without bound.
    /// </summary>
    internal const int HistoryPageLimit = 8;

    private async Task ReplayHistoryAsync(CancellationToken ct)
    {
        IsHistoryLoading = true;
        try
        {
            await LoadHistoryAsync(ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A deferred replay has no caller to observe it: log rather than leave an unobserved task exception behind.
            AppLogs.Session.ZLogWarning($"history replay failed: {exception.Message}");
        }
        finally
        {
            // One attempt per tab: a store that failed once is not asked again on every activation.
            historyLoaded = true;
            IsHistoryLoading = false;
        }
    }

    /// <summary>
    /// Rebuilds the transcript and the finished sub-agent list from the session store, reading off the dispatcher. A tab that
    /// was restored at start-up runs this on first activation instead of during restore: see <see cref="EnsureHistoryAsync"/>.
    /// <para>One pass per tab, whichever entry point asks first. The caller that owns the pass awaits it here; one that arrives
    /// after the pass was claimed - a tab the shell has already shown, whose activation fired
    /// <see cref="EnsureHistoryAsync"/> - returns at once and is filled by that pass through the view's own loading state,
    /// because a second replay would append the same rounds to the transcript and the same stored children to the finished
    /// list on top of the first copy, which is what drew a session's sub-agent rows twice in the project tree.</para>
    /// </summary>
    public async Task LoadHistoryAsync(CancellationToken ct)
    {
        if (store is null || disposed || historyLoaded)
        {
            return;
        }

        // Set before the reads: one attempt per tab, whether it succeeds or fails.
        historyLoaded = true;
        var initial = !subAgentsRestored;
        try
        {
            var load = await TranscriptReplay
                .ReadPageAsync(
                    store,
                    instrumentSources.TurnMetrics,
                    SessionId,
                    long.MaxValue,
                    HistoryPageMessages,
                    ct)
                .ConfigureAwait(true);
            Transcript.SeedRoundCounter(load.Page.TurnsBefore);
            // The tool counts are the session's, not the page's: one query over the stored transcript, run with the history so
            // the resources window never shows a reopened session as unused.
            if (initial)
            {
                await LoadToolCallCountsAsync(ct).ConfigureAwait(true);
            }

            if (initial)
            {
                await HydrateInboxFromStoreAsync(ct).ConfigureAwait(true);
            }

            var total = TranscriptReplay.Apply(Transcript, load.Page.Messages, load.Metrics, load.Compactions, load.LatestCompletedCompactionSeq);
            historyPagesLoaded = 1;
            if (!historySeeded)
            {
                if (store is ISessionUsageStore usageStore)
                {
                    var recorded = await BackgroundRead
                        .RunAsync(token => usageStore.ListAsync(SessionId, token), ct)
                        .ConfigureAwait(true);
                    foreach (var row in recorded)
                    {
                        total += row.Usage;
                    }
                }

                Instruments.SeedHistory(total, TranscriptReplay.LastMeasuredContextTokens(load.Page.Messages, load.Compactions));
                historySeeded = true;
            }

            // A job started before this tab ever ran its first turn is seeded from the runtime snapshot; link it after the
            // replayed steps exist so its transcript segment gets the live job when the tab is reopened mid-run.
            LinkPendingBackgroundJobs();

            // The clock, the stream time, the tool count, the outcome and the model are not in the stored messages: the
            // replay pairs each round with its own metrics row by the row's recorded seq, inside the one funnel every
            // loading path shares. The same rows also restore the composer's last model below.
            if (initial)
            {
                await RestoreComposerSelectionAsync(load.Metrics, ct).ConfigureAwait(true);
                await RestoreDraftAsync(ct).ConfigureAwait(true);
                await AdoptStagedRevertAsync(ct).ConfigureAwait(true);
            }

            historyBeforeSeq = load.Page.Messages.Count > 0 ? load.Page.Messages[0].Seq : 1;
            historyTurnsBefore = load.Page.TurnsBefore;
            historyMetrics = load.Metrics;
            HasOlderHistory = load.Page.HasMore && historyPagesLoaded < HistoryPageLimit;

            // The divider tooltips price with the composer's current choice when a replayed row names no model; live turns
            // resolve the same way, so a model switch re-prices what the next hover shows.
            Transcript.ResolveCost = ResolveTurnCost;

            if (initial)
            {
                await RestoreSubAgentsAsync(SessionId, "root", ct).ConfigureAwait(true);
                LinkPendingBackgroundJobs();
                subAgentsRestored = true;
                SyncFinishedMenu();

                OnPropertyChanged(nameof(HasSubAgents));
                OnPropertyChanged(nameof(ShowsSubAgentToggle));
                RaiseSubAgentCounters();

                // The replayed roster is what the project tree draws its agent rows (and the session's chevron) from, so the
                // owners have to hear about it: without this a restored session kept no agent rows until something else
                // refreshed the whole tree.
                SubAgentsChanged?.Invoke();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            Transcript.AddNotice(SessionStrings.SessionReadFailedText(exception.Message), isError: true);
        }
    }

    /// <summary>
    /// Prices one turn's snapshot for a divider tooltip at the model's own rates; null when the model is unknown or the
    /// lookup fails. A row without a recorded model falls back to the composer's current choice — usually the model that
    /// ran the turn — and a standalone view has no sources at all, so its tooltips read "—".
    /// </summary>
    private string? ResolveTurnCost(TokenUsage usage, string? provider, string? model)
    {
        try
        {
            var metadata = instrumentSources.ModelMetadata(
                string.IsNullOrEmpty(model) ? Composer.Model : model,
                string.IsNullOrEmpty(provider) ? Composer.ProviderId : provider);
            return SessionUsageMath.Cost(usage, metadata.Pricing) is { } cost
                ? TurnDividerText.FormatCost(cost)
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The session whose persisted model and agent kind this tab reflects.</summary>
    private string ComposerSelectionSessionId => SessionId;

    /// <summary>
    /// Puts a reopened session's chip back where it was left. The session row's persisted model is the authority; a session
    /// from before that column (or one whose model no configured provider serves any more) falls back to its last recorded turn.
    /// </summary>
    private async Task RestoreComposerSelectionAsync(IReadOnlyList<TurnMetric> metrics, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(true);
        var source = "default";
        restoringComposer = true;
        try
        {
            if (Info.Model is { Model.Length: > 0 } stored
                && Composer.RestoreSessionModel(stored.Model, stored.ProviderId, stored.Thinking))
            {
                source = "session";
            }

            if (source == "default")
            {
                for (var index = metrics.Count - 1; index >= 0; index--)
                {
                    if (metrics[index].Model is { Length: > 0 } model)
                    {
                        source = Composer.RestoreSessionModel(model, metrics[index].Provider, metrics[index].Effort)
                            ? "last-turn"
                            : "default";
                        break;
                    }
                }
            }
        }
        finally
        {
            restoringComposer = false;
        }

        Instruments.RefreshCounters();
        AppLogs.Session.ZLogInformation(
            $"composer restored tab={SessionId} source={source} model={Composer.Model} provider={Composer.ProviderId} effort={ThinkingEfforts.Name(Composer.Effort)}");
    }

    /// <summary>
    /// Persists the chip's selection as it changes, coalescing the writes a slider drag produces: the latest selection wins
    /// and the previous one is dropped, never written out of order. The persisted model and agent kind are written to the
    /// session row, so a later open or headless API call reads the same choice.
    /// </summary>
    private void OnComposerSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ComposerViewModel.Model) or nameof(ComposerViewModel.ProviderId)
            or nameof(ComposerViewModel.Effort) or nameof(ComposerViewModel.ActiveAgentName)))
        {
            return;
        }

        PersistComposerSelection();
        if (!restoringComposer)
        {
            // The usage hover and summary rows are priced and windowed by the composer's pick, so a switch refreshes them
            // now instead of waiting for the next turn.
            Instruments.RefreshCounters();
        }
    }

    /// <summary>Schedules the chip's current selection for the session row.</summary>
    private void PersistComposerSelection()
    {
        if (catalog is null || restoringComposer || disposed || ComposerSelectionSessionId is not { } sessionId)
        {
            return;
        }

        var model = Composer.SelectedModel;
        if (string.IsNullOrWhiteSpace(model.Model))
        {
            return;
        }

        var agentKind = Composer.ActiveAgentName;
        Info = Info with { Model = model, AgentKind = agentKind };
        bool start;
        lock (selectionGate)
        {
            pendingSelection = (model, agentKind, sessionId);
            start = !savingSelection;
            if (start)
            {
                savingSelection = true;
            }
        }

        if (start)
        {
            selectionSave = SaveComposerSelectionAsync(catalog);
        }
    }
    /// <summary>
    /// The write of the chip selection last taken, for a caller that has to wait for it instead of racing it (the reopen test).
    /// Completed when nothing was ever written.
    /// </summary>
    internal Task ComposerSelectionSaved => selectionSave ?? Task.CompletedTask;

    /// <summary>
    /// Puts the selection a closing tab still owes the store on disk. The writer has no dispatcher affinity, so waiting it out
    /// here is safe; a pick made and then closed (or a FORGE quit right after it) is exactly the selection the next open must
    /// find. Bounded like the layout save at shutdown, and best effort like the write itself.
    /// </summary>
    private void FlushComposerSelection()
    {
        var save = selectionSave;
        if (save is not { IsCompleted: false })
        {
            return;
        }

        try
        {
            if (!save.Wait(SelectionFlushTimeout))
            {
                AppLogs.Session.ZLogWarning($"composer selection flush timed out after {SelectionFlushTimeout.TotalSeconds}s");
            }
        }
        catch (AggregateException exception)
        {
            // What Wait rethrows from a faulted writer; the writer itself already logged it.
            AppLogs.Session.ZLogWarning($"composer selection flush skipped: {exception.InnerExceptions.Count} fault(s)");
        }
    }

    private async Task SaveComposerSelectionAsync(ISessionCatalog sessionCatalog)
    {
        // Off the UI thread end to end: a closing tab waits on this task, and a continuation that needs the dispatcher would
        // deadlock that wait.
        while (true)
        {
            (ModelSettings Model, string? AgentKind, string SessionId) pending;
            lock (selectionGate)
            {
                if (pendingSelection is not { } taken)
                {
                    // Retired under the same lock that schedules the writer, so a selection taken from here on starts its own.
                    savingSelection = false;
                    return;
                }

                pending = taken;
                pendingSelection = null;
            }

            try
            {
                await Task.Run(
                        async () =>
                        {
                            await sessionCatalog.SetModelAsync(pending.SessionId, pending.Model, CancellationToken.None).ConfigureAwait(false);
                            await sessionCatalog.SetAgentKindAsync(pending.SessionId, pending.AgentKind, CancellationToken.None).ConfigureAwait(false);
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning(
                    $"composer selection not saved: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    private async Task RestoreSubAgentsAsync(string parentSessionId, string parentAgentId, CancellationToken ct)
    {
        var live = runtime;
        var query = ChildQuery;
        if (live is null && query is null)
        {
            return;
        }

        var children = await BackgroundRead.RunAsync(
                token => live is not null ? live.QueryChildrenAsync(parentSessionId, token) : query!(parentSessionId, token),
                ct)
            .ConfigureAwait(true);
        var states = await LoadSubAgentStatesAsync(ct).ConfigureAwait(true);
        var docked = false;
        foreach (var child in children)
        {
            var status = await BackgroundRead.RunAsync(token => DeriveStoredStatusAsync(child.Id, token), ct)
                .ConfigureAwait(true);
            var state = states.GetValueOrDefault(child.Id);

            // A child whose run ended inside the reuse window is still continuable, and the scheduler rebuilt it: it comes
            // back on the roster - docked, finished, named by its own id - rather than into the history menu it would drop out
            // of an hour later anyway. A row that is only history keeps what the store alone can say about it (its kind, its
            // last active stamp), because the id it no longer answers to would be a name the model cannot resume.
            var dockedInsideWindow = state is { Reusable: true, FinishedAt: { } finishedAt }
                && Clock.GetUtcNow() - finishedAt < AgentOptions.DefaultSubAgentReuseWindow;
            var row = SubAgentViewModel.FromStored(
                SessionId,
                child,
                parentAgentId,
                status,
                Title,
                openSession,
                instrumentSources,
                dockedInsideWindow ? state : null);

            // Keyed by agent id like every live row: the next run's start event names the agent id, and that lookup is what
            // hands this row the run instead of a second row for the same child session.
            if (dockedInsideWindow && subAgentById.TryAdd(row.AgentId, row))
            {
                row.IsReadOnly = false;
                row.Transcript.MessageSource = TranscriptMessageSource.Create(store, child.Id);
                subAgents.Add(row);
                docked = true;
            }
            else
            {
                row.Transcript.MessageSource = TranscriptMessageSource.Create(store, child.Id);
                finished.Add(row);
            }

            // The child's own agent id is what its own children nest under (the tree matches ParentAgentId to a row's
            // AgentId), which is the stored id for a docked row and the session id for a history-only one.
            await RestoreSubAgentsAsync(child.Id, row.AgentId, ct).ConfigureAwait(true);
        }

        if (docked)
        {
            SyncFinishedMenu();
            OnPropertyChanged(nameof(HasSubAgents));
            OnPropertyChanged(nameof(ShowsSubAgentToggle));
            RaiseSubAgentCounters();
            SubAgentsChanged?.Invoke();
            OnAgentStateChanged();
        }
    }

    /// <summary>
    /// The sub-agent state the store kept for this session's tree, keyed by child session id: the id, the model and the run end
    /// a restarted child is placed and resumed by. A store without the table (or a test host) answers empty.
    /// </summary>
    private Task<IReadOnlyDictionary<string, SubAgentState>> LoadSubAgentStatesAsync(CancellationToken ct) =>
        BackgroundRead.RunAsync<IReadOnlyDictionary<string, SubAgentState>>(async token =>
        {
            if (store is not ISubAgentStateStore states)
            {
                return new Dictionary<string, SubAgentState>(StringComparer.Ordinal);
            }

            var rows = await states.LoadSubAgentStatesAsync(SessionId, token).ConfigureAwait(false);
            var map = new Dictionary<string, SubAgentState>(rows.Count, StringComparer.Ordinal);
            foreach (var row in rows)
            {
                map[row.State.SessionId] = row.State;
            }

            return map;
        }, ct);

    /// <summary>
    /// The store keeps no run status for a sub-agent session, so the last stored message decides: a cancelled tool result
    /// means stopped, a failed result or a tool call without its result means failed, a final text answer means completed.
    /// Anything else returns null, which the row shows as a neutral "ended" instead of a result it cannot know.
    /// </summary>
    private async Task<SubAgentStatus?> DeriveStoredStatusAsync(string sessionId, CancellationToken ct)
    {
        if (store is null)
        {
            return null;
        }

        var last = await store.LastSeqAsync(sessionId, ct).ConfigureAwait(false);
        if (last <= 0)
        {
            return null;
        }

        StoredMessage? tail = null;
        await foreach (var message in store.ReadAsync(sessionId, Math.Max(1, last - 3), last, ct).ConfigureAwait(false))
        {
            tail = message;
        }

        return tail is null ? null : DeriveStatus(tail.Message);
    }

    private static SubAgentStatus? DeriveStatus(ChatMessage message)
    {
        switch (message.Role)
        {
            case MessageRole.Tool:
                SubAgentStatus? seen = null;
                foreach (var block in message.Content)
                {
                    if (block is not ToolResultBlock result)
                    {
                        continue;
                    }

                    if (result.Content.TrimStart().StartsWith("Cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        return SubAgentStatus.Stopped;
                    }

                    if (result.IsError)
                    {
                        seen = SubAgentStatus.Failed;
                    }
                }

                return seen;
            case MessageRole.Assistant:
                var text = false;
                foreach (var block in message.Content)
                {
                    switch (block)
                    {
                        case ToolCallBlock:
                            return SubAgentStatus.Failed;
                        case TextBlock content when content.Text.Trim().Length > 0:
                            text = true;
                            break;
                    }
                }

                return text ? SubAgentStatus.Completed : null;
            default:
                return null;
        }
    }

    public void Tick()
    {
        TickSubAgentRoster();
        foreach (var agent in subAgents)
        {
            agent.Tick();
        }

        // The root transcript's own clock: its meta line's steps, stages and wall clock, and the running stage's numbers, move
        // on the same beat as everything else in the tab.
        Transcript.TickTurnClock();
        backgroundJobsPanel.Tick(DateTimeOffset.Now);
        TickLiveTools();
    }

    /// <summary>
    /// Stops the running turn: Stop lands at once (the tab leaves running, working goes and waiting queue messages resume
    /// when the interrupted run ends), while a stop the run does not confirm within <see cref="StopConfirmTimeout"/> puts
    /// the run back and says so. On a root tab the stop reaches the whole tree: the user sessions opened under this root
    /// stop with it, and an interjection they never saw is not delivered later.
    /// </summary>
    public void Cancel() => Cancel(allowTakeBack: true);

    internal void Cancel(bool allowTakeBack)
    {
        redirectText = null;
        if (!allowTakeBack)
        {
            takeBackRequested = false;
        }

        if (turnExecuting && !stopPending && !disposed)
        {
            takeBackRequested = allowTakeBack && CanTakeBackStoppedTurn();
            BeginOptimisticStop();
        }

        CancelTurn();
        CancelLocalCommand();
        CancelCompaction();
        runtime?.CancelCompaction();
        if (!disposed)
        {
            runtime?.StopBackgroundChildren(parentSessionId: null, SessionStrings.SubagentStoppedByUser);
        }

        RefreshCanSend();
    }

    /// <summary>
    /// Whether the running turn can be taken back on an explicit Stop (the OpenCode TUI interrupt behavior): the user has
    /// not typed or attached a new draft, no prompt is waiting in the queue or inbox, and the turn is a person's own root
    /// prompt rather than an automation, receipt or synthetic delivery. Whether the model actually answered is checked when
    /// the interrupted run settles.
    /// </summary>
    private bool CanTakeBackStoppedTurn() =>
        !disposed && !isReadOnlyView && !automationTurn && Info.ParentSessionId is null
        && historyStore is not null && !HasDraft() && queued.Count == 0
        && runtime?.HasUndeliveredInterjections != true
        && !revertInProgress && !revertSettling && pendingRevert is null
        && turnCard is { Prompt: { SyntheticSource: null, Receipt: false } prompt, UserMessage: not null }
        && !prompt.IsEmpty;

    /// <summary>
    /// Stop lands on the press: the tab leaves running at once, Stop turns back into Send, the turn's working row and live
    /// line go away, and waiting queue messages resume when the interrupted run ends. The server-side interrupt is the
    /// cancellation of the running turn; its end confirms the stop. A run that has not confirmed within
    /// <see cref="StopConfirmTimeout"/> is put back on screen and the user is told why.
    /// </summary>
    private void BeginOptimisticStop()
    {
        var attempt = ++stopAttempt;
        stopPending = true;
        stoppingCard = turnCard is { IsRunning: true } card ? card : null;
        stoppingCard?.MarkStopping();
        IsRunning = false;

        var timeout = new CancellationTokenSource();
        stopTimeout = timeout;
        _ = ConfirmStopTimeoutAsync(attempt, timeout);
    }

    private async Task ConfirmStopTimeoutAsync(int attempt, CancellationTokenSource timeout)
    {
        var expired = false;
        try
        {
            await Task.Delay(StopConfirmTimeout, timeout.Token).ConfigureAwait(true);
            expired = true;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            timeout.Dispose();
        }

        if (!expired || disposed || stopAttempt != attempt || !stopPending || !turnExecuting)
        {
            return;
        }

        stopPending = false;
        takeBackRequested = false;
        if (ReferenceEquals(stopTimeout, timeout))
        {
            stopTimeout = null;
        }

        stoppingCard?.ClearStopping();
        stoppingCard = null;
        if (!isRunning)
        {
            IsRunning = true;
        }
        else
        {
            RefreshCanSend();
        }

        notifications?.Notify(
            NotificationLevel.Warning,
            SessionStrings.SessionStopUnconfirmedTitleText(),
            SessionStrings.SessionStopUnconfirmedBodyText(),
            "stop-unconfirmed:" + SessionId);
    }

    private void ConfirmStop()
    {
        var timeout = stopTimeout;
        stopTimeout = null;
        timeout?.Cancel();
        stopPending = false;
        stoppingCard?.ClearStopping();
        stoppingCard = null;
    }

    private void CancelStopTimeout()
    {
        var timeout = stopTimeout;
        stopTimeout = null;
        timeout?.Cancel();
    }

    private void CancelLocalCommand() => localCommandCancellation?.Cancel();

    private void CancelCompaction()
    {
        try
        {
            compactionCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The compaction settled and disposed its cancellation before this late Stop reached it.
        }
    }

    private void CancelTurn()
    {
        try
        {
            turn?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Takes an interrupted turn that never answered back: removes its prompt and any partial tail from the store and
    /// transcript, puts the prompt back into the composer, and reloads the root context so the next turn does not see it.
    /// The worktree is left alone because the check that called this requires the model to have called no tool.
    /// </summary>
    private async Task<bool> TryTakeBackStoppedPromptAsync(TurnCardViewModel card, ComposerPrompt prompt, long userSeq, int turnNo)
    {
        if (disposed || isReadOnlyView || historyStore is not { } history || card.UserMessage is not { } userMessage
            || queued.Count > 0 || runtime?.HasUndeliveredInterjections == true)
        {
            return false;
        }

        revertInProgress = true;
        try
        {
            if (Transcript.TakeRoundsFrom(userMessage) is not { } removed)
            {
                return false;
            }

            if (userSeq > 0)
            {
                try
                {
                    var deleted = await BackgroundRead
                        .RunAsync(token => history.DeleteTurnAsync(SessionId, userSeq, turnNo, token), CancellationToken.None)
                        .ConfigureAwait(true);
                    if (!deleted)
                    {
                        if (!disposed)
                        {
                            Transcript.RestoreRounds(removed);
                        }

                        AppLogs.Session.ZLogWarning($"stopped turn of '{SessionId}' could not be taken back: the session no longer exists");
                        return false;
                    }
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    if (!disposed)
                    {
                        Transcript.RestoreRounds(removed);
                    }

                    AppLogs.Session.ZLogWarning($"stopped turn of '{SessionId}' could not be taken back: {exception.Message}");
                    return false;
                }
            }

            if (disposed)
            {
                // The store tail is already removed; the closing tab has no composer to restore.
                return true;
            }

            mentionDelivery = null;
            Composer.ClearSlotSession();
            if (!string.IsNullOrWhiteSpace(prompt.Text))
            {
                var before = Draft;
                Draft = ComposerDraft.Append(Draft, prompt.Text);
                if (prompt.MentionBlocks.Count > 0)
                {
                    var offset = string.IsNullOrWhiteSpace(before) ? 0 : Draft.Length - prompt.Text.Length;
                    Composer.AppendMentionBlocks(prompt.MentionBlocks, Draft, offset);
                }
            }
            else if (prompt.MentionBlocks.Count > 0)
            {
                Composer.AppendMentionBlocks(prompt.MentionBlocks, Draft, 0);
            }

            Composer.RestoreAttachments(prompt.Attachments);
            if (prompt.Orchestration.Mode != OrchestrationMode.Auto
                && Composer.Orchestrations.FirstOrDefault(option => option.Choice == prompt.Orchestration) is { } orchestration)
            {
                Composer.SelectedOrchestration = orchestration;
            }

            if (runtime is not null)
            {
                if (!runtime.ReloadRootFromStore())
                {
                    AppLogs.Session.ZLogWarning($"stopped turn of '{SessionId}' was taken back but the root context could not be reloaded");
                }
                else
                {
                    rootRebuilt = true;
                }
            }

            return true;
        }
        finally
        {
            revertInProgress = false;
            if (!disposed)
            {
                RefreshCanSend();
            }
        }
    }

    public void StopSubAgent(string agentId)
    {
        runtime?.SubAgentControl?.Stop(agentId, SessionStrings.SubagentStoppedByUser);
    }

    /// <summary>
    /// Under memory pressure, releases the root runtime's idle sub-agent histories beyond <paramref name="keepPerSession"/>
    /// most recently finished per owning session and retires the children the scheduler no longer holds from the live
    /// roster into the finished menu with their transcripts unloaded. Their sessions stay in the store and their stored
    /// state stays reusable: a later spawn rebuilds the chosen child from it. Running children and user-driven sessions stay.
    /// </summary>
    internal void TrimIdleSubAgents(int keepPerSession)
    {
        if (runtime is not { } live)
        {
            return;
        }

        // The trim is the scheduler's; the roster follows whatever it no longer holds in memory - including children it
        // already dropped when a later run filled the idle quota, and children whose window just expired.
        live.TrimIdleSubAgents(keepPerSession);
        var retired = false;
        for (var index = subAgents.Count - 1; index >= 0; index--)
        {
            var agent = subAgents[index];
            if (!agent.IsFinished || live.IsSubAgentResumable(agent.AgentId))
            {
                continue;
            }

            if (!finished.Contains(agent) && subAgents.Remove(agent))
            {
                subAgentById.TryRemove(agent.AgentId, out _);
                finished.Add(agent);
                retired = true;
            }

            agent.UnloadTranscript();
        }

        if (retired)
        {
            RaiseSubAgentRosterChanged();
        }
    }

    /// <summary>
    /// Opens a finished sub-agent as a read-only tab. Its transcript is replayed from the child session store when the
    /// in-memory one is empty, so it survives a restart.
    /// </summary>
    public void OpenFinished(SubAgentViewModel agent)
    {
        // Picking one from the finished list is an explicit "show me": a minimized bottom group opens.
        SubAgentsCollapsed = false;
        agent.IsReadOnly = true;
        OpenSubAgent(agent);
        if (agent.Transcript.IsEmpty)
        {
            _ = ReplayFinishedAsync(agent);
        }
    }

    /// <summary>
    /// A read-only finished sub-agent's tab closed: drops its replayed transcript only when the scheduler can no longer hand
    /// this child another task. A child still in its reuse pool keeps the transcript so a resumed run continues its rounds
    /// instead of starting over against the same stored turn metrics; once the pool drops it, opening the row replays from
    /// the child session store again.
    /// </summary>
    public void OnReadOnlySubAgentTabClosed(SubAgentViewModel agent)
    {
        if (agent.IsReadOnly && runtime?.IsSubAgentResumable(agent.AgentId) != true)
        {
            agent.UnloadTranscript();
        }
    }

    private async Task ReplayFinishedAsync(SubAgentViewModel agent)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            var replay = await agent.ReplayHistoryAsync(store, instrumentSources.TurnMetrics, CancellationToken.None).ConfigureAwait(true);
            LinkPendingBackgroundJobs();
            if (agent.Transcript.IsEmpty)
            {
                // The store kept nothing for this child: the tab says so rather than showing an empty timeline.
                agent.Transcript.AddNotice(SessionStrings.SubagentNoTranscriptText(), isError: true);
                return;
            }

            agent.Instruments.SeedHistory(replay.Usage, replay.ContextTokens);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            agent.Transcript.AddNotice(SessionStrings.SubagentReplayFailedText(exception.Message), isError: true);
        }
    }

    /// <summary>
    /// Idle with a draft to send, or with queued messages waiting (an empty send resumes the queue). A draft whose
    /// attachments the current model or provider cannot take blocks sending until they are removed (the composer shows why).
    /// </summary>
    private bool EvaluateCanSend() =>
        !isReadOnlyView && !isHandingOver && !isRunning && !gating && !IsCompacting && !localCommandRunning &&
        !revertInProgress && !revertSettling &&
        (HasDraft() ? !Composer.AttachmentsBlocked : HasSendableQueue());

    /// <summary>Something typed or attached: either is enough to send.</summary>
    private bool HasDraft() => !string.IsNullOrWhiteSpace(draft) || Composer.HasAttachments;

    /// <summary>Takes the draft (trimmed, command-expanded text, mention blocks and the attachments) out of the composer; null when empty.</summary>
    private ComposerPrompt? TakeDraft()
    {
        if (!HasDraft())
        {
            return null;
        }

        var raw = draft;
        var finalized = Composer.FinalizeSlotText(raw);
        var text = finalized.Trim();
        var skill = Composer.HasAttachments ? null : Composer.MatchSkillInvocation(text);
        var expanded = skill is null ? Composer.ExpandCommand(text) : text;
        if (string.IsNullOrWhiteSpace(expanded) && !Composer.HasAttachments)
        {
            // The template's untouched markers stripped to nothing: keep the draft and its slot session as ThinkRail does.
            return null;
        }

        // Mention materialization happens here, once, before the message enters the queue: a file read failure keeps the
        // draft and its picked state so the user can fix it; a success carries the materialized blocks through every path.
        // Ranges are tracked against the raw draft and remapped into the trimmed/expanded text.
        var mentionBlocks = Composer.TryTakeMentionBlocks(raw, expanded);
        if (mentionBlocks is null)
        {
            return null;
        }

        Composer.EndSlotSession(finalized);
        Draft = string.Empty;
        return new ComposerPrompt(expanded, Composer.TakeAttachments(), Composer.TakeOrchestration())
        {
            MentionBlocks = mentionBlocks,
            Skill = skill,
        };
    }

    /// <summary>
    /// Copies an outgoing message's attachments into the workspace's artifacts folder before the turn carries them: the bytes
    /// travel inline either way, so this is what leaves the user (and the agent) a file to open and to point at. Runs on a pool
    /// thread because decoding a large base64 payload is not a UI job, and best effort because a missing copy costs a click.
    /// </summary>
    private Task PersistAttachmentsAsync(ComposerPrompt prompt)
    {
        if (prompt.Attachments.Count == 0 || string.IsNullOrWhiteSpace(WorkDir))
        {
            return Task.CompletedTask;
        }

        var workspace = WorkDir;
        var attachments = prompt.Attachments;
        return Task.Run(() => AttachmentFiles.Persist(attachments, workspace));
    }

    private bool HasSendableQueue() => queued.Any(message => !message.IsInterjection);

    private bool CanSendWhileRunning() =>
        !isReadOnlyView && !isHandingOver && isRunning && HasDraft() && !Composer.AttachmentsBlocked && !localCommandRunning &&
        !revertInProgress && !revertSettling;

    /// <summary>
    /// "Handing over" (lifecycle section 2): set once the handover check passed, cleared when the handover finishes,
    /// fails or is cancelled. While set, nothing can be sent or queued; the draft stays where it is.
    /// </summary>
    public bool IsHandingOver
    {
        get => isHandingOver;
        internal set
        {
            if (isHandingOver == value)
            {
                return;
            }

            isHandingOver = value;
            OnPropertyChanged();
            RefreshCanSend();
            // A handover is one of this tab's busy sources: a delivery waiting for it looks again when it starts or ends.
            PulseIdle();
        }
    }

    /// <summary>What keeps the session busy; one flag per source, so the boolean busy check allocates nothing.</summary>
    [Flags]
    private enum BusySources
    {
        None = 0,
        Turn = 1 << 0,
        Rewind = 1 << 1,
        Compaction = 1 << 2,
        LocalCommand = 1 << 3,
        SubAgents = 1 << 4,
        Queue = 1 << 5,
        Interjections = 1 << 6,
        Handover = 1 << 7,
    }

    /// <summary>The busy sources right now; derived, never stored (see <see cref="BusyReasons"/> and <see cref="IsQuiescent"/>).</summary>
    private BusySources CurrentBusySources()
    {
        var busy = BusySources.None;
        if (HasActiveTurn)
        {
            busy |= BusySources.Turn;
        }

        if (revertInProgress || revertSettling || pendingRevert is not null)
        {
            busy |= BusySources.Rewind;
        }

        if (IsCompacting)
        {
            busy |= BusySources.Compaction;
        }

        if (localCommandRunning)
        {
            busy |= BusySources.LocalCommand;
        }

        if (subAgents.Any(CountsAsRunning))
        {
            busy |= BusySources.SubAgents;
        }

        if (queued.Count > 0)
        {
            busy |= BusySources.Queue;
        }

        if (runtime?.HasUndeliveredInterjections == true)
        {
            busy |= BusySources.Interjections;
        }

        if (isHandingOver)
        {
            busy |= BusySources.Handover;
        }

        return busy;
    }

    /// <summary>
    /// Why the session is busy (lifecycle section 2): a running turn, sub-agents running or waiting for a slot, queued
    /// composer messages, undelivered interjections, or a handover already under way. Empty = not busy. Derived, never
    /// stored; reading it takes nothing out of the queue.
    /// </summary>
    internal IReadOnlyList<string> BusyReasons()
    {
        var busy = CurrentBusySources();
        if (busy == BusySources.None)
        {
            return [];
        }

        var reasons = new List<string>(6);
        if ((busy & BusySources.Turn) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyTurn);
        }
        else if ((busy & BusySources.Rewind) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyRewind);
        }
        else if ((busy & BusySources.Compaction) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyCompacting);
        }

        if ((busy & BusySources.LocalCommand) != 0)
        {
            reasons.Add(SessionStrings.SessionLocalCommandBusy);
        }

        if ((busy & BusySources.SubAgents) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusySubAgents);
        }

        if ((busy & BusySources.Queue) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyQueued);
        }

        if ((busy & BusySources.Interjections) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyInterjections);
        }

        if ((busy & BusySources.Handover) != 0)
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyHandingOver);
        }

        return reasons;
    }

    /// <summary>
    /// A row the busy check has to wait for: a run that is really under way. A row replayed from the store whose run end the
    /// messages cannot prove is <em>finished</em> (its unknown outcome marks it so) even though its status field never left the
    /// queued default it starts with - counting that one made a reopened session, and every root holding it, look busy for
    /// good, with archive and promote greyed out and nothing running.
    /// </summary>
    internal static bool CountsAsRunning(SubAgentViewModel agent) =>
        !agent.IsFinished && agent.Status is SubAgentStatus.Running or SubAgentStatus.Queued;

    private void RefreshCanSend()
    {
        OnPropertyChanged(nameof(CanSendNow));
        OnPropertyChanged(nameof(QueuePaused));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(IsCompacting));
        CancelCommand.NotifyCanExecuteChanged();
        SendCommand.NotifyCanExecuteChanged();
        QueueCommand.NotifyCanExecuteChanged();
        InterjectCommand.NotifyCanExecuteChanged();
        RedirectCommand.NotifyCanExecuteChanged();

        // Every input of CanCompactNow (running, gating, handing over, compacting, read-only) changes through here.
        OnPropertyChanged(nameof(CanCompactNow));
        compactCommand?.NotifyCanExecuteChanged();

        // Same inputs decide whether a failed turn may be replayed.
        Transcript.RefreshRetry();
    }

    private async Task SendAsync(CancellationToken ignored)
    {
        // The user typing is the answer to the failure: an automatic continue that is still waiting gives way, so the next
        // turn is the one they asked for and not two turns racing for the same session.
        CancelAutoResume();
        if (TryTakePickedAgentCommand() || TryTakeLocalCommand())
        {
            return;
        }

        if (localCommandRunning)
        {
            return;
        }

        // Sending without a provider cannot run a turn: the shell shows the provider prompt and the draft stays put.
        if (!providers.IsConfigured)
        {
            ProviderConfigurationRequested?.Invoke();
            return;
        }

        var typed = draft.Trim();
        if (IsCompactCommand(typed) && !Composer.HasAttachments)
        {
            if (revertInProgress || revertSettling)
            {
                return;
            }

            if (pendingRevert is not null)
            {
                try
                {
                    await CommitPendingRevertAsync().ConfigureAwait(true);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    OnSendFailed(exception);
                    return;
                }
            }

            Composer.ClearSlotSession();
            Draft = string.Empty;
            queuePaused = false;
            await CompactNowAsync().ConfigureAwait(true);
            return;
        }

        ComposerPrompt prompt;
        if (TakeDraft() is { } composed)
        {
            prompt = composed;
        }
        else if (HasDraft())
        {
            // The draft could not be materialized (for example a file mention that failed to read): it stays in the composer.
            return;
        }
        else if (TakeQueued() is { } next)
        {
            prompt = next;
            typed = next.Text;
        }
        else
        {
            return;
        }

        queuePaused = false;
        // The user's own send: the delivery stop token has nothing to do with this turn, so nothing is forwarded.
        await RunTurnAsync(prompt, stop: CancellationToken.None).ConfigureAwait(true);
    }

    // --- compaction ---
    /// <summary>The composer command that compacts the root context now instead of sending a message.</summary>
    public const string CompactCommandText = "/compact";

    /// <summary>True while a local composer command is running; background tool jobs do not hold the host.</summary>
    private bool localCommandRunning;

    private CancellationTokenSource? localCommandCancellation;

    private CancellationTokenSource? compactionCancellation;

    /// <summary><c>/compact</c> in any case, alone on the line; <c>/compactfoo</c> or focus text is an ordinary message.</summary>
    internal static bool IsCompactCommand(string text) =>
        text.AsSpan().Trim().Equals(CompactCommandText.AsSpan(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether this live tab can take a manual compaction request.</summary>
    public bool CanCompactNow =>
        !disposed && !isReadOnlyView && runtime is not null && !isHandingOver && !localCommandRunning && !IsCompacting &&
        !revertInProgress && !revertSettling && pendingRevert is null;

    /// <summary>
    /// Manual compaction (<c>/compact</c>, the context gauge): summarizes the stored context into a checkpoint regardless
    /// of the ceiling and the automatic-compaction switch. During a running turn the request runs between model steps; an
    /// in-flight compaction merges this duplicate; the outcome is a notice. Stop cancels the pending or draining request.
    /// </summary>
    public async Task CompactNowAsync()
    {
        if (disposed || isReadOnlyView || runtime is not { } live || IsCompacting
            || revertInProgress || revertSettling || pendingRevert is not null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        compactionCancellation = cancellation;
        var ct = cancellation.Token;
        AgentContextMeasured? measured = null;
        var settled = new int[1];
        var native = new int[1];
        try
        {
            // The measurement arrives on a worker thread; it is only read after the await, back on the UI thread. The
            // request's own sink owns its compaction events in both idle and running turns, so the callback forwards them
            // through the same funnel the turn events use.
            var request = live.CompactNowAsync(
                value =>
                {
                    if (value is AgentContextMeasured context
                        && string.Equals(context.AgentId, "root", StringComparison.Ordinal))
                    {
                        Volatile.Write(ref measured, context);
                    }

                    if (value is AgentCompactionStarted or AgentCompactionDelta or AgentCompactionEnded
                        or AgentCompactionFailed or AgentCompactionInterrupted)
                    {
                        OnAgentEvent(value);
                        if (value is AgentCompactionEnded ended && ended.NativeJson is { Length: > 0 })
                        {
                            Volatile.Write(ref native[0], 1);
                        }

                        if (value is AgentCompactionEnded or AgentCompactionFailed or AgentCompactionInterrupted)
                        {
                            Volatile.Write(ref settled[0], 1);
                        }
                    }
                },
                ct);
            RefreshCanSend();
            // A compaction is one of this tab's busy sources: a delivery waiting for it looks again when it starts or ends.
            PulseIdle();
            var result = await request.ConfigureAwait(true)
                         ?? throw new CompactionFailedException("Compaction failed", errorType: "compaction.failed");
            if (Volatile.Read(ref settled[0]) == 0 && Volatile.Read(ref native[0]) == 0)
            {
                Transcript.AddNotice(SessionStrings.Compacted(result.TokensBefore, result.TokensAfter));
            }

            if (Volatile.Read(ref measured) is { } context)
            {
                Instruments.NoteContext(
                    context.AgentId,
                    context.ContextTokens,
                    context.UsableTokens,
                    context.TriggerTokens);
                NoteLiveUsage(context.AgentId, context.Usage);
                if (!IsRunning)
                {
                    agentUsage[context.AgentId] = context.Usage;
                }
            }
            else if (Volatile.Read(ref native[0]) == 0)
            {
                Instruments.NoteCompacted(result.TokensAfter);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref settled[0]) == 0 && !disposed)
            {
                Transcript.AddNotice(
                    CompactionStrings.Failed(CompactionStrings.InterruptedMessage()),
                    isError: true);
            }
        }
        catch (Exception exception) when (exception is CompactionFailedException or ProviderException or IOException or DbException or InvalidOperationException)
        {
            if (Volatile.Read(ref settled[0]) == 0 && !disposed)
            {
                var message = exception is CompactionFailedException { ErrorType: "compaction.interrupted" }
                    ? CompactionStrings.InterruptedMessage()
                    : exception.Message;
                Transcript.AddNotice(CompactionStrings.Failed(message), isError: true);
            }
        }
        finally
        {
            if (ReferenceEquals(compactionCancellation, cancellation))
            {
                compactionCancellation = null;
            }

            cancellation.Dispose();
            if (!disposed)
            {
                RefreshCanSend();
                PulseIdle();
                // Compaction events arrive through the Background coalescer; let its flush draw the compaction row before a
                // queued next turn opens a card after it.
                Dispatcher.UIThread.Post(ScheduleNext, DispatcherPriority.Background);
            }
        }
    }
    /// <summary>Consumes <c>/compact</c> typed while a turn runs or a queue control is chosen, queuing it without attachments.</summary>
    private bool TryTakeCompactCommand()
    {
        if (!IsCompactCommand(draft) || Composer.HasAttachments)
        {
            return false;
        }

        Composer.ClearSlotSession();
        Draft = string.Empty;
        queuePaused = false;
        _ = CompactNowAsync();
        return true;
    }

    /// <summary>
    /// Consumes the agent token the <c>/</c> picker inserted: removes it from the draft (the root agent was already
    /// switched when the row was picked) and returns true when nothing was left to send. Hand-typed <c>/agent args</c>
    /// text is not tracked and goes out as ordinary message text. The text after the token continues through the
    /// caller's normal send path.
    /// </summary>
    private bool TryTakePickedAgentCommand()
    {
        if (disposed || isReadOnlyView || Composer.StripPickedAgentToken(draft) is not { } remaining)
        {
            return false;
        }

        Composer.ClearSlotSession();
        if (string.IsNullOrWhiteSpace(remaining))
        {
            Draft = string.Empty;
            return true;
        }

        Draft = remaining;
        return false;
    }

    /// <summary>
    /// Consumes a local composer command (<c>/cd</c>, <c>/shell</c>) before any queue or turn path sees it. The command runs
    /// as a standalone action with no model turn; it is refused while a turn or child holds the host, and a refusal keeps
    /// the typed draft.
    /// </summary>
    private bool TryTakeLocalCommand()
    {
        if (Composer.HasAttachments || !ComposerSuggestions.TryReadCommand(draft, out var name, out var argument))
        {
            return false;
        }

        if (!string.Equals(name, "cd", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (disposed || isReadOnlyView || runtime is not { } live)
        {
            return true;
        }

        if (localCommandRunning)
        {
            Transcript.AddNotice(SessionStrings.SessionLocalCommandBusyText(), isError: true);
            return true;
        }

        if (argument.Length == 0)
        {
            Transcript.AddNotice(SessionStrings.SessionLocalCommandMissingArgumentText(), isError: true);
            ScheduleNext();
            return true;
        }

        if (!IsAutomationIdle || !live.CanRunLocalCommand)
        {
            Transcript.AddNotice(SessionStrings.SessionLocalCommandBusyText(), isError: true);
            ScheduleNext();
            return true;
        }

        var cancellation = new CancellationTokenSource();
        localCommandCancellation = cancellation;
        localCommandRunning = true;
        Composer.ClearSlotSession();
        Draft = string.Empty;
        queuePaused = false;
        RefreshCanSend();
        PulseIdle();
        _ = RunLocalCommandAsync(name, argument, live, cancellation);
        return true;
    }

    private async Task RunLocalCommandAsync(
        string name,
        string argument,
        SessionRuntime live,
        CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        try
        {
            if (string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase))
            {
                var result = await live.RunUserShellCommandAsync(argument, ct).ConfigureAwait(true);
                if (disposed)
                {
                    return;
                }

                Transcript.AddNotice(
                    SessionStrings.SessionShellFinishedText(argument, ToolRowViewModel.Compact(result.Output, 600)),
                    isError: result.IsError);
            }
            else
            {
                var directory = await live.MoveWorkingDirectoryAsync(argument, ct).ConfigureAwait(true);
                if (disposed)
                {
                    return;
                }

                ApplyWorkingDirectory(directory);
                Transcript.AddNotice(SessionStrings.SessionWorkingDirectoryChangedText(directory));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!disposed)
            {
                Transcript.AddNotice(SessionStrings.SessionStoppedText());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"local composer command '/{name}' failed: {exception.Message}");
            if (!disposed)
            {
                Transcript.AddNotice(LocText.Literal(exception.Message), isError: true);
            }
        }
        finally
        {
            localCommandRunning = false;
            if (ReferenceEquals(localCommandCancellation, cancellation))
            {
                localCommandCancellation = null;
            }

            cancellation.Dispose();
            if (!disposed)
            {
                RefreshCanSend();
                PulseIdle();
                ScheduleNext();
            }
        }
    }

    private void ApplyWorkingDirectory(string directory)
    {
        Info = Info with
        {
            WorkingDirectory = WorkspacePath.SamePath(directory, Info.WorkspacePath) ? null : directory,
        };
        Transcript.Workspace = directory;
        Composer.UpdateWorkspace(directory);
        OnPropertyChanged(nameof(WorkDir));
        WorkspaceDirectoryChanged?.Invoke(this);
    }

    // --- end compaction ---

    private void Queue()
    {
        if (TryTakePickedAgentCommand() || TryTakeLocalCommand() || TryTakeCompactCommand())
        {
            return;
        }

        if (TakeDraft() is not { } prompt)
        {
            return;
        }

        var queuedMessage = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
        AddQueued(queuedMessage, queued.Count);
        TrackNewInboxMessage(queuedMessage, prompt, SessionInboxDelivery.Queue);
        if (!isRunning)
        {
            ScheduleNext();
        }
    }

    /// <summary>
    /// Hands one receipt to the turn running in this tab, so it reaches the model at that turn's next tool-batch boundary (or
    /// the read the loop makes before the turn ends) instead of waiting for a turn of its own: the parent was about to answer
    /// "still running" about work that finished a second ago. <paramref name="fromSessionId"/> is the session whose turn
    /// produced the receipt; null for a spawned child's report, which belongs to no session.
    /// <para>False when no turn is running here (or this tab cannot run one any more) - the caller queues the receipt as the
    /// task it is, with the flag that marks the turn it starts as the receipt's own.</para>
    /// </summary>
    public bool TryAcceptReply(ChatMessage message, string? fromSessionId)
    {
        if (disposed || isReadOnlyView || runtime is not { } live || !isRunning || message is null)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(SessionRuntime.MessageText(message))
            && live.TryInterjectReply(message, fromSessionId) is not null;
    }

    /// <summary>
    /// Queues one prepared message - the checks panel's fix request, a receipt that arrived while this tab was busy - and
    /// starts it when the tab is idle. Returns false for a session that may not take messages any more.
    /// </summary>
    public bool TryQueueMessage(string text, Action? withdrawn = null, bool receipt = false) =>
        TryQueuePrepared(text, syntheticSource: null, syntheticDescription: null, withdrawn, receipt, [], []);

    /// <summary>Queues a typed receipt/report message, preserving its synthetic kind, source, label and attachments for
    /// the turn it starts. Unsupported message kinds are refused (the caller keeps the row) rather than flattened into
    /// plain user text.</summary>
    public bool TryQueueMessage(ChatMessage message, Action? withdrawn = null, bool receipt = false)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Kind is not (MessageKind.Standard or MessageKind.Synthetic))
        {
            return false;
        }

        var text = string.Join(
            "\n",
            message.Content.OfType<TextBlock>()
                .Where(static block => !TextAttachment.IsAttachment(block))
                .Select(static block => block.Text));
        var attachments = message.Content
            .Where(static block => block is ImageBlock or FileBlock || (block is TextBlock text && TextAttachment.IsAttachment(text)))
            .ToArray();
        var mentions = ComposerMentions.ExtractBlocks(message.Content);
        var synthetic = message.Kind == MessageKind.Synthetic;
        return TryQueuePrepared(
            text,
            synthetic ? message.Source ?? SyntheticSources.Background : null,
            synthetic ? message.Description : null,
            withdrawn,
            receipt,
            attachments,
            mentions);
    }

    private bool TryQueuePrepared(
        string text,
        string? syntheticSource,
        string? syntheticDescription,
        Action? withdrawn,
        bool receipt,
        IReadOnlyList<ContentBlock> attachments,
        IReadOnlyList<ContentBlock> mentions)
    {
        var trimmed = text.Trim();
        // A tab that can no longer run a turn (closed, read-only, taken over) must say so: the caller's fallback is the store,
        // where the message waits for the next resume instead of sitting in a queue nothing will ever drain.
        if (disposed || isReadOnlyView || runtime is null
            || (trimmed.Length == 0 && attachments.Count == 0 && mentions.Count == 0)
            || revertInProgress || revertSettling || pendingRevert is not null)
        {
            return false;
        }

        var prompt = new ComposerPrompt(trimmed, attachments)
        {
            MentionBlocks = mentions,
            Receipt = receipt,
            SyntheticSource = syntheticSource,
            SyntheticDescription = syntheticDescription,
        };
        var message = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
        if (withdrawn is not null)
        {
            reviewWithdrawn.Add(message, withdrawn);
        }

        AddQueued(message, queued.Count);
        TrackNewInboxMessage(message, prompt, SessionInboxDelivery.Queue);
        if (!isRunning)
        {
            ScheduleNext();
        }

        return true;
    }

    /// <summary>Idle in the lifecycle sense (section 2) and able to run a turn now: what an automation waits for.</summary>
    public bool IsAutomationIdle =>
        !disposed && !isReadOnlyView && runtime is not null && CurrentBusySources() == BusySources.None;

    /// <summary>The session can no longer take automation turns here: the tab closed, or it was taken over / archived / removed.</summary>
    public bool IsAutomationClosed => disposed || isReadOnlyView || runtime is null;

    /// <summary>False once nothing may be delivered here any more; the same condition as <see cref="IsAutomationClosed"/>.</summary>
    public bool CanHandOff => !IsAutomationClosed;

    /// <summary>
    /// Delivers a prepared message (the checks panel's fix request, a Mermaid block's failed diagram): a turn when the session
    /// is idle, otherwise the composer's draft, which is what a busy session can accept without a second turn starting behind
    /// the user's back. Returns true when a turn ran.
    /// </summary>
    public async Task<bool> HandMessageAsync(string message, LocText origin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (!CanHandOff)
        {
            return false;
        }

        if (!IsAutomationIdle)
        {
            QueueHandOff(message);
            return false;
        }

        try
        {
            var result = await RunAutomationTurnAsync(message, origin, agent: null).ConfigureAwait(true);
            if (result.Status is MailboxStatus.Completed or MailboxStatus.TurnFailed)
            {
                return true;
            }

            // Withdrawn between the idle check and the turn (the tab was taken over, archived or removed): the message was
            // not delivered and must not be lost, so it goes where a draft would.
            QueueHandOff(message);
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Session.ZLogWarning($"hand-off failed: {exception.Message}");
            QueueHandOff(message);
            return false;
        }
    }

    /// <summary>Queues a handed-over message after the user's draft instead of replacing it.</summary>
    private void QueueHandOff(string message)
    {
        Composer.ClearSlotSession();
        Draft = ComposerDraft.Append(Draft, message);
    }

    /// <summary>
    /// Runs <paramref name="text"/> as a turn on behalf of an automation; the caller checked <see cref="IsAutomationIdle"/>.
    /// A rejected turn never lands in the user's draft or queue: it is reported as withdrawn instead.
    /// <para><paramref name="stop"/> is an outer stop this turn shares (a delivered turn's own token): cancelling it cancels the
    /// turn exactly like the tab's stop button does.</para>
    /// </summary>
    public Task<MailboxResult> RunAutomationTurnAsync(string text, LocText origin, AgentDefinition? agent) =>
        RunAutomationTurnCoreAsync(text, origin, agent, CancellationToken.None);

    /// <summary>The turn itself, with the outer stop a delivered turn brings (the interface member passes none).</summary>
    private async Task<MailboxResult> RunAutomationTurnCoreAsync(
        string text,
        LocText origin,
        AgentDefinition? agent,
        CancellationToken stop)
    {
        if (!IsAutomationIdle)
        {
            return new MailboxResult(MailboxStatus.Withdrawn, AutomationStrings.AutomationsSessionBusy);
        }

        automationTurn = true;
        // Marked on the instance this turn started on, not on the field, and keyed by this session: the runtime serves the
        // root's tab and every agent tab of it, so a user working in another tab must still be asked, and a turn that outlives
        // its tab must stay unattended. Reading the field again in the finally would miss a tab taken over mid-turn.
        var turnRuntime = runtime;
        turnRuntime?.MarkUnattendedTurn(Info.Id, true);
        automationRejected = false;
        rootFailure = null;
        lastTurnError = null;
        turnRootFailure = null;
        turnRootQuota = null;
        turnRan = false;
        Transcript.AddNotice(origin);
        if (agent is not null)
        {
            ApplyRootDefinition(agent, agent.Model);
            automationModel = agent.Model;
        }

        try
        {
            await RunTurnAsync(ComposerPrompt.FromText(text), stop).ConfigureAwait(true);
        }
        finally
        {
            automationTurn = false;
            turnRuntime?.MarkUnattendedTurn(Info.Id, false);
            automationModel = null;
            if (agent is not null && !disposed)
            {
                // The override was for this turn only: the session goes back to the agent its composer has selected.
                ApplyRootDefinition(Composer.CurrentDefinition(), Composer.SelectedModel);
            }
        }

        if (automationRejected)
        {
            return new MailboxResult(MailboxStatus.Withdrawn, AutomationStrings.AutomationsSessionUnavailable);
        }

        if (disposed && !turnRan)
        {
            return new MailboxResult(MailboxStatus.Withdrawn, AutomationStrings.AutomationsSessionClosed);
        }

        if (lastTurnError is { IsEmpty: false } failure)
        {
            return failure.Equals(SessionStrings.SessionStoppedText())
                ? new MailboxResult(MailboxStatus.Withdrawn, AutomationStrings.AutomationsSessionTurnStopped)
                : new MailboxResult(MailboxStatus.TurnFailed, failure.Resolve()) { Quota = turnRootQuota };
        }

        if (turnRootQuota is { } quota)
        {
            return new MailboxResult(MailboxStatus.TurnFailed, turnRootFailure ?? quota.Message) { Quota = quota };
        }

        return (turnRootFailure ?? rootFailure) is { } error
            ? new MailboxResult(MailboxStatus.TurnFailed, error)
            : turnRan
                ? new MailboxResult(MailboxStatus.Completed)
                : new MailboxResult(MailboxStatus.Withdrawn, AutomationStrings.AutomationsSessionUnavailable);
    }

    /// <summary>Starts a sub-agent under this session outside a turn (automations); its tab appears like a tool-spawned one.</summary>
    public Task<ChildAgentResult> LaunchChildAsync(string kind, string task, CancellationToken ct) =>
        runtime is { } live && !IsAutomationClosed
            ? live.SpawnChildAsync(kind, task, OnAutomationChildEvent, ct)
            : Task.FromException<ChildAgentResult>(new InvalidOperationException(AutomationStrings.AutomationsSessionUnavailable));

    /// <summary>Remembers which child an automation launched (its direct child of the session's agent), then handles the event as usual.</summary>
    private void OnAutomationChildEvent(AgentEvent value)
    {
        if (value is AgentSubAgentStarted { AgentId: "root" } started)
        {
            automationChildIds[started.ChildId] = 0;
        }

        OnAgentEvent(value);
    }

    private void Interject()
    {
        if (TryTakePickedAgentCommand() || TryTakeLocalCommand() || TryTakeCompactCommand())
        {
            return;
        }

        if (TakeDraft() is not { } prompt)
        {
            return;
        }

        if (prompt.Skill is not null)
        {
            // A skill activation runs in its own turn; an interjection would lose the skill kind.
            var skillMessage = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            AddQueued(skillMessage, queued.Count);
            TrackNewInboxMessage(skillMessage, prompt, SessionInboxDelivery.Queue);
            if (!isRunning)
            {
                ScheduleNext();
            }

            return;
        }

        // Typing instead of answering supersedes the live question card (ThinkRail): the tool returns its pending marker
        // and ends the turn, and this message waits at the front of the queue to start the next turn as the user's reply.
        if (pendingQuestion is not null && isRunning && runtime is { } questioning && questioning.TrySupersedeQuestion())
        {
            _ = PersistAttachmentsAsync(prompt);
            var reply = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            AddQueued(reply, 0);
            TrackNewInboxMessage(reply, prompt, SessionInboxDelivery.Queue);
            return;
        }

        // Attachments travel with the interjection: the loop delivers text and attachments together at the next tool-batch
        // boundary. When no turn takes it, the message is queued normally. The chip keeps the instance, so the message can be
        // withdrawn (back into the composer) right up to the moment the loop hands it to the model. The inbox is the running
        // turn's own: the root's instance on a root tab, this tab's own agent-session instance on an agent-session tab (the
        // root's belongs to another conversation). A draft whose session row does not exist yet has no instance to reach, so
        // its message queues like the root's does before its turn starts.
        // The chip's later click opens the copy under the workspace, so the copy is started here too; it is not awaited because
        // the click that sent the interjection must not wait on a multi-megabyte decode.
        _ = PersistAttachmentsAsync(prompt);

        var delivered = isRunning && runtime is { } live
            ? live.TryInterject(prompt.Text, prompt.Attachments, prompt.MentionBlocks)
            : null;
        var front = queued.TakeWhile(message => message.IsInterjection).Count();
        var chip = new QueuedMessageViewModel(prompt, isInterjection: delivered is not null, WithdrawQueued, delivered, workspace: WorkDir);
        AddQueued(chip, delivered is not null ? front : 0);
        TrackNewInboxMessage(chip, prompt, SessionInboxDelivery.Steer);
        if (!isRunning)
        {
            ScheduleNext();
        }
    }

    private void Redirect()
    {
        if (TryTakePickedAgentCommand() || TryTakeLocalCommand() || TryTakeCompactCommand())
        {
            return;
        }

        if (TakeDraft() is not { } prompt)
        {
            return;
        }

        if (!isRunning)
        {
            queuePaused = false;
            var redirectQueued = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
            AddQueued(redirectQueued, 0);
            TrackNewInboxMessage(redirectQueued, prompt, SessionInboxDelivery.Queue);
            ScheduleNext();
            return;
        }

        redirectText = prompt;
        CancelTurn();
    }

    private void AddQueued(QueuedMessageViewModel message, int index)
    {
        queued.Insert(Math.Clamp(index, 0, queued.Count), message);
        OnQueueChanged();
    }

    /// <summary>
    /// Takes a waiting message back into the composer: a queued one leaves the queue, a pending interjection leaves the
    /// running turn as well (only while the loop has not delivered it — once the model has it, nothing can undo it), and both
    /// hand their text and attachments back for editing. The text appends to what the user already typed, never replaces it.
    /// </summary>
    private void WithdrawQueued(QueuedMessageViewModel message)
    {
        // Checked before anything is taken: a refusal has to leave both the chip and the composer exactly as they were.
        if (!CanRestoreAttachments(message))
        {
            RefuseWithdraw(SessionStrings.SessionComposerWithdrawAttachmentsFullText(), "withdraw-attachments");
            return;
        }

        if (message.Interjection is { } interjection && !WithdrawInterjection(interjection))
        {
            // The loop took it at a tool-batch boundary: the chip goes away on its own when AgentInterjected lands, so the
            // message is not restored (that would send it twice) and the user is told why nothing came back.
            RefuseWithdraw(SessionStrings.SessionComposerInterjectDeliveredText(), "interject-delivered");
            return;
        }

        queued.Remove(message);
        OnQueueChanged();
        NotifyWithdrawn(message);
        RemoveInboxForWithdrawn(message);

        if (!string.IsNullOrWhiteSpace(message.Text))
        {
            Composer.ClearSlotSession();
            var before = Draft;
            Draft = ComposerDraft.Append(Draft, message.Text);
            var offset = string.IsNullOrWhiteSpace(before) ? 0 : Draft.Length - message.Text.Length;
            Composer.AppendMentionBlocks(message.MentionBlocks, Draft, offset);
        }
        else if (message.MentionBlocks.Count > 0)
        {
            Composer.AppendMentionBlocks(message.MentionBlocks, Draft, 0);
        }

        Composer.RestoreAttachments(message.Attachments);
    }

    /// <summary>
    /// Takes one pending interjection back out of the turn that holds it: the root's own instance on a root tab, this tab's
    /// agent-session instance on an agent-session tab - the same inbox <see cref="Interject"/> handed it to.
    /// </summary>
    private bool WithdrawInterjection(Interjection interjection) => runtime?.TryWithdraw(interjection) == true;

    /// <summary>
    /// Whether the composer can take everything this message carries back. Images and files are capped per message and a
    /// withdrawal never drops one silently — an attachment lost on the way back would be gone for good.
    /// </summary>
    private bool CanRestoreAttachments(QueuedMessageViewModel message)
    {
        if (!message.HasAttachments)
        {
            return true;
        }

        var images = 0;
        var files = 0;
        foreach (var block in message.Attachments)
        {
            if (block is ImageBlock)
            {
                images++;
            }
            else
            {
                files++;
            }
        }

        return Composer.Attachments.Count + images <= ImageAttachmentRules.MaxImagesPerMessage
            && Composer.Files.Count + files <= FileAttachmentRules.MaxFilesPerMessage;
    }

    /// <summary>Says why a waiting message stays where it is; the message itself is untouched.</summary>
    private void RefuseWithdraw(LocText reason, string key) =>
        notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleWithdrawRefusedText(),
            reason,
            key + ":" + SessionId);

    private void NotifyWithdrawn(QueuedMessageViewModel message)
    {
        if (reviewWithdrawn.TryGetValue(message, out var withdrawn))
        {
            reviewWithdrawn.Remove(message);
            withdrawn();
        }
    }

    private void OnQueueChanged()
    {
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(HasComposerStrip));
        RefreshCanSend();
        // The queue is one of this tab's busy sources: a delivery waiting for it looks again when it grows or drains.
        PulseIdle();
        RemoteInboxChanged?.Invoke(SessionId);
    }

    /// <summary>Removes and returns the first queued (not interjected) message.</summary>
    private ComposerPrompt? TakeQueued()
    {
        var next = queued.FirstOrDefault(message => !message.IsInterjection);
        if (next is null)
        {
            return null;
        }

        queued.Remove(next);
        MarkInboxDelivered(next);
        reviewWithdrawn.Remove(next);
        OnQueueChanged();
        return next.Prompt;
    }

    /// <summary>
    /// After a turn: interjections the agent never reached go back to the front of the queue, then the redirect message
    /// or the head of the queue is sent on the next dispatcher pass (unless Stop paused the queue).
    /// </summary>
    private void ScheduleNext()
    {
        if (!isRunning && !turnExecuting)
        {
            // The undelivered interjections are this session's own inbox. Chips ahead of them were already delivered but
            // their UI event may still sit in the coalescer queue: they are marked delivered here too, so their inbox
            // rows do not survive as pending duplicates when the next turn starts.
            IReadOnlyList<Interjection> undelivered = runtime?.TakeUndeliveredInterjections() ?? [];
            var leftoverChips = queued.Where(static message => message.IsInterjection).ToList();
            foreach (var chip in leftoverChips)
            {
                queued.Remove(chip);
            }

            var nextChip = leftoverChips.Count - 1;
            for (var i = undelivered.Count - 1; i >= 0; i--)
            {
                var leftover = undelivered[i];
                var mentions = ComposerMentions.ExtractBlocks(leftover.Content);
                var prompt = new ComposerPrompt(leftover.Text, [.. leftover.Attachments])
                {
                    MentionBlocks = mentions,
                    // A receipt the turn never read is still a receipt: its next turn answers and cannot deliver back.
                    Receipt = leftover.FromSessionId is not null,
                    SyntheticSource = leftover.Kind == MessageKind.Synthetic ? leftover.Source ?? SyntheticSources.Background : null,
                    SyntheticDescription = leftover.Description,
                };
                var requeued = new QueuedMessageViewModel(prompt, isInterjection: false, WithdrawQueued, workspace: WorkDir);
                queued.Insert(0, requeued);
                string? leftoverId = null;
                if (nextChip >= 0)
                {
                    leftoverId = DetachInboxBinding(leftoverChips[nextChip--]);
                }

                if (leftoverId is not null)
                {
                    RebindCarriedInbox(requeued, leftoverId, SessionInboxDelivery.Queue);
                }
                else
                {
                    TrackNewInboxMessage(requeued, prompt, SessionInboxDelivery.Queue);
                }
            }

            for (var index = 0; index <= nextChip; index++)
            {
                MarkInboxDelivered(leftoverChips[index]);
            }

            OnQueueChanged();
        }

        if (disposed || isRunning || turnExecuting || isReadOnlyView || gating || IsCompacting ||
            localCommandRunning || revertInProgress || revertSettling || pendingRevert is not null)
        {
            return;
        }

        var redirect = redirectText;
        redirectText = null;
        if (redirect is null && (queuePaused || !HasSendableQueue()))
        {
            return;
        }

        scheduledNext++;
        Dispatcher.UIThread.Post(() => _ = RunNextAsync(redirect));
    }

    private async Task RunNextAsync(ComposerPrompt? redirect)
    {
        try
        {
            await RunNextCoreAsync(redirect).ConfigureAwait(true);
        }
        finally
        {
            // The posted action is only over once the turn it started has finished (or it decided to run nothing): holding
            // the count until here keeps the gap between taking the queue's head and entering the turn from reading quiet.
            scheduledNext--;
            RecheckQuiescence();
        }
    }

    private async Task RunNextCoreAsync(ComposerPrompt? redirect)
    {
        if (disposed)
        {
            return;
        }

        if (isRunning || turnExecuting || turnIdle is not null || gating || IsCompacting || localCommandRunning ||
            revertInProgress || revertSettling || pendingRevert is not null)
        {
            // Something else started in between: the redirect waits in the queue like any other message.
            if (redirect is not null)
            {
                var queuedRedirect = new QueuedMessageViewModel(redirect, isInterjection: false, WithdrawQueued, workspace: WorkDir);
                AddQueued(queuedRedirect, 0);
                TrackNewInboxMessage(queuedRedirect, redirect, SessionInboxDelivery.Queue);
            }

            return;
        }

        var prompt = redirect ?? (queuePaused ? null : TakeQueued());
        if (prompt is null)
        {
            return;
        }

        try
        {
            await RunTurnAsync(prompt).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            OnSendFailed(exception);
        }
    }

    /// <summary>Last agent event of the running turn, or the turn start (written off the UI thread).</summary>
    public DateTimeOffset LastActivityAt => new(Interlocked.Read(ref lastActivityTicks), TimeSpan.Zero);

    /// <summary>A tool call of any agent of the running turn has started and not finished (a build, a long command).</summary>
    public bool IsToolRunning => IsRunning && Volatile.Read(ref runningTools) > 0;

    private void ApplyRootDefinition(AgentDefinition? definition, ModelSettings selectedModel)
    {
        if (runtime?.SetRootDefinition(definition, definition?.Model ?? selectedModel) == true)
        {
            rootRebuilt = true;
        }
    }

    private async Task RunTurnAsync(ComposerPrompt prompt, CancellationToken stop = default)
    {
        await turnGate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            await RunTurnCoreAsync(prompt, stop).ConfigureAwait(true);
        }
        finally
        {
            turnGate.Release();
        }
    }

    private async Task RunTurnCoreAsync(ComposerPrompt prompt, CancellationToken stop = default)
    {
        if (disposed)
        {
            return;
        }

        if (revertInProgress || revertSettling)
        {
            if (automationTurn)
            {
                automationRejected = true;
            }
            else
            {
                RestorePrompt(prompt);
            }

            return;
        }

        var turnSource = stop.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(stop) : new CancellationTokenSource();
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        turn = turnSource;
        turnIdle = idle;
        var token = turnSource.Token;

        try
        {
            // Any turn starting is the end of an automatic continue's reason to exist — a queued message, a redirect, a review
            // request that queues one, the user's own send (which also cancels earlier, before the composer is read). Doing it
            // here rather than at each caller is what makes "a user message always wins" true for paths that never go through
            // SendAsync; the automatic round itself has already dropped its own pending token, so this is a no-op for it.
            CancelAutoResume();

            await PersistAttachmentsAsync(prompt).ConfigureAwait(true);

            if (token.IsCancellationRequested)
            {
                if (automationTurn)
                {
                    automationRejected = true;
                }
                else
                {
                    RestorePrompt(prompt);
                }

                return;
            }

            var text = prompt.Text;
            if (!await PassesTurnGateAsync(prompt, token).ConfigureAwait(true))
            {
                ScheduleNext();
                return;
            }

            if (disposed)
            {
                return;
            }

            if (revertInProgress || revertSettling || token.IsCancellationRequested)
            {
                if (automationTurn)
                {
                    automationRejected = true;
                }
                else
                {
                    RestorePrompt(prompt);
                }

                return;
            }

            // The turn-start check passed; only now does a staged rewind commit — a refused send keeps its Undo.
            try
            {
                await CommitPendingRevertAsync().ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (automationTurn)
                {
                    automationRejected = true;
                }
                else
                {
                    RestorePrompt(prompt);
                }

                throw;
            }

            if (disposed)
            {
                return;
            }

            if (revertInProgress || revertSettling || token.IsCancellationRequested)
            {
                if (automationTurn)
                {
                    automationRejected = true;
                }
                else
                {
                    RestorePrompt(prompt);
                }

                return;
            }

            var live = runtime!;
        turnRan = true;

        // This turn's own failure starts empty. The field is written on the agent's thread as each event arrives (and cleared
        // here), so what the turn end reads belongs to this turn: a stale text would make a turn that went through look failed.
        turnRootFailure = null;
        if (rootRebuilt)
        {
            rootRebuilt = false;
            agentUsage.Remove("root");
            liveUsage.Remove("root");
            agentStream.Remove("root");
        }

        TurnStarted?.Invoke(this, automationTurn);
        turnStartedAt = DateTimeOffset.Now;
        takeBackRequested = false;
        turnSawAnswer = false;
        Interlocked.Exchange(ref turnUserMessageSeq, 0);
        Interlocked.Exchange(ref lastActivityTicks, turnStartedAt.UtcTicks);
        Interlocked.Exchange(ref runningTools, 0);
        turnToolCalls = 0;
        Interlocked.Exchange(ref turnScriptCalls, 0);
        Interlocked.Exchange(ref turnInnerCalls, 0);
        Interlocked.Exchange(ref turnResultBytes, 0);
        Interlocked.Exchange(ref turnSpillCalls, 0);
        Interlocked.Exchange(ref turnSpilledBytes, 0);
        Interlocked.Exchange(ref turnHistoryReads, 0);
        Interlocked.Exchange(ref turnSearchReads, 0);
        turnRetryReason = null;
        Interlocked.Exchange(ref turnRetries, 0);
        Interlocked.Exchange(ref turnRetryWaitMs, 0);
        Instruments.RefreshCounters();
        if (prompt.SyntheticSource is { Length: > 0 } source
            && SyntheticNotice.TryCreate(text, source, prompt.SyntheticDescription) is { } syntheticNotice)
        {
            Transcript.AddSyntheticNotice(syntheticNotice);
            mentionDelivery = null;
        }
        else
        {
            var task = Transcript.AddUserMessage(
                prompt.Skill?.DisplayText ?? text,
                turnStartedAt,
                prompt.Attachments,
                mentions: prompt.MentionBlocks);
            mentionDelivery = MentionDelivery.Begin(prompt.Mentions, task);
        }

        var card = Transcript.BeginTurn(turnStartedAt);
        turnCard = card;

        // Kept on the card, not in a field: a retry re-sends exactly this turn's text and attachments, and a card that never
        // had a prompt (a replayed one) must not offer one.
        card.Prompt = prompt;
        // The turn's own model, stamped once and carried into its metrics row: the provider, the model id and the reasoning
        // step are the ones this turn runs with, so a chip change during the turn cannot relabel it.
        turnModel = TurnModel();
        card.NoteModel(
            turnModel.ProviderId is { Length: > 0 } provider ? provider : null,
            turnModel.Model is { Length: > 0 } model ? model : null,
            turnModel.Thinking);
        turnNumber = card.Round;
        turnExecuting = true;
        IsRunning = true;

        LocText? error = null;
        var turnNo = turnNumber;

        // Everything that can fail - the checkpoint read, the checkpoint begin and the turn itself - sits inside this
        // try, so a store or git failure can never leave the session marked as running.
        try
        {
            if (checkpoints is not null)
            {
                try
                {
                    var next = await BackgroundRead.RunAsync(t => checkpoints.NextTurnNumberAsync(SessionId, t), CancellationToken.None)
                        .ConfigureAwait(true);
                    turnNo = Math.Max(turnNo, next);
                    turnNumber = turnNo;
                    await Task.Run(() => checkpoints.BeginAsync(SessionId, turnNo, WorkDir, CancellationToken.None), CancellationToken.None)
                        .ConfigureAwait(true);
                }
                catch (Exception exception) when (IsCheckpointFailure(exception))
                {
                    checkpoints.ReportBeginFailure(SessionId, exception.Message);
                    NoteCheckpointFailure(SessionId, exception);
                }
            }

            await live.RunTurnAsync(
                    OrchestrationDirective.Apply(prompt.Orchestration, text),
                    prompt.Attachments,
                    OnAgentEvent,
                    token,
                    // A receipt never names the session: its first line is the other session's answer, not this one's task.
                    generateTitle: !automationTurn && !prompt.Receipt,
                    // A receipt is a task, but the session that answers one must not deliver back. The flag travels with the
                    // message (queue included) instead of being read off its text: the receipt marker is shared with sub-agent
                    // reports, and a user message that starts with it is still the user's.
                    receiptTurn: prompt.Receipt,
                    // An automation's message is synthetic task input, never the person's words: compaction keeps it as an
                    // input boundary instead of summarizing it as ordinary context.
                    syntheticSource: prompt.SyntheticSource ?? (automationTurn ? SyntheticSources.Automation : null),
                    syntheticDescription: prompt.SyntheticDescription,
                    skill: prompt.Skill,
                    mentions: prompt.MentionBlocks)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            error = SessionStrings.SessionStoppedText();
        }
        catch (Exception exception) when (IsCheckpointFailure(exception) || exception is ProviderException)
        {
            error = LocText.Literal(exception.Message);
        }
        finally
        {
            try
            {
                var takeBack = takeBackRequested
                    && stopPending
                    && token.IsCancellationRequested
                    && (error is null || error.Equals(SessionStrings.SessionStoppedText()))
                    && !turnSawAnswer
                    && queued.Count == 0
                    && runtime?.HasUndeliveredInterjections != true
                    && card.UserMessage is not null
                    && Transcript.ContainsUserMessage(card.UserMessage);
                takeBackRequested = false;
                var tookBack = takeBack
                    && await TryTakeBackStoppedPromptAsync(card, prompt, Interlocked.Read(ref turnUserMessageSeq), turnNo).ConfigureAwait(true);

                // A turn that ended by itself is worth interrupting the user for; the transcript line alone is missed
                // as soon as another session (or another window) has the focus. A cancellation is the user's own doing.
                if (error is { IsEmpty: false } failure && !failure.Equals(SessionStrings.SessionStoppedText()))
                {
                    notifications.Notify(NotificationLevel.Error, NotificationsStrings.NotificationsTitleTurnFailedText(), failure, "turn-failed:" + SessionId);
                }

                lastTurnError = tookBack ? SessionStrings.SessionStoppedText() : error;
                var turnElapsed = DateTimeOffset.Now - turnStartedAt;

                if (!tookBack)
                {
                    // A root failure arrives as an event, not as an exception (the run wrapper turns every throw into
                    // AgentFailed), so without this the turn would close as *completed* and the one sentence the user needs
                    // would be a red line above a green checkmark. The metrics row keeps reading `error` itself, so what is
                    // stored stays the provider's own text.
                    var footnote = error ?? TurnFailureFootnote();
                    // A turn that ended without its completion event (failed, stopped) has no event to carry its spend: hand the
                    // card the counter difference before closing it, so the divider shows what the turn actually cost.
                    if (!footnote.IsEmpty)
                    {
                        NoteUncompletedTurnUsage(live);
                    }

                    Transcript.EndTurn(turnElapsed, footnote);
                    FinishMentionDelivery();

                    // The turn's own numbers, handed over as one struct channel write: no await, no query, no formatting, and a
                    // recorder that is missing or has no table costs nothing. The denominator of the strip counts every turn,
                    // so it is told here (a failed or unreported turn is still a turn the averages are spread over) - with the
                    // turn's own clock, so the summary's duration grows with the window instead of waiting for a reopen.
                    Instruments.NoteTurnEnded(turnNo, turnElapsed);
                    RecordTurnMetrics(turnNo, error);
                    if (checkpoints is not null)
                    {
                        try
                        {
                            await Task.Run(() => checkpoints.CompleteAsync(SessionId, turnNo, WorkDir, CancellationToken.None), CancellationToken.None)
                                .ConfigureAwait(true);
                        }
                        catch (Exception exception) when (IsCheckpointFailure(exception))
                        {
                            NoteCheckpointFailure(SessionId, exception);
                        }
                    }
                }
            }
            finally
            {
                takeBackRequested = false;
                ConfirmStop();
                turnExecuting = false;
                IsRunning = false;
                PulseIdle();
                TurnCompleted?.Invoke(this);
                ScheduleNext();

                // After the queue had its chance: a message the user already typed is the user's own answer to the failure,
                // and an automatic continue on top of it would be a second turn nobody asked for.
                ScheduleAutoResume();
            }
        }
        }
        finally
        {
            if (ReferenceEquals(turn, turnSource))
            {
                turn = null;
                turnSource.Dispose();
            }

            if (ReferenceEquals(turnIdle, idle))
            {
                turnIdle = null;
                idle.TrySetResult();
            }

            // The turn object is gone now: whether ScheduleNext or ScheduleAutoResume lined up more work after
            // TurnCompleted decides if this was actually the session's last piece of it.
            RecheckQuiescence();
        }
    }

    /// <summary>
    /// True when the turn that just ended did not finish on its own - it failed, or the user stopped it, and the transcript
    /// carries the reason as its footnote. The shell reads it to tell that ending from the ordinary one: a failed turn already
    /// announced itself in red, so the end-of-turn mark and toast belong to the other case only.
    /// </summary>
    public bool LastTurnFailed => lastTurnError is { IsEmpty: false };

    /// <summary>
    /// The turn-start check (6.3). A rejected text is never lost: it goes back into an empty draft, else to the front of
    /// the queue. A session the store no longer has as active turns read-only in place; a merge conflict pauses the queue.
    /// </summary>
    private async Task<bool> PassesTurnGateAsync(ComposerPrompt text, CancellationToken ct)
    {
        if (isReadOnlyView || runtime is null)
        {
            RestorePrompt(text);
            return false;
        }

        var gate = TurnGate;
        if (gate is null)
        {
            return true;
        }

        gating = true;
        RefreshCanSend();
        // The gate is one of this tab's busy sources while it reads: a delivery waiting for it looks again when it opens
        // and when it lets go.
        PulseIdle();
        TurnRejection rejection;
        try
        {
            rejection = await gate(ct).WaitAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (automationTurn)
            {
                automationRejected = true;
            }
            else
            {
                RestorePrompt(text);
            }

            return false;
        }
        finally
        {
            gating = false;
            RefreshCanSend();
            PulseIdle();
        }

        if (disposed)
        {
            return false;
        }

        if (rejection == TurnRejection.None)
        {
            return true;
        }

        if (automationTurn)
        {
            // An automation's text is not the user's: it is reported back as withdrawn, never parked in the composer.
            automationRejected = true;
        }
        else
        {
            RestorePrompt(text);
        }

        if (rejection is TurnRejection.TakenOver or TurnRejection.Removed)
        {
            Transcript.AddNotice(LifecycleStrings.LifecycleTurnTakenOverText(), isError: true);
            EnterReadOnly(Info with
            {
                Status = rejection == TurnRejection.Removed ? SessionStatus.Deleted : SessionStatus.Archived,
            });
        }
        else
        {
            queuePaused = true;
            Transcript.AddNotice(
                rejection == TurnRejection.WorkspaceOperating ? LifecycleStrings.LifecycleTurnWorkspaceOperatingText() : LifecycleStrings.LifecycleTurnMergeConflictText(),
                isError: true);
            OnQueueChanged();
        }

        return false;
    }

    /// <summary>Hands a prompt that could not start back to the user: the empty composer first, else the front of the queue.</summary>
    private void RestorePrompt(ComposerPrompt rejected)
    {
        if (!HasDraft() && rejected.Skill is null)
        {
            Composer.ClearSlotSession();
            Draft = rejected.Text;
            Composer.RestoreAttachments(rejected.Attachments);
            Composer.RestoreMentionBlocks(rejected.MentionBlocks, rejected.Text);
        }
        else
        {
            AddQueued(new QueuedMessageViewModel(rejected, isInterjection: false, WithdrawQueued, workspace: WorkDir), 0);
        }
    }

    /// <summary>Failures of the git snapshot or of the checkpoint store; the turn continues and the card says so.</summary>
    private static bool IsCheckpointFailure(Exception exception) =>
        exception is GitException or InvalidOperationException or IOException or InvalidDataException or ArgumentException or
        DbException or UnauthorizedAccessException;

    /// <summary>
    /// A checkpoint write or read for <paramref name="sessionId"/> failed: the turn itself goes on, the transcript says so
    /// inline, and the user is told once as a warning - a turn whose diff went missing is otherwise silent.
    /// </summary>
    private void NoteCheckpointFailure(string sessionId, Exception exception)
    {
        Transcript.AddNotice(SessionStrings.TurnCheckpointFailedText(exception.Message), isError: true);
        notifications.Notify(
            NotificationLevel.Warning,
            NotificationsStrings.NotificationsTitleTurnFailedText(),
            SessionStrings.TurnCheckpointFailedText(exception.Message),
            "checkpoint:" + sessionId);
    }

    private void OnSendFailed(Exception exception)
    {
        Transcript.AddNotice(SessionStrings.TurnFailedText(exception.Message), isError: true);
        notifications.Notify(
            NotificationLevel.Error,
            NotificationsStrings.NotificationsTitleTurnFailedText(),
            SessionStrings.TurnFailedText(exception.Message),
            "turn-failed:" + SessionId);
    }

    /// <summary>
    /// The running turn's failure as the card's own sentence, for the shape that never takes the exception path: a root failure
    /// reaches the shell as <c>AgentFailed</c> and is filed here by the event, so this is what makes the turn close as failed —
    /// and what the retry/continue affordance hangs off, since that is a footnote of a failed turn. It adds how much of the
    /// retry ladder was spent (the count is the only place either the transcript or the metrics row would ever show it).
    /// </summary>
    private LocText TurnFailureFootnote()
    {
        if (turnRootFailure is not { Length: > 0 } failure)
        {
            return default;
        }

        var retries = Volatile.Read(ref turnRetries);
        return retries == 0
            ? SessionStrings.TurnFailedText(failure)
            : SessionStrings.TurnFailedRetried(
                failure,
                retries,
                TimeSpan.FromMilliseconds(Volatile.Read(ref turnRetryWaitMs)));
    }

    /// <summary>
    /// Whether the failed turn's retry may run now: the session has to be writable and quiet, and no automation run may be
    /// attached — a <c>builtin.quota-resume</c> waiting for the reset already is the retry, and two would fight over the turn.
    /// </summary>
    private bool IsRetryableTurn() =>
        !disposed && !isReadOnlyView && !isRunning && !gating && !IsCompacting && !isHandingOver && !HasAutomationBanner &&
        !revertInProgress && !revertSettling && pendingRevert is null;

    /// <summary>
    /// Sends <paramref name="text"/> under <paramref name="orchestration"/> as a turn of its own, past the composer: the home
    /// page's flow cards, whose click or dialog was the user's confirmation. A session that cannot run a turn now is left as it is.
    /// </summary>
    public async Task StartFlowAsync(string text, OrchestrationChoice orchestration)
    {
        if (!IsRetryableTurn())
        {
            return;
        }

        try
        {
            await RunTurnAsync(new ComposerPrompt(text, [], orchestration)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            OnSendFailed(exception);
        }
    }

    /// <summary>
    /// Replays the failed turn: the same text and attachments the user sent, as one new user message and one new turn, through
    /// the ordinary turn path — so the turn gate, the queue's pause state and every failure path stay exactly as they are.
    /// </summary>
    private async Task RetryTurnAsync(TurnCardViewModel card)
    {
        if (card.Prompt is not { } prompt || !IsRetryableTurn())
        {
            return;
        }

        try
        {
            await RunTurnAsync(prompt).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The turn's own failures are already reported by RunTurnAsync; this is everything else (store, checkpoints host).
            OnSendFailed(exception);
        }
    }

    /// <summary>
    /// Continues the failed turn rather than replaying it: one message through the ordinary turn path, so the model reads the
    /// history it already built (tool results included) and nothing that ran is run again — exactly what a user does by typing
    /// "continue", which is what the turn gate, the queue and every failure path already handle. The sentence comes from the
    /// prompt slot, so a user who edits that text gets their own wording; a session with no template service falls back to the
    /// compiled default.
    /// </summary>
    private async Task ResumeTurnAsync(TurnCardViewModel card)
    {
        if (card.Prompt is null)
        {
            return;
        }

        await ContinueTurnAsync().ConfigureAwait(true);
    }

    private string ResumeText()
    {
        var text = runtime?.PromptText(Prompts.AppPromptSlotIds.OverloadContinue);
        return string.IsNullOrWhiteSpace(text) ? Prompts.AppPromptTexts.OverloadContinue : text;
    }

    /// <summary>
    /// Continues the failed turn by itself once the endpoint has had time to recover, instead of leaving the user to press
    /// "继续" on a busy endpoint. Only a failure the retry layer actually retried and lost on — an overloaded endpoint or a
    /// per-minute limit — earns this: both come back in about a minute, which is the same statement the ladder's last step
    /// makes. Everything else (a spent window, a 401, a refused shape) is not a wait, and the quota flow or the footnote's
    /// buttons already own it.
    ///
    /// <para>The wait is visible and cancellable: the banner names the countdown, its cancel button stops it, and typing
    /// anything sends the user's own turn instead (see <see cref="SendAsync"/>). The budget belongs to one episode — a turn
    /// that ends without this failure resets it — so a session that keeps working is not left with an exhausted count.</para>
    /// </summary>
    private void ScheduleAutoResume()
    {
        if (disposed || isReadOnlyView || isRunning || automationTurn || HasAutomationBanner || queued.Count > 0)
        {
            return;
        }

        // A turn that ended for any other reason ends the episode: the next overload starts from a full budget again.
        if (turnRootFailure is null || turnRetryReason is not (RetryReason.Overloaded or RetryReason.RateLimited))
        {
            autoResumeRounds = 0;
            return;
        }

        if (autoResumeRounds >= MaxAutoResumeRounds)
        {
            return;
        }

        autoResumeRounds++;
        var pending = new CancellationTokenSource();
        autoResumePending = pending;
        SetAutomationBanner(
            SessionStrings.TurnAutoResume((int)Math.Ceiling(AutoResumeDelay.TotalSeconds), autoResumeRounds, MaxAutoResumeRounds),
            CancelAutoResumeFromBanner);
        _ = RunAutoResumeAsync(pending);
    }

    private async Task RunAutoResumeAsync(CancellationTokenSource pending)
    {
        var token = pending.Token;
        try
        {
            await Task.Delay(AutoResumeDelay, token).ConfigureAwait(false);
            while (true)
            {
                // The turn itself has to start on the UI thread like any other: through the ordinary turn path, so the gate,
                // the queue and every failure path stay the ones a user's own continue would go through. A compaction or
                // gate still busy at the deadline holds the retry on the tab's own idle signal instead of dropping it.
                var wait = await Dispatcher.UIThread.InvokeAsync<Task?>(() =>
                {
                    if (!ReferenceEquals(autoResumePending, pending))
                    {
                        return null;
                    }

                    if (disposed || isReadOnlyView || isRunning || revertInProgress || revertSettling || pendingRevert is not null)
                    {
                        autoResumePending = null;
                        SetAutomationBanner(null, null);
                        return null;
                    }

                    if (IsCompacting || gating || isHandingOver)
                    {
                        return IdleSignal;
                    }

                    autoResumePending = null;
                    SetAutomationBanner(null, null);
                    _ = ContinueTurnAsync();
                    RecheckQuiescence();
                    return null;
                });
                if (wait is null)
                {
                    break;
                }

                await wait.WaitAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            pending.Dispose();
        }
    }

    /// <summary>Stops the automatic continue and clears its banner; a no-op when none is pending (an automation's banner stays).</summary>
    private void CancelAutoResume()
    {
        var pending = autoResumePending;
        if (pending is null)
        {
            return;
        }

        autoResumePending = null;
        pending.Cancel();
        SetAutomationBanner(null, null);
    }

    /// <summary>
    /// The banner's own cancel button. The core cancel stays silent because a send or a starting turn clears the pending
    /// continue right before becoming busy itself; a click from the banner is the only path where this may be the last
    /// busy source, so it is the one that re-reads quiescence.
    /// </summary>
    private void CancelAutoResumeFromBanner()
    {
        CancelAutoResume();
        RecheckQuiescence();
    }

    /// <summary>One continue message through the ordinary turn path; called by the button and by the automatic round alike.</summary>
    private async Task ContinueTurnAsync()
    {
        if (!IsRetryableTurn())
        {
            return;
        }

        try
        {
            await RunTurnAsync(ComposerPrompt.FromText(ResumeText())).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            OnSendFailed(exception);
        }
    }

    /// <summary>
    /// Worker-thread event sink; text is merged off-thread, everything else is queued to the frame coalescer. Internal
    /// because it is the one funnel every agent event enters through, and a test that drives the roster (start, finish,
    /// resume, retire) has no other way in - the runtime that normally calls it cannot be built without a model.
    /// </summary>
    internal void OnAgentEvent(AgentEvent value)
    {
        RemoteAgentEventSink?.Invoke(SessionId, value);
        Interlocked.Exchange(ref lastActivityTicks, DateTimeOffset.UtcNow.UtcTicks);
        // The moment the agent produced the event, on its own thread: the UI thread's flush can lag the whole tool call, and
        // a step whose start and finish share one flush would otherwise measure zero.
        var at = DateTimeOffset.Now;
        if (value is AgentToolStarted)
        {
            Interlocked.Increment(ref runningTools);
            if (string.Equals(value.AgentId, "root", StringComparison.Ordinal))
            {
                // Counted here — on the event thread — rather than in TrackTool, so a deferred Background flush cannot
                // make the turn's finally miss a call.
                Interlocked.Increment(ref turnToolCalls);
                turnSawAnswer = true;
            }
        }
        else if (value is AgentToolFinished finished)
        {
            if (finished.Executed)
            {
                CountToolCall(finished.Call.Name);
            }

            if (string.Equals(finished.AgentId, "root", StringComparison.Ordinal))
            {
                Interlocked.Add(ref turnResultBytes, ResultBytes(finished.Result));
                if (string.Equals(finished.Call.Name, "run_code", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref turnScriptCalls);
                }

                if (Core.Agents.SpillNote.TryParse(finished.Result.Content, out _, out var spilled))
                {
                    Interlocked.Increment(ref turnSpillCalls);
                    Interlocked.Add(ref turnSpilledBytes, spilled);
                }

                // Retrieval is what the shaping is judged against: the reads say whether the model found its way back through
                // the context it was given.
                NoteRetrievalCall(finished.Call);
            }

            if (Interlocked.Decrement(ref runningTools) < 0)
            {
                Interlocked.Exchange(ref runningTools, 0);
            }
        }
        else if (value is AgentInnerToolFinished innerFinished)
        {
            // A call a script made inside run_code: counted under the tool that ran it, exactly as the store's tally records it.
            // A call denied or refused before it ran never executed and is not counted.
            if (innerFinished.Inner.Outcome is InnerCallOutcome.Ok or InnerCallOutcome.Failed)
            {
                CountToolCall(innerFinished.Inner.Name);
            }
        }
        else if (value is AgentApprovalDenied)
        {
            // A denied call is terminal on its own (no finished follows it), so its in-flight counter leaves here too.
            if (Interlocked.Decrement(ref runningTools) < 0)
            {
                Interlocked.Exchange(ref runningTools, 0);
            }
        }

        if (value is AgentTextDelta rootText && IsRootAgent(rootText.AgentId))
        {
            if (!string.IsNullOrWhiteSpace(rootText.Text))
            {
                turnSawAnswer = true;
            }
        }
        else if (value is AgentCompactionStarted or AgentCompactionDelta or AgentCompactionEnded or AgentCompactionFailed
                 or AgentCompactionInterrupted && IsRootAgent(value.AgentId))
        {
            turnSawAnswer = true;
        }
        else if (value is AgentInterjected rootInterjection && IsRootAgent(rootInterjection.AgentId))
        {
            turnSawAnswer = true;
        }
        else if (value is AgentToolPersisted rootToolPersisted && IsRootAgent(rootToolPersisted.AgentId))
        {
            // A tool result persisted without a started event (an unknown or script-only call) is still an answer.
            turnSawAnswer = true;
        }

        switch (value)
        {
            case AgentRetryWait retry:
                // Counted here, on the event thread: the turn's failure is built in the turn's own finally, and the
                // coalesced UI copy of these events may still be queued behind the turn's await.
                if (string.Equals(retry.AgentId, "root", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref turnRetries);
                    Interlocked.Add(ref turnRetryWaitMs, (long)retry.Delay.TotalMilliseconds);
                    turnRetryReason = retry.Reason;
                }

                coalescer.Enqueue(new StampedEvent(value, at));
                break;
            case AgentUserMessagePersisted persisted when IsRootAgent(persisted.AgentId):
                Volatile.Write(ref turnUserMessageSeq, persisted.Seq);
                coalescer.Enqueue(new StampedUserPersisted(persisted, Volatile.Read(ref turnCard)?.UserMessage));
                break;
            case AgentFailed failed when string.Equals(failed.AgentId, "root", StringComparison.Ordinal):
                turnRootFailure = failed.Error;
                coalescer.Enqueue(new StampedEvent(value, at));
                break;
            case AgentFailed:
                coalescer.Enqueue(new StampedEvent(value, at));
                break;
            case AgentQuotaExhausted quota when string.Equals(quota.AgentId, "root", StringComparison.Ordinal):
                turnRootQuota = quota.Quota;
                // An automation's own turn gets the quota back in its mailbox result and decides itself (the resume run
                // waits again, others fail); only a user's turn starts a resume run.
                if (!automationTurn)
                {
                    coalescer.Enqueue(new StampedEvent(value, at));
                }

                break;
            case AgentCompactionStarted or AgentCompactionDelta or AgentCompactionEnded
                or AgentCompactionFailed or AgentCompactionInterrupted
                when string.Equals(value.AgentId, "root", StringComparison.Ordinal):
                var placement = Volatile.Read(ref turnCard) is { IsRunning: true } running ? running : null;
                coalescer.Enqueue(new StampedEvent(new StampedCompaction(value, placement), at));
                break;
            case AgentTextDelta delta:
                RouteDelta(value, delta.AgentId, delta.Text, earlyDeltas, at);
                break;
            case AgentThinkingDelta thinking:
                RouteDelta(value, thinking.AgentId, thinking.Text, earlyThinking, at);
                break;
            case AgentInterjected interjected when string.Equals(interjected.AgentId, "root", StringComparison.Ordinal):
                // A user's interjection belongs to the turn that took it, and this sink runs on that turn's thread: the card is
                // stamped here, before the coalescer's Background flush can lag past the end of the turn (the notice used to land
                // on whichever card happened to be current when the frame finally ran, i.e. on the next turn's). It travels through
                // the same FIFO the other events use - a stamped event, not a side-channel - so a batch larger than one flush keeps
                // its order.
                coalescer.Enqueue(new StampedEvent(new StampedInterjection(interjected, Volatile.Read(ref turnCard)), at));
                break;
            case AgentInnerToolFinished inner:
                // Counted here, on the event thread, like the other per-turn numbers; shown through the same FIFO as the
                // script's start event, so the running row always exists by the time one of its calls arrives.
                if (string.Equals(inner.AgentId, "root", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref turnInnerCalls);
                }

                coalescer.Enqueue(new StampedEvent(inner, at));
                break;
            case AgentToolProgress progress:
                // Not queued: a snapshot supersedes the one before it, the producer already throttles, and the UI reads the
                // latest one on its own tick (see SessionWorkspace.Tools.cs).
                NoteToolTail(progress.AgentId, progress.Call, progress.Tail);
                break;
            default:
                coalescer.Enqueue(new StampedEvent(value, at));
                break;
        }
    }

    /// <summary>
    /// One delta of an agent whose tab may not exist yet: it is parked in <paramref name="early"/> when the tab is missing,
    /// because a child's first deltas can overtake the <c>AgentSubAgentStarted</c> that is still queued for the dispatcher,
    /// and dropping them loses the start of the answer or of the reasoning. A delta whose tab exists joins the coalescer's
    /// FIFO so the text is drawn in the order it was produced, ahead of or behind the tool events it shares a turn with.
    /// </summary>
    private void RouteDelta(
        AgentEvent value,
        string agentId,
        string text,
        ConcurrentDictionary<string, StringBuilder> early,
        DateTimeOffset at)
    {
        if (Target(agentId) is not null)
        {
            coalescer.Enqueue(new StampedEvent(value, at));
            return;
        }

        var buffer = early.GetOrAdd(agentId, static _ => new StringBuilder());
        lock (buffer)
        {
            if (buffer.Length < EarlyDeltaLimit)
            {
                buffer.Append(text, 0, Math.Min(text.Length, EarlyDeltaLimit - buffer.Length));
            }
        }
    }

    /// <summary>Moves the parked text and reasoning of a starting agent into its transcript, oldest first.</summary>
    private void DrainEarlyDeltas(SubAgentViewModel agent)
    {
        Drain(agent, earlyDeltas, static (transcript, text) => transcript.QueueDelta(text));
        Drain(agent, earlyThinking, static (transcript, text) => transcript.QueueThinkingDelta(text));
        agent.Transcript.FlushPending();

        static void Drain(SubAgentViewModel agent, ConcurrentDictionary<string, StringBuilder> early, Action<TranscriptViewModel, string> merge)
        {
            if (!early.TryRemove(agent.AgentId, out var buffer))
            {
                return;
            }

            lock (buffer)
            {
                if (buffer.Length > 0)
                {
                    merge(agent.Transcript, buffer.ToString());
                }
            }
        }
    }

    private static bool IsRootAgent(string agentId) => string.Equals(agentId, "root", StringComparison.Ordinal);

    private TranscriptViewModel? Target(string agentId) =>
        IsRootAgent(agentId)
            ? Transcript
            : subAgentById.TryGetValue(agentId, out var agent) ? agent.Transcript : null;

    /// <summary>Drains the merged text of every transcript; runs once per coalesced flush and before each event.</summary>
    private void FlushAllPendingText()
    {
        Transcript.FlushPending();
        foreach (var agent in subAgents)
        {
            agent.Transcript.FlushPending();
        }

        foreach (var compaction in pendingCompactionViews)
        {
            compaction.Flush();
        }

        pendingCompactionViews.Clear();
    }

    /// <summary>
    /// The turn is over: every target the user pointed at that got no delivery is said once, in the transcript, and nothing is
    /// sent on the model's behalf (the user chose "tell me, do not send"). The bubble's mark already names what did go out.
    /// </summary>
    private void FinishMentionDelivery()
    {
        var delivery = mentionDelivery;
        mentionDelivery = null;
        if (delivery is null)
        {
            return;
        }

        foreach (var target in delivery.Undelivered())
        {
            Transcript.AddNotice(SessionStrings.MentionsNotDelivered(target), isError: true);
        }
    }

    /// <summary>This session's background tool jobs, running and retained recent ones, for the bottom panel and transcript.</summary>
    public ObservableCollection<BackgroundJobViewModel> BackgroundJobs => backgroundJobs;

    /// <summary>The singleton bottom tab's view model for this session.</summary>
    public BackgroundJobsPanelViewModel BackgroundJobsPanel => backgroundJobsPanel;

    public bool HasBackgroundJobs => backgroundJobs.Count > 0;

    public int RunningBackgroundJobCount
    {
        get
        {
            var count = 0;
            for (var index = 0; index < backgroundJobs.Count; index++)
            {
                if (backgroundJobs[index].IsRunning)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>Raised on the UI thread when a job starts, settles or is cleared, so the shell can sync the bottom tab.</summary>
    internal event Action? BackgroundJobsChanged;

    private const int MaxRetainedFinishedBackgroundJobs = 20;

    private void RaiseBackgroundJobsChanged()
    {
        OnPropertyChanged(nameof(HasBackgroundJobs));
        OnPropertyChanged(nameof(RunningBackgroundJobCount));
        BackgroundJobsChanged?.Invoke();
        RecheckQuiescence();
    }

    private BackgroundJobViewModel EnsureBackgroundJob(
        string id,
        string kind,
        string description,
        string sessionId,
        string ownerSessionId,
        string? agentId,
        string? callId,
        DateTimeOffset startedAt,
        TimeSpan elapsed,
        BackgroundJobState state,
        string? tail,
        string? body)
    {
        if (backgroundJobsById.TryGetValue(id, out var existing))
        {
            existing.ApplyDescription(description);
            return existing;
        }

        var job = new BackgroundJobViewModel(
            this,
            id,
            kind,
            description,
            sessionId,
            ownerSessionId,
            agentId,
            callId,
            startedAt,
            elapsed,
            state,
            tail,
            body,
            ++backgroundJobSequence);
        backgroundJobsById[id] = job;
        InsertBackgroundJob(job);
        return job;
    }

    /// <summary>
    /// The job list's one ordering rule: running jobs first, the finished ones after them, each group in start order
    /// (<see cref="BackgroundJobViewModel.Sequence"/>, never the list position a previous move left behind). Applied with
    /// moves so the list updates in place and keeps the selected row.
    /// </summary>
    private void OrderBackgroundJobs()
    {
        for (var target = 0; target < backgroundJobs.Count; target++)
        {
            var earliest = target;
            for (var index = target + 1; index < backgroundJobs.Count; index++)
            {
                if (ComesFirst(backgroundJobs[index], backgroundJobs[earliest]))
                {
                    earliest = index;
                }
            }

            if (earliest != target)
            {
                backgroundJobs.Move(earliest, target);
            }
        }
    }

    /// <summary>
    /// Places a new job at its ordered position in one insert, so starting a job never appends it past the finished rows and
    /// moves it back on a second collection notification.
    /// </summary>
    private void InsertBackgroundJob(BackgroundJobViewModel job)
    {
        var index = backgroundJobs.Count;
        while (index > 0 && ComesFirst(job, backgroundJobs[index - 1]))
        {
            index--;
        }

        backgroundJobs.Insert(index, job);
    }

    private static bool ComesFirst(BackgroundJobViewModel left, BackgroundJobViewModel right) =>
        left.IsRunning != right.IsRunning
            ? left.IsRunning
            : left.Sequence < right.Sequence;

    private void SeedBackgroundJobsFromRuntime()
    {
        if (runtime is null)
        {
            return;
        }

        foreach (var snapshot in runtime.TrackedBackgroundJobs())
        {
            var job = EnsureBackgroundJob(
                snapshot.Id,
                snapshot.Kind,
                snapshot.Description,
                snapshot.SessionId,
                snapshot.OwnerSessionId.Length > 0 ? snapshot.OwnerSessionId : SessionId,
                snapshot.AgentId,
                snapshot.CallId,
                snapshot.StartedAt,
                snapshot.Elapsed,
                snapshot.State,
                snapshot.Tail,
                snapshot.Body);
            if (!string.IsNullOrEmpty(snapshot.CallId))
            {
                backgroundJobLinks[(snapshot.AgentId ?? "root", snapshot.CallId)] = job;
                AttachBackgroundJobToStep(job);
            }
        }
    }

    private void StartBackgroundJob(AgentBackgroundJobStarted started)
    {
        if (backgroundJobsClosed)
        {
            return;
        }

        var startedAt = started.StartedAt == default ? DateTimeOffset.UtcNow : started.StartedAt;
        var elapsed = DateTimeOffset.UtcNow - startedAt;
        var job = EnsureBackgroundJob(
            started.JobId,
            started.Kind,
            started.Description,
            started.SessionId,
            started.ResolvedOwnerSessionId,
            started.AgentId,
            started.CallId,
            startedAt,
            elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero,
            BackgroundJobState.Running,
            tail: null,
            body: null);
        if (!string.IsNullOrEmpty(started.CallId))
        {
            backgroundJobLinks[(started.AgentId, started.CallId)] = job;
            AttachBackgroundJobToStep(job);
        }

        RaiseBackgroundJobsChanged();
    }

    private void ProgressBackgroundJob(AgentBackgroundJobProgress progress)
    {
        if (backgroundJobsById.TryGetValue(progress.JobId, out var job))
        {
            job.ApplyProgress(progress.Tail);
        }
    }

    private void FinishBackgroundJob(AgentBackgroundJobFinished finished)
    {
        if (backgroundJobsClosed && !backgroundJobsById.ContainsKey(finished.JobId))
        {
            return;
        }

        var state = finished.State;
        if (finished.IsError && state == BackgroundJobState.Completed)
        {
            state = BackgroundJobState.Error;
        }

        var job = EnsureBackgroundJob(
            finished.JobId,
            finished.Kind,
            finished.Description,
            finished.SessionId,
            finished.ResolvedOwnerSessionId,
            finished.AgentId,
            finished.CallId,
            DateTimeOffset.UtcNow - finished.Elapsed,
            finished.Elapsed,
            state,
            tail: null,
            body: finished.Body);
        job.ApplyFinished(state, finished.Elapsed, finished.Body);
        OrderBackgroundJobs();
        backgroundJobsPanel.NotifyJobStateChanged();
        if (!string.IsNullOrEmpty(finished.CallId))
        {
            backgroundJobLinks[(finished.AgentId, finished.CallId)] = job;
            AttachBackgroundJobToStep(job);
        }

        TrimRetainedBackgroundJobs();
        RaiseBackgroundJobsChanged();
    }

    private void ForgetBackgroundJob(BackgroundJobViewModel job)
    {
        backgroundJobsById.Remove(job.Id);
        if (backgroundJobLinks.Count == 0)
        {
            return;
        }

        List<(string AgentId, string CallId)>? stale = null;
        foreach (var entry in backgroundJobLinks)
        {
            if (ReferenceEquals(entry.Value, job))
            {
                (stale ??= []).Add(entry.Key);
            }
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                backgroundJobLinks.Remove(key);
            }
        }
    }

    private void TrimRetainedBackgroundJobs()
    {
        var finishedCount = 0;
        for (var index = 0; index < backgroundJobs.Count; index++)
        {
            if (backgroundJobs[index].IsFinished)
            {
                finishedCount++;
            }
        }

        if (finishedCount <= MaxRetainedFinishedBackgroundJobs)
        {
            return;
        }

        for (var index = 0; index < backgroundJobs.Count && finishedCount > MaxRetainedFinishedBackgroundJobs;)
        {
            var job = backgroundJobs[index];
            if (!job.IsFinished)
            {
                index++;
                continue;
            }

            backgroundJobs.RemoveAt(index);
            ForgetBackgroundJob(job);
            finishedCount--;
        }
    }

    private void AttachBackgroundJobToStep(BackgroundJobViewModel job)
    {
        if (string.IsNullOrEmpty(job.CallId))
        {
            return;
        }

        if (TranscriptForBackgroundJob(job)?.FindStep(job.CallId) is { } step)
        {
            step.AttachBackgroundJob(job);
        }
    }

    private TranscriptViewModel? TranscriptForBackgroundJob(BackgroundJobViewModel job)
    {
        if (string.Equals(job.SessionId, SessionId, StringComparison.Ordinal)
            || string.Equals(job.AgentId, "root", StringComparison.Ordinal))
        {
            return Transcript;
        }

        foreach (var agent in subAgentById.Values)
        {
            if (MatchesBackgroundJob(agent, job))
            {
                return agent.Transcript;
            }
        }

        foreach (var agent in finished)
        {
            if (MatchesBackgroundJob(agent, job))
            {
                return agent.Transcript;
            }
        }

        foreach (var agent in subAgents)
        {
            if (MatchesBackgroundJob(agent, job))
            {
                return agent.Transcript;
            }
        }

        return null;
    }

    private static bool MatchesBackgroundJob(SubAgentViewModel agent, BackgroundJobViewModel job) =>
        (!string.IsNullOrEmpty(job.AgentId) && string.Equals(agent.AgentId, job.AgentId, StringComparison.Ordinal))
        || (!string.IsNullOrEmpty(job.SessionId) && string.Equals(agent.ChildSessionId, job.SessionId, StringComparison.Ordinal));

    private void LinkBackgroundJobForCall(string agentId, string callId)
    {
        if (callId.Length > 0 && backgroundJobLinks.TryGetValue((agentId, callId), out var job))
        {
            AttachBackgroundJobToStep(job);
        }
    }

    internal void LinkPendingBackgroundJobs()
    {
        foreach (var job in backgroundJobLinks.Values)
        {
            AttachBackgroundJobToStep(job);
        }
    }

    internal void CancelBackgroundJob(BackgroundJobViewModel job)
    {
        if (runtime is not null)
        {
            runtime.CancelBackgroundJob(SessionId, job.Id);
        }
    }

    internal void ClearCompletedBackgroundJobs()
    {
        var removed = false;
        for (var index = backgroundJobs.Count - 1; index >= 0; index--)
        {
            var job = backgroundJobs[index];
            if (!job.IsFinished)
            {
                continue;
            }

            backgroundJobs.RemoveAt(index);
            ForgetBackgroundJob(job);
            removed = true;
        }

        if (removed)
        {
            RaiseBackgroundJobsChanged();
        }
    }

    private void HandleOnUi(AgentEvent value)
    {
        // Every queued event carries the moment its agent produced it; an event that arrived through another path (a test,
        // a replayed stream) is stamped now.
        var at = DateTimeOffset.Now;
        if (value is StampedEvent carrier)
        {
            value = carrier.Event;
            at = carrier.At;
        }

        // Text and compaction deltas that are still coalesced belong above the row this event is about to add.
        // Consecutive deltas stay buffered so the whole burst becomes one append and one summary notification.
        if (value is not AgentTextDelta and not AgentThinkingDelta and not AgentCompactionDelta
            && value is not StampedCompaction { Event: AgentCompactionDelta })
        {
            FlushAllPendingText();
        }

        switch (value)
        {
            case AgentTextDelta delta:
                Target(delta.AgentId)?.QueueDelta(delta.Text);
                break;
            case AgentThinkingDelta thinking:
                Target(thinking.AgentId)?.QueueThinkingDelta(thinking.Text);
                break;
            case AgentSubAgentStarted started:
                StartSubAgent(started);
                break;
            case AgentSubAgentQueued queued:
                Find(queued.AgentId)?.MarkQueued();
                RaiseSubAgentCounters();
                OnAgentStateChanged();
                break;
            case AgentSubAgentRunning running:
                Find(running.AgentId)?.MarkRunning(running.At);
                RaiseSubAgentCounters();
                OnAgentStateChanged();
                break;
            case AgentSubAgentSteered steered:
                Find(steered.AgentId)?.MarkSteered(steered.Instruction, steered.DroppedToolCalls);
                OnAgentStateChanged();
                break;
            case AgentSubAgentFollowUpQueued followUp:
                Find(followUp.AgentId)?.MarkFollowUp(followUp.Instruction, followUp.Pending);
                OnAgentStateChanged();
                break;
            case AgentSubAgentFinished subFinished:
                FinishSubAgent(subFinished);
                break;
            case AgentBackgroundJobStarted backgroundStarted:
                StartBackgroundJob(backgroundStarted);
                break;
            case AgentBackgroundJobProgress backgroundProgress:
                ProgressBackgroundJob(backgroundProgress);
                break;
            case AgentBackgroundJobFinished backgroundFinished:
                FinishBackgroundJob(backgroundFinished);
                break;
            case AgentToolStarted started:
                // The row always appears, before the approval gate even runs; the live state only for a call that may still be
                // running (see TrackTool: the session's own agent needs a turn, a live child does not). A call the policy asked
                // about wears the waiting mark instead and gets its live state on AgentToolRunning, so a stop is only offered
                // once there is something to stop. The session clock reads the tail, so nothing is dispatched here.
                if (Card(started.AgentId)?.AddTool(started.Call, at, started.MessageSeq) is { } row)
                {
                    if (started.AwaitingApproval)
                    {
                        row.SetAwaitingApproval(true);
                    }
                    else if (TrackTool(started.AgentId, started.Call) is { } activity)
                    {
                        row.AttachLive(activity);
                    }

                    if (string.Equals(started.Call.Name, AskUserTool.Name, StringComparison.Ordinal))
                    {
                        row.OpenQuestionDock = RequestFocusQuestion;
                    }
                }

                LinkBackgroundJobForCall(started.AgentId, started.Call.Id);

                // The child's per-turn tool count lives here, on the dispatcher, where the events arrive in order: counting on
                // the producer thread would let a next turn's first call race ahead of the flush that closes this one.
                if (!string.Equals(started.AgentId, "root", StringComparison.Ordinal))
                {
                    subAgentToolCalls.AddOrUpdate(started.AgentId, 1, static (_, count) => count + 1);
                }

                break;
            case AgentInnerToolFinished inner:
                // The running script's live list; a call whose row is gone (the turn ended) has nothing left to show it on.
                if (liveTools.TryGetValue((inner.AgentId, inner.Call.Id), out var script))
                {
                    script.RecordInnerCall(inner.Inner);
                }

                break;
            case AgentToolRunning running:
                // The user said yes: the same row stops waiting and picks up its live state (tail, elapsed).
                if (Card(running.AgentId)?.RowOf(running.Call.Id) is { } runningRow)
                {
                    runningRow.SetAwaitingApproval(false);
                    if (TrackTool(running.AgentId, running.Call) is { } runningActivity)
                    {
                        runningRow.AttachLive(runningActivity);
                    }
                }

                break;
            case AgentToolResultAmended amended:
                Card(amended.AgentId)?.AmendTool(amended.Call, amended.Result);
                break;
            case AgentAssistantPersisted assistantPersisted:
                Card(assistantPersisted.AgentId)?.AttachAssistantPersisted(assistantPersisted.Seq, assistantPersisted.ThinkingBlocks);
                break;
            case AgentToolPersisted toolPersisted:
                Card(toolPersisted.AgentId)?.AttachToolPersisted(toolPersisted.CallId, toolPersisted.Seq);
                break;
            case AgentToolFinished finishedTool:
                FinishTool(finishedTool.AgentId, finishedTool.Call.Id);
                Card(finishedTool.AgentId)?.CompleteTool(finishedTool.Call, finishedTool.Result, at);
                // A successful delivery to a session this message pointed at marks the bubble with the number the receipt
                // will open with; anything else leaves the target on the turn-end list.
                mentionDelivery?.Delivered(finishedTool.Call, finishedTool.Result);
                // The strip's numbers read the same result the row does: a spill note names its saved file. A sub-agent
                // without a strip of its own simply has none to tell.
                InstrumentsOf(finishedTool.AgentId)?.NoteToolFinished(finishedTool.Result.Content);
                break;
            case AgentTurnCompleted completed:
                // The turn-start snapshots, read before AddTurnUsage replaces the instance counters: the child's turn row
                // differences the same pair the root's row does.
                var startUsage = agentUsage.TryGetValue(completed.AgentId, out var turnStartUsage) ? turnStartUsage : TokenUsage.Empty;
                var startStream = agentStream.TryGetValue(completed.AgentId, out var turnStartStream) ? turnStartStream : TimeSpan.Zero;
                AddTurnUsage(completed);
                CloseSubAgentTurn(completed, startUsage, startStream);
                break;
            case AgentNotice notice:
                // A note about how the turn went, not a failure: a toast, never an error card.
                notifications?.Notify(
                    NotificationLevel.Warning,
                    SessionStrings.TurnProviderNoticeTitleText(),
                    LocText.Literal(notice.Text),
                    "provider-notice:" + SessionId);
                Card(notice.AgentId)?.AddNotice(LocText.Literal(notice.Text), isError: false);
                break;
            case AgentRateLimitUpdated limit:
                // The account's windows, taken from whichever agent's request reported them: the meter is per account, not
                // per agent. The root's strip prices against the composer's provider; a child's tab reads the account of
                // the provider its own model runs on.
                InstrumentsOf(limit.AgentId)?.NoteRateLimit(
                    string.Equals(limit.AgentId, "root", StringComparison.Ordinal) ? Composer.ProviderId : Find(limit.AgentId)?.ProviderId,
                    limit.RateLimit);
                break;
            case AgentBudgetWait waiting:
                // A wait on the provider's local budget is why the turn is quiet, not something to interrupt the user
                // with: a line on the running turn, never a toast and never an error. Card() begins the root's turn when
                // no card exists yet, so the first request's wait has a place to show itself too.
                var waitingCard = Card(waiting.AgentId);
                waitingCard?.AbandonLiveMessage();
                waitingCard?.AddNotice(
                    RateLimitStrings.Waiting(waiting.ProviderId, waiting.Wait), isError: false);
                break;
            case AgentRetryWait retry:
                // Same shape, different owner: the endpoint refused the attempt and it is being sent again. One line per
                // attempt, because "which attempt of how many" is the only thing that separates a slow turn from a stuck
                // one; the line stays after the retry succeeds, so the transcript shows what the answer cost in waiting.
                var retriedCard = Card(retry.AgentId);
                retriedCard?.AbandonLiveMessage();
                retriedCard?.AddNotice(
                    RateLimitStrings.Retrying(retry.ProviderId, retry.Attempt, retry.Total, retry.Delay, retry.Reason),
                    isError: false);
                break;
            case AgentApprovalDenied denied:
                // The card the call already has is closed with the refusal (the matching ✗ a replayed transcript shows); only a
                // refusal whose call never opened a row becomes the notice about it. The live entry goes too: a policy that answers
                // Deny outright denies a call that was already tracked.
                FinishTool(denied.AgentId, denied.Call.Id);
                Card(denied.AgentId)?.DenyTool(denied.Call, SessionStrings.ToolDeniedText(denied.Call.Name), at);
                break;
            case StampedUserPersisted stamped:
                stamped.Message?.SetSeq(stamped.Event.Seq);
                break;
            case AgentUserMessagePersisted persisted when string.Equals(persisted.AgentId, "root", StringComparison.Ordinal):
                turnCard?.UserMessage?.SetSeq(persisted.Seq);
                break;
            case StampedCompaction stamped:
                HandleCompaction(stamped.Event, stamped.Card);
                break;
            case AgentCompactionStarted or AgentCompactionDelta or AgentCompactionEnded
                or AgentCompactionFailed or AgentCompactionInterrupted:
                HandleCompaction(value, RunningCard(value.AgentId));
                break;
            case AgentContextMeasured context:
                // A sub-agent has its own window and its own budget: its tab reads the same event Core sent it, through
                // the same instruments class the root's strip reads the root's from.
                var instruments = InstrumentsOf(context.AgentId);
                instruments?.NoteContext(context.AgentId, context.ContextTokens, context.UsableTokens, context.TriggerTokens);
                instruments?.NoteCacheTtl(context.CacheTtl);
                // The same event carries the spend of the request it measured, so the readings move once per request rather
                // than once per turn.
                NoteLiveUsage(context.AgentId, context.Usage);
                break;
            case StampedInterjection stamped:
                // An interjection whose owning turn card was stamped on the event's own thread (see OnAgentEvent).
                OnInterjected(stamped.Interjection, stamped.Card);
                break;
            case AgentInterjected interjected:
                OnInterjected(interjected);
                break;
            case AgentFailed failed when string.Equals(failed.AgentId, "root", StringComparison.Ordinal):
                // The root's failure is the turn's failure: the card's footnote says it (see TurnFailureFootnote), so a second
                // red line above it would only repeat the same sentence. A child has no turn of its own here and keeps the line.
                rootFailure = failed.Error;
                break;
            case AgentFailed failed:
                Card(failed.AgentId)?.AddNotice(LocText.Literal(failed.Error), isError: true);
                break;
            case AgentQuotaExhausted quota when string.Equals(quota.AgentId, "root", StringComparison.Ordinal):
                QuotaExhausted?.Invoke(this, quota.Quota);
                break;
        }
    }

    private void OnInterjected(AgentInterjected interjected) => OnInterjected(interjected, card: null);

    /// <summary>
    /// One delivered interjection: its chip leaves the strip and the turn card the user typed it into gains the notice.
    /// <paramref name="card"/> is that turn's card, stamped on the event's own thread (see <see cref="OnAgentEvent"/>) so a late
    /// frame cannot move the notice onto the next turn; a child's interjection passes null and takes its own transcript's card.
    /// </summary>
    private void OnInterjected(AgentInterjected interjected, TurnCardViewModel? card)
    {
        var attachments = interjected.Attachments ?? [];
        if (interjected.Kind == MessageKind.Standard
            && FindInterjectionChip(queued, interjected.Text, attachments) is { } chip)
        {
            queued.Remove(chip);
            MarkInboxDelivered(chip);
            OnQueueChanged();
        }
        else if (interjected.Kind == MessageKind.Synthetic
                 && FindInterjectionChip(queued, interjected.Text, attachments) is { } syntheticChip)
        {
            queued.Remove(syntheticChip);
            MarkInboxDelivered(syntheticChip);
            OnQueueChanged();
        }

        // A synthetic completion notice (background result, sub-agent report or session reply) stays a notice row on the card,
        // the same way OpenCode steers synthetic input at a step boundary instead of faking a user message.
        if (interjected.Kind == MessageKind.Synthetic
            && SyntheticNotice.TryCreate(interjected.Text, interjected.Source, interjected.Description) is { } synthetic)
        {
            (card ?? Card(interjected.AgentId))?.AddSyntheticNotice(synthetic);
            return;
        }

        // A user's own words read at body size in the primary colour and the whole text rides along for the note's hover.
        // Synthetic harness input keeps the muted caption so a receipt is never presented as something the user typed.
        var fromUser = interjected.Kind == MessageKind.Standard;
        (card ?? Card(interjected.AgentId))?.AddNotice(
            SessionStrings.SessionComposerInterjectedNoticeText(interjected.Text, attachments),
            fromUser: fromUser,
            fullText: string.IsNullOrWhiteSpace(interjected.Text) ? null : interjected.Text);
    }

    /// <summary>
    /// The pending interjection chip a delivered interjection belongs to: the first one with the same typed text (blank
    /// reads as none) and the very same attachment blocks — the loop reports the instances the chip handed over, so two
    /// attachment-only interjections are told apart. When no chip holds those instances (a chip carried over from another
    /// view), the first with the same text and attachment count is taken.
    /// </summary>
    internal static QueuedMessageViewModel? FindInterjectionChip(
        IEnumerable<QueuedMessageViewModel> chips,
        string text,
        IReadOnlyList<ContentBlock> attachments)
    {
        QueuedMessageViewModel? fallback = null;
        foreach (var chip in chips)
        {
            if (!chip.IsInterjection || !SameTypedText(chip.Text, text) || chip.Attachments.Count != attachments.Count)
            {
                continue;
            }

            if (SameBlocks(chip.Attachments, attachments))
            {
                return chip;
            }

            fallback ??= chip;
        }

        return fallback;
    }

    private static bool SameTypedText(string chipText, string deliveredText) =>
        string.IsNullOrWhiteSpace(chipText)
            ? string.IsNullOrWhiteSpace(deliveredText)
            : string.Equals(chipText, deliveredText, StringComparison.Ordinal);

    private static bool SameBlocks(IReadOnlyList<ContentBlock> left, IReadOnlyList<ContentBlock> right)
    {
        for (var index = 0; index < left.Count; index++)
        {
            if (!ReferenceEquals(left[index], right[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// <see cref="AgentTurnCompleted"/> carries the usage accumulated by that agent instance over all its turns, so the
    /// card gets the difference to the previous turn; a provider that reported nothing leaves the card showing "—".
    /// The same event carries the instance's cumulative streaming time, differenced the same way into the card's
    /// <see cref="TurnCardViewModel.StreamElapsed"/> — the divider's output rate divides by that, never by the wall clock.
    /// <para>The metrics row does not read this difference: it differences two snapshots of the instance counter itself
    /// (the root instance's live counters against <see cref="SessionRuntime.TurnBaseline"/>), so the row and the card agree
    /// but do not depend on the same flush timing, and a failed or stopped turn still records what it spent.</para>
    /// </summary>
    private void AddTurnUsage(AgentTurnCompleted completed)
    {
        var previous = agentUsage.TryGetValue(completed.AgentId, out var stored) ? stored : TokenUsage.Empty;
        agentUsage[completed.AgentId] = completed.Usage;
        var root = string.Equals(completed.AgentId, "root", StringComparison.Ordinal);
        var delta = Since(completed.Usage, previous);

        // The same difference for the streaming time. The counter is kept in step before the "nothing reported" return
        // below, so a later event's difference can never swallow this event's time, and the card is addressed without
        // Card(): a completion whose tokens stayed unknown still streamed, and it must not conjure a turn card just to add
        // a duration. Time only moves forward, so a counter that went backwards contributes nothing.
        var previousStream = agentStream.TryGetValue(completed.AgentId, out var streamed) ? streamed : TimeSpan.Zero;
        agentStream[completed.AgentId] = completed.StreamElapsed;
        if (completed.StreamElapsed > previousStream)
        {
            (root ? turnCard : Find(completed.AgentId)?.Transcript.Current)?.NoteStream(completed.StreamElapsed - previousStream);
        }

        // The readings were fed request by request; this observation closes the gap the requests left (or hands them the
        // whole turn when the provider reported only at its end). Told before the return below, because a turn whose card
        // arithmetic has nothing left can still be the one the strip has not seen.
        NoteLiveUsage(completed.AgentId, completed.Usage);

        // Nothing reported is not the same as zero spent: the strip and the card keep "—", and the metrics row keeps null, so
        // a turn whose only non-zero column is the hour-lived cache write still counts as reported.
        if (IsNothing(delta))
        {
            return;
        }

        // The card holds this turn's own share: the context window and the price belong to the model the composer shows, and
        // a sub-agent's usage stays on its own tab. The root's card is the turn's own card (see turnCard): a Background flush
        // arriving after the next turn began must not misdeliver the tokens.
        if (root)
        {
            // The session's tool set only exists once the first turn built the agent host, so the denominator is refreshed
            // after the turn that created it instead of before.
            Instruments.RefreshCounters();
            turnCard?.AddUsage(delta, completed.Stop);
        }
        else
        {
            Card(completed.AgentId)?.AddUsage(delta, completed.Stop);
        }

        NoteFullCacheRewrite(completed.AgentId, delta);
    }

    /// <summary>
    /// Feeds a reading from one observation of an instance's cumulative counters: the difference to what that reading was
    /// last told. Every model request reports one (<see cref="AgentContextMeasured"/>, then the turn's completion and a run's
    /// remainder), so the numbers move while a turn spends. An observation whose counter is all zeroes — a request nobody
    /// metered — moves nothing and leaves the baseline where it stands.
    /// </summary>
    internal void NoteLiveUsage(string agentId, TokenUsage current)
    {
        // Nothing to tell yet (a child whose tab is not built): the baseline stays where it is, so the whole of the counter is
        // still owed to the reading once it exists instead of being swallowed here.
        if (IsNothing(current) || InstrumentsOf(agentId) is not { } reading)
        {
            return;
        }

        var previous = liveUsage.TryGetValue(agentId, out var seen) ? seen : TokenUsage.Empty;
        // Kept in step before the emptiness check: a rebuilt instance's counter restarts from zero, and the next observation
        // must difference against the new scale rather than repeat the whole of it.
        liveUsage[agentId] = current;
        var delta = Since(current, previous);
        if (IsNothing(delta))
        {
            return;
        }

        reading.AddTurn(agentId, delta);
    }

    /// <summary>
    /// The readings' share of a run's terminal event: the run's own total (a per-run difference Core took) minus what the
    /// readings were already told since the run began, measured against their own baseline. A run whose requests all
    /// reported owes nothing; one that stopped between a request's spend and its measurement hands over the remainder.
    /// </summary>
    private void NoteLiveRunUsage(string agentId, TokenUsage runUsage, TokenUsage runStart)
    {
        if (InstrumentsOf(agentId) is not { } reading)
        {
            return;
        }

        var seen = liveUsage.TryGetValue(agentId, out var told) ? told : TokenUsage.Empty;
        var delta = UnreportedRunUsage(runUsage, seen, runStart);
        if (IsNothing(delta))
        {
            return;
        }

        liveUsage[agentId] = seen + delta;
        reading.AddTurn(agentId, delta);
    }

    /// <summary>The part of <paramref name="current"/> that <paramref name="previous"/> did not already have, per column.
    /// A counter that moved backwards (a rebuilt instance) contributes nothing.</summary>
    private static TokenUsage Since(TokenUsage current, TokenUsage previous) => new(
        Math.Max(0, current.InputTokens - previous.InputTokens),
        Math.Max(0, current.OutputTokens - previous.OutputTokens),
        Math.Max(0, current.CacheReadTokens - previous.CacheReadTokens),
        Math.Max(0, current.CacheWriteTokens - previous.CacheWriteTokens),
        Math.Max(0, current.CacheWrite1hTokens - previous.CacheWrite1hTokens));

    /// <summary>True when a usage reading carries nothing reported at all; every column counts, the hour-lived write included.</summary>
    private static bool IsNothing(TokenUsage usage) =>
        usage.InputTokens == 0 && usage.OutputTokens == 0 && usage.CacheReadTokens == 0 && usage.CacheWriteTokens == 0
        && usage.CacheWrite1hTokens == 0;

    /// <summary>
    /// Closes a live sub-agent's turn where the root's turn closes: the card keeps its own divider, its elapsed is the turn's
    /// own wall clock (from the completion event, slot-acquire to finish), and one metrics row is recorded under the child's
    /// session id - the row a reopened tab replays its elapsed, rate, status and model from, the same table the root's turns
    /// use. A turn that showed nothing on screen leaves no card to close; its run-end Finish still ends the transcript.
    /// </summary>
    private void CloseSubAgentTurn(AgentTurnCompleted completed, TokenUsage turnStartUsage, TimeSpan turnStartStream)
    {
        if (string.Equals(completed.AgentId, "root", StringComparison.Ordinal) || Find(completed.AgentId) is not { } agent)
        {
            return;
        }

        var card = agent.Transcript.Current;
        agent.Transcript.EndIsolatedTurn(completed.EndedAt - completed.StartedAt, null);
        if (card is null)
        {
            return;
        }

        subAgentLastCards[agent.AgentId] = card;
        agent.Instruments.NoteTurnEnded(card.Round, completed.EndedAt - completed.StartedAt);
        // Consumed here whether or not a row is written: a recorder that is not listening must not let one turn's calls
        // pile onto the next turn's first row.
        var tools = subAgentToolCalls.TryRemove(agent.AgentId, out var calls) ? calls : 0;
        if (metricsRecorder is { Enabled: true } recorder)
        {
            try
            {
                recorder.Record(TurnMetricsRowFactory.BuildForOutcome(
                    agent.ChildSessionId,
                    card.Round,
                    completed.StartedAt,
                    completed.EndedAt,
                    completed.Stop == StopReason.MaxTokens ? TurnMetricStatus.Limit : TurnMetricStatus.Completed,
                    error: null,
                    completed.Usage,
                    turnStartUsage,
                    completed.StreamElapsed,
                    turnStartStream,
                    tools,
                    agent.ProviderId,
                    agent.Model.Length == 0 ? null : agent.Model,
                    agent.Thinking,
                    lastSeq: completed.LastSeq is 0 ? null : completed.LastSeq,
                    stepsJson: card.StepsJson));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The writer promises never to throw; this belt stays for the same reason the root's does.
                AppLogs.Usage.ZLogWarning($"sub-agent turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// The live card's share of a turn that ended without an <c>AgentTurnCompleted</c>: the usage and stream time the turn's own
    /// counter moved since its baseline. Called only for a failed or stopped turn, where no completion event will add them;
    /// a rebuilt instance's counter is not comparable to the baseline and contributes nothing (the row says unknown).
    /// </summary>
    private void NoteUncompletedTurnUsage(SessionRuntime live)
    {
        if (Transcript.Current is not { } card)
        {
            return;
        }

        var end = live.ReadRootCounters();
        var baseline = live.TurnBaseline;
        if (!ReferenceEquals(end.Instance, baseline.Instance))
        {
            return;
        }

        var delta = Since(end.Usage, baseline.Usage);
        if (!IsNothing(delta))
        {
            card.AddUsage(delta, StopReason.EndTurn);
        }

        var stream = end.Stream - baseline.Stream;
        if (stream > TimeSpan.Zero)
        {
            card.NoteStream(stream);
        }
    }

    /// <summary>
    /// One metrics row for a child run that failed or was stopped mid-turn: it has no <c>AgentTurnCompleted</c>, so without
    /// this the tokens it burned before dying never reach the table the cost panel and the averages read. The usage is
    /// <c>turnUsage</c> — the part of the run this turn spent (the run remainder the card was just handed), never the whole
    /// run: a follow-up run can already have written a row for an earlier completed turn, and counting the run total again
    /// would bill that turn twice. A run that reported nothing stays unknown. The row names the run's last persisted position,
    /// the key a reopened transcript pairs it with its card by; a completed run already wrote its row through
    /// <c>CloseSubAgentTurn</c> and is skipped here.
    /// </summary>
    private void RecordUncompletedSubAgentMetrics(
        SubAgentViewModel agent,
        TurnCardViewModel card,
        TokenUsage turnUsage,
        AgentSubAgentFinished finished)
    {
        if (finished.Status == SubAgentStatus.Completed || metricsRecorder is not { Enabled: true } recorder)
        {
            return;
        }

        var tools = subAgentToolCalls.TryGetValue(agent.AgentId, out var calls) ? calls : 0;
        // The card is created on the UI thread and may be late; a start after the end would make the row's duration negative
        // and `SessionTurnHistory.From` would drop it. Fall back to the run's own elapsed start in that case.
        var startedAt = card.StartedAt <= finished.At ? card.StartedAt : finished.At - finished.Elapsed;
        try
        {
            recorder.Record(TurnMetricsRowFactory.BuildForOutcome(
                agent.ChildSessionId,
                card.Round,
                startedAt,
                finished.At,
                finished.Status == SubAgentStatus.Stopped ? TurnMetricStatus.Stopped : TurnMetricStatus.Failed,
                finished.Error,
                turnUsage,
                TokenUsage.Empty,
                TimeSpan.Zero,
                TimeSpan.Zero,
                tools,
                agent.ProviderId,
                agent.Model.Length == 0 ? null : agent.Model,
                agent.Thinking,
                lastSeq: finished.LastSeq is > 0 ? finished.LastSeq : null,
                stepsJson: card.StepsJson));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The writer promises never to throw; the row is never worth the ending that carries it.
            AppLogs.Usage.ZLogWarning($"uncompleted sub-agent turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// The model the turn about to start runs on: the automation agent's own model when it overrides the chip for this one
    /// turn, else the composer's pick. A definition that pins no provider keeps the composer's, which is where the host routes
    /// an unpinned model.
    /// </summary>
    private ModelSettings TurnModel()
    {
        if (automationModel is not { } actual)
        {
            return Composer.SelectedModel;
        }

        return actual.ProviderId is { Length: > 0 }
            ? actual
            : actual with { ProviderId = Composer.ProviderId is { Length: > 0 } chosen ? chosen : null };
    }

    /// <summary>
    /// Hands the turn's metrics to the app's background writer: one struct channel write, synchronous, and the only cost the
    /// turn end pays for its own metrics. The provider and the model are the composer's current choice by reference (the same
    /// ones the turn card and the strip price with); the error text is the one the footnote already shows; the two stream
    /// snapshots are field reads, so the stream duration costs the turn end one subtraction; and the row's seq is the root
    /// instance's own last persisted position, read under the same lock the counters are — the exact key a reopened
    /// transcript pairs this row by.
    /// </summary>
    private void RecordTurnMetrics(int turn, LocText? error)
    {
        if (metricsRecorder is not { Enabled: true } recorder)
        {
            return;
        }

        try
        {
            // The reading the turn is measured against is the one its own run sampled: the instance the runtime resolved
            // for this turn, before it wrote anything. A pre-turn reading of the view's is not a substitute - on the first
            // turn of a runtime there is no instance yet, and after a rebuild it is another one, so every such row lost its
            // position and its divider read "—" on every replay. The identity proof stays for the difference: an instance
            // rebuilt mid-turn starts from zero, so the old reading means nothing against it.
            var end = runtime?.ReadRootCounters() ?? RootCounters.None;
            var baseline = runtime?.TurnBaseline ?? RootCounters.None;
            var same = ReferenceEquals(end.Instance, baseline.Instance);
            var start = same ? baseline : RootCounters.None;
            recorder.Record(TurnMetricsRowFactory.Build(
                SessionId,
                turn,
                turnStartedAt,
                DateTimeOffset.UtcNow,
                error,
                turnRootFailure,
                // Both snapshots or neither: a rebuilt instance's counter restarts from zero, and subtracting the old
                // reading from the new counter would invent a turn that never spent that much. The row then reads unknown.
                same ? end.Usage : TokenUsage.Empty,
                same ? start.Usage : TokenUsage.Empty,
                end.Stream,
                start.Stream,
                turnToolCalls,
                turnModel.ProviderId is { Length: > 0 } provider ? provider : null,
                turnModel.Model is { Length: > 0 } model ? model : null,
                turnModel.Thinking,
                TurnMetricsRowFactory.TurnLastSeq(end.LastSeq, start.LastSeq, same),
                Transcript.Current?.StepsJson));
            LogTurnToolUsage(turn);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The writer promises never to throw, but a row is never worth a turn: this is the belt to that suspender.
            AppLogs.Usage.ZLogWarning($"turn metrics row not queued: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// One line per root turn with the three numbers that answer "did the shaping help, and is codemode used": how many
    /// tool calls, how many of them were scripts, and how many characters of result text they put into the conversation. It
    /// is a log line rather than a <c>turn_metrics</c> column on purpose: the columns need a schema migration and the
    /// contract around them, and the number is useful today without either. <c>scripts</c> is also the adoption signal the
    /// CodeMode question was missing — a ratio, not a total. The retrieval tail (<c>history_reads</c>/<c>search_reads</c>) is
    /// the other half of the spill numbers: <c>history_reads</c>/<c>search_reads</c> say how often the model had to go find
    /// context at all.
    /// </summary>
    private void LogTurnToolUsage(int turn) =>
        AppLogs.Usage.ZLogInformation(
            $"turn tools session={SessionId} turn={turn} calls={turnToolCalls} "
            + $"scripts={Volatile.Read(ref turnScriptCalls)} inner_calls={Volatile.Read(ref turnInnerCalls)} result_bytes={Interlocked.Read(ref turnResultBytes)} "
            + $"spills={Volatile.Read(ref turnSpillCalls)} spilled_bytes={Interlocked.Read(ref turnSpilledBytes)} "
            + $"history_reads={Volatile.Read(ref turnHistoryReads)} search_reads={Volatile.Read(ref turnSearchReads)}");

    /// <summary>
    /// Counts one retrieval call of the root agent. Counted on the event thread, from the finished event's call: a call the
    /// tool refused reached a finished event too, and no other counter in this line asks whether the answer was good.
    /// </summary>
    private void NoteRetrievalCall(ToolCall call)
    {
        if (string.Equals(call.Name, Core.Agents.SessionReadTool.Name, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref turnHistoryReads);
        }
        else if (string.Equals(call.Name, Core.Agents.SessionSearchTool.Name, StringComparison.Ordinal))
        {
            Interlocked.Increment(ref turnSearchReads);
        }
    }

    /// <summary>Adds one executed call (top-level or inside a <c>run_code</c> script) to the session's by-name tally.</summary>
    private void CountToolCall(string name)
    {
        if (name.Length > 0)
        {
            toolCallsByName.AddOrUpdate(name, 1, static (_, count) => count + 1);
        }
    }

    /// <summary>The calls counted for one tool: the stored tally seeded at load plus live calls since.</summary>
    internal int ToolCallCount(string name) => toolCallsByName.GetValueOrDefault(name);

    /// <summary>
    /// Seeds <see cref="toolCallsByName"/> from the session's stored tally, so a reopened session reports what it did instead
    /// of zero until it calls something again. Live increments that arrive while the tally is being read are preserved
    /// atomically: the merge adds only the calls counted after the read started on top of the stored figure. Best effort - a
    /// read failure leaves the counts at what this tab has seen, and the window still shows sizes.
    /// </summary>
    private async Task LoadToolCallCountsAsync(CancellationToken ct)
    {
        if (store is null)
        {
            return;
        }

        try
        {
            var before = toolCallsByName.ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value,
                StringComparer.Ordinal);
            foreach (var entry in await store.ToolCallsAsync(SessionId, ct).ConfigureAwait(true))
            {
                var baseline = before.TryGetValue(entry.Name, out var was) ? was : 0;
                toolCallsByName.AddOrUpdate(
                    entry.Name,
                    entry.Calls,
                    (_, current) => entry.Calls + Math.Max(0, current - baseline));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            AppLogs.Session.ZLogWarning($"tool call counts skipped: {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>The UTF-8 bytes of text a tool result carried into the conversation, without flattening images into
    /// placeholders first: this runs on the event thread for every finished call.</summary>
    private static int ResultBytes(ToolResult result)
    {
        var bytes = 0;
        foreach (var block in result.Blocks)
        {
            if (block is TextBlock text)
            {
                bytes += OutputText.ByteCount(text.Text);
            }
        }

        return bytes;
    }

    /// <summary>
    /// The expensive shape, in one place: the root agent's turn wrote cache and read none of it back. A sub-agent's own spend and the
    /// session's first turn (which has nothing to read yet) do not count.
    /// </summary>
    internal static bool CountsAsFullRewrite(string agentId, TokenUsage delta) =>
        string.Equals(agentId, "root", StringComparison.Ordinal)
        && delta.CacheWriteTokens > 0
        && delta.CacheReadTokens == 0;

    /// <summary>
    /// Watches for the expensive shape: a turn that wrote the whole prefix and read nothing from the cache. When that happens three
    /// times inside an hour the user is told once, with the number of tokens involved — a full rewrite costs 1.25× (five minutes) or
    /// 2× (an hour) the input price, and after the auto lifetime was added it usually means the prefix changed, not the lifetime.
    /// </summary>
    private void NoteFullCacheRewrite(string agentId, TokenUsage delta)
    {
        if (!CountsAsFullRewrite(agentId, delta) || cacheRewriteNotified || turnNumber <= 1)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        cacheRewrites.RemoveAll(at => now - at.At > TimeSpan.FromHours(1));
        cacheRewrites.Add((now, delta.CacheWriteTokens));
        if (cacheRewrites.Count < CacheRewriteNoticeThreshold)
        {
            return;
        }

        cacheRewriteNotified = true;
        var written = cacheRewrites.Sum(entry => entry.Tokens);
        notifications?.Notify(
            NotificationLevel.Info,
            SessionStrings.TurnCacheRewriteTitleText(),
            SessionStrings.CacheRewriteBody(written),
            "cache-rewrite:" + SessionId);
    }

    private void HandleCompaction(AgentEvent value, TurnCardViewModel? card)
    {
        switch (value)
        {
            case AgentCompactionStarted started:
                if (activeCompactions.ContainsKey(started.AgentId))
                {
                    return;
                }

                var content = new CompactionViewModel();
                activeCompactions[started.AgentId] = content;
                AddCompactionRow(started.AgentId, content, card);
                break;
            case AgentCompactionDelta delta:
                if (activeCompactions.TryGetValue(delta.AgentId, out var streaming))
                {
                    streaming.Append(delta.Text);
                    pendingCompactionViews.Add(streaming);
                }

                break;
            case AgentCompactionEnded ended:
                var row = TakeCompactionRow(ended.AgentId, card);
                row.Complete(ended.Text, ended.Usage, superseded: false, keepSeq: ended.KeepSeq);
                // The completed checkpoint is the boundary now: the transcript derives its divider and retain boundary again,
                // so the earlier boundary gives way and the new retain boundary lands above the message KeepSeq names.
                (card?.Owner ?? Target(ended.AgentId))?.NormalizeCompactionBoundary();
                break;
            case AgentCompactionFailed failed:
                var interrupted = string.Equals(failed.ErrorType, "compaction.interrupted", StringComparison.Ordinal);
                TakeCompactionRow(failed.AgentId, card).Fail(
                    interrupted ? CompactionStrings.InterruptedMessage() : failed.Error,
                    failed.Usage,
                    interrupted);
                break;
            case AgentCompactionInterrupted halted:
                TakeCompactionRow(halted.AgentId, card).Fail(CompactionStrings.InterruptedMessage(), null, interrupted: true);
                break;
        }
    }

    private CompactionViewModel TakeCompactionRow(string agentId, TurnCardViewModel? card)
    {
        if (activeCompactions.Remove(agentId, out var content))
        {
            return content;
        }

        content = new CompactionViewModel();
        AddCompactionRow(agentId, content, card);
        return content;
    }

    /// <summary>
    /// Places a live compaction row: inside the turn card stamped on its event when the compaction made room inside a
    /// turn, else as its own round between turns, matching how a reopened transcript places the persisted row.
    /// </summary>
    private void AddCompactionRow(string agentId, CompactionViewModel content, TurnCardViewModel? card)
    {
        if (card is not null)
        {
            card.AddCompaction(content);
            return;
        }

        Target(agentId)?.AddCompaction(content);
    }

    private TurnCardViewModel? RunningCard(string agentId)
    {
        if (string.Equals(agentId, "root", StringComparison.Ordinal))
        {
            return turnCard is { IsRunning: true } ? turnCard : null;
        }

        return Find(agentId)?.Transcript.Current is { IsRunning: true } card ? card : null;
    }

    private TurnCardViewModel? Card(string agentId)
    {
        if (string.Equals(agentId, "root", StringComparison.Ordinal))
        {
            return Transcript.Current ?? Transcript.BeginTurn(DateTimeOffset.Now);
        }

        var agent = Find(agentId);
        return agent is null ? null : agent.Transcript.Current ?? agent.Transcript.BeginTurn(DateTimeOffset.Now);
    }

    /// <summary>
    /// The part of a run's usage its own turns never reported: the run's difference, minus the counter's move since the
    /// baseline the run began at, clamped at zero per column. <paramref name="reported"/> is the instance counter at the
    /// last event the App saw; a counter that moved backwards contributes nothing.
    /// </summary>
    internal static TokenUsage UnreportedRunUsage(TokenUsage runUsage, TokenUsage reported, TokenUsage runStart)
    {
        var thisRun = new TokenUsage(
            Math.Max(0, reported.InputTokens - runStart.InputTokens),
            Math.Max(0, reported.OutputTokens - runStart.OutputTokens),
            Math.Max(0, reported.CacheReadTokens - runStart.CacheReadTokens),
            Math.Max(0, reported.CacheWriteTokens - runStart.CacheWriteTokens),
            Math.Max(0, reported.CacheWrite1hTokens - runStart.CacheWrite1hTokens));
        // The cache columns ride along, the hour-lived write included: a failed run's partial cache read still reaches the
        // cumulative reading's hit rate, and the row prices the 1h share at its own rate.
        return new TokenUsage(
            Math.Max(0, runUsage.InputTokens - thisRun.InputTokens),
            Math.Max(0, runUsage.OutputTokens - thisRun.OutputTokens),
            Math.Max(0, runUsage.CacheReadTokens - thisRun.CacheReadTokens),
            Math.Max(0, runUsage.CacheWriteTokens - thisRun.CacheWriteTokens),
            Math.Max(0, runUsage.CacheWrite1hTokens - thisRun.CacheWrite1hTokens));
    }

    /// <summary>The instruments that own an agent's events: the session's own strip for the root, the child's tab otherwise.</summary>
    private SessionInstrumentsViewModel? InstrumentsOf(string agentId) =>
        string.Equals(agentId, "root", StringComparison.Ordinal)
            ? Instruments
            : Find(agentId)?.Instruments;

    private SubAgentViewModel? Find(string agentId) =>
        subAgentById.TryGetValue(agentId, out var agent) ? agent : null;

    private void StartSubAgent(AgentSubAgentStarted started)
    {
        // The baseline first: every run differences its own tokens against the counter as it stands here, so a resumed
        // child never re-counts what its earlier runs already reported - on either ledger.
        subAgentRunStart[started.ChildId] = (
            agentUsage.TryGetValue(started.ChildId, out var known) ? known : TokenUsage.Empty,
            liveUsage.TryGetValue(started.ChildId, out var told) ? told : TokenUsage.Empty);

        if (subAgentById.TryGetValue(started.ChildId, out var existing))
        {
            // The same run's start arriving twice: nothing to do. A finished child that starts again is a resume, and it is
            // still on the roster (its tab never left), so the resumed run continues exactly that tab.
            if (!existing.IsFinished)
            {
                return;
            }

            ResumeSubAgent(existing, started, stillDocked: true);
            return;
        }

        if (TakeFinishedSubAgent(started.ChildId, started.ChildSessionId) is { } retired)
        {
            ResumeSubAgent(retired, started, stillDocked: false);
            return;
        }

        var model = string.IsNullOrWhiteSpace(started.Model) || string.Equals(started.Model, "default", StringComparison.Ordinal)
            ? providerModel
            : started.Model;
        var agent = new SubAgentViewModel(
            SessionId,
            started.ChildId,
            started.ChildSessionId,
            started.Kind,
            started.Task,
            model,
            StartSubAgentStop,
            started.AgentId,
            Title,
            openSession,
            instrumentSources,
            started.ProviderId)
        {
            IsAutomation = automationChildIds.TryRemove(started.ChildId, out _),
            Thinking = started.Thinking,
        };
        // The task is a user message - Core persists it as one, so a replayed tab draws it - and the live tab draws it
        // here too: one transcript, the same rows live as replayed.
        agent.Transcript.MessageSource = TranscriptMessageSource.Create(store, started.ChildSessionId);
        AddStartedMessage(agent.Transcript, started);
        subAgentById[started.ChildId] = agent;
        subAgents.Add(agent);
        DrainEarlyDeltas(agent);
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
        OpenSubAgent(agent);
    }

    /// <summary>
    /// A resumed child (the parent handing the same agent its next task) comes back as the tab it already was: its
    /// transcript, round counter, cumulative usage reading and turn-metric rows all continue - a fresh tab would restart the
    /// rounds and collide (child session, turn 1) with the rows its earlier runs already wrote. <paramref name="stillDocked"/>
    /// tells the two shapes apart: a child still on the roster (its window has not closed) versus one pulled back out of the
    /// history menu.
    /// </summary>
    private static void AddStartedMessage(TranscriptViewModel transcript, AgentSubAgentStarted started)
    {
        if (started.MessageKind == MessageKind.Synthetic
            && SyntheticNotice.TryCreate(started.Task, started.Source, started.Description) is { } notice)
        {
            transcript.AddSyntheticNotice(notice);
            return;
        }

        transcript.AddUserMessage(started.Task, started.At);
    }

    private void ResumeSubAgent(SubAgentViewModel resumed, AgentSubAgentStarted started, bool stillDocked)
    {
        resumed.IsReadOnly = false;
        resumed.MarkResumed();
        resumed.Transcript.MessageSource ??= TranscriptMessageSource.Create(store, resumed.ChildSessionId);
        // The new run was started with its own step (a resumed child may have been handed a different one): the rounds it
        // begins from here name what this run actually runs with.
        resumed.Thinking = started.Thinking;
        // A stored row the run pulls back out of history is a live tab of this app run from here on; its dot in the
        // menu has to say so after the next retire, not the colour of a recorded fate from before this process.
        resumed.MarkLiveThisRun();
        subAgentById[started.ChildId] = resumed;
        if (!stillDocked && !subAgents.Contains(resumed))
        {
            subAgents.Add(resumed);
        }

        AddStartedMessage(resumed.Transcript, started);
        DrainEarlyDeltas(resumed);
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
        OpenSubAgent(resumed);
        // The menu holds a snapshot of the list, not the list itself, so pulling a tab back out of the history has to be
        // told - or the count still lists a tab that is live again.
        SyncFinishedMenu();
    }

    private void StartSubAgentStop(string agentId) => StopSubAgent(agentId);

    /// <summary>
    /// Opens a sub-agent tab. A live one only pops the region open when the user has not collapsed it for this session;
    /// a history tab was asked for on purpose, and so was a finished child still on the roster (its tree row is the way
    /// back to a run that ended a moment ago), so both open the region regardless.
    /// </summary>
    private void OpenSubAgent(SubAgentViewModel agent)
    {
        if (agent.IsReadOnly || agent.IsFinished || !SubAgentsCollapsed)
        {
            subAgentOpened?.Invoke(agent);
        }
    }

    /// <summary>
    /// Pulls a finished child's tab back out of the finished menu, keeping its transcript and every counter: a resumed run
    /// continues them. A row replayed from the store is keyed by the child session it ran in, a live one by the run id the
    /// host gave it - a child spawned before this tab was loaded is in the menu as the former and resumes as the latter, so
    /// both ids identify it. The finished list is in run-end order and small; a linear scan is the whole cost.
    /// </summary>
    private SubAgentViewModel? TakeFinishedSubAgent(string childId, string childSessionId)
    {
        for (var index = 0; index < finished.Count; index++)
        {
            var stored = finished[index];
            if (string.Equals(stored.AgentId, childId, StringComparison.Ordinal)
                || (childSessionId.Length > 0 && string.Equals(stored.ChildSessionId, childSessionId, StringComparison.Ordinal)))
            {
                finished.RemoveAt(index);
                return stored;
            }
        }

        return null;
    }

    private void FinishSubAgent(AgentSubAgentFinished finishedEvent)
    {
        // One run ends exactly once. The tab still does not assume delivery happened once: a second terminal event for a row
        // that already ended is dropped here instead of being processed - the first pass consumed the run's baseline, so a
        // second one would difference against `default`, and it would overwrite a real ending (its stamp, status, error) with
        // whatever the duplicate claims. `MarkResumed` clears the finished state before a resumed run starts, so a live row
        // never looks ended here.
        if (Find(finishedEvent.AgentId) is not { } agent || agent.IsFinished)
        {
            return;
        }

        // The terminal event carries THIS RUN's usage (a difference Core took before the run began), so the unreported
        // part is what this run's own turns did not already count: the counter's move since the run started. A completed
        // run leaves nothing; one that failed mid-turn still owes its partial spend to the open card and the reading.
        var runStart = subAgentRunStart.TryGetValue(finishedEvent.AgentId, out var baseline) ? baseline : default;
        var reported = agentUsage.TryGetValue(finishedEvent.AgentId, out var counter) ? counter : TokenUsage.Empty;
        var delta = UnreportedRunUsage(finishedEvent.Usage, reported, runStart.Card);
        if (!IsNothing(delta))
        {
            (agent.Transcript.Current ?? (subAgentLastCards.TryGetValue(finishedEvent.AgentId, out var lastCard) ? lastCard : null))
                ?.AddUsage(delta, StopReason.EndTurn);
        }

        // The tab's reading was fed request by request while the run spent; only what no observation delivered is still owed,
        // and that is measured against the reading's own baseline - which can stand ahead of the cards' after an interrupted
        // run, so the two remainders are taken separately.
        NoteLiveRunUsage(finishedEvent.AgentId, finishedEvent.Usage, runStart.Live);
        subAgentRunStart.TryRemove(finishedEvent.AgentId, out _);

        // A failed or stopped run had no completion event, so its turn never reached the count through the per-turn close;
        // the run's own elapsed is that turn's clock (queueing included, which is how the run measured it).
        // The card the run ended on: Finish writes its step list, so the row is recorded only after it, and the card reference
        // has to be taken before the transcript forgets it (EndIsolatedTurn clears Current).
        var finishedCard = agent.Transcript.Current;
        if (finishedCard is { } openCard)
        {
            agent.Instruments.NoteTurnEnded(openCard.Round, finishedEvent.Elapsed);
        }

        agent.Finish(finishedEvent.Status, finishedEvent.Elapsed, finishedEvent.Error, finishedEvent.At);
        if (finishedCard is { } closedCard)
        {
            RecordUncompletedSubAgentMetrics(agent, closedCard, delta, finishedEvent);
        }

        subAgentToolCalls.TryRemove(finishedEvent.AgentId, out _);
        subAgentLastCards.TryRemove(finishedEvent.AgentId, out _);

        FinishToolsOf(finishedEvent.AgentId);
        // The child keeps its tab and stays on the roster until its reuse window closes (Tick retires it): the job just
        // finished is still the best context for the next one of the same kind, so it is not history the moment its report
        // arrives. The usage and stream counters stay too - a resumed run differences its turns against them, so its first
        // turn reports only the new task's tokens and not the whole instance cumulative again.
        SyncFinishedMenu();
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
    }

    /// <summary>
    /// Takes a finished child off the live roster: its reuse window closed, or the user closed its tab. It moves into the
    /// finished menu (read-only when reopened) and stops appearing on the tree as a live row; the scheduler still holds the
    /// instance for the rest of its own window, so the parent may still hand it the next task - that pulls it back out of
    /// the menu and into the roster (<see cref="StartSubAgent"/>).
    /// </summary>
    public void RetireSubAgent(SubAgentViewModel agent)
    {
        // Only a finished child leaves the roster. Closing the tab of a running one is just closing the tab: tearing it out
        // here would strand the run - its streamed deltas and its finish event look the tab up by id, find nothing, and the
        // child would go on burning tokens as a ghost row that nothing can stop or report.
        if (!agent.IsFinished || finished.Contains(agent) || !subAgents.Remove(agent))
        {
            return;
        }

        subAgentById.TryRemove(agent.AgentId, out _);
        finished.Add(agent);
        var expired = agent.FinishedAt is { } finishedAt
            && Clock.GetUtcNow() - finishedAt >= AgentOptions.DefaultSubAgentReuseWindow;
        RaiseSubAgentRosterChanged();
        if (expired)
        {
            // Past the reuse window the scheduler has dropped the idle instance too: the row only stays as history, so
            // its replayed transcript (and its readings) can go; opening it replays from the store again. Done after the
            // shell closed its tab above so no view draws a cleared transcript.
            agent.UnloadTranscript();
        }
    }

    /// <summary>Announces one roster membership change to the menu, the tree and the counters.</summary>
    private void RaiseSubAgentRosterChanged()
    {
        SyncFinishedMenu();
        OnPropertyChanged(nameof(HasSubAgents));
        OnPropertyChanged(nameof(ShowsSubAgentToggle));
        RaiseSubAgentCounters();
        SubAgentsChanged?.Invoke();
        OnAgentStateChanged();
    }

    /// <summary>The roster's clock: tests move it, the app reads the wall clock.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Retires every finished child whose window has closed. Runs on the shell's one-second clock, so a tab that has been
    /// sitting finished for an hour disappears on its own instead of waiting for the next refresh.
    /// </summary>
    private void TickSubAgentRoster()
    {
        var now = Clock.GetUtcNow();
        for (var index = subAgents.Count - 1; index >= 0; index--)
        {
            if (subAgents[index].FinishedAt is { } finishedAt && now - finishedAt >= AgentOptions.DefaultSubAgentReuseWindow)
            {
                RetireSubAgent(subAgents[index]);
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        FlushDraft();
        draftSaveTimer?.Tick -= OnDraftSaveTick;
        draftSaveTimer?.Stop();
        draftSaveTimer = null;
        disposed = true;
        // A staged rewind is discarded with the tab: its files go back before the view stops observing the session.
        RollbackPendingRevertFiles();
        // A delivery may be waiting on this tab (its busy state outlived the tab): it must look again and find no view.
        PulseIdle();
        CancelAutoResume();
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        DetachRuntime(runtime);
        backgroundJobsPanel.Dispose();
        backgroundJobs.Clear();
        backgroundJobsById.Clear();
        backgroundJobLinks.Clear();

        ClearLiveTools();
        ReleaseInspectorListeners();
        Instruments.Dispose();
        foreach (var agent in subAgents)
        {
            agent.Dispose();
        }

        foreach (var agent in finished)
        {
            agent.Dispose();
        }

        Composer.PropertyChanged -= OnComposerSelectionChanged;
        Composer.AttachmentsChanged -= OnComposerAttachmentsChanged;
        // The last pick (or the restore that put it there) has to be on the session row before the tab, or FORGE, goes away.
        FlushComposerSelection();

        Composer.Dispose();
        ReleaseInboxBindings();
        foreach (var message in queued.ToArray())
        {
            NotifyWithdrawn(message);
        }
        coalescer.Dispose();
        Transcript.ReleaseImages();
        Cancel(allowTakeBack: false);
        CancelStopTimeout();
        turn?.Dispose();
        turn = null;
        AppLogs.Session.ZLogInformation($"closed tab {SessionId}");
        HeapReadout.Row("session-closed");
    }

    /// <summary>
    /// The language switched. Every text of this session is derived in a getter, so nothing is cached and nothing has to be
    /// rebuilt: the session's own labels are re-raised here and each card, tool row, notice and sub-agent tab re-raises
    /// its own - the cards themselves never subscribe to <see cref="Loc.LanguageChanged"/>, or every one of them would
    /// hold a reference to the static event after the tab closed.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A switch raised on another thread belongs to a window that is gone: the transcript, the cards and
        // the sub-agent tabs are all bound on the thread that built the session.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(SubAgentLabel));
        OnPropertyChanged(nameof(SubAgentToggleName));
        OnPropertyChanged(nameof(SubAgentToggleTooltip));
        Transcript.RefreshText();
        foreach (var agent in subAgents)
        {
            agent.RefreshText();
        }

        foreach (var agent in finished)
        {
            agent.RefreshText();
        }

        finishedMenu.RefreshText();
        backgroundJobsPanel.RefreshText();
        Composer.RefreshText();
        foreach (var message in queued)
        {
            message.RefreshText();
        }

        // The left panel's agent rows copy the sub-agents' status texts, so they have to be rebuilt in the new language.
        AgentTreeChanged?.Invoke();
    }
}

/// <summary>
/// One sub-agent of a session: its status line, its elapsed time and tokens, and its read-only transcript. There is no
/// input box - steering, queueing and stopping belong to the main agent (plus the user's single Stop button).
/// </summary>
internal sealed class SubAgentViewModel : NotifyingObject, IDisposable
{
    private readonly Action<string>? stopRequested;
    private readonly string kind;
    private readonly string parentTitle;
    private readonly Action? backToParent;
    private SubAgentStatus status = SubAgentStatus.Queued;
    private DateTimeOffset startedAt;
    private DateTimeOffset? finishedAt;
    private TimeSpan elapsed;
    private LocText error;
    private LocText statusNote = SessionStrings.SubagentWaitingSlotText();
    private bool isReadOnly;
    private bool isStopRequested;
    private bool outcomeUnknown;
    private ISessionStore? historyStore;
    private ITurnMetricsStore? historyMetricStore;
    private IReadOnlyList<TurnMetric> historyMetrics = [];
    private long historyBeforeSeq = long.MaxValue;
    private long historyTurnsBefore;
    private int historyPagesLoaded;
    private bool historyLoaded;
    private bool loadingOlderHistory;
    private bool hasOlderHistory;
    private bool olderLoadFailed;
    private int historyGeneration;

    /// <param name="stopRequested">Asks the host to stop this run; null when the row has nothing to stop (a replay).</param>
    /// <param name="parentAgentId">The agent that spawned this one; null for a direct child of the main session.</param>
    /// <param name="parentTitle">The title of the session (or agent) this tab hangs under; the breadcrumb's first segment.</param>
    /// <param name="backToParent">Switch the shell back to the parent's tab; null hides the breadcrumb's way back.</param>
    /// <param name="sources">The shared instrument sources; null (a standalone view) reads a null object.</param>
    /// <param name="providerId">The connected provider serving this child's model, as the start event carried it.</param>
    /// <param name="childInfo">The child's own stored session row, when the caller has one; a synthetic stand-in otherwise.</param>
    public SubAgentViewModel(
        string sessionId,
        string agentId,
        string childSessionId,
        string kind,
        string task,
        string model,
        Action<string>? stopRequested,
        string? parentAgentId = null,
        string? parentTitle = null,
        Action? backToParent = null,
        ISessionInstrumentSources? sources = null,
        string? providerId = null,
        SessionInfo? childInfo = null)
    {
        SessionId = sessionId;
        AgentId = agentId;
        ChildSessionId = childSessionId;
        ParentAgentId = parentAgentId;
        this.kind = kind;
        this.parentTitle = parentTitle ?? string.Empty;
        this.backToParent = backToParent;
        Task = task;
        derivedName = SessionTitles.NameFromTask(task, kind.Length == 0 ? null : kind);
        this.model = model;
        this.stopRequested = stopRequested;
        Transcript = new TranscriptViewModel(collapseOlderTurns: true);
        // Every turn card this transcript begins names the model that ran it - and the reasoning step it ran with: the run's
        // model from AgentSubAgentStarted, the same stamp the root's turns carry, so a round's model line above its task
        // bubble and its round-end row read the same reference.
        Transcript.StampTurnModel = card => card.NoteModel(providerId, model.Length == 0 ? null : model, Thinking);
        StopCommand = new RelayCommand(RequestStop, () => CanStop);
        // A sub-agent is its own session with its own spend, context window and account meter, so it reads them off the
        // same instruments the root's strip uses - one class, one rendering, one set of strings - scoped to this child's
        // agent id and fed by the events routed to it. Built on first use: the history rows a session restores would
        // otherwise pay a turn-metrics read each, for readouts only an opened tab ever reads.
        this.providerId = providerId;
        instrumentsSession = childInfo ?? new SessionInfo(ChildSessionId, string.Empty, kind, DateTimeOffset.UnixEpoch);
        instrumentsSources = sources ?? EmptySessionInstrumentSources.Instance;
        BackToParentCommand = new RelayCommand(
            () => this.backToParent?.Invoke(),
            () => HasBackToParent);
    }

    /// <summary>The main session this sub-agent belongs to; its tab never shows under another session.</summary>
    public string SessionId { get; }

    public string AgentId { get; }

    /// <summary>The session this sub-agent's own messages are stored under; the run id and the session id differ.</summary>
    public string ChildSessionId { get; }

    /// <summary>The agent that spawned this one; null for a child that was spawned by the root agent.</summary>
    public string? ParentAgentId { get; }

    /// <summary>
    /// True for a child an automation started outside any turn (the CI chain's Scout, a prompt automation); false for one the
    /// session's own agent spawned. The resource window lists only the former, because the latter already have a tab and the
    /// sub-agent strip.
    /// </summary>
    public bool IsAutomation { get; init; }

    /// <summary>An automation child that is queued or running: the rows the resource window lists and that hold back a prompt reload.</summary>
    internal bool IsLiveAutomation => IsAutomation && IsLive;

    /// <summary>The kind the store recorded; a stored child without one is named after the region, in the current language.</summary>
    public string Kind => kind.Length == 0 ? SessionStrings.SubagentTitle : kind;

    public string Task { get; }

    /// <summary>The model this child runs. A live child's comes from the start event; a stored row's is seeded from its
    /// own last recorded turn, so its instruments price and window against the model that actually ran.</summary>
    public string Model => model;

    private string model;

    private string? providerId;

    /// <summary>
    /// The reasoning step the child runs with, as the start event carried it: without it a round's model line (and its
    /// round-end row) could only print <c>provider/model</c>, while a replayed round prints <c>provider/model:step</c> from
    /// its metrics row. A resumed run adopts the step the new run was started with; a stored row's comes from its own state.
    /// Null when nothing named one.
    /// </summary>
    internal ThinkingEffort? Thinking { get; set; }

    /// <summary>The task-derived label with its kind, cached because it is read on every roster refresh.</summary>
    private readonly string? derivedName;

    public string TaskSummary => ToolRowViewModel.Compact(Task, 120);

    /// <summary>
    /// The label the finished menu shows: a task-derived name already carries the task, so only an id/kind fallback
    /// appends the task summary for disambiguation.
    /// </summary>
    public string HistoryName =>
        Task.Length == 0 || derivedName is not null
            ? DisplayName
            : DisplayName + " · " + TaskSummary;

    /// <summary>
    /// The finished menu's row hover: the whole task, and - for a row that was a live tab of this app run, whose dot
    /// wears the live tint instead of its fate colour - the outcome's words underneath, so the fate the dot no longer
    /// spells out stays one hover away. A replayed row's dot already says how it ended; its hover is the task alone.
    /// </summary>
    public string HistoryToolTip => WasLiveTab ? Task + "\n" + StatusText : Task;

    /// <summary>
    /// True for a child this app run watched live: every child a live start event created, and a stored row the
    /// scheduler pulled back out of the menu and ran again (<see cref="MarkLiveThisRun"/>). A row the store replayed
    /// into the menu and nothing ran since, never did - which is what the menu's dot says with its colour: lived tabs
    /// wear the shell's live tint, replayed rows keep the colour of their recorded fate.
    /// </summary>
    public bool WasLiveTab => wasLiveThisRun || !FromStoredRow;

    private bool wasLiveThisRun;

    /// <summary>
    /// Sets the lived mark the finished menu's dot reads. The resume of a stored row calls it: the run it is about to
    /// take makes that row a live tab of this app run, whatever it was before the pull-back.
    /// </summary>
    internal void MarkLiveThisRun() => wasLiveThisRun = true;

    public TranscriptViewModel Transcript { get; }

    public RelayCommand StopCommand { get; }

    /// <summary>
    /// True while stopping this run would do something: it holds a run slot and no stop was requested yet. A queued child has
    /// no run to stop (<c>SubAgentControl.Stop</c> answers "not found" for it), so the buttons hide instead of doing nothing.
    /// </summary>
    public bool CanStop => status == SubAgentStatus.Running && !isStopRequested;

    /// <summary>
    /// The name the tab and the breadcrumb share: the label derived from the task + kind, else the id Core issued.
    /// </summary>
    public string DisplayName
    {
        get
        {
            if (derivedName is not null)
            {
                return derivedName;
            }

            // A row replayed from the store now carries the agent id the store kept, so it is named exactly like the tab it
            // was before the restart - the parent can name it again by that same id.
            if (AgentId.Length == 0 || string.Equals(AgentId, ChildSessionId, StringComparison.Ordinal))
            {
                return Kind;
            }

            return AgentId.StartsWith(Kind, StringComparison.OrdinalIgnoreCase)
                ? AgentId
                : Kind + " · " + AgentId;
        }
    }

    /// <summary>True when this row came from the store rather than a live start event.</summary>
    internal bool FromStoredRow { get; init; }

    /// <summary>
    /// The tab's title: the sub-agent's own name, nothing in front of it. The read-only/history state is a colour on the
    /// tab icon (the shell's tab header) instead of a glyph in the text - a prefix character pushed the name off the tab
    /// strip's baseline grid and had to be stripped again wherever the name was used.
    /// </summary>
    public string TabTitle => DisplayName;

    // ---------------------------------------------------------------- breadcrumb

    /// <summary>The session this sub-agent runs under, as its tab title reads it: the breadcrumb's first segment.</summary>
    public string ParentSessionTitle => parentTitle;

    /// <summary>The sub-agent's own name in the breadcrumb: the same word its tab is titled by.</summary>
    public string BreadcrumbName => DisplayName;

    /// <summary>True when there is a parent tab to switch back to and the shell wired the way there.</summary>
    public bool HasBackToParent => backToParent is not null && parentTitle.Length > 0;

    /// <summary>"Back to &lt;parent title&gt;": the parent segment's tooltip and accessible name.</summary>
    public string BackToParentText => SessionStrings.SessionBreadcrumbBackToParent(ParentSessionTitle);

    /// <summary>Selects the parent's tab again; the sub-agent tab stays where it is.</summary>
    public RelayCommand BackToParentCommand { get; }

    public bool IsReadOnly
    {
        get => isReadOnly;
        set => SetAndNotify(ref isReadOnly, value, nameof(TabTitle));
    }

    public SubAgentStatus Status
    {
        get => status;
        private set
        {
            if (SetAndNotify(ref status, value, nameof(StatusText)))
            {
                OnPropertyChanged(nameof(IsFinished));
                OnPropertyChanged(nameof(IsLive));
                OnPropertyChanged(nameof(EndedCompleted));
                OnPropertyChanged(nameof(EndedFailed));
                OnPropertyChanged(nameof(EndedStopped));
                OnPropertyChanged(nameof(CanStop));
                StopCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string StatusText => outcomeUnknown
        ? SessionStrings.SubagentEnded
        : status switch
        {
            SubAgentStatus.Queued => SessionStrings.SubagentQueued,
            SubAgentStatus.Running => SessionStrings.SubagentRunning,
            SubAgentStatus.Completed => SessionStrings.SubagentCompleted,
            SubAgentStatus.Stopped => SessionStrings.SubagentStopped,
            _ => SessionStrings.SubagentFailed,
        };

    public bool IsFinished => outcomeUnknown || status is SubAgentStatus.Completed or SubAgentStatus.Stopped or SubAgentStatus.Failed;

    /// <summary>
    /// How the run ended, one flag per colour the finished menu's dot wears. The dot carries the state and the words move to
    /// the row's tooltip, so a list of finished agents reads at a glance instead of spelling the same status out on every row.
    /// </summary>
    public bool EndedCompleted => !outcomeUnknown && status == SubAgentStatus.Completed;

    public bool EndedFailed => !outcomeUnknown && status == SubAgentStatus.Failed;

    public bool EndedStopped => !outcomeUnknown && status == SubAgentStatus.Stopped;

    /// <summary>
    /// When the run acquired a run slot (Core's <c>AgentSubAgentRunning.At</c>); <see cref="DateTimeOffset.MinValue"/> while it
    /// still waits for one. The elapsed reading counts from here, and the resource inspector orders its rows by it.
    /// </summary>
    public DateTimeOffset StartedAt => startedAt;

    public bool IsLive => !IsFinished;

    /// <summary>The one-line note beside the status, in the current language; empty when there is nothing to say.</summary>
    public string StatusNote => statusNote.Resolve();

    public bool HasStatusNote => !statusNote.IsEmpty;

    public string ElapsedText =>
        IsFinished || status == SubAgentStatus.Running ? TextFormat.Elapsed(elapsed) : TextFormat.None;

    /// <summary>The connected provider serving this child's model, as the start event carried it (null: the default).</summary>
    public string? ProviderId => providerId;

    /// <summary>The child's own readings - the same instruments class the root's strip uses, scoped to this agent.</summary>
    public SessionInstrumentsViewModel Instruments => instruments ??= new SessionInstrumentsViewModel(
        instrumentsSession,
        instrumentsSources,
        () => model,
        () => providerId,
        agentId: AgentId);

    /// <summary>Whether the child's instruments were ever built: the lazy gate the session's close respects.</summary>
    internal bool InstrumentsBuilt => instruments is not null;

    /// <summary>Releases the child's instruments, and only if they were ever built.</summary>
    /// <summary>
    /// Ends this row's resources: its instruments and the pictures its transcript decoded. Called once, when the session
    /// closes — not when the row retires into the finished menu, because a retired row can be resumed and its transcript
    /// reused, and <see cref="ImageThumbnailViewModel.Release"/> is final.
    /// </summary>
    public void Dispose()
    {
        instruments?.Dispose();
        Transcript.ReleaseImages();
    }

    /// <summary>
    /// Drops the replayed transcript and readings of a finished child the scheduler no longer holds in memory - it left
    /// the reuse window, or a trim / idle-limit eviction moved it to its stored state. The row stays in the finished
    /// menu; opening it replays its stored messages again (<see cref="SessionWorkspaceViewModel.OpenFinished"/>), and a
    /// later spawn or resume rebuilds the child from that state. Never called for a child the scheduler still holds,
    /// whose transcript the next run continues.
    /// </summary>
    internal void UnloadTranscript()
    {
        Transcript.Clear();
        ResetHistory();
        instruments?.Dispose();
        instruments = null;
    }

    /// <summary>Whether the child's stored transcript has turns older than the page currently replayed.</summary>
    public bool HasOlderHistory
    {
        get => hasOlderHistory;
        private set => Set(ref hasOlderHistory, value);
    }

    /// <summary>Whether the last older-page read failed; the tab shows the retry line until a later read succeeds.</summary>
    public bool OlderLoadFailed
    {
        get => olderLoadFailed;
        private set => Set(ref olderLoadFailed, value);
    }

    /// <summary>
    /// Replays the newest page of this child's stored transcript into the empty tab and remembers the cursor so older
    /// pages can be loaded on demand. Returns the summed usage and the last measured context reading for the caller's
    /// instruments; both empty when the child stored nothing.
    /// </summary>
    internal async Task<(TokenUsage Usage, int? ContextTokens)> ReplayHistoryAsync(
        ISessionStore store,
        ITurnMetricsStore? turnMetrics,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ResetHistory();
        var load = await TranscriptReplay
            .ReadPageAsync(store, turnMetrics, ChildSessionId, long.MaxValue, SessionWorkspaceViewModel.HistoryPageMessages, ct)
            .ConfigureAwait(true);
        historyLoaded = true;
        if (load.Page.Messages.Count == 0)
        {
            return (TokenUsage.Empty, null);
        }

        historyStore = store;
        historyMetricStore = turnMetrics;
        historyMetrics = load.Metrics;
        historyBeforeSeq = load.Page.Messages[0].Seq;
        historyTurnsBefore = load.Page.TurnsBefore;
        historyPagesLoaded = 1;
        HasOlderHistory = load.Page.HasMore && historyPagesLoaded < SessionWorkspaceViewModel.HistoryPageLimit;
        Transcript.MessageSource ??= TranscriptMessageSource.Create(store, ChildSessionId);
        var usage = TranscriptReplay.Apply(Transcript, load.Page.Messages, load.Metrics, load.Compactions, load.LatestCompletedCompactionSeq);
        // The page's last card still names the model the child ran with, and then leaves the transcript: a child's
        // transcript isolates its turns, so the run resumed under this tab opens a card of its own in the new task's round
        // instead of continuing the closed card above it.
        if (Transcript.Current is { ModelName: { Length: > 0 } storedModel } last)
        {
            SeedStoredModel(last.ProviderName, storedModel);
        }

        Transcript.ForgetClosedTurn();
        return (usage, TranscriptReplay.LastMeasuredContextTokens(load.Page.Messages, load.Compactions));
    }

    /// <summary>
    /// Reads the page before the oldest round on screen and prepends it, reusing the metrics rows read with the first
    /// page so paging back costs one bounded page rather than a pass over the child session.
    /// </summary>
    public async Task<SessionWorkspaceViewModel.OlderPageLoad> LoadOlderHistoryAsync(CancellationToken ct)
    {
        if (!historyLoaded)
        {
            return SessionWorkspaceViewModel.OlderPageLoad.NotReady;
        }

        if (historyStore is null || !HasOlderHistory)
        {
            return SessionWorkspaceViewModel.OlderPageLoad.Exhausted;
        }

        if (loadingOlderHistory)
        {
            return SessionWorkspaceViewModel.OlderPageLoad.NotReady;
        }

        if (historyPagesLoaded >= SessionWorkspaceViewModel.HistoryPageLimit)
        {
            HasOlderHistory = false;
            historyMetrics = [];
            AppLogs.Session.ZLogInformation(
                $"older history capped at {SessionWorkspaceViewModel.HistoryPageLimit} pages for session {ChildSessionId}");
            return SessionWorkspaceViewModel.OlderPageLoad.Exhausted;
        }

        loadingOlderHistory = true;
        var generation = historyGeneration;
        try
        {
            var load = await TranscriptReplay
                .ReadPageAsync(
                    historyStore,
                    historyMetricStore,
                    ChildSessionId,
                    historyBeforeSeq,
                    SessionWorkspaceViewModel.HistoryPageMessages,
                    ct,
                    historyMetrics,
                    historyTurnsBefore)
                .ConfigureAwait(true);
            if (generation != historyGeneration)
            {
                return SessionWorkspaceViewModel.OlderPageLoad.NotReady;
            }

            OlderLoadFailed = false;
            if (load.Page.Messages.Count == 0)
            {
                HasOlderHistory = false;
                return SessionWorkspaceViewModel.OlderPageLoad.Exhausted;
            }

            var (older, _) = TranscriptReplay.ReplayPage(load, messageSource: Transcript.MessageSource);
            Transcript.PrependRounds(older);
            historyPagesLoaded++;
            historyBeforeSeq = load.Page.Messages[0].Seq;
            historyTurnsBefore = load.Page.TurnsBefore;
            HasOlderHistory = load.Page.HasMore && historyPagesLoaded < SessionWorkspaceViewModel.HistoryPageLimit;
            if (load.Page.HasMore && historyPagesLoaded >= SessionWorkspaceViewModel.HistoryPageLimit)
            {
                historyMetrics = [];
                AppLogs.Session.ZLogInformation(
                    $"older history capped at {SessionWorkspaceViewModel.HistoryPageLimit} pages for session {ChildSessionId}");
            }

            return SessionWorkspaceViewModel.OlderPageLoad.Loaded;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
        {
            AppLogs.Session.ZLogWarning($"older history read failed: {exception.Message}");
            OlderLoadFailed = true;
            return SessionWorkspaceViewModel.OlderPageLoad.Failed;
        }
        finally
        {
            loadingOlderHistory = false;
        }
    }

    private void ResetHistory()
    {
        historyGeneration++;
        historyLoaded = false;
        historyStore = null;
        historyMetricStore = null;
        historyMetrics = [];
        historyBeforeSeq = long.MaxValue;
        historyTurnsBefore = 0;
        historyPagesLoaded = 0;
        HasOlderHistory = false;
        OlderLoadFailed = false;
        loadingOlderHistory = false;
    }

    private SessionInstrumentsViewModel? instruments;
    private readonly SessionInfo instrumentsSession;
    private readonly ISessionInstrumentSources instrumentsSources;

    /// <summary>
    /// A stored row learns who it ran from its own last recorded turn: the replay already seeded that turn's divider with
    /// the metrics row's provider and model, and the instruments read the same pair so the window and the cost of a history
    /// tab are the model that actually ran, not an empty guess.
    /// </summary>
    public void SeedStoredModel(string? provider, string storedModel)
    {
        providerId = provider;
        model = storedModel;
    }

    /// <summary>The run's failure message, untranslated; null when the run did not fail.</summary>
    public string? Error => error.IsEmpty ? null : error.Resolve();

    public void MarkQueued()
    {
        Status = SubAgentStatus.Queued;
        SetStatusNote(SessionStrings.SubagentWaitingSlotText());
    }

    /// <summary>Clears the note: the status text itself already shows the running state.</summary>
    public void MarkRunning(DateTimeOffset at)
    {
        startedAt = at;
        Status = SubAgentStatus.Running;
        SetStatusNote(default);
    }

    public void MarkSteered(string instruction, int droppedToolCalls)
    {
        SetStatusNote(SessionStrings.SubAgentSteeredNote(droppedToolCalls));
        Transcript.AddNotice(SessionStrings.TurnSteeredNoticeText(ToolRowViewModel.Compact(instruction, 160)));
    }

    public void MarkFollowUp(string instruction, int pending)
    {
        SetStatusNote(SessionStrings.SubAgentFollowUpNote(pending));
        Transcript.AddNotice(SessionStrings.TurnFollowUpNoticeText(ToolRowViewModel.Compact(instruction, 160)));
    }

    /// <summary>
    /// When this child's last run ended, null while it has not run yet. It is what the roster window counts from: a finished
    /// child keeps its tab (and stays a reuse candidate for the scheduler) for <see cref="AgentOptions.DefaultSubAgentReuseWindow"/>,
    /// not until the next refresh.
    /// </summary>
    public DateTimeOffset? FinishedAt
    {
        get => finishedAt;
        private set => Set(ref finishedAt, value);
    }

    public void Finish(SubAgentStatus finalStatus, TimeSpan finalElapsed, string? finalError, DateTimeOffset at)
    {
        Status = finalStatus;
        FinishedAt = at;
        elapsed = finalElapsed;
        error = finalError is null ? default : LocText.Literal(finalError);
        // The terminal reason is the turn footnote's material, not the stats row's: the row says the state in one
        // word, and a failure's reason is the toast's to carry (see FinishSubAgent).
        SetStatusNote(default);
        // Isolated: the run is over, nothing more may append to its turn's card - a resumed run's next content must
        // begin a fresh one instead of piling into the closed (and possibly failed) card that "current" still names.
        Transcript.EndIsolatedTurn(finalElapsed, error);
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(ElapsedText));
        StopCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// The parent handed this child its next task: the per-run state starts clean. The stop gate reopens (a stop that was
    /// requested closed it for that run's life), the last run's error stops being the footnote, the unknown-outcome mark
    /// lifts - the new run will say how it went. The task and the model stay: a resumed run continues the same work.
    /// </summary>
    internal void MarkResumed()
    {
        isStopRequested = false;
        error = default;
        outcomeUnknown = false;
        FinishedAt = null;
        // Not finished any more, from this line on: a resumed run queues for a slot, and leaving the last run's status in
        // place would read as "ended" until its first event arrives (and would be indistinguishable from a duplicate
        // terminal event in FinishSubAgent).
        Status = SubAgentStatus.Queued;
        SetStatusNote(default);
        OnPropertyChanged(nameof(Error));
        StopCommand.NotifyCanExecuteChanged();
    }

    public void Tick()
    {
        if (IsFinished)
        {
            return;
        }

        if (status == SubAgentStatus.Running && startedAt != default)
        {
            elapsed = DateTimeOffset.Now - startedAt;
            OnPropertyChanged(nameof(ElapsedText));
            // The running round's model line counts from the same beat: one clock per tab, not one timer per row.
            Transcript.TickTurnClock();
        }
    }

    /// <summary>
    /// Re-raises every text this tab shows after a language switch. The values are all derived in the getters, so this only
    /// notifies; the owning session calls it for each of its sub-agents.
    /// </summary>
    public void RefreshText()
    {
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(TabTitle));
        OnPropertyChanged(nameof(HistoryName));
        OnPropertyChanged(nameof(HistoryToolTip));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusNote));
        OnPropertyChanged(nameof(HasStatusNote));
        // The child's own instruments follow the language switch by themselves (they subscribe like the root's do).
        OnPropertyChanged(nameof(ElapsedText));
        OnPropertyChanged(nameof(BreadcrumbName));
        OnPropertyChanged(nameof(BackToParentText));
        Transcript.RefreshText();
    }

    /// <summary>
    /// A sub-agent replayed from the store. The parent link is the agent row it hangs under ("root" for a direct child
    /// of the main session, otherwise the id of the ancestor's session). A status the store cannot prove is left unknown,
    /// which reads as a neutral "ended" instead of an invented "completed".
    /// </summary>
    public static SubAgentViewModel FromStored(
        string sessionId,
        SessionInfo session,
        string parentAgentId,
        SubAgentStatus? status,
        string? parentTitle = null,
        Action? backToParent = null,
        ISessionInstrumentSources? sources = null,
        SubAgentState? state = null)
    {
        var agent = new SubAgentViewModel(
            sessionId,
            state?.AgentId ?? session.Id,
            session.Id,
            session.AgentKind ?? string.Empty,
            session.Task ?? string.Empty,
            state?.Model.Model ?? string.Empty,
            stopRequested: null,
            parentAgentId,
            parentTitle,
            backToParent,
            sources,
            providerId: state?.Model.ProviderId,
            childInfo: session)
        {
            IsReadOnly = true,
            FromStoredRow = true,
            Thinking = state?.Model.Thinking,
        };
        var at = state?.FinishedAt ?? session.LastActiveAt;
        if (status is { } known)
        {
            agent.Finish(known, TimeSpan.Zero, null, at);
        }
        else
        {
            agent.MarkEndedUnknown();
            agent.MarkEndedAt(at);
        }

        return agent;
    }

    /// <summary>
    /// A row replayed from the store retires on the same roster window a live one does, so it needs the run end the store
    /// recorded even when the last message cannot prove how that run ended.
    /// </summary>
    internal void MarkEndedAt(DateTimeOffset at) => FinishedAt = at;

    /// <summary>Ended, with no stored evidence of how; the row then says only that it ended.</summary>
    private void MarkEndedUnknown()
    {
        outcomeUnknown = true;
        SetStatusNote(default);
        Transcript.EndIsolatedTurn(null, null);
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsFinished));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(EndedCompleted));
        OnPropertyChanged(nameof(EndedFailed));
        OnPropertyChanged(nameof(EndedStopped));
        OnPropertyChanged(nameof(ElapsedText));
        StopCommand.NotifyCanExecuteChanged();
    }

    public override string ToString() => TabTitle;

    private void RequestStop()
    {
        isStopRequested = true;
        SetStatusNote(SessionStrings.SubagentStopRequestedText());
        OnPropertyChanged(nameof(CanStop));
        StopCommand.NotifyCanExecuteChanged();
        stopRequested?.Invoke(AgentId);
    }

    /// <summary>Sets the note; it keeps the key and its arguments, so a later language switch re-renders it.</summary>
    private void SetStatusNote(LocText value)
    {
        if (statusNote.Equals(value))
        {
            return;
        }

        statusNote = value;
        OnPropertyChanged(nameof(StatusNote));
        OnPropertyChanged(nameof(HasStatusNote));
    }
}

/// <summary>
/// The menu at the end of the bottom group's title bar that lists finished sub-agents, newest end first. The title bar
/// shows it as a compact button with the item count; a kept item opens its read-only tab.
/// </summary>
internal sealed class FinishedSubAgentsViewModel : ObservableObject
{
    private Action<SubAgentViewModel>? open;

    public ObservableCollection<SubAgentViewModel> Items { get; } = [];

    /// <summary>
    /// <c>已结束 (3)</c>: derived on every read so a language switch only has to re-raise it.
    /// </summary>
    public string Title => SessionStrings.FinishedAgentsMenu(Items.Count);

    public string Hint => SessionStrings.SubagentFinishedHint;

    /// <summary>Re-raises the texts after a language switch; the owning session calls this.</summary>
    public void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>Opens one item's read-only tab. The rows are a menu, so nothing stays selected: picking the same entry
    /// again works without a reset step.</summary>
    public void Open(SubAgentViewModel item) => open?.Invoke(item);

    /// <summary>Also enables the title-bar button: an empty menu has nothing to list.</summary>
    public bool HasItems => Items.Count > 0;

    /// <summary>
    /// Points the menu at one session's finished sub-agents; choosing one opens its read-only tab. The rows read newest
    /// first - by when each run ended, which a replayed row knows as its own last activity - so the child the user just
    /// closed sits at the top; the session's own <c>finished</c> list keeps its run-end order for everything else that
    /// reads it (the tree's snapshot, the resume scan).
    /// </summary>
    public void Bind(IEnumerable<SubAgentViewModel> items, Action<SubAgentViewModel> openAction)
    {
        open = openAction;
        Items.Clear();
        foreach (var item in items.OrderByDescending(item => item.FinishedAt ?? DateTimeOffset.MinValue))
        {
            Items.Add(item);
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(Title));
    }
}

