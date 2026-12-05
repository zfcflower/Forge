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
