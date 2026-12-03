using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The disposal path of the <see cref="AgentHost"/> chain: the host owns the loop's approval gate, and disposing it
/// must not fault a turn that is still unwinding. An ask already inside the gate finishes (its handler answers, or a
/// released handler has already denied it) and hands the gate over as it leaves; an ask that arrives afterwards is
/// denied outright, exactly what a released session's approval handler answers with. These tests pin both sides of
/// that contract on the real loop, because the failure they guard against is an <c>ObjectDisposedException</c> that
/// only shows up while a background turn is draining.
/// </summary>
public sealed class AgentHostDisposeTests : IDisposable
{
    private static readonly string Directory = TempDirectories.Create("forge-host-dispose-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        TempDirectories.Delete(Directory);
    }

    /// <summary>A write-shaped tool: the call asks as soon as its path argument leaves the workspace.</summary>
    private sealed class WritingTool : ITool
    {
        public int Calls { get; private set; }

        public ToolDefinition Definition { get; } = new("probe_write", "write", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new ToolResult("written"));
        }
    }

    /// <summary>Answers the first request with one tool call and every later one with a sentence, the way a provider does.</summary>
    private sealed class OneCallProvider : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref calls);
            yield return new MessageCompleted(
                index == 1
                    ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "probe_write", """{"path":"../outside.txt"}""")])
                    : new ChatMessage(MessageRole.Assistant, [new Forge.Abstractions.TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.ToolUse);
        }
    }

    /// <summary>
    /// Holds the first approval ask inside the gate until <see cref="Answer"/> releases it, and answers a task that
    /// completes once the ask is there - which is what makes "the gate is held right now" an exact state instead of a
    /// guess. Every later ask is denied without waiting.
    /// </summary>
    private sealed class GatedHandler : IApprovalHandler
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ApprovalDecision> gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requests;

        public int Requests => Volatile.Read(ref requests);

        public Task Entered => entered.Task;

        public void Answer(ApprovalDecision decision) => gate.TrySetResult(decision);

        public async ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            var index = Interlocked.Increment(ref requests);
            if (index == 1)
            {
                entered.TrySetResult();
                return await gate.Task.WaitAsync(ct).ConfigureAwait(false) == ApprovalDecision.Allow
                    ? ApprovalDecision.Allow
                    : ApprovalDecision.Deny;
            }

            return ApprovalDecision.Deny;
        }
    }

    private static AgentHost BuildHost(ITool tool, IApprovalHandler handler) => new(new AgentHostOptions
    {
        Providers = _ => new OneCallProvider(),
        Tools = [tool],
        Layers = new PromptLayers("sys", null, null),
        ApprovalHandler = handler,
    });

    private static async Task<List<AgentEvent>> CollectAsync(IAsyncEnumerable<AgentEvent> stream)
    {
        var events = new List<AgentEvent>();
        await foreach (var value in stream)
        {
            events.Add(value);
        }

        return events;
    }

    [Fact]
    public async Task An_ask_inside_the_gate_when_the_host_is_disposed_under_it_finishes_and_the_turn_completes()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tool = new WritingTool();
        var handler = new GatedHandler();
        var host = BuildHost(tool, handler);
        try
        {
            var root = host.CreateRoot("session-dispose-held", Directory);
            var run = Task.Run(
                () => CollectAsync(host.RunAsync(root, "go", TestContext.Current.CancellationToken)),
                TestContext.Current.CancellationToken);

            // The ask is inside the gate right now: the disposal must not take the semaphore out from under it.
            await handler.Entered.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            host.Dispose();
            // Idempotent: a second call has nothing left to do, and it must not throw either.
            host.Dispose();

            // The ask was already admitted, so its own answer decides it - the denial, not a disposed primitive.
            handler.Answer(ApprovalDecision.Deny);
            var events = await run.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Empty(events.OfType<AgentFailed>());
            Assert.Equal(1, handler.Requests);
            Assert.Equal(0, tool.Calls);
            Assert.Single(events.OfType<AgentApprovalDenied>());
        }
        finally
        {
            host.Dispose();
        }
    }

    [Fact]
    public async Task An_ask_after_the_disposal_is_denied_without_the_handler_and_the_turn_still_completes()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tool = new WritingTool();
        var handler = new GatedHandler();
        var host = BuildHost(tool, handler);
        host.Dispose();
        var root = host.CreateRoot("session-dispose-first", Directory);

        var events = await CollectAsync(host.RunAsync(root, "go", TestContext.Current.CancellationToken));

        // Nobody will answer a card any more, so the loop denies the call itself - the same denial a released
        // session's approval handler gives - and the turn runs on instead of faulting on a disposed semaphore.
        Assert.Empty(events.OfType<AgentFailed>());
        Assert.Equal(0, handler.Requests);
        Assert.Equal(0, tool.Calls);
        Assert.Single(events.OfType<AgentApprovalDenied>());
    }
}
