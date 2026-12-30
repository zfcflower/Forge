using Forge.Abstractions;
using Forge.IO;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

internal enum ForgeGuardReasonKind
{
    Change,
    Prunable,
    Unregistered,
    Unverified,
    ChangesUnchecked,
    CheckFailed,
}

internal sealed record ForgeGuardReason(string Text, ForgeGuardReasonKind Kind)
{
    public bool Covers(ForgeGuardReason now) => now.Kind switch
    {
        ForgeGuardReasonKind.Change => Kind == ForgeGuardReasonKind.Change
                                        && string.Equals(Text, now.Text, StringComparison.Ordinal),
        ForgeGuardReasonKind.ChangesUnchecked => Kind is ForgeGuardReasonKind.ChangesUnchecked or ForgeGuardReasonKind.CheckFailed,
        _ => Kind == now.Kind,
    };
}

internal sealed record ForgeWorkspaceBranchDeletion(string Branch, string? BlockedReason)
{
    public bool Allowed => BlockedReason is null;
}

internal sealed record ForgeWorkspaceRemovalPlan(
    bool Missing,
    IReadOnlyList<ForgeGuardReason> Guard,
    IReadOnlyList<SessionInfo> Sessions,
    SessionInfo? Active,
    IReadOnlyList<string> UnmergedForks,
    ForgeWorkspaceBranchDeletion? BranchDeletion);

internal sealed record ForgeMergeCommit(string ShortId, string Subject);

internal sealed record ForgeMergePreview(
    bool MergeBack,
    string ForkBranch,
    string SourceBranch,
    string? TargetDirectory,
    IReadOnlyList<ForgeMergeCommit> Commits,
    int CommitCount,
    bool AlreadyDone,
    string? Error)
{
    public string TargetBranch => MergeBack ? SourceBranch : ForkBranch;
    public string Revision => MergeBack ? ForkBranch : SourceBranch;
}

internal enum ForgeMergeOutcomeKind
{
    Merged,
    Conflict,
    Failed,
}

internal sealed record ForgeMergeResult(ForgeMergeOutcomeKind Kind, string Message);

internal sealed partial class ForgeBackendService
{
    private const int MergePreviewCommitLimit = 50;

    private static string SidebarTrashName =>
        OperatingSystem.IsMacOS() ? ForgeSidebarText.TrashMac()
        : OperatingSystem.IsWindows() ? ForgeSidebarText.TrashWindows()
        : ForgeSidebarText.TrashLinux();

    private static string SidebarSessionDirectory(SessionInfo session) =>
        session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath;

    private static List<SessionInfo> SidebarRootsAt(string directory, IReadOnlyList<SessionInfo> all)
    {
        var roots = new List<SessionInfo>();
        for (var i = 0; i < all.Count; i++)
        {
            var session = all[i];
            if (session.ParentSessionId is null && SameDirectory(SidebarSessionDirectory(session), directory))
            {
                roots.Add(session);
            }
        }

        return roots;
    }

    private static bool SamePathSafe(string left, string right)
    {
        try
        {
            return WorkspacePath.SamePath(left, right);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsRemovableSidebarWorkspace(ProjectInfo project, string directory) =>
        project.Kind == ProjectKind.Repository
        && !string.IsNullOrWhiteSpace(directory)
        && !SameDirectory(directory, project.RootPath)
        && !SamePathSafe(directory, project.RootPath);

    private static bool IsSidebarCheckFailure(Exception exception, CancellationToken ct) =>
        exception is GitException
            or IOException
            or System.ComponentModel.Win32Exception
            or TimeoutException
            or UnauthorizedAccessException
        || exception is OperationCanceledException && !ct.IsCancellationRequested;

    private static GitWorktree? FindSidebarWorktree(IReadOnlyList<GitWorktree> list, string directory)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (SameDirectory(list[i].Path, directory))
            {
                return list[i];
            }
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (SamePathSafe(list[i].Path, directory))
            {
                return list[i];
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<ForgeGuardReason>> GuardSidebarWorktreeAsync(
        string repositoryRoot,
        string directory,
        string? baseBranch,
        CancellationToken ct)
    {
        IReadOnlyList<GitWorktree>? list = null;
        string? listFailure = null;
        try
        {
            list = await _git.ListWorktreesAsync(repositoryRoot, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsSidebarCheckFailure(exception, ct))
        {
            ForgeLog.Warn("tree", $"could not list the worktrees of '{repositoryRoot}': {exception.Message}");
            listFailure = exception.Message;
        }

        if (list is { Count: > 0 })
        {
            var entry = FindSidebarWorktree(list, directory);
            if (entry is null)
            {
                return [new ForgeGuardReason(ForgeSidebarText.RemoveGuardUnregistered(), ForgeGuardReasonKind.Unregistered)];
            }

            if (entry.IsPrunable)
            {
                var reason = string.IsNullOrWhiteSpace(entry.PrunableReason) ? "-" : entry.PrunableReason;
                return [new ForgeGuardReason(ForgeSidebarText.RemoveGuardPrunable(reason), ForgeGuardReasonKind.Prunable)];
            }

            return await CheckSidebarWorktreeRemovableAsync(repositoryRoot, directory, baseBranch, entry, ct).ConfigureAwait(false);
        }

        var checkedReasons = await CheckSidebarWorktreeRemovableAsync(repositoryRoot, directory, baseBranch, null, ct).ConfigureAwait(false);
        var checkedList = new List<ForgeGuardReason>(checkedReasons.Count + 1)
        {
            new(
                ForgeSidebarText.RemoveGuardUnverified(listFailure ?? ForgeSidebarText.RemoveWorktreeListEmpty()),
                ForgeGuardReasonKind.Unverified),
        };
        checkedList.AddRange(checkedReasons);
        return checkedList;
    }

    private async Task<IReadOnlyList<ForgeGuardReason>> CheckSidebarWorktreeRemovableAsync(
        string repositoryRoot,
        string directory,
        string? baseBranch,
        GitWorktree? entry,
        CancellationToken ct)
    {
        string failure;
        try
        {
            var reasons = await _worktrees.CheckRemovableAsync(repositoryRoot, directory, baseBranch, ct).ConfigureAwait(false);
            var mapped = new List<ForgeGuardReason>(reasons.Count);
            for (var i = 0; i < reasons.Count; i++)
            {
                mapped.Add(new ForgeGuardReason(reasons[i], ForgeGuardReasonKind.Change));
            }

            return mapped;
        }
        catch (Exception exception) when (IsSidebarCheckFailure(exception, ct))
        {
            ForgeLog.Warn("tree", $"could not check '{directory}' for removal: {exception.Message}");
            failure = exception.Message;
        }

        if (entry is { HeadCommit: { Length: > 0 } head })
        {
            try
            {
                var commits = await _worktrees.CheckCommitsAsync(repositoryRoot, head, entry.IsDetached, baseBranch, ct).ConfigureAwait(false);
                var mapped = new List<ForgeGuardReason>(commits.Count + 1)
                {
                    new(ForgeSidebarText.RemoveGuardChangesUnchecked(failure), ForgeGuardReasonKind.ChangesUnchecked),
                };
                for (var i = 0; i < commits.Count; i++)
                {
                    mapped.Add(new ForgeGuardReason(commits[i], ForgeGuardReasonKind.Change));
                }

                return mapped;
            }
            catch (Exception exception) when (IsSidebarCheckFailure(exception, ct))
            {
                ForgeLog.Warn("tree", $"could not check the commits of '{directory}' from '{repositoryRoot}': {exception.Message}");
            }
        }

        return [new ForgeGuardReason(ForgeSidebarText.RemoveGuardCheckFailed(failure), ForgeGuardReasonKind.CheckFailed)];
    }

    private async Task<ForgeWorkspaceBranchDeletion> DecideSidebarBranchDeletionAsync(
        string repositoryRoot,
        string branch,
        CancellationToken ct)
    {
        try
        {
            var defaultBranch = await _git.GetDefaultBranchAsync(repositoryRoot, ct).ConfigureAwait(false);
            if (GitBranchNames.IsDefault(branch, defaultBranch))
            {
                return new ForgeWorkspaceBranchDeletion(branch, ForgeSidebarText.RemoveBranchDefault(branch));
            }

            var branches = await _git.GetBranchesAsync(repositoryRoot, includeRemote: false, ct).ConfigureAwait(false);
            string? upstream = null;
            for (var i = 0; i < branches.Count; i++)
            {
                if (string.Equals(branches[i].Name, branch, StringComparison.Ordinal))
                {
                    upstream = branches[i].Upstream;
                    break;
                }
            }

            var merged = await _git.IsAncestorAsync(repositoryRoot, branch, upstream ?? "HEAD", ct).ConfigureAwait(false);
            return merged
                ? new ForgeWorkspaceBranchDeletion(branch, null)
                : new ForgeWorkspaceBranchDeletion(branch, ForgeSidebarText.RemoveBranchUnmerged());
        }
        catch (Exception exception) when (IsSidebarCheckFailure(exception, ct) || exception is ArgumentException or InvalidOperationException)
        {
            ForgeLog.Warn("tree", $"could not decide whether the branch '{branch}' can be deleted: {exception.Message}");
            return new ForgeWorkspaceBranchDeletion(branch, ForgeSidebarText.RemoveBranchUnverifiable(exception.Message));
        }
    }

    private async Task<IReadOnlyList<string>> SidebarUnmergedForksAsync(
        ProjectInfo project,
        string branch,
        string directory,
        IReadOnlyList<SessionInfo> all,
        CancellationToken ct)
    {
        var forkBranches = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < all.Count; i++)
        {
            var session = all[i];
            if (session.ParentSessionId is null
                && string.Equals(session.ForkOfBranch, branch, StringComparison.Ordinal)
                && session.Branch is { Length: > 0 } forkBranch
                && !SameDirectory(SidebarSessionDirectory(session), directory)
                && seen.Add(forkBranch))
            {
                forkBranches.Add(forkBranch);
            }
        }

        var unmerged = new List<string>();
        for (var i = 0; i < forkBranches.Count; i++)
        {
            var fork = forkBranches[i];
            bool merged;
            try
            {
                merged = await _git.IsAncestorAsync(project.RootPath, fork, branch, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsSidebarCheckFailure(exception, ct) || exception is ArgumentException or InvalidOperationException)
            {
                ForgeLog.Warn("tree", $"could not tell whether '{fork}' is merged into '{branch}': {exception.Message}");
                merged = false;
            }

            if (!merged)
            {
                unmerged.Add(fork);
            }
        }

        return unmerged;
    }

    public async Task<(bool Ok, ForgeWorkspaceRemovalPlan? Plan, string Message)> PlanWorkspaceRemovalAsync(
        ProjectInfo project,
        string directory,
        string? branch,
        string? baseBranch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            if (!IsRemovableSidebarWorkspace(project, directory))
            {
                return (false, null, ForgeSidebarText.RemoveRootRefused(directory));
            }

            var all = await AllSidebarSessionsAsync(project.Id, ct).ConfigureAwait(false);
            var roots = SidebarRootsAt(directory, all);
            var missing = !Directory.Exists(directory);
            IReadOnlyList<ForgeGuardReason> guard = missing
                ? []
                : await GuardSidebarWorktreeAsync(project.RootPath, directory, baseBranch, ct).ConfigureAwait(false);
            var forks = branch is { Length: > 0 }
                ? await SidebarUnmergedForksAsync(project, branch, directory, all, ct).ConfigureAwait(false)
                : [];
            var branchDeletion = branch is { Length: > 0 }
                ? await DecideSidebarBranchDeletionAsync(project.RootPath, branch, ct).ConfigureAwait(false)
                : null;
            return (true, new ForgeWorkspaceRemovalPlan(
                missing,
                guard,
                roots,
                roots.Find(static session => session.Status == SessionStatus.Active),
                forks,
                branchDeletion), string.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (false, null, ForgeSidebarText.RemoveCheckFailed(exception.Message));
        }
    }

    private async Task<string?> NewSidebarGuardReasonsAsync(
        string repositoryRoot,
        string directory,
        string? baseBranch,
        IReadOnlyList<ForgeGuardReason> shown,
        CancellationToken ct)
    {
        IReadOnlyList<ForgeGuardReason> now;
        try
        {
            now = await GuardSidebarWorktreeAsync(repositoryRoot, directory, baseBranch, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var reason = exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message;
            return ForgeSidebarText.RemoveCheckFailed(reason);
        }

        var grown = new List<string>();
        for (var i = 0; i < now.Count; i++)
        {
            var covered = false;
            for (var j = 0; j < shown.Count; j++)
            {
                if (shown[j].Covers(now[i]))
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
            {
                grown.Add("• " + now[i].Text);
            }
        }

        return grown.Count == 0 ? null : ForgeSidebarText.RemoveReasonsGrew(string.Join("\n", grown));
    }

    private static async Task<string?> RecycleSidebarWorkspaceAsync(
        string directory,
        bool missing,
        CancellationToken ct)
    {
        if (!missing)
        {
            try
            {
                await SharedTrash.MoveToTrashAsync(NormalizeDirectory(directory), ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                var reason = exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message;
                return ForgeSidebarText.RemoveTrashFailed(SidebarTrashName, reason);
            }
        }

        return null;
    }

    private async Task TryPruneSidebarWorktreeAsync(string repositoryRoot)
    {
        try
        {
            await _worktrees.PruneAsync(repositoryRoot, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("tree", $"git worktree prune in '{repositoryRoot}' failed: {exception.Message}");
        }
    }

    private async Task<string?> DeleteSidebarBranchAsync(string repositoryRoot, string branch, CancellationToken ct)
    {
        try
        {
            await _git.DeleteBranchAsync(repositoryRoot, branch, force: false, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var reason = exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message;
            ForgeLog.Warn("tree", $"could not delete the branch '{branch}' of the removed workspace: {reason}");
            return ForgeSidebarText.RemoveBranchFailed(branch, reason);
        }
    }

    public async Task<(bool Ok, string Message)> RemoveWorkspaceWithPlanAsync(
        ProjectInfo project,
        string directory,
        string? branch,
        string? baseBranch,
        bool planMissing,
        bool deleteBranch,
        IReadOnlyList<ForgeGuardReason> shownGuard,
        ForgeWorkspaceBranchDeletion? branchDeletion,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            if (!IsRemovableSidebarWorkspace(project, directory))
            {
                return (false, ForgeSidebarText.RemoveRootRefused(directory));
            }

            var all = await AllSidebarSessionsAsync(project.Id, ct).ConfigureAwait(false);
            string? archivedTitle = null;
            var archivedAny = false;
            for (var i = 0; i < all.Count; i++)
            {
                var session = all[i];
                if (session.Status != SessionStatus.Active || !SameDirectory(SidebarSessionDirectory(session), directory))
                {
                    continue;
                }

                try
                {
                    await _sessions.SetStatusAsync(session.Id, SessionStatus.Archived, ct).ConfigureAwait(false);
                    archivedAny = true;
                    archivedTitle ??= session.Title;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    var reason = exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message;
                    return (false, ForgeSidebarText.RemoveArchiveFailed(reason));
                }
            }

            if (archivedAny)
            {
                all = await AllSidebarSessionsAsync(project.Id, ct).ConfigureAwait(false);
            }

            var roots = SidebarRootsAt(directory, all);
            if (roots.Exists(static session => session.Status == SessionStatus.Active))
            {
                return (false, ForgeSidebarText.RemoveChanged());
            }

            var missing = !Directory.Exists(directory);
            if (planMissing && !missing)
            {
                return (false, ForgeSidebarText.RemoveChanged());
            }

            if (!missing
                && await NewSidebarGuardReasonsAsync(project.RootPath, directory, baseBranch, shownGuard, ct).ConfigureAwait(false) is { } grown)
            {
                return (false, archivedTitle is null ? grown : ForgeSidebarText.RemoveArchivedNotRemoved(archivedTitle, grown));
            }

            if (await RecycleSidebarWorkspaceAsync(directory, missing, ct).ConfigureAwait(false) is { } failure)
            {
                return (false, archivedTitle is null ? failure : ForgeSidebarText.RemoveArchivedNotRemoved(archivedTitle, failure));
            }

            await TryPruneSidebarWorktreeAsync(project.RootPath).ConfigureAwait(false);
            var warnings = new List<string>();
            if (deleteBranch && branchDeletion is { Allowed: true } deletion)
            {
                if (await DeleteSidebarBranchAsync(project.RootPath, deletion.Branch, ct).ConfigureAwait(false) is { } branchWarning)
                {
                    warnings.Add(branchWarning);
                }
            }

            roots.Sort(static (left, right) => right.LastActiveAt.CompareTo(left.LastActiveAt));
            var errors = new List<string>();
            for (var i = 0; i < roots.Count; i++)
            {
                var (_, purgeWarning, purgeError) = await PurgeSidebarSessionAsync(roots[i], ct).ConfigureAwait(false);
                if (purgeWarning is not null)
                {
                    warnings.Add(purgeWarning);
                }

                if (purgeError is not null)
                {
                    errors.Add(purgeError);
                }
            }

            if (errors.Count > 0)
            {
                var message = string.Join("\n", errors.Distinct(StringComparer.Ordinal));
                return (false, warnings.Count == 0 ? message : message + "\n\n" + string.Join("\n", warnings));
            }

            return (true, warnings.Count == 0 ? string.Empty : string.Join("\n", warnings.Distinct(StringComparer.Ordinal)));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (false, exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message);
        }
        finally
        {
            InvalidateSidebarGitState();
        }
    }

    public async Task<(bool Ok, string Message)> RemoveWorkspaceAsync(
        ProjectInfo project,
        string directory,
        bool deleteBranch,
        CancellationToken ct = default)
    {
        var planned = await PlanWorkspaceRemovalAsync(project, directory, null, null, ct).ConfigureAwait(false);
        if (!planned.Ok || planned.Plan is null)
        {
            return (false, planned.Message);
        }

        return await RemoveWorkspaceWithPlanAsync(
            project,
            directory,
            null,
            null,
            planned.Plan.Missing,
            deleteBranch,
            planned.Plan.Guard,
            planned.Plan.BranchDeletion,
            ct).ConfigureAwait(false);
    }

    public async Task<ForgeMergePreview> PrepareMergeAsync(
        ProjectInfo project,
        string forkDirectory,
        string? forkBranch,
        string sourceBranch,
        string? forkBaseSha,
        bool mergeBack,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            var repository = project.RootPath;
            var worktrees = await _git.ListWorktreesAsync(repository, ct).ConfigureAwait(false);
            GitWorktree? forkEntry = null;
            for (var i = 0; i < worktrees.Count; i++)
            {
                if (!worktrees[i].IsPrunable && SameDirectory(worktrees[i].Path, forkDirectory))
                {
                    forkEntry = worktrees[i];
                    break;
                }
            }

            var resolvedFork = forkEntry?.Branch ?? forkBranch;
            if (string.IsNullOrWhiteSpace(resolvedFork)
                || await _git.RevParseAsync(repository, "refs/heads/" + resolvedFork + "^{commit}", ct).ConfigureAwait(false) is null)
            {
                return new ForgeMergePreview(
                    mergeBack,
                    resolvedFork ?? string.Empty,
                    sourceBranch,
                    null,
                    [],
                    0,
                    false,
                    ForgeSidebarText.MergeForkMissing(resolvedFork ?? forkDirectory));
            }

            var sourceExists = await _git.RevParseAsync(repository, "refs/heads/" + sourceBranch + "^{commit}", ct).ConfigureAwait(false) is not null;
            if (mergeBack)
            {
                GitWorktree? target = null;
                for (var i = 0; i < worktrees.Count; i++)
                {
                    if (!worktrees[i].IsPrunable
                        && !worktrees[i].IsBare
                        && string.Equals(worktrees[i].Branch, sourceBranch, StringComparison.Ordinal))
                    {
                        target = worktrees[i];
                        break;
                    }
                }

                if (target is null || !sourceExists)
                {
                    return new ForgeMergePreview(mergeBack, resolvedFork, sourceBranch, null, [], 0, false, null);
                }

                if (await _git.IsAncestorAsync(repository, resolvedFork, sourceBranch, ct).ConfigureAwait(false))
                {
                    return new ForgeMergePreview(mergeBack, resolvedFork, sourceBranch, target.Path, [], 0, true, null);
                }

                var from = string.IsNullOrWhiteSpace(forkBaseSha) ? sourceBranch : forkBaseSha;
                var commits = await _git.GetLogAsync(
                    repository,
                    new GitLogOptions { Revision = from + ".." + resolvedFork, Limit = MergePreviewCommitLimit },
                    ct).ConfigureAwait(false);
                var count = await _git.CountCommitsAheadAsync(repository, resolvedFork, from, ct).ConfigureAwait(false);
                return new ForgeMergePreview(
                    mergeBack,
                    resolvedFork,
                    sourceBranch,
                    target.Path,
                    MapMergeCommits(commits),
                    Math.Max(count, commits.Count),
                    false,
                    null);
            }

            if (!sourceExists)
            {
                return new ForgeMergePreview(
                    mergeBack,
                    resolvedFork,
                    sourceBranch,
                    null,
                    [],
                    0,
                    false,
                    ForgeSidebarText.MergeSourceMissing(sourceBranch));
            }

            if (forkEntry is null)
            {
                return new ForgeMergePreview(
                    mergeBack,
                    resolvedFork,
                    sourceBranch,
                    null,
                    [],
                    0,
                    false,
                    ForgeSidebarText.MergeForkMissing(resolvedFork));
            }

            if (await _git.IsAncestorAsync(repository, sourceBranch, resolvedFork, ct).ConfigureAwait(false))
            {
                return new ForgeMergePreview(mergeBack, resolvedFork, sourceBranch, forkEntry.Path, [], 0, true, null);
            }

            var incoming = await _git.GetLogAsync(
                repository,
                new GitLogOptions { Revision = resolvedFork + ".." + sourceBranch, Limit = MergePreviewCommitLimit },
                ct).ConfigureAwait(false);
            var total = await _git.CountCommitsAheadAsync(repository, sourceBranch, resolvedFork, ct).ConfigureAwait(false);
            return new ForgeMergePreview(
                mergeBack,
                resolvedFork,
                sourceBranch,
                forkEntry.Path,
                MapMergeCommits(incoming),
                Math.Max(total, incoming.Count),
                false,
                null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return new ForgeMergePreview(
                mergeBack,
                forkBranch ?? string.Empty,
                sourceBranch,
                null,
                [],
                0,
                false,
                ForgeSidebarText.MergePreviewFailed(exception.Message));
        }
    }

    private static IReadOnlyList<ForgeMergeCommit> MapMergeCommits(IReadOnlyList<GitCommit> commits)
    {
        var mapped = new List<ForgeMergeCommit>(commits.Count);
        for (var i = 0; i < commits.Count; i++)
        {
            mapped.Add(new ForgeMergeCommit(commits[i].ShortId, commits[i].Subject));
        }

        return mapped;
    }

    public async Task<ForgeMergeResult> ExecuteMergeAsync(
        string targetDirectory,
        string targetBranch,
        string revision,
        CancellationToken ct = default)
    {
        try
        {
            var worktrees = await _git.ListWorktreesAsync(targetDirectory, CancellationToken.None).ConfigureAwait(false);
            GitWorktree? entry = null;
            for (var i = 0; i < worktrees.Count; i++)
            {
                if (!worktrees[i].IsPrunable && SameDirectory(worktrees[i].Path, targetDirectory))
                {
                    entry = worktrees[i];
                    break;
                }
            }

            if (entry is null || !string.Equals(entry.Branch, targetBranch, StringComparison.Ordinal))
            {
                return new ForgeMergeResult(
                    ForgeMergeOutcomeKind.Failed,
                    ForgeSidebarText.MergeTargetMoved(targetDirectory, targetBranch));
            }

            var result = await _git.MergeAsync(targetDirectory, revision, noFastForward: true, CancellationToken.None).ConfigureAwait(false);
            if (result.Success)
            {
                return new ForgeMergeResult(
                    ForgeMergeOutcomeKind.Merged,
                    ForgeSidebarText.MergeMerged(revision, targetBranch));
            }

            if (result.Failure == GitRemoteFailureKind.Conflict
                || await _git.HasMergeInProgressAsync(targetDirectory, CancellationToken.None).ConfigureAwait(false))
            {
                return new ForgeMergeResult(
                    ForgeMergeOutcomeKind.Conflict,
                    ForgeSidebarText.MergeConflict(targetDirectory));
            }

            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.Message : result.StandardError.Trim();
            return new ForgeMergeResult(
                ForgeMergeOutcomeKind.Failed,
                result.Failure == GitRemoteFailureKind.DirtyWorkTree
                    ? ForgeSidebarText.MergeDirtyRefused(detail)
                    : ForgeSidebarText.MergeFailed(detail));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return new ForgeMergeResult(ForgeMergeOutcomeKind.Failed, ForgeSidebarText.MergeFailed(exception.Message));
        }
        finally
        {
            InvalidateSidebarGitState();
        }
    }

    public async Task<(bool Ok, string Message)> AbortMergeAsync(string directory, CancellationToken ct = default)
    {
        try
        {
            await _git.AbortMergeAsync(directory, ct).ConfigureAwait(false);
            return (true, ForgeSidebarText.MergeAborted());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return (false, ForgeSidebarText.MergeAbortFailed(exception.Message));
        }
        finally
        {
            InvalidateSidebarGitState();
        }
    }

    public async Task<string?> PushForkAsync(string repositoryRoot, string forkBranch, CancellationToken ct = default)
    {
        try
        {
            var result = await _git.PushAsync(
                repositoryRoot,
                new GitPushOptions { Branch = forkBranch, SetUpstream = true },
                null,
                ct).ConfigureAwait(false);
            return result.Success
                ? null
                : ForgeSidebarText.MergePushFailed(string.IsNullOrWhiteSpace(result.StandardError) ? result.Message : result.StandardError.Trim());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return ForgeSidebarText.MergePushFailed(exception.Message);
        }
    }
}
