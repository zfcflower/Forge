using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Markdown rendering weight work: inline spans fold into styled Runs without changing text, formatting or links, and
/// off-screen blocks virtualize without changing what a card selects or copies.
/// </summary>
[Collection("forge-app-ui")]
public sealed class MarkdownRenderWeightTests
{
    [Fact]
    public Task Inline_formatting_folds_into_runs_without_changing_text_formatting_or_links() => SharedUi.RunAsync(() =>
    {
        var blocks = MarkdownBlockParser.Parse(
        [
            "alpha\nbeta with `code` and **bold** and ~~gone~~ and [link](https://example.com/x) tail",
        ]);
        var rendered = MarkdownRenderer.RenderBlocks(blocks);
        var window = new Window { Width = 640, Height = 240, Content = rendered };
        window.Show();
        SharedUi.Settle(window);

        var text = Assert.Single(rendered.GetVisualDescendants().OfType<MarkdownTextBlock>());
        var inlines = text.Inlines!;
        var runs = inlines.OfType<Run>().ToArray();
        Assert.Equal(
            ["alpha beta with ", "code", " and ", "bold", " and ", "gone", " and ", "link", " tail"],
            runs.Select(run => run.Text).ToArray());
        Assert.All(inlines, inline => Assert.IsType<Run>(inline));

        const string expected = "alpha beta with code and bold and gone and link tail";
        Assert.Equal(expected, inlines.Text);
        Assert.Equal(expected.Length, ((ISelectableBlock)text).TextLength);

        var mono = Assert.IsType<FontFamily>(window.TryFindResource("FontMono", window.ActualThemeVariant, out var monoValue) ? monoValue : null);
        var secondary = Assert.IsAssignableFrom<IBrush>(window.TryFindResource("TextSecondaryBrush", window.ActualThemeVariant, out var secondaryValue) ? secondaryValue : null);
        var linkBrush = Assert.IsAssignableFrom<IBrush>(window.TryFindResource("BrandActionBrush", window.ActualThemeVariant, out var linkValue) ? linkValue : null);

        // Plain prose carries no explicit formatting and inherits the block's style; the soft break merged into it.
        Assert.NotEqual(FontWeight.Bold, runs[0].FontWeight);
        Assert.NotSame(mono, runs[0].FontFamily);
        Assert.NotSame(linkBrush, runs[0].Foreground);

        // Inline code: monospace + secondary ink and no fill.
        Assert.Same(mono, runs[1].FontFamily);
        Assert.Same(secondary, runs[1].Foreground);
        Assert.Null(runs[1].Background);

        // Bold and strike are carried by the Run itself.
        Assert.Equal(FontWeight.Bold, runs[3].FontWeight);
        var strike = Assert.IsAssignableFrom<TextDecorationCollection>(runs[5].TextDecorations);
        Assert.Equal(TextDecorationLocation.Strikethrough, Assert.Single(strike).Location);

        // A link is a Run with the link ink and underline, and the recorded range points at its characters.
        Assert.Same(linkBrush, runs[7].Foreground);
        var underline = Assert.IsAssignableFrom<TextDecorationCollection>(runs[7].TextDecorations);
        Assert.Equal(TextDecorationLocation.Underline, Assert.Single(underline).Location);
        var linkStart = expected.IndexOf("link", StringComparison.Ordinal);
        var link = Assert.Single(text.Links);
        Assert.Equal((linkStart, linkStart + 4, "https://example.com/x"), link);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Virtualized_reply_keeps_card_copy_and_selection_across_scroll_and_returns_when_scrolled_back() => SharedUi.RunAsync(() =>
    {
        var reply = new StringBuilder();
        for (var index = 0; index < 30; index++)
        {
            if (index > 0)
            {
                reply.Append("\n\n");
            }

            reply.Append($"Paragraph {index} with `code{index}` and **bold{index}** and [link{index}](https://example.com/{index}) tail. The quick brown fox jumps over the lazy dog and keeps going for a while.");
        }

        reply.Append("\n\n- item one\n- item two\n\n```\nvar x = 1;\n```\n\nFinal paragraph after the code block.\n\n");
        var (tallCard, tallPanel) = Mount(reply.ToString(), height: 2600);
        var (smallCard, smallPanel) = Mount(reply.ToString(), height: 360);
        try
        {
            Assert.All(tallPanel.Entries, entry => Assert.NotNull(entry.Control));
            Assert.Contains(smallPanel.Entries, entry => entry.Control is null);

            tallCard.SelectAll();
            var expected = tallCard.SelectedText();
            Assert.NotNull(expected);
            Assert.Contains("Paragraph 29 with code29 and bold29 and link29 tail.", expected, StringComparison.Ordinal);
            Assert.Contains("item one\n\nitem two", expected, StringComparison.Ordinal);
            Assert.Contains("```\nvar x = 1;\n```", expected, StringComparison.Ordinal);
            Assert.Equal(expected, tallCard.WholeText());
            smallCard.SelectAll();
            Assert.Equal(expected, smallCard.SelectedText());
            Assert.Equal(expected, smallCard.WholeText());

            var smallWindow = Assert.IsType<Window>(smallCard.FindAncestorOfType<Window>());
            var scroller = Assert.IsType<ScrollViewer>(smallCard.FindAncestorOfType<ScrollViewer>());
            scroller.Offset = new Vector(0, scroller.Extent.Height);
            smallWindow.UpdateLayout();
            Assert.NotNull(smallPanel.Entries[31].Control);
            SharedUi.Settle(smallWindow);
            Assert.Null(smallPanel.Entries[0].Control);
            Assert.NotNull(smallPanel.Entries[31].Control);
            Assert.Equal(expected, smallCard.SelectedText());

            var codeText = Assert.Single(smallPanel.Entries[31].Control!.GetVisualDescendants().OfType<MarkdownCodeTextBlock>());
            Assert.Equal(0, codeText.SelectionStart);
            Assert.Equal(codeText.Text!.Length, codeText.SelectionEnd);

            scroller.Offset = new Vector(0, 0);
            SharedUi.Settle(smallWindow);
            Assert.NotNull(smallPanel.Entries[0].Control);
            Assert.Null(smallPanel.Entries[31].Control);
            Assert.Equal(expected, smallCard.SelectedText());

            var firstText = Assert.IsType<MarkdownTextBlock>(smallPanel.Entries[0].Control);
            Assert.Contains("Paragraph 0 with code0 and bold0 and link0 tail.", firstText.Inlines!.Text, StringComparison.Ordinal);
            Assert.Single(firstText.Links);

            smallWindow.Width = 520;
            SharedUi.Settle(smallWindow);
            Assert.NotNull(smallPanel.Entries[0].Control);
            Assert.Null(smallPanel.Entries[31].Control);
            Assert.Equal(expected, smallCard.SelectedText());

            smallWindow.Resources["FontSizeBase"] = 20d;
            SharedUi.Settle(smallWindow);
            firstText = Assert.IsType<MarkdownTextBlock>(smallPanel.Entries[0].Control);
            Assert.Equal(20, firstText.FontSize);
            Assert.Null(smallPanel.Entries[31].Control);
            Assert.Equal(expected, smallCard.SelectedText());

            smallCard.Clear();
            firstText = Assert.IsType<MarkdownTextBlock>(smallPanel.Entries[0].Control);
            Assert.Equal(firstText.SelectionStart, firstText.SelectionEnd);
        }
        finally
        {
            tallCard.FindAncestorOfType<Window>()?.Close();
            smallCard.FindAncestorOfType<Window>()?.Close();
        }

        return Task.CompletedTask;
    });

    private static (SelectableCard Card, MarkdownBlockPanel Panel) Mount(string reply, int height)
    {
        var model = new TurnTextViewModel();
        model.Append(reply);
        model.Complete();
        var view = new ChatMarkdownView { DataContext = model };
        var card = new SelectableCard { Child = view };
        var scroller = new ScrollViewer
        {
            Content = card,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var window = new Window { Width = 800, Height = height, Content = scroller };
        window.Show();
        SharedUi.Settle(window);
        return (card, Assert.Single(window.GetVisualDescendants().OfType<MarkdownBlockPanel>()));
    }
}
