using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Picking a row of the bottom group's finished-agent menu opens that agent's read-only tab and closes the menu. The rows
/// are the shared <see cref="MenuRow"/> decorator, not buttons, so a handler that reads the picked agent off a
/// <c>Button</c> gets nothing: the row lights up under the pointer and the pick goes nowhere.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentHistoryPickTests
{
    [Fact]
    public Task Picking_a_row_opens_that_agent_and_closes_the_menu() => SharedUi.RunAsync(() =>
    {
        var agent = FinishedAgent();
        SubAgentViewModel? opened = null;
        var menu = new FinishedSubAgentsViewModel();
        menu.Bind([agent], picked => opened = picked);

        var view = new FinishedSubAgentsHeaderView { DataContext = menu };
        var button = Assert.IsType<Button>(view.FindControl<Button>("MenuButton"));
        var flyout = Assert.IsType<Flyout>(button.Flyout);
        var window = new Window { Width = 400, Height = 260, Content = view };
        window.Show();
        SharedUi.Settle(window);

        // The menu the user actually sees: opened from the title bar's own button, so its rows live in the flyout's popup.
        flyout.ShowAt(button);
        SharedUi.Settle(window);
        Assert.True(flyout.IsOpen);
        var row = Assert.Single(window.GetVisualDescendants().OfType<MenuRow>());

        // The click the user makes on a row of the open menu.
        var centre = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        window.MouseDown(centre!.Value, MouseButton.Left);
        window.MouseUp(centre!.Value, MouseButton.Left);
        SharedUi.Settle(window);

        Assert.Same(agent, opened);
        Assert.False(flyout.IsOpen);

        window.Close();
        return Task.CompletedTask;
    });

    private static SubAgentViewModel FinishedAgent() => new(
        sessionId: "session-1",
        agentId: "agent-1",
        childSessionId: "child-session-1",
        kind: "Worker",
        task: "Say hi.",
        model: "test-model",
        stopRequested: null,
        parentAgentId: "root");
}
