using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Native provider compaction: the Responses endpoint posts to <c>/responses/compact</c>, keeps the returned window raw,
/// and the loop stores/replays that window only on the provider/model that produced it.
/// </summary>
[Collection(ProviderDegradationsCollection.Name)]
public sealed class ResponsesNativeCompactionTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-native-compaction-");
    private readonly ProviderCatalogFixture catalog = new();
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        catalog.Dispose();
        ProviderDegradations.Clear();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Responses_compact_posts_the_compact_body_and_keeps_the_window_without_developer_echo()
    {
        var handler = new Handler(
            """
            {
              "id":"compact_1",
              "object":"response.compaction",
              "output":[
                {"type":"message","role":"developer","content":[{"type":"input_text","text":"echoed system"}]},
                {"type":"message","role":"user","content":[{"type":"input_text","text":"kept user"}]},
                {"type":"compaction","id":"cmp_1","encrypted_content":"encrypted_window"}
              ],
              "usage":{"input_tokens":20,"output_tokens":4}
            }
            """);
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig("resp-native", "openai-responses", "https://api.example/v1", "k"),
            new HttpClient(handler));
        var request = new ChatRequest(
            "system prompt",
            [],
            [ChatMessage.User("hello")],
            new ModelSettings("gpt-5.4"));
        Assert.True(provider.SupportsNativeCompaction(trigger: false));
        Assert.False(provider.SupportsNativeCompaction(trigger: true));

        var result = await provider.CompactNativelyAsync(request, trigger: false, ct);

        Assert.Equal(new Uri("https://api.example/v1/responses/compact"), handler.LastUri);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        using (var body = JsonDocument.Parse(handler.LastBody!))
        {
            var root = body.RootElement;
            Assert.Equal("gpt-5.4", root.GetProperty("model").GetString());
            Assert.Equal("system prompt", root.GetProperty("instructions").GetString());
            Assert.True(root.TryGetProperty("input", out var input));
            Assert.Equal(JsonValueKind.Array, input.ValueKind);
            Assert.False(root.TryGetProperty("stream", out _));
            Assert.False(root.TryGetProperty("store", out _));
        }

        Assert.Contains("encrypted_window", result.WindowJson, StringComparison.Ordinal);
        Assert.Contains("kept user", result.WindowJson, StringComparison.Ordinal);
        Assert.DoesNotContain("echoed system", result.WindowJson, StringComparison.Ordinal);
        Assert.Equal(new TokenUsage(20, 4), result.Usage);
        Assert.Equal("compact_1", result.ResponseId);
    }

    [Theory]
    [InlineData("""{"object":"response.compaction","output":[]}""")]
    [InlineData("""{"object":"response.compaction","output":[{"type":"message","role":"user","content":[]}]}""")]
    [InlineData("""{"object":"response.compaction","output":["not-an-object",{"type":"compaction"}]}""")]
    [InlineData("""{"object":"response","output":[{"type":"compaction"}]}""")]
    public async Task Invalid_compact_responses_are_rejected(string responseJson)
    {
        var handler = new Handler(responseJson);
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig("resp-native", "openai-responses", "https://api.example/v1", "k"),
            new HttpClient(handler));
        var request = new ChatRequest("sys", [], [ChatMessage.User("hi")], new ModelSettings("gpt-5.4"));

        await Assert.ThrowsAsync<ProviderException>(() => provider.CompactNativelyAsync(request, trigger: false, ct));
    }

    [Fact]
    public async Task Native_window_items_are_replayed_verbatim_as_input_items()
    {
        const string completed =
            "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n";
        var handler = new Handler(completed, "text/event-stream");
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig("resp-native", "openai-responses", "https://api.example/v1", "k"),
            new HttpClient(handler));
        var native = new NativeCompactionBlock(
            "openai-responses",
            """[{"type":"compaction","encrypted_content":"enc_1"},{"type":"message","role":"user","content":[{"type":"input_text","text":"compacted tail"}]}]""");
        var request = new ChatRequest(
            "sys",
            [],
            [new ChatMessage(MessageRole.User, [native]), ChatMessage.User("next question")],
            new ModelSettings("gpt-5.4"));

        await foreach (var _ in provider.StreamAsync(request, ct))
        {
        }

        using var body = JsonDocument.Parse(handler.LastBody!);
        var items = body.RootElement.GetProperty("input").EnumerateArray().ToList();
        Assert.Contains(items, static item => item.GetProperty("type").GetString() == "compaction"
                                              && item.GetProperty("encrypted_content").GetString() == "enc_1");
        var compacted = Assert.Single(items, static item =>
            item.TryGetProperty("content", out var content)
            && content[0].GetProperty("text").GetString() == "compacted tail");
        Assert.Equal("user", compacted.GetProperty("role").GetString());
        Assert.Equal("next question", items[^1].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Manual_native_compaction_calls_the_provider_endpoint_and_replays_only_on_the_same_model()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native manual", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("earlier question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("earlier answer"), null, ct);
        var provider = new NativeProvider();
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.Equal(1, provider.CompactCalls);
        Assert.Equal(0, provider.StreamCalls);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Equal(CompactionReason.Manual, record.Reason);
        Assert.Equal(string.Empty, record.Summary);
        Assert.Contains("enc_1", record.NativeJson!, StringComparison.Ordinal);
        Assert.Equal(new TokenUsage(20, 4), record.Usage);
        var history = Assert.Single(root.History);
        var block = Assert.IsType<NativeCompactionBlock>(Assert.Single(history.Content));
        Assert.Equal("openai-responses", block.Format);

        await Drain(host.RunAsync(root, "after native", ct));
        var mainRequest = Assert.Single(provider.Requests);
        Assert.Contains(mainRequest.Messages, static message =>
            message.Content.OfType<NativeCompactionBlock>().Any(static block => block.ItemsJson.Contains("enc_1", StringComparison.Ordinal)));

        var otherModel = await SessionHistory.LoadAsync(store, row.Id, new ModelSettings("other-model"), ct);
        Assert.DoesNotContain(otherModel, static message => message.Message.Content.OfType<NativeCompactionBlock>().Any());
        Assert.Contains(otherModel, static message => message.Message.Content.OfType<TextBlock>().Any(block => block.Text == "earlier question"));
    }

    [Fact]
    public async Task Automatic_native_compaction_runs_without_summary_or_precompute_calls()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native auto", ct);
        var provider = new NativeProvider(firstUsage: new TokenUsage(90_000, 10));
        using var host = CreateHost(store, provider, window: 100_000);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        await Drain(host.RunAsync(root, "first", ct));
        Assert.Equal(1, provider.StreamCalls);
        Assert.Equal(0, provider.CompactCalls);

        await Drain(host.RunAsync(root, "second", ct));

        Assert.Equal(2, provider.StreamCalls);
        Assert.Equal(1, provider.CompactCalls);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionReason.Auto, record.Reason);
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Contains("enc_1", record.NativeJson!, StringComparison.Ordinal);
        assertNoSummaryRequest(provider.Requests);
        Assert.Null(host.BackgroundSummaryTask(row.Id));

        static void assertNoSummaryRequest(IReadOnlyList<ChatRequest> requests)
        {
            Assert.DoesNotContain(requests, static request => request.Messages.Any(static message =>
                message.Role == MessageRole.User
                && message.Content.OfType<TextBlock>().Any(static block =>
                    block.Text.Contains("Summarize only what the user and the assistant said", StringComparison.Ordinal))));
        }
    }

    [Fact]
    public async Task Automatic_native_compaction_keeps_the_last_context_reading_instead_of_reporting_zero()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native context", ct);
        var provider = new NativeProvider(firstUsage: new TokenUsage(90_000, 10));
        using var host = CreateHost(store, provider, window: 100_000);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var first = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "first", ct))
        {
            first.Add(value);
        }

        var before = first.OfType<AgentContextMeasured>().Last();
        Assert.True(before.ContextTokens > 0);
        var second = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "second", ct))
        {
            second.Add(value);
        }

        var ended = Assert.Single(second.OfType<AgentCompactionEnded>());
        Assert.Equal(0, ended.TokensAfter);
        Assert.NotNull(ended.NativeJson);
        var afterCompaction = second.OfType<AgentContextMeasured>().First();
        Assert.Equal(before.ContextTokens, afterCompaction.ContextTokens);
    }

    [Fact]
    public async Task Automatic_native_compaction_waits_for_a_measurement_after_the_native_window()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native waiting", ct);
        var provider = new NativeProvider(firstUsage: new TokenUsage(90_000, 10), laterUsage: TokenUsage.Empty);
        using var host = CreateHost(store, provider, window: 100_000);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        await Drain(host.RunAsync(root, "first", ct));
        await Drain(host.RunAsync(root, "second", ct));
        Assert.Equal(1, provider.CompactCalls);

        // The post-native response carried no usage, so the native window has not been measured yet: a huge estimate alone
        // must not compact it again before a measured response anchors it.
        await Drain(host.RunAsync(root, new string('x', 400_000), ct));

        Assert.Equal(1, provider.CompactCalls);
        Assert.Equal(3, provider.StreamCalls);
    }

    [Fact]
    public async Task Native_compaction_without_provider_support_fails_without_a_summary_fallback()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native unsupported", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("answer"), null, ct);
        var provider = new PlainProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("model"),
                NativeCompaction = static _ => true,
                Compaction = new CompactionPolicy { Auto = true, Background = false, KeepTokens = 15_000 },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var error = await Assert.ThrowsAsync<CompactionFailedException>(() => host.CompactAsync(root, null, ct));

        Assert.Contains("Native compaction is not supported", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, provider.StreamCalls);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Failed, record.Status);
        Assert.Equal("provider.unsupported-operation", record.ErrorType);
        Assert.Contains("Native compaction is not supported", record.Error!, StringComparison.Ordinal);
    }

    [Fact]
    public void Provider_and_per_model_compaction_settings_resolve_native_and_summary_overrides()
    {
        var provider = catalog.Create(
            "native",
            new FixtureProvider(
                "native",
                "NATIVE",
                ["native-default", "summary-override", "native-override"],
                Overrides: new Dictionary<string, ModelMetadata>
                {
                    ["summary-override"] = new(null, null, null) { NativeCompaction = false },
                    ["native-override"] = new(null, null, null) { NativeCompaction = true },
                },
                NativeCompaction: true),
            new FixtureProvider("plain", "PLAIN", ["plain-default"]));

        Assert.True(provider.MetadataFor("native-default", "native").NativeCompaction);
        Assert.False(provider.MetadataFor("summary-override", "native").NativeCompaction);
        Assert.True(provider.MetadataFor("native-override", "native").NativeCompaction);
        Assert.Null(provider.MetadataFor("plain-default", "plain").NativeCompaction);

        var definition = ProviderDefinition
            .FromPreset(ProviderPresets.Custom, "responses-gateway", credentialKind: ProviderCredentialKind.ApiKey) with
        {
            BaseUrl = "https://gateway.example/v1",
            Protocol = ProviderProtocol.OpenAiResponses,
            NativeCompaction = true,
            Overrides = new Dictionary<string, ModelMetadata>
            {
                ["summary-model"] = new(null, null, null) { NativeCompaction = false },
            },
        };
        var reloaded = ProviderDefinition.FromDocument(definition.ToDocument(), definition.Id);

        Assert.True(reloaded.NativeCompaction);
        Assert.False(reloaded.Overrides["summary-model"].NativeCompaction);
    }

    private static AgentHost CreateHost(ISessionStore store, NativeProvider provider, int? window = null) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("gpt-5.4", ProviderId: "native"),
                NativeCompaction = static _ => true,
                Compaction = new CompactionPolicy
                {
                    Auto = true,
                    Background = true,
                    KeepTokens = 15_000,
                    ContextWindow = window is { } tokens ? _ => tokens : null,
                },
            },
        });

    private static async Task Drain(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events.ConfigureAwait(false))
        {
        }
    }

    private sealed class Handler(string responseBody, string contentType = "application/json") : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        public HttpMethod? LastMethod { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastMethod = request.Method;
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, contentType),
            };
        }
    }

    private sealed class NativeProvider(TokenUsage? firstUsage = null, TokenUsage? laterUsage = null) : IChatProvider, INativeCompactionProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];
        private int compactCalls;
        private int streamCalls;

        public string Id => "native";

        public int CompactCalls => Volatile.Read(ref compactCalls);

        public int StreamCalls => Volatile.Read(ref streamCalls);

        public IReadOnlyList<ChatRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public bool SupportsNativeCompaction(bool trigger) => !trigger;

        public Task<NativeCompactionResult> CompactNativelyAsync(ChatRequest request, bool trigger, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref compactCalls);
            return Task.FromResult(new NativeCompactionResult(
                """[{"type":"compaction","encrypted_content":"enc_1"},{"type":"message","role":"user","content":[{"type":"input_text","text":"kept"}]}]""",
                IsReplacement: true,
                new TokenUsage(20, 4),
                "compact_1"));
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (gate)
            {
                requests.Add(request);
            }

            var call = Interlocked.Increment(ref streamCalls);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            var text = "answer " + call;
            yield return new TextDelta(text);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                call == 1 && firstUsage is { } usage ? usage : laterUsage ?? new TokenUsage(10, 5),
                StopReason.EndTurn);
        }
    }

    private sealed class PlainProvider : IChatProvider
    {
        private int streamCalls;

        public string Id => "plain";

        public int StreamCalls => Volatile.Read(ref streamCalls);

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Interlocked.Increment(ref streamCalls);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("summary")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
