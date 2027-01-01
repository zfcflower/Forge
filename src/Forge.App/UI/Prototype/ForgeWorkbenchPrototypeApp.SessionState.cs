using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.Core.Storage;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const int SessionUiStateLimit = 2;
    private const int MaxSessionScrollPositions = 32;

    private readonly record struct SavedScrollPosition(int TopRow, float TopWithin, bool WasAtEnd);

    private sealed class ForgeSessionUiState
    {
        public required string SessionId { get; set; }
        public SessionInfo? Session { get; set; }
        public required ForgeVirtualTranscriptList Items { get; set; }
        public ListRows Rows { get; set; } = new(estimate: 76f, capacity: 256);
        public int TopRow { get; set; }
        public float TopWithin { get; set; }
        public bool WasAtEnd { get; set; }
        public int ContextMenuRowIndex { get; set; } = -1;
        public ForgeLiveTurnState? LiveTurn { get; set; }
        public required List<ForgeLiveSubAgent> SubAgents { get; set; }
        public required Dictionary<string, ForgeLiveSubAgent> SubAgentsById { get; set; }
        public required Dictionary<string, (ForgeLiveSubAgent? Owner, int RowIndex)> BackgroundJobRows { get; set; }
        public required List<ForgeLiveQuestionBinding> QuestionBindings { get; set; }
        public required Dictionary<string, ForgeApprovalRecord> ApprovalRecords { get; set; }
        public int LiveTurnNumber { get; set; }
        public long TurnGeneration { get; set; }
        public DateTimeOffset? LastLiveUserMessageAt { get; set; }
        public long LiveOldestSeq { get; set; }
        public bool LiveHasOlderMessages { get; set; }
        public bool LiveLoadingOlderMessages { get; set; }
        public bool LiveOlderLoadFailed { get; set; }
        public int LiveHistoryPagesLoaded { get; set; }
        public long LiveTurnsBefore { get; set; }
        public IReadOnlyList<TurnMetric>? LiveSessionMetrics { get; set; }
        public ForgePendingRevert? PendingRevert { get; set; }
        public ForgeTranscriptItem? StandaloneCompactionRow { get; set; }
        public string StandaloneCompactionBuffer { get; set; } = string.Empty;
        public bool IsRunning { get; set; }
        public string? RunningLiveSessionId { get; set; }
        public List<string> SubAgentTabIds { get; set; } = [];
        public string? ActiveBottomSubAgentTabId { get; set; }
        public ForgeLiveSubAgent? SubAgentUsagePopup { get; set; }
        public bool LiveSessionLoading { get; set; }
        public bool HasBottomTabsSnapshot { get; set; }
        public List<WorkbenchTab> BottomTabs { get; set; } = [];
        public int ActiveBottomTabIndex { get; set; } = -1;
        public bool ShowBottomDock { get; set; } = true;
        public bool BottomDockMinimized { get; set; }
        public bool BottomGroupOpenWhileEmpty { get; set; }
        public bool IsBottomOverflowOpen { get; set; }
        public int BottomContextTabIndex { get; set; } = -1;
        public bool IsSubAgentsHistoryOpen { get; set; }
        public int SubAgentContextMenuRow { get; set; } = -1;

        public string ContextUsageLabel { get; set; } = string.Empty;
        public float ContextUsageRatio { get; set; }
        public int SessionInputTokens { get; set; }
        public int SessionOutputTokens { get; set; }
        public int SessionCacheReadTokens { get; set; }
        public int SessionCacheWriteTokens { get; set; }
        public int SessionCacheWrite1hTokens { get; set; }
        public string SessionCacheTtlLabel { get; set; } = string.Empty;
        public string SessionUsageLabel { get; set; } = string.Empty;
        public required List<ForgeComposerOption> LiveUsageDetailRows { get; set; }
        public required Dictionary<string, TokenUsage> LastAgentCumulativeUsage { get; set; }
        public required Dictionary<string, TimeSpan> LastAgentStreamElapsed { get; set; }
        public int? SessionSpillCount { get; set; }
        public long? SessionSpillBytes { get; set; }
        public int SessionTurnCount { get; set; }
        public long SessionTotalDurationMs { get; set; }
        public required Dictionary<string, int> SessionToolCallsByName { get; set; }
        public int ComposerHistoryTurnCount { get; set; }
        public bool ComposerHasContextMeasure { get; set; }
        public int ComposerContextTokens { get; set; }
        public int? ComposerUsableTokens { get; set; }
        public int? ComposerTriggerTokens { get; set; }
        public ForgeContextLevel ComposerContextLevel { get; set; }
        public string ComposerContextLabel { get; set; } = string.Empty;
        public string ComposerContextTooltip { get; set; } = string.Empty;
        public string ComposerUsageTooltip { get; set; } = string.Empty;
        public ProviderRateLimit? ComposerRateLimit { get; set; }
        public string? ComposerRateLimitProviderId { get; set; }
        public DateTimeOffset ComposerRateLimitObservedAt { get; set; }
        public bool ComposerCacheTtlMeasured { get; set; }
        public string ComposerCacheTtlValue { get; set; } = string.Empty;
        public string ComposerCacheTtlLabel { get; set; } = string.Empty;
        public string ComposerCacheTtlTooltip { get; set; } = string.Empty;
        public string ComposerQuotaLabel { get; set; } = string.Empty;
        public string ComposerQuotaTooltip { get; set; } = string.Empty;
        public required List<ForgeComposerHistoryEntry> SessionHistoryEntries { get; set; }
        public required List<string> PromptHistory { get; set; }
        public required List<string> PromptHistoryLabels { get; set; }
    }

    private sealed record QueuedApproval(string SessionId, ApprovalRequest Request);

    private readonly Dictionary<string, ForgeSessionUiState> _sessionUiStates = new(StringComparer.Ordinal);
    private readonly List<string> _sessionUiStateOrder = [];
    private readonly Dictionary<string, SavedScrollPosition> _evictedScrollPositions = new(StringComparer.Ordinal);
    private readonly List<string> _evictedScrollOrder = [];
    private readonly Dictionary<string, QueuedApproval> _queuedApprovals = new(StringComparer.Ordinal);

    /// <summary>The scratch state a parked session's view is bound through: the resident session's fields parked while the other view is drawn, and what to restore them to.</summary>
    private ForgeSessionUiState? _parkedSwapBuffer;
    private SessionInfo? _parkedSwapResidentSession;
    private bool _parkedSwapResidentReadOnly;
    private string _parkedSwapTarget = string.Empty;

    /// <summary>
    /// The resident session's usage-seed accounting, kept across a parked-view swap: the swap re-applies the same session's
    /// snapshot, and the seed state is not part of a snapshot - resetting it there would count an already-seeded turn twice.
    /// </summary>
    private bool _parkedSwapSeedLoadInProgress;
    private long _parkedSwapMaxMetricLastSeq;
    private (long LastSeq, long DurationMs)[] _parkedSwapSeedTurns = [];

    /// <summary>The status line of the session on screen, kept across a parked-view swap: a parked session's handlers report their own status and must not leave it on the window.</summary>
    private string _parkedSwapResidentStatusMessage = string.Empty;

    /// <summary>
    /// Binds a parked session's view to the window's fields so an event of that session is drawn into its own rows: the
    /// view is where a session that is not on screen keeps its live turn, its sub-agent rows and its bottom tabs, so the
    /// window comes back to a session whose turn kept going instead of one frozen at the moment it looked away.
    /// </summary>
    private bool EnterParkedSessionView(string sessionId)
    {
        if (_parkedSwapTarget.Length > 0 || !_sessionUiStates.TryGetValue(sessionId, out var view))
        {
            return false;
        }

        var resident = _parkedSwapBuffer ??= CreateEmptySessionSnapshot(_activeLiveSession?.Id ?? string.Empty);
        resident.SessionId = _activeLiveSession?.Id ?? string.Empty;
        CaptureSessionSnapshotInto(resident);
        _parkedSwapResidentSession = _activeLiveSession;
        _parkedSwapResidentReadOnly = _activeLiveSessionReadOnly;
        _parkedSwapTarget = sessionId;
        _parkedSwapResidentStatusMessage = _statusMessage;
        _parkedSwapSeedLoadInProgress = _usageSeedLoadInProgress;
        _parkedSwapMaxMetricLastSeq = _loadedMaxMetricLastSeq;
        _parkedSwapSeedTurns = [.. _liveTurnsDuringSeedLoad];
        _activeLiveSession = view.Session ?? FindLiveSessionInfoById(sessionId);
        _activeLiveSessionReadOnly = _activeLiveSession is not { } targetSession || targetSession.Status != SessionStatus.Active;
        ApplySessionSnapshot(view);
        AdoptLiveBackgroundJobsForSession(sessionId, notifyUi: false);
        return true;
    }

    private void ExitParkedSessionView()
    {
        var targetId = _parkedSwapTarget;
        if (targetId.Length == 0)
        {
            return;
        }

        _parkedSwapTarget = string.Empty;
        if (_sessionUiStates.TryGetValue(targetId, out var view))
        {
            CaptureSessionSnapshotInto(view);
        }

        _activeLiveSession = _parkedSwapResidentSession;
        _activeLiveSessionReadOnly = _parkedSwapResidentReadOnly;
        _parkedSwapResidentSession = null;
        _statusMessage = _parkedSwapResidentStatusMessage;
        if (_parkedSwapBuffer is { } resident)
        {
            ApplySessionSnapshot(resident);
            ReleaseSessionSnapshotReferences(resident);
            _usageSeedLoadInProgress = _parkedSwapSeedLoadInProgress;
            _loadedMaxMetricLastSeq = _parkedSwapMaxMetricLastSeq;
            _liveTurnsDuringSeedLoad.Clear();
            _liveTurnsDuringSeedLoad.AddRange(_parkedSwapSeedTurns);
            _parkedSwapSeedTurns = [];
        }

        AdoptLiveBackgroundJobsForSession(_activeLiveSession?.Id ?? string.Empty, notifyUi: false);
    }

    private static bool IsSubAgentBottomTab(WorkbenchTab tab) =>
        tab.Kind == WorkbenchTabKind.Conversation &&
        tab.Id.StartsWith("btab_sub_", StringComparison.Ordinal);

    private static ForgeSessionUiState CreateEmptySessionSnapshot(string sessionId) => new()
    {
        SessionId = sessionId,
        Items = new ForgeVirtualTranscriptList(),
        SubAgents = [],
        SubAgentsById = new Dictionary<string, ForgeLiveSubAgent>(StringComparer.Ordinal),
        BackgroundJobRows = new Dictionary<string, (ForgeLiveSubAgent? Owner, int RowIndex)>(StringComparer.Ordinal),
        QuestionBindings = [],
        ApprovalRecords = new Dictionary<string, ForgeApprovalRecord>(StringComparer.Ordinal),
        LiveUsageDetailRows = [],
        LastAgentCumulativeUsage = new Dictionary<string, TokenUsage>(StringComparer.Ordinal),
        LastAgentStreamElapsed = new Dictionary<string, TimeSpan>(StringComparer.Ordinal),
        SessionToolCallsByName = new Dictionary<string, int>(StringComparer.Ordinal),
        SessionHistoryEntries = [],
        PromptHistory = [],
        PromptHistoryLabels = [],
    };

    private static void ReleaseSessionSnapshotReferences(ForgeSessionUiState state)
    {
        state.Session = null;
        state.Items = new ForgeVirtualTranscriptList();
        state.LiveTurn = null;
        state.SubAgents.Clear();
        state.SubAgentsById.Clear();
        state.BackgroundJobRows.Clear();
        state.QuestionBindings.Clear();
        state.ApprovalRecords.Clear();
        state.LiveSessionMetrics = null;
        state.PendingRevert = null;
        state.StandaloneCompactionRow = null;
        state.StandaloneCompactionBuffer = string.Empty;
        state.SubAgentUsagePopup = null;
        state.BottomTabs.Clear();
        state.LiveUsageDetailRows.Clear();
        state.LastAgentCumulativeUsage.Clear();
        state.LastAgentStreamElapsed.Clear();
        state.SessionToolCallsByName.Clear();
        state.SessionHistoryEntries.Clear();
        state.PromptHistory.Clear();
        state.PromptHistoryLabels.Clear();
    }

    private ForgeSessionUiState CaptureSessionSnapshot(string sessionId)
    {
        var state = CreateEmptySessionSnapshot(sessionId);
        CaptureSessionSnapshotInto(state);
        return state;
    }

    private void CaptureSessionSnapshotInto(ForgeSessionUiState state, bool captureBottomTabs = true)
    {
        List<string>? subAgentTabIds = null;
        string? activeSubAgentTabId = null;
        if (captureBottomTabs)
        {
            subAgentTabIds = [];
            for (var i = 0; i < _bottomTabs.Count; i++)
            {
                var tab = _bottomTabs[i];
                if (!IsSubAgentBottomTab(tab))
                {
                    continue;
                }

                subAgentTabIds.Add(tab.Id);
                if (i == _activeBottomTabIndex)
                {
                    activeSubAgentTabId = tab.Id;
                }
            }
        }

        if (_activeLiveSession is { } activeSession &&
            string.Equals(activeSession.Id, state.SessionId, StringComparison.Ordinal))
        {
            state.Session = activeSession;
        }

        state.Items = _transcriptItems;
        state.Rows = _transcriptRows;
        state.TopRow = _transcriptRows.TopRow;
        state.TopWithin = _transcriptRows.TopWithin;
        state.WasAtEnd = _transcriptRows.AtEnd;
        state.ContextMenuRowIndex = _contextMenuRowIndex;
        state.LiveTurn = _liveTurn;
        state.SubAgents.Clear();
        state.SubAgents.AddRange(_liveSubAgentList);
        state.SubAgentsById.Clear();
        foreach (var pair in _liveSubAgentsById)
        {
            state.SubAgentsById[pair.Key] = pair.Value;
        }

        state.BackgroundJobRows.Clear();
        foreach (var pair in _backgroundJobRows)
        {
            state.BackgroundJobRows[pair.Key] = pair.Value;
        }

        state.QuestionBindings.Clear();
        state.QuestionBindings.AddRange(_questionBindings);
        state.ApprovalRecords.Clear();
        foreach (var pair in _approvalRecords)
        {
            state.ApprovalRecords[pair.Key] = pair.Value;
        }

        state.LiveTurnNumber = _liveTurnNumber;
        // The snapshot keeps this session's own round; the window field only mirrors whichever session is on screen.
        state.TurnGeneration = string.IsNullOrEmpty(state.SessionId)
            ? Interlocked.Read(ref _turnGeneration)
            : KnownTurnGeneration(state.SessionId);
        state.LastLiveUserMessageAt = _lastLiveUserMessageAt;
        state.LiveOldestSeq = _liveOldestSeq;
        state.LiveHasOlderMessages = _liveHasOlderMessages;
        state.LiveLoadingOlderMessages = _liveLoadingOlderMessages;
        state.LiveOlderLoadFailed = _liveOlderLoadFailed;
        state.LiveHistoryPagesLoaded = _liveHistoryPagesLoaded;
        state.LiveTurnsBefore = _liveTurnsBefore;
        state.LiveSessionMetrics = _liveSessionMetrics;
        state.PendingRevert = _pendingRevert;
        state.StandaloneCompactionRow = _standaloneCompactionRow;
        state.StandaloneCompactionBuffer = _standaloneCompactionBuffer.ToString();
        state.IsRunning = _isRunning;
        state.RunningLiveSessionId = _runningLiveSessionId;
        if (subAgentTabIds is not null)
        {
            state.SubAgentTabIds = subAgentTabIds;
            state.ActiveBottomSubAgentTabId = activeSubAgentTabId;
            state.HasBottomTabsSnapshot = true;
            state.BottomTabs.Clear();
            state.BottomTabs.AddRange(_bottomTabs);
            state.ActiveBottomTabIndex = _activeBottomTabIndex;
            state.ShowBottomDock = _showBottomDock;
            state.BottomDockMinimized = _bottomDockMinimized;
            state.BottomGroupOpenWhileEmpty = _bottomGroupOpenWhileEmpty;
            state.IsBottomOverflowOpen = _isBottomOverflowOpen;
            state.BottomContextTabIndex = _bottomContextTabIndex;
            state.IsSubAgentsHistoryOpen = _isSubAgentsHistoryOpen;
            state.SubAgentContextMenuRow = _subAgentContextMenuRow;
        }

        state.LiveSessionLoading = _liveSessionLoading;
        state.SubAgentUsagePopup = _subAgentUsagePopup;
        state.ContextUsageLabel = _contextUsageLabel;
        state.ContextUsageRatio = _contextUsageRatio;
        state.SessionInputTokens = _sessionInputTokens;
        state.SessionOutputTokens = _sessionOutputTokens;
        state.SessionCacheReadTokens = _sessionCacheReadTokens;
        state.SessionCacheWriteTokens = _sessionCacheWriteTokens;
        state.SessionCacheWrite1hTokens = _sessionCacheWrite1hTokens;
        state.SessionCacheTtlLabel = _sessionCacheTtlLabel;
        state.SessionUsageLabel = _sessionUsageLabel;
        state.LiveUsageDetailRows.Clear();
        state.LiveUsageDetailRows.AddRange(_liveUsageDetailRows);
        state.LastAgentCumulativeUsage.Clear();
        foreach (var pair in _lastAgentCumulativeUsage)
        {
            state.LastAgentCumulativeUsage[pair.Key] = pair.Value;
        }

        state.LastAgentStreamElapsed.Clear();
        foreach (var pair in _lastAgentStreamElapsed)
        {
            state.LastAgentStreamElapsed[pair.Key] = pair.Value;
        }

        state.SessionSpillCount = _sessionSpillCount;
        state.SessionSpillBytes = _sessionSpillBytes;
        state.SessionTurnCount = _sessionTurnCount;
        state.SessionTotalDurationMs = _sessionTotalDurationMs;
        state.SessionToolCallsByName.Clear();
        foreach (var pair in _sessionToolCallsByName)
        {
            state.SessionToolCallsByName[pair.Key] = pair.Value;
        }

        state.ComposerHistoryTurnCount = _composerHistoryTurnCount;
        state.ComposerHasContextMeasure = _composerHasContextMeasure;
        state.ComposerContextTokens = _composerContextTokens;
        state.ComposerUsableTokens = _composerUsableTokens;
        state.ComposerTriggerTokens = _composerTriggerTokens;
        state.ComposerContextLevel = _composerContextLevel;
        state.ComposerContextLabel = _composerContextLabel;
        state.ComposerContextTooltip = _composerContextTooltip;
        state.ComposerUsageTooltip = _composerUsageTooltip;
        state.ComposerRateLimit = _composerRateLimit;
        state.ComposerRateLimitProviderId = _composerRateLimitProviderId;
        state.ComposerRateLimitObservedAt = _composerRateLimitObservedAt;
        state.ComposerCacheTtlMeasured = _composerCacheTtlMeasured;
        state.ComposerCacheTtlValue = _composerCacheTtlValue;
        state.ComposerCacheTtlLabel = _composerCacheTtlLabel;
        state.ComposerCacheTtlTooltip = _composerCacheTtlTooltip;
        state.ComposerQuotaLabel = _composerQuotaLabel;
        state.ComposerQuotaTooltip = _composerQuotaTooltip;
        state.SessionHistoryEntries.Clear();
        state.SessionHistoryEntries.AddRange(_sessionHistoryEntries);
        state.PromptHistory.Clear();
        state.PromptHistory.AddRange(_promptHistory);
        state.PromptHistoryLabels.Clear();
        state.PromptHistoryLabels.AddRange(_promptHistoryLabels);
    }

    private void ApplySessionSnapshot(ForgeSessionUiState state)
    {
        _transcriptItems = state.Items;
        _transcriptRows = state.Rows;
        _contextMenuRowIndex = state.ContextMenuRowIndex;
        _liveTurn = state.LiveTurn;
        _liveSubAgentsById.Clear();
        foreach (var pair in state.SubAgentsById)
        {
            _liveSubAgentsById[pair.Key] = pair.Value;
        }

        _liveSubAgentList.Clear();
        _liveSubAgentList.AddRange(state.SubAgents);
        _backgroundJobRows.Clear();
        foreach (var pair in state.BackgroundJobRows)
        {
            _backgroundJobRows[pair.Key] = pair.Value;
        }

        _questionBindings.Clear();
        _questionBindings.AddRange(state.QuestionBindings);
        _approvalRecords.Clear();
        foreach (var pair in state.ApprovalRecords)
        {
            _approvalRecords[pair.Key] = pair.Value;
        }

        _liveTurnNumber = state.LiveTurnNumber;
        SetLiveTurnGeneration(state.SessionId, state.TurnGeneration);
        _lastLiveUserMessageAt = state.LastLiveUserMessageAt;
        _liveOldestSeq = state.LiveOldestSeq;
        _liveHasOlderMessages = state.LiveHasOlderMessages;
        _liveLoadingOlderMessages = state.LiveLoadingOlderMessages;
        _liveOlderLoadFailed = state.LiveOlderLoadFailed;
        _liveHistoryPagesLoaded = state.LiveHistoryPagesLoaded;
        _liveTurnsBefore = state.LiveTurnsBefore;
        _liveSessionMetrics = state.LiveSessionMetrics;
        _pendingRevert = state.PendingRevert;
        _standaloneCompactionRow = state.StandaloneCompactionRow;
        _standaloneCompactionBuffer.Clear();
        _standaloneCompactionBuffer.Append(state.StandaloneCompactionBuffer);
        _isRunning = state.IsRunning;
        _runningLiveSessionId = state.RunningLiveSessionId;
        _liveSessionLoading = state.LiveSessionLoading;
        _subAgentUsagePopup = state.SubAgentUsagePopup;
        _subAgentContextMenuRow = state.SubAgentContextMenuRow;
        if (state.HasBottomTabsSnapshot)
        {
            _bottomTabs.Clear();
            _bottomTabs.AddRange(state.BottomTabs);
            _activeBottomTabIndex = state.ActiveBottomTabIndex;
            _showBottomDock = state.ShowBottomDock;
            _bottomDockMinimized = state.BottomDockMinimized;
            _bottomGroupOpenWhileEmpty = state.BottomGroupOpenWhileEmpty;
            _isBottomOverflowOpen = state.IsBottomOverflowOpen;
            _bottomContextTabIndex = state.BottomContextTabIndex;
            _isSubAgentsHistoryOpen = state.IsSubAgentsHistoryOpen;
            NormalizeBottomGroupState();
        }
        _contextUsageLabel = state.ContextUsageLabel;
        _contextUsageRatio = state.ContextUsageRatio;
        _sessionInputTokens = state.SessionInputTokens;
        _sessionOutputTokens = state.SessionOutputTokens;
        _sessionCacheReadTokens = state.SessionCacheReadTokens;
        _sessionCacheWriteTokens = state.SessionCacheWriteTokens;
        _sessionCacheWrite1hTokens = state.SessionCacheWrite1hTokens;
        _sessionCacheTtlLabel = state.SessionCacheTtlLabel;
        _sessionUsageLabel = state.SessionUsageLabel;
        _liveUsageDetailRows.Clear();
        _liveUsageDetailRows.AddRange(state.LiveUsageDetailRows);
        _lastAgentCumulativeUsage.Clear();
        foreach (var pair in state.LastAgentCumulativeUsage)
        {
            _lastAgentCumulativeUsage[pair.Key] = pair.Value;
        }

        _lastAgentStreamElapsed.Clear();
        foreach (var pair in state.LastAgentStreamElapsed)
        {
            _lastAgentStreamElapsed[pair.Key] = pair.Value;
        }

        _sessionSpillCount = state.SessionSpillCount;
        _sessionSpillBytes = state.SessionSpillBytes;
        _sessionTurnCount = state.SessionTurnCount;
        _sessionTotalDurationMs = state.SessionTotalDurationMs;
        _sessionToolCallsByName.Clear();
        foreach (var pair in state.SessionToolCallsByName)
        {
            _sessionToolCallsByName[pair.Key] = pair.Value;
        }

        _composerHistoryTurnCount = state.ComposerHistoryTurnCount;
        _usageSeedLoadInProgress = false;
        _loadedMaxMetricLastSeq = 0;
        _liveTurnsDuringSeedLoad.Clear();
        _composerHasContextMeasure = state.ComposerHasContextMeasure;
        _composerContextTokens = state.ComposerContextTokens;
        _composerUsableTokens = state.ComposerUsableTokens;
        _composerTriggerTokens = state.ComposerTriggerTokens;
        _composerContextLevel = state.ComposerContextLevel;
        _composerContextLabel = state.ComposerContextLabel;
        _composerContextTooltip = state.ComposerContextTooltip;
        _composerUsageTooltip = state.ComposerUsageTooltip;
        _composerRateLimit = state.ComposerRateLimit;
        _composerRateLimitProviderId = state.ComposerRateLimitProviderId;
        _composerRateLimitObservedAt = state.ComposerRateLimitObservedAt;
        _composerCacheTtlMeasured = state.ComposerCacheTtlMeasured;
        _composerCacheTtlValue = state.ComposerCacheTtlValue;
        _composerCacheTtlLabel = state.ComposerCacheTtlLabel;
        _composerCacheTtlTooltip = state.ComposerCacheTtlTooltip;
        _composerQuotaLabel = state.ComposerQuotaLabel;
        _composerQuotaTooltip = state.ComposerQuotaTooltip;
        _sessionHistoryEntries.Clear();
        _sessionHistoryEntries.AddRange(state.SessionHistoryEntries);
        _promptHistory.Clear();
        _promptHistory.AddRange(state.PromptHistory);
        _promptHistoryLabels.Clear();
        _promptHistoryLabels.AddRange(state.PromptHistoryLabels);
        // The floating-transcript swap installs the resident composer state after restoring this snapshot;
        // refreshing here would price the resident readout with the target session's model selection. A parked-view
        // event swap is equally transient: refreshing on every background event is pure UI work for a view nobody sees.
        if (!ReferenceEquals(state, _floatingSwapSavedResident)
            && !ReferenceEquals(state, _parkedSwapBuffer)
            && _parkedSwapTarget.Length == 0)
        {
            RefreshComposerInstrumentReadout();
            RefreshComposerQuota();
        }
    }

    private void CaptureActiveSessionUiState(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var state = CaptureSessionSnapshot(sessionId);
        SeedSidebarAgentStates(sessionId, state.SubAgents);
        TrimTranscriptItemsForCache(_transcriptItems);
        TrimSubAgentsForCache(_liveSubAgentList);
        _transcriptItems = new ForgeVirtualTranscriptList();
        _transcriptRows = new ListRows(estimate: 76f, capacity: 256);
        _contextMenuRowIndex = -1;
        StoreSessionUiState(state);
        ScheduleIdleTrim();
    }

    private static void TrimTranscriptItemsForCache(ForgeVirtualTranscriptList items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (!items.IsRealRow(i))
            {
                continue;
            }

            TrimTranscriptItemForCache(items[i]);
        }
    }

    private static void TrimTranscriptItemListForCache(IReadOnlyList<ForgeTranscriptItem> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            TrimTranscriptItemForCache(items[i]);
        }
    }

    private static void TrimTranscriptItemForCache(ForgeTranscriptItem item)
    {
        ForgeMarkdownCache.Remove(item);
        item.MarkdownDoc = null;
        item.CompactionSummaryDoc = null;
        item.CachedBarSlots = null;
        item.CachedBarSlotCount = 0;
        item.CachedBarLabels = null;
        item.CachedBarVersion = -1;
        item.ReleaseClosedDrawerDetails();
        item.ReleaseUnboundThinkingDetails();
        ReleaseRowImages(item);
    }

    private static void ReleaseRowImages(ForgeTranscriptItem item)
    {
        if (item.Attachments is { } attachments)
        {
            for (var i = 0; i < attachments.Count; i++)
            {
                attachments[i].ReleaseImage();
            }
        }

        if (item.Steps is { } steps)
        {
            for (var s = 0; s < steps.Count; s++)
            {
                if (steps[s].Images is { } stepImages)
                {
                    for (var j = 0; j < stepImages.Count; j++)
                    {
                        stepImages[j].ReleaseImage();
                    }
                }
            }
        }
    }

    private static void TrimSubAgentsForCache(
        IReadOnlyList<ForgeLiveSubAgent> subAgents,
        Func<ForgeLiveSubAgent, bool>? skip = null)
    {
        for (var i = 0; i < subAgents.Count; i++)
        {
            if (skip is not null && skip(subAgents[i]))
            {
                continue;
            }

            TrimSubAgentItemsForCache(subAgents[i]);
        }
    }

    private static void TrimSubAgentItemsForCache(ForgeLiveSubAgent sub)
    {
        if (sub.Turn is null && !sub.IsInFlight)
        {
            sub.LastTurn = null;
        }

        var items = sub.Items;
        for (var j = 0; j < items.Count; j++)
        {
            TrimTranscriptItemForCache(items[j]);
        }
    }

    private void SaveEvictedScrollPosition(string sessionId, ForgeSessionUiState state)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        _evictedScrollPositions[sessionId] = new SavedScrollPosition(state.TopRow, state.TopWithin, state.WasAtEnd);
        _evictedScrollOrder.Remove(sessionId);
        _evictedScrollOrder.Add(sessionId);
        while (_evictedScrollOrder.Count > MaxSessionScrollPositions)
        {
            var oldest = _evictedScrollOrder[0];
            _evictedScrollOrder.RemoveAt(0);
            _evictedScrollPositions.Remove(oldest);
        }
    }

    private bool TryTakeEvictedScrollPosition(string sessionId, out int topRow, out float topWithin, out bool wasAtEnd)
    {
        if (_evictedScrollPositions.Remove(sessionId, out var saved))
        {
            _evictedScrollOrder.Remove(sessionId);
            topRow = saved.TopRow;
            topWithin = saved.TopWithin;
            wasAtEnd = saved.WasAtEnd;
            return true;
        }

        topRow = 0;
        topWithin = 0f;
        wasAtEnd = true;
        return false;
    }

    private void StoreSessionUiState(ForgeSessionUiState state)
    {
        _sessionUiStates[state.SessionId] = state;
        _sessionUiStateOrder.Remove(state.SessionId);
        _sessionUiStateOrder.Add(state.SessionId);
        EvictExcessSessionUiStates();
    }

    private void EvictExcessSessionUiStates()
    {
        var evictedAny = false;
        while (_sessionUiStates.Count > SessionUiStateLimit)
        {
            var evictId = FindEvictableSessionUiState();
            if (evictId is null)
            {
                break;
            }

            _sessionUiStateOrder.Remove(evictId);
            if (_sessionUiStates.Remove(evictId, out var evicted))
            {
                SaveEvictedScrollPosition(evictId, evicted);
                TrimTranscriptItemsForCache(evicted.Items);
                TrimSubAgentsForCache(evicted.SubAgents);
                ReleaseSessionSnapshotReferences(evicted);
            }

            EvictSessionAuxiliaryCaches(evictId);
            _backend?.MarkSessionClosedInUi(evictId);
            RemoveCachedComposerSessionState(evictId);
            ResolveQueuedInteractionsForDroppedSession(evictId);
            evictedAny = true;
        }

        if (evictedAny)
        {
            TrimIdleCaches();
        }
    }

    private void EvictSessionAuxiliaryCaches(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal)
            && !(_backend?.HasLiveWork(sessionId) ?? false))
        {
            if (_liveBackgroundJobsBySession.Remove(sessionId, out var jobs))
            {
                for (var i = 0; i < jobs.Count; i++)
                {
                    jobs[i].Body = null;
                    jobs[i].Tail = null;
                }
            }

            _selectedBackgroundJobBySession.Remove(sessionId);
            _bottomMinimizedBySession.Remove(sessionId);
            _sidebarAgentStates.Remove(sessionId);
        }
        else if (!(_backend?.HasLiveSubAgents(sessionId) ?? false))
        {
            _sidebarAgentStates.Remove(sessionId);
        }
    }

    private string? FindEvictableSessionUiState()
    {
        for (var i = 0; i < _sessionUiStateOrder.Count; i++)
        {
            var id = _sessionUiStateOrder[i];
            if (_sessionUiStates.TryGetValue(id, out var state) && !IsSessionUiStatePinned(state))
            {
                return id;
            }
        }

        return null;
    }

    private bool IsSessionUiStatePinned(ForgeSessionUiState state)
    {
        if (IsFloatingConversationTab(state.SessionId))
        {
            return true;
        }

        if (_backend is not null)
        {
            if (_backgroundTurnsRunning.ContainsKey(state.SessionId) || _backend.HasLiveWork(state.SessionId))
            {
                return true;
            }
        }
        else if (state.IsRunning || state.LiveTurn is { Finalized: false })
        {
            return true;
        }

        if (state.PendingRevert is not null)
        {
            return true;
        }

        if (_composerSessionStates.TryGetValue(state.SessionId, out var composer) &&
            composer.Queue is { Entries.Count: > 0 })
        {
            return true;
        }

        foreach (var queued in _queuedQuestions.Values)
        {
            if (string.Equals(queued.SessionId, state.SessionId, StringComparison.Ordinal) &&
                queued.Prompt.State == ForgeQuestionState.Pending)
            {
                return true;
            }
        }

        foreach (var approval in _queuedApprovals.Values)
        {
            if (string.Equals(approval.SessionId, state.SessionId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        for (var i = 0; i < state.QuestionBindings.Count; i++)
        {
            if (state.QuestionBindings[i].Prompt.State == ForgeQuestionState.Pending)
            {
                return true;
            }
        }

        foreach (var record in state.ApprovalRecords.Values)
        {
            if (record.Row.ApprovalState == ForgeApprovalState.Pending)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ends the running turn of a session that is not on screen inside its own view, so coming back to it finds the round
    /// finished with the reason it ended instead of a turn still marked running.
    /// </summary>
    private void ApplyParkedSessionTurnTerminal(
        string sessionId,
        long turnGeneration,
        ForgeTurnStatus status,
        string badge,
        string? footnote,
        string? errorText)
    {
        if (string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal) || !EnterParkedSessionView(sessionId))
        {
            return;
        }

        try
        {
            // The round is this session's own: comparing against the window field would compare it with whatever
            // session the window last showed and drop the terminal of a round that really is this session's.
            if (turnGeneration == KnownTurnGeneration(sessionId) &&
                _liveTurn is { Finalized: false } turn &&
                string.Equals(turn.SessionId, sessionId, StringComparison.Ordinal))
            {
                FinalizeLiveTurn(turn, status, badge, footnote, errorText);
            }
        }
        finally
        {
            ExitParkedSessionView();
        }
    }

    private void ResolveQueuedInteractionsForDroppedSession(string sessionId)
    {
        List<string>? questionIds = null;
        foreach (var kv in _queuedQuestions)
        {
            if (string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal) &&
                kv.Value.Prompt.State == ForgeQuestionState.Pending)
            {
                (questionIds ??= []).Add(kv.Key);
            }
        }

        if (questionIds is not null)
        {
            for (var i = 0; i < questionIds.Count; i++)
            {
                if (_queuedQuestions.Remove(questionIds[i], out var queued))
                {
                    _backend?.ResolveQuestion(queued.RequestId, UserQuestionResponse.Abandoned);
                }
            }

            RefreshPendingQuestionSessions();
        }

        List<string>? approvalIds = null;
        foreach (var kv in _queuedApprovals)
        {
            if (string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
            {
                (approvalIds ??= []).Add(kv.Key);
            }
        }

        if (approvalIds is not null)
        {
            for (var i = 0; i < approvalIds.Count; i++)
            {
                if (_queuedApprovals.Remove(approvalIds[i], out _))
                {
                    _backend?.ResolveApproval(approvalIds[i], allow: false);
                }
            }
        }
    }

    private bool TryRestoreSessionUiState(SessionInfo session)
    {
        if (!_sessionUiStates.Remove(session.Id, out var state))
        {
            return false;
        }

        _sessionUiStateOrder.Remove(session.Id);
        RestoreComposerSelectionForSession(session, state.LiveSessionMetrics);

        ApplySessionSnapshot(state);
        FlushDeferredLiveResponse();
        _liveSessionLoading = false;
        if (_transcriptItems.Count > 0 && !state.WasAtEnd)
        {
            // Left at its end, the list goes back there by itself (its rows came back with it); a place inside it is
            // asked for by the row that held the top of the view and how far into it the view started.
            _transcriptRows.ShowAtTop(Math.Clamp(state.TopRow, 0, _transcriptItems.Count - 1), Math.Max(0f, state.TopWithin));
        }

        if (!state.HasBottomTabsSnapshot)
        {
            for (var i = 0; i < state.SubAgentTabIds.Count; i++)
            {
                var tabId = state.SubAgentTabIds[i];
                ForgeLiveSubAgent? sub = null;
                for (var j = 0; j < _liveSubAgentList.Count; j++)
                {
                    if (string.Equals(_liveSubAgentList[j].BottomTabId, tabId, StringComparison.Ordinal))
                    {
                        sub = _liveSubAgentList[j];
                        break;
                    }
                }

                if (sub is not null)
                {
                    OpenSubAgentTab(sub, reveal: false);
                }
            }

            if (state.ActiveBottomSubAgentTabId is { } activeSubTabId)
            {
                var activeIndex = _bottomTabs.FindIndex(t => string.Equals(t.Id, activeSubTabId, StringComparison.Ordinal));
                if (activeIndex >= 0)
                {
                    _activeBottomTabIndex = activeIndex;
                    _showBottomDock = true;
                    _bottomDockMinimized = false;
                    _bottomGroupOpenWhileEmpty = false;
                }
            }
        }

        RestoreQueuedQuestionsForActiveSession();
        RestoreQueuedApprovalsForActiveSession();
        if (_liveTurn is null && (_backend?.GetSessionLiveState(session.Id).HasActiveTurn ?? false))
        {
            // A turn this parked view never saw - a delivered receipt turn, or one an automation started while the window
            // held no view of the session: its running header and the output still in flight come from the backend.
            AttachBackendLiveState(session);
            RestoreBackendPendingPrompts(session);
        }

        RefreshPendingQuestionSessions();
        BeginLoadStoredSubAgents(session);
        TryOpenPendingSidebarSubAgent(session);
        RefreshTelemetryText();
        RefreshLiveSidebarTree();
        if (state.IsRunning && !_isRunning)
        {
            TryDispatchNextQueuedPromptCore();
        }

        return true;
    }

    private void RefreshTranscriptLocalization()
    {
        _transcriptItems.RefreshLocalizedText();
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            RefreshSubAgentReadout(sub);
            var items = sub.Items;
            for (var j = 0; j < items.Count; j++)
            {
                items[j].RefreshLocalizedText();
            }
        }

        foreach (var state in _sessionUiStates.Values)
        {
            state.Items.RefreshLocalizedText();
            for (var i = 0; i < state.SubAgents.Count; i++)
            {
                var sub = state.SubAgents[i];
                RefreshSubAgentReadout(sub);
                var items = sub.Items;
                for (var j = 0; j < items.Count; j++)
                {
                    items[j].RefreshLocalizedText();
                }
            }
        }
    }

    private void DisposeSessionStateCaches()
    {
        foreach (var state in _sessionUiStates.Values)
        {
            TrimTranscriptItemsForCache(state.Items);
            TrimSubAgentsForCache(state.SubAgents);
            ReleaseSessionSnapshotReferences(state);
        }

        _sessionUiStates.Clear();
        _sessionUiStateOrder.Clear();
        _evictedScrollPositions.Clear();
        _evictedScrollOrder.Clear();
        _sidebarAgentStates.Clear();
        _liveBackgroundJobsBySession.Clear();
        _selectedBackgroundJobBySession.Clear();
        _bottomMinimizedBySession.Clear();
        _queuedApprovals.Clear();
        foreach (var state in _composerSessionStates.Values)
        {
            DisposeCachedComposerState(state);
        }

        _composerSessionStates.Clear();
        _composerSessionStateOrder.Clear();
        _floatingSwapSavedResidentBuffer = null;
        _parkedSwapBuffer = null;
        _parkedSwapResidentSession = null;
        _parkedSwapTarget = string.Empty;
        _parkedSwapSeedTurns = [];
    }

    private void RestoreQueuedApprovalsForActiveSession()
    {
        var sessionId = _activeLiveSession?.Id;
        if (string.IsNullOrEmpty(sessionId) || _queuedApprovals.Count == 0)
        {
            return;
        }

        List<string>? ids = null;
        foreach (var kv in _queuedApprovals)
        {
            if (string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal))
            {
                (ids ??= []).Add(kv.Key);
            }
        }

        if (ids is null)
        {
            return;
        }

        for (var i = 0; i < ids.Count; i++)
        {
            if (_queuedApprovals.Remove(ids[i], out var approval) && !_approvalRecords.ContainsKey(ids[i]))
            {
                ShowLiveApprovalRequestCore(sessionId, approval.Request, ids[i]);
            }
        }
    }
}
