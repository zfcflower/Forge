using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

// The panel's extent, anchoring on prepend/expand/collapse, and thumb-drag stability, tested with exact deterministic geometry.
[Collection("forge-app-ui")]
public sealed class TranscriptPanelTests
{
    private const double Viewport = 300;
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private abstract class Row(double height)
    {
        public double Height { get; } = height;
    }

    private sealed class Small() : Row(20);

    private sealed class Medium(double height = 100) : Row(height);

    private sealed class Large() : Row(300);

    /// <summary>A row whose height depends on the width it is given, like wrapped text.</summary>
    private sealed class Wrapping() : Row(0);

    private sealed class WrappingControl : Control
    {
        protected override Size MeasureOverride(Size availableSize) => new(availableSize.Width, availableSize.Width < 300 ? 200 : 100);
    }

    private static Row Cycle(int i) => (i % 3) switch { 0 => new Small(), 1 => new Medium(), _ => new Large() };

    private static (Window Window, TranscriptListView List, ScrollViewer Scroll) Mount(IEnumerable<object> rows, double width = 400, IDataTemplate? template = null)
    {
        var list = new TranscriptListView
        {
            Padding = new Thickness(0),
            ItemsSource = rows,
            ItemTemplate = template ?? new FuncDataTemplate<object>((item, _) => item is Wrapping ? new WrappingControl() : new Border { [!Layoutable.HeightProperty] = new Binding(nameof(Row.Height)) }),
        };
        var window = new Window { Width = width, Height = Viewport, Content = list };
        window.Show();
        SharedUi.Settle(window);
        return (window, list, list.Scroller);
    }

    private static double Expected(IEnumerable<object> rows) => rows.Sum(r => ((Row)r).Height);

    private static void ScrollTo(Window window, ScrollViewer scroll, double y)
    {
        scroll.Offset = new Vector(0, y);
        SharedUi.Settle(window);
    }

    [Fact]
    public Task Extent_is_exact_wherever_the_viewport_is_for_mixed_row_types() => SharedUi.RunAsync(() =>
    {
        var rows = new ObservableCollection<object>(Enumerable.Range(0, 300).Select(i => (object)Cycle(i)));
        var (window, _, scroll) = Mount(rows);
        try
        {
            var expected = Expected(rows);
            var steps = Enumerable.Range(0, 49).Select(i => i * 250d).ToList();
            steps.AddRange(Enumerable.Reverse(steps.ToArray()));
            foreach (var y in steps)
            {
                ScrollTo(window, scroll, y);
                Assert.True(Math.Abs(expected - scroll.Extent.Height) < 1, $"y={y} off={scroll.Offset.Y} extent={scroll.Extent.Height} expected={expected}");
            }
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task ScrollIntoView_of_a_row_never_seen_lands_on_it_even_from_the_bottom() => SharedUi.RunAsync(() =>
    {
        var rows = new ObservableCollection<object>(Enumerable.Range(0, 300).Select(i => (object)Cycle(i)));
        var (window, list, scroll) = Mount(rows);
        try
        {
            ScrollTo(window, scroll, scroll.Extent.Height);
            ScrollTo(window, scroll, scroll.Extent.Height);

            list.ScrollIntoView(120);
            SharedUi.Settle(window, 6);

            var container = list.ContainerFromIndex(120);
            Assert.NotNull(container);
            var top = container!.TranslatePoint(default, list)!.Value.Y;
            Assert.InRange(top, 0, Viewport - container.Bounds.Height);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Extent_follows_a_width_change_for_rows_whose_height_depends_on_width() => SharedUi.RunAsync(() =>
    {
        var rows = new ObservableCollection<object>(Enumerable.Range(0, 200).Select(_ => (object)new Wrapping()));
        var (window, _, scroll) = Mount(rows, width: 400);
        try
        {
            Assert.Equal(200 * 100d, scroll.Extent.Height, 1);

            window.Width = 250;
            SharedUi.Settle(window, 6);
            Assert.Equal(200 * 200d, scroll.Extent.Height, 1);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Removed_and_reset_rows_leave_no_stale_height_behind() => SharedUi.RunAsync(() =>
    {
        var rows = new ObservableCollection<object>(Enumerable.Range(0, 300).Select(i => (object)new Medium(i < 150 ? 100 : 200)));
        var (window, _, scroll) = Mount(rows);
        try
        {
            for (var i = 0; i < 150; i++)
            {
                rows.RemoveAt(0);
            }

            SharedUi.Settle(window, 6);
            Assert.Equal(Expected(rows), scroll.Extent.Height, 1);

            rows.Clear();
            foreach (var _ in Enumerable.Range(0, 300))
            {
                rows.Add(new Medium(150));
            }

            SharedUi.Settle(window, 6);
            Assert.Equal(300 * 150d, scroll.Extent.Height, 1);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Prepend_at_top_holds_first_row_screen_position_without_rebuilding_it() => SharedUi.RunAsync(() =>
    {
        var rows = new RangeObservableCollection<object>();
        for (var i = 0; i < 20; i++)
        {
            rows.Add(Cycle(i));
        }

        var (window, list, _) = Mount(rows);
        try
        {
            var watchedItem = rows[0];
            var beforeContainer = list.ContainerFromItem(watchedItem);
            Assert.NotNull(beforeContainer);
            var beforeY = beforeContainer!.TranslatePoint(default, list)!.Value.Y;

            var prepended = Enumerable.Range(0, 50).Select(i => (object)Cycle(i)).ToList();
            rows.InsertRange(0, prepended);
            SharedUi.Settle(window);

            var afterContainer = list.ContainerFromItem(watchedItem);
            Assert.Same(beforeContainer, afterContainer);
            var afterY = afterContainer!.TranslatePoint(default, list)!.Value.Y;
            Assert.True(Math.Abs(afterY - beforeY) <= 1, $"prepended items moved watched row from {beforeY} to {afterY}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Expanding_a_drawer_above_the_viewport_keeps_visible_row_still() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        var output = string.Join('\n', Enumerable.Range(0, 40).Select(line => $"line {line}: tool output"));
        for (var turn = 0; turn < 10; turn++)
        {
            transcript.AddUserMessage($"Turn {turn}", At);
            var card = transcript.BeginTurn(At, closePrevious: true);
            card.AppendText("Reply text.");
            var call = new ToolCall($"t{turn}", "shell", "{\"command\":\"dir\"}");
            card.AddTool(call);
            card.CompleteTool(call, new ToolResult(output));
            card.Finish(TimeSpan.FromSeconds(1), null);
        }

        var list = new TranscriptListView { Padding = new Thickness(12), ItemsSource = transcript.Rows };
        var window = new Window { Width = 800, Height = 500, Content = new Grid { Children = { list } } };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var watchedRound = transcript.Rounds[5].Rows[0];
            list.Panel.ScrollIndexToViewportY(transcript.Rows.IndexOfRound(5), 20);
            SharedUi.Settle(window);

            var beforeY = list.ContainerFromItem(watchedRound)!.TranslatePoint(default, list.Scroller)!.Value.Y;
            Assert.InRange(beforeY, 15, 25);

            var barAbove = transcript.Rounds[4].Rows.OfType<TurnBarViewModel>().First();
            barAbove.Select(0, 1);
            SharedUi.Settle(window);

            var afterY = list.ContainerFromItem(watchedRound)!.TranslatePoint(default, list.Scroller)!.Value.Y;
            Assert.True(Math.Abs(afterY - beforeY) <= 1, $"expanding bar above moved watched row from {beforeY} to {afterY}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Thumb_drag_freezes_extent_and_maps_monotonically_to_both_ends() => SharedUi.RunAsync(() =>
    {
        var rows = new ObservableCollection<object>(Enumerable.Range(0, 120).Select(i => (object)new Medium(i % 2 == 0 ? 60 : 180)));
        var (window, list, scroll) = Mount(rows);
        try
        {
            var initialExtent = scroll.Extent.Height;
            list.Panel.BeginThumbDrag();
            Assert.Equal(initialExtent, scroll.Extent.Height, 0.1);

            var max = scroll.Extent.Height - scroll.Viewport.Height;
            scroll.Offset = new Vector(0, max * 0.5);
            SharedUi.Settle(window);
            Assert.Equal(initialExtent, scroll.Extent.Height, 0.1);

            scroll.Offset = new Vector(0, max);
            SharedUi.Settle(window);
            Assert.Equal(initialExtent, scroll.Extent.Height, 0.1);

            list.Panel.EndThumbDrag();
            SharedUi.Settle(window);
            Assert.Equal(scroll.Extent.Height - scroll.Viewport.Height, scroll.Offset.Y, 1);

            list.Panel.BeginThumbDrag();
            scroll.Offset = new Vector(0, 0);
            SharedUi.Settle(window);
            list.Panel.EndThumbDrag();
            SharedUi.Settle(window);
            Assert.Equal(0, scroll.Offset.Y, 1);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
