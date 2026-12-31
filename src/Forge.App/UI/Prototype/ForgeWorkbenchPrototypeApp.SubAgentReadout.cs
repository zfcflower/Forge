using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Providers;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private ForgeLiveSubAgent? _subAgentUsagePopup;

    private void SeedSubAgentCacheTtl(ForgeLiveSubAgent sub)
    {
        if (string.Equals(sub.CacheTtl, string.Empty, StringComparison.Ordinal))
        {
            sub.CacheTtl = null;
        }

        if (!string.IsNullOrEmpty(sub.CacheTtl))
        {
            return;
        }

        var configured = FindConfiguredModel(sub.ProviderId, sub.Model);
        if (configured?.PromptCacheTtl is { Length: > 0 } ttl)
        {
            sub.CacheTtl = ttl.Trim();
        }
    }

    private static int? GetSubAgentCompactionWindow(ModelMetadata metadata, ForgeConfiguredModel? configured)
    {
        var input = metadata.InputLimit is > 0 ? metadata.InputLimit : null;
        var context = metadata.ContextWindow is > 0
            ? metadata.ContextWindow
            : configured is { ContextWindowTokens: > 0 } ? configured.ContextWindowTokens : null;
        return input is { } limit && context is { } window ? Math.Min(limit, window) : input ?? context;
    }

    private void RefreshSubAgentReadout(ForgeLiveSubAgent sub)
    {
        var now = DateTimeOffset.UtcNow;
        var usage = sub.Usage;
        var hit = (SessionUsageMath.CacheHitRatio(usage) * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        sub.UsageChipLabel = InstrumentsStrings.SessionStripUsageTokens(
                                 ForgeUsageFormatter.Scale(usage.InputTokens),
                                 ForgeUsageFormatter.Scale(usage.OutputTokens)) +
                             " · " + InstrumentsStrings.SessionStripUsageCache(hit);

        var cacheTtl = sub.CacheTtl;
        if (string.IsNullOrWhiteSpace(cacheTtl))
        {
            sub.CacheTtlLabel = string.Empty;
            sub.CacheTtlTooltip = string.Empty;
        }
        else
        {
            sub.CacheTtlLabel = InstrumentsStrings.SessionStripCacheTtl(cacheTtl);
            sub.CacheTtlTooltip = InstrumentsStrings.SessionStripCacheTtlTooltip(cacheTtl);
        }

        var configured = FindConfiguredModel(sub.ProviderId, sub.Model);
        var metadata = _backend?.GetModelMetadata(configured) ?? ModelMetadata.Unknown;
        var modelWindow = GetSubAgentCompactionWindow(metadata, configured);
        var cost = SessionUsageMath.Cost(usage, metadata.Pricing);
        var usable = sub.UsableTokens is > 0 ? sub.UsableTokens : modelWindow;
        sub.UsageTooltip = BuildComposerUsageTooltip(usage, metadata, cost, usable);
        int? trigger;
        if (sub.TriggerTokens is > 0)
        {
            trigger = sub.TriggerTokens;
        }
        else if (usable is > 0)
        {
            var ceiling = CompactionPolicy.Ceiling(usable.Value, _composerCompactionBuffer);
            trigger = double.IsFinite(ceiling) ? (int)Math.Floor(ceiling) : null;
        }
        else
        {
            trigger = null;
        }

        sub.HasContextMeasure = sub.ContextTokens > 0;
        if (!sub.HasContextMeasure)
        {
            sub.ContextRatio = 0f;
            sub.ContextLabel = UsageStrings.UsageSummaryUnknown;
            sub.ContextTooltip = InstrumentsStrings.SessionStripContextTooltipPending;
            sub.ContextLevel = ForgeContextLevel.Normal;
        }
        else
        {
            var used = sub.ContextTokens;
            var ratio = usable is { } limit ? Math.Clamp((double)used / limit, 0, 1) : (double?)null;
            sub.ContextRatio = (float)(ratio ?? 0);
            if (usable is { } denominator)
            {
                var pct = ((int)Math.Round(ratio!.Value * 100, 0, MidpointRounding.AwayFromZero))
                    .ToString(CultureInfo.InvariantCulture);
                sub.ContextLabel = InstrumentsStrings.SessionStripUsageContext(
                    ForgeUsageFormatter.Scale(used),
                    ForgeUsageFormatter.Scale(denominator),
                    pct);
                var triggerValue = trigger is > 0 ? trigger.Value : denominator;
                var triggerPct = ((int)Math.Round((double)triggerValue / denominator * 100, 0, MidpointRounding.AwayFromZero))
                    .ToString(CultureInfo.InvariantCulture);
                sub.ContextTooltip = InstrumentsStrings.SessionStripContextTooltip(
                    ForgeUsageFormatter.Scale(used),
                    ForgeUsageFormatter.Scale(denominator),
                    pct,
                    ForgeUsageFormatter.Scale(triggerValue),
                    triggerPct);
            }
            else
            {
                sub.ContextLabel = InstrumentsStrings.SessionStripContextTokens(ForgeUsageFormatter.Scale(used));
                sub.ContextTooltip = InstrumentsStrings.SessionStripContextTooltipUnknown(ForgeUsageFormatter.Scale(used));
            }

            sub.ContextLevel = ForgeUsageFormatter.LevelOf(used, usable, trigger);
        }

        sub.ContextGaugeTooltip = sub.ContextTooltip + "\n" + InstrumentsStrings.SessionStripContextAutoHint;

        // Account windows: the reading belongs to the provider that reported it; switching provider drops it.
        var providerId = sub.ProviderId ?? string.Empty;
        var hasQuota = sub.RateLimit is { } reading &&
                       (reading.HasWindows || reading.Throttle is not null) &&
                       string.Equals(sub.RateLimitProviderId, providerId, StringComparison.Ordinal);
        sub.HasQuota = hasQuota;
        if (hasQuota)
        {
            var limit = sub.RateLimit!;
            sub.QuotaLabel = FormatComposerQuotaLabel(limit, now);
            sub.QuotaTooltip = FormatComposerQuotaTooltip(limit, now);
            sub.IsQuotaRejected = limit.IsRejected;
            sub.IsQuotaWarning = !limit.IsRejected &&
                                 (limit.FiveHour == RateLimitStatus.AllowedWarning ||
                                  limit.Weekly == RateLimitStatus.AllowedWarning);
        }
        else
        {
            sub.QuotaLabel = string.Empty;
            sub.QuotaTooltip = string.Empty;
            sub.IsQuotaWarning = false;
            sub.IsQuotaRejected = false;
        }

        RebuildSubAgentUsageRows(sub, metadata, cost, usable);
        RefreshSubAgentRoundHeader(sub, now);
    }

    private static void RebuildSubAgentUsageRows(
        ForgeLiveSubAgent sub,
        ModelMetadata metadata,
        double? cost,
        int? window)
    {
        var rows = sub.UsageDetailRows;
        rows.Clear();
        var usage = sub.Usage;
        var historyTurns = sub.Metrics?.Count ?? 0;
        var liveTurns = sub.CompletedTurns;
        var totalTurns = historyTurns + liveTurns;
        var turnsText = historyTurns == 0
            ? TextFormat.Number(liveTurns)
            : liveTurns == 0
                ? TextFormat.Number(historyTurns)
                : UsageStrings.UsageSummaryTurnsValue(TextFormat.Number(historyTurns), TextFormat.Number(liveTurns));

        var historyDuration = TimeSpan.Zero;
        if (sub.Metrics is { Count: > 0 } metrics)
        {
            for (var i = 0; i < metrics.Count; i++)
            {
                var ended = metrics[i].EndedAt;
                var started = metrics[i].StartedAt;
                if (ended > started)
                {
                    historyDuration += ended - started;
                }
            }
        }

        var duration = historyDuration + sub.CompletedDuration;
        var hit = (SessionUsageMath.CacheHitRatio(usage) * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        var cacheWrite = usage.CacheWrite1hTokens > 0
            ? UsageStrings.UsageSummaryCacheWriteSplit(
                ForgeUsageFormatter.Scale(usage.CacheWriteTokens),
                ForgeUsageFormatter.Scale(usage.CacheWriteTokens - usage.CacheWrite1hTokens),
                ForgeUsageFormatter.Scale(usage.CacheWrite1hTokens))
            : ForgeUsageFormatter.Scale(usage.CacheWriteTokens);
        var average = totalTurns > 0 ? ForgeUsageFormatter.Scale(usage.InputTokens / totalTurns) : UsageStrings.UsageSummaryUnknown;
        var averageOutput = totalTurns > 0 ? ForgeUsageFormatter.Scale(usage.OutputTokens / totalTurns) : UsageStrings.UsageSummaryUnknown;
        var averageCost = cost is { } totalCost && totalTurns > 0
            ? ForgeUsageFormatter.Price(totalCost / totalTurns)
            : UsageStrings.UsageSummaryUnknown;

        rows.Add(new ForgeComposerOption("use_total", Loc.Instance["usage.summary.input"], ForgeUsageFormatter.Scale(usage.InputTokens)));
        rows.Add(new ForgeComposerOption("use_out", Loc.Instance["usage.summary.output"], ForgeUsageFormatter.Scale(usage.OutputTokens)));
        rows.Add(new ForgeComposerOption("use_rc", Loc.Instance["usage.summary.cacheRead"], ForgeUsageFormatter.Scale(usage.CacheReadTokens)));
        rows.Add(new ForgeComposerOption("use_cw", Loc.Instance["usage.summary.cacheWrite"], cacheWrite));
        rows.Add(new ForgeComposerOption("use_hit", Loc.Instance["usage.summary.cacheHit"], hit));
        rows.Add(new ForgeComposerOption("use_cost", Loc.Instance["usage.summary.cost"], cost is { } c ? ForgeUsageFormatter.Price(c) : UsageStrings.UsageSummaryUnknown));
        rows.Add(new ForgeComposerOption("use_window", Loc.Instance["usage.summary.window"], window is { } w ? ForgeUsageFormatter.Scale(w) : UsageStrings.UsageSummaryUnknown));
        rows.Add(new ForgeComposerOption("use_turns", Loc.Instance["usage.summary.turns"], turnsText));
        rows.Add(new ForgeComposerOption(
            "use_duration",
            Loc.Instance["usage.summary.duration"],
            duration > TimeSpan.Zero ? ForgeUsageFormatter.FormatElapsed(duration) : UsageStrings.UsageSummaryUnknown));
        rows.Add(new ForgeComposerOption("use_avg_in", Loc.Instance["usage.summary.avgInput"], average));
        rows.Add(new ForgeComposerOption("use_avg_out", Loc.Instance["usage.summary.avgOutput"], averageOutput));
        rows.Add(new ForgeComposerOption("use_avg_cost", Loc.Instance["usage.summary.avgCost"], averageCost));
        rows.Add(new ForgeComposerOption(
            "use_tool_output",
            Loc.Instance["usage.summary.toolOutput"],
            FormatSpillSummary(sub.SpillCount, sub.SpillBytes)));
    }

    private static void RefreshSubAgentRoundHeader(ForgeLiveSubAgent sub, DateTimeOffset now)
    {
        if ((sub.Turn ?? sub.LastTurn) is { } turn)
        {
            var modelLabel = ForgeTranscriptMapper.BuildModelLabel(
                sub.ProviderId,
                string.IsNullOrEmpty(sub.Model) ? null : sub.Model,
                sub.Thinking);
            if (string.IsNullOrEmpty(modelLabel))
            {
                modelLabel = ForgeTranscriptLocalization.None;
            }

            var elapsed = (turn.EndedAt ?? now) - turn.StartedAt;
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            var seconds = (int)Math.Floor(elapsed.TotalSeconds);
            var running = !turn.Finalized && sub.IsInFlight;
            if (seconds != sub.RoundHeaderSecond || running != sub.RoundHeaderRunning || string.IsNullOrEmpty(sub.RoundHeader))
            {
                sub.RoundHeaderSecond = seconds;
                sub.RoundHeaderRunning = running;
                sub.HasRoundHeader = true;
                var elapsedText = elapsed > TimeSpan.Zero ? ForgeUsageFormatter.FormatElapsed(elapsed) : ForgeTranscriptLocalization.None;
                sub.RoundHeader = ForgeTranscriptLocalization.TurnHeaderLine(modelLabel, elapsedText, running);
            }

            return;
        }

        if (sub.Metrics is { Count: > 0 } metrics)
        {
            var last = metrics[^1];
            var modelLabel = ForgeTranscriptMapper.BuildModelLabel(last.Provider, last.Model, last.Effort);
            if (string.IsNullOrEmpty(modelLabel))
            {
                modelLabel = ForgeTranscriptMapper.BuildModelLabel(sub.ProviderId, sub.Model, sub.Thinking);
            }

            if (string.IsNullOrEmpty(modelLabel))
            {
                modelLabel = ForgeTranscriptLocalization.None;
            }

            var elapsed = last.EndedAt > last.StartedAt ? last.EndedAt - last.StartedAt : TimeSpan.Zero;
            var elapsedText = elapsed > TimeSpan.Zero ? ForgeUsageFormatter.FormatElapsed(elapsed) : ForgeTranscriptLocalization.None;
            sub.HasRoundHeader = true;
            sub.RoundHeader = ForgeTranscriptLocalization.TurnHeaderLine(modelLabel, elapsedText, running: false);
            return;
        }

        if (!sub.HasRoundHeader && !string.IsNullOrEmpty(sub.Model))
        {
            var modelLabel = ForgeTranscriptMapper.BuildModelLabel(sub.ProviderId, sub.Model, sub.Thinking);
            if (!string.IsNullOrEmpty(modelLabel))
            {
                // Old status row only names a model once a round exists; before the first request the line is empty.
                sub.HasRoundHeader = false;
                sub.RoundHeader = string.Empty;
            }
        }
    }

    [Command]
    private void ToggleSubAgentUsageSummary()
    {
        var sub = GetTargetSubAgent();
        _subAgentUsagePopup = ReferenceEquals(_subAgentUsagePopup, sub) ? null : sub;
    }

    [Command]
    private void DismissSubAgentUsageSummary() => _subAgentUsagePopup = null;

    internal static void RenderSubAgentUsageFlyout(Ui<Command> ui, ForgePalette p, ForgeLiveSubAgent sub, Command dismissCommand)
    {
        using (ui.ForgeFlyout(
            dismissCommand,
            placement: PopupPlacement.BelowEnd,
            minWidth: 248f,
            maxWidth: 328f,
            maxHeight: 420f,
            scrollableItems: false,
            id: "subagent_usage_flyout"))
        {
            using (ui.Column().FillWidth().Pad(8f).Gap(6f))
            {
                ui.Text(Loc.Instance["usage.summary.title"]).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                if (sub.Usage.InputTokens <= 0 && sub.Usage.OutputTokens <= 0 && sub.CompletedTurns == 0 &&
                    (sub.Metrics?.Count ?? 0) == 0)
                {
                    ui.Text(Loc.Instance["usage.summary.empty"])
                        .FontSize(10f)
                        .TextColor(p.TextMuted)
                        .Wrap();
                }

                for (var i = 0; i < sub.UsageDetailRows.Count; i++)
                {
                    var row = sub.UsageDetailRows[i];
                    using (ui.Row(id: row.Id).FillWidth().Pad(new Edges(0f, 1f, 0f, 1f)).Gap(10f).ItemsCenter())
                    {
                        ui.Text(row.Label).FontSize(10f).TextColor(p.TextSecondary).Grow();
                        ui.Text(row.Meta ?? string.Empty).Font(ForgeFonts.Code).FontSize(10f).TextColor(p.TextPrimary);
                    }
                }

                ui.Text(Loc.Instance["usage.summary.hint"])
                    .FontSize(10f)
                    .TextColor(p.TextMuted)
                    .Wrap()
                    .Pad(new Edges(0f, 4f, 0f, 0f));
            }
        }
    }
}
