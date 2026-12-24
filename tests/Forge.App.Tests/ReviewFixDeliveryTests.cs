using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class ReviewFixDeliveryTests : IDisposable
{
    private const string Session = "s1";
    private const string Workspace = "wd";
    private readonly string root = TempDirectories.Create("forge-review-fix-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task A_delivered_fix_package_marks_findings_sent_records_the_round_and_suppresses_the_generic_report()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-ok"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        const string sha = "1111111111111111111111111111111111111111";
        await todos.SetCommitResultAsync(step.Id, sha, null, ct);
        using var reviews = new ReviewStore(Path.Combine(root, "reviews-ok"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var endpoint = new FakeEndpoint(accept: true);
        var stepStore = new SignalStepStore();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = BuildHost(todos, seam, seam, seam, endpoint, stepStore, completed, reply, AutoFix: true, rounds: 3);

        var started = await host.StartReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"path\":\"src/A.cs\",\"startLine\":1,\"body\":\"still wrong\"}]}\n```");
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(ReviewVerdict.RequestChanges, notice.Verdict);
        var comment = Assert.Single(await reviews.QueryAsync(new ReviewQuery { SessionId = Session, Limit = 100 }, ct));
        Assert.Equal(ReviewCommentStatus.Sent, comment.Status);
        Assert.Equal(ReviewAuthor.Reviewer, comment.Author);
        Assert.Equal(new ReviewFindingOrigin(step.Id, sha, Session), comment.Origin);

        var message = Assert.IsType<ChatMessage>(Assert.Single(endpoint.Delivered));
        var text = string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));
        Assert.StartsWith("verdict: request changes", text, StringComparison.Ordinal);
        Assert.Contains($"[#{comment.Id}]", text, StringComparison.Ordinal);
        Assert.Contains("review_comment_resolve", text, StringComparison.Ordinal);
        Assert.Contains("todo_update", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<background-result", text, StringComparison.Ordinal);

        // The optimistic round stands as a delivered fix round.
        var saved = await stepStore.FirstSaved.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, saved.Rounds);
        Assert.Equal(ReviewVerdict.RequestChanges, saved.Record.Verdict);
    }

    [Fact]
    public async Task A_failed_fix_delivery_rolls_findings_back_to_draft_and_marks_the_round_terminal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-fail"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct);
        using var reviews = new ReviewStore(Path.Combine(root, "reviews-fail"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var endpoint = new FakeEndpoint(accept: false);
        var stepStore = new SignalStepStore();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = BuildHost(todos, seam, seam, seam, endpoint, stepStore, completed, reply, AutoFix: true, rounds: 3);

        var started = await host.StartReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"path\":\"src/A.cs\",\"startLine\":1,\"body\":\"still wrong\"}]}\n```");
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(ReviewCompletionStatus.Failed, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("could not be delivered", notice.Detail, StringComparison.Ordinal);
        Assert.Empty(endpoint.Delivered);
        var comment = Assert.Single(await reviews.QueryAsync(new ReviewQuery { SessionId = Session, Limit = 100 }, ct));
        Assert.Equal(ReviewCommentStatus.Draft, comment.Status);
        Assert.Null(comment.SentAt);
        var saved = await stepStore.SecondSaved.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(StepReviewLedger.TerminalRounds, saved.Rounds);
    }

    [Fact]
    public async Task Failing_to_record_findings_cancels_the_review_without_a_round_or_fix_package()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-writer-fail"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct);
        using var reviews = new ReviewStore(Path.Combine(root, "reviews-writer-fail"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var endpoint = new FakeEndpoint(accept: true);
        var stepStore = new SignalStepStore();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = BuildHost(
            todos,
            new FailingFindingWriter("disk full"),
            seam,
            seam,
            endpoint,
            stepStore,
            completed,
            reply,
            AutoFix: true,
            rounds: 3);

        var started = await host.StartReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"path\":\"src/A.cs\",\"startLine\":1,\"body\":\"still wrong\"}]}\n```");
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(ReviewCompletionStatus.Failed, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("disk full", notice.Detail, StringComparison.Ordinal);
        Assert.Empty(endpoint.Delivered);
        Assert.Equal(0, stepStore.SaveCount);
        Assert.False(await host.StartAutoRereviewAsync(Session, Workspace, step.Id, ct));
    }

    [Fact]
    public async Task A_button_review_that_errors_does_not_wake_the_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-error"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct);
        using var reviews = new ReviewStore(Path.Combine(root, "reviews-error"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var endpoint = new FakeEndpoint(accept: true);
        var stepStore = new SignalStepStore();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = BuildHost(todos, seam, seam, seam, endpoint, stepStore, completed, reply, AutoFix: true, rounds: 3);

        var started = await host.StartReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        reply.SetException(new InvalidOperationException("provider down"));
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(ReviewCompletionStatus.Failed, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("provider down", notice.Detail, StringComparison.Ordinal);
        Assert.Empty(endpoint.Delivered);
        Assert.Equal(0, stepStore.SaveCount);
    }

    [Fact]
    public async Task A_button_review_that_is_stopped_does_not_wake_the_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(root, "todos-stopped"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct);
        using var reviews = new ReviewStore(Path.Combine(root, "reviews-stopped"));
        var seam = new ReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var endpoint = new FakeEndpoint(accept: true);
        var stepStore = new SignalStepStore();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = BuildHost(todos, seam, seam, seam, endpoint, stepStore, completed, reply, AutoFix: true, rounds: 3);

        var started = await host.StartReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        var reviewer = Assert.Single(host.SubAgents.Instances);
        Assert.Equal(SubAgentControlResult.Accepted, host.SubAgents.Stop(reviewer.Id, "not needed any more"));
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(ReviewCompletionStatus.Stopped, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("not needed any more", notice.Detail, StringComparison.Ordinal);
        Assert.Empty(endpoint.Delivered);
        Assert.Equal(0, stepStore.SaveCount);
    }

    private static AgentHost BuildHost(
        ITodoStore todos,
        IReviewFindingWriter findingWriter,
        IReviewFindings? findings,
        IReviewGuideWriter? guideWriter,
        FakeEndpoint endpoint,
        IStepReviewStore stepStore,
        TaskCompletionSource<ReviewCompletion> completed,
        TaskCompletionSource<string> reply,
        bool AutoFix,
        int rounds)
    {
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = static _ => throw new InvalidOperationException("no model is asked here"),
            Todos = todos,
            Tools = [],
            Agents = [new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))],
            Layers = new PromptLayers("sys", null, null),
            Composer = new PromptComposer(),
            Reviews = new SingleFileChangeSets(),
            ReviewFix = () => new ReviewFixPolicy(AutoFix, rounds),
            ReviewFindingWriter = findingWriter,
            ReviewFindings = findings,
            ReviewGuideWriter = guideWriter,
            StepReviewStore = stepStore,
            SessionMessages = () => endpoint,
            ReviewCompleted = notice => completed.TrySetResult(notice),
            Options = new AgentOptions { MaxSubAgentDepth = 2 },
        });
        host.SubAgents.Runner = async (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(ct).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return host;
    }

    private sealed class FailingFindingWriter(string message) : IReviewFindingWriter
    {
        public Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<Forge.Core.Tools.NewReviewFinding> findings,
            string? reviewedSha,
            bool sent,
            CancellationToken ct) =>
            throw new InvalidOperationException(message);

        public Task RestoreDraftsAsync(IReadOnlyList<long> commentIds, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class SignalStepStore : IStepReviewStore
    {
        private readonly Lock gate = new();
        private int saves;

        public TaskCompletionSource<StepReviewEntry> FirstSaved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<StepReviewEntry> SecondSaved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int SaveCount
        {
            get
            {
                lock (gate)
                {
                    return saves;
                }
            }
        }

        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StepReviewEntry>>([]);

        public Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct)
        {
            lock (gate)
            {
                saves++;
                if (saves == 1)
                {
                    FirstSaved.TrySetResult(entry);
                }
                else if (saves == 2)
                {
                    SecondSaved.TrySetResult(entry);
                }
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeEndpoint(bool accept) : ISessionMessageEndpoint
    {
        public List<ChatMessage> Delivered { get; } = [];

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            if (accept)
            {
                lock (Delivered)
                {
                    Delivered.Add(message);
                }
            }

            return Task.FromResult(accept);
        }
    }

    private sealed class SingleFileChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = [new ReviewChangedFile("src/A.cs", "modified", false)],
                DiffText = "diff --git a/src/A.cs b/src/A.cs\n+changed\n",
            }));
    }
}
