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

    [Fact]
    public void Continuing_a_markdown_list_repeats_or_increments_the_marker()
    {
        Assert.Equal(new ComposerListEdit(6, 0, "\n- "), ComposerMarkdown.ContinueList("- item", 6, 6));
        Assert.Equal(new ComposerListEdit(8, 0, "\n  * "), ComposerMarkdown.ContinueList("  * item", 8, 8));
        Assert.Equal(new ComposerListEdit(3, 0, "\n+ "), ComposerMarkdown.ContinueList("+ a", 3, 3));
        Assert.Equal(new ComposerListEdit(4, 0, "\n2. "), ComposerMarkdown.ContinueList("1. a", 4, 4));
        Assert.Equal(new ComposerListEdit(7, 0, "\n4) "), ComposerMarkdown.ContinueList("3) item", 7, 7));
        Assert.Equal(new ComposerListEdit(3, 0, "\n- "), ComposerMarkdown.ContinueList("- one", 3, 3));
        Assert.Equal(new ComposerListEdit(2, 2, "\n- "), ComposerMarkdown.ContinueList("- item", 2, 4));
        Assert.Null(ComposerMarkdown.ContinueList("plain text", 10, 10));
        Assert.Null(ComposerMarkdown.ContinueList("- item", 0, 0));
        Assert.Null(ComposerMarkdown.ContinueList("- one\n- two", 4, 8));
    }

    [Fact]
    public void Continuing_an_empty_list_item_removes_its_marker()
    {
        Assert.Equal(new ComposerListEdit(0, 2, string.Empty), ComposerMarkdown.ContinueList("- ", 2, 2));
        Assert.Equal(new ComposerListEdit(7, 4, string.Empty), ComposerMarkdown.ContinueList("before\n  - ", 11, 11));
    }

    [Fact]
    public void CRLF_and_lone_CR_load_lists_keep_their_line_terminators()
    {
        Assert.Equal(
            [
                new ComposerMarkdownSpan(0, 1, ComposerMarkdownKind.Bullet),
                new ComposerMarkdownSpan(8, 1, ComposerMarkdownKind.Bullet),
                new ComposerMarkdownSpan(14, 1, ComposerMarkdownKind.Bullet),
            ],
            ComposerMarkdown.Analyze("- item\r\n* two\r- three"));

        var edit = ComposerMarkdown.ContinueList("- item\r\n- two", 6, 6);
        Assert.Equal(new ComposerListEdit(6, 0, "\r\n- "), edit);
        var value = "- item\r\n- two";
        Assert.Equal(
            "- item\r\n- \r\n- two",
            value[..edit!.Value.Start] + edit.Value.Replacement + value[(edit.Value.Start + edit.Value.Length)..]);
        Assert.Equal(new ComposerListEdit(13, 0, "\r\n- "), ComposerMarkdown.ContinueList("- item\r\n- two", 13, 13));

        Assert.Equal(
            new ComposerListEdit(8, 2, string.Empty),
            ComposerMarkdown.ContinueList("before\r\n- \r\nafter", 10, 10));
    }
}
