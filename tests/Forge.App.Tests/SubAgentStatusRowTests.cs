using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent panel's numbers live in the status row at the panel's own foot: the round's own model line on the left, the
/// cache lifetime, the usage summary and the context gauge on the right. The breadcrumb above keeps only the account window, and
/// the composer strip keeps all of them — one control with a <c>Reads</c> scope instead of three copies of the markup that drift
/// apart. The row itself is the panel's band, not a card floating over the transcript (forge-app-sessions/R10).
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentStatusRowTests
{
    // forge-app-sessions/R10
    [Fact]
    public Task Each_host_shows_exactly_the_readings_it_asks_for() => SharedUi.RunAsync(() =>
    {
        Assert.Equal(
            ["reading-cache", "reading-context", "reading-quota", "reading-usage"],
            SectionsShown(Show(InstrumentReading.All)));

        // A sub-agent's breadcrumb: the account window of the child, nothing of a round.
        Assert.Equal(["reading-quota"], SectionsShown(Show(InstrumentReading.Quota)));

        // The status row: everything that belongs to the round it describes, and never the quota.
        Assert.Equal(
            ["reading-cache", "reading-context", "reading-usage"],
            SectionsShown(Show(InstrumentReading.Cache | InstrumentReading.Usage | InstrumentReading.Context)));
        return Task.CompletedTask;
    });

    /// <summary>
    /// The status row's left half names the round it describes: its model, then its clock. It is the line that used to sit above
    /// the round's task bubble, so it has to appear with the round, keep moving while the round runs, and freeze once it ended.
    /// </summary>
    // forge-app-sessions/R10
    [Fact]
    public Task The_status_row_names_the_model_of_the_round_it_belongs_to() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        Assert.False(transcript.HasRoundHeader, "an empty transcript names no round");
        Assert.Equal(string.Empty, transcript.RoundHeader);

        var raised = 0;
        transcript.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TranscriptViewModel.RoundHeader))
            {
                raised++;
            }
        };

        var card = transcript.BeginTurn(DateTimeOffset.Now);
        Assert.True(transcript.HasRoundHeader);
        Assert.True(raised > 0, "the row re-reads its line when a round begins");

        card.NoteModel("probe", "kimi-k2", ThinkingEffort.High);
        Assert.StartsWith("probe/kimi-k2:high · ", transcript.RoundHeader);

        // The one-second clock keeps the running line current; a finished round stops re-reading its frozen time.
        var ticks = raised;
        card.TickTurnClock();
        Assert.True(raised > ticks, "a running round ticks its line");

        card.Finish(TimeSpan.FromSeconds(3), null);
        var frozen = raised;
        card.TickTurnClock();
        Assert.Equal(frozen, raised);
        Assert.StartsWith("probe/kimi-k2:high · ", transcript.RoundHeader);
        return Task.CompletedTask;
    });

    /// <summary>
    /// The row is the panel's foot band, not a card floating over the transcript: 28 px, the files panel's git row fill and its
    /// one hairline (on the top edge, because the body is above it), full width, and the model line and the readings sit on the
    /// row itself. A nested rounded surface is exactly what the floating pill was, so there may be none.
    /// </summary>
    // forge-app-sessions/R10
    [Fact]
    public Task The_status_row_is_the_panels_foot_band_and_holds_its_readings_directly() => SharedUi.RunAsync(() =>
    {
        var agent = new SubAgentViewModel("session", "Worker-3", "child", "Worker", "go fix the failing test", "m", null);
        var view = new SubAgentView { DataContext = agent };
        var window = new Window { Width = 640, Height = 420, Content = view };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var band = window.GetVisualDescendants().OfType<Border>()
                .Single(border => AutomationProperties.GetAutomationId(border) == "subagent-status");

            Assert.Equal(28, band.Bounds.Height);
            Assert.Equal(Color(Resource(window, "PanelBandBrush")), Color(band.Background));
            Assert.Equal(Color(Resource(window, "BorderBrush")), Color(band.BorderBrush));
            Assert.Equal(new Thickness(0, 1, 0, 0), band.BorderThickness);

            // Docked, not floating: it spans the panel and ends on the panel's own bottom edge.
            var origin = band.TranslatePoint(default, view)!.Value;
            Assert.Equal(view.Bounds.Width, band.Bounds.Width, 1);
            Assert.Equal(view.Bounds.Height, origin.Y + band.Bounds.Height, 1);

            // The round's model line is a child of the band itself, and nothing between them draws a second surface.
            var model = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>()
                .Single(block => AutomationProperties.GetAutomationId(block) == "subagent-status-model");
            Assert.Same(band, model.GetVisualAncestors().OfType<Border>().First());
            Assert.DoesNotContain(band.GetVisualDescendants().OfType<Border>(), border => border.CornerRadius != default);

            // The readings are on the row too, and the usage chip keeps the 24 px box every band row centres.
            var readings = band.GetVisualDescendants().OfType<InstrumentReadingsView>().Single();
            Assert.Equal(24, readings.GetVisualDescendants().OfType<Button>().First().Bounds.Height, 1);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>The readings control in a window of its own, showing <paramref name="reads"/>.</summary>
    private static Window Show(InstrumentReading reads)
    {
        var view = new InstrumentReadingsView
        {
            Reads = reads,
            DataContext = new SessionInstrumentsViewModel(
                new SessionInfo("test-session", @"C:\nowhere", "Test", DateTimeOffset.UnixEpoch),
                EmptySessionInstrumentSources.Instance,
                static () => "test-model"),
        };
        var window = new Window { Width = 900, Height = 200, Content = view };
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    private static ISolidColorBrush Resource(Control context, string key) =>
        context.TryFindResource(key, context.ActualThemeVariant, out var value) && value is ISolidColorBrush brush
            ? brush
            : throw new InvalidOperationException("no resource " + key);

    private static Color Color(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    /// <summary>The readings sections the window really shows: the part each one stands for, by the id it carries.</summary>
    private static List<string> SectionsShown(Window window)
    {
        try
        {
            return window.GetVisualDescendants()
                .OfType<Control>()
                .Where(control => control.IsEffectivelyVisible)
                .Select(AutomationProperties.GetAutomationId)
                .OfType<string>()
                .Where(id => id is "reading-quota" or "reading-cache" or "reading-usage" or "reading-context")
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        finally
        {
            window.Close();
        }
    }
}
