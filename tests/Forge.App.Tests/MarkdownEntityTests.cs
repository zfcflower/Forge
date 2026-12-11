using Forge.App.Changes.Markdown;
using Forge.App.Editing;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A Markdown text carries HTML character references — a language server's hover answer and a doc comment that went
/// through an XML escaper both arrive with <c>&amp;nbsp;</c> in them — and the reader must see the character, not the
/// escape (forge-app-sessions/R15). The hover card was where this showed: it renders the server's answer with this same
/// parser, so the table's escapes reached the card verbatim.
/// </summary>
public sealed class MarkdownEntityTests
{
    [Theory]
    [InlineData("资料&nbsp;链接", "资料 链接")]
    [InlineData("&#160;与&#xA0;", " 与 ")]
    [InlineData("a&amp;b", "a&b")]
    [InlineData("&lt;T&gt;", "<T>")]
    [InlineData("&quot;name&quot; &apos;x&apos;", "\"name\" 'x'")]
    [InlineData("&#65;&#x42;", "AB")]
    // Decoded once: the reader sees the escape the author quoted, not the character it stands for.
    [InlineData("&amp;lt;", "&lt;")]
    public void ReferencesBecomeTheCharactersTheyStandFor(string markdown, string expected)
    {
        var inlines = MarkdownBlockParser.ParseInlines(markdown);

        Assert.Equal(expected, MarkdownBlockParser.PlainText(inlines));
    }

    [Theory]
    [InlineData("AT&T")]
    [InlineData("&foo;")]
    [InlineData("&nbs")]
    [InlineData("&#0;")]
    [InlineData("&#xD800;")]
    [InlineData("&#99999999;")]
    // Prose, not a reference: an ampersand or a space before the semicolon ends the search.
    [InlineData("a & b; c")]
    [InlineData("&amp &bogus")]
    public void AnythingThatIsNotAReferenceStaysLiteral(string markdown)
    {
        var inlines = MarkdownBlockParser.ParseInlines(markdown);

        Assert.Equal(markdown, MarkdownBlockParser.PlainText(inlines));
    }

    [Fact]
    public void CodeKeepsItsReferences()
    {
        var inlines = MarkdownBlockParser.ParseInlines("见 `&nbsp;` 处");
        var code = Assert.Single(inlines, inline => inline.Kind == MdInlineKind.Code);
        Assert.Equal("&nbsp;", code.Text);

        var fence = MarkdownBlockParser.Parse(["```", "a&nbsp;b", "```"]);
        var block = Assert.Single(fence);
        Assert.Equal(MdBlockKind.Code, block.Kind);
        Assert.Equal("a&nbsp;b", block.Text);
    }

    [Fact]
    public void ThePlainTextOfServerMarkupDecodesOnce()
    {
        // The hover card's plaintext branch reads the same table: one pass, so a quoted escape survives (EditorLspMarkup).
        Assert.Equal("a b &lt; <T>", EditorLspMarkup.ToPlain("a&nbsp;b &amp;lt; &lt;T&gt;"));
    }
}
