using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The list flattens rounds into single rows via <see cref="TranscriptRowCollection"/>. What has to hold:
/// the flat rows mirror the rounds' rows in order through streaming, collapsing/expanding, batch prepending, and clearing;
/// a long round realizes only a viewport's worth of rows rather than the entire round; and each <see cref="TurnTextView"/>
/// hosts a single <see cref="ChatMarkdownView"/> across intermediate narration and final answer states.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptRowsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_rows_mirror_the_rounds_through_streaming_collapsing_prepending_and_clearing()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        _ = transcript.Rows;
        transcript.AddNotice(LocText.Literal("a note of its own"));
        Assert.Equal(transcript.FlatRows(), transcript.Rows);

        transcript.AddUserMessage("work through the files", At);
        var card = transcript.BeginTurn(At);
        for (var step = 0; step < 12; step++)
        {
            Step(card, step);
            Assert.Equal(transcript.FlatRows(), transcript.Rows);
        }

        card.Finish(TimeSpan.FromSeconds(3), null);
        Assert.Equal(transcript.FlatRows(), transcript.Rows);

        card.IsExpanded = false;
        Assert.Equal(transcript.FlatRows(), transcript.Rows);
        card.IsExpanded = true;
        Assert.Equal(transcript.FlatRows(), transcript.Rows);

        var older = new TranscriptViewModel(collapseOlderTurns: false);
        older.AddUserMessage("an older question", At);
        var olderCard = older.BeginTurn(At);
        for (var step = 0; step < 5; step++)
        {
            Step(olderCard, step);
        }

        olderCard.Finish(TimeSpan.FromSeconds(1), null);
        transcript.PrependRounds(older);
        Assert.Equal(transcript.FlatRows(), transcript.Rows);

        transcript.Clear();
        Assert.Empty(transcript.Rows);
        transcript.AddUserMessage("after the clear", At);
        Assert.Equal(transcript.FlatRows(), transcript.Rows);
    }

    // forge-app-sessions/R1
    [Fact]
    public Task A_long_round_is_realized_a_screen_at_a_time_and_reply_uses_one_markdown_view() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("work through the files", At);
        var card = transcript.BeginTurn(At);
        for (var step = 0; step < 60; step++)
        {
            Step(card, step);
        }

        card.AppendText("Final answer paragraph.");
        card.Finish(TimeSpan.FromSeconds(3), null);
        var totalRows = transcript.FlatRows().Count;

        var list = new TranscriptListView
        {
            Padding = new Thickness(12),
            ItemsSource = transcript.Rows,
        };
        var window = new Window { Width = 800, Height = 600, Content = new Grid { Children = { list } } };
        window.Show();
        try
        {
            SharedUi.Settle(window);
            list.Scroller.Offset = new Vector(0, (list.Scroller.Extent.Height - list.Scroller.Viewport.Height) / 2);
            SharedUi.Settle(window);

            var realizedCount = list.GetRealizedContainers().Count;
            Assert.True(
                realizedCount > 0 && realizedCount < totalRows / 2,
                $"{realizedCount} of the round's {totalRows} rows are realized in the middle of it");

            // Each realized TurnTextView owns exactly one ChatMarkdownView instance across intermediate/final shells.
            var textView = list.GetVisualDescendants().OfType<TurnTextView>().FirstOrDefault();
            Assert.NotNull(textView);
            Assert.Single(textView!.GetVisualDescendants().OfType<ChatMarkdownView>());
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static void Step(TurnCardViewModel card, int step)
    {
        card.AppendThinking($"step {step}: weighing the next file");
        card.AppendText($"Step {step}: reading the next file.");
        var call = new ToolCall($"t{card.Round}-{step}", "read_file", "{\"path\":\"a.cs\"}");
        card.AddTool(call);
        card.CompleteTool(call, new ToolResult("ok"));
    }
}
