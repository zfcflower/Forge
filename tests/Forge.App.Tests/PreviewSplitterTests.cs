using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.Workbench;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The line between the preview column and the files column is one draggable <see cref="PanelSplitter"/> in both hosts. Two
/// things break it silently: the line has to take the side the preview column sits on (a swapped region order puts the
/// preview to the right of the files column, and the drag then subtracts), and the floating files window has to give it a
/// real splitter at all - it used to paint a 1 px border, which is why that window's gap could not be dragged.
/// </summary>
[Collection("forge-app-ui")]
public sealed class PreviewSplitterTests
{
    [Fact]
    public Task The_floating_files_window_drags_its_preview_splitter() => SharedUi.RunAsync(() =>
    {
        using var layout = NewLayout();
        layout.OpenTab(layout.PreviewTabs, "file:a.cs", TabKind.FilePreview, new object(), "a.cs");
        var (window, _) = Place(layout);

        layout.FloatTab(layout.FilesTab);
        SharedUi.Settle(window);
        var floating = window.OwnedWindows.Single();
        var splitter = floating.GetVisualDescendants().OfType<PanelSplitter>().Single();
        Assert.Equal(PanelSplitterKind.Preview, splitter.Kind);
        Assert.True(splitter.IsVertical);

        // The 6 px band straddles the 1 px line, so the columns still meet across a single pixel line.
        var grid = (Grid)splitter.Parent!;
        var preview = grid.Children.OfType<Border>().Single();
        var files = grid.Children.OfType<ContentControl>().Single();
        Assert.Equal(WorkbenchMetrics.PanelSplitterWidth, files.Bounds.X - preview.Bounds.Right);

        // A 60 px drag to the right widens the preview column by 60: the preview sits on the left in this window.
        var start = layout.PreviewWidth;
        var seen = Drag(floating, splitter, new Vector(60, 0));

        Assert.True(
            layout.PreviewWidth == start + 60,
            $"the 60 px drag left the preview at {layout.PreviewWidth} instead of {start + 60} with {seen.Presses} press(es) "
            + $"and {seen.Moves} move(s); the splitter draws {splitter.Bounds} on the left {splitter.PreviewOnLeft} in a window "
            + $"of {floating.ClientSize} at scaling {floating.RenderScaling}");

        floating.Close();
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_docked_line_drags_the_way_its_column_is_placed() => SharedUi.RunAsync(() =>
    {
        using var layout = NewLayout();
        layout.OpenTab(layout.PreviewTabs, "file:a.cs", TabKind.FilePreview, new object(), "a.cs");
        var (window, host) = Place(layout);

        // Swap the project and inspector regions: the files column now sits left of the preview, so the same rightward drag
        // narrows the preview column instead of widening it.
        layout.SwapRegions(RegionRole.Project, RegionRole.Inspector);
        SharedUi.Settle(window);
        Assert.False(layout.IsPreviewLeftOfFiles);

        var presenter = host.Children.OfType<RegionPresenter>().Single(p => p.Role == RegionRole.Inspector);
        var splitter = presenter.GetVisualDescendants().OfType<PanelSplitter>().Single(s => s.Kind == PanelSplitterKind.Preview);
        Assert.False(splitter.PreviewOnLeft);

        // The drag starts from the column that is on screen, which the region width may have clamped below the stored width.
        var arrangedStart = presenter.Children
            .OfType<PanelChrome>()
            .Single(chrome => ReferenceEquals(chrome.Model, layout.PreviewTabs))
            .Bounds.Width;
        var seen = Drag(window, splitter, new Vector(40, 0));

        Assert.True(
            layout.PreviewWidth == arrangedStart - 40,
            $"the 40 px drag left the preview at {layout.PreviewWidth} instead of {arrangedStart - 40} with {seen.Presses} "
            + $"press(es) and {seen.Moves} move(s); the splitter draws {splitter.Bounds} on the left {splitter.PreviewOnLeft} "
            + $"in a window of {window.ClientSize} at scaling {window.RenderScaling}");
        window.Close();
        return Task.CompletedTask;
    });

    private static WorkbenchLayout NewLayout() =>
        new(new object(), new object(), new object(), new object(), new object(), new object());

    private static (Window Window, WorkbenchHost Host) Place(WorkbenchLayout layout)
    {
        var host = new WorkbenchHost { Layout = layout };
        var window = new Window { Width = 1200, Height = 800, Content = host };
        window.Show();
        SharedUi.Settle(window);
        return (window, host);
    }

    private static Point CenterOf(Visual splitter, Visual host) =>
        splitter.TranslatePoint(new Point(splitter.Bounds.Width / 2, splitter.Bounds.Height / 2), host)!.Value;

    /// <summary>
    /// The point a drag starts from, checked against the window it lands in: a splitter laid out where the window cannot be
    /// clicked (a stashed column, a shifted scale) turns the drag into a no-op, and the bare width assert that follows says
    /// nothing about why.
    /// </summary>
    private static Point StartOf(TopLevel window, Visual splitter)
    {
        var from = CenterOf(splitter, window);
        Assert.True(
            window.Bounds.Contains(from),
            $"the drag starts at {from}, outside the window {window.Bounds} "
            + $"(client {window.ClientSize}, scaling {window.RenderScaling}); the splitter occupies {splitter.Bounds}");
        return from;
    }

    /// <summary>
    /// Drags <paramref name="splitter"/> by <paramref name="delta"/> and says so when the drag never reached it: a press the
    /// platform did not deliver leaves the width assert reporting a drag the control never saw.
    /// </summary>
    /// <summary>One render pass, described: a window whose render never lands has no transformed bounds, and no hit testing.</summary>
    private static string Render(Window window)
    {
        try
        {
            return window.CaptureRenderedFrame() is { } frame ? $"a {frame.PixelSize} frame" : "nothing";
        }
        catch (Exception exception)
        {
            return $"nothing ({exception.GetType().Name}: {exception.Message})";
        }
    }

    private static (int Presses, int Moves) Drag(Window window, PanelSplitter splitter, Vector delta)
    {
        var from = StartOf(window, splitter);
        var presses = 0;
        var moves = 0;
        void OnPressed(object? sender, PointerPressedEventArgs e) => presses++;
        void OnMoved(object? sender, PointerEventArgs e) => moves++;
        splitter.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        splitter.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        try
        {
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + delta);
            window.MouseUp(from + delta, MouseButton.Left);
            SharedUi.Settle(window);
        }
        finally
        {
            splitter.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
            splitter.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        }

        Assert.True(
            presses > 0 && moves > 0,
            $"the drag from {from} brought the {splitter.Kind} splitter {presses} press(es) and {moves} move(s); it draws "
            + $"{splitter.Bounds} in a window of {window.ClientSize} at scaling {window.RenderScaling}, the hit test finds "
            + $"{window.InputHitTest(from)?.GetType().Name ?? "nothing"}, and the window renders {Render(window)}");
        return (presses, moves);
    }
}
