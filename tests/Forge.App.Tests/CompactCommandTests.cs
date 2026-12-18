using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Which composer input is the <c>/compact</c> command: OpenCode's manual compaction takes no focus text, so only the
/// command word alone (ignoring surrounding whitespace and case) is the command.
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
    [InlineData("/compact focus")]
    [InlineData("/compactfoo")]
    [InlineData("请 /compact")]
    [InlineData("/compact/")]
    [InlineData("")]
    [InlineData("   ")]
    public void Anything_else_is_an_ordinary_message(string text) =>
        Assert.False(SessionWorkspaceViewModel.IsCompactCommand(text));
}
