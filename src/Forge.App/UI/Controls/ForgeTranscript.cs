using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CushtyUI;
using CushtyUI.Compositing;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// Kind of row rendered inside a virtualized <see cref="ForgeTranscript"/>.
/// </summary>
public enum ForgeTranscriptRowKind
{
    UserMessage,
    TurnMeta,
    TurnProcess,
    AssistantResponse,
    TurnFootnote,
    SyntheticNotice,
    Notice,
    ApprovalCard,
    SystemDivider,
    QuestionCard,
    BackgroundJobStrip,
    CompactionDivider,
    KeepBoundary,
}

public enum ForgeCompactionKind
{
    Running,
    Divider,
    Superseded,
    Failed,
    Interrupted,
}

/// <summary>
/// Lifecycle status of an agent turn.
/// </summary>
public enum ForgeTurnStatus
{
    Running,
    Completed,
    Failed,
    Stopped,
    Limit,
}

/// <summary>
/// Decision state for an interactive approval card inside the transcript.
/// </summary>
public enum ForgeApprovalState
{
    Pending,
    Approved,
    Rejected,
}

/// <summary>
/// One segment in the 24px 13-family turn duration bar (mirrors <c>TurnDurationBar.cs</c>). <see cref="StepIndex"/> names
/// the step it draws: the bar carries the steps that have a segment, so a segment's position is not a step's index.
/// </summary>
public readonly record struct ForgeDurationSegment(
    ForgeStepFamily Family,
    string Label,
    float Weight,
    string DurationText,
    bool HasError = false,
    double DurationMs = 0,
    bool IsActive = false,
    int StepIndex = 0,
    string? HoverPreview = null);

internal enum ForgeStepTextState : byte
{
    None,
    Thinking,
    Recorded,
    Failed,
    Completed,
    Running,
    AwaitingApproval,
}

internal enum ForgeTranscriptLiveStatus : byte
{
    None,
    Working,
    Running,
    WaitingApproval,
}

/// <summary>
/// One collapsible tool/thinking/diff step inside a <see cref="ForgeTranscriptRowKind.TurnProcess"/> row.
/// </summary>
public sealed class ForgeStepItem
{
    public required string Id { get; set; }
    public required ForgeStepFamily Family { get; set; }
    public required string Title { get; set; }
    public required string TargetSummary { get; set; }
    public required string DurationText { get; set; }
    public double DurationMs { get; set; }
    public bool IsCompleted { get; set; } = true;
    public bool HasError { get; set; }
    public bool IsDenied { get; set; }
    public bool IsAwaitingApproval { get; set; }
    public bool IsExpanded { get; set; }
    public string? DetailText { get; set; }
    public string? ArgumentsText { get; set; }
    public string? OutputText { get; set; }
    public string? ProgressTail { get; set; }
    public string? TargetPath { get; set; }
    public string? SavedOutputPath { get; set; }
    public string? FooterText { get; set; }
    internal ForgeStepTextState TextState { get; set; }
    public IReadOnlyList<string>? DiffLines { get; init; }
    public IReadOnlyList<string>? InnerCalls { get; set; }
    public IReadOnlyList<ForgeMessageAttachment>? Images { get; set; }

    /// <summary>Stored assistant-message seq this tool's arguments were persisted under (0 when not lazy).</summary>
    public long ArgumentsSeq { get; set; }

    /// <summary>Stored tool-message seq this call's result was persisted under (0 when not lazy).</summary>
    public long ResultSeq { get; set; }

    /// <summary>Stored assistant-message seq holding this step's reasoning text.</summary>
    public long ThinkingSeq { get; set; }

    /// <summary>Index of the reasoning block within that message.</summary>
    public int ThinkingBlockIndex { get; set; }

    /// <summary>True while a drawer needs stored text loaded by the owning app.</summary>
    public bool NeedsStoreLoad { get; set; }

    /// <summary>True while the owning app's background store read for this step is in flight.</summary>
    internal bool IsStoreLoading { get; set; }

    /// <summary>The streamed reasoning never found a stored block to reload from, so once its drawer closes its text is dropped.</summary>
    internal bool ReleaseUnboundThinkingDetail { get; set; }

    /// <summary>Background job attached to this call when the tool started one.</summary>
    public ForgeBackgroundJobItem? BackgroundJob { get; set; }

    /// <summary>
    /// The recorded step started a background job: a replayed turn has no job object to attach, so this marker is what
    /// says the call outlived its step. Such a step keeps its row here and in the drawer, and has no bar segment.
    /// </summary>
    public bool IsBackgroundJob { get; set; }

    // Cached drawer rendering (formatted JSON or script source, language / output grammar).
    public string? DrawnArgumentsText { get; set; }
    public string? DrawnArgumentsSource { get; set; }
    public string DrawnArgumentsLanguage { get; set; } = string.Empty;
    public bool DrawnArgumentsIsScript { get; set; }
    public string? DrawnOutputLanguage { get; set; }
    public string? DrawnOutputLanguagePath { get; set; }
    internal ForgeScriptReport? ScriptReport { get; set; }
    internal string? ScriptReportSource { get; set; }

    internal void ReleaseReloadableDetail()
    {
        if (ThinkingSeq > 0)
        {
            DetailText = null;
            NeedsStoreLoad = true;
        }
        else if (ReleaseUnboundThinkingDetail)
        {
            DetailText = null;
            ReleaseUnboundThinkingDetail = false;
        }

        if (ArgumentsSeq > 0)
        {
            ArgumentsText = null;
            DrawnArgumentsText = null;
            DrawnArgumentsSource = null;
            NeedsStoreLoad = true;
        }

        if (ResultSeq > 0)
        {
            OutputText = null;
            DetailText = null;
            if (ScriptReport is { HasBlocks: true })
            {
                InnerCalls = null;
            }

            ScriptReport = null;
            ScriptReportSource = null;
            DrawnOutputLanguage = null;
            DrawnOutputLanguagePath = null;
            if (Images is { } images)
            {
                for (var i = 0; i < images.Count; i++)
                {
                    images[i].ReleaseImage();
                }
            }

            NeedsStoreLoad = true;
        }
    }
}

internal sealed class ForgeDividerPayload
{
    public string Line { get; set; } = string.Empty;
    public string Tooltip { get; set; } = string.Empty;
    public bool HasFailed { get; set; }
    public string ModelLabel { get; set; } = string.Empty;
    public string SpendText { get; set; } = string.Empty;
}

internal sealed class ForgeTurnProcessPayload
{
    public string StepSummaryText { get; set; } = string.Empty;
    public string ElapsedText { get; set; } = string.Empty;
    public string LiveStatusText { get; set; } = string.Empty;
    public bool IsThinking { get; set; }
    public bool IsStepsExpanded { get; set; }
    public int ActiveSegmentIndex { get; set; }
    public int ActiveClusterFirst { get; set; } = -1;
    public int ActiveClusterCount { get; set; }
    public bool DrilledFromCluster { get; set; }
    public IReadOnlyList<ForgeDurationSegment>? Segments { get; set; }
    public IReadOnlyList<ForgeStepItem>? Steps { get; set; }
    public double StageElapsedSeconds { get; set; }
    public ForgeTranscriptLiveStatus LiveStatus { get; set; }
    public string LiveStatusTarget { get; set; } = string.Empty;
    public double LiveStatusElapsedSeconds { get; set; }
    public float DrawerHeight { get; set; }
    public int BarLayoutVersion { get; set; }
    public int CachedBarVersion { get; set; } = -1;
    public int CachedBarSegmentCount { get; set; }
    public float CachedBarWidth { get; set; }
    public ForgeTurnBarSlot[]? CachedBarSlots { get; set; }
    public int CachedBarSlotCount { get; set; }
    public string[]? CachedBarLabels { get; set; }
}

internal sealed class ForgeBackgroundJobPayload
{
    public string Tool { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public ForgeBackgroundJobItem? Job { get; set; }
    public string? Id { get; set; }
    public bool IsError { get; set; }
}

internal sealed class ForgeQuestionRowPayload
{
    public string Prompt { get; set; } = string.Empty;
    public int SelectedIndex { get; set; } = -1;
    public bool IsAnswered { get; set; }
    public bool IsReceiptExpanded { get; set; }
    public string AnswerSummary { get; set; } = string.Empty;
    public ForgeQuestionPrompt? Question { get; set; }
}

internal sealed class ForgeApprovalPayload
{
    public string Title { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public ForgeApprovalState State { get; set; } = ForgeApprovalState.Pending;
    public ApprovalRequest? Request { get; set; }
    public string? Note { get; set; }
    public string WaitingText { get; set; } = string.Empty;
    public bool CanGrantDirectory { get; set; }
    public bool ArgumentsLong { get; set; }
    public IReadOnlyList<string>? Directories { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsCollapsed { get; set; }
    public string? SessionTitle { get; set; }
    public string ToolName { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string SideEffectText { get; set; } = string.Empty;
    public string ScriptText { get; set; } = string.Empty;
}

internal sealed class ForgeCompactionPayload
{
    public ForgeCompactionKind Kind { get; set; } = ForgeCompactionKind.Divider;
    public string Title { get; set; } = string.Empty;
    public string UsageText { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public string StreamingText { get; set; } = string.Empty;
    public long? KeepSeq { get; set; }
    public bool IsExpanded { get; set; }
    public MarkdownDocument? SummaryDoc { get; set; }
}

/// <summary>
/// Pre-formatted transcript row descriptor designed for zero-allocation virtualized rendering (100k+ rows).
/// Kind-specific fields live in nullable payloads allocated only for rows of that kind.
/// </summary>
public sealed class ForgeTranscriptItem
{
    private ForgeDividerPayload? _divider;
    private ForgeTurnProcessPayload? _turnProcess;
    private ForgeBackgroundJobPayload? _backgroundJob;
    private ForgeQuestionRowPayload? _question;
    private ForgeApprovalPayload? _approval;
    private ForgeCompactionPayload? _compaction;

    private ForgeDividerPayload EnsureDivider() => _divider ??= new();
    private ForgeTurnProcessPayload EnsureTurnProcess() => _turnProcess ??= new();
    private ForgeBackgroundJobPayload EnsureBackgroundJob() => _backgroundJob ??= new();
    private ForgeQuestionRowPayload EnsureQuestion() => _question ??= new();
    private ForgeApprovalPayload EnsureApproval() => _approval ??= new();
    private ForgeCompactionPayload EnsureCompaction() => _compaction ??= new();

    public required string Id { get; init; }
    public required ForgeTranscriptRowKind Kind { get; init; }
    public long Seq { get; set; }
    public int Round { get; set; }
    public DateTimeOffset At { get; init; }
    public string Timestamp { get; set; } = string.Empty;
    public string AuthorLabel { get; set; } = string.Empty;
    public string ModelBadge { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    // User message extras (attachments, mentions, round/action state)
    public IReadOnlyList<ForgeMessageAttachment>? Attachments { get; init; }
    public IReadOnlyList<ContentBlock>? MentionBlocks { get; init; }
    public string RoundLabel { get; set; } = string.Empty;
    public string GapLabel { get; set; } = string.Empty;
    public string? DeliveryMark { get; init; }
    public bool CanCopy { get; set; } = true;
    public bool CanFork { get; set; }
    public bool CanRevert { get; set; }
    public bool IsCopied { get; set; }
    public bool IsLatestPrompt { get; set; }

    // Notice extras (one-line notices and synthetic notices)
    public string NoticeDetail { get; set; } = string.Empty;
    public string? NoticeTooltip { get; set; }
    public bool NoticeFromUser { get; init; }
    public bool IsReviewApproved { get; init; }
    public bool IsReviewChangesRequested { get; init; }
    public bool IsReviewUnstructured { get; init; }
    public bool IsError { get; init; }

    // Turn meta / footnote extras
    public bool IsStopping { get; set; }
    public bool IsWorking { get; set; }
    public ForgeTurnStatus TurnStatus { get; set; } = ForgeTurnStatus.Completed;
    public string TurnHeaderMeta { get; set; } = string.Empty;
    public string TurnStatusBadge { get; set; } = string.Empty;
    public string TurnFootnoteText { get; set; } = string.Empty;
    public bool CanRetry { get; set; }
    public bool CanResume { get; set; }
    public bool IsStageCurrent { get; set; }
    public int StageIndex { get; set; }

    // Round-end divider extras (SystemDivider)
    public string DividerLine { get => _divider?.Line ?? string.Empty; set { if (_divider is null && string.IsNullOrEmpty(value)) return; EnsureDivider().Line = value; } }
    public string DividerTooltip { get => _divider?.Tooltip ?? string.Empty; set { if (_divider is null && string.IsNullOrEmpty(value)) return; EnsureDivider().Tooltip = value; } }
    public bool DividerHasFailed { get => _divider?.HasFailed ?? false; init { if (value) EnsureDivider().HasFailed = true; } }
    public string DividerModelLabel { get => _divider?.ModelLabel ?? string.Empty; init { if (!string.IsNullOrEmpty(value)) EnsureDivider().ModelLabel = value; } }
    public string DividerSpendText { get => _divider?.SpendText ?? string.Empty; set { if (_divider is null && string.IsNullOrEmpty(value)) return; EnsureDivider().SpendText = value; } }

    public bool IsStreaming { get; set; }

    /// <summary>Pre-parsed Markdown document (headings, lists, tables, inline code, syntax-highlighted fenced blocks, Mermaid).</summary>
    public MarkdownDocument? MarkdownDoc { get; set; }

    /// <summary>Block ids whose Mermaid diagram is currently shown as source code instead of the rendered diagram.</summary>
    public HashSet<long>? ExpandedDiagramBlocks { get; set; }

    /// <summary>Connects the 1px vertical timeline rail to the row immediately above this row.</summary>
    public bool HasRailAbove { get; set; }

    /// <summary>Connects the 1px vertical timeline rail to the row immediately below this row.</summary>
    public bool HasRailBelow { get; set; }

    // TurnProcess (Stage Card) fields — turn bar view and duration bar fields
    public string StepSummaryText { get => _turnProcess?.StepSummaryText ?? string.Empty; set { if (_turnProcess is null && string.IsNullOrEmpty(value)) return; EnsureTurnProcess().StepSummaryText = value; } }
    public string ElapsedText { get => _turnProcess?.ElapsedText ?? string.Empty; set { if (_turnProcess is null && string.IsNullOrEmpty(value)) return; EnsureTurnProcess().ElapsedText = value; } }
    /// <summary>Right-side live thinking/running indicator on the stage header; empty once thinking/execution finishes.</summary>
    public string LiveStatusText { get => _turnProcess?.LiveStatusText ?? string.Empty; set { if (_turnProcess is null && string.IsNullOrEmpty(value)) return; EnsureTurnProcess().LiveStatusText = value; } }
    public bool IsThinking { get => _turnProcess?.IsThinking ?? false; set { if (_turnProcess is null && !value) return; EnsureTurnProcess().IsThinking = value; } }
    public bool IsStepsExpanded { get => _turnProcess?.IsStepsExpanded ?? false; set { if (_turnProcess is null && !value) return; EnsureTurnProcess().IsStepsExpanded = value; } }
    public int ActiveSegmentIndex { get => _turnProcess?.ActiveSegmentIndex ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().ActiveSegmentIndex = value; } }
    public int ActiveClusterFirst { get => _turnProcess?.ActiveClusterFirst ?? -1; set { if (_turnProcess is null && value == -1) return; EnsureTurnProcess().ActiveClusterFirst = value; } }
    public int ActiveClusterCount { get => _turnProcess?.ActiveClusterCount ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().ActiveClusterCount = value; } }
    public bool DrilledFromCluster { get => _turnProcess?.DrilledFromCluster ?? false; set { if (_turnProcess is null && !value) return; EnsureTurnProcess().DrilledFromCluster = value; } }
    public IReadOnlyList<ForgeDurationSegment>? Segments { get => _turnProcess?.Segments; set { if (_turnProcess is null && value is null) return; EnsureTurnProcess().Segments = value; } }
    public IReadOnlyList<ForgeStepItem>? Steps { get => _turnProcess?.Steps; set { if (_turnProcess is null && value is null) return; EnsureTurnProcess().Steps = value; } }
    internal double StageElapsedSeconds { get => _turnProcess?.StageElapsedSeconds ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().StageElapsedSeconds = value; } }
    internal ForgeTranscriptLiveStatus LiveStatus { get => _turnProcess?.LiveStatus ?? ForgeTranscriptLiveStatus.None; set { if (_turnProcess is null && value == ForgeTranscriptLiveStatus.None) return; EnsureTurnProcess().LiveStatus = value; } }
    internal string LiveStatusTarget { get => _turnProcess?.LiveStatusTarget ?? string.Empty; set { if (_turnProcess is null && string.IsNullOrEmpty(value)) return; EnsureTurnProcess().LiveStatusTarget = value; } }
    internal double LiveStatusElapsedSeconds { get => _turnProcess?.LiveStatusElapsedSeconds ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().LiveStatusElapsedSeconds = value; } }
    internal ForgeTranscriptRefreshKind RefreshKind { get; set; }
    internal object? RefreshState { get; set; }

    internal void SetRefresh(ForgeTranscriptRefreshKind kind, object? state = null)
    {
        RefreshKind = kind;
        RefreshState = state;
    }

    internal void RefreshLocalizedText() => ForgeTranscriptLocalization.RefreshRow(this);

    internal void ReleaseUnboundThinkingDetails()
    {
        if (_turnProcess?.Steps is not { } steps)
        {
            return;
        }

        var openSegment = _turnProcess.IsStepsExpanded && steps.Count > 0
            ? Math.Clamp(_turnProcess.ActiveSegmentIndex, 0, steps.Count - 1)
            : -1;
        for (var i = 0; i < steps.Count; i++)
        {
            if (i == openSegment)
            {
                continue;
            }

            var step = steps[i];
            if (step.ReleaseUnboundThinkingDetail && (!_turnProcess.IsStepsExpanded || !step.IsExpanded))
            {
                step.DetailText = null;
                step.ReleaseUnboundThinkingDetail = false;
            }
        }
    }

    internal void ReleaseClosedDrawerDetails()
    {
        if (_turnProcess?.Steps is { } steps)
        {
            var openSegment = _turnProcess.IsStepsExpanded && steps.Count > 0
                ? Math.Clamp(_turnProcess.ActiveSegmentIndex, 0, steps.Count - 1)
                : -1;
            for (var i = 0; i < steps.Count; i++)
            {
                if (i == openSegment)
                {
                    continue;
                }

                if (!_turnProcess.IsStepsExpanded || !steps[i].IsExpanded)
                {
                    steps[i].ReleaseReloadableDetail();
                }
            }
        }

        if (_compaction is { IsExpanded: false, SummaryDoc: not null })
        {
            _compaction.SummaryDoc = null;
            ForgeMarkdownCache.Remove(this);
        }
    }

    /// <summary>Dragged drawer body height in px; 0 uses the opening share (40% of the transcript, minimum 120).</summary>
    public float DrawerHeight { get => _turnProcess?.DrawerHeight ?? 0f; set { if (_turnProcess is null && value == 0f) return; EnsureTurnProcess().DrawerHeight = value; } }

    // Cached duration-bar layout to skip water-filling recomputation on steady-state frames
    internal int BarLayoutVersion { get => _turnProcess?.BarLayoutVersion ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().BarLayoutVersion = value; } }
    internal int CachedBarVersion { get => _turnProcess?.CachedBarVersion ?? -1; set { if (_turnProcess is null && value == -1) return; EnsureTurnProcess().CachedBarVersion = value; } }
    internal int CachedBarSegmentCount { get => _turnProcess?.CachedBarSegmentCount ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().CachedBarSegmentCount = value; } }
    internal float CachedBarWidth { get => _turnProcess?.CachedBarWidth ?? 0f; set { if (_turnProcess is null && value == 0f) return; EnsureTurnProcess().CachedBarWidth = value; } }
    internal ForgeTurnBarSlot[]? CachedBarSlots { get => _turnProcess?.CachedBarSlots; set { if (_turnProcess is null && value is null) return; EnsureTurnProcess().CachedBarSlots = value; } }
    internal int CachedBarSlotCount { get => _turnProcess?.CachedBarSlotCount ?? 0; set { if (_turnProcess is null && value == 0) return; EnsureTurnProcess().CachedBarSlotCount = value; } }
    internal string[]? CachedBarLabels { get => _turnProcess?.CachedBarLabels; set { if (_turnProcess is null && value is null) return; EnsureTurnProcess().CachedBarLabels = value; } }

    // AssistantResponse intermediate narration pill (e.g. "过程旁白 · +22.1s")
    public string NarrationBadge { get; set; } = string.Empty;
    public bool IsNarrationExpanded { get; set; }

    // BackgroundJobStrip inline row (e.g. "↳ Shell 完成 dotnet build ...")
    public string BackgroundJobTool { get => _backgroundJob?.Tool ?? string.Empty; init { if (!string.IsNullOrEmpty(value)) EnsureBackgroundJob().Tool = value; } }
    public string BackgroundJobStatus { get => _backgroundJob?.Status ?? string.Empty; set { if (_backgroundJob is null && string.IsNullOrEmpty(value)) return; EnsureBackgroundJob().Status = value; } }
    public string BackgroundJobCommand { get => _backgroundJob?.Command ?? string.Empty; init { if (!string.IsNullOrEmpty(value)) EnsureBackgroundJob().Command = value; } }

    // QuestionCard (AskUser interactive widget)
    public string QuestionPrompt { get => _question?.Prompt ?? string.Empty; set { if (_question is null && string.IsNullOrEmpty(value)) return; EnsureQuestion().Prompt = value; } }
    public int QuestionSelectedIndex { get => _question?.SelectedIndex ?? -1; set { if (_question is null && value == -1) return; EnsureQuestion().SelectedIndex = value; } }
    public bool QuestionIsAnswered { get => _question?.IsAnswered ?? false; set { if (_question is null && !value) return; EnsureQuestion().IsAnswered = value; } }
    public bool QuestionIsReceiptExpanded { get => _question?.IsReceiptExpanded ?? false; set { if (_question is null && !value) return; EnsureQuestion().IsReceiptExpanded = value; } }
    public string QuestionAnswerSummary { get => _question?.AnswerSummary ?? string.Empty; set { if (_question is null && string.IsNullOrEmpty(value)) return; EnsureQuestion().AnswerSummary = value; } }
    public ForgeQuestionPrompt? Question { get => _question?.Question; set { if (_question is null && value is null) return; EnsureQuestion().Question = value; } }

    // SyntheticNotice fields
    public ForgeTone NoticeTone { get; init; } = ForgeTone.Brand;
    public string NoticeTitle { get; set; } = string.Empty;

    // Synthetic notice / background job strip target: background job id or sub-agent child session id.
    public string NoticeTargetId { get; init; } = string.Empty;
    public bool NoticeTargetIsSubAgent { get; init; }

    // ApprovalCard fields
    public string ApprovalTitle { get => _approval?.Title ?? string.Empty; set { if (_approval is null && string.IsNullOrEmpty(value)) return; EnsureApproval().Title = value; } }
    public string ApprovalCommand { get => _approval?.Command ?? string.Empty; set { if (_approval is null && string.IsNullOrEmpty(value)) return; EnsureApproval().Command = value; } }
    public ForgeApprovalState ApprovalState { get => _approval?.State ?? ForgeApprovalState.Pending; set { if (_approval is null && value == ForgeApprovalState.Pending) return; EnsureApproval().State = value; } }
    public ApprovalRequest? ApprovalRequest { get => _approval?.Request; set { if (_approval is null && value is null) return; EnsureApproval().Request = value; } }
    public string? ApprovalNote { get => _approval?.Note; set { if (_approval is null && value is null) return; EnsureApproval().Note = value; } }
    public string ApprovalWaitingText { get => _approval?.WaitingText ?? string.Empty; set { if (_approval is null && string.IsNullOrEmpty(value)) return; EnsureApproval().WaitingText = value; } }
    public bool ApprovalCanGrantDirectory { get => _approval?.CanGrantDirectory ?? false; init { if (value) EnsureApproval().CanGrantDirectory = true; } }
    public bool ApprovalArgumentsLong { get => _approval?.ArgumentsLong ?? false; init { if (value) EnsureApproval().ArgumentsLong = true; } }
    public IReadOnlyList<string>? ApprovalDirectories { get => _approval?.Directories; init { if (value is not null) EnsureApproval().Directories = value; } }
    public DateTimeOffset ApprovalCreatedAt { get => _approval?.CreatedAt ?? default; init { if (value != default) EnsureApproval().CreatedAt = value; } }
    public bool ApprovalIsCollapsed { get => _approval?.IsCollapsed ?? false; set { if (_approval is null && !value) return; EnsureApproval().IsCollapsed = value; } }
    public string? ApprovalSessionTitle { get => _approval?.SessionTitle; init { if (value is not null) EnsureApproval().SessionTitle = value; } }
    public string ApprovalToolName { get => _approval?.ToolName ?? string.Empty; init { if (!string.IsNullOrEmpty(value)) EnsureApproval().ToolName = value; } }
    public string ApprovalWorkingDirectory { get => _approval?.WorkingDirectory ?? string.Empty; init { if (!string.IsNullOrEmpty(value)) EnsureApproval().WorkingDirectory = value; } }
    public string ApprovalSideEffectText { get => _approval?.SideEffectText ?? string.Empty; set { if (_approval is null && string.IsNullOrEmpty(value)) return; EnsureApproval().SideEffectText = value; } }
    public string ApprovalScriptText { get => _approval?.ScriptText ?? string.Empty; init { if (!string.IsNullOrEmpty(value)) EnsureApproval().ScriptText = value; } }

    // Background job extras
    public ForgeBackgroundJobItem? BackgroundJob { get => _backgroundJob?.Job; init { if (value is not null) EnsureBackgroundJob().Job = value; } }
    public string? BackgroundJobId { get => _backgroundJob?.Id; init { if (value is not null) EnsureBackgroundJob().Id = value; } }
    public bool BackgroundJobIsError { get => _backgroundJob?.IsError ?? false; set { if (_backgroundJob is null && !value) return; EnsureBackgroundJob().IsError = value; } }

    // CompactionDivider fields (compaction divider state)
    public ForgeCompactionKind CompactionKind { get => _compaction?.Kind ?? ForgeCompactionKind.Divider; set { if (_compaction is null && value == ForgeCompactionKind.Divider) return; EnsureCompaction().Kind = value; } }
    public string CompactionTitle { get => _compaction?.Title ?? string.Empty; set { if (_compaction is null && string.IsNullOrEmpty(value)) return; EnsureCompaction().Title = value; } }
    public string CompactionUsageText { get => _compaction?.UsageText ?? string.Empty; set { if (_compaction is null && string.IsNullOrEmpty(value)) return; EnsureCompaction().UsageText = value; } }
    public string CompactionSummary { get => _compaction?.Summary ?? string.Empty; set { if (_compaction is null && string.IsNullOrEmpty(value)) return; EnsureCompaction().Summary = value; } }
    public string CompactionError { get => _compaction?.Error ?? string.Empty; set { if (_compaction is null && string.IsNullOrEmpty(value)) return; EnsureCompaction().Error = value; } }
    public string CompactionStreamingText { get => _compaction?.StreamingText ?? string.Empty; set { if (_compaction is null && string.IsNullOrEmpty(value)) return; EnsureCompaction().StreamingText = value; } }
    public long? CompactionKeepSeq { get => _compaction?.KeepSeq; set { if (_compaction is null && value is null) return; EnsureCompaction().KeepSeq = value; } }
    public bool IsCompactionExpanded { get => _compaction?.IsExpanded ?? false; set { if (_compaction is null && !value) return; EnsureCompaction().IsExpanded = value; } }
    public MarkdownDocument? CompactionSummaryDoc { get => _compaction?.SummaryDoc; set { if (_compaction is null && value is null) return; EnsureCompaction().SummaryDoc = value; } }
}

/// <summary>
/// Static/cached message factories for <see cref="ForgeTranscript"/> so rendering allocates zero closures per frame.
/// </summary>
public readonly record struct ForgeTranscriptCallbacks<TMessage>(
    TMessage OnEdgesChanged,
    TMessage OnJumpToLatest,
    Func<int, TMessage> OnOpenLink,
    TMessage OnDismissRowContextMenu,
    TMessage OnCopySelection,
    Func<int, TMessage> OnOpenRowContextMenu,
    Func<int, int, TMessage> OnToggleTurnSteps,
    Func<int, int, TMessage> OnToggleStepDetail,
    Func<int, TMessage> OnCopyRow,
    Func<int, TMessage> OnEditUserRow,
    Func<int, TMessage> OnForkUserRow,
    Func<int, TMessage> OnApproveRow,
    Func<int, TMessage> OnRejectRow,
    Func<int, TMessage>? OnApproveGrantDirectoryRow = null,
    Func<int, TMessage>? OnToggleApprovalArguments = null,
    Func<int, int, TMessage>? OnSelectQuestionOption = null,
    Func<int, TMessage>? OnSubmitQuestion = null,
    Func<int, TMessage>? OnToggleQuestionReceipt = null,
    Func<int, int, TMessage>? OnToggleQuestionOptions = null,
    Func<int, TMessage>? OnToggleCompaction = null,
    Func<int, int, int, TMessage>? OnOpenTurnCluster = null,
    Func<int, int, TMessage>? OnDrillClusterStep = null,
    Func<int, TMessage>? OnBackToCluster = null,
    Func<int, TMessage>? OnRevertUserRow = null,
    Func<int, TMessage>? OnRetryTurn = null,
    Func<int, TMessage>? OnResumeTurn = null,
    Func<int, int, TMessage>? OnQuestionSelectSingle = null,
    Func<int, int, TMessage>? OnQuestionToggleMulti = null,
    Func<int, TMessage>? OnQuestionPrev = null,
    Func<int, TMessage>? OnQuestionNext = null,
    Func<int, TMessage>? OnQuestionDecline = null,
    TMessage? OnQuestionToggleDock = null,
    Func<int, int, TMessage>? OnOpenAttachment = null,
    Func<long, TMessage>? OnToggleDiagramSource = null,
    Func<int, TMessage>? OnToggleTurnCollapse = null,
    Func<string, TMessage>? OnCancelBackgroundJob = null,
    Func<int, TMessage>? OnOpenNoticeTarget = null,
    Func<int, int, TMessage>? OnSelectQuestionQuestion = null,
    Func<int, TMessage>? OnToggleNarration = null,
    Func<int, TMessage>? OnCloseTurnDrawer = null,
    Func<string, ImageSource?>? OnLoadImage = null,
    Func<string, TMessage>? OnOpenPath = null,
    Func<int, TMessage>? OnSelectAllRow = null,
    Func<int, TMessage>? OnDrawerGripDrag = null,
    Func<long, TMessage>? OnFixMermaid = null,
    Func<long, TMessage>? OnOpenMermaidViewer = null,
    Action<ForgeMessageAttachment>? OnRequestAttachmentImage = null,
    Func<string, TMessage>? OnOpenImageLink = null) where TMessage : struct;

/// <summary>
/// Reusable, NativeAOT-safe, variable-height virtualized transcript control built directly on CushtyUI
/// <see cref="ListRows"/> + <c>Virtualize(rows, edges).StickToEnd().Scrollbars(...)</c>:
/// - Continuous 1px timeline rail linking User Bubble -> Stage Cards -> Final Assistant Card.
/// - A 6px circular brand dot on the 1px rail, replaced by a small spinner while its stage is current; both are vertically
///   aligned to the 28px stage card header center.
/// - 24px 13-family duration bar with segment labels &amp; timing text (mirrors <c>TurnDurationBar.cs</c>).
/// - Flat cards with 1px hairline borders (no shadows).
/// - Native CushtyUI Markdown, syntax-highlighted code blocks (horizontal scroll on overflow), Mermaid diagram rendering,
///   text selection (<c>.Selectable(true)</c>), and right-click <c>ContextMenu</c>.
/// </summary>
public static class ForgeTranscript
{
    private const float RailGutterWidth = 17f;
    private const float StageHeaderHeight = 28f;

    // Selectable card ids for row-level Select all (the list itself carries rowIndex ids for hit handling).
    internal static ElementId RowSelectableId(int rowIndex) => rowIndex + 1_000_000;
    internal static ElementId DrawerSelectableId(int rowIndex) => rowIndex + 2_000_000;
    internal static ElementId DrawerContentId(int rowIndex) => rowIndex + 3_000_000;
    private const float StageRowTopPad = 6f;
    private const float DurationBarHeight = 24f;

    // Centered triangle pointer beneath the active duration bar pointing into the expanded drawer
    private static readonly VectorPath ActiveBarTriangle = VectorPath.Parse("M 0 8 L 4 3 L 8 8 Z", 8f);

    private sealed record RichTextStyleSnapshot(int Version, RichTextStyle Light, RichTextStyle Dark);

    private static RichTextStyleSnapshot _richTextStyles = new(
        -1,
        CreateRichTextStyle(ForgePalette.Light, global::CushtyUI.Theme.Light),
        CreateRichTextStyle(ForgePalette.Dark, global::CushtyUI.Theme.Dark));

    internal static RichTextStyle GetRichTextStyle(ForgePalette p)
    {
        var version = ForgeFonts.Version;
        var snapshot = Volatile.Read(ref _richTextStyles);
        if (snapshot.Version == version)
        {
            return p.IsDark ? snapshot.Dark : snapshot.Light;
        }

        var updated = new RichTextStyleSnapshot(
            version,
            ApplyCurrentFonts(snapshot.Light),
            ApplyCurrentFonts(snapshot.Dark));
        var prior = Interlocked.CompareExchange(ref _richTextStyles, updated, snapshot);
        if (!ReferenceEquals(prior, snapshot) && prior.Version >= version)
        {
            return p.IsDark ? prior.Dark : prior.Light;
        }

        return p.IsDark ? updated.Dark : updated.Light;
    }

    private static RichTextStyle ApplyCurrentFonts(RichTextStyle style) =>
        style with
        {
            Regular = ForgeFonts.UiRegular,
            Bold = ForgeFonts.UiBold,
            Italic = ForgeFonts.UiItalic,
            BoldItalic = ForgeFonts.UiBoldItalic,
            Code = ForgeFonts.Code,
            CodeSize = ForgeMetrics.FontSizeCode,
        };

    public static void RenderForgeTranscript<TMessage>(
        this Ui<TMessage> ui,
        ElementId listId,
        ListRows rows,
        IReadOnlyList<ForgeTranscriptItem> items,
        in ForgeTranscriptCallbacks<TMessage> callbacks,
        string? workspaceRoot = null,
        int contextMenuRowIndex = -1,
        bool hasTextSelection = false,
        float viewportWidth = 0f,
        string? emptyTitle = null,
        string? emptySubtitle = null,
        bool hasOlderMessages = false,
        bool isLoadingOlder = false,
        bool olderLoadFailed = false,
        TMessage? onLoadOlder = default,
        float viewportHeight = 0f,
        PointerDrag? drawerGripDrag = null,
        bool isLoading = false)
        where TMessage : struct
    {
        var p = ui.Palette();
        emptyTitle ??= Loc.Instance["session.empty.title"];
        emptySubtitle ??= Loc.Instance["session.empty.subtitle"];
        var richStyle = GetRichTextStyle(p);

        using (ui.Column()
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .Fill(p.CardBg))
        {
            if (items.Count == 0)
            {
                using (ui.Column()
                    .Grow()
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .Gap(ForgeMetrics.Space2)
                    .Pad(ForgeMetrics.Space6))
                {
                    if (isLoading)
                    {
                        ui.Icon(ForgeIcons.Refresh)
                            .Size(20f)
                            .TextColor(p.BrandAction)
                            .Loop(LoopKind.Shimmer, 1.6f)
                            .Decorative();
                        ui.Text(Loc.Instance["session.loadingConversation"])
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .TextColor(p.TextMuted);
                    }
                    else
                    {
                        ui.Icon(ForgeIcons.Chat).Size(28f).TextColor(p.BrandAction).Decorative();
                        ui.Text(emptyTitle).FontSize(ForgeMetrics.FontSizeLg).UiBold().TextColor(p.TextPrimary);
                        ui.Text(emptySubtitle).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted).Wrap();
                    }
                }

                return;
            }

            // Gap(0f) lets the 1px vertical timeline rail connect seamlessly across User -> Stages -> Assistant rows.
            // Scrollbars(gutter: true) provides the native compositor overlay scrollbar without covering content.
            var listEl = ui.Column(id: listId, label: Loc.Instance["transcript.regionName"])
                .Grow()
                .MinWidth(0f)
                .MinHeight(0f)
                .Pad(new Edges(ForgeMetrics.ChatTranscriptPadding, ForgeMetrics.Space3, ForgeMetrics.ChatTranscriptPadding, ForgeMetrics.Space4))
                .Gap(0f)
                .Scrollbars(ForgeMetrics.ScrollBarSize, gutter: true)
                .Virtualize(rows, callbacks.OnEdgesChanged)
                .StickToEnd();

            using (var list = listEl)
            {
                var win = list.RowsOnScreen;
                var end = Math.Min(win.End, items.Count);
                for (var i = win.First; i < end; i++)
                {
                    RenderRow(ui, p, richStyle, items[i], i, viewportWidth, viewportHeight, drawerGripDrag, workspaceRoot, in callbacks);
                }
            }

            // Right-click ContextMenu: Copy (selection or whole card) and Select all.
            if (contextMenuRowIndex >= 0 && contextMenuRowIndex < items.Count)
            {
                using (ui.ForgeContextMenu(callbacks.OnDismissRowContextMenu, minWidth: 168f, maxWidth: 240f, id: "transcript_row_ctx_menu"))
                {
                    ui.ForgeMenuRow(
                        Loc.Instance["chat.selection.copy"],
                        hasTextSelection ? callbacks.OnCopySelection : callbacks.OnCopyRow(contextMenuRowIndex),
                        icon: ForgeIcons.Copy);
                    if (callbacks.OnSelectAllRow is not null)
                    {
                        ui.ForgeMenuRow(Loc.Instance["chat.selection.selectAll"], callbacks.OnSelectAllRow(contextMenuRowIndex), icon: ForgeIcons.Text);
                    }
                }
            }

            // Manual history loading: shown only while the reader is near the oldest loaded row (a failed read offers its
            // retry there too), never prefetched and never pinned over the transcript from the bottom.
            if ((hasOlderMessages || olderLoadFailed) && onLoadOlder.HasValue && rows.NearStart)
            {
                using (ui.Row(id: "transcript_load_older", role: Role.Button, label: olderLoadFailed ? Loc.Instance["session.loadOlderFailed"] : Loc.Instance["session.loadOlder"])
                    .Pin(Align.Center, Align.Start, 0f, 6f)
                    .MinHeight(28f)
                    .PadX(12f)
                    .Gap(6f)
                    .Radius(ForgeMetrics.RadiusPill)
                    .Fill(p.CardBg)
                    .Border(1f, olderLoadFailed ? p.StatusErrorEdge : p.Border)
                    .Shadow(p.ShadowMd)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .ItemsCenter()
                    .OnClick(onLoadOlder.Value)
                    .Tooltip(olderLoadFailed ? Loc.Instance["session.loadOlderRetry"] : Loc.Instance["session.loadOlderName"]))
                {
                    ui.Icon(olderLoadFailed ? ForgeIcons.Warning : ForgeIcons.ChevronUp)
                        .Size(12f)
                        .TextColor(olderLoadFailed ? p.StatusError : p.BrandAction)
                        .Decorative();
                    if (olderLoadFailed)
                    {
                        ui.Text(Loc.Instance["session.loadOlderFailed"])
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .UiBold()
                            .TextColor(p.StatusError);
                    }
                    else if (isLoadingOlder)
                    {
                        ui.Text(Loc.Instance["session.loadingOlder"])
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .UiBold()
                            .TextColor(p.TextPrimary);
                    }
                    else
                    {
                        ui.Text(Loc.Instance["session.loadOlderName"])
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .UiBold()
                            .TextColor(p.TextPrimary);
                    }
                }
            }

            // Pinned circular "back to bottom" button, centered above the composer edge.
            if (!rows.AtEnd)
            {
                using (ui.Row(id: "transcript_jump_latest", role: Role.Button, label: Loc.Instance["transcript.follow"])
                    .Pin(Align.Center, Align.End, 0f, -12f)
                    .Size(ForgeMetrics.IconButtonBoxLarge)
                    .Radius(ForgeMetrics.RadiusPill)
                    .Fill(p.CardBg)
                    .Border(1f, p.BrandTintBorder)
                    .Shadow(p.ShadowMd)
                    .HoverFill(p.SurfaceHover)
                    .PressedFill(p.IconButtonHover)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .OnClick(callbacks.OnJumpToLatest)
                    .Tooltip(Loc.Instance["transcript.follow"]))
                {
                    ui.Icon(ForgeIcons.ArrowDown).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(p.BrandAction).Decorative();
                }
            }
        }
    }

    private static RichTextStyle CreateRichTextStyle(ForgePalette p, global::CushtyUI.Theme theme)
    {
        return new RichTextStyle
        {
            Code = ForgeFonts.Code,
            Size = ForgeMetrics.FontSizeBase,
            Color = p.TextPrimary,
            LinkColor = p.BrandAction,
            QuoteColor = p.TextSecondary,
            RuleColor = p.Border,
            CodeFill = p.SurfaceInput,
            CodeBorder = p.Border,
            WrapCode = false,
            // No visible fill: CushtyUI paints a span's fill after its paragraph's selection band, so a gray inline-code fill
            // covered the selection highlight. RichSpan treats zero alpha as Theme.Hover, hence the minimal positive alpha.
            InlineCodeFill = new ColorF(0f, 0f, 0f, 1f / 255f),
            InlineCodePadding = 4f,
            CodeSize = ForgeMetrics.FontSizeCode,
            LineHeight = 1.5f,
            BlockSpace = 0.55f,
            Syntax = CodeColors.For(theme),
        };
    }


    private static void RenderRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        RichTextStyle richStyle,
        ForgeTranscriptItem item,
        int rowIndex,
        float viewportWidth,
        float viewportHeight,
        PointerDrag? drawerGripDrag,
        string? workspaceRoot,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        switch (item.Kind)
        {
            case ForgeTranscriptRowKind.UserMessage:
                RenderUserMessageRow(ui, p, item, rowIndex, in callbacks);
                break;
            case ForgeTranscriptRowKind.TurnMeta:
                RenderTurnMetaRow(ui, p, item, rowIndex);
                break;
            case ForgeTranscriptRowKind.TurnProcess:
                RenderTurnProcessRow(ui, p, item, rowIndex, viewportWidth, viewportHeight, drawerGripDrag, in callbacks);
                break;
            case ForgeTranscriptRowKind.AssistantResponse:
                RenderAssistantResponseRow(ui, p, richStyle, item, rowIndex, workspaceRoot, in callbacks);
                break;
            case ForgeTranscriptRowKind.TurnFootnote:
                RenderTurnFootnoteRow(ui, p, item, rowIndex, in callbacks);
                break;
            case ForgeTranscriptRowKind.SyntheticNotice:
                RenderSyntheticNoticeRow(ui, p, item, rowIndex, in callbacks);
                break;
            case ForgeTranscriptRowKind.Notice:
                RenderNoticeRow(ui, p, item, rowIndex);
                break;
            case ForgeTranscriptRowKind.ApprovalCard:
                RenderApprovalCardRow(ui, p, item, rowIndex, in callbacks);
                break;
            case ForgeTranscriptRowKind.SystemDivider:
                RenderSystemDividerRow(ui, p, item, rowIndex);
                break;
            case ForgeTranscriptRowKind.KeepBoundary:
                RenderKeepBoundaryRow(ui, p, item, rowIndex);
                break;
            case ForgeTranscriptRowKind.QuestionCard:
                RenderQuestionCardRow(ui, p, item, rowIndex, in callbacks);
                break;
            case ForgeTranscriptRowKind.BackgroundJobStrip:
                RenderBackgroundJobStripRow(ui, p, item, rowIndex, in callbacks);
                break;
            case ForgeTranscriptRowKind.CompactionDivider:
                RenderCompactionRow(ui, p, richStyle, item, rowIndex, workspaceRoot, in callbacks);
                break;
        }
    }

    private static void RenderUserMessageRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.Column(id: rowIndex).FillWidth().PadTop(4f))
        {
            if (item.Attachments is { Count: > 0 } attachments)
            {
                using (ui.Row().SelfStart().Wrap().Gap(6f).PadBottom(4f))
                {
                    for (var a = 0; a < attachments.Count; a++)
                    {
                        RenderMessageAttachment(ui, p, attachments[a], rowIndex, a, in callbacks);
                    }
                }
            }

            using (ui.Column(id: RowSelectableId(rowIndex))
                .FillWidth()
                .Pad(new Edges(10f, 8f, 10f, 8f))
                .Gap(6f)
                .Radius(ForgeMetrics.RadiusMd)
                .Fill(p.BrandTint)
                .Border(1f, p.BrandTintBorder)
                .Selectable(true)
                .OnContextMenu(callbacks.OnOpenRowContextMenu(rowIndex)))
            {
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    ui.Icon(ForgeIcons.Person).Size(13f).TextColor(p.BrandAction).Decorative();
                    var authorLabel = item.AuthorLabel.Length > 0
                        ? item.AuthorLabel
                        : Loc.Instance["session.message.authorUser"];
                    ui.Text(authorLabel)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .UiBold()
                        .TextColor(p.BrandAction);

                    if (item.CanCopy || item.CanFork || item.CanRevert)
                    {
                        ui.Spacer();
                        using (ui.Row().Gap(2f).ItemsCenter())
                        {
                            if (item.CanCopy)
                            {
                                ui.ForgeIconButton(
                                    item.IsCopied ? ForgeIcons.Check : ForgeIcons.Copy,
                                    item.IsCopied ? Loc.Instance["session.message.copied"] : Loc.Instance["session.message.copy"],
                                    callbacks.OnCopyRow(rowIndex),
                                    size: ForgeIconButtonSize.Small,
                                    tooltip: item.IsCopied ? Loc.Instance["session.message.copied"] : Loc.Instance["session.message.copy"]);
                            }

                            if (item.CanFork && callbacks.OnForkUserRow is not null)
                            {
                                ui.ForgeIconButton(
                                    ForgeIcons.Branch,
                                    Loc.Instance["session.message.fork"],
                                    callbacks.OnForkUserRow(rowIndex),
                                    size: ForgeIconButtonSize.Small,
                                    tooltip: Loc.Instance["session.message.fork"]);
                            }

                            if (item.CanRevert && callbacks.OnRevertUserRow is not null)
                            {
                                ui.ForgeIconButton(
                                    ForgeIcons.Undo,
                                    item.IsLatestPrompt ? Loc.Instance["session.message.undo"] : Loc.Instance["session.message.revertToHere"],
                                    callbacks.OnRevertUserRow(rowIndex),
                                    size: ForgeIconButtonSize.Small,
                                    tooltip: item.IsLatestPrompt ? Loc.Instance["session.message.undo"] : Loc.Instance["session.message.revertToHere"]);
                            }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(item.Text))
                {
                    using (ui.Column()
                        .FillWidth()
                        .MaxHeight(240f)
                        .ScrollY()
                        .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        ui.Text(item.Text)
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .TextColor(p.TextPrimary)
                            .Wrap();
                    }
                }
            }

            if (!string.IsNullOrEmpty(item.DeliveryMark))
            {
                using (ui.Row().SelfStart().Pad(new Edges(6f, 2f, 0f, 0f)).Gap(4f).ItemsCenter())
                {
                    ui.Icon(ForgeIcons.Branch).Size(11f).TextColor(p.BrandAction).Decorative();
                    ui.Text(item.DeliveryMark)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.BrandAction)
                        .Ellipsis();
                }
            }

            if (item.HasRailBelow)
            {
                using (ui.Row().FillWidth().Height(8f))
                {
                    using (ui.Column().Width(RailGutterWidth).FillHeight().ItemsCenter())
                    {
                        ui.Box().Width(ForgeMetrics.TimelineAxisWidth).FillHeight().Fill(p.Border);
                    }
                }
            }
            else
            {
                ui.Box().FillWidth().Height(4f);
            }
        }
    }

    private static void RenderMessageAttachment<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeMessageAttachment attachment,
        int rowIndex,
        int index,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        if (attachment.IsImage)
        {
            var image = attachment.GetImage();
            if (image is null && attachment.NeedsImageReload && !attachment.ImageReloadInFlight)
            {
                callbacks.OnRequestAttachmentImage?.Invoke(attachment);
            }

            if (image is not null)
            {
                var tile = ui.Column(id: index, role: Role.Button, label: attachment.Name)
                    .Size(72f)
                    .Cursor(PointerCursor.Pointer)
                    .Tooltip(attachment.Name);
                if (callbacks.OnOpenAttachment is not null)
                {
                    tile.OnClick(callbacks.OnOpenAttachment(rowIndex, index));
                }

                using (tile)
                {
                    ui.Image(image, id: index + 100, label: attachment.Name)
                        .Width(72f)
                        .Height(72f)
                        .Fit(ImageFit.Cover)
                        .Radius(6f)
                        .Border(1f, p.Border)
                        .Fill(p.SurfaceSubtle);
                }

                return;
            }
        }

        var chip = ui.Row(id: index, role: Role.Button, label: attachment.Name)
            .Pad(new Edges(8f, 4f, 8f, 4f))
            .Gap(6f)
            .Radius(6f)
            .Border(1f, p.Border)
            .Fill(p.SurfaceSubtle)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .Tooltip(attachment.Name);
        if (callbacks.OnOpenAttachment is not null)
        {
            chip.OnClick(callbacks.OnOpenAttachment(rowIndex, index));
        }

        using (chip)
        {
            ui.Icon(attachment.IsImage ? ForgeIcons.Image : ForgeIcons.Document)
                .Size(14f)
                .TextColor(p.TextSecondary)
                .Decorative();
            using (ui.Column().Gap(1f))
            {
                ui.Text(attachment.Name)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .MaxWidth(200f);
                if (!string.IsNullOrEmpty(attachment.MetaText))
                {
                    ui.Text(attachment.MetaText)
                        .FontSize(ForgeMetrics.FontSize2xs)
                        .TextColor(p.TextMuted);
                }
            }
        }
    }

    private static void RenderTurnMetaRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex)
        where TMessage : struct
    {
        using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
        {
            using (ui.Column().Width(RailGutterWidth).ItemsCenter())
            {
                if (item.IsWorking && item.TurnStatus == ForgeTurnStatus.Running)
                {
                    ui.Box()
                        .Width(ForgeMetrics.TimelineAxisWidth)
                        .Height(6f)
                        .Fill(item.HasRailAbove ? p.Border : ColorF.Transparent);
                    ui.ForgeSpinner(12f, p.BrandAction);
                    ui.Box()
                        .Width(ForgeMetrics.TimelineAxisWidth)
                        .Grow()
                        .MinHeight(4f)
                        .Fill(item.HasRailBelow ? p.Border : ColorF.Transparent);
                }
                else
                {
                    ui.Box()
                        .Width(ForgeMetrics.TimelineAxisWidth)
                        .FillHeight()
                        .Fill(item.HasRailAbove || item.HasRailBelow ? p.Border : ColorF.Transparent);
                }
            }

            using (ui.Row().Grow().MinWidth(0f).Pad(new Edges(0f, 2f, 0f, 6f)).Gap(8f).ItemsCenter())
            {
                ui.Text(item.TurnHeaderMeta)
                    .Font(ForgeFonts.Code)
                    .FontSize(10f)
                    .TextColor(p.BrandAction)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);

                if (!string.IsNullOrEmpty(item.TurnStatusBadge))
                {
                    var tone = item.TurnStatus switch
                    {
                        ForgeTurnStatus.Failed => ForgeTone.Error,
                        ForgeTurnStatus.Stopped or ForgeTurnStatus.Limit => ForgeTone.Warning,
                        ForgeTurnStatus.Running => ForgeTone.Brand,
                        _ => ForgeTone.Success,
                    };
                    ui.ForgeStatusPill(item.TurnStatusBadge, tone);
                }
            }
        }
    }

    private static void RenderTurnFootnoteRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
        {
            using (ui.Column().Width(RailGutterWidth).ItemsCenter())
            {
                ui.Box()
                    .Width(ForgeMetrics.TimelineAxisWidth)
                    .FillHeight()
                    .Fill(item.HasRailAbove || item.HasRailBelow ? p.Border : ColorF.Transparent);
            }

            using (ui.Row().Grow().MinWidth(0f).Pad(new Edges(0f, 4f, 8f, 6f)).Gap(8f).ItemsCenter())
            {
                ui.Text(item.TurnFootnoteText)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextSecondary)
                    .Wrap()
                    .Grow()
                    .MinWidth(0f);

                if (item.CanRetry && callbacks.OnRetryTurn is not null)
                {
                    ui.ForgeButton(
                        Loc.Instance["turn.retry"],
                        callbacks.OnRetryTurn(rowIndex),
                        tier: ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact,
                        tooltip: Loc.Instance["turn.retryName"]);
                }

                if (item.CanResume && callbacks.OnResumeTurn is not null)
                {
                    ui.ForgeButton(
                        Loc.Instance["turn.resume"],
                        callbacks.OnResumeTurn(rowIndex),
                        tier: ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact,
                        tooltip: Loc.Instance["turn.resumeName"]);
                }
            }
        }
    }

    private static void RenderNoticeRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex)
        where TMessage : struct
    {
        using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
        {
            using (ui.Column().Width(RailGutterWidth).FillHeight().ItemsCenter())
            {
                ui.Box().Width(2f).FillHeight().Fill(item.IsError ? p.StatusError : p.Border);
            }

            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .Pad(new Edges(0f, 4f, 8f, 6f)))
            {
                using (ui.Column()
                    .FillWidth()
                    .Pad(new Edges(8f, 3f, 0f, 3f)))
                {
                    var textEl = ui.Text(item.Text)
                        .FontSize(item.NoticeFromUser ? ForgeMetrics.FontSizeBase : ForgeMetrics.FontSizeXs)
                        .TextColor(item.NoticeFromUser ? p.TextPrimary : p.TextSecondary)
                        .Wrap();
                    if (!string.IsNullOrEmpty(item.NoticeTooltip))
                    {
                        textEl.Tooltip(item.NoticeTooltip);
                    }
                }
            }
        }
    }

    private static void RenderKeepBoundaryRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex)
        where TMessage : struct
    {
        using (ui.Row(id: rowIndex).FillWidth().PadY(6f).Gap(10f).ItemsCenter())
        {
            ui.Box().Grow().Height(1f).Fill(p.DividerSubtle);
            ui.Text(item.Text)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted)
                .Ellipsis();
            ui.Box().Grow().Height(1f).Fill(p.DividerSubtle);
        }
    }

    private static void RenderTurnProcessRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        float viewportWidth,
        float viewportHeight,
        PointerDrag? drawerGripDrag,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var dotColor = item.TurnStatus switch
        {
            ForgeTurnStatus.Failed => p.StatusError,
            ForgeTurnStatus.Stopped or ForgeTurnStatus.Limit => p.StatusWarning,
            _ => p.BrandAction,
        };
        var isStageCurrent = item.IsStageCurrent;
        var indicatorSize = isStageCurrent ? 12f : 6f;

        // Top segment length so the rail indicator is vertically centered on the 28px stage card header:
        // header center = StageRowTopPad (6) + StageHeaderHeight/2 (14) = 20px.
        var railTopSegmentHeight = StageRowTopPad + ((StageHeaderHeight - indicatorSize) * 0.5f);

        using (ui.Row(id: rowIndex).FillWidth().Gap(0f))
        {
            using (ui.Column().Width(RailGutterWidth).ItemsCenter())
            {
                ui.Box()
                    .Width(ForgeMetrics.TimelineAxisWidth)
                    .Height(railTopSegmentHeight)
                    .Fill(item.HasRailAbove ? p.Border : ColorF.Transparent);

                if (isStageCurrent)
                {
                    ui.ForgeSpinner(indicatorSize, dotColor);
                }
                else
                {
                    ui.Box()
                        .Size(indicatorSize)
                        .Radius(3f)
                        .Fill(dotColor);
                }

                ui.Box()
                    .Width(ForgeMetrics.TimelineAxisWidth)
                    .Grow()
                    .MinHeight(12f)
                    .Fill(item.HasRailBelow ? p.Border : ColorF.Transparent);
            }

            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .Margin(new Edges(0f, StageRowTopPad, 0f, 6f))
                .Radius(ForgeMetrics.RadiusMd)
                .Fill(p.CardBg)
                .Border(1f, p.Border)
                .Clip())
            {
                    // Stage card header: left shows stage index, dominant tool/thinking, step count, tool count & elapsed;
                    // right shows live thinking/running status ONLY while active, disappearing once thinking/execution finishes.
                    using (ui.Row()
                        .FillWidth()
                        .Height(StageHeaderHeight)
                        .PadX(10f)
                        .Gap(8f)
                        .BorderBottom(1f, p.Border)
                        .ItemsCenter())
                    {
                        ui.Text(item.StepSummaryText)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f);

                        if (!string.IsNullOrEmpty(item.LiveStatusText))
                        {
                            ui.Text(item.LiveStatusText)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.BrandAction);
                        }
                    }

                    if (item.Segments is { Count: > 0 })
                    {
                        var segCount = item.Segments.Count;
                        var trackWidth = viewportWidth > 160f
                            ? Math.Max(160.0, viewportWidth - (ForgeMetrics.ChatTranscriptPadding * 2.0) - RailGutterWidth - 22.0)
                            : 600.0;
                        var trackWidthF = (float)trackWidth;
                        var slots = GetOrComputeBarSlots(item, trackWidth, trackWidthF, out var slotCount, out var slotLabels);
                        var activeSegIndex = -1;
                        for (var k = 0; k < segCount; k++)
                        {
                            if (item.Segments[k].StepIndex == item.ActiveSegmentIndex)
                            {
                                activeSegIndex = k;
                                break;
                            }
                        }
                        var hatchColor = new ColorF(p.BrandAction.R, p.BrandAction.G, p.BrandAction.B, p.IsDark ? 0.30f : 0.22f);
                        var clusterHoverFill = BlendColor(p.BrandTint, p.BrandAction, p.IsDark ? 0.14f : 0.11f);
                        var clusterSelectedFill = BlendColor(p.BrandTint, p.BrandAction, p.IsDark ? 0.24f : 0.19f);

                        using (ui.Row()
                            .FillWidth()
                            .Pad(new Edges(10f, 6f, 10f, item.IsStepsExpanded ? 0f : 8f))
                            .Gap((float)ForgeTurnBarLayout.Gap)
                            .ItemsStart())
                        {
                            for (var slotIdx = 0; slotIdx < slotCount; slotIdx++)
                            {
                                var slot = slots[slotIdx];
                                if (slot.Width <= 0f)
                                {
                                    continue;
                                }

                                var seg = item.Segments[slot.First];
                                var blockLabel = slotLabels[slotIdx];
                                // The bar carries the steps that own a segment: a slot names the steps it covers, so the
                                // drawer and cluster navigation open the steps the user sees instead of segment
                                // positions. A single block names its step; a cluster hands over its segment range and
                                // the handler converts it to steps.
                                var firstStepIndex = seg.StepIndex;
                                var stepCount = item.Segments[slot.First + slot.Count - 1].StepIndex - firstStepIndex + 1;
                                var slotCoversActive = activeSegIndex >= slot.First && activeSegIndex < slot.First + slot.Count;
                                var isClusterSelected = item.IsStepsExpanded &&
                                    ((item.ActiveClusterFirst == firstStepIndex && item.ActiveClusterCount == stepCount) ||
                                     (item.ActiveClusterFirst < 0 && slotCoversActive));

                                if (slot.IsCluster)
                                {
                                    var clusterClick = callbacks.OnOpenTurnCluster is not null
                                        ? callbacks.OnOpenTurnCluster(rowIndex, slot.First, slot.Count)
                                        : callbacks.OnToggleTurnSteps(rowIndex, slot.First);
                                    var clusterTooltip = GetClusterTooltip(stepCount);
                                    using (ui.Column(id: slotIdx).Share(slot.Width).MinWidth(0f).Gap(0f).ItemsCenter())
                                    {
                                        var clusterRow = ui.Row(role: Role.Button, label: blockLabel)
                                            .FillWidth()
                                            .Height(DurationBarHeight)
                                            .PadX(2f)
                                            .Radius(3f)
                                            .Gradient(GradientFill.Stripes(
                                                isClusterSelected ? clusterSelectedFill : p.BrandTint,
                                                hatchColor,
                                                4f,
                                                45f))
                                            .HoverFill(isClusterSelected ? clusterSelectedFill : clusterHoverFill)
                                            .PressedFill(clusterSelectedFill)
                                            .Border(1f, isClusterSelected ? p.BrandAction : p.BrandTintBorder)
                                            .Clip()
                                            .Cursor(PointerCursor.Pointer)
                                            .Focusable(true)
                                            .FocusRing(true)
                                            .ItemsCenter()
                                            .Justify(Justify.Center)
                                            .OnClick(clusterClick)
                                            .Tooltip(clusterTooltip);

                                        using (clusterRow)
                                        {
                                            if (slot.Width >= 20f)
                                            {
                                                ui.Text(GetPlainNumber(stepCount))
                                                    .Font(ForgeFonts.CodeBold)
                                                    .FontSize(ForgeMetrics.FontSize2xs - 1f)
                                                    .TextColor(p.BrandAction);
                                            }
                                        }

                                        if (isClusterSelected)
                                        {
                                            using (ui.Row().FillWidth().Height(8f).Justify(Justify.Center).ItemsEnd())
                                            {
                                                ui.Icon(ActiveBarTriangle).Size(8f).TextColor(p.BrandAction).Decorative();
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    var (fill, edge, ink) = SegmentColors(p, seg);
                                    var hoverFill = AdjustSegmentHoverFill(fill, p.IsDark);
                                    var border = seg.HasError ? p.SegmentErrorEdge : edge;
                                    var isEmphasized = seg.IsActive || (item.IsStepsExpanded && slotCoversActive);

                                    var segmentLabel = seg.HoverPreview ?? seg.Label;
                                    using (ui.Column(id: slotIdx).Share(slot.Width).MinWidth(0f).Gap(0f).ItemsCenter())
                                    {
                                        var segRow = ui.Row(role: Role.Button, label: blockLabel)
                                            .FillWidth()
                                            .Height(DurationBarHeight)
                                            .PadX(slot.Width >= 46f ? 6f : 2f)
                                            .Gap(4f)
                                            .Radius(3f)
                                            .Fill(fill)
                                            .HoverFill(hoverFill)
                                            .Border(1f, border)
                                            .Clip()
                                            .Cursor(PointerCursor.Pointer)
                                            .Focusable(true)
                                            .FocusRing(true)
                                            .ItemsCenter()
                                            .Justify(Justify.Center)
                                            .OnClick(callbacks.OnToggleTurnSteps(rowIndex, firstStepIndex))
                                            .Tooltip(segmentLabel);
                                        if (!isEmphasized)
                                        {
                                            segRow.Opacity(0.85f);
                                        }

                                        using (segRow)
                                        {
                                            if (slot.Width >= 30f)
                                            {
                                                ui.Text(seg.Label)
                                                    .FontSize(ForgeMetrics.FontSizeXs - 1f)
                                                    .TextColor(ink)
                                                    .Ellipsis();
                                            }

                                            if (slot.Width >= 72f && !string.IsNullOrEmpty(seg.DurationText))
                                            {
                                                ui.Text(seg.DurationText)
                                                    .Font(ForgeFonts.Code)
                                                    .FontSize(ForgeMetrics.FontSize2xs - 1f)
                                                    .TextColor(ink);
                                            }
                                        }

                                        if (item.IsStepsExpanded && item.ActiveClusterFirst < 0 && slotCoversActive)
                                        {
                                            using (ui.Row()
                                                .FillWidth()
                                                .Height(8f)
                                                .Justify(Justify.Center)
                                                .ItemsEnd())
                                            {
                                                ui.Icon(ActiveBarTriangle)
                                                    .Size(8f)
                                                    .TextColor(fill)
                                                    .Decorative();
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (item.IsStepsExpanded && item.Steps is { Count: > 0 })
                    {
                        RenderTurnBarDrawer(ui, p, item, rowIndex, viewportHeight, drawerGripDrag, in callbacks);
                    }
                }
        }
    }

    /// <summary>
    /// Renders the unified segment/cluster drawer directly beneath the duration bar (parity with the
    /// drawer layout: single reasoning stretch, single tool call (Arguments + Output/Diff),
    /// or cluster step list with drill-down and "← 返回聚合块" navigation.
    /// </summary>
    private static void RenderTurnBarDrawer<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        float viewportHeight,
        PointerDrag? drawerGripDrag,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var drawerDragged = item.DrawerHeight > 0f;
        var drawerMaxHeight = drawerDragged
            ? item.DrawerHeight
            : viewportHeight > 0f
                ? Math.Max(120f, viewportHeight * 0.4f)
                : 480f;
        var steps = item.Steps!;
        var richStyle = GetRichTextStyle(p);
        var isClusterMode = item.ActiveClusterFirst >= 0 &&
            item.ActiveClusterCount > 1 &&
            !item.DrilledFromCluster &&
            item.ActiveClusterFirst < steps.Count;
        var selectedIdx = Math.Clamp(item.ActiveSegmentIndex, 0, steps.Count - 1);
        var selectedStep = steps[selectedIdx];
        var closeCmd = callbacks.OnCloseTurnDrawer is not null
            ? callbacks.OnCloseTurnDrawer(rowIndex)
            : callbacks.OnToggleTurnSteps(rowIndex, selectedIdx);

        using (ui.Column()
            .FillWidth()
            .Margin(new Edges(1f, 0f, 1f, 1f))
            .Fill(p.WindowBg))
        {
            ui.Box().FillWidth().Height(1f).Fill(p.Border);

            // 28px drawer header
            using (ui.Row()
                .FillWidth()
                .Height(28f)
                .Pad(new Edges(8f, 0f, 4f, 0f))
                .Gap(7f)
                .Fill(p.PanelTitleBar)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                if (isClusterMode)
                {
                    var lastIdx = Math.Min(steps.Count - 1, item.ActiveClusterFirst + item.ActiveClusterCount - 1);
                    using (ui.Row()
                        .Pad(new Edges(6f, 1f, 6f, 1f))
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(p.CardBg)
                        .Border(1f, p.Border)
                        .ItemsCenter())
                    {
                        ui.Text(CultureInfo.InvariantCulture, $"#{item.ActiveClusterFirst + 1}–#{lastIdx + 1}")
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextPrimary);
                    }

                    ui.Text(Loc.Instance["turn.cluster"])
                        .Font(ForgeFonts.CodeBold)
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(p.TextPrimary);

                    ui.Spacer();
                }
                else
                {
                    var (statusLabel, statusTone) = !selectedStep.IsCompleted
                        ? (Loc.Instance["session.backgroundJobs.status.running"], ForgeTone.Brand)
                        : selectedStep.HasError
                            ? (Loc.Instance["session.backgroundJobs.status.error"], ForgeTone.Error)
                            : (Loc.Instance["session.backgroundJobs.status.completed"], ForgeTone.Success);

                    using (ui.Row()
                        .Pad(new Edges(6f, 1f, 6f, 1f))
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(p.CardBg)
                        .Border(1f, p.Border)
                        .ItemsCenter())
                    {
                        ui.Text(GetHashNumber(selectedIdx + 1))
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextPrimary);
                    }

                    ui.Text(selectedStep.Title)
                        .Font(ForgeFonts.CodeBold)
                        .FontSize(ForgeMetrics.FontSizeSm)
                        .TextColor(selectedStep.HasError ? p.StatusError : p.TextPrimary)
                        .Ellipsis();

                    ui.ForgeStatusPill(statusLabel, statusTone);

                    if (!string.IsNullOrEmpty(selectedStep.DurationText))
                    {
                        ui.Text(selectedStep.DurationText)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary);
                    }

                    ui.Spacer();

                    if (item.DrilledFromCluster && callbacks.OnBackToCluster is not null)
                    {
                        using (ui.Row(id: "drawer_back", role: Role.Button, label: Loc.Instance["turn.backToCluster"])
                            .Height(22f)
                            .PadX(6f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .HoverFill(p.SurfaceHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .ItemsCenter()
                            .OnClick(callbacks.OnBackToCluster(rowIndex)))
                        {
                            ui.Text(Loc.Instance["turn.backToClusterArrow"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.BrandAction);
                        }
                    }
                }

                using (ui.Row(id: "drawer_close", role: Role.Button, label: Loc.Instance["turn.closeDrawerName"])
                    .Size(24f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .OnClick(closeCmd)
                    .Tooltip(Loc.Instance["turn.closeDrawerTooltip"]))
                {
                    ui.Icon(ForgeIcons.Close).Size(ForgeMetrics.IconButtonGlyphSmall).TextColor(p.TextSecondary).Decorative();
                }
            }

            // Drawer body: scrollable & selectable
            var drawerBody = ui.Column(id: DrawerSelectableId(rowIndex))
                .FillWidth()
                .ScrollY()
                .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                .Selectable(true)
                .OnContextMenu(callbacks.OnOpenRowContextMenu(rowIndex));
            if (drawerDragged)
            {
                drawerBody.Height(drawerMaxHeight);
            }
            else
            {
                drawerBody.MaxHeight(drawerMaxHeight);
            }

            using (drawerBody)
            using (ui.Column(id: DrawerContentId(rowIndex))
                .FillWidth()
                .Pad(new Edges(10f, 8f, 10f, 8f))
                .Gap(8f))
            {
                if (isClusterMode)
                {
                    var endIdx = Math.Min(steps.Count, item.ActiveClusterFirst + item.ActiveClusterCount);
                    for (var k = item.ActiveClusterFirst; k < endIdx; k++)
                    {
                        var step = steps[k];
                        var (segFill, segEdge, _) = p.GetSegmentColorsForTheme(step.Family);
                        var drillCmd = callbacks.OnDrillClusterStep is not null
                            ? callbacks.OnDrillClusterStep(rowIndex, k)
                            : callbacks.OnToggleTurnSteps(rowIndex, k);
                        using (ui.Row(id: step.Id, role: Role.Button, label: step.Title)
                            .FillWidth()
                            .MinHeight(26f)
                            .Pad(new Edges(8f, 4f, 8f, 4f))
                            .Gap(8f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .HoverFill(p.SurfaceHover)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .OnClick(drillCmd))
                        {
                            ui.Text(GetHashNumber(k + 1))
                                .Width(28f)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted);

                            ui.Box()
                                .Size(8f)
                                .Radius(4f)
                                .Fill(step.HasError ? p.StatusError : segFill)
                                .Border(1f, step.HasError ? p.StatusErrorEdge : segEdge);

                            ui.Text(step.Title)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .UiBold()
                                .MaxWidth(120f)
                                .TextColor(step.HasError ? p.StatusError : p.TextPrimary)
                                .Ellipsis();

                            if (!string.IsNullOrEmpty(step.TargetSummary))
                            {
                                ui.Text(step.TargetSummary)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary)
                                    .Ellipsis()
                                    .Grow()
                                    .MinWidth(0f);
                            }
                            else
                            {
                                ui.Spacer();
                            }

                            if (!string.IsNullOrEmpty(step.DurationText))
                            {
                                ui.Text(step.DurationText)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary);
                            }
                        }
                    }
                }
                else if (selectedStep.Family == ForgeStepFamily.Thinking)
                {
                    ui.Text(Loc.Instance["turn.reasoning"])
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSize2xs)
                        .TextColor(p.TextSecondary);

                    using (ui.Row().FillWidth().Gap(10f).ItemsStretch())
                    {
                        ui.Box().Width(2f).Fill(p.Border);
                        var thinkingText = !string.IsNullOrEmpty(selectedStep.DetailText)
                            ? selectedStep.DetailText
                            : !selectedStep.IsCompleted
                                ? Loc.Instance["turn.thinkingLive"]
                                : selectedStep.NeedsStoreLoad ? Loc.Instance["turn.loadingThinking"] : Loc.Instance["turn.noThinking"];
                        ui.Text(thinkingText)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextSecondary)
                            .Wrap()
                            .Grow()
                            .MinWidth(0f);
                    }
                }
                else
                {
                    var hasArgs = !string.IsNullOrEmpty(selectedStep.ArgumentsText);
                    var scriptReport = !string.IsNullOrEmpty(selectedStep.OutputText)
                        ? GetScriptReport(selectedStep)
                        : null;
                    var outputBody = scriptReport is { HasBlocks: true } ? scriptReport.Body : selectedStep.OutputText;
                    var hasOutput = !string.IsNullOrEmpty(outputBody);
                    var hasScriptFacts = scriptReport is { HasBlocks: true };
                    var hasDiff = selectedStep.DiffLines is { Count: > 0 };
                    var hasProgress = !string.IsNullOrEmpty(selectedStep.ProgressTail);
                    var hasInner = selectedStep.InnerCalls is { Count: > 0 };
                    var hasImages = selectedStep.Images is { Count: > 0 };
                    var hasFooter = !string.IsNullOrEmpty(selectedStep.FooterText);
                    var hasBackground = selectedStep.BackgroundJob is not null;

                    if (selectedStep.IsDenied)
                    {
                        ui.Text(Loc.Instance["turn.toolDeniedNote"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.StatusError)
                            .Wrap();
                    }

                    if (selectedStep.BackgroundJob is { } bgJob)
                    {
                        ui.Text(Loc.Instance["subagent.toggle"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        using (ui.Column().FillWidth().Pad(new Edges(8f, 6f, 8f, 6f)).Gap(4f).Radius(ForgeMetrics.RadiusSm).Fill(p.SurfaceSubtle).Border(1f, p.Border))
                        {
                            ui.Text($"{bgJob.Kind} · {BackgroundJobStateLabel(bgJob)}")
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .UiBold()
                                .TextColor(bgJob.IsError ? p.StatusError : p.TextPrimary);
                            var bgBody = !string.IsNullOrEmpty(bgJob.Tail) ? bgJob.Tail : bgJob.Body;
                            if (!string.IsNullOrEmpty(bgBody))
                            {
                                ui.Text(bgBody).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                            }
                            else
                            {
                                ui.Text(Loc.Instance["session.backgroundJobs.output.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                            }

                            if (bgJob.IsRunning && callbacks.OnCancelBackgroundJob is not null)
                            {
                                ui.ForgeButton(
                                    Loc.Instance["session.backgroundJobs.cancel"],
                                    callbacks.OnCancelBackgroundJob(bgJob.JobId),
                                    tier: ForgeButtonTier.Flat,
                                    size: ForgeButtonSize.Compact);
                            }
                        }
                    }

                    if (hasProgress)
                    {
                        ui.Text(Loc.Instance["turn.streaming"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        using (ui.Column().FillWidth().Pad(new Edges(8f, 6f, 8f, 6f)).Radius(ForgeMetrics.RadiusSm).Fill(p.SurfaceSubtle).Border(1f, p.Border))
                        {
                            ui.Text(selectedStep.ProgressTail!).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                        }
                    }

                    if (hasInner)
                    {
                        ui.Text(Loc.Instance["turn.ledger"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        using (ui.Column().FillWidth().Pad(new Edges(8f, 6f, 8f, 6f)).Gap(2f).Radius(ForgeMetrics.RadiusSm).Fill(p.SurfaceSubtle).Border(1f, p.Border))
                        {
                            var calls = selectedStep.InnerCalls!;
                            for (var c = 0; c < calls.Count; c++)
                            {
                                ui.Text(calls[c]).Id(c).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                            }
                        }
                    }

                    if (hasImages)
                    {
                        ui.Text(Loc.Instance["turn.toolImages"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        using (ui.Row().Wrap().Gap(6f))
                        {
                            var images = selectedStep.Images!;
                            for (var im = 0; im < images.Count; im++)
                            {
                                var image = images[im].GetImage();
                                if (image is null && images[im].NeedsImageReload && !images[im].ImageReloadInFlight)
                                {
                                    callbacks.OnRequestAttachmentImage?.Invoke(images[im]);
                                }

                                if (image is not null)
                                {
                                    ui.Image(image, id: im, label: images[im].Name)
                                        .Width(84f)
                                        .Height(64f)
                                        .Radius(6f)
                                        .Border(1f, p.Border)
                                        .Fit(ImageFit.Cover)
                                        .Tooltip(images[im].Name);
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(selectedStep.TargetPath))
                    {
                        if (callbacks.OnOpenPath is not null)
                        {
                            using (ui.Row(role: Role.Button, label: Loc.Instance["turn.openTargetFile"])
                                .SelfStart()
                                .Pad(new Edges(4f, 2f, 4f, 2f))
                                .Radius(ForgeMetrics.RadiusSm)
                                .HoverFill(p.SurfaceHover)
                                .Cursor(PointerCursor.Pointer)
                                .OnClick(callbacks.OnOpenPath(selectedStep.TargetPath))
                                .Tooltip(selectedStep.TargetPath))
                            {
                                ui.Text(Loc.Instance.Format("turn.targetFile", selectedStep.TargetPath))
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.BrandAction)
                                    .Wrap();
                            }
                        }
                        else
                        {
                            ui.Text(Loc.Instance.Format("turn.targetFile", selectedStep.TargetPath))
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary)
                                .Wrap();
                        }
                    }

                    if (hasFooter)
                    {
                        ui.Text(Loc.Instance["turn.footerInfo"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        using (ui.Column().FillWidth().Pad(new Edges(8f, 6f, 8f, 6f)).Radius(ForgeMetrics.RadiusSm).Fill(p.SurfaceSubtle).Border(1f, p.Border))
                        {
                            ui.Text(selectedStep.FooterText!).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                        }
                    }

                    if (hasArgs)
                    {
                        ui.Text(Loc.Instance["extensions.tool.arguments"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        var drawnArgs = GetDrawnArguments(selectedStep);
                        using (ui.Column()
                            .FillWidth()
                            .Radius(ForgeMetrics.RadiusSm)
                            .Border(1f, p.Border)
                            .Clip())
                        {
                            ui.CodeBlock(drawnArgs.Text, drawnArgs.Language, richStyle);
                        }
                    }

                    if (hasOutput)
                    {
                        ui.Text(selectedStep.ProgressTail is null && !selectedStep.IsCompleted ? Loc.Instance["turn.streaming"] : Loc.Instance["turn.output"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        var outputLanguage = GetDrawnOutputLanguage(selectedStep);
                        using (ui.Column()
                            .FillWidth()
                            .Radius(ForgeMetrics.RadiusSm)
                            .Border(1f, selectedStep.HasError ? p.StatusErrorEdge : p.Border)
                            .Clip())
                        {
                            ui.CodeBlock(outputBody!, outputLanguage, richStyle);
                        }
                    }

                    if (!string.IsNullOrEmpty(selectedStep.SavedOutputPath) && callbacks.OnOpenPath is not null)
                    {
                        ui.ForgeButton(
                            Loc.Instance["turn.toolOpenFullResult"],
                            callbacks.OnOpenPath(selectedStep.SavedOutputPath),
                            tier: ForgeButtonTier.Flat,
                            size: ForgeButtonSize.Compact,
                            tooltip: selectedStep.SavedOutputPath);
                    }

                    if (scriptReport is { HasBlocks: true } report)
                    {
                        var failed = report.Failed;
                        if (failed.Count > 0)
                        {
                            ui.Text(Loc.Instance["turn.failedCalls"])
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextSecondary);
                            using (ui.Column()
                                .FillWidth()
                                .Pad(new Edges(8f, 6f, 8f, 6f))
                                .Gap(3f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(p.SurfaceSubtle)
                                .Border(1f, p.Border))
                            {
                                for (var fi = 0; fi < failed.Count; fi++)
                                {
                                    ui.Text(failed[fi].Summary)
                                        .Id(fi)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.StatusError)
                                        .Wrap();
                                }
                            }
                        }

                        var groups = report.Groups;
                        if (groups.Count > 0)
                        {
                            ui.Text(Loc.Instance["turn.ledger"])
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextSecondary);
                            using (ui.Column()
                                .FillWidth()
                                .Pad(new Edges(8f, 6f, 8f, 6f))
                                .Gap(3f)
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(p.SurfaceSubtle)
                                .Border(1f, p.Border))
                            {
                                for (var gi = 0; gi < groups.Count; gi++)
                                {
                                    var group = groups[gi];
                                    using (ui.Row(id: gi).FillWidth().Gap(6f).Wrap().ItemsCenter())
                                    {
                                        ui.Text(group.Tool)
                                            .Font(ForgeFonts.Code)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextSecondary);
                                        ui.Text(group.CountText)
                                            .Font(ForgeFonts.Code)
                                            .FontSize(ForgeMetrics.FontSize2xs)
                                            .TextColor(p.TextMuted);
                                        for (var ti = 0; ti < group.Targets.Count; ti++)
                                        {
                                            var target = group.Targets[ti];
                                            if (target.Path is { Length: > 0 } path && callbacks.OnOpenPath is not null)
                                            {
                                                using (ui.Row(id: ti, role: Role.Button, label: target.Text)
                                                    .Radius(ForgeMetrics.RadiusSm)
                                                    .HoverFill(p.SurfaceHover)
                                                    .Cursor(PointerCursor.Pointer)
                                                    .OnClick(callbacks.OnOpenPath(path))
                                                    .Tooltip(target.ToolTip))
                                                {
                                                    ui.Text(target.Text)
                                                        .FontSize(ForgeMetrics.FontSizeXs)
                                                        .TextColor(p.BrandAction)
                                                        .Ellipsis();
                                                }
                                            }
                                            else
                                            {
                                                ui.Text(target.Text)
                                                    .Id(ti)
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Ellipsis();
                                            }
                                        }
                                    }
                                }

                                if (report.Unlisted > 0)
                                {
                                    ui.Text(Loc.Instance.Format("turn.scriptUnlisted", report.Unlisted.ToString(CultureInfo.InvariantCulture)))
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted);
                                }
                            }
                        }

                        var changedTargets = report.ChangedTargets;
                        if (changedTargets.Count > 0)
                        {
                            ui.Text(Loc.Instance["turn.changedFiles"])
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextSecondary);
                            using (ui.Row().FillWidth().Gap(8f).Wrap().ItemsCenter())
                            {
                                for (var ci = 0; ci < changedTargets.Count; ci++)
                                {
                                    var target = changedTargets[ci];
                                    if (target.Path is { Length: > 0 } path && callbacks.OnOpenPath is not null)
                                    {
                                        using (ui.Row(id: ci, role: Role.Button, label: target.Text)
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .HoverFill(p.SurfaceHover)
                                            .Cursor(PointerCursor.Pointer)
                                            .OnClick(callbacks.OnOpenPath(path))
                                            .Tooltip(target.ToolTip))
                                        {
                                            ui.Text(target.Text)
                                                .Font(ForgeFonts.Code)
                                                .FontSize(ForgeMetrics.FontSizeXs)
                                                .TextColor(p.BrandAction)
                                                .Ellipsis();
                                        }
                                    }
                                    else
                                    {
                                        ui.Text(target.Text)
                                            .Id(ci)
                                            .Font(ForgeFonts.Code)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextSecondary);
                                    }
                                }
                            }
                        }
                    }

                    if (hasDiff)
                    {
                        ui.Text(Loc.Instance["turn.changedContent"])
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                        using (ui.Column()
                            .FillWidth()
                            .Pad(new Edges(8f, 6f, 8f, 6f))
                            .Gap(2f)
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(p.SurfaceSubtle)
                            .Border(1f, p.Border))
                        {
                            for (var d = 0; d < selectedStep.DiffLines!.Count; d++)
                            {
                                var line = selectedStep.DiffLines[d];
                                var (lineBg, lineFg) = ResolveDiffLineColors(p, line);
                                using (ui.Row(id: d).FillWidth().PadX(6f).PadY(1f).Radius(2f).Fill(lineBg))
                                {
                                    ui.Text(line)
                                        .Font(ForgeFonts.Code)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(lineFg)
                                        .Wrap();
                                }
                            }
                        }
                    }

                    if (!hasArgs && !hasOutput && !hasScriptFacts && !hasDiff && !hasProgress && !hasInner && !hasImages && !hasFooter && !hasBackground)
                    {
                        using (ui.Column()
                            .FillWidth()
                            .Pad(new Edges(8f, 6f, 8f, 6f))
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(p.SurfaceSubtle)
                            .Border(1f, p.Border))
                        {
                            var emptyText = !string.IsNullOrEmpty(selectedStep.DetailText)
                                ? selectedStep.DetailText
                                : selectedStep.NeedsStoreLoad
                                    ? (selectedStep.IsCompleted ? Loc.Instance["turn.loadingDetails"] : Loc.Instance["turn.runningDetails"])
                                    : Loc.Instance["turn.noDetails"];
                            ui.Text(emptyText)
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary)
                                .Wrap();
                        }
                    }
                }
            }

            // 7px bottom grip: drag down for more of the step, up to hand the height back.
            if (drawerGripDrag is not null && callbacks.OnDrawerGripDrag is not null)
            {
                using (ui.Column(id: 7_000_000 + rowIndex,
                    role: Role.Separator,
                    label: Loc.Instance["turn.resizeDrawer"])
                    .FillWidth()
                    .Height(7f)
                    .Fill(p.SurfaceSubtle)
                    .BorderTop(1f, p.Border)
                    .Cursor(PointerCursor.ResizeVertical)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .OnDrag(drawerGripDrag, callbacks.OnDrawerGripDrag(rowIndex)))
                {
                    ui.Box()
                        .Width(34f)
                        .Height(2f)
                        .Radius(1f)
                        .Fill(p.BorderStrong);
                }
            }
        }
    }

    private static (string Text, string Language) GetDrawnArguments(ForgeStepItem step)
    {
        var raw = step.ArgumentsText ?? string.Empty;
        var isScript = string.Equals(step.Title, "run_code", StringComparison.OrdinalIgnoreCase);
        if (step.DrawnArgumentsText is not null &&
            ReferenceEquals(step.DrawnArgumentsSource, raw) &&
            step.DrawnArgumentsIsScript == isScript)
        {
            return (step.DrawnArgumentsText, step.DrawnArgumentsLanguage);
        }

        var text = raw;
        var language = string.Empty;
        if (raw.Length > 0)
        {
            if (isScript)
            {
                try
                {
                    using var document = JsonDocument.Parse(raw);
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty("code", out var code) &&
                        code.ValueKind == JsonValueKind.String &&
                        code.GetString() is { Length: > 0 } program)
                    {
                        text = program;
                        language = "cs";
                    }
                }
                catch (JsonException)
                {
                    // Not the script shape this build writes: draw the raw JSON below.
                }
            }

            if (language.Length == 0)
            {
                language = "json";
                try
                {
                    using var document = JsonDocument.Parse(raw);
                    using var buffer = new MemoryStream(raw.Length * 2);
                    using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
                    {
                        Indented = true,
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    }))
                    {
                        document.RootElement.WriteTo(writer);
                    }

                    text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                }
                catch (JsonException)
                {
                    text = raw;
                }
            }
        }

        step.DrawnArgumentsSource = raw;
        step.DrawnArgumentsIsScript = isScript;
        step.DrawnArgumentsText = text;
        step.DrawnArgumentsLanguage = language;
        return (text, language);
    }

    private static ForgeScriptReport? GetScriptReport(ForgeStepItem step)
    {
        var source = step.OutputText;
        if (string.IsNullOrEmpty(source))
        {
            return null;
        }

        if (step.ScriptReport is not null && ReferenceEquals(step.ScriptReportSource, source))
        {
            return step.ScriptReport;
        }

        var report = ForgeScriptReport.Parse(source);
        step.ScriptReportSource = source;
        step.ScriptReport = report;
        return report;
    }

    private static string GetDrawnOutputLanguage(ForgeStepItem step)
    {
        if (!string.Equals(step.Title, "read", StringComparison.Ordinal) || string.IsNullOrEmpty(step.TargetPath))
        {
            return string.Empty;
        }

        if (string.Equals(step.DrawnOutputLanguagePath, step.TargetPath, StringComparison.Ordinal))
        {
            return step.DrawnOutputLanguage ?? string.Empty;
        }

        step.DrawnOutputLanguagePath = step.TargetPath;
        step.DrawnOutputLanguage = Path.GetExtension(step.TargetPath).TrimStart('.');
        return step.DrawnOutputLanguage ?? string.Empty;
    }

    private static string BackgroundJobStateLabel(ForgeBackgroundJobItem job) => job.State switch
    {
        BackgroundJobState.Running => Loc.Instance["session.backgroundJobs.status.running"],
        BackgroundJobState.Completed => Loc.Instance["turn.status.completed"],
        BackgroundJobState.Error => Loc.Instance["session.backgroundJobs.status.error"],
        BackgroundJobState.Cancelled => Loc.Instance["questions.transcript.cancelled"],
        _ => string.Empty,
    };

    private static void RenderAssistantResponseRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        RichTextStyle richStyle,
        ForgeTranscriptItem item,
        int rowIndex,
        string? workspaceRoot,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var isNarration = !string.IsNullOrEmpty(item.NarrationBadge);
        if (isNarration)
        {
            using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
            {
                using (ui.Column().Width(RailGutterWidth).FillHeight().ItemsCenter())
                {
                    ui.Box()
                        .Width(ForgeMetrics.TimelineAxisWidth)
                        .FillHeight()
                        .Fill(item.HasRailAbove || item.HasRailBelow ? p.Border : ColorF.Transparent);
                }

                using (ui.Column().Grow().MinWidth(0f).Pad(new Edges(0f, 0f, 0f, 10f)))
                {
                    RenderAssistantResponseCard(ui, p, richStyle, item, rowIndex, isNarration: true, workspaceRoot, in callbacks);
                }
            }

            return;
        }

        using (ui.Column(id: rowIndex).FillWidth().PadTop(item.HasRailAbove ? 0f : 6f))
        {
            if (item.HasRailAbove)
            {
                ui.Box()
                    .Width(ForgeMetrics.TimelineAxisWidth)
                    .Height(6f)
                    .Margin(new Edges((RailGutterWidth - ForgeMetrics.TimelineAxisWidth) * 0.5f, 0f, 0f, 0f))
                    .Fill(p.Border);
            }

            RenderAssistantResponseCard(ui, p, richStyle, item, rowIndex, isNarration: false, workspaceRoot, in callbacks);

            ui.Box().FillWidth().Height(10f);
        }
    }

    private static void RenderAssistantResponseCard<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        RichTextStyle richStyle,
        ForgeTranscriptItem item,
        int rowIndex,
        bool isNarration,
        string? workspaceRoot,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var isLongNarration = isNarration && item.Text.Length > 240;
        var isClamped = isLongNarration && !item.IsNarrationExpanded;
        var card = ui.Column(id: RowSelectableId(rowIndex))
            .FillWidth()
            .Pad(isNarration ? new Edges(10f, 6f, 10f, 8f) : new Edges(10f, 8f, 10f, 8f))
            .Gap(6f)
            .Radius(isNarration ? ForgeMetrics.RadiusSm : ForgeMetrics.RadiusMd)
            .Fill(isNarration ? p.CardBg : p.AssistantCard)
            .Border(1f, p.Border)
            .Selectable(true)
            .OnContextMenu(callbacks.OnOpenRowContextMenu(rowIndex));
        using (card)
        {
            if (isNarration)
            {
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    ui.ForgeStatusPill(item.NarrationBadge, ForgeTone.Neutral, bold: false);
                    if (isLongNarration && callbacks.OnToggleNarration is not null)
                    {
                        ui.Spacer();
                        ui.ForgeButton(
                            item.IsNarrationExpanded ? Loc.Instance["turn.collapseAll"] : Loc.Instance["turn.expandAll"],
                            callbacks.OnToggleNarration(rowIndex),
                            tier: ForgeButtonTier.Flat,
                            size: ForgeButtonSize.Compact,
                            tooltip: item.IsNarrationExpanded ? Loc.Instance["turn.collapseNarration"] : Loc.Instance["turn.expandNarration"]);
                    }
                    else
                    {
                        ui.Spacer();
                    }
                }
            }
            else
            {
                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                {
                    ui.Icon(ForgeIcons.Bot).Size(14f).TextColor(p.BrandAction).Decorative();
                    var authorLabel = item.AuthorLabel.Length > 0 ? item.AuthorLabel : "Forge";
                    ui.Text(authorLabel)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .UiBold()
                        .TextColor(p.BrandAction);
                    ui.Spacer();
                    ui.ForgeIconButton(
                        item.IsCopied ? ForgeIcons.Check : ForgeIcons.Copy,
                        item.IsCopied ? Loc.Instance["session.message.copied"] : Loc.Instance["session.message.copy"],
                        callbacks.OnCopyRow(rowIndex),
                        size: ForgeIconButtonSize.Small,
                        tooltip: item.IsCopied ? Loc.Instance["session.message.copied"] : Loc.Instance["session.message.copy"]);
                }
            }

            var body = ui.Column().FillWidth();
            if (isClamped)
            {
                body.MaxHeight(57f).Clip();
            }

            using (body)
            {
                var doc = item.IsStreaming
                    ? item.MarkdownDoc
                    : ForgeMarkdownCache.GetOrParse(item, isCompaction: false, workspaceRoot);
                if (doc is not null)
                {
                    RenderMarkdownDocument(
                        ui,
                        p,
                        doc,
                        richStyle,
                        callbacks.OnOpenLink(rowIndex),
                        rowIndex,
                        callbacks.OnLoadImage,
                        callbacks.OnToggleDiagramSource,
                        item.ExpandedDiagramBlocks,
                        callbacks.OnFixMermaid,
                        callbacks.OnOpenMermaidViewer,
                        onOpenImageLink: callbacks.OnOpenImageLink);
                }
                else if (!string.IsNullOrEmpty(item.Text))
                {
                    ui.Text(item.Text)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(isNarration ? p.TextSecondary : p.TextPrimary)
                        .Wrap();
                }
                else
                {
                    ui.Text(Loc.Instance["turn.noText"])
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextMuted);
                }
            }
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MarkdownDocument, long[]> PartKeyCache = new();

    private static long[] GetPartKeys(MarkdownDocument doc)
    {
        var count = doc.Parts.Count;
        if (PartKeyCache.TryGetValue(doc, out var keys) && keys.Length == count)
        {
            return keys;
        }

        keys = new long[count];
        for (var i = 0; i < count; i++)
        {
            keys[i] = i + 1;
        }

        PartKeyCache.AddOrUpdate(doc, keys);
        return keys;
    }

    internal static void RenderMarkdownDocument<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MarkdownDocument doc,
        RichTextStyle richStyle,
        TMessage? onOpenLink,
        int rowIndex,
        Func<string, ImageSource?>? loadImage = null,
        Func<long, TMessage>? onToggleDiagramSource = null,
        HashSet<long>? expandedDiagramBlocks = null,
        Func<long, TMessage>? onFixMermaid = null,
        Func<long, TMessage>? onOpenMermaidViewer = null,
        bool enableCodeBlocks = true,
        Func<string, TMessage>? onOpenImageLink = null)
        where TMessage : struct
    {
        if (doc.LoadImage is null && loadImage is not null)
        {
            doc.LoadImage = loadImage;
        }

        var rowScope = (long)(rowIndex + 1) << 32;
        if (enableCodeBlocks)
        {
            MarkdownBlockContext<TMessage>.Prepare(
                ui,
                p,
                rowScope,
                doc.LoadImage,
                onToggleDiagramSource,
                expandedDiagramBlocks,
                onFixMermaid,
                onOpenMermaidViewer,
                onOpenImageLink);
        }

        try
        {
            if (!HasTablePart(doc))
            {
                if (onOpenLink is { } openLink)
                {
                    ui.Markdown(
                        doc,
                        openLink,
                        richStyle,
                        enableCodeBlocks ? MarkdownBlockContext<TMessage>.DrawCodeBlock : null,
                        id: rowScope);
                }
                else
                {
                    ui.Markdown(
                        doc,
                        style: richStyle,
                        codeBlocks: enableCodeBlocks ? MarkdownBlockContext<TMessage>.DrawCodeBlock : null,
                        id: rowScope);
                }

                return;
            }

            using (var col = ui.Column(id: rowScope).FillWidth().Gap(8f))
            {
                if (doc.Parts.Count > 48)
                {
                    foreach (var partIndex in col.RowsNearView(GetPartKeys(doc)))
                    {
                        RenderMarkdownPartWithTables(ui, p, doc.Parts[partIndex], partIndex, onOpenLink, richStyle, rowScope, enableCodeBlocks);
                    }
                }
                else
                {
                    for (var partIndex = 0; partIndex < doc.Parts.Count; partIndex++)
                    {
                        RenderMarkdownPartWithTables(ui, p, doc.Parts[partIndex], partIndex, onOpenLink, richStyle, rowScope, enableCodeBlocks);
                    }
                }
            }
        }
        finally
        {
            if (enableCodeBlocks)
            {
                MarkdownBlockContext<TMessage>.Reset();
            }
        }
    }

    private static void RenderMarkdownPartWithTables<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MarkdownPart part,
        int partIndex,
        TMessage? onOpenLink,
        RichTextStyle richStyle,
        long rowScope,
        bool enableCodeBlocks)
        where TMessage : struct
    {
        if (part.Kind == MarkdownPartKind.Table && part.Table is { } table)
        {
            RenderMarkdownTable(ui, p, table, onOpenLink, richStyle, rowScope + 3_000_000L + (partIndex * 4096L));
        }
        else if (part.Kind == MarkdownPartKind.Code)
        {
            if (!enableCodeBlocks || !MarkdownBlockContext<TMessage>.DrawCodeBlock(part))
            {
                ui.CodeBlock(
                    part.Code,
                    part.Language,
                    richStyle,
                    id: rowScope + 2_000_000L + partIndex);
            }
        }
        else if (part.Rich is { } rich)
        {
            if (onOpenLink is { } linkMsg)
            {
                ui.RichText(rich, linkMsg, richStyle, id: rowScope + 1_000_000L + partIndex);
            }
            else
            {
                ui.RichText(rich, style: richStyle, id: rowScope + 1_000_000L + partIndex);
            }
        }
    }

    internal static bool HasTablePart(MarkdownDocument doc)
    {
        for (var i = 0; i < doc.Parts.Count; i++)
        {
            if (doc.Parts[i].Kind == MarkdownPartKind.Table)
            {
                return true;
            }
        }

        return false;
    }

    private static Justify ToJustify(TextAlign align) => align switch
    {
        TextAlign.Center => Justify.Center,
        TextAlign.End => Justify.End,
        _ => Justify.Start,
    };

    private static void RenderMarkdownTable<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        MarkdownTable table,
        TMessage? onOpenLink,
        RichTextStyle style,
        long baseId)
        where TMessage : struct
    {
        if (table.ColumnCount <= 0)
        {
            return;
        }

        var headerStyle = style;
        headerStyle.Regular = style.Bold;
        headerStyle.Italic = style.BoldItalic;
        using (ui.Column(id: baseId).FillWidth().Border(new Edges(Start: 1f, Top: 1f), p.Border).Clip())
        {
            using (ui.Row(id: baseId + 1).FillWidth().Fill(p.SurfaceSelected))
            {
                for (var column = 0; column < table.ColumnCount; column++)
                {
                    using (ui.Row(id: baseId + 2 + column)
                        .Share(1f)
                        .Pad(new Edges(8f, 4f, 8f, 4f))
                        .Border(new Edges(End: 1f, Bottom: 1f), p.BorderStrong)
                        .Justify(ToJustify(table.Alignments[column])))
                    {
                        if (onOpenLink.HasValue)
                        {
                            ui.RichText(
                                table.Header[column],
                                onOpenLink.Value,
                                headerStyle,
                                id: baseId + 1_000 + column);
                        }
                        else
                        {
                            ui.RichText(
                                table.Header[column],
                                style: headerStyle,
                                id: baseId + 1_000 + column);
                        }
                    }
                }
            }

            for (var row = 0; row < table.Rows.Count; row++)
            {
                var cells = table.Rows[row];
                using (ui.Row(id: baseId + 100 + row)
                    .FillWidth()
                    .Fill(row % 2 == 1 ? p.SurfaceSubtle : (ColorF?)null))
                {
                    for (var column = 0; column < table.ColumnCount; column++)
                    {
                        using (ui.Row(id: baseId + 200 + (row * 256) + column)
                            .Share(1f)
                            .Pad(new Edges(8f, 4f, 8f, 4f))
                            .Border(new Edges(End: 1f, Bottom: 1f), p.Border)
                            .Justify(ToJustify(table.Alignments[column])))
                        {
                            if (onOpenLink.HasValue)
                            {
                                ui.RichText(
                                    cells[column],
                                    onOpenLink.Value,
                                    style,
                                    id: baseId + 10_000 + (row * 256) + column);
                            }
                            else
                            {
                                ui.RichText(
                                    cells[column],
                                    style: style,
                                    id: baseId + 10_000 + (row * 256) + column);
                            }
                        }
                    }
                }
            }
        }
    }

    private static class MarkdownBlockContext<TMessage>
        where TMessage : struct
    {
        internal static readonly Func<MarkdownPart, bool> DrawCodeBlock = Draw;

        [ThreadStatic] private static Ui<TMessage>? _ui;
        [ThreadStatic] private static ForgePalette? _palette;
        [ThreadStatic] private static long _baseId;
        [ThreadStatic] private static Func<string, ImageSource?>? _loadImage;
        [ThreadStatic] private static Func<long, TMessage>? _toggleDiagramSource;
        [ThreadStatic] private static HashSet<long>? _expandedDiagramBlocks;
        [ThreadStatic] private static Func<long, TMessage>? _fixMermaid;
        [ThreadStatic] private static Func<long, TMessage>? _openMermaidViewer;
        [ThreadStatic] private static Func<string, TMessage>? _openImageLink;

        internal static void Prepare(
            Ui<TMessage> ui,
            ForgePalette palette,
            long baseId,
            Func<string, ImageSource?>? loadImage,
            Func<long, TMessage>? toggleDiagramSource,
            HashSet<long>? expandedDiagramBlocks,
            Func<long, TMessage>? fixMermaid,
            Func<long, TMessage>? openMermaidViewer,
            Func<string, TMessage>? openImageLink)
        {
            _ui = ui;
            _palette = palette;
            _baseId = baseId;
            _loadImage = loadImage;
            _toggleDiagramSource = toggleDiagramSource;
            _expandedDiagramBlocks = expandedDiagramBlocks;
            _fixMermaid = fixMermaid;
            _openMermaidViewer = openMermaidViewer;
            _openImageLink = openImageLink;
        }

        internal static void Reset()
        {
            _ui = null;
            _palette = null;
            _baseId = 0;
            _loadImage = null;
            _toggleDiagramSource = null;
            _expandedDiagramBlocks = null;
            _fixMermaid = null;
            _openMermaidViewer = null;
            _openImageLink = null;
        }

        private static bool Draw(MarkdownPart part)
        {
            var ui = _ui;
            if (ui is null || _palette is null || part.Kind != MarkdownPartKind.Code)
            {
                return false;
            }

            var blockId = _baseId | (uint)part.GetHashCode();
            if (string.Equals(part.Language, ForgeMarkdownImages.FenceLanguage, StringComparison.OrdinalIgnoreCase) &&
                ForgeMarkdownImages.Render(ui, part, blockId, _loadImage, _openImageLink))
            {
                return true;
            }

            if (string.Equals(part.Language, "mermaid", StringComparison.OrdinalIgnoreCase))
            {
                var showSource = _expandedDiagramBlocks?.Contains(blockId) == true;
                var toggle = _toggleDiagramSource is not null ? _toggleDiagramSource(blockId) : (TMessage?)null;
                var openViewer = _openMermaidViewer is not null ? _openMermaidViewer(blockId) : (TMessage?)null;
                if (ForgeMermaid.TryRenderMermaidDiagram(ui, _palette, part.Code.AsSpan(), blockId, showSource, toggle, openViewer))
                {
                    return true;
                }

                var fix = _fixMermaid is not null ? _fixMermaid(blockId) : (TMessage?)null;
                ForgeMermaid.RenderMermaidFailure(ui, _palette, part.Code, blockId, fix, showSource: true);
                return true;
            }

            if (ForgeMath.TryRenderMathBlock(ui, _palette, part.Language, part.Code.AsSpan(), blockId + 50_000L))
            {
                return true;
            }

            return false;
        }
    }

    private static string[]? ClusterTooltips;
    private static string ClusterTooltipsTag = string.Empty;
    private static readonly string[] PlainNumbers = BuildPlainNumbers();
    private static readonly string[] HashNumbers = BuildHashNumbers();

    private static string[] GetClusterTooltips()
    {
        var tag = Loc.Instance.Language.Tag;
        if (ClusterTooltips is not null && string.Equals(ClusterTooltipsTag, tag, StringComparison.Ordinal))
        {
            return ClusterTooltips;
        }

        var cache = new string[129];
        for (var i = 0; i < cache.Length; i++)
        {
            cache[i] = Loc.Instance.Format("turn.clusterTooltip", i.ToString(CultureInfo.InvariantCulture));
        }

        ClusterTooltips = cache;
        ClusterTooltipsTag = tag;
        return cache;
    }

    private static string[] BuildPlainNumbers()
    {
        var cache = new string[129];
        for (var i = 0; i < cache.Length; i++)
        {
            cache[i] = i.ToString(CultureInfo.InvariantCulture);
        }

        return cache;
    }

    private static string[] BuildHashNumbers()
    {
        var cache = new string[129];
        for (var i = 0; i < cache.Length; i++)
        {
            cache[i] = "#" + i.ToString(CultureInfo.InvariantCulture);
        }

        return cache;
    }

    private static string GetPlainNumber(int value) =>
        (uint)value < (uint)PlainNumbers.Length ? PlainNumbers[value] : value.ToString(CultureInfo.InvariantCulture);

    private static string GetHashNumber(int value) =>
        (uint)value < (uint)HashNumbers.Length ? HashNumbers[value] : "#" + value.ToString(CultureInfo.InvariantCulture);

    private static string GetClusterTooltip(int count)
    {
        var tooltips = GetClusterTooltips();
        return (uint)count < (uint)tooltips.Length
            ? tooltips[count]
            : Loc.Instance.Format("turn.clusterTooltip", count.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The colours of one duration-bar segment: its step family's.</summary>
    internal static (ColorF Fill, ColorF Edge, ColorF Ink) SegmentColors(ForgePalette p, in ForgeDurationSegment segment) =>
        p.GetSegmentColorsForTheme(segment.Family);

    /// <summary>
    /// The steps a bar cluster covers, from the segment range the bar reports: the first covered step, and how many steps
    /// it spans. The bar carries only the steps that own a segment, so a segment's position is not a step index.
    /// </summary>
    internal static (int First, int Count) StepsOfCluster(ForgeTranscriptItem item, int firstSegment, int segmentCount)
    {
        if (item.Segments is not { Count: > 0 } segments || (uint)firstSegment >= (uint)segments.Count)
        {
            return (firstSegment, segmentCount);
        }

        var lastSegment = Math.Min(segments.Count - 1, firstSegment + Math.Max(0, segmentCount - 1));
        var firstStep = segments[firstSegment].StepIndex;
        return (firstStep, segments[lastSegment].StepIndex - firstStep + 1);
    }

    private static ReadOnlySpan<ForgeTurnBarSlot> GetOrComputeBarSlots(
        ForgeTranscriptItem item,
        double trackWidth,
        float trackWidthF,
        out int slotCount,
        out string[] labels)
    {
        var segments = item.Segments!;
        var segCount = segments.Count;
        if (item.CachedBarSlots is not null &&
            item.CachedBarLabels is not null &&
            item.CachedBarSlots.Length >= segCount &&
            item.CachedBarVersion == item.BarLayoutVersion &&
            item.CachedBarSegmentCount == segCount &&
            MathF.Abs(item.CachedBarWidth - trackWidthF) <= 0.5f)
        {
            slotCount = item.CachedBarSlotCount;
            labels = item.CachedBarLabels;
            return item.CachedBarSlots.AsSpan(0, slotCount);
        }

        if (item.CachedBarSlots is null || item.CachedBarSlots.Length < segCount)
        {
            item.CachedBarSlots = new ForgeTurnBarSlot[segCount];
        }

        double[]? rentedDurs = null;
        byte[]? rentedFlags = null;
        Span<double> durs = segCount <= 64
            ? stackalloc double[segCount]
            : (rentedDurs = ArrayPool<double>.Shared.Rent(segCount)).AsSpan(0, segCount);
        Span<byte> flags = segCount <= 64
            ? stackalloc byte[segCount]
            : (rentedFlags = ArrayPool<byte>.Shared.Rent(segCount)).AsSpan(0, segCount);
        try
        {
            for (var k = 0; k < segCount; k++)
            {
                var sg = segments[k];
                durs[k] = sg.DurationMs > 0 ? sg.DurationMs : Math.Max(15.0, sg.Weight * 1000.0);
                flags[k] = (byte)((sg.HasError ? ForgeTurnBarLayout.FlagError : 0)
                    | (sg.IsActive ? ForgeTurnBarLayout.FlagActive : 0));
            }

            slotCount = ForgeTurnBarLayout.Compute(durs, flags, trackWidth, item.CachedBarSlots.AsSpan(0, segCount));
            item.CachedBarSlotCount = slotCount;
            item.CachedBarVersion = item.BarLayoutVersion;
            item.CachedBarSegmentCount = segCount;
            item.CachedBarWidth = trackWidthF;
            labels = BuildBarSlotLabels(item, segments, item.CachedBarSlots.AsSpan(0, slotCount));
            item.CachedBarLabels = labels;
            return item.CachedBarSlots.AsSpan(0, slotCount);
        }
        finally
        {
            if (rentedDurs is not null) ArrayPool<double>.Shared.Return(rentedDurs);
            if (rentedFlags is not null) ArrayPool<byte>.Shared.Return(rentedFlags);
        }
    }

    /// <summary>
    /// The name each bar block carries for a screen reader and for the headless host: the round and stage it sits in
    /// and the steps it covers (a merged block also keeps its merge hint), so the blocks of one bar never share a name
    /// and neither do two turns of a session. A sub-agent transcript numbers no rounds, so there a name can repeat when
    /// two of its turns draw the same steps in the same stage. Built with the layout and cached beside it, so steady
    /// frames allocate nothing.
    /// </summary>
    private static string[] BuildBarSlotLabels(
        ForgeTranscriptItem item,
        IReadOnlyList<ForgeDurationSegment> segments,
        ReadOnlySpan<ForgeTurnBarSlot> slots)
    {
        var prefix = new StringBuilder(48);
        if (item.Round > 0)
        {
            prefix.Append(ForgeTranscriptLocalization.RoundLabel(item.Round)).Append(" · ");
        }

        if (item.StageIndex > 0)
        {
            prefix.Append(Loc.Instance.Format("turn.stage", TextFormat.Number(item.StageIndex))).Append(" · ");
        }

        var labels = new string[slots.Length];
        for (var s = 0; s < slots.Length; s++)
        {
            var slot = slots[s];
            var first = segments[slot.First];
            var firstStep = first.StepIndex + 1;
            var sb = new StringBuilder(96);
            sb.Append(prefix);
            if (slot.Count > 1)
            {
                var lastStep = segments[slot.First + slot.Count - 1].StepIndex + 1;
                sb.Append(GetHashNumber(firstStep))
                    .Append('–')
                    .Append(GetHashNumber(lastStep))
                    .Append(' ')
                    .Append(GetClusterTooltip(lastStep - firstStep + 1));
            }
            else
            {
                sb.Append(first.HoverPreview ?? (GetHashNumber(firstStep) + " " + first.Label));
            }

            labels[s] = sb.ToString();
        }

        return labels;
    }

    private static void RenderSyntheticNoticeRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var accent = item.IsError
            ? p.StatusError
            : item.NoticeTone switch
            {
                ForgeTone.Warning => p.StatusWarning,
                ForgeTone.Success => p.StatusSuccess,
                ForgeTone.Neutral => p.TextMuted,
                ForgeTone.Error => p.StatusError,
                _ => p.BrandAction,
            };
        var openTarget = callbacks.OnOpenNoticeTarget;
        var hasTarget = openTarget is not null && item.NoticeTargetId.Length > 0;
        using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
        {
            using (ui.Column().Width(RailGutterWidth).FillHeight().ItemsCenter())
            {
                ui.Box().Width(2f).FillHeight().Fill(accent);
            }

            using (ui.Column()
                .Grow()
                .MinWidth(0f)
                .Pad(new Edges(0f, 2f, 0f, 4f)))
            {
                var contentRow = hasTarget
                    ? ui.Row(role: Role.Button, label: item.NoticeTitle)
                    : ui.Row();
                contentRow
                    .FillWidth()
                    .Pad(new Edges(8f, 3f, 0f, 3f))
                    .Gap(6f)
                    .ItemsCenter();
                if (hasTarget)
                {
                    contentRow
                        .Radius(ForgeMetrics.RadiusSm)
                        .HoverFill(p.SurfaceHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .OnClick(openTarget!(rowIndex));
                }

                using (contentRow)
                {
                    ui.Text(item.NoticeTitle)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(item.IsError ? p.StatusError : item.NoticeTone == ForgeTone.Neutral ? p.TextMuted : p.TextPrimary)
                        .Ellipsis();

                    if (!string.IsNullOrEmpty(item.NoticeDetail))
                    {
                        ui.Text(item.NoticeDetail)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(item.IsReviewApproved
                                ? p.StatusSuccess
                                : item.IsReviewChangesRequested
                                    ? p.StatusWarning
                                    : p.TextSecondary)
                            .Ellipsis()
                            .Grow()
                            .MinWidth(0f);
                    }
                }
            }
        }
    }

    private static void RenderApprovalCardRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var isPending = item.ApprovalState == ForgeApprovalState.Pending;
        var edgeColor = item.ApprovalState switch
        {
            ForgeApprovalState.Approved => p.StatusSuccessEdge,
            ForgeApprovalState.Rejected => p.StatusErrorEdge,
            _ => p.StatusWarningEdge,
        };

        using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
        {
            if (item.HasRailAbove || item.HasRailBelow)
            {
                using (ui.Column().Width(RailGutterWidth).ItemsCenter())
                {
                    ui.Box().Width(ForgeMetrics.TimelineAxisWidth).FillHeight().Fill(p.Border);
                }
            }

            using (ui.Column().Grow().MinWidth(0f).Pad(new Edges(0f, 5f, 0f, 5f)))
            {
                using (ui.Column()
                    .FillWidth()
                    .Radius(ForgeMetrics.RadiusMd)
                    .Fill(p.CardBg)
                    .Border(1f, edgeColor)
                    .Clip())
                {
                    using (ui.Row()
                        .FillWidth()
                        .Pad(new Edges(10f, 7f, 10f, 7f))
                        .Gap(6f)
                        .Fill(isPending ? p.StatusWarningTint : p.SurfaceSubtle)
                        .ItemsCenter())
                    {
                        ui.Icon(ForgeIcons.ShieldCheck)
                            .Size(14f)
                            .TextColor(isPending ? p.StatusWarning : p.BrandAction)
                            .Decorative();
                        ui.Text(item.ApprovalTitle).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Grow().MinWidth(0f).Ellipsis();
                        ui.Spacer();

                        if (item.ApprovalState == ForgeApprovalState.Approved)
                        {
                            ui.ForgeStatusPill(Loc.Instance["approval.approvedShort"], ForgeTone.Success, ForgeIcons.Check);
                        }
                        else if (item.ApprovalState == ForgeApprovalState.Rejected)
                        {
                            ui.ForgeStatusPill(Loc.Instance["questions.receipt.declinedQuestion"], ForgeTone.Error, ForgeIcons.Close);
                        }
                        else
                        {
                            ui.ForgeStatusPill(Loc.Instance["approval.waitingShort"], ForgeTone.Warning, showDot: true);
                        }
                    }

                    ui.Box().FillWidth().Height(1f).Fill(p.DividerSubtle);

                    using (ui.Column().FillWidth().MaxHeight(360f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false).Pad(10f).Gap(8f))
                    {
                        if (!string.IsNullOrEmpty(item.ApprovalSessionTitle))
                        {
                            ui.Text(item.ApprovalSessionTitle)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted)
                                .Ellipsis()
                                .Tooltip(item.ApprovalSessionTitle);
                        }

                        if (!string.IsNullOrEmpty(item.ApprovalToolName))
                        {
                            RenderApprovalField(ui, p, Loc.Instance["extensions.tool.name"], item.ApprovalToolName, code: true);
                        }

                        if (!string.IsNullOrEmpty(item.ApprovalSideEffectText))
                        {
                            RenderApprovalField(ui, p, Loc.Instance["extensions.tool.sideEffect"], item.ApprovalSideEffectText, code: false);
                        }

                        if (!string.IsNullOrEmpty(item.ApprovalWorkingDirectory))
                        {
                            RenderApprovalField(ui, p, Loc.Instance["extensions.tool.workingDirectory"], item.ApprovalWorkingDirectory, code: false);
                        }

                        if (isPending && !string.IsNullOrEmpty(item.ApprovalWaitingText))
                        {
                            ui.Text(item.ApprovalWaitingText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }

                        if (!string.IsNullOrEmpty(item.ApprovalNote))
                        {
                            using (ui.Column()
                                .FillWidth()
                                .Pad(new Edges(8f, 3f, 0f, 3f))
                                .BorderStart(2f, p.StatusWarningEdge))
                            {
                                ui.Text(item.ApprovalNote)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary)
                                    .Wrap();
                            }
                        }

                        if (!string.IsNullOrEmpty(item.ApprovalScriptText))
                        {
                            ui.Text(Loc.Instance["extensions.tool.script"])
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextSecondary);
                            using (ui.Column()
                                .FillWidth()
                                .MaxHeight(220f)
                                .Pad(new Edges(8f, 6f, 8f, 6f))
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(p.SurfaceSubtle)
                                .Border(1f, p.Border)
                                .ScrollY()
                                .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                                .Selectable(true))
                            {
                                ui.Text(item.ApprovalScriptText)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextPrimary)
                                    .Wrap();
                            }
                        }

                        var argumentsVisible = !item.ApprovalArgumentsLong || !item.ApprovalIsCollapsed;
                        if (!string.IsNullOrEmpty(item.ApprovalCommand) && argumentsVisible)
                        {
                            ui.Text(Loc.Instance["extensions.tool.arguments"])
                                .Font(ForgeFonts.Code)
                                .FontSize(ForgeMetrics.FontSize2xs)
                                .TextColor(p.TextSecondary);
                            using (ui.Column()
                                .FillWidth()
                                .MaxHeight(220f)
                                .Pad(new Edges(8f, 6f, 8f, 6f))
                                .Radius(ForgeMetrics.RadiusSm)
                                .Fill(p.SurfaceSubtle)
                                .Border(1f, p.Border)
                                .ScrollY()
                                .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                                .Selectable(true))
                            {
                                ui.Text(item.ApprovalCommand)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary)
                                    .Wrap();
                            }
                        }

                        if (item.ApprovalArgumentsLong && callbacks.OnToggleApprovalArguments is not null)
                        {
                            ui.ForgeButton(
                                item.ApprovalIsCollapsed ? Loc.Instance["extensions.tool.argumentsExpand"] : Loc.Instance["extensions.tool.argumentsCollapse"],
                                callbacks.OnToggleApprovalArguments(rowIndex),
                                tier: ForgeButtonTier.Flat,
                                size: ForgeButtonSize.Compact);
                        }

                        if (item.ApprovalCanGrantDirectory && item.ApprovalDirectories is { Count: > 0 } dirs)
                        {
                            for (var d = 0; d < dirs.Count; d++)
                            {
                                ui.Text(dirs[d])
                                    .Id(d)
                                    .Font(ForgeFonts.Code)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextSecondary)
                                    .Wrap();
                            }
                        }

                        if (isPending)
                        {
                            using (ui.Row().Gap(6f).Wrap().ItemsCenter())
                            {
                                ui.ForgeButton(
                                    Loc.Instance["extensions.tool.allow"],
                                    callbacks.OnApproveRow(rowIndex),
                                    tier: ForgeButtonTier.Tinted,
                                    size: ForgeButtonSize.Small);
                                if (item.ApprovalCanGrantDirectory && callbacks.OnApproveGrantDirectoryRow is not null)
                                {
                                    ui.ForgeButton(
                                        Loc.Instance["extensions.tool.allowDirectories"],
                                        callbacks.OnApproveGrantDirectoryRow(rowIndex),
                                        tier: ForgeButtonTier.Tinted,
                                        size: ForgeButtonSize.Small);
                                }

                                ui.ForgeButton(
                                    Loc.Instance["extensions.tool.deny"],
                                    callbacks.OnRejectRow(rowIndex),
                                    tier: ForgeButtonTier.Outlined,
                                    size: ForgeButtonSize.Small);
                            }
                        }
                    }
                }
            }
        }
    }

    private static void RenderApprovalField<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        string label,
        string value,
        bool code)
        where TMessage : struct
    {
        using (ui.Row().FillWidth().Gap(6f).ItemsStart())
        {
            ui.Text(label)
                .Width(70f)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextMuted);
            if (code)
            {
                ui.Text(value)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextPrimary)
                    .Wrap()
                    .Grow()
                    .MinWidth(0f);
            }
            else
            {
                ui.Text(value)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextSecondary)
                    .Wrap()
                    .Grow()
                    .MinWidth(0f);
            }
        }
    }

    private static void RenderSystemDividerRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex)
        where TMessage : struct
    {
        var line = string.IsNullOrEmpty(item.DividerLine) ? item.Text : item.DividerLine;
        if (!string.IsNullOrEmpty(item.DividerSpendText))
        {
            line += item.DividerSpendText;
        }

        var textColor = item.DividerHasFailed ? p.StatusError : p.TextSecondary;

        using (ui.Row(id: rowIndex).FillWidth().Pad(new Edges(0f, 5f, 8f, 8f)).Gap(8f).ItemsCenter())
        {
            ForgeWavyLine.Render(ui, p.Border);
            ui.Text(line)
                .FontSize(ForgeMetrics.FontSizeSm)
                .TextColor(textColor)
                .Pad(new Edges(10f, 0f, 10f, 0f))
                .KeepSize()
                .Tooltip(item.DividerTooltip);
            ForgeWavyLine.Render(ui, p.Border);
        }
    }

    private static void RenderCompactionRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        RichTextStyle richStyle,
        ForgeTranscriptItem item,
        int rowIndex,
        string? workspaceRoot,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        var isNotice = item.CompactionKind is ForgeCompactionKind.Running or ForgeCompactionKind.Failed or ForgeCompactionKind.Interrupted;
        var isError = item.CompactionKind is ForgeCompactionKind.Failed or ForgeCompactionKind.Interrupted;
        var isSuperseded = item.CompactionKind == ForgeCompactionKind.Superseded;
        var displayText = isError
            ? (string.IsNullOrEmpty(item.CompactionError) ? item.Text : item.CompactionError)
            : item.CompactionKind == ForgeCompactionKind.Running
                ? item.CompactionStreamingText
                : item.CompactionSummary;
        var canExpand = !isNotice && !string.IsNullOrWhiteSpace(item.CompactionSummary);
        var title = string.IsNullOrEmpty(item.CompactionTitle)
            ? (isSuperseded ? Loc.Instance["compaction.row.superseded"] : isError ? Loc.Instance["compaction.row.failed"] : Loc.Instance["compaction.marker.title"])
            : item.CompactionTitle;

        if (isNotice)
        {
            var accent = isError ? p.StatusError : p.BrandAction;
            using (ui.Row(id: rowIndex).FillWidth().Pad(new Edges(0f, 3f, 0f, 3f)).Gap(0f).ItemsStretch())
            {
                ui.Box()
                    .Width(ForgeMetrics.TimelineAxisWidth)
                    .FillHeight()
                    .Margin(new Edges((RailGutterWidth - ForgeMetrics.TimelineAxisWidth) * 0.5f, 0f, (RailGutterWidth - ForgeMetrics.TimelineAxisWidth) * 0.5f, 0f))
                    .Fill(p.Border);

                using (ui.Row().Grow().MinWidth(0f).Margin(new Edges(0f, 3f, 8f, 3f)).Radius(ForgeMetrics.RadiusSm).Border(1f, p.Border).Clip())
                {
                        ui.Box().Width(2f).FillHeight().Fill(accent);
                        using (ui.Column().Grow().MinWidth(0f).Pad(new Edges(8f, 4f, 8f, 4f)).Gap(3f))
                        {
                            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                            {
                                ui.Icon(isError ? ForgeIcons.Warning : ForgeIcons.Archive).Size(12f).TextColor(accent).Decorative();
                                ui.Text(title).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                                if (!string.IsNullOrEmpty(item.CompactionUsageText))
                                {
                                    ui.Text(item.CompactionUsageText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                }
                            }

                            if (!string.IsNullOrEmpty(displayText))
                            {
                                ui.Text(displayText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                            }
                        }
                }
            }

            return;
        }

        using (ui.Row(id: rowIndex).FillWidth().Pad(new Edges(0f, 4f, 0f, 4f)).Gap(0f).ItemsStretch())
        {
            ui.Box()
                .Width(ForgeMetrics.TimelineAxisWidth)
                .FillHeight()
                .Margin(new Edges((RailGutterWidth - ForgeMetrics.TimelineAxisWidth) * 0.5f, 0f, (RailGutterWidth - ForgeMetrics.TimelineAxisWidth) * 0.5f, 0f))
                .Fill(p.Border);

            using (ui.Column().Grow().MinWidth(0f).Pad(new Edges(0f, 2f, 8f, 2f)).Gap(5f))
            {
                if (isSuperseded)
                {
                    var row = ui.Row(role: canExpand ? Role.Button : Role.None, label: title)
                        .FillWidth()
                        .Height(24f)
                        .Pad(new Edges(6f, 0f, 6f, 0f))
                        .Gap(6f)
                        .ItemsCenter();
                    if (canExpand && callbacks.OnToggleCompaction is not null)
                    {
                        row.HoverFill(p.SurfaceHover).Cursor(PointerCursor.Pointer).OnClick(callbacks.OnToggleCompaction(rowIndex));
                    }

                    using (row)
                    {
                        if (canExpand)
                        {
                            ui.Icon(item.IsCompactionExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                                .Size(10f).TextColor(p.TextMuted).Decorative();
                        }

                        ui.Text(title).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                        if (!string.IsNullOrEmpty(item.CompactionUsageText))
                        {
                            ui.Text(item.CompactionUsageText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                        }

                        ui.Spacer();
                    }
                }
                else
                {
                    using (ui.Row().FillWidth().PadY(2f).Gap(8f).ItemsCenter())
                    {
                        ForgeWavyLine.Render(ui, p.Border);
                        var pill = ui.Row(role: canExpand ? Role.Button : Role.None, label: title)
                            .Pad(new Edges(10f, 0f, 10f, 0f))
                            .Gap(6f)
                            .Fill(p.CardBg)
                            .ItemsCenter();
                        if (canExpand && callbacks.OnToggleCompaction is not null)
                        {
                            pill.HoverFill(p.CardBg).Cursor(PointerCursor.Pointer).OnClick(callbacks.OnToggleCompaction(rowIndex));
                        }

                        using (pill)
                        {
                            if (canExpand)
                            {
                                ui.Icon(item.IsCompactionExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                                    .Size(10f).TextColor(p.TextMuted).Decorative();
                            }

                            ui.Text(title).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary).Wrap();
                            if (!string.IsNullOrEmpty(item.CompactionUsageText))
                            {
                                ui.Text(item.CompactionUsageText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                            }
                        }

                        ForgeWavyLine.Render(ui, p.Border);
                    }
                }

                if (canExpand && item.IsCompactionExpanded)
                {
                    using (ui.Column()
                        .FillWidth()
                        .Pad(new Edges(10f, 8f, 10f, 8f))
                        .Gap(6f)
                        .Radius(ForgeMetrics.RadiusMd)
                        .Fill(p.SurfaceSubtle)
                        .Border(1f, p.Border)
                        .Selectable(true))
                    {
                        if (!isSuperseded)
                        {
                            ui.Text(Loc.Instance["compaction.summary.heading"])
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .UiBold()
                                .TextColor(p.TextSecondary);
                        }

                        var summaryDoc = ForgeMarkdownCache.GetOrParse(item, isCompaction: true, workspaceRoot);
                        if (summaryDoc is not null)
                        {
                            RenderMarkdownDocument(
                                ui,
                                p,
                                summaryDoc,
                                richStyle,
                                callbacks.OnOpenLink(rowIndex),
                                rowIndex,
                                callbacks.OnLoadImage,
                                callbacks.OnToggleDiagramSource,
                                item.ExpandedDiagramBlocks,
                                callbacks.OnFixMermaid,
                                callbacks.OnOpenMermaidViewer,
                                onOpenImageLink: callbacks.OnOpenImageLink);
                        }
                        else
                        {
                            ui.Text(item.CompactionSummary).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary).Wrap();
                        }
                    }
                }
            }
        }
    }

    private static void RenderBackgroundJobStripRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.Row(id: rowIndex).FillWidth().Pad(new Edges(0f, 3f, 4f, 3f)).Gap(0f).ItemsCenter())
        {
            using (ui.Column().Width(RailGutterWidth).FillHeight().ItemsCenter())
            {
                ui.Box().Width(ForgeMetrics.TimelineAxisWidth).FillHeight().Fill(item.HasRailAbove || item.HasRailBelow ? p.Border : ColorF.Transparent);
            }

            var openTarget = callbacks.OnOpenNoticeTarget;
            var hasTarget = openTarget is not null && !string.IsNullOrEmpty(item.BackgroundJobId);
            using (ui.Row().Grow().MinWidth(0f).Gap(6f).Pad(new Edges(4f, 2f, 4f, 2f)).ItemsCenter())
            {
                var infoRow = hasTarget
                    ? ui.Row(role: Role.Button, label: string.IsNullOrEmpty(item.BackgroundJobCommand) ? item.BackgroundJobTool : item.BackgroundJobCommand)
                    : ui.Row();
                infoRow.Grow().MinWidth(0f).Gap(6f).ItemsCenter();
                if (hasTarget)
                {
                    infoRow
                        .Radius(ForgeMetrics.RadiusSm)
                        .HoverFill(p.SurfaceHover)
                        .Cursor(PointerCursor.Pointer)
                        .Focusable(true)
                        .FocusRing(true)
                        .OnClick(openTarget!(rowIndex));
                }

                using (infoRow)
                {
                    ui.Text("↳").Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    ui.Text(string.IsNullOrEmpty(item.BackgroundJobTool) ? "Shell" : item.BackgroundJobTool)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .UiBold()
                        .TextColor(item.BackgroundJobIsError ? p.StatusError : p.TextPrimary);
                    if (!string.IsNullOrEmpty(item.BackgroundJobStatus))
                    {
                        ui.Text(item.BackgroundJobStatus)
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .UiBold()
                            .TextColor(item.BackgroundJobIsError ? p.StatusError : p.TextSecondary);
                    }

                    ui.Text(item.BackgroundJobCommand)
                        .Font(ForgeFonts.Code)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .Grow()
                        .MinWidth(0f);
                    if (!string.IsNullOrEmpty(item.BackgroundJob?.ElapsedText))
                    {
                        ui.Text(item.BackgroundJob.ElapsedText)
                            .Font(ForgeFonts.Code)
                            .FontSize(ForgeMetrics.FontSize2xs)
                            .TextColor(p.TextSecondary);
                    }
                }

                if (item.BackgroundJob is { IsRunning: true } job &&
                    callbacks.OnCancelBackgroundJob is not null)
                {
                    ui.ForgeButton(
                        Loc.Instance["automations.banner.cancel"],
                        callbacks.OnCancelBackgroundJob(job.JobId),
                        tier: ForgeButtonTier.Flat,
                        size: ForgeButtonSize.Compact,
                        tooltip: Loc.Instance["session.backgroundJobs.cancel"]);
                }
            }
        }
    }

    private static void RenderQuestionCardRow<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        if (item.Question is { } prompt)
        {
            RenderPromptQuestionCard(ui, p, item, prompt, rowIndex, in callbacks);
        }
    }

    private static void RenderPromptQuestionCard<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeTranscriptItem item,
        ForgeQuestionPrompt prompt,
        int rowIndex,
        in ForgeTranscriptCallbacks<TMessage> callbacks)
        where TMessage : struct
    {
        using (ui.Row(id: rowIndex).FillWidth().Gap(0f).ItemsStretch())
        {
            if (item.HasRailAbove || item.HasRailBelow)
            {
                using (ui.Column().Width(RailGutterWidth).ItemsCenter())
                {
                    ui.Box().Width(ForgeMetrics.TimelineAxisWidth).FillHeight().Fill(p.Border);
                }
            }

            using (ui.Column().Grow().MinWidth(0f).Pad(new Edges(0f, 4f, 0f, 6f)))
            {
                if (prompt.State == ForgeQuestionState.Pending)
                {
                    var stub = ui.Row(role: Role.Button, label: Loc.Instance["questions.card.openPanel"])
                        .FillWidth()
                        .MinHeight(32f)
                        .Pad(new Edges(8f, 5f, 8f, 5f))
                        .Gap(6f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .Fill(p.CardBg)
                        .Border(1f, p.Border)
                        .HoverFill(p.SurfaceHover)
                        .Cursor(PointerCursor.Pointer)
                        .ItemsCenter();
                    if (callbacks.OnQuestionToggleDock is not null)
                    {
                        stub.OnClick(callbacks.OnQuestionToggleDock.Value);
                    }

                    using (stub)
                    {
                        ui.Icon(ForgeIcons.Info).Size(14f).TextColor(p.BrandAction).Decorative();
                        if (prompt.Questions.Count == 1)
                        {
                            ui.Text(QuestionsStrings.QuestionsReceiptStub(1))
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary);
                        }
                        else
                        {
                            ui.Text(QuestionsStrings.QuestionsReceiptStub(prompt.Questions.Count))
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary);
                        }
                    }

                    return;
                }

                if (prompt.State == ForgeQuestionState.Deferred)
                {
                    using (ui.Row().FillWidth().Pad(new Edges(2f, 3f, 0f, 3f)).Gap(6f).ItemsCenter())
                    {
                        ui.Icon(ForgeIcons.Info).Size(13f).TextColor(p.TextMuted).Decorative();
                        ui.Text(Loc.Instance["questions.receipt.superseded"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary)
                            .Wrap();
                    }

                    return;
                }

                if (prompt.State is ForgeQuestionState.Declined or ForgeQuestionState.Cancelled)
                {
                    using (ui.Row().FillWidth().Pad(new Edges(2f, 3f, 0f, 3f)).Gap(6f).ItemsCenter())
                    {
                        ui.Icon(ForgeIcons.Info).Size(13f).TextColor(p.TextMuted).Decorative();
                        ui.Text(prompt.State == ForgeQuestionState.Declined ? Loc.Instance["questions.receipt.declinedAll"] : Loc.Instance["questions.transcript.cancelled"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextSecondary);
                    }

                    return;
                }

                using (ui.Column()
                    .FillWidth()
                    .Radius(ForgeMetrics.RadiusMd)
                    .Fill(p.CardBg)
                    .Border(1f, p.Border)
                    .Pad(new Edges(8f, 6f, 8f, 6f))
                    .Gap(4f))
                {
                    int answered = 0, discuss = 0, declined = 0;
                    for (var q = 0; q < prompt.Questions.Count; q++)
                    {
                        if (q < prompt.ReceiptQuestionDeclined.Length && prompt.ReceiptQuestionDeclined[q])
                        {
                            declined++;
                        }
                        else if (q < prompt.ReceiptQuestionDiscuss.Length && prompt.ReceiptQuestionDiscuss[q])
                        {
                            discuss++;
                        }
                        else
                        {
                            answered++;
                        }
                    }

                    if (prompt.State == ForgeQuestionState.Declined && answered == 0 && discuss == 0)
                    {
                        declined = prompt.Questions.Count;
                    }

                    var header = ui.Row(role: Role.Button, label: Loc.Instance["questions.receipt.toggle"])
                        .FillWidth()
                        .Gap(5f)
                        .Radius(ForgeMetrics.RadiusSm)
                        .HoverFill(p.SurfaceHover)
                        .Cursor(PointerCursor.Pointer)
                        .ItemsCenter();
                    if (callbacks.OnToggleQuestionReceipt is not null)
                    {
                        header.OnClick(callbacks.OnToggleQuestionReceipt(rowIndex));
                    }

                    using (header)
                    {
                        ui.Icon(prompt.IsReceiptExpanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight)
                            .Size(11f)
                            .TextColor(p.TextMuted)
                            .Decorative();
                        string headline;
                        if (answered == 0 && discuss > 0)
                        {
                            headline = QuestionsStrings.QuestionsReceiptAllDiscuss(discuss);
                        }
                        else if (discuss == 0 && answered == prompt.Questions.Count)
                        {
                            headline = QuestionsStrings.QuestionsReceiptAnswered(answered);
                        }
                        else if (answered == 0 && declined == prompt.Questions.Count)
                        {
                            headline = Loc.Instance["questions.receipt.declinedAll"];
                        }
                        else
                        {
                            headline = QuestionsStrings.QuestionsReceiptAnsweredOf(answered, prompt.Questions.Count);
                        }

                        ui.Text(headline)
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .UiBold()
                            .TextColor(p.TextPrimary);
                        if (discuss > 0 && answered > 0)
                        {
                            ui.Text(QuestionsStrings.QuestionsReceiptToDiscuss(discuss))
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.StatusWarning);
                        }

                        if (!prompt.IsReceiptExpanded && !string.IsNullOrEmpty(prompt.AnswerSummary))
                        {
                            ui.Text($"· {prompt.AnswerSummary}")
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextSecondary)
                                .Ellipsis()
                                .Grow()
                                .MinWidth(0f);
                        }
                    }

                    if (!prompt.IsReceiptExpanded)
                    {
                        return;
                    }

                    for (var q = 0; q < prompt.Questions.Count; q++)
                    {
                        var pq = prompt.Questions[q];
                        var isDeclined = q < prompt.ReceiptQuestionDeclined.Length && prompt.ReceiptQuestionDeclined[q];
                        var isDiscuss = q < prompt.ReceiptQuestionDiscuss.Length && prompt.ReceiptQuestionDiscuss[q];
                        using (ui.Column(id: q).FillWidth().PadTop(4f).Gap(2f))
                        {
                            using (ui.Column().FillWidth().Pad(new Edges(8f, 0f, 0f, 0f)).BorderStart(2f, p.Border).Gap(2f))
                            {
                                ui.Text(pq.Question)
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextMuted)
                                    .Wrap();
                                if (isDeclined)
                                {
                                    ui.Text(Loc.Instance["questions.receipt.declinedQuestion"])
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted)
                                        .UiItalic();
                                }
                                else if (isDiscuss)
                                {
                                    var reason = q < prompt.ReceiptDiscussReason.Length ? prompt.ReceiptDiscussReason[q] : string.Empty;
                                    if (string.IsNullOrEmpty(reason))
                                    {
                                        ui.Text(Loc.Instance["questions.receipt.discussFirst"])
                                            .FontSize(ForgeMetrics.FontSizeSm)
                                            .TextColor(p.StatusWarning)
                                            .Wrap();
                                    }
                                    else
                                    {
                                        ui.Text($"{QuestionsStrings.QuestionsReceiptDiscussFirst} · {reason}")
                                            .FontSize(ForgeMetrics.FontSizeSm)
                                            .TextColor(p.StatusWarning)
                                            .Wrap();
                                    }
                                    var discussNote = q < prompt.ReceiptOwnAnswer.Length ? prompt.ReceiptOwnAnswer[q] : string.Empty;
                                    if (!string.IsNullOrEmpty(discussNote))
                                    {
                                        ui.Text(discussNote)
                                            .FontSize(ForgeMetrics.FontSizeXs)
                                            .TextColor(p.TextMuted)
                                            .Wrap();
                                    }
                                }
                                else
                                {
                                    var selectedText = q < prompt.ReceiptSelectedText.Length ? prompt.ReceiptSelectedText[q] : string.Empty;
                                    var ownText = q < prompt.ReceiptOwnAnswer.Length ? prompt.ReceiptOwnAnswer[q] : string.Empty;
                                    if (string.IsNullOrEmpty(selectedText) && string.IsNullOrEmpty(ownText))
                                    {
                                        if (prompt.SingleSelections.Length > q && prompt.SingleSelections[q] >= 0 &&
                                            prompt.SingleSelections[q] < pq.Options.Count)
                                        {
                                            selectedText = pq.Options[prompt.SingleSelections[q]].Label;
                                        }
                                        else if (prompt.OwnAnswers.Length > q)
                                        {
                                            ownText = prompt.OwnAnswers[q];
                                        }
                                        else
                                        {
                                            selectedText = prompt.AnswerSummary;
                                        }
                                    }

                                    using (ui.Row().Gap(4f).Wrap().ItemsCenter())
                                    {
                                        if (!string.IsNullOrEmpty(selectedText))
                                        {
                                            ui.Text(selectedText)
                                                .FontSize(ForgeMetrics.FontSizeSm)
                                                .TextColor(p.TextPrimary)
                                                .Wrap();
                                        }

                                        if (!string.IsNullOrEmpty(ownText))
                                        {
                                            ui.Text("+").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                            ui.Text(ownText)
                                                .FontSize(ForgeMetrics.FontSizeSm)
                                                .TextColor(p.TextPrimary)
                                                .Wrap();
                                        }
                                    }
                                }

                                if (q < prompt.Notes.Length && !string.IsNullOrEmpty(prompt.Notes[q]))
                                {
                                    ui.Text(prompt.Notes[q]!)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextSecondary)
                                        .Wrap();
                                }
                            }

                            if (pq.Options.Count > 0)
                            {
                                var optionsOpen = q < prompt.ReceiptOptionsOpen.Length && prompt.ReceiptOptionsOpen[q];
                                var optionsToggle = ui.Row(id: q, role: Role.Button, label: Loc.Instance["questions.receipt.options"])
                                    .SelfStart()
                                    .Pad(new Edges(2f, 1f, 2f, 1f))
                                    .Radius(ForgeMetrics.RadiusSm)
                                    .HoverFill(p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .ItemsCenter();
                                if (callbacks.OnToggleQuestionOptions is not null)
                                {
                                    optionsToggle.OnClick(callbacks.OnToggleQuestionOptions(rowIndex, q));
                                }

                                using (optionsToggle)
                                {
                                    ui.Text(Loc.Instance["questions.receipt.options"])
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextSecondary);
                                }

                                if (optionsOpen)
                                {
                                    for (var oi = 0; oi < pq.Options.Count; oi++)
                                    {
                                        var option = pq.Options[oi];
                                        var chosen = prompt.SingleSelections.Length > q && prompt.SingleSelections[q] == oi ||
                                                     prompt.MultiSelections.Length > q && prompt.MultiSelections[q].Contains(oi);
                                        using (ui.Row(id: oi)
                                            .FillWidth()
                                            .Pad(new Edges(6f, 4f, 6f, 4f))
                                            .Gap(6f)
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(chosen ? p.BrandTint : p.SurfaceSubtle)
                                            .Border(1f, chosen ? p.BrandInteractive : p.Border)
                                            .ItemsCenter())
                                        {
                                            if (chosen)
                                            {
                                                ui.Icon(ForgeIcons.Check).Size(12f).TextColor(p.BrandAction).Decorative();
                                            }
                                            else
                                            {
                                                ui.Box().Size(12f);
                                            }

                                            using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                                            {
                                                ui.Text(ForgeQuestionPrompt.DisplayLabel(option.Label))
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .UiBold(chosen)
                                                    .TextColor(p.TextPrimary)
                                                    .Wrap();
                                                if (!string.IsNullOrEmpty(option.Description))
                                                {
                                                    ui.Text(option.Description)
                                                        .FontSize(ForgeMetrics.FontSizeXs)
                                                        .TextColor(p.TextSecondary)
                                                        .Wrap();
                                                }
                                            }
                                        }
                                    }

                                    var ownAnswer = q < prompt.ReceiptOwnAnswer.Length ? prompt.ReceiptOwnAnswer[q] : string.Empty;
                                    var showOwnOption = !string.IsNullOrEmpty(ownAnswer) &&
                                        (pq.MultiSelect
                                            ? q < prompt.IncludeOwnAnswer.Length && prompt.IncludeOwnAnswer[q]
                                            : q < prompt.SingleSelections.Length && prompt.SingleSelections[q] < 0);
                                    if (showOwnOption)
                                    {
                                        using (ui.Row(id: pq.Options.Count)
                                            .FillWidth()
                                            .Pad(new Edges(6f, 4f, 6f, 4f))
                                            .Gap(6f)
                                            .Radius(ForgeMetrics.RadiusSm)
                                            .Fill(p.BrandTint)
                                            .Border(1f, p.BrandInteractive)
                                            .ItemsCenter())
                                        {
                                            ui.Icon(ForgeIcons.Check).Size(12f).TextColor(p.BrandAction).Decorative();
                                            ui.Text(ownAnswer)
                                                .FontSize(ForgeMetrics.FontSizeXs)
                                                .TextColor(p.TextPrimary)
                                                .Wrap()
                                                .Grow()
                                                .MinWidth(0f);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private static (ColorF Bg, ColorF Fg) ResolveDiffLineColors(ForgePalette p, string line)
    {
        if (line.Length > 0)
        {
            if (line[0] == '+' && (line.Length < 3 || line[1] != '+' || line[2] != '+'))
            {
                return (p.DiffAdd, p.StatusSuccess);
            }

            if (line[0] == '-' && (line.Length < 3 || line[1] != '-' || line[2] != '-'))
            {
                return (p.DiffRemove, p.StatusError);
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                return (p.DiffHunk, p.BrandAction);
            }
        }

        return (ColorF.Transparent, p.TextPrimary);
    }

    private static ColorF BlendColor(ColorF from, ColorF to, float amount) => new(
        from.R + ((to.R - from.R) * amount),
        from.G + ((to.G - from.G) * amount),
        from.B + ((to.B - from.B) * amount),
        from.A + ((to.A - from.A) * amount));

    private static ColorF AdjustSegmentHoverFill(ColorF fill, bool isDark)
    {
        // Subtly deepen segment tint on hover: darken in light mode, brighten slightly in dark mode.
        var factor = isDark ? 1.18f : 0.90f;
        var alpha = isDark ? MathF.Min(1f, fill.A * 1.15f) : fill.A;
        return new ColorF(
            Math.Clamp(fill.R * factor, 0f, 1f),
            Math.Clamp(fill.G * factor, 0f, 1f),
            Math.Clamp(fill.B * factor, 0f, 1f),
            alpha);
    }
}
