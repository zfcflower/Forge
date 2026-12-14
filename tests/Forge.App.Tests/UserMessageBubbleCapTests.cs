using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A user message keeps its own height in check (forge-app-sessions「转录与渲染」): a pasted stack of logs is one message, and
/// one that grew without limit would push the round it opened - and the reply below it - more than a screen away. The bubble
/// stops at 240 DIP of text and scrolls inside; the pieces that make that scroll safe for the reader (a press on its scroll
/// bar stays the scroll bar's, a wheel inside it is not a transcript scroll) live in <see cref="SelectableCard"/> and
/// <see cref="TranscriptFollower"/> and are guarded by their own tests.
/// </summary>
[Collection("forge-app-ui")]
public sealed class UserMessageBubbleCapTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A message that wraps onto a second line takes the whole text column, the way the reply card under it does; a message
    /// that stays on one line keeps hugging its words. Before this, the bubble hugged the longest line it held, so a wrapped
    /// message left a ragged gap on the right that grew with the window.
    /// </summary>
    // forge-app-sessions/R9
    [Fact]
    public Task A_wrapped_message_fills_the_column_and_a_single_line_hugs_it() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        var single = transcript.AddUserMessage("one short question", At);
        transcript.BeginTurn(At);
        var wrapped = transcript.AddUserMessage(
            "Please walk the transcript rows again and tell me why the bubble keeps stopping short of the column's right edge "
            + "even though the sentence is long enough to wrap onto a second line by a comfortable margin.",
            At.AddMinutes(1));
        transcript.BeginTurn(At.AddMinutes(1));
        var capped = transcript.AddUserMessage(
            string.Join('\n', Enumerable.Range(0, 200).Select(line => $"{line:D3}: a pasted stack of build output")),
            At.AddMinutes(2));
        transcript.BeginTurn(At.AddMinutes(2));

        var list = new TranscriptListBox
        {
            Padding = new Thickness(12),
            SelectionMode = SelectionMode.Single,
            AutoScrollToSelectedItem = false,
            ItemsSource = transcript.Segments,
        };
        var window = new Window { Width = 900, Height = 700, Content = new Grid { Children = { list } } };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            // The list's own padding is the only thing between a full-width bubble and the list's edge.
            var column = list.Bounds.Width - list.Padding.Left - list.Padding.Right;
            double WidthOf(UserMessageViewModel message) => list.GetVisualDescendants()
                .OfType<SelectableCard>()
                .Single(card => card.Classes.Contains("user-bubble") && ReferenceEquals(card.DataContext, message))
                .Bounds.Width;

            Assert.Equal(column, WidthOf(wrapped), 1);
            Assert.Equal(column, WidthOf(capped), 1);

            // One line has nothing to align with: it stays exactly as wide as its words.
            var narrow = WidthOf(single);
            Assert.True(narrow < column - 100, $"a one-line message grew to {narrow} of the column's {column}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    // forge-app-sessions/R9
    public Task A_long_user_message_is_capped_and_scrolls_inside_its_bubble() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        var text = string.Join(
            '\n',
            Enumerable.Range(0, 200).Select(line => $"{line:D3}: a pasted stack of build output, long enough that no screen would hold it"));
        var message = transcript.AddUserMessage(text, At);
        transcript.BeginTurn(At);

        var list = new TranscriptListBox
        {
            Padding = new Thickness(12),
            SelectionMode = SelectionMode.Single,
            AutoScrollToSelectedItem = false,
            ItemsSource = transcript.Segments,
        };
        var window = new Window { Width = 900, Height = 700, Content = new Grid { Children = { list } } };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var bubble = list.GetVisualDescendants()
                .OfType<SelectableCard>()
                .Single(card => card.Classes.Contains("user-bubble") && ReferenceEquals(card.DataContext, message));

            // 200 lines are about 4000 DIP of text; the bubble stops at its cap - 240 of text plus its 10,8 padding and border.
            Assert.True(
                bubble.Bounds.Height < 280,
                $"the user bubble grew to {bubble.Bounds.Height} DIP instead of stopping at the cap");

            // Capped is only half of it: the text has to be reachable, which means the bubble scrolls its own overflow.
            var viewer = bubble.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(
                viewer.Extent.Height > viewer.Viewport.Height + 100,
                $"the bubble has to scroll its own text (extent {viewer.Extent.Height}, viewport {viewer.Viewport.Height})");

            // A message that fits is untouched: no scroll bar, and the bubble is exactly the text plus its padding.
            var shortMessage = transcript.AddUserMessage("one short question", At);
            transcript.BeginTurn(At, closePrevious: true);
            SharedUi.Settle(window);
            var shortBubble = list.GetVisualDescendants()
                .OfType<SelectableCard>()
                .Single(card => card.Classes.Contains("user-bubble") && ReferenceEquals(card.DataContext, shortMessage));
            var shortViewer = shortBubble.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(
                shortBubble.Bounds.Height < 120,
                $"a short message grew to {shortBubble.Bounds.Height} DIP");
            Assert.True(
                shortViewer.Extent.Height <= shortViewer.Viewport.Height + 1,
                $"a short message must not scroll (extent {shortViewer.Extent.Height}, viewport {shortViewer.Viewport.Height})");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
