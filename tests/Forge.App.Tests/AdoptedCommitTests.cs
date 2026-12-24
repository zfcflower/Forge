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

public sealed class AdoptedCommitTests : IDisposable
{
    private const string Session = "s-adopt";
    private readonly string root = TempDirectories.Create("forge-adopt-commits-");
    private readonly GitCli git = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    private string Repo => Path.Combine(root, "repo");

    private async Task GitAsync(CancellationToken ct, params string[] args)
    {
        var result = await git.RunAsync(Repo, args, ct);
        Assert.True(result.Success, $"git {string.Join(' ', args)}: {result.StandardError}");
    }

    private async Task InitRepoAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Repo);
        await GitAsync(ct, "init", "-q", "-b", "main");
        await GitAsync(ct, "config", "user.email", "t@t");
        await GitAsync(ct, "config", "user.name", "t");
        await GitAsync(ct, "config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(Repo, "README.md"), "# repo\n", ct);
        await GitAsync(ct, "add", "-A");
        await GitAsync(ct, "commit", "-q", "-m", "init");
        await GitAsync(ct, "checkout", "-q", "-b", "feature");
    }

    private async Task<string> CommitAsync(string name, string body, string subject, CancellationToken ct)
    {
        await File.WriteAllTextAsync(Path.Combine(Repo, name), body, ct);
        await GitAsync(ct, "add", "-A");
        await GitAsync(ct, "commit", "-q", "-m", subject);
        var head = await git.RevParseAsync(Repo, "HEAD", ct);
        Assert.NotNull(head);
        return head!;
    }

    [Fact]
    public async Task Unowned_branch_commits_are_listed_and_resolve_to_a_reviewable_synthetic_step()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);
        var loose = await CommitAsync("loose.ts", "export const loose = 1;\n", "feat: loose work", ct);
        var owned = await CommitAsync("owned.ts", "export const owned = 1;\n", "feat: owned work", ct);

        await using var todos = new SqliteTodoStore(Path.Combine(root, "todos"));
        var step = await todos.AddAsync(Session, "Owned step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, owned, null, ct);

        var source = new AdoptedCommitSource(git, todos);
        var adopted = await source.ListAsync(Session, Repo, ct);
        var commit = Assert.Single(adopted);
        Assert.Equal(loose, commit.Sha);
        Assert.Equal("feat: loose work", commit.Subject);
        Assert.Null(await source.FindAsync(Session, Repo, owned, ct));
        Assert.Equal(loose, (await source.FindAsync(Session, Repo, loose, ct))!.Sha);

        var scheduler = new SubAgentScheduler(
            new AgentCatalog(BuiltInAgents.All),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        var runner = new ReviewRunner(
            scheduler,
            new PassingChangeSets(),
            todos,
            adoptedCommits: source);
        var found = await runner.FindStepAsync(Session, AdoptedCommitItem.IdPrefix + loose, Repo, ct);
        Assert.NotNull(found);
        Assert.Equal(AdoptedCommitItem.IdPrefix + loose, found!.Id);
        Assert.Equal("feat: loose work", found.Title);
        Assert.Equal(loose, found.CommitId);
        Assert.Equal(TodoStatus.Done, found.Status);
        Assert.Equal([loose], found.AllCommitIds());
    }

    [Fact]
    public async Task An_adopted_commit_review_runs_through_the_starter_and_records_its_verdict_in_the_ledger()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);
        var loose = await CommitAsync("loose.ts", "export const loose = 1;\n", "feat: loose work", ct);

        await using var todos = new SqliteTodoStore(Path.Combine(root, "todos-review"));
        var source = new AdoptedCommitSource(git, todos);
        var requests = new List<ReviewChangeSetRequest>();
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new StepReviewLedger();
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(BuiltInAgents.All),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            const string reply = "```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```";
            instance.Add(ChatMessage.Assistant(reply), 2);
            await Task.CompletedTask.ConfigureAwait(false);
            return new AgentRunResult(reply, TokenUsage.Empty, StopReason.EndTurn);
        };
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets(requests),
            todos,
            ledger: ledger,
            reviewCompleted: notice => completed.TrySetResult(notice),
            adoptedCommits: source);
        var starter = new ReviewStarter(runner, scheduler);
        var id = AdoptedCommitItem.IdPrefix + loose;

        var started = await starter.StartStepReviewAsync(Session, Repo, id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(id, notice.StepId);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, id)?.Verdict);
        var adoptedRequest = Assert.Single(requests);
        Assert.Equal([loose], Assert.IsType<ReviewScope.CommitSet>(adoptedRequest.Scope).Revisions);
    }

    [Fact]
    public void Adopted_commit_fix_package_does_not_tell_the_worker_to_reopen_a_plan_step()
    {
        var sha = new string('a', 40);
        var step = AdoptedCommitItem.Create(Session, new AdoptedCommit(sha, "feat: loose", DateTimeOffset.UtcNow));
        var report = new ReviewReport(
            ReviewVerdict.RequestChanges,
            [new ReviewFinding("src/A.cs", 1, null, ReviewFindingSeverity.Major, "wrong")],
            ReviewGuide.Empty);
        var changeSet = new ReviewChangeSet
        {
            WorkingDirectory = Repo,
            HeadCommit = sha,
            Commits = [new ReviewCommit(sha, "feat: loose")],
            Files = [new ReviewChangedFile("src/A.cs", "modified", false)],
            DiffText = "diff",
        };

        var text = ReviewFixPackageText.Build(step, changeSet, report, null);

        Assert.StartsWith("verdict: request changes", text, StringComparison.Ordinal);
        Assert.Contains("Review of commit aaaaaaaaaaaa", text, StringComparison.Ordinal);
        Assert.Contains("belongs to no plan step", text, StringComparison.Ordinal);
        Assert.DoesNotContain("todo_update", text, StringComparison.Ordinal);
        Assert.Contains("belongs to no plan step", ReviewRunner.StepBrief(step, null).Intent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Review_all_queues_a_branch_commit_no_step_owns_and_records_its_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);
        var loose = await CommitAsync("loose.ts", "export const loose = 1;\n", "feat: loose work", ct);
        await using var todos = new SqliteTodoStore(Path.Combine(root, "todos-review-all"));
        var source = new AdoptedCommitSource(git, todos);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new StepReviewLedger();
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(BuiltInAgents.All),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            const string reply = "```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```";
            instance.Add(ChatMessage.Assistant(reply), 2);
            await Task.CompletedTask.ConfigureAwait(false);
            return new AgentRunResult(reply, TokenUsage.Empty, StopReason.EndTurn);
        };
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets([]),
            todos,
            ledger: ledger,
            reviewCompleted: notice => completed.TrySetResult(notice),
            adoptedCommits: source);
        var starter = new ReviewStarter(runner, scheduler);
        var id = AdoptedCommitItem.IdPrefix + loose;

        var started = await starter.StartReviewAllAsync(Session, Repo, ct);

        Assert.Equal(ReviewStartStatus.Started, started.Status);
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(id, notice.StepId);
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, id)?.Verdict);
    }

    [Fact]
    public async Task Review_steps_resolves_an_adopted_commit_id_to_its_commit_set()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);
        var loose = await CommitAsync("loose.ts", "export const loose = 1;\n", "feat: loose work", ct);
        await using var todos = new SqliteTodoStore(Path.Combine(root, "todos-review-steps"));
        var source = new AdoptedCommitSource(git, todos);
        var requests = new List<ReviewChangeSetRequest>();
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(BuiltInAgents.All),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            const string reply = "```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```";
            instance.Add(ChatMessage.Assistant(reply), 2);
            return Task.FromResult(new AgentRunResult(reply, TokenUsage.Empty, StopReason.EndTurn));
        };
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var runner = new ReviewRunner(scheduler, new RecordingChangeSets(requests), todos, adoptedCommits: source);
        var id = AdoptedCommitItem.IdPrefix + loose;

        var run = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, Repo), "main", NoOpAgentEventSink.Instance, "Review the loose commit", new ReviewScope.StepSet([id])),
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        var request = Assert.Single(requests);
        Assert.Equal([loose], Assert.IsType<ReviewScope.CommitSet>(request.Scope).Revisions);
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Completed, delivery.Status);
        Assert.Contains(loose[..7], delivery.Report, StringComparison.Ordinal);
    }

    private sealed class RecordingChangeSets(List<ReviewChangeSetRequest> requests) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            lock (requests)
            {
                requests.Add(request);
            }

            var commit = request.Scope switch
            {
                ReviewScope.Commit single => single.Revision,
                ReviewScope.CommitSet set when set.Revisions.Count > 0 => set.Revisions[^1],
                _ => "head",
            };
            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                HeadCommit = commit,
                Scope = request.Scope,
                Files = [new ReviewChangedFile("loose.ts", "added", false)],
                DiffText = "diff --git a/loose.ts b/loose.ts\n+export const loose = 1;\n",
            }));
        }
    }

    private sealed class PassingChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Failed("not used"));
    }
}
