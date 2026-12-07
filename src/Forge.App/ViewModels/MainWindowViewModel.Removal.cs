using System.Diagnostics;
using Forge.Abstractions;
using Forge.App.Lifecycle;
using Forge.App.Localization;
using Forge.Core.Storage;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// Remove session / remove workspace / restore / close project (TASK-session-worktree-lifecycle 7.2-7.7): the dialogs and
/// the in-memory guards (busy, handing over, operation, conflict) live here, the decisions and the disk and store writes in
/// <see cref="RemovalFlow"/>. Every failure ends in a notice; nothing is retried or undone silently.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    /// <summary>Hands a tree the removal callbacks (7.2-7.7); called from <see cref="WireLifecycle"/>.</summary>
    private void WireRemoval(ProjectTreeViewModel tree)
    {
        tree.RemoveSession = RemoveSessionAsync;
        tree.RemoveWorkspace = async (target, ct) => await RemoveWorkspaceAsync(target, target.ForkOfBranch, report: true, ct).ConfigureAwait(true);
        tree.RestoreSession = RestoreSessionAsync;
        tree.RestoreWorkspace = RestoreWorkspaceAsync;
        tree.CloseProject = CloseProjectAsync;
    }

    /// <summary>6.6 step 6 through 7.3: the fork workspace's removal with the source branch as the guard's base.</summary>
    private Task<string?> RemoveForkWorkspaceAsync(ForkRelation relation, string baseBranch, CancellationToken ct) =>
        RemoveWorkspaceAsync(
            new WorkspaceTarget(relation.Project, relation.ForkDirectory, relation.ForkBranch, relation.SourceBranch),
            baseBranch,
            report: false,
            ct);

    /// <summary>
    /// "Remove session…" (7.2): re-read, idle check, the sub-agent count off the UI thread, one irreversible confirmation,
    /// a second idle check, then the session and its files are purged. The directory and the branch are never touched, so
    /// there is no guard, no trash and no workspace hold.
    /// </summary>
    internal async Task RemoveSessionAsync(SessionInfo snapshot, ProjectInfo project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(project);
        var title = RemovalStrings.LifecycleRemoveSessionTitle;
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(RemovalStrings.LifecycleRemoveUnavailable));
            return;
        }

        var store = composition.Sessions;
        var current = await BackgroundRead.RunAsync(token => store.GetSessionAsync(snapshot.Id, token), ct).ConfigureAwait(true);
        if (current is null || current.Status == SessionStatus.Active)
        {
            await dialogs.NotifyAsync(title, current is null ? RemovalStrings.LifecycleRemoveChanged : RemovalStrings.LifecycleRemoveArchiveFirst).ConfigureAwait(true);
            await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
            return;
        }

        if (await ShowRemovalBusyAsync(title, [current]).ConfigureAwait(true))
        {
            return;
        }

        var flow = composition.Removal;
        int childCount;
        try
        {
            childCount = await Task.Run(() => flow.CountRemovalDescendantsAsync(current, project, CancellationToken.None), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await dialogs.NotifyAsync(title, RemovalStrings.LifecycleRemoveCheckFailed(exception.Message)).ConfigureAwait(true);
            return;
        }

        var message = new List<string> { RemovalStrings.LifecycleRemoveSessionQuestion(current.Title), RemovalStrings.SessionRemoveBody };
        if (childCount > 0)
        {
            message.Add(RemovalStrings.LifecycleRemoveChildren(childCount));
        }

        if (await dialogs.ChooseAsync(title, string.Join("\n\n", message), [RemovalStrings.LifecycleRemoveRemove, ShellStrings.DialogCancel]).ConfigureAwait(true) != 0)
        {
            return;
        }

        if (await ShowRemovalBusyAsync(title, [current]).ConfigureAwait(true))
        {
            return;
        }

        var outcome = await Task.Run(() => flow.RemoveSessionAsync(current, CancellationToken.None), CancellationToken.None)
            .ConfigureAwait(true);
        ReleaseRemovedSessions(outcome.RemovedSessionIds);
        if (outcome.Warning is { } warning)
        {
            await dialogs.NotifyAsync(title, warning).ConfigureAwait(true);
        }

        if (outcome.Error is { } error)
        {
            await dialogs.NotifyAsync(RemovalStrings.LifecycleRemoveFailedTitle, error).ConfigureAwait(true);
        }

        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// "Remove workspace…" (7.3). With an active session X the only way on is "archive X and remove": X is archived by the
    /// archive guard first, and a later failure keeps the archive and says the directory was not removed. A missing
    /// directory still needs one confirmation and only prunes and removes the records. With <paramref name="report"/>
    /// false (the merge-back caller) a failure is returned instead of shown; a cancel returns null.
    /// </summary>
    private async Task<string?> RemoveWorkspaceAsync(WorkspaceTarget target, string? baseBranch, bool report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(RemovalStrings.LifecycleRemoveUnavailable));
            return report ? null : RemovalStrings.LifecycleRemoveUnavailable;
        }

        async Task<string?> FailAsync(string error)
        {
            if (report)
            {
                await dialogs.NotifyAsync(RemovalStrings.LifecycleRemoveFailedTitle, error).ConfigureAwait(true);
                return null;
            }

            return error;
        }

        var flow = composition.Removal;
        WorkspaceRemovalPlan plan;
        try
        {
            plan = await Task.Run(
                    () => flow.PlanWorkspaceRemovalAsync(target.Project, target.Directory, target.Branch, baseBranch, CancellationToken.None),
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return await FailAsync(RemovalStrings.LifecycleRemoveCheckFailed(exception.Message)).ConfigureAwait(true);
        }

        if (WorkspaceBusy(target.Directory, plan.Sessions) is { } busyBefore)
        {
            return await FailAsync(RemovalStrings.LifecycleRemoveBusy(busyBefore)).ConfigureAwait(true);
        }

        var message = new List<string>
        {
            plan.Missing ? RemovalStrings.LifecycleRemoveWorkspaceMissing : RemovalStrings.WorkspaceTrash(plan.Directory),
        };
        if (plan.Active is { } activeShown)
        {
            message.Add(RemovalStrings.LifecycleRemoveWorkspaceActive(activeShown.Title));
        }

        AppendGuardLines(message, plan.Reasons, plan.UnmergedForks);
        var anyway = plan.Reasons.Count > 0;
        var confirm = plan.Active is { } active
            ? anyway ? RemovalStrings.LifecycleRemoveArchiveAndRemoveAnyway(active.Title) : RemovalStrings.LifecycleRemoveArchiveAndRemove(active.Title)
            : anyway ? RemovalStrings.LifecycleRemoveRemoveAnyway : RemovalStrings.LifecycleRemoveRemove;
        var choice = await dialogs
            .ConfirmWorkspaceRemovalAsync(
                new WorkspaceRemovalDialogRequest(string.Join("\n\n", message), confirm, plan.BranchDeletion),
                CancellationToken.None)
            .ConfigureAwait(true);
        if (choice is null)
        {
            return null;
        }

        // The unsaved-buffer guard of the archive covers the whole directory, so one call (with any open session of the
        // workspace) protects every editor buffer under it.
        var guardId = plan.Active?.Id ?? plan.Sessions.FirstOrDefault(s => sessions.ContainsKey(s.Id))?.Id;
        if (guardId is not null && !await ConfirmArchiveAsync(guardId).ConfigureAwait(true))
        {
            return null;
        }

        if (WorkspaceBusy(target.Directory, plan.Sessions) is { } busyAfter)
        {
            return await FailAsync(RemovalStrings.LifecycleRemoveBusy(busyAfter)).ConfigureAwait(true);
        }

        if (!TryHoldForRemoval(target.Directory, out var held))
        {
            return await FailAsync(RemovalStrings.LifecycleRemoveBusy(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating)).ConfigureAwait(true);
        }

        RemovalOutcome outcome;
        List<SessionInfo> archived = [];
        try
        {
            var (archivedSessions, archiveError) = await ArchiveWorkspaceSessionsAsync(target.Directory).ConfigureAwait(true);
            archived = archivedSessions;
            if (archiveError is not null)
            {
                return await FailAsync(RemovalStrings.LifecycleRemoveArchiveFailed(archiveError)).ConfigureAwait(true);
            }

            if (!plan.Missing)
            {
                ReleaseBeforeTrash(target.Directory);
                if (composition.Editor is { } editor)
                {
                    await editor.Sessions.CloseWorkspaceAsync(target.Directory).ConfigureAwait(true);
                }
            }

            outcome = await Task.Run(() => flow.ExecuteWorkspaceRemovalAsync(plan, choice.DeleteBranch, CancellationToken.None), CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            ReleaseAfterRemoval(target.Directory, held);
        }

        ReleaseRemovedSessions(outcome.RemovedSessionIds);
        var notes = new List<string>();
        if (outcome.Error is { } error)
        {
            // The archive is not rolled back (7.3 step 1). A failure before the directory went says so and why it stayed;
            // one after it is about the sessions only, and the flow's own text names them.
            notes.Add(outcome.DirectoryGone || archived.Count == 0
                ? error
                : RemovalStrings.LifecycleRemoveArchivedNotRemoved(archived[0].Title, error));
        }

        if (outcome.Warning is { } warning)
        {
            notes.Add(warning);
        }

        string? failure = notes.Count == 0 ? null : string.Join("\n\n", notes);
        if (failure is not null && report)
        {
            await dialogs.NotifyAsync(RemovalStrings.LifecycleRemoveFailedTitle, failure).ConfigureAwait(true);
            failure = null;
        }

        if (report)
        {
            await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
        }

        return failure;
    }

    /// <summary>
    /// Archives every live session of the workspace before its directory goes away. Archiving a root hands the workspace to
    /// its newest agent session, so the loop archives that one next and stops only when the branch has no unarchived session
    /// left - which is exactly the condition the removal itself needs. Returns the sessions it archived, or the reason the
    /// chain stopped (the removal then keeps the directory).
    /// </summary>
    private async Task<(List<SessionInfo> Archived, string? Error)> ArchiveWorkspaceSessionsAsync(string directory)
    {
        var catalog = composition.Catalog;
        var archived = new List<SessionInfo>();
        while (true)
        {
            SessionInfo? next;
            try
            {
                IReadOnlyList<SessionInfo> live = await BackgroundRead.RunAsync(
                        token => catalog.QueryAsync(new SessionQuery { Status = SessionStatus.Active }, token),
                        CancellationToken.None)
                    .ConfigureAwait(true);
                next = live.FirstOrDefault(session => RemovalFlow.SameDirectory(RemovalFlow.DirectoryOf(session), directory));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return (archived, exception.Message);
            }

            if (next is null)
            {
                return (archived, null);
            }

            try
            {
                // A root is archived through the handover, so its successor is promoted in the same transaction; an agent
                // session (one whose root is already archived) is archived on its own.
                if (next.ParentSessionId is null)
                {
                    await BackgroundRead.RunAsync(token => catalog.ArchiveAndPromoteAsync(next.Id, null, token), CancellationToken.None)
                        .ConfigureAwait(true);
                }
                else
                {
                    await BackgroundRead.RunAsync(token => catalog.SetStatusAsync(next.Id, SessionStatus.Archived, token), CancellationToken.None)
                        .ConfigureAwait(true);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return (archived, exception.Message);
            }

            archived.Add(next);
            OnSessionArchived(next.Id);
        }
    }

    /// <summary>
    /// "Restore session…" (7.4) of a history session, archived or removed: a missing directory is rebuilt first (a worktree
    /// from its branch, a scratch folder empty), then the session goes back through <see cref="ISessionCatalog.ActivateAsync"/>:
    /// a workspace without an active root gets the restored session as its root (an agent session's own parent becomes
    /// an agent of it, and the parent's other agent sessions follow), and a workspace with an active root gets it as
    /// that root's agent session - a restore never refuses on occupancy; the occupied dialog is the create path's. An existing
    /// directory git no longer treats as a worktree stops the restore with git's reason. A rebuilt directory whose session
    /// stayed read-only says so; the retry finds the directory and skips the rebuild.
    /// </summary>
    internal async Task RestoreSessionAsync(SessionInfo snapshot, ProjectInfo project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(project);
        var title = RemovalStrings.LifecycleRestoreTitle;
        var store = composition.Sessions;
        var current = await BackgroundRead.RunAsync(token => store.GetSessionAsync(snapshot.Id, token), ct).ConfigureAwait(true);
        if (current is null)
        {
            await NotifyOrReportAsync(title, RemovalStrings.LifecycleRemoveChanged).ConfigureAwait(true);
            await RefreshTreesAfterLifecycleAsync(gitChanged: false).ConfigureAwait(true);
            return;
        }

        if (current.Status == SessionStatus.Active)
        {
            await OpenSessionByIdAsync(current.Id, ct).ConfigureAwait(true);
            return;
        }

        // The parent a promoted agent session leaves behind: its tab (a read-only history tab) closes with the promotion.
        var previousParentId = current.ParentSessionId;

        var directory = RemovalFlow.DirectoryOf(current);
        var (rebuilt, rebuildError) = await RebuildHeldAsync(current, project, directory).ConfigureAwait(true);
        if (rebuildError is not null)
        {
            await NotifyOrReportAsync(RemovalStrings.LifecycleRestoreFailedTitle, rebuildError).ConfigureAwait(true);
            await RefreshTreesAfterLifecycleAsync(gitChanged: false).ConfigureAwait(true);
            return;
        }

        // A freshly rebuilt worktree is attached to its branch already; only an existing directory can be stale.
        if (!rebuilt && await RestoreBlockAsync(current, ct).ConfigureAwait(true) is { } block)
        {
            await NotifyOrReportAsync(RemovalStrings.LifecycleRestoreFailedTitle, block).ConfigureAwait(true);
            await RefreshTreesAfterLifecycleAsync(gitChanged: false).ConfigureAwait(true);
            return;
        }

        string? reason = null;
        var catalog = composition.Catalog;
        try
        {
            if (!await BackgroundRead.RunAsync(token => catalog.ActivateAsync(current.Id, token), CancellationToken.None).ConfigureAwait(true))
            {
                reason = RemovalStrings.LifecycleRemoveChanged;
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            reason = exception.Message;
        }

        var after = await BackgroundRead.RunAsync(token => store.GetSessionAsync(current.Id, token), CancellationToken.None).ConfigureAwait(true);
        if (after is { Status: SessionStatus.Active })
        {
            if (after.ParentSessionId is null && previousParentId is { Length: > 0 } demoted)
            {
                // The restore promoted an agent session: the root it hung under is an agent of it now, so the branch's
                // tabs take the roles the store holds.
                await HandOverBranchAsync(demoted, after.Id, keepDemotedTab: false, activateId: after.Id, promotedChangedRole: true, ct)
                    .ConfigureAwait(true);
            }
            else
            {
                if (after.ParentSessionId is { } holderId)
                {
                    // It rejoined the branch as an agent session of the active root: the agent family the store moved with
                    // it follows to that root, in place, and its own tab takes the role its row holds now.
                    await RehomeAgentTabsAsync(holderId, ct).ConfigureAwait(true);
                    if (previousParentId is null)
                    {
                        // It was a root and is an agent session now: the same cache cost a demotion pays.
                        NotifyRoleChanged(after.Id, after.Title, becameRoot: false);
                    }
                }

                await OpenSessionByIdAsync(after.Id, CancellationToken.None).ConfigureAwait(true);
            }

            if (rebuilt && project.Kind == ProjectKind.Repository)
            {
                await NotifyOrReportAsync(title, RemovalStrings.LifecycleRestoreRebuiltWorktree(directory)).ConfigureAwait(true);
            }
        }
        else if (rebuilt)
        {
            await NotifyOrReportAsync(
                    RemovalStrings.LifecycleRestoreFailedTitle,
                    reason is null ? RemovalStrings.LifecycleRestoreNotActivatedCancelled : RemovalStrings.LifecycleRestoreNotActivated(reason))
                .ConfigureAwait(true);
        }
        else if (reason is not null)
        {
            await NotifyOrReportAsync(RemovalStrings.LifecycleRestoreFailedTitle, reason).ConfigureAwait(true);
        }

        // Only a rebuilt directory changed git (a worktree came back); a restore into an existing one changes rows only.
        await RefreshTreesAfterLifecycleAsync(gitChanged: rebuilt).ConfigureAwait(true);
    }

    /// <summary>"Restore workspace…" (7.5): rebuilds the directory only; its sessions stay removed until restored one by one.</summary>
    internal async Task RestoreWorkspaceAsync(WorkspaceTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var removed = await RemovedRootsAtAsync(target, ct).ConfigureAwait(true);
        var probe = removed.Count > 0 ? removed[0] : null;
        if (probe is null)
        {
            await NotifyOrReportAsync(RemovalStrings.LifecycleRestoreFailedTitle, RemovalStrings.LifecycleRemoveChanged).ConfigureAwait(true);
            await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
            return;
        }

        var (rebuilt, error) = await RebuildHeldAsync(probe, target.Project, target.Directory).ConfigureAwait(true);
        await NotifyOrReportAsync(
                error is null ? RemovalStrings.LifecycleRestoreTitle : RemovalStrings.LifecycleRestoreFailedTitle,
                error ?? (rebuilt ? RemovalStrings.LifecycleRestoreWorkspaceRestored(target.Directory) : RemovalStrings.LifecycleRestoreWorkspacePresent(target.Directory)))
            .ConfigureAwait(true);
        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// "Close project…" (7.7), the soft close: refused while any session of the project is busy, handing over, or in an
    /// operation / conflicted workspace; otherwise its runtimes and tabs are released and the registration is closed.
    /// Session states stay as they are, so adding the same path again brings the tree back unchanged.
    /// </summary>
    internal async Task CloseProjectAsync(ProjectInfo project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var title = RemovalStrings.LifecycleCloseTitle;
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(RemovalStrings.LifecycleRemoveUnavailable));
            return;
        }

        if (!await dialogs.ConfirmAsync(title, RemovalStrings.LifecycleCloseQuestion(project.Name), RemovalStrings.LifecycleCloseConfirm, ShellStrings.DialogCancel)
                .ConfigureAwait(true))
        {
            return;
        }

        var catalog = composition.Catalog;
        IReadOnlyList<SessionInfo> members;
        try
        {
            members = await BackgroundRead.RunAsync(
                    token => catalog.QueryAsync(new SessionQuery { ProjectId = project.Id }, token),
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            await dialogs.NotifyAsync(title, RemovalStrings.LifecycleCloseFailed(exception.Message)).ConfigureAwait(true);
            return;
        }

        if (SessionsBusy(members) is { } busy)
        {
            await dialogs.NotifyAsync(title, RemovalStrings.LifecycleCloseBusy(busy)).ConfigureAwait(true);
            return;
        }

        foreach (var member in members)
        {
            if (sessions.ContainsKey(member.Id) && !await ConfirmArchiveAsync(member.Id).ConfigureAwait(true))
            {
                return;
            }
        }

        // The buffer guards awaited dialogs: check again on the UI thread, which owns every busy source.
        if (SessionsBusy(members) is { } busyAfter)
        {
            await dialogs.NotifyAsync(title, RemovalStrings.LifecycleCloseBusy(busyAfter)).ConfigureAwait(true);
            return;
        }

        // The project's live tabs are held while the registry write runs (no turn starts under it); the tabs and runtimes
        // are released only once the project is closed, so a failed close leaves the window as it was.
        var held = new List<SessionWorkspaceViewModel>();
        foreach (var member in members)
        {
            if (sessions.TryGetValue(member.Id, out var view) && !view.IsReadOnlyView && handingOver.Add(member.Id))
            {
                view.IsHandingOver = true;
                held.Add(view);
            }
        }

        string? failure = null;
        var projects = composition.Projects;
        try
        {
            if (!await Task.Run(() => projects.CloseAsync(project.Id, CancellationToken.None), CancellationToken.None).ConfigureAwait(true))
            {
                failure = RemovalStrings.LifecycleCloseFailed(RemovalStrings.LifecycleRemoveChanged);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = RemovalStrings.LifecycleCloseFailed(exception.Message);
        }
        finally
        {
            ReleaseWorkspaceSessions(held);
        }

        if (failure is not null)
        {
            await dialogs.NotifyAsync(title, failure).ConfigureAwait(true);
        }
        else
        {
            foreach (var member in members)
            {
                if (sessions.ContainsKey(member.Id) || openTabs.Contains(member.Id))
                {
                    OnSessionArchived(member.Id);
                }
                else
                {
                    composition.Runtimes.Release(member.Id);
                }
            }

            if (composition.Editor is { } editorServices)
            {
                var closedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { project.RootPath };
                foreach (var member in members)
                {
                    if (member.WorktreePath is { Length: > 0 } worktree)
                    {
                        closedDirs.Add(worktree);
                    }
                }

                foreach (var dir in closedDirs)
                {
                    SuspendFileWatchersUnder(dir);
                    await editorServices.Sessions.CloseWorkspaceAsync(dir).ConfigureAwait(true);
                }
            }
        }

        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
    }

    /// <summary>The workspace removal's dialog lines: the guard's reasons verbatim, then the unmerged forks (7.3 step 2).</summary>
    private static void AppendGuardLines(List<string> message, IReadOnlyList<string> reasons, IReadOnlyList<string> unmergedForks)
    {
        if (reasons.Count > 0)
        {
            message.Add(RemovalStrings.LifecycleRemoveReasons + "\n" + string.Join("\n", reasons.Select(static r => "• " + r)));
        }

        if (unmergedForks.Count > 0)
        {
            message.Add(RemovalStrings.UnmergedForks(unmergedForks));
        }
    }

    /// <summary>Shows why one of <paramref name="candidates"/> cannot be removed now; true when it did.</summary>
    private async Task<bool> ShowRemovalBusyAsync(string title, IReadOnlyList<SessionInfo> candidates)
    {
        if (SessionsBusy(candidates) is not { } busy)
        {
            return false;
        }

        await dialogs!.NotifyAsync(title, RemovalStrings.LifecycleRemoveBusy(busy)).ConfigureAwait(true);
        return true;
    }

    /// <summary>"title: reason, reason" for every busy session (section 2, idle, plus the workspace states); null when none is.</summary>
    private string? SessionsBusy(IEnumerable<SessionInfo> candidates)
    {
        var lines = new List<string>();
        foreach (var candidate in candidates)
        {
            sessions.TryGetValue(candidate.Id, out var view);
            var reasons = HandoverBusyReasons(candidate, view);
            if (reasons.Count > 0)
            {
                lines.Add(candidate.Title + ": " + string.Join(", ", reasons));
            }
        }

        return lines.Count == 0 ? null : string.Join("; ", lines);
    }

    private string? WorkspaceBusy(string directory, IReadOnlyList<SessionInfo> roots)
    {
        if (SessionsBusy(roots) is { } busy)
        {
            return busy;
        }

        var states = composition.WorkspaceStates;
        if (states.IsOperating(directory))
        {
            return HandoverStrings.LifecycleHandoverBusyWorkspaceOperating;
        }

        return states.IsConflicted(directory) ? HandoverStrings.LifecycleHandoverBusyMergeConflict : null;
    }

    /// <summary>
    /// The workspace in the "operation in progress" state with its live tabs held (no turn, fork, merge or sync starts on
    /// it) for the removal; false when another operation already runs there.
    /// </summary>
    private bool TryHoldForRemoval(string directory, out List<SessionWorkspaceViewModel> held)
    {
        held = [];
        if (!composition.WorkspaceStates.TryBeginOperation(directory))
        {
            return false;
        }

        held = HoldWorkspaceSessions(directory);
        NotifyTreeCommandStates();
        return true;
    }

    private void ReleaseAfterRemoval(string directory, List<SessionWorkspaceViewModel> held)
    {
        ReleaseWorkspaceSessions(held);
        composition.WorkspaceStates.EndOperation(directory);
        NotifyTreeCommandStates();
    }

    /// <summary>
    /// Just before a directory goes to the trash, every session view of that workspace leaves the window like an archived
    /// one (its terminals ended, tab closed, runtime released), so no shell or handle of Forge's own keeps the directory
    /// locked and fails the move. The idle checks already passed and the buffer guard ran, so no queued message or unsaved
    /// edit is lost; if the trash still fails, the records stay and the session opens again from the tree.
    /// </summary>
    private void ReleaseBeforeTrash(string directory)
    {
        var key = OccupancyKey.Compute(null, directory);
        var ids = sessions.Values
            .Where(view => OccupancyKey.Compute(null, view.Info.WorktreePath ?? view.Info.WorkspacePath) == key)
            .Select(static view => view.SessionId)
            .ToArray();
        foreach (var id in ids)
        {
            OnSessionArchived(id);
        }

        SuspendFileWatchersUnder(directory);
    }

    private void SuspendFileWatchersUnder(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel { Path.Length: > 0 } file &&
                Path.GetFullPath(file.Path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                file.SuspendExternalWatcher();
            }
        }
    }

    /// <summary>Removed sessions (sub-agent sessions included) leave the window like archived ones: tab closed, view and runtime released.</summary>
    private void ReleaseRemovedSessions(IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
        {
            OnSessionArchived(id);
        }
    }

    /// <summary>The rebuild of 7.4 step 1 with the directory in the "operation in progress" state while git runs.</summary>
    private async Task<(bool Rebuilt, string? Error)> RebuildHeldAsync(SessionInfo session, ProjectInfo project, string directory)
    {
        var states = composition.WorkspaceStates;
        if (!states.TryBeginOperation(directory))
        {
            return (false, RemovalStrings.LifecycleRemoveBusy(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating));
        }

        NotifyTreeCommandStates();
        try
        {
            var flow = composition.Removal;
            return await Task.Run(() => flow.RebuildDirectoryAsync(session, project, CancellationToken.None), CancellationToken.None)
                .ConfigureAwait(true);
        }
        finally
        {
            states.EndOperation(directory);
            NotifyTreeCommandStates();
        }
    }

    /// <summary>The removed (Deleted) root sessions whose directory is <paramref name="target"/>'s, read after the click.</summary>
    private async Task<IReadOnlyList<SessionInfo>> RemovedRootsAtAsync(WorkspaceTarget target, CancellationToken ct)
    {
        var catalog = composition.Catalog;
        var key = OccupancyKey.Compute(target.Directory, target.Directory);
        try
        {
            var history = await BackgroundRead.RunAsync(
                    token => catalog.ListHistoryAsync(new SessionQuery { ProjectId = target.Project.Id }, token),
                    ct)
                .ConfigureAwait(true);
            return history
                .Where(s => s.ParentSessionId is null
                            && s.Status == SessionStatus.Deleted
                            && string.Equals(OccupancyKey.Compute(s.WorktreePath, s.WorkspacePath), key, StringComparison.Ordinal))
                .ToArray();
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"could not list the removed sessions: {exception.Message}");
            await NotifyOrReportAsync(RemovalStrings.LifecycleRestoreTitle, exception.Message).ConfigureAwait(true);
            return [];
        }
    }
}
