using Avalonia.Controls;
using Avalonia.LogicalTree;
using AvaloniaEdit;
using Forge.App.Changes.Markdown;
using Forge.App.Editing;
using Forge.App.Views;
using Xunit;
using EditorDocument = AvaloniaEdit.Document.TextDocument;

namespace Forge.App.Tests;

/// <summary>
/// The hover card's contract with the server: a Markdown answer is rendered as Markdown — the body is the transcript's
/// renderer, so a fenced signature arrives as a real code block — while a plaintext answer is shown verbatim, with no
/// Markdown read into it. Pinning is a state the reader sets, not a redraw of the same thing.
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
    public Task Pinning_is_reader_driven_and_announced_once_per_toggle() => SharedUi.RunAsync(() =>
    {
        var card = NewCard();
        var announced = 0;
        card.PinToggled += (_, _) => announced++;

        card.SetPinned(true);

        Assert.True(card.Pinned);
        Assert.Equal(0, announced);

        card.SetPinned(true, raise: true);
        card.SetPinned(false, raise: true);

        Assert.False(card.Pinned);
        Assert.Equal(2, announced);

        return Task.CompletedTask;
    });
}
