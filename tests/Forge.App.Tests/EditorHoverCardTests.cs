using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Forge.App.Changes.Markdown;
using Forge.App.Editing;
using Forge.App.Localization;
using Forge.App.Views;
using Xunit;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Tests;

/// <summary>
/// The hover card's contract with the server: a Markdown answer is rendered as Markdown — the body is the transcript's
/// renderer, so a fenced signature arrives as a real code block — while a plaintext answer is shown verbatim, with no
/// Markdown read into it. A signature wider than the card wraps to the card's width instead of hiding behind a scroll bar,
/// and the two actions it offers sit at the card's trailing edge, where a reader looks for controls.
/// </summary>
[Collection("forge-app-ui")]
public sealed class EditorHoverCardTests
{
    private static EditorHoverCard NewCard() =>
        new(new TextEditor { Document = new EditorDocument("var x = 1;\n") });

    [Fact]
    public Task Markdown_hover_renders_a_code_block_while_plaintext_is_shown_verbatim() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent(
            [],
            "**Documentation.**\n\n```csharp\nvar x = 1;\n```",
            IsMarkdown: true));

        var block = Assert.Single(card.GetLogicalDescendants().OfType<MarkdownCodeBlock>());
        Assert.Equal("var x = 1;", block.CopyText.TrimEnd('\n'));
        // Markers are markup, not text: nothing may show "**" to the reader.
        Assert.DoesNotContain(
            card.GetLogicalDescendants().OfType<TextBlock>(),
            text => text.Text is not null && text.Text.Contains("**", StringComparison.Ordinal));

        card.Show(new EditorLspHoverContent([], "**not markdown**", IsMarkdown: false));

        Assert.Empty(card.GetLogicalDescendants().OfType<MarkdownCodeBlock>());
        Assert.Contains(
            card.GetLogicalDescendants().OfType<SelectableTextBlock>(),
            text => text.Text == "**not markdown**");

        return Task.CompletedTask;
    });

    [Fact]
    public Task A_signature_wider_than_the_card_wraps_instead_of_hiding_behind_a_scroll_bar() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        // Fluent draws a scrolling view's bar over the view's own bottom edge, and a one-line code block is exactly that
        // height: the bar sat on the only line there was.
        const string Signature = "int Add(int left, int right, int another, int more, int extra, int last, int andMore, int andEvenMore)";
        card.Show(new EditorLspHoverContent([], $"```csharp\n{Signature}\n```", IsMarkdown: true));

        var window = new Window { Width = 640, Height = 500, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);

            var code = Assert.Single(window.GetVisualDescendants().OfType<MarkdownCodeTextView>());
            Assert.True(
                code.Extent.Width <= code.Viewport.Width + 0.5,
                $"the signature still runs past the card sideways: extent {code.Extent.Width}, viewport {code.Viewport.Width}");
            var text = Assert.Single(window.GetVisualDescendants().OfType<MarkdownCodeTextBlock>());
            Assert.True(
                text.Bounds.Height <= code.Viewport.Height + 0.5,
                $"the wrapped signature is cut off: text {text.Bounds.Height} tall, viewport {code.Viewport.Height}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task The_two_actions_end_at_the_cards_trailing_edge() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        card.Show(new EditorLspHoverContent([], "Adds two numbers.", IsMarkdown: false));

        var window = new Window { Width = 640, Height = 400, Content = card };
        window.Show();
        try
        {
            SharedUi.Settle(window, 6);

            var actions = card.GetLogicalDescendants().OfType<Button>().ToList();
            Assert.Equal(2, actions.Count);
            Assert.Equal(
                [InspectorStrings.InspectorEditorLspHoverDefinition, InspectorStrings.InspectorEditorLspHoverReferences],
                actions.Select(button => (button.Content as TextBlock)?.Text ?? button.Content?.ToString()).ToList());

            // Right-aligned inside the card's own padding: the last action ends where the body's text ends.
            var cardRight = card.Bounds.Width - card.Padding.Right;
            var trailing = actions.Max(button =>
                button.TranslatePoint(new Point(button.Bounds.Width, 0), card)!.Value.X);
            // Layout rounds the button row to whole device pixels, so the edge matches within one rather than exactly.
            Assert.True(
                Math.Abs(cardRight - trailing) <= 1,
                $"the actions end at {trailing}, the card's text column ends at {cardRight}");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });
}
