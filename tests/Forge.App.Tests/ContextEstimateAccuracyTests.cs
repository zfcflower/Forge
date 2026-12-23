using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The context estimate and the compaction trigger follow the request's own identity and its persisted system updates, not
/// the previous model's measured prompt or a prompt that never carried the update.
/// </summary>
public sealed class ContextEstimateAccuracyTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-context-estimate-");

    public void Dispose() => TempDirectories.Delete(directory);

    /// <summary>One usage-bearing response per call, after which the turn ends.</summary>
    private sealed class ScriptedProvider(params TokenUsage[] usages) : IChatProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted-estimate";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var call = Interlocked.Increment(ref calls);
            var usage = call <= usages.Length ? usages[call - 1] : new TokenUsage(5, 5);
            var summary = request.Messages.Any(message =>
                message.Content.OfType<TextBlock>().Any(block =>
                    block.Text.Contains("Summarize only what the user and the assistant said", StringComparison.Ordinal)));
            var text = summary ? "## Objective\n- summarized" : "done-" + call;
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                usage,
                StopReason.EndTurn);
        }
    }

    private sealed class PrecomputeProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Snapshot()
        {
            lock (gate)
            {
                return [.. requests];
            }
        }

        public string Id => "scripted-precompute";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                requests.Add(request);
            }

            var summary = request.Messages.Count > 0
                          && request.Messages[^1].Content.OfType<TextBlock>()
                              .Any(static block => block.Text.StartsWith("You MUST summarize the conversation above", StringComparison.Ordinal));
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(summary ? "## Objective\n- cycle summary" : "answer")]),
                summary ? new TokenUsage(20, 2) : TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private static bool IsCompactionRequest(ChatRequest request) =>
        request.Messages.Count > 0
        && request.Messages[^1].Content.OfType<TextBlock>()
            .Any(static block => block.Text.StartsWith("You MUST summarize the conversation above", StringComparison.Ordinal));

    private static async Task<StoredMessage> ReadSingleAsync(ISessionStore store, string sessionId, long seq, CancellationToken ct)
    {
        await foreach (var stored in store.ReadAsync(sessionId, seq, seq, ct))
        {
            return stored;
        }

        throw new InvalidOperationException($"Stored message {sessionId}/{seq} was not found.");
    }

    private static async Task SeedAnchorAsync(SqliteSessionStore store, string sessionId, int injectedTokens, CancellationToken ct)
    {
        await store.AppendAsync(sessionId, ChatMessage.User("seed question"), null, ct);
        var seq = await store.AppendAsync(
            sessionId,
            ChatMessage.Assistant("seed answer"),
            new TokenUsage(90_000, 0),
            ct,
            "p\u001fm1");
        if (injectedTokens == 0)
        {
            return;
        }

        await using var direct = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=false");
        await direct.OpenAsync(ct);
        await using var command = direct.CreateCommand();
        command.CommandText = "UPDATE messages SET injected_tokens = $tokens WHERE session_id = $id AND seq = $seq";
        command.Parameters.AddWithValue("$tokens", injectedTokens);
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$seq", seq);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
    }

    private static AgentHost CreateHost(
        ISessionStore? store,
        IChatProvider provider,
        Func<ModelSettings, int?>? window = null,
        Func<string, string?>? dynamicContext = null) =>
        new(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            DynamicContext = dynamicContext,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("m1", ProviderId: "p"),
                Compaction = new CompactionPolicy
                {
                    Auto = true,
                    Background = false,
                    KeepTokens = 15_000,
                    ContextWindow = window,
                },
            },
        });

    [Fact]
    public async Task A_measured_anchor_carries_across_a_model_switch_on_the_same_provider()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "model switch", TestContext.Current.CancellationToken);
        var provider = new ScriptedProvider(new TokenUsage(90_000, 10), new TokenUsage(5, 5));
        using var host = CreateHost(store, provider, window: _ => 100_000);
        var root = host.CreateRoot(row.Id, directory);

        await Drain(host.RunAsync(root, "first", TestContext.Current.CancellationToken));

        // Same provider, different model: OpenCode's hasMeasuredPrompt trusts the provider, so the old model's measured
        // prompt still anchors the context size and triggers compaction at the 85k ceiling.
        root.SwitchModel(new ModelSettings("m2", ProviderId: "p"));
        var second = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "second", TestContext.Current.CancellationToken))
        {
            second.Add(value);
        }

        Assert.Contains(second, static value => value is AgentCompactionStarted);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task A_legacy_two_part_anchor_key_still_matches_provider_and_model()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "legacy anchor", TestContext.Current.CancellationToken);
        await store.AppendAsync(row.Id, ChatMessage.User("old question"), null, TestContext.Current.CancellationToken);
        await store.AppendAsync(
            row.Id,
            ChatMessage.Assistant("old answer"),
            new TokenUsage(90_000, 0, 89_000, 0, 0),
            TestContext.Current.CancellationToken,
            "p\u001fm1");
        var provider = new ScriptedProvider(new TokenUsage(20, 4));
        using var host = CreateHost(store, provider, window: _ => 100_000);
        var root = host.CreateRoot(row.Id, directory);

        var events = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "new question", TestContext.Current.CancellationToken))
        {
            events.Add(value);
        }

        Assert.Contains(events, static value => value is AgentCompactionStarted);
    }

    [Fact]
    public async Task The_context_estimate_counts_the_persisted_dynamic_context_update()
    {
        var dynamicText = new string('x', 4_000);
        var events = await RunTurn(dynamicContext: _ => dynamicText);
        var baseline = await RunTurn(dynamicContext: null);

        var withContext = events.OfType<AgentContextMeasured>().Last().ContextTokens;
        var withoutContext = baseline.OfType<AgentContextMeasured>().Last().ContextTokens;

        var expected = CompactionTokens.EstimateMessage(
            new ChatMessage(MessageRole.System, [new TextBlock(dynamicText)]));
        Assert.Equal(expected, withContext - withoutContext);
    }

    [Fact]
    public async Task Storage_writes_zero_injected_tokens_and_reads_legacy_values()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "legacy injected", TestContext.Current.CancellationToken);
        var seq = await store.AppendAsync(
            row.Id,
            ChatMessage.Assistant("seed answer"),
            new TokenUsage(90_000, 0),
            TestContext.Current.CancellationToken,
            "p\u001fm1");

        Assert.Equal(0, (await ReadSingleAsync(store, row.Id, seq, TestContext.Current.CancellationToken)).InjectedTokens);

        await using (var direct = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=false"))
        {
            await direct.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = direct.CreateCommand();
            command.CommandText = "UPDATE messages SET injected_tokens = 42 WHERE session_id = $id AND seq = $seq";
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$seq", seq);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        }

        Assert.Equal(42, (await ReadSingleAsync(store, row.Id, seq, TestContext.Current.CancellationToken)).InjectedTokens);
        var entries = await SessionHistory.LoadEntriesAsync(
            store,
            row.Id,
            new ModelSettings("m1", ProviderId: "p"),
            TestContext.Current.CancellationToken);
        Assert.Equal(42, entries.Single(entry => entry.Seq == seq && entry.Message?.Role == MessageRole.Assistant).InjectedTokens);
    }

    [Fact]
    public async Task Legacy_injected_tokens_are_subtracted_from_the_measured_anchor()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var legacy = await store.CreateSessionAsync(directory, "legacy anchor", TestContext.Current.CancellationToken);
        var current = await store.CreateSessionAsync(directory, "current anchor", TestContext.Current.CancellationToken);
        await SeedAnchorAsync(store, legacy.Id, 20_000, TestContext.Current.CancellationToken);
        await SeedAnchorAsync(store, current.Id, 0, TestContext.Current.CancellationToken);

        var legacyProvider = new ScriptedProvider(new TokenUsage(10, 2));
        using (var legacyHost = CreateHost(store, legacyProvider, window: static _ => 100_000))
        {
            var legacyRoot = await legacyHost.ResumeRootAsync(
                legacy.Id,
                directory,
                TestContext.Current.CancellationToken);
            await Drain(legacyHost.RunAsync(legacyRoot, "next question", TestContext.Current.CancellationToken));
        }

        // 90k measured minus the legacy 20k tail estimate puts the anchor under the 84k ceiling.
        Assert.Equal(1, legacyProvider.Calls);
        Assert.Empty(await store.GetCompactionsAsync(legacy.Id, TestContext.Current.CancellationToken));

        var currentProvider = new ScriptedProvider(new TokenUsage(10, 2));
        using (var currentHost = CreateHost(store, currentProvider, window: static _ => 100_000))
        {
            var currentRoot = await currentHost.ResumeRootAsync(
                current.Id,
                directory,
                TestContext.Current.CancellationToken);
            await Drain(currentHost.RunAsync(currentRoot, "next question", TestContext.Current.CancellationToken));
        }

        Assert.Equal(2, currentProvider.Calls);
        var record = Assert.Single(await store.GetCompactionsAsync(current.Id, TestContext.Current.CancellationToken));
        Assert.Equal(CompactionStatus.Completed, record.Status);
    }

    [Fact]
    public async Task Legacy_injected_tokens_are_subtracted_from_the_precompute_cycle_start()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "precompute cycle", TestContext.Current.CancellationToken);
        await store.AppendAsync(row.Id, ChatMessage.User("seed question"), null, TestContext.Current.CancellationToken);
        var seed = await store.AppendAsync(
            row.Id,
            ChatMessage.Assistant("seed answer"),
            new TokenUsage(90_000, 0),
            TestContext.Current.CancellationToken,
            "p\u001fm1\u001f0");
        await using (var direct = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=false"))
        {
            await direct.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = direct.CreateCommand();
            command.CommandText = "UPDATE messages SET injected_tokens = 30000 WHERE session_id = $id AND seq = $seq";
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$seq", seed);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        }

        var provider = new PrecomputeProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("m1", ProviderId: "p"),
                Compaction = new CompactionPolicy
                {
                    Auto = true,
                    Background = true,
                    KeepTokens = 15_000,
                    ContextWindow = static _ => 100_000,
                },
            },
        });
        var root = await host.ResumeRootAsync(row.Id, directory, TestContext.Current.CancellationToken);

        await Drain(host.RunAsync(root, new string('x', 64_000), TestContext.Current.CancellationToken));

        var summary = host.BackgroundSummaryTask(row.Id);
        Assert.NotNull(summary);
        await summary!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Single(provider.Snapshot(), IsCompactionRequest);
    }

    [Fact]
    public async Task Tool_definitions_added_since_the_anchor_count_toward_the_ceiling()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "tool delta", ct);
        var provider = new ScriptedProvider(new TokenUsage(80_000, 0), new TokenUsage(30, 4), new TokenUsage(10, 2));
        using var host = CreateHost(store, provider, window: static _ => 100_000);
        var root = await host.ResumeRootAsync(row.Id, directory, ct);

        await Drain(host.RunAsync(root, "first question", ct));
        host.ReplaceExternalTools([new BigTool(new string('t', 40_000))]);
        await Drain(host.RunAsync(root, "second question", ct));

        Assert.Equal(3, provider.Calls);
        Assert.Equal(3, provider.Requests.Count);
        Assert.True(IsCompactionRequest(provider.Requests[1]));
        Assert.False(IsCompactionRequest(provider.Requests[2]));
    }

    private sealed class BigTool(string description) : ITool
    {
        public ToolDefinition Definition { get; } = new("big", description, "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private async Task<List<AgentEvent>> RunTurn(Func<string, string?>? dynamicContext)
    {
        using var host = CreateHost(store: null, new ScriptedProvider(new TokenUsage(10, 5)), dynamicContext: dynamicContext);
        var root = host.CreateRoot("estimate-" + Guid.NewGuid().ToString("N"), directory);
        var events = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
            events.Add(value);
        }

        return events;
    }

    private static async Task Drain(IAsyncEnumerable<AgentEvent> events)
    {
        await foreach (var _ in events.ConfigureAwait(false))
        {
        }
    }
}
