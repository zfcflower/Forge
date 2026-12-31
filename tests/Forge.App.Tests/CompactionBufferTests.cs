using Forge.App.Backend;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

public sealed class CompactionBufferTests
{
    [Fact]
    public void Numeric_token_buffer_parses_through_the_core_and_settings_parsers()
    {
        Assert.True(CompactionBuffer.TryParse("50000", out var direct));
        Assert.Equal(50000, direct.Tokens);
        Assert.Null(direct.Percent);
        Assert.True(direct.IsValid);
        Assert.Equal(50000, direct.Resolve(200_000) ?? -1);

        Assert.True(ForgeSettingsStore.TryParseCompactionBuffer("50000", out var stored));
        Assert.True(stored is { Tokens: 50000, Percent: null, IsValid: true });
    }

    [Fact]
    public void Percent_buffer_parses_and_invalid_text_is_rejected()
    {
        Assert.True(CompactionBuffer.TryParse("15%", out var percent));
        Assert.Equal(15d, percent.Percent);
        Assert.Equal(30_000, percent.Resolve(200_000) ?? -1);

        Assert.True(ForgeSettingsStore.TryParseCompactionBuffer("15%", out var stored));
        Assert.True(stored is { Percent: 15d, Tokens: null, IsValid: true });
        Assert.False(CompactionBuffer.TryParse("150%", out _));
        Assert.False(CompactionBuffer.TryParse("-5", out _));
        Assert.False(ForgeSettingsStore.TryParseCompactionBuffer("abc", out _));
        Assert.True(CompactionBuffer.TryParse(" 50000 ", out var padded));
        Assert.Equal(50000, padded.Tokens);
    }
}
