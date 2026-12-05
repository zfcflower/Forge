using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An active tab is a plate: filled with its own panel's body colour and framed, standing on the title bar's bottom line.
/// The silhouette therefore only reads where a region's body is a step away from the chrome it sits on. A side panel used
/// to paint <c>SidebarBackgroundBrush</c>, which in the light theme is the chrome colour itself, so the inspector's tab
/// groups (files/artifacts, TODO/review/specs) drew a fill nobody could see and an active tab looked like a bare hairline —
/// while the main region, on the card's white, showed the tab plainly. Every region owes its active tab a body colour.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TabPlateContrastTests
{
    [Fact]
    public Task Every_region_paints_its_active_tab_off_the_chrome() => SharedUi.RunAsync(() =>
    {
        using var layout = new WorkbenchLayout(new object(), new object(), new object(), new object(), new object(), new object());
        // The main group starts on the home page, which holds no tab: open one so its strip has an active tab to draw.
        layout.OpenTab(layout.MainTabs, "session:1", TabKind.Session, new object(), "会话");

        var host = new WorkbenchHost { Layout = layout };
        var window = new Window { Width = 1200, Height = 800, Content = host };
        window.Show();
        SharedUi.Settle(window);

        Assert.True(window.TryFindResource("PanelTitleBarBrush", window.ActualThemeVariant, out var chromeResource), "missing resource: PanelTitleBarBrush");
        var chrome = Assert.IsAssignableFrom<ISolidColorBrush>(chromeResource).Color;

        // One active tab per visible group: the main region's session, plus the inspector's files and tools groups. The
        // bottom group holds nothing and the preview group is closed, so neither has a tab to judge here.
        var plates = host.GetVisualDescendants()
            .OfType<TabHeaderView>()
            .Where(header => header.IsActive)
            .Select(header => (Header: header, Panel: header.GetVisualAncestors().OfType<PanelChrome>().First()))
            .ToArray();
        Assert.Equal(3, plates.Length);

        foreach (var (header, panel) in plates)
        {
            var title = header.Model?.Title;

            // The plate's fill is the panel's own body colour, so the tab merges into the body below it - and that colour
            // is a step off the chrome, or the plate and the bar are one surface and no tab reads.
            Assert.Same(panel.Background, header.Background);
            var fill = Assert.IsAssignableFrom<ISolidColorBrush>(header.Background);
            Assert.True(
                fill.Color != chrome,
                $"the active tab '{title}' of {panel.Model?.Id} fills with the chrome colour {chrome}: no plate shows");

            // And it is framed, so the plate is outlined even where the fill's step is slight.
            Assert.NotNull(header.BorderBrush);
        }

        window.Close();
        return Task.CompletedTask;
    });
}
