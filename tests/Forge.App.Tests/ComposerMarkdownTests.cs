using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>The composer's live Markdown ranges: bullets, ordered markers and bold runs keep exact source offsets.</summary>
public sealed class ComposerMarkdownTests
{
    [Fact]
    public void Bullet_ordered_and_bold_ranges_keep_exact_source_offsets()
    {
        var spans = ComposerMarkdown.Analyze("- first\n  * second **bold**\n1. third");

        Assert.Equal(
            [
                new ComposerMarkdownSpan(0, 1, ComposerMarkdownKind.Bullet),
                new ComposerMarkdownSpan(10, 1, ComposerMarkdownKind.Bullet),
                new ComposerMarkdownSpan(19, 2, ComposerMarkdownKind.BoldMarker),
                new ComposerMarkdownSpan(21, 4, ComposerMarkdownKind.BoldText),
                new ComposerMarkdownSpan(25, 2, ComposerMarkdownKind.BoldMarker),
                new ComposerMarkdownSpan(28, 2, ComposerMarkdownKind.Ordered),
            ],
            spans);
    }

    [Fact]
    public void Multiple_bold_runs_on_one_line_are_found_in_order()
    {
        var spans = ComposerMarkdown.Analyze("**a** and **b**");

        Assert.Equal(
            [
                new ComposerMarkdownSpan(0, 2, ComposerMarkdownKind.BoldMarker),
                new ComposerMarkdownSpan(2, 1, ComposerMarkdownKind.BoldText),
                new ComposerMarkdownSpan(3, 2, ComposerMarkdownKind.BoldMarker),
                new ComposerMarkdownSpan(10, 2, ComposerMarkdownKind.BoldMarker),
                new ComposerMarkdownSpan(12, 1, ComposerMarkdownKind.BoldText),
                new ComposerMarkdownSpan(13, 2, ComposerMarkdownKind.BoldMarker),
            ],
            spans);
    }

    [Fact]
    public void Non_list_markers_and_unclosed_bold_stay_plain()
    {
        Assert.Empty(ComposerMarkdown.Analyze("plain - dash\n-item\n1.no-space\n**unclosed\n****"));
    }
}
