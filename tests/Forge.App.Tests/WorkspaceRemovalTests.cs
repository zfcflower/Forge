using Forge.Abstractions;
using Forge.App.Lifecycle;
using Forge.App.Localization;
using Forge.Core.Storage;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Removing a workspace removes every session on it through the same purge as a session removal (7.3): the directory goes
/// to the trash once, and every archived session of it - and its descendants - is gone from the store afterwards. The
/// workspace's own branch goes with it only when the dialog's switch asked for it and the plan allowed it, and after the
/// directory was recycled and the worktree registration pruned.
/// </summary>
public sealed class WorkspaceRemovalTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-tests-workspace-removal-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Removing_a_workspace_purges_every_session_on_it_and_recycles_the_directory_once()
    {
        var worktree = Path.Combine(directory, "worktree");
        System.IO.Directory.CreateDirectory(worktree);
        await using var store = new SqliteSessionStore(directory);
        var older = await store.CreateAsync(
            new SessionCreate(worktree, "older") { ProjectId = "p1", WorktreePath = worktree },
            CancellationToken.None);
        Assert.Null(await store.ArchiveAndPromoteAsync(older.Id, null, CancellationToken.None));
        var heir = await store.CreateAsync(
            new SessionCreate(worktree, "second")
            {
                ProjectId = "p1",
                WorktreePath = worktree,
            },
            CancellationToken.None);
        Assert.Null(await store.ArchiveAndPromoteAsync(heir.Id, null, CancellationToken.None));

        var project = Repository();
        var plan = new WorkspaceRemovalPlan(
            project,
            worktree,
            Branch: null,
            BaseBranch: null,
            Missing: false,
            Guard: [],
            Sessions: [older, heir],
            Active: null,
            UnmergedForks: []);
        var git = new RecordingGit(worktree);
        var flow = new RemovalFlow(store, store, git, Trash(git.Calls), (_, _) => Task.CompletedTask);

        var outcome = await flow.ExecuteWorkspaceRemovalAsync(plan, deleteBranch: false, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Contains(older.Id, outcome.RemovedSessionIds);
        Assert.Contains(heir.Id, outcome.RemovedSessionIds);
        Assert.Null(await store.GetSessionAsync(older.Id, CancellationToken.None));
        Assert.Null(await store.GetSessionAsync(heir.Id, CancellationToken.None));
        Assert.Equal(["trash", "prune"], git.Calls);
    }

    /// <summary>
    /// forge-app-sessions/R11: the switch is what asks for the branch, and the branch goes only after the directory was
    /// recycled and the registration pruned - a branch still checked out in the worktree could not be deleted, and the
    /// switch off must leave it alone even when deleting it would have been safe.
    /// </summary>
    [Fact]
    public async Task The_branch_is_deleted_only_when_the_switch_asked_for_it_and_after_the_directory_went()
    {
        var worktree = Path.Combine(directory, "worktree");
        System.IO.Directory.CreateDirectory(worktree);
        await using var store = new SqliteSessionStore(directory);
        var plan = new WorkspaceRemovalPlan(
            Repository(),
            worktree,
            Branch: "forge/session-1",
            BaseBranch: null,
            Missing: false,
            Guard: [],
            Sessions: [],
            Active: null,
            UnmergedForks: [],
            new WorkspaceBranchDeletion("forge/session-1", null));

        var keeps = new RecordingGit(worktree);
        var keepFlow = new RemovalFlow(store, store, keeps, Trash(keeps.Calls), (_, _) => Task.CompletedTask);
        await keepFlow.ExecuteWorkspaceRemovalAsync(plan, deleteBranch: false, CancellationToken.None);
        Assert.Equal(["trash", "prune"], keeps.Calls);
        Assert.Null(keeps.DeletedBranch);

        var deletes = new RecordingGit(worktree);
        var deleteFlow = new RemovalFlow(store, store, deletes, Trash(deletes.Calls), (_, _) => Task.CompletedTask);
        var outcome = await deleteFlow.ExecuteWorkspaceRemovalAsync(plan, deleteBranch: true, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.Null(outcome.Warning);
        Assert.Equal(["trash", "prune", "delete:forge/session-1"], deletes.Calls);
        Assert.Equal("forge/session-1", deletes.DeletedBranch);
    }

    /// <summary>
    /// forge-app-sessions/R11: the plan decides the switch before the dialog shows it, so an unmerged branch - and the
    /// repository's default branch - are greyed out with the reason instead of being deleted afterwards.
    /// </summary>
    [Fact]
    public async Task The_plan_refuses_a_branch_that_is_unmerged_or_the_default_one()
    {
        var worktree = Path.Combine(directory, "worktree");
        System.IO.Directory.CreateDirectory(worktree);
        await using var store = new SqliteSessionStore(directory);
        var project = Repository();

        var unmerged = new RecordingGit(worktree) { Merged = false };
        var unmergedPlan = await new RemovalFlow(store, store, unmerged, Trash(unmerged.Calls), (_, _) => Task.CompletedTask)
            .PlanWorkspaceRemovalAsync(project, worktree, "forge/session-2", baseBranch: null, CancellationToken.None);
        Assert.Equal("forge/session-2", unmergedPlan.BranchDeletion?.Branch);
        Assert.Equal(RemovalStrings.BranchUnmerged, unmergedPlan.BranchDeletion?.BlockedReason);

        var onDefault = new RecordingGit(worktree) { DefaultBranch = "main" };
        var defaultPlan = await new RemovalFlow(store, store, onDefault, Trash(onDefault.Calls), (_, _) => Task.CompletedTask)
            .PlanWorkspaceRemovalAsync(project, worktree, "main", baseBranch: null, CancellationToken.None);
        Assert.Equal(RemovalStrings.BranchDefault("main"), defaultPlan.BranchDeletion?.BlockedReason);

        // Even when the caller passes "true" for a refused branch, nothing is deleted.
        var outcome = await new RemovalFlow(store, store, unmerged, Trash(unmerged.Calls), (_, _) => Task.CompletedTask)
            .ExecuteWorkspaceRemovalAsync(unmergedPlan, deleteBranch: true, CancellationToken.None);
        Assert.Null(outcome.Error);
        Assert.Null(unmerged.DeletedBranch);
        Assert.DoesNotContain(unmerged.Calls, static call => call.StartsWith("delete:", StringComparison.Ordinal));
    }

    /// <summary>forge-app-sessions/R11: the plan says yes to a merged, non-default work branch.</summary>
    [Fact]
    public async Task The_plan_allows_a_merged_work_branch()
    {
        var worktree = Path.Combine(directory, "worktree");
        System.IO.Directory.CreateDirectory(worktree);
        await using var store = new SqliteSessionStore(directory);
        var git = new RecordingGit(worktree) { DefaultBranch = "main", Merged = true };

        var plan = await new RemovalFlow(store, store, git, Trash(git.Calls), (_, _) => Task.CompletedTask)
            .PlanWorkspaceRemovalAsync(Repository(), worktree, "forge/session-3", baseBranch: null, CancellationToken.None);

        Assert.Equal("forge/session-3", plan.BranchDeletion?.Branch);
        Assert.Null(plan.BranchDeletion?.BlockedReason);
        Assert.True(plan.BranchDeletion?.Allowed);
    }

    /// <summary>
    /// forge-app-sessions/R11: a branch git still refuses (it moved since the plan, or something else checked it out) is a
    /// warning, never an error - the directory is already in the trash and the sessions are removed anyway.
    /// </summary>
    [Fact]
    public async Task A_branch_that_cannot_be_deleted_is_reported_and_the_rest_of_the_removal_stands()
    {
        var worktree = Path.Combine(directory, "worktree");
        System.IO.Directory.CreateDirectory(worktree);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateAsync(
            new SessionCreate(worktree, "only") { ProjectId = "p1", WorktreePath = worktree },
            CancellationToken.None);
        Assert.Null(await store.ArchiveAndPromoteAsync(session.Id, null, CancellationToken.None));
        var plan = new WorkspaceRemovalPlan(
            Repository(),
            worktree,
            Branch: "forge/session-4",
            BaseBranch: null,
            Missing: false,
            Guard: [],
            Sessions: [session],
            Active: null,
            UnmergedForks: [],
            new WorkspaceBranchDeletion("forge/session-4", null));
        var git = new RecordingGit(worktree) { Merged = true, DeleteFails = true };
        var flow = new RemovalFlow(store, store, git, Trash(git.Calls), (_, _) => Task.CompletedTask);

        var outcome = await flow.ExecuteWorkspaceRemovalAsync(plan, deleteBranch: true, CancellationToken.None);

        Assert.Null(outcome.Error);
        Assert.True(outcome.DirectoryGone);
        Assert.Equal(RemovalStrings.BranchFailed("forge/session-4", "branch is checked out elsewhere"), outcome.Warning);
        Assert.Null(await store.GetSessionAsync(session.Id, CancellationToken.None));
    }

    private ProjectInfo Repository() =>
        new("p1", "repo", Path.Combine(directory, "repo"), ProjectKind.Repository, 0, DateTimeOffset.UnixEpoch);

    private static Func<string, CancellationToken, Task> Trash(List<string> calls) => (_, _) =>
    {
        calls.Add("trash");
        return Task.CompletedTask;
    };

    /// <summary>
    /// A git whose answers the removal reads freely: every call is recorded in <see cref="Calls"/> (the trash and the
    /// branch deletion share the list, so their order is what the tests assert), and the branch answers are what each test
    /// says they are.
    /// </summary>
    private sealed class RecordingGit(string worktree) : IRemovalGit
    {
        public List<string> Calls { get; } = [];

        public string? DefaultBranch { get; init; } = "main";

        public bool Merged { get; init; } = true;

        public bool DeleteFails { get; init; }

        public string? DeletedBranch { get; private set; }

        public Task<IReadOnlyList<string>> CheckRemovableAsync(string repositoryRoot, string directory, string? baseBranch, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> CheckCommitsAsync(string repositoryRoot, string head, bool detached, string? baseBranch, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task PruneAsync(string repositoryRoot, CancellationToken ct)
        {
            Calls.Add("prune");
            return Task.CompletedTask;
        }

        public Task<string?> DefaultBranchAsync(string repositoryRoot, CancellationToken ct) => Task.FromResult(DefaultBranch);

        public Task<bool> IsFullyMergedAsync(string repositoryRoot, string branch, CancellationToken ct) => Task.FromResult(Merged);

        public Task DeleteBranchAsync(string repositoryRoot, string branch, CancellationToken ct)
        {
            Calls.Add("delete:" + branch);
            if (DeleteFails)
            {
                throw new GitException("branch is checked out elsewhere", ["branch", "-d", branch], 1, "branch is checked out elsewhere");
            }

            DeletedBranch = branch;
            return Task.CompletedTask;
        }

        public Task<bool> IsAncestorAsync(string repositoryRoot, string ancestor, string descendant, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<bool> BranchExistsAsync(string repositoryRoot, string branch, CancellationToken ct) => Task.FromResult(true);

        public Task AttachWorktreeAsync(string repositoryRoot, string directory, string branch, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<GitWorktree>> ListWorktreesAsync(string repositoryRoot, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GitWorktree>>(
                [new GitWorktree(worktree, "sha", "branch", IsDetached: false, IsLocked: false, LockReason: null, IsPrunable: false, PrunableReason: null, IsBare: false)]);
    }
}
