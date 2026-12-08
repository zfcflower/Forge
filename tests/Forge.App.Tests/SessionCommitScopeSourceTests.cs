// forge-core-sessions/R3: root sessions isolate their own turn paths from pre-existing worktree WIP,
// and uncommitted step re-reviews read a true tree-to-tree incremental diff.
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Git;
using Forge.App.Lifecycle;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class SessionCommitScopeSourceTests : IDisposable
{
    private readonly string dir = TempDirectories.Create("forge-session-scope-");
    private readonly string repo;
    private readonly GitCli git = new();

    public SessionCommitScopeSourceTests()
    {
        repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repo);
        Run("init", "-q", "-b", "main");
        Run("config", "user.email", "t@t");
        Run("config", "user.name", "t");
        Run("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a1\n");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "b1\n");
        File.WriteAllText(Path.Combine(repo, "c.txt"), "c1\nline2\n");
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "wip-base\n");
        Run("add", "-A");
        Run("commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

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

    [Fact]
    public async Task Root_session_isolates_turn_paths_across_scope_probe_review_and_step_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(
            new SessionCreate(repo, "Root") { WorktreePath = repo },
            ct);

        // Pre-existing dirty WIP in the worktree before Turn 1 starts.
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "user-wip-1\n");

        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);
        await checkpointService.BeginAsync(root.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a2\n");

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var duringTurnScope = await scopes.ResolveAsync(root.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, duringTurnScope.Kind);
        Assert.Equal(["a.txt"], duringTurnScope.Paths);

        await checkpointService.CompleteAsync(root.Id, 1, repo, ct);
        var scope = await scopes.ResolveAsync(root.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, scope.Kind);
        Assert.Equal(["a.txt"], scope.Paths);

        // Step-gate fingerprint stays stable even if pre-existing WIP changes or is stashed outside the turn.
        var probe = new GitStepChangeProbe(git, scopes);
        var beforeWipEdit = await probe.ProbeAsync(root.Id, repo, ct);
        Assert.Equal(StepChangeState.Dirty, beforeWipEdit.State);
        Assert.False(string.IsNullOrEmpty(beforeWipEdit.Tree));

        File.WriteAllText(Path.Combine(repo, "wip.txt"), "user-wip-2\n");
        var afterWipEdit = await probe.ProbeAsync(root.Id, repo, ct);
        Assert.Equal(StepChangeState.Dirty, afterWipEdit.State);
        Assert.Equal(beforeWipEdit.Tree, afterWipEdit.Tree);

        // Review change set excludes unrelated WIP.
        var changeSetResult = await new ReviewChangeSetSource(git, scopes).BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, SessionId = root.Id, Base = "HEAD" },
            ct);
        Assert.False(changeSetResult.IsError, changeSetResult.Error);
        var reviewedFile = Assert.Single(changeSetResult.ChangeSet!.Files);
        Assert.Equal("a.txt", reviewedFile.Path);

        // Step commit commits only a.txt and leaves wip.txt dirty in the worktree.
        await using var todoStore = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todoStore.AddAsync(new TodoAddRequest(root.Id, "Change a"), ct);
        var committer = new StepCommitter(git, todoStore, scopes, () => true);
        var commitResult = await committer.CommitStepAsync(step with { Status = TodoStatus.Done }, ct);

        Assert.Equal(StepCommitOutcome.Committed, commitResult.Outcome);
        Assert.Equal("a.txt", await GitOutputAsync("show", "--name-only", "--format=", "HEAD"));
        Assert.Equal("M wip.txt", await GitOutputAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Tree_delta_review_diffs_only_new_edits_and_compares_newly_touched_tracked_files_against_head()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(
            new SessionCreate(repo, "Root") { WorktreePath = repo },
            ct);

        // Pre-existing dirty WIP untouched by any turn.
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "user-wip\n");

        // Round 1 touches a.txt and b.txt.
        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);
        await checkpointService.BeginAsync(root.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a1\nround1\n");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "b1\nround1\n");
        await checkpointService.CompleteAsync(root.Id, 1, repo, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var probe = new GitStepChangeProbe(git, scopes);
        var round1Tree = (await probe.ProbeAsync(root.Id, repo, ct)).Tree!;

        // Round 2 edits a.txt again, edits previously untouched tracked c.txt, and adds untracked new.txt.
        // b.txt stays at its Round 1 contents.
        await checkpointService.BeginAsync(root.Id, 2, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a1\nround1\nround2\n");
        File.WriteAllText(Path.Combine(repo, "c.txt"), "c1\nline2\nc-round2\n");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "brand-new\n");

        var round2Tree = (await probe.ProbeAsync(root.Id, repo, ct)).Tree!;
        var deltaResult = await new ReviewChangeSetSource(git, scopes).BuildAsync(
            new ReviewChangeSetRequest
            {
                WorkingDirectory = repo,
                SessionId = root.Id,
                FromTree = round1Tree,
                ToTree = round2Tree,
            },
            ct);

        Assert.False(deltaResult.IsError, deltaResult.Error);
        var changeSet = deltaResult.ChangeSet!;
        Assert.True(changeSet.TreeDelta);

        var byPath = changeSet.Files.ToDictionary(static f => f.Path, static f => f.Status, StringComparer.Ordinal);
        Assert.Equal(["a.txt", "c.txt", "new.txt"], byPath.Keys.OrderBy(static k => k, StringComparer.Ordinal));
        Assert.Equal("modified", byPath["a.txt"]);
        Assert.Equal("modified", byPath["c.txt"]);
        Assert.Equal("added", byPath["new.txt"]);

        Assert.Contains("+round2", changeSet.DiffText, StringComparison.Ordinal);
        Assert.DoesNotContain("+round1", changeSet.DiffText, StringComparison.Ordinal);
        Assert.Contains("+c-round2", changeSet.DiffText, StringComparison.Ordinal);
        Assert.DoesNotContain("+c1", changeSet.DiffText, StringComparison.Ordinal);
        Assert.DoesNotContain("b.txt", changeSet.DiffText, StringComparison.Ordinal);
        Assert.DoesNotContain("wip.txt", changeSet.DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Model_spawned_child_still_resolves_to_none_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(
            new SessionCreate(repo, "Root") { WorktreePath = repo },
            ct);
        var modelChild = await sessions.CreateAsync(
            new SessionCreate(repo, "Scout")
            {
                WorktreePath = repo,
                ParentSessionId = root.Id,
                ChildDriver = null,
            },
            ct);

        var scope = await new SessionCommitScopeSource(sessions, checkpoints, git).ResolveAsync(modelChild.Id, ct);

        Assert.Equal(SessionCommitScopeKind.None, scope.Kind);
        Assert.Equal(SessionCommitScopeSource.ModelChildReason, scope.Reason);
    }

    // forge-core-sessions/R3 — deleting a tracked file moves the owned fingerprint and surfaces in round 2 tree delta.
    [Fact]
    public async Task Owned_fingerprint_and_tree_delta_track_tracked_file_deletions_and_unrelated_wip_isolation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);
        await checkpointService.BeginAsync(root.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a1\nr1\n");
        await checkpointService.CompleteAsync(root.Id, 1, repo, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var probe = new GitStepChangeProbe(git, scopes);
        var t1 = (await probe.ProbeAsync(root.Id, repo, ct)).Tree!;

        // Round 2 ONLY deletes tracked b.txt (leaving a.txt unchanged) and finishes the turn before external WIP changes.
        await checkpointService.BeginAsync(root.Id, 2, repo, ct);
        File.Delete(Path.Combine(repo, "b.txt"));
        await checkpointService.CompleteAsync(root.Id, 2, repo, ct);

        var p2 = await probe.ProbeAsync(root.Id, repo, ct);
        Assert.Equal(StepChangeState.Dirty, p2.State);
        Assert.NotEqual(t1, p2.Tree);
        Assert.Contains("+", p2.Tree!, StringComparison.Ordinal);

        // Unrelated WIP changes do not alter the deletion fingerprint, while deleting another tracked file c.txt in Turn 3 does.
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "wip-touched\n");
        Assert.Equal(p2.Tree, (await probe.ProbeAsync(root.Id, repo, ct)).Tree);

        // Tree-delta between Round 1 and Round 2 surfaces b.txt as deleted against HEAD.
        var deltaOnlyDelete = await new ReviewChangeSetSource(git, scopes).BuildAsync(
            new ReviewChangeSetRequest
            {
                WorkingDirectory = repo,
                SessionId = root.Id,
                FromTree = t1,
                ToTree = p2.Tree,
            },
            ct);
        Assert.False(deltaOnlyDelete.IsError, deltaOnlyDelete.Error);
        var deletedFile = Assert.Single(deltaOnlyDelete.ChangeSet!.Files);
        Assert.Equal("b.txt", deletedFile.Path);
        Assert.Equal("deleted", deletedFile.Status);
        Assert.Contains("-b1", deltaOnlyDelete.ChangeSet.DiffText, StringComparison.Ordinal);

        // Deleting a second tracked file c.txt in Turn 3 moves the fingerprint again.
        await checkpointService.BeginAsync(root.Id, 3, repo, ct);
        File.Delete(Path.Combine(repo, "c.txt"));
        var t3 = (await probe.ProbeAsync(root.Id, repo, ct)).Tree!;
        Assert.NotEqual(p2.Tree, t3);
    }

    // forge-core-sessions/R3 — round 2 combined edit + tracked deletion + rename stays sorted and accurate, and restoring a round 1 deletion reads as added.
    [Fact]
    public async Task Tree_delta_handles_combined_edit_delete_rename_and_restored_deletion()
    {
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(repo, "rename-me.txt"), "line1\nline2\nline3\nline4\n");
        Run("add", "rename-me.txt");
        Run("commit", "-q", "-m", "add rename-me");

        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);
        await checkpointService.BeginAsync(root.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a1\nr1\n");
        File.Delete(Path.Combine(repo, "b.txt"));
        await checkpointService.CompleteAsync(root.Id, 1, repo, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var probe = new GitStepChangeProbe(git, scopes);
        var t1 = (await probe.ProbeAsync(root.Id, repo, ct)).Tree!;

        // Round 2 modifies a.txt, deletes c.txt, renames rename-me.txt -> rename-target.txt, and restores b.txt.
        await checkpointService.BeginAsync(root.Id, 2, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a1\nr1\nr2\n");
        File.Delete(Path.Combine(repo, "c.txt"));
        File.Move(Path.Combine(repo, "rename-me.txt"), Path.Combine(repo, "rename-target.txt"));
        File.WriteAllText(Path.Combine(repo, "b.txt"), "b1\n");

        var t2 = (await probe.ProbeAsync(root.Id, repo, ct)).Tree!;
        var deltaResult = await new ReviewChangeSetSource(git, scopes).BuildAsync(
            new ReviewChangeSetRequest
            {
                WorkingDirectory = repo,
                SessionId = root.Id,
                FromTree = t1,
                ToTree = t2,
            },
            ct);

        Assert.False(deltaResult.IsError, deltaResult.Error);
        var files = deltaResult.ChangeSet!.Files;
        Assert.Equal(
            files.Select(static f => f.Path).OrderBy(static p => p, StringComparer.Ordinal),
            files.Select(static f => f.Path));
        var byPath = files.ToDictionary(static f => f.Path, static f => f.Status, StringComparer.Ordinal);
        Assert.Equal(["a.txt", "b.txt", "c.txt", "rename-target.txt"], byPath.Keys.OrderBy(static k => k, StringComparer.Ordinal));
        Assert.Equal("modified", byPath["a.txt"]);
        Assert.Equal("added", byPath["b.txt"]);
        Assert.Equal("deleted", byPath["c.txt"]);
        Assert.Equal("renamed", byPath["rename-target.txt"]);
    }

    // forge-core-sessions/R3 — an orphaned unclosed earlier checkpoint does not hide later completed turns or sweep unrelated WIP.
    [Fact]
    public async Task Orphaned_unclosed_earlier_checkpoint_does_not_poison_later_turns_or_sweep_wip()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        var service = new TurnCheckpointService(git, checkpoints, metrics);
        // Turn 1 begins, fails to complete (TreeAfter stays null).
        await service.BeginAsync(root.Id, 1, repo, ct);

        // Later WIP touched outside any completed turn.
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "unrelated-wip\n");

        // Turn 2 runs and completes editing only a.txt.
        await service.BeginAsync(root.Id, 2, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a2\n");
        await service.CompleteAsync(root.Id, 2, repo, ct);

        var scope = await new SessionCommitScopeSource(sessions, checkpoints, git).ResolveAsync(root.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, scope.Kind);
        Assert.Equal(["a.txt"], scope.Paths);
    }

    [Fact]
    public async Task Handover_carry_to_new_isolates_only_old_session_own_paths_via_turn_zero_baseline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "db"));
        var oldRoot = await sessions.CreateAsync(new SessionCreate(repo, "Old") { WorktreePath = repo }, ct);

        // Pre-existing dirty WIP + old session's own edit to a.txt.
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "external-wip\n");
        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);
        await checkpointService.BeginAsync(oldRoot.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "from-old-session\n");
        await checkpointService.CompleteAsync(oldRoot.Id, 1, repo, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var committer = new StepCommitter(git, todos, scopes, () => true);
        var flow = new HandoverFlow(
            sessions,
            sessions,
            new HandoverGit(git, committer),
            (_, _, _) => Task.FromResult("summary"),
            copyReviews: null,
            carryScope: (directory, from, to, token) =>
                SessionCommitScopeSource.CarryBaselineAsync(scopes, checkpoints, git, directory, from, to, token));

        // TakeOver with CarryToNew carries only a.txt (never wip.txt).
        var carriedAttempt = await flow.ExecuteAsync(
            oldRoot,
            HandoverIntent.NewSession(new SessionCreate(repo, "Carried") { WorktreePath = repo }),
            new HandoverChoice(UncommittedChoice.CarryToNew, HandoverContextMode.Summary),
            ct);
        Assert.True(carriedAttempt.Succeeded, carriedAttempt.Error);
        var carriedSession = carriedAttempt.Session!;

        var carriedScope = await scopes.ResolveAsync(carriedSession.Id, ct);
        Assert.Equal(["a.txt"], carriedScope.Paths);
        Assert.Equal(1, await checkpointService.NextTurnNumberAsync(carriedSession.Id, ct));
        Assert.True((await new TurnHistoryReader(null, checkpoints).ReadAsync(carriedSession.Id, ct)).IsEmpty);

        // Step commit on the carried session commits a.txt and leaves wip.txt untouched.
        var step = await todos.AddAsync(new TodoAddRequest(carriedSession.Id, "Finish old work"), ct);
        var stepCommit = await committer.CommitStepAsync(step with { Status = TodoStatus.Done }, ct);
        Assert.Equal(StepCommitOutcome.Committed, stepCommit.Outcome);
        Assert.Equal("a.txt", await GitOutputAsync("show", "--name-only", "--format=", "HEAD"));
        Assert.Equal("M wip.txt", await GitOutputAsync("status", "--porcelain"));

        // Blank new root session taking over from carriedSession leaves uncommitted paths isolated from the new session.
        await checkpointService.BeginAsync(carriedSession.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "b.txt"), "left-in-worktree\n");
        await checkpointService.CompleteAsync(carriedSession.Id, 1, repo, ct);

        var blankAttempt = await flow.ExecuteAsync(
            carriedSession,
            HandoverIntent.NewSession(new SessionCreate(repo, "Blank") { WorktreePath = repo }),
            new HandoverChoice(UncommittedChoice.LeaveInWorktree, HandoverContextMode.Blank),
            ct);
        Assert.True(blankAttempt.Succeeded, blankAttempt.Error);
        Assert.Empty((await scopes.ResolveAsync(blankAttempt.Session!.Id, ct)).Paths!);
    }

    // forge-core-sessions/R3 — failed turn checkpoint fails closed while the worktree is dirty and clears once clean.
    [Fact]
    public async Task Checkpoint_failure_fails_closed_when_worktree_is_dirty_and_recovers_when_clean()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        scopes.NoteCheckpointFailure(root.Id, "snapshot locked");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "dirty-without-checkpoint\n");

        var probeResult = await new GitStepChangeProbe(git, scopes).ProbeAsync(root.Id, repo, ct);
        Assert.Equal(StepChangeState.Unknown, probeResult.State);

        var reviewResult = await new ReviewChangeSetSource(git, scopes).BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, SessionId = root.Id },
            ct);
        Assert.True(reviewResult.IsError);

        var step = await todos.AddAsync(new TodoAddRequest(root.Id, "Should fail"), ct);
        var commitResult = await new StepCommitter(git, todos, scopes, () => true)
            .CommitStepAsync(step with { Status = TodoStatus.Done }, ct);
        Assert.Equal(StepCommitOutcome.Failed, commitResult.Outcome);

        // Once the worktree returns clean, the stale failure clears automatically.
        Run("checkout", "--", "a.txt");
        var cleanProbe = await new GitStepChangeProbe(git, scopes).ProbeAsync(root.Id, repo, ct);
        Assert.Equal(StepChangeState.Clean, cleanProbe.State);
    }
}
