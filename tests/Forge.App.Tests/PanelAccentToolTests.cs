using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A panel's primary action - the one tool the title bar inks in the accent colour - is the last thing on its row: it is
/// drawn after every chrome key, not first among the tools.
/// </summary>
[Collection("forge-app-ui")]
public sealed class PanelAccentToolTests
{
    [Fact]
    public Task The_accent_tool_sits_after_the_chrome_keys_on_the_title_row() => SharedUi.RunAsync(() =>
    {
        using var layout = new WorkbenchLayout(
            new object(), new object(), new object(), new object(), new object(), new object());
        var ordinary = new PanelToolButton("probe-ordinary", "refresh", "IconRefresh", new RelayCommand(() => { }));
        var accent = new PanelToolButton("probe-accent", "add", "IconPlus", new RelayCommand(() => { })) { IsAccent = true };
        layout.ProjectPanel.HeaderTools.Add(ordinary);
        layout.ProjectPanel.HeaderTools.Add(accent);

        var host = new WorkbenchHost { Layout = layout };
        var window = new Window { Width = 1200, Height = 800, Content = host };
        window.Show();
        SharedUi.Settle(window);

        var chrome = host.GetVisualDescendants().OfType<PanelChrome>()
            .Single(candidate => ReferenceEquals(candidate.Model, layout.ProjectPanel));
        var row = chrome.GetVisualDescendants().OfType<PanelIconButton>()
            .Where(button => button.IsEffectivelyVisible)
            .ToArray();
        var accentButton = Assert.Single(row, button => button.Bounds.Width > 0 && Is(button, "probe-accent"));
        var ordinaryButton = Assert.Single(row, button => Is(button, "probe-ordinary"));
        var pin = Assert.Single(row, button => Is(button, "panel-" + WorkbenchIds.ProjectPanel + "-pin"));

        Assert.True(
            X(ordinaryButton, window) < X(pin, window),
            $"an ordinary tool moved right of the chrome keys: {X(ordinaryButton, window)} vs {X(pin, window)}");
        Assert.True(
            X(accentButton, window) > X(pin, window),
            $"the accent tool is not right of the chrome keys: {X(accentButton, window)} vs {X(pin, window)}");
        Assert.Same(accentButton, row[^1]);

        window.Close();
        return Task.CompletedTask;
    });

    private static bool Is(PanelIconButton button, string id) =>
        Avalonia.Automation.AutomationProperties.GetAutomationId(button) == id;

    private static double X(Visual visual, Visual root) =>
        visual.TranslatePoint(default, root)!.Value.X;
}
