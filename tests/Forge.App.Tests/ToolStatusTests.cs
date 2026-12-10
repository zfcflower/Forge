using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A tool call's status is the transcript's only live report on it: a turning glyph while the call has not returned, then the
/// same ✓/✗ it has always worn. Both halves are load-bearing. The marks are derived properties, and before the call started
/// raising them the card's status slot went blank the moment a result landed and only filled in when its container was
/// recycled and bound again. These assert the visuals at the moment of the result, which is what a reader watches, and that
/// the busy glyph is painted rather than merely attached.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ToolStatusTests
{
    [Fact]
    public Task The_card_s_busy_glyph_becomes_the_check_the_moment_the_call_returns() => SharedUi.RunAsync(() =>
    {
        var group = new TurnToolGroupViewModel();
        var call = new ToolRowViewModel("shell", """{"command":"dotnet build src/Forge.App"}""");
        group.Add(call);

        var window = Show(group);
        var busy = Assert.Single(window.GetVisualDescendants().OfType<WaitingGlyph>());
        var face = Face(window);
        Assert.True(busy.IsVisible, "a call that has not returned shows the turning glyph");
        Assert.Equal(ToolCardMark.Running, face.PaintedMark);

        call.Complete(new ToolResult("Build succeeded."));
        SharedUi.Settle(window);

        Assert.False(busy.IsVisible, "the glyph stops when the call returns");
        Assert.Equal(ToolCardMark.Succeeded, face.PaintedMark);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_failed_card_wears_the_cross_instead_of_the_check() => SharedUi.RunAsync(() =>
    {
        var group = new TurnToolGroupViewModel();
        var call = new ToolRowViewModel("grep", """{"pattern":"waiting"}""");
        group.Add(call);

        var window = Show(group);
        call.Complete(new ToolResult("no matches", IsError: true));
        SharedUi.Settle(window);

        Assert.False(Assert.Single(window.GetVisualDescendants().OfType<WaitingGlyph>()).IsVisible);
        Assert.Equal(ToolCardMark.Failed, Face(window).PaintedMark);
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_standalone_row_drops_its_ellipsis_for_the_glyph_and_ends_on_the_check() => SharedUi.RunAsync(() =>
    {
        var call = new ToolRowViewModel("read", """{"file_path":"src/Forge.App/App.axaml"}""");

        var window = Show(call);
        var busy = Assert.Single(window.GetVisualDescendants().OfType<WaitingGlyph>());
        var mark = Assert.Single(Assert.IsType<Panel>(busy.Parent).Children.OfType<Avalonia.Controls.TextBlock>());
        Assert.True(busy.IsVisible);
        Assert.False(mark.IsVisible, "a running row no longer shows a literal ellipsis");

        call.Complete(new ToolResult("file contents"));
        SharedUi.Settle(window);

        Assert.False(busy.IsVisible);
        Assert.True(mark.IsVisible);
        Assert.Equal("✓", mark.Text);
        return Task.CompletedTask;
    });

    /// <summary>
    /// A <see cref="PathIcon"/> paints only through its control theme: an icon subclass with no theme of its own gets no
    /// template and draws nothing at all, while <c>IsVisible</c> still reads true. This pins the glyph being drawn, not just
    /// attached and visible.
    /// </summary>
    [Fact]
    public Task The_card_s_busy_glyph_is_drawn_not_merely_present() => SharedUi.RunAsync(() =>
    {
        var group = new TurnToolGroupViewModel();
        group.Add(new ToolRowViewModel("shell", """{"command":"dotnet build src/Forge.App"}"""));

        var window = Show(group);
        var busy = Assert.Single(window.GetVisualDescendants().OfType<WaitingGlyph>());
        Assert.True(busy.IsVisible);

        Assert.True(busy.IsEffectivelyVisible, "the glyph is not visible");
        Assert.True(busy.Bounds.Width > 0 && busy.Bounds.Height > 0, $"the glyph has nothing to paint: {busy.Bounds}");

        // What the glyph's own render records: its icon geometry, filled with a brush, with the whole 24-unit grid scaled onto
        // the glyph's box (the grid's far corner lands on the box's).
        var recorded = new DrawingGroup();
        using (var context = recorded.Open())
        {
            busy.Render(context);
        }

        var (painted, place) = Assert.Single(
            Painted(recorded, Matrix.Identity),
            item => item.Drawing.Geometry?.Bounds == busy.Data!.Bounds);
        Assert.NotNull(painted.Brush);
        var corner = place.Transform(new Point(24, 24));
        Assert.Equal(busy.Bounds.Width, corner.X, 6);
        Assert.Equal(busy.Bounds.Height, corner.Y, 6);
        return Task.CompletedTask;
    });

    private static IEnumerable<(GeometryDrawing Drawing, Matrix Place)> Painted(DrawingGroup group, Matrix outer)
    {
        var place = (group.Transform?.Value ?? Matrix.Identity) * outer;
        foreach (var child in group.Children)
        {
            if (child is DrawingGroup inner)
            {
                foreach (var item in Painted(inner, place))
                {
                    yield return item;
                }
            }
            else if (child is GeometryDrawing drawing)
            {
                yield return (drawing, place);
            }
        }
    }

    /// <summary>Shows the item through the app's own transcript template, exactly as the transcript renders that row.</summary>
    private static Window Show(object item)
    {
        var window = new Window { Width = 600, Height = 400, Content = new ContentControl { Content = item } };
        window.Show();
        SharedUi.Settle(window);
        return window;
    }

    /// <summary>The card's face: what its status slot last painted is the mark a reader sees.</summary>
    private static ToolCardFace Face(Window window) => Assert.Single(window.GetVisualDescendants().OfType<ToolCardFace>());
}
