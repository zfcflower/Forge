using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// What the wheel means for "follow the reply" on the real list, panel and follower: an upward wheel that actually scrolls
/// the transcript stops following on the first notch and leaves the reader where they scrolled, even when the pointer sits
/// over a horizontal code view inside a reply; a wheel inside an inner scroll area that consumes it (the capped user
/// bubble, forge-app-sessions/R9) stays that area's and leaves following on.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptWheelFollowTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    // forge-app-sessions/R9
    [Fact]
    public Task A_wheel_inside_a_scrollable_bubble_scrolls_the_bubble_and_keeps_following() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        UserMessageViewModel? longMessage = null;
        for (var turn = 0; turn < 15; turn++)
        {
            var at = At.AddMinutes(turn);
            var last = turn == 14;
            var message = last
                ? string.Join('\n', Enumerable.Range(0, 60).Select(i => $"user line {i} of a long pasted message"))
                : $"question {turn}";
            var added = transcript.AddUserMessage(message, at);
            if (last)
            {
                longMessage = added;
            }

            var card = transcript.BeginTurn(at, closePrevious: true);
            card.AppendText(last
                ? "short answer"
                : $"answer {turn}: " + string.Join(" ", Enumerable.Range(0, 60).Select(i => $"word{i}")));
            card.Finish(TimeSpan.FromSeconds(2), null);
        }

        var target = longMessage ?? throw new InvalidOperationException("the last turn's user message was not recorded");
        var (window, list, follower) = Mount(transcript);
        try
        {
            var scroller = list.Scroller;
            var bubble = list.GetVisualDescendants()
                .OfType<SelectableCard>()
                .Single(card => card.Classes.Contains("user-bubble") && ReferenceEquals(card.DataContext, target));
            var viewer = bubble.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(
                viewer.Extent.Height > viewer.Viewport.Height + 100,
                $"the bubble has to hold its own overflow (extent {viewer.Extent.Height}, viewport {viewer.Viewport.Height})");

            viewer.Offset = new Vector(0, (viewer.Extent.Height - viewer.Viewport.Height) / 2);
            SharedUi.Settle(window);
            var innerBefore = viewer.Offset.Y;
            Assert.True(innerBefore > 1, $"the bubble has to start away from its top (offset {innerBefore})");
            var outerBefore = scroller.Offset.Y;
            var point = viewer.TranslatePoint(new Point(viewer.Bounds.Width / 2, viewer.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("the bubble is not on screen");
            Assert.InRange(point.Y, 1, window.Height - 2);

            window.MouseWheel(point, new Vector(0, 1));
            SharedUi.Settle(window);

            Assert.True(viewer.Offset.Y < innerBefore, $"the bubble did not scroll (offset {innerBefore} -> {viewer.Offset.Y})");
            Assert.Equal(outerBefore, scroller.Offset.Y, 1);
            Assert.True(follower.IsFollowing, "a wheel that scrolled only the bubble stopped following");

            // At the bubble's top the inner viewer cannot scroll further: Avalonia chains the wheel to the transcript.
            viewer.Offset = default;
            SharedUi.Settle(window);
            var outerAtBottom = scroller.Offset.Y;
            window.MouseWheel(point, new Vector(0, 1));
            SharedUi.Settle(window);

            Assert.Equal(0, viewer.Offset.Y, 1);
            Assert.True(
                scroller.Offset.Y < outerAtBottom - 1,
                $"the wheel at the bubble's top did not chain to the transcript (offset {outerAtBottom:F1} -> {scroller.Offset.Y:F1})");
            Assert.False(follower.IsFollowing, "a wheel chained out of the bubble did not stop following");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Wheeling_up_over_a_reply_code_block_stops_following_without_snapping_to_the_bottom() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        for (var turn = 0; turn < 10; turn++)
        {
            var at = At.AddMinutes(turn);
            transcript.AddUserMessage($"question {turn}", at);
            var card = transcript.BeginTurn(at, closePrevious: true);
            var code = string.Join('\n', Enumerable.Range(0, 40).Select(i => $"var value{i} = Compute({i}); // a code line"));
            card.AppendText($"answer {turn}:\n\n```csharp\n{code}\n```");
            card.Finish(TimeSpan.FromSeconds(2), null);
        }

        var (window, list, follower) = Mount(transcript);
        try
        {
            var scroller = list.Scroller;
            Assert.True(follower.IsFollowing, "the transcript did not start at the bottom");
            var bottom = scroller.Offset.Y;
            Assert.True(bottom > scroller.Viewport.Height, "the transcript has to scroll for the test to mean anything");

            var code = list.GetVisualDescendants().OfType<MarkdownCodeTextView>()
                .Select(c => (Code: c, Point: c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)))
                .FirstOrDefault(x => x.Code.IsEffectivelyVisible && x.Point is { } p && p.Y > 20 && p.Y < window.Height - 20);
            var point = code.Point ?? throw new InvalidOperationException("no code block of a reply is on screen");

            // Shift turns the vertical wheel into a horizontal gesture in Avalonia's scroll presenter: it never scrolls the
            // transcript, so it must leave following on.
            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.Shift);
            SharedUi.Settle(window);
            Assert.True(follower.IsFollowing, "a Shift+wheel horizontal gesture stopped following");
            Assert.Equal(bottom, scroller.Offset.Y, 1);

            var step = list.Panel.ScrollSize.Height;
            var previous = TranscriptScrollProbe.Positions(list, scroller);
            for (var tick = 0; tick < 12; tick++)
            {
                window.MouseWheel(point, new Vector(0, 1));
                SharedUi.Settle(window);

                Assert.False(follower.IsFollowing, $"tick {tick} is still following");
                var current = TranscriptScrollProbe.Positions(list, scroller);
                TranscriptScrollProbe.AssertVisibleRowsMoved(tick, transcript, previous, current, step, scroller.Offset.Y);
                previous = current;
            }

            Assert.True(
                scroller.Offset.Y < scroller.Extent.Height - scroller.Viewport.Height - 100,
                $"the scroll snapped back to the bottom (offset {scroller.Offset.Y}, extent {scroller.Extent.Height}, viewport {scroller.Viewport.Height})");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static (Window Window, TranscriptListView List, TranscriptFollower Follower) Mount(TranscriptViewModel transcript)
    {
        var list = new TranscriptListView { Padding = new Thickness(12), ItemsSource = transcript.Rows };
        var window = new Window { Width = 900, Height = 480, Content = new Grid { Children = { list } } };
        window.Show();
        SharedUi.Settle(window);
        var follower = TranscriptFollower.Attach(list)!;
        SharedUi.Settle(window);
        return (window, list, follower);
    }
}
