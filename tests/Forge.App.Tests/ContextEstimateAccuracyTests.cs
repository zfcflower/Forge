using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The context estimate and the compaction trigger follow the request's own identity and its request-time tail, not the
/// previous model's measured prompt or a prompt that never carried the injected tail.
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

        public string Id => "scripted-estimate";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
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
    public async Task A_measured_anchor_from_another_model_does_not_trigger_compaction_for_the_switched_model()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "model switch", TestContext.Current.CancellationToken);
        var provider = new ScriptedProvider(new TokenUsage(90_000, 10), new TokenUsage(5, 5));
        using var host = CreateHost(store, provider, window: _ => 100_000);
        var root = host.CreateRoot(row.Id, directory);

        await Drain(host.RunAsync(root, "first", TestContext.Current.CancellationToken));

        // Same provider, different model: the old model's 90k measured prompt is not this model's context size, so the
        // low usage conversation must not trip the 85k compaction ceiling on the switch.
        root.SwitchModel(new ModelSettings("m2", ProviderId: "p"));
        var second = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "second", TestContext.Current.CancellationToken))
        {
            second.Add(value);
        }

        Assert.DoesNotContain(second, static value => value is AgentCompactionStarted);
        Assert.Equal(2, provider.Calls);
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
    public async Task Persisted_assistant_rows_keep_the_request_tail_estimate()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "tail persistence", TestContext.Current.CancellationToken);
        var seq = await store.AppendAsync(
            row.Id,
            ChatMessage.Assistant("answer"),
            new TokenUsage(100, 10, 90, 0, 0),
            TestContext.Current.CancellationToken,
            "provider\u001fmodel\u001f0\u001froot",
            injectedTokens: 42);

        await foreach (var stored in store.ReadAsync(row.Id, seq, seq, TestContext.Current.CancellationToken))
        {
            Assert.Equal("provider\u001fmodel\u001f0\u001froot", stored.ModelKey);
            Assert.Equal(42, stored.InjectedTokens);
            Assert.Equal(new TokenUsage(100, 10, 90, 0, 0), stored.Usage);
        }
    }

    [Fact]
    public async Task The_context_estimate_counts_the_request_time_injected_tail()
    {
        var dynamicText = new string('x', 4_000);
        var events = await RunTurn(dynamicContext: _ => dynamicText);
        var baseline = await RunTurn(dynamicContext: null);

        var withTail = events.OfType<AgentContextMeasured>().Last().ContextTokens;
        var withoutTail = baseline.OfType<AgentContextMeasured>().Last().ContextTokens;

        var expectedTail = CompactionTokens.EstimateMessage(
                               new ChatMessage(MessageRole.Assistant, [new TextBlock(AgentLoop.ContextCarrier)]))
                           + CompactionTokens.EstimateMessage(
                               new ChatMessage(
                                   MessageRole.User,
                                   [new TextBlock("<forge-context>\n" + dynamicText + "\n</forge-context>")]));
        Assert.Equal(expectedTail, withTail - withoutTail);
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
