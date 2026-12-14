using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The scroll bar is 6 px wide and never widens. Fluent measures the whole bar off <c>ScrollBarSize</c> — the thumb, the
/// end buttons and the arrow icons inside them — and gives its expanded state, which is on for every moment the pointer
/// rests on the bar, a wider thumb, a track band and two visible arrows. Three numbers therefore have to hold for the bar
/// to stop moving: the size, the thumb's scale transform and the two opacities the expanded state animates.
/// <c>Tokens.axaml</c> pins the first two, <c>Resources/Controls.axaml</c> the third; this walks a real scroll view through
/// both states, because a resource that stops being read is invisible in the build and green in every other test.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ScrollBarGeometryTests
{
    // forge-app-tokens/R5
    [Fact]
    public Task The_bar_is_6_wide_in_both_states_and_expanding_only_darkens_the_thumb() => SharedUi.RunAsync(() =>
    {
        var rows = new StackPanel();
        for (var i = 0; i < 60; i++)
        {
            rows.Children.Add(new TextBlock { Text = "row " + i, Height = 18 });
        }

        var scroller = new ScrollViewer { Width = 200, Height = 120, Content = rows };
        var window = new Window { Width = 320, Height = 200, Content = scroller };
        window.Show();
        SharedUi.Settle(window);

        var bar = scroller.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Orientation.Vertical);
        var thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
        var track = bar.GetVisualDescendants().OfType<Rectangle>().Single(r => r.Name == "TrackRect");
        var buttons = bar.GetVisualDescendants().OfType<RepeatButton>().ToArray();

        Assert.False(bar.IsExpanded);
        Assert.Equal(6, bar.Bounds.Width);
        Assert.Equal(6, DrawnWidth(thumb, window), 3);
        Assert.Equal(Colour(window, "ScrollBarThumbBrush"), Fill(thumb));

        // `AllowAutoHide=false` is the expanded state on demand: the one a pointer over the bar turns on a moment later,
        // without the timer that would make this test sleep.
        bar.SetCurrentValue(ScrollBar.AllowAutoHideProperty, false);
        SharedUi.Settle(window);

        Assert.True(bar.IsExpanded);
        Assert.Equal(6, bar.Bounds.Width);
        Assert.Equal(6, DrawnWidth(thumb, window), 3);
        Assert.Equal(0, track.Opacity);
        Assert.All(buttons, button => Assert.Equal(0, button.Opacity));

        // The one thing a pointer on the bar may still change: the thumb's own shade.
        window.MouseMove(Centre(thumb, window));
        SharedUi.Settle(window);
        Assert.Equal(Colour(window, "ScrollBarThumbHoverBrush"), Fill(thumb));

        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The width the thumb is actually painted at — its layout box after every render transform on the chain,
    /// which is what Fluent's expanded state otherwise scales back up to the bar's full width.</summary>
    private static double DrawnWidth(Visual visual, Visual root)
    {
        var left = visual.TranslatePoint(default, root)!.Value.X;
        var right = visual.TranslatePoint(new Point(visual.Bounds.Width, 0), root)!.Value.X;
        return Math.Abs(right - left);
    }

    /// <summary>The fill of the thumb's own border — the element Fluent's thumb theme paints in every state.</summary>
    private static Color? Fill(Thumb thumb) =>
        (thumb.GetVisualDescendants().OfType<Border>().First().Background as ISolidColorBrush)?.Color;

    private static Point Centre(Visual visual, Visual root) =>
        visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), root)!.Value;

    /// <summary>The named token of the window's current theme; a missing key fails here instead of comparing two nulls.</summary>
    private static Color? Colour(Visual anchor, string key) =>
        (anchor.TryFindResource(key, anchor.ActualThemeVariant, out var value) ? value as ISolidColorBrush : null)?.Color
        ?? throw new InvalidOperationException("missing brush: " + key);
}
