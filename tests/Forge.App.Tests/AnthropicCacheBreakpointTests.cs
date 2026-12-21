using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Where the Anthropic request puts its message cache breakpoint: on the newest message of the request's own history, so
/// the next request reads that prefix back instead of paying for it twice.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class AnthropicCacheBreakpointTests : IDisposable
{
    private const string BaseUrl = "https://gateway.example/v1";

    private readonly string id = "p-" + Guid.NewGuid().ToString("n");

    public void Dispose() => ProviderDegradations.Clear();

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
            return FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"type":"message_start","message":{"usage":{"input_tokens":5}}}"""),
                FakeSse.Frame("""{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}"""),
                FakeSse.Frame("""{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}"""),
                FakeSse.Frame("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}"""),
                FakeSse.Frame("""{"type":"message_stop"}"""),
            ]));
        }
    }

    /// <summary>Two finished exchanges plus the turn in flight, the shape a real request carries: each message the model
    /// sees is a user message or an assistant message, and adjacent same-role messages merge on the wire.</summary>
    private static ChatRequest Request() => new(
        "sys",
        [],
        [
            ChatMessage.User("one"),
            ChatMessage.Assistant("done one"),
            ChatMessage.User("two"),
            ChatMessage.Assistant("done two"),
            ChatMessage.User("the turn in flight"),
            ChatMessage.User("and its latest result"),
        ],
        new ModelSettings("claude-sonnet-5"),
        new CacheHint(CacheSystemAndTools: true, CacheThroughMessageIndex: 4, Ttl: "1h"));

    /// <summary>The texts of the content blocks that carry a breakpoint; adjacent same-role messages merge into one wire message, so the wire index says nothing about which history message it was.</summary>
    private static List<string> BreakpointTexts(string body)
    {
        using var document = JsonDocument.Parse(body);
        var seen = new List<string>();
        foreach (var message in document.RootElement.GetProperty("messages").EnumerateArray())
        {
            foreach (var block in message.GetProperty("content").EnumerateArray())
            {
                if (block.TryGetProperty("cache_control", out var control)
                    && control.GetProperty("type").GetString() == "ephemeral")
                {
                    seen.Add(block.GetProperty("text").GetString()!);
                }
            }
        }

        return seen;
    }

    [Fact]
    public async Task Only_the_turn_tail_carries_a_message_breakpoint()
    {
        var handler = new CapturingHandler();
        var provider = new AnthropicProvider(new ProviderConfig(id, "anthropic", BaseUrl, "k"), new HttpClient(handler));

        await DrainAsync(provider, Request());

        // The turn's last message carries the one message breakpoint; the system prompt and the last tool each carry their own
        // breakpoint, and all share the same lifetime.
        Assert.Equal(["the turn in flight"], BreakpointTexts(handler.Body));
        Assert.Contains("\"ttl\":\"1h\"", handler.Body, StringComparison.Ordinal);
    }

    private static async Task DrainAsync(IChatProvider provider, ChatRequest request)
    {
        await foreach (var _ in provider.StreamAsync(request, CancellationToken.None))
        {
        }
    }
}
