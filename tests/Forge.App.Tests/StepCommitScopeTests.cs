// an agent session's finished step commits only the paths its own turns changed.
using Forge.Abstractions;
using Forge.App.Git;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>A commit scope fixed per test; every session resolves to the same scope.</summary>
internal sealed class FixedCommitScopes(SessionCommitScope scope) : ISessionCommitScopeSource
{
    public Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct) => Task.FromResult(scope);
}

public sealed class StepCommitScopeTests : IDisposable
{
    private readonly string repo = TempDirectories.Create("forge-step-commit-");
    private readonly GitCli git = new();

    public StepCommitScopeTests()
    {
        Directory.CreateDirectory(repo);
        Run("init", "-q");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "one");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "one");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
    }

    public void Dispose() => TempDirectories.Delete(repo);

    private void Run(params string[] args)
    {
        var result = git.RunAsync(repo, args, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
    }

    private async Task<string> GitOutputAsync(params string[] args)
    {
        var result = await git.RunAsync(repo, args, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    private static TodoItem Step(string id, string sessionId) => new(
        Id: id,
        SessionId: sessionId,
        Title: "Do the thing",
        Status: TodoStatus.Done,
        Note: null,
        Order: 0,
        UpdatedAt: DateTimeOffset.UtcNow);

    private sealed class FakeTodoStore : ITodoStore
    {
        public event Action<string>? Changed
        {
            add { }
            remove { }
        }

        public List<TodoItem> Items { get; } = [];

        public Dictionary<string, (string? CommitId, string? Error)> Commits { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, List<TodoArtifact>> Artifacts { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<TodoItem>> ListAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([.. Items.Where(item => item.SessionId == sessionId)]);

        public Task<TodoItem> AddAsync(string sessionId, string title, string? note, string? afterId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TodoUpdateOutcome?> UpdateAsync(string id, string? title, TodoStatus? status, string? note, CancellationToken ct) =>
            Task.FromResult<TodoUpdateOutcome?>(null);

        public Task<TodoItem?> SetCommitResultAsync(string id, string? commitId, string? commitError, CancellationToken ct)
        {
            Commits[id] = (commitId, commitError);
            return Task.FromResult<TodoItem?>(Items.FirstOrDefault(item => item.Id == id));
        }

        public Task<TodoItem?> AppendArtifactAsync(string id, TodoArtifact artifact, CancellationToken ct)
        {
            if (!Artifacts.TryGetValue(id, out var artifacts))
            {
                Artifacts[id] = artifacts = [];
            }

            if (!artifacts.Contains(artifact))
            {
                artifacts.Add(artifact);
            }

            return Task.FromResult<TodoItem?>(Items.FirstOrDefault(item => item.Id == id));
        }

        public Task<bool> RemoveAsync(string id, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> MoveAsync(string id, int order, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    public async Task An_own_session_commits_only_its_own_paths()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "theirs");
        var store = new FakeTodoStore { Items = { Step("step-1", "s-own") } };
        var committer = new StepCommitter(git, store, new FixedCommitScopes(SessionCommitScope.Own(repo, ["a.txt"])), () => true);

        var result = await committer.CommitStepAsync(Step("step-1", "s-own"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.Committed, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.CommitId));
        // The commit holds exactly the session's own path; the other file is still uncommitted.
        Assert.Equal("a.txt", await GitOutputAsync("show", "--name-only", "--format=", "HEAD"));
        Assert.Equal("M b.txt", await GitOutputAsync("status", "--porcelain"));
        Assert.Equal(result.CommitId, store.Commits["step-1"].CommitId);
    }

    [Fact]
    public async Task A_file_staged_outside_the_scope_stays_staged_and_out_of_the_commit()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "theirs");
        Run("add", "b.txt");
        var store = new FakeTodoStore { Items = { Step("step-1", "s-own") } };
        var committer = new StepCommitter(git, store, new FixedCommitScopes(SessionCommitScope.Own(repo, ["a.txt"])), () => true);

        var result = await committer.CommitStepAsync(Step("step-1", "s-own"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.Committed, result.Outcome);
        Assert.Equal("a.txt", await GitOutputAsync("show", "--name-only", "--format=", "HEAD"));
        // The user's staged file keeps its staged state instead of being swept into the step's commit.
        Assert.Equal("b.txt", await GitOutputAsync("diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task An_own_session_whose_own_paths_are_clean_reports_no_changes_though_the_worktree_is_dirty()
    {
        File.WriteAllText(Path.Combine(repo, "b.txt"), "theirs");
        var headBefore = await GitOutputAsync("rev-parse", "HEAD");
        var store = new FakeTodoStore { Items = { Step("step-1", "s-own") } };
        var committer = new StepCommitter(git, store, new FixedCommitScopes(SessionCommitScope.Own(repo, ["a.txt"])), () => true);

        var result = await committer.CommitStepAsync(Step("step-1", "s-own"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.NoChanges, result.Outcome);
        Assert.Equal("No uncommitted changes to commit.", result.Message);
        Assert.Equal(headBefore, await GitOutputAsync("rev-parse", "HEAD"));
        Assert.Equal("M b.txt", await GitOutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task A_done_step_asks_for_its_re_review_even_when_the_commit_is_skipped()
    {
        var store = new FakeTodoStore { Items = { Step("step-1", "s-own") } };
        var starter = new RecordingReviewStarter();
        var committer = new StepCommitter(
            git,
            store,
            new FixedCommitScopes(SessionCommitScope.None(SessionCommitScopeSource.ModelChildReason)),
            () => true,
            starter: starter);

        var result = await committer.CommitStepAsync(Step("step-1", "s-own"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.Skipped, result.Outcome);
        Assert.Equal(("s-own", "step-1"), Assert.Single(starter.Calls));
        Assert.False(store.Artifacts.ContainsKey("step-1"));
    }

    [Fact]
    public async Task A_skipped_commit_records_the_changed_paths_as_reviewable_artifacts()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        var store = new FakeTodoStore { Items = { Step("step-1", "s-own") } };
        var committer = new StepCommitter(
            git,
            store,
            new FixedCommitScopes(SessionCommitScope.Own(repo, ["a.txt"])),
            () => false);

        var result = await committer.CommitStepAsync(Step("step-1", "s-own"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.Skipped, result.Outcome);
        Assert.Equal([new TodoArtifact(TodoArtifactKind.Change, "a.txt")], store.Artifacts["step-1"]);
        Assert.True(Step("step-1", "s-own") with { Artifacts = store.Artifacts["step-1"] } is { HasReviewableChange: true });
    }

    [Fact]
    public async Task A_failed_commit_does_not_request_a_re_review()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        File.WriteAllText(Path.Combine(repo, ".git", "MERGE_HEAD"), await GitOutputAsync("rev-parse", "HEAD") + "\n");
        var store = new FakeTodoStore { Items = { Step("step-1", "s-own") } };
        var starter = new RecordingReviewStarter();
        var committer = new StepCommitter(
            git,
            store,
            new FixedCommitScopes(SessionCommitScope.Own(repo, ["a.txt"])),
            () => true,
            starter: starter);

        var result = await committer.CommitStepAsync(Step("step-1", "s-own"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.Failed, result.Outcome);
        Assert.Empty(starter.Calls);
    }

    private sealed class RecordingReviewStarter : IStepReviewStarter
    {
        public List<(string SessionId, string StepId)> Calls { get; } = [];

        public Task<bool> StartAsync(string sessionId, string stepId, CancellationToken ct)
        {
            Calls.Add((sessionId, stepId));
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task A_model_spawned_child_is_skipped_with_the_scope_reason_and_makes_no_commit()
    {
        File.WriteAllText(Path.Combine(repo, "a.txt"), "mine");
        var headBefore = await GitOutputAsync("rev-parse", "HEAD");
        var store = new FakeTodoStore { Items = { Step("step-1", "s-child") } };
        var committer = new StepCommitter(
            git,
            store,
            new FixedCommitScopes(SessionCommitScope.None(SessionCommitScopeSource.ModelChildReason)),
            () => true);

        var result = await committer.CommitStepAsync(Step("step-1", "s-child"), TestContext.Current.CancellationToken);

        Assert.Equal(StepCommitOutcome.Skipped, result.Outcome);
        Assert.Equal(SessionCommitScopeSource.ModelChildReason, result.Message);
        Assert.Null(result.CommitId);
        Assert.Equal(headBefore, await GitOutputAsync("rev-parse", "HEAD"));
        Assert.Equal("M a.txt", await GitOutputAsync("status", "--porcelain"));
    }
}
