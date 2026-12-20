using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>The Core loop contract: completion gate feedback/round limits and the pre/post tool guard hooks.</summary>
public sealed class VerificationCoreTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-verify-core-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private sealed class ScriptedProvider(Func<int, ChatMessage> script) : IChatProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var index = Interlocked.Increment(ref calls);
            var message = script(index);
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    private sealed class ScriptedGate(Func<int, TurnCompletionContext, TurnCompletionDecision> respond) : ITurnCompletionGate
    {
        private int calls;

        public List<TurnCompletionContext> Contexts { get; } = [];

        public List<string> BegunSessions { get; } = [];

        public void BeginTurn(string sessionId, string workingDirectory)
        {
            BegunSessions.Add(sessionId + "@" + workingDirectory);
        }

        public ValueTask<TurnCompletionDecision> CheckAsync(TurnCompletionContext context, CancellationToken ct = default)
        {
            lock (Contexts)
            {
                Contexts.Add(context);
                var index = ++calls;
                return ValueTask.FromResult(respond(index, context));
            }
        }
    }

    private sealed class FixedGuard(bool afterDenies = false) : IToolGuard
    {
        public List<ToolGuardRequest> BeforeCalls { get; } = [];

        public List<ToolGuardRequest> AfterCalls { get; } = [];

        public ValueTask<ToolGuardDecision> BeforeCallAsync(ToolGuardRequest request, CancellationToken ct = default)
        {
            BeforeCalls.Add(request);
            return ValueTask.FromResult(afterDenies
                ? ToolGuardDecision.Allowed
                : ToolGuardDecision.Deny("blocked by contract guard"));
        }

        public ValueTask<ToolGuardDecision> AfterCallAsync(ToolGuardRequest request, CancellationToken ct = default)
        {
            AfterCalls.Add(request);
            return ValueTask.FromResult(afterDenies
                ? ToolGuardDecision.Deny("post-call drift detected")
                : ToolGuardDecision.Allowed);
        }
    }

    private sealed class ProbeTool : ITool
    {
        public int Calls { get; private set; }

        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new ToolResult("probe ran"));
        }
    }

    private async Task<(ScriptedProvider Provider, List<AgentEvent> Events)> RunAsync(
        ScriptedProvider provider,
        ITool[]? tools = null,
        IToolGuard? guard = null,
        ITurnCompletionGate? gate = null,
        int maxRepairRounds = 3)
    {
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = tools ?? [],
            Layers = new PromptLayers("sys", null, null),
            ToolGuard = guard,
            CompletionGate = gate,
            Options = new AgentOptions { CompletionGateMaxRepairRounds = maxRepairRounds },
        });
        var root = host.CreateRoot("session-verification-core", workspace);
        var events = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "do the task", TestContext.Current.CancellationToken))
        {
            events.Add(value);
        }

        return (provider, events);
    }

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private static ChatMessage Calls(string name) =>
        new(MessageRole.Assistant, [new ToolCallBlock("call-1", name, "{}")]);

    [Fact]
    public async Task Completion_gate_denial_feeds_compact_feedback_back_and_passes_on_a_later_attempt()
    {
        var gate = new ScriptedGate((index, _) => index == 1
            ? TurnCompletionDecision.Deny("Gap demo-1: missing binding")
            : TurnCompletionDecision.Allowed);
        var provider = new ScriptedProvider(index => Says("answer " + index));

        var (_, events) = await RunAsync(provider, gate: gate);

        Assert.Equal(2, provider.Calls);
        Assert.Equal(2, gate.Contexts.Count);
        Assert.Equal(["session-verification-core@" + workspace], gate.BegunSessions);
        Assert.Equal([0, 1], gate.Contexts.Select(static context => context.RepairAttempt));
        var feedback = Assert.Single(
            provider.Requests[1].Messages,
            static message => message.Kind == MessageKind.Synthetic && message.Source == SyntheticSources.Verification);
        Assert.Contains("Gap demo-1: missing binding", feedback.Content.OfType<TextBlock>().Single().Text, StringComparison.Ordinal);
        Assert.Single(events.OfType<AgentTurnCompleted>());
        Assert.Contains(events.OfType<AgentNotice>(), static notice => notice.Text.Contains("repair round 1/3", StringComparison.Ordinal));
        Assert.DoesNotContain(events.OfType<AgentFailed>(), _ => true);
    }

    [Fact]
    public async Task Completion_gate_stops_after_the_configured_repair_round_limit()
    {
        var gate = new ScriptedGate((_, _) => TurnCompletionDecision.Deny("still missing demo-2"));
        var provider = new ScriptedProvider(index => Says("answer " + index));

        var (_, events) = await RunAsync(provider, gate: gate, maxRepairRounds: 2);

        Assert.Equal(3, provider.Calls);
        Assert.Equal([0, 1, 2], gate.Contexts.Select(static context => context.RepairAttempt));
        var finalText = events.OfType<AgentTextDelta>().Last().Text;
        Assert.Contains("Verification gate did not pass after 2 automatic repair rounds", finalText, StringComparison.Ordinal);
        Assert.Contains("still missing demo-2", finalText, StringComparison.Ordinal);
        Assert.Single(events.OfType<AgentTurnCompleted>());
    }

    [Fact]
    public async Task Tool_guard_before_call_denial_prevents_invocation_and_returns_an_error_result()
    {
        var gate = new ScriptedGate((_, _) => TurnCompletionDecision.Allowed);
        var guard = new FixedGuard();
        var tool = new ProbeTool();
        var provider = new ScriptedProvider(index => index == 1 ? Calls("probe") : Says("done"));

        var (_, events) = await RunAsync(provider, [tool], guard, gate);

        Assert.Equal(0, tool.Calls);
        var request = Assert.Single(guard.BeforeCalls);
        Assert.Equal("probe", request.ToolName);
        Assert.Equal(workspace, request.WorkingDirectory);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.True(finished.Result.IsError);
        Assert.Contains("blocked by contract guard", finished.Result.Content, StringComparison.Ordinal);
        Assert.Empty(guard.AfterCalls);
        Assert.Contains(events.OfType<AgentTurnCompleted>(), _ => true);
    }

    [Fact]
    public async Task Tool_guard_after_call_denial_marks_the_executed_result_as_an_error()
    {
        var gate = new ScriptedGate((_, _) => TurnCompletionDecision.Allowed);
        var guard = new FixedGuard(afterDenies: true);
        var tool = new ProbeTool();
        var provider = new ScriptedProvider(index => index == 1 ? Calls("probe") : Says("done"));

        var (_, events) = await RunAsync(provider, [tool], guard, gate);

        Assert.Equal(1, tool.Calls);
        Assert.Single(guard.AfterCalls);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.True(finished.Result.IsError);
        Assert.Contains("probe ran", finished.Result.Content, StringComparison.Ordinal);
        Assert.Contains("post-call drift detected", finished.Result.Content, StringComparison.Ordinal);
    }
}
