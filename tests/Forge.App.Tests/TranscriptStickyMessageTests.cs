using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.App.Workbench.Controls;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The floating row that stands in for a user message scrolled off the top: it is chrome, not a second card (the file panel's
/// band grey at 90%), and its click lands the message bubble one pixel below the row rather than under it: the strip the row
/// floats over holds the previous round's tail, so the row now names that previous round's message and the clicked bubble is
/// fully visible.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptStickyMessageTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    // forge-app-sessions/R23
    [Fact]
    public Task The_floating_row_wears_the_panel_band_and_lands_the_bubble_one_pixel_down() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        for (var turn = 0; turn < 3; turn++)
        {
            var at = At.AddMinutes(turn);
            transcript.AddUserMessage($"question {turn}", at);
            var card = transcript.BeginTurn(at);
            for (var step = 0; step < 12; step++)
            {
                if (step % 3 == 0)
                {
                    // Repeated narration keeps each round taller than the viewport, so the last round's message really
                    // scrolls off the top while its own content fills the screen.
                    card.AppendText($"narration {turn}-{step}");
                }

                var call = new ToolCall($"t{turn}-{step}", "read", """{"path":"a.cs"}""");
                card.AddTool(call, at.AddSeconds(step));
                card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), at.AddSeconds(step).AddMilliseconds(400));
            }

            card.AppendText($"answer {turn}");
            transcript.EndTurn(TimeSpan.FromSeconds(30), null);
        }

        var list = new TranscriptListBox
        {
            Padding = new Thickness(12),
            SelectionMode = SelectionMode.Single,
            AutoScrollToSelectedItem = false,
            ItemsSource = transcript.Segments,
        };
        var host = new Panel { Children = { list } };
        var window = new Window { Width = 900, Height = 480, Content = host };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            Assert.NotNull(TranscriptFollower.Attach(list));
            SharedUi.Settle(window);

            var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroller.Offset = new Vector(0, scroller.Extent.Height - scroller.Viewport.Height);
            SharedUi.Settle(window);

            // The row itself: the one 28px Border the follower adds beside the list (the other overlay is the follow button).
            var sticky = host.Children
                .OfType<Border>()
                .Single(border => border.Height == PanelChrome.TitleBarHeight && border.Child is Grid);
            Assert.True(sticky.IsVisible, "the last round's message scrolled out of view, so the floating row stands in for it");

            // Its band is the file panel's branch-row grey at 90%, and it is its own layer: the words stay at full ink.
            var band = Assert.IsType<Border>(((Grid)sticky.Child!).Children[0]);
            Assert.Equal(0.9, band.Opacity);
            Assert.NotNull(band.Background);
            var app = Avalonia.Application.Current!;
            Assert.True(
                app.Resources.TryGetResource("PanelBandBrush", app.ActualThemeVariant, out var token),
                "the band token the file panel's branch row uses");
            Assert.Equal(((ISolidColorBrush)token!).Color, ((ISolidColorBrush)band.Background!).Color);
            var stickyText = Assert.IsType<Avalonia.Controls.TextBlock>(((Grid)sticky.Child!).Children[1]);
            var before = stickyText.Text ?? string.Empty;
            Assert.StartsWith("question ", before, StringComparison.Ordinal);
            var round = int.Parse(before["question ".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(round > 0, "the clicked round has a previous round above it");

            var at = sticky.TranslatePoint(new Point(12, PanelChrome.TitleBarHeight / 2), window);
            Assert.NotNull(at);
            window.MouseDown(at!.Value, MouseButton.Left);
            window.MouseUp(at.Value, MouseButton.Left);
            SharedUi.Settle(window);

            // The clicked bubble clears the floating row, and the strip above it belongs to the previous round's tail, so
            // the floating row now names the previous round's message instead of hanging over the bubble it jumped to.
            var bubble = list.GetVisualDescendants()
                .OfType<SelectableCard>()
                .LastOrDefault(card => card.Classes.Contains("user-bubble")
                    && card.DataContext is UserMessageViewModel { Text: var text }
                    && string.Equals(text, before, StringComparison.Ordinal));
            Assert.NotNull(bubble);
            var top = bubble!.TranslatePoint(default, scroller);
            Assert.NotNull(top);
            Assert.InRange(top!.Value.Y, PanelChrome.TitleBarHeight, PanelChrome.TitleBarHeight + 2);
            Assert.True(sticky.IsVisible, "the top strip belongs to the previous round's tail, so the floating row stays");
            Assert.Equal($"question {round - 1}", stickyText.Text);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
