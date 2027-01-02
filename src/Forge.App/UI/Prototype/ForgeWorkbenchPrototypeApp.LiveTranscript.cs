using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Tools;
using Forge.IO.Tools;
using Forge.Logging;
using Forge.Core.Storage;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

internal sealed class ForgeLiveStepState
{
    public required ForgeStepItem Item { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; set; }
    public bool IsTool { get; init; }
    public string? CallId { get; init; }
    /// <summary>
    /// The prompt an <c>ask_user_question</c> call is waiting on; the call has no step row of its own because the question
    /// card is its transcript row, so its state only carries the receipt the tool result fills.
    /// </summary>
    public ForgeQuestionPrompt? Question { get; set; }
}

internal sealed class ForgeLiveTurnState
{
    public required string SessionId { get; init; }
    public string AgentKey { get; init; } = "root";
    public int TurnNumber { get; init; }
    public DateTimeOffset StartedAt { get; set; }
    public string TimeText { get; init; } = string.Empty;
    public string RoundLabel { get; set; } = string.Empty;
    public string GapLabel { get; set; } = string.Empty;
    public TimeSpan? Gap { get; init; }
    public ForgeConfiguredModel? Model { get; init; }
    public ForgeLiveSubAgent? Owner { get; init; }
    public ForgeTranscriptItem? UserRow { get; init; }
    public int UserRowIndex { get; set; } = -1;
    /// <summary>
    /// The row that opened this turn when <see cref="UserRow"/> does not exist (a subagent's task row, or a replayed
    /// prompt adopted by an attached running turn); a compaction emitted before that prompt is persisted belongs before it.
    /// </summary>
    public ForgeTranscriptItem? OpeningRow { get; set; }
    public bool OpeningPersisted { get; set; }
    public ForgeTranscriptItem? MetaRow { get; set; }
    public int MetaRowIndex { get; set; } = -1;
    public int StageCount { get; set; }
    public int ProcessRowIndex { get; set; } = -1;
    public ForgeTranscriptItem? ProcessRow { get; set; }
    /// <summary>
    /// <see cref="ProcessRow"/> is the card above the streaming answer, reopened for a thought chunk the agent interleaved
    /// into the answer: the answer keeps its own row. A real step after that text opens its own card below the answer, so
    /// the reopened card takes no further step.
    /// </summary>
    public bool ProcessRowReopened { get; set; }
    public List<ForgeLiveStepState> StageSteps { get; set; } = [];
    public List<ForgeStepItem> StageStepItems { get; set; } = [];
    /// <summary>One slot per stage step, index for index: a step the bar does not draw keeps a placeholder here.</summary>
    public List<ForgeDurationSegment> StageSegments { get; set; } = [];
    /// <summary>The segments the bar draws: the stage's steps that own one, each naming the step it draws.</summary>
    public List<ForgeDurationSegment> BarSegments { get; set; } = [];
    public readonly List<ForgeTranscriptItem> StageRows = [];
    public List<ForgeLiveStepState> UnboundThinking { get; } = [];
    public readonly List<ForgeLiveStepState> AllSteps = [];
    public readonly Dictionary<string, ForgeLiveStepState> ToolStepsById = new(StringComparer.Ordinal);
    public int StepCount { get; set; }
    public int ToolCount { get; set; }
    public readonly StringBuilder ThinkingBuffer = new();
    public ForgeLiveStepState? OpenThinking { get; set; }
    public int OpenResponseIndex { get; set; } = -1;
    public ForgeTranscriptItem? OpenResponse { get; set; }
    public ForgeTranscriptItem? LastResponseRow { get; set; }
    public bool TurnCompletionCounted { get; set; }
    public int StatToolCalls { get; set; }
    public int StatScriptCalls { get; set; }
    public int StatInnerCalls { get; set; }
    public long StatResultBytes { get; set; }
    public int StatSpillCalls { get; set; }
    public long StatSpilledBytes { get; set; }
    public int StatHistoryReads { get; set; }
    public int StatSearchReads { get; set; }
    public readonly StringBuilder TextBuffer = new();

    /// <summary>Blank text chunks held back while no response is open: they neither open a row nor end a reasoning stretch.</summary>
    public readonly StringBuilder PendingTextPrefix = new();
    public DateTimeOffset ResponseStartedAt { get; set; }
    public long LastMarkdownTick { get; set; }
    public bool HasMathDelimiters { get; set; }
    /// <summary>A parked view buffered answer text without rendering Markdown; the document is built once when the view returns.</summary>
    public bool DeferredMarkdownDirty { get; set; }
    public long LastThinkingTick { get; set; }
    public long LastSegmentTick { get; set; }
    public int LastDurationTenth { get; set; } = -1;
    public int LastMetaSecond { get; set; } = -1;
    public int LastMetaStepCount { get; set; } = -1;
    public int LastMetaStageCount { get; set; } = -1;
    public int LastMetaToolCount { get; set; } = -1;
    public bool LastMetaStopping { get; set; }
    public bool IsRunning { get; set; } = true;
    public bool IsStopping { get; set; }
    public TokenUsage TurnUsage { get; set; } = TokenUsage.Empty;
    public bool HasTurnUsage { get; set; }
    public TimeSpan StartStreamElapsed { get; set; }
    public TimeSpan StreamElapsed { get; set; }
    public bool HasError { get; set; }
    public string? ErrorText { get; set; }
    public int FootnoteRowIndex { get; set; } = -1;
    public int DividerRowIndex { get; set; } = -1;
    public int RetryCount { get; set; }
    public long RetryWaitMs { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public long PersistedLastSeq { get; set; }
    public int ActiveCompactionRowIndex { get; set; } = -1;
    public readonly StringBuilder CompactionBuffer = new();
    public long LastCompactionTick { get; set; }
    public bool Finalized { get; set; }
    public string? ModelBadge { get; init; }
    public bool IsSubAgent => Owner is not null;
}

internal sealed class ForgeLiveSubAgent
{
    public required string ParentSessionId { get; init; }
    public string ParentAgentId { get; set; } = "root";
    public string ParentSessionTitle { get; init; } = string.Empty;
    public required string AgentId { get; init; }
    public required string ChildSessionId { get; set; }
    public string Kind { get; set; } = string.Empty;

    public string Task { get; init; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? ProviderId { get; set; }
    public ThinkingEffort? Thinking { get; set; }
    public string BottomTabId { get; init; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public SubAgentStatus Status { get; set; } = SubAgentStatus.Queued;
    public string? Error { get; set; }
    public TimeSpan Elapsed { get; set; }
    public TokenUsage Usage { get; set; } = TokenUsage.Empty;
    public int ContextTokens { get; set; }
    public int? UsableTokens { get; set; }
    public int? TriggerTokens { get; set; }
    public string? CacheTtl { get; set; }
    public int ApiCalls { get; set; }
    public int ToolCalls { get; set; }
    public int? SpillCount { get; set; } = 0;
    public long? SpillBytes { get; set; } = 0;
    public int CompletedTurns { get; set; }
    public TimeSpan CompletedDuration { get; set; }
    public ProviderRateLimit? RateLimit { get; set; }
    public string RateLimitProviderId { get; set; } = string.Empty;
    public bool HasQuota { get; set; }
    public bool IsQuotaWarning { get; set; }
    public bool IsQuotaRejected { get; set; }
    public string QuotaLabel { get; set; } = string.Empty;
    public string QuotaTooltip { get; set; } = string.Empty;
    public string CacheTtlLabel { get; set; } = string.Empty;
    public string CacheTtlTooltip { get; set; } = string.Empty;
    public string UsageChipLabel { get; set; } = "↑0 ↓0 · RC 0.0%";
    public string UsageTooltip { get; set; } = string.Empty;
    public string ContextLabel { get; set; } = "—";
    public string ContextTooltip { get; set; } = Loc.Instance["session.strip.context.tooltip.pending"];
    public string ContextGaugeTooltip { get; set; } =
        Loc.Instance["session.strip.context.tooltip.pending"] + "\n" + Loc.Instance["session.strip.context.autoHint"];
    public float ContextRatio { get; set; }
    public ForgeContextLevel ContextLevel { get; set; }
    public bool HasContextMeasure { get; set; }
    public bool HasRoundHeader { get; set; }
    public string RoundHeader { get; set; } = string.Empty;
    public int RoundHeaderSecond { get; set; } = -1;
    public bool RoundHeaderRunning { get; set; }
    public readonly List<ForgeComposerOption> UsageDetailRows = [];
    public int LastContextTokens { get; set; }
    public string StatusNote { get; set; } = Loc.Instance["subagent.waitingSlot"];
    public bool StopRequested { get; set; }
    public bool OutcomeUnknown { get; set; }

    /// <summary>The child was mid-turn when the process went away: it has no ending of its own, which is not a failure.</summary>
    public bool Interrupted { get; set; }
    public bool IsReadOnly { get; set; }
    public bool FromStoredRow { get; init; }
    public bool HistoryLoaded { get; set; }
    public bool HistoryLoading { get; set; }
    public bool IsResumed { get; set; }
    internal ForgeTranscriptCallbacks<Command>? WrappedCommandCallbacks;
    internal Func<Command, Command>? CommandWrapper;
    internal ForgeSubAgentWrapCache? WrapCache;
    private bool _wasLiveThisRun;
    public bool WasLiveTab => _wasLiveThisRun || !FromStoredRow;
    public void MarkLiveThisRun() => _wasLiveThisRun = true;
    public string LastTask { get; set; } = string.Empty;
    public int RoundCounter { get; set; }
    public TokenUsage LastTurnUsage { get; set; } = TokenUsage.Empty;
    public TimeSpan LastStreamElapsed { get; set; }
    public TokenUsage RunStartCardUsage { get; set; } = TokenUsage.Empty;
    public TokenUsage RunStartLiveUsage { get; set; } = TokenUsage.Empty;
    public bool RunCompletedTurn { get; set; }
    public long OldestSeq { get; set; }
    public long TurnsBefore { get; set; }
    public int PagesLoaded { get; set; }
    public bool HasOlderMessages { get; set; }
    public bool OlderLoadFailed { get; set; }
    public bool LoadingOlderMessages { get; set; }
    public long HistoryGeneration { get; set; }
    public IReadOnlyList<TurnMetric>? Metrics { get; set; }
    public string? ProviderLabelText { get; set; }
    public readonly List<ForgeTranscriptItem> Items = [];
    public readonly ListRows Rows = new(estimate: 76f, capacity: 64);
    public ForgeLiveTurnState? Turn { get; set; }
    public ForgeLiveTurnState? LastTurn { get; set; }
    /// <summary>The task row the next child turn opens with, captured before that turn's meta row is created.</summary>
    public ForgeTranscriptItem? PendingOpeningRow { get; set; }
    public bool IsInFlight => Status is SubAgentStatus.Queued or SubAgentStatus.Running;
    public bool CanStop => IsInFlight && !StopRequested;
    public bool IsAutomation { get; set; }
    private string? _resourceRowId;
    public string ResourceRowId => _resourceRowId ??= "resource_agent_row_" + AgentId;

    /// <summary>
    /// The id Core issued for this child - its kind plus that kind's number ("Worker-1"): the one name every surface shows.
    /// A row without an id of its own (empty, or still carrying its child session id) names its kind instead.
    /// </summary>
    public string DisplayName => AgentId.Length == 0 || string.Equals(AgentId, ChildSessionId, StringComparison.Ordinal)
        ? (string.IsNullOrWhiteSpace(Kind) ? Loc.Instance["subagent.title"] : Kind)
        : AgentId;

    public string StatusText => OutcomeUnknown
        ? Loc.Instance["subagent.ended"]
        : Interrupted
            ? Loc.Instance["subagent.interrupted"]
            : Status switch
            {
                SubAgentStatus.Queued => Loc.Instance["subagent.queued"],
                SubAgentStatus.Running => Loc.Instance["subagent.running"],
                SubAgentStatus.Completed => Loc.Instance["subagent.completed"],
                SubAgentStatus.Stopped => Loc.Instance["subagent.stopped"],
                _ => Loc.Instance["subagent.failed"],
            };

    /// <summary>Old <c>BackToParentText</c>: the breadcrumb button's tooltip and accessible name.</summary>
    public string BackToParentLabel => ParentSessionTitle.Length == 0
        ? string.Empty
        : SessionStrings.SessionBreadcrumbBackToParent(ParentSessionTitle);
}

internal sealed class ForgeSubAgentWrapCache
{
    public required Func<Command, Command> Wrap { get; init; }
    public required ForgeTranscriptCallbacks<Command> Callbacks { get; init; }
    public required Command BackToParent { get; init; }
    public required Command Stop { get; init; }
    public required Command ToggleUsage { get; init; }
    public required Command DismissUsage { get; init; }
    public required Command LoadOlder { get; init; }
}

internal sealed class ForgeLiveQuestionBinding
{
    public required string CallId { get; set; }
    public required string RequestId { get; set; }
    public required ForgeQuestionPrompt Prompt { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public int RowIndex { get; set; }
}

internal sealed class ForgeQueuedQuestion
{
    public required string SessionId { get; init; }
    public required string RequestId { get; init; }
    public required ForgeQuestionPrompt Prompt { get; init; }
}

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly Lock _backendQueueLock = new();
    private readonly List<object> _backendIncoming = [];
    private readonly List<object> _backendDraining = [];
    private object? _backendLastDelta;
    private bool _backendDrainPosted;

    private ForgeLiveTurnState? _liveTurn;
    private const int EarlyChildDeltaLimit = 8192;
    private readonly Dictionary<string, EarlyChildDeltas> _earlyChildDeltas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ForgeLiveSubAgent> _liveSubAgentsById = new(StringComparer.Ordinal);

    /// <summary>
    /// Finishes that reached the window before any row for their child existed (a transcript rebuilt from the store while
    /// the child was ending). Kept by agent id so the row retired the moment it is added instead of staying "running".
    /// </summary>
    private readonly Dictionary<string, AgentSubAgentFinished> _orphanChildFinishes = new(StringComparer.Ordinal);
    private readonly List<ForgeLiveSubAgent> _liveSubAgentList = [];
    private List<ForgeBackgroundJobItem> _liveBackgroundJobs = [];
    private readonly Dictionary<string, (ForgeLiveSubAgent? Owner, int RowIndex)> _backgroundJobRows = new(StringComparer.Ordinal);
    private readonly List<ForgeLiveQuestionBinding> _questionBindings = [];
    private readonly Dictionary<string, ForgeQueuedQuestion> _queuedQuestions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingQuestionSessionIds = new(StringComparer.Ordinal);
    private const int MaxNotifiedRequestIds = 256;
    private readonly ForgeTurnDoneTracker _turnDone;
    private readonly HashSet<string> _notifiedApprovalRequestIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _notifiedApprovalOrder = new();
    private readonly HashSet<string> _notifiedQuestionRequestIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _notifiedQuestionOrder = new();
    private readonly Dictionary<string, ForgeApprovalRecord> _approvalRecords = new(StringComparer.Ordinal);
    private ForgeLiveSubAgent? _commandSubAgentTarget;
    private int _liveTurnNumber;
    private long _turnGeneration;

    /// <summary>
    /// The round generation this window last gave each session. A transcript read back from the store knows no round of
    /// its own, and the generation it continues has to be the one the running turn was launched with - guessing it from
    /// the first event that arrives would let a stale tail event of the previous round capture it.
    /// </summary>
    private readonly ConcurrentDictionary<string, long> _lastTurnGenerationBySession = new(StringComparer.Ordinal);

    /// <summary>Makes <paramref name="generation"/> the round the bound session's view follows, and remembers it for a reload.</summary>
    private void SetLiveTurnGeneration(string sessionId, long generation)
    {
        Interlocked.Exchange(ref _turnGeneration, generation);
        if (!string.IsNullOrEmpty(sessionId))
        {
            _lastTurnGenerationBySession[sessionId] = generation;
        }
    }

    /// <summary>The round generation this window last gave <paramref name="sessionId"/>; zero when it never launched one.</summary>
    private long KnownTurnGeneration(string sessionId) =>
        !string.IsNullOrEmpty(sessionId) && _lastTurnGenerationBySession.TryGetValue(sessionId, out var generation)
            ? generation
            : 0;
    private DateTimeOffset? _lastLiveUserMessageAt;
    private long _liveOldestSeq;
    private bool _liveHasOlderMessages;
    private bool _liveLoadingOlderMessages;
    private bool _liveOlderLoadFailed;
    private int _liveHistoryPagesLoaded;
    private long _liveTurnsBefore;
    private IReadOnlyList<TurnMetric>? _liveSessionMetrics;
    private const int LiveHistoryPageLimit = 8;
    private ForgePendingRevert? _pendingRevert;
    private bool _revertOperationRunning;
    private bool _forkOperationRunning;
    private bool IsRevertNavigationBlocked => _revertOperationRunning || _revertCommitStarting;
    private readonly PointerDrag _transcriptDrawerDrag = new();
    private float _drawerDragStartHeight;
    private float _drawerDragFloorHeight;
    private float _drawerDragCeilingHeight;
    private bool _liveSessionLoading;
    private int _pendingBackgroundLoads;

    internal bool HasPendingBackgroundLoadsForTest => Volatile.Read(ref _pendingBackgroundLoads) > 0;
    private void BeginBackgroundLoad() => Interlocked.Increment(ref _pendingBackgroundLoads);
    private void EndBackgroundLoad() => Interlocked.Decrement(ref _pendingBackgroundLoads);

    private sealed record ComposerDraftBackup(
        string Text,
        IReadOnlyList<ContentBlock> Blocks,
        IReadOnlyList<ForgeComposerAttachment> Views,
        IReadOnlyList<ForgePickedMention> Mentions,
        ComposerPromptState? RedirectPrompt);

    private sealed record ComposerQueuedBackup(
        ComposerPromptState Prompt,
        IReadOnlyList<ForgeComposerAttachment> Views);

    private sealed record ForgePendingRevert(
        string SessionId,
        long FromSeq,
        int FromTurn,
        int RowIndex,
        List<ForgeTranscriptItem> Removed,
        string RestoredText,
        ComposerDraftBackup PreviousDraft,
        List<ComposerQueuedBackup> PreviousQueue,
        int PreviousQueuePaused,
        int PreviousSessionTurnCount);

    private sealed record ForgeApprovalRecord(
        string Id,
        ForgeTranscriptItem Row,
        ApprovalRequest Request,
        ForgeLiveSubAgent? Owner);

    private sealed class PendingBackendDelta
    {
        public required string AgentId { get; init; }
        public required bool IsText { get; init; }
        public required bool IsThinking { get; init; }
        public required bool IsCompaction { get; init; }
        public required bool SessionOwned { get; init; }
        public required string? SessionId { get; init; }
        public required long TurnGeneration { get; init; }
        public StringBuilder Text { get; } = new();
    }

    private sealed class StampedAgentEvent
    {
        public required string? SessionId { get; init; }
        public required AgentEvent Event { get; init; }
        public required bool SessionOwned { get; init; }
        public required ForgeConfiguredModel? Model { get; init; }
        public required long TurnGeneration { get; init; }
    }

    private void EnqueueUiUpdate(Action action)
    {
        lock (_backendQueueLock)
        {
            _backendIncoming.Add(action);
            _backendLastDelta = null;
        }

        PostBackendDrainIfNeeded();
    }

    private void EnqueueAgentEvent(AgentEvent ev, ForgeConfiguredModel? model, string sessionId, long turnGen, bool sessionOwned = false)
    {
        lock (_backendQueueLock)
        {
            if (ev is AgentTextDelta or AgentThinkingDelta or AgentCompactionDelta)
            {
                var isText = ev is AgentTextDelta;
                var isThinking = ev is AgentThinkingDelta;
                var isCompaction = ev is AgentCompactionDelta;
                var text = ev switch
                {
                    AgentTextDelta td => td.Text,
                    AgentThinkingDelta th => th.Text,
                    AgentCompactionDelta c => c.Text,
                    _ => string.Empty,
                };

                if (_backendLastDelta is PendingBackendDelta last &&
                    last.SessionOwned == sessionOwned &&
                    last.AgentId == ev.AgentId &&
                    last.SessionId == sessionId &&
                    last.TurnGeneration == turnGen &&
                    last.IsText == isText &&
                    last.IsThinking == isThinking &&
                    last.IsCompaction == isCompaction)
                {
                    last.Text.Append(text);
                    return;
                }

                var delta = new PendingBackendDelta
                {
                    AgentId = ev.AgentId,
                    IsText = isText,
                    IsThinking = isThinking,
                    IsCompaction = isCompaction,
                    SessionOwned = sessionOwned,
                    SessionId = sessionId,
                    TurnGeneration = turnGen,
                };
                delta.Text.Append(text);
                _backendIncoming.Add(delta);
                _backendLastDelta = delta;
            }
            else
            {
                _backendIncoming.Add(new StampedAgentEvent
                {
                    SessionId = sessionId,
                    Event = ev,
                    SessionOwned = sessionOwned,
                    Model = model,
                    TurnGeneration = turnGen,
                });
                _backendLastDelta = null;
            }
        }

        PostBackendDrainIfNeeded();
    }

    private bool IsCurrentLiveScope(string? sessionId, long turnGeneration, bool sessionOwned)
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            if (_activeLiveSession is null || !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (sessionOwned || turnGeneration == 0)
        {
            return true;
        }

        // The round belongs to its session: a turn another session starts or finishes moves that session's generation
        // only, so this round's events cannot be dropped by a neighbour's turn - a dropped terminal event left the view
        // reading "running" with nothing running, which kept the session busy for good.
        var current = string.IsNullOrEmpty(sessionId)
            ? Interlocked.Read(ref _turnGeneration)
            : KnownTurnGeneration(sessionId);
        if (current == turnGeneration)
        {
            return true;
        }

        if (current != 0)
        {
            return false;
        }

        // A view read back from the store names the round it continues only while a round is really in flight: a stale
        // tail of a finished round must not take the slot and lock the running round out of its own events.
        if (_liveTurn is not { Finalized: false } && !IsBusy(sessionId ?? string.Empty))
        {
            return false;
        }

        SetLiveTurnGeneration(sessionId ?? string.Empty, turnGeneration);
        return true;
    }

    private void PostBackendDrainIfNeeded()
    {
        var shouldPost = false;
        lock (_backendQueueLock)
        {
            if (!_backendDrainPosted)
            {
                _backendDrainPosted = true;
                shouldPost = true;
            }
        }

        if (shouldPost)
        {
            Post(DrainBackendQueueCommand);
        }
    }

    [Command]
    private void DrainBackendQueue()
    {
        while (true)
        {
            List<object> batch;
            lock (_backendQueueLock)
            {
                if (_backendIncoming.Count == 0)
                {
                    if (_backendIncoming.Capacity > 256)
                    {
                        _backendIncoming.TrimExcess();
                    }

                    if (_backendDraining.Capacity > 256)
                    {
                        _backendDraining.TrimExcess();
                    }

                    _backendDrainPosted = false;
                    return;
                }

                _backendDraining.Clear();
                _backendDraining.AddRange(_backendIncoming);
                _backendIncoming.Clear();
                _backendLastDelta = null;
                batch = _backendDraining;
            }

            for (var i = 0; i < batch.Count; i++)
            {
                var entry = batch[i];
                try
                {
                    if (entry is Action action)
                    {
                        action();
                    }
                    else
                    {
                        ProcessBackendSessionEntry(entry, replay: false);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Forge.Logging.ForgeLog.Warn("ui", "backend queue callback failed: " + ex.Message, ex);
                }
            }

            batch.Clear();
        }
    }

    private void ProcessBackendSessionEntry(object entry, bool replay)
    {
        var targetSessionId = entry switch
        {
            PendingBackendDelta pending => pending.SessionId,
            StampedAgentEvent stampedEntry => stampedEntry.SessionId,
            _ => null,
        };
        // The sidebar reads the parked-session roster, so it follows the events of a session that is not on screen; the
        // session on screen keeps its live rows, whose handlers refresh the tree themselves.
        if (entry is StampedAgentEvent agentEvent && UpdateSidebarAgentState(agentEvent))
        {
            RefreshLiveSidebarTree();
        }

        // A replay (opening a parked tab or restoring a floating tab) re-delivers events that were already seen live;
        // the quota hook must not run twice for the same exhausted turn.
        if (!replay
            && entry is StampedAgentEvent quotaEntry
            && quotaEntry.Event is AgentQuotaExhausted { AgentId: "root" } quotaExhausted
            && _backend is not null
            && !string.IsNullOrEmpty(quotaEntry.SessionId))
        {
            var quotaSession = FindLiveSessionInfoById(quotaEntry.SessionId);
            _backend.Runtime.EnsureAutomationRuntime()
                .OnQuotaExhausted(quotaEntry.SessionId, quotaSession?.Title ?? string.Empty, quotaExhausted.Quota);
        }
        if (!string.IsNullOrEmpty(targetSessionId) &&
            !string.Equals(_activeLiveSession?.Id, targetSessionId, StringComparison.Ordinal))
        {
            if (IsFloatingConversationTab(targetSessionId) && EnterFloatingTranscriptSession(targetSessionId))
            {
                try
                {
                    ProcessBackendSessionEntry(entry, replay: true);
                }
                finally
                {
                    ExitFloatingTranscriptSession();
                    InvalidateFloatingConversationWindow(targetSessionId);
                }

                return;
            }

            // A parked session keeps its own view: the event lands in it, so coming back to that session finds the turn
            // continued where it went instead of frozen at the moment the window looked away.
            if (EnterParkedSessionView(targetSessionId))
            {
                try
                {
                    ApplyBoundSessionEntry(entry);
                }
                finally
                {
                    ExitParkedSessionView();
                }

                return;
            }

            // A session the window holds no view of: only what outlives the view is recorded here. Its transcript, running
            // turn and waiting prompts are rebuilt from the store and the backend's live picture when it is opened. A
            // finished round goes through the same gate as one on screen: held while the session still has work, and
            // marked unread only when the active tab does not already show it.
            if (entry is StampedAgentEvent { Event: AgentTurnCompleted { AgentId: "root" } })
            {
                _turnDone.RecordTurnEnded(targetSessionId, ApprovalSessionTitleFor(targetSessionId) ?? targetSessionId);
                _turnDone.TryAnnounce(targetSessionId);
            }

            if (entry is StampedAgentEvent jobEvent)
            {
                switch (jobEvent.Event)
                {
                    case AgentBackgroundJobStarted started:
                        TrackBackgroundJobStarted(started);
                        break;
                    case AgentBackgroundJobProgress progress:
                        TrackBackgroundJobProgress(progress);
                        break;
                    case AgentBackgroundJobFinished finished:
                        TrackBackgroundJobFinished(finished);
                        SignalSessionIdle(jobEvent.SessionId);
                        break;
                }
            }

            return;
        }

        ApplyBoundSessionEntry(entry);
    }

    /// <summary>Draws one event into the view whose fields are currently bound (the session on screen, or a parked one).</summary>
    private void ApplyBoundSessionEntry(object entry)
    {
        if (entry is PendingBackendDelta delta)
        {
            if (!IsCurrentLiveScope(delta.SessionId, delta.TurnGeneration, delta.SessionOwned))
            {
                return;
            }

            var text = delta.Text.ToString();
            if (delta.IsCompaction)
            {
                HandleLiveCompactionDelta(delta.AgentId, text);
            }
            else if (delta.AgentId != "root" && !_liveSubAgentsById.ContainsKey(delta.AgentId))
            {
                // A child's first deltas can outrun its started event on the queue; keep them until the tab exists.
                BufferEarlyChildDelta(delta.AgentId, text, delta.IsThinking);
            }
            else if (delta.IsThinking)
            {
                HandleLiveThinkingDelta(delta.AgentId, text);
            }
            else
            {
                HandleLiveTextDelta(delta.AgentId, text);
            }

            return;
        }

        if (entry is StampedAgentEvent stamped)
        {
            if (!IsCurrentLiveScope(stamped.SessionId, stamped.TurnGeneration, stamped.SessionOwned))
            {
                return;
            }

            if (_parkedSwapTarget.Length > 0 && stamped.Event is AgentInterjected interjected)
            {
                // A parked session's queue lives in its cached composer state, not in the composer on screen.
                RemoveParkedComposerInterjectionChip(_parkedSwapTarget, interjected);
            }
            else
            {
                HandleComposerAgentEvent(stamped.Event);
            }

            HandleLiveAgentEvent(stamped.Event, stamped.SessionId);
        }
    }

    private void ApplyTranscriptRowsClean(List<ForgeTranscriptItem> rows, SessionInfo? session, bool resetUsageStats, bool loadSubAgents = true)
    {
        _approvalRecords.Clear();
        PreservePendingQuestionBindings();
        _questionBindings.Clear();
        _liveTurn = null;
        _backgroundJobRows.Clear();
        _liveTurnNumber = 0;
        _lastLiveUserMessageAt = null;
        TrimTranscriptItemsForCache(_transcriptItems);
        ForgeMarkdownCache.Clear();
        ClearTranscriptImageCache();
        _transcriptItems.Clear();
        ScheduleIdleTrim();

        var maxRound = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            _transcriptItems.Add(rows[i]);
            if (rows[i].Round > maxRound)
            {
                maxRound = rows[i].Round;
            }

            if (rows[i].Kind == ForgeTranscriptRowKind.UserMessage)
            {
                if (rows[i].SequencedUser() && rows[i].At != default)
                {
                    _lastLiveUserMessageAt = rows[i].At;
                }
            }
        }

        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (rows[i].Kind == ForgeTranscriptRowKind.UserMessage && rows[i].CanRevert)
            {
                rows[i].IsLatestPrompt = true;
                break;
            }
        }

        _liveTurnNumber = maxRound;
        if (resetUsageStats)
        {
            ResetSessionUsageStats();
        }

        SeedPromptHistoryFromTranscript();
        _transcriptRows.Reset(_transcriptItems.Count);
        NormalizeMainCompactionBoundary(promoteNewestCompleted: false);
        RefreshTelemetryText();
        if (loadSubAgents && session is not null)
        {
            BeginLoadStoredSubAgents(session);
            TryOpenPendingSidebarSubAgent(session);
        }

        RestoreQueuedQuestionsForActiveSession();
        RefreshPendingQuestionSessions();
        RefreshLiveSidebarTree();
    }

    private void LoadOlderLiveMessages()
    {
        if (_backend is null || _activeLiveSession is null || _liveLoadingOlderMessages || !_liveHasOlderMessages || _liveOldestSeq <= 1 ||
            _revertOperationRunning || _revertCommitStarting)
        {
            return;
        }

        if (_liveHistoryPagesLoaded >= LiveHistoryPageLimit)
        {
            _liveHasOlderMessages = false;
            _liveSessionMetrics = null;
            return;
        }

        var session = _activeLiveSession;
        _liveLoadingOlderMessages = true;
        _liveOlderLoadFailed = false;
        _statusMessage = Loc.Instance["session.loadingOlderStatus"];
        var loadGen = Interlocked.Read(ref _sessionLoadGeneration);
        var beforeSeq = _liveOldestSeq;
        var turnsAbove = _liveTurnsBefore;
        var cachedMetrics = _liveSessionMetrics;

        _ = Task.Run(async () =>
        {
            try
            {
                var pageLoad = await _backend.LoadSessionPageAsync(
                    session.Id, beforeSeq, 100, turnsAbove, cachedMetrics).ConfigureAwait(false);
                var mapped = ForgeTranscriptMapper.MapMessages(
                    pageLoad.Page.Messages,
                    pageLoad.Compactions,
                    pageLoad.LatestCompletedCompactionSeq,
                    pageLoad.Metrics,
                    subAgent: false,
                    turnsBefore: pageLoad.Page.TurnsBefore,
                    resolveCost: ResolveTurnCostText);

                EnqueueUiUpdate(() =>
                {
                    _liveLoadingOlderMessages = false;
                    if (loadGen != Interlocked.Read(ref _sessionLoadGeneration) || _activeLiveSession?.Id != session.Id)
                    {
                        return;
                    }

                    if (mapped.Count == 0)
                    {
                        _liveHasOlderMessages = false;
                        _liveOlderLoadFailed = false;
                        _liveSessionMetrics = null;
                        _statusMessage = Loc.Instance["session.noOlder"];
                        return;
                    }

                    var (anchorItem, anchorWithin) = CaptureTranscriptAnchor(_transcriptRows, _transcriptItems);
                    var insertCount = mapped.Count;
                    if (insertCount > 0)
                    {
                        _transcriptItems.InsertRange(0, mapped);
                        _transcriptRows.Insert(0, insertCount);
                        ShiftMainRowIndicesForInsert(0, insertCount);
                    }

                    _liveHistoryPagesLoaded++;
                    _liveOldestSeq = pageLoad.Page.Messages.Count > 0 ? pageLoad.Page.Messages[0].Seq : _liveOldestSeq;
                    _liveTurnsBefore = pageLoad.Page.TurnsBefore;
                    _liveSessionMetrics = pageLoad.Metrics;
                    _liveHasOlderMessages = pageLoad.Page.HasMore && _liveHistoryPagesLoaded < LiveHistoryPageLimit;
                    if (!_liveHasOlderMessages)
                    {
                        _liveSessionMetrics = null;
                    }

                    NormalizeMainCompactionBoundary(promoteNewestCompleted: false);
                    RestoreTranscriptAnchor(_transcriptRows, _transcriptItems, anchorItem, anchorWithin);
                    _liveOlderLoadFailed = false;
                    _statusMessage = Loc.Instance.Format("session.loadedOlderCount", insertCount.ToString(CultureInfo.InvariantCulture));
                    RefreshTelemetryText();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _liveLoadingOlderMessages = false;
                    if (loadGen == Interlocked.Read(ref _sessionLoadGeneration) && _activeLiveSession?.Id == session.Id)
                    {
                        _liveOlderLoadFailed = true;
                    }

                    _statusMessage = Loc.Instance.Format("session.loadOlderFailedDetail", ex.Message);
                });
            }
        });
    }

    private static (ForgeTranscriptItem? Item, float Within) CaptureTranscriptAnchor(
        ListRows rows,
        IReadOnlyList<ForgeTranscriptItem> items) =>
        items.Count == 0
            ? (null, 0f)
            : (items[Math.Clamp(rows.TopRow, 0, items.Count - 1)], Math.Max(0f, rows.TopWithin));

    private static void RestoreTranscriptAnchor(
        ListRows rows,
        IReadOnlyList<ForgeTranscriptItem> items,
        ForgeTranscriptItem? anchorItem,
        float anchorWithin)
    {
        if (anchorItem is null)
        {
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], anchorItem))
            {
                rows.ShowAtTop(i, anchorWithin);
                return;
            }
        }
    }

    private void ShiftMainRowIndicesForInsert(int at, int count)
    {
        if (count <= 0)
        {
            return;
        }

        ShiftTurnRows(_liveTurn);

        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (binding.RowIndex >= at)
            {
                binding.RowIndex += count;
            }
        }

        foreach (var key in _backgroundJobRows.Keys.ToArray())
        {
            var entry = _backgroundJobRows[key];
            if (entry.Owner is null && entry.RowIndex >= at)
            {
                _backgroundJobRows[key] = (entry.Owner, entry.RowIndex + count);
            }
        }

        if (_pendingRevert is { } pending && pending.RowIndex >= at)
        {
            _pendingRevert = pending with { RowIndex = pending.RowIndex + count };
        }

        if (_contextMenuRowIndex >= at)
        {
            _contextMenuRowIndex += count;
        }

        void ShiftTurnRows(ForgeLiveTurnState? turn)
        {
            if (turn is null)
            {
                return;
            }

            if (turn.UserRowIndex >= at) turn.UserRowIndex += count;
            if (turn.MetaRowIndex >= at) turn.MetaRowIndex += count;
            if (turn.ProcessRowIndex >= at) turn.ProcessRowIndex += count;
            if (turn.OpenResponseIndex >= at) turn.OpenResponseIndex += count;
            if (turn.FootnoteRowIndex >= at) turn.FootnoteRowIndex += count;
            if (turn.DividerRowIndex >= at) turn.DividerRowIndex += count;
            if (turn.ActiveCompactionRowIndex >= at) turn.ActiveCompactionRowIndex += count;
        }
    }

    private void ShiftMainRowIndicesForRemove(int at, int count)
    {
        if (count <= 0 || at < 0)
        {
            return;
        }

        var end = at + count;
        int Map(int index) => index >= end ? index - count : index >= at ? -1 : index;

        ShiftTurnRows(_liveTurn);

        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (binding.RowIndex >= at)
            {
                binding.RowIndex = Map(binding.RowIndex);
            }
        }

        foreach (var key in _backgroundJobRows.Keys.ToArray())
        {
            var entry = _backgroundJobRows[key];
            if (entry.Owner is null && entry.RowIndex >= at)
            {
                _backgroundJobRows[key] = (entry.Owner, Map(entry.RowIndex));
            }
        }

        if (_pendingRevert is { } pending && pending.RowIndex >= at)
        {
            _pendingRevert = pending with { RowIndex = Map(pending.RowIndex) };
        }

        if (_contextMenuRowIndex >= at)
        {
            _contextMenuRowIndex = Map(_contextMenuRowIndex);
        }

        void ShiftTurnRows(ForgeLiveTurnState? turn)
        {
            if (turn is null)
            {
                return;
            }

            if (turn.UserRowIndex >= at) turn.UserRowIndex = Map(turn.UserRowIndex);
            if (turn.MetaRowIndex >= at) turn.MetaRowIndex = Map(turn.MetaRowIndex);
            if (turn.ProcessRowIndex >= at) turn.ProcessRowIndex = Map(turn.ProcessRowIndex);
            if (turn.OpenResponseIndex >= at) turn.OpenResponseIndex = Map(turn.OpenResponseIndex);
            if (turn.FootnoteRowIndex >= at) turn.FootnoteRowIndex = Map(turn.FootnoteRowIndex);
            if (turn.DividerRowIndex >= at) turn.DividerRowIndex = Map(turn.DividerRowIndex);
            if (turn.ActiveCompactionRowIndex >= at) turn.ActiveCompactionRowIndex = Map(turn.ActiveCompactionRowIndex);
        }
    }

    private void NormalizeMainCompactionBoundary(bool promoteNewestCompleted = true)
    {
        if (_transcriptItems.Count == 0)
        {
            return;
        }

        var plan = ForgeTranscriptMapper.PlanCompactionBoundary(_transcriptItems, promoteNewestCompleted);
        ForgeTranscriptItem? splitSource = null;
        ForgeTranscriptItem? splitBefore = null;
        ForgeTranscriptItem? splitAfter = null;
        var splitStep = -1;
        ForgeTranscriptMapper.ApplyCompactionBoundaryPlan(
            plan,
            index => _transcriptItems.RemoveAt(index),
            index =>
            {
                _transcriptRows.Remove(index, 1);
                ShiftMainRowIndicesForRemove(index, 1);
            },
            (index, row) => _transcriptItems.InsertRange(index, [row]),
            index =>
            {
                _transcriptRows.Insert(index, 1);
                ShiftMainRowIndicesForInsert(index, 1);
            },
            (index, stepIndex) =>
            {
                var source = _transcriptItems[index];
                if (source.Kind != ForgeTranscriptRowKind.TurnProcess || source.Steps is not { } steps ||
                    stepIndex <= 0 || stepIndex >= steps.Count)
                {
                    return;
                }

                var (before, after) = ForgeTranscriptMapper.SplitStageRow(source, stepIndex);
                splitSource = source;
                splitBefore = before;
                splitAfter = after;
                splitStep = stepIndex;
                _transcriptItems.ReplaceAt(index, before);
                _transcriptItems.InsertRange(index + 1, [after]);
            },
            index =>
            {
                _transcriptRows.Insert(index, 1);
                ShiftMainRowIndicesForInsert(index, 1);
            });

        if (splitSource is not null && _liveTurn is { } live)
        {
            UpdateLiveTurnAfterStageSplit(live, splitSource, splitBefore!, splitAfter!, splitStep);
        }
    }

    private void UpdateLiveTurnAfterStageSplit(
        ForgeLiveTurnState turn,
        ForgeTranscriptItem source,
        ForgeTranscriptItem before,
        ForgeTranscriptItem after,
        int splitStepIndex)
    {
        var stageRowIndex = turn.StageRows.IndexOf(source);
        if (stageRowIndex >= 0)
        {
            turn.StageRows[stageRowIndex] = before;
            turn.StageRows.Insert(stageRowIndex + 1, after);
        }

        if (!ReferenceEquals(turn.ProcessRow, source))
        {
            return;
        }

        if (splitStepIndex > 0)
        {
            if (splitStepIndex < turn.StageSteps.Count)
            {
                turn.StageSteps.RemoveRange(0, splitStepIndex);
            }
            else
            {
                turn.StageSteps.Clear();
            }
        }

        turn.StageStepItems = after.Steps is { } afterSteps ? [.. afterSteps] : [];
        turn.StageSegments = [];
        turn.BarSegments = [];
        turn.ProcessRow = after;
        turn.ProcessRowIndex = FindRowIndex(turn, after);
        if (!turn.Finalized)
        {
            RefreshLiveStage(turn, force: true);
            RefreshLiveTurnMeta(turn, force: true);
        }
    }

    private void RefreshResourceInspectorIfOpen()
    {
        if (_isResourceInspectorOpen)
        {
            _resourceSnapshotDirty = true;
            Invalidate();
        }
    }

    /// <summary>
    /// Opens a live turn and its first row. <paramref name="syntheticOpening"/> is that row when the turn is not the
    /// person's own words - a background result or a sub-agent report that became this session's next task - so it is
    /// drawn as the notice it replays as, not as a user bubble.
    /// </summary>
    private void StartLiveTurn(
        string sessionId,
        ForgeConfiguredModel model,
        string content,
        IReadOnlyList<ContentBlock>? attachments,
        ForgeLiveSubAgent? owner = null,
        IReadOnlyList<ContentBlock>? mentionBlocks = null,
        ForgeSyntheticNoticeContent? syntheticOpening = null)
    {
        var now = DateTimeOffset.UtcNow;
        var timeText = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var isSubAgent = owner is not null;
        var roundNumber = isSubAgent ? 0 : ++_liveTurnNumber;
        var roundLabel = !isSubAgent && roundNumber > 0 ? ForgeTranscriptLocalization.RoundLabel(roundNumber) : string.Empty;
        var gap = TimeSpan.Zero;
        if (!isSubAgent && _lastLiveUserMessageAt is { } previous && now > previous)
        {
            gap = now - previous;
        }

        var gapLabel = gap > TimeSpan.Zero ? ForgeTranscriptLocalization.GapLabel(gap) : string.Empty;

        if (!isSubAgent)
        {
            _lastLiveUserMessageAt = now;
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                var previousRow = _transcriptItems[i];
                if (previousRow.Kind == ForgeTranscriptRowKind.TurnFootnote)
                {
                    previousRow.CanRetry = false;
                    previousRow.CanResume = false;
                }
            }
        }

        var attachmentsList = BuildLiveAttachments(attachments);
        ForgeTranscriptItem userRow;
        if (syntheticOpening is { } synthetic)
        {
            // The notice the replay draws for this stored message, with the position only a live row has.
            userRow = BuildSyntheticNoticeItem(synthetic, "live_u_" + Guid.NewGuid().ToString("N")[..8], now, roundNumber);
            userRow.RoundLabel = roundLabel;
            userRow.GapLabel = gapLabel;
            userRow.HasRailBelow = true;
        }
        else
        {
            userRow = new ForgeTranscriptItem
            {
                Id = "live_u_" + Guid.NewGuid().ToString("N")[..8],
                Kind = ForgeTranscriptRowKind.UserMessage,
                At = now,
                Timestamp = timeText,
                AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
                Text = content,
                Round = roundNumber,
                RoundLabel = roundLabel,
                GapLabel = gapLabel,
                Attachments = attachmentsList.Count > 0 ? attachmentsList : null,
                MentionBlocks = mentionBlocks is { Count: > 0 } ? mentionBlocks : null,
                CanCopy = content.Length > 0,
                CanFork = false,
                CanRevert = false,
                IsLatestPrompt = !isSubAgent,
                HasRailBelow = true,
            };
            userRow.SetRefresh(
                ForgeTranscriptRefreshKind.UserMessage,
                new ForgeUserMessageRefresh(isSubAgent, roundNumber, gap > TimeSpan.Zero ? gap : null));
        }

        if (!isSubAgent)
        {
            // Every Forge turn resumes a fresh root instance whose counters start at zero, so the live turn's
            // baseline must start at zero too instead of carrying the previous turn's totals.
            _lastAgentCumulativeUsage["root"] = TokenUsage.Empty;
            _lastAgentStreamElapsed["root"] = TimeSpan.Zero;
        }

        var turn = new ForgeLiveTurnState
        {
            SessionId = sessionId,
            AgentKey = owner?.AgentId ?? "root",
            TurnNumber = roundNumber,
            StartedAt = now,
            TimeText = timeText,
            RoundLabel = roundLabel,
            GapLabel = gapLabel,
            Gap = gap > TimeSpan.Zero ? gap : null,
            Model = model,
            Owner = owner,
            UserRow = userRow,
            OpeningRow = userRow,
            ModelBadge = FormatLiveModelBadge(model),
            StartStreamElapsed = _lastAgentStreamElapsed.TryGetValue(owner?.AgentId ?? "root", out var prevStream) ? prevStream : TimeSpan.Zero,
        };

        if (isSubAgent)
        {
            owner!.Rows.Add(1);
            owner.Items.Add(userRow);
            owner.Turn = turn;
        }
        else
        {
            _transcriptItems.Add(userRow);
            _transcriptRows.Add(1);
            // clear previous "latest prompt" flag
            for (var i = _transcriptItems.Count - 2; i >= 0; i--)
            {
                if (_transcriptItems[i].Kind == ForgeTranscriptRowKind.UserMessage)
                {
                    _transcriptItems[i].IsLatestPrompt = false;
                    break;
                }
            }
        }

        turn.UserRowIndex = FindRowIndex(turn, userRow);
        var metaRow = CreateLiveMetaRow(turn);
        AddTurnRow(turn, metaRow);
        turn.MetaRow = metaRow;
        turn.MetaRowIndex = FindRowIndex(turn, metaRow);

        if (isSubAgent)
        {
            owner!.Turn = turn;
        }
        else
        {
            _liveTurn = turn;
        }

        RefreshLiveTurnMeta(turn, force: true, scroll: false);
    }

    private static IReadOnlyList<ForgeMessageAttachment> BuildLiveAttachments(IReadOnlyList<ContentBlock>? blocks) =>
        blocks is null || blocks.Count == 0
            ? []
            : ForgeTranscriptMapper.BuildAttachments(blocks, "live_att_");

    private static string FormatLiveModelBadge(ForgeConfiguredModel? model)
    {
        if (model is null)
        {
            return string.Empty;
        }

        var effort = model.DefaultThinking;
        return model.DisplayName + (effort != ThinkingEffort.Off ? " · " + ForgeUsageFormatter.FormatThinkingLabel(effort) : string.Empty);
    }

    private static ForgeTranscriptItem CreateLiveMetaRow(ForgeLiveTurnState turn)
    {
        var roundLabel = !turn.IsSubAgent && turn.TurnNumber > 0
            ? ForgeTranscriptLocalization.RoundLabel(turn.TurnNumber)
            : string.Empty;
        var gapLabel = turn.Gap is { } gap ? ForgeTranscriptLocalization.GapLabel(gap) : string.Empty;
        var meta = new ForgeTranscriptItem
        {
            Id = "live_meta_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.TurnMeta,
            Timestamp = turn.TimeText,
            Round = turn.TurnNumber,
            RoundLabel = roundLabel,
            GapLabel = gapLabel,
            TurnStatus = ForgeTurnStatus.Running,
            TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Running),
            TurnHeaderMeta = ForgeTranscriptLocalization.TurnMetaText(
                roundLabel,
                gapLabel,
                turn.TimeText,
                0,
                0,
                0,
                0.0),
            HasRailBelow = true,
        };
        meta.SetRefresh(
            ForgeTranscriptRefreshKind.TurnMeta,
            new ForgeLiveTurnMetaRefresh(
                turn.IsSubAgent,
                turn.TurnNumber,
                turn.Gap,
                turn.TimeText,
                turn.StartedAt,
                () => (turn.EndedAt, turn.StepCount, turn.StageCount, turn.ToolCount),
                turn.UserRow));
        return meta;
    }

    private void AddTurnRow(ForgeLiveTurnState turn, ForgeTranscriptItem row)
    {
        if (turn.Owner is { } owner)
        {
            LinkPreviousRail(owner.Items, row);
            owner.Items.Add(row);
            owner.Rows.Add(1);
            return;
        }

        LinkPreviousRail(_transcriptItems, row);
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
    }

    private static void LinkPreviousRail(IReadOnlyList<ForgeTranscriptItem> items, ForgeTranscriptItem next)
    {
        if (items.Count == 0 || !LinksPreviousRail(next.Kind))
        {
            return;
        }

        var previous = items[items.Count - 1];
        if (CarriesTurnRail(previous.Kind))
        {
            previous.HasRailBelow = true;
        }
    }

    private static bool LinksPreviousRail(ForgeTranscriptRowKind kind) => kind is
        ForgeTranscriptRowKind.TurnMeta or
        ForgeTranscriptRowKind.TurnProcess or
        ForgeTranscriptRowKind.AssistantResponse or
        ForgeTranscriptRowKind.QuestionCard or
        ForgeTranscriptRowKind.Notice or
        ForgeTranscriptRowKind.SyntheticNotice or
        ForgeTranscriptRowKind.ApprovalCard or
        ForgeTranscriptRowKind.CompactionDivider or
        ForgeTranscriptRowKind.KeepBoundary or
        ForgeTranscriptRowKind.BackgroundJobStrip;

    private static bool CarriesTurnRail(ForgeTranscriptRowKind kind) => kind is
        ForgeTranscriptRowKind.UserMessage or
        ForgeTranscriptRowKind.TurnMeta or
        ForgeTranscriptRowKind.TurnProcess or
        ForgeTranscriptRowKind.AssistantResponse or
        ForgeTranscriptRowKind.QuestionCard or
        ForgeTranscriptRowKind.Notice or
        ForgeTranscriptRowKind.SyntheticNotice or
        ForgeTranscriptRowKind.ApprovalCard or
        ForgeTranscriptRowKind.CompactionDivider or
        ForgeTranscriptRowKind.KeepBoundary or
        ForgeTranscriptRowKind.BackgroundJobStrip;

    private int FindRowIndex(ForgeLiveTurnState turn, ForgeTranscriptItem row)
    {
        if (turn.Owner is { } owner)
        {
            return owner.Items.IndexOf(row);
        }

        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_transcriptItems[i], row))
            {
                return i;
            }
        }

        return -1;
    }

    private void HandleLiveThinkingDelta(string agentId, string text)
    {
        var turn = ResolveLiveTurn(agentId);
        if (turn is null || turn.Finalized)
        {
            return;
        }

        if (turn.OpenResponse is null)
        {
            turn.PendingTextPrefix.Clear();
        }

        // A thought chunk arriving while the answer streams (ACP agents interleave agent_thought_chunk with
        // agent_message_chunk) neither seals the answer as narration nor opens a card after it: the answer keeps its row
        // and the reasoning joins the card the answer sits under - the card and the one answer the stored message
        // replays into.
        if (turn.OpenThinking is null)
        {
            var stepItem = new ForgeStepItem
            {
                Id = "live_think_" + Guid.NewGuid().ToString("N")[..8],
                Family = ForgeStepFamily.Thinking,
                Title = ForgeTranscriptLocalization.ReasoningTitle,
                TargetSummary = Loc.Instance.Format("turn.thinkingChars", "0"),
                DurationText = ForgeTranscriptLocalization.ThinkingName,
                TextState = ForgeStepTextState.Thinking,
                IsCompleted = false,
                DetailText = string.Empty,
            };
            var state = new ForgeLiveStepState
            {
                Item = stepItem,
                StartedAt = DateTimeOffset.UtcNow,
                IsTool = false,
            };
            turn.ThinkingBuffer.Clear();
            turn.OpenThinking = state;
            turn.UnboundThinking.Add(state);
            if (turn.OpenResponse is null)
            {
                AddLiveStep(turn, state, forceRefresh: true);
            }
            else
            {
                AddInterleavedThinkingStep(turn, state);
            }
        }

        turn.ThinkingBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        var thinkingIntervalMs = turn.ThinkingBuffer.Length <= 16_384 ? 80L : 200L;
        if (nowTick - turn.LastThinkingTick < thinkingIntervalMs)
        {
            return;
        }

        turn.LastThinkingTick = nowTick;
        var step = turn.OpenThinking;
        var elapsed = Math.Max(0.0, (DateTimeOffset.UtcNow - step.StartedAt).TotalSeconds);
        step.Item.TargetSummary = Loc.Instance.Format("turn.thinkingChars", turn.ThinkingBuffer.Length.ToString(CultureInfo.InvariantCulture));
        step.Item.DurationText = ForgeTranscriptMapper.FormatElapsed(elapsed);
        if (turn.ProcessRow is { IsStepsExpanded: true })
        {
            step.Item.DetailText = turn.ThinkingBuffer.ToString();
        }

        RefreshLiveStage(turn, force: false);
    }

    private void EnsureLiveStage(ForgeLiveTurnState turn)
    {
        if (turn.ProcessRow is not null)
        {
            if (!turn.ProcessRowReopened)
            {
                return;
            }

            // The reopened card above a streaming answer took a thought chunk the answer interleaved; a real step after
            // that text belongs to a new card below the answer, so the reopened card is settled first.
            RefreshLiveStage(turn, force: true);
            SealLiveStage(turn);
        }

        turn.StageCount++;
        // Each stage owns its lists: closed stage rows keep pointing at their own steps/segments while the next stage grows.
        turn.StageSteps = [];
        turn.StageStepItems = [];
        turn.StageSegments = [];
        turn.BarSegments = [];
        var proc = CreateLiveStageRow(turn);
        AddTurnRow(turn, proc);
        turn.StageRows.Add(proc);
        turn.ProcessRow = proc;
        turn.ProcessRowIndex = FindRowIndex(turn, proc);
        if (turn.MetaRow is not null)
        {
            turn.MetaRow.HasRailBelow = true;
        }
    }

    private static ForgeTranscriptItem CreateLiveStageRow(ForgeLiveTurnState turn)
    {
        var turnSeq = turn.UserRow is { Seq: > 0 } userRow ? userRow.Seq : turn.MetaRow?.Seq ?? 0;
        var proc = new ForgeTranscriptItem
        {
            Id = "live_proc_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.TurnProcess,
            Seq = turnSeq,
            Round = turn.TurnNumber,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            StageIndex = turn.StageCount,
            TurnStatus = ForgeTurnStatus.Running,
            StepSummaryText = ForgeTranscriptLocalization.StageHeaderText(
                turn.StageCount,
                ForgeTranscriptLocalization.ThinkingName,
                0,
                0,
                0),
            ElapsedText = ForgeTranscriptLocalization.None,
            IsThinking = false,
            HasRailAbove = true,
            HasRailBelow = false,
            Steps = turn.StageStepItems,
            Segments = turn.BarSegments,
        };
        proc.SetRefresh(ForgeTranscriptRefreshKind.Stage);
        return proc;
    }

    private void AddLiveStep(ForgeLiveTurnState turn, ForgeLiveStepState state, bool forceRefresh)
    {
        SealLiveResponse(turn, intermediate: true);
        turn.PendingTextPrefix.Clear();
        EnsureLiveStage(turn);
        turn.StageSteps.Add(state);
        turn.StageStepItems.Add(state.Item);
        turn.StepCount++;
        turn.AllSteps.Add(state);
        if (state.IsTool)
        {
            turn.ToolCount++;
        }

        RefreshLiveStage(turn, force: forceRefresh);
        RefreshLiveTurnMeta(turn, force: forceRefresh);
    }

    /// <summary>
    /// A thought chunk the agent interleaved into a streaming answer: the answer row stays open and the step joins the
    /// stage card above the answer, which is reopened as the open stage so its header and bar count the step. A turn whose
    /// answer began before any step has no card there yet: the card goes above the answer, where the replay draws it.
    /// </summary>
    private void AddInterleavedThinkingStep(ForgeLiveTurnState turn, ForgeLiveStepState state)
    {
        var answerIndex = FindRowIndex(turn, turn.OpenResponse!);
        var above = answerIndex > 0 ? RowAt(turn, answerIndex - 1) : null;
        if (above is not null && turn.StageRows.Count > 0 && ReferenceEquals(above, turn.StageRows[^1]))
        {
            turn.ProcessRow = above;
            turn.ProcessRowIndex = answerIndex - 1;
        }
        else
        {
            InsertLiveStageAboveAnswer(turn, answerIndex);
        }

        turn.ProcessRowReopened = true;
        turn.StageSteps.Add(state);
        turn.StageStepItems.Add(state.Item);
        turn.StepCount++;
        turn.AllSteps.Add(state);
        RefreshLiveStage(turn, force: true);
        RefreshLiveTurnMeta(turn, force: true);
    }

    private ForgeTranscriptItem? RowAt(ForgeLiveTurnState turn, int index)
    {
        if (turn.Owner is { } owner)
        {
            return index >= 0 && index < owner.Items.Count ? owner.Items[index] : null;
        }

        return index >= 0 && index < _transcriptItems.Count ? _transcriptItems[index] : null;
    }

    private void InsertLiveStageAboveAnswer(ForgeLiveTurnState turn, int answerIndex)
    {
        if (turn.ProcessRow is not null)
        {
            SealLiveStage(turn);
        }

        turn.StageCount++;
        // The inserted card owns its lists, like every other stage card.
        turn.StageSteps = [];
        turn.StageStepItems = [];
        turn.StageSegments = [];
        turn.BarSegments = [];
        var proc = CreateLiveStageRow(turn);
        if (turn.Owner is { } owner)
        {
            var index = Math.Clamp(answerIndex, 0, owner.Items.Count);
            owner.Items.InsertRange(index, [proc]);
            owner.Rows.Insert(index, 1);
            ShiftSubAgentRowIndicesForInsert(owner, index, 1);
        }
        else
        {
            var index = Math.Clamp(answerIndex, 0, _transcriptItems.Count);
            _transcriptItems.InsertRange(index, [proc]);
            _transcriptRows.Insert(index, 1);
            ShiftMainRowIndicesForInsert(index, 1);
        }

        // The answer already carries the rail above it; the card inserted between takes the rail on to the answer.
        proc.HasRailBelow = true;
        turn.StageRows.Add(proc);
        turn.ProcessRow = proc;
        turn.ProcessRowIndex = FindRowIndex(turn, proc);
    }

    private static void RefreshLiveStage(ForgeLiveTurnState turn, bool force)
    {
        if (turn.ProcessRow is not { } proc)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var nowTick = Environment.TickCount64;
        if (!force && nowTick - turn.LastSegmentTick < 80)
        {
            return;
        }

        turn.LastSegmentTick = nowTick;
        var steps = turn.StageSteps;
        if (turn.StageSegments.Count > steps.Count)
        {
            turn.StageSegments.RemoveRange(steps.Count, turn.StageSegments.Count - steps.Count);
        }

        var activeIndex = -1;
        ForgeLiveStepState? activeStep = null;
        var stageMs = 0.0;
        var toolCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var stepState = steps[i];
            var item = stepState.Item;
            var isCompleted = stepState.EndedAt is not null && item.IsCompleted;
            var end = stepState.EndedAt ?? now;
            var elapsed = end - stepState.StartedAt;
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            var durMs = elapsed.TotalMilliseconds;
            item.DurationMs = durMs;
            stageMs += durMs;
            if (!isCompleted)
            {
                activeIndex = i;
                activeStep = stepState;
            }

            if (item.Family != ForgeStepFamily.Thinking)
            {
                toolCount++;
            }

            // A call that started a background job keeps its step row and its live elapsed, but the bar has no segment for
            // it: the job outlives the call, so a segment would stand for something that already returned.
            var bgJob = item.BackgroundJob;
            if (bgJob is not null)
            {
                item.DurationText = bgJob.ElapsedText;
                if (i < turn.StageSegments.Count)
                {
                    turn.StageSegments[i] = default;
                }
                else
                {
                    turn.StageSegments.Add(default);
                }

                continue;
            }

            if (!force && isCompleted && i < turn.StageSegments.Count && !turn.StageSegments[i].IsActive)
            {
                continue;
            }

            var durText = ForgeTranscriptMapper.FormatElapsed(durMs / 1000.0);
            item.DurationText = durText;
            var label = item.Family == ForgeStepFamily.Thinking
                ? ForgeTranscriptLocalization.ThinkingName
                : ForgeTranscriptMapper.CompactSegmentLabel(item.Title);
            var preview = ForgeTranscriptMapper.BuildStepTooltip(item, i + 1, durMs);
            var seg = new ForgeDurationSegment(
                Family: item.Family,
                Label: label,
                Weight: (float)Math.Max(0.04, Math.Sqrt(Math.Max(0.04, durMs / 1000.0))),
                DurationText: durText,
                HasError: item.HasError,
                DurationMs: durMs,
                IsActive: activeIndex == i,
                StepIndex: i,
                HoverPreview: preview);
            if (i < turn.StageSegments.Count)
            {
                turn.StageSegments[i] = seg;
            }
            else
            {
                turn.StageSegments.Add(seg);
            }
        }

        var bar = turn.BarSegments;
        bar.Clear();
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Item.BackgroundJob is not null)
            {
                continue;
            }

            bar.Add(turn.StageSegments[i]);
        }

        var stageElapsedSec = Math.Max(0.0, stageMs / 1000.0);
        var dominant = ForgeTranscriptLocalization.DominantStageName(turn.StageStepItems);
        proc.StepSummaryText = ForgeTranscriptLocalization.StageHeaderText(
            turn.StageCount,
            dominant,
            steps.Count,
            toolCount,
            stageElapsedSec);
        proc.StageElapsedSeconds = stageElapsedSec;
        proc.ElapsedText = ForgeTranscriptMapper.FormatElapsed(stageElapsedSec);
        proc.IsThinking = turn.OpenThinking is not null;
        ApplyLiveStageStatus(turn, proc, activeStep);
        proc.TurnStatus = ForgeTurnStatus.Running;
        proc.Steps = turn.StageStepItems;
        proc.Segments = bar;
        proc.BarLayoutVersion++;
        proc.IsStageCurrent = turn.IsRunning && !turn.IsStopping;
    }

    private static void ApplyLiveStageStatus(
        ForgeLiveTurnState turn,
        ForgeTranscriptItem proc,
        ForgeLiveStepState? activeStep)
    {
        if (!turn.IsRunning || turn.IsStopping)
        {
            proc.LiveStatus = ForgeTranscriptLiveStatus.None;
            proc.LiveStatusTarget = string.Empty;
            proc.LiveStatusElapsedSeconds = 0.0;
        }
        else if (activeStep is { } step)
        {
            var item = step.Item;
            if (item.IsAwaitingApproval)
            {
                proc.LiveStatus = ForgeTranscriptLiveStatus.WaitingApproval;
                proc.LiveStatusTarget = item.Title;
                proc.LiveStatusElapsedSeconds = 0.0;
            }
            else
            {
                proc.LiveStatus = ForgeTranscriptLiveStatus.Running;
                proc.LiveStatusTarget = item.Family == ForgeStepFamily.Thinking
                    ? ForgeTranscriptLocalization.ThinkingName
                    : item.Title;
                proc.LiveStatusElapsedSeconds = Math.Max(0.0, item.DurationMs / 1000.0);
            }
        }
        else
        {
            proc.LiveStatus = ForgeTranscriptLiveStatus.Working;
            proc.LiveStatusTarget = string.Empty;
            proc.LiveStatusElapsedSeconds = 0.0;
        }

        proc.LiveStatusText = ForgeTranscriptLocalization.LiveStatusText(
            proc.LiveStatus,
            proc.LiveStatusTarget,
            proc.LiveStatusElapsedSeconds);
    }

    private static void SealLiveStage(ForgeLiveTurnState turn)
    {
        if (turn.ProcessRow is not { } proc)
        {
            return;
        }

        proc.LiveStatus = ForgeTranscriptLiveStatus.None;
        proc.LiveStatusTarget = string.Empty;
        proc.LiveStatusElapsedSeconds = 0.0;
        proc.LiveStatusText = string.Empty;
        proc.IsThinking = false;
        proc.IsStageCurrent = false;
        proc.TurnStatus = proc.Steps?.Any(static step => step.HasError) == true
            ? ForgeTurnStatus.Failed
            : ForgeTurnStatus.Completed;
        proc.BarLayoutVersion++;
        turn.ProcessRow = null;
        turn.ProcessRowIndex = -1;
        turn.ProcessRowReopened = false;
        if (turn.MetaRow is { } meta)
        {
            meta.IsWorking = turn.IsRunning && !turn.IsStopping;
        }
    }

    private void RemoveTurnRow(ForgeLiveTurnState turn, ForgeTranscriptItem row)
    {
        var index = FindRowIndex(turn, row);
        if (index < 0)
        {
            return;
        }

        if (turn.Owner is { } owner)
        {
            owner.Items.RemoveAt(index);
            owner.Rows.Remove(index, 1);
            ShiftSubAgentRowIndicesForRemove(owner, index, 1);
            return;
        }

        _transcriptItems.RemoveAt(index);
        _transcriptRows.Remove(index, 1);
        ShiftMainRowIndicesForRemove(index, 1);
    }

    private void DiscardLiveAttemptOutput(ForgeLiveTurnState turn)
    {
        if (turn.OpenResponse is { } openRow)
        {
            RemoveTurnRow(turn, openRow);
            if (ReferenceEquals(turn.LastResponseRow, openRow))
            {
                turn.LastResponseRow = null;
            }

            turn.OpenResponse = null;
            turn.OpenResponseIndex = -1;
            turn.TextBuffer.Clear();
            turn.PendingTextPrefix.Clear();
            turn.DeferredMarkdownDirty = false;
            turn.HasMathDelimiters = false;
        }
        else
        {
            turn.PendingTextPrefix.Clear();
        }

        if (turn.UnboundThinking.Count > 0 || turn.OpenThinking is not null)
        {
            var removedItems = new HashSet<ForgeStepItem>();
            for (var i = 0; i < turn.UnboundThinking.Count; i++)
            {
                var state = turn.UnboundThinking[i];
                removedItems.Add(state.Item);
                if (turn.AllSteps.Remove(state))
                {
                    turn.StepCount = Math.Max(0, turn.StepCount - 1);
                }
            }

            if (turn.OpenThinking is { } openThinking && removedItems.Add(openThinking.Item))
            {
                if (turn.AllSteps.Remove(openThinking))
                {
                    turn.StepCount = Math.Max(0, turn.StepCount - 1);
                }
            }

            for (var s = turn.StageRows.Count - 1; s >= 0; s--)
            {
                var stageRow = turn.StageRows[s];
                if (ReferenceEquals(stageRow, turn.ProcessRow))
                {
                    turn.StageSteps.RemoveAll(step => removedItems.Contains(step.Item));
                    turn.StageStepItems.RemoveAll(removedItems.Contains);
                    if (turn.StageSteps.Count == 0)
                    {
                        RemoveTurnRow(turn, stageRow);
                        turn.StageRows.RemoveAt(s);
                        turn.StageCount = Math.Max(0, turn.StageCount - 1);
                        turn.ProcessRow = null;
                        turn.ProcessRowIndex = -1;
                        turn.ProcessRowReopened = false;
                        turn.StageSteps = [];
                        turn.StageStepItems = [];
                        turn.StageSegments = [];
                        turn.BarSegments = [];
                    }
                    else
                    {
                        RefreshLiveStage(turn, force: true);
                    }

                    continue;
                }

                var aliasesCurrentStage = ReferenceEquals(stageRow.Steps, turn.StageStepItems);
                var existing = stageRow.Steps;
                var removedAny = false;
                var remainingCount = existing?.Count ?? 0;

                if (existing is List<ForgeStepItem> list)
                {
                    removedAny = list.RemoveAll(removedItems.Contains) > 0;
                    remainingCount = list.Count;
                }
                else if (existing is { Count: > 0 })
                {
                    List<ForgeStepItem>? kept = null;
                    for (var i = 0; i < existing.Count; i++)
                    {
                        var item = existing[i];
                        if (removedItems.Contains(item))
                        {
                            removedAny = true;
                            if (kept is null)
                            {
                                kept = new List<ForgeStepItem>(existing.Count - 1);
                                for (var j = 0; j < i; j++)
                                {
                                    kept.Add(existing[j]);
                                }
                            }
                        }
                        else
                        {
                            kept?.Add(item);
                        }
                    }

                    if (kept is not null)
                    {
                        stageRow.Steps = kept;
                        remainingCount = kept.Count;
                    }
                }

                if (aliasesCurrentStage)
                {
                    turn.StageSteps.RemoveAll(step => removedItems.Contains(step.Item));
                }

                if (!removedAny)
                {
                    continue;
                }

                if (remainingCount == 0)
                {
                    RemoveTurnRow(turn, stageRow);
                    turn.StageRows.RemoveAt(s);
                    turn.StageCount = Math.Max(0, turn.StageCount - 1);
                    if (aliasesCurrentStage)
                    {
                        turn.StageSteps = [];
                        turn.StageStepItems = [];
                        turn.StageSegments = [];
                        turn.BarSegments = [];
                    }
                }
                else
                {
                    RebuildSealedStageRow(stageRow, s + 1);
                }
            }

            turn.OpenThinking = null;
            turn.ThinkingBuffer.Clear();
            turn.UnboundThinking.Clear();
        }

        RefreshLiveTurnMeta(turn, force: true);
    }

    private static void RebuildSealedStageRow(ForgeTranscriptItem stageRow, int stageNumber)
    {
        var steps = stageRow.Steps;
        if (steps is null)
        {
            return;
        }

        var segments = new List<ForgeDurationSegment>(steps.Count);
        var stageMs = 0.0;
        var toolCount = 0;
        var hasError = false;

        for (var i = 0; i < steps.Count; i++)
        {
            var item = steps[i];
            var durMs = Math.Max(0.0, item.DurationMs);
            stageMs += durMs;
            if (item.Family != ForgeStepFamily.Thinking)
            {
                toolCount++;
            }

            if (item.HasError)
            {
                hasError = true;
            }

            if (item.BackgroundJob is not null)
            {
                continue;
            }

            var durText = ForgeTranscriptMapper.FormatElapsed(durMs / 1000.0);
            var label = item.Family == ForgeStepFamily.Thinking
                ? ForgeTranscriptLocalization.ThinkingName
                : ForgeTranscriptMapper.CompactSegmentLabel(item.Title);
            var preview = ForgeTranscriptMapper.BuildStepTooltip(item, i + 1, durMs);
            segments.Add(new ForgeDurationSegment(
                Family: item.Family,
                Label: label,
                Weight: (float)Math.Max(0.04, Math.Sqrt(Math.Max(0.04, durMs / 1000.0))),
                DurationText: durText,
                HasError: item.HasError,
                DurationMs: durMs,
                IsActive: false,
                StepIndex: i,
                HoverPreview: preview));
        }

        var stageElapsedSec = Math.Max(0.0, stageMs / 1000.0);
        var dominant = ForgeTranscriptLocalization.DominantStageName(steps);
        stageRow.StepSummaryText = ForgeTranscriptLocalization.StageHeaderText(
            stageNumber,
            dominant,
            steps.Count,
            toolCount,
            stageElapsedSec);
        stageRow.StageElapsedSeconds = stageElapsedSec;
        stageRow.ElapsedText = ForgeTranscriptMapper.FormatElapsed(stageElapsedSec);
        stageRow.TurnStatus = hasError ? ForgeTurnStatus.Failed : ForgeTurnStatus.Completed;
        stageRow.Segments = segments;
        stageRow.BarLayoutVersion++;
    }

    private static void CloseLiveThinking(ForgeLiveTurnState turn, DateTimeOffset now)
    {
        if (turn.OpenThinking is not { } step)
        {
            return;
        }

        step.Item.IsCompleted = true;
        step.EndedAt = now;
        if (turn.ThinkingBuffer.Length > 0)
        {
            step.Item.TargetSummary = Loc.Instance.Format("turn.thinkingChars", turn.ThinkingBuffer.Length.ToString(CultureInfo.InvariantCulture));
        }

        var thinkingElapsed = Math.Max(0.0, (now - step.StartedAt).TotalSeconds);
        step.Item.DurationMs = thinkingElapsed * 1000.0;
        step.Item.DurationText = ForgeTranscriptMapper.FormatElapsed(thinkingElapsed);
        step.Item.TextState = ForgeStepTextState.None;
        if (step.Item.ThinkingSeq > 0)
        {
            step.Item.DetailText = null;
            step.Item.NeedsStoreLoad = true;
        }
        else
        {
            step.Item.DetailText = turn.ThinkingBuffer.ToString();
        }

        turn.OpenThinking = null;
        turn.ThinkingBuffer.Clear();
    }

    private void HandleLiveTextDelta(string agentId, string text)
    {
        var turn = ResolveLiveTurn(agentId);
        if (turn is null || turn.Finalized)
        {
            return;
        }

        if (turn.OpenResponse is null && string.IsNullOrWhiteSpace(text))
        {
            // A blank chunk is not the start of an answer: ACP agents emit "\n\n" between content blocks. Holding it keeps
            // it from opening an empty response row and from ending a reasoning stretch that is still streaming; the next
            // real text carries it as its leading whitespace.
            turn.PendingTextPrefix.Append(text);
            return;
        }

        if (turn.OpenThinking is not null)
        {
            CloseLiveThinking(turn, DateTimeOffset.UtcNow);
            if (turn.ProcessRowReopened)
            {
                // The thought chunk is over and the answer streams on: the card reopened for it goes back to finished.
                RefreshLiveStage(turn, force: true);
                SealLiveStage(turn);
            }
        }

        if (turn.OpenResponse is null)
        {
            SealLiveStage(turn);
            var row = new ForgeTranscriptItem
            {
                Id = "live_a_" + Guid.NewGuid().ToString("N")[..8],
                Kind = ForgeTranscriptRowKind.AssistantResponse,
                AuthorLabel = "Forge",
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ModelBadge = turn.ModelBadge ?? FormatLiveModelBadge(turn.Model),
                Text = string.Empty,
                IsStreaming = true,
                HasRailAbove = true,
                HasRailBelow = false,
            };
            AddTurnRow(turn, row);
            turn.OpenResponse = row;
            turn.LastResponseRow = row;
            turn.OpenResponseIndex = FindRowIndex(turn, row);
            turn.TextBuffer.Clear();
            turn.HasMathDelimiters = false;
            turn.ResponseStartedAt = DateTimeOffset.UtcNow;
        }

        if (turn.PendingTextPrefix.Length > 0)
        {
            turn.TextBuffer.Append(turn.PendingTextPrefix);
            turn.PendingTextPrefix.Clear();
        }

        turn.TextBuffer.Append(text);
        if (!turn.HasMathDelimiters && ForgeMath.ContainsMathDelimiters(text))
        {
            turn.HasMathDelimiters = true;
        }

        if (_parkedSwapTarget.Length > 0)
        {
            // A parked session is not on screen: keep buffering its text and skip the Markdown/math/link parse until the
            // view is shown again. Parsing every background delta allocated a fresh AST and whole-text strings (LOH once
            // the answer is large) for a document nobody was rendering.
            turn.DeferredMarkdownDirty = true;
            return;
        }

        var nowTick = Environment.TickCount64;
        var markdownIntervalMs = turn.TextBuffer.Length <= 16_384 ? 33L : turn.TextBuffer.Length <= 65_536 ? 80L : 150L;
        if (nowTick - turn.LastMarkdownTick < markdownIntervalMs && turn.OpenResponse.MarkdownDoc is not null)
        {
            return;
        }

        turn.LastMarkdownTick = nowTick;
        var raw = turn.TextBuffer.ToString();
        turn.OpenResponse.Text = raw;
        var prevDoc = turn.OpenResponse.MarkdownDoc;
        var prepared = turn.HasMathDelimiters ? ForgeMath.PreprocessMarkdownForMath(raw) : raw;
        var newDoc = ForgeMarkdownImages.Parse(prepared, prevDoc, streaming: true);
        turn.OpenResponse.MarkdownDoc = newDoc;
        ForgeMarkdownPaths.Linkify(newDoc, TranscriptWorkspaceRoot, prevDoc);
        // No scroll is asked for here: a list at its very end follows the answer growing (StickToEnd), and a reader a
        // little above the end - less than a third of the view, where ListRows still reads it as at its end - stays
        // where they are, as a chat does when scrolled up. Asking for a row here is what used to jump: the last answer
        // is taller than the view, and ScrollToRow brings such a row to its top.
    }

    /// <summary>
    /// Materialises a parked view's streamed answer once, when the user returns to it: the text and its Markdown/link
    /// document are built from the buffered text, never from a per-delta parse in the background.
    /// </summary>
    private void FlushDeferredLiveResponse()
    {
        FlushDeferredLiveResponse(_liveTurn);
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            FlushDeferredLiveResponse(sub.Turn);
            if (!ReferenceEquals(sub.Turn, sub.LastTurn))
            {
                FlushDeferredLiveResponse(sub.LastTurn);
            }
        }
    }

    private void FlushDeferredLiveResponse(ForgeLiveTurnState? turn)
    {
        if (turn is not { OpenResponse: { IsStreaming: true } row })
        {
            return;
        }

        if (!turn.DeferredMarkdownDirty && row.MarkdownDoc is not null)
        {
            return;
        }

        var raw = turn.TextBuffer.Length > 0 ? turn.TextBuffer.ToString() : row.Text;
        row.Text = raw;
        var prevDoc = row.MarkdownDoc;
        var prepared = turn.HasMathDelimiters ? ForgeMath.PreprocessMarkdownForMath(raw) : raw;
        var newDoc = ForgeMarkdownImages.Parse(prepared, prevDoc, streaming: true);
        row.MarkdownDoc = newDoc;
        ForgeMarkdownPaths.Linkify(newDoc, TranscriptWorkspaceRoot, prevDoc);
        turn.DeferredMarkdownDirty = false;
        turn.LastMarkdownTick = Environment.TickCount64;
    }

    private void SealLiveResponse(ForgeLiveTurnState turn, bool intermediate)
    {
        if (turn.OpenResponse is not { } row)
        {
            return;
        }

        turn.DeferredMarkdownDirty = false;
        var raw = turn.TextBuffer.ToString();
        var prepared = turn.HasMathDelimiters ? ForgeMath.PreprocessMarkdownForMath(raw) : raw;
        row.IsStreaming = false;
        row.Text = raw;
        var prevDoc = row.MarkdownDoc;
        var newDoc = ForgeMarkdownImages.Parse(prepared, prevDoc, streaming: false);
        row.MarkdownDoc = newDoc;
        ForgeMarkdownPaths.Linkify(newDoc, TranscriptWorkspaceRoot, prevDoc);
        ForgeMarkdownCache.Track(row, isCompaction: false);
        if (intermediate)
        {
            var offset = turn.ResponseStartedAt > turn.StartedAt
                ? turn.ResponseStartedAt - turn.StartedAt
                : TimeSpan.Zero;
            row.NarrationBadge = ForgeTranscriptLocalization.NarrationBadge(offset);
            row.SetRefresh(ForgeTranscriptRefreshKind.Narration, offset);
        }
        else
        {
            row.NarrationBadge = string.Empty;
            row.SetRefresh(ForgeTranscriptRefreshKind.None);
        }

        turn.OpenResponse = null;
        turn.OpenResponseIndex = -1;
        turn.TextBuffer.Clear();
    }

    /// <summary>
    /// One event path for the root and every child agent: a sub-agent is an ordinary agent whose turn lives on its own
    /// roster row, so text, reasoning, tools, lifecycle and completion all use the same handlers.
    /// </summary>
    private void HandleLiveAgentEvent(AgentEvent ev, string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId) && _activeLiveSession is not null &&
            !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        var resolvedSessionId = _activeLiveSession?.Id ?? _liveTurn?.SessionId ?? sessionId ?? string.Empty;
        switch (ev)
        {
            case AgentSubAgentStarted started:
                HandleLiveSubAgentStarted(resolvedSessionId, started);
                return;
            case AgentSubAgentQueued queued:
                if (_liveSubAgentsById.TryGetValue(queued.AgentId, out var queuedSub))
                {
                    queuedSub.Status = SubAgentStatus.Queued;
                    queuedSub.StatusNote = Loc.Instance["subagent.waitingSlot"];
                    MarkSubAgentTabTone(queuedSub, ForgeTabIconTone.Running);
                    RefreshLiveSidebarTree();
                }

                return;
            case AgentSubAgentRunning running:
                if (_liveSubAgentsById.TryGetValue(running.AgentId, out var runningSub))
                {
                    runningSub.Status = SubAgentStatus.Running;
                    if (running.At != default)
                    {
                        runningSub.StartedAt = running.At;
                    }

                    runningSub.StatusNote = string.Empty;
                    MarkSubAgentTabTone(runningSub, ForgeTabIconTone.Running);
                    RefreshLiveSidebarTree();
                }

                return;
            case AgentSubAgentSteered steered:
                if (_liveSubAgentsById.TryGetValue(steered.AgentId, out var steeredSub))
                {
                    steeredSub.StatusNote = SessionStrings.SubagentSteeredNote(steered.DroppedToolCalls);
                    if (steeredSub.Turn is { Finalized: false } steeredTurn)
                    {
                        var instruction = steered.Instruction;
                        var notice = new ForgeTranscriptItem
                        {
                            Id = "live_steer_" + Guid.NewGuid().ToString("N")[..8],
                            Kind = ForgeTranscriptRowKind.Notice,
                            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                            Text = SessionStrings.TurnSteeredNotice(ForgeTranscriptMapper.CompactText(instruction, 160)),
                            NoticeTooltip = string.IsNullOrWhiteSpace(instruction) ? null : instruction,
                        };
                        notice.SetRefresh(ForgeTranscriptRefreshKind.SteeredNotice, ForgeTranscriptMapper.CompactText(instruction, 160));
                        AddNoticeRow(steeredTurn, notice);
                    }
                }

                return;
            case AgentSubAgentFollowUpQueued followUp:
                if (_liveSubAgentsById.TryGetValue(followUp.AgentId, out var followUpSub))
                {
                    followUpSub.StatusNote = SessionStrings.SubagentFollowUpNote(TextFormat.Number(followUp.Pending));
                    if (followUpSub.Turn is { Finalized: false } followUpTurn)
                    {
                        var instruction = followUp.Instruction;
                        var notice = new ForgeTranscriptItem
                        {
                            Id = "live_followup_" + Guid.NewGuid().ToString("N")[..8],
                            Kind = ForgeTranscriptRowKind.Notice,
                            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                            Text = SessionStrings.TurnFollowUpNotice(ForgeTranscriptMapper.CompactText(instruction, 160)),
                            NoticeTooltip = string.IsNullOrWhiteSpace(instruction) ? null : instruction,
                        };
                        notice.SetRefresh(ForgeTranscriptRefreshKind.FollowUpNotice, ForgeTranscriptMapper.CompactText(instruction, 160));
                        AddNoticeRow(followUpTurn, notice);
                    }
                }

                return;
            case AgentSubAgentFinished finished:
                HandleLiveSubAgentFinished(finished);
                return;
            case AgentBackgroundJobStarted or AgentBackgroundJobProgress or AgentBackgroundJobFinished:
                HandleLiveBackgroundJobEvent(ev);
                return;
            case AgentContextMeasured measured:
                if (measured.AgentId == "root")
                {
                    HandleLiveContextMeasured(measured);
                }
                else if (_liveSubAgentsById.TryGetValue(measured.AgentId, out var measuredChild))
                {
                    ApplyChildContext(measuredChild, measured);
                }

                return;
            case AgentRateLimitUpdated rateLimit:
                if (rateLimit.AgentId != "root" && _liveSubAgentsById.TryGetValue(rateLimit.AgentId, out var limitedChild))
                {
                    limitedChild.RateLimit = rateLimit.RateLimit;
                    limitedChild.RateLimitProviderId = limitedChild.ProviderId ?? string.Empty;
                    RefreshSubAgentReadout(limitedChild);
                }

                return;
            case AgentTextDelta delta:
                HandleLiveTextDelta(delta.AgentId, delta.Text);
                return;
            case AgentThinkingDelta thinking:
                HandleLiveThinkingDelta(thinking.AgentId, thinking.Text);
                return;
            case AgentCompactionDelta compaction:
                HandleLiveCompactionDelta(compaction.AgentId, compaction.Text);
                return;
        }

        var turn = ResolveLiveTurn(ev.AgentId);
        if (turn is null || turn.Finalized)
        {
            if (ev.AgentId == "root" &&
                ev is AgentCompactionStarted or AgentCompactionEnded or AgentCompactionFailed or AgentCompactionInterrupted)
            {
                HandleStandaloneCompactionEvent(ev);
            }

            return;
        }

        switch (ev)
        {
            case AgentToolStarted started:
                HandleLiveToolStarted(turn, started);
                break;
            case AgentToolRunning running:
                HandleLiveToolRunning(turn, running);
                break;
            case AgentToolProgress progress:
                HandleLiveToolProgress(turn, progress);
                break;
            case AgentInnerToolFinished inner:
                HandleLiveInnerToolFinished(turn, inner);
                break;
            case AgentToolFinished finished:
                HandleLiveToolFinished(turn, finished);
                break;
            case AgentToolResultAmended amended:
                HandleLiveToolResultAmended(turn, amended);
                break;
            case AgentApprovalDenied denied:
                HandleLiveApprovalDenied(turn, denied);
                break;
            case AgentUserMessagePersisted persisted:
                if (persisted.Seq > 0)
                {
                    turn.OpeningPersisted = true;
                }

                if (persisted.Seq > turn.PersistedLastSeq)
                {
                    turn.PersistedLastSeq = persisted.Seq;
                }

                if (turn.UserRow is not null)
                {
                    turn.UserRow.Seq = persisted.Seq;
                    if (persisted.Seq > 0 && turn.UserRow.Attachments is { Count: > 0 } attachments)
                    {
                        for (var i = 0; i < attachments.Count; i++)
                        {
                            attachments[i].MessageSeq = persisted.Seq;
                            attachments[i].ReleaseSourceData();
                        }
                    }

                    // Only the person's own message forks or reverts a session: a delivered receipt is a notice, not a prompt.
                    if (!turn.IsSubAgent && persisted.Seq > 0 && turn.UserRow.Kind == ForgeTranscriptRowKind.UserMessage)
                    {
                        turn.UserRow.CanFork = true;
                        turn.UserRow.CanRevert = true;
                    }
                }

                if (persisted.Seq > 0)
                {
                    if (turn.MetaRow is { Seq: 0 } meta)
                    {
                        meta.Seq = persisted.Seq;
                    }

                    if (turn.ProcessRow is { Seq: 0 } process)
                    {
                        process.Seq = persisted.Seq;
                    }

                    for (var s = 0; s < turn.StageRows.Count; s++)
                    {
                        if (turn.StageRows[s].Seq == 0)
                        {
                            turn.StageRows[s].Seq = persisted.Seq;
                        }
                    }
                }

                break;
            case AgentAssistantPersisted persisted:
                HandleLiveAssistantPersisted(turn, persisted);
                break;
            case AgentToolPersisted persistedTool:
                HandleLiveToolPersisted(turn, persistedTool);
                break;
            case AgentTurnCompleted completed:
                HandleLiveTurnCompleted(turn, completed);
                break;
            case AgentFailed failed:
                HandleLiveFailed(turn, failed);
                break;
            case AgentInterjected interjected:
                HandleLiveInterjected(turn, interjected);
                break;
            case AgentNotice notice:
                AddLiveNotice(turn, notice.Text, isError: false);
                break;
            case AgentBudgetWait budget:
                {
                    var budgetWaitSeconds = Math.Ceiling(budget.Wait.TotalSeconds).ToString("0", CultureInfo.InvariantCulture);
                    var budgetRow = new ForgeTranscriptItem
                    {
                        Id = "live_notice_" + Guid.NewGuid().ToString("N")[..8],
                        Kind = ForgeTranscriptRowKind.Notice,
                        Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                        Text = RateLimitStrings.RateLimitWaiting(budget.ProviderId, budgetWaitSeconds),
                        IsError = false,
                    };
                    budgetRow.SetRefresh(ForgeTranscriptRefreshKind.RateLimitWaiting, new ForgeRateLimitWaitRefresh(budget.ProviderId, budgetWaitSeconds));
                    AddNoticeRow(turn, budgetRow);
                    break;
                }
            case AgentRetryWait retry:
                {
                    if (retry.ResetPartial)
                    {
                        DiscardLiveAttemptOutput(turn);
                    }

                    turn.RetryCount++;
                    turn.RetryWaitMs += Math.Max(0L, (long)retry.Delay.TotalMilliseconds);
                    var attempt = retry.Attempt.ToString(CultureInfo.InvariantCulture);
                    var total = retry.Total.ToString(CultureInfo.InvariantCulture);
                    var delaySeconds = Math.Ceiling(retry.Delay.TotalSeconds).ToString("0", CultureInfo.InvariantCulture);
                    var retryRow = new ForgeTranscriptItem
                    {
                        Id = "live_notice_" + Guid.NewGuid().ToString("N")[..8],
                        Kind = ForgeTranscriptRowKind.Notice,
                        Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                        Text = RateLimitStrings.RateLimitRetrying(
                            retry.ProviderId,
                            attempt,
                            total,
                            delaySeconds,
                            RetryReasonText(retry.Reason)),
                        IsError = false,
                    };
                    retryRow.SetRefresh(ForgeTranscriptRefreshKind.RateLimitRetrying, new ForgeRateLimitRetryRefresh(retry.ProviderId, attempt, total, delaySeconds, retry.Reason));
                    AddNoticeRow(turn, retryRow);
                    break;
                }
            case AgentQuotaExhausted quota:
                AddLiveNotice(turn, Loc.Instance.Format("turn.quotaExhausted", quota.Quota.Message), isError: true);
                break;
            case AgentCompactionStarted startedCompaction:
                HandleLiveCompactionStarted(turn, startedCompaction);
                break;
            case AgentCompactionEnded endedCompaction:
                HandleLiveCompactionEnded(turn, endedCompaction);
                break;
            case AgentCompactionFailed failedCompaction:
                HandleLiveCompactionFailed(turn, failedCompaction);
                break;
            case AgentCompactionInterrupted interrupted:
                HandleLiveCompactionInterrupted(turn, interrupted);
                break;
        }
    }

    private void HandleLiveBackgroundJobEvent(AgentEvent ev)
    {
        if (ev.AgentId != "root")
        {
            if (_liveSubAgentsById.TryGetValue(ev.AgentId, out var child) &&
                child.Turn is { Finalized: false } childTurn)
            {
                HandleLiveBackgroundJob(childTurn, ev);
            }
            else
            {
                HandleStandaloneBackgroundJobEvent(ev);
            }

            return;
        }

        if (_liveTurn is { Finalized: false } rootTurn)
        {
            HandleLiveBackgroundJob(rootTurn, ev);
        }
        else
        {
            HandleStandaloneBackgroundJobEvent(ev);
        }
    }

    private void HandleLiveContextMeasured(AgentContextMeasured measured)
    {
        NoteComposerContextMeasured(measured.ContextTokens, measured.UsableTokens, measured.TriggerTokens, measured.CacheTtl);
        var measuredDelta = NoteLiveUsageDelta(measured.AgentId, measured.Usage);
        if (_liveTurn is { } turn && !turn.IsSubAgent)
        {
            AddTurnUsageDelta(turn, measuredDelta);
        }
    }

    private void AddTurnUsageDelta(ForgeLiveTurnState turn, TokenUsage delta)
    {
        if (delta.InputTokens == 0 && delta.OutputTokens == 0 && delta.CacheReadTokens == 0 &&
            delta.CacheWriteTokens == 0 && delta.CacheWrite1hTokens == 0)
        {
            return;
        }

        turn.TurnUsage = new TokenUsage(
            turn.TurnUsage.InputTokens + delta.InputTokens,
            turn.TurnUsage.OutputTokens + delta.OutputTokens,
            turn.TurnUsage.CacheReadTokens + delta.CacheReadTokens,
            turn.TurnUsage.CacheWriteTokens + delta.CacheWriteTokens,
            turn.TurnUsage.CacheWrite1hTokens + delta.CacheWrite1hTokens);
        turn.HasTurnUsage = true;
        if (TotalTokens(delta) > 0)
        {
            RebuildDetailedUsageRows();
        }
    }

    private void HandleLiveToolStarted(ForgeLiveTurnState turn, AgentToolStarted started)
    {
        turn.StatToolCalls++;
        SealLiveResponse(turn, intermediate: true);
        CloseLiveThinking(turn, DateTimeOffset.UtcNow);

        if (!turn.IsSubAgent &&
            string.Equals(started.Call.Name, AskUserTool.Name, StringComparison.Ordinal) &&
            ForgeQuestionParser.TryCreatePrompt(
                string.Empty,
                turn.SessionId,
                started.Call.ArgumentsJson,
                string.Empty,
                started.MessageSeq) is { } question)
        {
            // The question card is this call's transcript row: the call takes no stage, drawer row or timing block. Its
            // state stays out of every stage and only carries the result that fills the card's receipt and the turn end
            // that cancels a still waiting card.
            var questionState = new ForgeLiveStepState
            {
                Item = new ForgeStepItem
                {
                    Id = started.Call.Id,
                    Family = ForgeTranscriptMapper.InferStepFamily(started.Call.Name),
                    Title = started.Call.Name,
                    TargetSummary = string.Empty,
                    DurationText = SessionStrings.SubagentRunning,
                    TextState = ForgeStepTextState.Running,
                    IsCompleted = false,
                    ArgumentsText = started.Call.ArgumentsJson,
                    ArgumentsSeq = started.MessageSeq,
                    NeedsStoreLoad = false,
                },
                StartedAt = DateTimeOffset.UtcNow,
                IsTool = true,
                CallId = started.Call.Id,
                Question = BindQuestionCard(turn, started.Call, started.MessageSeq, question),
            };
            turn.ToolStepsById[started.Call.Id] = questionState;
            turn.AllSteps.Add(questionState);
            turn.ToolCount++;
            RefreshLiveTurnMeta(turn, force: true);
            return;
        }

        var stepItem = new ForgeStepItem
        {
            Id = started.Call.Id,
            Family = ForgeTranscriptMapper.InferStepFamily(started.Call.Name),
            Title = started.Call.Name,
            TargetSummary = ForgeTranscriptMapper.SummarizeArguments(started.Call.ArgumentsJson, 160),
            DurationText = started.AwaitingApproval
                ? TurnStrings.TurnAwaitingApproval
                : SessionStrings.SubagentRunning,
            TextState = started.AwaitingApproval
                ? ForgeStepTextState.AwaitingApproval
                : ForgeStepTextState.Running,
            IsCompleted = false,
            IsAwaitingApproval = started.AwaitingApproval,
            ArgumentsText = started.MessageSeq > 0 ? null : started.Call.ArgumentsJson,
            ArgumentsSeq = started.MessageSeq,
            NeedsStoreLoad = started.MessageSeq > 0,
            TargetPath = ForgeTranscriptMapper.ExtractPathArgument(started.Call.ArgumentsJson),
        };
        var state = new ForgeLiveStepState
        {
            Item = stepItem,
            StartedAt = DateTimeOffset.UtcNow,
            IsTool = true,
            CallId = started.Call.Id,
        };
        turn.ToolStepsById[started.Call.Id] = state;
        AddLiveStep(turn, state, forceRefresh: true);
    }

    /// <summary>
    /// One question card per <c>ask_user_question</c> call, whichever arrives first: the question callback reaches the UI
    /// straight from the tool's thread while this tool-started event travels the backend's event channel, so the card the
    /// callback already drew - or the pending card a reload replayed - is adopted instead of adding a second one. A card
    /// nothing named yet is drawn between the sealed stage above and the next one.
    /// </summary>
    private ForgeQuestionPrompt BindQuestionCard(ForgeLiveTurnState turn, ToolCall call, long messageSeq, ForgeQuestionPrompt prompt)
    {
        for (var b = 0; b < _questionBindings.Count; b++)
        {
            var binding = _questionBindings[b];
            if (string.Equals(binding.CallId, call.Id, StringComparison.Ordinal))
            {
                return binding.Prompt;
            }
        }

        for (var b = 0; b < _questionBindings.Count; b++)
        {
            var binding = _questionBindings[b];
            if (binding.CallId.Length == 0 &&
                binding.Prompt.State == ForgeQuestionState.Pending &&
                string.Equals(binding.SessionId, turn.SessionId, StringComparison.Ordinal))
            {
                binding.CallId = call.Id;
                return binding.Prompt;
            }
        }

        var rowId = call.Id + "_question";
        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var replayed = _transcriptItems[i];
            if (replayed.Kind != ForgeTranscriptRowKind.QuestionCard ||
                !string.Equals(replayed.Id, rowId, StringComparison.Ordinal) ||
                replayed.Question is not { State: ForgeQuestionState.Pending })
            {
                continue;
            }

            replayed.Question = prompt;
            replayed.QuestionPrompt = prompt.Questions.Count > 0 ? prompt.Questions[0].Question : string.Empty;
            replayed.SetRefresh(ForgeTranscriptRefreshKind.Question);
            _questionBindings.Add(new ForgeLiveQuestionBinding
            {
                CallId = call.Id,
                RequestId = string.Empty,
                Prompt = prompt,
                SessionId = turn.SessionId,
                RowIndex = i,
            });
            return prompt;
        }

        SealLiveStage(turn);
        var questionRow = new ForgeTranscriptItem
        {
            Id = rowId,
            Kind = ForgeTranscriptRowKind.QuestionCard,
            Seq = messageSeq,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Question = prompt,
            QuestionPrompt = prompt.Questions.Count > 0 ? prompt.Questions[0].Question : string.Empty,
            QuestionIsAnswered = false,
        };
        questionRow.SetRefresh(ForgeTranscriptRefreshKind.Question);
        AddTurnRow(turn, questionRow);
        _questionBindings.Add(new ForgeLiveQuestionBinding
        {
            CallId = call.Id,
            RequestId = string.Empty,
            Prompt = prompt,
            SessionId = turn.SessionId,
            RowIndex = FindRowIndex(turn, questionRow),
        });
        return prompt;
    }

    private static void FindLiveStepTool(ForgeLiveTurnState turn, string callId, out ForgeLiveStepState? state)
    {
        turn.ToolStepsById.TryGetValue(callId, out state);
    }

    private ForgeLiveQuestionBinding? FindQuestionBindingByCallId(string callId)
    {
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            if (string.Equals(_questionBindings[i].CallId, callId, StringComparison.Ordinal))
            {
                return _questionBindings[i];
            }
        }

        return null;
    }

    private static void HandleLiveToolRunning(ForgeLiveTurnState turn, AgentToolRunning running)
    {
        FindLiveStepTool(turn, running.Call.Id, out var state);
        if (state is null)
        {
            return;
        }

        state.Item.IsAwaitingApproval = false;
        state.Item.DurationText = SessionStrings.SubagentRunning;
        state.Item.TextState = ForgeStepTextState.Running;
        RefreshLiveStage(turn, force: true);
    }

    private void HandleLiveToolProgress(ForgeLiveTurnState turn, AgentToolProgress progress)
    {
        FindLiveStepTool(turn, progress.Call.Id, out var state);
        if (state is null)
        {
            return;
        }

        state.Item.ProgressTail = TailLines(progress.Tail, _inspectorLogTailLines);
    }

    private static string TailLines(string text, int maxLines)
    {
        if (string.IsNullOrEmpty(text) || maxLines <= 0)
        {
            return text ?? string.Empty;
        }

        var position = text.Length;
        if (text[position - 1] == '\n')
        {
            position--;
        }

        for (var seen = 0; seen < maxLines; seen++)
        {
            position = position > 0 ? text.LastIndexOf('\n', position - 1) : -1;
            if (position < 0)
            {
                return text;
            }
        }

        return text[(position + 1)..];
    }

    private void HandleLiveInnerToolFinished(ForgeLiveTurnState turn, AgentInnerToolFinished inner)
    {
        turn.StatInnerCalls++;
        if (inner.Inner.Outcome is InnerCallOutcome.Ok or InnerCallOutcome.Failed
            && !string.IsNullOrEmpty(inner.Inner.Name))
        {
            _sessionToolCallsByName[inner.Inner.Name] =
                _sessionToolCallsByName.TryGetValue(inner.Inner.Name, out var count) ? count + 1 : 1;
            RefreshResourceInspectorIfOpen();
        }

        FindLiveStepTool(turn, inner.Call.Id, out var state);
        if (state is null)
        {
            return;
        }

        var glyph = inner.Inner.Outcome switch
        {
            InnerCallOutcome.Ok => "✓",
            InnerCallOutcome.Failed => "✗",
            InnerCallOutcome.Denied => "⊘",
            _ => "·",
        };
        var summary = ForgeTranscriptMapper.SummarizeArguments(inner.Inner.ArgumentsJson, 120);
        var line = glyph + " " + inner.Inner.Name + (summary.Length > 0 ? " · " + summary : string.Empty);
        var list = state.Item.InnerCalls as List<string> ?? (state.Item.InnerCalls is { } existing ? [.. existing] : []);
        if (list is List<string> mutable)
        {
            mutable.Add(line);
            state.Item.InnerCalls = mutable;
        }
    }

    private void HandleLiveToolFinished(ForgeLiveTurnState turn, AgentToolFinished finished)
    {
        FindLiveStepTool(turn, finished.Call.Id, out var state);
        if (state is null)
        {
            // A question card owns its call's transcript row: the result only fills the card's receipt and adds no step.
            if (!turn.IsSubAgent &&
                string.Equals(finished.Call.Name, AskUserTool.Name, StringComparison.Ordinal) &&
                FindQuestionBindingByCallId(finished.Call.Id) is { } askBinding)
            {
                state = new ForgeLiveStepState
                {
                    Item = new ForgeStepItem
                    {
                        Id = finished.Call.Id,
                        Family = ForgeTranscriptMapper.InferStepFamily(finished.Call.Name),
                        Title = finished.Call.Name,
                        TargetSummary = string.Empty,
                        DurationText = SessionStrings.TurnStatusCompleted,
                        TextState = ForgeStepTextState.None,
                        IsCompleted = true,
                        ArgumentsText = finished.Call.ArgumentsJson,
                        NeedsStoreLoad = false,
                    },
                    StartedAt = DateTimeOffset.UtcNow,
                    EndedAt = DateTimeOffset.UtcNow,
                    IsTool = true,
                    CallId = finished.Call.Id,
                    Question = askBinding.Prompt,
                };
                turn.ToolStepsById[finished.Call.Id] = state;
                turn.AllSteps.Add(state);
                turn.ToolCount++;
            }
            else
            {
                var createdItem = new ForgeStepItem
                {
                    Id = finished.Call.Id,
                    Family = ForgeTranscriptMapper.InferStepFamily(finished.Call.Name),
                    Title = string.IsNullOrEmpty(finished.Call.Name) ? Loc.Instance["extensions.tool.name"] : finished.Call.Name,
                    TargetSummary = ForgeTranscriptMapper.SummarizeArguments(finished.Call.ArgumentsJson, 160),
                    DurationText = finished.Result.IsError ? SessionStrings.TurnStatusFailed : SessionStrings.TurnStatusCompleted,
                    TextState = finished.Result.IsError ? ForgeStepTextState.Failed : ForgeStepTextState.Completed,
                    IsCompleted = true,
                    HasError = finished.Result.IsError,
                };
                state = new ForgeLiveStepState
                {
                    Item = createdItem,
                    StartedAt = DateTimeOffset.UtcNow,
                    EndedAt = DateTimeOffset.UtcNow,
                    IsTool = true,
                    CallId = finished.Call.Id,
                };
                turn.ToolStepsById[finished.Call.Id] = state;
                AddLiveStep(turn, state, forceRefresh: true);
            }
        }

        turn.StatResultBytes += ResultBytes(finished.Result);
        if (string.Equals(finished.Call.Name, "run_code", StringComparison.Ordinal))
        {
            turn.StatScriptCalls++;
        }

        if (string.Equals(finished.Call.Name, Forge.Core.Agents.SessionReadTool.Name, StringComparison.Ordinal))
        {
            turn.StatHistoryReads++;
        }
        else if (string.Equals(finished.Call.Name, Forge.Core.Agents.SessionSearchTool.Name, StringComparison.Ordinal))
        {
            turn.StatSearchReads++;
        }

        var now = DateTimeOffset.UtcNow;
        var item = state.Item;
        var elapsed = finished.Result.RunElapsed ??
            (string.Equals(finished.Call.Name, AskUserTool.Name, StringComparison.Ordinal)
                ? TimeSpan.Zero
                : now - state.StartedAt);
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        state.EndedAt = state.StartedAt + elapsed;
        item.IsCompleted = true;
        item.IsAwaitingApproval = false;
        item.HasError = finished.Result.IsError;
        item.ProgressTail = null;
        item.DurationMs = elapsed.TotalMilliseconds;
        item.DurationText = ForgeTranscriptMapper.FormatElapsed(elapsed.TotalSeconds);
        item.TextState = finished.Result.IsError ? ForgeStepTextState.Failed : ForgeStepTextState.None;
        item.OutputText = finished.Result.Content;
        item.FooterText = finished.Result.Footer;
        if (finished.Result.Content.Contains(HarnessMarkers.FactStart, StringComparison.Ordinal))
        {
            var scriptReport = ForgeScriptReport.Parse(finished.Result.Content);
            if (scriptReport.HasBlocks)
            {
                item.ScriptReport = scriptReport;
                item.ScriptReportSource = item.OutputText;
                item.InnerCalls = null;
            }
        }

        var hasSpill = SpillNote.TryParse(finished.Result.Content, out var savedOutput, out var spillBytes);
        if (hasSpill)
        {
            item.SavedOutputPath = savedOutput;
            turn.StatSpillCalls++;
            turn.StatSpilledBytes += spillBytes;
        }

        var countedSpill = hasSpill && finished.Executed;

        item.Images = BuildLiveAttachments(finished.Result.Blocks);
        if (item.Images is { Count: 0 })
        {
            item.Images = null;
        }

        state.Item.TargetSummary = string.IsNullOrEmpty(item.TargetSummary)
            ? ForgeTranscriptMapper.SummarizeArguments(finished.Call.ArgumentsJson, 160)
            : item.TargetSummary;

        if (state.Question is not null)
        {
            ApplyQuestionResponse(state.Question, finished.Result);
            UpdateQuestionRowForPrompt(state.Question);
        }

        var countedByName = finished.Executed && !string.IsNullOrEmpty(finished.Call.Name);
        if (countedByName)
        {
            _sessionToolCallsByName[finished.Call.Name] =
                _sessionToolCallsByName.TryGetValue(finished.Call.Name, out var prev) ? prev + 1 : 1;
        }

        if (turn.IsSubAgent)
        {
            turn.Owner!.ToolCalls++;
            if (countedSpill)
            {
                turn.Owner.SpillCount = turn.Owner.SpillCount is { } count ? count + 1 : null;
                turn.Owner.SpillBytes = turn.Owner.SpillBytes is { } bytes ? bytes + spillBytes : null;
            }

            RefreshSubAgentReadout(turn.Owner);
        }
        else if (countedSpill)
        {
            _sessionSpillCount = _sessionSpillCount is { } count ? count + 1 : null;
            _sessionSpillBytes = _sessionSpillBytes is { } bytes ? bytes + spillBytes : null;
        }

        if (countedByName || hasSpill)
        {
            RefreshResourceInspectorIfOpen();
        }

        if (!turn.IsSubAgent)
        {
            RebuildDetailedUsageRows();
        }
        RefreshLiveStage(turn, force: true);
        RefreshLiveTurnMeta(turn, force: true);
    }

    private static void HandleLiveToolResultAmended(ForgeLiveTurnState turn, AgentToolResultAmended amended)
    {
        FindLiveStepTool(turn, amended.Call.Id, out var state);
        if (state is null)
        {
            return;
        }

        state.Item.OutputText = amended.Result.Content;
        state.Item.HasError = amended.Result.IsError;
        state.Item.FooterText = amended.Result.Footer;
        state.Item.NeedsStoreLoad = false;
        RefreshLiveStage(turn, force: true);
    }

    private void HandleLiveApprovalDenied(ForgeLiveTurnState turn, AgentApprovalDenied denied)
    {
        FindLiveStepTool(turn, denied.Call.Id, out var state);
        if (state is null)
        {
            AddLiveNotice(turn, Loc.Instance.Format("turn.toolDenied", denied.Call.Name), isError: true);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var deniedElapsed = Math.Max(0.0, (now - state.StartedAt).TotalSeconds);
        state.EndedAt = now;
        state.Item.IsCompleted = true;
        state.Item.IsAwaitingApproval = false;
        state.Item.HasError = true;
        state.Item.IsDenied = true;
        state.Item.DurationMs = deniedElapsed * 1000.0;
        state.Item.DurationText = ForgeTranscriptMapper.FormatElapsed(deniedElapsed);
        state.Item.TextState = ForgeStepTextState.None;
        state.Item.OutputText = Loc.Instance["turn.toolDeniedOutput"];
        state.Item.TargetSummary = itemSummaryOrName(state.Item);
        RefreshLiveStage(turn, force: true);
        RefreshLiveTurnMeta(turn, force: true);
    }

    private static string itemSummaryOrName(ForgeStepItem item) =>
        string.IsNullOrEmpty(item.TargetSummary) ? item.Title : item.TargetSummary;

    private static int ResultBytes(ToolResult result)
    {
        var bytes = 0;
        var blocks = result.Blocks;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is TextBlock text)
            {
                bytes += OutputText.ByteCount(text.Text);
            }
        }

        return bytes;
    }

    private static void HandleLiveAssistantPersisted(ForgeLiveTurnState turn, AgentAssistantPersisted persisted)
    {
        if (persisted.Seq > turn.PersistedLastSeq)
        {
            turn.PersistedLastSeq = persisted.Seq;
        }

        if (persisted.Seq > 0)
        {
            if (turn.OpenResponse is { } openResponse)
            {
                openResponse.Seq = persisted.Seq;
            }
            else if (turn.LastResponseRow is { Seq: 0 } sealedResponse)
            {
                sealedResponse.Seq = persisted.Seq;
            }

            if (turn.UserRow?.Seq is not > 0)
            {
                if (turn.MetaRow is { Seq: 0 } meta)
                {
                    meta.Seq = persisted.Seq;
                }

                if (turn.ProcessRow is { Seq: 0 } process)
                {
                    process.Seq = persisted.Seq;
                }
            }
        }

        if (turn.UnboundThinking.Count > 0)
        {
            if (turn.UnboundThinking.Count == persisted.ThinkingBlocks)
            {
                var blockIndex = 0;
                for (var i = 0; i < turn.UnboundThinking.Count; i++)
                {
                    var state = turn.UnboundThinking[i];
                    state.Item.ThinkingSeq = persisted.Seq;
                    state.Item.ThinkingBlockIndex = blockIndex++;
                    state.Item.NeedsStoreLoad = true;
                    if (state != turn.OpenThinking)
                    {
                        state.Item.DetailText = null;
                    }
                }
            }
            else
            {
                // The stored message does not line up with the reasoning stretches streamed live. Keep the text while the
                // turn is live, but mark it releasable so closing the drawer or ending the turn frees it instead of
                // retaining the full reasoning text for the life of the session.
                ForgeLog.Warn(
                    "live-thinking",
                    $"session {turn.SessionId} agent {turn.AgentKey}: {turn.UnboundThinking.Count} streamed reasoning block(s) did not match {persisted.ThinkingBlocks} stored block(s) at seq {persisted.Seq}");
                for (var i = 0; i < turn.UnboundThinking.Count; i++)
                {
                    turn.UnboundThinking[i].Item.ReleaseUnboundThinkingDetail = true;
                }
            }

            turn.UnboundThinking.Clear();
        }

        // Tool arguments carried by this stored assistant message become lazy when a call id is known.
        foreach (var kv in turn.ToolStepsById)
        {
            var state = kv.Value;
            if (state.Item.ArgumentsSeq == persisted.Seq && state.Question is null && persisted.Seq > 0)
            {
                state.Item.ArgumentsText = null;
                state.Item.NeedsStoreLoad = true;
            }
        }
    }

    private static void HandleLiveToolPersisted(ForgeLiveTurnState turn, AgentToolPersisted persisted)
    {
        if (persisted.Seq > turn.PersistedLastSeq)
        {
            turn.PersistedLastSeq = persisted.Seq;
        }

        FindLiveStepTool(turn, persisted.CallId, out var state);
        if (state is null)
        {
            return;
        }

        state.Item.ResultSeq = persisted.Seq;
        if (persisted.Seq > 0 && state.Item.Images is { Count: > 0 } images)
        {
            for (var i = 0; i < images.Count; i++)
            {
                images[i].MessageSeq = persisted.Seq;
                images[i].ToolCallId = persisted.CallId;
            }
        }

        if (state.Question is null)
        {
            if (IsStepCurrentlyOpenInDrawer(turn, state.Item))
            {
                if ((state.Item.ArgumentsSeq <= 0 || state.Item.ArgumentsText is not null)
                    && (state.Item.ResultSeq <= 0 || state.Item.OutputText is not null))
                {
                    state.Item.NeedsStoreLoad = false;
                }
            }
            else
            {
                state.Item.ReleaseReloadableDetail();
            }
        }

        state.Item.ProgressTail = null;
    }

    private static bool IsStepCurrentlyOpenInDrawer(ForgeLiveTurnState turn, ForgeStepItem step)
    {
        for (var i = 0; i < turn.StageRows.Count; i++)
        {
            var row = turn.StageRows[i];
            if (!row.IsStepsExpanded || row.Steps is not { Count: > 0 } steps)
            {
                continue;
            }

            var active = Math.Clamp(row.ActiveSegmentIndex, 0, steps.Count - 1);
            if (ReferenceEquals(steps[active], step) || step.IsExpanded)
            {
                return true;
            }
        }

        return false;
    }

    private void HandleLiveInterjected(ForgeLiveTurnState turn, AgentInterjected interjected)
    {
        var attachments = interjected.Attachments ?? [];
        if (interjected.Kind == MessageKind.Synthetic &&
            ForgeSyntheticNotice.TryCreate(interjected.Text, interjected.Source, interjected.Description) is { } synthetic)
        {
            var row = BuildSyntheticNoticeItem(synthetic, "live_interject_" + Guid.NewGuid().ToString("N")[..8]);
            AddNoticeRow(turn, row);
            return;
        }

        var fromUser = interjected.Kind == MessageKind.Standard;
        var shown = ForgeTranscriptMapper.CompactText(interjected.Text, 160);
        var text = ForgeTranscriptLocalization.InterjectedNotice(
            shown,
            ForgeTranscriptLocalization.ContentAttachmentNames(attachments));
        var notice = new ForgeTranscriptItem
        {
            Id = "live_interject_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.Notice,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Text = text,
            NoticeTooltip = string.IsNullOrWhiteSpace(interjected.Text) ? null : interjected.Text,
            NoticeFromUser = fromUser,
            IsError = false,
        };
        notice.SetRefresh(ForgeTranscriptRefreshKind.Interjected, new ForgeInterjectedRefresh(shown, ForgeTranscriptLocalization.ContentAttachmentNames(attachments)));
        AddNoticeRow(turn, notice);
    }

    private void AddLiveNotice(ForgeLiveTurnState turn, string text, bool isError)
    {
        AddNoticeRow(turn, new ForgeTranscriptItem
        {
            Id = "live_notice_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.Notice,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Text = text,
            IsError = isError,
        });
    }

    private void AddNoticeRow(ForgeLiveTurnState turn, ForgeTranscriptItem row)
    {
        SealLiveResponse(turn, intermediate: true);
        turn.PendingTextPrefix.Clear();
        // A notice is not a step of the turn's own work: while reasoning is still streaming it neither ends that reasoning
        // stretch nor closes the stage card, otherwise the same stretch went on to open a second reasoning timing block.
        if (turn.OpenThinking is null)
        {
            SealLiveStage(turn);
        }

        row.HasRailAbove = true;
        AddTurnRow(turn, row);
    }

    private static ForgeTranscriptItem BuildSyntheticNoticeItem(
        ForgeSyntheticNoticeContent content,
        string id,
        DateTimeOffset at = default,
        int round = 0)
    {
        var row = ForgeTranscriptMapper.BuildSyntheticNoticeRow(
            content,
            seq: 0,
            DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            at,
            id);
        return round == 0 ? row : new ForgeTranscriptItem
        {
            Id = row.Id,
            Kind = row.Kind,
            At = row.At,
            Round = round,
            Timestamp = row.Timestamp,
            Text = row.Text,
            NoticeTitle = row.NoticeTitle,
            NoticeDetail = row.NoticeDetail,
            NoticeTooltip = row.NoticeTooltip,
            NoticeTargetId = row.NoticeTargetId,
            NoticeTargetIsSubAgent = row.NoticeTargetIsSubAgent,
            NoticeTone = row.NoticeTone,
            IsError = row.IsError,
            IsReviewApproved = row.IsReviewApproved,
            IsReviewChangesRequested = row.IsReviewChangesRequested,
            IsReviewUnstructured = row.IsReviewUnstructured,
        };
    }

    private void HandleLiveCompactionStarted(ForgeLiveTurnState turn, AgentCompactionStarted started)
    {
        SealLiveResponse(turn, intermediate: true);
        CloseLiveThinking(turn, DateTimeOffset.UtcNow);
        SealLiveStage(turn);
        CreateAndAddLiveCompactionRow(turn);
        turn.CompactionBuffer.Clear();
    }

    private ForgeTranscriptItem CreateAndAddLiveCompactionRow(ForgeLiveTurnState turn)
    {
        var row = new ForgeTranscriptItem
        {
            Id = "live_comp_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.CompactionDivider,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            CompactionKind = ForgeCompactionKind.Running,
            CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Running),
            HasRailAbove = true,
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction);
        if (TryGetPreTurnCompactionInsertIndex(turn, out var index))
        {
            row.HasRailAbove = false;
            InsertLiveCompactionAt(turn, row, index);
        }
        else
        {
            AddTurnRow(turn, row);
        }

        turn.ActiveCompactionRowIndex = FindRowIndex(turn, row);
        return row;
    }

    private void InsertLiveCompactionAt(ForgeLiveTurnState turn, ForgeTranscriptItem row, int index)
    {
        if (turn.Owner is { } owner)
        {
            if (index < 0 || index > owner.Items.Count)
            {
                row.HasRailAbove = true;
                AddTurnRow(turn, row);
                return;
            }

            owner.Items.Insert(index, row);
            owner.Rows.Insert(index, 1);
            ShiftSubAgentRowIndicesForInsert(owner, index, 1);
            return;
        }

        if (index < 0 || index > _transcriptItems.Count)
        {
            row.HasRailAbove = true;
            AddTurnRow(turn, row);
            return;
        }

        _transcriptItems.InsertRange(index, [row]);
        _transcriptRows.Insert(index, 1);
        ShiftMainRowIndicesForInsert(index, 1);
    }

    /// <summary>
    /// A compaction emitted before the turn's opening prompt was persisted belongs before that prompt. A synthetic
    /// opener is drawn standalone on replay, so a compaction right after it belongs between the opener and the turn meta.
    /// </summary>
    private bool TryGetPreTurnCompactionInsertIndex(ForgeLiveTurnState turn, out int index)
    {
        index = -1;
        if (turn.StepCount > 0 || turn.OpenResponse is not null)
        {
            return false;
        }

        IReadOnlyList<ForgeTranscriptItem> list = turn.Owner is not null ? turn.Owner.Items : _transcriptItems;
        var opening = turn.UserRow ?? turn.OpeningRow;
        if (opening is not null && !turn.OpeningPersisted && (turn.UserRow?.Seq ?? 0) <= 0)
        {
            index = IndexOfReference(list, opening);
            return index >= 0;
        }

        if (opening is { Kind: ForgeTranscriptRowKind.SyntheticNotice })
        {
            if (turn.MetaRow is not { } meta)
            {
                return false;
            }

            index = IndexOfReference(list, meta);
            return index >= 0 && IsLastRealRow(list, index);
        }

        if (opening is null && !turn.OpeningPersisted && turn.MetaRow is { } metaRow)
        {
            index = IndexOfReference(list, metaRow);
            return index >= 0 && IsLastRealRow(list, index);
        }

        return false;
    }

    private static int IndexOfReference(IReadOnlyList<ForgeTranscriptItem> list, ForgeTranscriptItem target)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (list is ForgeVirtualTranscriptList virtualList && !virtualList.IsRealRow(i))
            {
                continue;
            }

            if (ReferenceEquals(list[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsLastRealRow(IReadOnlyList<ForgeTranscriptItem> list, int index)
    {
        for (var i = index + 1; i < list.Count; i++)
        {
            if (list is ForgeVirtualTranscriptList virtualList && !virtualList.IsRealRow(i))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private void HandleLiveCompactionDelta(string agentId, string text)
    {
        var turn = ResolveLiveTurn(agentId);
        if (turn is null || turn.Finalized)
        {
            if (agentId == "root" && !string.IsNullOrEmpty(text))
            {
                HandleStandaloneCompactionDelta(text);
            }

            return;
        }

        var row = FindLiveCompactionRow(turn) ?? CreateAndAddLiveCompactionRow(turn);
        turn.CompactionBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - turn.LastCompactionTick < 80)
        {
            return;
        }

        turn.LastCompactionTick = nowTick;
        row.CompactionStreamingText = turn.CompactionBuffer.ToString();
    }

    private void HandleLiveCompactionEnded(ForgeLiveTurnState turn, AgentCompactionEnded ended)
    {
        var row = FindLiveCompactionRow(turn) ?? CreateAndAddLiveCompactionRow(turn);
        PrepareCompactionRowForCompletion(row);
        row.CompactionKind = ForgeCompactionKind.Divider;
        row.CompactionTitle = Loc.Instance["compaction.marker.title"];
        row.CompactionSummary = ended.Text;
        row.CompactionKeepSeq = ended.KeepSeq;
        row.CompactionUsageText = FormatCompactionUsage(ended.Usage);
        row.Text = ended.Text;
        var endedUsage = ended.Usage;
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(endedUsage, null, ended.Text));

        turn.ActiveCompactionRowIndex = -1;
        turn.CompactionBuffer.Clear();

        if (turn.Owner is { } owner)
        {
            NormalizeSubAgentCompactionBoundary(owner);
        }
        else
        {
            NormalizeMainCompactionBoundary();
        }
    }

    private void HandleLiveCompactionFailed(ForgeLiveTurnState turn, AgentCompactionFailed failed)
    {
        var interrupted = string.Equals(failed.ErrorType, CompactionErrors.Interrupted, StringComparison.Ordinal);
        CompleteLiveCompaction(turn, interrupted ? ForgeCompactionKind.Interrupted : ForgeCompactionKind.Failed, failed.Error, failed.Usage);
    }

    private void HandleLiveCompactionInterrupted(ForgeLiveTurnState turn, AgentCompactionInterrupted interrupted)
    {
        CompleteLiveCompaction(turn, ForgeCompactionKind.Interrupted, string.Empty, null);
    }

    private void CompleteLiveCompaction(
        ForgeLiveTurnState turn,
        ForgeCompactionKind kind,
        string error,
        TokenUsage? usage)
    {
        var row = FindLiveCompactionRow(turn) ?? CreateAndAddLiveCompactionRow(turn);
        PrepareCompactionRowForCompletion(row);
        row.CompactionKind = kind;
        row.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(kind);
        row.CompactionError = kind == ForgeCompactionKind.Interrupted && string.IsNullOrWhiteSpace(error)
            ? CompactionStrings.CompactionManualInterrupted
            : error;
        row.CompactionUsageText = FormatCompactionUsage(usage);
        row.Text = row.CompactionError;
        var rawError = error;
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(usage, rawError, row.CompactionSummary));
        turn.ActiveCompactionRowIndex = -1;
        turn.CompactionBuffer.Clear();
    }

    private static void PrepareCompactionRowForCompletion(ForgeTranscriptItem row)
    {
        row.IsCompactionExpanded = false;
        row.CompactionSummaryDoc = null;
        row.CompactionStreamingText = string.Empty;
        row.CompactionError = string.Empty;
        ForgeMarkdownCache.Remove(row);
        row.ReleaseClosedDrawerDetails();
    }

    private ForgeTranscriptItem? FindLiveCompactionRow(ForgeLiveTurnState turn)
    {
        var row = GetTurnRow(turn, turn.ActiveCompactionRowIndex);
        if (row is not null)
        {
            return row;
        }

        row = FindRunningCompactionRowForOwner(turn.Owner);
        if (row is null)
        {
            return null;
        }

        var index = FindRowIndex(turn, row);
        if (index >= 0)
        {
            turn.ActiveCompactionRowIndex = index;
        }

        return row;
    }

    private ForgeTranscriptItem? FindRunningCompactionRowForOwner(ForgeLiveSubAgent? owner) =>
        FindRunningCompactionRowCore(owner is not null
            ? (IReadOnlyList<ForgeTranscriptItem>)owner.Items
            : _transcriptItems);

    private static ForgeTranscriptItem? FindRunningCompactionRowCore(IReadOnlyList<ForgeTranscriptItem> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items is ForgeVirtualTranscriptList virtualList && !virtualList.IsRealRow(i))
            {
                continue;
            }

            if (items[i] is { Kind: ForgeTranscriptRowKind.CompactionDivider, CompactionKind: ForgeCompactionKind.Running } row)
            {
                return row;
            }
        }

        return null;
    }

    private static string FormatCompactionUsage(TokenUsage? usage) =>
        usage is { } u && (u.InputTokens > 0 || u.OutputTokens > 0)
            ? ForgeTranscriptLocalization.CompactionUsage(u.InputTokens, u.OutputTokens)
            : string.Empty;

    private ForgeTranscriptItem? GetTurnRow(ForgeLiveTurnState turn, int index)
    {
        if (index < 0)
        {
            return null;
        }

        if (turn.Owner is { } owner)
        {
            return index < owner.Items.Count ? owner.Items[index] : null;
        }

        return index < _transcriptItems.Count ? _transcriptItems[index] : null;
    }

    private void HandleLiveBackgroundJob(ForgeLiveTurnState turn, AgentEvent ev)
    {
        switch (ev)
        {
            case AgentBackgroundJobStarted started:
                {
                    var job = TrackBackgroundJobStarted(started);
                    if (started.CallId is { Length: > 0 } callId &&
                        turn.ToolStepsById.TryGetValue(callId, out var stepState))
                    {
                        stepState.Item.BackgroundJob = job;
                    }

                    AddLiveBackgroundJobRow(turn, job);
                    RefreshLiveStage(turn, force: true);
                    break;
                }
            case AgentBackgroundJobProgress progress:
                {
                    if (TrackBackgroundJobProgress(progress) is not { } job)
                    {
                        break;
                    }

                    UpdateLiveBackgroundJobRow(job);
                    RefreshLiveStage(turn, force: false);
                    break;
                }
            case AgentBackgroundJobFinished finished:
                {
                    UpdateLiveBackgroundJobRow(TrackBackgroundJobFinished(finished));
                    RefreshLiveStage(turn, force: true);
                    break;
                }
        }
    }

    private ForgeBackgroundJobItem? FindLiveBackgroundJob(string jobId) =>
        FindBackgroundJob(_liveBackgroundJobs, jobId);

    private void AddLiveBackgroundJobRow(ForgeLiveTurnState turn, ForgeBackgroundJobItem job)
    {
        var row = BuildBackgroundJobRow(job);
        AddTurnRow(turn, row);
        _backgroundJobRows[job.JobId] = (turn.Owner, FindRowIndex(turn, row));
    }

    private void UpdateLiveBackgroundJobRow(ForgeBackgroundJobItem job)
    {
        if (!_backgroundJobRows.TryGetValue(job.JobId, out var entry) || entry.RowIndex < 0)
        {
            return;
        }

        ForgeTranscriptItem? row = null;
        if (entry.Owner is not null)
        {
            if (entry.RowIndex < entry.Owner.Items.Count)
            {
                row = entry.Owner.Items[entry.RowIndex];
            }
        }
        else if (entry.RowIndex < _transcriptItems.Count)
        {
            row = _transcriptItems[entry.RowIndex];
        }

        if (row is not null)
        {
            row.BackgroundJobStatus = BackgroundJobStatusText(job);
            row.BackgroundJobIsError = job.IsError;
        }
    }

    private static ForgeTranscriptItem BuildBackgroundJobRow(ForgeBackgroundJobItem job)
    {
        var row = new ForgeTranscriptItem
        {
            Id = "bg_" + job.JobId,
            Kind = ForgeTranscriptRowKind.BackgroundJobStrip,
            NoticeTargetId = job.JobId,
            BackgroundJob = job,
            BackgroundJobId = job.JobId,
            BackgroundJobTool = job.Kind,
            BackgroundJobStatus = BackgroundJobStatusText(job),
            BackgroundJobCommand = job.Description,
            BackgroundJobIsError = job.IsError,
            HasRailAbove = true,
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.BackgroundJob);
        return row;
    }

    private static string BackgroundJobStatusText(ForgeBackgroundJobItem job) => job.State switch
    {
        BackgroundJobState.Running => Loc.Instance["subagent.running"],
        BackgroundJobState.Completed => Loc.Instance["subagent.completed"],
        BackgroundJobState.Error => Loc.Instance["subagent.failed"],
        BackgroundJobState.Cancelled => Loc.Instance["questions.transcript.cancelled"],
        _ => string.Empty,
    };

    private static string RetryReasonText(RetryReason reason) => reason switch
    {
        RetryReason.Overloaded => Loc.Instance["rateLimit.reason.overloaded"],
        RetryReason.RateLimited => Loc.Instance["rateLimit.reason.rateLimited"],
        RetryReason.Server => Loc.Instance["rateLimit.reason.server"],
        RetryReason.Transport => Loc.Instance["rateLimit.reason.transport"],
        _ => reason.ToString(),
    };

    private void HandleLiveTurnCompleted(ForgeLiveTurnState turn, AgentTurnCompleted completed)
    {
        if (completed.LastSeq > turn.PersistedLastSeq)
        {
            turn.PersistedLastSeq = completed.LastSeq;
        }

        if (!turn.IsSubAgent)
        {
            var delta = NoteLiveUsageDelta(completed.AgentId, completed.Usage);
            AddTurnUsageDelta(turn, delta);
            var previousStream = _lastAgentStreamElapsed.TryGetValue("root", out var prev) ? prev : TimeSpan.Zero;
            _lastAgentStreamElapsed["root"] = completed.StreamElapsed;
            turn.StreamElapsed = completed.StreamElapsed > previousStream
                ? completed.StreamElapsed - previousStream
                : TimeSpan.Zero;
        }
        else
        {
            var child = turn.Owner!;
            var delta = SinceCumulativeUsage(completed.Usage, child.LastTurnUsage);
            child.LastTurnUsage = completed.Usage;
            AddTurnUsageDelta(turn, delta);
            NoteChildLiveUsage(child, completed.Usage);
            turn.StreamElapsed = completed.StreamElapsed - turn.StartStreamElapsed;
            if (turn.StreamElapsed < TimeSpan.Zero)
            {
                turn.StreamElapsed = TimeSpan.Zero;
            }

            child.LastStreamElapsed = completed.StreamElapsed;
            child.RunCompletedTurn = true;
            child.CompletedTurns++;
            turn.TurnCompletionCounted = true;
            if (completed.EndedAt > completed.StartedAt)
            {
                child.CompletedDuration += completed.EndedAt - completed.StartedAt;
            }
            else if (turn.EndedAt is { } endedAt && endedAt > turn.StartedAt)
            {
                child.CompletedDuration += endedAt - turn.StartedAt;
            }
        }

        turn.EndedAt = completed.EndedAt != default ? completed.EndedAt : DateTimeOffset.UtcNow;
        if (completed.StartedAt != default)
        {
            turn.StartedAt = completed.StartedAt;
        }

        var status = completed.Stop == StopReason.MaxTokens ? ForgeTurnStatus.Limit : ForgeTurnStatus.Completed;
        var badge = completed.Stop == StopReason.MaxTokens ? Loc.Instance["turn.status.limit"] : Loc.Instance["session.backgroundJobs.status.completed"];
        FinalizeLiveTurn(turn, status, badge, null, null);
        if (turn.Owner is { } completedChild)
        {
            RefreshSubAgentReadout(completedChild);
        }
    }

    private void HandleLiveFailed(ForgeLiveTurnState turn, AgentFailed failed)
    {
        turn.HasError = true;
        turn.ErrorText = failed.Error;
        if (turn.IsSubAgent)
        {
            if (turn.Owner is { } child)
            {
                child.Error = failed.Error;
            }

            AddLiveNotice(turn, failed.Error, isError: true);
            return;
        }

        var footnote = FormatLiveFailureFootnote(turn, failed.Error);
        FinalizeLiveTurn(turn, ForgeTurnStatus.Failed, Loc.Instance["subagent.failed"], footnote, failed.Error);
    }

    private void CloseOpenStepsOnTurnEnd(ForgeLiveTurnState turn, DateTimeOffset now)
    {
        for (var i = 0; i < turn.AllSteps.Count; i++)
        {
            var step = turn.AllSteps[i];
            var item = step.Item;
            if (item.IsCompleted)
            {
                continue;
            }

            step.EndedAt ??= now;
            item.IsCompleted = true;
            item.IsAwaitingApproval = false;
            var askUser = string.Equals(item.Title, AskUserTool.Name, StringComparison.Ordinal);
            if (askUser)
            {
                step.EndedAt = step.StartedAt;
            }

            var elapsedSec = askUser ? 0.0 : Math.Max(0.0, (now - step.StartedAt).TotalSeconds);
            item.DurationMs = elapsedSec * 1000.0;
            item.DurationText = ForgeTranscriptMapper.FormatElapsed(elapsedSec);
            if (!step.IsTool)
            {
                continue;
            }

            item.HasError = true;
            item.TextState = ForgeStepTextState.None;
            if (string.IsNullOrEmpty(item.OutputText) && step.Question is null)
            {
                item.OutputText = Loc.Instance["turn.noToolResult"];
            }
        }

        if (!turn.IsSubAgent)
        {
            for (var i = 0; i < _questionBindings.Count; i++)
            {
                var binding = _questionBindings[i];
                if (binding.Prompt.State != ForgeQuestionState.Pending)
                {
                    continue;
                }

                binding.Prompt.MarkCancelled();
                UpdateQuestionRowForPrompt(binding.Prompt);
            }
        }

        if (turn.Owner is { } approvalOwner)
        {
            foreach (var row in approvalOwner.Items)
            {
                if (row.Kind == ForgeTranscriptRowKind.ApprovalCard && row.ApprovalState == ForgeApprovalState.Pending)
                {
                    row.ApprovalState = ForgeApprovalState.Rejected;
                    row.ApprovalRequest = null;
                }
            }

            RemoveApprovalRecordsFor(approvalOwner);
        }
        else
        {
            foreach (var row in _transcriptItems)
            {
                if (row.Kind == ForgeTranscriptRowKind.ApprovalCard && row.ApprovalState == ForgeApprovalState.Pending)
                {
                    row.ApprovalState = ForgeApprovalState.Rejected;
                    row.ApprovalRequest = null;
                }
            }

            RemoveApprovalRecordsFor(null);
        }
    }

    private void RemoveApprovalRecordsFor(ForgeLiveSubAgent? owner)
    {
        List<string>? keys = null;
        foreach (var kv in _approvalRecords)
        {
            if (ReferenceEquals(kv.Value.Owner, owner))
            {
                (keys ??= []).Add(kv.Key);
            }
        }

        if (keys is null)
        {
            return;
        }

        for (var i = 0; i < keys.Count; i++)
        {
            _approvalRecords.Remove(keys[i]);
        }
    }

    private static string FormatLiveFailureFootnote(ForgeLiveTurnState turn, string error) =>
        ForgeTranscriptLocalization.FailureFootnote(error, turn.RetryCount, turn.RetryWaitMs);

    private void FinalizeLiveTurn(
        ForgeLiveTurnState turn,
        ForgeTurnStatus status,
        string badge,
        string? footnote,
        string? errorText)
    {
        if (turn.Finalized)
        {
            return;
        }

        turn.Finalized = true;
        turn.IsRunning = false;
        turn.EndedAt ??= DateTimeOffset.UtcNow;
        SealLiveResponse(turn, intermediate: false);
        turn.PendingTextPrefix.Clear();
        CloseLiveThinking(turn, turn.EndedAt.Value);
        CloseOpenStepsOnTurnEnd(turn, turn.EndedAt.Value);
        if (turn.ProcessRow is not null)
        {
            RefreshLiveStage(turn, force: true);
        }

        if (turn.ProcessRow is { } proc)
        {
            proc.TurnStatus = status;
            proc.LiveStatusText = string.Empty;
            proc.IsThinking = false;
            proc.IsStageCurrent = false;
            proc.BarLayoutVersion++;
            turn.ProcessRow = null;
            turn.ProcessRowIndex = -1;
        }

        for (var i = 0; i < turn.StageRows.Count; i++)
        {
            var stageRow = turn.StageRows[i];
            stageRow.LiveStatus = ForgeTranscriptLiveStatus.None;
            stageRow.LiveStatusTarget = string.Empty;
            stageRow.LiveStatusElapsedSeconds = 0.0;
            stageRow.LiveStatusText = string.Empty;
            stageRow.IsThinking = false;
            stageRow.IsStageCurrent = false;
        }

        turn.MetaRow!.TurnStatus = status;
        turn.MetaRow.TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(status);
        turn.MetaRow.IsWorking = false;
        var elapsedSec = Math.Max(0.0, (turn.EndedAt.Value - turn.StartedAt).TotalSeconds);
        turn.MetaRow.TurnHeaderMeta = ForgeTranscriptLocalization.TurnMetaText(
            turn.RoundLabel,
            turn.GapLabel,
            turn.TimeText,
            turn.StepCount,
            turn.StageCount,
            turn.ToolCount,
            elapsedSec);
        turn.MetaRow.SetRefresh(
            ForgeTranscriptRefreshKind.TurnMeta,
            new ForgeTurnMetaRefresh(
                turn.IsSubAgent,
                turn.TurnNumber,
                turn.Gap,
                turn.TimeText,
                turn.StepCount,
                turn.StageCount,
                turn.ToolCount,
                elapsedSec));
        turn.MetaRow.HasRailBelow = true;

        ShrinkTurnBuffer(turn.TextBuffer);
        ShrinkTurnBuffer(turn.ThinkingBuffer);
        ShrinkTurnBuffer(turn.CompactionBuffer);
        ShrinkTurnBuffer(turn.PendingTextPrefix);
        for (var i = 0; i < turn.StageRows.Count; i++)
        {
            turn.StageRows[i].ReleaseClosedDrawerDetails();
        }

        turn.StageRows.Clear();
        turn.StageSteps.Clear();
        turn.AllSteps.Clear();
        turn.ToolStepsById.Clear();
        turn.UnboundThinking.Clear();

        var finalFootnote = footnote ?? (status == ForgeTurnStatus.Stopped ? SessionStrings.TurnStatusStopped : null);
        if (finalFootnote is not null)
        {
            var fRow = new ForgeTranscriptItem
            {
                Id = "live_foot_" + Guid.NewGuid().ToString("N")[..8],
                Kind = ForgeTranscriptRowKind.TurnFootnote,
                Timestamp = turn.TimeText,
                TurnStatus = status,
                TurnFootnoteText = finalFootnote,
                Text = finalFootnote,
                CanRetry = status == ForgeTurnStatus.Failed && turn.ToolCount == 0 && turn.Owner is null,
                CanResume = status == ForgeTurnStatus.Failed && turn.ToolCount > 0 && turn.Owner is null,
                HasRailAbove = true,
            };
            var footnoteStatus = status;
            var rawErrorText = errorText;
            var retryCount = turn.RetryCount;
            var retryWaitMs = turn.RetryWaitMs;
            fRow.SetRefresh(ForgeTranscriptRefreshKind.TurnFootnote, new ForgeFootnoteRefresh(rawErrorText, retryCount, retryWaitMs, finalFootnote, WrapFailure: true));
            AddTurnRow(turn, fRow);
            turn.FootnoteRowIndex = FindRowIndex(turn, fRow);
        }

        var dividerUsage = turn.HasTurnUsage ? turn.TurnUsage : (TokenUsage?)null;
        var dividerRefresh = new ForgeDividerRefresh(
            status,
            dividerUsage,
            turn.StreamElapsed,
            errorText,
            dividerUsage?.InputTokens,
            dividerUsage?.OutputTokens,
            dividerUsage?.CacheReadTokens,
            dividerUsage?.CacheWriteTokens,
            dividerUsage?.CacheWrite1hTokens,
            dividerUsage is { } spendUsage
                ? ResolveTurnCostText(spendUsage, turn.Model?.ProviderId, turn.Model?.ModelId)
                : null);
        var divider = new ForgeTranscriptItem
        {
            Id = "live_div_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.SystemDivider,
            Timestamp = turn.TimeText,
            DividerHasFailed = status != ForgeTurnStatus.Completed,
            DividerModelLabel = turn.ModelBadge ?? string.Empty,
        };
        divider.SetRefresh(ForgeTranscriptRefreshKind.Divider, dividerRefresh);
        ForgeTranscriptLocalization.ApplyDivider(divider, dividerRefresh);
        AddTurnRow(turn, divider);
        turn.DividerRowIndex = FindRowIndex(turn, divider);

        if (turn.IsSubAgent)
        {
            turn.Owner!.LastTurn = turn;
            if (ReferenceEquals(turn.Owner.Turn, turn))
            {
                turn.Owner.Turn = null;
            }
            return;
        }

        LogRootTurnToolUsage(turn);
        _liveTurn = null;
        _isRunning = false;
        if (string.Equals(_runningLiveSessionId, turn.SessionId, StringComparison.Ordinal))
        {
            _runningLiveSessionId = null;
        }

        if (status == ForgeTurnStatus.Failed)
        {
            _turnDone.Drop(turn.SessionId);
            var failure = string.IsNullOrWhiteSpace(errorText) ? finalFootnote : errorText;
            NotifyTurnFailed(turn.SessionId, failure);
        }
        else if (status is ForgeTurnStatus.Completed or ForgeTurnStatus.Limit)
        {
            // Record the title at turn end and let quiescence decide where it is announced; a turn the user watches
            // finish can still end while a background job is running, and walking away then must still announce it.
            _turnDone.RecordTurnEnded(turn.SessionId, ApprovalSessionTitleFor(turn.SessionId) ?? turn.SessionId);
        }
        else
        {
            _turnDone.Drop(turn.SessionId);
        }

        TryAnnouncePendingTurnDone(turn.SessionId);
        SetLiveTurnGeneration(turn.SessionId, NextTurnGeneration());
        var tokens = TotalTokens(turn.TurnUsage);

        var durationMs = Math.Max(0L, (long)(turn.EndedAt.Value - turn.StartedAt).TotalMilliseconds);
        var alreadyInSeed = _loadedMaxMetricLastSeq > 0
            && turn.PersistedLastSeq > 0
            && turn.PersistedLastSeq <= _loadedMaxMetricLastSeq;
        if (!alreadyInSeed)
        {
            _sessionTurnCount++;
            _sessionTotalDurationMs += durationMs;
            if (_usageSeedLoadInProgress)
            {
                _liveTurnsDuringSeedLoad.Add((turn.PersistedLastSeq, durationMs));
            }
        }

        RefreshComposerInstrumentReadout();
        _statusMessage = status switch
        {
            ForgeTurnStatus.Failed => Loc.Instance.Format("turn.failedStatus", finalFootnote ?? string.Empty),
            ForgeTurnStatus.Stopped => Loc.Instance["turn.stoppedStatus"],
            ForgeTurnStatus.Limit => Loc.Instance.Format("turn.limitTokensStatus", tokens.ToString("N0", CultureInfo.InvariantCulture)),
            _ => Loc.Instance.Format("turn.completedTokensStatus", tokens.ToString("N0", CultureInfo.InvariantCulture)),
        };
        ScheduleIdleTrim();
    }

    private static void ShrinkTurnBuffer(StringBuilder buffer)
    {
        buffer.Clear();
        if (buffer.Capacity > 4096)
        {
            buffer.Capacity = 0;
        }
    }

    private static void LogRootTurnToolUsage(ForgeLiveTurnState turn) =>
        ForgeLog.Info(
            "usage",
            $"turn tools session={turn.SessionId} turn={turn.TurnNumber} calls={turn.StatToolCalls} "
            + $"scripts={turn.StatScriptCalls} inner_calls={turn.StatInnerCalls} result_bytes={turn.StatResultBytes} "
            + $"spills={turn.StatSpillCalls} spilled_bytes={turn.StatSpilledBytes} "
            + $"history_reads={turn.StatHistoryReads} search_reads={turn.StatSearchReads}");

    private void RefreshLiveStreamingDurations()
    {
        var now = DateTimeOffset.UtcNow;
        RefreshTurnStreamingDurations(_liveTurn, now);
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (sub.Turn is { Finalized: false })
            {
                RefreshTurnStreamingDurations(sub.Turn, now);
                RefreshSubAgentRoundHeader(sub, now);
            }
        }

        for (var i = 0; i < _liveBackgroundJobs.Count; i++)
        {
            var job = _liveBackgroundJobs[i];
            if (job.IsRunning && job.StartedAt != default)
            {
                var elapsed = now - job.StartedAt;
                job.Elapsed = elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
            }
        }

        foreach (var record in _approvalRecords.Values)
        {
            if (record.Row.ApprovalState != ForgeApprovalState.Pending)
            {
                continue;
            }

            var waitedMinutes = (int)Math.Max(0.0, (now - record.Row.ApprovalCreatedAt).TotalMinutes);
            var text = waitedMinutes > 0
                ? ExtensionsStrings.ExtensionsToolWaiting(waitedMinutes)
                : string.Empty;
            if (!string.Equals(record.Row.ApprovalWaitingText, text, StringComparison.Ordinal))
            {
                record.Row.ApprovalWaitingText = text;
            }
        }
    }

    private static void RefreshTurnStreamingDurations(ForgeLiveTurnState? turn, DateTimeOffset now)
    {
        if (turn is null || turn.Finalized || !turn.IsRunning)
        {
            return;
        }

        var tenth = (int)Math.Max(0.0, (now - turn.StartedAt).TotalSeconds * 10.0);
        if (tenth == turn.LastDurationTenth)
        {
            return;
        }

        turn.LastDurationTenth = tenth;
        if (turn.OpenThinking is { } thinking)
        {
            var nextText = ForgeTranscriptMapper.FormatElapsed(
                Math.Max(0.0, (now - thinking.StartedAt).TotalSeconds));
            if (!string.Equals(thinking.Item.DurationText, nextText, StringComparison.Ordinal))
            {
                thinking.Item.DurationText = nextText;
            }
        }

        if (turn.ProcessRow is not null)
        {
            RefreshLiveStage(turn, force: false);
        }

        RefreshLiveTurnMeta(turn, force: false, scroll: false);
    }

    private static void RefreshLiveTurnMeta(ForgeLiveTurnState turn, bool force, bool scroll = true)
    {
        if (turn.MetaRow is not { } meta)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var elapsedSec = Math.Max(0.0, ((turn.EndedAt ?? now) - turn.StartedAt).TotalSeconds);
        var metaSecond = (int)elapsedSec;
        if (!force &&
            metaSecond == turn.LastMetaSecond &&
            turn.StepCount == turn.LastMetaStepCount &&
            turn.StageCount == turn.LastMetaStageCount &&
            turn.ToolCount == turn.LastMetaToolCount &&
            turn.IsStopping == turn.LastMetaStopping)
        {
            return;
        }

        turn.LastMetaSecond = metaSecond;
        turn.LastMetaStepCount = turn.StepCount;
        turn.LastMetaStageCount = turn.StageCount;
        turn.LastMetaToolCount = turn.ToolCount;
        turn.LastMetaStopping = turn.IsStopping;
        meta.TurnHeaderMeta = ForgeTranscriptLocalization.TurnMetaText(
            turn.RoundLabel,
            turn.GapLabel,
            turn.TimeText,
            turn.StepCount,
            turn.StageCount,
            turn.ToolCount,
            elapsedSec);
        meta.TurnStatus = ForgeTurnStatus.Running;
        meta.TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Running);
        meta.IsStopping = turn.IsStopping;
        meta.IsWorking = turn.IsRunning && !turn.IsStopping && turn.ProcessRow is null;
        meta.HasRailBelow = true;
    }

    private ForgeLiveTurnState? ResolveLiveTurn(string agentId)
    {
        if (agentId == "root")
        {
            if (_liveTurn is null)
            {
                if (_activeLiveSession is { } session &&
                    _backend?.GetSessionLiveState(session.Id) is { HasActiveTurn: true } live)
                {
                    // The first event of a round this window did not see start (a backend-run turn): the backend's live
                    // picture names the round and carries the steps it already recorded, so their cards are drawn too.
                    AttachBackendTurn(live, replayLiveOutput: false);
                }

                if (_liveTurn is null)
                {
                    AttachRunningRootTurn();
                }
            }

            return _liveTurn;
        }

        if (!_liveSubAgentsById.TryGetValue(agentId, out var sub))
        {
            return null;
        }

        EnsureChildTurn(sub);
        return sub.Turn;
    }

    /// <summary>
    /// A transcript rebuilt from the store while its turn still runs in the backend has no live state: the reload dropped
    /// the live turn, and every later event of that turn used to be dropped with it, so the rows and the timing blocks of
    /// the rest of the turn never appeared. Attaching opens a live turn for the running work, so what comes next lands as
    /// ordinary appended rows - stage cards with their timing blocks, reasoning steps, tool steps and background jobs.
    /// The prompt row is already in the reloaded transcript, and so is the round's header (the mapper reads a turn without
    /// a metric as completed): the attached turn takes that header over and drops the finished divider it came with, so one
    /// round keeps one running header instead of two.
    /// </summary>
    private void AttachRunningRootTurn(ForgeSessionLiveState? live = null)
    {
        if (_liveSessionLoading || _activeLiveSession is not { } session || !IsBusy(session.Id))
        {
            return;
        }

        var model = GetComposerCurrentConfiguredModel();
        // The backend names the round in flight by the seq of the message that opened it; the header shows the transcript's
        // own numbering, so the round is read from the replayed rows at and after that seq - a prompt row carries its own
        // round, a receipt or resume notice is a standalone row without one and the round is the one the rows after it
        // opened. The backend's turn number counts checkpoints (a turn that crashed before the transcript gave it a round
        // still took one), so it never labels a header: a round the page holds no row of yet is simply the next one.
        var runningSeq = live is { ActiveTurnUserSeq: > 0 } namedSeq ? namedSeq.ActiveTurnUserSeq : _backend?.ActiveTurnUserSeq(session.Id) ?? 0;
        var runningRound = runningSeq > 0 ? RunningRoundOfReplayedRows(runningSeq) : 0;
        var roundNumber = runningRound > 0 ? runningRound : _liveTurnNumber + 1;
        // Only a round the page itself names can own a replayed header row.
        var metaRow = runningRound > 0 ? FindReplayedRoundMetaRow(runningRound) : null;
        var replayed = metaRow?.RefreshState as ForgeTurnMetaRefresh;
        var now = DateTimeOffset.UtcNow;
        // The reloaded header already carries the round's gap, start time and elapsed: the attached turn counts on from
        // those instead of restarting the round at zero (the elapsed it reports at the end is then the whole round, not the
        // tail after the reload). The backend's own start time of the round is the exact one when it still runs it.
        var elapsedTotal = live?.TurnStartedAt is { } turnStarted
            ? now - turnStarted is { Ticks: > 0 } sinceStart ? sinceStart : TimeSpan.Zero
            : replayed is { ElapsedTotal: > 0 } known ? TimeSpan.FromSeconds(known.ElapsedTotal) : TimeSpan.Zero;
        var gap = replayed?.Gap;
        ForgeTranscriptItem? openingRow = null;
        if (runningSeq > 0)
        {
            for (var i = _transcriptItems.Count - 1; i >= 0; i--)
            {
                if (!_transcriptItems.IsRealRow(i))
                {
                    continue;
                }

                var candidate = _transcriptItems[i];
                if (candidate.Seq == runningSeq
                    && candidate.Kind is ForgeTranscriptRowKind.UserMessage or ForgeTranscriptRowKind.SyntheticNotice
                        or ForgeTranscriptRowKind.Notice)
                {
                    openingRow = candidate;
                    break;
                }
            }
        }

        var turn = new ForgeLiveTurnState
        {
            SessionId = session.Id,
            TurnNumber = roundNumber,
            StartedAt = now - elapsedTotal,
            TimeText = replayed is { TimeText.Length: > 0 } storedTime
                ? storedTime.TimeText
                : DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            RoundLabel = roundNumber > 0 ? ForgeTranscriptLocalization.RoundLabel(roundNumber) : string.Empty,
            Gap = gap > TimeSpan.Zero ? gap : null,
            GapLabel = gap > TimeSpan.Zero ? ForgeTranscriptLocalization.GapLabel(gap.Value) : string.Empty,
            Model = model,
            OpeningRow = openingRow,
            OpeningPersisted = runningSeq > 0,
            ModelBadge = FormatLiveModelBadge(model),
            StartStreamElapsed = _lastAgentStreamElapsed.TryGetValue("root", out var prevStream) ? prevStream : TimeSpan.Zero,
        };

        if (metaRow is null)
        {
            metaRow = CreateLiveMetaRow(turn);
            AddTurnRow(turn, metaRow);
        }
        else
        {
            if (replayed is { } replayedMeta)
            {
                // The reloaded header already counted the round's steps: keep counting from there instead of dropping to
                // zero on the first tick.
                turn.StepCount = replayedMeta.StepCount;
                turn.StageCount = replayedMeta.StageCount;
                turn.ToolCount = replayedMeta.ToolCount;
            }

            // Its stored refresh would rewrite the header with the stored numbers on a language switch; the live tick owns
            // this row from here on.
            metaRow.SetRefresh(ForgeTranscriptRefreshKind.None);
            metaRow.TurnStatus = ForgeTurnStatus.Running;
            metaRow.TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Running);
            metaRow.HasRailBelow = true;
        }

        if (live is { } liveCounts)
        {
            // The backend counts the round's steps as they happen, including the one the store has no row for yet.
            turn.StepCount = Math.Max(turn.StepCount, liveCounts.StepCount);
            turn.StageCount = Math.Max(turn.StageCount, liveCounts.StageCount);
            turn.ToolCount = Math.Max(turn.ToolCount, liveCounts.ToolCount);
        }

        turn.MetaRow = metaRow;
        turn.MetaRowIndex = FindRowIndex(turn, metaRow);
        DropReplayedTurnDivider(turn.MetaRowIndex, roundNumber);
        _liveTurn = turn;
        _liveTurnNumber = Math.Max(_liveTurnNumber, roundNumber);
        _isRunning = true;
        _runningLiveSessionId = session.Id;
        RefreshLiveTurnMeta(turn, force: true, scroll: false);
    }

    /// <summary>
    /// Draws the round the backend still runs into a transcript read back from the store, so a session opened while it
    /// works does not read idle until the next event: the running header, the answer and reasoning streamed since the
    /// last stored step, and the tool calls still running - none of which the store has a row for.
    /// </summary>
    private void AttachBackendLiveState(SessionInfo session)
    {
        if (_backend?.GetSessionLiveState(session.Id) is not { HasActiveTurn: true } live)
        {
            return;
        }

        AttachBackendTurn(live, replayLiveOutput: true);
    }

    /// <summary>
    /// Attaches the round <paramref name="live"/> names and draws what the window missed of it: the stage cards of the steps
    /// the backend already recorded, and - when the window is opening the session rather than reacting to an event - the
    /// answer, the reasoning and the tool calls still in flight. <paramref name="replayLiveOutput"/> is false for an event
    /// that brought the window here: that event is applied by its caller, so replaying the same text would land it twice.
    /// </summary>
    private void AttachBackendTurn(ForgeSessionLiveState live, bool replayLiveOutput)
    {
        AttachRunningRootTurn(live);
        if (_liveTurn is not { } turn)
        {
            return;
        }

        AdoptBackendSteps(turn, live.Steps);
        if (replayLiveOutput)
        {
            if (live.PartialThinking.Length > 0 && !SeedAdoptedThinking(turn, live.PartialThinking))
            {
                HandleLiveThinkingDelta("root", live.PartialThinking);
            }

            if (live.PartialText.Length > 0)
            {
                HandleLiveTextDelta("root", live.PartialText);
            }

            for (var i = 0; i < live.ActiveTools.Count; i++)
            {
                var call = live.ActiveTools[i];
                if (!AdoptReplayedToolStep(turn, call))
                {
                    HandleLiveToolStarted(turn, new AgentToolStarted("root", call));
                }
            }
        }

        // The backend's own counters are the floor: a call whose step was drawn nowhere here (a question call, a thinking
        // stretch that opened with no chunk yet) still counts in the header.
        turn.StepCount = Math.Max(turn.StepCount, live.StepCount);
        turn.StageCount = Math.Max(turn.StageCount, live.StageCount);
        turn.ToolCount = Math.Max(turn.ToolCount, live.ToolCount);
        RefreshLiveTurnMeta(turn, force: true, scroll: false);
    }

    /// <summary>
    /// Draws the steps the backend already recorded in this round: one stage card per stage, every stage before the current
    /// one sealed, and the current stage left open so the steps still to come join it. A window that opens a backend-run turn
    /// mid-round (a resume after a restart, a receipt turn) never saw the live events of the steps before it arrived -
    /// without these cards the round would show its header counts with no card and no timing bar under them.
    /// </summary>
    private void AdoptBackendSteps(ForgeLiveTurnState turn, IReadOnlyList<ForgeTurnLiveStep> steps)
    {
        var groups = new List<(int Stage, List<ForgeTurnLiveStep> Steps)>();
        var byStage = new Dictionary<int, List<ForgeTurnLiveStep>>();
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.EndedAt is null)
            {
                // A step still in flight is drawn by the partial-thinking and active-tool adoption that follows, which knows
                // its text and its arguments; drawing it here as well would make it a second row.
                continue;
            }

            if (!byStage.TryGetValue(step.Stage, out var group))
            {
                byStage[step.Stage] = group = [];
                groups.Add((step.Stage, group));
            }

            group.Add(step);
        }

        if (groups.Count == 0)
        {
            return;
        }

        // The header already took the backend's counters (which count the steps adopted here too), so the adopted steps
        // recount the round from zero instead of adding to them.
        turn.StageCount = 0;
        turn.StepCount = 0;
        turn.ToolCount = 0;
        groups.Sort(static (left, right) => left.Stage.CompareTo(right.Stage));
        for (var g = 0; g < groups.Count; g++)
        {
            EnsureLiveStage(turn);
            var group = groups[g].Steps;
            for (var i = 0; i < group.Count; i++)
            {
                var state = BackendStepState(group[i]);
                turn.StageSteps.Add(state);
                turn.StageStepItems.Add(state.Item);
                turn.StepCount++;
                turn.AllSteps.Add(state);
                if (!state.IsTool)
                {
                    continue;
                }

                turn.ToolCount++;
                if (state.CallId is { Length: > 0 } callId)
                {
                    turn.ToolStepsById[callId] = state;
                }
            }

            RefreshLiveStage(turn, force: true);
            if (g < groups.Count - 1)
            {
                SealLiveStage(turn);
            }
        }
    }

    /// <summary>
    /// Gives the reasoning text the backend still holds to the step that already is that reasoning stretch: the backend
    /// recorded the stretch as a step (a tool call after it ended it), so the adopted card carries it already and opening a
    /// second thinking step for the same text would show the stretch twice. False when the round's last adopted step is not
    /// a thought - then the text belongs to a reasoning stretch that is still streaming, and the live path opens its step.
    /// </summary>
    private static bool SeedAdoptedThinking(ForgeLiveTurnState turn, string text)
    {
        if (turn.StageStepItems.Count == 0)
        {
            return false;
        }

        var last = turn.StageStepItems[^1];
        if (last.Family != ForgeStepFamily.Thinking || !last.IsCompleted)
        {
            return false;
        }

        last.DetailText = text;
        last.TargetSummary = Loc.Instance.Format(
            "turn.thinkingChars",
            text.Length.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    /// <summary>One recorded step of the round in flight as the live step row a live event would have drawn for it.</summary>
    private static ForgeLiveStepState BackendStepState(ForgeTurnLiveStep step)
    {
        var ended = step.EndedAt ?? step.StartedAt;
        var elapsed = ended > step.StartedAt ? ended - step.StartedAt : TimeSpan.Zero;
        var isThinking = step.Kind == TurnStepKind.Thinking;
        var failed = step.Status == TurnStepStatus.Error;
        return new ForgeLiveStepState
        {
            Item = new ForgeStepItem
            {
                Id = isThinking ? "live_think_backend_" + Guid.NewGuid().ToString("N")[..8] : step.CallId,
                Family = isThinking ? ForgeStepFamily.Thinking : ForgeTranscriptMapper.InferStepFamily(step.Name),
                Title = isThinking ? ForgeTranscriptLocalization.ReasoningTitle : step.Name,
                TargetSummary = string.Empty,
                DurationText = ForgeTranscriptMapper.FormatElapsed(elapsed.TotalSeconds),
                DurationMs = elapsed.TotalMilliseconds,
                IsCompleted = true,
                HasError = failed,
                IsDenied = step.Status == TurnStepStatus.Denied,
                TextState = failed ? ForgeStepTextState.Failed : ForgeStepTextState.Completed,
                DetailText = string.Empty,
            },
            StartedAt = step.StartedAt,
            EndedAt = ended,
            IsTool = !isThinking,
            CallId = isThinking ? null : step.CallId,
        };
    }

    /// <summary>
    /// Hands a running tool call whose call block the reloaded round already carries over to the live turn, so its finish
    /// updates that step instead of adding a second row for the same call.
    /// </summary>
    private bool AdoptReplayedToolStep(ForgeLiveTurnState turn, ToolCall call)
    {
        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var row = _transcriptItems[i];
            if (row.Kind != ForgeTranscriptRowKind.TurnProcess || row.Steps is not { } steps)
            {
                continue;
            }

            for (var s = 0; s < steps.Count; s++)
            {
                var step = steps[s];
                if (!string.Equals(step.Id, call.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                step.IsCompleted = false;
                step.IsAwaitingApproval = false;
                step.TextState = ForgeStepTextState.Running;
                step.DurationText = SessionStrings.SubagentRunning;
                turn.ToolStepsById[call.Id] = new ForgeLiveStepState
                {
                    Item = step,
                    StartedAt = DateTimeOffset.UtcNow,
                    IsTool = true,
                    CallId = call.Id,
                };
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Draws the prompts still waiting for the user in a session the window just loaded: the store keeps no row for a
    /// question or an approval, so without this a reloaded session waits on a prompt it cannot show.
    /// </summary>
    private void RestoreBackendPendingPrompts(SessionInfo session)
    {
        if (_backend is null)
        {
            return;
        }

        foreach (var pending in _backend.PendingApprovals(session.Id))
        {
            // The queued copy has done its job as soon as the card is drawn from the backend; the record check keeps a
            // card the warm path already showed from being drawn twice.
            _queuedApprovals.Remove(pending.Id);
            if (!_approvalRecords.ContainsKey(pending.Id))
            {
                HandleLiveApprovalRequest(session.Id, pending.Request, pending.Id);
            }
        }

        foreach (var pending in _backend.PendingQuestions(session.Id))
        {
            _queuedQuestions.Remove(pending.Id);
            if (!HasQuestionBinding(pending.Id))
            {
                HandleLiveQuestionRequest(session.Id, pending.Request, pending.Id);
            }
        }
    }

    private bool HasQuestionBinding(string requestId)
    {
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            if (string.Equals(_questionBindings[i].RequestId, requestId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The transcript round the turn opened at <paramref name="runningSeq"/> is drawn in: the highest round any replayed row
    /// at or after that seq carries. A prompt row names its own round; a receipt or resume notice is a standalone notice row
    /// with no round of its own, and the round is the one the output after it opened. Zero when the replay holds no row of
    /// this turn yet.
    /// </summary>
    private int RunningRoundOfReplayedRows(long runningSeq)
    {
        var round = 0;
        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var row = _transcriptItems[i];
            if (row.Seq >= runningSeq && row.Round > round)
            {
                round = row.Round;
            }
        }

        return round;
    }

    /// <summary>The round header of <paramref name="roundNumber"/> in the reloaded transcript, when it carried that round.</summary>
    private ForgeTranscriptItem? FindReplayedRoundMetaRow(int roundNumber)
    {
        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var row = _transcriptItems[i];
            if (row.Kind == ForgeTranscriptRowKind.TurnMeta && row.Round == roundNumber)
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>
    /// Removes the finished round-end divider the mapper wrote for a round that is still running: the live turn writes its
    /// own divider when it really ends, and until then that one sits in the middle of a running round.
    /// </summary>
    private void DropReplayedTurnDivider(int metaIndex, int roundNumber)
    {
        for (var i = _transcriptItems.Count - 1; i > metaIndex; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var row = _transcriptItems[i];
            if (row.Kind != ForgeTranscriptRowKind.SystemDivider || row.Round != roundNumber)
            {
                continue;
            }

            _transcriptItems.RemoveAt(i);
            _transcriptRows.Remove(i, 1);
            ShiftMainRowIndicesForRemove(i, 1);
        }
    }

    private sealed class EarlyChildDeltas
    {
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
    }

    private void BufferEarlyChildDelta(string agentId, string text, bool thinking)
    {
        if (!_earlyChildDeltas.TryGetValue(agentId, out var early))
        {
            early = new EarlyChildDeltas();
            _earlyChildDeltas[agentId] = early;
        }

        var buffer = thinking ? early.Thinking : early.Text;
        if (buffer.Length < EarlyChildDeltaLimit)
        {
            buffer.Append(text, 0, Math.Min(text.Length, EarlyChildDeltaLimit - buffer.Length));
        }
    }

    private void DrainEarlyChildDeltas(ForgeLiveSubAgent sub)
    {
        if (!_earlyChildDeltas.Remove(sub.AgentId, out var early))
        {
            return;
        }

        if (early.Thinking.Length > 0)
        {
            HandleLiveThinkingDelta(sub.AgentId, early.Thinking.ToString());
        }

        if (early.Text.Length > 0)
        {
            HandleLiveTextDelta(sub.AgentId, early.Text.ToString());
        }
    }

    private void EnsureChildTurn(ForgeLiveSubAgent child)
    {
        if (child.Turn is { Finalized: false } existing)
        {
            return;
        }

        if (child.Turn is null || child.Turn.Finalized)
        {
            var model = FindConfiguredModel(child.ProviderId, child.Model) ?? new ForgeConfiguredModel(
                ProviderId: child.ProviderId ?? string.Empty,
                ProviderLabel: child.ProviderId ?? string.Empty,
                ProviderKind: string.Empty,
                BaseUrl: string.Empty,
                ModelId: child.Model,
                DisplayName: string.IsNullOrEmpty(child.Model) ? "default" : child.Model,
                ApiKey: null,
                ApiKeyEnv: null,
                DefaultThinking: child.Thinking ?? ThinkingEffort.Off,
                IsConfigured: false);
            var openingRow = child.PendingOpeningRow;
            child.PendingOpeningRow = null;
            child.Turn = new ForgeLiveTurnState
            {
                SessionId = child.ChildSessionId,
                AgentKey = child.AgentId,
                TurnNumber = ++child.RoundCounter,
                StartedAt = DateTimeOffset.UtcNow,
                TimeText = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                RoundLabel = string.Empty,
                GapLabel = string.Empty,
                Model = model,
                Owner = child,
                OpeningRow = openingRow,
                ModelBadge = FormatLiveModelBadge(model),
                StartStreamElapsed = child.LastStreamElapsed,
            };
            var meta = CreateLiveMetaRow(child.Turn);
            AddTurnRow(child.Turn, meta);
            child.Turn.MetaRow = meta;
            child.Turn.MetaRowIndex = child.Items.IndexOf(meta);
            RefreshLiveTurnMeta(child.Turn, force: true, scroll: false);
        }
    }

    private string? ResolveTurnCostText(TokenUsage usage, string? providerId, string? modelId)
    {
        if (_backend is null || string.IsNullOrEmpty(modelId))
        {
            return null;
        }

        ForgeConfiguredModel? configured = null;
        lock (_configuredModelsLock)
        {
            for (var i = 0; i < _configuredModels.Count; i++)
            {
                var candidate = _configuredModels[i];
                if (string.Equals(candidate.ModelId, modelId, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(providerId) || string.Equals(candidate.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)))
                {
                    configured = candidate;
                    break;
                }
            }

            if (configured is null)
            {
                for (var i = 0; i < _configuredModels.Count; i++)
                {
                    if (string.Equals(_configuredModels[i].ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                    {
                        configured = _configuredModels[i];
                        break;
                    }
                }
            }
        }

        configured ??= new ForgeConfiguredModel(
            ProviderId: providerId ?? string.Empty,
            ProviderLabel: providerId ?? string.Empty,
            ProviderKind: string.Empty,
            BaseUrl: string.Empty,
            ModelId: modelId,
            DisplayName: modelId,
            ApiKey: null,
            ApiKeyEnv: null,
            DefaultThinking: ThinkingEffort.Off,
            IsConfigured: false);
        var metadata = _backend.GetModelMetadata(configured);
        return SessionUsageMath.Cost(usage, metadata.Pricing) is { } cost
            ? ForgeUsageFormatter.Price(cost)
            : null;
    }

    private ForgeConfiguredModel? FindConfiguredModel(string? providerId, string modelId)
    {
        for (var i = 0; i < _configuredModels.Count; i++)
        {
            var m = _configuredModels[i];
            if (string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(providerId) || string.Equals(m.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)))
            {
                return m;
            }
        }

        for (var i = 0; i < _configuredModels.Count; i++)
        {
            if (string.Equals(_configuredModels[i].ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                return _configuredModels[i];
            }
        }

        return null;
    }

    private void ApplyChildContext(ForgeLiveSubAgent child, AgentContextMeasured measured)
    {
        child.ContextTokens = measured.ContextTokens;
        if (measured.UsableTokens is > 0)
        {
            child.UsableTokens = measured.UsableTokens;
        }

        if (measured.TriggerTokens is > 0)
        {
            child.TriggerTokens = measured.TriggerTokens;
        }

        child.CacheTtl = measured.CacheTtl;
        child.LastContextTokens = measured.ContextTokens;
        child.ApiCalls++;
        if (measured.Usage is { } usage)
        {
            NoteChildLiveUsage(child, usage);
        }

        RefreshSubAgentReadout(child);
    }

    private void NoteChildLiveUsage(ForgeLiveSubAgent child, TokenUsage cumulativeUsage)
    {
        if (IsEmptyUsage(cumulativeUsage))
        {
            return;
        }

        var prev = _lastAgentCumulativeUsage.TryGetValue(child.AgentId, out var known) ? known : TokenUsage.Empty;
        _lastAgentCumulativeUsage[child.AgentId] = cumulativeUsage;
        var delta = SinceUsage(cumulativeUsage, prev);
        if (IsEmptyUsage(delta))
        {
            return;
        }

        child.Usage = AddUsage(child.Usage, delta);
    }

    private static TokenUsage SinceUsage(TokenUsage current, TokenUsage previous) => new(
        Math.Max(0, current.InputTokens - previous.InputTokens),
        Math.Max(0, current.OutputTokens - previous.OutputTokens),
        Math.Max(0, current.CacheReadTokens - previous.CacheReadTokens),
        Math.Max(0, current.CacheWriteTokens - previous.CacheWriteTokens),
        Math.Max(0, current.CacheWrite1hTokens - previous.CacheWrite1hTokens));

    private static TokenUsage SinceCumulativeUsage(TokenUsage current, TokenUsage previous) =>
        TotalTokens(current) < TotalTokens(previous) ? current : SinceUsage(current, previous);

    private static TokenUsage AddUsage(TokenUsage left, TokenUsage right) => new(
        left.InputTokens + right.InputTokens,
        left.OutputTokens + right.OutputTokens,
        left.CacheReadTokens + right.CacheReadTokens,
        left.CacheWriteTokens + right.CacheWriteTokens,
        left.CacheWrite1hTokens + right.CacheWrite1hTokens);

    private static bool IsEmptyUsage(TokenUsage usage) =>
        usage.InputTokens == 0 && usage.OutputTokens == 0 && usage.CacheReadTokens == 0 &&
        usage.CacheWriteTokens == 0 && usage.CacheWrite1hTokens == 0;

    private static TokenUsage UnreportedRunUsage(TokenUsage runUsage, TokenUsage reported, TokenUsage runStart)
    {
        var thisRun = SinceUsage(reported, runStart);
        return new TokenUsage(
            Math.Max(0, runUsage.InputTokens - thisRun.InputTokens),
            Math.Max(0, runUsage.OutputTokens - thisRun.OutputTokens),
            Math.Max(0, runUsage.CacheReadTokens - thisRun.CacheReadTokens),
            Math.Max(0, runUsage.CacheWriteTokens - thisRun.CacheWriteTokens),
            Math.Max(0, runUsage.CacheWrite1hTokens - thisRun.CacheWrite1hTokens));
    }

    private void HandleLiveSubAgentStarted(string parentSessionId, AgentSubAgentStarted started)
    {
        var parentAgentId = string.IsNullOrEmpty(started.AgentId) ? "root" : started.AgentId;
        var isAutomation = string.Equals(started.Source, SyntheticSources.Automation, StringComparison.Ordinal);
        ForgeLiveSubAgent? existing = null;
        if (_liveSubAgentsById.TryGetValue(started.ChildId, out var mapped))
        {
            if (IsSameSubAgentSession(mapped, started.ChildSessionId))
            {
                existing = mapped;
            }
            else
            {
                _liveSubAgentsById.Remove(started.ChildId);
            }
        }

        if (existing is null)
        {
            if (!string.IsNullOrEmpty(started.ChildSessionId))
            {
                for (var i = 0; i < _liveSubAgentList.Count; i++)
                {
                    var candidate = _liveSubAgentList[i];
                    if (string.Equals(candidate.ChildSessionId, started.ChildSessionId, StringComparison.Ordinal))
                    {
                        existing = candidate;
                        break;
                    }
                }
            }

            if (existing is null)
            {
                // A stored row without a recorded child session is the one a resumed child id can claim directly.
                for (var i = 0; i < _liveSubAgentList.Count; i++)
                {
                    var candidate = _liveSubAgentList[i];
                    if (string.Equals(candidate.AgentId, started.ChildId, StringComparison.Ordinal)
                        && (string.IsNullOrEmpty(candidate.ChildSessionId) || string.IsNullOrEmpty(started.ChildSessionId)))
                    {
                        existing = candidate;
                        break;
                    }
                }
            }

            if (existing is not null)
            {
                _liveSubAgentsById[started.ChildId] = existing;
            }
        }

        if (existing is not null)
        {
            SeedSubAgentCacheTtl(existing);
            existing.ParentAgentId = parentAgentId;
            if (!string.IsNullOrEmpty(started.ChildSessionId))
            {
                existing.ChildSessionId = started.ChildSessionId;
            }

            if (!string.IsNullOrEmpty(started.Kind))
            {
                existing.Kind = started.Kind;
            }

            if (!string.IsNullOrEmpty(started.Model))
            {
                existing.Model = started.Model;
            }

            if (started.ProviderId is not null)
            {
                existing.ProviderId = started.ProviderId;
            }

            if (started.Thinking is not null)
            {
                existing.Thinking = started.Thinking;
            }

            existing.IsReadOnly = false;
            existing.IsAutomation |= isAutomation;
            existing.IsResumed = true;
            existing.MarkLiveThisRun();
            existing.OutcomeUnknown = false;
            // A resumed child is running again: the interrupted mark belongs to the run the store remembered, not to this one.
            existing.Interrupted = false;
            existing.Status = SubAgentStatus.Queued;
            existing.StatusNote = Loc.Instance["subagent.waitingSlot"];
            existing.StopRequested = false;
            existing.FinishedAt = null;
            existing.Error = null;
            existing.LastTask = started.Task;
            existing.Turn = null;
            existing.HasRoundHeader = false;
            existing.RoundHeaderSecond = -1;
            existing.RunStartCardUsage = existing.LastTurnUsage;
            existing.RunStartLiveUsage = _lastAgentCumulativeUsage.TryGetValue(existing.AgentId, out var liveKnown)
                ? liveKnown
                : TokenUsage.Empty;
            existing.RunCompletedTurn = false;
            if (existing.FromStoredRow || (!existing.HistoryLoaded && existing.Items.Count == 0))
            {
                EnsureSubAgentHistoryLoaded(existing);
            }

            MarkSubAgentTabTone(existing, ForgeTabIconTone.Running);
            AddChildTaskRow(existing, started);
            DrainEarlyChildDeltas(existing);
            RefreshSubAgentReadout(existing);
            OpenSubAgentTab(existing, reveal: false);
            RefreshSidebarChildSessions(parentSessionId, started.ChildSessionId);
            RefreshLiveSidebarTree();
            return;
        }

        if (!string.IsNullOrEmpty(started.ChildSessionId))
        {
            // Distinct child sessions must never share one agent id row: a row folded across a restart can carry the
            // same id for an older child session, so the live child replaces that stale duplicate instead of adding
            // a second row for the same agent.
            for (var i = _liveSubAgentList.Count - 1; i >= 0; i--)
            {
                var candidate = _liveSubAgentList[i];
                if (!string.Equals(candidate.ParentSessionId, parentSessionId, StringComparison.Ordinal)
                    || !string.Equals(candidate.AgentId, started.ChildId, StringComparison.Ordinal)
                    || string.Equals(candidate.ChildSessionId, started.ChildSessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (candidate.IsInFlight || !string.Equals(
                        string.IsNullOrEmpty(candidate.ParentAgentId) ? "root" : candidate.ParentAgentId,
                        parentAgentId,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                _liveSubAgentList.RemoveAt(i);
                TrimSubAgentItemsForCache(candidate);
                if (_liveSubAgentsById.TryGetValue(candidate.AgentId, out var mappedOld)
                    && ReferenceEquals(mappedOld, candidate))
                {
                    _liveSubAgentsById.Remove(candidate.AgentId);
                }

                var tabIndex = _bottomTabs.FindIndex(tab => string.Equals(tab.Id, candidate.BottomTabId, StringComparison.Ordinal));
                if (tabIndex >= 0)
                {
                    RemoveBottomTabAt(tabIndex, selectNeighbour: true);
                }
            }
        }

        var bottomTabId = "btab_sub_" + started.ChildId;
        var sub = new ForgeLiveSubAgent
        {
            ParentSessionId = parentSessionId,
            ParentSessionTitle = _activeLiveSession?.Title ?? Loc.Instance["session.currentSession"],
            AgentId = started.ChildId,
            ParentAgentId = parentAgentId,
            ChildSessionId = started.ChildSessionId,
            Kind = started.Kind,
            Task = started.Task,
            LastTask = started.Task,
            Model = started.Model,
            ProviderId = started.ProviderId,
            Thinking = started.Thinking,
            BottomTabId = bottomTabId,
            StartedAt = started.At == default ? DateTimeOffset.UtcNow : started.At,
            Status = SubAgentStatus.Queued,
            IsAutomation = isAutomation,
        };
        _liveSubAgentsById[started.ChildId] = sub;
        _liveSubAgentList.Add(sub);
        SeedSubAgentCacheTtl(sub);

        AddChildTaskRow(sub, started);
        DrainEarlyChildDeltas(sub);
        RefreshSubAgentReadout(sub);
        OpenSubAgentTab(sub, reveal: false);
        RefreshSidebarChildSessions(parentSessionId, started.ChildSessionId);
        RefreshLiveSidebarTree();
        _statusMessage = Loc.Instance.Format("session.subagentStarted", sub.DisplayName);
    }

    private static bool IsSameSubAgentSession(ForgeLiveSubAgent candidate, string childSessionId) =>
        string.IsNullOrEmpty(childSessionId)
        || string.IsNullOrEmpty(candidate.ChildSessionId)
        || string.Equals(candidate.ChildSessionId, childSessionId, StringComparison.Ordinal);

    private static void AddChildTaskRow(ForgeLiveSubAgent sub, AgentSubAgentStarted started)
    {
        var at = started.At == default ? DateTimeOffset.UtcNow : started.At;
        ForgeTranscriptItem row;
        if (started.MessageKind == MessageKind.Synthetic &&
            ForgeSyntheticNotice.TryCreate(started.Task, started.Source, started.Description) is { } synthetic)
        {
            row = BuildSyntheticNoticeItem(synthetic, "sub_notice_" + Guid.NewGuid().ToString("N")[..8], at);
        }
        else
        {
            row = new ForgeTranscriptItem
            {
                Id = "sub_u_" + Guid.NewGuid().ToString("N")[..8],
                Kind = ForgeTranscriptRowKind.UserMessage,
                At = at,
                Timestamp = at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
                Text = started.Task,
                CanCopy = true,
                CanFork = false,
                CanRevert = false,
            };
        }

        sub.PendingOpeningRow = row;
        sub.Items.Add(row);
        sub.Rows.Add(1);
    }

    private void OpenSubAgentTab(ForgeLiveSubAgent sub, bool reveal)
    {
        var idx = _bottomTabs.FindIndex(t => string.Equals(t.Id, sub.BottomTabId, StringComparison.Ordinal));
        if (idx < 0)
        {
            _bottomTabs.Add(new WorkbenchTab
            {
                Id = sub.BottomTabId,
                Title = sub.DisplayName,
                Kind = WorkbenchTabKind.Conversation,
                Icon = ForgeIcons.ChatLock,
                Tone = sub.IsInFlight
                    ? ForgeTabIconTone.Running
                    : sub.IsReadOnly
                        ? ForgeTabIconTone.History
                        : ForgeTabIconTone.Default,
                CanClose = true,
                DragKey = _nextBottomDragKey++,
            });
            idx = _bottomTabs.Count - 1;
        }
        else
        {
            if (!string.Equals(_bottomTabs[idx].Title, sub.DisplayName, StringComparison.Ordinal))
            {
                _bottomTabs[idx].Title = sub.DisplayName;
            }

            if (reveal && IsBottomTabFloating(_bottomTabs[idx]))
            {
                DockFloatingBottomTab(sub.BottomTabId, closeWindow: true);
                idx = _bottomTabs.FindIndex(t => string.Equals(t.Id, sub.BottomTabId, StringComparison.Ordinal));
            }
        }

        if (reveal)
        {
            _activeBottomTabIndex = idx;
            _showBottomDock = true;
            _bottomDockMinimized = false;
            _bottomGroupOpenWhileEmpty = false;
            ScrollIntoView(sub.BottomTabId);
        }
        else
        {
            // A live start docks the tab without stealing the selection or opening a folded group.
            _showBottomDock = true;
            if (_activeBottomTabIndex < 0 ||
                _activeBottomTabIndex >= _bottomTabs.Count ||
                IsBottomTabFloating(_bottomTabs[_activeBottomTabIndex]))
            {
                _activeBottomTabIndex = idx;
            }
        }

        NormalizeBottomGroupState();
    }

    private void MarkSubAgentTabTone(ForgeLiveSubAgent sub, ForgeTabIconTone tone)
    {
        var idx = _bottomTabs.FindIndex(t => string.Equals(t.Id, sub.BottomTabId, StringComparison.Ordinal));
        if (idx >= 0 && _bottomTabs[idx].Tone != tone)
        {
            var tab = _bottomTabs[idx];
            _bottomTabs[idx] = new WorkbenchTab
            {
                Id = tab.Id,
                Title = sub.DisplayName,
                Kind = tab.Kind,
                Icon = ForgeIcons.ChatLock,
                Tone = tone,
                CanClose = tab.CanClose,
                DragKey = tab.DragKey,
            };
        }
    }

    private void HandleLiveSubAgentFinished(AgentSubAgentFinished finished)
    {
        _earlyChildDeltas.Remove(finished.AgentId);
        if (!_liveSubAgentsById.TryGetValue(finished.AgentId, out var sub))
        {
            for (var i = 0; i < _liveSubAgentList.Count; i++)
            {
                var candidate = _liveSubAgentList[i];
                if (string.Equals(candidate.AgentId, finished.AgentId, StringComparison.Ordinal) ||
                    string.Equals(candidate.ChildSessionId, finished.AgentId, StringComparison.Ordinal))
                {
                    sub = candidate;
                    _liveSubAgentsById[finished.AgentId] = candidate;
                    break;
                }
            }
        }

        if (sub is null)
        {
            // A run can end before the window has a row for it (a transcript rebuilt from the store while the child was
            // finishing): remember the finish so the row is retired the moment it is added.
            if (_orphanChildFinishes.Count >= 64)
            {
                _orphanChildFinishes.Clear();
            }

            _orphanChildFinishes[finished.AgentId] = finished;
            SignalAllSessionsIdle();
            return;
        }

        if (sub.IsReadOnly && sub.Status is SubAgentStatus.Completed or SubAgentStatus.Stopped or SubAgentStatus.Failed &&
            sub.FinishedAt is not null)
        {
            return;
        }

        sub.Status = finished.Status;
        sub.Error = finished.Error;
        sub.Elapsed = finished.Elapsed;
        var finishedAt = finished.At == default ? DateTimeOffset.UtcNow : finished.At;
        sub.FinishedAt = finishedAt;
        // Old roster semantics: a live child keeps its roster tab after the run ends (IsReadOnly stays false) until the
        // reuse window closes or the user closes the tab, which retires it into the finished menu.
        sub.StatusNote = string.Empty;

        var unreportedCard = UnreportedRunUsage(finished.Usage, sub.LastTurnUsage, sub.RunStartCardUsage);
        if (!IsEmptyUsage(unreportedCard))
        {
            if (sub.Turn is { Finalized: false } openForUsage)
            {
                AddTurnUsageDelta(openForUsage, unreportedCard);
            }
        }

        var reportedLive = _lastAgentCumulativeUsage.TryGetValue(sub.AgentId, out var liveSeen)
            ? liveSeen
            : TokenUsage.Empty;
        var unreportedLive = UnreportedRunUsage(finished.Usage, reportedLive, sub.RunStartLiveUsage);
        if (!IsEmptyUsage(unreportedLive))
        {
            _lastAgentCumulativeUsage[sub.AgentId] = AddUsage(reportedLive, unreportedLive);
            sub.Usage = AddUsage(sub.Usage, unreportedLive);
        }

        // A run without a completion event still spent this run's usage: advance the instance-cumulative baseline so the
        // next turn's difference starts after it. A completed run already set the exact instance counter above; deriving
        // it from a stale run-start baseline would be wrong when the instance was rebuilt.
        if (!sub.RunCompletedTurn)
        {
            sub.LastTurnUsage = AddUsage(sub.RunStartCardUsage, finished.Usage);
        }

        if (sub.Turn is { Finalized: false } open)
        {
            if (!open.TurnCompletionCounted)
            {
                open.TurnCompletionCounted = true;
                sub.CompletedTurns++;
                if (finished.Elapsed > TimeSpan.Zero)
                {
                    sub.CompletedDuration += finished.Elapsed;
                }
            }

            if (finished.Elapsed > TimeSpan.Zero)
            {
                open.EndedAt = finishedAt;
                open.StartedAt = finishedAt - finished.Elapsed;
            }

            var status = finished.Status switch
            {
                SubAgentStatus.Completed => ForgeTurnStatus.Completed,
                SubAgentStatus.Stopped => ForgeTurnStatus.Stopped,
                _ => ForgeTurnStatus.Failed,
            };
            FinalizeLiveTurn(open, status, finished.Status switch
            {
                SubAgentStatus.Completed => Loc.Instance["session.backgroundJobs.status.completed"],
                SubAgentStatus.Stopped => Loc.Instance["subagent.stopped"],
                _ => Loc.Instance["subagent.failed"],
            }, finished.Status switch
            {
                SubAgentStatus.Completed => null,
                SubAgentStatus.Stopped => Loc.Instance["subagent.stopped"],
                _ => finished.Error ?? Loc.Instance["subagent.failed"],
            }, finished.Error);
        }

        sub.LastTurn = null;

        var tone = finished.Status is SubAgentStatus.Running or SubAgentStatus.Queued
            ? ForgeTabIconTone.Running
            : ForgeTabIconTone.Default;
        MarkSubAgentTabTone(sub, tone);
        RefreshSubAgentReadout(sub);
        RefreshLiveSidebarTree();
        SignalSessionIdle(sub.ParentSessionId);
        FlushPendingSessionMessages(sub.ParentSessionId);
        TryAnnouncePendingTurnDone(sub.ParentSessionId);
        _statusMessage = Loc.Instance.Format("session.subagentFinishedStatus", sub.DisplayName, finished.Status switch
        {
            SubAgentStatus.Completed => Loc.Instance["session.backgroundJobs.status.completed"],
            SubAgentStatus.Stopped => Loc.Instance["subagent.stopped"],
            SubAgentStatus.Failed => Loc.Instance["subagent.failed"],
            _ => finished.Status.ToString(),
        });
    }

    private void HandleStandaloneBackgroundJobEvent(AgentEvent ev)
    {
        // Events arriving after the turn ended still update the jobs list for the bottom job panel.
        switch (ev)
        {
            case AgentBackgroundJobStarted started:
                TrackBackgroundJobStarted(started);
                break;
            case AgentBackgroundJobProgress progress:
                if (TrackBackgroundJobProgress(progress) is { } progressJob)
                {
                    UpdateLiveBackgroundJobRow(progressJob);
                }

                break;
            case AgentBackgroundJobFinished finished:
                {
                    UpdateLiveBackgroundJobRow(TrackBackgroundJobFinished(finished));
                    if (_activeLiveSession is { } activeSession)
                    {
                        SignalSessionIdle(activeSession.Id);
                        FlushPendingSessionMessages(activeSession.Id);
                        TryAnnouncePendingTurnDone(activeSession.Id);
                    }

                    break;
                }
        }
    }

    private void RefreshPendingQuestionSessions()
    {
        _pendingQuestionSessionIds.Clear();
        foreach (var queued in _queuedQuestions.Values)
        {
            if (queued.Prompt.State == ForgeQuestionState.Pending)
            {
                _pendingQuestionSessionIds.Add(queued.SessionId);
            }
        }

        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (binding.RequestId.Length > 0
                && binding.SessionId.Length > 0
                && binding.Prompt.State == ForgeQuestionState.Pending)
            {
                _pendingQuestionSessionIds.Add(binding.SessionId);
            }
        }
    }

    private void QueueQuestion(string sessionId, string requestId, ForgeQuestionPrompt prompt)
    {
        _queuedQuestions[requestId] = new ForgeQueuedQuestion
        {
            SessionId = sessionId,
            RequestId = requestId,
            Prompt = prompt,
        };
        RefreshPendingQuestionSessions();
    }

    private void ClearQueuedQuestion(ForgeQuestionPrompt prompt)
    {
        if (prompt.RequestId.Length > 0)
        {
            _queuedQuestions.Remove(prompt.RequestId);
        }

        RefreshPendingQuestionSessions();
    }

    /// <summary>
    /// The user replied in chat while a question card is waiting: the card closes as Deferred, the waiting tool call
    /// returns the deferred acknowledgement (the loop ends that turn), and the typed message becomes the next task.
    /// </summary>
    private bool TrySupersedeActiveQuestion()
    {
        var sessionId = _activeLiveSession?.Id;
        if (string.IsNullOrEmpty(sessionId) || _backend is null)
        {
            return false;
        }

        var superseded = false;
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (binding.Prompt.State != ForgeQuestionState.Pending
                || binding.RequestId.Length == 0
                || !string.Equals(binding.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            binding.Prompt.MarkAnswered(UserQuestionResponse.Deferred);
            _backend.ResolveQuestion(binding.RequestId, UserQuestionResponse.Deferred);
            superseded = true;
            UpdateQuestionRowForPrompt(binding.Prompt);
        }

        List<ForgeQueuedQuestion>? queuedMatches = null;
        foreach (var queued in _queuedQuestions.Values)
        {
            if (string.Equals(queued.SessionId, sessionId, StringComparison.Ordinal)
                && queued.Prompt.State == ForgeQuestionState.Pending)
            {
                (queuedMatches ??= []).Add(queued);
            }
        }

        if (queuedMatches is not null)
        {
            for (var i = 0; i < queuedMatches.Count; i++)
            {
                var queued = queuedMatches[i];
                _queuedQuestions.Remove(queued.RequestId);
                queued.Prompt.MarkAnswered(UserQuestionResponse.Deferred);
                _backend.ResolveQuestion(queued.RequestId, UserQuestionResponse.Deferred);
                superseded = true;
            }

            RefreshPendingQuestionSessions();
        }

        return superseded;
    }

    private void RestoreQueuedQuestionsForActiveSession()
    {
        var sessionId = _activeLiveSession?.Id;
        if (string.IsNullOrEmpty(sessionId) || _queuedQuestions.Count == 0)
        {
            return;
        }

        List<ForgeQueuedQuestion>? pending = null;
        foreach (var queued in _queuedQuestions.Values)
        {
            if (string.Equals(queued.SessionId, sessionId, StringComparison.Ordinal) &&
                queued.Prompt.State == ForgeQuestionState.Pending)
            {
                (pending ??= []).Add(queued);
            }
        }

        if (pending is null)
        {
            return;
        }

        for (var q = 0; q < pending.Count; q++)
        {
            var queued = pending[q];
            var alreadyBound = false;
            for (var i = 0; i < _questionBindings.Count; i++)
            {
                if (string.Equals(_questionBindings[i].RequestId, queued.RequestId, StringComparison.Ordinal))
                {
                    alreadyBound = true;
                    break;
                }
            }

            if (alreadyBound)
            {
                continue;
            }

            ForgeLiveQuestionBinding? stub = null;
            for (var i = 0; i < _questionBindings.Count; i++)
            {
                var candidate = _questionBindings[i];
                if (string.IsNullOrEmpty(candidate.RequestId) &&
                    candidate.Prompt.State == ForgeQuestionState.Pending &&
                    string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal))
                {
                    stub = candidate;
                    break;
                }
            }

            if (stub is not null)
            {
                stub.RequestId = queued.RequestId;
                stub.Prompt = queued.Prompt;
                var rowItem = GetQuestionRow(stub.RowIndex);
                if (rowItem is not null)
                {
                    if (queued.Prompt.MessageSeq > 0)
                    {
                        rowItem.Seq = queued.Prompt.MessageSeq;
                    }

                    rowItem.Question = queued.Prompt;
                    rowItem.QuestionPrompt = queued.Prompt.Questions.Count > 0 ? queued.Prompt.Questions[0].Question : string.Empty;
                }

                if (_liveTurn is { } ownerTurn)
                {
                    foreach (var step in ownerTurn.AllSteps)
                    {
                        if (step.Question is not null)
                        {
                            step.Question = queued.Prompt;
                        }
                    }
                }

                continue;
            }

            if (AdoptPendingQuestionRow(queued.RequestId, sessionId, queued.Prompt))
            {
                if (_liveTurn is { } adoptedTurn)
                {
                    foreach (var step in adoptedTurn.AllSteps)
                    {
                        if (step.Question is not null)
                        {
                            step.Question = queued.Prompt;
                        }
                    }
                }

                continue;
            }

            var row = new ForgeTranscriptItem
            {
                Id = "live_q_" + queued.RequestId,
                Kind = ForgeTranscriptRowKind.QuestionCard,
                Seq = queued.Prompt.MessageSeq,
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Question = queued.Prompt,
                QuestionPrompt = queued.Prompt.Questions.Count > 0 ? queued.Prompt.Questions[0].Question : string.Empty,
                HasRailAbove = true,
            };
            row.SetRefresh(ForgeTranscriptRefreshKind.Question);
            _transcriptItems.Add(row);
            _transcriptRows.Add(1);
            _questionBindings.Add(new ForgeLiveQuestionBinding
            {
                CallId = string.Empty,
                RequestId = queued.RequestId,
                SessionId = sessionId,
                Prompt = queued.Prompt,
                RowIndex = _transcriptItems.Count - 1,
            });
        }
    }

    private void PreservePendingQuestionBindings()
    {
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (binding.Prompt.State == ForgeQuestionState.Pending
                && binding.RequestId.Length > 0
                && binding.SessionId.Length > 0
                && !_queuedQuestions.ContainsKey(binding.RequestId))
            {
                _queuedQuestions[binding.RequestId] = new ForgeQueuedQuestion
                {
                    SessionId = binding.SessionId,
                    RequestId = binding.RequestId,
                    Prompt = binding.Prompt,
                };
            }
        }
    }

    private void HandleLiveQuestionRequest(string sessionId, UserQuestionRequest request, string requestId)
    {
        if (_activeLiveSession?.Id != sessionId &&
            _liveTurn?.SessionId != sessionId &&
            IsFloatingConversationTab(sessionId) &&
            EnterFloatingTranscriptSession(sessionId))
        {
            try
            {
                HandleLiveQuestionRequest(sessionId, request, requestId);
            }
            finally
            {
                ExitFloatingTranscriptSession();
                InvalidateFloatingConversationWindow(sessionId);
            }

            return;
        }

        NotifyQuestionRequestOnce(sessionId, request, requestId);

        if (_activeLiveSession?.Id != sessionId && _liveTurn?.SessionId != sessionId)
        {
            QueueQuestion(sessionId, requestId, ForgeQuestionPrompt.Create(request, requestId));
            return;
        }

        ForgeLiveQuestionBinding? binding = null;
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var b = _questionBindings[i];
            if (string.IsNullOrEmpty(b.RequestId) && b.Prompt.State == ForgeQuestionState.Pending)
            {
                binding = b;
                break;
            }
        }

        var turn = _liveTurn;
        var freshPrompt = ForgeQuestionPrompt.Create(request, requestId);
        if (binding is not null)
        {
            var rowItem = GetQuestionRow(binding.RowIndex);
            binding.RequestId = requestId;
            binding.SessionId = sessionId;
            binding.Prompt = freshPrompt;
            if (rowItem is not null)
            {
                if (rowItem.Seq <= 0 && freshPrompt.MessageSeq > 0)
                {
                    rowItem.Seq = freshPrompt.MessageSeq;
                }

                rowItem.Question = freshPrompt;
                rowItem.QuestionPrompt = request.Questions.Count > 0 ? request.Questions[0].Question : string.Empty;
            }

            if (_liveTurn is { } ownerTurn)
            {
                foreach (var step in ownerTurn.AllSteps)
                {
                    if (step.Question is not null)
                    {
                        step.Question = freshPrompt;
                    }
                }
            }
        }
        else if (AdoptPendingQuestionRow(requestId, sessionId, freshPrompt))
        {
        }
        else
        {
            var row = new ForgeTranscriptItem
            {
                Id = "live_q_" + requestId,
                Kind = ForgeTranscriptRowKind.QuestionCard,
                Seq = freshPrompt.MessageSeq,
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Question = freshPrompt,
                QuestionPrompt = request.Questions.Count > 0 ? request.Questions[0].Question : string.Empty,
                HasRailAbove = true,
            };
            row.SetRefresh(ForgeTranscriptRefreshKind.Question);
            if (turn is not null && !turn.Finalized)
            {
                SealLiveResponse(turn, intermediate: true);
                CloseLiveThinking(turn, DateTimeOffset.UtcNow);
                SealLiveStage(turn);
                AddTurnRow(turn, row);
                var idx = FindRowIndex(turn, row);
                _questionBindings.Add(new ForgeLiveQuestionBinding
                {
                    CallId = string.Empty,
                    RequestId = requestId,
                    SessionId = sessionId,
                    Prompt = freshPrompt,
                    RowIndex = idx,
                });
            }
            else
            {
                AddStandaloneQuestionRow(row, requestId, freshPrompt, sessionId);
            }
        }

        RefreshPendingQuestionSessions();
        _statusMessage = Loc.Instance["session.agentWaiting"];
        FocusDockedQuestionOption(freshPrompt);
    }

    /// <summary>
    /// Adopts the question card the reloaded round already carries for a prompt still waiting for the user, instead of
    /// drawing a second card next to it: the replayed card has no request id yet, so the prompt is rebound to the live one.
    /// </summary>
    private bool AdoptPendingQuestionRow(string requestId, string sessionId, ForgeQuestionPrompt prompt)
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var row = _transcriptItems[i];
            if (row.Kind != ForgeTranscriptRowKind.QuestionCard || row.Question is not { State: ForgeQuestionState.Pending })
            {
                continue;
            }

            for (var b = 0; b < _questionBindings.Count; b++)
            {
                if (_questionBindings[b].RowIndex == i)
                {
                    return true;
                }
            }

            if (prompt.MessageSeq > 0 && row.Seq <= 0)
            {
                row.Seq = prompt.MessageSeq;
            }

            row.Question = prompt;
            row.QuestionPrompt = prompt.Questions.Count > 0 ? prompt.Questions[0].Question : string.Empty;
            row.QuestionIsAnswered = false;
            row.SetRefresh(ForgeTranscriptRefreshKind.Question);
            _questionBindings.Add(new ForgeLiveQuestionBinding
            {
                CallId = string.Empty,
                RequestId = requestId,
                SessionId = sessionId,
                Prompt = prompt,
                RowIndex = i,
            });
            return true;
        }

        return false;
    }

    private ForgeLiveSubAgent? ResolveSubAgentOwner(string? agentId)
    {
        if (string.IsNullOrEmpty(agentId))
        {
            return null;
        }

        if (_liveSubAgentsById.TryGetValue(agentId, out var sub))
        {
            return sub;
        }

        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var candidate = _liveSubAgentList[i];
            if (string.Equals(candidate.AgentId, agentId, StringComparison.Ordinal) ||
                string.Equals(candidate.ChildSessionId, agentId, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private void AddStandaloneQuestionRow(ForgeTranscriptItem row, string requestId, ForgeQuestionPrompt prompt, string sessionId)
    {
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
        _questionBindings.Add(new ForgeLiveQuestionBinding
        {
            CallId = string.Empty,
            RequestId = requestId,
            SessionId = sessionId,
            Prompt = prompt,
            RowIndex = _transcriptItems.Count - 1,
        });
        FocusDockedQuestionOption(prompt);
    }

    private ForgeTranscriptItem? GetQuestionRow(int index) =>
        index >= 0 && index < _transcriptItems.Count ? _transcriptItems[index] : null;

    private static void ApplyQuestionResponse(ForgeQuestionPrompt prompt, ToolResult result)
    {
        if (ForgeTranscriptMapper.ApplyTerminalQuestionResult(prompt, result.Content, result.IsError, result.TerminateTurn))
        {
            return;
        }
        else
        {
            prompt.State = ForgeQuestionState.Answered;
            prompt.AnswerSummary = ForgeQuestionParser.SummarizeReceipt(result.Content, result.IsError);
            ForgeQuestionParser.ApplyReceipt(prompt, result.Content);
            for (var q = 0; q < prompt.Questions.Count && q < prompt.ReceiptSelectedText.Length; q++)
            {
                if (prompt.ReceiptQuestionDeclined[q] || prompt.ReceiptQuestionDiscuss[q])
                {
                    continue;
                }

                var question = prompt.Questions[q];
                if (string.IsNullOrEmpty(prompt.ReceiptSelectedText[q]))
                {
                    if (question.MultiSelect)
                    {
                        var labels = new List<string>();
                        var list = prompt.MultiSelections[q];
                        for (var i = 0; i < list.Count; i++)
                        {
                            var idx = list[i];
                            if (idx >= 0 && idx < question.Options.Count)
                            {
                                labels.Add(question.Options[idx].Label);
                            }
                        }

                        prompt.ReceiptSelectedText[q] = string.Join(", ", labels);
                    }
                    else
                    {
                        var idx = prompt.SingleSelections[q];
                        if (idx >= 0 && idx < question.Options.Count)
                        {
                            prompt.ReceiptSelectedText[q] = question.Options[idx].Label;
                        }
                    }
                }

                var ownRelevant = question.MultiSelect
                    ? q < prompt.IncludeOwnAnswer.Length && prompt.IncludeOwnAnswer[q]
                    : prompt.SingleSelections[q] < 0;
                if (ownRelevant && string.IsNullOrEmpty(prompt.ReceiptOwnAnswer[q]) &&
                    q < prompt.OwnAnswers.Length && !string.IsNullOrWhiteSpace(prompt.OwnAnswers[q]))
                {
                    prompt.ReceiptOwnAnswer[q] = prompt.OwnAnswers[q];
                }
            }
        }
    }

    private void UpdateQuestionRowForPrompt(ForgeQuestionPrompt prompt)
    {
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (ReferenceEquals(binding.Prompt, prompt) || string.Equals(binding.Prompt.RequestId, prompt.RequestId, StringComparison.Ordinal) && prompt.RequestId.Length > 0)
            {
                var target = GetQuestionRow(binding.RowIndex);
                if (target is not null)
                {
                    target.Question = prompt;
                    target.QuestionIsAnswered = prompt.State != ForgeQuestionState.Pending;
                    target.QuestionAnswerSummary = prompt.AnswerSummary;
                    target.SetRefresh(ForgeTranscriptRefreshKind.Question);
                    target.QuestionIsReceiptExpanded = prompt.IsReceiptExpanded;
                    target.QuestionPrompt = prompt.Questions.Count > 0 ? prompt.Questions[0].Question : target.QuestionPrompt;
                }
            }
        }

        if (prompt.State != ForgeQuestionState.Pending)
        {
            ClearQueuedQuestion(prompt);
        }
    }

    private static string FormatApprovalArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        string text;
        try
        {
            using var document = JsonDocument.Parse(json);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                document.WriteTo(writer);
            }

            text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            text = json;
        }

        const int maxChars = 200_000;
        return text.Length <= maxChars ? text : text[..maxChars] + "…";
    }

    private static bool IsLongApprovalArguments(string text)
    {
        if (text.Length > 1_500)
        {
            return true;
        }

        var lines = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && ++lines > 24)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ApprovalActionIs(string argumentsJson, string action)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("action", out var value) &&
                   value.ValueKind == JsonValueKind.String &&
                   string.Equals(value.GetString()?.Trim(), action, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ReadApprovalScriptHead(string? fileAppPath, string workingDirectory)
    {
        if (string.IsNullOrEmpty(fileAppPath))
        {
            return string.Empty;
        }

        const int previewLines = 60;
        const int previewChars = 6_000;
        try
        {
            var path = Path.GetFullPath(fileAppPath, workingDirectory);
            var lines = File.ReadLines(path).Take(previewLines + 1).ToList();
            var text = string.Join('\n', lines.Take(previewLines));
            if (text.Length > previewChars)
            {
                return text[..previewChars] + "\n…";
            }

            return lines.Count > previewLines ? text + "\n…" : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ForgeLog.Warn("transcript.approval_script", $"无法读取待审批脚本 '{fileAppPath}': {ex.Message}", ex);
            return string.Empty;
        }
    }

    private string? ApprovalSessionTitleFor(string sessionId)
    {
        if (_activeLiveSession is { } active && string.Equals(active.Id, sessionId, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(active.Title) ? active.Id : active.Title;
        }

        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                return string.IsNullOrWhiteSpace(_liveSessions[i].Title) ? _liveSessions[i].Id : _liveSessions[i].Title;
            }
        }

        return string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
    }

    private void HandleLiveApprovalRequest(string sessionId, ApprovalRequest req, string approvalId)
    {
        if (_activeLiveSession?.Id != sessionId &&
            _liveTurn?.SessionId != sessionId &&
            IsFloatingConversationTab(sessionId) &&
            EnterFloatingTranscriptSession(sessionId))
        {
            try
            {
                HandleLiveApprovalRequest(sessionId, req, approvalId);
            }
            finally
            {
                ExitFloatingTranscriptSession();
                InvalidateFloatingConversationWindow(sessionId);
            }

            return;
        }

        if (_activeLiveSession?.Id != sessionId && _liveTurn?.SessionId != sessionId)
        {
            if (_sessionUiStates.ContainsKey(sessionId))
            {
                _queuedApprovals[approvalId] = new QueuedApproval(sessionId, req);
                NotifyApprovalRequestOnce(sessionId, req, approvalId);
            }
            else
            {
                _backend?.ResolveApproval(approvalId, allow: false);
            }

            return;
        }

        NotifyApprovalRequestOnce(sessionId, req, approvalId);
        ShowLiveApprovalRequestCore(sessionId, req, approvalId);
    }

    private void ShowLiveApprovalRequestCore(string sessionId, ApprovalRequest req, string approvalId)
    {
        NotifyApprovalRequestOnce(sessionId, req, approvalId);
        var formattedArguments = FormatApprovalArguments(req.ArgumentsJson);
        var offeredDirectories = req.Source != ToolCallSource.ProviderOwned && req.Scope == ToolCallScope.OutsideWorkspace
            ? ForgeOutsideDirectoryGrants.Offer(req)
            : null;
        var isDelete = string.Equals(req.ToolName, ExtensionToolNames.Extension, StringComparison.Ordinal) &&
                       ApprovalActionIs(req.ArgumentsJson, "delete");
        const string pluginPrefix = "plugin-command:";
        var isPluginCommand = req.ToolName.StartsWith(pluginPrefix, StringComparison.Ordinal);
        var fileAppPath = string.Equals(req.ToolName, "shell", StringComparison.Ordinal)
            ? FileApps.PathOf(ShellReach.CommandOf(req.ArgumentsJson))
            : null;
        var title = isDelete
            ? Loc.Instance["extensions.tool.deleteTitle"]
            : isPluginCommand
                ? Loc.Instance["extensions.tool.commandTitle"]
                : Loc.Instance["extensions.tool.title"];
        var note = isDelete
            ? Loc.Instance["extensions.tool.deleteNote"]
            : isPluginCommand
                ? Loc.Instance["extensions.tool.commandNote"]
                : fileAppPath is not null
                    ? Loc.Instance["extensions.tool.fileAppNote"]
                    : string.Empty;
        var scriptText = ReadApprovalScriptHead(fileAppPath, req.WorkingDirectory);
        var argumentsLong = IsLongApprovalArguments(formattedArguments);
        var titleKey = isDelete
            ? "extensions.tool.deleteTitle"
            : isPluginCommand
                ? "extensions.tool.commandTitle"
                : "extensions.tool.title";
        var noteKey = isDelete
            ? "extensions.tool.deleteNote"
            : isPluginCommand
                ? "extensions.tool.commandNote"
                : fileAppPath is not null
                    ? "extensions.tool.fileAppNote"
                    : null;
        var sideEffectKey = req.SideEffect switch
        {
            ToolSideEffect.ReadOnly => "extensions.sideEffect.readOnly",
            ToolSideEffect.Write => "extensions.sideEffect.write",
            ToolSideEffect.Execute => "extensions.sideEffect.execute",
            _ => null,
        };
        var sideEffectText = sideEffectKey is not null
            ? Loc.Instance[sideEffectKey]
            : req.Scope.ToString();
        var row = new ForgeTranscriptItem
        {
            Id = "live_apr_" + approvalId,
            Kind = ForgeTranscriptRowKind.ApprovalCard,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            ApprovalTitle = title,
            ApprovalToolName = req.ToolName,
            ApprovalWorkingDirectory = req.WorkingDirectory,
            ApprovalSideEffectText = sideEffectText,
            ApprovalCommand = formattedArguments,
            ApprovalNote = note,
            ApprovalScriptText = scriptText,
            ApprovalSessionTitle = ApprovalSessionTitleFor(sessionId),
            ApprovalRequest = req,
            ApprovalState = ForgeApprovalState.Pending,
            ApprovalCanGrantDirectory = offeredDirectories is { Count: > 0 },
            ApprovalArgumentsLong = argumentsLong,
            ApprovalDirectories = offeredDirectories,
            ApprovalCreatedAt = DateTimeOffset.UtcNow,
            ApprovalIsCollapsed = argumentsLong,
            HasRailAbove = true,
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.Approval, new ForgeApprovalRefresh(titleKey, noteKey, sideEffectKey, req.Scope.ToString()));

        var owner = ResolveSubAgentOwner(req.AgentId);
        var turn = owner is not null ? owner.Turn : _liveTurn;
        if (owner is not null && (turn is null || turn.Finalized))
        {
            EnsureChildTurn(owner);
            turn = owner.Turn;
        }

        if (turn is not null && !turn.Finalized)
        {
            // The approval card belongs beside the pending tool call, not at the tail after unrelated rows.
            AddTurnRow(turn, row);
        }
        else if (owner is not null)
        {
            owner.Items.Add(row);
            owner.Rows.Add(1);
        }
        else
        {
            _transcriptItems.Add(row);
            _transcriptRows.Add(1);
        }

        _approvalRecords[approvalId] = new ForgeApprovalRecord(approvalId, row, req, owner);
        _statusMessage = Loc.Instance.Format("session.approvalWaiting", req.ToolName);
    }

    private void MarkAwaitingApprovalStepRunning(ApprovalRequest request, ForgeLiveSubAgent? owner)
    {
        MarkIn(owner is not null ? owner.Turn : _liveTurn);

        void MarkIn(ForgeLiveTurnState? turn)
        {
            if (turn is null)
            {
                return;
            }

            for (var s = 0; s < turn.AllSteps.Count; s++)
            {
                var step = turn.AllSteps[s];
                if (string.Equals(step.Item.Title, request.ToolName, StringComparison.Ordinal) &&
                    step.Item.IsAwaitingApproval)
                {
                    step.Item.IsAwaitingApproval = false;
                    step.Item.DurationText = SessionStrings.SubagentRunning;
                    step.Item.TextState = ForgeStepTextState.Running;
                    RefreshLiveStage(turn, force: true);
                    return;
                }
            }
        }
    }

    private void HandleLiveApprovalDecision(int rowIndex, bool allow, bool grantDirectory = false) =>
        HandleLiveApprovalDecisionCore(null, rowIndex, allow, grantDirectory);

    private void HandleSubAgentApprovalDecision(int rowIndex, bool allow, bool grantDirectory = false)
    {
        if (GetTargetSubAgent() is { } sub)
        {
            HandleLiveApprovalDecisionCore(sub, rowIndex, allow, grantDirectory);
        }
    }

    private void HandleLiveApprovalDecisionCore(ForgeLiveSubAgent? owner, int rowIndex, bool allow, bool grantDirectory)
    {
        ForgeTranscriptItem? row = null;
        if (owner is not null)
        {
            if (rowIndex >= 0 && rowIndex < owner.Items.Count)
            {
                row = owner.Items[rowIndex];
            }
        }
        else if (rowIndex >= 0 && rowIndex < _transcriptItems.Count && _transcriptItems.IsRealRow(rowIndex))
        {
            row = _transcriptItems[rowIndex];
        }

        if (row is null || row.Kind != ForgeTranscriptRowKind.ApprovalCard)
        {
            return;
        }

        string? approvalId = null;
        foreach (var kv in _approvalRecords)
        {
            if (ReferenceEquals(kv.Value.Owner, owner) && ReferenceEquals(kv.Value.Row, row))
            {
                approvalId = kv.Key;
                break;
            }
        }

        if (approvalId is null)
        {
            // Rows without a live backend waiter just record the decision.
            if (row.ApprovalState == ForgeApprovalState.Pending)
            {
                row.ApprovalState = allow ? ForgeApprovalState.Approved : ForgeApprovalState.Rejected;
                row.ApprovalRequest = null;
                _statusMessage = allow ? Loc.Instance["session.approvalCommandAllowed"] : Loc.Instance["session.approvalCommandDenied"];
            }

            return;
        }

        if (row.ApprovalState != ForgeApprovalState.Pending)
        {
            return;
        }

        row.ApprovalState = allow ? ForgeApprovalState.Approved : ForgeApprovalState.Rejected;
        _approvalRecords.Remove(approvalId);
        _backend?.ResolveApproval(approvalId, allow, grantDirectory);
        var req = row.ApprovalRequest;
        row.ApprovalRequest = null;
        if (allow && req is not null)
        {
            MarkAwaitingApprovalStepRunning(req, owner);
        }

        _statusMessage = allow
            ? grantDirectory ? Loc.Instance["session.approvalToolAllowedDirs"] : Loc.Instance["session.approvalToolAllowed"]
            : Loc.Instance["session.approvalToolDenied"];
    }

    [Command]
    private void SubAgentApproveRow(int rowIndex) => HandleSubAgentApprovalDecision(rowIndex, allow: true);

    [Command]
    private void SubAgentRejectRow(int rowIndex) => HandleSubAgentApprovalDecision(rowIndex, allow: false);

    [Command]
    private void SubAgentApproveGrantDirectoryRow(int rowIndex) =>
        HandleSubAgentApprovalDecision(rowIndex, allow: true, grantDirectory: true);

    [Command]
    private void SubAgentToggleApprovalArguments(int rowIndex)
    {
        if (GetTargetSubAgent() is { } sub && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            var item = sub.Items[rowIndex];
            if (item.Kind == ForgeTranscriptRowKind.ApprovalCard && item.ApprovalArgumentsLong)
            {
                item.ApprovalIsCollapsed = !item.ApprovalIsCollapsed;
            }
        }
    }

    private ForgeTranscriptItem? _standaloneCompactionRow;
    private readonly StringBuilder _standaloneCompactionBuffer = new();
    private long _lastStandaloneCompactionTick;

    private ForgeTranscriptItem CreateStandaloneCompactionRow()
    {
        var row = new ForgeTranscriptItem
        {
            Id = "live_comp_standalone_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.CompactionDivider,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            CompactionKind = ForgeCompactionKind.Running,
            CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Running),
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction);
        _standaloneCompactionRow = row;
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
        _standaloneCompactionBuffer.Clear();
        _lastStandaloneCompactionTick = 0;
        return row;
    }

    private ForgeTranscriptItem EnsureStandaloneCompactionRow()
    {
        if (_standaloneCompactionRow is { } existing)
        {
            return existing;
        }

        if (FindRunningCompactionRowCore(_transcriptItems) is { } running)
        {
            // A session reopened while a compaction runs already carries its Running row; adopt it instead of adding a
            // second card.
            _standaloneCompactionRow = running;
            _standaloneCompactionBuffer.Clear();
            _lastStandaloneCompactionTick = 0;
            return running;
        }

        return CreateStandaloneCompactionRow();
    }

    private void HandleStandaloneCompactionDelta(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var row = EnsureStandaloneCompactionRow();
        _standaloneCompactionBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - _lastStandaloneCompactionTick < 80 && row.CompactionStreamingText.Length > 0)
        {
            return;
        }

        _lastStandaloneCompactionTick = nowTick;
        row.CompactionStreamingText = _standaloneCompactionBuffer.ToString();
    }

    private void HandleStandaloneCompactionEvent(AgentEvent ev)
    {
        switch (ev)
        {
            case AgentCompactionStarted:
                EnsureStandaloneCompactionRow();
                break;
            case AgentCompactionDelta delta:
                HandleStandaloneCompactionDelta(delta.Text);
                break;
            case AgentCompactionEnded ended:
                {
                    var row = EnsureStandaloneCompactionRow();
                    PrepareCompactionRowForCompletion(row);
                    row.CompactionKind = ForgeCompactionKind.Divider;
                    row.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Divider);
                    row.CompactionSummary = ended.Text;
                    row.CompactionKeepSeq = ended.KeepSeq;
                    row.CompactionUsageText = FormatCompactionUsage(ended.Usage);
                    row.Text = ended.Text;
                    var endedUsage = ended.Usage;
                    row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(endedUsage, null, ended.Text));
                    _standaloneCompactionRow = null;
                    _standaloneCompactionBuffer.Clear();
                    NormalizeMainCompactionBoundary();
                    _statusMessage = Loc.Instance["turn.compactionCompleted"];
                    break;
                }
            case AgentCompactionFailed failed:
                {
                    var interrupted = string.Equals(failed.ErrorType, CompactionErrors.Interrupted, StringComparison.Ordinal);
                    CompleteStandaloneCompaction(
                        interrupted ? ForgeCompactionKind.Interrupted : ForgeCompactionKind.Failed,
                        failed.Error,
                        failed.Usage);
                    break;
                }
            case AgentCompactionInterrupted:
                CompleteStandaloneCompaction(ForgeCompactionKind.Interrupted, string.Empty, null);
                break;
        }
    }

    private void CompleteStandaloneCompaction(ForgeCompactionKind kind, string error, TokenUsage? usage)
    {
        var row = EnsureStandaloneCompactionRow();
        PrepareCompactionRowForCompletion(row);
        row.CompactionKind = kind;
        row.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(kind);
        row.CompactionError = kind == ForgeCompactionKind.Interrupted && string.IsNullOrWhiteSpace(error)
            ? CompactionStrings.CompactionManualInterrupted
            : error;
        row.CompactionUsageText = FormatCompactionUsage(usage);
        row.Text = row.CompactionError;
        var rawError = error;
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(usage, rawError, row.CompactionSummary));
        _standaloneCompactionRow = null;
        _standaloneCompactionBuffer.Clear();
        _statusMessage = error;
    }

    private void AppendMainTranscriptNotice(string text, bool isError)
    {
        var row = new ForgeTranscriptItem
        {
            Id = "live_notice_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.Notice,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Text = text,
            IsError = isError,
        };
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
    }

    private void CancelLiveTurnUi()
    {
        if (_liveTurn is { Finalized: false } turn)
        {
            turn.IsStopping = true;
            if (turn.MetaRow is not null)
            {
                turn.MetaRow.IsStopping = true;
            }

            RefreshLiveStage(turn, force: true);
        }
    }

    /// <summary>
    /// Whether the user has this session on screen: the tab group's active conversation tab is it, or a conversation tab
    /// floated out of the group shows it in a window that is in front. It reads the tabs rather than
    /// <c>_activeLiveSession</c>, and does not ask whether the main window is in front - a session on its tab is the one
    /// the user finds when they come back to the window.
    /// </summary>
    private bool IsSessionShownByActiveTab(string sessionId) =>
        IsActiveDockedTabShowing(sessionId) || IsFloatingSessionWindowForeground(sessionId);

    private bool IsActiveDockedTabShowing(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        var active = GetActiveMainTab();
        return active is { Kind: WorkbenchTabKind.Conversation } &&
            string.Equals(active.SessionId, sessionId, StringComparison.Ordinal);
    }

    /// <summary>Whether a conversation tab floated out of the group shows this session in a window that is in front.</summary>
    private bool IsFloatingSessionWindowForeground(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.Kind != WorkbenchTabKind.Conversation ||
                !string.Equals(tab.SessionId, sessionId, StringComparison.Ordinal) ||
                !_floatingMainTabIds.Contains(tab.Id))
            {
                continue;
            }

            var item = new ForgeFloatingItem(ForgeFloatingItemKind.MainTab, -1, tab.Id);
            if (_floatingItemWindows.TryGetValue(item, out var floatingWindow) &&
                ForgeNotificationWindowTracker.IsWindowForeground(floatingWindow))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the user is looking at this session right now: the window is in front and its active tab shows it, or a
    /// floated tab window showing it is in front. A session on the active tab does not count while the window sits behind
    /// another application - the user then still needs to be told the turn ended.
    /// </summary>
    private bool IsFacingSidebarSession(string sessionId) =>
        (Window is { } window && ForgeNotificationWindowTracker.IsWindowForeground(window) && IsActiveDockedTabShowing(sessionId))
        || IsFloatingSessionWindowForeground(sessionId);

    private bool HasLiveWorkForSidebarSession(string sessionId)
    {
        if (_backend?.HasLiveWork(sessionId) == true ||
            _backgroundTurnsRunning.ContainsKey(sessionId))
        {
            return true;
        }

        if (_composerSessionStates.TryGetValue(sessionId, out var composerState) &&
            (HasDispatchableQueuedPrompt(composerState.Queue) || composerState.RedirectPrompt is not null))
        {
            return true;
        }

        if (_activeLiveSession is null
            || !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (_composerQueuePaused == 0 && _composerHasQueuedNonInterjection)
        {
            return true;
        }

        for (var i = 0; i < _liveBackgroundJobs.Count; i++)
        {
            if (_liveBackgroundJobs[i].IsRunning)
            {
                return true;
            }
        }

        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (!sub.OutcomeUnknown && sub.Status is SubAgentStatus.Queued or SubAgentStatus.Running)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a parked session's composer queue holds a prompt that will really be dispatched: a paused queue, or one
    /// holding only interjections, waits for the user without running anything, so it is not live work - and holding the
    /// announcement for it would keep a finished round from ever being announced.
    /// </summary>
    private static bool HasDispatchableQueuedPrompt(CachedComposerQueue? queue)
    {
        if (queue is not { Paused: 0, Entries.Count: > 0 })
        {
            return false;
        }

        for (var i = 0; i < queue.Entries.Count; i++)
        {
            if (!queue.Entries[i].IsInterjection)
            {
                return true;
            }
        }

        return false;
    }

    private void TryAnnouncePendingTurnDone(string? sessionId) =>
        _turnDone.TryAnnounce(sessionId ?? string.Empty);

    private void NotifyTurnDone(string sessionId, string sessionTitle) =>
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Success,
            new LocText("notifications.title.turnDone"),
            new LocText("notifications.body.turnDone", [sessionTitle]),
            "turn-done:" + sessionId,
            sound: true);

    private void NotifyApprovalRequestOnce(string sessionId, ApprovalRequest req, string approvalId)
    {
        if (string.IsNullOrEmpty(approvalId) ||
            !RememberNotifiedRequest(_notifiedApprovalRequestIds, _notifiedApprovalOrder, approvalId))
        {
            return;
        }

        var sessionTitle = ApprovalSessionTitleFor(sessionId) ?? sessionId;
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Warning,
            new LocText("notifications.title.approval"),
            new LocText("notifications.body.approval", [sessionTitle, req.ToolName]),
            "approval:" + approvalId,
            sound: true);
    }

    private void NotifyQuestionRequestOnce(string sessionId, UserQuestionRequest request, string requestId)
    {
        if (string.IsNullOrEmpty(requestId) ||
            !RememberNotifiedRequest(_notifiedQuestionRequestIds, _notifiedQuestionOrder, requestId))
        {
            return;
        }

        var sessionTitle = ApprovalSessionTitleFor(sessionId) ?? sessionId;
        var question = request.Questions.Count > 0 ? request.Questions[0].Question : string.Empty;
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Warning,
            new LocText("questions.notify.title"),
            new LocText("questions.notify.body", [sessionTitle, question]),
            "question:" + requestId,
            sound: true);
    }

    private static bool RememberNotifiedRequest(HashSet<string> ids, Queue<string> order, string id)
    {
        if (!ids.Add(id))
        {
            return false;
        }

        order.Enqueue(id);
        while (ids.Count > MaxNotifiedRequestIds)
        {
            ids.Remove(order.Dequeue());
        }

        return true;
    }

    private void MarkSidebarSessionUnread(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        _clearedUnreadIds.Remove(sessionId);
        _locallyUnreadIds.Add(sessionId);
        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                _liveSessions[i] = _liveSessions[i] with { Unread = true };
                break;
            }
        }

        for (var i = 0; i < _sessions.Count; i++)
        {
            if (string.Equals(_sessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                _sessions[i].HasUnread = true;
                break;
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            if (string.Equals(_regularChats[i].Id, sessionId, StringComparison.Ordinal))
            {
                _regularChats[i].HasUnread = true;
                break;
            }
        }

        foreach (var node in _sidebarNodesByKey.Values)
        {
            if (node.Kind == SidebarNodeKind.Session && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal))
            {
                node.IsUnread = true;
            }
        }

        if (_activeLiveSession is { } active && string.Equals(active.Id, sessionId, StringComparison.Ordinal))
        {
            _activeLiveSession = active with { Unread = true };
        }

        if (_backend is not { } backend)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await backend.SetSessionUnreadAsync(sessionId, true).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"unread state of '{sessionId}' could not be persisted: {exception.Message}");
            }
        });
    }

    private void ClearLiveSessionTranscriptState()
    {
        _liveTurn = null;
        _earlyChildDeltas.Clear();
        TrimSubAgentsForCache(_liveSubAgentList);
        _liveSubAgentsById.Clear();
        _orphanChildFinishes.Clear();
        _liveSubAgentList.Clear();
        _subAgentUsagePopup = null;
        for (var i = _bottomTabs.Count - 1; i >= 0; i--)
        {
            var tab = _bottomTabs[i];
            if (tab.Kind == WorkbenchTabKind.Conversation && tab.Id.StartsWith("btab_sub_", StringComparison.Ordinal))
            {
                RemoveBottomTabAt(i, selectNeighbour: true);
            }
        }

        _backgroundJobRows.Clear();
        PreservePendingQuestionBindings();
        _questionBindings.Clear();
        _approvalRecords.Clear();
        _liveHasOlderMessages = false;
        _liveLoadingOlderMessages = false;
        _liveOlderLoadFailed = false;
        _liveHistoryPagesLoaded = 0;
        _liveOldestSeq = 0;
        _liveTurnsBefore = 0;
        _liveSessionMetrics = null;
        _lastLiveUserMessageAt = null;
        _isRunning = false;
        _standaloneCompactionRow = null;
        _standaloneCompactionBuffer.Clear();
    }

    [Command]
    private void LoadOlderMessages() => LoadOlderLiveMessages();

    [Command]
    private void ToggleNarration(int index)
    {
        if (_transcriptItems.IsRealRow(index))
        {
            var item = _transcriptItems[index];
            if (item.Kind == ForgeTranscriptRowKind.AssistantResponse)
            {
                item.IsNarrationExpanded = !item.IsNarrationExpanded;
            }
        }
    }

    [Command]
    private void RetryTurn(int rowIndex)
    {
        if (_isRunning || _activeLiveSessionReadOnly || _composerCompacting ||
            _composerLocalCommandRunning || _pendingRevert is not null)
        {
            return;
        }

        for (var i = Math.Min(rowIndex - 1, _transcriptItems.Count - 1); i >= 0; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.UserMessage)
            {
                IReadOnlyList<ContentBlock> blocks = [];
                if (item.Attachments is { Count: > 0 } attachments)
                {
                    var needsReload = false;
                    for (var a = 0; a < attachments.Count; a++)
                    {
                        if (attachments[a].SourceBlock is null && attachments[a].MessageSeq > 0)
                        {
                            needsReload = true;
                            break;
                        }
                    }

                    if (needsReload && _backend is { } retryBackend && _activeLiveSession is { } retrySession)
                    {
                        var snapshotAttachments = attachments;
                        var text = item.Text;
                        var mentions = item.MentionBlocks ?? [];
                        var sessionId = retrySession.Id;
                        _ = Task.Run(async () =>
                        {
                            var resolved = await LoadAttachmentBlocksAsync(retryBackend, sessionId, snapshotAttachments).ConfigureAwait(false);
                            EnqueueUiUpdate(() =>
                            {
                                if (_isRunning || _activeLiveSessionReadOnly || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                                {
                                    return;
                                }

                                StartComposerPrompt(new ComposerPromptState(
                                    text,
                                    resolved,
                                    mentions,
                                    ForgeOrchestrationChoice.Auto,
                                    null,
                                    null,
                                    null,
                                    null));
                            });
                        });
                        return;
                    }

                    var list = new List<ContentBlock>(attachments.Count);
                    for (var a = 0; a < attachments.Count; a++)
                    {
                        if (attachments[a].SourceBlock is { } block)
                        {
                            list.Add(block);
                        }
                    }

                    blocks = list;
                }

                StartComposerPrompt(new ComposerPromptState(
                    item.Text,
                    blocks,
                    item.MentionBlocks ?? [],
                    ForgeOrchestrationChoice.Auto,
                    null,
                    null,
                    null,
                    null));
                return;
            }
        }
    }

    [Command]
    private void ResumeTurn(int rowIndex)
    {
        if (_isRunning || _activeLiveSessionReadOnly || _composerCompacting ||
            _composerLocalCommandRunning || _pendingRevert is not null)
        {
            return;
        }

        SendLivePrompt(Loc.Instance["git.button.continue"]);
    }

    [Command]
    private void RevertUserRow(int index) => BeginRevertToUserRow(index);

    [Command]
    private void OpenNoticeTarget(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            OpenTranscriptNoticeTarget(_transcriptItems[rowIndex]);
        }
    }

    private void OpenTranscriptNoticeTarget(ForgeTranscriptItem item)
    {
        var targetId = item.NoticeTargetId;
        if (string.IsNullOrEmpty(targetId))
        {
            return;
        }

        if (item.NoticeTargetIsSubAgent)
        {
            for (var i = 0; i < _liveSubAgentList.Count; i++)
            {
                var sub = _liveSubAgentList[i];
                if (!string.Equals(sub.ChildSessionId, targetId, StringComparison.Ordinal) &&
                    !string.Equals(sub.AgentId, targetId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!sub.IsInFlight)
                {
                    sub.IsReadOnly = true;
                }

                EnsureSubAgentHistoryLoaded(sub);
                OpenSubAgentTab(sub, reveal: true);
                return;
            }

            return;
        }

        RevealBackgroundJobPanel(targetId);
    }

    [Command]
    private void CancelBackgroundJob(string jobId) => CancelBackgroundJob(owner: null, jobId);

    [Command]
    private void SubAgentCancelBackgroundJob(string jobId) => CancelBackgroundJob(GetTargetSubAgent(), jobId);

    private void CancelBackgroundJob(ForgeLiveSubAgent? owner, string jobId)
    {
        var sessionId = owner?.ParentSessionId ?? _activeLiveSession?.Id;
        if (_backend is null || string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(jobId))
        {
            return;
        }

        var job = FindLiveBackgroundJob(jobId);
        if (job is not null && !job.IsRunning)
        {
            return;
        }

        // Old SessionWorkspace.CancelBackgroundJob only asks the runtime; the Cancelled state lands through the
        // AgentBackgroundJobFinished event like any other listener of the job.
        var outcome = _backend.CancelBackgroundJob(sessionId, jobId);
        _statusMessage = outcome switch
        {
            BackgroundJobCancelOutcome.Cancelled => Loc.Instance["session.backgroundJobs.cancelOutcomeCancelled"],
            BackgroundJobCancelOutcome.Finished => Loc.Instance["session.backgroundJobs.cancelOutcomeFinished"],
            _ => Loc.Instance["session.backgroundJobs.cancelOutcomeNotFound"],
        };
    }

    private void RestorePromptDraftToComposer(ForgeTranscriptItem item)
    {
        var restoreVersion = ++_composerDraftRestoreVersion;
        _composerRestoringDraft = true;
        try
        {
            DisposeAttachmentThumbnails(_attachments);
            _attachments.Clear();
            _attachmentError = null;
            RefreshComposerAttachmentGate();
            ClearComposerDraftCompletely();
            if (!string.IsNullOrEmpty(item.Text))
            {
                SetComposerEditorText(item.Text, item.Text.Length, item.Text.Length);
            }

            if (item.Attachments is { Count: > 0 } attachments)
            {
                var needsReload = false;
                for (var i = 0; i < attachments.Count; i++)
                {
                    if (attachments[i].SourceBlock is null && attachments[i].MessageSeq > 0)
                    {
                        needsReload = true;
                        break;
                    }
                }

                if (needsReload && _backend is { } restoreBackend && _activeLiveSession is { } restoreSession)
                {
                    var sessionId = restoreSession.Id;
                    var snapshotAttachments = attachments;
                    var expectedText = item.Text;
                    _ = Task.Run(async () =>
                    {
                        var blocks = new List<ContentBlock>(snapshotAttachments.Count);
                        var imageViews = new List<ForgeComposerAttachment>(snapshotAttachments.Count);
                        Dictionary<long, ChatMessage>? cache = null;
                        for (var i = 0; i < snapshotAttachments.Count; i++)
                        {
                            var attachment = snapshotAttachments[i];
                            var block = attachment.SourceBlock;
                            if (block is null && attachment.MessageSeq > 0)
                            {
                                cache ??= new Dictionary<long, ChatMessage>();
                                if (!cache.TryGetValue(attachment.MessageSeq, out var message))
                                {
                                    var stored = await restoreBackend.ReadMessageAsync(sessionId, attachment.MessageSeq).ConfigureAwait(false);
                                    if (stored is not null)
                                    {
                                        message = stored.Message;
                                        cache[attachment.MessageSeq] = message;
                                    }
                                }

                                block = FindAttachmentBlock(message, attachment.BlockIndex, attachment.ToolCallId);
                            }

                            if (block is null)
                            {
                                continue;
                            }

                            blocks.Add(block);
                            if (attachment.IsImage && block is ImageBlock imageBlock)
                            {
                                CushtyUI.Imaging.ImageSource? thumb = null;
                                try
                                {
                                    if (!string.IsNullOrEmpty(attachment.LocalPath) && File.Exists(attachment.LocalPath))
                                    {
                                        thumb = CushtyUI.Imaging.ImageSource.Load(attachment.LocalPath);
                                    }
                                    else if (!string.IsNullOrEmpty(imageBlock.Data))
                                    {
                                        thumb = CushtyUI.Imaging.ImageSource.FromEncoded(Convert.FromBase64String(imageBlock.Data));
                                    }
                                }
                                catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException)
                                {
                                    thumb = null;
                                }

                                imageViews.Add(new ForgeComposerAttachment(
                                    attachment.Id,
                                    attachment.Name,
                                    Loc.Instance["session.attachments.kind.image"],
                                    ForgeIcons.Image,
                                    IsImage: true,
                                    Thumbnail: thumb,
                                    Caption: attachment.MetaText,
                                    Tooltip: attachment.Name,
                                    Block: block,
                                    MediaType: attachment.MediaType));
                            }
                        }

                        EnqueueUiUpdate(() =>
                        {
                            if (restoreVersion != _composerDraftRestoreVersion
                                || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal)
                                || !string.Equals(_composerEditor.Value, expectedText, StringComparison.Ordinal)
                                || _attachments.Count > 0)
                            {
                                DisposeAttachmentThumbnails(imageViews);
                                return;
                            }

                            var wasRestoring = _composerRestoringDraft;
                            _composerRestoringDraft = true;
                            try
                            {
                                RestoreComposerAttachments(blocks, imageViews);
                            }
                            finally
                            {
                                _composerRestoringDraft = wasRestoring;
                            }
                        });
                    });
                }
                else
                {
                    var blocks = new List<ContentBlock>(attachments.Count);
                    var imageViews = new List<ForgeComposerAttachment>(attachments.Count);
                    for (var i = 0; i < attachments.Count; i++)
                    {
                        var attachment = attachments[i];
                        if (attachment.SourceBlock is not { } block)
                        {
                            continue;
                        }

                        blocks.Add(block);
                        if (attachment.IsImage)
                        {
                            imageViews.Add(new ForgeComposerAttachment(
                                attachment.Id,
                                attachment.Name,
                                Loc.Instance["session.attachments.kind.image"],
                                ForgeIcons.Image,
                                IsImage: true,
                                Thumbnail: attachment.CreateThumbnailCopy(),
                                Caption: attachment.MetaText,
                                Tooltip: attachment.Name,
                                Block: block,
                                MediaType: attachment.MediaType));
                        }
                    }

                    RestoreComposerAttachments(blocks, imageViews);
                }
            }

            if (item.MentionBlocks is { Count: > 0 } mentions && !string.IsNullOrEmpty(item.Text))
            {
                _composerPickedMentions.Clear();
                var restored = ForgeComposerMentionsAndTokens.RestoreFromBlocks(mentions, item.Text, 0);
                for (var i = 0; i < restored.Count; i++)
                {
                    if (ForgeComposerMentionsAndTokens.IsValid(
                            new ForgeComposerMentionsAndTokens.PickedMentionLike(
                                restored[i].Start,
                                restored[i].End,
                                restored[i].Token),
                            item.Text))
                    {
                        _composerPickedMentions.Add(restored[i]);
                    }
                }

                _composerPickedMentions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }

            UpdateComposerSuggestionsCore();
        }
        finally
        {
            _composerRestoringDraft = false;
        }

        Focus(ComposerEditorId);
        ScheduleComposerDraftSave();
    }

    private void BeginForkFromUserRow(int index)
    {
        if (_backend is null || _activeLiveSession is not { } session || _forkOperationRunning ||
            _revertOperationRunning || _revertCommitStarting ||
            index < 0 || !_transcriptItems.IsRealRow(index))
        {
            return;
        }

        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = Loc.Instance["workbench.status.readOnlySession"];
            return;
        }

        if (_pendingRevert is not null)
        {
            _statusMessage = Loc.Instance["session.message.forkPendingRevert"];
            return;
        }

        if (_isRunning || _backgroundTurnsRunning.ContainsKey(session.Id) ||
            _composerCompacting || _composerLocalCommandRunning || _composerRedirectPrompt is not null ||
            (_backend.HasActiveTurn(session.Id) || _backend.HasLiveWork(session.Id)))
        {
            _statusMessage = Loc.Instance["session.localCommandBusy"];
            return;
        }

        var item = _transcriptItems[index];
        if (item.Kind != ForgeTranscriptRowKind.UserMessage || item.Seq <= 0)
        {
            _statusMessage = Loc.Instance["session.message.forkNotPersisted"];
            return;
        }

        if (!string.IsNullOrEmpty(session.ParentSessionId))
        {
            _statusMessage = Loc.Instance["session.message.forkSubagentUnsupported"];
            return;
        }

        var boundarySeq = item.Seq;
        var title = BuildForkTitle(session.Title);
        _statusMessage = Loc.Instance["session.message.forkCreating"];
        _forkOperationRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend.ForkSessionAsync(session, boundarySeq, title).ConfigureAwait(false);
                var snapshots = await _backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _forkOperationRunning = false;
                    TryExitDeferredFloatingSwap();
                    RebuildLiveProjectAndSessionLists(snapshots, created);
                    EnsureSessionTab(created, activate: true);
                    UpdatePrimaryTabTitle(created.Title);
                    LoadLiveSessionCore(created, () => RestorePromptDraftToComposer(item));
                    _statusMessage = Loc.Instance.Format("session.message.forkCreated", created.Title);
                    FlushPendingSessionMessages(session.Id);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _forkOperationRunning = false;
                    TryExitDeferredFloatingSwap();
                    _statusMessage = Loc.Instance.Format("session.message.forkCreateFailed", ex.Message);
                    FlushPendingSessionMessages(session.Id);
                });
            }
        });
    }

    private static string BuildForkTitle(string? title)
    {
        var value = string.IsNullOrWhiteSpace(title) ? Loc.Instance["session.message.untitled"] : title.Trim();
        const string marker = " (fork #";
        var at = value.LastIndexOf(marker, StringComparison.Ordinal);
        if (at >= 0 && value.EndsWith(')'))
        {
            var digits = value[(at + marker.Length)..^1];
            if (digits.Length > 0 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return string.Concat(value.AsSpan(0, at), marker, (number + 1).ToString(CultureInfo.InvariantCulture), ")");
            }
        }

        return value + " (fork #1)";
    }

    private void BeginRevertToUserRow(int index)
    {
        if (_backend is null || _activeLiveSession is not { } session || _revertOperationRunning ||
            _revertCommitStarting || _forkOperationRunning ||
            index < 0 || !_transcriptItems.IsRealRow(index))
        {
            return;
        }

        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = Loc.Instance["workbench.status.readOnlySession"];
            return;
        }

        var item = _transcriptItems[index];
        if (item.Kind != ForgeTranscriptRowKind.UserMessage || item.Seq <= 0)
        {
            _statusMessage = Loc.Instance["session.message.revertNotPersisted"];
            return;
        }

        if (!string.IsNullOrEmpty(session.ParentSessionId))
        {
            _statusMessage = Loc.Instance["session.message.revertSubagentUnsupported"];
            return;
        }

        // A rewind restores files and the transcript under the session's whole work: a sub-agent still running (a review
        // reading the worktree, say) has to be stopped by its own stop button first - this flow never stops one on its own.
        if (_backend.HasLiveSubAgents(session.Id) || HasRunningSubAgents(_liveSubAgentList, session.Id))
        {
            _statusMessage = Loc.Instance["session.message.revertSubagentRunning"];
            return;
        }

        var existing = _pendingRevert;
        if (existing is not null && !string.Equals(existing.SessionId, session.Id, StringComparison.Ordinal))
        {
            return;
        }

        var fromSeq = item.Seq;
        var fromTurn = item.Round;
        // A repeated rewind keeps the first rewind's draft, queue and removed tail: the backend restores the first
        // plan's original files before staging the new boundary, so Undo still returns to the state before the first
        // rewind.
        var previousDraft = existing?.PreviousDraft ?? CaptureComposerDraftBackup();
        var previousQueue = existing?.PreviousQueue ?? CaptureComposerQueueBackup();
        var previousQueuePaused = existing?.PreviousQueuePaused ?? _composerQueuePaused;
        var previousSessionTurnCount = existing?.PreviousSessionTurnCount ?? _sessionTurnCount;
        var previousRedirect = _composerRedirectPrompt;
        _composerRedirectPrompt = null;
        _revertOperationRunning = true;
        _composerQueuePaused = 1;
        CancelRevertBlockingWork(session);
        _ = Task.Run(async () =>
        {
            try
            {
                await WaitForRevertIdleAsync(session.Id).ConfigureAwait(false);
                await _backend.StageRevertAsync(session.Id, fromSeq, fromTurn).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _revertOperationRunning = false;
                    if (_activeLiveSession?.Id != session.Id)
                    {
                        _composerQueuePaused = previousQueuePaused;
                        RollbackStaleStage(session.Id);
                        TryExitDeferredFloatingSwap();
                        FlushPendingSessionMessages(session.Id);
                        return;
                    }

                    var currentIndex = FindRealRowIndexByReference(item);
                    if (currentIndex < 0)
                    {
                        _composerQueuePaused = previousQueuePaused;
                        _composerRedirectPrompt = previousRedirect;
                        RollbackStaleStage(session.Id);
                        _statusMessage = Loc.Instance["session.message.revertTargetInvalid"];
                        TryExitDeferredFloatingSwap();
                        FlushPendingSessionMessages(session.Id);
                        return;
                    }

                    var pendingBase = existing is not null &&
                        _pendingRevert is { } currentPending &&
                        string.Equals(currentPending.SessionId, existing.SessionId, StringComparison.Ordinal)
                            ? currentPending
                            : existing;
                    var split = pendingBase is null
                        ? _transcriptItems.Count
                        : Math.Clamp(pendingBase.RowIndex, currentIndex, _transcriptItems.Count);
                    var removed = new List<ForgeTranscriptItem>();
                    for (var i = currentIndex; i < split; i++)
                    {
                        removed.Add(_transcriptItems[i]);
                    }

                    if (pendingBase is not null)
                    {
                        removed.AddRange(pendingBase.Removed);
                    }

                    for (var i = split; i < _transcriptItems.Count; i++)
                    {
                        removed.Add(_transcriptItems[i]);
                    }

                    RemoveMainTranscriptSuffix(currentIndex, removed);
                    var restoreIndex = _transcriptItems.Count;
                    ClearComposerQueueWithWithdrawals();
                    _composerQueuePaused = 0;
                    RebuildComposerQueueChips();
                    _pendingRevert = new ForgePendingRevert(
                        session.Id,
                        fromSeq,
                        fromTurn,
                        restoreIndex,
                        removed,
                        item.Text,
                        pendingBase?.PreviousDraft ?? previousDraft,
                        pendingBase?.PreviousQueue ?? previousQueue,
                        pendingBase?.PreviousQueuePaused ?? previousQueuePaused,
                        pendingBase?.PreviousSessionTurnCount ?? previousSessionTurnCount);
                    RestorePromptDraftToComposer(item);
                    RefreshLatestPromptFlag();
                    _statusMessage = Loc.Instance["session.message.revertedStatus"];
                    RefreshTelemetryText();
                    TryExitDeferredFloatingSwap();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _revertOperationRunning = false;
                    if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                    {
                        _composerQueuePaused = previousQueuePaused;
                        _composerRedirectPrompt = previousRedirect;
                        ScheduleComposerNextPromptIfIdle();
                        _statusMessage = Loc.Instance.Format("session.message.revertFailed", ex.Message);
                    }
                    else
                    {
                        _composerQueuePaused = 0;
                    }

                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Error,
                        new LocText("session.message.revertFailedTitle"),
                        LocText.Literal(ex.Message),
                        "revert-failed:" + session.Id);
                    TryExitDeferredFloatingSwap();
                    FlushPendingSessionMessages(session.Id);
                });
            }
        });
    }

    private int FindRealRowIndexByReference(ForgeTranscriptItem target)
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (_transcriptItems.IsRealRow(i) && ReferenceEquals(_transcriptItems[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsRevertWorkRunningOnUiThread(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        var isActive = string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal);
        if (isActive && (_isRunning || _composerCompacting || _composerLocalCommandRunning))
        {
            return true;
        }

        if (_backgroundTurnsRunning.ContainsKey(sessionId))
        {
            return true;
        }

        if (_backend is { } backend && (backend.HasActiveTurn(sessionId) || backend.HasLiveWork(sessionId)))
        {
            return true;
        }

        if (isActive && HasRunningSubAgents(_liveSubAgentList, sessionId))
        {
            return true;
        }

        // A parked session's SubAgents rows are frozen (its events are buffered, not applied); a live child is already
        // covered by the backend reading above.
        return _sessionUiStates.TryGetValue(sessionId, out var state) && state.IsRunning;
    }

    private void CancelRevertBlockingWork(SessionInfo session)
    {
        var sessionId = session.Id;
        if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
        {
            CancelComposerAuxiliaryActivities();
            if (_isRunning)
            {
                CancelLiveTurnUi();
            }
        }

        if (_backend is not { } backend)
        {
            return;
        }

        backend.CancelActiveTurn(sessionId);
        var jobs = backend.LoadBackgroundJobSnapshots(sessionId);
        for (var i = 0; i < jobs.Count; i++)
        {
            if (jobs[i].State == BackgroundJobState.Running)
            {
                backend.CancelBackgroundJob(sessionId, jobs[i].Id);
            }
        }
    }

    private async Task WaitForRevertIdleAsync(string sessionId)
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            var wait = await RunOnUiThreadAsync<Task?>(
                () => IsRevertWorkRunningOnUiThread(sessionId) ? SessionIdleWaiter(sessionId).Task : null)
                .ConfigureAwait(false);
            if (wait is null)
            {
                return;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
            {
                throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
            }

            try
            {
                await wait.WaitAsync(TimeSpan.FromMilliseconds(remaining)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException(Loc.Instance["session.localCommandBusy"]);
            }
        }
    }

    private void RollbackStaleStage(string sessionId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _backend!.UndoRevertAsync(sessionId).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("revert", $"stale staged rewind of '{sessionId}' could not be rolled back: {ex.Message}", ex);
            }
        });
    }

    private void RemoveMainTranscriptSuffix(int index, List<ForgeTranscriptItem> removed)
    {
        if (index < 0 || index > _transcriptItems.Count)
        {
            return;
        }

        var removedSet = new HashSet<ForgeTranscriptItem>(removed, ReferenceEqualityComparer.Instance);
        for (var i = _questionBindings.Count - 1; i >= 0; i--)
        {
            var binding = _questionBindings[i];
            if (binding.RowIndex < index)
            {
                continue;
            }

            if (binding.Prompt.State == ForgeQuestionState.Pending)
            {
                _backend?.ResolveQuestion(binding.RequestId, UserQuestionResponse.Abandoned);
            }

            _queuedQuestions.Remove(binding.RequestId);
            _questionBindings.RemoveAt(i);
        }

        foreach (var key in _queuedQuestions.Keys.ToArray())
        {
            if (string.Equals(_queuedQuestions[key].SessionId, _activeLiveSession?.Id, StringComparison.Ordinal))
            {
                _backend?.ResolveQuestion(_queuedQuestions[key].RequestId, UserQuestionResponse.Abandoned);
                _queuedQuestions.Remove(key);
            }
        }

        foreach (var key in _approvalRecords.Keys.ToArray())
        {
            if (removedSet.Contains(_approvalRecords[key].Row))
            {
                _approvalRecords.Remove(key);
            }
        }

        foreach (var key in _backgroundJobRows.Keys.ToArray())
        {
            var entry = _backgroundJobRows[key];
            if (entry.Owner is null && entry.RowIndex >= index)
            {
                _backgroundJobRows.Remove(key);
            }
        }

        if (_standaloneCompactionRow is not null && removedSet.Contains(_standaloneCompactionRow))
        {
            _standaloneCompactionRow = null;
        }

        var liveTurnRemoved = _liveTurn is { } live && live.UserRowIndex >= index;
        var count = _transcriptItems.Count - index;
        if (count > 0)
        {
            for (var i = _transcriptItems.Count - 1; i >= index; i--)
            {
                _transcriptItems.RemoveAt(i);
            }

            _transcriptRows.Remove(index, count);
            ShiftMainRowIndicesForRemove(index, count);
        }

        if (liveTurnRemoved)
        {
            _liveTurn = null;
        }

        if (_contextMenuRowIndex >= index)
        {
            _contextMenuRowIndex = -1;
        }

        NormalizeMainCompactionBoundary();
        RecomputeTurnPosition(clampSessionTurnCount: true);
        RefreshPendingQuestionSessions();
    }

    private void RecomputeTurnPosition(bool clampSessionTurnCount)
    {
        var maxRound = 0;
        DateTimeOffset? lastUserAt = null;
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (item.Round > maxRound)
            {
                maxRound = item.Round;
            }

            if (item.Kind == ForgeTranscriptRowKind.UserMessage && item.At != default)
            {
                lastUserAt = item.At;
            }
        }

        _liveTurnNumber = maxRound;
        _lastLiveUserMessageAt = lastUserAt;
        if (clampSessionTurnCount && _sessionTurnCount > maxRound)
        {
            _sessionTurnCount = maxRound;
        }
    }

    private void RefreshLatestPromptFlag()
    {
        ForgeTranscriptItem? latest = null;
        for (var i = _transcriptItems.Count - 1; i >= 0; i--)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.UserMessage && item.CanRevert)
            {
                latest = item;
                break;
            }
        }

        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.UserMessage)
            {
                item.IsLatestPrompt = ReferenceEquals(item, latest);
            }
        }
    }

    private ComposerDraftBackup CaptureComposerDraftBackup()
    {
        var text = _composerEditor.Value;
        var views = new List<ForgeComposerAttachment>(_attachments.Count);
        for (var i = 0; i < _attachments.Count; i++)
        {
            if (_attachments[i].Block is not null)
            {
                views.Add(_attachments[i]);
            }
        }

        return new ComposerDraftBackup(
            text,
            SnapshotComposerDraftAttachments(),
            views,
            SnapshotComposerDraftMentions(text),
            _composerRedirectPrompt);
    }

    private void RestoreComposerDraftBackup(ComposerDraftBackup backup)
    {
        _composerRestoringDraft = true;
        try
        {
            DisposeAttachmentThumbnails(_attachments);
            _attachments.Clear();
            _attachmentError = null;
            RefreshComposerAttachmentGate();
            ClearComposerDraftCompletely();
            if (backup.Text.Length > 0)
            {
                SetComposerEditorText(backup.Text, backup.Text.Length, backup.Text.Length);
            }

            RestoreComposerAttachments(backup.Blocks, backup.Views);
            if (backup.Mentions.Count > 0)
            {
                _composerPickedMentions.Clear();
                for (var i = 0; i < backup.Mentions.Count; i++)
                {
                    var mention = backup.Mentions[i];
                    if (ForgeComposerMentionsAndTokens.IsValid(
                            new ForgeComposerMentionsAndTokens.PickedMentionLike(
                                mention.Start,
                                mention.End,
                                mention.Token),
                            backup.Text))
                    {
                        _composerPickedMentions.Add(mention);
                    }
                }

                _composerPickedMentions.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            }

            UpdateComposerSuggestionsCore();
        }
        finally
        {
            _composerRestoringDraft = false;
        }

        _composerRedirectPrompt = backup.RedirectPrompt;
        Focus(ComposerEditorId);
        ScheduleComposerDraftSave();
    }

    private List<ComposerQueuedBackup> CaptureComposerQueueBackup()
    {
        var result = new List<ComposerQueuedBackup>(_composerQueue.Count);
        for (var i = 0; i < _composerQueue.Count; i++)
        {
            var entry = _composerQueue[i];
            if (entry.IsInterjection)
            {
                continue;
            }

            result.Add(new ComposerQueuedBackup(PromptFromQueueEntry(entry), entry.Views));
        }

        return result;
    }

    private void RestoreComposerQueueBackup(List<ComposerQueuedBackup> entries, int paused)
    {
        ClearComposerQueueWithWithdrawals();
        _composerQueuePaused = paused;
        for (var i = 0; i < entries.Count; i++)
        {
            var backup = entries[i];
            var entry = CreateComposerQueueEntry(backup.Prompt, backup.Views, isInterjection: false, handle: null);
            PersistComposerQueueInbox(entry, SessionInboxDelivery.Queue);
            _composerQueue.Add(entry);
        }

        RebuildComposerQueueChips();
        ScheduleComposerNextPromptIfIdle();
    }

    [Command]
    private void FixMermaidBlock(long blockId)
    {
        SubmitMermaidFix(_transcriptItems, blockId);
    }

    [Command]
    private void SubAgentFixMermaidBlock(long blockId)
    {
        if (GetTargetSubAgent() is { } sub)
        {
            SubmitMermaidFix(sub.Items, blockId);
        }
        else
        {
            _statusMessage = Loc.Instance["session.mermaidFix.noSession"];
        }
    }

    private string TranscriptWorkspaceRoot =>
        _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;

    private ForgeLiveSubAgent? GetTargetSubAgent() => _commandSubAgentTarget ?? GetActiveBottomSubAgent();

    private void SubmitMermaidFix(IReadOnlyList<ForgeTranscriptItem> items, long blockId)
    {
        if (!TryFindMermaidBlockSource(items, blockId, out var source))
        {
            _statusMessage = Loc.Instance["session.mermaidFix.noChart"];
            return;
        }

        var message = ForgeMermaid.BuildFixMessage(source, ForgeMermaid.DescribeFailure(source.AsSpan()));
        if (_backend is null || _activeLiveSession is not { } session || _activeLiveSessionReadOnly ||
            string.IsNullOrEmpty(session.Id) || GetComposerCurrentConfiguredModel() is not { IsConfigured: true })
        {
            AppendMermaidFixToComposer(message);
            _statusMessage = Loc.Instance["session.mermaidFix.queued"];
            return;
        }

        if (_isRunning || _composerCompacting || _composerLocalCommandRunning)
        {
            AppendMermaidFixToComposer(message);
            _statusMessage = Loc.Instance["session.mermaidFix.queuedBusy"];
            return;
        }

        _statusMessage = Loc.Instance["session.mermaidFix.sent"];
        StartComposerPrompt(new ComposerPromptState(message, [], [], ForgeOrchestrationChoice.Auto, null, null, null, null));
    }

    private void AppendMermaidFixToComposer(string message)
    {
        var existing = _composerEditor.Value;
        var next = string.IsNullOrWhiteSpace(existing) ? message : existing.TrimEnd() + "\n\n" + message;
        SetComposerEditorText(next, next.Length, next.Length);
        UpdateComposerSuggestionsCore();
        Focus(ComposerEditorId);
        ScheduleComposerDraftSave();
    }

    [Command]
    private void UndoPendingRevert()
    {
        if (_pendingRevert is { } pending)
        {
            RestorePendingRevertState(pending);
        }
    }

    private void RenderPendingRevertBanner(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        var undoCommand = wrap is null ? UndoPendingRevertCommand : wrap(UndoPendingRevertCommand);
        using (ui.Row()
            .FillWidth()
            .Pad(new Edges(ForgeMetrics.ChatTranscriptPadding, 4f, ForgeMetrics.ChatTranscriptPadding, 0f)))
        {
            using (ui.Row()
                .FillWidth()
                .Pad(new Edges(10f, 5f, 6f, 5f))
                .Gap(8f)
                .Radius(ForgeMetrics.RadiusSm)
                .Fill(p.SurfaceSubtle)
                .Border(1f, p.Border)
                .ItemsCenter())
            {
                ui.Icon(ForgeIcons.Undo).Size(12f).TextColor(p.StatusWarning).Decorative();
                ui.Text(Loc.Instance["session.message.revertedBanner"])
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextSecondary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);
                ui.ForgeButton(
                    Loc.Instance["changes.review.revertFile.confirm"],
                    undoCommand,
                    tier: ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Compact,
                    tooltip: Loc.Instance["session.message.undoRevertTooltip"]);
            }
        }
    }

    private void RestorePendingRevertState(ForgePendingRevert pending)
    {
        if (_backend is null || _revertOperationRunning || _revertCommitStarting || _forkOperationRunning)
        {
            return;
        }

        _revertOperationRunning = true;
        _composerQueuePaused = 1;
        _ = Task.Run(async () =>
        {
            try
            {
                var undone = await _backend.UndoRevertAsync(pending.SessionId).ConfigureAwait(false);
                if (!undone)
                {
                    ForgeLog.Warn("revert", $"staged rewind of '{pending.SessionId}' was already cleared before undo");
                }

                EnqueueUiUpdate(() =>
                {
                    _revertOperationRunning = false;
                    if (!ReferenceEquals(_pendingRevert, pending))
                    {
                        _composerQueuePaused = 0;
                        TryExitDeferredFloatingSwap();
                        return;
                    }

                    _pendingRevert = null;
                    if (_activeLiveSession?.Id == pending.SessionId)
                    {
                        var rowIndex = Math.Clamp(pending.RowIndex, 0, _transcriptItems.Count);
                        _transcriptItems.InsertRange(rowIndex, pending.Removed);
                        _transcriptRows.Insert(rowIndex, pending.Removed.Count);
                        ShiftMainRowIndicesForInsert(rowIndex, pending.Removed.Count);
                        NormalizeMainCompactionBoundary();
                        _sessionTurnCount = pending.PreviousSessionTurnCount;
                        RecomputeTurnPosition(clampSessionTurnCount: false);
                        RefreshLatestPromptFlag();
                        RestoreComposerDraftBackup(pending.PreviousDraft);
                        RestoreComposerQueueBackup(pending.PreviousQueue, pending.PreviousQueuePaused);
                    }

                    _statusMessage = Loc.Instance["session.message.undoRevertDone"];
                    RefreshTelemetryText();
                    SignalSessionIdle(pending.SessionId);
                    FlushPendingSessionMessages(pending.SessionId);
                    TryExitDeferredFloatingSwap();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    _revertOperationRunning = false;
                    if (string.Equals(_activeLiveSession?.Id, pending.SessionId, StringComparison.Ordinal))
                    {
                        _composerQueuePaused = 0;
                        _statusMessage = Loc.Instance.Format("session.message.undoRevertFailed", ex.Message);
                    }

                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Error,
                        new LocText("session.message.revertFailedTitle"),
                        LocText.Literal(ex.Message),
                        "revert-undo-failed:" + pending.SessionId);
                    TryExitDeferredFloatingSwap();
                });
            }
        });
    }

    private bool TryHandleUndoRevertCommand(string content)
    {
        if (!string.Equals(content, "/undo", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_pendingRevert is not { } pending || _backend is null ||
            !string.Equals(_activeLiveSession?.Id, pending.SessionId, StringComparison.Ordinal))
        {
            _statusMessage = Loc.Instance["session.message.noRevertToUndo"];
            return true;
        }

        RestorePendingRevertState(pending);
        return true;
    }

    private bool HandlePromptSelectOption(int rowIndex, int optionIndex)
    {
        if (!_transcriptItems.IsRealRow(rowIndex))
        {
            return false;
        }

        var item = _transcriptItems[rowIndex];
        if (item.Question is not { } prompt)
        {
            return false;
        }

        var binding = FindQuestionBinding(item);
        if (binding is not null)
        {
            prompt = binding.Prompt;
            prompt.SelectSingle(optionIndex);
            SyncQuestionBindingRow(binding);
        }
        else
        {
            prompt.SelectSingle(optionIndex);
        }

        item.QuestionSelectedIndex = optionIndex;
        return true;
    }

    private ForgeLiveQuestionBinding? FindQuestionBinding(ForgeTranscriptItem item)
    {
        if (item.Question is null)
        {
            return null;
        }

        for (var i = 0; i < _questionBindings.Count; i++)
        {
            if (ReferenceEquals(_questionBindings[i].Prompt, item.Question))
            {
                return _questionBindings[i];
            }
        }

        return null;
    }

    private void ApplyQuestionToggleMulti(ForgeTranscriptItem item, int optIndex)
    {
        if (item.Question is not { } prompt || optIndex < 0)
        {
            return;
        }

        var binding = FindQuestionBinding(item);
        if (binding is not null)
        {
            prompt = binding.Prompt;
            prompt.ToggleMulti(optIndex);
            SyncQuestionBindingRow(binding);
        }
        else
        {
            prompt.ToggleMulti(optIndex);
        }
    }

    [Command]
    private void QuestionToggleMulti(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        var rowIndex = packed >> 8;
        var optIndex = packed & 0xFF;
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            ApplyQuestionToggleMulti(_transcriptItems[rowIndex], optIndex);
        }
    }

    private void ApplyQuestionSelectSingle(ForgeTranscriptItem item, int optionIndex)
    {
        if (item.Question is not { } prompt || optionIndex < 0)
        {
            return;
        }

        if (FindQuestionBinding(item) is { } binding)
        {
            binding.Prompt.SelectSingle(optionIndex);
            SyncQuestionBindingRow(binding);
            item.QuestionSelectedIndex = optionIndex;
        }
        else
        {
            prompt.SelectSingle(optionIndex);
            item.QuestionSelectedIndex = optionIndex;
        }
    }

    [Command]
    private void OpenDockedQuestion()
    {
        if (FindDockedQuestionBinding(_questionBindings) is { } binding)
        {
            binding.Prompt.IsDockCollapsed = false;
            FocusDockedQuestionOption(binding.Prompt);
        }
    }

    private void FocusDockedQuestionOption(ForgeQuestionPrompt prompt)
    {
        if (_parkedSwapTarget.Length > 0 || prompt.IsDockCollapsed || prompt.Questions.Count == 0)
        {
            return;
        }

        var qIndex = Math.Clamp(prompt.ActiveQuestionIndex, 0, prompt.Questions.Count - 1);
        prompt.ResetOptionCursor(qIndex);
        if (prompt.ActiveOptionIndex >= 0)
        {
            Focus(DockedQuestionOptionId(prompt.ActiveOptionIndex));
        }
    }

    [Command]
    private void ToggleQuestionOptions(int rowIndex, int questionIndex)
    {
        if (!_transcriptItems.IsRealRow(rowIndex))
        {
            return;
        }

        var prompt = _transcriptItems[rowIndex].Question;
        if (prompt is not null && questionIndex >= 0 && questionIndex < prompt.ReceiptOptionsOpen.Length)
        {
            prompt.ReceiptOptionsOpen[questionIndex] = !prompt.ReceiptOptionsOpen[questionIndex];
        }
    }

    private Command PackQuestionToggleMultiCommand(int row, int optIndex)
    {
        if (row is < 0 or >= 0xFFFFFF || optIndex is < 0 or >= 256)
        {
            return QuestionToggleMultiCommand(-1);
        }

        return QuestionToggleMultiCommand((row << 8) | (optIndex & 0xFF));
    }

    [Command]
    private void QuestionSelectQuestion(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        var rowIndex = packed >> 8;
        var questionIndex = packed & 0xFF;
        if (!_transcriptItems.IsRealRow(rowIndex))
        {
            return;
        }

        var item = _transcriptItems[rowIndex];
        if (item.Question is { } prompt && questionIndex >= 0 && questionIndex < prompt.Questions.Count)
        {
            prompt.ActiveQuestionIndex = questionIndex;
            var binding = FindQuestionBinding(item);
            if (binding is not null)
            {
                SyncQuestionBindingRow(binding);
            }
            else
            {
                item.QuestionSelectedIndex = prompt.SingleSelections.Length > questionIndex ? prompt.SingleSelections[questionIndex] : -1;
            }
        }
    }

    private Command PackQuestionSelectQuestionCommand(int row, int questionIndex)
    {
        if (row is < 0 or >= 0xFFFFFF || questionIndex is < 0 or >= 256)
        {
            return QuestionSelectQuestionCommand(-1);
        }

        return QuestionSelectQuestionCommand((row << 8) | (questionIndex & 0xFF));
    }

    private void DeclineQuestionBinding(ForgeLiveQuestionBinding? binding)
    {
        if (binding is null || binding.Prompt.State != ForgeQuestionState.Pending)
        {
            return;
        }

        var prompt = binding.Prompt;
        prompt.MarkDeclined();
        ClearQueuedQuestion(prompt);
        SyncQuestionBindingRow(binding);
        if (!string.IsNullOrEmpty(prompt.RequestId) && _backend is not null)
        {
            _backend.ResolveQuestionCallback(prompt.RequestId, UserQuestionResponse.Declined);
        }

        _statusMessage = Loc.Instance["questions.status.declined"];
    }

    private void DeclineQuestionItem(ForgeTranscriptItem item)
    {
        if (item.Question is not { } prompt || prompt.State != ForgeQuestionState.Pending)
        {
            return;
        }

        if (FindQuestionBinding(item) is { } binding)
        {
            DeclineQuestionBinding(binding);
            return;
        }

        prompt.MarkDeclined();
        ClearQueuedQuestion(prompt);
        item.QuestionIsAnswered = true;
        item.QuestionAnswerSummary = prompt.AnswerSummary;
        item.QuestionIsReceiptExpanded = false;
        _statusMessage = Loc.Instance["questions.status.declined"];
    }

    [Command]
    private void DeclineQuestion(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            DeclineQuestionItem(_transcriptItems[rowIndex]);
        }
    }

    private bool SubmitQuestionBinding(ForgeLiveQuestionBinding? binding)
    {
        if (binding is null)
        {
            return false;
        }

        var prompt = binding.Prompt;
        if (prompt.Questions.Count == 0)
        {
            return false;
        }

        if (prompt.State != ForgeQuestionState.Pending)
        {
            return true;
        }

        if (!prompt.HasAnyAnswer())
        {
            prompt.ErrorText = Loc.Instance["questions.card.needsChoice"];
            return true;
        }

        var answers = prompt.BuildAnswers();
        var response = new UserQuestionResponse(UserQuestionOutcome.Answered, answers);
        prompt.MarkAnswered(response);
        prompt.ErrorText = null;
        ClearQueuedQuestion(prompt);
        SyncQuestionBindingRow(binding);
        if (!string.IsNullOrEmpty(prompt.RequestId) && _backend is not null)
        {
            _backend.ResolveQuestionCallback(prompt.RequestId, response);
        }

        _statusMessage = Loc.Instance.Format("questions.status.submitted", prompt.AnswerSummary);
        return true;
    }

    private void SubmitQuestionItem(ForgeTranscriptItem item)
    {
        if (item.Question is not { } prompt)
        {
            return;
        }

        if (FindQuestionBinding(item) is { } binding)
        {
            SubmitQuestionBinding(binding);
            return;
        }

        if (prompt.State != ForgeQuestionState.Pending || prompt.Questions.Count == 0)
        {
            return;
        }

        if (!prompt.HasAnyAnswer())
        {
            prompt.ErrorText = Loc.Instance["questions.card.needsChoice"];
            return;
        }

        var answers = prompt.BuildAnswers();
        var response = new UserQuestionResponse(UserQuestionOutcome.Answered, answers);
        prompt.MarkAnswered(response);
        ClearQueuedQuestion(prompt);
        item.QuestionIsAnswered = true;
        item.QuestionAnswerSummary = prompt.AnswerSummary;
        item.QuestionIsReceiptExpanded = prompt.IsReceiptExpanded;
        _statusMessage = Loc.Instance.Format("questions.status.submitted", prompt.AnswerSummary);
    }

    private bool HandlePromptSubmitQuestion(int rowIndex)
    {
        if (!_transcriptItems.IsRealRow(rowIndex))
        {
            return false;
        }

        SubmitQuestionItem(_transcriptItems[rowIndex]);
        return true;
    }

    [Command]
    private void OpenMarkdownImageLink(string url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            OpenResolvedLink(url);
        }
    }

    private void OpenLinkFromTranscript(int rowIndex)
    {
        if (rowIndex >= 0 && rowIndex < _transcriptItems.Count && _transcriptItems.IsRealRow(rowIndex) &&
            FindClickedLink(_transcriptItems[rowIndex]) is { } url)
        {
            OpenResolvedLink(url);
            return;
        }

        _statusMessage = Loc.Instance["session.link.notFound"];
    }

    private static string? FindClickedLink(ForgeTranscriptItem item)
    {
        var doc = item.Kind == ForgeTranscriptRowKind.CompactionDivider
            ? item.CompactionSummaryDoc
            : item.MarkdownDoc;
        return doc?.LinkClicked is { Length: > 0 } url ? url : null;
    }

    private const int TranscriptImageCacheLimit = 16;

    private sealed record TranscriptImageCacheKey(string Path, long LastWriteTicks);

    private readonly List<(TranscriptImageCacheKey Key, CushtyUI.Imaging.ImageSource Image)> _transcriptImageCache = new(TranscriptImageCacheLimit + 1);
    private string _dockedQuestionPreviewImageDirectory = string.Empty;
    private string _dockedOptionPreviewImageDirectory = string.Empty;
    private Func<string, CushtyUI.Imaging.ImageSource?>? _dockedQuestionPreviewImageLoader;
    private Func<string, CushtyUI.Imaging.ImageSource?>? _dockedOptionPreviewImageLoader;

    private CushtyUI.Imaging.ImageSource? LoadDockedQuestionPreviewImage(string address) =>
        LoadTranscriptMarkdownImage(address, _dockedQuestionPreviewImageDirectory);

    private CushtyUI.Imaging.ImageSource? LoadDockedOptionPreviewImage(string address) =>
        LoadTranscriptMarkdownImage(address, _dockedOptionPreviewImageDirectory);

    private CushtyUI.Imaging.ImageSource? LoadTranscriptMarkdownImage(string address) =>
        LoadTranscriptMarkdownImage(address, string.Empty);

    private CushtyUI.Imaging.ImageSource? LoadTranscriptMarkdownImage(string address, string imageDirectory)
    {
        if (!TryResolveTranscriptImagePath(address, imageDirectory, out var fullPath))
        {
            return null;
        }

        var key = new TranscriptImageCacheKey(fullPath, File.GetLastWriteTimeUtc(fullPath).Ticks);
        for (var i = _transcriptImageCache.Count - 1; i >= 0; i--)
        {
            if (_transcriptImageCache[i].Key == key)
            {
                var hit = _transcriptImageCache[i];
                if (i != _transcriptImageCache.Count - 1)
                {
                    _transcriptImageCache.RemoveAt(i);
                    _transcriptImageCache.Add(hit);
                }

                return hit.Image;
            }
        }

        var loaded = CushtyUI.Imaging.ImageSource.Load(fullPath);
        _transcriptImageCache.Add((key, loaded));
        TrimTranscriptImageCache(TranscriptImageCacheLimit);
        return loaded;
    }

    private bool TryResolveTranscriptImagePath(string address, string imageDirectory, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        try
        {
            var candidate = address;
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
            {
                if (uri.IsFile)
                {
                    candidate = uri.LocalPath;
                }
                else if (uri.Scheme is "http" or "https")
                {
                    return false;
                }
            }

            if (Path.IsPathRooted(candidate))
            {
                var absolute = Path.GetFullPath(candidate);
                if (!File.Exists(absolute))
                {
                    return false;
                }

                fullPath = absolute;
                return true;
            }

            if (!string.IsNullOrEmpty(imageDirectory))
            {
                var preferred = Path.GetFullPath(Path.Combine(imageDirectory, candidate));
                if (File.Exists(preferred))
                {
                    fullPath = preferred;
                    return true;
                }
            }

            var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
            if (!string.IsNullOrEmpty(root))
            {
                var fallback = Path.GetFullPath(Path.Combine(root, candidate));
                if (File.Exists(fallback))
                {
                    fullPath = fallback;
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException)
        {
            return false;
        }
    }

    private void TrimTranscriptImageCache(int maxEntries)
    {
        var evicted = false;
        while (_transcriptImageCache.Count > maxEntries)
        {
            var oldest = _transcriptImageCache[0].Image;
            _transcriptImageCache.RemoveAt(0);
            oldest.Dispose();
            evicted = true;
        }

        if (evicted)
        {
            ForgeMarkdownCache.Clear();
        }
    }

    private void ClearTranscriptImageCache() => TrimTranscriptImageCache(0);

    [Command]
    private void OpenTranscriptPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            OpenResolvedLink(path);
        }
    }

    [Command]
    private void ToggleDiagramSource(long blockId)
    {
        var rowIndex = (int)(blockId >> 32) - 1;
        if (!_transcriptItems.IsRealRow(rowIndex))
        {
            return;
        }

        var item = _transcriptItems[rowIndex];
        item.ExpandedDiagramBlocks ??= [];
        if (!item.ExpandedDiagramBlocks.Remove(blockId))
        {
            item.ExpandedDiagramBlocks.Add(blockId);
        }
    }

    [Command]
    private void OpenTranscriptAttachment(int rowIndex, int attachmentIndex)
    {
        if (!_transcriptItems.IsRealRow(rowIndex))
        {
            return;
        }

        var item = _transcriptItems[rowIndex];
        if (item.Attachments is { } attachments && attachmentIndex >= 0 && attachmentIndex < attachments.Count)
        {
            OpenMessageAttachment(attachments[attachmentIndex]);
        }
    }

    private static void DisposeAttachmentThumbnails(IReadOnlyList<ForgeComposerAttachment> attachments)
    {
        for (var i = 0; i < attachments.Count; i++)
        {
            attachments[i].Thumbnail?.Dispose();
        }
    }

    private void RequestReloadAttachmentImage(ForgeMessageAttachment attachment)
    {
        if (!attachment.NeedsImageReload || attachment.ImageReloadInFlight)
        {
            return;
        }

        var backend = _backend;
        var sessionId = _activeLiveSession?.Id;
        if (backend is null || string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        attachment.ImageReloadInFlight = true;
        var seq = attachment.MessageSeq;
        var blockIndex = attachment.BlockIndex;
        var callId = attachment.ToolCallId;
        var fromFloating = IsFloatingConversationTab(sessionId);
        var loadGen = Interlocked.Read(ref _sessionLoadGeneration);
        _ = Task.Run(async () =>
        {
            CushtyUI.Imaging.ImageSource? decoded = null;
            try
            {
                var stored = await backend.ReadMessageAsync(sessionId, seq).ConfigureAwait(false);
                var imageBlock = FindImageBlock(stored?.Message, blockIndex, callId);
                if (imageBlock is not null && !string.IsNullOrEmpty(imageBlock.Data))
                {
                    decoded = CushtyUI.Imaging.ImageSource.FromEncoded(Convert.FromBase64String(imageBlock.Data));
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("transcript.attachment", $"无法重新加载图片附件 '{attachment.Name}': {ex.Message}", ex);
                decoded?.Dispose();
                decoded = null;
            }

            EnqueueUiUpdate(() =>
            {
                attachment.ImageReloadInFlight = false;
                var activeMatch = string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal)
                    && loadGen == Interlocked.Read(ref _sessionLoadGeneration);
                var floatingMatch = fromFloating
                    && IsFloatingConversationTab(sessionId)
                    && _sessionUiStates.ContainsKey(sessionId);
                if (!activeMatch && !floatingMatch)
                {
                    decoded?.Dispose();
                    return;
                }

                attachment.SetLoadedImage(decoded);
                if (decoded is not null)
                {
                    if (activeMatch)
                    {
                        Invalidate();
                    }

                    if (floatingMatch)
                    {
                        InvalidateFloatingConversationWindow(sessionId);
                    }
                }
            });
        });
    }

    private static ContentBlock? FindAttachmentBlock(ChatMessage? message, int blockIndex, string? toolCallId)
    {
        if (message is null || blockIndex < 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(toolCallId))
        {
            for (var i = 0; i < message.Content.Count; i++)
            {
                if (message.Content[i] is ToolResultBlock tr && string.Equals(tr.CallId, toolCallId, StringComparison.Ordinal))
                {
                    return blockIndex < tr.Blocks.Count ? tr.Blocks[blockIndex] : null;
                }
            }

            return null;
        }

        return blockIndex < message.Content.Count ? message.Content[blockIndex] : null;
    }

    private static async Task<List<ContentBlock>> LoadAttachmentBlocksAsync(
        ForgeBackendService backend,
        string sessionId,
        IReadOnlyList<ForgeMessageAttachment> attachments)
    {
        var blocks = new List<ContentBlock>(attachments.Count);
        Dictionary<long, ChatMessage>? cache = null;
        for (var i = 0; i < attachments.Count; i++)
        {
            var attachment = attachments[i];
            var block = attachment.SourceBlock;
            if (block is null && attachment.MessageSeq > 0)
            {
                cache ??= new Dictionary<long, ChatMessage>();
                if (!cache.TryGetValue(attachment.MessageSeq, out var message))
                {
                    var stored = await backend.ReadMessageAsync(sessionId, attachment.MessageSeq).ConfigureAwait(false);
                    if (stored is not null)
                    {
                        message = stored.Message;
                        cache[attachment.MessageSeq] = message;
                    }
                }

                block = FindAttachmentBlock(message, attachment.BlockIndex, attachment.ToolCallId);
            }

            if (block is not null)
            {
                blocks.Add(block);
            }
        }

        return blocks;
    }

    private static ImageBlock? FindImageBlock(ChatMessage? message, int blockIndex, string? toolCallId) =>
        FindAttachmentBlock(message, blockIndex, toolCallId) as ImageBlock;

    private void OpenMessageAttachment(ForgeMessageAttachment attachment)
    {
        if (attachment.IsImage)
        {
            if (string.IsNullOrEmpty(attachment.LocalPath) && string.IsNullOrEmpty(attachment.Base64Data) && attachment.MessageSeq > 0)
            {
                var backend = _backend;
                var sessionId = _activeLiveSession?.Id;
                if (backend is null || string.IsNullOrEmpty(sessionId))
                {
                    _statusMessage = Loc.Instance.Format("session.attachment.imageOpenFailed", attachment.Name);
                    return;
                }

                var previewVersion = ++_composerImagePreviewVersion;
                var loadGen = Interlocked.Read(ref _sessionLoadGeneration);
                _ = Task.Run(async () =>
                {
                    CushtyUI.Imaging.ImageSource? loaded = null;
                    string? error = null;
                    try
                    {
                        var stored = await backend.ReadMessageAsync(sessionId, attachment.MessageSeq).ConfigureAwait(false);
                        var imageBlock = FindImageBlock(stored?.Message, attachment.BlockIndex, attachment.ToolCallId);
                        if (imageBlock is not null && !string.IsNullOrEmpty(imageBlock.Data))
                        {
                            loaded = CushtyUI.Imaging.ImageSource.FromEncoded(Convert.FromBase64String(imageBlock.Data));
                        }
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        error = ex.Message;
                        loaded?.Dispose();
                        loaded = null;
                    }

                    EnqueueUiUpdate(() =>
                    {
                        if (previewVersion != _composerImagePreviewVersion
                            || loadGen != Interlocked.Read(ref _sessionLoadGeneration)
                            || !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                        {
                            loaded?.Dispose();
                            return;
                        }

                        if (loaded is not null)
                        {
                            _composerImagePreviewVersion++;
                            _composerImagePreview?.Dispose();
                            _composerImagePreview = loaded;
                            _composerImagePreviewCaption = attachment.Name;
                            _isComposerImagePreviewOpen = true;
                        }
                        else
                        {
                            _statusMessage = Loc.Instance.Format("session.attachment.imageOpenFailed", error ?? attachment.Name);
                        }
                    });
                });
                return;
            }

            try
            {
                CushtyUI.Imaging.ImageSource? source = null;
                if (!string.IsNullOrEmpty(attachment.LocalPath) && File.Exists(attachment.LocalPath))
                {
                    source = CushtyUI.Imaging.ImageSource.Load(attachment.LocalPath);
                }
                else if (!string.IsNullOrEmpty(attachment.Base64Data))
                {
                    source = CushtyUI.Imaging.ImageSource.FromEncoded(Convert.FromBase64String(attachment.Base64Data));
                }

                if (source is not null)
                {
                    _composerImagePreviewVersion++;
                    _composerImagePreview?.Dispose();
                    _composerImagePreview = source;
                    _composerImagePreviewCaption = attachment.Name;
                    _isComposerImagePreviewOpen = true;
                    return;
                }
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                ForgeLog.Warn("transcript.attachment", $"无法打开图片附件 '{attachment.Name}': {ex.Message}", ex);
                _statusMessage = Loc.Instance.Format("session.attachment.imageOpenFailed", ex.Message);
                return;
            }

            _statusMessage = Loc.Instance.Format("session.attachment.imageOpenFailed", attachment.Name);
            return;
        }

        var workspace = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        var block = attachment.SourceBlock;
        var localPath = attachment.LocalPath;
        var backendForFile = _backend;
        var sessionIdForFile = _activeLiveSession?.Id;
        var seqForFile = attachment.MessageSeq;
        var blockIndexForFile = attachment.BlockIndex;
        var callIdForFile = attachment.ToolCallId;
        _ = Task.Run(async () =>
        {
            string? path = null;
            string? error = null;
            var resolvedBlock = block;
            try
            {
                if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
                {
                    path = localPath;
                }
                else
                {
                    if (resolvedBlock is null && seqForFile > 0 && backendForFile is not null && !string.IsNullOrEmpty(sessionIdForFile))
                    {
                        var stored = await backendForFile.ReadMessageAsync(sessionIdForFile, seqForFile).ConfigureAwait(false);
                        resolvedBlock = FindAttachmentBlock(stored?.Message, blockIndexForFile, callIdForFile);
                    }

                    if (resolvedBlock is not null)
                    {
                        path = ForgeAttachmentFiles.TryMaterialize(resolvedBlock, workspace);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                ForgeLog.Warn("transcript.attachment", $"无法物化附件 '{attachment.Name}': {ex.Message}", ex);
                error = ex.Message;
            }

            EnqueueUiUpdate(() =>
            {
                if (string.IsNullOrEmpty(path))
                {
                    _statusMessage = Loc.Instance.Format("session.attachment.openFailed", error ?? attachment.Name);
                    return;
                }

                if (resolvedBlock is TextBlock || ForgeAttachmentRules.KindFromExtension(path) == ForgeAttachmentKind.Text)
                {
                    OpenCodeFileTab(path, attachment.Name);
                    return;
                }

                try
                {
                    using var process = System.Diagnostics.Process.Start(
                        new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                    _statusMessage = Loc.Instance.Format("session.attachment.opened", attachment.Name);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
                {
                    ForgeLog.Warn("transcript.attachment", $"无法用系统程序打开附件 '{attachment.Name}': {ex.Message}", ex);
                    _statusMessage = Loc.Instance.Format("session.attachment.openFailed", ex.Message);
                }
            });
        });
    }

    private void OpenResolvedLink(string address)
    {
        try
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
            {
                _statusMessage = OpenUrl(address)
                    ? Loc.Instance.Format("session.link.opened", address)
                    : Loc.Instance.Format("session.link.openFailed", address);
                return;
            }

            var root = TranscriptWorkspaceRoot;
            if (ForgeMarkdownPaths.TryResolveLocalPath(address, root, out var full))
            {
                if (File.Exists(full))
                {
                    if (!string.IsNullOrEmpty(root))
                    {
                        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        var relative = Path.GetRelativePath(fullRoot, full);
                        if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                        {
                            OpenCodeFileTab(full, relative, fullRoot, startMarkdownPreview: IsMarkdownPreviewPath(full));
                            return;
                        }
                    }

                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(full) { UseShellExecute = true });
                    _statusMessage = Loc.Instance.Format("session.file.opened", full);
                    return;
                }

                if (Directory.Exists(full))
                {
                    var result = ForgeBackendService.RevealInExplorer(full);
                    _statusMessage = result.Message;
                    return;
                }
            }

            _statusMessage = Loc.Instance.Format("session.link.openFailed", address);
        }
        catch (Exception ex)
        {
            _statusMessage = Loc.Instance.Format("session.link.openError", ex.Message);
        }
    }

    private void MarkRowCopied(ForgeTranscriptItem item)
    {
        item.IsCopied = true;
        _ = ResetCopiedFlagAsync(item);
    }

    private async Task ResetCopiedFlagAsync(ForgeTranscriptItem item)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        EnqueueUiUpdate(() => item.IsCopied = false);
    }

    private static ForgeLiveQuestionBinding? FindDockedQuestionBinding(IReadOnlyList<ForgeLiveQuestionBinding> bindings)
    {
        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            if (binding.Prompt.State == ForgeQuestionState.Pending)
            {
                return binding;
            }
        }

        return null;
    }

    private ForgeLiveQuestionBinding? RequireDockedQuestionBinding()
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding is null || binding.Prompt.Questions.Count == 0)
        {
            return null;
        }

        return binding;
    }

    private const int DockedQuestionOptionIdBase = 9_000_000;
    private const int DockedQuestionOptionNoteIdBase = 8_000_000;
    private static ElementId DockedQuestionOptionId(int optionIndex) => DockedQuestionOptionIdBase + optionIndex;
    private static ElementId DockedQuestionOptionNoteId(int optionIndex) => DockedQuestionOptionNoteIdBase + optionIndex;

    private void SyncQuestionBindingRow(ForgeLiveQuestionBinding binding)
    {
        var item = GetQuestionRow(binding.RowIndex);
        if (item is null)
        {
            return;
        }

        item.Question = binding.Prompt;
        item.QuestionPrompt = binding.Prompt.Questions.Count > 0
            ? binding.Prompt.Questions[binding.Prompt.ActiveQuestionIndex].Question
            : item.QuestionPrompt;
        item.QuestionIsAnswered = binding.Prompt.State != ForgeQuestionState.Pending;
        item.QuestionAnswerSummary = binding.Prompt.AnswerSummary;
        item.QuestionIsReceiptExpanded = binding.Prompt.IsReceiptExpanded;
        var active = binding.Prompt.ActiveQuestionIndex;
        item.QuestionSelectedIndex = active >= 0 && active < binding.Prompt.SingleSelections.Length
            ? binding.Prompt.SingleSelections[active]
            : -1;
    }

    private static Command WrapCommand(Func<Command, Command>? wrap, Command command) =>
        wrap is null ? command : wrap(command);

    private void RenderDockedQuestionPanel(Ui<Command> ui, ForgePalette p, Func<Command, Command>? wrap = null)
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding is null)
        {
            return;
        }

        var prompt = binding.Prompt;
        if (prompt.Questions.Count == 0)
        {
            return;
        }

        var qIndex = Math.Clamp(prompt.ActiveQuestionIndex, 0, prompt.Questions.Count - 1);
        var question = prompt.Questions[qIndex];
        var tabs = prompt.Questions.Count > 1;
        using (ui.Column()
            .FillWidth()
            .Pad(new Edges(ForgeMetrics.ChatTranscriptPadding, 4f, ForgeMetrics.ChatTranscriptPadding, 6f)))
        {
            using (ui.Column()
                .FillWidth()
                .Radius(ForgeMetrics.RadiusMd)
                .Fill(p.CardBg)
                .Border(1f, p.Border)
                .Clip()
                .OnKey(Keys.Up, WrapCommand(wrap, DockedQuestionMoveOptionCommand(-1)))
                .OnKey(Keys.Down, WrapCommand(wrap, DockedQuestionMoveOptionCommand(1)))
                .OnKey(Keys.D, WrapCommand(wrap, DockedQuestionToggleDiscussCommand))
                .OnKey(Keys.Enter, KeyModifiers.Ctrl, WrapCommand(wrap, DockedQuestionSubmitCommand))
                .OnKey(Keys.Enter, KeyModifiers.Meta, WrapCommand(wrap, DockedQuestionSubmitCommand))
                .OnKey(Keys.Escape, WrapCommand(wrap, DockedQuestionEscapeCommand)))
            {
                ui.Box().FillWidth().Height(2f).Fill(p.BrandAction);

                using (ui.Row()
                    .FillWidth()
                    .MinHeight(34f)
                    .Pad(new Edges(10f, 4f, 8f, 4f))
                    .Gap(8f)
                    .BorderBottom(1f, p.Border)
                    .ItemsCenter())
                {
                    ui.Icon(ForgeIcons.Info).Size(14f).TextColor(p.BrandAction).Decorative();
                    ui.Text(Loc.Instance["questions.dock.waiting"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextSecondary);
                    if (prompt.Questions.Count == 1)
                    {
                        ui.Text(string.IsNullOrEmpty(question.Header) ? Loc.Instance.Format("questions.dock.questionNumber", "1") : question.Header)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary)
                            .Ellipsis()
                            .MaxWidth(180f);
                    }
                    else
                    {
                        ui.Spacer();
                        using (ui.Row().Gap(4f).ItemsCenter())
                        {
                            for (var q = 0; q < prompt.Questions.Count; q++)
                            {
                                var current = q == qIndex;
                                var discussingQuestion = prompt.IsDiscussing.Length > q && prompt.IsDiscussing[q];
                                var answered = prompt.HasAnswer(q) && !discussingQuestion;
                                var number = (q + 1).ToString(CultureInfo.InvariantCulture);
                                var header = prompt.Questions[q].Header;
                                var tabLabel = string.IsNullOrEmpty(header)
                                    ? Loc.Instance.Format("questions.dock.questionNumber", number)
                                    : header;
                                var tab = ui.Row(id: q, role: Role.Button, label: tabLabel)
                                    .Pad(new Edges(8f, 3f, 8f, 3f))
                                    .Gap(5f)
                                    .Radius(ForgeMetrics.RadiusSm)
                                    .Fill(current ? p.SurfaceSelected : ColorF.Transparent)
                                    .HoverFill(current ? p.SurfaceSelected : p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .ItemsCenter()
                                    .OnClick(WrapCommand(wrap, DockedQuestionSelectQuestionCommand(q)));
                                using (tab)
                                {
                                    var numberColor = discussingQuestion
                                        ? p.StatusWarningEdge
                                        : answered
                                            ? p.BrandAction
                                            : current ? p.TextPrimary : p.TextSecondary;
                                    ui.Text(number)
                                        .Id(q)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .UiBold()
                                        .TextColor(numberColor);
                                    if (!string.IsNullOrEmpty(header))
                                    {
                                        ui.Text(header)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(current ? p.TextPrimary : p.TextSecondary);
                                    }
                                }
                            }
                        }
                    }

                    ui.Spacer();
                    if (!string.IsNullOrEmpty(prompt.ErrorText))
                    {
                        ui.Text(prompt.ErrorText)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.StatusWarningEdge)
                            .Ellipsis()
                            .MaxWidth(160f);
                    }

                    var discussing = prompt.IsDiscussing.Length > qIndex && prompt.IsDiscussing[qIndex];
                    ui.ForgeButton(
                        discussing ? Loc.Instance["questions.discussing"] : Loc.Instance["questions.discuss"],
                        WrapCommand(wrap, DockedQuestionToggleDiscussCommand),
                        tier: ForgeButtonTier.Tinted,
                        size: ForgeButtonSize.Compact,
                        tooltip: Loc.Instance["questions.discuss.lead"]);

                    if (qIndex > 0)
                    {
                        ui.ForgeButton(
                            Loc.Instance["questions.panel.previous"],
                            WrapCommand(wrap, DockedQuestionPreviousCommand),
                            tier: ForgeButtonTier.Outlined,
                            size: ForgeButtonSize.Compact);
                    }

                    if (qIndex < prompt.Questions.Count - 1)
                    {
                        ui.ForgeButton(
                            Loc.Instance["questions.panel.next"],
                            WrapCommand(wrap, DockedQuestionNextCommand),
                            tier: ForgeButtonTier.Primary,
                            size: ForgeButtonSize.Compact);
                    }

                    ui.ForgeIconButton(
                        prompt.IsDockCollapsed ? ForgeIcons.ChevronUp : ForgeIcons.ChevronDown,
                        prompt.IsDockCollapsed ? Loc.Instance["questions.dock.expand"] : Loc.Instance["questions.dock.collapse"],
                        WrapCommand(wrap, DockedQuestionToggleCollapseCommand),
                        size: ForgeIconButtonSize.Small,
                        tooltip: prompt.IsDockCollapsed ? Loc.Instance["questions.dock.expand"] : Loc.Instance["questions.dock.collapse"]);
                }

                if (!prompt.IsDockCollapsed)
                {
                    var workspace = _activeLiveSession?.WorkspacePath ?? string.Empty;
                    var richStyle = ForgeTranscript.GetRichTextStyle(p);
                    var hasOptionPreviews = !question.MultiSelect && question.Options.Any(
                        static option => !string.IsNullOrEmpty(option.Preview) || !string.IsNullOrEmpty(option.PreviewFile));
                    var selectedOptionIndex = prompt.SingleSelections[qIndex];
                    var cursorOptionIndex = !hasOptionPreviews
                        ? -1
                        : prompt.IsOtherSelected(qIndex)
                            ? -1
                            : prompt.ActiveOptionIndex >= 0 && prompt.ActiveOptionIndex < question.Options.Count
                                ? prompt.ActiveOptionIndex
                                : selectedOptionIndex >= 0 && selectedOptionIndex < question.Options.Count
                                    ? selectedOptionIndex
                                    : 0;
                    using (ui.Row()
                        .FillWidth()
                        .MaxHeight(440f)
                        .Pad(new Edges(12f, 8f, 12f, 6f))
                        .Gap(10f)
                        .ItemsStretch())
                    {
                        using (ui.Column()
                            .Grow()
                            .MinWidth(0f)
                            .MaxHeight(440f)
                            .Gap(8f)
                            .ScrollY()
                            .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                        {
                            ui.Text(question.Question)
                                .FillWidth()
                                .FontSize(ForgeMetrics.FontSizeBase)
                                .UiBold()
                                .TextColor(p.TextPrimary)
                                .Wrap();

                            var isDiscussing = prompt.IsDiscussing.Length > qIndex && prompt.IsDiscussing[qIndex];
                            if (isDiscussing)
                            {
                                using (ui.Column()
                                    .FillWidth()
                                    .Pad(new Edges(10f, 8f, 10f, 8f))
                                    .Gap(6f)
                                    .Radius(ForgeMetrics.RadiusMd)
                                    .Fill(p.CardBg)
                                    .Border(1f, p.Border))
                                {
                                    ui.Text(Loc.Instance["questions.discuss.lead"])
                                        .FontSize(ForgeMetrics.FontSizeSm)
                                        .TextColor(p.TextPrimary)
                                        .Wrap();
                                    using (ui.Row().Gap(6f).Wrap().ItemsCenter())
                                    {
                                        ui.Text(Loc.Instance["questions.discuss.why"])
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextSecondary);
                                        var mask = prompt.DiscussReasonMasks[qIndex];
                                        AddDiscussReasonChip(ui, p, Loc.Instance["questions.discussReason.unclear"], 0, (mask & 1) != 0, wrap);
                                        AddDiscussReasonChip(ui, p, Loc.Instance["questions.discussReason.irrelevant"], 1, (mask & 2) != 0, wrap);
                                        AddDiscussReasonChip(ui, p, Loc.Instance["questions.discussReason.context"], 2, (mask & 4) != 0, wrap);
                                    }

                                    var discussEditor = EnsurePromptEditor(prompt.DiscussNoteEditors, qIndex, prompt.DiscussNotes[qIndex]);
                                    ui.ForgeTextArea(
                                        discussEditor,
                                        Loc.Instance["questions.discuss.placeholder"],
                                        minHeight: 40f,
                                        maxHeight: 120f,
                                        onCtrlEnter: WrapCommand(wrap, DockedQuestionSubmitCommand),
                                        onChange: WrapCommand(wrap, DockedQuestionDiscussNoteChangedCommand),
                                        id: "docked_q_discuss_note");
                                    ui.Text(Loc.Instance["questions.discuss.hint"])
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted)
                                        .Wrap();
                                }
                            }

                            RefreshQuestionPreview(prompt.QuestionPreview, question.Preview, question.PreviewFile, question.PreviewBefore, workspace);
                            var questionPreview = prompt.QuestionPreview;
                            if (questionPreview.HasPreview)
                            {
                                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                                {
                                    ui.Icon(ForgeIcons.Document).Size(14f).TextColor(p.TextSecondary).Decorative();
                                    ui.Text(Loc.Instance["questions.preview.question"])
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextSecondary);
                                    if (questionPreview.HasFile)
                                    {
                                        ui.ForgeButton(
                                            questionPreview.Title,
                                            WrapCommand(wrap, DockedQuestionOpenFileCommand(questionPreview.ResolvedFile)),
                                            tier: ForgeButtonTier.Flat,
                                            size: ForgeButtonSize.Compact,
                                            tooltip: Loc.Instance["questions.preview.openFile"]);
                                    }
                                }

                                if (questionPreview.HasMarkdown && questionPreview.MarkdownDoc is { } questionPreviewDoc)
                                {
                                    _dockedQuestionPreviewImageDirectory = questionPreview.ImageDirectory;
                                    _dockedQuestionPreviewImageLoader ??= LoadDockedQuestionPreviewImage;
                                    var expanded = prompt.PreviewExpanded.Length > qIndex && prompt.PreviewExpanded[qIndex];
                                    using (ui.Column()
                                        .FillWidth()
                                        .MaxHeight(expanded ? 100000f : 240f)
                                        .Pad(new Edges(10f, 8f, 10f, 8f))
                                        .Radius(ForgeMetrics.RadiusSm)
                                        .Fill(p.SurfaceSubtle)
                                        .Border(1f, p.Border)
                                        .ScrollY()
                                        .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                                    {
                                        ForgeTranscript.RenderMarkdownDocument(
                                            ui,
                                            p,
                                            questionPreviewDoc,
                                            richStyle,
                                            WrapCommand(wrap, DockedQuestionOpenQuestionPreviewLinkCommand),
                                            -1,
                                            _dockedQuestionPreviewImageLoader,
                                            onOpenMermaidViewer: CreateDockedQuestionPreviewMermaidOpener(option: false, wrap),
                                            onOpenImageLink: CreateDockedQuestionPreviewImageLinkOpener(option: false, wrap));
                                    }

                                    if (questionPreview.MarkdownText.Length > 700 ||
                                        questionPreview.MarkdownText.Contains("```mermaid", StringComparison.OrdinalIgnoreCase))
                                    {
                                        ui.ForgeButton(
                                            expanded ? Loc.Instance["questions.preview.showLess"] : Loc.Instance["questions.preview.showAll"],
                                            WrapCommand(wrap, DockedQuestionTogglePreviewCommand),
                                            tier: ForgeButtonTier.Flat,
                                            size: ForgeButtonSize.Compact);
                                    }
                                }
                            }

                            for (var i = 0; i < question.Options.Count; i++)
                            {
                                var option = question.Options[i];
                                var isSelected = question.MultiSelect
                                    ? prompt.MultiSelections[qIndex].Contains(i)
                                    : prompt.SingleSelections[qIndex] == i;
                                var recommended = option.Label.EndsWith("(recommended)", StringComparison.OrdinalIgnoreCase);
                                var displayLabel = recommended ? option.Label[..^"(recommended)".Length].TrimEnd() : option.Label;
                                using (ui.Column(id: i)
                                    .FillWidth()
                                    .Gap(0f)
                                    .Radius(ForgeMetrics.RadiusMd)
                                    .Fill(isSelected ? p.BrandTint : p.CardBg)
                                    .Border(1f, isSelected ? p.BrandAction : p.Border)
                                    .Clip())
                                {
                                    var optCmd = WrapCommand(
                                        wrap,
                                        question.MultiSelect
                                            ? DockedQuestionToggleMultiCommand(i)
                                            : DockedQuestionSelectOptionCommand(i));
                                    var optionRole = question.MultiSelect ? Role.Checkbox : Role.RadioButton;
                                    using (ui.Row(id: DockedQuestionOptionId(i), label: displayLabel)
                                        .FillWidth()
                                        .Pad(new Edges(8f, 6f, 8f, 6f))
                                        .Gap(8f)
                                        .HoverFill(isSelected ? p.BrandTintHover : p.SurfaceHover)
                                        .Cursor(PointerCursor.Pointer)
                                        .Focusable(true)
                                        .FocusRing(true)
                                        .Role(optionRole, isSelected)
                                        .ItemsStart()
                                        .OnClick(optCmd)
                                        .OnKey(Keys.Enter, optCmd)
                                        .OnKey(Keys.Space, WrapCommand(wrap, DockedQuestionOptionNoteCommand(i))))
                                    {
                                        if (question.MultiSelect)
                                        {
                                            ui.Checkbox(isSelected, optCmd, label: displayLabel)
                                                .KeepSize()
                                                .Inert();
                                        }
                                        else
                                        {
                                            ui.Radio(isSelected, optCmd, label: displayLabel)
                                                .KeepSize()
                                                .Inert();
                                        }

                                        using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                                        {
                                            using (ui.Row().Gap(6f).ItemsCenter())
                                            {
                                                ui.Text(displayLabel)
                                                    .FontSize(ForgeMetrics.FontSizeSm)
                                                    .TextColor(p.TextPrimary)
                                                    .Wrap();
                                                if (recommended || !string.IsNullOrEmpty(option.RecommendedReason))
                                                {
                                                    using (ui.Row()
                                                        .Pad(new Edges(5f, 1f, 5f, 1f))
                                                        .Radius(ForgeMetrics.RadiusSm)
                                                        .Fill(p.BrandTint)
                                                        .ItemsCenter())
                                                    {
                                                        ui.Text(Loc.Instance["questions.recommended"])
                                                            .FontSize(ForgeMetrics.FontSize2xs)
                                                            .TextColor(p.BrandAction);
                                                    }
                                                }
                                            }

                                            if (!string.IsNullOrEmpty(option.Description))
                                            {
                                                ui.Text(option.Description)
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextMuted)
                                                    .Wrap();
                                            }

                                            if (!string.IsNullOrEmpty(option.RecommendedReason))
                                            {
                                                ui.Text(Loc.Instance.Format("questions.dock.recommendedReason", option.RecommendedReason))
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.BrandAction)
                                                    .Wrap();
                                            }
                                        }
                                    }

                                    if (isSelected)
                                    {
                                        if (prompt.OptionNoteEditors[qIndex] is not { } noteEditors || i >= noteEditors.Length)
                                        {
                                            var newEditors = new TextEditor?[question.Options.Count];
                                            if (prompt.OptionNoteEditors[qIndex] is { } oldEditors)
                                            {
                                                Array.Copy(oldEditors, newEditors, Math.Min(oldEditors.Length, newEditors.Length));
                                            }

                                            prompt.OptionNoteEditors[qIndex] = newEditors;
                                            noteEditors = newEditors;
                                        }

                                        var noteEditor = noteEditors[i] ??= new TextEditor { Multiline = true };
                                        if (noteEditor.Text.IsEmpty && !string.IsNullOrEmpty(prompt.OptionNotes[qIndex][i]))
                                        {
                                            noteEditor.SetText(prompt.OptionNotes[qIndex][i]);
                                        }

                                        using (ui.Column().FillWidth().Pad(new Edges(34f, 0f, 8f, 8f)))
                                        {
                                            ui.ForgeTextArea(
                                                noteEditor,
                                                Loc.Instance["questions.card.note"],
                                                minHeight: 32f,
                                                maxHeight: 140f,
                                                onCtrlEnter: WrapCommand(wrap, DockedQuestionSubmitCommand),
                                                onChange: WrapCommand(wrap, DockedQuestionOptionNoteChangedCommand(i)),
                                                id: DockedQuestionOptionNoteId(i));
                                        }
                                    }
                                }
                            }

                            var ownAnswerSelected = prompt.IsOtherSelected(qIndex);
                            using (ui.Column()
                                .FillWidth()
                                .Pad(new Edges(8f, 6f, 8f, 6f))
                                .Gap(4f)
                                .Radius(ForgeMetrics.RadiusMd)
                                .Fill(ownAnswerSelected ? p.BrandTint : p.CardBg)
                                .Border(1f, ownAnswerSelected ? p.BrandAction : p.Border))
                            {
                                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                                {
                                    if (question.MultiSelect)
                                    {
                                        ui.Checkbox(
                                                ownAnswerSelected,
                                                WrapCommand(wrap, DockedQuestionToggleMultiOwnCommand),
                                                label: Loc.Instance["questions.own.title"])
                                            .KeepSize()
                                            .HoverFill(ownAnswerSelected ? p.BrandTintHover : p.SurfaceHover);
                                    }
                                    else
                                    {
                                        ui.Radio(
                                                ownAnswerSelected,
                                                WrapCommand(wrap, DockedQuestionToggleMultiOwnCommand),
                                                label: Loc.Instance["questions.own.title"])
                                            .KeepSize()
                                            .Inert();
                                    }

                                    ui.Text(Loc.Instance["questions.own.title"])
                                        .FontSize(ForgeMetrics.FontSizeSm)
                                        .TextColor(p.TextPrimary);
                                }

                                var ownEditor = EnsurePromptEditor(prompt.OwnAnswerEditors, qIndex, prompt.OwnAnswers[qIndex]);
                                ui.ForgeTextArea(
                                    ownEditor,
                                    Loc.Instance["questions.own.placeholder"],
                                    minHeight: 32f,
                                    maxHeight: 120f,
                                    onCtrlEnter: WrapCommand(wrap, DockedQuestionSubmitCommand),
                                    onChange: WrapCommand(wrap, DockedQuestionOwnAnswerChangedCommand),
                                    id: "docked_q_own_answer");
                            }
                        }

                        if (hasOptionPreviews)
                        {
                            using (ui.Column()
                                .Width(360f)
                                .FillHeight()
                                .Pad(new Edges(10f, 6f, 10f, 8f))
                                .Gap(6f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(p.SurfaceSubtle)
                                .Border(1f, p.Border))
                            {
                                if (cursorOptionIndex >= 0)
                                {
                                    var cursorOption = question.Options[cursorOptionIndex];
                                    RefreshQuestionPreview(
                                        prompt.OptionPreview,
                                        cursorOption.Preview,
                                        cursorOption.PreviewFile,
                                        cursorOption.PreviewBefore,
                                        workspace);
                                    var optionPreview = prompt.OptionPreview;
                                    ui.Text(Loc.Instance.Format("questions.preview.label", ForgeQuestionPrompt.DisplayLabel(cursorOption.Label)))
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextSecondary)
                                        .Ellipsis();
                                    if (optionPreview.HasFile)
                                    {
                                        ui.ForgeButton(
                                            optionPreview.Title,
                                            WrapCommand(wrap, DockedQuestionOpenFileCommand(optionPreview.ResolvedFile)),
                                            tier: ForgeButtonTier.Flat,
                                            size: ForgeButtonSize.Compact,
                                            tooltip: Loc.Instance["questions.preview.openFile"]);
                                    }

                                    if (optionPreview.HasMarkdown && optionPreview.MarkdownDoc is { } optionPreviewDoc)
                                    {
                                        _dockedOptionPreviewImageDirectory = optionPreview.ImageDirectory;
                                        _dockedOptionPreviewImageLoader ??= LoadDockedOptionPreviewImage;
                                        using (ui.Column()
                                            .FillWidth()
                                            .Grow()
                                            .MinHeight(0f)
                                            .ScrollY()
                                            .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                                        {
                                            ForgeTranscript.RenderMarkdownDocument(
                                                ui,
                                                p,
                                                optionPreviewDoc,
                                                richStyle,
                                                WrapCommand(wrap, DockedQuestionOpenOptionPreviewLinkCommand),
                                                -2,
                                                _dockedOptionPreviewImageLoader,
                                                onOpenMermaidViewer: CreateDockedQuestionPreviewMermaidOpener(option: true, wrap),
                                                onOpenImageLink: CreateDockedQuestionPreviewImageLinkOpener(option: true, wrap));
                                        }
                                    }
                                    else if (!optionPreview.HasPreview)
                                    {
                                        ui.Text(Loc.Instance["questions.dock.noSelectionPreview"])
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextMuted)
                                            .Wrap();
                                    }
                                }
                                else
                                {
                                    ui.Text(Loc.Instance["questions.dock.noSelectionPreview"])
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted)
                                        .Wrap();
                                }
                            }
                        }
                    }

                    using (ui.Row()
                        .FillWidth()
                        .Pad(new Edges(12f, 5f, 12f, 6f))
                        .Gap(8f)
                        .BorderTop(1f, p.Border)
                        .ItemsCenter())
                    {
                        ui.Text(Loc.Instance["questions.dock.hint"])
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextMuted)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f);
                        ui.ForgeButton(
                            Loc.Instance["questions.dock.decline"],
                            WrapCommand(wrap, DockedQuestionDeclineCommand),
                            tier: ForgeButtonTier.Outlined,
                            size: ForgeButtonSize.Compact);
                        if (qIndex == prompt.Questions.Count - 1)
                        {
                            ui.ForgeButton(
                                Loc.Instance["questions.card.submit"],
                                WrapCommand(wrap, DockedQuestionSubmitCommand),
                                tier: ForgeButtonTier.Primary,
                                size: ForgeButtonSize.Compact,
                                disabled: !prompt.HasAnyAnswer());
                        }
                    }
                }
            }
        }
    }

    private void AddDiscussReasonChip(Ui<Command> ui, ForgePalette p, string label, int reasonIndex, bool selected, Func<Command, Command>? wrap)
    {
        using (ui.Row(id: reasonIndex, role: Role.Button, label: label)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(selected ? p.BrandTint : p.SurfaceSubtle)
            .Border(1f, selected ? p.BrandAction : p.Border)
            .HoverFill(selected ? p.BrandTint : p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .OnClick(WrapCommand(wrap, DockedQuestionToggleReasonCommand(reasonIndex))))
        {
            ui.Text(label)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(selected ? p.BrandAction : p.TextSecondary);
        }
    }

    private static TextEditor EnsurePromptEditor(TextEditor?[] editors, int index, string initialText)
    {
        var editor = editors[index];
        if (editor is not null)
        {
            return editor;
        }

        editor = new TextEditor { Multiline = true };
        if (!string.IsNullOrEmpty(initialText))
        {
            editor.SetText(initialText);
        }

        editors[index] = editor;
        return editor;
    }

    [Command]
    private void DockedQuestionToggleCollapse()
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            binding.Prompt.IsDockCollapsed = !binding.Prompt.IsDockCollapsed;
        }
    }

    [Command]
    private void DockedQuestionSelectQuestion(int index)
    {
        if (RequireDockedQuestionBinding() is not { } binding ||
            index < 0 || index >= binding.Prompt.Questions.Count)
        {
            return;
        }

        binding.Prompt.ActiveQuestionIndex = index;
        binding.Prompt.ErrorText = null;
        binding.Prompt.ResetOptionCursor(index);
        SyncQuestionBindingRow(binding);
        FocusDockedQuestionOption(binding.Prompt);
    }

    [Command]
    private void DockedQuestionPrevious()
    {
        if (RequireDockedQuestionBinding() is not { } binding || binding.Prompt.ActiveQuestionIndex <= 0)
        {
            return;
        }

        binding.Prompt.ActiveQuestionIndex--;
        binding.Prompt.ErrorText = null;
        binding.Prompt.ResetOptionCursor(binding.Prompt.ActiveQuestionIndex);
        SyncQuestionBindingRow(binding);
        FocusDockedQuestionOption(binding.Prompt);
    }

    [Command]
    private void DockedQuestionNext()
    {
        if (RequireDockedQuestionBinding() is not { } binding)
        {
            return;
        }

        var prompt = binding.Prompt;
        if (prompt.ActiveQuestionIndex < prompt.Questions.Count - 1)
        {
            prompt.ActiveQuestionIndex++;
            prompt.ErrorText = null;
            prompt.ResetOptionCursor(prompt.ActiveQuestionIndex);
            SyncQuestionBindingRow(binding);
            FocusDockedQuestionOption(prompt);
        }
    }

    [Command]
    private void DockedQuestionSubmit() => SubmitQuestionBinding(RequireDockedQuestionBinding());

    [Command]
    private void DockedQuestionDecline()
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            DeclineQuestionBinding(binding);
        }
    }

    [Command]
    private void DockedQuestionSelectOption(int optionIndex)
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            binding.Prompt.SelectSingle(optionIndex);
            binding.Prompt.ActiveOptionIndex = optionIndex;
            SyncQuestionBindingRow(binding);
        }
    }

    [Command]
    private void DockedQuestionToggleMulti(int optionIndex)
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            binding.Prompt.ToggleMulti(optionIndex);
            binding.Prompt.ActiveOptionIndex = optionIndex;
            SyncQuestionBindingRow(binding);
        }
    }

    [Command]
    private void DockedQuestionMoveOption(int direction)
    {
        if (RequireDockedQuestionBinding() is not { } binding || binding.Prompt.IsDockCollapsed)
        {
            return;
        }

        var prompt = binding.Prompt;
        var qIndex = Math.Clamp(prompt.ActiveQuestionIndex, 0, prompt.Questions.Count - 1);
        var count = prompt.Questions[qIndex].Options.Count;
        if (count == 0)
        {
            return;
        }

        var current = prompt.ActiveOptionIndex;
        if (current < 0 || current >= count)
        {
            current = direction > 0 ? -1 : count;
        }

        var next = (current + direction + count) % count;
        prompt.ActiveOptionIndex = next;
        Focus(DockedQuestionOptionId(next));
    }

    [Command]
    private void DockedQuestionOptionNote(int optionIndex)
    {
        if (RequireDockedQuestionBinding() is not { } binding || binding.Prompt.IsDockCollapsed)
        {
            return;
        }

        var prompt = binding.Prompt;
        var qIndex = Math.Clamp(prompt.ActiveQuestionIndex, 0, prompt.Questions.Count - 1);
        if (optionIndex < 0 || optionIndex >= prompt.Questions[qIndex].Options.Count)
        {
            return;
        }

        prompt.EnsureOptionSelected(optionIndex);
        SyncQuestionBindingRow(binding);
        Focus(DockedQuestionOptionNoteId(optionIndex));
    }

    [Command]
    private void DockedQuestionEscape() => Focus(ComposerEditorId);

    [Command]
    private void DockedQuestionToggleMultiOwn()
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            binding.Prompt.ToggleMultiOwn();
            SyncQuestionBindingRow(binding);
        }
    }

    [Command]
    private void DockedQuestionToggleDiscuss()
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            binding.Prompt.ToggleDiscuss(binding.Prompt.ActiveQuestionIndex);
            binding.Prompt.ErrorText = null;
            SyncQuestionBindingRow(binding);
        }
    }

    [Command]
    private void DockedQuestionToggleReason(int reasonIndex)
    {
        if (RequireDockedQuestionBinding() is not { } binding || reasonIndex is < 0 or > 2)
        {
            return;
        }

        var prompt = binding.Prompt;
        var bit = 1 << reasonIndex;
        var selected = (prompt.DiscussReasonMasks[prompt.ActiveQuestionIndex] & bit) != 0;
        prompt.SetDiscussReason(prompt.ActiveQuestionIndex, (UserQuestionDiscussReason)reasonIndex, !selected);
        SyncQuestionBindingRow(binding);
    }

    [Command]
    private void DockedQuestionOwnAnswerChanged()
    {
        if (RequireDockedQuestionBinding() is not { } binding)
        {
            return;
        }

        var product = binding.Prompt;
        var qi = product.ActiveQuestionIndex;
        var editor = product.OwnAnswerEditors[qi];
        if (editor is null)
        {
            return;
        }

        product.SetOwnAnswer(editor.Text.ToString());
        SyncQuestionBindingRow(binding);
    }

    [Command]
    private void DockedQuestionDiscussNoteChanged()
    {
        if (RequireDockedQuestionBinding() is not { } binding)
        {
            return;
        }

        var product = binding.Prompt;
        var qi = product.ActiveQuestionIndex;
        var editor = product.DiscussNoteEditors[qi];
        if (editor is not null)
        {
            product.SetDiscussNote(qi, editor.Text.ToString());
        }
    }

    [Command]
    private void DockedQuestionOptionNoteChanged(int optionIndex)
    {
        if (RequireDockedQuestionBinding() is not { } binding)
        {
            return;
        }

        var product = binding.Prompt;
        var qi = product.ActiveQuestionIndex;
        var editors = product.OptionNoteEditors[qi];
        if (editors is not null && optionIndex >= 0 && optionIndex < editors.Length && editors[optionIndex] is { } editor)
        {
            product.SetOptionNote(qi, optionIndex, editor.Text.ToString());
        }
    }

    [Command]
    private void DockedQuestionTogglePreview()
    {
        if (RequireDockedQuestionBinding() is { } binding)
        {
            var prompt = binding.Prompt;
            var qi = prompt.ActiveQuestionIndex;
            prompt.PreviewExpanded[qi] = !prompt.PreviewExpanded[qi];
        }
    }

    [Command]
    private void DockedQuestionOpenFile(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            OpenResolvedLink(path);
        }
    }

    [Command]
    private void DockedQuestionOpenQuestionPreviewLink()
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding?.Prompt.QuestionPreview is not { MarkdownDoc.LinkClicked: { Length: > 0 } url } preview)
        {
            return;
        }

        if (!TryOpenPreviewImageLink(url, preview.ImageDirectory))
        {
            OpenResolvedLink(url);
        }
    }

    [Command]
    private void DockedQuestionOpenOptionPreviewLink()
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding?.Prompt.OptionPreview is not { MarkdownDoc.LinkClicked: { Length: > 0 } url } preview)
        {
            return;
        }

        if (!TryOpenPreviewImageLink(url, preview.ImageDirectory))
        {
            OpenResolvedLink(url);
        }
    }

    [Command]
    private void DockedQuestionOpenQuestionPreviewImageLink(string url)
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!TryOpenPreviewImageLink(url, binding.Prompt.QuestionPreview.ImageDirectory))
        {
            OpenResolvedLink(url);
        }
    }

    [Command]
    private void DockedQuestionOpenOptionPreviewImageLink(string url)
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!TryOpenPreviewImageLink(url, binding.Prompt.OptionPreview.ImageDirectory))
        {
            OpenResolvedLink(url);
        }
    }

    [Command]
    private void DockedQuestionOpenQuestionPreviewMermaid(long blockId) =>
        OpenDockedQuestionPreviewMermaid(option: false, blockId);

    [Command]
    private void DockedQuestionOpenOptionPreviewMermaid(long blockId) =>
        OpenDockedQuestionPreviewMermaid(option: true, blockId);

    private Func<string, Command> CreateDockedQuestionPreviewImageLinkOpener(bool option, Func<Command, Command>? wrap) =>
        url => WrapCommand(
            wrap,
            option
                ? DockedQuestionOpenOptionPreviewImageLinkCommand(url)
                : DockedQuestionOpenQuestionPreviewImageLinkCommand(url));

    private Func<long, Command> CreateDockedQuestionPreviewMermaidOpener(bool option, Func<Command, Command>? wrap) =>
        blockId => WrapCommand(
            wrap,
            option
                ? DockedQuestionOpenOptionPreviewMermaidCommand(blockId)
                : DockedQuestionOpenQuestionPreviewMermaidCommand(blockId));

    private void OpenDockedQuestionPreviewMermaid(bool option, long blockId)
    {
        if (FindDockedQuestionBinding(_questionBindings) is not { } binding)
        {
            return;
        }

        var prompt = binding.Prompt;
        var preview = option ? prompt.OptionPreview : prompt.QuestionPreview;
        if (preview.MarkdownDoc is not { } doc || !TryFindMermaidBlockSource(doc, blockId, out var source))
        {
            _statusMessage = "找不到对应的 Mermaid 图表";
            return;
        }

        OpenMermaidViewerSource(source);
    }

    private bool TryOpenPreviewImageLink(string address, string imageDirectory)
    {
        if (!TryResolveTranscriptImagePath(address, imageDirectory, out var fullPath) || !IsPreviewImagePath(fullPath))
        {
            return false;
        }

        try
        {
            var source = CushtyUI.Imaging.ImageSource.Load(fullPath);
            _composerImagePreviewVersion++;
            _composerImagePreview?.Dispose();
            _composerImagePreview = source;
            _composerImagePreviewCaption = Path.GetFileName(fullPath);
            _isComposerImagePreviewOpen = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ForgeLog.Warn("transcript.question_preview", $"无法打开预览图片 '{fullPath}': {ex.Message}", ex);
            return false;
        }
    }

    private static void RefreshQuestionPreview(
        ForgeQuestionPreviewState state,
        string? preview,
        string? previewFile,
        string? previewBefore,
        string workspace)
    {
        var key = string.Concat(
            preview ?? string.Empty,
            "\u001f",
            previewFile ?? string.Empty,
            "\u001f",
            previewBefore ?? string.Empty,
            "\u001f",
            workspace);
        if (string.Equals(state.Key, key, StringComparison.Ordinal))
        {
            return;
        }

        state.Key = key;
        state.Title = string.Empty;
        state.ResolvedFile = string.Empty;
        state.ImageDirectory = string.Empty;
        state.MarkdownText = string.Empty;
        state.MarkdownDoc = null;

        if (!string.IsNullOrWhiteSpace(previewFile))
        {
            state.Title = string.IsNullOrWhiteSpace(previewBefore)
                ? previewFile
                : previewBefore + " → " + previewFile;
            if (!string.IsNullOrWhiteSpace(workspace))
            {
                try
                {
                    var resolved = ResolveQuestionPreviewFile(workspace, previewFile);
                    state.ResolvedFile = resolved;
                    if (IsMarkdownPreviewPath(resolved))
                    {
                        const long maxPreviewBytes = 256 * 1024;
                        if (new FileInfo(resolved).Length <= maxPreviewBytes)
                        {
                            state.MarkdownText = File.ReadAllText(resolved);
                            state.ImageDirectory = Path.GetDirectoryName(resolved) ?? string.Empty;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    ForgeLog.Warn("transcript.question_preview", $"无法读取问题预览文件 '{previewFile}': {ex.Message}", ex);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(preview))
        {
            state.MarkdownText = preview;
        }

        if (!string.IsNullOrEmpty(state.MarkdownText))
        {
            var prepared = ForgeMath.ContainsMathDelimiters(state.MarkdownText)
                ? ForgeMath.PreprocessMarkdownForMath(state.MarkdownText)
                : state.MarkdownText;
            state.MarkdownDoc = ForgeMarkdownImages.Parse(prepared, linkInlineImages: true);
        }
    }

    private static string ResolveQuestionPreviewFile(string workspace, string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var combined = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var within = string.Equals(combined, root, comparison) ||
                     combined.StartsWith(root + Path.DirectorySeparatorChar, comparison) ||
                     combined.StartsWith(root + Path.AltDirectorySeparatorChar, comparison);
        if (!within)
        {
            throw new IOException("path is outside the workspace");
        }

        if (!File.Exists(combined))
        {
            throw new FileNotFoundException("file not found", combined);
        }

        return combined;
    }

    private static bool IsMarkdownPreviewPath(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".mdx", StringComparison.OrdinalIgnoreCase);

    [Command]
    private void DrawerGripDrag(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var drawerId = ForgeTranscript.DrawerSelectableId(rowIndex);
            var renderedHeight = BoundsOf(drawerId).Height;
            var contentHeight = BoundsOf(ForgeTranscript.DrawerContentId(rowIndex)).Height;
            ApplyTranscriptDrawerGripDrag(_transcriptItems[rowIndex], drawerId, renderedHeight, contentHeight);
        }
    }

    private void ApplyTranscriptDrawerGripDrag(
        ForgeTranscriptItem item,
        ElementId drawerId,
        float renderedHeight,
        float contentHeight)
    {
        if (_transcriptDrawerDrag.Phase == DragPhase.Down)
        {
            var available = BoundsOf(TranscriptListId).Height;
            var rendered = renderedHeight > 0f
                ? renderedHeight
                : item.DrawerHeight > 0f
                    ? item.DrawerHeight
                    : Math.Max(120f, (available > 0f ? available : 480f) * 0.4f);
            _drawerDragCeilingHeight = Math.Max(1f, contentHeight > 0f
                ? contentHeight
                : available > 220f ? available - 80f : 1200f);
            _drawerDragFloorHeight = Math.Min(120f, _drawerDragCeilingHeight);
            _drawerDragStartHeight = Math.Clamp(rendered, _drawerDragFloorHeight, _drawerDragCeilingHeight);
        }
        else if (_transcriptDrawerDrag.Phase == DragPhase.Move)
        {
            var deltaY = _transcriptDrawerDrag.WindowPoint.Y - _transcriptDrawerDrag.StartWindowPoint.Y;
            var nextHeight = Math.Clamp(_drawerDragStartHeight + deltaY, _drawerDragFloorHeight, _drawerDragCeilingHeight);
            if (item.DrawerHeight > 0f || Math.Abs(nextHeight - renderedHeight) >= 0.5f)
            {
                item.DrawerHeight = nextHeight;
            }

            var maxScroll = Math.Max(0f, contentHeight - nextHeight);
            if (ScrollOffsetOf(drawerId).Y > maxScroll)
            {
                ScrollTo(drawerId, maxScroll);
            }
        }
    }

    [Command]
    private void SubAgentDrawerGripDrag(int rowIndex)
    {
        if (GetTargetSubAgent() is { } sub && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            var drawerId = ForgeTranscript.DrawerSelectableId(rowIndex);
            var renderedHeight = BoundsOf(drawerId).Height;
            var contentHeight = BoundsOf(ForgeTranscript.DrawerContentId(rowIndex)).Height;
            ApplyTranscriptDrawerGripDrag(sub.Items[rowIndex], drawerId, renderedHeight, contentHeight);
        }
    }

    private void CloseOtherTurnDrawers(int exceptRowIndex, ForgeLiveSubAgent? owner)
    {
        if (owner is null)
        {
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                if (i == exceptRowIndex || !_transcriptItems.IsRealRow(i))
                {
                    continue;
                }

                var item = _transcriptItems[i];
                if (item.IsStepsExpanded)
                {
                    item.IsStepsExpanded = false;
                    item.ActiveClusterFirst = -1;
                    item.ActiveClusterCount = 0;
                    item.DrilledFromCluster = false;
                    item.ReleaseClosedDrawerDetails();
                }
            }

            return;
        }

        for (var i = 0; i < owner.Items.Count; i++)
        {
            if (i == exceptRowIndex)
            {
                continue;
            }

            var item = owner.Items[i];
            if (item.IsStepsExpanded)
            {
                item.IsStepsExpanded = false;
                item.ActiveClusterFirst = -1;
                item.ActiveClusterCount = 0;
                item.DrilledFromCluster = false;
                item.ReleaseClosedDrawerDetails();
            }
        }
    }

    private void LoadStepFromStoreIfNeeded(ForgeTranscriptItem item, int stepIndex, string? sessionId)
    {
        if (_backend is null || string.IsNullOrEmpty(sessionId) || item.Steps is not { } steps ||
            stepIndex < 0 || stepIndex >= steps.Count)
        {
            return;
        }

        var step = steps[stepIndex];
        if (!step.NeedsStoreLoad || step.IsStoreLoading)
        {
            return;
        }

        var backend = _backend;
        var sid = sessionId;
        var thinkingSeq = step.ThinkingSeq;
        var thinkingIndex = step.ThinkingBlockIndex;
        var argsSeq = step.ArgumentsSeq;
        var resultSeq = step.ResultSeq;
        var callId = step.Family == ForgeStepFamily.Thinking ? string.Empty : step.Id;
        step.IsStoreLoading = true;

        _ = Task.Run(async () =>
        {
            string? thinking = null;
            string? args = null;
            string? output = null;
            try
            {
                if (thinkingSeq > 0)
                {
                    thinking = await backend.ReadThinkingAsync(sid, thinkingSeq, thinkingIndex).ConfigureAwait(false);
                }

                if (argsSeq > 0 && !string.IsNullOrEmpty(callId))
                {
                    args = await backend.ReadToolArgumentsAsync(sid, argsSeq, callId).ConfigureAwait(false);
                }

                if (resultSeq > 0 && !string.IsNullOrEmpty(callId))
                {
                    output = await backend.ReadToolResultAsync(sid, resultSeq, callId).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    step.IsStoreLoading = false;
                    _statusMessage = Loc.Instance.Format("turn.detailReadFailed", ex.Message);
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
                step.IsStoreLoading = false;
                step.NeedsStoreLoad = false;
                if (thinking is not null)
                {
                    step.DetailText = thinking;
                }

                if (args is not null)
                {
                    step.ArgumentsText = args;
                }

                if (output is not null)
                {
                    step.OutputText = output;
                }
            });
        });
    }

    private void BeginLiveCompaction()
    {
        if (_backend is null || _activeLiveSession is not { } session)
        {
            return;
        }

        var selectedModel = GetComposerCurrentConfiguredModel();
        if (selectedModel is null || !selectedModel.IsConfigured)
        {
            _statusMessage = Loc.Instance["turn.compactionNoModel"];
            return;
        }

        var effort = _activeThinkingEfforts.Length > 0 ? _selectedThinkingEffort : selectedModel.DefaultThinking;
        var rootDefinition = BuildLiveRootDefinition(selectedModel, effort);
        var cancellation = new CancellationTokenSource();
        _composerCompactionCancellation = cancellation;
        _composerCompacting = true;
        _statusMessage = Loc.Instance["turn.compactionRunningStatus"];
        var settled = 0;
        var native = 0;
        var measured = 0;
        void Observe(AgentEvent ev)
        {
            if (ev is AgentContextMeasured context && string.Equals(context.AgentId, "root", StringComparison.Ordinal))
            {
                Volatile.Write(ref measured, 1);
            }

            if (ev is AgentCompactionEnded ended && ended.NativeJson is { Length: > 0 })
            {
                Volatile.Write(ref native, 1);
            }

            if (ev is AgentCompactionEnded or AgentCompactionFailed or AgentCompactionInterrupted)
            {
                Volatile.Write(ref settled, 1);
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend.CompactSessionAsync(
                    session,
                    selectedModel,
                    effort,
                    ev =>
                    {
                        Observe(ev);
                        EnqueueAgentEvent(ev, selectedModel, session.Id, 0);
                    },
                    rootDefinition,
                    cancellation.Token).ConfigureAwait(false);
                var seenSettled = Volatile.Read(ref settled) != 0;
                var seenNative = Volatile.Read(ref native) != 0;
                var seenMeasured = Volatile.Read(ref measured) != 0;
                EnqueueUiUpdate(() =>
                {
                    var isActive = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal);
                    if (isActive)
                    {
                        if (result is { } compacted)
                        {
                            if (!seenSettled && !seenNative)
                            {
                                AppendMainTranscriptNotice(
                                    Loc.Instance.Format(
                                        "turn.compacted",
                                        TextFormat.Number(compacted.TokensBefore),
                                        TextFormat.Number(compacted.TokensAfter)),
                                    isError: false);
                            }

                            if (!seenMeasured && !seenNative)
                            {
                                SetComposerContextTokens(compacted.TokensAfter);
                            }

                            _statusMessage = Loc.Instance["turn.compactionCompleted"];
                        }
                        else
                        {
                            if (!seenSettled)
                            {
                                AppendMainTranscriptNotice(Loc.Instance["compaction.row.failed"], isError: true);
                            }

                            _statusMessage = Loc.Instance["turn.compactionUnavailable"];
                        }
                    }

                    FinishComposerCompaction(session.Id, cancellation);
                });
            }
            catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
            {
                var seenSettled = Volatile.Read(ref settled) != 0;
                EnqueueUiUpdate(() =>
                {
                    var isActive = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal);
                    if (isActive)
                    {
                        if (!seenSettled)
                        {
                            AppendMainTranscriptNotice(
                                Loc.Instance.Format("compaction.manual.failed", Loc.Instance["compaction.manual.interrupted"]),
                                isError: true);
                        }

                        _statusMessage = Loc.Instance["subagent.stopped"];
                    }

                    FinishComposerCompaction(session.Id, cancellation);
                });
            }
            catch (Exception ex)
            {
                var seenSettled = Volatile.Read(ref settled) != 0;
                var noticeMessage = ex is CompactionFailedException { ErrorType: CompactionErrors.Interrupted }
                    ? Loc.Instance["compaction.manual.interrupted"]
                    : ex.Message;
                EnqueueUiUpdate(() =>
                {
                    var isActive = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal);
                    if (isActive)
                    {
                        if (!seenSettled)
                        {
                            AppendMainTranscriptNotice(
                                Loc.Instance.Format("compaction.manual.failed", noticeMessage),
                                isError: true);
                        }

                        _statusMessage = Loc.Instance.Format("compaction.manual.failed", ex.Message);
                    }

                    FinishComposerCompaction(session.Id, cancellation);
                });
            }
        });
    }

    private void FinishComposerCompaction(string sessionId, CancellationTokenSource cancellation)
    {
        if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
        {
            _composerCompacting = false;
            if (ReferenceEquals(_composerCompactionCancellation, cancellation))
            {
                _composerCompactionCancellation = null;
            }
        }
        else if (_composerSessionStates.TryGetValue(sessionId, out var cached) &&
                 ReferenceEquals(cached.CompactionCancellation, cancellation))
        {
            cached.Compacting = false;
            cached.CompactionCancellation = null;
        }

        cancellation.Dispose();
        SignalSessionIdle(sessionId);
        if (!_composerDisposed)
        {
            if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
            {
                ScheduleComposerNextPromptIfIdle();
            }
            else
            {
                TryDispatchBackgroundQueuedPrompt(sessionId);
            }

            FlushPendingSessionMessages(sessionId);
        }
    }

}

file static class ForgeLiveTranscriptExtensions
{
    public static bool SequencedUser(this ForgeTranscriptItem item) =>
        item.Kind == ForgeTranscriptRowKind.UserMessage && item.CanFork;
}

