using System.Net;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The provider-reported cache lifetime OpenCode reads from raw usage: Anthropic's cache_creation split, and OpenAI's
/// cache_write_tokens_details TTL buckets, with the documented precedence.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderCacheTtlTests : IDisposable
{
    private const string BaseUrl = "https://gateway.example/v1";
    private readonly string id = "p-" + Guid.NewGuid().ToString("n");

    public void Dispose() => ProviderDegradations.Clear();

    private static ChatRequest Request() => new("sys", [], [ChatMessage.User("hi")], new ModelSettings("m"));

    private static async Task<MessageCompleted> CompletedAsync(IChatProvider provider)
    {
        ChatStreamEvent? last = null;
        await foreach (var evt in provider.StreamAsync(Request(), TestContext.Current.CancellationToken))
        {
            last = evt;
        }

        return Assert.IsType<MessageCompleted>(last);
    }

    [Fact]
    public async Task Anthropic_reports_hour_and_five_minute_cache_writes_with_hour_precedence()
    {
        static HttpResponseMessage Response(string cacheCreation) =>
            FakeSse.Ok(FakeSse.Body([
                FakeSse.Frame(
                    "{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":5,\"cache_creation\":"
                    + cacheCreation + "}}}"),
                FakeSse.Frame("""{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":3}}"""),
                FakeSse.Frame("""{"type":"message_stop"}"""),
            ]));

        var oneHour = await CompletedAsync(new AnthropicProvider(
            new ProviderConfig(id, "anthropic", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response("""{"ephemeral_1h_input_tokens":2,"ephemeral_5m_input_tokens":5}"""))) ));
        Assert.Equal("1h", oneHour.CacheTtl);

        var fiveMinutes = await CompletedAsync(new AnthropicProvider(
            new ProviderConfig(id, "anthropic", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response("""{"ephemeral_1h_input_tokens":0,"ephemeral_5m_input_tokens":5}""")))));
        Assert.Equal("5m", fiveMinutes.CacheTtl);

        var unsplit = await CompletedAsync(new AnthropicProvider(
            new ProviderConfig(id, "anthropic", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response("{}")))));
        Assert.Null(unsplit.CacheTtl);
    }

    [Fact]
    public async Task Responses_reads_cache_write_ttl_details_and_prefers_thirty_minutes()
    {
        static HttpResponseMessage Response(string usage) =>
            FakeSse.Ok(FakeSse.Body([
                FakeSse.Frame(
                    "{\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],\"usage\":"
                    + usage + "}}"),
            ]));

        var thirtyMinutes = await CompletedAsync(new OpenAiResponsesProvider(
            new ProviderConfig(id, "openai-responses", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response(
                """{"input_tokens":10,"output_tokens":2,"input_tokens_details":{"cache_write_tokens_details":{"ttl_30m_tokens":3,"ttl_12h_tokens":1}}}""")))));
        Assert.Equal("30m", thirtyMinutes.CacheTtl);

        var twelveHours = await CompletedAsync(new OpenAiResponsesProvider(
            new ProviderConfig(id, "openai-responses", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response(
                """{"prompt_tokens":10,"completion_tokens":2,"prompt_tokens_details":{"cache_write_tokens_details":{"ttl_30m_tokens":0,"ttl_12h_tokens":7}}}""")))));
        Assert.Equal("12h", twelveHours.CacheTtl);

        var none = await CompletedAsync(new OpenAiResponsesProvider(
            new ProviderConfig(id, "openai-responses", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response(
                """{"input_tokens":10,"output_tokens":2,"input_tokens_details":{"cached_tokens":4}}""")))));
        Assert.Null(none.CacheTtl);
    }

    [Fact]
    public async Task OpenAi_compatible_reads_ttl_from_prompt_or_input_token_details()
    {
        static HttpResponseMessage Response(string usage) =>
            FakeSse.Ok(FakeSse.Body([
                FakeSse.Frame($$"""{"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{{usage}}}"""),
                FakeSse.Done,
            ]));

        var thirtyMinutes = await CompletedAsync(new OpenAiCompatibleProvider(
            new ProviderConfig(id, "openai-compatible", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response(
                """{"prompt_tokens":10,"completion_tokens":2,"prompt_tokens_details":{"cache_write_tokens_details":{"ttl_30m_tokens":2}}}""")))));
        Assert.Equal("30m", thirtyMinutes.CacheTtl);

        var twelveHours = await CompletedAsync(new OpenAiCompatibleProvider(
            new ProviderConfig(id, "openai-compatible", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response(
                """{"prompt_tokens":10,"completion_tokens":2,"input_tokens_details":{"cache_write_tokens_details":{"ttl_12h_tokens":4}}}""")))));
        Assert.Equal("12h", twelveHours.CacheTtl);

        var none = await CompletedAsync(new OpenAiCompatibleProvider(
            new ProviderConfig(id, "openai-compatible", BaseUrl, "k"),
            new HttpClient(new FakeSse.Handler(_ => Response(
                """{"prompt_tokens":10,"completion_tokens":2}""")))));
        Assert.Null(none.CacheTtl);
    }
}
