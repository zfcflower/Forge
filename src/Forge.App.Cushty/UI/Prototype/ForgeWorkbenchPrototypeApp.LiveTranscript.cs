using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Tools;
using Forge.IO.Tools;
using Forge.Logging;
using Forge.Core.Storage;
using Forge.UI.Cushty;

using Forge.App.Localization;

namespace Forge.App.Cushty.UI.Prototype;

internal sealed class ForgeLiveStepState
{
    public required ForgeStepItem Item { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; set; }
    public bool IsTool { get; init; }
    public string? CallId { get; init; }
    public int QuestionRowIndex { get; set; } = -1;
    public string? PersistedThinkingDropped { get; set; }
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
    public ForgeTranscriptItem? MetaRow { get; set; }
    public int MetaRowIndex { get; set; } = -1;
    public int StageCount { get; set; }
    public int ProcessRowIndex { get; set; } = -1;
    public ForgeTranscriptItem? ProcessRow { get; set; }
    public List<ForgeLiveStepState> StageSteps { get; set; } = [];
    public List<ForgeStepItem> StageStepItems { get; set; } = [];
    public List<ForgeDurationSegment> StageSegments { get; set; } = [];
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
    public readonly StringBuilder TextBuffer = new();
    public DateTimeOffset ResponseStartedAt { get; set; }
    public long LastMarkdownTick { get; set; }
    public long LastThinkingTick { get; set; }
    public long LastSegmentTick { get; set; }
    public bool IsRunning { get; set; } = true;
    public bool IsStopping { get; set; }
    public StopReason StopReason { get; set; } = StopReason.EndTurn;
    public TokenUsage TurnUsage { get; set; } = TokenUsage.Empty;
    public bool HasTurnUsage { get; set; }
    public TokenUsage StartCumulativeUsage { get; set; } = TokenUsage.Empty;
    public TimeSpan StartStreamElapsed { get; set; }
    public TimeSpan StreamElapsed { get; set; }
    public bool HasError { get; set; }
    public string? ErrorText { get; set; }
    public string? FootnoteText { get; set; }
    public int FootnoteRowIndex { get; set; } = -1;
    public int DividerRowIndex { get; set; } = -1;
    public int RetryCount { get; set; }
    public long RetryWaitMs { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public int ActiveCompactionRowIndex { get; set; } = -1;
    public string? ActiveCompactionId { get; set; }
    public readonly StringBuilder CompactionBuffer = new();
    public long LastCompactionTick { get; set; }
    public bool HasAssistantOutput { get; set; }
    public bool Finalized { get; set; }
    public string? ModelBadge { get; init; }
    public List<ForgeQuestionPrompt> Questions { get; } = [];
    public bool IsSubAgent => Owner is not null;
    public List<ForgeTranscriptItem> Items => Owner?.Items ?? [];
    public ListRows Rows => Owner?.Rows ?? null!;
}

internal sealed class ForgeLiveSubAgent
{
    public required string ParentSessionId { get; init; }
    public string ParentAgentId { get; set; } = "root";
    public string ParentSessionTitle { get; init; } = string.Empty;
    public required string AgentId { get; init; }
    public required string ChildSessionId { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string Task { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string? ProviderId { get; init; }
    public ThinkingEffort? Thinking { get; init; }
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
    public int SpillCount { get; set; }
    public long SpillBytes { get; set; }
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
    public bool IsReadOnly { get; set; }
    public bool FromStoredRow { get; init; }
    public bool HistoryLoaded { get; set; }
    public bool IsResumed { get; set; }
    private bool _wasLiveThisRun;
    public bool WasLiveTab => _wasLiveThisRun || !FromStoredRow;
    public void MarkLiveThisRun() => _wasLiveThisRun = true;
    public string LastTask { get; set; } = string.Empty;
    public int RoundCounter { get; set; }
    public TokenUsage LastTurnUsage { get; set; } = TokenUsage.Empty;
    public TimeSpan LastStreamElapsed { get; set; }
    public TokenUsage RunStartCardUsage { get; set; } = TokenUsage.Empty;
    public TokenUsage RunStartLiveUsage { get; set; } = TokenUsage.Empty;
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
    public string? ActiveTabId => BottomTabId;
    public bool IsRunning => Status is SubAgentStatus.Queued or SubAgentStatus.Running;
    public bool CanStop => Status == SubAgentStatus.Running && !StopRequested;
    private bool _derivedNameResolved;
    private string? _derivedNameFromTask;
    private bool _displayNameResolved;
    private string? _displayName;

    /// <summary>Old <c>SessionTitles.NameFromTask(task, kind)</c>; null when the task has no readable words.</summary>
    public string? DerivedNameFromTask
    {
        get
        {
            if (!_derivedNameResolved)
            {
                _derivedNameResolved = true;
                _derivedNameFromTask = ForgeWorkbenchPrototypeApp.SidebarSessionNameFromTask(
                    Task,
                    Kind.Length == 0 ? null : Kind);
            }

            return _derivedNameFromTask;
        }
    }

    public string DisplayName
    {
        get
        {
            if (!_displayNameResolved)
            {
                _displayNameResolved = true;
                _displayName = DerivedNameFromTask ?? FallbackDisplayName(Kind, AgentId, ChildSessionId);
            }

            return _displayName ?? string.Empty;
        }
    }

    public string DerivedName => DisplayName;

    public string StatusText => OutcomeUnknown
        ? Loc.Instance["subagent.ended"]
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

    private string? _historyName;

    /// <summary>Finished menu row: a task-derived name already carries the task; the fallback appends a task summary.</summary>
    public string HistoryName => _historyName ??= Task.Length == 0 || DerivedNameFromTask is not null
        ? DisplayName
        : DisplayName + " · " + CompactForMenu(Task, 120);

    private string? _historyToolTip;
    private SubAgentStatus _historyToolTipStatus;
    private bool _historyToolTipUnknown;

    /// <summary>Finished menu tooltip: lived-in-this-run rows carry the fate words under the task (dot is brand-tinted).</summary>
    public string HistoryToolTip
    {
        get
        {
            if (_historyToolTip is null ||
                _historyToolTipStatus != Status ||
                _historyToolTipUnknown != OutcomeUnknown)
            {
                _historyToolTipStatus = Status;
                _historyToolTipUnknown = OutcomeUnknown;
                _historyToolTip = WasLiveTab ? Task + "\n" + StatusText : Task;
            }

            return _historyToolTip;
        }
    }

    private static string FallbackDisplayName(string kind, string agentId, string childSessionId)
    {
        var displayKind = kind.Length == 0 ? Loc.Instance["subagent.title"] : kind;
        if (agentId.Length == 0 || string.Equals(agentId, childSessionId, StringComparison.Ordinal))
        {
            return displayKind;
        }

        return agentId.StartsWith(displayKind, StringComparison.OrdinalIgnoreCase)
            ? agentId
            : displayKind + " · " + agentId;
    }

    // Port of Forge.App Transcript.Tools.Compact: one-line collapse + ellipsis, exact 1:1 utf16 text.
    private static string CompactForMenu(string text, int limit)
    {
        if (text.Length == 0 || limit <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= limit && !NeedsCompact(text))
        {
            return text;
        }

        Span<char> stack = limit <= 255 ? stackalloc char[256] : default;
        var builder = limit > 255 ? new StringBuilder(Math.Min(text.Length, limit)) : null;
        var length = 0;
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = length > 0;
                continue;
            }

            if (length + (pendingSpace ? 1 : 0) >= limit)
            {
                if (length > 0 && char.IsHighSurrogate(builder is null ? stack[length - 1] : builder[length - 1]))
                {
                    length--;
                    if (builder is not null)
                    {
                        builder.Length = length;
                    }
                }

                if (builder is null)
                {
                    stack[length++] = '…';
                }
                else
                {
                    builder.Append('…');
                }

                break;
            }

            if (pendingSpace)
            {
                if (builder is null)
                {
                    stack[length++] = ' ';
                }
                else
                {
                    builder.Append(' ');
                    length++;
                }

                pendingSpace = false;
            }

            if (builder is null)
            {
                stack[length++] = character;
            }
            else
            {
                builder.Append(character);
                length++;
            }
        }

        return builder is null ? new string(stack[..length]) : builder.ToString();
    }

    private static bool NeedsCompact(string text)
    {
        var previousSpace = true;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (ch != ' ' || previousSpace || i == text.Length - 1)
                {
                    return true;
                }

                previousSpace = true;
            }
            else
            {
                previousSpace = false;
            }
        }

        return false;
    }
}

internal sealed class ForgeLiveQuestionBinding
{
    public required string CallId { get; init; }
    public required string RequestId { get; set; }
    public required ForgeQuestionPrompt Prompt { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public int RowIndex { get; set; }
    public ForgeLiveSubAgent? Owner { get; init; }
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
    private readonly Dictionary<string, ForgeLiveSubAgent> _liveSubAgentsById = new(StringComparer.Ordinal);
    private readonly List<ForgeLiveSubAgent> _liveSubAgentList = [];
    private List<ForgeBackgroundJobItem> _liveBackgroundJobs = [];
    private readonly Dictionary<string, (ForgeLiveSubAgent? Owner, int RowIndex)> _backgroundJobRows = new(StringComparer.Ordinal);
    private readonly List<ForgeLiveQuestionBinding> _questionBindings = [];
    private readonly Dictionary<string, ForgeQueuedQuestion> _queuedQuestions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingQuestionSessionIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingTurnDoneSessions = new(StringComparer.Ordinal);
    private bool _windowActive = true;
    private readonly Dictionary<string, ForgeApprovalRecord> _approvalRecords = new(StringComparer.Ordinal);
    private int _liveTurnNumber;
    private long _turnGeneration;
    private DateTimeOffset? _lastLiveUserMessageAt;
    private long _liveOldestSeq;
    private bool _liveHasOlderMessages;
    private bool _liveLoadingOlderMessages;
    private bool _liveOlderLoadFailed;
    private int _liveHistoryPagesLoaded;
    private long _liveTurnsBefore;
    private string? _liveLoadedSessionId;
    private IReadOnlyList<TurnMetric>? _liveSessionMetrics;
    private const int LiveHistoryPageLimit = 8;
    private ForgePendingRevert? _pendingRevert;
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
        IReadOnlyList<ForgePickedMention> Mentions);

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
        int PreviousQueuePaused);

    private sealed record ForgeApprovalRecord(
        string Id,
        int RowIndex,
        ForgeTranscriptItem Row,
        ApprovalRequest Request);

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

        return sessionOwned || turnGeneration == 0 || turnGeneration == Interlocked.Read(ref _turnGeneration);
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
                        ProcessBackendSessionEntry(entry);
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

    private void ProcessBackendSessionEntry(object entry)
    {
        var targetSessionId = entry switch
        {
            PendingBackendDelta pending => pending.SessionId,
            StampedAgentEvent stampedEntry => stampedEntry.SessionId,
            _ => null,
        };
        if (!string.IsNullOrEmpty(targetSessionId) &&
            !string.Equals(_activeLiveSession?.Id, targetSessionId, StringComparison.Ordinal) &&
            IsFloatingConversationTab(targetSessionId) &&
            EnterFloatingTranscriptSession(targetSessionId))
        {
            try
            {
                ProcessBackendSessionEntry(entry);
            }
            finally
            {
                ExitFloatingTranscriptSession();
                InvalidateFloatingConversationWindow(targetSessionId);
            }

            return;
        }

        if (entry is PendingBackendDelta delta)
        {
            if (!IsCurrentLiveScope(delta.SessionId, delta.TurnGeneration, delta.SessionOwned))
            {
                TryBufferInactiveSessionEntry(delta.SessionId, delta);
                return;
            }

            var text = delta.Text.ToString();
            if (delta.IsCompaction)
            {
                HandleLiveCompactionDelta(delta.AgentId, text, delta.SessionOwned, delta.SessionId);
            }
            else if (delta.SessionOwned && delta.AgentId != "root")
            {
                if (_liveSubAgentsById.TryGetValue(delta.AgentId, out var child))
                {
                    if (delta.IsThinking)
                    {
                        HandleChildThinkingDelta(child, text);
                    }
                    else
                    {
                        HandleChildTextDelta(child, text);
                    }
                }
            }
            else if (delta.IsThinking)
            {
                HandleLiveThinkingDelta(delta.AgentId, text, sessionOwned: false, delta.SessionId);
            }
            else
            {
                HandleLiveTextDelta(delta.AgentId, text, sessionOwned: false, delta.SessionId);
            }
        }
        else if (entry is StampedAgentEvent stamped)
        {
            if (!IsCurrentLiveScope(stamped.SessionId, stamped.TurnGeneration, stamped.SessionOwned))
            {
                if (TryBufferInactiveSessionEntry(stamped.SessionId, stamped))
                {
                    return;
                }

                if (stamped.SessionOwned && stamped.Event is AgentBackgroundJobStarted
                        or AgentBackgroundJobProgress or AgentBackgroundJobFinished)
                {
                    HandleInactiveSessionBackgroundJobEvent(stamped.SessionId, stamped.Event);
                }

                return;
            }

            HandleComposerAgentEvent(stamped.Event);
            if (stamped.SessionOwned)
            {
                HandleSessionOwnedAgentEvent(stamped.SessionId, stamped.Event);
            }
            else
            {
                HandleRootAgentEvent(stamped.Event, stamped.SessionId);
            }
        }
    }

    private void ApplyTranscriptRowsClean(List<ForgeTranscriptItem> rows, SessionInfo? session)
    {
        _transcriptScrollPendingPx = 0f;
        _approvalRecords.Clear();
        PreservePendingQuestionBindings();
        _questionBindings.Clear();
        _liveTurn = null;
        _backgroundJobRows.Clear();
        _liveTurnNumber = 0;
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
                if (rows[i].SequencedUser())
                {
                    _lastLiveUserMessageAt = rows[i].Seq > 0 ? DateTimeOffset.UtcNow : _lastLiveUserMessageAt;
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
        ResetSessionUsageStats();
        SeedPromptHistoryFromTranscript();
        _transcriptRows.Reset(_transcriptItems.Count);
        if (_transcriptItems.Count > 0)
        {
            ScrollToRow(TranscriptListId, _transcriptItems.Count - 1);
        }

        RefreshTelemetryText();
        if (session is not null)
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
        if (_backend is null || _activeLiveSession is null || _liveLoadingOlderMessages || !_liveHasOlderMessages || _liveOldestSeq <= 1)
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
                        _liveSessionMetrics = null;
                        _statusMessage = Loc.Instance["session.noOlder"];
                        return;
                    }

                    // Skip a duplicate retain boundary if it is already present at the top.
                    var insertCount = mapped.Count;
                    if (_transcriptItems.Count > 0 && mapped[0].Kind == ForgeTranscriptRowKind.KeepBoundary &&
                        _transcriptItems[0].Kind == ForgeTranscriptRowKind.KeepBoundary &&
                        mapped[0].Seq == _transcriptItems[0].Seq)
                    {
                        mapped.RemoveAt(0);
                        insertCount = mapped.Count;
                    }

                    if (insertCount > 0)
                    {
                        _transcriptItems.InsertRange(0, mapped);
                        _transcriptRows.Insert(0, insertCount);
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

        _lastLiveUserMessageAt = now;
        if (!isSubAgent)
        {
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
            // Every Cushty turn resumes a fresh root instance whose counters start at zero, so the live turn's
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
            ModelBadge = FormatLiveModelBadge(model),
            StartCumulativeUsage = _lastAgentCumulativeUsage.TryGetValue(owner?.AgentId ?? "root", out var prevCum) ? prevCum : TokenUsage.Empty,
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
            var wasAtEnd = _transcriptRows.AtEnd;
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

            if (wasAtEnd)
            {
                ScrollToRow(TranscriptListId, _transcriptItems.Count - 1);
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

    private static IReadOnlyList<ForgeMessageAttachment> BuildLiveAttachments(IReadOnlyList<ContentBlock>? blocks)
    {
        if (blocks is null || blocks.Count == 0)
        {
            return [];
        }

        var list = new List<ForgeMessageAttachment>();
        var index = 0;
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ImageBlock img:
                    list.Add(new ForgeMessageAttachment
                    {
                        Id = "live_att_" + (index++).ToString(CultureInfo.InvariantCulture),
                        IsImage = true,
                        Name = img.Name ?? Loc.Instance["session.attachments.kind.image"],
                        MediaType = img.MediaType,
                        MetaText = img.Name ?? img.MediaType,
                        Base64Data = img.Data,
                        SourceBlock = block,
                    });
                    break;
                case FileBlock file:
                    list.Add(new ForgeMessageAttachment
                    {
                        Id = "live_att_" + (index++).ToString(CultureInfo.InvariantCulture),
                        IsImage = false,
                        Name = file.Name ?? Loc.Instance["files.name"],
                        MediaType = file.MediaType,
                        MetaText = file.MediaType,
                        Base64Data = file.Data,
                        SourceBlock = block,
                    });
                    break;
                case TextBlock text when TextAttachment.IsAttachment(text) && TextAttachment.TryParse(text.Text, out var name, out var bytes):
                    list.Add(new ForgeMessageAttachment
                    {
                        Id = "live_att_" + (index++).ToString(CultureInfo.InvariantCulture),
                        IsImage = false,
                        Name = name,
                        MediaType = "text/plain",
                        MetaText = FormatLiveByteSize(bytes),
                        SourceBlock = block,
                    });
                    break;
            }
        }

        return list;
    }

    private static string FormatLiveByteSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        >= 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " B",
    };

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
            TurnModelLabel = turn.ModelBadge,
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

    private void AddTurnRow(ForgeLiveTurnState turn, ForgeTranscriptItem row, bool scroll = true)
    {
        if (turn.Owner is { } owner)
        {
            LinkPreviousRail(owner.Items, row);
            owner.Items.Add(row);
            owner.Rows.Add(1);
            return;
        }

        var wasAtEnd = _transcriptRows.AtEnd;
        LinkPreviousRail(_transcriptItems, row);
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
        if (scroll && wasAtEnd)
        {
            ScrollToRow(TranscriptListId, _transcriptItems.Count - 1);
        }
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

    private void HandleLiveThinkingDelta(string agentId, string text, bool sessionOwned, string? sessionId)
    {
        var turn = ResolveLiveTurn(agentId, sessionId, sessionOwned);
        if (turn is null || turn.Finalized)
        {
            return;
        }

        SealLiveResponse(turn, intermediate: true);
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
            AddLiveStep(turn, state, forceRefresh: true);
        }

        turn.ThinkingBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - turn.LastThinkingTick < 80)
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
            return;
        }

        turn.StageCount++;
        // Each stage owns its lists: closed stage rows keep pointing at their own steps/segments while the next stage grows.
        turn.StageSteps = [];
        turn.StageStepItems = [];
        turn.StageSegments = [];
        var proc = new ForgeTranscriptItem
        {
            Id = "live_proc_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.TurnProcess,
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
            Segments = turn.StageSegments,
        };
        proc.SetRefresh(ForgeTranscriptRefreshKind.Stage);
        AddTurnRow(turn, proc);
        turn.StageRows.Add(proc);
        turn.ProcessRow = proc;
        turn.ProcessRowIndex = FindRowIndex(turn, proc);
        if (turn.MetaRow is not null)
        {
            turn.MetaRow.HasRailBelow = true;
        }
    }

    private void AddLiveStep(ForgeLiveTurnState turn, ForgeLiveStepState state, bool forceRefresh)
    {
        SealLiveResponse(turn, intermediate: true);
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

            var isAskUser = string.Equals(item.Title, AskUserTool.Name, StringComparison.Ordinal);
            var durMs = isAskUser && !isCompleted ? 0.0 : elapsed.TotalMilliseconds;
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

            if (!force && isCompleted && i < turn.StageSegments.Count && !turn.StageSegments[i].IsActive)
            {
                continue;
            }

            var bgJob = item.BackgroundJob;
            var segmentMs = bgJob is not null ? Math.Max(0.0, bgJob.Elapsed.TotalMilliseconds) : durMs;
            var durText = bgJob is not null
                ? bgJob.ElapsedText
                : ForgeTranscriptMapper.FormatElapsed(segmentMs / 1000.0);
            item.DurationText = durText;
            var label = item.Family == ForgeStepFamily.Thinking
                ? ForgeTranscriptLocalization.ThinkingName
                : ForgeTranscriptMapper.CompactSegmentLabel(item.Title);
            var preview = ForgeTranscriptMapper.BuildStepTooltip(item, i + 1, segmentMs);
            var seg = new ForgeDurationSegment(
                Family: item.Family,
                Label: label,
                Weight: (float)Math.Max(0.04, Math.Sqrt(Math.Max(0.04, segmentMs / 1000.0))),
                DurationText: durText,
                HasError: bgJob?.IsError ?? item.HasError,
                DurationMs: segmentMs,
                IsActive: bgJob?.IsRunning ?? activeIndex == i,
                IsFixed: bgJob is not null,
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
        proc.Segments = turn.StageSegments;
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
        else if (turn.ProcessRow is not null && turn.ProcessRow.IsStepsExpanded)
        {
            step.Item.DetailText = turn.ThinkingBuffer.ToString();
        }

        turn.OpenThinking = null;
        turn.ThinkingBuffer.Clear();
    }

    private void HandleLiveTextDelta(string agentId, string text, bool sessionOwned, string? sessionId)
    {
        var turn = ResolveLiveTurn(agentId, sessionId, sessionOwned);
        if (turn is null || turn.Finalized)
        {
            return;
        }

        if (turn.OpenThinking is not null)
        {
            CloseLiveThinking(turn, DateTimeOffset.UtcNow);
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
            turn.OpenResponseIndex = FindRowIndex(turn, row);
            turn.TextBuffer.Clear();
            turn.ResponseStartedAt = DateTimeOffset.UtcNow;
            turn.HasAssistantOutput = true;
        }

        turn.TextBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - turn.LastMarkdownTick < 33 && turn.OpenResponse.MarkdownDoc is not null)
        {
            return;
        }

        turn.LastMarkdownTick = nowTick;
        var raw = turn.TextBuffer.ToString();
        turn.OpenResponse.Text = raw;
        var prepared = ForgeMath.ContainsMathDelimiters(raw) ? ForgeMath.PreprocessMarkdownForMath(raw) : raw;
        turn.OpenResponse.MarkdownDoc = MarkdownDocument.Parse(prepared, turn.OpenResponse.MarkdownDoc, streaming: true);
        if (turn.Owner is null && _transcriptRows.AtEnd)
        {
            ScrollToRow(TranscriptListId, _transcriptItems.Count - 1);
        }
    }

    private static void SealLiveResponse(ForgeLiveTurnState turn, bool intermediate)
    {
        if (turn.OpenResponse is not { } row)
        {
            return;
        }

        var raw = turn.TextBuffer.ToString();
        var prepared = ForgeMath.ContainsMathDelimiters(raw) ? ForgeMath.PreprocessMarkdownForMath(raw) : raw;
        row.IsStreaming = false;
        row.Text = raw;
        row.MarkdownDoc = MarkdownDocument.Parse(prepared, row.MarkdownDoc, streaming: false);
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

    private void HandleRootAgentEvent(AgentEvent ev, string? sessionId = null)
    {
        if (!string.IsNullOrEmpty(sessionId) && _activeLiveSession is not null &&
            !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        var turn = _liveTurn;
        if (ev is AgentContextMeasured measured && ev.AgentId == "root")
        {
            HandleLiveContextMeasured(measured, turn?.Model);
            return;
        }

        var resolvedSessionId = _activeLiveSession?.Id ?? turn?.SessionId ?? sessionId ?? string.Empty;
        switch (ev)
        {
            case AgentTextDelta delta when delta.AgentId == "root":
                HandleLiveTextDelta(delta.AgentId, delta.Text, false, resolvedSessionId);
                return;
            case AgentThinkingDelta thinking when thinking.AgentId == "root":
                HandleLiveThinkingDelta(thinking.AgentId, thinking.Text, false, resolvedSessionId);
                return;
            case AgentCompactionDelta compaction when compaction.AgentId == "root":
                HandleLiveCompactionDelta(compaction.AgentId, compaction.Text, false, resolvedSessionId);
                return;
        }

        if (turn is null || turn.Finalized)
        {
            if (ev is AgentCompactionStarted or AgentCompactionEnded or AgentCompactionFailed or AgentCompactionInterrupted)
            {
                HandleStandaloneCompactionEvent(ev);
                return;
            }

            if (ev is AgentSubAgentStarted || ev is AgentSubAgentFinished || ev is AgentSubAgentQueued ||
                ev is AgentSubAgentRunning || ev is AgentSubAgentSteered || ev is AgentSubAgentFollowUpQueued ||
                ev is AgentBackgroundJobStarted || ev is AgentBackgroundJobProgress || ev is AgentBackgroundJobFinished)
            {
                HandleSessionOwnedAgentEvent(resolvedSessionId, ev);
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
                if (turn.UserRow is not null)
                {
                    turn.UserRow.Seq = persisted.Seq;
                    // Only the person's own message forks or reverts a session: a delivered receipt is a notice, not a prompt.
                    if (!turn.IsSubAgent && persisted.Seq > 0 && turn.UserRow.Kind == ForgeTranscriptRowKind.UserMessage)
                    {
                        turn.UserRow.CanFork = true;
                        turn.UserRow.CanRevert = true;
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
            case AgentRateLimitUpdated:
                break;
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
            case AgentBackgroundJobStarted or AgentBackgroundJobProgress or AgentBackgroundJobFinished:
                HandleLiveBackgroundJob(turn, ev);
                break;
            case AgentSubAgentStarted or AgentSubAgentQueued or AgentSubAgentRunning or AgentSubAgentSteered
                or AgentSubAgentFollowUpQueued or AgentSubAgentFinished:
                HandleSessionOwnedAgentEvent(sessionId, ev);
                break;
        }
    }

    private void HandleLiveContextMeasured(AgentContextMeasured measured, ForgeConfiguredModel? model)
    {
        var contextWindow = model?.ContextWindowTokens ?? 200_000;
        ApplyLiveContextMeasured(measured.ContextTokens, measured.UsableTokens, measured.CacheTtl, contextWindow, measured.TriggerTokens);
        var measuredDelta = NoteLiveUsageDelta(measured.AgentId, measured.Usage, contextWindow);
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
            _sessionLastTurnUsage = delta;
            RebuildDetailedUsageRows();
        }
    }

    private void HandleLiveToolStarted(ForgeLiveTurnState turn, AgentToolStarted started)
    {
        SealLiveResponse(turn, intermediate: true);
        CloseLiveThinking(turn, DateTimeOffset.UtcNow);

        ForgeQuestionPrompt? question = null;
        ForgeTranscriptItem? questionRow = null;
        if (string.Equals(started.Call.Name, AskUserTool.Name, StringComparison.Ordinal) &&
            ForgeQuestionParser.TryCreatePrompt(string.Empty, turn.SessionId, started.Call.ArgumentsJson) is { } prompt)
        {
            SealLiveStage(turn);
            question = prompt;
            questionRow = new ForgeTranscriptItem
            {
                Id = started.Call.Id + "_question",
                Kind = ForgeTranscriptRowKind.QuestionCard,
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Question = prompt,
                QuestionPrompt = prompt.Questions.Count > 0 ? prompt.Questions[0].Question : string.Empty,
                QuestionIsAnswered = false,
            };
            questionRow.SetRefresh(ForgeTranscriptRefreshKind.Question);
            AddTurnRow(turn, questionRow);
            turn.Questions.Add(prompt);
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
            ArgumentsText = started.Call.ArgumentsJson,
            ArgumentsSeq = started.MessageSeq,
            TargetPath = ForgeTranscriptMapper.ExtractPathArgument(started.Call.ArgumentsJson),
            Question = question,
        };
        var state = new ForgeLiveStepState
        {
            Item = stepItem,
            StartedAt = DateTimeOffset.UtcNow,
            IsTool = true,
            CallId = started.Call.Id,
        };
        if (question is not null)
        {
            // Question card appears before the step's stage; remember its row and bind on the handler callback.
            state.QuestionRowIndex = FindRowIndex(turn, questionRow!);
            _questionBindings.Add(new ForgeLiveQuestionBinding
            {
                CallId = started.Call.Id,
                RequestId = string.Empty,
                Prompt = question,
                SessionId = turn.SessionId,
                RowIndex = state.QuestionRowIndex,
                Owner = turn.Owner,
            });
        }

        turn.ToolStepsById[started.Call.Id] = state;
        AddLiveStep(turn, state, forceRefresh: true);
    }

    private static void FindLiveStepTool(ForgeLiveTurnState turn, string callId, out ForgeLiveStepState? state)
    {
        turn.ToolStepsById.TryGetValue(callId, out state);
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

    private static void HandleLiveToolProgress(ForgeLiveTurnState turn, AgentToolProgress progress)
    {
        FindLiveStepTool(turn, progress.Call.Id, out var state);
        if (state is null)
        {
            return;
        }

        state.Item.ProgressTail = progress.Tail;
    }

    private static void HandleLiveInnerToolFinished(ForgeLiveTurnState turn, AgentInnerToolFinished inner)
    {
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

        if (SpillNote.TryParse(finished.Result.Content, out var savedOutput, out _))
        {
            item.SavedOutputPath = savedOutput;
        }

        item.Images = BuildLiveAttachments(finished.Result.Blocks);
        if (item.Images is { Count: 0 })
        {
            item.Images = null;
        }

        state.Item.TargetSummary = string.IsNullOrEmpty(item.TargetSummary)
            ? ForgeTranscriptMapper.SummarizeArguments(finished.Call.ArgumentsJson, 160)
            : item.TargetSummary;

        if (item.Question is not null)
        {
            ApplyQuestionResponse(item.Question, finished.Result);
            UpdateQuestionRowForPrompt(turn, item.Question);
        }

        if (turn.IsSubAgent)
        {
            turn.Owner!.ToolCalls++;
            if (SpillNote.TryParse(finished.Result.Content, out _, out var childSpill))
            {
                turn.Owner.SpillCount++;
                turn.Owner.SpillBytes += childSpill;
            }

            RefreshSubAgentReadout(turn.Owner);
        }
        else
        {
            if (finished.Executed)
            {
                _sessionToolCalls++;
                if (!string.IsNullOrEmpty(finished.Call.Name))
                {
                    _sessionToolCallsByName[finished.Call.Name] =
                        _sessionToolCallsByName.TryGetValue(finished.Call.Name, out var prev) ? prev + 1 : 1;
                }
            }

            if (SpillNote.TryParse(finished.Result.Content, out _, out var spillBytes))
            {
                _sessionSpillCount++;
                _sessionSpillBytes += spillBytes;
            }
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

    private static void HandleLiveAssistantPersisted(ForgeLiveTurnState turn, AgentAssistantPersisted persisted)
    {
        if (turn.UnboundThinking.Count > 0)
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

            if (turn.OpenThinking is null)
            {
                turn.UnboundThinking.Clear();
            }
        }

        // Tool arguments carried by this stored assistant message become lazy when a call id is known.
        foreach (var kv in turn.ToolStepsById)
        {
            var state = kv.Value;
            if (state.Item.ArgumentsSeq == persisted.Seq && state.Item.Question is null && persisted.Seq > 0)
            {
                state.Item.ArgumentsText = null;
                state.Item.NeedsStoreLoad = true;
            }
        }
    }

    private static void HandleLiveToolPersisted(ForgeLiveTurnState turn, AgentToolPersisted persisted)
    {
        FindLiveStepTool(turn, persisted.CallId, out var state);
        if (state is null)
        {
            return;
        }

        state.Item.ResultSeq = persisted.Seq;
        if (state.Item.Question is null)
        {
            state.Item.OutputText = null;
            state.Item.DetailText = null;
            state.Item.ScriptReport = null;
            state.Item.ScriptReportSource = null;
            state.Item.NeedsStoreLoad = true;
        }

        state.Item.ProgressTail = null;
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
        CloseLiveThinking(turn, DateTimeOffset.UtcNow);
        SealLiveStage(turn);
        row.HasRailAbove = true;
        AddTurnRow(turn, row);
    }

    private static ForgeTranscriptItem BuildSyntheticNoticeItem(
        ForgeSyntheticNoticeContent content,
        string id,
        DateTimeOffset at = default,
        int round = 0)
    {
        var tone = content.ReviewVerdict switch
        {
            Forge.Core.Tools.ReviewVerdict.Approve => ForgeTone.Success,
            Forge.Core.Tools.ReviewVerdict.RequestChanges => ForgeTone.Warning,
            Forge.Core.Tools.ReviewVerdict.Unstructured => ForgeTone.Neutral,
            _ => content.Tone switch
            {
                ForgeSyntheticTone.Completed => ForgeTone.Success,
                ForgeSyntheticTone.Warning => ForgeTone.Warning,
                ForgeSyntheticTone.Error => ForgeTone.Error,
                _ => ForgeTone.Brand,
            },
        };
        return new ForgeTranscriptItem
        {
            Id = id,
            Kind = ForgeTranscriptRowKind.SyntheticNotice,
            At = at,
            Round = round,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Text = content.Body,
            NoticeTitle = content.Heading,
            NoticeDetail = content.Detail,
            NoticeTooltip = content.Tooltip,
            NoticeTargetId = content.TargetId,
            NoticeTargetIsSubAgent = content.TargetIsSubAgent,
            NoticeTone = tone,
            IsError = content.IsError,
            IsReviewApproved = content.IsReviewApproved,
            IsReviewChangesRequested = content.IsReviewChangesRequested,
            IsReviewUnstructured = content.IsReviewUnstructured,
        };
    }

    private void HandleLiveCompactionStarted(ForgeLiveTurnState turn, AgentCompactionStarted started)
    {
        SealLiveResponse(turn, intermediate: true);
        CloseLiveThinking(turn, DateTimeOffset.UtcNow);
        SealLiveStage(turn);
        var id = Guid.NewGuid().ToString("N")[..8];
        var row = new ForgeTranscriptItem
        {
            Id = "live_comp_" + id,
            Kind = ForgeTranscriptRowKind.CompactionDivider,
            Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            CompactionKind = ForgeCompactionKind.Running,
            CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Running),
            CompactionLiveId = id,
            HasRailAbove = true,
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction);
        AddTurnRow(turn, row);
        turn.ActiveCompactionId = id;
        turn.ActiveCompactionRowIndex = FindRowIndex(turn, row);
        turn.CompactionBuffer.Clear();
    }

    private void HandleLiveCompactionDelta(string agentId, string text, bool sessionOwned, string? sessionId)
    {
        var turn = ResolveLiveTurn(agentId, sessionId, sessionOwned);
        if (turn is null || turn.ActiveCompactionRowIndex < 0)
        {
            return;
        }

        turn.CompactionBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - turn.LastCompactionTick < 80)
        {
            return;
        }

        turn.LastCompactionTick = nowTick;
        if (turn.Owner is { } owner)
        {
            if (turn.ActiveCompactionRowIndex < owner.Items.Count)
            {
                var row = owner.Items[turn.ActiveCompactionRowIndex];
                row.CompactionStreamingText = turn.CompactionBuffer.ToString();
            }
        }
        else if (turn.ActiveCompactionRowIndex < _transcriptItems.Count)
        {
            var row = _transcriptItems[turn.ActiveCompactionRowIndex];
            row.CompactionStreamingText = turn.CompactionBuffer.ToString();
        }
    }

    private void HandleLiveCompactionEnded(ForgeLiveTurnState turn, AgentCompactionEnded ended)
    {
        var row = GetTurnRow(turn, turn.ActiveCompactionRowIndex);
        if (row is not null)
        {
            row.CompactionKind = ForgeCompactionKind.Divider;
            row.CompactionTitle = Loc.Instance["compaction.marker.title"];
            row.CompactionSummary = ended.Text;
            row.CompactionSummaryDoc = null;
            ForgeMarkdownCache.Remove(row);
            row.CompactionStreamingText = string.Empty;
            row.CompactionKeepSeq = ended.KeepSeq;
            row.CompactionUsageText = FormatCompactionUsage(ended.Usage);
            row.IsCompactionExpanded = false;
            row.Text = ended.Text;
            var endedUsage = ended.Usage;
            row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(endedUsage, null, ended.Text));
        }

        // The previous completed compaction row becomes superseded.
        MarkOlderCompactionsSuperseded(turn, row);
        turn.ActiveCompactionRowIndex = -1;
        turn.ActiveCompactionId = null;
        turn.CompactionBuffer.Clear();

        if (ended.KeepSeq is { } keepSeq)
        {
            InsertLiveKeepBoundary(turn, keepSeq);
        }
    }

    private void HandleLiveCompactionFailed(ForgeLiveTurnState turn, AgentCompactionFailed failed)
    {
        var interrupted = string.Equals(failed.ErrorType, "compaction.interrupted", StringComparison.Ordinal);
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
        var row = GetTurnRow(turn, turn.ActiveCompactionRowIndex);
        if (row is null)
        {
            row = new ForgeTranscriptItem
            {
                Id = "live_comp_" + Guid.NewGuid().ToString("N")[..8],
                Kind = ForgeTranscriptRowKind.CompactionDivider,
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                HasRailAbove = true,
            };
            AddTurnRow(turn, row);
        }

        row.CompactionKind = kind;
        row.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(kind);
        row.CompactionError = kind == ForgeCompactionKind.Interrupted && string.IsNullOrWhiteSpace(error)
            ? CompactionStrings.CompactionManualInterrupted
            : error;
        row.CompactionStreamingText = string.Empty;
        row.CompactionUsageText = FormatCompactionUsage(usage);
        row.Text = row.CompactionError;
        var rawError = error;
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(usage, rawError, row.CompactionSummary));
        turn.ActiveCompactionRowIndex = -1;
        turn.ActiveCompactionId = null;
        turn.CompactionBuffer.Clear();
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

    private void MarkOlderCompactionsSuperseded(ForgeLiveTurnState? turn, ForgeTranscriptItem? except)
    {
        if (turn?.Owner is { } owner)
        {
            for (var i = 0; i < owner.Items.Count; i++)
            {
                var item = owner.Items[i];
                if (item.Kind == ForgeTranscriptRowKind.CompactionDivider && item.CompactionKind == ForgeCompactionKind.Divider && !ReferenceEquals(item, except))
                {
                    item.CompactionKind = ForgeCompactionKind.Superseded;
                    item.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Superseded);
                    item.IsCompactionExpanded = false;
                    item.ReleaseClosedDrawerDetails();
                }
            }

            return;
        }

        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.CompactionDivider && item.CompactionKind == ForgeCompactionKind.Divider && !ReferenceEquals(item, except))
            {
                item.CompactionKind = ForgeCompactionKind.Superseded;
                item.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Superseded);
                item.IsCompactionExpanded = false;
                item.ReleaseClosedDrawerDetails();
            }
        }
    }

    private void InsertLiveKeepBoundary(ForgeLiveTurnState turn, long keepSeq)
    {
        if (turn.Owner is { } owner)
        {
            for (var i = 0; i < owner.Items.Count; i++)
            {
                if (owner.Items[i].Seq == keepSeq && owner.Items[i].Kind != ForgeTranscriptRowKind.KeepBoundary)
                {
                    var keepRow = new ForgeTranscriptItem
                    {
                        Id = "keep_" + keepSeq.ToString(CultureInfo.InvariantCulture),
                        Kind = ForgeTranscriptRowKind.KeepBoundary,
                        Seq = keepSeq,
                        Text = ForgeTranscriptLocalization.KeepBoundary,
                    };
                    keepRow.SetRefresh(ForgeTranscriptRefreshKind.KeepBoundary);
                    owner.Items.Insert(i, keepRow);
                    owner.Rows.Insert(i, 1);
                    return;
                }
            }

            return;
        }

        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.KeepBoundary && item.Seq == keepSeq)
            {
                return;
            }

            if (item.Seq == keepSeq && item.Kind != ForgeTranscriptRowKind.KeepBoundary)
            {
                var keepRow = new ForgeTranscriptItem
                {
                    Id = "keep_" + keepSeq.ToString(CultureInfo.InvariantCulture),
                    Kind = ForgeTranscriptRowKind.KeepBoundary,
                    Seq = keepSeq,
                    Text = ForgeTranscriptLocalization.KeepBoundary,
                };
                keepRow.SetRefresh(ForgeTranscriptRefreshKind.KeepBoundary);
                _transcriptItems.InsertRange(i, [keepRow]);
                _transcriptRows.Insert(i, 1);
                return;
            }
        }
    }

    private void HandleLiveBackgroundJob(ForgeLiveTurnState turn, AgentEvent ev)
    {
        switch (ev)
        {
            case AgentBackgroundJobStarted started:
            {
                var job = AddLiveBackgroundJobStarted(
                    started.JobId,
                    started.Kind,
                    started.Description,
                    started.SessionId,
                    started.ResolvedOwnerSessionId,
                    started.AgentId,
                    started.CallId,
                    started.StartedAt);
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
                var job = FindLiveBackgroundJob(progress.JobId);
                if (job is null)
                {
                    break;
                }

                job.Tail = progress.Tail;
                UpdateLiveBackgroundJobRow(job);
                RefreshLiveStage(turn, force: false);
                break;
            }
            case AgentBackgroundJobFinished finished:
            {
                var job = FinishLiveBackgroundJob(
                    finished.JobId,
                    finished.Kind,
                    finished.Description,
                    finished.SessionId,
                    finished.ResolvedOwnerSessionId,
                    finished.AgentId,
                    finished.CallId,
                    finished.State,
                    finished.Elapsed,
                    finished.Body,
                    finished.IsError);
                UpdateLiveBackgroundJobRow(job);
                RefreshLiveStage(turn, force: true);
                break;
            }
        }
    }

    private ForgeBackgroundJobItem? FindLiveBackgroundJob(string jobId)
    {
        for (var i = 0; i < _liveBackgroundJobs.Count; i++)
        {
            if (string.Equals(_liveBackgroundJobs[i].JobId, jobId, StringComparison.Ordinal))
            {
                return _liveBackgroundJobs[i];
            }
        }

        return null;
    }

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
            row.BackgroundJobTail = job.Tail ?? job.Body;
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
            BackgroundJobTail = job.Tail ?? job.Body,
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
        var contextWindow = turn.Model?.ContextWindowTokens ?? 200_000;
        if (!turn.IsSubAgent)
        {
            var delta = NoteLiveUsageDelta(completed.AgentId, completed.Usage, contextWindow);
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
            var delta = SinceUsage(completed.Usage, child.LastTurnUsage);
            child.LastTurnUsage = completed.Usage;
            AddTurnUsageDelta(turn, delta);
            NoteChildLiveUsage(child, completed.Usage);
            turn.StreamElapsed = completed.StreamElapsed - turn.StartStreamElapsed;
            if (turn.StreamElapsed < TimeSpan.Zero)
            {
                turn.StreamElapsed = TimeSpan.Zero;
            }

            child.LastStreamElapsed = completed.StreamElapsed;
            child.CompletedTurns++;
            if (completed.EndedAt > completed.StartedAt)
            {
                child.CompletedDuration += completed.EndedAt - completed.StartedAt;
            }
            else if (turn.EndedAt is { } endedAt && endedAt > turn.StartedAt)
            {
                child.CompletedDuration += endedAt - turn.StartedAt;
            }
        }

        turn.StopReason = completed.Stop;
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
            if (item.Question is { State: ForgeQuestionState.Pending } question)
            {
                question.MarkCancelled();
                UpdateQuestionRowForPrompt(turn, question);
            }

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
            if (string.IsNullOrEmpty(item.OutputText) && item.Question is null)
            {
                item.OutputText = Loc.Instance["turn.noToolResult"];
            }
        }

        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (!ReferenceEquals(binding.Owner, turn.Owner) || binding.Prompt.State != ForgeQuestionState.Pending)
            {
                continue;
            }

            binding.Prompt.MarkCancelled();
            UpdateQuestionRowForPrompt(turn, binding.Prompt);
        }

        if (!turn.IsSubAgent)
        {
            foreach (var row in _transcriptItems)
            {
                if (row.Kind == ForgeTranscriptRowKind.ApprovalCard && row.ApprovalState == ForgeApprovalState.Pending)
                {
                    row.ApprovalState = ForgeApprovalState.Rejected;
                }
            }

            _approvalRecords.Clear();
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
        var elapsedSec = Math.Max(0.0, (turn.EndedAt.Value - turn.StartedAt).TotalSeconds);
        turn.MetaRow.TurnHeaderMeta = ForgeTranscriptLocalization.TurnMetaText(
            turn.RoundLabel,
            turn.GapLabel,
            turn.TimeText,
            turn.StepCount,
            turn.StageCount,
            turn.ToolCount,
            elapsedSec);
        turn.MetaRow.HasRailBelow = true;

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
                TurnFootnoteTooltip = errorText,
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
            DividerCanCollapse = turn.IsSubAgent,
            DividerIsExpanded = true,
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

        _liveTurn = null;
        _isRunning = false;
        if (string.Equals(_runningLiveSessionId, turn.SessionId, StringComparison.Ordinal))
        {
            _runningLiveSessionId = null;
        }

        if (status is ForgeTurnStatus.Completed or ForgeTurnStatus.Limit)
        {
            if (!IsFacingSidebarSession(turn.SessionId))
            {
                _pendingTurnDoneSessions.Add(turn.SessionId);
            }
            else
            {
                _pendingTurnDoneSessions.Remove(turn.SessionId);
            }
        }

        TryAnnouncePendingTurnDone(turn.SessionId);
        Interlocked.Exchange(ref _turnGeneration, NextTurnGeneration());
        var tokens = TotalTokens(turn.TurnUsage);
        if (tokens > 0)
        {
            _sessionLastTurnUsage = turn.TurnUsage;
        }

        _sessionTurnCount++;
        _sessionTotalDurationMs += Math.Max(0L, (long)(turn.EndedAt.Value - turn.StartedAt).TotalMilliseconds);
        RebuildSessionUsageLabels(turn.Model?.ContextWindowTokens ?? 200_000, fallbackContextTokens: null);
        _statusMessage = status switch
        {
            ForgeTurnStatus.Failed => Loc.Instance.Format("turn.failedStatus", finalFootnote ?? string.Empty),
            ForgeTurnStatus.Stopped => Loc.Instance["turn.stoppedStatus"],
            ForgeTurnStatus.Limit => Loc.Instance.Format("turn.limitTokensStatus", tokens.ToString("N0", CultureInfo.InvariantCulture)),
            _ => Loc.Instance.Format("turn.completedTokensStatus", tokens.ToString("N0", CultureInfo.InvariantCulture)),
        };
    }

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

        if (turn.OpenThinking is { } thinking)
        {
            thinking.Item.DurationText = ForgeTranscriptMapper.FormatElapsed(
                Math.Max(0.0, (now - thinking.StartedAt).TotalSeconds));
        }

        if (turn.ProcessRow is not null)
        {
            RefreshLiveStage(turn, force: true);
        }

        RefreshLiveTurnMeta(turn, force: true, scroll: false);
    }

    private static void RefreshLiveTurnMeta(ForgeLiveTurnState turn, bool force, bool scroll = true)
    {
        if (turn.MetaRow is not { } meta)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var elapsedSec = Math.Max(0.0, ((turn.EndedAt ?? now) - turn.StartedAt).TotalSeconds);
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
        meta.IsWorking = turn.StepCount == 0 && turn.OpenResponse is null && turn.OpenThinking is null;
        meta.HasRailBelow = true;
    }

    private ForgeLiveTurnState? ResolveLiveTurn(string agentId, string? sessionId, bool sessionOwned)
    {
        if (!sessionOwned)
        {
            return _liveTurn;
        }

        if (agentId != "root" && _liveSubAgentsById.TryGetValue(agentId, out var sub))
        {
            return sub.Turn;
        }

        return _liveTurn;
    }

    private void HandleSessionOwnedAgentEvent(string? sessionId, AgentEvent ev)
    {
        switch (ev)
        {
            case AgentSubAgentStarted started:
                HandleLiveSubAgentStarted(sessionId ?? _activeLiveSession?.Id ?? string.Empty, started);
                break;
            case AgentSubAgentQueued queued:
                if (_liveSubAgentsById.TryGetValue(queued.AgentId, out var qSub))
                {
                    qSub.Status = SubAgentStatus.Queued;
                    qSub.StatusNote = Loc.Instance["subagent.waitingSlot"];
                    MarkSubAgentTabTone(qSub, ForgeTabIconTone.Running);
                    RefreshLiveSidebarTree();
                }

                break;
            case AgentSubAgentRunning running:
                if (_liveSubAgentsById.TryGetValue(running.AgentId, out var rSub))
                {
                    rSub.Status = SubAgentStatus.Running;
                    if (running.At != default)
                    {
                        rSub.StartedAt = running.At;
                    }

                    rSub.StatusNote = string.Empty;
                    MarkSubAgentTabTone(rSub, ForgeTabIconTone.Running);
                    RefreshLiveSidebarTree();
                }

                break;
            case AgentSubAgentSteered steered:
                if (_liveSubAgentsById.TryGetValue(steered.AgentId, out var sSub))
                {
                    sSub.StatusNote = SessionStrings.SubagentSteeredNote(steered.DroppedToolCalls);
                    if (sSub.Turn is { Finalized: false } sTurn)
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
                        AddNoticeRow(sTurn, notice);
                    }
                }

                break;
            case AgentSubAgentFollowUpQueued followUp:
                if (_liveSubAgentsById.TryGetValue(followUp.AgentId, out var fSub))
                {
                    fSub.StatusNote = SessionStrings.SubagentFollowUpNote(TextFormat.Number(followUp.Pending));
                    if (fSub.Turn is { Finalized: false } fTurn)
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
                        AddNoticeRow(fTurn, notice);
                    }
                }

                break;
            case AgentSubAgentFinished finished:
                HandleLiveSubAgentFinished(finished);
                break;
            case AgentBackgroundJobStarted or AgentBackgroundJobProgress or AgentBackgroundJobFinished:
                if (ev.AgentId != "root" && _liveSubAgentsById.TryGetValue(ev.AgentId, out var jobChild) &&
                    jobChild.Turn is { Finalized: false } childJobTurn)
                {
                    HandleLiveBackgroundJob(childJobTurn, ev);
                }
                else if (_liveTurn is { } turn && !turn.Finalized)
                {
                    HandleLiveBackgroundJob(turn, ev);
                }
                else
                {
                    HandleStandaloneBackgroundJobEvent(ev);
                }

                break;
            default:
                if (ev.AgentId != "root" && _liveSubAgentsById.TryGetValue(ev.AgentId, out var child))
                {
                    DispatchChildEvent(child, ev);
                }
                else if (ev.AgentId == "root" && _liveTurn is { } rootTurn && !rootTurn.Finalized)
                {
                    HandleRootAgentEvent(ev);
                }

                break;
        }
    }

    private void DispatchChildEvent(ForgeLiveSubAgent child, AgentEvent ev)
    {
        switch (ev)
        {
            case AgentTextDelta delta:
                HandleChildTextDelta(child, delta.Text);
                break;
            case AgentThinkingDelta thinking:
                HandleChildThinkingDelta(child, thinking.Text);
                break;
            case AgentToolStarted started:
                EnsureChildTurn(child);
                HandleLiveToolStarted(child.Turn!, started);
                break;
            case AgentToolRunning running:
                if (child.Turn is { } tRun) HandleLiveToolRunning(tRun, running);
                break;
            case AgentToolProgress progress:
                if (child.Turn is { } tProg) HandleLiveToolProgress(tProg, progress);
                break;
            case AgentInnerToolFinished inner:
                if (child.Turn is { } tInner) HandleLiveInnerToolFinished(tInner, inner);
                break;
            case AgentToolFinished finished:
                EnsureChildTurn(child);
                HandleLiveToolFinished(child.Turn!, finished);
                break;
            case AgentToolResultAmended amended:
                if (child.Turn is { } tAmend) HandleLiveToolResultAmended(tAmend, amended);
                break;
            case AgentApprovalDenied denied:
                if (child.Turn is { } tDeny) HandleLiveApprovalDenied(tDeny, denied);
                break;
            case AgentTurnCompleted completed:
                if (child.Turn is { } tDone) HandleLiveTurnCompleted(tDone, completed);
                break;
            case AgentFailed failed:
                child.Error = failed.Error;
                if (child.Turn is { Finalized: false } tFail)
                {
                    AddLiveNotice(tFail, failed.Error, isError: true);
                }

                break;
            case AgentUserMessagePersisted persistedUser:
                if (child.Turn?.UserRow is { } childUserRow)
                {
                    childUserRow.Seq = persistedUser.Seq;
                }

                break;
            case AgentAssistantPersisted persistedAssistant:
                if (child.Turn is { } tPersisted) HandleLiveAssistantPersisted(tPersisted, persistedAssistant);
                break;
            case AgentToolPersisted persistedTool:
                if (child.Turn is { } tToolPersisted) HandleLiveToolPersisted(tToolPersisted, persistedTool);
                break;
            case AgentQuotaExhausted quotaExhausted:
                if (child.Turn is { Finalized: false } tQuota)
                {
                    AddLiveNotice(tQuota, Loc.Instance.Format("turn.quotaExhausted", quotaExhausted.Quota.Message), isError: true);
                }

                break;
            case AgentInterjected interjected:
                if (child.Turn is { } tInterject) HandleLiveInterjected(tInterject, interjected);
                break;
            case AgentNotice notice:
                if (child.Turn is { } tNotice) AddLiveNotice(tNotice, notice.Text, false);
                break;
            case AgentBudgetWait budget:
                if (child.Turn is { } tBudget) AddLiveNotice(tBudget, RateLimitStrings.RateLimitWaiting(budget.ProviderId, Math.Ceiling(budget.Wait.TotalSeconds).ToString("0", CultureInfo.InvariantCulture)), false);
                break;
            case AgentRetryWait retry:
                if (child.Turn is { } tRetry) AddLiveNotice(tRetry, RateLimitStrings.RateLimitRetrying(retry.ProviderId, retry.Attempt.ToString(CultureInfo.InvariantCulture), retry.Total.ToString(CultureInfo.InvariantCulture), Math.Ceiling(retry.Delay.TotalSeconds).ToString("0", CultureInfo.InvariantCulture), RetryReasonText(retry.Reason)), false);
                break;
            case AgentRateLimitUpdated rateLimit:
                child.RateLimit = rateLimit.RateLimit;
                child.RateLimitProviderId = child.ProviderId ?? string.Empty;
                RefreshSubAgentReadout(child);
                break;
            case AgentContextMeasured measured:
                ApplyChildContext(child, measured);
                break;
            case AgentCompactionStarted startedComp:
                if (child.Turn is { } tcs) HandleLiveCompactionStarted(tcs, startedComp);
                break;
            case AgentCompactionDelta deltaComp:
                if (child.Turn is { } tcd) HandleLiveCompactionDelta(deltaComp.AgentId, deltaComp.Text, true, child.ParentSessionId);
                break;
            case AgentCompactionEnded endedComp:
                if (child.Turn is { } tce) HandleLiveCompactionEnded(tce, endedComp);
                break;
            case AgentCompactionFailed failedComp:
                if (child.Turn is { } tcf) HandleLiveCompactionFailed(tcf, failedComp);
                break;
            case AgentCompactionInterrupted intComp:
                if (child.Turn is { } tci) HandleLiveCompactionInterrupted(tci, intComp);
                break;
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
            CollapseOlderSubAgentTurns(child);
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
                ContextWindowTokens: 0,
                IsConfigured: false);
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
                ModelBadge = FormatLiveModelBadge(model),
                StartCumulativeUsage = child.LastTurnUsage,
                StartStreamElapsed = child.LastStreamElapsed,
            };
            var meta = CreateLiveMetaRow(child.Turn);
            AddTurnRow(child.Turn, meta);
            child.Turn.MetaRow = meta;
            child.Turn.MetaRowIndex = child.Items.IndexOf(meta);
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
            ContextWindowTokens: 0,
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

    private void HandleChildTextDelta(ForgeLiveSubAgent child, string text)
    {
        EnsureChildTurn(child);
        var turn = child.Turn!;
        if (turn.OpenThinking is not null)
        {
            CloseLiveThinking(turn, DateTimeOffset.UtcNow);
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
                ModelBadge = turn.ModelBadge ?? string.Empty,
                IsStreaming = true,
                HasRailAbove = true,
            };
            AddTurnRow(turn, row);
            turn.OpenResponse = row;
            turn.OpenResponseIndex = child.Items.IndexOf(row);
            turn.TextBuffer.Clear();
            turn.ResponseStartedAt = DateTimeOffset.UtcNow;
            turn.HasAssistantOutput = true;
        }

        turn.TextBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - turn.LastMarkdownTick < 33 && turn.OpenResponse.MarkdownDoc is not null)
        {
            return;
        }

        turn.LastMarkdownTick = nowTick;
        var raw = turn.TextBuffer.ToString();
        turn.OpenResponse.Text = raw;
        var prepared = ForgeMath.ContainsMathDelimiters(raw) ? ForgeMath.PreprocessMarkdownForMath(raw) : raw;
        turn.OpenResponse.MarkdownDoc = MarkdownDocument.Parse(prepared, turn.OpenResponse.MarkdownDoc, streaming: true);
    }

    private void HandleChildThinkingDelta(ForgeLiveSubAgent child, string text)
    {
        EnsureChildTurn(child);
        var turn = child.Turn!;
        SealLiveResponse(turn, intermediate: true);
        if (turn.OpenThinking is null)
        {
            var item = new ForgeStepItem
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
            var state = new ForgeLiveStepState { Item = item, StartedAt = DateTimeOffset.UtcNow, IsTool = false };
            turn.ThinkingBuffer.Clear();
            turn.OpenThinking = state;
            turn.UnboundThinking.Add(state);
            AddLiveStep(turn, state, forceRefresh: true);
        }

        turn.ThinkingBuffer.Append(text);
        var nowTick = Environment.TickCount64;
        if (nowTick - turn.LastThinkingTick < 80)
        {
            return;
        }

        turn.LastThinkingTick = nowTick;
        var step = turn.OpenThinking;
        step.Item.TargetSummary = Loc.Instance.Format("turn.thinkingChars", turn.ThinkingBuffer.Length.ToString(CultureInfo.InvariantCulture));
        step.Item.DurationText = ForgeTranscriptMapper.FormatElapsed((DateTimeOffset.UtcNow - step.StartedAt).TotalSeconds);
        if (turn.ProcessRow is { IsStepsExpanded: true })
        {
            step.Item.DetailText = turn.ThinkingBuffer.ToString();
        }

        RefreshLiveStage(turn, force: false);
    }

    private void ApplyChildContext(ForgeLiveSubAgent child, AgentContextMeasured measured)
    {
        child.ContextTokens = measured.ContextTokens;
        child.UsableTokens = measured.UsableTokens;
        child.TriggerTokens = measured.TriggerTokens;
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
            existing.IsReadOnly = false;
            existing.IsResumed = true;
            existing.MarkLiveThisRun();
            existing.OutcomeUnknown = false;
            existing.Status = SubAgentStatus.Queued;
            existing.StatusNote = Loc.Instance["subagent.waitingSlot"];
            existing.StopRequested = false;
            existing.FinishedAt = null;
            existing.Error = null;
            existing.LastTask = started.Task;
            existing.Turn = null;
            existing.RunStartCardUsage = existing.LastTurnUsage;
            existing.RunStartLiveUsage = _lastAgentCumulativeUsage.TryGetValue(existing.AgentId, out var liveKnown)
                ? liveKnown
                : TokenUsage.Empty;
            MarkSubAgentTabTone(existing, ForgeTabIconTone.Running);
            CollapseOlderSubAgentTurns(existing);
            AddChildTaskRow(existing, started);
            RefreshSubAgentReadout(existing);
            OpenSubAgentTab(existing, reveal: false);
            RefreshSidebarChildSessions(parentSessionId, started.ChildSessionId);
            RefreshLiveSidebarTree();
            return;
        }

        var parentAgentId = string.IsNullOrEmpty(started.AgentId) ? "root" : started.AgentId;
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

                if (candidate.IsRunning || !string.Equals(
                        string.IsNullOrEmpty(candidate.ParentAgentId) ? "root" : candidate.ParentAgentId,
                        parentAgentId,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                _liveSubAgentList.RemoveAt(i);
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
        };
        _liveSubAgentsById[started.ChildId] = sub;
        _liveSubAgentList.Add(sub);
        SeedSubAgentCacheTtl(sub);

        AddChildTaskRow(sub, started);
        RefreshSubAgentReadout(sub);
        OpenSubAgentTab(sub, reveal: false);
        RefreshSidebarChildSessions(parentSessionId, started.ChildSessionId);
        RefreshLiveSidebarTree();
        _statusMessage = Loc.Instance.Format("session.subagentStarted", sub.DerivedName);
    }

    private static bool IsSameSubAgentSession(ForgeLiveSubAgent candidate, string childSessionId) =>
        string.IsNullOrEmpty(childSessionId)
        || string.IsNullOrEmpty(candidate.ChildSessionId)
        || string.Equals(candidate.ChildSessionId, childSessionId, StringComparison.Ordinal);

    private static void AddChildTaskRow(ForgeLiveSubAgent sub, AgentSubAgentStarted started)
    {
        if (started.MessageKind == MessageKind.Synthetic &&
            ForgeSyntheticNotice.TryCreate(started.Task, started.Source, started.Description) is { } synthetic)
        {
            var row = BuildSyntheticNoticeItem(synthetic, "sub_notice_" + Guid.NewGuid().ToString("N")[..8]);
            sub.Items.Add(row);
            sub.Rows.Add(1);
            return;
        }

        sub.Items.Add(new ForgeTranscriptItem
        {
            Id = "sub_u_" + Guid.NewGuid().ToString("N")[..8],
            Kind = ForgeTranscriptRowKind.UserMessage,
            Timestamp = (started.At == default ? DateTimeOffset.UtcNow : started.At).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
            Text = started.Task,
            CanCopy = true,
            CanFork = false,
            CanRevert = false,
        });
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
                Title = sub.DerivedName,
                Kind = WorkbenchTabKind.Conversation,
                Icon = ForgeIcons.ChatLock,
                Tone = sub.IsRunning
                    ? ForgeTabIconTone.Running
                    : sub.IsReadOnly
                        ? ForgeTabIconTone.History
                        : ForgeTabIconTone.Default,
                CanClose = true,
                DragKey = _nextBottomDragKey++,
            });
            idx = _bottomTabs.Count - 1;
        }
        else if (reveal && IsBottomTabFloating(_bottomTabs[idx]))
        {
            DockFloatingBottomTab(sub.BottomTabId, closeWindow: true);
            idx = _bottomTabs.FindIndex(t => string.Equals(t.Id, sub.BottomTabId, StringComparison.Ordinal));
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
                Title = sub.DerivedName,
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
        if (!_liveSubAgentsById.TryGetValue(finished.AgentId, out var sub))
        {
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

        if (sub.Turn is { Finalized: false } open)
        {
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

        var tone = finished.Status is SubAgentStatus.Running or SubAgentStatus.Queued
            ? ForgeTabIconTone.Running
            : ForgeTabIconTone.Default;
        MarkSubAgentTabTone(sub, tone);
        RefreshSubAgentReadout(sub);
        RefreshLiveSidebarTree();
        TryAnnouncePendingTurnDone(sub.ParentSessionId);
        _statusMessage = Loc.Instance.Format("session.subagentFinishedStatus", sub.DerivedName, finished.Status switch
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
            {
                AddLiveBackgroundJobStarted(
                    started.JobId,
                    started.Kind,
                    started.Description,
                    started.SessionId,
                    started.ResolvedOwnerSessionId,
                    started.AgentId,
                    started.CallId,
                    started.StartedAt);
                break;
            }
            case AgentBackgroundJobProgress progress:
                if (FindLiveBackgroundJob(progress.JobId) is { } progressJob)
                {
                    progressJob.Tail = progress.Tail;
                    UpdateLiveBackgroundJobRow(progressJob);
                }

                break;
            case AgentBackgroundJobFinished finished:
            {
                var finishedJob = FinishLiveBackgroundJob(
                    finished.JobId,
                    finished.Kind,
                    finished.Description,
                    finished.SessionId,
                    finished.ResolvedOwnerSessionId,
                    finished.AgentId,
                    finished.CallId,
                    finished.State,
                    finished.Elapsed,
                    finished.Body,
                    finished.IsError);
                UpdateLiveBackgroundJobRow(finishedJob);
                if (_activeLiveSession is { } activeSession)
                {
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
                var rowItem = GetQuestionRow(stub.Owner, stub.RowIndex);
                if (rowItem is not null)
                {
                    rowItem.Question = queued.Prompt;
                    rowItem.QuestionPrompt = queued.Prompt.Questions.Count > 0 ? queued.Prompt.Questions[0].Question : string.Empty;
                }

                var ownerTurn = stub.Owner is not null
                    ? stub.Owner.Turn ?? stub.Owner.LastTurn
                    : _liveTurn;
                if (ownerTurn is not null)
                {
                    foreach (var step in ownerTurn.AllSteps)
                    {
                        if (step.Item.Question is not null)
                        {
                            step.Item.Question = queued.Prompt;
                        }
                    }
                }

                continue;
            }

            var row = new ForgeTranscriptItem
            {
                Id = "live_q_" + queued.RequestId,
                Kind = ForgeTranscriptRowKind.QuestionCard,
                Timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Question = queued.Prompt,
                QuestionPrompt = queued.Prompt.Questions.Count > 0 ? queued.Prompt.Questions[0].Question : string.Empty,
                HasRailAbove = true,
            };
            var queuedPrompt = queued.Prompt;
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
            var rowItem = GetQuestionRow(binding.Owner, binding.RowIndex);
            binding.RequestId = requestId;
            binding.SessionId = sessionId;
            binding.Prompt = freshPrompt;
            if (rowItem is not null)
            {
                rowItem.Question = freshPrompt;
                rowItem.QuestionPrompt = request.Questions.Count > 0 ? request.Questions[0].Question : string.Empty;
            }

            var ownerTurn = binding.Owner is not null
                ? binding.Owner.Turn ?? binding.Owner.LastTurn
                : _liveTurn;
            if (ownerTurn is not null)
            {
                foreach (var step in ownerTurn.AllSteps)
                {
                    if (step.Item.Question is not null)
                    {
                        step.Item.Question = freshPrompt;
                    }
                }
            }
        }
        else
        {
            var row = new ForgeTranscriptItem
            {
                Id = "live_q_" + requestId,
                Kind = ForgeTranscriptRowKind.QuestionCard,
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
                    Owner = turn.Owner,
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

    private ForgeTranscriptItem? GetQuestionRow(ForgeLiveSubAgent? owner, int index)
    {
        if (owner is not null)
        {
            return index >= 0 && index < owner.Items.Count ? owner.Items[index] : null;
        }

        return index >= 0 && index < _transcriptItems.Count ? _transcriptItems[index] : null;
    }

    private static void ApplyQuestionResponse(ForgeQuestionPrompt prompt, ToolResult result)
    {
        if (result.TerminateTurn && ForgeQuestionParser.IsTerminalDeferredResult(result.Content))
        {
            prompt.State = ForgeQuestionState.Deferred;
            prompt.SetAnswerSummaryKey("questions.receipt.deferredSummary");
            for (var i = 0; i < prompt.ReceiptQuestionDiscuss.Length; i++)
            {
                prompt.ReceiptQuestionDiscuss[i] = true;
            }
        }
        else if (ForgeQuestionParser.IsTerminalCancelledResult(result.Content))
        {
            prompt.State = ForgeQuestionState.Cancelled;
            prompt.SetAnswerSummaryKey("questions.transcript.cancelled");
        }
        else if (ForgeQuestionParser.IsDeclinedResult(result.Content))
        {
            prompt.State = ForgeQuestionState.Declined;
            prompt.SetAnswerSummaryKey("questions.receipt.declinedAnswer");
            for (var i = 0; i < prompt.ReceiptQuestionDeclined.Length; i++)
            {
                prompt.ReceiptQuestionDeclined[i] = true;
            }
        }
        else if (result.IsError)
        {
            prompt.State = ForgeQuestionState.Declined;
            prompt.AnswerSummary = ForgeQuestionPrompt.SingleLine(result.Content, 120);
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

    private void UpdateQuestionRowForPrompt(ForgeLiveTurnState turn, ForgeQuestionPrompt prompt)
    {
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            var binding = _questionBindings[i];
            if (ReferenceEquals(binding.Prompt, prompt) || string.Equals(binding.Prompt.RequestId, prompt.RequestId, StringComparison.Ordinal) && prompt.RequestId.Length > 0)
            {
                var target = GetQuestionRow(binding.Owner, binding.RowIndex);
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
            }
            else
            {
                _backend?.ResolveApproval(approvalId, allow: false);
            }

            return;
        }

        ShowLiveApprovalRequestCore(sessionId, req, approvalId);
    }

    private void ShowLiveApprovalRequestCore(string sessionId, ApprovalRequest req, string approvalId)
    {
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

        var turn = _liveTurn;
        if (turn is not null && !turn.Finalized)
        {
            // The approval card belongs beside the pending tool call, not at the tail after unrelated rows.
            AddTurnRow(turn, row);
        }
        else
        {
            _transcriptItems.Add(row);
            _transcriptRows.Add(1);
        }

        var rowIndex = turn is not null && !turn.Finalized ? FindRowIndex(turn, row) : _transcriptItems.Count - 1;
        _approvalRecords[approvalId] = new ForgeApprovalRecord(approvalId, rowIndex, row, req);
        _statusMessage = Loc.Instance.Format("session.approvalWaiting", req.ToolName);
    }

    private void MarkAwaitingApprovalStepRunning(ApprovalRequest request)
    {
        MarkIn(_liveTurn);
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            MarkIn(_liveSubAgentList[i].Turn);
        }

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

    private void HandleLiveApprovalDecision(int rowIndex, bool allow, bool grantDirectory = false)
    {
        if (rowIndex < 0 || rowIndex >= _transcriptItems.Count)
        {
            return;
        }

        var row = _transcriptItems[rowIndex];
        if (row.Kind != ForgeTranscriptRowKind.ApprovalCard)
        {
            return;
        }

        string? approvalId = null;
        foreach (var kv in _approvalRecords)
        {
            if (kv.Value.RowIndex == rowIndex)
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
        if (allow && row.ApprovalRequest is { } req)
        {
            MarkAwaitingApprovalStepRunning(req);
        }

        _statusMessage = allow
            ? grantDirectory ? Loc.Instance["session.approvalToolAllowedDirs"] : Loc.Instance["session.approvalToolAllowed"]
            : Loc.Instance["session.approvalToolDenied"];
    }

    private ForgeTranscriptItem? _standaloneCompactionRow;
    private int _standaloneCompactionRowIndex = -1;
    private readonly StringBuilder _standaloneCompactionBuffer = new();
    private long _lastStandaloneCompactionTick;

    private void HandleStandaloneCompactionEvent(AgentEvent ev)
    {
        switch (ev)
        {
            case AgentCompactionStarted started:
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
                _standaloneCompactionRowIndex = _transcriptItems.Count - 1;
                _standaloneCompactionBuffer.Clear();
                if (_transcriptRows.AtEnd)
                {
                    ScrollToRow(TranscriptListId, _standaloneCompactionRowIndex);
                }

                break;
            }
            case AgentCompactionDelta delta:
            {
                if (_standaloneCompactionRow is null)
                {
                    break;
                }

                _standaloneCompactionBuffer.Append(delta.Text);
                var nowTick = Environment.TickCount64;
                if (nowTick - _lastStandaloneCompactionTick < 80)
                {
                    break;
                }

                _lastStandaloneCompactionTick = nowTick;
                _standaloneCompactionRow.CompactionStreamingText = _standaloneCompactionBuffer.ToString();
                break;
            }
            case AgentCompactionEnded ended:
            {
                if (_standaloneCompactionRow is not { } row)
                {
                    break;
                }

                row.CompactionKind = ForgeCompactionKind.Divider;
                row.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Divider);
                row.CompactionSummary = ended.Text;
                row.CompactionSummaryDoc = null;
                ForgeMarkdownCache.Remove(row);
                row.CompactionStreamingText = string.Empty;
                row.CompactionKeepSeq = ended.KeepSeq;
                row.CompactionUsageText = FormatCompactionUsage(ended.Usage);
                row.Text = ended.Text;
                var endedUsage = ended.Usage;
                row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(endedUsage, null, ended.Text));
                MarkOlderCompactionsSuperseded(null, row);
                if (ended.KeepSeq is { } keepSeq)
                {
                    InsertLiveKeepBoundaryInMain(keepSeq);
                }

                _standaloneCompactionRow = null;
                _standaloneCompactionRowIndex = -1;
                _standaloneCompactionBuffer.Clear();
                _statusMessage = Loc.Instance["turn.compactionCompleted"];
                break;
            }
            case AgentCompactionFailed failed:
            {
                var interrupted = string.Equals(failed.ErrorType, "compaction.interrupted", StringComparison.Ordinal);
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
        if (_standaloneCompactionRow is null)
        {
            return;
        }

        var row = _standaloneCompactionRow;
        row.CompactionKind = kind;
        row.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(kind);
        row.CompactionError = kind == ForgeCompactionKind.Interrupted && string.IsNullOrWhiteSpace(error)
            ? CompactionStrings.CompactionManualInterrupted
            : error;
        row.CompactionStreamingText = string.Empty;
        row.CompactionUsageText = FormatCompactionUsage(usage);
        row.Text = row.CompactionError;
        var rawError = error;
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(usage, rawError, row.CompactionSummary));
        _standaloneCompactionRow = null;
        _standaloneCompactionRowIndex = -1;
        _standaloneCompactionBuffer.Clear();
        _statusMessage = error;
    }

    private void InsertLiveKeepBoundaryInMain(long keepSeq)
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.KeepBoundary && item.Seq == keepSeq)
            {
                return;
            }

            if (item.Seq == keepSeq && item.Kind != ForgeTranscriptRowKind.KeepBoundary)
            {
                var keepRow = new ForgeTranscriptItem
                {
                    Id = "keep_" + keepSeq.ToString(CultureInfo.InvariantCulture),
                    Kind = ForgeTranscriptRowKind.KeepBoundary,
                    Seq = keepSeq,
                    Text = ForgeTranscriptLocalization.KeepBoundary,
                };
                keepRow.SetRefresh(ForgeTranscriptRefreshKind.KeepBoundary);
                _transcriptItems.InsertRange(i, [keepRow]);
                _transcriptRows.Insert(i, 1);
                return;
            }
        }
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

    private bool IsFacingSidebarSession(string sessionId) =>
        _windowActive
        && _activeLiveSession is not null
        && string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal);

    private bool HasLiveWorkForSidebarSession(string sessionId)
    {
        if (_activeLiveSession is null
            || !string.Equals(_activeLiveSession.Id, sessionId, StringComparison.Ordinal))
        {
            return false;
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

    private void TryAnnouncePendingTurnDone(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || !_pendingTurnDoneSessions.Contains(sessionId))
        {
            return;
        }

        if (HasLiveWorkForSidebarSession(sessionId))
        {
            return;
        }

        _pendingTurnDoneSessions.Remove(sessionId);
        if (!IsFacingSidebarSession(sessionId))
        {
            MarkSidebarSessionUnread(sessionId);
        }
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
        _liveSubAgentsById.Clear();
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
        _liveLoadedSessionId = null;
        _liveSessionMetrics = null;
        _lastLiveUserMessageAt = null;
        _isRunning = false;
        _standaloneCompactionRow = null;
        _standaloneCompactionRowIndex = -1;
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
    private void ToggleDivider(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            if (item.Kind == ForgeTranscriptRowKind.SystemDivider)
            {
                item.DividerIsExpanded = !item.DividerIsExpanded;
            }
        }
    }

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

                if (!sub.IsRunning)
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
    private void CancelBackgroundJob(string jobId)
    {
        if (_backend is null || _activeLiveSession is null || string.IsNullOrEmpty(jobId))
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
        var outcome = _backend.CancelBackgroundJob(_activeLiveSession.Id, jobId);
        _statusMessage = outcome switch
        {
            BackgroundJobCancelOutcome.Cancelled => Loc.Instance["session.backgroundJobs.cancelOutcomeCancelled"],
            BackgroundJobCancelOutcome.Finished => Loc.Instance["session.backgroundJobs.cancelOutcomeFinished"],
            _ => Loc.Instance["session.backgroundJobs.cancelOutcomeNotFound"],
        };
    }

    private void RestorePromptDraftToComposer(ForgeTranscriptItem item)
    {
        _composerRestoringDraft = true;
        try
        {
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
                            Thumbnail: attachment.GetImage(),
                            Caption: attachment.MetaText,
                            Tooltip: attachment.Name,
                            Block: block,
                            MediaType: attachment.MediaType));
                    }
                }

                RestoreComposerAttachments(blocks, imageViews);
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
        if (_backend is null || _activeLiveSession is not { } session || _isRunning ||
            index < 0 || !_transcriptItems.IsRealRow(index))
        {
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
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend.ForkSessionAsync(session, boundarySeq, title).ConfigureAwait(false);
                var snapshots = await _backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    RebuildLiveProjectAndSessionLists(snapshots, created);
                    EnsureSessionTab(created, activate: true);
                    UpdatePrimaryTabTitle(created.Title);
                    LoadLiveSessionCore(created, () => RestorePromptDraftToComposer(item));
                    _statusMessage = Loc.Instance.Format("session.message.forkCreated", created.Title);
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = Loc.Instance.Format("session.message.forkCreateFailed", ex.Message));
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
        if (_backend is null || _activeLiveSession is not { } session || _isRunning ||
            index < 0 || !_transcriptItems.IsRealRow(index))
        {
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

        if (_pendingRevert is not null)
        {
            RestorePendingRevertState(_pendingRevert, () => BeginRevertToUserRow(index));
            return;
        }

        var fromSeq = item.Seq;
        var fromTurn = item.Round;
        var previousDraft = CaptureComposerDraftBackup();
        var previousQueue = CaptureComposerQueueBackup();
        var previousQueuePaused = _composerQueuePaused;
        _ = Task.Run(async () =>
        {
            try
            {
                await _backend.StageRevertAsync(session.Id, fromSeq, fromTurn).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (_activeLiveSession?.Id != session.Id)
                    {
                        return;
                    }

                    var removed = new List<ForgeTranscriptItem>();
                    for (var i = index; i < _transcriptItems.Count; i++)
                    {
                        removed.Add(_transcriptItems[i]);
                    }

                    for (var i = _transcriptItems.Count - 1; i >= index; i--)
                    {
                        _transcriptItems.RemoveAt(i);
                        _transcriptRows.Remove(i, 1);
                    }

                    ClearComposerQueueWithWithdrawals();
                    _composerQueuePaused = 0;
                    RebuildComposerQueueChips();
                    _pendingRevert = new ForgePendingRevert(
                        session.Id,
                        fromSeq,
                        fromTurn,
                        index,
                        removed,
                        item.Text,
                        previousDraft,
                        previousQueue,
                        previousQueuePaused);
                    RestorePromptDraftToComposer(item);
                    _statusMessage = Loc.Instance["session.message.revertedStatus"];
                    RefreshTelemetryText();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = Loc.Instance.Format("session.message.revertFailed", ex.Message));
            }
        });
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
            SnapshotComposerDraftMentions(text));
    }

    private void RestoreComposerDraftBackup(ComposerDraftBackup backup)
    {
        _composerRestoringDraft = true;
        try
        {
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
            _composerQueue.Add(CreateComposerQueueEntry(backup.Prompt, backup.Views, isInterjection: false, handle: null));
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
        if (GetActiveSubAgent() is { } sub)
        {
            SubmitMermaidFix(sub.Items, blockId);
        }
        else
        {
            _statusMessage = Loc.Instance["session.mermaidFix.noSession"];
        }
    }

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
            RestorePendingRevertState(pending, null);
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

    private void RestorePendingRevertState(ForgePendingRevert pending, Action? afterRestored)
    {
        if (_backend is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _backend.UndoRevertAsync(pending.SessionId).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!ReferenceEquals(_pendingRevert, pending))
                    {
                        return;
                    }

                    _pendingRevert = null;
                    if (_activeLiveSession?.Id == pending.SessionId)
                    {
                        var rowIndex = Math.Clamp(pending.RowIndex, 0, _transcriptItems.Count);
                        _transcriptItems.InsertRange(rowIndex, pending.Removed);
                        _transcriptRows.Insert(rowIndex, pending.Removed.Count);
                        RestoreComposerDraftBackup(pending.PreviousDraft);
                        RestoreComposerQueueBackup(pending.PreviousQueue, pending.PreviousQueuePaused);
                    }

                    _statusMessage = Loc.Instance["session.message.undoRevertDone"];
                    RefreshTelemetryText();
                    afterRestored?.Invoke();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = Loc.Instance.Format("session.message.undoRevertFailed", ex.Message));
            }
        });
    }

    private void CommitPendingRevertIfAny(string sessionId)
    {
        if (_pendingRevert is not { } pending || pending.SessionId != sessionId || _backend is null)
        {
            return;
        }

        _pendingRevert = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await _backend.CommitRevertAsync(pending.SessionId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = Loc.Instance.Format("session.message.commitRevertFailed", ex.Message));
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

        RestorePendingRevertState(pending, null);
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
    private void SubAgentSelectQuestionOption(int rowIndex, int optionIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is not null && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            ApplyQuestionSelectSingle(sub.Items[rowIndex], optionIndex);
        }
    }

    [Command]
    private void SubAgentToggleQuestionMulti(int rowIndex, int optionIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is not null && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            ApplyQuestionToggleMulti(sub.Items[rowIndex], optionIndex);
        }
    }

    [Command]
    private void SubAgentSelectQuestion(int rowIndex, int questionIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        if (item.Question is { } prompt && questionIndex >= 0 && questionIndex < prompt.Questions.Count)
        {
            prompt.ActiveQuestionIndex = questionIndex;
            if (FindQuestionBinding(item) is { } binding)
            {
                SyncQuestionBindingRow(binding);
            }
        }
    }

    [Command]
    private void SubAgentToggleQuestionReceipt(int rowIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var item = sub.Items[rowIndex];
        item.QuestionIsReceiptExpanded = !item.QuestionIsReceiptExpanded;
        if (item.Question is { } prompt)
        {
            prompt.IsReceiptExpanded = item.QuestionIsReceiptExpanded;
        }
    }

    [Command]
    private void SubAgentToggleQuestionOptions(int rowIndex, int questionIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is null || rowIndex < 0 || rowIndex >= sub.Items.Count)
        {
            return;
        }

        var prompt = sub.Items[rowIndex].Question;
        if (prompt is not null && questionIndex >= 0 && questionIndex < prompt.ReceiptOptionsOpen.Length)
        {
            prompt.ReceiptOptionsOpen[questionIndex] = !prompt.ReceiptOptionsOpen[questionIndex];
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
        if (prompt.IsDockCollapsed || prompt.Questions.Count == 0)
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

    [Command]
    private void SubAgentDeclineQuestion(int rowIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is not null && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            DeclineQuestionItem(sub.Items[rowIndex]);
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
    private void SubAgentSubmitQuestion(int rowIndex)
    {
        var sub = GetActiveSubAgent();
        if (sub is not null && rowIndex >= 0 && rowIndex < sub.Items.Count)
        {
            SubmitQuestionItem(sub.Items[rowIndex]);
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

    private CushtyUI.Imaging.ImageSource? LoadTranscriptMarkdownImage(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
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
                    return null;
                }
            }

            if (!Path.IsPathRooted(candidate))
            {
                var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
                if (!string.IsNullOrEmpty(root))
                {
                    candidate = Path.Combine(root, candidate);
                }
            }

            var fullPath = Path.GetFullPath(candidate);
            if (!File.Exists(fullPath))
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    private void TrimTranscriptImageCache(int maxEntries)
    {
        while (_transcriptImageCache.Count > maxEntries)
        {
            var oldest = _transcriptImageCache[0].Image;
            _transcriptImageCache.RemoveAt(0);
            oldest.Dispose();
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

    private void OpenMessageAttachment(ForgeMessageAttachment attachment)
    {
        if (attachment.IsImage)
        {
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
        _ = Task.Run(() =>
        {
            string? path = null;
            string? error = null;
            try
            {
                if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
                {
                    path = localPath;
                }
                else if (block is not null)
                {
                    path = ForgeAttachmentFiles.TryMaterialize(block, workspace);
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

                if (block is TextBlock || ForgeAttachmentRules.KindFromExtension(path) == ForgeAttachmentKind.Text)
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
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true });
                _statusMessage = Loc.Instance.Format("session.link.opened", address);
                return;
            }

            var candidate = address;
            if (!Path.IsPathRooted(candidate))
            {
                var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
                if (!string.IsNullOrEmpty(root))
                {
                    candidate = Path.Combine(root, address);
                }
            }

            if (File.Exists(candidate))
            {
                var full = Path.GetFullPath(candidate);
                var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
                if (!string.IsNullOrEmpty(root))
                {
                    var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var relative = Path.GetRelativePath(fullRoot, full);
                    if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    {
                        OpenCodeFileTab(full, relative, fullRoot);
                        return;
                    }
                }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(full) { UseShellExecute = true });
                _statusMessage = Loc.Instance.Format("session.file.opened", full);
                return;
            }

            if (Directory.Exists(candidate))
            {
                var full = Path.GetFullPath(candidate);
                var result = ForgeBackendService.RevealInExplorer(full);
                _statusMessage = result.Message;
                return;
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
        var item = GetQuestionRow(binding.Owner, binding.RowIndex);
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
                .BorderTop(2f, p.BrandAction)
                .Clip()
                .OnKey(Keys.Up, WrapCommand(wrap, DockedQuestionMoveOptionCommand(-1)))
                .OnKey(Keys.Down, WrapCommand(wrap, DockedQuestionMoveOptionCommand(1)))
                .OnKey(Keys.D, WrapCommand(wrap, DockedQuestionToggleDiscussCommand))
                .OnKey(Keys.Enter, KeyModifiers.Ctrl, WrapCommand(wrap, DockedQuestionSubmitCommand))
                .OnKey(Keys.Enter, KeyModifiers.Meta, WrapCommand(wrap, DockedQuestionSubmitCommand))
                .OnKey(Keys.Escape, WrapCommand(wrap, DockedQuestionEscapeCommand)))
            {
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
                                var answered = prompt.HasAnswer(q) && !(prompt.IsDiscussing.Length > q && prompt.IsDiscussing[q]);
                                var tab = ui.Row(id: q, role: Role.Button, label: prompt.Questions[q].Header)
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
                                    ui.Box()
                                        .Size(14f)
                                        .Radius(7f)
                                        .Border(1f, (prompt.IsDiscussing.Length > q && prompt.IsDiscussing[q]) ? p.StatusWarningEdge : answered ? p.BrandAction : p.Border);
                                    if (string.IsNullOrEmpty(prompt.Questions[q].Header))
                                    {
                                        ui.Text(Loc.Instance.Format("questions.dock.questionNumber", (q + 1).ToString(CultureInfo.InvariantCulture)))
                                            .Id(q)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(current ? p.TextPrimary : p.TextSecondary);
                                    }
                                    else
                                    {
                                        ui.Text(prompt.Questions[q].Header)
                                            .Id(q)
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
                    else
                    {
                        ui.ForgeButton(
                            Loc.Instance["questions.card.submit"],
                            WrapCommand(wrap, DockedQuestionSubmitCommand),
                            tier: ForgeButtonTier.Primary,
                            size: ForgeButtonSize.Compact,
                            disabled: !prompt.HasAnyAnswer());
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
                    using (ui.Column()
                        .FillWidth()
                        .MaxHeight(440f)
                        .Pad(new Edges(12f, 8f, 12f, 6f))
                        .Gap(8f)
                        .ScrollY()
                        .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        using (ui.Row().FillWidth().Gap(8f).ItemsStart())
                        {
                            ui.Text(question.Question)
                                .FontSize(ForgeMetrics.FontSizeBase)
                                .UiBold()
                                .TextColor(p.TextPrimary)
                                .Wrap()
                                .Grow()
                                .MinWidth(0f);

                            var discussing = prompt.IsDiscussing.Length > qIndex && prompt.IsDiscussing[qIndex];
                            ui.ForgeButton(
                                discussing ? Loc.Instance["questions.discussing"] : Loc.Instance["questions.discuss"],
                                WrapCommand(wrap, DockedQuestionToggleDiscussCommand),
                                tier: ForgeButtonTier.Tinted,
                                size: ForgeButtonSize.Compact,
                                tooltip: Loc.Instance["questions.discuss.lead"]);
                        }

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
                                    AddDiscussReasonChip(ui, p, Loc.Instance["questions.discussReason.unclear"], 0, (mask & 1) != 0);
                                    AddDiscussReasonChip(ui, p, Loc.Instance["questions.discussReason.irrelevant"], 1, (mask & 2) != 0);
                                    AddDiscussReasonChip(ui, p, Loc.Instance["questions.discussReason.context"], 2, (mask & 4) != 0);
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

                        var workspace = _activeLiveSession?.WorkspacePath ?? string.Empty;
                        RefreshQuestionPreview(prompt.QuestionPreview, question.Preview, question.PreviewFile, question.PreviewBefore, workspace);
                        var questionPreview = prompt.QuestionPreview;
                        var richStyle = ForgeTranscript.GetRichTextStyle(p);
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
                                        LoadTranscriptMarkdownImage);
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

                        var hasOptionPreviews = !question.MultiSelect && question.Options.Any(
                            static option => !string.IsNullOrEmpty(option.Preview) || !string.IsNullOrEmpty(option.PreviewFile));
                        using (ui.Row().FillWidth().Gap(10f).ItemsStart())
                        {
                            using (ui.Column().Grow().MinWidth(0f).Gap(8f))
                            {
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
                                var optCmd = question.MultiSelect
                                    ? DockedQuestionToggleMultiCommand(i)
                                    : DockedQuestionSelectOptionCommand(i);
                                using (ui.Row(id: DockedQuestionOptionId(i), role: Role.Button, label: displayLabel)
                                    .FillWidth()
                                    .Pad(new Edges(8f, 6f, 8f, 6f))
                                    .Gap(8f)
                                    .HoverFill(p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .Focusable(true)
                                    .FocusRing(true)
                                    .ItemsStart()
                                    .OnClick(optCmd)
                                    .OnKey(Keys.Enter, optCmd)
                                    .OnKey(Keys.Space, DockedQuestionOptionNoteCommand(i)))
                                {
                                    if (question.MultiSelect)
                                    {
                                        ui.Box()
                                            .Size(16f)
                                            .Radius(4f)
                                            .Fill(isSelected ? p.BrandAction : ColorF.Transparent)
                                            .Border(1.5f, isSelected ? p.BrandAction : p.TextMuted);
                                    }
                                    else
                                    {
                                        using (ui.Row()
                                            .Size(16f)
                                            .Radius(8f)
                                            .Border(1.5f, p.TextMuted)
                                            .ItemsCenter()
                                            .Justify(Justify.Center))
                                        {
                                            if (isSelected)
                                            {
                                                ui.Box()
                                                    .Size(8f)
                                                    .Radius(4f)
                                                    .Fill(p.BrandAction);
                                            }
                                        }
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
                                            onCtrlEnter: DockedQuestionSubmitCommand,
                                            onChange: DockedQuestionOptionNoteChangedCommand(i),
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
                                    using (ui.Row(role: Role.Button, label: prompt.IncludeOwnAnswer[qIndex] ? Loc.Instance["questions.own.exclude"] : Loc.Instance["questions.own.include"])
                                        .Size(16f)
                                        .Radius(4f)
                                        .Fill(ownAnswerSelected ? p.BrandAction : ColorF.Transparent)
                                        .Border(1.5f, ownAnswerSelected ? p.BrandAction : p.TextMuted)
                                        .Cursor(PointerCursor.Pointer)
                                        .OnClick(DockedQuestionToggleMultiOwnCommand))
                                    {
                                        if (ownAnswerSelected)
                                        {
                                            ui.Icon(ForgeIcons.Check).Size(10f).TextColor(p.TextOnBrand).Decorative();
                                        }
                                    }
                                }
                                else
                                {
                                    using (ui.Row()
                                        .Size(16f)
                                        .Radius(8f)
                                        .Border(1.5f, p.TextMuted)
                                        .ItemsCenter()
                                        .Justify(Justify.Center))
                                    {
                                        if (ownAnswerSelected)
                                        {
                                            ui.Box()
                                                .Size(8f)
                                                .Radius(4f)
                                                .Fill(p.BrandAction);
                                        }
                                    }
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
                                onCtrlEnter: DockedQuestionSubmitCommand,
                                onChange: DockedQuestionOwnAnswerChangedCommand,
                                id: "docked_q_own_answer");
                        }
                            }

                            if (hasOptionPreviews)
                            {
                                var selectedOptionIndex = prompt.SingleSelections[qIndex];
                                var cursorOptionIndex = prompt.ActiveOptionIndex >= 0 && prompt.ActiveOptionIndex < question.Options.Count
                                    ? prompt.ActiveOptionIndex
                                    : selectedOptionIndex >= 0 && selectedOptionIndex < question.Options.Count
                                        ? selectedOptionIndex
                                        : prompt.IsOtherSelected(qIndex)
                                            ? -1
                                            : 0;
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
                                    using (ui.Column()
                                        .Width(360f)
                                        .MinHeight(140f)
                                        .MaxHeight(360f)
                                        .Pad(new Edges(10f, 6f, 10f, 8f))
                                        .Gap(6f)
                                        .Radius(ForgeMetrics.RadiusSm)
                                        .Fill(p.SurfaceSubtle)
                                        .Border(1f, p.Border))
                                    {
                                        ui.Text(Loc.Instance.Format("questions.preview.label", ForgeQuestionPrompt.DisplayLabel(cursorOption.Label)))
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextSecondary)
                                            .Ellipsis();
                                        if (optionPreview.HasFile)
                                        {
                                            ui.ForgeButton(
                                                optionPreview.Title,
                                                DockedQuestionOpenFileCommand(optionPreview.ResolvedFile),
                                                tier: ForgeButtonTier.Flat,
                                                size: ForgeButtonSize.Compact,
                                                tooltip: Loc.Instance["questions.preview.openFile"]);
                                        }

                                        if (optionPreview.HasMarkdown && optionPreview.MarkdownDoc is { } optionPreviewDoc)
                                        {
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
                                                    DockedQuestionOpenOptionPreviewLinkCommand,
                                                    -2,
                                                    LoadTranscriptMarkdownImage);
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
                            DockedQuestionDeclineCommand,
                            tier: ForgeButtonTier.Outlined,
                            size: ForgeButtonSize.Compact);
                    }
                }
            }
        }
    }

    private void AddDiscussReasonChip(Ui<Command> ui, ForgePalette p, string label, int reasonIndex, bool selected)
    {
        using (ui.Row(id: reasonIndex, role: Role.Button, label: label)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(selected ? p.BrandTint : p.SurfaceSubtle)
            .Border(1f, selected ? p.BrandAction : p.Border)
            .HoverFill(selected ? p.BrandTint : p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .OnClick(DockedQuestionToggleReasonCommand(reasonIndex)))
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
        if (binding?.Prompt.QuestionPreview.MarkdownDoc?.LinkClicked is { Length: > 0 } url)
        {
            OpenResolvedLink(url);
        }
    }

    [Command]
    private void DockedQuestionOpenOptionPreviewLink()
    {
        var binding = FindDockedQuestionBinding(_questionBindings);
        if (binding?.Prompt.OptionPreview.MarkdownDoc?.LinkClicked is { Length: > 0 } url)
        {
            OpenResolvedLink(url);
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
            state.MarkdownDoc = MarkdownDocument.Parse(prepared);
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
        if (GetActiveSubAgent() is { } sub && rowIndex >= 0 && rowIndex < sub.Items.Count)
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
        if (!step.NeedsStoreLoad)
        {
            return;
        }

        var backend = _backend;
        var sid = sessionId;
        var thinkingSeq = step.ThinkingSeq;
        var thinkingIndex = step.ThinkingBlockIndex;
        var argsSeq = step.ArgumentsSeq;
        var resultSeq = step.ResultSeq;
        var callId = step.Family == ForgeStepFamily.Thinking || step.Question is not null ? string.Empty : step.Id;
        step.NeedsStoreLoad = false;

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
                    step.NeedsStoreLoad = true;
                    _statusMessage = Loc.Instance.Format("turn.detailReadFailed", ex.Message);
                });
                return;
            }

            EnqueueUiUpdate(() =>
            {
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
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await _backend.CompactSessionAsync(
                    session,
                    selectedModel,
                    effort,
                    ev => EnqueueAgentEvent(ev, selectedModel, session.Id, 0),
                    rootDefinition,
                    ev => EnqueueAgentEvent(ev, selectedModel, session.Id, 0, sessionOwned: true),
                    cancellation.Token).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    FinishComposerCompaction(cancellation);
                    if (!ok)
                    {
                        _statusMessage = Loc.Instance["turn.compactionUnavailable"];
                    }

                    ScheduleComposerNextPromptIfIdle();
                });
            }
            catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
            {
                EnqueueUiUpdate(() =>
                {
                    FinishComposerCompaction(cancellation);
                    _statusMessage = Loc.Instance["subagent.stopped"];
                    ScheduleComposerNextPromptIfIdle();
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    FinishComposerCompaction(cancellation);
                    _statusMessage = Loc.Instance.Format("compaction.manual.failed", ex.Message);
                    ScheduleComposerNextPromptIfIdle();
                });
            }
        });
    }

    private void FinishComposerCompaction(CancellationTokenSource cancellation)
    {
        _composerCompacting = false;
        if (ReferenceEquals(_composerCompactionCancellation, cancellation))
        {
            _composerCompactionCancellation = null;
        }

        cancellation.Dispose();
    }

    private IReadOnlyList<ContentBlock> BuildOutgoingUserBlocks()
    {
        if (_attachments.Count == 0)
        {
            return [];
        }

        List<ContentBlock>? blocks = null;
        for (var i = 0; i < _attachments.Count; i++)
        {
            var att = _attachments[i];
            const string filePrefix = "att_file:";
            if (!att.Id.StartsWith(filePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = att.Id[filePrefix.Length..];
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                const long maxBytes = 20L * 1024 * 1024;
                if (info.Length > maxBytes)
                {
                    continue;
                }

                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp")
                {
                    var mediaType = ext switch
                    {
                        ".png" => "image/png",
                        ".gif" => "image/gif",
                        ".webp" => "image/webp",
                        _ => "image/jpeg",
                    };
                    var bytes = File.ReadAllBytes(path);
                    (blocks ??= []).Add(new ImageBlock(mediaType, Convert.ToBase64String(bytes)) { Name = att.Name });
                }
                else if (ext is ".pdf" or ".mp3" or ".wav" or ".ogg" or ".m4a" or ".mp4" or ".mov" or ".webm")
                {
                    var mediaType = ext switch
                    {
                        ".pdf" => "application/pdf",
                        ".mp3" => "audio/mpeg",
                        ".wav" => "audio/wav",
                        ".ogg" => "audio/ogg",
                        ".m4a" => "audio/mp4",
                        ".mp4" => "video/mp4",
                        ".mov" => "video/quicktime",
                        _ => "video/webm",
                    };
                    var bytes = File.ReadAllBytes(path);
                    (blocks ??= []).Add(new FileBlock(mediaType, Convert.ToBase64String(bytes), att.Name));
                }
                else
                {
                    var text = File.ReadAllText(path);
                    (blocks ??= []).Add(TextAttachment.Create(att.Name, text));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                _statusMessage = Loc.Instance.Format("session.attachment.readFailedStatus", att.Name + " - " + ex.Message);
            }
        }

        return blocks ?? (IReadOnlyList<ContentBlock>)[];
    }

    private void InterjectLivePrompt(string content)
    {
        if (_backend is null || _activeLiveSession is null || string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        var interjection = _backend.TryInterject(_activeLiveSession.Id, content);
        if (interjection is null)
        {
            _queuedPrompts.Enqueue(content);
            _statusMessage = Loc.Instance["session.composer.queuedNoTurn"];
            return;
        }

        _statusMessage = Loc.Instance["session.composer.steeredStatus"];
    }
}

file static class ForgeLiveTranscriptExtensions
{
    public static bool SequencedUser(this ForgeTranscriptItem item) =>
        item.Kind == ForgeTranscriptRowKind.UserMessage && item.CanFork;
}

