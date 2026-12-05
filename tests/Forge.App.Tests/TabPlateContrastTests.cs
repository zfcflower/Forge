using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An active tab is a plate: filled with the surface its strip sits on and framed, standing on the title bar's bottom line.
/// The silhouette therefore only reads where that surface is a step away from the chrome. A side panel used to paint
/// <c>SidebarBackgroundBrush</c>, which in the light theme is the chrome colour itself, so the inspector's tab groups
/// (files/artifacts, TODO/review/specs) drew a fill nobody could see and an active tab looked like a bare hairline — while
/// the main region, on the card's white, showed the tab plainly. A tab group now takes the card colour wherever it is; a
/// panel with no tabs keeps the side column's rail. The fill used to be looked up through a <c>PanelChrome</c> ancestor,
/// which left the floating window's preview tab — it has no panel above it — unfilled in both themes.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TabPlateContrastTests
{
    [Fact]
    public Task Every_region_paints_its_active_tab_off_the_chrome() => SharedUi.RunAsync(() =>
    {
        using var layout = NewLayout();
        // The main group starts on the home page, which holds no tab: open one so its strip has an active tab to draw.
        layout.OpenTab(layout.MainTabs, "session:1", TabKind.Session, new object(), "会话");

        var host = new WorkbenchHost { Layout = layout };
        var window = new Window { Width = 1200, Height = 800, Content = host };
        window.Show();
        SharedUi.Settle(window);

        var chrome = Colour(window, "PanelTitleBarBrush");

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
            // The plate's fill is the panel's own body colour, so the tab merges into the body below it - and that colour
            // is a step off the chrome, or the plate and the bar are one surface and no tab reads.
            Assert.Same(panel.Background, header.Background);
            var fill = Assert.IsAssignableFrom<ISolidColorBrush>(header.Background);
            Assert.True(
                fill.Color != chrome,
                $"the active tab '{header.Model?.Title}' of {panel.Model?.Id} fills with the chrome colour {chrome}: no plate shows");

            // And it is framed, so the plate is outlined even where the fill's step is slight.
            Assert.NotNull(header.BorderBrush);
        }

        // A panel with no tabs keeps the side column's rail: only a tab group needs a body of its own under its tabs.
        var project = host.GetVisualDescendants()
            .OfType<PanelChrome>()
            .Single(chromeControl => ReferenceEquals(chromeControl.Model, layout.ProjectPanel));
        Assert.False(project.ShowTabStrip);
        Assert.True(
            window.TryFindResource("SidebarBackgroundBrush", window.ActualThemeVariant, out var rail),
            "missing resource: SidebarBackgroundBrush");
        Assert.Same(rail, project.Background);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_preview_tab_in_the_floating_window_fills_with_the_windows_body() => SharedUi.RunAsync(() =>
    {
        using var layout = NewLayout();
        layout.OpenTab(layout.PreviewTabs, "file:1", TabKind.FilePreview, new object(), "a.cs");
        var page = layout.InspectorFiles.Tabs[0];
        var window = new FloatingPanelWindow(
            layout,
            new FloatingItem(page, layout.PreviewTabs, new FloatGeometry(120, 120, 900, 640, false)));
        window.Show();
        SharedUi.Settle(window);

        var strip = window.GetVisualDescendants()
            .OfType<PanelTabStrip>()
            .Single(candidate => ReferenceEquals(candidate.Group, layout.PreviewTabs));
        var active = strip.GetVisualDescendants().OfType<TabHeaderView>().Single(header => header.IsActive);

        // The strip carries the body colour this window draws under it; the tab's own fill is that colour, not nothing.
        Assert.Same(ColourResource(window, "CardBackgroundBrush"), strip.Background);
        Assert.Same(strip.Background, active.Background);
        Assert.True(Colour(window, "CardBackgroundBrush") != Colour(window, "PanelTitleBarBrush"));
        Assert.NotNull(active.BorderBrush);

        window.CloseWithoutDocking();
        return Task.CompletedTask;
    });

    private static WorkbenchLayout NewLayout() =>
        new(new object(), new object(), new object(), new object(), new object(), new object());

    private static Color Colour(TopLevel anchor, string key) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(ColourResource(anchor, key)).Color;

    private static object ColourResource(TopLevel anchor, string key) =>
        anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value) && value is not null
            ? value
            : throw new InvalidOperationException("missing resource: " + key);
}
