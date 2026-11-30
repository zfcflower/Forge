using System.Diagnostics;
using Forge.Abstractions;
using Forge.App.Lifecycle;
using Forge.App.Localization;
using Forge.Core.Storage;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The tree menus' flows that live in the shell (TASK-session-worktree-lifecycle 5, 7.8, 7.10): "rename branch…",
/// "link existing workspace…", "new session (replace X)…" and "continue this session…". The menus themselves only read
/// in-memory state (5.4 rule 4); every git and store read happens here, after the click.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    /// <summary>Hands a tree the menu callbacks and the live states its menus read; called from <see cref="WireLifecycle"/>.</summary>
    private void WireMenu(ProjectTreeViewModel tree)
    {
        var states = composition.WorkspaceStates;
        var git = composition.Git;
        tree.RenameBranch = RenameBranchAsync;
        tree.NewRootSession = NewRootSessionAsync;
        tree.LinkWorkspace = LinkWorkspaceAsync;
        tree.SessionBusyReasons = SessionBusyReasons;
        tree.IsSessionHandingOver = handingOver.Contains;
        tree.IsWorkspaceOperating = states.IsOperating;
        tree.ReadWorkspaceState = (directory, ct) => ReadWorkspaceStateAsync(git, directory, ct);
        tree.ReadDefaultBranch = (root, ct) => git.GetDefaultBranchAsync(root, ct);
        // The raw porcelain list (it throws when git fails): WorktreeService.ListAsync answers "none" for a root git cannot
        // resolve, which would read as "every workspace unregistered" instead of "unknown".
        tree.ReadWorktrees = (root, ct) => git.ListWorktreesAsync(root, ct);
    }

    /// <summary>
    /// "新根会话…" on a branch that already has an active session: the branch is read live (an outside checkout may have moved
    /// it since the tree's last plan; a failed read leaves the stored name), then the handover dialog asks the one question and
    /// takes the branch over.
    /// </summary>
    private async Task NewRootSessionAsync(SessionInfo holder, SessionCreate create, CancellationToken ct)
    {
        var directory = create.WorktreePath ?? create.WorkspacePath;
        await TakeOverAsync(
                holder,
                HandoverIntent.NewSession(create with { Branch = await LiveBranchAsync(directory, create.Branch).ConfigureAwait(true) }),
                ct,
                HandoverDialogStyle.NewRootSession)
            .ConfigureAwait(true);
    }

    /// <summary>The branch a workspace is on right now; the stored name stands when git cannot be read (the flow reports it).</summary>
    private async Task<string?> LiveBranchAsync(string directory, string? stored)
    {
        try
        {
            var head = await BackgroundRead
                .RunAsync(token => composition.Git.GetHeadAsync(directory, token), CancellationToken.None)
                .ConfigureAwait(true);
            return head.Kind == GitHeadKind.Branch ? head.Branch : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            AppLogs.Menu.ZLogWarning($"could not read the HEAD of '{directory}': {exception.Message}");
            return stored;
        }
    }

    /// <summary>
    /// HEAD, a running merge / rebase and the sparse flag of one workspace; read at tree refresh, never on menu open. The
    /// head and the operation come from one call (<see cref="GitCli.GetCheckoutStateAsync"/>): this runs for every
    /// registered worktree directory on every cold refresh, and process startup is what it costs.
    /// </summary>
    private static async Task<WorkspaceGitState> ReadWorkspaceStateAsync(GitCli git, string directory, CancellationToken ct)
    {
        var (head, operation) = await git.GetCheckoutStateAsync(directory, ct).ConfigureAwait(false);
        if (head.Kind == GitHeadKind.NotRepository)
        {
            return new WorkspaceGitState(head.Kind, false, false);
        }

        var sparse = await git.GetSparseConfigAsync(directory, ct).ConfigureAwait(false);
        return new WorkspaceGitState(head.Kind, IsMergeOrRebase(operation), sparse is not null);
    }

    private static bool IsMergeOrRebase(GitOperationKind operation) =>
        operation is GitOperationKind.Merge or GitOperationKind.Rebase;

    // ---------------------------------------------------------------- 7.8 rename branch

    /// <summary>
    /// "Rename branch…" (7.8): idle check over the workspace's open sessions and states, the upstream warning, the name
    /// (validated like a new branch, an existing name refused), then - with the workspace held - a re-read of HEAD and of a
    /// running merge / rebase, <c>git branch -m</c> and the catalog transaction. A store failure renames the branch back;
    /// every failure ends in a notice.
    /// </summary>
    internal async Task RenameBranchAsync(WorkspaceTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var title = TreeMenuStrings.LifecycleRenameBranchTitle;
        if (dialogs is null || target.Branch is not { Length: > 0 } oldName)
        {
            Status.SetWorkspaceProblem(LocText.Literal(RemovalStrings.LifecycleRemoveUnavailable));
            return;
        }

        var directory = target.Directory;
        if (RenameBusy(directory) is { } busy)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.RenameBranchBusy([busy])).ConfigureAwait(true);
            return;
        }

        var git = composition.Git;
        string? remote;
        try
        {
            // The menu hides the entry on the default branch from the refresh's read; that read may have failed or be
            // stale, so the flow asks git again before anything is offered.
            var defaultBranch = await BackgroundRead.RunAsync(token => git.GetDefaultBranchAsync(directory, token), ct)
                .ConfigureAwait(true);
            if (ProjectTreeViewModel.IsDefaultBranchName(oldName, defaultBranch))
            {
                await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleRenameBranchDefault(oldName)).ConfigureAwait(true);
                return;
            }

            remote = await BackgroundRead.RunAsync(token => git.GetUpstreamRemoteAsync(directory, oldName, token), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleRenameBranchFailed(exception.Message)).ConfigureAwait(true);
            return;
        }

        if (remote is not null
            && await dialogs.ChooseAsync(
                    title,
                    TreeMenuStrings.LifecycleRenameBranchUpstream(oldName, remote),
                    [TreeMenuStrings.LifecycleRenameBranchContinue, ShellStrings.DialogCancel])
                .ConfigureAwait(true) != 0)
        {
            return;
        }

        var typed = await dialogs.PromptTextAsync(title, oldName).ConfigureAwait(true);
        var newName = typed?.Trim();
        if (string.IsNullOrEmpty(newName) || string.Equals(newName, oldName, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (!await BackgroundRead.RunAsync(token => git.IsValidBranchNameAsync(directory, newName, token), ct).ConfigureAwait(true))
            {
                await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleRenameBranchInvalid(newName)).ConfigureAwait(true);
                return;
            }

            var branches = await BackgroundRead.RunAsync(token => git.GetBranchesAsync(directory, false, token), ct).ConfigureAwait(true);
            if (branches.Any(branch => string.Equals(branch.Name, newName, StringComparison.Ordinal)))
            {
                await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleRenameBranchTaken(newName)).ConfigureAwait(true);
                return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleRenameBranchFailed(exception.Message)).ConfigureAwait(true);
            return;
        }

        // The dialogs awaited the user: check again, then hold the workspace so no turn, fork, merge or removal starts
        // while the branch and the records change.
        if (RenameBusy(directory) is { } late)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.RenameBranchBusy([late])).ConfigureAwait(true);
            return;
        }

        if (!TryHoldForRemoval(directory, out var held))
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.RenameBranchBusy([HandoverStrings.LifecycleHandoverBusyWorkspaceOperating])).ConfigureAwait(true);
            return;
        }

        string? notice;
        try
        {
            notice = await RenameHeldAsync(target, oldName, newName).ConfigureAwait(true);
        }
        finally
        {
            ReleaseAfterRemoval(directory, held);
        }

        if (notice is not null)
        {
            await dialogs.NotifyAsync(title, notice).ConfigureAwait(true);
        }

        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
    }

    /// <summary>The git rename and the catalog transaction with the workspace held; null on success, else the notice.</summary>
    private async Task<string?> RenameHeldAsync(WorkspaceTarget target, string oldName, string newName)
    {
        var git = composition.Git;
        var catalog = composition.Catalog;
        var directory = target.Directory;
        try
        {
            var head = await Task.Run(() => git.GetHeadAsync(directory, CancellationToken.None)).ConfigureAwait(true);
            if (head.Kind != GitHeadKind.Branch || !string.Equals(head.Branch, oldName, StringComparison.Ordinal))
            {
                return TreeMenuStrings.LifecycleRenameBranchMoved(oldName);
            }

            var conflict = await Task.Run(() => git.GetConflictStateAsync(directory, CancellationToken.None)).ConfigureAwait(true);
            if (IsMergeOrRebase(conflict.Operation))
            {
                return TreeMenuStrings.RenameBranchBusy([TreeMenuStrings.LifecycleMenuReasonMergeOrRebase]);
            }

            await Task.Run(() => git.RenameBranchAsync(directory, oldName, newName, CancellationToken.None)).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return TreeMenuStrings.LifecycleRenameBranchFailed(exception.Message);
        }

        try
        {
            // No row changed is not a failure: the workspace's sessions may record no branch (linked on a detached HEAD).
            await Task.Run(() => catalog.RenameBranchAsync(target.Project.Id, directory, oldName, newName, CancellationToken.None))
                .ConfigureAwait(true);
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Menu.ZLogWarning($"branch rename records failed for '{directory}': {exception.Message}");
            try
            {
                await Task.Run(() => git.RenameBranchAsync(directory, newName, oldName, CancellationToken.None)).ConfigureAwait(true);
                return TreeMenuStrings.LifecycleRenameBranchRolledBack(oldName, exception.Message);
            }
            catch (Exception rollback) when (rollback is not OutOfMemoryException)
            {
                return TreeMenuStrings.LifecycleRenameBranchRollbackFailed(oldName, newName, exception.Message, rollback.Message);
            }
        }
    }

    /// <summary>Why the branch of <paramref name="directory"/> cannot be renamed now (an open session busy or handing over, an operation, a conflict); null when it can.</summary>
    private string? RenameBusy(string directory)
    {
        var key = OccupancyKey.Compute(null, directory);
        var open = sessions.Values
            .Where(view => !view.IsReadOnlyView
                && OccupancyKey.Compute(null, view.Info.WorktreePath ?? view.Info.WorkspacePath) == key)
            .Select(static view => view.Info)
            .ToArray();
        return WorkspaceBusy(directory, open);
    }

    // ---------------------------------------------------------------- 7.10 link existing workspace

    /// <summary>
    /// "Link existing workspace…" (7.10): lists git's worktrees of the project in the background, leaves out the root
    /// checkout and every directory any Forge session (archived and removed ones included) points at, greys out locked
    /// and prunable ones with the reason, and creates a session on the single chosen one through the conditional insert
    /// (an occupied workspace ends in the occupied dialog). A detached HEAD is allowed after a warning.
    /// </summary>
    internal async Task LinkWorkspaceAsync(ProjectInfo project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var title = TreeMenuStrings.LifecycleLinkTitle;
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(RemovalStrings.LifecycleRemoveUnavailable));
            return;
        }

        IReadOnlyList<GitWorktree> candidates;
        try
        {
            candidates = await BackgroundRead.RunAsync(token => LinkCandidatesAsync(project, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleLinkFailed(exception.Message)).ConfigureAwait(true);
            return;
        }

        if (candidates.Count == 0)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleLinkNone).ConfigureAwait(true);
            return;
        }

        var entries = candidates.Select(LinkEntry).ToArray();
        var index = await dialogs.PickAsync(title, TreeMenuStrings.LifecycleLinkMessage, entries).ConfigureAwait(true);
        if (index < 0 || index >= candidates.Count || entries[index].DisabledReason is not null)
        {
            return;
        }

        var chosen = candidates[index];
        var path = Path.GetFullPath(chosen.Path);
        if (chosen.IsDetached
            && !await dialogs.ConfirmAsync(title, TreeMenuStrings.LifecycleLinkDetachedWarning(path), TreeMenuStrings.LifecycleMenuLinkWorkspace, ShellStrings.DialogCancel)
                .ConfigureAwait(true))
        {
            return;
        }

        var create = new SessionCreate(path, ProjectStrings.WorktreeSessionTitle())
        {
            ProjectId = project.Id,
            WorktreePath = path,
            Branch = chosen.IsDetached ? null : chosen.Branch,
        };
        var catalog = composition.Catalog;
        SessionInfo created;
        try
        {
            created = await BackgroundRead.RunAsync(token => catalog.CreateAsync(create, token), ct).ConfigureAwait(true);
        }
        catch (WorktreeOccupiedException occupied)
        {
            await ShowOccupiedAsync(occupied, HandoverIntent.NewSession(create), ct).ConfigureAwait(true);
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            await dialogs.NotifyAsync(title, TreeMenuStrings.LifecycleLinkFailed(exception.Message)).ConfigureAwait(true);
            return;
        }

        try
        {
            await OpenSessionAsync(created, ct).ConfigureAwait(true);
        }
        finally
        {
            // The session exists whether or not its tab opened: the tree shows it either way.
            await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
        }
    }

    /// <summary>The worktrees of <paramref name="project"/> no Forge session points at, the root checkout and bare entries left out.</summary>
    private async Task<IReadOnlyList<GitWorktree>> LinkCandidatesAsync(ProjectInfo project, CancellationToken ct)
    {
        var worktrees = await composition.Worktrees.ListAsync(project.RootPath, ct).ConfigureAwait(false);
        var catalog = composition.Catalog;
        var query = new SessionQuery { ProjectId = project.Id };
        var active = await catalog.QueryAsync(query, ct).ConfigureAwait(false);
        var history = await catalog.ListHistoryAsync(query, ct).ConfigureAwait(false);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in active.Concat(history))
        {
            used.Add(OccupancyKey.Compute(null, session.WorktreePath ?? session.WorkspacePath));
        }

        return worktrees
            .Where(worktree => !worktree.IsBare
                && !RemovalFlow.SameDirectory(worktree.Path, project.RootPath)
                && !used.Contains(OccupancyKey.Compute(null, worktree.Path)))
            .ToArray();
    }

    private static PickEntry LinkEntry(GitWorktree worktree)
    {
        var label = Path.GetFullPath(worktree.Path) + "  ·  "
            + (worktree.IsDetached || worktree.Branch is null ? TreeMenuStrings.LifecycleLinkDetachedLabel : worktree.Branch);
        var reason = worktree.IsLocked
            ? TreeMenuStrings.LifecycleLinkLocked(TextFormat.Reason(worktree.LockReason))
            : worktree.IsPrunable ? TreeMenuStrings.LifecycleLinkPrunable(TextFormat.Reason(worktree.PrunableReason)) : null;
        return new PickEntry(label, reason);
    }
}

/// <summary>One choice of <see cref="IDialogService.PickAsync"/>; a non-null <see cref="DisabledReason"/> greys it out with that reason.</summary>
internal sealed record PickEntry(string Label, string? DisabledReason = null);
