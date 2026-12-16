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

        /// <summary>Every request the loop sent, so a test can read what the model was handed.</summary>
        public List<ChatRequest> Requests { get; } = [];

        /// <summary>The turn note one request carried, or empty: the provider's own view of the instruction.</summary>
        public string NoteOf(int index) =>
            string.Join(
                Environment.NewLine,
                Requests[index].Messages
                    .SelectMany(static message => message.Content.OfType<Forge.Abstractions.TextBlock>())
                    .Select(static block => block.Text)
                    .Where(static text => text.Contains("<forge-instruction>", StringComparison.Ordinal)));

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            Requests.Add(request);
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

    /// <summary>Asks for the same delivery twice with the arguments spelled differently - key order and whitespace - then answers.</summary>
    private sealed class RespelledCallProvider : IChatProvider
    {
        private int requests;

        public string Id => "scripted-respelled-call";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            yield return Interlocked.Increment(ref requests) == 1
                ? new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "repeat_tool", """{"target":"Agent session"}""")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse)
                : new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "repeat_tool", """{ "target" : "Agent session" }""")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
        }
    }

    /// <summary>A repeatable tool whose "same meaning" ignores the argument text's spelling, like the delivery tool's own key.</summary>
    private sealed class MeaningKeyTool : ITool, ITurnRepeatableTool
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public ToolDefinition Definition { get; } = new("repeat_tool", "Counts its calls.", """{"type":"object"}""");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public string RepeatKey(ToolCall call) => call.ArgumentsJson.Replace(" ", string.Empty, StringComparison.Ordinal);

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(new ToolResult("已投递 #7（未完成，你现在没有结果）"));
        }
    }

    [Fact]
    public async Task A_repeat_is_the_same_meaning_even_when_the_model_respells_the_arguments()
    {
        var tool = new MeaningKeyTool();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new RespelledCallProvider(),
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
        });
        var root = host.CreateRoot("session-respelled-call", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        // `{"target":"Agent session"}` and `{ "target" : "Agent session" }` are one delivery: the loop keys the repeat on the
        // tool's own meaning key, so a model that re-emits the same intent reformatted cannot deliver the same message twice.
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task The_turn_note_rides_every_request_of_its_turn_and_leaves_only_at_the_end()
    {
        var tool = new CountingTool();
        var provider = new SameCallProvider();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
        });
        var root = host.CreateRoot("session-note-once", Directory.GetCurrentDirectory());
        root.TurnNote = "deliver the user's words to the target";

        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        // The note names every target with the user's own words, so it has to keep riding the turn: one successful delivery is
        // not the other targets done - clearing it here made a multi-target mention silently drop everything after the first.
        // What stops the repeats is the same-argument dedupe below, not a disappearing instruction; the note sits after the
        // cache breakpoint and is byte-identical across the turn, so keeping it costs its own tokens and no prefix.
        Assert.Equal(1, tool.Calls);
        for (var request = 0; request < provider.Requests.Count; request++)
        {
            Assert.Contains("deliver the user's words", provider.NoteOf(request), StringComparison.Ordinal);
        }

        // The loop still owns the note's lifetime: the end of the turn takes it, so the next turn cannot inherit it.
        Assert.Null(root.TurnNote);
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
        Assert.Contains("[--- same call repeated in this turn: it was not run again", finished[1].Result.Content, StringComparison.Ordinal);
    }
}
