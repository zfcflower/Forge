using Forge.App.Backend;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A newly connected ACP provider is named <c>&lt;provider&gt;-ACP</c> with an id <c>&lt;provider&gt;-acp</c>, so two ACP
/// providers read as two different providers in settings, in settings.json and under <c>acp/accounts</c>.
/// </summary>
public sealed class AcpProviderIdentityTests
{
    [Fact]
    public void A_new_acp_provider_is_named_after_its_base_name_with_the_acp_marker()
    {
        Assert.Equal("Google Antigravity-ACP", AcpProviderIdentity.Name("Google Antigravity"));
        Assert.Equal("Claude Code-ACP", AcpProviderIdentity.Name("  Claude Code  "));
    }

    [Fact]
    public void A_name_already_carrying_the_acp_marker_keeps_it_once_and_an_empty_name_is_the_marker_itself()
    {
        Assert.Equal("Google Antigravity-ACP", AcpProviderIdentity.Name("Google Antigravity-ACP"));
        Assert.Equal("ACP", AcpProviderIdentity.Name("   "));
    }

    [Fact]
    public void The_id_is_the_slug_of_the_name_plus_the_acp_marker()
    {
        Assert.Equal("google-antigravity-acp", AcpProviderIdentity.Id("Google Antigravity"));
        Assert.Equal("claude-code-2-0-acp", AcpProviderIdentity.Id("Claude Code / 2.0"));
        Assert.Equal("gemini-cli-acp", AcpProviderIdentity.Id("gemini-cli"));
    }

    [Fact]
    public void A_name_with_nothing_to_slug_falls_back_to_acp_and_the_marker_is_never_doubled()
    {
        Assert.Equal("acp", AcpProviderIdentity.Id("我的代理"));
        Assert.Equal("google-antigravity-acp", AcpProviderIdentity.Id("Google Antigravity-acp"));
    }
}
