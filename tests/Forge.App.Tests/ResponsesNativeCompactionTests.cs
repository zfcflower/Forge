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
        Assert.True(provider.SupportsNativeCompaction(trigger: true));

        var result = await provider.CompactNativelyAsync(request, trigger: false, onEvent: null, ct);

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

    [Fact]
    public async Task Core_prefers_trigger_compaction_when_the_provider_supports_both_mechanisms()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native trigger core", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("earlier question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("earlier answer"), null, ct);
        var provider = new RecordingTriggerProvider();
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        var result = await host.CompactAsync(root, null, ct);

        Assert.NotNull(result);
        Assert.True(provider.LastTrigger);
        Assert.NotNull(provider.LastRequest);
        var retained = Assert.IsAssignableFrom<IReadOnlyList<ChatMessage>>(provider.LastRequest!.NativeRetainedMessages);
        Assert.Equal("earlier question", Assert.Single(retained).Content.OfType<TextBlock>().Single().Text);
        Assert.Contains(provider.LastRequest.Messages, message => message.Content.OfType<TextBlock>().Any(block => block.Text == "earlier answer"));
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Contains("trigger_window", record.NativeJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Core_native_trigger_retains_recent_user_messages_from_local_history_across_a_native_checkpoint()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native local retention", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("kept local question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("earlier answer"), null, ct);
        var compactionSeq = await store.AppendCompactionAsync(
            row.Id,
            new CompactionRecord(row.Id, 0, CompactionStatus.Running, CompactionReason.Manual, string.Empty),
            ct);
        await store.UpdateCompactionAsync(
            new CompactionRecord(
                row.Id,
                compactionSeq,
                CompactionStatus.Completed,
                CompactionReason.Manual,
                string.Empty,
                ProviderId: "native",
                Model: "gpt-5.4",
                At: DateTimeOffset.UtcNow)
            {
                NativeJson = """[{"type":"compaction","encrypted_content":"old"}]""",
            },
            ct);
        await store.AppendAsync(row.Id, ChatMessage.User("after native"), null, ct);
        await store.AppendAsync(
            row.Id,
            ChatMessage.Synthetic("automation task", source: SyntheticSources.Automation),
            null,
            ct);
        var provider = new RecordingTriggerProvider();
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        Assert.NotNull(await host.CompactAsync(root, null, ct));

        var retained = Assert.IsAssignableFrom<IReadOnlyList<ChatMessage>>(provider.LastRequest!.NativeRetainedMessages);
        Assert.Equal(
            ["kept local question", "after native", "automation task"],
            retained.Select(static message => message.Content.OfType<TextBlock>().Single().Text));
    }

    [Fact]
    public async Task Retrying_native_compaction_uses_the_compaction_retry_policy_once()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native retry policy", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("earlier question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("earlier answer"), null, ct);
        var inner = new FlakyNativeProvider(failures: 1);
        var provider = new RetryingChatProvider(
            inner,
            rateLimiter: null,
            delayAsync: static (_, _) => ValueTask.CompletedTask,
            jitter: static ceiling => ceiling);
        var retries = new List<CompactionRetryRequest>();
        using var host = CreateHost(
            store,
            provider,
            compactionRetry: request =>
            {
                retries.Add(request);
                return new CompactionRetryDecision(Retry: true, Delay: TimeSpan.Zero);
            });
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();

        var result = await host.CompactAsync(root, sink, ct);

        Assert.NotNull(result);
        Assert.Equal(2, inner.CompactCalls);
        var retry = Assert.Single(retries);
        Assert.Equal(2, retry.Attempt);
        Assert.True(retry.Retryable);
        Assert.InRange(retry.ProposedDelay, TimeSpan.FromMilliseconds(1_600), TimeSpan.FromMilliseconds(2_400));
        Assert.DoesNotContain(sink.Events, static value => value is AgentRetryWait);
    }

    [Fact]
    public async Task Summary_compaction_forwards_budget_and_retry_waits_to_the_sink()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "summary wait events", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("question"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("answer"), null, ct);
        var provider = new WaitThenSummaryProvider();
        using var host = CreateHost(store, provider, native: false);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);
        var sink = new RecordingSink();

        var result = await host.CompactAsync(root, sink, ct);

        Assert.NotNull(result);
        var budget = Assert.Single(sink.Events.OfType<AgentBudgetWait>());
        Assert.Equal(provider.Id, budget.ProviderId);
        Assert.Equal(TimeSpan.FromSeconds(4), budget.Wait);
        var retry = Assert.Single(sink.Events.OfType<AgentRetryWait>());
        Assert.Equal(provider.Id, retry.ProviderId);
        Assert.Equal(2, retry.Attempt);
        Assert.Equal(3, retry.Total);
        Assert.Equal(TimeSpan.FromSeconds(1), retry.Delay);
        Assert.Equal(RetryReason.Overloaded, retry.Reason);
        Assert.Equal("## Objective\n- waited", Assert.Single(sink.Events.OfType<AgentCompactionEnded>()).Text);
    }

    [Fact]
    public async Task Responses_trigger_compaction_streams_a_compaction_trigger_and_keeps_retained_user_messages_beside_the_checkpoint()
    {
        const string completed =
            """
            event: response.output_item.added
            data: {"type":"response.output_item.added","output_index":0,"item":{"type":"compaction","id":"cmp_1","encrypted_content":"opaque"}}

            event: response.completed
            data: {"type":"response.completed","response":{"id":"resp_1","status":"completed","output":[{"type":"compaction","id":"cmp_1","encrypted_content":"opaque"}],"usage":{"input_tokens":20,"output_tokens":4}}}

            """;
        var handler = new Handler(completed, "text/event-stream");
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig("resp-native", "openai-responses", "https://api.example/v1", "k"),
            new HttpClient(handler));
        var request = new ChatRequest(
            "system prompt",
            [],
            [
                ChatMessage.User("older question that is far longer than the token budget allows to keep beside the checkpoint"),
                ChatMessage.Assistant("older answer"),
                ChatMessage.User("<conversation-checkpoint>old summary</conversation-checkpoint>") with
                {
                    Kind = MessageKind.Synthetic,
                    Source = "compaction",
                },
                ChatMessage.User("kept question"),
                ChatMessage.Shell("ls", "out"),
                ChatMessage.Synthetic("automation task", source: SyntheticSources.Automation),
                ChatMessage.User("last user"),
            ],
            new ModelSettings("gpt-5.4"))
        {
            CacheRoutingKey = "root",
            NativeRetainedMessages =
            [
                ChatMessage.User("kept question"),
                ChatMessage.Synthetic("automation task", source: SyntheticSources.Automation),
                ChatMessage.User("last user"),
            ],
        };

        var result = await provider.CompactNativelyAsync(request, trigger: true, onEvent: null, ct);

        Assert.Equal(new Uri("https://api.example/v1/responses"), handler.LastUri);
        Assert.Equal(HttpMethod.Post, handler.LastMethod);
        using (var body = JsonDocument.Parse(handler.LastBody!))
        {
            var root = body.RootElement;
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.False(root.GetProperty("store").GetBoolean());
            var input = root.GetProperty("input").EnumerateArray().ToList();
            Assert.Equal("compaction_trigger", input[^1].GetProperty("type").GetString());
            Assert.Contains(input, static item => item.TryGetProperty("content", out var content)
                && content[0].TryGetProperty("text", out var text)
                && text.GetString() == "last user");
        }

        using (var window = JsonDocument.Parse(result.WindowJson))
        {
            var items = window.RootElement.EnumerateArray().ToList();
            Assert.Equal(4, items.Count);
            Assert.Equal("kept question", RetainedText(items[0]));
            Assert.Equal("automation task", RetainedText(items[1]));
            Assert.Equal("last user", RetainedText(items[2]));
            Assert.Equal("compaction", items[3].GetProperty("type").GetString());
            Assert.Equal("cmp_1", items[3].GetProperty("id").GetString());
            Assert.Equal("opaque", items[3].GetProperty("encrypted_content").GetString());
        }

        Assert.Equal(new TokenUsage(20, 4), result.Usage);
        Assert.Equal("resp_1", result.ResponseId);

        static string RetainedText(JsonElement item)
        {
            Assert.Equal("message", item.GetProperty("type").GetString());
            Assert.Equal("user", item.GetProperty("role").GetString());
            return item.GetProperty("content")[0].GetProperty("text").GetString()!;
        }
    }

    [Theory]
    [InlineData("""{"type":"response.completed","response":{"id":"resp_1","status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1}}}""")]
    [InlineData("""{"type":"response.completed","response":{"id":"resp_1","status":"completed","output":[{"type":"compaction","id":"cmp_1"}],"usage":{"input_tokens":1,"output_tokens":1}}}""")]
    [InlineData("""{"type":"response.completed","response":{"id":"resp_1","status":"completed","output":[{"type":"compaction","id":"cmp_1","encrypted_content":"a"},{"type":"compaction","id":"cmp_2","encrypted_content":"b"}],"usage":{"input_tokens":1,"output_tokens":1}}}""")]
    [InlineData("""{"type":"response.completed","response":{"id":"","status":"completed","output":[{"type":"compaction","id":"cmp_1","encrypted_content":"a"}],"usage":{"input_tokens":1,"output_tokens":1}}}""")]
    [InlineData("""{"type":"response.completed","response":{"id":"resp_1","status":"failed","output":[{"type":"compaction","id":"cmp_1","encrypted_content":"a"}],"usage":{"input_tokens":1,"output_tokens":1}}}""")]
    public async Task Invalid_trigger_compaction_responses_are_rejected(string completedData)
    {
        var sse = "event: response.completed\ndata: " + completedData + "\n\n";
        var handler = new Handler(sse, "text/event-stream");
        var provider = new OpenAiResponsesProvider(
            new ProviderConfig("resp-native", "openai-responses", "https://api.example/v1", "k"),
            new HttpClient(handler));
        var request = new ChatRequest("sys", [], [ChatMessage.User("hi")], new ModelSettings("gpt-5.4"));

        await Assert.ThrowsAsync<ProviderException>(
            () => provider.CompactNativelyAsync(request, trigger: true, onEvent: null, ct));
    }

    [Fact]
    public async Task Retrying_native_compaction_announces_retry_waits_to_the_event_sink()
    {
        var inner = new FlakyNativeProvider(failures: 1);
        var delays = new List<TimeSpan>();
        var waits = new List<ChatStreamEvent>();
        var provider = new RetryingChatProvider(
            inner,
            rateLimiter: null,
            delayAsync: (delay, _) =>
            {
                delays.Add(delay);
                return ValueTask.CompletedTask;
            },
            jitter: static ceiling => ceiling);
        var request = new ChatRequest("sys", [], [ChatMessage.User("hi")], new ModelSettings("gpt-5.4"));

        var result = await provider.CompactNativelyAsync(request, trigger: true, chunk => waits.Add(chunk), ct);

        Assert.Equal(1_500, result.Usage.InputTokens);
        Assert.Equal(2, inner.CompactCalls);
        var retry = Assert.IsType<RetryWait>(Assert.Single(waits));
        Assert.Equal(delays[0], retry.Delay);
        Assert.Equal(2, retry.Attempt);
        Assert.Equal(3, retry.Total);
        Assert.Equal(RetryReason.Server, retry.Reason);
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

        await Assert.ThrowsAsync<ProviderException>(() => provider.CompactNativelyAsync(request, trigger: false, onEvent: null, ct));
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

    [Theory]
    [InlineData(400, "context_length_exceeded")]
    [InlineData(413, "payload too large")]
    public async Task Native_overflow_compaction_shrinks_the_request_and_recovers(int status, string message)
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native overflow", ct);
        var payload = new string('x', 5_000);
        for (var index = 0; index < 20; index++)
        {
            await store.AppendAsync(row.Id, ChatMessage.User($"{index:D2} {payload}"), null, ct);
        }

        var provider = new OverflowNativeProvider(status, message);
        using var host = CreateHost(store, provider);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        await Drain(host.RunAsync(root, "go", ct));

        Assert.Equal(2, provider.CompactCalls);
        Assert.Equal(2, provider.StreamCalls);
        var requests = provider.CompactRequests;
        Assert.Equal(2, requests.Count);
        Assert.True(
            CompactionTokens.EstimateRequest(requests[1].SystemPrompt, requests[1].Tools, requests[1].Messages)
            < CompactionTokens.EstimateRequest(requests[0].SystemPrompt, requests[0].Tools, requests[0].Messages));
        Assert.Empty(requests[1].Tools);
        Assert.Single(requests[1].Messages);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, ct));
        Assert.Equal(CompactionStatus.Completed, record.Status);
        Assert.Contains("shrunk", record.NativeJson!, StringComparison.Ordinal);
        Assert.Contains("recovered", root.History[^1].Content.OfType<TextBlock>().Single().Text, StringComparison.Ordinal);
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

    private static AgentHost CreateHost(
        ISessionStore store,
        IChatProvider provider,
        int? window = null,
        bool native = true,
        Func<CompactionHookRequest, CompactionHookResult?>? compactionHook = null,
        Func<CompactionRetryRequest, CompactionRetryDecision?>? compactionRetry = null) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("gpt-5.4", ProviderId: "native"),
                NativeCompaction = native ? static _ => true : null,
                CompactionHook = compactionHook,
                CompactionRetry = compactionRetry,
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

    private sealed class RecordingSink : IAgentEventSink
    {
        public List<AgentEvent> Events { get; } = [];

        public void Emit(AgentEvent value) => Events.Add(value);
    }

    private sealed class RecordingTriggerProvider : IChatProvider, INativeCompactionProvider
    {
        public string Id => "native-trigger";

        public bool LastTrigger { get; private set; }

        public ChatRequest? LastRequest { get; private set; }

        public bool SupportsNativeCompaction(bool trigger) => true;

        public Task<NativeCompactionResult> CompactNativelyAsync(
            ChatRequest request,
            bool trigger,
            Action<ChatStreamEvent>? onEvent,
            CancellationToken ct)
        {
            LastTrigger = trigger;
            LastRequest = request;
            return Task.FromResult(new NativeCompactionResult(
                """[{"type":"compaction","encrypted_content":"trigger_window"}]""",
                IsReplacement: true,
                new TokenUsage(10, 2),
                "resp_trigger"));
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>A summary provider that reports one local budget wait and one endpoint retry wait before its answer.</summary>
    private sealed class WaitThenSummaryProvider : IChatProvider
    {
        public string Id => "wait-summary";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new BudgetWait(TimeSpan.FromSeconds(4));
            yield return new RetryWait(TimeSpan.FromSeconds(1), 2, 3, RetryReason.Overloaded);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("## Objective\n- waited")]),
                new TokenUsage(20, 6),
                StopReason.EndTurn);
        }
    }

    /// <summary>A native provider that fails its first compaction call with a retryable server error.</summary>
    private sealed class FlakyNativeProvider(int failures) : IChatProvider, INativeCompactionProvider
    {
        private int calls;

        public string Id => "native-flaky";

        public int CompactCalls => Volatile.Read(ref calls);

        public bool SupportsNativeCompaction(bool trigger) => true;

        public Task<NativeCompactionResult> CompactNativelyAsync(
            ChatRequest request,
            bool trigger,
            Action<ChatStreamEvent>? onEvent,
            CancellationToken ct)
        {
            var call = Interlocked.Increment(ref calls);
            if (call <= failures)
            {
                throw new ProviderException("flaky compaction", retryable: true, statusCode: 503);
            }

            return Task.FromResult(new NativeCompactionResult(
                """[{"type":"compaction","encrypted_content":"ok"}]""",
                IsReplacement: true,
                new TokenUsage(1_500, 20),
                "resp_ok"));
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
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

        public Task<NativeCompactionResult> CompactNativelyAsync(
            ChatRequest request,
            bool trigger,
            Action<ChatStreamEvent>? onEvent,
            CancellationToken ct)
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

    /// <summary>A native provider whose first compaction is rejected as too long; its next call succeeds.</summary>
    private sealed class OverflowNativeProvider(int firstStatus, string firstMessage) : IChatProvider, INativeCompactionProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> compactRequests = [];
        private int compactCalls;
        private int streamCalls;

        public string Id => "native-overflow";

        public int CompactCalls => Volatile.Read(ref compactCalls);

        public int StreamCalls => Volatile.Read(ref streamCalls);

        public IReadOnlyList<ChatRequest> CompactRequests
        {
            get
            {
                lock (gate)
                {
                    return [.. compactRequests];
                }
            }
        }

        public bool SupportsNativeCompaction(bool trigger) => true;

        public Task<NativeCompactionResult> CompactNativelyAsync(
            ChatRequest request,
            bool trigger,
            Action<ChatStreamEvent>? onEvent,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                compactRequests.Add(request);
            }

            if (Interlocked.Increment(ref compactCalls) == 1)
            {
                throw new ProviderException(firstMessage, retryable: false, statusCode: firstStatus);
            }

            return Task.FromResult(new NativeCompactionResult(
                """[{"type":"message","role":"user","content":[{"type":"input_text","text":"kept"}]},{"type":"compaction","encrypted_content":"shrunk"}]""",
                IsReplacement: true,
                new TokenUsage(10, 2),
                "resp_shrunk"));
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var call = Interlocked.Increment(ref streamCalls);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (call == 1)
            {
                throw new ProviderException("context_length_exceeded", retryable: false, statusCode: 400);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("recovered")]),
                new TokenUsage(10, 5),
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
