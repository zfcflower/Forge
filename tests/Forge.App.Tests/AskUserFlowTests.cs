using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Approval;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The ThinkRail-aligned ask_user_question flow: a composer reply supersedes the waiting card as a deferred acknowledgement,
/// a decline (the remote reply path's Deny) is a declined answered outcome, a Submit accepted before Stop wins, and the
/// loop keeps one ask per assistant response and ends the turn on the deferred acknowledgement.
/// </summary>
public sealed class AskUserFlowTests
{
    private static UserQuestionRequest Request() =>
        new("session", null, "main",
        [
            new UserQuestion("Scope", "Which files?", [new UserQuestionOption("A", "alpha"), new UserQuestionOption("B", "beta")]),
        ]);

    [Fact]
    public async Task Superseding_the_waiting_card_returns_deferred_and_removes_it()
    {
        var queue = new ApprovalQueue(new InlineDispatcher());
        using var handler = new SessionQuestionHandler(queue, new SessionInfo("session", ".", "Title", DateTimeOffset.UnixEpoch));
        var asked = handler.AskAsync(Request(), CancellationToken.None).AsTask();
        Assert.Single(queue.Questions);

        Assert.Equal(1, handler.SupersedeOnUiThread());
        var response = await asked;

        Assert.Equal(UserQuestionOutcome.Deferred, response.Outcome);
        Assert.Empty(response.Answers);
        Assert.Empty(queue.Questions);
    }

    [Fact]
    public async Task A_declined_card_is_a_declined_answered_outcome_not_a_stopped_run()
    {
        var queue = new ApprovalQueue(new InlineDispatcher());
        using var handler = new SessionQuestionHandler(queue, new SessionInfo("session", ".", "Title", DateTimeOffset.UnixEpoch));
        var asked = handler.AskAsync(Request(), TestContext.Current.CancellationToken).AsTask();
        var card = Assert.Single(queue.Questions);

        // The remote reply path declines a pending question by withdrawing it with Deny.
        await queue.WithdrawAsync(card, new ApprovalCardOutcome(ApprovalCardDecision.Deny));
        var response = await asked;

        Assert.Equal(UserQuestionOutcome.Answered, response.Outcome);
        Assert.True(response.Cancelled);
        Assert.Empty(response.Answers);
        Assert.Empty(queue.Questions);
    }

    [Fact]
    public async Task A_submit_accepted_before_stop_wins_over_the_stop()
    {
        var queue = new ApprovalQueue(new InlineDispatcher());
        using var handler = new SessionQuestionHandler(queue, new SessionInfo("session", ".", "Title", DateTimeOffset.UnixEpoch));
        using var cancellation = new CancellationTokenSource();
        var asked = handler.AskAsync(Request(), cancellation.Token).AsTask();
        var card = Assert.Single(queue.Questions);

        card.Questions[0].Options[0].IsSelected = true;
        Assert.True(card.AttemptSubmit());
        cancellation.Cancel();
        var response = await asked;

        Assert.Equal(UserQuestionOutcome.Answered, response.Outcome);
        var answer = Assert.Single(response.Answers);
        Assert.Equal(UserQuestionAnswerKind.Option, answer.Kind);
        Assert.Equal("A", answer.Answer);
        Assert.Empty(queue.Questions);
    }

    [Fact]
    public async Task The_loop_drops_sibling_calls_and_ends_the_turn_on_the_deferred_ack()
    {
        var workspace = TempDirectories.Create("forge-ask-flow-");
        try
        {
            var provider = new AskProvider();
            var sibling = new ProbeTool();
            var questions = new DeferredQuestionHandler();
            using var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => provider,
                Tools = [sibling],
                Layers = new PromptLayers("sys", null, null),
                QuestionHandler = questions,
            });
            var root = host.CreateRoot("session-ask-flow", workspace);
            var events = new List<AgentEvent>();
            await foreach (var value in host.RunAsync(root, "ask me", TestContext.Current.CancellationToken))
            {
                events.Add(value);
            }

            Assert.Equal(1, provider.Calls);
            Assert.Equal(1, questions.Calls);
            Assert.Equal(0, sibling.Calls);
            var started = Assert.Single(events.OfType<AgentToolStarted>());
            Assert.Equal(AskUserTool.Name, started.Call.Name);
            var finished = Assert.Single(events.OfType<AgentToolFinished>());
            Assert.Equal(AskUserTool.ChatText, finished.Result.Content);
            Assert.True(finished.Result.TerminateTurn);
            Assert.Single(events.OfType<AgentTurnCompleted>());
            Assert.Empty(events.OfType<AgentFailed>());
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    // 回合被 ask_user_question 的 deferred 结果终止（execution.Log.Terminate）时，回合尾的预计算仍要执行
    [Fact]
    public async Task A_terminating_ask_user_turn_still_arms_the_turn_end_precompute()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = TempDirectories.Create("forge-ask-compaction-");
        try
        {
            await using var store = new SqliteSessionStore(workspace);
            var row = await store.CreateSessionAsync(workspace, "ask compaction", ct);
            var provider = new AskingUsageProvider();
            using var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => provider,
                Tools = [],
                Layers = new PromptLayers("sys", null, null),
                Store = store,
                QuestionHandler = new DeferredQuestionHandler(),
                Options = new AgentOptions
                {
                    DefaultModel = new ModelSettings("model"),
                    Compaction = new CompactionPolicy
                    {
                        Auto = true,
                        Background = true,
                        KeepTokens = 15_000,
                        ContextWindow = static _ => 100_000,
                    },
                },
            });
            var root = await host.ResumeRootAsync(row.Id, workspace, ct);

            var events = new List<AgentEvent>();
            await foreach (var value in host.RunAsync(root, "ask me", ct))
            {
                events.Add(value);
            }

            Assert.Single(events.OfType<AgentTurnCompleted>());
            var summary = host.BackgroundSummaryTask(row.Id);
            Assert.NotNull(summary);
            await summary!.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(2, provider.Calls);
        }
        finally
        {
            TempDirectories.Delete(workspace);
        }
    }

    private sealed class AskingUsageProvider : IChatProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public string Id => "scripted-ask-compaction";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            if (Interlocked.Increment(ref calls) == 1)
            {
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant,
                    [
                        new TextBlock("asking"),
                        new ToolCallBlock("q1", AskUserTool.Name, """{"questions":[{"header":"Scope","question":"Which?","options":[{"label":"A","description":"alpha"}]}]}"""),
                    ]),
                    new TokenUsage(84_800, 100),
                    StopReason.ToolUse);
                yield break;
            }

            var summary = request.Messages.Count > 0
                          && request.Messages[^1].Content.OfType<TextBlock>().Any(block =>
                              block.Text.StartsWith("You MUST summarize the conversation above", StringComparison.Ordinal));
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(summary ? "## Objective\n- summary" : "unexpected")]),
                summary ? new TokenUsage(20, 2) : TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class InlineDispatcher : IApprovalDispatcher
    {
        public bool CheckAccess() => true;

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());

        public void Post(Action action) => action();
    }

    private sealed class DeferredQuestionHandler : IUserQuestionHandler
    {
        public int Calls { get; private set; }

        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(UserQuestionResponse.Deferred);
        }
    }

    private sealed class ProbeTool : ITool
    {
        public int Calls { get; private set; }

        public ToolDefinition Definition { get; } = new("probe", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Calls++;
            return ValueTask.FromResult(new ToolResult("probe"));
        }
    }

    private sealed class AskProvider : IChatProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            if (Interlocked.Increment(ref calls) == 1)
            {
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant,
                    [
                        new TextBlock("asking"),
                        new ToolCallBlock("q1", AskUserTool.Name, """{"questions":[{"header":"Scope","question":"Which?","options":[{"label":"A","description":"alpha"}]}]}"""),
                        new ToolCallBlock("s1", "probe", "{}"),
                    ]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
                yield break;
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("unexpected second request")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
