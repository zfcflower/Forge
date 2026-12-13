using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The list shows a round as segments of a few rows. What has to hold: the segments are the rounds' rows, in order and
/// nothing else, through every way a round's rows change; a long round is realized a screen at a time rather than whole;
/// and the axis runs on across the seams between a round's segments.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptSegmentsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_segments_are_the_rounds_rows_through_streaming_collapsing_prepending_and_clearing()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        _ = transcript.Segments;
        transcript.AddNotice(LocText.Literal("a note of its own"));
        AssertMirrors(transcript, "a notice round");

        transcript.AddUserMessage("work through the files", At);
        var card = transcript.BeginTurn(At);
        for (var step = 0; step < 12; step++)
        {
            // Every block lands before the card's working row, so each one moves the rows after it across a seam.
            Step(card, step);
            AssertMirrors(transcript, $"streaming step {step}");
        }

        card.Finish(TimeSpan.FromSeconds(3), null);
        AssertMirrors(transcript, "the finished turn");

        card.IsExpanded = false;
        AssertMirrors(transcript, "the collapsed turn");
        card.IsExpanded = true;
        AssertMirrors(transcript, "the expanded turn");

        var older = new TranscriptViewModel(collapseOlderTurns: false);
        older.AddUserMessage("an older question", At);
        var olderCard = older.BeginTurn(At);
        for (var step = 0; step < 5; step++)
        {
            Step(olderCard, step);
        }

        olderCard.Finish(TimeSpan.FromSeconds(1), null);
        transcript.PrependRounds(older);
        AssertMirrors(transcript, "the prepended page");

        transcript.Clear();
        Assert.Empty(transcript.Segments);
        transcript.AddUserMessage("after the clear", At);
        AssertMirrors(transcript, "a round after the clear");
    }

    /// <summary>One agentic step: a thought, a line of reply and a call with its result.</summary>
    private static void Step(TurnCardViewModel card, int step)
    {
        card.AppendThinking($"step {step}: weighing the next file");
        card.AppendText($"Step {step}: reading the next file.");
        var call = new ToolCall($"t{card.Round}-{step}", "read_file", "{\"path\":\"a.cs\"}");
        card.AddTool(call);
        card.CompleteTool(call, new ToolResult("ok"));
    }

    /// <summary>The segments hold exactly the rounds' rows in order; each round's segments sit together and say where it goes on.</summary>
    private static void AssertMirrors(TranscriptViewModel transcript, string when)
    {
        var segments = transcript.Segments;
        Assert.Equal(transcript.FlatRows(), segments.SelectMany(segment => segment.Rows));
        Assert.Equal(transcript.Rounds, segments.Select(segment => segment.Round).Distinct());
        foreach (var round in transcript.Rounds)
        {
            var mine = segments.Where(segment => ReferenceEquals(segment.Round, round)).ToList();
            var first = segments.IndexOf(mine[0]);
            for (var k = 0; k < mine.Count; k++)
            {
                Assert.True(ReferenceEquals(segments[first + k], mine[k]), $"{when}: the segments of one round are not together");
                Assert.InRange(mine[k].Rows.Count, mine.Count == 1 ? 0 : 1, TranscriptSegmentCollection.RowsPerSegment);
                Assert.True(mine[k].ContinuesAbove == k > 0, $"{when}: segment {k} of {mine.Count} says ContinuesAbove {mine[k].ContinuesAbove}");
                Assert.True(mine[k].ContinuesBelow == k < mine.Count - 1, $"{when}: segment {k} of {mine.Count} says ContinuesBelow {mine[k].ContinuesBelow}");
            }
        }
    }
}
