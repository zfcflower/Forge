using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A receipt is a task for the session that sent the delivery: it arrives long after the call returned, so it opens its own
/// turn whose text is the receipt itself - never a preview, never a footnote in somebody else's turn. The one thing such a
/// turn must not do is deliver again (A delivers, B answers, A's receipt turn delivers, and nobody is watching that loop).
/// </summary>
public sealed class ReceiptTurnTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-receipt-turn-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private static string Receipt() =>
        SessionReplies.Build(
            dispatchId: "7",
            fromSession: "Agent会话",
            status: SessionReplyStatus.Completed,
            reason: null,
            taskLabel: "看一下 build 日志里那个 CS1061，改完回我",
            changedFiles: 2,
            addedLines: 18,
            removedLines: 4,
            report: "已补上，构建通过。");

    /// <summary>A tool that does nothing, named so the registry's own filter is what the test observes.</summary>
    private sealed class NamedTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "test tool", """{"type":"object"}""");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    /// <summary>Records every request (its tool names) and answers each turn at once.</summary>
    private sealed class RecordingProvider : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Requests => requests;

        public string Id => "scripted-receipt";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            requests.Add(request);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    /// <summary>Keeps the begin rows, so the turn's task text can be read exactly as the projection will render it.</summary>
    private sealed class BeginOnlyLedger : ITurnLedgerStore
    {
        private long next;

        public List<TurnLedgerBegin> Begins { get; } = [];

        public Task<long> BeginAsync(TurnLedgerBegin begin, CancellationToken ct)
        {
            Begins.Add(begin);
            return Task.FromResult(Interlocked.Increment(ref next));
        }

        public Task CompleteAsync(TurnLedgerCompletion completion, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<TurnLedgerEntry>> ListLiveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerEntry>>([]);

        public Task<IReadOnlyList<TurnLedgerEntry>> ListRangeAsync(string sessionId, long fromTurn, long? toTurn, int maxTurns, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerEntry>>([]);

        public Task<TurnLedgerEntry?> GetAsync(string sessionId, long turnSequence, CancellationToken ct) =>
            Task.FromResult<TurnLedgerEntry?>(null);

        public Task<TurnLedgerPage> ListPageAsync(string sessionId, long beforeTurnSequence, int maxTurns, CancellationToken ct) =>
            Task.FromResult(new TurnLedgerPage([], false, 0));

        public Task MarkFoldedAsync(string sessionId, long throughTurn, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<TurnLedgerHit>> SearchAsync(string sessionId, string query, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerHit>>([]);

        public Task<IReadOnlyList<TurnRange>> ListRangesAsync(string sessionId, long fromSeq, long toSeq, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnRange>>([]);
    }

    [Fact]
    public async Task A_receipt_is_the_turns_task_verbatim_and_that_turn_cannot_deliver()
    {
        var provider = new RecordingProvider();
        var ledger = new BeginOnlyLedger();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new NamedTool(SessionReplies.ToolName), new NamedTool("read")],
            Layers = new PromptLayers("sys", null, null),
            Store = null,
            TurnLedger = ledger,
        });
        var root = host.CreateRoot("session-receipt-turn", workspace);
        var receipt = Receipt();
        root.ReceiptTurn = true;

        await foreach (var _ in host.RunAsync(root, receipt, TestContext.Current.CancellationToken))
        {
        }

        // The receipt is the task, whole: the projection renders a task verbatim and never cuts it.
        var begin = Assert.Single(ledger.Begins);
        Assert.Equal(receipt, begin.TaskText);

        // …and that turn still declares the delivery tool - dropping it would rewrite the tools block, and with it the whole
        // cached prefix, twice per exchange. The refusal is the tool's own (see A_receipt_turn_declares_the_tool_and_refuses_its_call
        // in SessionMessagingTests), so the receipt cannot start another round of deliveries.
        var names = provider.Requests[0].Tools.Select(static tool => tool.Name).ToArray();
        Assert.Contains("read", names);
        Assert.Contains(SessionReplies.ToolName, names);

        // The mark is turn-scoped: the next turn holds the tool again.
        Assert.False(root.ReceiptTurn);
        await foreach (var _ in host.RunAsync(root, "next", TestContext.Current.CancellationToken))
        {
        }

        Assert.Contains(SessionReplies.ToolName, provider.Requests[1].Tools.Select(static tool => tool.Name));
    }

    [Fact]
    public void A_receipt_message_carries_its_flag_into_the_prompt_the_queue_runs()
    {
        // The receipt is marked where it arrives (the seam) and the mark has to survive the queue: it is what tells the turn it
        // starts that it answers, and no longer read off the text (a sub-agent report and a user message can start the same way).
        var chip = new QueuedMessageViewModel(
            new ComposerPrompt("receipt text", []) { Receipt = true },
            isInterjection: false,
            static _ => { });

        Assert.True(chip.Receipt);
        Assert.True(chip.Prompt.Receipt);
        Assert.Equal("receipt text", chip.Prompt.Text);
    }

    /// <summary>A receipt is drawn as what it is in the conversation: the turn's user message, verbatim.</summary>
    [Fact]
    public void A_receipt_is_drawn_as_the_user_message_it_is()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        var receipt = Receipt();

        var receiptRow = transcript.AddUserMessage(receipt, DateTimeOffset.UnixEpoch);
        var userRow = transcript.AddUserMessage("look at the build log", DateTimeOffset.UnixEpoch);

        Assert.IsType<UserMessageViewModel>(receiptRow);
        Assert.Equal(receipt, receiptRow.Text);
        Assert.IsType<UserMessageViewModel>(userRow);
    }
}
