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
/// band grey at 80%), and its click has to land on the message rather than on the segment's box — the bubble's top border keeps
/// one pixel of the row above it in view instead of sitting flush with the viewport edge.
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

            // Its band is the file panel's branch-row grey at 80%, and it is its own layer: the words stay at full ink.
            var band = Assert.IsType<Border>(((Grid)sticky.Child!).Children[0]);
            Assert.Equal(0.8, band.Opacity);
            Assert.NotNull(band.Background);
            var app = Avalonia.Application.Current!;
            Assert.True(
                app.Resources.TryGetResource("PanelBandBrush", app.ActualThemeVariant, out var token),
                "the band token the file panel's branch row uses");
            Assert.Equal(((ISolidColorBrush)token!).Color, ((ISolidColorBrush)band.Background!).Color);
            Assert.True(((Grid)sticky.Child!).Children[1] is Avalonia.Controls.TextBlock);

            var at = sticky.TranslatePoint(new Point(12, PanelChrome.TitleBarHeight / 2), window);
            Assert.NotNull(at);
            window.MouseDown(at!.Value, MouseButton.Left);
            window.MouseUp(at.Value, MouseButton.Left);
            SharedUi.Settle(window);

            // The message the row stood in for: its bubble's top border sits one pixel below the viewport's top edge.
            var bubble = list.GetVisualDescendants()
                .OfType<SelectableCard>()
                .Last(card => card.Classes.Contains("user-bubble"));
            var top = bubble.TranslatePoint(default, scroller);
            Assert.NotNull(top);
            Assert.Equal(1, top!.Value.Y, 1);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
