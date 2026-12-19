using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// When a dispatch's reply reaches the agent that dispatched it (the timing rule in「投递时机」): a report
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

    [Fact]
    public async Task A_synthetic_background_receipt_folded_into_a_running_turn_is_stored_with_its_kind_and_source()
    {
        const string receipt = "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\">hi</background-result>";
        var (provider, root, events) = await RunAsync(
            index => index == 1 ? CallsTool("probe") : Says("done"),
            answered => index =>
            {
                if (index == 1)
                {
                    answered.Interject(ChatMessage.Synthetic(receipt, description: "echo hi", source: SyntheticSources.Shell));
                }
            },
            new ProbeTool());

        var stored = Assert.Single(root.History, static message => message.Kind == MessageKind.Synthetic);
        Assert.Equal(MessageKind.Synthetic, stored.Kind);
        Assert.Equal("shell", stored.Source);
        Assert.Equal("echo hi", stored.Description);
        Assert.Contains(receipt, stored.Content.OfType<TextBlock>().Single().Text, StringComparison.Ordinal);
        Assert.Equal(2, provider.Calls);
        Assert.Contains(provider.Requests[1].Messages, static message => message.Kind == MessageKind.Synthetic && message.Source == "shell");
        var interjected = Assert.Single(events.OfType<AgentInterjected>());
        Assert.Equal(MessageKind.Synthetic, interjected.Kind);
        Assert.Equal("shell", interjected.Source);
        Assert.Equal("echo hi", interjected.Description);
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
        Assert.Single(root.SnapshotHistory(), static message => message.Message.Role == MessageRole.User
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

    [Fact]
    public async Task Interjections_are_put_back_when_the_boundary_store_write_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = TempDirectories.Sessions(workspace);
        var failing = new FailingAppendStore(store, static message =>
            message.Content.OfType<TextBlock>().Any(static block => block.Text == "worker report"));
        var row = await store.CreateSessionAsync(workspace, "interjection rollback", ct);
        var probe = new ProbeTool();
        ScriptedProvider? provider = null;
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider!,
            Tools = [probe],
            Layers = new PromptLayers("sys", null, null),
            Store = failing,
            Options = new AgentOptions(),
        });
        var root = await host.ResumeRootAsync(row.Id, workspace, ct);
        provider = new ScriptedProvider(
            index => index == 1 ? CallsTool("probe") : Says("done"),
            index =>
            {
                if (index == 1)
                {
                    root.Interject(ChatMessage.Synthetic("worker report", description: "Worker", source: "subagent"));
                }
            });
        var events = new List<AgentEvent>();
        await foreach (var value in host.RunAsync(root, "get it done", ct))
        {
            events.Add(value);
        }

        Assert.Equal(1, provider.Calls);
        Assert.Single(probe.Answered);
        Assert.Contains(events.OfType<AgentFailed>(), static failed => failed.Error == "disk full");
        Assert.Empty(events.OfType<AgentInterjected>());
        Assert.DoesNotContain(root.SnapshotHistory(), static message => message.Message.Kind == MessageKind.Synthetic);
        var returned = Assert.Single(root.TakeInterjections());
        Assert.Equal("worker report", returned.Text);
        Assert.Equal(MessageKind.Synthetic, returned.Kind);
        Assert.Equal("subagent", returned.Source);
        Assert.Equal("Worker", returned.Description);
    }

    /// <summary>Forwards to a real store but refuses one message's append, so the boundary failure path is exercised.</summary>
    private sealed class FailingAppendStore(ISessionStore inner, Func<ChatMessage, bool> shouldFail) : ISessionStore
    {
        public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct) =>
            inner.CreateSessionAsync(workspacePath, title, ct);

        public Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct) =>
            inner.GetSessionAsync(sessionId, ct);

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct) =>
            inner.ListSessionsAsync(workspacePath, ct);

        public Task<long> AppendAsync(
            string sessionId,
            ChatMessage message,
            TokenUsage? usage,
            CancellationToken ct,
            string? modelKey = null,
            int injectedTokens = 0) =>
            shouldFail(message)
                ? Task.FromException<long>(new IOException("disk full"))
                : inner.AppendAsync(sessionId, message, usage, ct, modelKey, injectedTokens);

        public IAsyncEnumerable<StoredMessage> ReadAsync(string sessionId, long fromSeq, long? toSeq, CancellationToken ct) =>
            inner.ReadAsync(sessionId, fromSeq, toSeq, ct);

        public Task<long> LastSeqAsync(string sessionId, CancellationToken ct) => inner.LastSeqAsync(sessionId, ct);

        public Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct) =>
            inner.AppendCompactionAsync(sessionId, record, ct);

        public Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct) =>
            inner.UpdateCompactionAsync(record, ct);

        public Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct) =>
            inner.GetCompactionsAsync(sessionId, ct);
    }
}
