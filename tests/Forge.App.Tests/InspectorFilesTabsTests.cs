using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The inspector column's files and artifacts pages are one <see cref="TabGroupModel"/>: both tabs are drawn by the group's
/// chrome on the title row (the same strip TODO/评审/规格树 use), and the group - not a single panel - is what pins, folds and
/// floats. What these cases pin is that the two pages stay one unit: the strip holds both, the body follows the active one, and
/// a window of its own carries the whole group rather than the page it was opened from.
/// </summary>
[Collection("forge-app-ui")]
public sealed class InspectorFilesTabsTests
{
    [Fact]
    public Task The_title_row_carries_both_fixed_tabs_and_the_body_follows_the_active_one() => SharedUi.RunAsync(() =>
    {
        var files = new object();
        var artifacts = new object();
        using var layout = NewLayout(files, artifacts);
        var (window, host) = Place(layout);
        var chrome = ChromeOf(host, layout.InspectorFiles);

        // The tabs are the group's own chrome on the title row - not a button bar inside the page.
        Assert.True(chrome.ShowTabStrip);
        Assert.False(chrome.ShowTitle);
        var strip = StripOf(chrome, layout.InspectorFiles);
        Assert.Equal(
            [ShellStrings.WorkbenchFiles, InspectorStrings.ArtifactsTitle],
            HeadersOf(strip).Select(header => header.Model!.Title));
        Assert.Same(files, chrome.Body);

        // Switching pages goes through the same path a tab header click uses.
        layout.ActivateTabByUser(layout.ArtifactsTab);
        SharedUi.Settle(window);
        Assert.Same(artifacts, chrome.Body);
        Assert.True(HeadersOf(strip).Single(header => ReferenceEquals(header.Model, layout.ArtifactsTab)).IsActive);
        Assert.False(HeadersOf(strip).Single(header => ReferenceEquals(header.Model, layout.FilesTab)).IsActive);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_page_floats_alone_with_the_preview_beside_it_and_docks_back() => SharedUi.RunAsync(() =>
    {
        var files = new object();
        var artifacts = new object();
        using var layout = NewLayout(files, artifacts);
        var (window, host) = Place(layout);
        layout.OpenTab(layout.PreviewTabs, "file:a.cs", TabKind.FilePreview, new object(), "a.cs");
        SharedUi.Settle(window);

        // The files page floats: its own window, the preview column beside it, and the page leaves the docked strip.
        var item = layout.FloatTab(layout.FilesTab);
        SharedUi.Settle(window);
        var floating = Assert.Single(window.OwnedWindows);
        Assert.Same(layout.FilesTab, item.Tab);
        // A window that takes the preview column opens at the size that holds both columns.
        Assert.Equal(WorkbenchMetrics.FloatingFilesWidth, item.Geometry.Width);
        Assert.Equal(WorkbenchMetrics.FloatingFilesHeight, item.Geometry.Height);
        Assert.Same(layout.PreviewTabs, item.PreviewTabs);
        Assert.Same(files, BodyOf(floating));
        Assert.Contains(floating.GetVisualDescendants().OfType<PanelSplitter>(), splitter => splitter.Kind == PanelSplitterKind.Preview);
        // The group stays docked with the page that is left, and the preview column is gone from the region.
        Assert.True(layout.InspectorFiles.IsVisible);
        Assert.Equal(
            [layout.ArtifactsTab],
            StripOf(host, layout.InspectorFiles).GetVisualDescendants().OfType<TabHeaderView>()
                .Where(header => header.IsVisible)
                .Select(header => header.Model));
        Assert.False(layout.PreviewTabs.IsVisible);

        // The artifacts page floats on its own call; the preview column is already in another window, so it stays there.
        var second = Assert.Single(layout.Floating, candidate => ReferenceEquals(candidate.Tab, layout.FilesTab));
        layout.ActivateTabByUser(layout.ArtifactsTab);
        var artifactsItem = layout.FloatTab(layout.ArtifactsTab);
        SharedUi.Settle(window);
        Assert.Same(layout.ArtifactsTab, artifactsItem.Tab);
        Assert.Null(artifactsItem.PreviewTabs);
        // It floats alone, so it takes the plain tab window size.
        Assert.Equal(WorkbenchMetrics.FloatingTabWidth, artifactsItem.Geometry.Width);

        // Both pages floating leaves the docked group with nothing to show, so it leaves the layout instead of an empty strip.
        Assert.False(layout.InspectorFiles.IsVisible);
        Assert.Equal(0, ChromeOf(host, layout.InspectorFiles).Bounds.Width);

        layout.Dock(second);
        layout.Dock(artifactsItem);
        SharedUi.Settle(window);
        Assert.Empty(layout.Floating);
        Assert.True(layout.InspectorFiles.IsVisible);
        Assert.True(layout.PreviewTabs.IsVisible);
        Assert.Same(artifacts, ChromeOf(host, layout.InspectorFiles).Body);

        // Whichever page is floated first takes the preview column with it - the artifacts page exactly like the files page.
        layout.ActivateTabByUser(layout.ArtifactsTab);
        var artifactsFirst = layout.FloatTab(layout.ArtifactsTab);
        SharedUi.Settle(window);
        Assert.Same(layout.PreviewTabs, artifactsFirst.PreviewTabs);
        Assert.Equal(WorkbenchMetrics.FloatingFilesWidth, artifactsFirst.Geometry.Width);
        Assert.Same(artifacts, BodyOf(Assert.Single(window.OwnedWindows)));
        layout.Dock(artifactsFirst);
        SharedUi.Settle(window);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public void A_stored_floating_window_keyed_on_the_old_files_panel_reopens_as_the_files_page()
    {
        using var layout = NewLayout(new object(), new object());
        var snapshot = new LayoutSnapshot
        {
            Floating =
            [
                new FloatingSnapshot { Id = WorkbenchIds.InspectorFiles, X = 120, Y = 80, Width = 900, Height = 600 },
            ],
        };

        layout.ApplyFloating(snapshot);

        // The value is the one the files panel was keyed on, so a layout saved before the group restores onto its files page,
        // still with the preview column that page used to travel with.
        var item = Assert.Single(layout.Floating);
        Assert.Same(layout.FilesTab, item.Tab);
        Assert.Same(layout.PreviewTabs, item.PreviewTabs);
        Assert.Equal(900, item.Geometry.Width);
        Assert.True(layout.FilesTab.IsFloating);
        Assert.False(layout.PreviewTabs.IsVisible);
    }

    [Fact]
    public Task Rekeying_a_floated_preview_tab_keeps_its_window_and_a_later_preview_gets_its_own() => SharedUi.RunAsync(() =>
    {
        using var layout = NewLayout(new object(), new object());
        var (window, _) = Place(layout);
        const string preview = "preview-file";
        var first = layout.OpenTab(layout.PreviewTabs, preview, TabKind.FilePreview, new object(), "a.cs");
        SharedUi.Settle(window);
        var floated = layout.FloatTab(first);
        SharedUi.Settle(window);
        var firstWindow = Assert.Single(window.OwnedWindows);

        // Editing the preview file rekeys its tab to the pinned id while its window is open.
        layout.RekeyTab(first, "file:a.cs");
        SharedUi.Settle(window);
        Assert.Same(firstWindow, Assert.Single(window.OwnedWindows));
        Assert.Same(floated, Assert.Single(layout.Floating));
        Assert.Equal("file:a.cs", floated.Id);

        // A second preview file floats in a window of its own: the rekeyed window is neither duplicated nor torn down.
        var second = layout.OpenTab(layout.PreviewTabs, preview, TabKind.FilePreview, new object(), "b.cs");
        SharedUi.Settle(window);
        var secondItem = layout.FloatTab(second);
        SharedUi.Settle(window);
        Assert.Equal(2, window.OwnedWindows.Count);
        Assert.Contains(firstWindow, window.OwnedWindows);
        Assert.Contains(layout.Floating, item => ReferenceEquals(item, secondItem));
        Assert.Equal(2, layout.Floating.Count);

        window.Close();
        return Task.CompletedTask;
    });

    private static WorkbenchLayout NewLayout(object files, object artifacts) =>
        new(new object(), files, artifacts, new object(), new object(), new object());

    private static (Window Window, WorkbenchHost Host) Place(WorkbenchLayout layout)
    {
        var host = new WorkbenchHost { Layout = layout };
        var window = new Window { Width = 1200, Height = 800, Content = host };
        window.Show();
        SharedUi.Settle(window);
        return (window, host);
    }

    private static PanelChrome ChromeOf(WorkbenchHost host, TabGroupModel group) =>
        host.GetVisualDescendants()
            .OfType<PanelChrome>()
            .Single(chrome => ReferenceEquals(chrome.Model, group));

    private static PanelTabStrip StripOf(Visual root, TabGroupModel group) =>
        root.GetVisualDescendants()
            .OfType<PanelTabStrip>()
            .Single(strip => ReferenceEquals(strip.Group, group));

    private static List<TabHeaderView> HeadersOf(PanelTabStrip strip) =>
        [.. strip.GetVisualDescendants().OfType<TabHeaderView>()];

    /// <summary>
    /// The page the floating window shows: the shell's body is the page itself, or the two-column grid whose last column is
    /// the page (the preview sits to its left).
    /// </summary>
    private static object? BodyOf(Window floating)
    {
        var shell = Assert.IsType<Forge.App.Workbench.Controls.WindowShell>(floating.Content);
        return shell.Body is Grid grid
            ? grid.GetVisualDescendants().OfType<ContentControl>().Last(control => control.Content is not null).Content
            : ((ContentControl)shell.Body!).Content;
    }
}
