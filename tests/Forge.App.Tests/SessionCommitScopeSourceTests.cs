// forge-core-sessions/R3: root sessions isolate their own turn paths from pre-existing worktree WIP,
// and uncommitted step re-reviews read a true tree-to-tree incremental diff.
using System.Runtime.CompilerServices;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Git;
using Forge.App.Lifecycle;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Prompts;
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

    /// <summary>
    /// Finished checkpoints are append-only, so completing a new turn must diff only that turn and merge its paths into the
    /// cached union: re-diffing the earlier turns would start two git processes per historical turn and, as this case pins by
    /// pruning the old snapshot trees, fail outright once those objects are gone.
    /// </summary>
    [Fact]
    public async Task Adding_a_completed_turn_diffs_only_the_new_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        var tree0 = await GitOutputAsync("rev-parse", "HEAD^{tree}");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a2\n");
        var tree1 = await git.SnapshotTreeAsync(repo, ct);
        File.WriteAllText(Path.Combine(repo, "b.txt"), "b2\n");
        var tree2 = await git.SnapshotTreeAsync(repo, ct);

        var at = DateTimeOffset.UtcNow;
        var checkpoints = new FakeTurnCheckpointStore();
        checkpoints.Rows.Add(new TurnCheckpoint(root.Id, 1, repo, tree0, tree1, at, at));
        checkpoints.Rows.Add(new TurnCheckpoint(root.Id, 2, repo, tree1, tree2, at, at));

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var first = await scopes.ResolveAsync(root.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, first.Kind);
        Assert.Equal(["a.txt", "b.txt"], first.Paths);

        // From here on the old snapshot trees are gone from the object store. Re-diffing an earlier turn would make git fail
        // with a bad object; only the newly completed turn may touch git.
        Run("gc", "--prune=now", "--quiet");
        var prunedTree1 = await git.RunAsync(repo, ["cat-file", "-e", tree1 + "^{tree}"], ct);
        Assert.False(prunedTree1.Success, "git gc kept the unreachable snapshot tree; the case cannot observe a re-diff");

        // Recreate the Turn 2 state as a reachable commit tree (same content as tree2), then complete Turn 3 editing c.txt.
        Run("add", "-A");
        Run("commit", "-q", "-m", "turn 2 state");
        var before3 = await GitOutputAsync("rev-parse", "HEAD^{tree}");
        File.WriteAllText(Path.Combine(repo, "c.txt"), "c1\nline2\nc3\n");
        var tree3 = await git.SnapshotTreeAsync(repo, ct);
        checkpoints.Rows.Add(new TurnCheckpoint(root.Id, 3, repo, before3, tree3, at, at));

        var second = await scopes.ResolveAsync(root.Id, ct);
        Assert.Equal(["a.txt", "b.txt", "c.txt"], second.Paths);

        // The same completed checkpoints answered again: no git call refs the pruned new tree object.
        Run("gc", "--prune=now", "--quiet");
        var prunedTree3 = await git.RunAsync(repo, ["cat-file", "-e", tree3 + "^{tree}"], ct);
        Assert.False(prunedTree3.Success, "git gc kept the unreachable snapshot tree; the case cannot observe a re-diff");
        var third = await scopes.ResolveAsync(root.Id, ct);
        Assert.Equal(["a.txt", "b.txt", "c.txt"], third.Paths);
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

    private sealed class WriteFileTool : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "write",
            "Write text to a relative path.",
            """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var path = doc.RootElement.GetProperty("path").GetString()!;
            var content = doc.RootElement.GetProperty("content").GetString()!;
            File.WriteAllText(Path.Combine(context.WorkingDirectory, path), content);
            return ValueTask.FromResult(new ToolResult("wrote " + path));
        }
    }

    private sealed class ScriptedSubAgentProvider(Func<ChatRequest, CancellationToken, Task<ChatMessage>> handler) : IChatProvider
    {
        public string Id => "scripted-scope";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var message = await handler(request, ct).ConfigureAwait(false);
            var reason = message.Content.OfType<ToolCallBlock>().Any() ? StopReason.ToolUse : StopReason.EndTurn;
            yield return new MessageCompleted(message, TokenUsage.Empty, reason);
        }
    }

    private sealed class CallbackSink(Action<AgentEvent> onEvent) : IAgentEventSink
    {
        public void Emit(AgentEvent value) => onEvent(value);
    }

    // forge-core-sessions/R3 — background Worker edits finishing after the parent's turn ended stay inside the parent's
    // commit scope, step-gate probe, review change set, and step commit (while unrelated WIP stays excluded).
    [Fact]
    public async Task Background_worker_edits_after_root_turn_ends_stay_in_roots_scope_review_probe_and_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var rootRow = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        // Pre-existing dirty WIP in the worktree before Turn 1 starts.
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "user-wip-before-spawn\n");

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var checkpointService = new TurnCheckpointService(
            git,
            checkpoints,
            metrics,
            onBeginFailed: (sessionId, reason) => scopes.NoteCheckpointFailure(sessionId, reason));

        var allowWorkerEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var rootTurnCalls = 0;
        var workerCalls = 0;
        var provider = new ScriptedSubAgentProvider(async (request, token) =>
        {
            var isWorker = request.SystemPrompt.Contains("You are Worker", StringComparison.Ordinal);
            if (!isWorker)
            {
                if (Interlocked.Increment(ref rootTurnCalls) == 1)
                {
                    return new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("spawn-1", SpawnAgentTool.Name, """{"kind":"Worker","task":"update a.txt"}""")]);
                }

                return new ChatMessage(MessageRole.Assistant, [new TextBlock("spawned worker; waiting for reply")]);
            }

            if (Interlocked.Increment(ref workerCalls) == 1)
            {
                await allowWorkerEdit.Task.WaitAsync(token).ConfigureAwait(false);
                return new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock("write-a", "write", """{"path":"a.txt","content":"from-background-worker\n"}""")]);
            }

            return new ChatMessage(MessageRole.Assistant, [new TextBlock("worker done")]);
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new WriteFileTool()],
            Agents = BuiltInAgents.All,
            Store = sessions,
            SubAgentCheckpoint = checkpointService,
            SessionWrites = checkpointService,
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            SessionEvents = ev =>
            {
                if (ev is AgentSubAgentStarted { ChildSessionId.Length: > 0 } started)
                {
                    workerStarted.TrySetResult(started.ChildSessionId);
                }
                else if (ev is AgentSubAgentFinished)
                {
                    workerFinished.TrySetResult();
                }
            },
        });
        var root = host.CreateRoot(rootRow.Id, repo);

        // Turn 1: Root begins checkpoint, spawns background Worker, and ends Turn 1 BEFORE Worker writes a.txt.
        await checkpointService.BeginAsync(rootRow.Id, 1, repo, ct);
        await foreach (var _ in host.RunAsync(root, "delegate a.txt", ct))
        {
        }

        await checkpointService.CompleteAsync(rootRow.Id, 1, repo, ct);
        var workerSessionId = await workerStarted.Task.WaitAsync(ct);

        // Release Worker while Root is idle; Worker writes a.txt and completes its checkpoint before finishing.
        allowWorkerEdit.TrySetResult();
        await workerFinished.Task.WaitAsync(ct);

        // The write journal recorded the Worker's own write under the Worker's session id (a model-spawned descendant
        // the root's scope owns), mapped to a repository-relative path.
        var journal = await checkpoints.ListWrittenPathsAsync(repo, ct);
        Assert.Contains(journal, row => row.SessionId == workerSessionId && row.Path == "a.txt");

        // Turn 2: Root wakes on the receipt (TreeBefore already includes Worker's a.txt edit) and edits nothing itself.
        await checkpointService.BeginAsync(rootRow.Id, 2, repo, ct);
        await checkpointService.CompleteAsync(rootRow.Id, 2, repo, ct);

        var rootScope = await scopes.ResolveAsync(rootRow.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, rootScope.Kind);
        Assert.Equal(["a.txt"], rootScope.Paths);

        var workerScope = await scopes.ResolveAsync(workerSessionId, ct);
        Assert.Equal(SessionCommitScopeKind.None, workerScope.Kind);
        Assert.Equal(SessionCommitScopeSource.ModelChildReason, workerScope.Reason);

        var probe = await new GitStepChangeProbe(git, scopes).ProbeAsync(rootRow.Id, repo, ct);
        Assert.Equal(StepChangeState.Dirty, probe.State);
        Assert.False(string.IsNullOrEmpty(probe.Tree));

        var review = await new ReviewChangeSetSource(git, scopes).BuildAsync(
            new ReviewChangeSetRequest { WorkingDirectory = repo, SessionId = rootRow.Id, Base = "HEAD" },
            ct);
        Assert.False(review.IsError, review.Error);
        Assert.Equal(["a.txt"], review.ChangeSet!.Files.Select(static f => f.Path));

        var step = await todos.AddAsync(new TodoAddRequest(rootRow.Id, "Apply worker change"), ct);
        var commitResult = await new StepCommitter(git, todos, scopes, () => true)
            .CommitStepAsync(step with { Status = TodoStatus.Done }, ct);
        Assert.Equal(StepCommitOutcome.Committed, commitResult.Outcome);
        Assert.Equal("a.txt", await GitOutputAsync("show", "--name-only", "--format=", "HEAD"));
        Assert.Equal("M wip.txt", await GitOutputAsync("status", "--porcelain"));
    }

    // forge-core-sessions/R3 — user-driven child sessions keep their own Worker edits isolated from root,
    // and read-only Scout runs skip checkpointing so concurrent external WIP is never swept into root's scope.
    [Fact]
    public async Task User_child_worker_stays_isolated_from_root_and_readonly_scout_skips_checkpointing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var rootRow = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);

        var userWorkerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var userSessionIdSource = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var userTurnCalls = 0;
        var modelWorkerCalls = 0;

        var provider = new ScriptedSubAgentProvider((request, _) =>
        {
            if (request.SystemPrompt.Contains("You are Scout", StringComparison.Ordinal))
            {
                // External WIP modified while read-only Scout is running must not be swept into Root's scope.
                File.WriteAllText(Path.Combine(repo, "wip.txt"), "external-edit-during-scout\n");
                return Task.FromResult(new ChatMessage(MessageRole.Assistant, [new TextBlock("scout report")]));
            }

            if (request.SystemPrompt.Contains(BuiltInPrompts.Delegation, StringComparison.Ordinal))
            {
                // User-driven Worker session spawns its own model Worker to edit b.txt.
                if (Interlocked.Increment(ref userTurnCalls) == 1)
                {
                    return Task.FromResult(new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("spawn-u", SpawnAgentTool.Name, """{"kind":"Worker","task":"update b.txt"}""")]));
                }

                return Task.FromResult(new ChatMessage(MessageRole.Assistant, [new TextBlock("user child done")]));
            }

            // Model-spawned Worker under the user-driven session edits b.txt.
            if (Interlocked.Increment(ref modelWorkerCalls) == 1)
            {
                return Task.FromResult(new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock("write-b", "write", """{"path":"b.txt","content":"from-user-child-worker\n"}""")]));
            }

            return Task.FromResult(new ChatMessage(MessageRole.Assistant, [new TextBlock("model worker done")]));
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new WriteFileTool()],
            Agents = BuiltInAgents.All,
            Store = sessions,
            SubAgentCheckpoint = checkpointService,
            SessionWrites = checkpointService,
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
            SessionEvents = ev =>
            {
                if (ev is AgentSubAgentFinished finished && finished.AgentId.StartsWith("worker-", StringComparison.OrdinalIgnoreCase))
                {
                    userWorkerFinished.TrySetResult();
                }
            },
        });
        var root = host.CreateRoot(rootRow.Id, repo);

        // 1. Read-only Scout runs under Root while external wip.txt changes -> Root's Own scope stays empty.
        var scoutOutcome = await host.SpawnChildAsync(root, "Scout", "inspect repo", new CallbackSink(_ => { }), ct);
        Assert.False(scoutOutcome.IsError, scoutOutcome.Text);
        Assert.Empty((await scopes.ResolveAsync(rootRow.Id, ct)).Paths!);

        // 2. User-driven Worker session spawns its own background Worker editing b.txt -> attributed ONLY to user session.
        var userOutcome = await host.StartUserChildAsync(
            BuiltInAgents.Worker,
            ChatMessage.User("delegate b.txt"),
            "User Worker",
            new CallbackSink(ev =>
            {
                if (ev is AgentSubAgentStarted { ChildSessionId.Length: > 0 } started
                    && started.ChildId.StartsWith("session-", StringComparison.Ordinal))
                {
                    userSessionIdSource.TrySetResult(started.ChildSessionId);
                }
            }),
            ct);
        Assert.False(userOutcome.IsError, userOutcome.Text);
        var userSessionId = await userSessionIdSource.Task.WaitAsync(ct);
        await userWorkerFinished.Task.WaitAsync(ct);

        var userScope = await scopes.ResolveAsync(userSessionId, ct);
        Assert.Equal(SessionCommitScopeKind.Own, userScope.Kind);
        Assert.Equal(["b.txt"], userScope.Paths);

        // Root's scope never includes user-driven child's Worker edits or external wip.txt.
        var rootScope = await scopes.ResolveAsync(rootRow.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, rootScope.Kind);
        Assert.Empty(rootScope.Paths!);

        // The write journal filed b.txt under the user session's model-spawned Worker (a child of that session), never
        // under the root or the user session itself - so the user session's owned subtree keeps it and the root stays clean.
        var journal = await checkpoints.ListWrittenPathsAsync(repo, ct);
        var row = Assert.Single(journal, entry => entry.Path == "b.txt");
        Assert.NotEqual(rootRow.Id, row.SessionId);
        Assert.NotEqual(userSessionId, row.SessionId);
    }

    // forge-core-sessions/R3 — a path another session's own tool calls recorded in the same worktree stays out of this
    // session's turn-window diff unless this session recorded it too; shared and unrecorded paths keep the window rule.
    [Fact]
    public async Task Another_sessions_written_paths_in_the_same_worktree_stay_out_of_this_sessions_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);
        var worker = await sessions.CreateAsync(
            new SessionCreate(repo, "Worker 2")
            {
                WorktreePath = repo,
                ParentSessionId = root.Id,
                ChildDriver = "user",
            },
            ct);

        // Worker 2's own calls recorded b.txt and the shared c.txt; the root never recorded either.
        await checkpoints.RecordWrittenPathsAsync(worker.Id, repo, ["b.txt", "c.txt"], ct);

        // The root's turn window is a whole-tree diff: a.txt (its own edit), b.txt (Worker 2's edit) and c.txt (both wrote it).
        var checkpointService = new TurnCheckpointService(git, checkpoints, metrics);
        await checkpointService.BeginAsync(root.Id, 1, repo, ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "root-edit\n");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "worker-edit\n");
        File.WriteAllText(Path.Combine(repo, "c.txt"), "c1\nline2\nboth-edit\n");
        await checkpoints.RecordWrittenPathsAsync(root.Id, repo, ["a.txt", "c.txt"], ct);
        await checkpointService.CompleteAsync(root.Id, 1, repo, ct);

        var scopes = new SessionCommitScopeSource(sessions, checkpoints, git);
        var scope = await scopes.ResolveAsync(root.Id, ct);
        Assert.Equal(SessionCommitScopeKind.Own, scope.Kind);
        Assert.Equal(["a.txt", "c.txt"], scope.Paths!.Order(StringComparer.Ordinal).ToArray());

        // The step commit takes only the root's own paths; Worker 2's b.txt stays dirty in the shared worktree.
        var step = await todos.AddAsync(new TodoAddRequest(root.Id, "Root change"), ct);
        var commitResult = await new StepCommitter(git, todos, scopes, () => true)
            .CommitStepAsync(step with { Status = TodoStatus.Done }, ct);
        Assert.Equal(StepCommitOutcome.Committed, commitResult.Outcome);
        Assert.Equal(["a.txt", "c.txt"], (await GitOutputAsync("show", "--name-only", "--format=", "HEAD")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Equal("M b.txt", await GitOutputAsync("status", "--porcelain"));
    }

    // forge-core-storage — the write journal keys rows by (session, worktree, path), files a subdirectory run's paths
    // under the repository root the scope queries, keeps a name like ..notes.txt inside the root, and is purged with its session.
    [Fact]
    public async Task The_write_journal_files_paths_under_the_repository_root_and_is_purged_with_its_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sessions = new SqliteSessionStore(Path.Combine(dir, "db"));
        await using var checkpoints = new SqliteTurnCheckpointStore(Path.Combine(dir, "db"));
        await using var metrics = new SqliteTurnMetricsStore(Path.Combine(dir, "db"));
        var root = await sessions.CreateAsync(new SessionCreate(repo, "Root") { WorktreePath = repo }, ct);
        var subdir = Path.Combine(repo, "sub");
        Directory.CreateDirectory(subdir);
        var otherWorktree = Path.Combine(dir, "repo2");
        Directory.CreateDirectory(otherWorktree);

        // A run whose working directory is a subdirectory files '../a.txt' under the repository root, the key the scope reads.
        var journal = new TurnCheckpointService(git, checkpoints, metrics);
        await journal.RecordAsync(root.Id, subdir, ["../a.txt", "../..notes.txt"], ct);
        Assert.Equal(
            ["..notes.txt", "a.txt"],
            (await checkpoints.ListWrittenPathsAsync(repo, ct)).Select(row => row.Path).Order(StringComparer.Ordinal).ToArray());

        // The same relative path in another worktree keeps its own row instead of colliding on (session, path).
        await checkpoints.RecordWrittenPathsAsync(root.Id, otherWorktree, ["a.txt"], ct);
        Assert.Contains(await checkpoints.ListWrittenPathsAsync(otherWorktree, ct), row => row.SessionId == root.Id && row.Path == "a.txt");

        // Purging the session deletes its journal rows, so they cannot keep subtracting paths from live sessions.
        Assert.Null(await sessions.ArchiveAndPromoteAsync(root.Id, null, ct));
        Assert.Equal([root.Id], await sessions.PurgeAsync(root.Id, ct));
        Assert.Empty(await checkpoints.ListWrittenPathsAsync(repo, ct));
        Assert.Empty(await checkpoints.ListWrittenPathsAsync(otherWorktree, ct));
    }
}
