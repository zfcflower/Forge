using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The dynamic context is a durable chronological system update: a change appends a new row after the input it preceded,
/// an unchanged value appends nothing, an empty value withdraws the previous update, and a resumed session compares against
/// the update still present in its loaded history.
/// </summary>
public sealed class DynamicContextUpdateTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-dynamic-context-");

    public void Dispose() => TempDirectories.Delete(directory);

    private sealed class RecordingProvider(Func<ChatRequest, (string Text, TokenUsage Usage)>? reply = null) : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Requests => requests;

        public string Id => "scripted-dynamic";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            requests.Add(request);
            var (text, usage) = reply?.Invoke(request) ?? ("done", TokenUsage.Empty);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                usage,
                StopReason.EndTurn);
        }
    }

    private sealed class RecordingSink : IAgentEventSink
    {
        public List<AgentEvent> Events { get; } = [];

        public void Emit(AgentEvent value)
        {
            lock (Events)
            {
                Events.Add(value);
            }
        }
    }

    private sealed class FallbackRecordingProvider : IChatProvider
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

        public string Id => "scripted-fallback";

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

            if (request.Model.Model == "retired-model")
            {
                throw new ProviderException("scripted-fallback returned 410 Gone: model_not_found", retryable: false, statusCode: 410);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private static bool IsCompactionRequest(ChatRequest request) =>
        request.Messages.Count > 0
        && request.Messages[^1].Content.OfType<TextBlock>()
            .Any(static block => block.Text.StartsWith("You MUST summarize the conversation above", StringComparison.Ordinal));

    private static List<string> SystemTexts(ChatRequest request) =>
        request.Messages
            .Where(static message => message.Role == MessageRole.System)
            .SelectMany(static message => message.Content.OfType<TextBlock>())
            .Select(static block => block.Text)
            .ToList();

    private static async Task RunAsync(AgentHost host, AgentInstance root, string text)
    {
        await foreach (var _ in host.RunAsync(root, text, TestContext.Current.CancellationToken))
        {
        }
    }

    [Fact]
    public async Task Changed_context_appends_one_update_and_empty_context_withdraws_the_active_update()
    {
        string? current = "workspace: session A is active";
        var provider = new RecordingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            DynamicContext = _ => current,
        });
        var root = host.CreateRoot("session-dynamic", directory);

        await RunAsync(host, root, "one");
        Assert.Equal(["workspace: session A is active"], SystemTexts(provider.Requests[0]));

        current = "workspace: session B is active";
        await RunAsync(host, root, "two");
        Assert.Equal(
            ["workspace: session A is active", "workspace: session B is active"],
            SystemTexts(provider.Requests[1]));

        // The same value on the next request appends no duplicate.
        await RunAsync(host, root, "three");
        Assert.Equal(
            ["workspace: session A is active", "workspace: session B is active"],
            SystemTexts(provider.Requests[2]));

        current = null;
        await RunAsync(host, root, "four");
        Assert.Equal(
            ["workspace: session A is active", "workspace: session B is active", "The earlier harness context update no longer applies."],
            SystemTexts(provider.Requests[3]));

        // The withdrawal takes effect only once: the next request with still-empty context appends nothing more.
        await RunAsync(host, root, "five");
        Assert.Equal(SystemTexts(provider.Requests[3]), SystemTexts(provider.Requests[4]));
        Assert.Equal(
            [MessageRole.User, MessageRole.System, MessageRole.Assistant, MessageRole.User, MessageRole.System, MessageRole.Assistant,
             MessageRole.User, MessageRole.Assistant, MessageRole.User, MessageRole.System, MessageRole.Assistant,
             MessageRole.User, MessageRole.Assistant],
            root.History.Select(static message => message.Role));
    }

    [Fact]
    public async Task A_resumed_session_keeps_the_same_update_and_withdraws_it_when_it_has_gone()
    {
        string? current = "workspace: another session is active";
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Resume dynamic", TestContext.Current.CancellationToken);
        var provider = new RecordingProvider();
        AgentHostOptions Options() => new()
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            DynamicContext = _ => current,
        };

        using (var first = new AgentHost(Options()))
        {
            var root = first.CreateRoot(row.Id, row.WorkspacePath);
            await RunAsync(first, root, "one");
        }

        current = null;
        using var second = new AgentHost(Options());
        var resumed = await second.ResumeRootAsync(
            row.Id,
            row.WorkspacePath,
            TestContext.Current.CancellationToken);
        await RunAsync(second, resumed, "two");

        // The resumed history kept the first update. With the worktree now empty, the next request withdraws it.
        Assert.Equal(
            ["workspace: another session is active", "The earlier harness context update no longer applies."],
            SystemTexts(provider.Requests[1]));
    }

    [Fact]
    public async Task A_host_text_equal_to_the_withdrawal_sentence_is_still_a_normal_update()
    {
        const string text = "The earlier harness context update no longer applies.";
        var provider = new RecordingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            DynamicContext = _ => text,
        });
        var root = host.CreateRoot("session-dynamic-withdrawal-text", directory);

        await RunAsync(host, root, "one");
        await RunAsync(host, root, "two");

        // Two turns with a stable value still persist one update: the value is compared with stored state, not decoded from
        // the withdrawal sentence's text.
        Assert.Equal([text], SystemTexts(provider.Requests[0]));
        Assert.Equal([text], SystemTexts(provider.Requests[1]));
        Assert.Single(root.History, static message => message.Role == MessageRole.System);
    }

    [Fact]
    public async Task Withdrawn_context_is_appended_again_when_the_host_reports_a_new_value()
    {
        string? current = "workspace: session A is active";
        var provider = new RecordingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            DynamicContext = _ => current,
        });
        var root = host.CreateRoot("session-dynamic-reentry", directory);

        await RunAsync(host, root, "one");
        current = null;
        await RunAsync(host, root, "two");
        const string next = "workspace: session B is active";
        current = next;
        await RunAsync(host, root, "three");
        await RunAsync(host, root, "four");

        Assert.Equal(
            ["workspace: session A is active", SystemUpdates.WithdrawnText, next],
            SystemTexts(provider.Requests[3]));
        Assert.Equal(3, root.History.Count(static message => message.Role == MessageRole.System));
    }

    [Fact]
    public async Task A_resumed_session_with_unchanged_context_appends_no_duplicate()
    {
        const string current = "workspace: another session is active";
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Resume unchanged", TestContext.Current.CancellationToken);
        var provider = new RecordingProvider();
        AgentHostOptions Options() => new()
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            DynamicContext = _ => current,
        };

        using (var first = new AgentHost(Options()))
        {
            var root = first.CreateRoot(row.Id, row.WorkspacePath);
            await RunAsync(first, root, "one");
        }

        using var second = new AgentHost(Options());
        var resumed = await second.ResumeRootAsync(
            row.Id,
            row.WorkspacePath,
            TestContext.Current.CancellationToken);
        await RunAsync(second, resumed, "two");

        Assert.Equal([current], SystemTexts(provider.Requests[1]));
        Assert.Single(resumed.History, static message => message.Role == MessageRole.System);
    }

    [Fact]
    public async Task A_compaction_checkpoint_drops_the_active_update_and_the_loop_persists_it_again()
    {
        const string text = "workspace: session A is active";
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Compact dynamic", TestContext.Current.CancellationToken);
        var mainCalls = 0;
        var provider = new RecordingProvider(request =>
        {
            if (IsCompactionRequest(request))
            {
                return ("## Objective\n- compacted", new TokenUsage(20, 2));
            }

            return Interlocked.Increment(ref mainCalls) == 1
                ? ("first answer", new TokenUsage(90_000, 0))
                : ("second answer", new TokenUsage(10, 2));
        });
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            DynamicContext = _ => text,
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("m1", ProviderId: "p"),
                Compaction = new CompactionPolicy
                {
                    Auto = true,
                    Background = false,
                    KeepTokens = 15_000,
                    ContextWindow = static _ => 100_000,
                },
            },
        });
        var root = host.CreateRoot(row.Id, row.WorkspacePath);

        await RunAsync(host, root, "one");
        await RunAsync(host, root, "two");

        Assert.Equal(3, provider.Requests.Count);
        Assert.True(IsCompactionRequest(provider.Requests[1]));
        var main = provider.Requests[2];
        Assert.False(IsCompactionRequest(main));
        Assert.Equal([text], SystemTexts(main));
        Assert.Single(root.History, static message => message.Role == MessageRole.System);
        var record = Assert.Single(await store.GetCompactionsAsync(row.Id, TestContext.Current.CancellationToken));
        Assert.Equal(CompactionStatus.Completed, record.Status);
    }

    [Fact]
    public async Task A_model_fallback_keeps_the_persisted_context_update_without_a_duplicate()
    {
        const string text = "workspace: fallback context";
        var retired = new ModelSettings("retired-model", ProviderId: "p");
        var fallback = new ModelSettings("live-model", ProviderId: "p");
        await using var store = new SqliteSessionStore(directory);
        var provider = new FallbackRecordingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Agents = [new AgentDefinition("Worker", "description", "prompt", retired, ToolPermissions.FromAllowList(["read"]))],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            DynamicContext = _ => text,
            ModelFallback = _ => fallback,
        });
        var root = host.CreateRoot("session-dynamic-fallback", directory);
        var sink = new RecordingSink();

        var outcome = await host.SpawnChildAsync(
            root,
            "Worker",
            "do the task",
            sink,
            TestContext.Current.CancellationToken);

        Assert.False(outcome.IsError, outcome.Text);
        var requests = provider.Snapshot();
        Assert.Equal(2, requests.Count);
        Assert.Equal(["retired-model", "live-model"], requests.Select(static request => request.Model.Model).ToArray());
        Assert.Equal([text], SystemTexts(requests[0]));
        Assert.Equal([text], SystemTexts(requests[1]));
        var started = Assert.Single(sink.Events.OfType<AgentSubAgentStarted>());
        Assert.True(host.SubAgents.TryGetInstance(started.ChildId, out var child));
        Assert.Single(child.History, static message => message.Role == MessageRole.System);
        Assert.Contains(sink.Events, static value => value is AgentTurnCompleted);
    }

    [Fact]
    public async Task Native_system_update_capability_travels_from_agent_options_to_the_request()
    {
        var provider = new RecordingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            DynamicContext = _ => "workspace: session A is active",
            Options = new AgentOptions
            {
                DefaultModel = new ModelSettings("native", ProviderId: "p"),
                NativeSystemUpdates = static model => model.Model == "native",
            },
        });
        var root = host.CreateRoot("session-dynamic-native", directory);

        await RunAsync(host, root, "one");

        Assert.Equal("native", Assert.Single(provider.Requests).Model.Model);
        Assert.True(Assert.Single(provider.Requests).NativeSystemUpdates);
    }
}
