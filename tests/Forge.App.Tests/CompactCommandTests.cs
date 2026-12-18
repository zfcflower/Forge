using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Which composer input is the <c>/compact [focus]</c> command. The command word alone, or followed by whitespace and focus
/// text for the summarizer, is the command; a prefix without a word boundary (<c>/compactfoo</c>, <c>/compact/</c>) or
/// anything before it is an ordinary message.
/// </summary>
public class CompactCommandTests
{
    [Theory]
    [InlineData("/compact", null)]
    [InlineData("/COMPACT", null)]
    [InlineData("/Compact", null)]
    [InlineData("  /compact  ", null)]
    [InlineData("/compact\n", null)]
    [InlineData("/compact focus", "focus")]
    [InlineData("/compact\tfocus", "focus")]
    [InlineData("/compact 只看认证", "只看认证")]
    [InlineData("/compact\n只看认证", "只看认证")]
    public void The_command_word_alone_or_with_focus_is_the_command(string text, string? focus)
    {
        Assert.True(SessionWorkspaceViewModel.TryParseCompactCommand(text, out var parsed));
        Assert.Equal(focus, parsed);
    }

    [Theory]
    [InlineData("/compactfoo")]
    [InlineData("请 /compact")]
    [InlineData("/compact/")]
    [InlineData("")]
    [InlineData("   ")]
    public void Anything_else_is_an_ordinary_message(string text) =>
        Assert.False(SessionWorkspaceViewModel.IsCompactCommand(text));
}
