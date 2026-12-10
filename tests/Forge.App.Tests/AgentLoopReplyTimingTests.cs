using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// When a dispatch's reply reaches the agent that dispatched it (forge-core-loop/R13, the timing rule in「投递时机」): a report
/// or receipt folded into a running turn is read at the next tool-batch boundary, and a turn that would end without one reads
/// its inbox once more and answers in the same turn instead of closing over a message nobody saw. Driven through the real loop
/// with a scripted provider, so what is asserted is which requests the model made and what they carried.
/// </summary>
public sealed class AgentLoopReplyTimingTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-reply-timing-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>Answers like a read-only probe and records what the turn's receipt guard said at each call.</summary>
    private sealed class ProbeTool : ITool
    {
        public List<string> Answered { get; } = [];

        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Answered.Add(context.AnsweredSessionIds is { } ids ? string.Join(",", ids) : string.Empty);
            return ValueTask.FromResult(new ToolResult("probe ok"));
        }
    }

    /// <summary>
    /// Answers request <c>n</c> with what the script builds, after running the hook the case uses to drop a message into the
    /// run's own inbox at exactly that moment - during a tool batch, or while the final answer streams.
    /// </summary>
    private sealed class ScriptedProvider(Func<int, ChatMessage> script, Action<int> onRequest) : IChatProvider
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
            onRequest(index);
            var message = script(index);
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.ToolUse);
        }
    }

    private static ChatMessage CallsTool(string name) =>
        new(MessageRole.Assistant, [new ToolCallBlock("call-1", name, "{}")]);

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private async Task<(ScriptedProvider Provider, AgentInstance Root, List<AgentEvent> Events)> RunAsync(
        Func<int, ChatMessage> script,
        Func<AgentInstance, Action<int>> onRequest,
        params ITool[] tools)
    {
        // The hook is built from the root, so the provider is filled in after the host has one: the first request is only asked
        // for inside the run below, so nothing here races it.
        ScriptedProvider? provider = null;
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider!,
            Tools = tools,
            Layers = new PromptLayers("sys", null, null),
            Options = new AgentOptions(),
        });
        var root = host.CreateRoot("session-reply-timing", workspace);
        provider = new ScriptedProvider(script, onRequest(root));

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "get it done"))
        {
            events.Add(evt);
        }

        return (provider, root, events);
    }

    /// <summary>Every user message the request carries after the model's own last answer, joined into one list of texts.</summary>
    private static string[] UserTextsAfterLastAnswer(ChatRequest request)
    {
        var messages = request.Messages;
        var answered = 0;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index].Role == MessageRole.Assistant)
            {
                answered = index + 1;
                break;
            }
        }

        return [.. messages.Skip(answered)
            .Where(static message => message.Role == MessageRole.User)
            .Select(static message => string.Join(
                "\n",
                message.Content.OfType<TextBlock>().Select(static block => block.Text)))];
    }

    [Fact]
    public async Task A_report_dropped_during_a_tool_batch_is_read_before_the_next_request()
    {
        var probe = new ProbeTool();
        var (provider, root, _) = await RunAsync(
            index => index == 1 ? CallsTool("probe") : Says("done"),
            answered => index =>
            {
                if (index == 1)
                {
                    answered.Interject("worker finished: 3 files changed");
                }
            },
            probe);

        // The batch ran, then the boundary handed the report over: the model's next request carries it as a user message.
        Assert.Equal(2, provider.Calls);
        Assert.Single(probe.Answered);
        Assert.Contains("worker finished: 3 files changed", UserTextsAfterLastAnswer(provider.Requests[1]));
        Assert.Single(root.Messages, static message => message.Message.Role == MessageRole.User
            && message.Message.Content.OfType<TextBlock>().Any(static block => block.Text == "worker finished: 3 files changed"));
    }

    [Fact]
    public async Task A_report_dropped_while_the_final_answer_streams_keeps_the_turn_running_and_is_answered_in_it()
    {
        var (provider, root, events) = await RunAsync(
            _ => Says("I am still waiting for the worker."),
            answered => index =>
            {
                if (index == 1)
                {
                    // This request is the turn's final answer - it calls nothing - so the report lands exactly when the turn
                    // would close on a line that has just become untrue. The fallback read is the only thing that catches it.
                    answered.Interject("worker finished: 3 files changed");
                }
            });

        // The answer could not see the report, so the turn read its inbox again and answered in one more round.
        Assert.Equal(2, provider.Calls);
        Assert.DoesNotContain("worker finished: 3 files changed", UserTextsAfterLastAnswer(provider.Requests[0]));
        Assert.Contains("worker finished: 3 files changed", UserTextsAfterLastAnswer(provider.Requests[1]));
        Assert.Single(events.OfType<AgentInterjected>());
        // One turn, one settle: the extra round belongs to it, it is not a second turn.
        Assert.Single(events.OfType<AgentTurnCompleted>());
    }

    [Fact]
    public async Task A_receipt_taken_in_the_turn_is_recorded_for_the_rest_of_it()
    {
        var probe = new ProbeTool();
        var (provider, _, _) = await RunAsync(
            index => index <= 2 ? CallsTool("probe") : Says("done"),
            answered => index =>
            {
                if (index == 1)
                {
                    answered.InterjectReply("session reply: the review is done", "session-reviewer");
                }
            },
            probe);

        // The first batch ran before the receipt was handed over, so it knows nothing yet; the second one is told which session
        // this turn has already answered, which is what the delivery tool refuses to send straight back to.
        Assert.Equal(["", "session-reviewer"], probe.Answered);
        Assert.Contains("session reply: the review is done", UserTextsAfterLastAnswer(provider.Requests[1]));
    }
}
