using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Inline code carries no fill, only the monospace face and one step down in ink. A <see cref="Run"/> background is painted
/// after the selection highlight — <c>SelectableTextBlock.RenderTextLayout</c> fills the selection rectangles and then draws
/// the layout, run backgrounds included — so a filled code span punched an opaque hole in the selection band wherever a
/// paragraph was selected: the defect this pins. A fenced code block keeps its own background (a container, painted before
/// the text inside it), so the fill did not have to go away everywhere.
/// </summary>
[Collection("forge-app-ui")]
public sealed class MarkdownInlineCodeTests
{
    [Fact]
    public Task Inline_code_is_monospaced_and_unfilled() => SharedUi.RunAsync(() =>
    {
        var blocks = MarkdownBlockParser.Parse(["见 `Border.git-dock` 与 `Border.git-row` 两处"]);
        var rendered = MarkdownRenderer.RenderBlocks(blocks);
        var window = new Window { Width = 640, Height = 240, Content = rendered };
        window.Show();
        SharedUi.Settle(window);

        var text = Assert.Single(rendered.GetVisualDescendants().OfType<MarkdownTextBlock>());
        var runs = text.Inlines!.OfType<Run>().ToArray();
        Assert.True(window.TryFindResource("FontMono", window.ActualThemeVariant, out var monoResource), "missing resource: FontMono");
        var mono = Assert.IsType<FontFamily>(monoResource);

        var code = runs.Where(run => run.Text is "Border.git-dock" or "Border.git-row").ToArray();
        Assert.Equal(2, code.Length);
        foreach (var run in code)
        {
            // No fill: a Background here would be drawn over the selection band.
            Assert.Null(run.Background);
            Assert.Same(mono, run.FontFamily);
        }

        // The prose around them stays plain text: the face and the ink step mark the code spans, not the paragraph.
        var prose = runs.Single(run => run.Text!.Contains("见 ", StringComparison.Ordinal));
        Assert.Null(prose.Background);
        Assert.NotSame(mono, prose.FontFamily);

        window.Close();
        return Task.CompletedTask;
    });
}
