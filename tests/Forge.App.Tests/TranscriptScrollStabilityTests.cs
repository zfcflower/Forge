using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Scrolling back through a session with the wheel keeps the content under the reader moving by exactly the scroll amount on
/// every notch: rows realized at the top of the viewport (a stage's duration bar, a tall answer, a divider) and recycled
/// row views rebound to another answer must measure their real height without shifting what is on screen.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptScrollStabilityTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    private const double ViewportHeight = 480;

    [Fact]
    public Task Wheeling_up_past_tool_bars_and_tall_answers_moves_visible_content_by_the_scroll_amount() => SharedUi.RunAsync(() =>
    {
        var transcript = Session();
        var list = new TranscriptListView { Padding = new Thickness(12), ItemsSource = transcript.Rows };
        var window = new Window { Width = 900, Height = ViewportHeight, Content = new Grid { Children = { list } } };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            var scroller = list.Scroller;
            var follower = TranscriptFollower.Attach(list)!;
            SharedUi.Settle(window);
            Assert.True(follower.IsFollowing, "the transcript did not start at the bottom");

            var point = new Point(20, ViewportHeight / 2);
            var step = list.Panel.ScrollSize.Height;
            var previous = TranscriptScrollProbe.Positions(list, scroller);
            for (var tick = 0; tick < 40; tick++)
            {
                window.MouseWheel(point, new Vector(0, 1));
                SharedUi.Settle(window);
                Assert.False(follower.IsFollowing, $"tick {tick}: the upward wheel did not stop following");
                var current = TranscriptScrollProbe.Positions(list, scroller);
                TranscriptScrollProbe.AssertVisibleRowsMoved(tick, transcript, previous, current, step, scroller.Offset.Y);
                previous = current;
            }
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    /// <summary>A session shaped like the Antigravity greeting test: a tool call (duration bar) and alternating tall/short answers.</summary>
    private static TranscriptViewModel Session()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        for (var turn = 0; turn < 10; turn++)
        {
            var at = At.AddMinutes(turn);
            transcript.AddUserMessage($"让 Antigravity 打招呼 {turn}", at);
            var card = transcript.BeginTurn(at, closePrevious: true);
            var call = new ToolCall($"t{turn}", "antigravity", """{"task":"请回复一句简短的招呼语：hi"}""");
            card.AddTool(call, at);
            card.CompleteTool(call, new ToolResult("hi"), at.AddSeconds(1));
            card.AppendText(turn % 2 == 0
                ? string.Join("\n\n", Enumerable.Range(0, 18).Select(i => $"第 {turn} 轮第 {i} 段：这是一段把回答撑高的说明文字，含 **强调** 与 `code`。"))
                : $"简短回答 {turn}");
            card.Finish(TimeSpan.FromSeconds(2), null);
        }

        return transcript;
    }

}
