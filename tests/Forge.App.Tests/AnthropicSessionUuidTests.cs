using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The session header Anthropic receives: a uuid for a session id that is not one. It has to stay a uuid (the endpoint's own
/// shape), stay stable for a given id (the header labels one session across its requests), and be derived by a hash nobody
/// has to make an exception for in the static analysis.
/// </summary>
public sealed class AnthropicSessionUuidTests
{
    [Fact]
    public void A_session_id_that_is_already_a_guid_is_passed_through()
    {
        var id = Guid.NewGuid().ToString("D");

        Assert.Equal(id, AnthropicProvider.SessionUuid(id));
    }

    [Fact]
    public void Any_other_session_id_becomes_a_stable_name_based_uuid()
    {
        const string id = "87ef91dfc08340a3931192498098d3e9";

        var first = AnthropicProvider.SessionUuid(id);

        Assert.True(Guid.TryParse(first, out var parsed));
        Assert.Equal(first, parsed.ToString("D"));
        Assert.Equal(first, AnthropicProvider.SessionUuid(id));
        Assert.NotEqual(first, AnthropicProvider.SessionUuid(id + "x"));
    }
}
