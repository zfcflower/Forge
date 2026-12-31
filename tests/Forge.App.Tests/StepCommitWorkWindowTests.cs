using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The per-step work window of the Forge step committer, aligned with ThinkRail's baseline/delta flow: only a step's own
/// delta is committed, pre-existing dirty paths and shared windows force a path-list fallback instead of a commit, and
/// commits that landed inside an exclusive window are adopted by the step.
/// </summary>
public sealed class StepCommitWorkWindowTests
{
    [Fact]
    public async Task A_step_commits_only_its_delta_and_leaves_other_files_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var step = await f.AddStepAsync("Implement change", f.Session.Id, ct);
        await f.StartAsync(step, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "changed a\n", ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "new.txt"), "new\n", ct);

        var (_, result) = await f.DoneAsync(step, ct);

        Assert.Equal(StepCommitOutcome.Committed, result.Outcome);
        Assert.NotNull(result.CommitId);
        Assert.False(result.ChangePathsAttached);
        var stored = await f.GetAsync(step.Id, ct);
        Assert.Equal(result.CommitId, stored.CommitId);
        Assert.Contains(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit && artifact.Value == result.CommitId);
        Assert.DoesNotContain(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Change);
        var committed = (await f.GitTextAsync(ct, "show", "--name-only", "--format=", result.CommitId!))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["a.txt", "new.txt"], committed);
        Assert.Equal(string.Empty, await f.GitTextAsync(ct, "status", "--porcelain"));
    }

    [Fact]
    public async Task A_baseline_dirty_path_that_is_still_dirty_blocks_the_commit_and_attaches_the_delta_as_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "b.txt"), "user work\n", ct);
        var headBefore = await f.GitTextAsync(ct, "rev-parse", "HEAD");
        var step = await f.AddStepAsync("Implement change", f.Session.Id, ct);
        await f.StartAsync(step, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "step work\n", ct);

        var (_, result) = await f.DoneAsync(step, ct);

        Assert.Equal(StepCommitOutcome.NoChanges, result.Outcome);
        Assert.True(result.ChangePathsAttached);
        Assert.Equal([step.Id], result.PathFallbackStepIds);
        Assert.Null(result.CommitId);
        var stored = await f.GetAsync(step.Id, ct);
        Assert.Null(stored.CommitId);
        var changes = (stored.Artifacts ?? [])
            .Where(static artifact => artifact.Kind == TodoArtifactKind.Change)
            .Select(static artifact => artifact.Value)
            .ToArray();
        Assert.Equal(["a.txt"], changes);
        Assert.DoesNotContain(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit);
        Assert.Equal(headBefore, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        Assert.Equal(" M a.txt\n M b.txt", await f.GitRawAsync(ct, "status", "--porcelain"));
    }

    [Fact]
    public async Task Two_sessions_sharing_a_worktree_mark_each_other_shared_and_neither_commits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var first = await f.AddStepAsync("First step", f.Session.Id, ct);
        await f.StartAsync(first, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "first step work\n", ct);

        var secondSession = await f.Sessions.CreateAsync(new SessionCreate(f.Repo, "other") { WorktreePath = f.Repo }, ct);
        var second = await f.AddStepAsync("Second step", secondSession.Id, ct);
        await f.StartAsync(second, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "b.txt"), "second step work\n", ct);
        var headBefore = await f.GitTextAsync(ct, "rev-parse", "HEAD");

        var (_, result) = await f.DoneAsync(first, ct);

        Assert.Equal(StepCommitOutcome.NoChanges, result.Outcome);
        Assert.True(result.ChangePathsAttached);
        Assert.Null(result.CommitId);
        Assert.Equal(headBefore, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        var stored = await f.GetAsync(first.Id, ct);
        var changes = (stored.Artifacts ?? [])
            .Where(static artifact => artifact.Kind == TodoArtifactKind.Change)
            .Select(static artifact => artifact.Value)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["a.txt", "b.txt"], changes);
        Assert.DoesNotContain(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit);
    }

    [Fact]
    public async Task A_commit_made_inside_an_exclusive_window_is_adopted_by_the_step()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var step = await f.AddStepAsync("Implement change", f.Session.Id, ct);
        await f.StartAsync(step, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "worker commit\n", ct);
        await f.GitTextAsync(ct, "add", "--", "a.txt");
        await f.GitTextAsync(ct, "commit", "-q", "-m", "worker commit");
        var workerCommit = await f.GitTextAsync(ct, "rev-parse", "HEAD");

        var (_, result) = await f.DoneAsync(step, ct);

        Assert.Equal(StepCommitOutcome.Committed, result.Outcome);
        Assert.Equal(workerCommit, result.CommitId);
        Assert.False(result.ChangePathsAttached);
        Assert.Equal(workerCommit, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        var stored = await f.GetAsync(step.Id, ct);
        Assert.Equal(workerCommit, stored.CommitId);
        Assert.Contains(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit && artifact.Value == workerCommit);
    }

    [Fact]
    public async Task A_shared_window_does_not_adopt_commits_made_inside_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var first = await f.AddStepAsync("First step", f.Session.Id, ct);
        await f.StartAsync(first, ct);
        var secondSession = await f.Sessions.CreateAsync(new SessionCreate(f.Repo, "other") { WorktreePath = f.Repo }, ct);
        var second = await f.AddStepAsync("Second step", secondSession.Id, ct);
        await f.StartAsync(second, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "worker commit\n", ct);
        await f.GitTextAsync(ct, "add", "--", "a.txt");
        await f.GitTextAsync(ct, "commit", "-q", "-m", "worker commit");
        var workerCommit = await f.GitTextAsync(ct, "rev-parse", "HEAD");

        var (_, result) = await f.DoneAsync(first, ct);

        Assert.Equal(StepCommitOutcome.NoChanges, result.Outcome);
        Assert.Null(result.CommitId);
        Assert.Equal(workerCommit, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        var stored = await f.GetAsync(first.Id, ct);
        Assert.Null(stored.CommitId);
        Assert.DoesNotContain(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit);
    }

    [Fact]
    public async Task A_fix_revision_with_a_path_list_fallback_keeps_the_earlier_commit_and_attaches_the_new_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var step = await f.AddStepAsync("Implement change", f.Session.Id, ct);
        await f.StartAsync(step, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "first revision\n", ct);
        var (_, firstResult) = await f.DoneAsync(step, ct);
        Assert.Equal(StepCommitOutcome.Committed, firstResult.Outcome);
        var firstCommit = firstResult.CommitId!;
        Assert.Equal(firstCommit, (await f.GetAsync(step.Id, ct)).CommitId);

        // The user's dirty work is present when the fix revision starts and stays dirty at its done, so the fix cannot
        // commit safely and falls back to its changed paths instead.
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "b.txt"), "user work\n", ct);
        var reopened = (await f.Todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, ct))!.Item;
        await f.Committer.StepStartedAsync(reopened, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "fix revision\n", ct);
        var fixDone = (await f.Todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, ct))!.Item;

        var result = await f.Committer.CommitStepAsync(fixDone, ct);

        Assert.Equal(StepCommitOutcome.NoChanges, result.Outcome);
        Assert.True(result.ChangePathsAttached);
        Assert.Null(result.CommitId);
        Assert.Equal(firstCommit, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        var stored = await f.GetAsync(step.Id, ct);
        Assert.Null(stored.CommitId);
        Assert.Contains(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit && artifact.Value == firstCommit);
        Assert.Contains(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Change && artifact.Value == "a.txt");
        Assert.Equal(" M a.txt\n M b.txt", await f.GitRawAsync(ct, "status", "--porcelain"));
    }

    [Fact]
    public async Task A_done_step_with_a_surviving_window_is_reconciled_on_the_next_done_update()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var step = await f.AddStepAsync("Implement change", f.Session.Id, ct);
        await f.StartAsync(step, ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "interrupted step work\n", ct);
        // Simulates the process stopping after the todo status was stored done but before the commit reconcile ran.
        Assert.Equal(
            TodoStatus.Done,
            (await f.Todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, ct))!.Item.Status);
        var tool = new TodoUpdateTool(f.Todos, f.Committer);

        var result = await tool.InvokeAsync(
            new ToolCall("c", TodoUpdateTool.Name, $$"""{"id":"{{step.Id}}","status":"done"}"""),
            new ToolContext(f.Session.Id, f.Repo),
            ct);

        Assert.False(result.IsError, result.Content);
        var stored = await f.GetAsync(step.Id, ct);
        Assert.NotNull(stored.CommitId);
        Assert.Equal(stored.CommitId, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        Assert.Contains(stored.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.Commit && artifact.Value == stored.CommitId);
    }

    [Fact]
    public async Task Reconcile_captures_a_missing_window_for_an_in_progress_step()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        var active = await f.AddStepAsync("Active step", f.Session.Id, ct);
        // Simulates a step that became in_progress without its window ever being captured.
        Assert.Equal(
            TodoStatus.InProgress,
            (await f.Todos.UpdateAsync(active.Id, null, TodoStatus.InProgress, null, ct))!.Item.Status);
        var doneStep = await f.AddStepAsync("Done step", f.Session.Id, ct);
        var done = (await f.Todos.UpdateAsync(doneStep.Id, null, TodoStatus.Done, null, ct))!.Item;

        await f.Committer.CommitStepAsync(done, ct);

        var file = new ForgeStepWorkWindowStore(f.WindowDirectory).Read(f.Session.Id, f.Repo);
        Assert.True(file.Items.ContainsKey(active.Id));
        Assert.False(file.Items.ContainsKey(doneStep.Id));
    }

    [Fact]
    public async Task A_step_finished_without_a_work_window_never_commits_and_attaches_no_artifacts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Fixture.CreateAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(f.Repo, "a.txt"), "unattributed\n", ct);
        var headBefore = await f.GitTextAsync(ct, "rev-parse", "HEAD");
        var step = await f.AddStepAsync("Implement change", f.Session.Id, ct);
        var done = (await f.Todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, ct))!.Item;

        var result = await f.Committer.CommitStepAsync(done, ct);

        Assert.Equal(StepCommitOutcome.NoChanges, result.Outcome);
        Assert.Null(result.CommitId);
        Assert.Equal(headBefore, await f.GitTextAsync(ct, "rev-parse", "HEAD"));
        var stored = await f.GetAsync(step.Id, ct);
        Assert.Null(stored.CommitId);
        Assert.Null(stored.Artifacts);
        Assert.Equal(" M a.txt", await f.GitRawAsync(ct, "status", "--porcelain"));
    }

    [Fact]
    public async Task Moving_the_working_directory_within_a_worktree_keeps_open_step_windows()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempDirectories.Create("forge-step-cd-");
        try
        {
            var data = Path.Combine(root, "data");
            var workspace = Path.Combine(root, "ws");
            var general = Path.Combine(root, "general");
            var repo = Path.Combine(workspace, "repo");
            var sub = Path.Combine(repo, "sub");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(repo);
            Directory.CreateDirectory(sub);
            Directory.CreateDirectory(general);
            var paths = new ForgeAppPaths(data, Path.Combine(data, "settings.json"), workspace, general);
            var windows = new ForgeStepWorkWindowStore(Path.Combine(data, "step-windows"));
            using (var backend = new ForgeBackendService(paths))
            {
                var (ok, project, message) = await backend.AddProjectAsync(repo, "repo", ct);
                Assert.True(ok, message);
                var session = await backend.CreateSessionAsync(project!, "session", ct);
                windows.Write(session.Id, repo, new Dictionary<string, StepWorkWindow>
                {
                    ["step-1"] = new([], null, false),
                });

                var resolved = await backend.MoveSessionWorkingDirectoryAsync(session, "sub", ct);

                Assert.Equal(sub, resolved);
                Assert.True(windows.Read(session.Id, repo).Items.ContainsKey("step-1"));
            }
        }
        finally
        {
            TempDirectories.Delete(root);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string root, GitCli git)
        {
            Root = root;
            Repo = Path.Combine(root, "repo");
            Git = git;
            WindowDirectory = Path.Combine(root, "windows");
        }

        public string Root { get; }

        public string Repo { get; }

        public string WindowDirectory { get; }

        public GitCli Git { get; }

        public SqliteSessionStore Sessions { get; private set; } = null!;

        public SqliteTodoStore Todos { get; private set; } = null!;

        public ForgeStepCommitter Committer { get; private set; } = null!;

        public SessionInfo Session { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(CancellationToken ct)
        {
            var root = TempDirectories.Create("forge-step-window-");
            var fixture = new Fixture(root, new GitCli());
            Directory.CreateDirectory(fixture.Repo);
            await fixture.GitTextAsync(ct, "init", "-q", "-b", "main");
            await fixture.GitTextAsync(ct, "config", "user.email", "t@t");
            await fixture.GitTextAsync(ct, "config", "user.name", "t");
            await fixture.GitTextAsync(ct, "config", "commit.gpgsign", "false");
            await File.WriteAllTextAsync(Path.Combine(fixture.Repo, "a.txt"), "seed a\n", ct);
            await File.WriteAllTextAsync(Path.Combine(fixture.Repo, "b.txt"), "seed b\n", ct);
            await fixture.GitTextAsync(ct, "add", "-A");
            await fixture.GitTextAsync(ct, "commit", "-q", "-m", "seed");

            var sessions = new SqliteSessionStore(root);
            var todos = new SqliteTodoStore(root);
            fixture.Sessions = sessions;
            fixture.Todos = todos;
            fixture.Committer = new ForgeStepCommitter(
                fixture.Git,
                todos,
                sessions,
                new FakeTurnCheckpointStore(),
                static () => true,
                fixture.WindowDirectory);
            fixture.Session = await sessions.CreateAsync(new SessionCreate(fixture.Repo, "root") { WorktreePath = fixture.Repo }, ct);
            return fixture;
        }

        public async Task<TodoItem> AddStepAsync(string title, string sessionId, CancellationToken ct)
        {
            var group = await Todos.FindOrCreateGroupAsync(sessionId, "Plan", ct);
            return await Todos.AddAsync(new TodoAddRequest(sessionId, title, GroupId: group.Id), ct);
        }

        public async Task<TodoItem> StartAsync(TodoItem step, CancellationToken ct)
        {
            var started = (await Todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, null, ct))!.Item;
            await Committer.StepStartedAsync(started, ct);
            return started;
        }

        public async Task<(TodoItem Done, StepCommitResult Result)> DoneAsync(TodoItem step, CancellationToken ct)
        {
            var done = (await Todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, ct))!.Item;
            var result = await Committer.CommitStepAsync(done, ct);
            return (done, result);
        }

        public async Task<TodoItem> GetAsync(string id, CancellationToken ct) =>
            Assert.Single(await Todos.ListAsync(Session.Id, ct), item => item.Id == id);

        public async Task<string> GitTextAsync(CancellationToken ct, params string[] args)
        {
            var result = await Git.RunAsync(Repo, args, ct);
            Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
            return result.StandardOutput.Trim();
        }

        public async Task<string> GitRawAsync(CancellationToken ct, params string[] args)
        {
            var result = await Git.RunAsync(Repo, args, ct);
            Assert.True(result.Success, $"git {string.Join(' ', args)} failed: {result.StandardError}");
            return result.StandardOutput.Replace("\r\n", "\n").TrimEnd('\n');
        }

        public async ValueTask DisposeAsync()
        {
            await Todos.DisposeAsync();
            await Sessions.DisposeAsync();
            TempDirectories.Delete(Root);
        }
    }
}
