using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// forge-core-loop「轮内模型回退」: a model-spawned sub-agent or review whose configured model turns out unavailable gets one
/// silent resend on the host's replacement model. These cases drive the real loop so the assertions are about the requests
/// that went out, the instance that ran them, and the events the turn produced - not about the guard clause.
/// </summary>
public sealed class AgentLoopModelFallbackTests : IDisposable
{
    private static readonly ModelSettings Retired = new("retired-model", ThinkingEffort.Low, ProviderId: "p");
    private static readonly ModelSettings Fallback = new("live-model", ThinkingEffort.Medium, ProviderId: "p");

    private readonly string workspace = TempDirectories.Create("forge-model-fallback-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private sealed class Sink : IAgentEventSink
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

    /// <summary>Refuses the named models with the failure the case gives, and answers "done" on any other.</summary>
    private sealed class ModelRefusingProvider(Exception failure, params string[] refusedModels) : IChatProvider
    {
        private readonly string[] refused = refusedModels.Length > 0 ? refusedModels : [Retired.Model];

        public List<ModelSettings> Requests { get; } = [];

        public string Id => "scripted-fallback";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (Requests)
            {
                Requests.Add(request.Model);
            }

            if (refused.Contains(request.Model.Model, StringComparer.Ordinal))
            {
                throw failure;
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    /// <summary>A loop-owning (ACP) provider: it owns the turn, so the loop must not heal its refusal with a fallback.</summary>
    private sealed class LoopOwningRefusingProvider(Exception failure) : IChatProvider, IExternalToolBridge
    {
        public string Id => "fake-acp";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            if (request.Model.Model == Retired.Model)
            {
                throw failure;
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }

        public ValueTask<ToolResult> ExecuteAsync(ToolCall call, CancellationToken ct) =>
            throw new InvalidOperationException("No call was expected to reach the bridge.");

        public ValueTask EndTurnAsync(bool cancelled) => ValueTask.CompletedTask;

        public IDisposable BindApproval(ApprovalJudge approve) => new Binding();

        private sealed class Binding : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private static AgentHost Host(
        Func<ModelSettings, IChatProvider> providers,
        Func<AgentDefinition, ModelSettings?>? fallback,
        out List<AgentDefinition> asked,
        ISessionStore? store = null,
        CompactionPolicy? compaction = null,
        ToolPermissions? permissions = null)
    {
        var questions = new List<AgentDefinition>();
        asked = questions;
        return new AgentHost(new AgentHostOptions
        {
            Providers = providers,
            Tools = [],
            Agents = [new AgentDefinition("Worker", "d", "p", Retired, permissions ?? ToolPermissions.FromAllowList(["read"]))],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            ModelFallback = fallback is null
                ? null
                : definition =>
                {
                    questions.Add(definition);
                    return fallback(definition);
                },
            Options = new AgentOptions { Compaction = compaction ?? new CompactionPolicy() },
        });
    }

    private static Exception ModelGone() =>
        new ProviderException("scripted-fallback returned 410 Gone: model_not_found", retryable: false, statusCode: 410);

    /// <summary>A read-only external tool with a settable description; the big description changes the tool token estimate.</summary>
    private sealed class NamedTool(string name, string description = "tool") : ITool
    {
        public ToolDefinition Definition { get; } = new(name, description, "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    /// <summary>Refuses the retired model, then answers summaries and normal prompts on the fallback model.</summary>
    private sealed class FallbackCompactingProvider : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public bool RefuseRetired { get; set; } = true;

        public TokenUsage RetiredUsage { get; set; } = TokenUsage.Empty;

        public IReadOnlyList<ChatRequest> Snapshot()
        {
            lock (requests)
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
            lock (requests)
            {
                requests.Add(request);
            }

            if (request.Model.Model == Retired.Model)
            {
                if (RefuseRetired)
                {
                    throw ModelGone();
                }

                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("seed answer")]),
                    RetiredUsage,
                    StopReason.EndTurn);
                yield break;
            }

            var summary = IsCompactionRequest(request);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(summary ? "## Objective\n- fallback summary" : "done")]),
                summary ? new TokenUsage(20, 2) : new TokenUsage(10, 5),
                StopReason.EndTurn);
        }
    }

    /// <summary>Answers on the replacement model; refuses GPT models so the child falls back to a non-GPT model.</summary>
    private sealed class FallbackToolProvider : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Snapshot()
        {
            lock (requests)
            {
                return [.. requests];
            }
        }

        public string Id => "scripted-fallback-tools";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (requests)
            {
                requests.Add(request);
            }

            if (request.Model.Model.StartsWith("gpt-", StringComparison.Ordinal))
            {
                throw ModelGone();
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
            .Any(block => block.Text.StartsWith("You MUST summarize the conversation above", StringComparison.Ordinal));

    // forge-core-loop「轮内模型回退」：回退换模型后先按新模型的 ceiling 跑请求前压缩检查，再发重试请求
    [Fact]
    public async Task A_child_fallback_compacts_for_the_replacement_models_window_before_resending()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(workspace);
        var provider = new FallbackCompactingProvider();
        var compaction = new CompactionPolicy
        {
            Auto = true,
            Background = false,
            KeepTokens = 15_000,
            ContextWindow = static model => model.Model == Fallback.Model ? 100 : 1_000_000,
        };
        using var host = Host(_ => provider, _ => Fallback, out var asked, store, compaction);
        var root = host.CreateRoot("session-fallback-compaction", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", new string('x', 600), sink, ct);

        Assert.False(outcome.IsError, outcome.Text);
        Assert.Single(asked);
        var requests = provider.Snapshot();
        Assert.Equal(3, requests.Count);
        Assert.Equal(Retired.Model, requests[0].Model.Model);
        Assert.Equal(Fallback.Model, requests[1].Model.Model);
        Assert.True(IsCompactionRequest(requests[1]));
        Assert.Equal(Fallback.Model, requests[2].Model.Model);
        Assert.False(IsCompactionRequest(requests[2]));
        Assert.Contains(
            requests[2].Messages,
            message => message.Content.OfType<TextBlock>()
                .Any(block => block.Text.Contains("<conversation-checkpoint>", StringComparison.Ordinal)));
        var ended = Assert.Single(sink.Events.OfType<AgentCompactionEnded>());
        Assert.Equal(CompactionReason.Auto, ended.Reason);
    }

    // forge-core-loop「轮内模型回退」：回退后按新模型重新选择工具面（GPT-5 的 patch 换成 edit/write）
    [Fact]
    public async Task A_fallback_reselects_tools_for_the_replacement_models_exposure()
    {
        var ct = TestContext.Current.CancellationToken;
        var retired = new ModelSettings("gpt-5.4", ThinkingEffort.Low, ProviderId: "p");
        var replacement = new ModelSettings("live-model", ThinkingEffort.Low, ProviderId: "p");
        var provider = new FallbackToolProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new NamedTool("edit"), new NamedTool("write"), new NamedTool("patch")],
            Agents = [new AgentDefinition("Worker", "d", "p", retired, ToolPermissions.AllowAll)],
            Layers = new PromptLayers("sys", null, null),
            ModelFallback = _ => replacement,
            Options = new AgentOptions { DefaultModel = retired, Compaction = new CompactionPolicy() },
        });
        var root = host.CreateRoot("session-fallback-tools", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", "do the task", sink, ct);

        Assert.False(outcome.IsError, outcome.Text);
        var requests = provider.Snapshot();
        Assert.Equal(2, requests.Count);
        Assert.Contains(requests[0].Tools, tool => tool.Name == "patch");
        Assert.DoesNotContain(requests[0].Tools, tool => tool.Name is "edit" or "write");
        Assert.Contains(requests[1].Tools, tool => tool.Name == "edit");
        Assert.Contains(requests[1].Tools, tool => tool.Name == "write");
        Assert.DoesNotContain(requests[1].Tools, tool => tool.Name == "patch");
    }

    // forge-core-loop「轮内模型回退」：回退重载历史时保留锚点的 prompt/tool 快照，工具增量才能计入新窗口的 ceiling
    [Fact]
    public async Task A_fallback_carries_the_anchors_tool_snapshot_across_the_history_reload()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(workspace);
        var provider = new FallbackCompactingProvider
        {
            RefuseRetired = false,
            RetiredUsage = new TokenUsage(80_000, 0),
        };
        var compaction = new CompactionPolicy
        {
            Auto = true,
            Background = false,
            KeepTokens = 15_000,
            ContextWindow = static model => model.Model == Fallback.Model ? 100_000 : 1_000_000,
        };
        using var host = Host(
            _ => provider,
            _ => Fallback,
            out _,
            store,
            compaction,
            ToolPermissions.FromAllowList(["read", "big"]));
        var root = host.CreateRoot("session-fallback-anchor", workspace);
        var sink = new Sink();

        var first = await host.SpawnChildAsync(root, "Worker", "seed task", sink, ct);
        Assert.False(first.IsError, first.Text);
        var started = Assert.Single(sink.Events.OfType<AgentSubAgentStarted>());
        Assert.True(host.SubAgents.TryGetInstance(started.ChildId, out var child));
        host.ReplaceExternalTools([new NamedTool("big", new string('t', 40_000))]);
        provider.RefuseRetired = true;
        var before = provider.Snapshot().Count;

        var second = await RunAsync(host, child, "after question");

        Assert.Contains(second, value => value is AgentTurnCompleted);
        var secondRun = provider.Snapshot().Skip(before).ToArray();
        Assert.Equal(3, secondRun.Length);
        Assert.Equal(Retired.Model, secondRun[0].Model.Model);
        Assert.Equal(Fallback.Model, secondRun[1].Model.Model);
        Assert.True(IsCompactionRequest(secondRun[1]));
        Assert.Equal(Fallback.Model, secondRun[2].Model.Model);
        Assert.False(IsCompactionRequest(secondRun[2]));
    }

    private static async Task<List<AgentEvent>> RunAsync(AgentHost host, AgentInstance root, string text = "go")
    {
        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, text, TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        return events;
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_child_whose_model_is_unavailable_resends_once_on_the_fallback_model_silently()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new ModelRefusingProvider(ModelGone());
        var fetched = new List<ModelSettings>();
        using var host = Host(
            settings =>
            {
                fetched.Add(settings);
                return provider;
            },
            _ => Fallback,
            out var asked);
        var root = host.CreateRoot("session-fallback", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", "do the task", sink, ct);

        // The child finished on the replacement: the request went out twice, the instance kept the fallback, and the host
        // was asked once - with the definition naming the model that had just failed.
        Assert.False(outcome.IsError, outcome.Text);
        Assert.Equal([Retired, Fallback], provider.Requests);
        Assert.Equal([Retired, Fallback], fetched);
        var definition = Assert.Single(asked);
        Assert.Equal("Worker", definition.Name);
        Assert.Equal(Retired, definition.Model);
        var started = Assert.Single(sink.Events.OfType<AgentSubAgentStarted>());
        Assert.True(host.SubAgents.TryGetInstance(started.ChildId, out var child));
        Assert.Equal(Fallback, child.Definition.Model);

        // Silent: no notice and no failure event, a normal completion instead.
        Assert.DoesNotContain(sink.Events, evt => evt is AgentNotice or AgentFailed);
        Assert.Single(sink.Events.OfType<AgentTurnCompleted>());
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_child_refused_again_on_the_fallback_model_fails_without_a_second_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new ModelRefusingProvider(
            new ProviderException("scripted-fallback returned 400: model_not_found", retryable: false, statusCode: 400),
            Retired.Model,
            Fallback.Model);
        using var host = Host(_ => provider, _ => Fallback, out var asked);
        var root = host.CreateRoot("session-fallback-twice", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", "do the task", sink, ct);

        // One fallback per run: the second refusal is the run's failure, not another switch.
        Assert.True(outcome.IsError);
        Assert.Single(asked);
        Assert.Equal([Retired, Fallback], provider.Requests);
        Assert.Equal(
            "scripted-fallback returned 400: model_not_found",
            Assert.Single(sink.Events.OfType<AgentFailed>()).Error);
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_root_turn_never_asks_for_a_fallback()
    {
        var provider = new ModelRefusingProvider(ModelGone());
        using var host = Host(_ => provider, _ => Fallback, out var asked);
        var root = host.CreateRoot("session-fallback-root", workspace, new AgentDefinition("Root", "d", "p", Retired, null));

        var events = await RunAsync(host, root);

        Assert.Empty(asked);
        Assert.Equal([Retired], provider.Requests);
        Assert.Equal(
            "scripted-fallback returned 410 Gone: model_not_found",
            Assert.Single(events.OfType<AgentFailed>()).Error);
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_loop_owning_provider_turn_never_asks_for_a_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new LoopOwningRefusingProvider(ModelGone());
        using var host = Host(_ => provider, _ => Fallback, out var asked);
        var root = host.CreateRoot("session-fallback-acp", workspace);
        var sink = new Sink();

        // Run as a child, so the Depth/IsUserSession gates would allow a fallback: only the loop-owning provider excludes it.
        var outcome = await host.SpawnChildAsync(root, "Worker", "acp task", sink, ct);

        Assert.True(outcome.IsError);
        Assert.Empty(asked);
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_fallback_that_only_changes_the_thinking_level_is_no_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new ModelRefusingProvider(ModelGone());
        var fetched = new List<ModelSettings>();
        using var host = Host(
            settings =>
            {
                fetched.Add(settings);
                return provider;
            },
            _ => Retired with { Thinking = ThinkingEffort.Medium },
            out var asked);
        var root = host.CreateRoot("session-fallback-same-model", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", "do the task", sink, ct);

        // Same provider and model means the same retired model: the original error stands and nothing is resent.
        Assert.True(outcome.IsError);
        Assert.Single(asked);
        Assert.Equal([Retired], provider.Requests);
        Assert.Equal([Retired], fetched);
        Assert.Equal(
            "scripted-fallback returned 410 Gone: model_not_found",
            Assert.Single(sink.Events.OfType<AgentFailed>()).Error);
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_callback_that_throws_leaves_the_provider_error_standing_and_the_instance_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new ModelRefusingProvider(ModelGone());
        var fetched = new List<ModelSettings>();
        using var host = Host(
            settings =>
            {
                fetched.Add(settings);
                return provider;
            },
            _ => throw new InvalidOperationException("the catalogue could not be read"),
            out var asked);
        var root = host.CreateRoot("session-fallback-broken", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", "do the task", sink, ct);

        // The callback's failure is logged, never swapped for the provider's: the turn fails on the refusal it actually got,
        // no provider was fetched for a model it did not receive, and the instance still names the model it tried.
        Assert.True(outcome.IsError);
        Assert.Single(asked);
        Assert.Equal([Retired], provider.Requests);
        Assert.Equal([Retired], fetched);
        Assert.Equal(
            "scripted-fallback returned 410 Gone: model_not_found",
            Assert.Single(sink.Events.OfType<AgentFailed>()).Error);
        var started = Assert.Single(sink.Events.OfType<AgentSubAgentStarted>());
        Assert.True(host.SubAgents.TryGetInstance(started.ChildId, out var child));
        Assert.Equal(Retired, child.Definition.Model);
    }

    /// <summary>A provider that streams a text event and only then fails: content was already observed, so nothing may be resent.</summary>
    private sealed class ContentThenRefusingProvider(Exception failure, string refusedModel) : IChatProvider
    {
        public List<ModelSettings> Requests { get; } = [];

        public string Id => "scripted-fallback";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (Requests)
            {
                Requests.Add(request.Model);
            }

            yield return new TextDelta("half an answer");
            if (request.Model.Model == refusedModel)
            {
                throw failure;
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    // forge-core-loop「轮内模型回退」
    [Fact]
    public async Task A_fallback_reloads_stored_history_for_the_replacement_model_before_switching()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(workspace);
        await using var store = new SqliteSessionStore(workspace);
        var provider = new SeededFallbackProvider();
        using var host = Host(_ => provider, _ => Fallback, out _, store);
        var root = host.CreateRoot("session-fallback-history", workspace);
        var sink = new Sink();
        var first = await host.SpawnChildAsync(root, "Worker", "seed question", sink, ct);
        Assert.False(first.IsError, first.Text);
        var started = Assert.Single(sink.Events.OfType<AgentSubAgentStarted>());
        Assert.True(host.SubAgents.TryGetInstance(started.ChildId, out var child));

        // A provider-native window produced by the retired model sits at the child's history boundary: the retired model
        // replays it, while the replacement model must reload the stored entries from an earlier replayable boundary.
        var compactionSeq = await store.AppendCompactionAsync(
            first.ChildSessionId,
            new CompactionRecord(first.ChildSessionId, 0, CompactionStatus.Running, CompactionReason.Manual, string.Empty),
            ct);
        await store.UpdateCompactionAsync(
            new CompactionRecord(
                first.ChildSessionId,
                compactionSeq,
                CompactionStatus.Completed,
                CompactionReason.Manual,
                string.Empty,
                ProviderId: "p",
                Model: Retired.Model,
                At: DateTimeOffset.UtcNow)
            {
                NativeJson = """[{"type":"compaction","encrypted_content":"retired"}]""",
            },
            ct);
        child.ReplaceHistory([], null);
        provider.RefuseRetired = true;
        var seededRequests = provider.Captured.Count;

        var second = await RunAsync(host, child, "after question");

        Assert.Contains(second, static evt => evt is AgentTurnCompleted);
        Assert.Equal(Fallback, child.Definition.Model);
        var secondRunRequests = provider.Captured.Skip(seededRequests).ToArray();
        var retired = Assert.Single(secondRunRequests, request => request.Model.Model == Retired.Model);
        Assert.Contains(retired.Messages, static message => message.Content.OfType<NativeCompactionBlock>().Any());
        var fallback = Assert.Single(secondRunRequests, request => request.Model.Model == Fallback.Model);
        Assert.DoesNotContain(fallback.Messages, static message => message.Content.OfType<NativeCompactionBlock>().Any());
        var fallbackTexts = fallback.Messages
            .SelectMany(static message => message.Content.OfType<TextBlock>().Select(static block => block.Text))
            .ToArray();
        Assert.Contains("seed question", fallbackTexts);
        Assert.Contains("seed answer", fallbackTexts);
        Assert.Contains("after question", fallbackTexts);
        Assert.DoesNotContain(child.History, static message => message.Content.OfType<NativeCompactionBlock>().Any());
        Assert.Contains(
            child.History,
            static message => message.Content.OfType<TextBlock>().Any(static block => block.Text == "seed answer"));
    }

    /// <summary>Succeeds on the retired model while seeding history, then refuses that model so a second run falls back.</summary>
    private sealed class SeededFallbackProvider : IChatProvider
    {
        private readonly Lock gate = new();
        private readonly List<ChatRequest> requests = [];

        public bool RefuseRetired { get; set; }

        public string Id => "scripted-fallback";

        public IReadOnlyList<ChatRequest> Captured
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (gate)
            {
                requests.Add(request);
            }

            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            if (RefuseRetired && request.Model.Model == Retired.Model)
            {
                throw ModelGone();
            }

            var text = request.Model.Model == Retired.Model ? "seed answer" : "done";
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    [Fact]
    public async Task A_refusal_after_content_was_streamed_never_asks_for_a_fallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new ContentThenRefusingProvider(ModelGone(), Retired.Model);
        using var host = Host(_ => provider, _ => Fallback, out var asked);
        var root = host.CreateRoot("session-fallback-streamed", workspace);
        var sink = new Sink();

        var outcome = await host.SpawnChildAsync(root, "Worker", "do the task", sink, ct);

        // A stream already delivered content: resending would duplicate what the user saw. No callback, no second request.
        Assert.True(outcome.IsError);
        Assert.Empty(asked);
        Assert.Equal([Retired], provider.Requests);
        Assert.Equal(
            "scripted-fallback returned 410 Gone: model_not_found",
            Assert.Single(sink.Events.OfType<AgentFailed>()).Error);
    }

}
