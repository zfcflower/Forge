using System.Net;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Google's native generateContent protocol: one wire format two products speak. What the adapter owes its readers is a
/// stream parsed into the same blocks every other adapter yields, a request that replays what the model asked for, and the
/// two addresses — the Gemini API's and Vertex AI's — derived from the entry rather than typed into a URL.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ProviderGoogleTests : IDisposable
{
    private const string Model = "gemini-3-pro";

    private static readonly string[] ThoughtTexts = ["weighing it"];

    private static readonly string[] AnswerTexts = ["Reading the file."];

    private static readonly string[] TurnRoles = ["user", "model", "user"];

    private static readonly string[] GeminiIds = ["gemini-3-pro", "gemini-3-flash"];

    private static readonly string[] VertexIds = ["gemini-3-pro", "gemma-4-31b-it"];

    /// <summary>
    /// The longest region that still builds a legal first label: 52 characters plus "-aiplatform" fill one DNS label
    /// exactly. A bare 64-character limit on the value would have let 53 through into a host no resolver accepts.
    /// </summary>
    private static readonly string LongestRegion = new('a', 52);

    public void Dispose() => ProviderDegradations.Clear();

    private static ProviderConfig Config(string baseUrl, GoogleWire? vertex = null) =>
        new("google", ProviderFactory.GoogleGeminiKind, baseUrl, "k", Google: vertex);

    private static string Completion(
        string text,
        string finishReason = "STOP",
        string usage = """{"promptTokenCount":7,"candidatesTokenCount":3}""") =>
        $$"""{"candidates":[{"content":{"parts":[{"text":"{{text}}"}]},"finishReason":"{{finishReason}}"}],"usageMetadata":{{usage}}}""";

    private static async Task<List<ChatStreamEvent>> StreamAsync(IChatProvider provider, ChatRequest request)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var evt in provider.StreamAsync(request, CancellationToken.None))
        {
            events.Add(evt);
        }

        return events;
    }

    private static ChatRequest Turn(params ChatMessage[] messages) =>
        new("be brief", [], messages, new ModelSettings(Model));

    [Fact]
    public async Task A_stream_splits_thoughts_from_the_answer_and_keeps_the_calls_receipt()
    {
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"candidates":[{"content":{"parts":[{"text":"weighing it","thought":true}]}}]}"""),
                FakeSse.Frame("""{"candidates":[{"content":{"parts":[{"text":"Reading the file."}]}}]}"""),
                FakeSse.Frame("""{"candidates":[{"content":{"parts":[{"functionCall":{"name":"read","args":{"path":"a.cs"},"id":"c1"},"thoughtSignature":"sig-1"}]}}]}"""),
                FakeSse.Frame(Completion("", usage: """{"promptTokenCount":120,"candidatesTokenCount":9,"thoughtsTokenCount":40,"cachedContentTokenCount":100}""")),
            ])))));

        var events = await StreamAsync(provider, Turn(ChatMessage.User("read a.cs")));

        // A thought is a reasoning increment, never answer text: a summary shown as the answer would be indistinguishable
        // from the model having said it.
        Assert.Equal(ThoughtTexts, events.OfType<ThinkingDelta>().Select(delta => delta.Text));
        Assert.Equal(AnswerTexts, events.OfType<TextDelta>().Select(delta => delta.Text));
        var started = Assert.Single(events.OfType<ToolCallStarted>());
        Assert.Equal(("c1", "read"), (started.Id, started.Name));
        Assert.Equal("""{"path":"a.cs"}""", Assert.Single(events.OfType<ToolCallArgumentsDelta>()).Json);

        var completed = Assert.IsType<MessageCompleted>(events[^1]);
        Assert.Equal(StopReason.ToolUse, completed.Stop);
        // promptTokenCount counts the cached prefix too, and thinking tokens are billed as output.
        Assert.Equal(new TokenUsage(120, 49, CacheReadTokens: 100), completed.Usage);
        // The reasoning summary and the answer come first, then the call the model asked for.
        Assert.IsType<ThinkingBlock>(completed.Message.Content[0]);
        Assert.IsType<TextBlock>(completed.Message.Content[1]);
        Assert.Equal(
            new ToolCallBlock("c1", "read", """{"path":"a.cs"}""", "sig-1"),
            Assert.IsType<ToolCallBlock>(completed.Message.Content[2]));
    }

    [Fact]
    public async Task The_next_request_replays_the_call_ids_and_the_signature_where_they_arrived()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(Config(GoogleEndpoints.GeminiBaseUrl), new HttpClient(handler));

        await StreamAsync(
            provider,
            Turn(
                ChatMessage.User("read a.cs"),
                new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", """{"path":"a.cs"}""", "sig-1")]),
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "namespace A;")])) with
            {
                Model = new ModelSettings(Model, ThinkingEffort.Medium),
            });

        using var document = JsonDocument.Parse(handler.Sent);
        var contents = document.RootElement.GetProperty("contents").EnumerateArray().ToList();
        Assert.Equal(TurnRoles, contents.Select(content => content.GetProperty("role").GetString()));

        // The id and the receipt go back exactly where the model put them; the answer names the function it answers.
        var callPart = contents[1].GetProperty("parts").EnumerateArray().Single();
        Assert.Equal("c1", callPart.GetProperty("functionCall").GetProperty("id").GetString());
        Assert.Equal("sig-1", callPart.GetProperty("thoughtSignature").GetString());
        var answer = contents[2].GetProperty("parts").EnumerateArray().Single().GetProperty("functionResponse");
        Assert.Equal(("read", "c1"), (answer.GetProperty("name").GetString(), answer.GetProperty("id").GetString()));
        Assert.Equal("namespace A;", answer.GetProperty("response").GetProperty("result").GetString());

        // The level replaced the deprecated budget, and the summary is asked for so a thinking step is visible at all.
        var thinking = document.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig");
        Assert.Equal("medium", thinking.GetProperty("thinkingLevel").GetString());
        Assert.True(thinking.GetProperty("includeThoughts").GetBoolean());
    }

    [Fact]
    public async Task A_call_the_harness_synthesised_carries_the_sentinel_instead_of_a_signature()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(Config(GoogleEndpoints.GeminiBaseUrl), new HttpClient(handler));

        await StreamAsync(
            provider,
            Turn(
                ChatMessage.User("go"),
                new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", "{}")]),
                new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "done")])));

        using var document = JsonDocument.Parse(handler.Sent);
        var part = document.RootElement.GetProperty("contents").EnumerateArray().ElementAt(1)
            .GetProperty("parts").EnumerateArray().Single();
        // A synthesised call never had a receipt; without the sentinel the endpoint rejects the whole request with 400.
        Assert.Equal("skip_thought_signature_validator", part.GetProperty("thoughtSignature").GetString());
    }

    // forge-core-providers/R6
    [Fact]
    public async Task Vertex_derives_its_regional_address_from_the_projects_location()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.VertexBaseUrl, new GoogleWire("acme-prod", "us-central1")),
            new HttpClient(handler));

        await StreamAsync(provider, Turn(ChatMessage.User("hi")));

        Assert.Equal(
            "https://us-central1-aiplatform.googleapis.com/v1/projects/acme-prod/locations/us-central1/publishers/google/models/gemini-3-pro:streamGenerateContent?alt=sse",
            handler.Uri!.AbsoluteUri);
    }

    [Fact]
    public async Task The_gemini_api_addresses_the_model_below_its_base_url()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(Config(GoogleEndpoints.GeminiBaseUrl), new HttpClient(handler));

        await StreamAsync(
            provider,
            new ChatRequest("be brief", [], [ChatMessage.User("hi")], new ModelSettings("gemini-3-flash")));

        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-3-flash:streamGenerateContent?alt=sse",
            handler.Uri!.AbsoluteUri);
    }

    // forge-core-providers/R6
    [Fact]
    public async Task A_vertex_entry_without_a_location_fails_before_it_reaches_a_wrong_host()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.VertexBaseUrl, new GoogleWire("acme-prod", " ")),
            new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAsync(provider, Turn(ChatMessage.User("hi"))));

        // Half an address would go to the Gemini API's host and bill the wrong account: the missing setting is the answer.
        Assert.False(failure.Retryable);
        Assert.Contains("project", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(handler.Uri);
    }

    // forge-core-providers/R7
    [Fact]
    public async Task A_tools_schema_goes_out_as_json_schema_rather_than_the_narrower_parameters_field()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(Config(GoogleEndpoints.GeminiBaseUrl), new HttpClient(handler));
        // The shape every Forge tool declares. Google's own Schema object has no additionalProperties, so a schema sent under
        // `parameters` made the endpoint reject the entire request before the model ran, however few tools were offered.
        const string schema =
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""";

        await StreamAsync(
            provider,
            Turn(ChatMessage.User("read a.cs")) with
            {
                Tools = [new ToolDefinition("read", "Read a file.", schema)],
            });

        using var document = JsonDocument.Parse(handler.Sent);
        var declaration = document.RootElement.GetProperty("tools").EnumerateArray().Single()
            .GetProperty("functionDeclarations").EnumerateArray().Single();
        // `parametersJsonSchema` is the field Google built for real JSON Schema, and the schema travels through it unchanged:
        // rewriting the schema into the narrower subset would silently drop additionalProperties:false as a real constraint.
        Assert.False(declaration.TryGetProperty("parameters", out _));
        Assert.Equal(schema, declaration.GetProperty("parametersJsonSchema").GetRawText());
    }

    [Fact]
    public async Task A_model_that_refuses_the_thinking_config_gets_one_resend_without_it()
    {
        var handler = new Recorder(attempt => attempt == 1
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    """{"error":{"code":400,"message":"Unknown name \"thinkingConfig\" at 'generation_config'."}}""",
                    Encoding.UTF8,
                    "application/json"),
            }
            : FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        var provider = new GoogleProvider(Config(GoogleEndpoints.GeminiBaseUrl), new HttpClient(handler));

        var events = await StreamAsync(
            provider,
            Turn(ChatMessage.User("hi")) with { Model = new ModelSettings(Model, ThinkingEffort.High) });

        Assert.Equal(2, handler.Attempts);
        using var document = JsonDocument.Parse(handler.Sent);
        Assert.False(document.RootElement.TryGetProperty("generationConfig", out _));
        // The answer is unaffected; the shell says what was dropped so a missing summary is not a mystery.
        Assert.Contains("thinking", Assert.IsType<MessageCompleted>(events[^1]).Notice!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_prompt_the_filter_blocks_is_a_failure_rather_than_an_empty_answer()
    {
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"promptFeedback":{"blockReason":"SAFETY"}}"""),
            ])))));

        var failure = await Assert.ThrowsAsync<ProviderException>(() => StreamAsync(provider, Turn(ChatMessage.User("..."))));

        Assert.False(failure.Retryable);
        Assert.Contains("SAFETY", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_stopped_before_it_produced_anything_reports_the_reason()
    {
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => FakeSse.Ok(FakeSse.Body(
            [
                FakeSse.Frame("""{"candidates":[{"content":{"parts":[]},"finishReason":"SAFETY"}]}"""),
            ])))));

        var failure = await Assert.ThrowsAsync<ProviderException>(() => StreamAsync(provider, Turn(ChatMessage.User("..."))));

        Assert.Contains("SAFETY", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_model_list_reads_the_gemini_shape_and_keeps_only_what_this_adapter_can_drive()
    {
        using var http = new HttpClient(new Recorder(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {"models":[
                  {"name":"models/gemini-3-pro","inputTokenLimit":1048576,"outputTokenLimit":65536,
                   "supportedGenerationMethods":["generateContent","countTokens"]},
                  {"name":"models/text-embedding-004","supportedGenerationMethods":["embedContent"]},
                  {"name":"models/gemini-2.5-pro"},
                  {"name":"models/gemini-3-flash","inputTokenLimit":1048576,"outputTokenLimit":65536,
                   "supportedGenerationMethods":["generateContent"]}
                ]}
                """,
                Encoding.UTF8,
                "application/json"),
        }));

        var (root, query, shape) = ProviderModelListing.ListRequest(
            ProviderProtocol.GoogleGemini,
            GoogleEndpoints.GeminiBaseUrl);
        var list = await ProviderModelListing.FetchAsync(root, null, http, CancellationToken.None, query, shape);

        // The resource path's last segment is the id the rest of the app spells. The embedding model names another method
        // and the row that names none fails closed: either one in the picker would only fail on its first turn.
        Assert.Equal(GeminiIds, list.Ids);
        Assert.Equal(new ModelMetadata(1_048_576, null, 65_536), list.Metadata["gemini-3-pro"]);
    }

    [Fact]
    public async Task The_vertex_catalogue_is_read_from_the_publisher_root_and_filtered_to_the_text_families()
    {
        using var http = new HttpClient(new Recorder(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """
                {"models":[
                  {"name":"publishers/google/models/gemini-3-pro","inputTokenLimit":1048576,"outputTokenLimit":65536},
                  {"name":"publishers/google/models/imagen-4.0-generate-001"},
                  {"name":"publishers/google/models/gemma-4-31b-it"},
                  {"name":"publishers/anthropic/models/claude-sonnet-5"}
                ]}
                """,
                Encoding.UTF8,
                "application/json"),
        }));

        var (root, query, shape) = ProviderModelListing.ListRequest(
            ProviderProtocol.GoogleGemini,
            GoogleEndpoints.VertexBaseUrl,
            new GoogleWire("acme-prod", "global"));

        Assert.Equal("https://aiplatform.googleapis.com/v1beta1/projects/acme-prod/locations/global/publishers/google", root);
        Assert.Equal(("pageSize=1000", ModelListingShape.VertexPublisher), (query, shape));

        var list = await ProviderModelListing.FetchAsync(root, null, http, CancellationToken.None, query, shape);

        // Imagen and another publisher's model would be offered in the picker and then fail the first turn.
        Assert.Equal(VertexIds, list.Ids);
    }

    // forge-core-providers/R6
    [Fact]
    public async Task A_location_that_is_not_a_region_never_becomes_a_host()
    {
        var handler = new Recorder(_ => FakeSse.Ok(FakeSse.Body([FakeSse.Frame(Completion("ok"))])));
        // The location is interpolated into the hostname, so a value carrying a dot or a query would steer the request —
        // and the key in its header — to a host the user's text names instead of Google's.
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.VertexBaseUrl, new GoogleWire("acme-prod", "attacker.example?")),
            new HttpClient(handler));

        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAsync(provider, Turn(ChatMessage.User("hi"))));

        Assert.False(failure.Retryable);
        Assert.Contains("attacker.example?", failure.Message, StringComparison.Ordinal);
        Assert.Null(handler.Uri);
    }

    [Theory]
    [InlineData("us-central1", "us-central1-aiplatform.googleapis.com")]
    [InlineData("europe-west4", "europe-west4-aiplatform.googleapis.com")]
    [InlineData("global", "aiplatform.googleapis.com")]
    [InlineData("US", "us-aiplatform.googleapis.com")]
    public void A_region_builds_its_own_host(string location, string expected)
    {
        Assert.True(GoogleEndpoints.TryHost(location, out var host));
        Assert.Equal(expected, host);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("us central1")]
    [InlineData("attacker.example")]
    [InlineData("us-central1/path")]
    [InlineData("us-central1:443")]
    [InlineData("user@host")]
    [InlineData("-us-central1")]
    [InlineData("us-central1-")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Anything_but_a_region_is_refused_before_it_can_be_a_host(string location)
    {
        Assert.False(GoogleEndpoints.IsValidLocation(location));
        Assert.False(GoogleEndpoints.TryHost(location, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void The_longest_region_is_the_last_one_that_fits_its_label()
    {
        Assert.Equal(52, LongestRegion.Length);
        Assert.True(GoogleEndpoints.TryHost(LongestRegion, out var host));

        // The first label — the region plus its suffix — is exactly the DNS maximum, which is what the bound protects.
        Assert.Equal(63, host.IndexOf('.', StringComparison.Ordinal));
        Assert.Equal(LongestRegion + "-aiplatform.googleapis.com", host);
    }

    [Fact]
    public async Task An_out_of_range_retry_delay_does_not_replace_the_providers_own_failure()
    {
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"code":429,"message":"Quota exceeded.","status":"RESOURCE_EXHAUSTED","details":[{"retryDelay":"99999999999m"}]}}""",
                    Encoding.UTF8,
                    "application/json"),
            })));

        // The body is untrusted: converting a figure that large overflows, and an OverflowException here would hide the
        // quota failure behind an unrelated one. The wait is then simply absent.
        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAsync(provider, Turn(ChatMessage.User("hi"))));

        Assert.Equal(429, failure.StatusCode);
        Assert.Contains("Quota exceeded", failure.Message, StringComparison.Ordinal);
        Assert.False(ProviderErrors.TryGetRetryAfter(failure, out _));
    }

    [Fact]
    public async Task A_retry_delay_inside_the_range_is_read_as_the_wait_the_server_asked_for()
    {
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"code":429,"message":"Rate limited.","details":[{"retryDelay":"37s"}]}}""",
                    Encoding.UTF8,
                    "application/json"),
            })));

        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAsync(provider, Turn(ChatMessage.User("hi"))));

        // Google states the wait in the body rather than in a header; reading it is what lets the retry layer tell an
        // exhausted quota from a short throttle.
        Assert.True(ProviderErrors.TryGetRetryAfter(failure, out var delay));
        Assert.Equal(TimeSpan.FromSeconds(37), delay);
    }

    [Fact]
    public async Task The_largest_representable_delay_is_read_rather_than_treated_as_out_of_range()
    {
        // The bound is the last tick rather than the fractional second: a body stating the maximum still yields a wait,
        // which tells this apart from a comparison that rejects the boundary along with everything past it.
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"code":429,"message":"Quota exceeded.","details":[{"retryDelay":"922337203685.4775s"}]}}""",
                    Encoding.UTF8,
                    "application/json"),
            })));

        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAsync(provider, Turn(ChatMessage.User("hi"))));

        Assert.True(ProviderErrors.TryGetRetryAfter(failure, out var delay));

        // Asserted to the tick, because that is the precision this figure has: 922337203685.4775s is exactly
        // 9_223_372_036_854_775_000 ticks, 807 below the maximum. A conversion through double cannot resolve a tick at this
        // magnitude and lands on the maximum instead, which is the rounding this pins out.
        Assert.Equal(9_223_372_036_854_775_000L, delay.Ticks);
        Assert.True(delay < TimeSpan.MaxValue);
    }

    [Fact]
    public async Task A_minutes_figure_too_large_to_scale_does_not_replace_the_providers_own_failure()
    {
        // Large enough to fit a decimal but not to be multiplied by 60 on the way to the bound: the range check has to
        // happen in the stated unit, or the conversion it exists to avoid throws instead.
        var provider = new GoogleProvider(
            Config(GoogleEndpoints.GeminiBaseUrl),
            new HttpClient(new FakeSse.Handler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    """{"error":{"code":429,"message":"Quota exceeded.","details":[{"retryDelay":"10000000000000000000000000000m"}]}}""",
                    Encoding.UTF8,
                    "application/json"),
            })));

        var failure = await Assert.ThrowsAsync<ProviderException>(
            () => StreamAsync(provider, Turn(ChatMessage.User("hi"))));

        Assert.Equal(429, failure.StatusCode);
        Assert.False(ProviderErrors.TryGetRetryAfter(failure, out _));
    }

    /// <summary>Records what the adapter really sent: the address it derived and the body it wrote.</summary>
    private sealed class Recorder(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int attempts;

        public Uri? Uri { get; private set; }

        public byte[] Sent { get; private set; } = [];

        public int Attempts => attempts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            attempts++;
            Uri = request.RequestUri;
            if (request.Content is { } content)
            {
                using var wire = new MemoryStream();
                await content.CopyToAsync(wire, ct);
                Sent = wire.ToArray();
            }

            return answer(attempts);
        }
    }
}