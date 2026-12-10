using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A long result in an open tool row scrolls by its scroll bar. The row sits in a selectable card that turns a drag into a
/// text selection; a drag that starts on the bar must stay the bar's, or the thumb does not move under the mouse.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ToolBodyScrollBarTests
{
    [Fact]
    public Task Dragging_the_thumb_of_a_long_result_scrolls_it() => SharedUi.RunAsync(() =>
    {
        var row = new ToolRowViewModel("shell", """{"command":"dotnet test"}""");
        row.Complete(new ToolResult(string.Join('\n', Enumerable.Range(1, 200).Select(static line => $"line {line} of the test output"))));
        var view = new ToolRowExpandedView { DataContext = row };
        var window = new Window { Width = 700, Height = 600, Content = view };
        window.Show();
        SharedUi.Settle(window);

        var scroller = view.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .Single(viewer => viewer.IsEffectivelyVisible && viewer.Extent.Height > viewer.Viewport.Height);
        var thumb = scroller.GetVisualDescendants()
            .OfType<ScrollBar>()
            .Single(bar => bar.Orientation == Orientation.Vertical)
            .GetVisualDescendants()
            .OfType<Thumb>()
            .Single();
        var start = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;

        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        for (var step = 1; step <= 6; step++)
        {
            window.MouseMove(start + new Point(0, step * 10), RawInputModifiers.LeftMouseButton);
        }

        window.MouseUp(start + new Point(0, 60), MouseButton.Left);
        SharedUi.Settle(window);

        Assert.True(scroller.Offset.Y > 0, $"the result did not scroll: offset {scroller.Offset.Y}");
        window.Close();
        return Task.CompletedTask;
    });
}
