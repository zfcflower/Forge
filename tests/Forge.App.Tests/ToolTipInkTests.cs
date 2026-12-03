using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One tooltip, one card: whatever the control it hangs on is painted like, its text is the card's own ink and type. A tip
/// is not a style scope - Avalonia lays its content out under the control that owns it - so <c>Button.tinted TextBlock</c>
/// and <c>Button.primary TextBlock</c> reach a tip's text and used to repaint it brand teal or white on the light card.
/// <see cref="Forge.App.Views.ToolTipText"/> sets the ink as a local value, which no style can outrank. Guarded here rather
/// than left to the eye: the drift is invisible in markup and only shows on one owner tier.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ToolTipInkTests
{
    private static readonly string[] TooltipTierNames = ["none", "tinted", "primary", "flat", "outline", "ghost", "link", "icon"];
    private static readonly string[] TooltipTexts = ["the title", "a hint under the title"];

    private const string LongText = "A tip long enough to need wrapping: it keeps going past the width a card is allowed to take, so the reader sees several lines.";

    [Fact]
    public Task Every_owner_tier_shows_one_ink() => SharedUi.RunAsync(() =>
    {
        var app = Application.Current!;
        var restore = app.RequestedThemeVariant;
        var failures = new List<string>();
        try
        {
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                app.RequestedThemeVariant = variant;
                var expected = Color(Resource("TextPrimaryBrush", variant));
                var sizeExpected = (double)app.FindResource("FontSizeSm")!;

                foreach (var tier in TooltipTierNames)
                {
                    var button = new Button { Content = "Go" };
                    if (tier != "none")
                    {
                        button.Classes.Add(tier);
                    }

                    ToolTip.SetTip(button, LongText);
                    var window = new Window { Width = 500, Height = 300, Content = new StackPanel { Children = { button } } };
                    window.Show();
                    SharedUi.Settle(window);
                    ToolTip.SetIsOpen(button, true);
                    Dispatcher.UIThread.RunJobs();
                    SharedUi.Settle(window);

                    var text = Assert.Single(OpenTip(window).GetVisualDescendants().OfType<TextBlock>());
                    if (Color(text.Foreground) != expected)
                    {
                        failures.Add($"[{variant}] {tier}: ink {Color(text.Foreground)} != {expected}");
                    }

                    if (text.FontSize != sizeExpected)
                    {
                        failures.Add($"[{variant}] {tier}: size {text.FontSize} != {sizeExpected}");
                    }

                    if (text.Text != LongText)
                    {
                        failures.Add($"[{variant}] {tier}: text '{text.Text}'");
                    }

                    if (text.TextLayout.TextLines.Count < 2)
                    {
                        failures.Add($"[{variant}] {tier}: one line, the tip wrapped at nothing");
                    }

                    ToolTip.SetIsOpen(button, false);
                    Dispatcher.UIThread.RunJobs();
                    SharedUi.Settle(window);
                    window.Close();
                }
            }
        }
        finally
        {
            app.RequestedThemeVariant = restore;
        }

        Assert.Empty(failures);
        return Task.CompletedTask;
    });

    /// <summary>A panel tip on a brand button: the panel's own two lines take the same ink, and its spacing survives.</summary>
    [Fact]
    public Task A_panel_tip_is_dressed_the_same_way() => SharedUi.RunAsync(() =>
    {
        var hint = new TextBlock { Text = "a hint under the title" };
        var button = new Button { Content = "Go", Classes = { "primary" } };
        ToolTip.SetTip(button, new StackPanel { Spacing = 6, Children = { new TextBlock { Text = "the title" }, hint } });
        var window = new Window { Width = 500, Height = 300, Content = new StackPanel { Children = { button } } };
        window.Show();
        SharedUi.Settle(window);
        ToolTip.SetIsOpen(button, true);
        Dispatcher.UIThread.RunJobs();
        SharedUi.Settle(window);

        var tip = OpenTip(window);
        var expected = Color(Resource("TextPrimaryBrush", Application.Current!.ActualThemeVariant));
        var texts = tip.GetVisualDescendants().OfType<TextBlock>().ToList();
        Assert.Equal(2, texts.Count);
        Assert.All(texts, text => Assert.Equal(expected, Color(text.Foreground)));
        Assert.Equal(TooltipTexts, texts.Select(text => text.Text));
        Assert.Equal(6, Assert.IsType<StackPanel>(tip.Content).Spacing);

        ToolTip.SetIsOpen(button, false);
        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The tip whose text moves while it is open: the block this helper owns is rewritten, not rebuilt.</summary>
    [Fact]
    public Task A_trimmed_text_keeps_its_one_tip_block_and_its_ink() => SharedUi.RunAsync(() =>
    {
        var text = new TextBlock
        {
            Text = LongText,
            MaxWidth = 200,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        var window = new Window { Width = 500, Height = 300, Content = new StackPanel { Children = { text } } };
        window.Show();
        SharedUi.Settle(window);

        var content = Assert.IsType<TextBlock>(ToolTip.GetTip(text));
        Assert.Equal(LongText, content.Text);

        text.Text = LongText + " And one more sentence, so the owner is trimmed again.";
        SharedUi.Settle(window);
        Assert.Same(content, ToolTip.GetTip(text));
        Assert.Equal(text.Text, content.Text);

        ToolTip.SetIsOpen(text, true);
        Dispatcher.UIThread.RunJobs();
        SharedUi.Settle(window);
        var expected = Color(Resource("TextPrimaryBrush", Application.Current!.ActualThemeVariant));
        Assert.Equal(expected, Color(content.Foreground));
        Assert.True(content.TextLayout.TextLines.Count > 1, "the tip laid out as one trimmed line");

        ToolTip.SetIsOpen(text, false);
        window.Close();
        return Task.CompletedTask;
    });

    /// <summary>The tip the popup is showing: the one under an open popup, not the closed one a control still keeps.</summary>
    private static ToolTip OpenTip(Window window) =>
        window.GetVisualDescendants().OfType<ToolTip>().Single(tip => tip.IsVisible);

    private static IBrush? Resource(string key, ThemeVariant variant)
    {
        var app = Application.Current!;
        return app.TryFindResource(key, variant, out var found) ? found as IBrush : null;
    }

    private static Color? Color(IBrush? brush) => (brush as ISolidColorBrush)?.Color;
}