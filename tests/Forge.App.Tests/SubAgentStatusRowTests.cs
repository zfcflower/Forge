using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent panel's numbers live in the floating status row over the foot of its transcript: the round's own model line on
/// the left, the cache lifetime, the usage summary and the context gauge on the right. The breadcrumb above keeps only the
/// account window, and the composer strip keeps all of them — one control with a <c>Reads</c> scope instead of three copies of
/// the markup that drift apart.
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
