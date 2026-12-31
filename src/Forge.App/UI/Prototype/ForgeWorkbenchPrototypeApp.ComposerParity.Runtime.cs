using System.Globalization;
using System.Text;
using CushtyUI;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private int _composerHistoryTurnCount;
    private bool _composerCompacting;
    private CancellationTokenSource? _composerCompactionCancellation;
    private int _composerPreparingImages;
    private int _composerPreparingFiles;
    private ForgeContextLevel _composerContextLevel;
    private string _composerUsageTooltip = string.Empty;
    private string _composerContextLabel = TextFormat.None;
    private string _composerContextTooltip = string.Empty;
    private string _composerQuotaLabel = string.Empty;
    private string _composerQuotaTooltip = string.Empty;
    private string _composerCacheTtlValue = string.Empty;
    private string _composerCacheTtlLabel = string.Empty;
    private string _composerCacheTtlTooltip = string.Empty;
    private CompactionBuffer? _composerCompactionBuffer;
    private bool _composerPromptsStale;

    // ─── Model selection and metadata ─────────────────────────────────────

    private string GetComposerWorkingDirectory()
    {
        if (_activeLiveSession is { } session)
        {
            return string.IsNullOrWhiteSpace(session.WorkingDirectory)
                ? session.WorkspacePath
                : session.WorkingDirectory;
        }

        return _liveProjects.Count > 0 ? _liveProjects[0].RootPath : (_backend?.Paths.WorkspaceDirectory ?? string.Empty);
    }

    private string GetSelectedModelIdCore()
    {
        if (_selectedModelIndex >= 0 && _selectedModelIndex < _composerModelInfos.Count)
        {
            return _composerModelInfos[_selectedModelIndex].ModelId;
        }

        return string.Empty;
    }

    private ForgeConfiguredModel? GetComposerCurrentConfiguredModel()
    {
        if (_selectedModelIndex < 0 || _selectedModelIndex >= _composerModelInfos.Count)
        {
            return null;
        }

        var info = _composerModelInfos[_selectedModelIndex];
        for (var i = 0; i < _configuredModels.Count; i++)
        {
            var model = _configuredModels[i];
            if (string.Equals(model.ModelId, info.ModelId, StringComparison.Ordinal) &&
                (info.ProviderId.Length == 0 || string.Equals(model.ProviderId, info.ProviderId, StringComparison.Ordinal)))
            {
                return model;
            }
        }

        return null;
    }

    private ModelMetadata GetComposerCurrentMetadata() =>
        _backend?.GetModelMetadata(GetComposerCurrentConfiguredModel()) ?? ModelMetadata.Unknown;

    private int? GetComposerCompactionWindow()
    {
        var metadata = GetComposerCurrentMetadata();
        var configured = GetComposerCurrentConfiguredModel();
        var input = metadata.InputLimit is > 0 ? metadata.InputLimit : null;
        var context = metadata.ContextWindow is > 0
            ? metadata.ContextWindow
            : configured is { ContextWindowTokens: > 0 } ? configured.ContextWindowTokens : null;
        var resolved = input is { } limit && context is { } window ? Math.Min(limit, window) : input ?? context;
        return resolved;
    }

    private void RefreshComposerCompactionBuffer()
    {
        _composerCompactionBuffer = null;
        if (_backend is null)
        {
            return;
        }

        try
        {
            var settings = ForgeSettingsStore.LoadCompactionSettings(_backend.Paths.SettingsPath);
            if (!string.IsNullOrWhiteSpace(settings.Buffer)
                && ForgeSettingsStore.TryParseCompactionBuffer(settings.Buffer, out var buffer)
                && buffer is { } parsed)
            {
                _composerCompactionBuffer = parsed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("composer", "compaction settings could not be read: " + ex.Message, ex);
        }
    }

    private int? GetComposerCompactionCeiling()
    {
        var window = GetComposerCompactionWindow();
        if (window is not > 0)
        {
            return null;
        }

        var ceiling = CompactionPolicy.Ceiling(window, _composerCompactionBuffer);
        return double.IsFinite(ceiling) ? (int)Math.Floor(ceiling) : null;
    }

    private void RefreshComposerContextWindow()
    {
        _composerUsableTokens = GetComposerCompactionWindow();
        _composerTriggerTokens = _composerUsableTokens is null ? null : GetComposerCompactionCeiling();
        RefreshComposerInstrumentReadout();
    }

    private void SetComposerContextTokens(int tokens)
    {
        _composerHasContextMeasure = true;
        _composerContextTokens = Math.Max(0, tokens);
        RefreshComposerInstrumentReadout();
    }

    private void NoteComposerContextMeasured(int contextTokens, int? usableTokens, int? triggerTokens, string? cacheTtl)
    {
        _composerHasContextMeasure = true;
        _composerContextTokens = Math.Max(0, contextTokens);
        if (usableTokens is > 0)
        {
            _composerUsableTokens = usableTokens;
            if (triggerTokens is > 0)
            {
                _composerTriggerTokens = triggerTokens;
            }
            else
            {
                var ceiling = CompactionPolicy.Ceiling(_composerUsableTokens.Value, _composerCompactionBuffer);
                _composerTriggerTokens = double.IsFinite(ceiling) ? (int)Math.Floor(ceiling) : null;
            }
        }
        else
        {
            if (_composerUsableTokens is null)
            {
                _composerUsableTokens = GetComposerCompactionWindow();
            }

            if (_composerUsableTokens is > 0)
            {
                if (triggerTokens is > 0)
                {
                    _composerTriggerTokens = triggerTokens;
                }
                else if (_composerTriggerTokens is null)
                {
                    var ceiling = CompactionPolicy.Ceiling(_composerUsableTokens.Value, _composerCompactionBuffer);
                    _composerTriggerTokens = double.IsFinite(ceiling) ? (int)Math.Floor(ceiling) : null;
                }
            }
            else
            {
                _composerUsableTokens = null;
                _composerTriggerTokens = null;
            }
        }

        // A request reported the ttl it actually used: from here the value is measured and the
        // provider configuration seed never overwrites it, including when the provider reported null.
        _composerCacheTtlMeasured = true;
        SetComposerCacheTtl(cacheTtl);

        RefreshComposerInstrumentReadout();
    }

    private void SeedComposerCacheTtl()
    {
        if (_composerCacheTtlMeasured)
        {
            return;
        }

        var ttl = GetComposerCurrentConfiguredModel()?.PromptCacheTtl;
        SetComposerCacheTtl(ttl);
    }

    private void SetComposerCacheTtl(string? ttl)
    {
        _composerCacheTtlValue = string.IsNullOrWhiteSpace(ttl) ? string.Empty : ttl.Trim();
        RefreshComposerCacheTtlLabels();
    }

    private void RefreshComposerCacheTtlLabels()
    {
        _composerCacheTtlLabel = _composerCacheTtlValue.Length == 0
            ? string.Empty
            : InstrumentsStrings.SessionStripCacheTtl(_composerCacheTtlValue);
        _composerCacheTtlTooltip = _composerCacheTtlValue.Length == 0
            ? string.Empty
            : InstrumentsStrings.SessionStripCacheTtlTooltip(_composerCacheTtlValue);
        _sessionCacheTtlLabel = _composerCacheTtlLabel;
    }

    private void NoteComposerRateLimit(ProviderRateLimit limit)
    {
        _composerRateLimit = limit;
        _composerRateLimitProviderId = GetComposerSelectedProviderId();
        _composerRateLimitObservedAt = DateTimeOffset.UtcNow;
        RefreshComposerQuota();
    }

    private string GetComposerSelectedProviderId() => GetComposerCurrentConfiguredModel()?.ProviderId ?? string.Empty;

    private bool IsComposerQuotaVisible()
    {
        var currentProvider = GetComposerSelectedProviderId();
        return _composerRateLimit is { } reading &&
               (reading.HasWindows || reading.Throttle is not null) &&
               string.Equals(_composerRateLimitProviderId, currentProvider, StringComparison.Ordinal);
    }

    private bool IsComposerQuotaRejected() =>
        IsComposerQuotaVisible() && _composerRateLimit!.IsRejected;

    private bool IsComposerQuotaWarning() =>
        IsComposerQuotaVisible() && !_composerRateLimit!.IsRejected &&
        (_composerRateLimit.FiveHour == RateLimitStatus.AllowedWarning || _composerRateLimit.Weekly == RateLimitStatus.AllowedWarning);

    private bool ComposerPromptsAreStale => _backend is not null
        ? _backend.ArePromptsStale(_activeLiveSession?.Id)
        : _composerPromptsStale || (_resourceSnapshot?.PromptsStale ?? false);

    private string GetComposerResourcesTooltip(int runningResources) =>
        runningResources > 0
            ? Loc.Instance.Format("resources.button.runningTooltip", runningResources.ToString(CultureInfo.InvariantCulture))
            : (_resourceSnapshot?.HasMcpFailure ?? false)
                ? Loc.Instance["resources.button.failedTooltip"]
                : ComposerPromptsAreStale
                    ? Loc.Instance["resources.button.staleTooltip"]
                    : Loc.Instance["resources.button.tooltip"];

    private void DisposeComposerParity()
    {
        FlushComposerDraftsOnDispose();
        _composerImagePreviewVersion++;
        _composerImagePreview?.Dispose();
        _composerImagePreview = null;
    }

    private void RefreshComposerQuota()
    {
        var currentProvider = GetComposerSelectedProviderId();
        var hasQuota = _composerRateLimit is { } reading &&
                       (reading.HasWindows || reading.Throttle is not null) &&
                       string.Equals(_composerRateLimitProviderId, currentProvider, StringComparison.Ordinal);
        if (!hasQuota)
        {
            _composerQuotaLabel = string.Empty;
            _composerQuotaTooltip = string.Empty;
            return;
        }

        var now = DateTimeOffset.UtcNow;
        _composerQuotaLabel = FormatComposerQuotaLabel(_composerRateLimit!, now);
        _composerQuotaTooltip = FormatComposerQuotaTooltip(_composerRateLimit!, now);
    }

    private static string FormatComposerQuotaLabel(ProviderRateLimit limit, DateTimeOffset now)
    {
        if (!limit.HasWindows)
        {
            return FormatComposerThrottleLabel(limit.Throttle, now);
        }

        var fiveHour = FormatComposerQuotaPart(InstrumentsStrings.SessionStripQuotaFiveHour, limit.FiveHourUtilization, limit.FiveHourResetAt, now);
        var weekly = FormatComposerQuotaPart(InstrumentsStrings.SessionStripQuotaWeekly, limit.WeeklyUtilization, limit.WeeklyResetAt, now);
        var parts = (fiveHour, weekly) switch
        {
            ({ } five, { } week) => InstrumentsStrings.SessionStripQuotaUsage(five, week),
            ({ } five, null) => five,
            (null, { } week) => week,
            _ => string.Empty,
        };
        return parts.Length == 0 ? string.Empty : InstrumentsStrings.SessionStripQuotaWindows + " " + parts;
    }

    private static string FormatComposerQuotaPart(string label, double? utilization, DateTimeOffset? resetAt, DateTimeOffset now)
    {
        if (utilization is null && resetAt is null)
        {
            return string.Empty;
        }

        var window = utilization is { } value
            ? InstrumentsStrings.SessionStripQuotaWindow(label, FormatComposerQuotaPercent(value, "0"))
            : InstrumentsStrings.SessionStripQuotaWindowUnknown(label);
        return resetAt is { } at && at > now
            ? window + " · " + InstrumentsStrings.SessionStripQuotaReset(FormatComposerCountdown(at - now))
            : window;
    }

    private static string FormatComposerThrottleLabel(ProviderThrottle? throttle, DateTimeOffset now)
    {
        if (throttle is null)
        {
            return string.Empty;
        }

        var parts = new List<string>(3);
        if (throttle.HasRequests)
        {
            parts.Add(InstrumentsStrings.SessionStripQuotaThrottleRequests(
                throttle.RequestRemaining?.ToString(CultureInfo.InvariantCulture) ?? TextFormat.None,
                throttle.RequestLimit?.ToString(CultureInfo.InvariantCulture) ?? TextFormat.None));
        }

        if (throttle.HasTokens)
        {
            parts.Add(InstrumentsStrings.SessionStripQuotaThrottleTokens(
                throttle.TokenRemaining is { } remaining ? ForgeUsageFormatter.Scale(remaining) : TextFormat.None,
                throttle.TokenLimit is { } limit ? ForgeUsageFormatter.Scale(limit) : TextFormat.None));
        }

        if (parts.Count == 0)
        {
            return string.Empty;
        }

        var text = InstrumentsStrings.SessionStripQuotaThrottle + " " + string.Join(" · ", parts);
        var reset = throttle.RequestResetAt ?? throttle.TokenResetAt;
        return reset is { } at && at > now
            ? text + " · " + InstrumentsStrings.SessionStripQuotaReset(FormatComposerCountdown(at - now))
            : text;
    }

    private static string FormatComposerQuotaTooltip(ProviderRateLimit limit, DateTimeOffset now)
    {
        if (!limit.HasWindows && limit.Throttle is { } throttleOnly)
        {
            var requests = throttleOnly.HasRequests
                ? (throttleOnly.RequestRemaining?.ToString(CultureInfo.InvariantCulture) ?? TextFormat.None) + "/" +
                  (throttleOnly.RequestLimit?.ToString(CultureInfo.InvariantCulture) ?? TextFormat.None)
                : TextFormat.None;
            var tokens = throttleOnly.HasTokens
                ? (throttleOnly.TokenRemaining is { } remaining ? ForgeUsageFormatter.Scale(remaining) : TextFormat.None) + "/" +
                  (throttleOnly.TokenLimit is { } tokenLimit ? ForgeUsageFormatter.Scale(tokenLimit) : TextFormat.None)
                : TextFormat.None;
            var reset = throttleOnly.RequestResetAt ?? throttleOnly.TokenResetAt;
            var resetText = reset is { } at
                ? FormatComposerShortStamp(at) + " (" + FormatComposerCountdown(at - now) + ")"
                : InstrumentsStrings.SessionStripQuotaNoReset;
            return InstrumentsStrings.SessionStripQuotaThrottleTooltip(requests, tokens, resetText);
        }

        var binding = limit.BindingWindow switch
        {
            RateLimitWindow.FiveHour => InstrumentsStrings.SessionStripQuotaBinding(InstrumentsStrings.SessionStripQuotaFiveHourName),
            RateLimitWindow.Weekly => InstrumentsStrings.SessionStripQuotaBinding(InstrumentsStrings.SessionStripQuotaWeeklyName),
            _ => InstrumentsStrings.SessionStripQuotaBindingUnknown,
        };
        var overage = limit.Overage switch
        {
            RateLimitStatus.Allowed => InstrumentsStrings.SessionStripQuotaOverageAllowed,
            RateLimitStatus.AllowedWarning => InstrumentsStrings.SessionStripQuotaOverageWarning,
            RateLimitStatus.Rejected => InstrumentsStrings.SessionStripQuotaOverageRejected,
            _ => InstrumentsStrings.SessionStripQuotaOverageUnknown,
        };
        return InstrumentsStrings.SessionStripQuotaTooltip(
            FormatComposerQuotaDetail(limit.FiveHourUtilization, limit.FiveHourResetAt, RateLimitWindow.FiveHour, now),
            FormatComposerQuotaDetail(limit.WeeklyUtilization, limit.WeeklyResetAt, RateLimitWindow.Weekly, now),
            binding,
            InstrumentsStrings.SessionStripQuotaOverage(overage));
    }

    private static string FormatComposerQuotaDetail(double? utilization, DateTimeOffset? resetAt, RateLimitWindow window, DateTimeOffset now)
    {
        var label = window == RateLimitWindow.FiveHour ? InstrumentsStrings.SessionStripQuotaFiveHourName : InstrumentsStrings.SessionStripQuotaWeeklyName;
        var percent = utilization is { } value ? FormatComposerQuotaPercent(value, "0.0") + "%" : TextFormat.None;
        var reset = resetAt is { } at
            ? FormatComposerShortStamp(at) + " (" + FormatComposerCountdown(at - now) + ")"
            : InstrumentsStrings.SessionStripQuotaNoReset;
        return InstrumentsStrings.SessionStripQuotaTooltipWindow(label, percent, reset);
    }

    private static string FormatComposerQuotaPercent(double value, string format) =>
        (Math.Clamp(value, 0, 1) * 100).ToString(format, CultureInfo.InvariantCulture);

    private static string FormatComposerShortStamp(DateTimeOffset at) => TextFormat.ShortStamp(at);

    private static string FormatComposerCountdown(TimeSpan left)
    {
        if (left <= TimeSpan.FromSeconds(5))
        {
            return InstrumentsStrings.SessionStripQuotaSoon;
        }

        var seconds = (long)Math.Ceiling(left.TotalSeconds);
        if (seconds < 90)
        {
            return seconds.ToString(CultureInfo.InvariantCulture) + "s";
        }

        if (left >= TimeSpan.FromDays(1))
        {
            return ((long)Math.Ceiling(left.TotalDays)).ToString(CultureInfo.InvariantCulture) + "d";
        }

        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        return minutes < 60
            ? minutes.ToString(CultureInfo.InvariantCulture) + "m"
            : (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h" +
              (minutes % 60).ToString("00", CultureInfo.InvariantCulture) + "m";
    }

    private static string ComposerPendingContextTooltip =>
        InstrumentsStrings.SessionStripContextTooltipPending + "\n" + InstrumentsStrings.SessionStripContextCompactHint;

    private static string AppendComposerCompactHint(string tooltip) =>
        tooltip + "\n" + InstrumentsStrings.SessionStripContextCompactHint;

    private void RefreshComposerInstrumentReadout()
    {
        var cumulative = new TokenUsage(
            _sessionInputTokens,
            _sessionOutputTokens,
            _sessionCacheReadTokens,
            _sessionCacheWriteTokens,
            _sessionCacheWrite1hTokens);
        var hit = (SessionUsageMath.CacheHitRatio(cumulative) * 100.0).ToString("0.0", CultureInfo.InvariantCulture);
        RefreshComposerCacheTtlLabels();
        _sessionUsageLabel = InstrumentsStrings.SessionStripUsageTokens(
                                 ForgeUsageFormatter.Scale(_sessionInputTokens),
                                 ForgeUsageFormatter.Scale(_sessionOutputTokens)) +
                             " · " + InstrumentsStrings.SessionStripCacheRead(hit);

        // Context label / gauge / level.
        var usable = _composerUsableTokens is > 0 ? _composerUsableTokens : null;
        if (!_composerHasContextMeasure)
        {
            _contextUsageRatio = 0f;
            _contextUsageLabel = TextFormat.None;
            _composerContextLabel = TextFormat.None;
            _composerContextTooltip = ComposerPendingContextTooltip;
            _composerContextLevel = ForgeContextLevel.Normal;
        }
        else
        {
            var used = _composerContextTokens;
            var ratio = usable is { } limit ? Math.Clamp((double)used / limit, 0, 1) : (double?)null;
            _contextUsageRatio = (float)(ratio ?? 0);
            if (usable is { } denominator)
            {
                var pct = ((int)Math.Round(ratio!.Value * 100, 0, MidpointRounding.AwayFromZero))
                    .ToString(CultureInfo.InvariantCulture);
                _contextUsageLabel = InstrumentsStrings.SessionStripUsageContext(
                    ForgeUsageFormatter.Scale(used),
                    ForgeUsageFormatter.Scale(denominator),
                    pct);
                var trigger = _composerTriggerTokens is > 0 ? _composerTriggerTokens.Value : denominator;
                var triggerPct = ((int)Math.Round((double)trigger / denominator * 100, 0, MidpointRounding.AwayFromZero))
                    .ToString(CultureInfo.InvariantCulture);
                _composerContextTooltip = AppendComposerCompactHint(InstrumentsStrings.SessionStripContextTooltip(
                    ForgeUsageFormatter.Scale(used),
                    ForgeUsageFormatter.Scale(denominator),
                    pct,
                    ForgeUsageFormatter.Scale(trigger),
                    triggerPct));
            }
            else
            {
                _contextUsageLabel = InstrumentsStrings.SessionStripContextTokens(ForgeUsageFormatter.Scale(used));
                _composerContextTooltip = AppendComposerCompactHint(
                    InstrumentsStrings.SessionStripContextTooltipUnknown(ForgeUsageFormatter.Scale(used)));
            }

            _composerContextLevel = ForgeUsageFormatter.LevelOf(used, usable, _composerTriggerTokens);
            _composerContextLabel = _contextUsageLabel;
        }

        var metadata = GetComposerCurrentMetadata();
        var cost = SessionUsageMath.Cost(cumulative, metadata.Pricing);
        _composerUsageTooltip = BuildComposerUsageTooltip(cumulative, metadata, cost, _composerUsableTokens);
        RebuildDetailedUsageRows();
    }

    private static string BuildComposerUsageTooltip(TokenUsage usage, ModelMetadata metadata, double? cost, int? window)
    {
        var cacheWrite = usage.CacheWrite1hTokens > 0
            ? InstrumentsStrings.SessionStripUsageCacheWriteSplit(
                ForgeUsageFormatter.Scale(usage.CacheWriteTokens),
                ForgeUsageFormatter.Scale(usage.CacheWriteTokens - usage.CacheWrite1hTokens),
                ForgeUsageFormatter.Scale(usage.CacheWrite1hTokens))
            : InstrumentsStrings.SessionStripUsageCacheWrite(ForgeUsageFormatter.Scale(usage.CacheWriteTokens));
        var hit = (SessionUsageMath.CacheHitRatio(usage) * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        return string.Join(
            " · ",
            InstrumentsStrings.SessionStripUsageTokens(
                ForgeUsageFormatter.Scale(usage.InputTokens),
                ForgeUsageFormatter.Scale(usage.OutputTokens)),
            InstrumentsStrings.SessionStripUsageCacheRead(ForgeUsageFormatter.Scale(usage.CacheReadTokens)),
            cacheWrite,
            InstrumentsStrings.SessionStripUsageCache(hit),
            ForgeUsageFormatter.Price(cost ?? 0),
            InstrumentsStrings.SessionStripUsageWindow(ForgeUsageFormatter.Scale(window ?? 0)));
    }

    private void RebuildComposerUsageRows()
    {
        _liveUsageDetailRows.Clear();
        var cumulative = new TokenUsage(
            _sessionInputTokens,
            _sessionOutputTokens,
            _sessionCacheReadTokens,
            _sessionCacheWriteTokens,
            _sessionCacheWrite1hTokens);
        var metadata = GetComposerCurrentMetadata();
        var cost = SessionUsageMath.Cost(cumulative, metadata.Pricing);
        var window = _composerUsableTokens;
        var liveTurns = Math.Max(0, _sessionTurnCount - _composerHistoryTurnCount);
        var historyTurns = _composerHistoryTurnCount;
        var turnsText = historyTurns == 0
            ? TextFormat.Number(liveTurns)
            : liveTurns == 0
                ? TextFormat.Number(historyTurns)
                : UsageStrings.UsageSummaryTurnsValue(TextFormat.Number(historyTurns), TextFormat.Number(liveTurns));
        var totalTurns = historyTurns + liveTurns;
        var duration = TimeSpan.FromMilliseconds(Math.Max(0, _sessionTotalDurationMs));
        var hit = (SessionUsageMath.CacheHitRatio(cumulative) * 100.0).ToString("0.0", CultureInfo.InvariantCulture) + "%";
        var cacheWrite = _sessionCacheWrite1hTokens > 0
            ? UsageStrings.UsageSummaryCacheWriteSplit(
                ForgeUsageFormatter.Scale(_sessionCacheWriteTokens),
                ForgeUsageFormatter.Scale(_sessionCacheWriteTokens - _sessionCacheWrite1hTokens),
                ForgeUsageFormatter.Scale(_sessionCacheWrite1hTokens))
            : ForgeUsageFormatter.Scale(_sessionCacheWriteTokens);
        var average = totalTurns > 0 ? ForgeUsageFormatter.Scale(_sessionInputTokens / totalTurns) : UsageStrings.UsageSummaryUnknown;
        var averageOutput = totalTurns > 0 ? ForgeUsageFormatter.Scale(_sessionOutputTokens / totalTurns) : UsageStrings.UsageSummaryUnknown;
        var averageCost = cost is { } totalCost && totalTurns > 0
            ? ForgeUsageFormatter.Price(totalCost / totalTurns)
            : UsageStrings.UsageSummaryUnknown;

        _liveUsageDetailRows.Add(new ForgeComposerOption("use_total", Loc.Instance["usage.summary.input"], ForgeUsageFormatter.Scale(_sessionInputTokens)));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_out", Loc.Instance["usage.summary.output"], ForgeUsageFormatter.Scale(_sessionOutputTokens)));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_rc", Loc.Instance["usage.summary.cacheRead"], ForgeUsageFormatter.Scale(_sessionCacheReadTokens)));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_cw", Loc.Instance["usage.summary.cacheWrite"], cacheWrite));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_hit", Loc.Instance["usage.summary.cacheHit"], hit));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_cost", Loc.Instance["usage.summary.cost"], cost is { } c ? ForgeUsageFormatter.Price(c) : UsageStrings.UsageSummaryUnknown));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_window", Loc.Instance["usage.summary.window"], window is { } w ? ForgeUsageFormatter.Scale(w) : UsageStrings.UsageSummaryUnknown));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_turns", Loc.Instance["usage.summary.turns"], turnsText));
        _liveUsageDetailRows.Add(new ForgeComposerOption(
            "use_duration",
            Loc.Instance["usage.summary.duration"],
            duration > TimeSpan.Zero ? ForgeUsageFormatter.FormatElapsed(duration) : UsageStrings.UsageSummaryUnknown));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_avg_in", Loc.Instance["usage.summary.avgInput"], average));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_avg_out", Loc.Instance["usage.summary.avgOutput"], averageOutput));
        _liveUsageDetailRows.Add(new ForgeComposerOption("use_avg_cost", Loc.Instance["usage.summary.avgCost"], averageCost));
        _liveUsageDetailRows.Add(new ForgeComposerOption(
            "use_tool_output",
            Loc.Instance["usage.summary.toolOutput"],
            FormatSpillSummary(_sessionSpillCount, _sessionSpillBytes)));
    }

    private static string FormatSpillSummary(int? count, long? bytes) =>
        count is { } knownCount && bytes is { } knownBytes
            ? UsageStrings.UsageSummaryToolOutputValue(TextFormat.Number(knownCount), ForgeUsageFormatter.Scale(knownBytes))
            : TextFormat.None;

    private bool ComposerHasUsageSummary =>
        _sessionInputTokens > 0 || _sessionOutputTokens > 0 || _sessionTurnCount > 0;

    // ─── Model commands ────────────────────────────────────────────────────

    private void ComposerSelectModelCore(int index)
    {
        if (index < 0 || index >= _composerModelInfos.Count)
        {
            return;
        }

        if (_selectedModelIndex == index)
        {
            PersistentComposerModelSelection();
            return;
        }

        _selectedModelIndex = index;
        RefreshEffortOptionsForSelectedModel();
        PersistentComposerModelSelection();
        SeedComposerCacheTtl();
        RefreshComposerContextWindow();
        RefreshComposerQuota();
        RefreshComposerAttachmentGate();
        RebuildComposerModelRows();
        _composerModelStatus = string.Empty;
        _statusMessage = "已切换模型：" + GetComposerSelectedModelLabel();
        // A model pick keeps the picker open, matching the old composer.
    }

    private void ComposerSelectEffortCore(int index)
    {
        if (index < 0 || index >= _activeEffortOptions.Length)
        {
            return;
        }

        _selectedEffortIndex = index;
        if (index < _activeThinkingEfforts.Length)
        {
            _selectedThinkingEffort = _activeThinkingEfforts[index];
        }

        PersistentComposerModelSelection();
        _statusMessage = "已切换推理强度：" + _activeEffortOptions[index].Label;
        // The effort capsule lives inside the model picker; picking keeps it open.
    }

    private void ComposerSelectModeCore(int index)
    {
        if (index < 0 || index >= _orchestrationOptions.Length)
        {
            return;
        }

        _selectedModeIndex = index;
        _composerPopup = ForgeComposerPopupKind.None;
        _statusMessage = "已切换编排模式：" + _orchestrationOptions[index].Label;
    }

    private void ComposerTogglePinModelCore(int index)
    {
        if (index < 0 || index >= _composerModelInfos.Count)
        {
            return;
        }

        var name = _composerModelInfos[index].ModelId;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (!_pinnedModels.Add(name))
        {
            _pinnedModels.Remove(name);
        }

        if (_backend is not null)
        {
            ForgeComposerPreferences.SavePinnedModels(_backend.Paths.UserDataDirectory, _pinnedModels);
        }

        RebuildComposerModelInfos(resetGroups: false);
        RebuildComposerModelRows();
    }

    private void ComposerToggleProviderGroupCore(string groupKey)
    {
        if (string.IsNullOrEmpty(groupKey))
        {
            return;
        }

        const string Prefix = "composer_model_group:";
        var groupName = groupKey.StartsWith(Prefix, StringComparison.Ordinal) ? groupKey[Prefix.Length..] : groupKey;
        if (string.IsNullOrEmpty(groupName))
        {
            return;
        }

        if (!_expandedModelGroups.Add(groupName))
        {
            _expandedModelGroups.Remove(groupName);
        }

        RebuildComposerModelRows();
    }

    private void ComposerCopyModelIdCore(int index)
    {
        var text = GetComposerCopyModelText(index);
        if (text.Length == 0)
        {
            return;
        }

        SetClipboard(text);
        _statusMessage = "已复制模型 ID：" + text;
    }

    private void ComposerToggleModelPickerCore()
    {
        var previous = _composerPopup;
        if (previous == ForgeComposerPopupKind.ModelPicker)
        {
            _composerPopup = ForgeComposerPopupKind.None;
            return;
        }

        if (previous == ForgeComposerPopupKind.PromptHistory)
        {
            ClearComposerHistoryEntries();
        }
        else if (previous is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            CloseComposerSuggestionPopup(clearEntries: true);
        }

        _composerPopup = ForgeComposerPopupKind.ModelPicker;
        LoadComposerHiddenModelsIntoSet();
        RebuildComposerModelRows();
        _composerModelStatus = string.Empty;
        Focus("composer_model_search");
    }

    private void LoadComposerHiddenModelsIntoSet()
    {
        var hidden = LoadComposerHiddenModels();
        _hiddenComposerModels.Clear();
        foreach (var name in hidden)
        {
            _hiddenComposerModels.Add(name);
        }
    }

    private void ComposerToggleModePickerCore()
    {
        var previous = _composerPopup;
        if (previous == ForgeComposerPopupKind.PromptHistory)
        {
            ClearComposerHistoryEntries();
        }
        else if (previous is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            CloseComposerSuggestionPopup(clearEntries: true);
        }

        _composerPopup = previous == ForgeComposerPopupKind.ModePicker
            ? ForgeComposerPopupKind.None
            : ForgeComposerPopupKind.ModePicker;
    }

    private void ComposerDismissPopupCore()
    {
        var was = _composerPopup;
        if (was is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            CloseComposerSuggestionPopup(clearEntries: true);
        }

        _composerPopup = ForgeComposerPopupKind.None;
        if (was == ForgeComposerPopupKind.PromptHistory)
        {
            ClearComposerHistoryEntries();
        }
    }

    private void ComposerModelSearchChangedCore()
    {
        RebuildComposerModelRows();
    }

    private void ComposerHistorySearchChangedCore()
    {
        // The filter is evaluated while rendering the flyout from the editor's text.
        Invalidate();
    }

    private void ComposerRefreshModelsCore()
    {
        var previousModel = GetComposerSelectedModelId();
        var previousProvider = GetComposerSelectedProviderId();
        var previousEffort = _selectedThinkingEffort;
        ReloadLiveProviders();
        if (!string.IsNullOrWhiteSpace(previousModel))
        {
            RestoreComposerModelSelection(previousModel, previousProvider, previousEffort);
        }

        RefreshOrchestrationAndResources(GetComposerWorkingDirectory());
        if (_composerModelInfos.Count > 0)
        {
            _composerModelStatus = "已加载 " + _composerModelInfos.Count.ToString(CultureInfo.InvariantCulture) + " 个模型";
        }
        else
        {
            _composerModelStatus = "拉取模型失败：没有可用模型";
        }

        _statusMessage = "已刷新模型目录与提供商状态";
    }

    private void ComposerToggleUsageSummaryCore()
    {
        var previous = _composerPopup;
        if (previous == ForgeComposerPopupKind.PromptHistory)
        {
            ClearComposerHistoryEntries();
        }
        else if (previous is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            CloseComposerSuggestionPopup(clearEntries: true);
        }

        _composerPopup = previous == ForgeComposerPopupKind.UsageSummary
            ? ForgeComposerPopupKind.None
            : ForgeComposerPopupKind.UsageSummary;
    }

    private void UpdateLiveSessionRecord(SessionInfo updated)
    {
        if (_activeLiveSession is { } active &&
            string.Equals(active.Id, updated.Id, StringComparison.Ordinal))
        {
            _activeLiveSession = updated;
        }

        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, updated.Id, StringComparison.Ordinal))
            {
                _liveSessions[i] = updated;
                break;
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            var entry = _regularChats[i];
            if (entry.LiveSession is { } chat && string.Equals(chat.Id, updated.Id, StringComparison.Ordinal))
            {
                _regularChats[i] = new RegularChatEntry
                {
                    Id = entry.Id,
                    Title = entry.Title,
                    TimeText = entry.TimeText,
                    LiveSession = updated,
                    IsRunning = entry.IsRunning,
                    HasUnread = entry.HasUnread,
                    IsArchived = entry.IsArchived,
                };
                break;
            }
        }
    }

    private void PersistentComposerModelSelection()
    {
        if (_backend is null || _activeLiveSession is null)
        {
            return;
        }

        var model = GetComposerCurrentConfiguredModel();
        if (model is null)
        {
            return;
        }

        var setting = new ModelSettings(
            Model: model.ModelId,
            Thinking: _selectedThinkingEffort,
            ProviderId: model.ProviderId);
        var agentKind = _composerAgentKind?.Name;
        UpdateLiveSessionRecord(_activeLiveSession with { Model = setting, AgentKind = agentKind });
        _ = SaveComposerSelectionAsync(_backend, _activeLiveSession.Id, setting, agentKind);
    }

    private static async Task SaveComposerSelectionAsync(
        ForgeBackendService backend,
        string sessionId,
        ModelSettings setting,
        string? agentKind)
    {
        try
        {
            await backend.SaveSessionSelectionAsync(sessionId, setting, agentKind).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("composer", "session selection could not be saved: " + ex.Message, ex);
        }
    }

    private bool RestoreComposerModelSelection(string? modelId, string? providerId, ThinkingEffort? effort)
    {
        if (string.IsNullOrWhiteSpace(modelId) || _composerModelInfos.Count == 0)
        {
            return false;
        }

        var index = -1;
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            for (var i = 0; i < _composerModelInfos.Count; i++)
            {
                var info = _composerModelInfos[i];
                if (string.Equals(info.ModelId, modelId, StringComparison.Ordinal) &&
                    string.Equals(info.ProviderId, providerId, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }
        }

        if (index < 0)
        {
            for (var i = 0; i < _composerModelInfos.Count; i++)
            {
                if (string.Equals(_composerModelInfos[i].ModelId, modelId, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }
        }

        if (index < 0)
        {
            return false;
        }

        _selectedModelIndex = index;
        RefreshEffortOptionsForSelectedModel();
        if (effort is { } step)
        {
            _selectedThinkingEffort = ForgeUsageFormatter.ClampThinkingEffort(step, _activeThinkingEfforts);
            for (var i = 0; i < _activeThinkingEfforts.Length; i++)
            {
                if (_activeThinkingEfforts[i] == _selectedThinkingEffort)
                {
                    _selectedEffortIndex = i;
                    break;
                }
            }
        }

        SeedComposerCacheTtl();
        RefreshComposerContextWindow();
        RefreshComposerQuota();
        RefreshComposerAttachmentGate();
        RebuildComposerModelRows();
        return true;
    }

    private void OnComposerProvidersLoaded(int defaultModelIndex)
    {
        _selectedModelIndex = _configuredModels.Count > 0
            ? Math.Clamp(defaultModelIndex, 0, _configuredModels.Count - 1)
            : 0;
        if (_configuredModels.Count > 0 && _selectedModelIndex < _configuredModels.Count)
        {
            _selectedThinkingEffort = _configuredModels[_selectedModelIndex].DefaultThinking;
        }

        RebuildComposerModelInfos(resetGroups: true);
        RebuildComposerModelRows();
        RefreshEffortOptionsForSelectedModel();
        SeedComposerCacheTtl();
        RefreshComposerContextWindow();
        RefreshComposerQuota();
        RefreshComposerAttachmentGate();
    }

    // ─── Message history ───────────────────────────────────────────────────

    private void ComposerRebuildHistory()
    {
        _sessionHistoryEntries.Clear();
        var count = _transcriptItems.Count;
        var index = 0;
        while (index < count)
        {
            if (_transcriptItems[index] is not { Kind: ForgeTranscriptRowKind.UserMessage } user)
            {
                index++;
                continue;
            }

            var userText = ForgeOrchestrationDirective.Strip(user.Text).Trim();
            if (userText.Length == 0)
            {
                index++;
                continue;
            }

            var reply = new StringBuilder();
            var replyIndex = index + 1;
            while (replyIndex < count && _transcriptItems[replyIndex].Kind != ForgeTranscriptRowKind.UserMessage)
            {
                var candidate = _transcriptItems[replyIndex];
                if (candidate.Kind == ForgeTranscriptRowKind.AssistantResponse && !string.IsNullOrWhiteSpace(candidate.Text))
                {
                    if (reply.Length > 0)
                    {
                        reply.Append("\n\n");
                    }

                    reply.Append(candidate.Text);
                }

                replyIndex++;
            }

            var replyText = reply.ToString();
            var timestampLabel = FormatComposerHistoryTime(user);
            _sessionHistoryEntries.Add(new ForgeComposerHistoryEntry(
                "hist_" + index.ToString(CultureInfo.InvariantCulture),
                CollapseComposerHistoryText(userText),
                CollapseComposerHistoryText(replyText),
                timestampLabel,
                index,
                userText));

            index = replyIndex;
        }
    }

    private static string CollapseComposerHistoryText(string value)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static string FormatComposerHistoryTime(ForgeTranscriptItem item)
    {
        if (item.At != default)
        {
            var local = item.At.ToLocalTime();
            var now = DateTimeOffset.Now;
            var age = now - local;
            if (age < TimeSpan.FromMinutes(1) && age > TimeSpan.FromMinutes(-1))
            {
                return Loc.Instance["changes.picker.ago.now"];
            }

            if (local.Date == now.Date)
            {
                return age < TimeSpan.FromHours(1)
                    ? Math.Max(1, (int)age.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " 分钟前"
                    : local.ToString(Loc.Instance["automations.settings.editor.timesHint"], CultureInfo.InvariantCulture);
            }

            if (local.Date == now.Date.AddDays(-1))
            {
                return "昨天 " + local.ToString(Loc.Instance["automations.settings.editor.timesHint"], CultureInfo.InvariantCulture);
            }

            return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(item.Timestamp))
        {
            return item.Timestamp.Length > 5 ? item.Timestamp[..5] : item.Timestamp;
        }

        return Loc.Instance["changes.picker.ago.now"];
    }

    private void ComposerHistoryCore()
    {
        if (_composerPopup == ForgeComposerPopupKind.PromptHistory)
        {
            _composerPopup = ForgeComposerPopupKind.None;
            ClearComposerHistoryEntries();
            return;
        }

        if (_composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand)
        {
            CloseComposerSuggestionPopup(clearEntries: true);
        }

        ComposerRebuildHistory();
        _composerPopup = ForgeComposerPopupKind.PromptHistory;
    }

    private void ClearComposerHistoryEntries()
    {
        _sessionHistoryEntries.Clear();
    }

    private void ComposerSelectPromptHistoryCore(int index)
    {
        _composerPopup = ForgeComposerPopupKind.None;
        string? full = null;
        if (index >= 0 && index < _sessionHistoryEntries.Count)
        {
            var entry = _sessionHistoryEntries[index];
            full = entry.FullUserText ??
                   (entry.MessageIndex >= 0 && entry.MessageIndex < _transcriptItems.Count
                       ? ForgeOrchestrationDirective.Strip(_transcriptItems[entry.MessageIndex].Text).Trim()
                       : entry.UserText);
        }
        else if (index >= 0 && index < _promptHistory.Count)
        {
            full = _promptHistory[index];
        }

        if (full is null)
        {
            return;
        }

        ClearComposerSlotSession();
        var before = _composerEditor.Value;
        var appended = string.IsNullOrWhiteSpace(before) ? full : before.TrimEnd() + "\n\n" + full;
        SetComposerEditorText(appended, appended.Length, appended.Length);
        UpdateComposerSuggestionsCore();
        ScheduleComposerDraftSave();
        Focus(ComposerEditorId);
        ClearComposerHistoryEntries();
    }

    private void ComposerLocateHistoryMessageCore(int index)
    {
        _composerPopup = ForgeComposerPopupKind.None;
        if (index < 0 || index >= _sessionHistoryEntries.Count)
        {
            ClearComposerHistoryEntries();
            return;
        }

        var entry = _sessionHistoryEntries[index];
        ClearComposerHistoryEntries();
        if (entry.MessageIndex >= 0 && entry.MessageIndex < _transcriptItems.Count)
        {
            ScrollToRow(TranscriptListId, entry.MessageIndex);
            _statusMessage = "已定位到消息：" + entry.UserText;
        }
    }

    private void ComposerSaveHistoryAsInstructionCore(int index)
    {
        _composerPopup = ForgeComposerPopupKind.None;
        if (index < 0 || index >= _sessionHistoryEntries.Count)
        {
            ClearComposerHistoryEntries();
            return;
        }

        var entry = _sessionHistoryEntries[index];
        var fullText = entry.FullUserText ?? entry.UserText;
        ClearComposerHistoryEntries();
        // The old shell opens the prompts settings with the message prefilled as a new prompt template.
        OpenComposerInstructionPrefill(fullText);
    }

    private void ComposerRemoveAttachmentCore(int index)
    {
        RemoveComposerAttachment(index);
        ScheduleComposerDraftSave();
    }

    // ─── Composer events from the backend ──────────────────────────────────

    private void HandleComposerAgentEvent(AgentEvent ev)
    {
        switch (ev)
        {
            case AgentRateLimitUpdated limit when string.Equals(limit.AgentId, "root", StringComparison.Ordinal):
                NoteComposerRateLimit(limit.RateLimit);
                break;
            case AgentInterjected interjected:
                RemoveComposerInterjectionChip(interjected);
                break;
            case AgentCompactionEnded ended when string.Equals(ended.AgentId, "root", StringComparison.Ordinal):
                if (ended.TokensAfter > 0)
                {
                    SetComposerContextTokens(ended.TokensAfter);
                }

                break;
        }
    }

    private void NoteComposerInterjectedEvent(AgentInterjected interjected)
    {
        RemoveComposerInterjectionChip(interjected);
    }

    /// <summary>
    /// Takes one echoed interjection out of a parked session's own queue: that queue lives in its cached composer state,
    /// not in the composer on screen, so the chip of the session being looked at must not be touched for it.
    /// </summary>
    private void RemoveParkedComposerInterjectionChip(string sessionId, AgentInterjected interjected)
    {
        if (!_composerSessionStates.TryGetValue(sessionId, out var composer) || composer.Queue is not { } queue)
        {
            return;
        }

        var attachments = interjected.Attachments ?? [];
        for (var i = 0; i < queue.Entries.Count; i++)
        {
            var entry = queue.Entries[i];
            if (!entry.IsInterjection ||
                !SameComposerTypedText(entry.Text, interjected.Text) ||
                entry.Attachments.Count != attachments.Count)
            {
                continue;
            }

            entry.InterjectionHandle = null;
            RemoveComposerQueueInbox(entry);
            queue.Entries.RemoveAt(i);
            DisposeComposerQueueViews(entry);
            return;
        }
    }

    private void RemoveComposerInterjectionChip(AgentInterjected interjected)
    {
        var attachments = interjected.Attachments ?? [];
        var index = -1;
        var fallback = -1;
        for (var i = 0; i < _composerQueue.Count; i++)
        {
            var entry = _composerQueue[i];
            if (!entry.IsInterjection)
            {
                continue;
            }

            if (!SameComposerTypedText(entry.Text, interjected.Text) || entry.Attachments.Count != attachments.Count)
            {
                continue;
            }

            var exact = true;
            for (var a = 0; a < attachments.Count; a++)
            {
                if (!ReferenceEquals(entry.Attachments[a], attachments[a]))
                {
                    exact = false;
                    break;
                }
            }

            if (exact)
            {
                index = i;
                break;
            }

            fallback = i;
        }

        if (index < 0)
        {
            index = fallback;
        }

        if (index >= 0)
        {
            var entry = _composerQueue[index];
            entry.InterjectionHandle = null;
            RemoveComposerQueueInbox(entry);
            _composerQueue.RemoveAt(index);
            DisposeComposerQueueViews(entry);
            RebuildComposerQueueChips();
        }
    }

    private static bool SameComposerTypedText(string chipText, string deliveredText) =>
        string.IsNullOrWhiteSpace(chipText)
            ? string.IsNullOrWhiteSpace(deliveredText)
            : string.Equals(chipText, deliveredText, StringComparison.Ordinal);

    private void ComposerSelectSuggestionCore(int index)
    {
        AcceptComposerSuggestion(index);
        ScheduleComposerDraftSave();
    }

    private void ComposerCompactContextCore()
    {
        _composerPopup = ForgeComposerPopupKind.None;
        if (_composerCompacting || _revertOperationRunning || _revertCommitStarting || _forkOperationRunning)
        {
            return;
        }

        if (_activeLiveSession is null || _activeLiveSessionReadOnly || _composerLocalCommandRunning)
        {
            return;
        }

        if (GetComposerCurrentConfiguredModel() is null)
        {
            _statusMessage = Loc.Instance["backend.providerConfig.noModels"];
            return;
        }

        if (_pendingRevert is { } pending &&
            string.Equals(pending.SessionId, _activeLiveSession.Id, StringComparison.Ordinal))
        {
            if (_revertCommitStarting)
            {
                return;
            }

            _revertCommitStarting = true;
            _ = CommitPendingRevertThenCompactAsync(pending);
            return;
        }

        BeginLiveCompaction();
    }

    private async Task CommitPendingRevertThenCompactAsync(ForgePendingRevert pending)
    {
        var startAfterCommit = false;
        try
        {
            if (!await CommitPendingRevertForSessionAsync(pending).ConfigureAwait(true))
            {
                return;
            }

            startAfterCommit = true;
        }
        finally
        {
            _revertCommitStarting = false;
            if (!startAfterCommit)
            {
                TryExitDeferredFloatingSwap();
            }
        }

        if (_composerDisposed || _composerCompacting || _activeLiveSession is not { } active ||
            !string.Equals(active.Id, pending.SessionId, StringComparison.Ordinal))
        {
            TryExitDeferredFloatingSwap();
            return;
        }

        BeginLiveCompaction();
        TryExitDeferredFloatingSwap();
    }

    private void OpenComposerInstructionPrefill(string fullText)
    {
        OpenOrFocusSettingsWindow(Loc.Instance["settings.mcp.row.cap.prompts"]);
        if (_settingsWindowApp is not null)
        {
            _settingsWindowApp.OpenNewPromptPrefilled(fullText);
            _statusMessage = "已在新指令模板中预填消息内容";
            return;
        }

        SaveComposerPromptPrefill(fullText);
    }

    private void SaveComposerPromptPrefill(string fullText)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(ForgeSettingsStore.UserForgeDirectory))
        {
            SetClipboard(fullText);
            _statusMessage = "已复制消息作为指令模板内容";
            return;
        }

        var dataDir = ForgeSettingsStore.UserForgeDirectory;

        try
        {
            var commandsDirectory = Path.Combine(dataDir, "commands");
            Directory.CreateDirectory(commandsDirectory);
            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var baseName = "instruction-" + stamp;
            var name = baseName;
            for (var n = 2; File.Exists(Path.Combine(commandsDirectory, name + ".md")); n++)
            {
                name = baseName + "-" + n.ToString(CultureInfo.InvariantCulture);
            }

            var path = Path.Combine(commandsDirectory, name + ".md");
            File.WriteAllText(path, fullText);
            _composerTemplates = null;
            _statusMessage = "已保存为指令模板：/" + name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("composer", "instruction template could not be saved: " + ex.Message, ex);
            _statusMessage = "保存指令失败：" + ex.Message;
        }
    }

    private void InitializeComposerForSessionSwitch()
    {
        var nextSessionId = _activeLiveSession?.Id ?? string.Empty;
        var savedPrevious = false;
        if (_backend is not null && !string.IsNullOrWhiteSpace(_composerDraftSessionId) &&
            !string.Equals(_composerDraftSessionId, nextSessionId, StringComparison.Ordinal))
        {
            var previousSessionId = _composerDraftSessionId;
            if (_sessionUiStates.ContainsKey(previousSessionId))
            {
                SaveComposerSessionStateForSwitch(previousSessionId);
                savedPrevious = true;
            }

            _composerDraftSaveGeneration++;
            PersistComposerDraftSnapshot(previousSessionId);
        }

        if (!savedPrevious)
        {
            DisposeCurrentComposerResources();
        }

        ResetComposerGlobalsToEmpty();
        _composerCompactionBuffer = null;
        _composerStateSessionId = nextSessionId;
        _composerDraftSessionId = nextSessionId;
        _composerHydratedSessionId = null;
        RefreshOrchestrationAndResources(GetComposerWorkingDirectory());
        var restored = _backend is not null && nextSessionId.Length > 0 &&
            _sessionUiStates.ContainsKey(nextSessionId) &&
            TryRestoreComposerSessionCache(nextSessionId);
        if (restored)
        {
            _composerHydratedSessionId = nextSessionId;
        }

        _isResourceInspectorOpen = false;
        _composerPromptsStale = false;
        _composerControl.Document = _composerEditor;
    }

    [Command]
    private void OpenResourcePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            OpenCodeFileTab(path, Path.GetFileName(path));
            _isResourceInspectorOpen = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ForgeLog.Warn("composer", "resource file could not be opened: " + ex.Message, ex);
            _statusMessage = "无法打开文件：" + ex.Message;
        }
    }

    [Command]
    private void ComposerPaste() => ComposerPasteCore();

    [Command]
    private void ComposerFileDrop() => ComposerFileDropCore();

    [Command]
    private void ComposerHistorySearchChanged() => ComposerHistorySearchChangedCore();

    [Command]
    private void ComposerOpenAttachment(int index) => _ = OpenComposerAttachmentAsync(index);

    [Command]
    private void ComposerOpenQueuedAttachment(int flatIndex) => _ = OpenComposerQueuedAttachmentAsync(flatIndex);

    [Command]
    private void ComposerWithdrawQueued(int index) => WithdrawComposerQueuedCore(index);

    [Command]
    private void ComposerDismissAttachmentError() => DismissComposerAttachmentError();

    internal void CloseResourceInspectorForTest()
    {
        _isResourceInspectorOpen = false;
        Invalidate();
    }

    [Command]
    private void CloseComposerImagePreview()
    {
        _isComposerImagePreviewOpen = false;
        _composerImagePreviewVersion++;
        _composerImagePreview?.Dispose();
        _composerImagePreview = null;
        _composerImagePreviewCaption = string.Empty;
    }

    private void RenderComposerComposerImagePreviewModal(Ui<Command> ui, ForgePalette p)
    {
        if (!_isComposerImagePreviewOpen || _composerImagePreview is null)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            string.IsNullOrWhiteSpace(_composerImagePreviewCaption) ? "图片预览" : _composerImagePreviewCaption,
            CloseComposerImagePreviewCommand,
            ForgeIcons.Close,
            width: 760f,
            id: "composer_image_preview_modal"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 560f))
            {
                ui.Image(_composerImagePreview)
                    .MaxWidth(720f)
                    .MaxHeight(520f)
                    .Fit(ImageFit.Contain)
                    .Decorative();
            }
        }
    }

    private void RestoreComposerSelectionForSession(SessionInfo? session, IReadOnlyList<TurnMetric>? metrics)
    {
        RestoreComposerAgentKind(session?.AgentKind);
        var restored = false;
        if (session?.Model is { Model.Length: > 0 } stored)
        {
            restored = RestoreComposerModelSelection(stored.Model, stored.ProviderId, stored.Thinking);
        }

        if (!restored && metrics is { Count: > 0 })
        {
            for (var i = metrics.Count - 1; i >= 0; i--)
            {
                var metric = metrics[i];
                if (!string.IsNullOrWhiteSpace(metric.Model) &&
                    RestoreComposerModelSelection(metric.Model, metric.Provider, metric.Effort))
                {
                    restored = true;
                    break;
                }
            }
        }

        if (!restored)
        {
            RefreshComposerContextWindow();
            SeedComposerCacheTtl();
            RefreshComposerQuota();
            RefreshComposerAttachmentGate();
            RebuildComposerModelRows();
        }

        if (session is not null &&
            !_activeLiveSessionReadOnly &&
            string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal) &&
            session.Model is not { Model.Length: > 0 })
        {
            PersistentComposerModelSelection();
        }
    }
}
