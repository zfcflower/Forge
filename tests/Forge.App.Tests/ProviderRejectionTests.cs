using System.Net;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;
using Xunit.Sdk;

namespace Forge.App.Tests;

/// <summary>
/// What a rejected request leaves the user holding: one sentence the server actually said, with the hints that name a fix, and
/// the body it came from kept for the phrase rules and for support. Two bodies here are pasted verbatim from this app's
/// <c>turn_metrics</c> — the OpenCode gateway's opaque 400 and its deprecated-model 410.
/// </summary>
// The degradation table is process-wide: this class adds entries and clears the whole table in Dispose, and a
// ProviderServices.Reload clears it too (the composer, the model-metadata window, the reopen statistics all call one).
// See ProviderDegradationsCollection for why that collection runs alone.
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderRejectionTests : IDisposable
{
    private const string GatewayInvalidRequest =
        """{"error":{"param":null,"type":"invalid_request_error","message":"Upstream request failed: [invalid_request] the request is invalid (request_id: gw-bc59b9977860-107a68)"}}""";

    private const string DeprecatedModel =
        """{"type":"error","error":{"type":"ModelDeprecated","message":"Model longcat-2.5-free has been deprecated. Use longcat-2.5 instead."},"metadata":{"model":"longcat-2.5-free","replacement":"longcat-2.5"}}""";

    private const string PromptCacheKeyNamedInParam =
        """{"error":{"type":"invalid_request_error","param":"prompt_cache_key","message":"Unknown parameter"}}""";

    private readonly string id = "opencode";

    public void Dispose() => ProviderDegradations.Clear();

    /// <summary>Serves one canned answer per attempt and keeps every request body the adapter sent.</summary>
    private sealed class Handler(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return answer(Bodies.Count);
        }
    }

    private static HttpResponseMessage Refused(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Completed() =>
        FakeSse.Ok(FakeSse.Body(
        [
            FakeSse.Frame("""{"choices":[{"delta":{"content":"ok"}}]}"""),
            FakeSse.Frame("""{"choices":[{"delta":{},"finish_reason":"stop"}]}"""),
            FakeSse.Done,
        ]));

    private OpenAiCompatibleProvider Provider(Handler handler, ProviderOptions? options = null) =>
        new(new ProviderConfig(id, "openai-compatible", "https://gateway.example/v1", "k"), new HttpClient(handler), options: options);

    private static ChatRequest Request() =>
        new("sys", [], [ChatMessage.User("hi")], new ModelSettings("glm-5.3")) { CacheRoutingKey = "root-1" };

    private static async Task<ProviderException> Refusal(OpenAiCompatibleProvider provider)
    {
        try
        {
            await foreach (var _ in provider.StreamAsync(Request(), CancellationToken.None))
            {
            }
        }
        catch (ProviderException failure)
        {
            return failure;
        }

        throw new XunitException("the request was expected to be refused");
    }

    [Fact]
    public async Task A_gateway_refusal_reaches_the_user_as_the_sentence_the_gateway_wrote()
    {
        var provider = Provider(new Handler(_ => Refused(HttpStatusCode.BadRequest, GatewayInvalidRequest)));

        var failure = await Refusal(provider);

        Assert.Equal(
            "opencode returned 400 BadRequest: Upstream request failed: [invalid_request] the request is invalid"
            + " (request_id: gw-bc59b9977860-107a68)",
            failure.Message);
        Assert.Equal(GatewayInvalidRequest, failure.Data[ProviderErrors.ErrorBodyKey]);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public async Task A_deprecated_model_refusal_names_the_model_to_switch_to()
    {
        var provider = Provider(new Handler(_ => Refused(HttpStatusCode.Gone, DeprecatedModel)));

        var failure = await Refusal(provider);

        Assert.Equal(
            "opencode returned 410 Gone: Model longcat-2.5-free has been deprecated. Use longcat-2.5 instead."
            + " (type: ModelDeprecated) (use: longcat-2.5)",
            failure.Message);
    }

    [Fact]
    public async Task A_refusal_that_names_the_cache_field_only_in_param_still_degrades()
    {
        // The field is named in `param` and not in the sentence: matching the readable message alone would lose the recovery this
        // adapter already had, and a turn that used to survive would start failing on a 400.
        var handler = new Handler(attempt => attempt == 1
            ? Refused(HttpStatusCode.BadRequest, PromptCacheKeyNamedInParam)
            : Completed());
        var provider = Provider(handler, new ProviderOptions { SendPromptCacheKey = true });

        await foreach (var _ in provider.StreamAsync(Request(), CancellationToken.None))
        {
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("prompt_cache_key", handler.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("prompt_cache_key", handler.Bodies[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_that_names_only_the_retention_keeps_the_cache_key()
    {
        var handler = new Handler(attempt => attempt == 1
            ? Refused(HttpStatusCode.BadRequest, """{"error":{"param":"prompt_cache_retention","message":"Unsupported value"}}""")
            : Completed());
        var provider = Provider(handler, new ProviderOptions { SendPromptCacheKey = true, SendPromptCacheRetention = true });

        await foreach (var _ in provider.StreamAsync(Request(), CancellationToken.None))
        {
        }

        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("\"prompt_cache_retention\":\"24h\"", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"prompt_cache_key\":\"root-1\"", handler.Bodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("prompt_cache_retention", handler.Bodies[1], StringComparison.Ordinal);

        // Remembered for the endpoint: the next provider never sends the retention, and still sends the key.
        var next = new Handler(_ => Completed());
        await foreach (var _ in Provider(next, new ProviderOptions { SendPromptCacheKey = true, SendPromptCacheRetention = true })
                           .StreamAsync(Request(), CancellationToken.None))
        {
        }

        Assert.Contains("\"prompt_cache_key\":\"root-1\"", next.Bodies[0], StringComparison.Ordinal);
        Assert.DoesNotContain("prompt_cache_retention", next.Bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_that_is_not_json_still_arrives_on_one_line()
    {
        var provider = Provider(new Handler(_ => Refused(HttpStatusCode.BadGateway, "<html>\n  <body>bad gateway</body>\n</html>")));

        var failure = await Refusal(provider);

        Assert.Equal("opencode returned 502 BadGateway: <html> <body>bad gateway</body> </html>", failure.Message);
    }

    /// <summary>
    /// A too-long refusal that states the window is what the agent loop sizes its shrink by, so the window and the prompt count
    /// have to come out of every shape the servers write. The prompt count is the prompt's own: a server that splits what was
    /// requested into messages and completion is read by its messages share, not by the total that includes the output cap.
    /// </summary>
    [Theory]
    [InlineData(
        """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""",
        200_000, 210_000)]
    [InlineData(
        """{"error":{"message":"This model's maximum context length is 128000 tokens. However, your messages resulted in 130532 tokens. Please reduce the length of the messages.","type":"invalid_request_error","param":"messages","code":"context_length_exceeded"}}""",
        128_000, 130_532)]
    [InlineData(
        """{"error":{"message":"This model's maximum context length is 128,000 tokens. However, your messages resulted in 130,532 tokens.","code":"context_length_exceeded"}}""",
        128_000, 130_532)]
    [InlineData(
        """{"object":"error","message":"This model's maximum context length is 32768 tokens. However, you requested 34000 tokens (30000 in the messages, 4000 in the completion). Please reduce the length of the messages or completion.","type":"BadRequestError","param":null,"code":400}""",
        32_768, 30_000)]
    [InlineData(
        """{"error":{"code":"context_length_exceeded","message":"Your input exceeds the context window of this model."}}""",
        0, 0)]
    public async Task A_too_long_refusal_yields_the_window_and_prompt_size_it_states(string body, int window, int prompt)
    {
        var failure = await Refusal(Provider(new Handler(_ => Refused(HttpStatusCode.BadRequest, body))));

        Assert.True(ProviderErrors.IsContextOverflow(failure));
        Assert.Equal(window > 0, ProviderErrors.TryReadContextLimit(failure, out var limit, out var counted));
        Assert.Equal((window, prompt), (limit, counted));
    }

    /// <summary>
    /// forge-core-providers R11, forge-core-loop「轮内模型回退」: the status decides first and the text only speaks for the
    /// statuses a model refusal arrives under - a bare 410 is a gone model, a 403 or a plain 400 is not, and a retryable or
    /// 429 failure never counts even when its text names a model.
    /// </summary>
    [Theory]
    [InlineData(410, "gone", false, true)]
    [InlineData(410, "model_not_found", false, true)]
    [InlineData(429, "model_not_found", false, false)]
    [InlineData(400, "model_not_found", true, false)]
    [InlineData(400, "model_not_found", false, true)]
    [InlineData(403, "model_not_found", false, false)]
    [InlineData(400, "the request was malformed", false, false)]
    [InlineData(404, "not_found_error", false, true)]
    [InlineData(null, "unknown model", false, true)]
    public void Model_unavailable_classification_follows_status_and_retryability(int? status, string text, bool retryable, bool expected)
    {
        var exception = new ProviderException($"provider refused: {text}", retryable, status);

        Assert.Equal(expected, ProviderErrors.IsModelUnavailable(exception));
    }

    /// <summary>
    /// Every phrase the built-in wire formats use for a refused model reads as model-unavailable on the statuses that carry
    /// it (400, 404, and an in-stream error with no status), so a provider that spells its refusal one of these ways reaches
    /// the loop's fallback instead of failing the run.
    /// </summary>
    [Theory]
    [InlineData("model_not_found")]
    [InlineData("not_found_error")]
    [InlineData("does not exist")]
    [InlineData("not a valid model")]
    [InlineData("no endpoints found")]
    [InlineData("unknown model")]
    [InlineData("deprecated")]
    [InlineData("not available")]
    [InlineData("invalid model")]
    public void Every_listed_model_unavailable_phrase_counts_on_400_404_and_in_stream(string phrase)
    {
        foreach (var status in new int?[] { 400, 404, null })
        {
            var exception = new ProviderException($"provider refused: {phrase}", retryable: false, statusCode: status);

            Assert.True(ProviderErrors.IsModelUnavailable(exception));
        }
    }
}
