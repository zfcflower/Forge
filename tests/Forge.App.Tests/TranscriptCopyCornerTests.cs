using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The copy badge of a content block: it is the block's last row, pulled out by the block's padding plus its 1px border, so its
/// right and bottom outlines land exactly on the block's own. That coincidence is the whole design - a margin that stops
/// matching the padding turns the badge back into a floating button in the corner.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TranscriptCopyCornerTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    // forge-app-tokens/R5
    [Fact]
    public Task The_reply_s_copy_badge_sits_on_the_card_s_own_outline() => SharedUi.RunAsync(() =>
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("go", At);
        transcript.BeginTurn(At).AppendText("the answer");
        transcript.EndTurn(TimeSpan.FromSeconds(1), null);

        var row = transcript.FlatRows().OfType<TurnTextViewModel>().Single(text => !text.IsIntermediate);
        var view = new TurnTextView { DataContext = row };
        // A StackPanel measures its child at its desired height, the way a transcript row arranges it: a card stretched to the
        // window would put its bottom edge nowhere near its content.
        var window = new Window { Width = 800, Height = 600, Content = new StackPanel { Children = { view } } };
        window.Show();
        try
        {
            SharedUi.Settle(window);

            var card = Assert.Single(view.GetVisualDescendants().OfType<SelectableCard>());
            var badge = Assert.Single(view.GetVisualDescendants().OfType<CopyTextButton>());
            var corner = card.BoundsIn(view);
            var badgeCorner = badge.BoundsIn(view);
            Assert.True(Math.Abs(corner.Right - badgeCorner.Right) <= 1, $"card {corner} vs badge {badgeCorner}");
            Assert.True(Math.Abs(corner.Bottom - badgeCorner.Bottom) <= 1, $"card {corner} vs badge {badgeCorner}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    // forge-app-tokens/R5
    [Fact]
    public Task A_code_block_puts_its_copy_badge_on_its_own_outline() => SharedUi.RunAsync(() =>
    {
        var block = new MarkdownCodeBlock("var x = 1;", "csharp");
        var window = new Window { Width = 600, Height = 400, Content = new StackPanel { Children = { block } } };
        // Its padding and 1px outline come from the markdown sheet, which a real reply includes.
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/MarkdownStyles.axaml"),
        });
        window.Show();
        try
        {
            SharedUi.Settle(window);

            var badge = Assert.Single(window.GetVisualDescendants().OfType<CopyTextButton>());
            Assert.Equal("md-code-copy", AutomationProperties.GetAutomationId(badge));
            Assert.True(
                Math.Abs(block.BoundsIn(window).Right - badge.BoundsIn(window).Right) <= 1,
                $"block {block.BoundsIn(window)} vs badge {badge.BoundsIn(window)}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

}

/// <summary>A control's rectangle in another control's own coordinates.</summary>
internal static class CopyCornerBounds
{
    internal static Rect BoundsIn(this Visual visual, Visual root) =>
        visual.TranslatePoint(new Point(0, 0), root) is { } origin
            ? new Rect(origin, visual.Bounds.Size)
            : default;
}
