using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Storage;
using Xunit;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// The strip's readings that used to mislead: the context gauge labelled an unmeasured session "0%" (unknown is not
/// zero), the cache-lifetime chip stayed hidden until the first request even though the provider's configuration is
/// readable without one, and the two hover lines (the gauge's and the usage chip's) were evaluated once and then described
/// an older session forever. Everything but the last pair is observable on <see cref="SessionInstrumentsViewModel"/>
/// without a view.
/// </summary>
[Collection("forge-app-ui")]
public class InstrumentsReadingTests
{
    /// <summary>The strip's null-object sources with the one reading a reopened session needs before its first request.</summary>
    private sealed class ConfiguredTtlSources(string? ttl, int? window = null, int? ceiling = null) : ISessionInstrumentSources
    {
        private readonly EmptySessionInstrumentSources empty = EmptySessionInstrumentSources.Instance;

        public string? PromptCacheTtl(string? providerId) => ttl;

        public int? CompactionWindow(string modelId, string? providerId = null) => window;

        public int? CompactionCeiling(string modelId, string? providerId = null) => ceiling;

        public bool McpFailed() => empty.McpFailed();

        public event Action? McpStateChanged
        {
            add { }
            remove { }
        }

        public ModelMetadata ModelMetadata(string modelId, string? providerId = null) => empty.ModelMetadata(modelId, providerId);

        public Task<SessionTurnHistory> TurnHistoryAsync(string sessionId, CancellationToken ct, int? maxTurnExclusive = null) =>
            empty.TurnHistoryAsync(sessionId, ct, maxTurnExclusive);

        public TurnMetricsRecorder? TurnMetricsRecorder => empty.TurnMetricsRecorder;

        public ITurnMetricsStore? TurnMetrics => empty.TurnMetrics;
    }

    private static SessionInstrumentsViewModel Strip(string? ttl, int? window = null, int? ceiling = null) => new(
        new SessionInfo("test-session", @"C:\nowhere", "Test", DateTimeOffset.UnixEpoch),
        new ConfiguredTtlSources(ttl, window, ceiling),
        static () => "test-model",
        static () => "test-provider");

    [Fact]
    public void An_unmeasured_context_reads_as_unknown_not_zero()
    {
        using var strip = Strip(ttl: null);

        // Before any request: the label says unknown, and the tooltip says it is pending rather than measuring anything.
        Assert.Equal("—", strip.ContextLabel);
        Assert.Equal(InstrumentsStrings.SessionStripContextTooltipPending, strip.ContextTooltip);
        Assert.Equal(0, strip.ContextPercent);

        // Once a request reports the numbers, the label carries them; the pending wording is gone.
        strip.NoteContext("root", 1_000, 2_000, 1_600);
        Assert.Equal("1k/1.6k · 63%", strip.ContextLabel);
        Assert.Equal(63, strip.ContextPercent);
        Assert.DoesNotContain(InstrumentsStrings.SessionStripContextTooltipPending, strip.ContextTooltip);
    }

    [Fact]
    public void The_gauge_fills_against_the_compaction_ceiling_and_keeps_the_window_in_its_tooltip()
    {
        using var strip = Strip(ttl: null);

        // Half way to the compaction ceiling (1 600), not to the input window (2 000): 800 / 1 600 = 50%.
        strip.NoteContext("root", 800, 2_000, 1_600);
        Assert.Equal("800/1.6k · 50%", strip.ContextLabel);
        Assert.Equal(50, strip.ContextPercent);

        // The hover line still reports the input window and the trigger's share of it.
        Assert.Contains("2k", strip.ContextTooltip);
        Assert.Contains("40%", strip.ContextTooltip);
        Assert.Contains("80%", strip.ContextTooltip);

        // Warning starts 10 percentage points of the window below the ceiling (1 400) and Over at the ceiling.
        strip.NoteContext("root", 1_400, 2_000, 1_600);
        Assert.True(strip.IsContextWarning);
        Assert.False(strip.IsContextOver);
        strip.NoteContext("root", 1_600, 2_000, 1_600);
        Assert.Equal(100, strip.ContextPercent);
        Assert.True(strip.IsContextOver);
        Assert.False(strip.IsContextWarning);
    }

    [Fact]
    public void Percentages_round_half_away_from_zero_consistently_with_the_segments()
    {
        using var strip = Strip(ttl: null);

        // 200 / 1 600 = 12.5%: both the reading and the five-segment gauge round it up (13% and one segment).
        strip.NoteContext("root", 200, 2_000, 1_600);
        Assert.Equal(13, strip.ContextPercent);
        Assert.Equal("200/1.6k · 13%", strip.ContextLabel);
        Assert.Equal(1, strip.ContextSegments.Count(segment => segment.IsFilled));
    }

    [Fact]
    public void A_reopened_session_seeds_the_gauge_from_its_last_measured_context()
    {
        using var strip = Strip(ttl: null, window: 2_000, ceiling: 1_600);

        strip.SeedHistory(new TokenUsage(100, 10, 0, 0, 0), contextTokens: 1_200);
        Assert.Equal("1.2k/1.6k · 75%", strip.ContextLabel);
        Assert.Equal(75, strip.ContextPercent);

        // Without a measured context it still reads unknown until a request reports one.
        using var fresh = Strip(ttl: null, window: 2_000, ceiling: 1_600);
        fresh.SeedHistory(new TokenUsage(100, 10, 0, 0, 0));
        Assert.Equal("—", fresh.ContextLabel);
    }

    [Fact]
    public void Refresh_counters_re_reads_the_gauge_window_and_ceiling_for_the_current_model()
    {
        var window = 2_000;
        var ceiling = 1_600;
        using var strip = new SessionInstrumentsViewModel(
            new SessionInfo("test-session", @"C:\nowhere", "Test", DateTimeOffset.UnixEpoch),
            new LiveWindowSources(() => window, () => ceiling),
            static () => "test-model",
            static () => "test-provider");

        strip.NoteContext("root", 1_200, 2_000, 1_600);
        Assert.Equal("1.2k/1.6k · 75%", strip.ContextLabel);

        window = 4_000;
        ceiling = 3_200;
        strip.RefreshCounters();
        Assert.Equal("1.2k/3.2k · 38%", strip.ContextLabel);
        Assert.Equal(38, strip.ContextPercent);

        // A model whose window is unknown drops back to the token count alone.
        window = 0;
        ceiling = 0;
        strip.RefreshCounters();
        Assert.Equal("1.2k", strip.ContextLabel);
        Assert.False(strip.HasContextWindow);
    }

    private sealed class LiveWindowSources(Func<int?> window, Func<int?> ceiling) : ISessionInstrumentSources
    {
        private readonly EmptySessionInstrumentSources empty = EmptySessionInstrumentSources.Instance;

        public string? PromptCacheTtl(string? providerId) => null;

        public int? CompactionWindow(string modelId, string? providerId = null) => window();

        public int? CompactionCeiling(string modelId, string? providerId = null) => ceiling();

        public bool McpFailed() => empty.McpFailed();

        public event Action? McpStateChanged
        {
            add { }
            remove { }
        }

        public ModelMetadata ModelMetadata(string modelId, string? providerId = null) => empty.ModelMetadata(modelId, providerId);

        public Task<SessionTurnHistory> TurnHistoryAsync(string sessionId, CancellationToken ct, int? maxTurnExclusive = null) =>
            empty.TurnHistoryAsync(sessionId, ct, maxTurnExclusive);

        public TurnMetricsRecorder? TurnMetricsRecorder => empty.TurnMetricsRecorder;

        public ITurnMetricsStore? TurnMetrics => empty.TurnMetrics;
    }

    [Fact]
    public void The_summary_counts_this_windows_own_clock_as_turns_end()
    {
        using var strip = Strip(ttl: null);

        // Nothing ended yet: the duration is unknown, not zero.
        Assert.Equal(UsageStrings.UsageSummaryUnknown, strip.UsageDurationText);

        // Two turns this window watched end: 30 seconds and 2 minutes. Their stored rows are excluded from the history
        // read by the cutoff, so the live side is the only place their clock can come from.
        strip.NoteTurnEnded(1, TimeSpan.FromSeconds(30));
        strip.NoteTurnEnded(2, TimeSpan.FromMinutes(2));
        Assert.Equal("2 分 30 秒", strip.UsageDurationText);
        Assert.Equal("2", strip.UsageTurnsText);

        // A turn that never measured a clock counts as a turn and adds nothing to the duration.
        strip.NoteTurnEnded(3);
        Assert.Equal("2 分 30 秒", strip.UsageDurationText);
        Assert.Equal("3", strip.UsageTurnsText);
    }

    [Fact]
    public void The_cache_lifetime_chip_shows_the_configuration_before_any_request_and_keeps_the_measured_value()
    {
        using var strip = Strip(ttl: "5m");

        // A freshly opened session answers from the provider's config - no first request needed.
        Assert.True(strip.HasCacheTtl);
        Assert.Contains("5m", strip.CacheTtlText);

        // The first request reports the ttl that actually went out, and that value owns the chip from here on.
        strip.NoteCacheTtl("1h");
        Assert.Contains("1h", strip.CacheTtlText);

        // A later counter refresh re-reads the configuration, but never over what a request measured.
        strip.RefreshCounters();
        Assert.Contains("1h", strip.CacheTtlText);
    }

    [Fact]
    public void A_provider_without_a_configured_lifetime_shows_no_chip_before_any_request()
    {
        using var strip = Strip(ttl: null);
        Assert.False(strip.HasCacheTtl);
        Assert.Equal(string.Empty, strip.CacheTtlText);
    }

    /// <summary>
    /// Every hover line of the readings is the reading itself, rebuilt after the number under it moves: the gauge's line
    /// is composed by the control (the numbers plus what a click does on this host), and the usage chip's line is the
    /// session's cumulative token line - the one the group already carried. Both hosts render this control, so both read
    /// the same two lines.
    /// </summary>
    [Fact]
    public Task Every_hover_line_follows_the_reading_it_describes() => SharedUi.RunAsync(() =>
    {
        using var strip = Strip(ttl: null);
        var compact = new RelayCommand(static () => { });
        var view = new InstrumentReadingsView { DataContext = strip, CompactCommand = compact };
        var window = new Window { Width = 900, Height = 200, Content = view };
        window.Show();
        SharedUi.Settle(window);
        var gauge = ByAutomationId(view, "strip-context-compact");
        var chip = ByAutomationId(view, "strip-usage-summary");

        // Before the first request the gauge says the measurement is pending; the strip host's click is promised.
        Assert.Equal(
            InstrumentsStrings.SessionStripContextTooltipPending + "\n" + InstrumentsStrings.SessionStripContextCompactHint,
            TipText(gauge));

        // A measurement arrives: the line carries it, not the pending wording.
        strip.NoteContext("root", 62_000, 136_000, 115_600);
        SharedUi.Settle(window);
        Assert.Equal(strip.ContextTooltip + "\n" + InstrumentsStrings.SessionStripContextCompactHint, TipText(gauge));
        Assert.Contains("62k", TipText(gauge));

        // The other host has no manual compaction, and the line says so instead of promising a click.
        view.CompactCommand = null;
        SharedUi.Settle(window);
        Assert.Equal(strip.ContextTooltip + "\n" + InstrumentsStrings.SessionStripContextAutoHint, TipText(gauge));

        // The usage chip's hover line is the cumulative token line, so a finished turn shows up in it.
        Assert.Equal(strip.UsageTooltip, TipText(chip));
        strip.AddTurn("root", new TokenUsage(1_200, 300, 1_000, 0, 0));
        SharedUi.Settle(window);
        Assert.Equal(strip.UsageTooltip, TipText(chip));
        Assert.Contains("↑1.2k ↓300", TipText(chip));

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The control the automation id names, as the tests' handle on the two hover lines.</summary>
    private static Control ByAutomationId(Control root, string id) =>
        root.GetVisualDescendants().OfType<Control>().First(c => AutomationProperties.GetAutomationId(c) == id);

    /// <summary>The tip's text: a plain string tip, or the block this control owns and rewrites.</summary>
    private static string TipText(Control control) => ToolTip.GetTip(control) switch
    {
        string text => text,
        TextBlock block => block.Text ?? string.Empty,
        { } other => other.ToString() ?? string.Empty,
        _ => string.Empty,
    };
}
