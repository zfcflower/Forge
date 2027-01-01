using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Providers;
using Forge.Core.Storage;

namespace Forge.App.Models;

internal enum ForgeTranscriptRefreshKind : byte
{
    None,
    KeepBoundary,
    Stage,
    Question,
    BackgroundJob,
    Narration,
    TurnMeta,
    UserMessage,
    TurnFootnote,
    Divider,
    Compaction,
    Approval,
    ShellFinished,
    LocationChanged,
    NoticePair,
    RateLimitWaiting,
    RateLimitRetrying,
    Interjected,
    SteeredNotice,
    FollowUpNotice,
    StageFixture,
}

internal sealed record ForgeTurnMetaRefresh(
    bool SubAgent,
    int Round,
    TimeSpan? Gap,
    string TimeText,
    int StepCount,
    int StageCount,
    int ToolCount,
    double ElapsedTotal);

internal sealed record ForgeLiveTurnMetaRefresh(
    bool IsSubAgent,
    int TurnNumber,
    TimeSpan? Gap,
    string TimeText,
    DateTimeOffset StartedAt,
    Func<(DateTimeOffset? EndedAt, int Steps, int Stages, int Tools)> Snapshot,
    ForgeTranscriptItem? UserRow);

internal sealed record ForgeUserMessageRefresh(bool SubAgent, int Round, TimeSpan? Gap);

internal sealed record ForgeFootnoteRefresh(string? Error, int RetryCount, long RetryWaitMs, string Fallback, bool WrapFailure = false);

internal sealed record ForgeDividerRefresh(
    ForgeTurnStatus Status,
    TokenUsage? Usage,
    TimeSpan StreamElapsed,
    string? Error,
    int? Input,
    int? Output,
    int? CacheRead,
    int? CacheWrite,
    int? CacheWrite1h,
    string? CostText);

internal sealed record ForgeCompactionRefresh(TokenUsage? Usage, string? RawError, string Summary);

internal sealed record ForgeApprovalRefresh(string TitleKey, string? NoteKey, string? SideEffectKey, string ScopeFallback);

internal sealed record ForgePairTextRefresh(string First, string Second);

internal sealed record ForgeRateLimitWaitRefresh(string ProviderId, string Seconds);

internal sealed record ForgeRateLimitRetryRefresh(string ProviderId, string Attempt, string Total, string DelaySeconds, RetryReason Reason);

internal sealed record ForgeInterjectedRefresh(string Shown, string[] AttachmentNames);

internal sealed record ForgeStageFixtureRefresh(int StageIndex, string Name, int Steps, int Tools, double Elapsed);

/// <summary>
/// Resolves transcript texts from the shipped string tables. Creation and a runtime language switch call the same
/// builders, so a stored row (divider, footnote, stage header, compaction, notice) keeps the exact legacy wording in
/// whichever language is on screen now.
/// </summary>
internal static class ForgeTranscriptLocalization
{
    public static void RefreshRow(ForgeTranscriptItem item)
    {
        switch (item.RefreshKind)
        {
            case ForgeTranscriptRefreshKind.None:
                return;
            case ForgeTranscriptRefreshKind.KeepBoundary:
                item.Text = KeepBoundary;
                return;
            case ForgeTranscriptRefreshKind.Stage:
                RefreshStage(item);
                return;
            case ForgeTranscriptRefreshKind.Question:
                if (item.Question is { } q)
                {
                    item.QuestionAnswerSummary = q.AnswerSummary;
                }
                return;
            case ForgeTranscriptRefreshKind.BackgroundJob:
                if (item.BackgroundJob is { } job)
                {
                    item.BackgroundJobStatus = BackgroundJobStatusText(job);
                }
                return;
            case ForgeTranscriptRefreshKind.Narration:
                if (item.RefreshState is TimeSpan offset)
                {
                    item.NarrationBadge = offset > TimeSpan.Zero ? NarrationBadge(offset) : NarrationText;
                }
                return;
            case ForgeTranscriptRefreshKind.TurnMeta:
                if (item.RefreshState is ForgeTurnMetaRefresh meta)
                {
                    var currentRound = !meta.SubAgent && meta.Round > 0 ? RoundLabel(meta.Round) : string.Empty;
                    var currentGap = meta.Gap is { } g && g > TimeSpan.Zero ? GapLabel(g) : string.Empty;
                    item.TurnStatusBadge = TurnBadge(item.TurnStatus);
                    item.TurnHeaderMeta = TurnMetaText(currentRound, currentGap, meta.TimeText, meta.StepCount, meta.StageCount, meta.ToolCount, meta.ElapsedTotal);
                }
                else if (item.RefreshState is ForgeLiveTurnMetaRefresh liveMeta)
                {
                    var currentRound = !liveMeta.IsSubAgent && liveMeta.TurnNumber > 0 ? RoundLabel(liveMeta.TurnNumber) : string.Empty;
                    var currentGap = liveMeta.Gap is { } g ? GapLabel(g) : string.Empty;
                    if (liveMeta.UserRow is { } user)
                    {
                        user.RoundLabel = currentRound;
                        user.GapLabel = currentGap;
                    }

                    var snap = liveMeta.Snapshot();
                    var elapsed = Math.Max(0.0, ((snap.EndedAt ?? DateTimeOffset.UtcNow) - liveMeta.StartedAt).TotalSeconds);
                    item.RoundLabel = currentRound;
                    item.GapLabel = currentGap;
                    item.TurnHeaderMeta = TurnMetaText(currentRound, currentGap, liveMeta.TimeText, snap.Steps, snap.Stages, snap.Tools, elapsed);
                    item.TurnStatusBadge = TurnBadge(item.TurnStatus);
                }
                return;
            case ForgeTranscriptRefreshKind.UserMessage:
                if (item.RefreshState is ForgeUserMessageRefresh userState)
                {
                    item.AuthorLabel = UserAuthor;
                    item.RoundLabel = !userState.SubAgent && userState.Round > 0 ? RoundLabel(userState.Round) : string.Empty;
                    item.GapLabel = userState.Gap is { } g && g > TimeSpan.Zero ? GapLabel(g) : string.Empty;
                }
                return;
            case ForgeTranscriptRefreshKind.TurnFootnote:
                if (item.RefreshState is ForgeFootnoteRefresh footnote)
                {
                    var text = item.TurnStatus switch
                    {
                        ForgeTurnStatus.Failed when !string.IsNullOrWhiteSpace(footnote.Error) =>
                            footnote.WrapFailure || footnote.RetryCount > 0
                                ? FailureFootnote(footnote.Error!, footnote.RetryCount, footnote.RetryWaitMs)
                                : footnote.Error!,
                        ForgeTurnStatus.Failed => SessionStrings.TurnFailedUnknown,
                        ForgeTurnStatus.Stopped => SessionStrings.TurnStatusStopped,
                        ForgeTurnStatus.Limit => SessionStrings.TurnLimitReached,
                        _ => footnote.Fallback,
                    };
                    item.TurnFootnoteText = text;
                    item.Text = text;
                }
                return;
            case ForgeTranscriptRefreshKind.Divider:
                if (item.RefreshState is ForgeDividerRefresh div)
                {
                    ApplyDivider(item, div);
                }
                return;
            case ForgeTranscriptRefreshKind.Compaction:
                var kind = item.CompactionKind;
                item.CompactionTitle = CompactionTitle(kind);
                if (item.RefreshState is ForgeCompactionRefresh comp)
                {
                    item.CompactionUsageText = comp.Usage is { } u && (u.InputTokens > 0 || u.OutputTokens > 0)
                        ? CompactionUsage(u.InputTokens, u.OutputTokens)
                        : string.Empty;
                    if (kind is ForgeCompactionKind.Failed or ForgeCompactionKind.Interrupted)
                    {
                        var err = (comp.RawError ?? string.Empty).Trim();
                        if (kind == ForgeCompactionKind.Interrupted && err.Length == 0)
                        {
                            err = CompactionStrings.CompactionManualInterrupted;
                        }

                        item.CompactionError = err;
                        item.Text = err;
                    }
                    else
                    {
                        item.CompactionError = string.Empty;
                        item.Text = comp.Summary;
                    }
                }
                return;
            case ForgeTranscriptRefreshKind.Approval:
                if (item.RefreshState is ForgeApprovalRefresh approval)
                {
                    item.ApprovalTitle = Loc.Instance[approval.TitleKey];
                    item.ApprovalNote = approval.NoteKey is null ? string.Empty : Loc.Instance[approval.NoteKey];
                    item.ApprovalSideEffectText = approval.SideEffectKey is not null
                        ? Loc.Instance[approval.SideEffectKey]
                        : approval.ScopeFallback;
                    if (item.ApprovalState == ForgeApprovalState.Pending)
                    {
                        var waitedMinutes = (int)Math.Max(0.0, (DateTimeOffset.UtcNow - item.ApprovalCreatedAt).TotalMinutes);
                        item.ApprovalWaitingText = waitedMinutes > 0
                            ? ExtensionsStrings.ExtensionsToolWaiting(waitedMinutes)
                            : string.Empty;
                    }
                }
                return;
            case ForgeTranscriptRefreshKind.ShellFinished:
                if (item.RefreshState is ForgePairTextRefresh shell)
                {
                    item.Text = SessionStrings.SessionShellFinished(shell.First, shell.Second);
                }
                return;
            case ForgeTranscriptRefreshKind.LocationChanged:
                if (item.RefreshState is string dir)
                {
                    item.Text = SessionStrings.SessionWorkingDirectoryChanged(dir);
                }
                return;
            case ForgeTranscriptRefreshKind.NoticePair:
                if (item.RefreshState is ForgePairTextRefresh pair)
                {
                    item.Text = pair.First + "\n" + pair.Second;
                }
                return;
            case ForgeTranscriptRefreshKind.RateLimitWaiting:
                if (item.RefreshState is ForgeRateLimitWaitRefresh wait)
                {
                    item.Text = RateLimitStrings.RateLimitWaiting(wait.ProviderId, wait.Seconds);
                }
                return;
            case ForgeTranscriptRefreshKind.RateLimitRetrying:
                if (item.RefreshState is ForgeRateLimitRetryRefresh retry)
                {
                    item.Text = RateLimitStrings.RateLimitRetrying(retry.ProviderId, retry.Attempt, retry.Total, retry.DelaySeconds, RetryReasonText(retry.Reason));
                }
                return;
            case ForgeTranscriptRefreshKind.Interjected:
                if (item.RefreshState is ForgeInterjectedRefresh interjected)
                {
                    item.Text = InterjectedNotice(interjected.Shown, interjected.AttachmentNames);
                }
                return;
            case ForgeTranscriptRefreshKind.SteeredNotice:
                if (item.RefreshState is string steered)
                {
                    item.Text = SessionStrings.TurnSteeredNotice(steered);
                }
                return;
            case ForgeTranscriptRefreshKind.FollowUpNotice:
                if (item.RefreshState is string followUp)
                {
                    item.Text = SessionStrings.TurnFollowUpNotice(followUp);
                }
                return;
            case ForgeTranscriptRefreshKind.StageFixture:
                if (item.RefreshState is ForgeStageFixtureRefresh fx)
                {
                    item.TurnStatusBadge = TurnBadge(item.TurnStatus);
                    item.StepSummaryText = StageHeaderText(fx.StageIndex, fx.Name, fx.Steps, fx.Tools, fx.Elapsed);
                }
                return;
        }
    }

    public static string BackgroundJobStatusText(ForgeBackgroundJobItem job) => job.State switch
    {
        BackgroundJobState.Running => Loc.Instance["subagent.running"],
        BackgroundJobState.Completed => Loc.Instance["subagent.completed"],
        BackgroundJobState.Error => Loc.Instance["subagent.failed"],
        BackgroundJobState.Cancelled => Loc.Instance["questions.transcript.cancelled"],
        _ => string.Empty,
    };

    public static string RetryReasonText(RetryReason reason) => reason switch
    {
        RetryReason.Overloaded => Loc.Instance["rateLimit.reason.overloaded"],
        RetryReason.RateLimited => Loc.Instance["rateLimit.reason.rateLimited"],
        RetryReason.Server => Loc.Instance["rateLimit.reason.server"],
        RetryReason.Transport => Loc.Instance["rateLimit.reason.transport"],
        _ => reason.ToString(),
    };
    public static string None => TextFormat.None;

    public static string ThinkingName => TimelineStrings.TimelineNameThinking;
    public static string ReasoningTitle => TurnStrings.TurnReasoning;
    public static string WorkingText => SessionStrings.TurnWorking;
    public static string NarrationText => TurnStrings.TurnNarration;
    public static string UserAuthor => SessionStrings.SessionMessageAuthorUser;
    public static string ToolTitle => TimelineStrings.TimelineNameTool;
    public static string RecordedStep => TurnStrings.TurnStepRecorded;
    public static string KeepBoundary => CompactionStrings.CompactionKeepBoundary;

    public static string InterjectedNotice(string shown, IReadOnlyList<string> attachmentNames)
    {
        if (attachmentNames.Count == 0)
        {
            return SessionStrings.SessionComposerInterjectedNotice(shown);
        }

        var joined = string.Join(SessionStrings.SessionComposerAttachmentSeparator, attachmentNames);
        return string.IsNullOrWhiteSpace(shown)
            ? SessionStrings.SessionComposerInterjectedAttachments(attachmentNames.Count, joined)
            : SessionStrings.SessionComposerInterjectedTextAttachments(attachmentNames.Count, shown);
    }

    public static string[] ContentAttachmentNames(IReadOnlyList<ContentBlock> attachments)
    {
        if (attachments.Count == 0)
        {
            return [];
        }

        var names = new string[attachments.Count];
        for (var i = 0; i < attachments.Count; i++)
        {
            names[i] = attachments[i] switch
            {
                FileBlock file => string.IsNullOrWhiteSpace(file.Name) ? file.MediaType : file.Name,
                TextBlock block when TextAttachment.TryParse(block.Text, out var name, out _) => name,
                _ => SessionStrings.SessionComposerAttachmentImage,
            };
        }

        return names;
    }

    public static string TurnHeaderLine(string model, string elapsed, bool running) =>
        model + " · " + (running
            ? SessionStrings.TurnHeaderRunning(elapsed)
            : SessionStrings.TurnHeaderElapsed(elapsed));

    public static string TurnStatusText(ForgeTurnStatus status) => status switch
    {
        ForgeTurnStatus.Failed => SessionStrings.TurnStatusFailed,
        ForgeTurnStatus.Stopped => SessionStrings.TurnStatusStopped,
        ForgeTurnStatus.Limit => SessionStrings.TurnStatusLimit,
        _ => SessionStrings.TurnStatusCompleted,
    };

    public static string TurnBadge(ForgeTurnStatus status) => status switch
    {
        ForgeTurnStatus.Failed => TurnStrings.TurnFailedPill,
        ForgeTurnStatus.Stopped => TurnStrings.TurnStoppedPill,
        ForgeTurnStatus.Limit => TurnStrings.TurnLimitPill,
        ForgeTurnStatus.Running => TurnStrings.TurnRunningPill,
        _ => TurnStrings.TurnDonePill,
    };

    public static string Footnote(ForgeTurnStatus status, string? error = null)
    {
        if (!string.IsNullOrWhiteSpace(error) && status == ForgeTurnStatus.Failed)
        {
            return SessionStrings.TurnFailed(error);
        }

        return status switch
        {
            ForgeTurnStatus.Failed => SessionStrings.TurnFailedUnknown,
            ForgeTurnStatus.Stopped => SessionStrings.TurnStatusStopped,
            ForgeTurnStatus.Limit => SessionStrings.TurnLimitReached,
            _ => string.Empty,
        };
    }

    public static string FailureFootnote(string error, int retries, long waitMs) => retries <= 0
        ? SessionStrings.TurnFailed(error)
        : SessionStrings.TurnFailedRetried(
            error,
            retries.ToString(CultureInfo.InvariantCulture),
            Math.Round(waitMs / 1000.0).ToString("0", CultureInfo.InvariantCulture));

    public static string RoundLabel(int round) => SessionStrings.TurnUserRound(TextFormat.Number(round));

    public static string GapLabel(TimeSpan gap) => SessionStrings.TurnUserGap(TextFormat.Elapsed(gap));

    public static string NarrationBadge(TimeSpan offset) =>
        offset > TimeSpan.Zero
            ? TurnStrings.TurnNarration + " · +" + FormatDuration(offset.TotalSeconds)
            : TurnStrings.TurnNarration;

    public static string FormatDuration(double seconds)
    {
        if (seconds < 0.0 || double.IsNaN(seconds))
        {
            seconds = 0.0;
        }

        return TextFormat.Duration(TimeSpan.FromSeconds(seconds));
    }

    public static string TurnMetaText(
        string? roundLabel,
        string? gapLabel,
        string startTimeText,
        int totalSteps,
        int stageCount,
        int totalTools,
        double totalElapsedSec)
    {
        var sb = new StringBuilder(96);
        AppendPart(sb, roundLabel);
        AppendPart(sb, gapLabel);
        AppendPart(sb, startTimeText);
        if (sb.Length > 0)
        {
            sb.Append(" · ");
        }

        sb.Append(TurnStrings.TurnSteps(TextFormat.Number(totalSteps)));
        sb.Append(" · ").Append(TurnStrings.TurnStages(TextFormat.Number(stageCount)));
        sb.Append(" · ").Append(TurnStrings.TurnTools(TextFormat.Number(totalTools)));
        sb.Append(" · ").Append(totalElapsedSec >= 0.05 ? FormatDuration(totalElapsedSec) : None);
        return sb.ToString();
    }

    public static string TurnHeaderText(
        int turnNumber,
        string startTimeText,
        double totalElapsedSec,
        int totalSteps,
        int stageCount,
        int totalTools) =>
        TurnMetaText(
            turnNumber > 0 ? RoundLabel(turnNumber) : null,
            null,
            startTimeText,
            totalSteps,
            stageCount,
            totalTools,
            totalElapsedSec);

    public static string StageHeaderText(
        int stageIndex,
        string? stageName,
        int stepCount,
        int toolCount,
        double stageElapsedSec)
    {
        var sb = new StringBuilder(80);
        sb.Append(TurnStrings.TurnStage(TextFormat.Number(Math.Max(1, stageIndex))));
        if (!string.IsNullOrEmpty(stageName))
        {
            sb.Append(" · ").Append(stageName);
        }

        sb.Append(" · ").Append(TurnStrings.TurnSteps(TextFormat.Number(stepCount)));
        sb.Append(" · ").Append(TurnStrings.TurnTools(TextFormat.Number(toolCount)));
        sb.Append(" · ").Append(FormatDuration(stageElapsedSec));

        return sb.ToString();
    }

    public static string DominantStageName(IReadOnlyList<ForgeStepItem> steps)
    {
        string? dominant = null;
        var maxCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Family == ForgeStepFamily.Thinking)
            {
                continue;
            }

            var name = steps[i].Title;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var count = 0;
            for (var j = 0; j < steps.Count; j++)
            {
                if (steps[j].Family != ForgeStepFamily.Thinking &&
                    string.Equals(steps[j].Title, name, StringComparison.Ordinal))
                {
                    count++;
                }
            }

            if (count > maxCount)
            {
                maxCount = count;
                dominant = name;
            }
        }

        return dominant ?? ThinkingName;
    }

    public static string LiveStatusText(ForgeTranscriptLiveStatus status, string target, double elapsedSeconds) => status switch
    {
        ForgeTranscriptLiveStatus.Working => WorkingText,
        ForgeTranscriptLiveStatus.WaitingApproval => TurnStrings.TurnWaitingApproval(target),
        ForgeTranscriptLiveStatus.Running => TurnStrings.TurnRunning(target, FormatDuration(elapsedSeconds)),
        _ => string.Empty,
    };

    public static void RefreshStage(ForgeTranscriptItem item)
    {
        if (item.Steps is not { } steps)
        {
            return;
        }

        var toolCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.Family != ForgeStepFamily.Thinking)
            {
                toolCount++;
            }

            if (step.Family == ForgeStepFamily.Thinking)
            {
                step.Title = ReasoningTitle;
            }

            switch (step.TextState)
            {
                case ForgeStepTextState.Thinking:
                    step.DurationText = ThinkingName;
                    break;
                case ForgeStepTextState.Recorded:
                    step.DurationText = RecordedStep;
                    break;
                case ForgeStepTextState.Failed:
                    step.DurationText = SessionStrings.TurnStatusFailed;
                    break;
                case ForgeStepTextState.Completed:
                    step.DurationText = SessionStrings.TurnStatusCompleted;
                    break;
                case ForgeStepTextState.Running:
                    step.DurationText = SessionStrings.SubagentRunning;
                    break;
                case ForgeStepTextState.AwaitingApproval:
                    step.DurationText = TurnStrings.TurnAwaitingApproval;
                    break;
            }
        }

        item.StepSummaryText = StageHeaderText(
            Math.Max(1, item.StageIndex),
            DominantStageName(steps),
            steps.Count,
            toolCount,
            item.StageElapsedSeconds);
        item.LiveStatusText = LiveStatusText(item.LiveStatus, item.LiveStatusTarget, item.LiveStatusElapsedSeconds);

        if (item.Segments is List<ForgeDurationSegment> segments)
        {
            // A segment names the step it draws: the bar carries the steps that own a segment, so a segment's position
            // says nothing about which step it belongs to.
            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                var stepIndex = segment.StepIndex;
                if ((uint)stepIndex >= (uint)steps.Count)
                {
                    continue;
                }

                var step = steps[stepIndex];
                var durationMs = segment.DurationMs > 0 ? segment.DurationMs : step.DurationMs;
                segments[i] = segment with
                {
                    Label = step.Family == ForgeStepFamily.Thinking ? ThinkingName : segment.Label,
                    HoverPreview = StepTooltip(step, stepIndex + 1, durationMs),
                };
            }
        }

        // The bar blocks are named from this row's stage, round and segment labels, so a language switch has to drop
        // those names with the segments they were built from.
        item.CachedBarLabels = null;
    }

    public static string StepState(ForgeStepItem step) => step.IsDenied
        ? TimelineStrings.TimelineStateWarning
        : step.HasError
            ? TurnStrings.TurnFailedPill
            : step.IsCompleted
                ? TurnStrings.TurnDonePill
                : TurnStrings.TurnRunningPill;

    public static string StepTooltip(ForgeStepItem step, int index, double durationMs)
    {
        var sb = new StringBuilder(96);
        sb.Append('#').Append(index.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(step.Title).Append(" · ")
            .Append(FormatDuration(durationMs / 1000.0)).Append(" · ")
            .Append(StepState(step));
        if (!string.IsNullOrEmpty(step.TargetSummary))
        {
            sb.Append('\n').Append(step.TargetSummary);
        }

        return sb.ToString();
    }

    public static string DividerLine(ForgeTurnStatus status, int? input, int? output, double? outputPerSecond)
    {
        var inputText = TextFormat.Number(input is { } inValue ? (long)inValue : null);
        var outputText = TextFormat.Number(output is { } outValue ? (long)outValue : null);
        if (status != ForgeTurnStatus.Completed)
        {
            return SessionStrings.TurnDividerFailed(TurnStatusText(status), inputText, outputText);
        }

        var rate = outputPerSecond is { } known ? FormatRate(known) : None;
        return SessionStrings.TurnDivider(inputText, outputText, rate);
    }

    public static void ApplyDivider(ForgeTranscriptItem item, ForgeDividerRefresh div)
    {
        double? rate = div.Status == ForgeTurnStatus.Completed &&
                       div.Usage is { OutputTokens: > 0 } measured &&
                       div.StreamElapsed > TimeSpan.Zero
            ? measured.OutputTokens / div.StreamElapsed.TotalSeconds
            : null;
        var line = DividerLine(div.Status, div.Input, div.Output, rate);
        var hit = div.Usage is { } usage ? CacheHitRate(usage) : null;
        item.DividerLine = line;
        item.Text = line;
        item.DividerTooltip = DividerTooltip(
            div.Status,
            div.Error,
            div.Input,
            div.Output,
            div.CostText,
            div.CacheRead,
            div.CacheWrite,
            div.CacheWrite1h,
            hit);
        item.DividerSpendText = DividerSpend(div.Usage, div.CostText);
    }

    public static string DividerTooltip(
        ForgeTurnStatus status,
        string? error,
        int? input,
        int? output,
        string? costText,
        int? cacheRead,
        int? cacheWrite,
        int? cacheWrite1h,
        string? cacheHitRate)
    {
        var statusText = TurnStatusText(status);
        var state = string.IsNullOrEmpty(error) ? statusText : statusText + " · " + error;
        return string.Join(
            '\n',
            SessionStrings.TurnDividerTipState(state),
            SessionStrings.TurnDividerTipUsage(NumberOrNone(input), NumberOrNone(output), string.IsNullOrEmpty(costText) ? None : costText),
            SessionStrings.TurnDividerTipCacheRead(NumberOrNone(cacheRead), cacheHitRate ?? None),
            SessionStrings.TurnDividerTipCacheWrite(NumberOrNone(cacheWrite), NumberOrNone(cacheWrite1h)));
    }

    public static string DividerSpend(TokenUsage? usage, string? costText)
    {
        if (usage is not { } u)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(48);
        if (!string.IsNullOrEmpty(costText))
        {
            sb.Append(" · ").Append(costText);
        }

        sb.Append(" · ").Append(InstrumentsStrings.SessionStripUsageCacheRead(TextFormat.Number(u.CacheReadTokens)));
        sb.Append(" · ").Append(InstrumentsStrings.SessionStripUsageCache(CacheHitRate(u)));
        return sb.ToString();
    }

    public static string FormatRate(double rate) =>
        (rate >= 100
            ? rate.ToString("0", CultureInfo.InvariantCulture)
            : rate.ToString("0.#", CultureInfo.InvariantCulture)) + " tok/s";

    public static string CacheHitRate(TokenUsage usage) =>
        (SessionUsageMath.CacheHitRatio(usage) * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    public static string NumberOrNone(int? value) => TextFormat.Number(value is { } n ? (long)n : null);

    public static string CompactionTitle(ForgeCompactionKind kind) => kind switch
    {
        ForgeCompactionKind.Divider => CompactionStrings.CompactionMarkerTitle,
        ForgeCompactionKind.Superseded => CompactionStrings.CompactionRowSuperseded,
        ForgeCompactionKind.Failed => CompactionStrings.CompactionRowFailed,
        ForgeCompactionKind.Interrupted => CompactionStrings.CompactionRowInterrupted,
        _ => CompactionStrings.CompactionRowTitle,
    };

    public static string CompactionUsage(int input, int output) =>
        CompactionStrings.CompactionRowUsage(FormatCompactTokens(input), FormatCompactTokens(output));

    public static string FormatCompactTokens(int tokens)
    {
        if (tokens >= 1_000_000)
        {
            return (tokens / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
        }

        if (tokens >= 1_000)
        {
            return (tokens / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
        }

        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    private static void AppendPart(StringBuilder sb, string? part)
    {
        if (string.IsNullOrEmpty(part))
        {
            return;
        }

        if (sb.Length > 0)
        {
            sb.Append(" · ");
        }

        sb.Append(part);
    }
}
