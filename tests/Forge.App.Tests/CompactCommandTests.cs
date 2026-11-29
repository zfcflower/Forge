using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Which composer input is the <c>/compact</c> command. Folding is deterministic, so the command takes no focus text - and a
/// prefix match would swallow what the user typed after it: <c>/compact 只看认证</c> would fold the session and quietly drop
/// the words instead of sending them. Only the command word alone is the command; anything else is an ordinary message.
/// </summary>
public class CompactCommandTests
{
    [Theory]
    [InlineData("/compact")]
    [InlineData("/COMPACT")]
    [InlineData("/Compact")]
    [InlineData("  /compact  ")]
    [InlineData("/compact\n")]
    public void The_command_word_alone_is_the_command(string text) =>
        Assert.True(SessionWorkspaceViewModel.IsCompactCommand(text));

    [Theory]
    [InlineData("/compact 只看认证")]
    [InlineData("/compact\tfocus")]
    [InlineData("/compact\n只看认证")]
    [InlineData("/compactfoo")]
    [InlineData("请 /compact")]
    [InlineData("/compact/")]
    [InlineData("")]
    [InlineData("   ")]
    public void Anything_else_is_an_ordinary_message(string text) =>
        Assert.False(SessionWorkspaceViewModel.IsCompactCommand(text));
}
