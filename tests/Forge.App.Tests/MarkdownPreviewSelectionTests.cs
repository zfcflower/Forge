using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Markdown preview is a selectable area through the same <see cref="SelectableRegion"/> as the transcript cards: drag
/// across blocks, Ctrl+A/C and the menu all work on its rendered blocks, including virtualized ones, while the per-code-block
/// copy badge that a preview has always shown stays put.
/// </summary>
[Collection("forge-app-ui")]
public sealed class MarkdownPreviewSelectionTests
{
    [Fact]
    public Task Preview_select_all_joins_blocks_with_code_fences_and_clears_on_text_change() => SharedUi.RunAsync(() =>
    {
        var view = new MarkdownTextView { Text = "first paragraph\n\n```\nvar x = 1;\n```\n\nlast paragraph" };
        var window = new Window { Width = 480, Height = 300, Content = view };
        window.Show();
        SharedUi.Settle(window);

        view.Selection.SelectAll();

        Assert.True(view.Selection.HasSelection);
        var paragraphs = window.GetVisualDescendants().OfType<MarkdownTextBlock>().ToArray();
        Assert.Equal(2, paragraphs.Length);
        Assert.Equal((0, "first paragraph".Length), (paragraphs[0].SelectionStart, paragraphs[0].SelectionEnd));
        Assert.Equal((0, "last paragraph".Length), (paragraphs[1].SelectionStart, paragraphs[1].SelectionEnd));
        Assert.Equal(
            "first paragraph\n\n```\nvar x = 1;\n```\n\nlast paragraph",
            view.Selection.SelectedText());

        // The preview is outside a card, so a code block keeps its own copy button next to the region's menu.
        Assert.Contains(
            window.GetVisualDescendants().OfType<Control>(),
            control => AutomationProperties.GetAutomationId(control) == "md-code-copy");

        view.Text = "replacement";
        SharedUi.Settle(window);

        Assert.False(view.Selection.HasSelection);
        Assert.Null(view.Selection.SelectedText());
        var replacement = Assert.Single(window.GetVisualDescendants().OfType<MarkdownTextBlock>());
        Assert.Equal((0, 0), (replacement.SelectionStart, replacement.SelectionEnd));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Preview_select_all_covers_virtualized_blocks_and_reapplies_after_scroll() => SharedUi.RunAsync(() =>
    {
        var source = new StringBuilder();
        var expected = new StringBuilder();
        for (var index = 0; index < 30; index++)
        {
            var paragraph = $"Paragraph {index} with enough words to take a few wrapped lines so the preview scrolls.";
            if (index > 0)
            {
                source.Append("\n\n");
                expected.Append("\n\n");
            }

            source.Append(paragraph);
            expected.Append(paragraph);
        }

        source.Append("\n\n```\nvar x = 1;\n```\n");
        expected.Append("\n\n```\nvar x = 1;\n```");
        var view = new MarkdownTextView { Text = source.ToString() };
        var scroller = new ScrollViewer { Content = view, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        var window = new Window { Width = 800, Height = 320, Content = scroller };
        window.Show();
        SharedUi.Settle(window);

        var panel = Assert.Single(window.GetVisualDescendants().OfType<MarkdownBlockPanel>());
        Assert.Contains(panel.Entries, entry => entry.Control is null);

        view.Selection.SelectAll();
        Assert.Equal(expected.ToString(), view.Selection.SelectedText());

        scroller.Offset = new Vector(0, scroller.Extent.Height);
        SharedUi.Settle(window);

        var code = Assert.Single(window.GetVisualDescendants().OfType<MarkdownCodeTextBlock>());
        Assert.Equal((0, "var x = 1;".Length), (code.SelectionStart, code.SelectionEnd));
        Assert.Equal(expected.ToString(), view.Selection.SelectedText());
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Dragging_across_preview_blocks_selects_one_continuous_range() => SharedUi.RunAsync(() =>
    {
        var view = new MarkdownTextView { Text = "alpha beta\n\nsecond paragraph" };
        var window = new Window { Width = 480, Height = 240, Content = view };
        window.Show();
        SharedUi.Settle(window);

        var blocks = window.GetVisualDescendants().OfType<MarkdownTextBlock>().ToArray();
        Assert.Equal(2, blocks.Length);
        var first = blocks[0].Text!;
        var second = blocks[1].Text!;
        var start = blocks[0].TranslatePoint(new Point(4, blocks[0].Bounds.Height / 2), window)!.Value;
        var end = blocks[1].TranslatePoint(new Point(24, blocks[1].Bounds.Height / 2), window)!.Value;
        var anchor = blocks[0].IndexAt(window.TranslatePoint(start, blocks[0])!.Value);
        var head = blocks[1].IndexAt(window.TranslatePoint(end, blocks[1])!.Value);
        Assert.InRange(anchor, 0, first.Length - 1);
        Assert.InRange(head, 1, second.Length);

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        SharedUi.Settle(window);

        Assert.True(view.Selection.HasSelection);
        Assert.Equal((anchor, first.Length), (blocks[0].SelectionStart, blocks[0].SelectionEnd));
        Assert.Equal((0, head), (blocks[1].SelectionStart, blocks[1].SelectionEnd));
        Assert.Equal(
            $"{first[anchor..]}\n\n{second[..head]}",
            view.Selection.SelectedText());
        window.Close();
        return Task.CompletedTask;
    });
}
