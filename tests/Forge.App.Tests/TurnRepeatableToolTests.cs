using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// One instruction can arrive on every request of a turn - the mention directive does - so a model that already answered it
/// may send the same call again on the next request. For a tool that starts work elsewhere that repeat is a second
/// execution, not a retry: a single <c>@</c> mention must not deliver seven times. A tool that declares the repeat as one call
/// is answered from the first result, and the second answer says nothing ran.
/// </summary>
public sealed class TurnRepeatableToolTests
{
    /// <summary>Counts its own invocations and answers with the number a dispatch would carry.</summary>
    private sealed class CountingTool : ITool, ITurnRepeatableTool
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public ToolDefinition Definition { get; } = new("repeat_tool", "Counts its calls.", """{"type":"object"}""");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new ToolResult("已投递 #7（未完成，你现在没有结果）"));
        }
    }

    /// <summary>Asks for the same call twice, in two requests of one turn, then answers.</summary>
    private sealed class SameCallProvider : IChatProvider
    {
        private int requests;

        public string Id => "scripted-same-call";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            var request_number = Interlocked.Increment(ref requests);
            yield return request_number switch
            {
                1 => new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "repeat_tool", """{"target":"Agent session"}""")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse),
                2 => new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "repeat_tool", """{"target":"Agent session"}""")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse),
                _ => new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn),
            };
        }
    }

    [Fact]
    public async Task A_repeated_call_in_the_same_turn_is_answered_without_running_again()
    {
        var tool = new CountingTool();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new SameCallProvider(),
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
        });
        var root = host.CreateRoot("session-repeat", Directory.GetCurrentDirectory());

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        // One execution, two rows: the transcript still shows every call the model made.
        Assert.Equal(1, tool.Calls);
        var finished = events.OfType<AgentToolFinished>().Where(evt => evt.Call.Name == "repeat_tool").ToArray();
        Assert.Equal(2, finished.Length);
        Assert.Equal("已投递 #7（未完成，你现在没有结果）", finished[0].Result.Content);
        Assert.StartsWith("已投递 #7（未完成，你现在没有结果）", finished[1].Result.Content, StringComparison.Ordinal);
        Assert.Contains("没有再次执行", finished[1].Result.Content, StringComparison.Ordinal);
    }
}
