using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The stored-position reports of the loop: <see cref="AgentToolStarted.MessageSeq"/> names the assistant message that
/// carries the call, <see cref="AgentAssistantPersisted"/> reports each persisted assistant message with its non-empty
/// reasoning block count, and <see cref="AgentToolPersisted"/> reports each call's persisted tool message. The transcript
/// binds rows by these seqs (forge-core-loop「落库回告」/ forge-app-sessions「抽屉里的工具详情」).
/// </summary>
public sealed class AgentPersistedEventsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-persisted-events-");

    public void Dispose() => TempDirectories.Delete(directory);

    [Fact]
    public async Task Persisted_reports_name_the_exact_stored_messages_and_each_call()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var rootRow = await store.CreateSessionAsync(directory, "Root", CancellationToken.None);

        var provider = new ScriptedProvider();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new EchoTool()],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        var root = host.CreateRoot(rootRow.Id, rootRow.WorkspacePath);

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(rootRow.Id, 1, null, CancellationToken.None))
        {
            messages.Add(stored);
        }

        // user, assistant (thinking + call), tool result, assistant (final answer).
        Assert.Equal(4, messages.Count);
        var callMessage = messages[1];
        var toolMessage = messages[2];
        var finalMessage = messages[3];

        var started = Assert.Single(events.OfType<AgentToolStarted>());
        Assert.Equal(callMessage.Seq, started.MessageSeq);
        Assert.Contains(callMessage.Message.Content, static block => block is ToolCallBlock { Id: "c1" });

        var assistants = events.OfType<AgentAssistantPersisted>().ToList();
        Assert.Equal(2, assistants.Count);
        Assert.Equal((callMessage.Seq, 1), (assistants[0].Seq, assistants[0].ThinkingBlocks));
        Assert.Equal((finalMessage.Seq, 0), (assistants[1].Seq, assistants[1].ThinkingBlocks));

        var persisted = Assert.Single(events.OfType<AgentToolPersisted>());
        Assert.Equal(("c1", toolMessage.Seq), (persisted.CallId, persisted.Seq));
        Assert.Contains(toolMessage.Message.Content, static block => block is ToolResultBlock { CallId: "c1" });
    }

    private sealed class EchoTool : ITool
    {
        public ToolDefinition Definition { get; } = new("echo", "echo", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    private sealed class ScriptedProvider : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                yield return new ThinkingDelta("why\n\nnow");
                yield return new MessageCompleted(
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ThinkingBlock("why\n\nnow"), new ToolCallBlock("c1", "echo", """{"x":1}""")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
            }
            else
            {
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
            }
        }
    }
}
