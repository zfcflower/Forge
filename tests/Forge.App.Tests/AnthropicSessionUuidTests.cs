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
        // Not a guid in any shape: a 32-hex id would be parsed as one and would never reach the hash.
        const string id = "session-87ef91df";

        var first = AnthropicProvider.SessionUuid(id);

        Assert.True(Guid.TryParse(first, out var parsed));
        Assert.Equal(first, parsed.ToString("D"));
        Assert.Equal(first, AnthropicProvider.SessionUuid(id));
        Assert.NotEqual(first, AnthropicProvider.SessionUuid(id + "x"));

        // Pinned absolutely: the derivation is SHA-256 over the id, first 16 bytes, version nibble 0x3 and the RFC 4122
        // variant kept. A change to the hash or to those bits is a change to a value the endpoint has already seen.
        Assert.Equal("7e15033f-dd71-3982-8d50-428bca623699", AnthropicProvider.SessionUuid(id));
        Assert.Equal(3, parsed.Version);
        Assert.Equal(0x80, (int)parsed.ToByteArray()[8] & 0xC0);
    }
}
