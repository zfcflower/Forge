using System.Collections.Concurrent;
using System.Globalization;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Backend;

internal sealed record ForgeLinkableWorkspace(
    string Path,
    string? Branch,
    bool IsDetached,
    string? DisabledReason);

internal sealed record ForgeBranchChoice(
    string Name,
    string RefName,
    bool IsRemote,
    bool IsDefault);

internal sealed record ForgeWorkspaceBranchList(
    IReadOnlyList<ForgeBranchChoice> Branches,
    string? DefaultBranch);

internal sealed partial class ForgeBackendService
{
    private static readonly Lazy<string?> ResolvedVsCode = new(ResolveVsCodeExecutable, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static bool HasVsCode => ResolvedVsCode.Value is not null;

    private static string? ResolveVsCodeExecutable()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "code.cmd", "code.exe" } : new[] { "code" };
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length == 0)
        {
            return null;
        }

        var installed = Path.Combine(local, "Programs", "Microsoft VS Code", "bin", "code.cmd");
        return File.Exists(installed) ? installed : null;
    }

    private static string NormalizeDirectory(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static bool SameDirectory(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && string.Equals(NormalizeDirectory(left), NormalizeDirectory(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? FindGitConfig(string workingDirectory)
    {
        try
        {
            for (var directory = new DirectoryInfo(workingDirectory); directory is not null; directory = directory.Parent)
            {
                var dotGit = Path.Combine(directory.FullName, ".git");
                string? common = null;
                if (Directory.Exists(dotGit))
                {
                    common = dotGit;
                }
                else if (File.Exists(dotGit))
                {
                    string? line = null;
                    foreach (var candidate in File.ReadLines(dotGit))
                    {
                        if (candidate.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                        {
                            line = candidate;
                            break;
                        }
                    }

                    if (line is not null)
                    {
                        var gitDir = Path.GetFullPath(Path.Combine(directory.FullName, line["gitdir:".Length..].Trim()));
                        var commonFile = Path.Combine(gitDir, "commondir");
                        common = File.Exists(commonFile)
                            ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonFile).Trim()))
                            : gitDir;
                    }
                }

                if (common is not null)
                {
                    var config = Path.Combine(common, "config");
                    return File.Exists(config) ? config : null;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ForgeLog.Warn("tree", $"could not locate the git config below '{workingDirectory}': {exception.Message}");
        }

        return null;
    }

    private static bool ConfigHasRemote(string configPath)
    {
        try
        {
            foreach (var raw in File.ReadLines(configPath))
            {
                var line = raw.AsSpan().TrimStart();
                if (line.Length > 8 && line[0] == '[' && line[1..].StartsWith("remote", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = line[7..].TrimStart();
                    if (rest.Length > 0 && (rest[0] == '"' || (rest[0] == '.' && line[7] == '.')))
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("tree", $"could not read the git config '{configPath}': {exception.Message}");
        }

        return false;
    }

    private static bool ProjectIsRemoteless(string rootPath)
    {
        var config = FindGitConfig(rootPath);
        return config is not null && !ConfigHasRemote(config);
    }

    private static readonly TimeSpan SidebarRemoteProbeTimeout = TimeSpan.FromSeconds(3);

    private async Task<HashSet<string>> ProbeRemotelessProjectsAsync(
        IReadOnlyList<ProjectInfo> projects,
        CancellationToken ct)
    {
        var probes = new List<(string Id, Task<bool> Remoteless)>();
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            if (project.Kind != ProjectKind.Repository
                || CachedSidebarCheckoutState(project.RootPath) is not { ReadOk: true, Head.Kind: not GitHeadKind.NotRepository })
            {
                continue;
            }

            var root = project.RootPath;
            probes.Add((project.Id, Task.Run(() => ProjectIsRemoteless(root), CancellationToken.None)));
        }

        if (probes.Count > 0)
        {
            try
            {
                await Task.WhenAll(probes.Select(static probe => probe.Remoteless))
                    .WaitAsync(SidebarRemoteProbeTimeout, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"a remote probe did not finish: {exception.Message}");
            }
        }

        var remoteless = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < probes.Count; i++)
        {
            if (probes[i].Remoteless.IsCompletedSuccessfully && probes[i].Remoteless.Result)
            {
                remoteless.Add(probes[i].Id);
            }
        }

        return remoteless;
    }

    private async Task<IReadOnlyList<ForgeProjectSnapshot>> BuildProjectSnapshotsAsync(
        IReadOnlyList<ProjectInfo> projects,
        SidebarGitReadState readState,
        CancellationToken ct)
    {
        var live = await _sessions.QueryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        var history = await _sessions.ListHistoryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        var allSessions = new List<SessionInfo>(live.Count + history.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < live.Count; i++)
        {
            if (seen.Add(live[i].Id))
            {
                allSessions.Add(live[i]);
            }
        }

        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Status == SessionStatus.Deleted && seen.Add(history[i].Id))
            {
                allSessions.Add(history[i]);
            }
        }

        await StampSubAgentSessionsAsync(allSessions, ct).ConfigureAwait(false);

        var perProject = new List<SessionInfo>[projects.Count];
        for (var i = 0; i < perProject.Length; i++)
        {
            perProject[i] = [];
        }

        for (var p = 0; p < projects.Count; p++)
        {
            var project = projects[p];
            var list = perProject[p];
            for (var s = 0; s < allSessions.Count; s++)
            {
                var session = allSessions[s];
                if (string.Equals(session.ProjectId, project.Id, StringComparison.Ordinal))
                {
                    list.Add(session);
                }
            }
        }

        var repositoryRoots = new HashSet<string>(PathComparer);
        var linkedPathsByRoot = new Dictionary<string, HashSet<string>>(PathComparer);
        for (var p = 0; p < projects.Count; p++)
        {
            var project = projects[p];
            if (project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            repositoryRoots.Add(project.RootPath);
            var linked = new HashSet<string>(PathComparer);
            linkedPathsByRoot[project.RootPath] = linked;
            var sessions = perProject[p];
            for (var s = 0; s < sessions.Count; s++)
            {
                var session = sessions[s];
                if (session.ParentSessionId is null
                    && session.WorktreePath is { Length: > 0 } path
                    && !SameDirectory(path, project.RootPath))
                {
                    linked.Add(path);
                }
            }
        }

        var defaultBranches = new ConcurrentDictionary<string, string?>(PathComparer);
        var worktreeLists = new ConcurrentDictionary<string, IReadOnlyList<GitWorktree>?>(PathComparer);
        var readPhases = new List<Func<CancellationToken, Task>>();
        foreach (var project in projects)
        {
            if (project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            var root = project.RootPath;
            var linked = linkedPathsByRoot[root];
            readPhases.Add(async token =>
            {
                defaultBranches[root] = await ReadSidebarDefaultBranchAsync(root, readState, token).ConfigureAwait(false);
            });
            readPhases.Add(async token =>
            {
                worktreeLists[root] = await ReadSidebarWorktreeListAsync(root, linked, readState, token).ConfigureAwait(false);
            });
        }

        await RunSidebarGitReadsAsync(readPhases, ct).ConfigureAwait(false);

        var readDirectories = new HashSet<string>(PathComparer);
        foreach (var project in projects)
        {
            if (project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            readDirectories.Add(project.RootPath);
        }

        for (var p = 0; p < projects.Count; p++)
        {
            var project = projects[p];
            if (project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            var sessions = perProject[p];
            for (var s = 0; s < sessions.Count; s++)
            {
                var session = sessions[s];
                if (session.ParentSessionId is not null)
                {
                    continue;
                }

                var directory = string.IsNullOrEmpty(session.WorktreePath) ? project.RootPath : session.WorktreePath!;
                if (SameDirectory(directory, project.RootPath) || session.Status == SessionStatus.Deleted)
                {
                    continue;
                }

                if (Directory.Exists(directory))
                {
                    readDirectories.Add(directory);
                }
            }
        }

        foreach (var pair in worktreeLists)
        {
            if (pair.Value is not { } list)
            {
                continue;
            }

            for (var i = 0; i < list.Count; i++)
            {
                var worktree = list[i];
                if (!worktree.IsBare
                    && !worktree.IsLocked
                    && !SameDirectory(worktree.Path, pair.Key)
                    && Directory.Exists(worktree.Path))
                {
                    readDirectories.Add(worktree.Path);
                }
            }
        }

        var stateReads = new List<Func<CancellationToken, Task>>(readDirectories.Count);
        foreach (var directory in readDirectories)
        {
            var includeSparse = !repositoryRoots.Contains(directory);
            stateReads.Add(async token =>
            {
                _ = await ReadSidebarCheckoutStateAsync(directory, includeSparse, readState, token).ConfigureAwait(false);
            });
        }

        await RunSidebarGitReadsAsync(stateReads, ct).ConfigureAwait(false);
        PruneSidebarGitCaches(repositoryRoots, readDirectories);

        var remotelessProjects = await ProbeRemotelessProjectsAsync(projects, ct).ConfigureAwait(false);
        var hasVsCode = HasVsCode;
        var snapshots = new List<ForgeProjectSnapshot>(projects.Count);
        for (var p = 0; p < projects.Count; p++)
        {
            var project = projects[p];
            var sessions = perProject[p];
            var missingSessionDirectories = FindMissingSessionDirectories(sessions);
            if (project.Kind == ProjectKind.General)
            {
                snapshots.Add(new ForgeProjectSnapshot(project, sessions, [], false, false, null, hasVsCode, missingSessionDirectories));
                continue;
            }

            var root = project.RootPath;
            var rootEntry = CachedSidebarCheckoutState(root);
            var rootOk = rootEntry is { ReadOk: true, Head.Kind: not GitHeadKind.NotRepository };
            var rootHead = rootOk ? rootEntry!.Value.Head : GitHead.NotRepository;
            var rootOperation = rootOk ? rootEntry!.Value.Operation : GitOperationKind.None;
            var isRepository = rootOk;
            var defaultBranch = defaultBranches.TryGetValue(root, out var branch) ? branch : null;
            var needsRemote = isRepository && remotelessProjects.Contains(project.Id);
            var worktrees = isRepository
                ? BuildWorktreeSnapshots(
                    project,
                    sessions,
                    rootHead,
                    rootOperation,
                    worktreeLists.TryGetValue(root, out var list) ? list : null)
                : [];
            snapshots.Add(new ForgeProjectSnapshot(project, sessions, worktrees, isRepository, needsRemote, defaultBranch, hasVsCode, missingSessionDirectories));
        }

        return snapshots;
    }

    /// <summary>
    /// Reads each root's sub-agent states once and does both jobs with them: stamps every child session with the internal id
    /// Core issued for it (the name every surface shows, <c>"Worker-1"</c>), and drops duplicates - two session rows of one
    /// root carrying the same agent id are one child, and the newer row wins.
    /// </summary>
    private async Task StampSubAgentSessionsAsync(List<SessionInfo> sessions, CancellationToken ct)
    {
        Dictionary<string, SessionInfo>? byId = null;
        Dictionary<string, List<SessionInfo>>? childrenByRoot = null;
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.ParentSessionId is not { Length: > 0 } parentId)
            {
                continue;
            }

            byId ??= BuildSessionIndex(sessions);
            var rootId = parentId;
            var guard = 0;
            while (byId.TryGetValue(rootId, out var parent)
                   && parent.ParentSessionId is { Length: > 0 } next
                   && guard++ < 1024)
            {
                rootId = next;
            }

            if (childrenByRoot is null)
            {
                childrenByRoot = new Dictionary<string, List<SessionInfo>>(StringComparer.Ordinal);
            }

            if (!childrenByRoot.TryGetValue(rootId, out var children))
            {
                children = [];
                childrenByRoot[rootId] = children;
            }

            children.Add(session);
        }

        if (childrenByRoot is null)
        {
            return;
        }

        HashSet<string>? duplicateIds = null;
        Dictionary<string, string>? agentIdByChild = null;
        foreach (var pair in childrenByRoot)
        {
            var states = await _sessions.LoadSubAgentStatesAsync(pair.Key, ct).ConfigureAwait(false);
            if (states.Count == 0)
            {
                continue;
            }

            var agentIdBySession = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < states.Count; i++)
            {
                var state = states[i].State;
                if (!string.IsNullOrEmpty(state.AgentId))
                {
                    agentIdBySession[state.SessionId] = state.AgentId;
                }
            }

            var keptByAgent = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
            for (var i = 0; i < pair.Value.Count; i++)
            {
                var child = pair.Value[i];
                if (!agentIdBySession.TryGetValue(child.Id, out var agentId)
                    || child.ParentSessionId is not { } childParentId)
                {
                    continue;
                }

                (agentIdByChild ??= new Dictionary<string, string>(StringComparer.Ordinal))[child.Id] = agentId;
                var key = string.Concat(childParentId, "\u0000", agentId);
                if (!keptByAgent.TryGetValue(key, out var kept))
                {
                    keptByAgent[key] = child;
                    continue;
                }

                if (IsNewerSession(child, kept))
                {
                    (duplicateIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(kept.Id);
                    keptByAgent[key] = child;
                }
                else
                {
                    (duplicateIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(child.Id);
                }
            }
        }

        if (agentIdByChild is not null)
        {
            for (var i = 0; i < sessions.Count; i++)
            {
                if (agentIdByChild.TryGetValue(sessions[i].Id, out var agentId))
                {
                    sessions[i] = sessions[i] with { AgentId = agentId };
                }
            }
        }

        if (duplicateIds is not null)
        {
            sessions.RemoveAll(session => duplicateIds.Contains(session.Id));
        }
    }

    private static Dictionary<string, SessionInfo> BuildSessionIndex(List<SessionInfo> sessions)
    {
        var byId = new Dictionary<string, SessionInfo>(sessions.Count, StringComparer.Ordinal);
        for (var i = 0; i < sessions.Count; i++)
        {
            byId[sessions[i].Id] = sessions[i];
        }

        return byId;
    }

    private static bool IsNewerSession(SessionInfo candidate, SessionInfo existing)
    {
        if (candidate.LastActiveAt != existing.LastActiveAt)
        {
            return candidate.LastActiveAt > existing.LastActiveAt;
        }

        if (candidate.CreatedAt != existing.CreatedAt)
        {
            return candidate.CreatedAt > existing.CreatedAt;
        }

        return string.CompareOrdinal(candidate.Id, existing.Id) > 0;
    }

    private static IReadOnlySet<string> FindMissingSessionDirectories(IReadOnlyList<SessionInfo> sessions)
    {
        HashSet<string>? missing = null;
        for (var i = 0; i < sessions.Count; i++)
        {
            var session = sessions[i];
            if (session.ParentSessionId is not null
                || session.Status is not (SessionStatus.Archived or SessionStatus.Deleted))
            {
                continue;
            }

            if (!Directory.Exists(session.WorktreePath ?? session.WorkspacePath))
            {
                (missing ??= new HashSet<string>(StringComparer.Ordinal)).Add(session.Id);
            }
        }

        return missing ?? EmptySessionIdSet;
    }

    private static readonly IReadOnlySet<string> EmptySessionIdSet = new HashSet<string>(StringComparer.Ordinal);

    private static Task RunSidebarGitReadsAsync(List<Func<CancellationToken, Task>> work, CancellationToken ct) =>
        work.Count == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(
                work,
                new ParallelOptions { MaxDegreeOfParallelism = MaxSidebarGitReads, CancellationToken = ct },
                async (read, token) => await read(token).ConfigureAwait(false));

    private IReadOnlyList<ForgeWorktreeSnapshot> BuildWorktreeSnapshots(
        ProjectInfo project,
        IReadOnlyList<SessionInfo> sessions,
        GitHead rootHead,
        GitOperationKind rootOperation,
        IReadOnlyList<GitWorktree>? worktreeList)
    {
        var rootPath = project.RootPath;
        var result = new List<ForgeWorktreeSnapshot>
        {
            new(
                rootPath,
                rootHead.Branch,
                IsMainCheckout: true,
                ForgeTreeRowMark.None,
                null,
                rootHead.Kind,
                rootOperation is GitOperationKind.Merge or GitOperationKind.Rebase,
                IsSparse: false,
                rootOperation == GitOperationKind.Merge),
        };

        var groups = sessions
            .Where(static session => session.ParentSessionId is null)
            .GroupBy(session => string.IsNullOrEmpty(session.WorktreePath) ? rootPath : session.WorktreePath!, PathComparer)
            .ToList();
        var knownDirs = new List<string> { rootPath };
        foreach (var group in groups)
        {
            var directory = group.Key;
            if (SameDirectory(directory, rootPath))
            {
                continue;
            }

            knownDirs.Add(directory);
            result.Add(BuildLinkedWorktree(project, directory, group.ToList(), worktreeList));
        }

        if (worktreeList is not null)
        {
            foreach (var entry in worktreeList)
            {
                if (entry.IsBare || entry.IsLocked || IsKnownWorktreeDirectory(knownDirs, entry.Path))
                {
                    continue;
                }

                knownDirs.Add(entry.Path);
                var exists = Directory.Exists(entry.Path);
                var mark = !exists
                    ? ForgeTreeRowMark.Missing
                    : entry.IsPrunable
                        ? ForgeTreeRowMark.Prunable
                        : ForgeTreeRowMark.None;
                GitHeadKind? headKind = entry.IsDetached
                    ? GitHeadKind.Detached
                    : entry.HeadCommit is { Length: > 0 } ? GitHeadKind.Branch : GitHeadKind.UnbornBranch;
                var mergeOrRebase = false;
                var sparse = false;
                var conflicted = false;
                if (exists && CachedSidebarCheckoutState(entry.Path) is { ReadOk: true } state
                    && state.Head.Kind != GitHeadKind.NotRepository)
                {
                    headKind = state.Head.Kind;
                    mergeOrRebase = state.Operation is GitOperationKind.Merge or GitOperationKind.Rebase;
                    conflicted = state.Operation == GitOperationKind.Merge;
                    sparse = state.Sparse;
                }

                result.Add(new ForgeWorktreeSnapshot(
                    entry.Path,
                    entry.IsDetached ? null : entry.Branch,
                    IsMainCheckout: false,
                    mark,
                    exists && entry.IsPrunable ? entry.PrunableReason : null,
                    headKind,
                    mergeOrRebase,
                    sparse,
                    conflicted));
            }
        }

        return result;
    }

    private static bool IsKnownWorktreeDirectory(List<string> knownDirs, string path)
    {
        for (var i = 0; i < knownDirs.Count; i++)
        {
            if (SidebarSameWorktreePath(path, knownDirs[i]))
            {
                return true;
            }
        }

        return false;
    }

    private ForgeWorktreeSnapshot BuildLinkedWorktree(
        ProjectInfo project,
        string directory,
        List<SessionInfo> sessions,
        IReadOnlyList<GitWorktree>? worktreeList)
    {
        var exists = Directory.Exists(directory);
        var hasLiveSession = sessions.Any(static session => session.ParentSessionId is null && session.Status != SessionStatus.Deleted);
        ForgeTreeRowMark mark;
        string? prunableReason = null;
        if (!exists)
        {
            mark = hasLiveSession ? ForgeTreeRowMark.Missing : ForgeTreeRowMark.Recycled;
        }
        else if (worktreeList is null)
        {
            mark = ForgeTreeRowMark.Unverified;
        }
        else
        {
            var match = SidebarFindWorktree(worktreeList, directory);
            if (match is null)
            {
                mark = ForgeTreeRowMark.Unregistered;
            }
            else if (match.IsPrunable)
            {
                mark = ForgeTreeRowMark.Prunable;
                prunableReason = match.PrunableReason;
            }
            else
            {
                mark = ForgeTreeRowMark.None;
            }
        }

        GitHeadKind? headKind = null;
        var mergeOrRebase = false;
        var sparse = false;
        var conflicted = false;
        var branch = sessions.FirstOrDefault(static session => !string.IsNullOrWhiteSpace(session.Branch))?.Branch;
        if (exists && CachedSidebarCheckoutState(directory) is { ReadOk: true } state
            && state.Head.Kind != GitHeadKind.NotRepository)
        {
            headKind = state.Head.Kind;
            mergeOrRebase = state.Operation is GitOperationKind.Merge or GitOperationKind.Rebase;
            conflicted = state.Operation == GitOperationKind.Merge;
            sparse = state.Sparse;
            if (string.IsNullOrWhiteSpace(branch) && state.Head.Kind == GitHeadKind.Branch)
            {
                branch = state.Head.Branch;
            }
        }

        return new ForgeWorktreeSnapshot(
            directory,
            branch,
            IsMainCheckout: false,
            mark,
            prunableReason,
            headKind,
            mergeOrRebase,
            sparse,
            conflicted);
    }

    internal static string CreateGeneralScratchFolder(string generalRoot, string title)
    {
        var scratchRoot = Path.Combine(generalRoot, "scratch");
        Directory.CreateDirectory(scratchRoot);
        var prefix = DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var slug = WorktreeManager.Slugify(title);
        for (var attempt = 1; attempt <= 200; attempt++)
        {
            var name = attempt == 1
                ? prefix + "-" + slug
                : prefix + "-" + slug + "-" + attempt.ToString(CultureInfo.InvariantCulture);
            var path = Path.Combine(scratchRoot, name);
            if (Directory.Exists(path) || File.Exists(path))
            {
                continue;
            }

            Directory.CreateDirectory(path);
            return path;
        }

        var fallback = Path.Combine(scratchRoot, prefix + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private async Task<string?> RestoreBlockAsync(SessionInfo session, ProjectInfo? project, CancellationToken ct)
    {
        var directory = session.WorktreePath ?? session.WorkspacePath;
        if (!Directory.Exists(directory)
            || project is not { Kind: ProjectKind.Repository }
            || string.IsNullOrEmpty(session.WorktreePath)
            || SameDirectory(directory, project.RootPath))
        {
            return null;
        }

        IReadOnlyList<GitWorktree>? list = null;
        try
        {
            list = await _git.ListWorktreesAsync(project.RootPath, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            ForgeLog.Warn("tree", $"could not list the worktrees of '{project.RootPath}': {exception.Message}");
        }

        if (list is not { Count: > 0 })
        {
            return null;
        }

        var match = SidebarFindWorktree(list, directory);
        if (match is null)
        {
            return Loc.Instance["lifecycle.worktreeUnregistered"];
        }

        return match.IsPrunable
            ? Loc.Instance.Format("lifecycle.worktreePrunable", string.IsNullOrWhiteSpace(match.PrunableReason) ? "-" : match.PrunableReason)
            : null;
    }

    private async Task<(bool Ok, string? Error)> RebuildRestoreDirectoryAsync(
        string directory,
        ProjectInfo? project,
        string? branch,
        CancellationToken ct)
    {
        if (project is null || SameDirectory(directory, project.RootPath))
        {
            return (false, Loc.Instance.Format("lifecycle.restore.rootMissing", directory));
        }

        if (project.Kind == ProjectKind.General)
        {
            try
            {
                Directory.CreateDirectory(directory);
                return (true, null);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return (false, Loc.Instance.Format("lifecycle.restore.rebuildFailed", directory, exception.Message));
            }
        }

        if (project.Kind != ProjectKind.Repository)
        {
            return (false, Loc.Instance.Format("lifecycle.restore.rootMissing", directory));
        }

        var branchName = branch;
        try
        {
            if (string.IsNullOrWhiteSpace(branchName)
                || await _git.RevParseAsync(project.RootPath, "refs/heads/" + branchName, ct).ConfigureAwait(false) is null)
            {
                return (false, Loc.Instance.Format("lifecycle.restore.branchGone", branchName ?? string.Empty));
            }

            await _worktrees.PruneAsync(project.RootPath, ct).ConfigureAwait(false);
            await _git.AttachWorktreeAsync(project.RootPath, directory, branchName, ct).ConfigureAwait(false);
            return (true, null);
        }
        catch (Exception exception) when (exception is GitException or IOException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return (false, Loc.Instance.Format("lifecycle.restore.rebuildFailed", directory, exception.Message));
        }
    }

    public async Task<(bool Ok, string Message)> CloseProjectAsync(string projectId, CancellationToken ct = default)
    {
        try
        {
            var closed = await _projects.CloseAsync(projectId, ct).ConfigureAwait(false);
            if (!closed)
            {
                return (false, ForgeSidebarText.CloseFailed(ForgeSidebarText.RemoveChanged()));
            }

            try
            {
                var members = await _sessions.QueryAsync(new SessionQuery { ProjectId = projectId }, ct).ConfigureAwait(false);
                for (var i = 0; i < members.Count; i++)
                {
                    ReleaseSidebarSessionHosts(members[i].Id);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"could not release the sessions of closed project '{projectId}': {exception.Message}");
            }

            return (true, string.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var reason = exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message;
            return (false, ForgeSidebarText.CloseFailed(reason));
        }
    }

    public Task<bool> SetSessionUnreadAsync(string sessionId, bool unread, CancellationToken ct = default) =>
        _sessions.SetUnreadAsync(sessionId, unread, ct);

    public async Task<ProjectInfo?> LoadProjectAsync(string projectId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return null;
        }

        var projects = await _projects.ListAsync(ct).ConfigureAwait(false);
        for (var i = 0; i < projects.Count; i++)
        {
            if (string.Equals(projects[i].Id, projectId, StringComparison.Ordinal))
            {
                return projects[i];
            }
        }

        return null;
    }

    public async Task<SessionInfo> CreateSessionInWorkspaceAsync(
        ProjectInfo project,
        string workspacePath,
        string? worktreePath,
        string? branch,
        string? title,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var sessionTitle = string.IsNullOrWhiteSpace(title)
            ? Loc.Instance.Format("project.sessionTitle.worktree", DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture))
            : title.Trim();
        var request = new SessionCreate(workspacePath, sessionTitle)
        {
            ProjectId = project.Id,
            WorktreePath = worktreePath,
            Branch = branch,
        };
        return await _sessions.CreateAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<ForgeWorkspaceBranchList> LoadNewWorkspaceBranchesAsync(ProjectInfo project, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var branches = await _git.GetBranchesAsync(project.RootPath, includeRemote: true, ct).ConfigureAwait(false);
        var defaultBranch = await _git.GetDefaultBranchAsync(project.RootPath, ct).ConfigureAwait(false);

        var choices = new List<ForgeBranchChoice>(branches.Count);
        for (var i = 0; i < branches.Count; i++)
        {
            var branch = branches[i];
            if (!branch.IsRemote)
            {
                choices.Add(new ForgeBranchChoice(
                    branch.Name,
                    branch.RefName,
                    false,
                    string.Equals(branch.Name, defaultBranch, StringComparison.Ordinal)));
            }
        }

        var remotes = new List<GitBranch>();
        for (var i = 0; i < branches.Count; i++)
        {
            var branch = branches[i];
            if (!branch.IsRemote)
            {
                continue;
            }

            if (branch.RefName.EndsWith("/HEAD", StringComparison.Ordinal)
                || branch.Name.EndsWith("/HEAD", StringComparison.Ordinal)
                || !branch.Name.Contains('/', StringComparison.Ordinal))
            {
                continue;
            }

            remotes.Add(branch);
        }

        var indexedRemotes = new List<(GitBranch Branch, int Index)>(remotes.Count);
        for (var i = 0; i < remotes.Count; i++)
        {
            indexedRemotes.Add((remotes[i], i));
        }

        indexedRemotes.Sort(static (left, right) =>
        {
            var leftSlash = left.Branch.Name.IndexOf('/');
            var rightSlash = right.Branch.Name.IndexOf('/');
            var leftRemote = leftSlash > 0 ? left.Branch.Name[..leftSlash] : left.Branch.Name;
            var rightRemote = rightSlash > 0 ? right.Branch.Name[..rightSlash] : right.Branch.Name;
            var compare = StringComparer.Ordinal.Compare(leftRemote, rightRemote);
            return compare != 0 ? compare : left.Index.CompareTo(right.Index);
        });
        for (var i = 0; i < indexedRemotes.Count; i++)
        {
            var branch = indexedRemotes[i].Branch;
            choices.Add(new ForgeBranchChoice(
                branch.Name,
                branch.RefName,
                true,
                string.Equals(branch.Name, defaultBranch, StringComparison.Ordinal)));
        }

        return new ForgeWorkspaceBranchList(choices, defaultBranch);
    }

    public Task<IReadOnlyList<string>> LoadTopLevelDirectoriesAsync(ProjectInfo project, string revision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _git.ListTopLevelDirectoriesAsync(project.RootPath, revision, ct);
    }

    public Task<bool> IsValidBranchNameAsync(ProjectInfo project, string branchName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _git.IsValidBranchNameAsync(project.RootPath, branchName, ct);
    }

    public async Task<(bool Ok, SessionInfo? Session, string Message)> CreateWorktreeSessionAsync(
        ProjectInfo project,
        string branchName,
        string? startPoint,
        IReadOnlyList<string>? sparseDirectories,
        bool createRootSession,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var trimmedBranch = (branchName ?? string.Empty).Trim();
        if (trimmedBranch.Length == 0)
        {
            return (false, null, Loc.Instance["project.newBranch.nameRequired"]);
        }

        var invalidName = Loc.Instance.Format("git.worktree.branchInvalid", trimmedBranch);
        WorktreeSession? worktree = null;
        var sparse = sparseDirectories is { Count: > 0 } ? new SparseCheckout(sparseDirectories) : null;
        try
        {
            if (!await _git.IsValidBranchNameAsync(project.RootPath, trimmedBranch, ct).ConfigureAwait(false))
            {
                return (false, null, invalidName);
            }

            var title = ForgeSidebarText.WorktreeSessionTitle(DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
            try
            {
                worktree = string.IsNullOrWhiteSpace(startPoint)
                    ? await _worktrees.CreateAsync(project.RootPath, title, trimmedBranch, sparse: sparse, ct: ct).ConfigureAwait(false)
                    : await _worktrees.CreateAsync(project.RootPath, title, trimmedBranch, startPoint, sparse: sparse, ct: ct).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                return (false, null, invalidName);
            }
            catch (GitException exception)
            {
                return (false, null, sparse is null
                    ? Loc.Instance.Format("git.worktree.branchUnavailable", trimmedBranch, exception.Message)
                    : Loc.Instance.Format("lifecycle.sparse.createFailed", trimmedBranch, exception.Message));
            }

            if (!createRootSession)
            {
                return (true, null, Loc.Instance.Format("backend.workspaceCreated", worktree.Path));
            }

            try
            {
                var created = await CreateSessionInWorkspaceAsync(
                    project,
                    worktree.Path,
                    worktree.Path,
                    worktree.Branch,
                    title,
                    ct).ConfigureAwait(false);
                return (true, created, Loc.Instance.Format("backend.workspaceCreatedWithSession", worktree.Branch));
            }
            catch
            {
                try
                {
                    await _worktrees.RemoveAsync(project.RootPath, worktree.Path, force: false, baseBranch: worktree.BaseCommit, CancellationToken.None).ConfigureAwait(false);
                    await _worktrees.TryDeleteCreatedBranchAsync(worktree, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
                {
                    ForgeLog.Warn("tree", $"could not remove unused worktree '{worktree.Path}': {cleanup.Message}");
                }

                throw;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, null, exception.Message);
        }
        finally
        {
            InvalidateSidebarGitState();
        }
    }

    public async Task<(bool Ok, string Error, string Branch, string Commit, int Uncommitted, bool IsSparse)> PrepareForkWorkspaceAsync(
        ProjectInfo project,
        string sourceDirectory,
        string? sourceSessionId,
        string? sourceSessionTitle,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            if (!string.IsNullOrEmpty(sourceSessionId))
            {
                var current = await _sessions.GetSessionAsync(sourceSessionId, ct).ConfigureAwait(false);
                if (current is not { Status: SessionStatus.Active })
                {
                    return (false, ForgeSidebarText.ForkSourceChanged(sourceSessionTitle ?? string.Empty), string.Empty, string.Empty, 0, false);
                }
            }

            var (head, _) = await _git.GetCheckoutStateAsync(sourceDirectory, ct).ConfigureAwait(false);
            if (head.Kind == GitHeadKind.NotRepository)
            {
                return (false, ForgeSidebarText.ForkNotRepository(), string.Empty, string.Empty, 0, false);
            }

            if (head.Kind == GitHeadKind.Detached)
            {
                return (false, ForgeSidebarText.ForkDetached(), string.Empty, string.Empty, 0, false);
            }

            if (head.Kind == GitHeadKind.UnbornBranch)
            {
                return (false, ForgeSidebarText.ForkUnborn(), string.Empty, string.Empty, 0, false);
            }

            if (string.IsNullOrWhiteSpace(head.Branch))
            {
                return (false, ForgeSidebarText.ForkDetached(), string.Empty, string.Empty, 0, false);
            }

            var commit = await _git.RevParseAsync(sourceDirectory, "HEAD", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(commit))
            {
                return (false, ForgeSidebarText.ForkUnborn(), string.Empty, string.Empty, 0, false);
            }

            var changes = await _git.GetStatusAsync(sourceDirectory, includeUntracked: true, ct).ConfigureAwait(false);
            var sparse = await _git.GetSparseConfigAsync(sourceDirectory, ct).ConfigureAwait(false) is not null;
            return (true, string.Empty, head.Branch, commit, changes.Count, sparse);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return (false, ForgeSidebarText.ForkReadFailed(exception.Message), string.Empty, string.Empty, 0, false);
        }
    }

    public async Task<(bool Ok, string Message)> ForkWorkspaceAsync(
        ProjectInfo project,
        string sourceDirectory,
        string branchName,
        string? sourceSessionId,
        string? sourceSessionTitle,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var trimmed = (branchName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (false, ForgeSidebarText.ForkBranchRequired());
        }

        WorktreeSession? worktree = null;
        try
        {
            if (!await _git.IsValidBranchNameAsync(project.RootPath, trimmed, ct).ConfigureAwait(false))
            {
                return (false, ForgeSidebarText.ForkBranchRequired());
            }

            if (!string.IsNullOrEmpty(sourceSessionId))
            {
                var current = await _sessions.GetSessionAsync(sourceSessionId, ct).ConfigureAwait(false);
                if (current is not { Status: SessionStatus.Active })
                {
                    return (false, ForgeSidebarText.ForkSourceChanged(sourceSessionTitle ?? string.Empty));
                }
            }

            var (head, _) = await _git.GetCheckoutStateAsync(sourceDirectory, ct).ConfigureAwait(false);
            if (head.Kind == GitHeadKind.NotRepository)
            {
                return (false, ForgeSidebarText.ForkNotRepository());
            }

            if (head.Kind == GitHeadKind.Detached)
            {
                return (false, ForgeSidebarText.ForkDetached());
            }

            if (head.Kind == GitHeadKind.UnbornBranch)
            {
                return (false, ForgeSidebarText.ForkUnborn());
            }

            if (string.IsNullOrWhiteSpace(head.Branch))
            {
                return (false, ForgeSidebarText.ForkDetached());
            }

            var startCommit = await _git.RevParseAsync(sourceDirectory, "HEAD", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(startCommit))
            {
                return (false, ForgeSidebarText.ForkUnborn());
            }

            var sparse = await _git.GetSparseConfigAsync(sourceDirectory, ct).ConfigureAwait(false);
            try
            {
                var title = ForgeSidebarText.WorktreeSessionTitle(DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
                worktree = await _worktrees
                    .CreateAsync(project.RootPath, title, trimmed, startCommit, sparse, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                return (false, ForgeSidebarText.ForkCreateFailed(exception.Message));
            }

            InvalidateSidebarGitState();
            return (true, ForgeSidebarText.ForkCreated(worktree.Path));
        }
        catch (OperationCanceledException)
        {
            return (false, ForgeSidebarText.ForkCancelled());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return (false, ForgeSidebarText.ForkReadFailed(exception.Message));
        }
    }

    public async Task<SessionInfo> ForkSessionFullAsync(SessionInfo source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var title = ForkTitle(source.Title);
        return await ForkSessionAsync(source, long.MaxValue, title, ct).ConfigureAwait(false);
    }

    private static string ForkTitle(string? title)
    {
        var value = string.IsNullOrWhiteSpace(title) ? Loc.Instance["session.message.untitled"] : title.Trim();
        const string marker = " (fork #";
        var at = value.LastIndexOf(marker, StringComparison.Ordinal);
        if (at >= 0 && value.EndsWith(')'))
        {
            var digits = value[(at + marker.Length)..^1];
            if (digits.Length > 0 && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return string.Concat(value.AsSpan(0, at), marker, (number + 1).ToString(CultureInfo.InvariantCulture), ")");
            }
        }

        return value + " (fork #1)";
    }

    public async Task<IReadOnlyList<ForgeLinkableWorkspace>> LoadLinkableWorkspacesAsync(ProjectInfo project, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var listed = await _git.ListWorktreesAsync(project.RootPath, ct).ConfigureAwait(false);
        var query = new SessionQuery { ProjectId = project.Id };
        var active = await _sessions.QueryAsync(query, ct).ConfigureAwait(false);
        var history = await _sessions.ListHistoryAsync(query, ct).ConfigureAwait(false);
        var used = new HashSet<string>(PathComparer);
        foreach (var session in active)
        {
            used.Add(NormalizeDirectory(session.WorktreePath ?? session.WorkspacePath));
        }

        foreach (var session in history)
        {
            used.Add(NormalizeDirectory(session.WorktreePath ?? session.WorkspacePath));
        }

        var result = new List<ForgeLinkableWorkspace>();
        foreach (var worktree in listed)
        {
            if (worktree.IsBare
                || SameDirectory(worktree.Path, project.RootPath)
                || used.Contains(NormalizeDirectory(worktree.Path)))
            {
                continue;
            }

            string? disabled = worktree.IsLocked
                ? Loc.Instance.Format("lifecycle.link.locked", string.IsNullOrWhiteSpace(worktree.LockReason) ? "-" : worktree.LockReason)
                : worktree.IsPrunable
                    ? Loc.Instance.Format("lifecycle.link.prunable", string.IsNullOrWhiteSpace(worktree.PrunableReason) ? "-" : worktree.PrunableReason)
                    : null;
            result.Add(new ForgeLinkableWorkspace(worktree.Path, worktree.Branch, worktree.IsDetached, disabled));
        }

        return result;
    }

    public async Task<SessionInfo> CreateLinkedWorkspaceSessionAsync(
        ProjectInfo project,
        ForgeLinkableWorkspace workspace,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(workspace);
        var path = Path.GetFullPath(workspace.Path);
        return await CreateSessionInWorkspaceAsync(
            project,
            path,
            path,
            workspace.IsDetached ? null : workspace.Branch,
            Loc.Instance.Format("project.sessionTitle.worktree", DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)),
            ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, bool IsDefault, string? Remote, string Message)> PrecheckRenameBranchAsync(
        ProjectInfo project,
        string directory,
        string branch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            var defaultBranch = await _git.GetDefaultBranchAsync(directory, ct).ConfigureAwait(false);
            if (GitBranchNames.IsDefault(branch, defaultBranch))
            {
                return (true, true, null, ForgeSidebarText.RenameBranchDefault(branch));
            }

            var remote = await _git.GetUpstreamRemoteAsync(directory, branch, ct).ConfigureAwait(false);
            return (true, false, remote, string.Empty);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, false, null, ForgeSidebarText.RenameBranchFailed(exception.Message));
        }
    }

    public async Task<(bool Ok, string Message)> RenameBranchAsync(
        ProjectInfo project,
        string directory,
        string oldName,
        string newName,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var trimmed = (newName ?? string.Empty).Trim();
        try
        {
            if (!await _git.IsValidBranchNameAsync(directory, trimmed, ct).ConfigureAwait(false))
            {
                return (false, ForgeSidebarText.RenameBranchInvalid(trimmed));
            }

            var branches = await _git.GetBranchesAsync(directory, false, ct).ConfigureAwait(false);
            if (branches.Any(branch => string.Equals(branch.Name, trimmed, StringComparison.Ordinal)))
            {
                return (false, ForgeSidebarText.RenameBranchTaken(trimmed));
            }

            var currentBranch = await _git.GetCurrentBranchAsync(directory, ct).ConfigureAwait(false);
            if (!string.Equals(currentBranch, oldName, StringComparison.Ordinal))
            {
                return (false, ForgeSidebarText.RenameBranchMoved(oldName));
            }

            var (_, operation) = await _git.GetCheckoutStateAsync(directory, ct).ConfigureAwait(false);
            if (operation is GitOperationKind.Merge or GitOperationKind.Rebase)
            {
                return (false, ForgeSidebarText.RenameBranchBusy("• " + ForgeSidebarText.MenuReasonMergeOrRebase()));
            }

            await _git.RenameBranchAsync(directory, oldName, trimmed, ct).ConfigureAwait(false);
            try
            {
                await _sessions.RenameBranchAsync(project.Id, directory, oldName, trimmed, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                try
                {
                    await _git.RenameBranchAsync(directory, trimmed, oldName, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollback) when (rollback is not OutOfMemoryException)
                {
                    return (false, ForgeSidebarText.RenameBranchRollbackFailed(oldName, trimmed, exception.Message, rollback.Message));
                }

                return (false, ForgeSidebarText.RenameBranchRolledBack(oldName, exception.Message));
            }

            return (true, string.Empty);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, ForgeSidebarText.RenameBranchFailed(exception.Message));
        }
        finally
        {
            InvalidateSidebarGitState();
        }
    }

    public async Task<(bool Ok, string Message)> RestoreWorkspaceAsync(
        ProjectInfo project,
        string directory,
        string? branch,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            var query = new SessionQuery { ProjectId = project.Id };
            var history = await _sessions.ListHistoryAsync(query, ct).ConfigureAwait(false);
            var removed = false;
            for (var i = 0; i < history.Count; i++)
            {
                var session = history[i];
                if (session.ParentSessionId is null
                    && session.Status == SessionStatus.Deleted
                    && SameDirectory(
                        session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath,
                        directory))
                {
                    removed = true;
                    break;
                }
            }

            if (!removed)
            {
                return (false, ForgeSidebarText.RemoveChanged());
            }

            if (Directory.Exists(directory))
            {
                return (true, ForgeSidebarText.RestoreWorkspacePresent(directory));
            }

            var (ok, error) = await RebuildRestoreDirectoryAsync(directory, project, branch, ct).ConfigureAwait(false);
            if (!ok)
            {
                return (false, error!);
            }

            return (true, ForgeSidebarText.RestoreWorkspaceRestored(directory));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (false, ForgeSidebarText.RestoreRebuildFailed(directory, exception.Message));
        }
        finally
        {
            InvalidateSidebarGitState();
        }
    }

    private static readonly System.Text.RegularExpressions.Regex RemoteHelperUrlPattern = new(
        "^[A-Za-z0-9+.-]+::",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex UrlWithPasswordPattern = new(
        "^[A-Za-z][A-Za-z0-9+.-]*://[^/@?#]*:[^/@?#]*@",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly GhCli SidebarGh = new();

    public async Task<(bool Ok, string Message)> AddOriginRemoteAsync(
        ProjectInfo project,
        string url,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var trimmed = (url ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed[0] == '-' || trimmed.Any(char.IsWhiteSpace))
        {
            return (false, "The remote URL is empty or malformed.");
        }

        if (RemoteHelperUrlPattern.IsMatch(trimmed))
        {
            return (false, "Remote-helper URLs (helper::address) are not accepted.");
        }

        if (UrlWithPasswordPattern.IsMatch(trimmed))
        {
            return (false, "A URL with an embedded password or token is not accepted: it would be stored in the repository config in plain text. Use the plain URL and a git credential helper (or ssh) instead.");
        }

        try
        {
            var options = new GitNetworkOptions { AllowedProtocols = GitCli.AllowedCloneProtocols };
            var probe = await _git.LsRemoteAsync(project.RootPath, trimmed, "main", options, ct).ConfigureAwait(false);
            if (!probe.Result.Success)
            {
                return (false, GitCli.RedactCredentials(probe.Result.Message));
            }

            var result = await _git.AddRemoteAsync(project.RootPath, "origin", trimmed, ct).ConfigureAwait(false);
            return result.Success
                ? (true, Loc.Instance["backend.remotePaired"])
                : (false, GitCli.RedactCredentials(result.Message));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return (false, exception.Message);
        }
    }

    public static async Task<(bool Ok, string Message)> CreateGitHubRepoAndPairAsync(
        ProjectInfo project,
        string name,
        bool isPublic,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed[0] == '-' || trimmed.Any(char.IsWhiteSpace))
        {
            return (false, "The repository name is empty or malformed.");
        }

        try
        {
            var availability = await SidebarGh.GetAvailabilityAsync(project.RootPath, ct).ConfigureAwait(false);
            if (availability.State != GhAvailability.Ready)
            {
                return (false, availability.Detail);
            }

            var result = await SidebarGh.RunAsync(
                project.RootPath,
                [
                    "repo",
                    "create",
                    trimmed,
                    isPublic ? "--public" : "--private",
                    "--source",
                    ".",
                    "--remote",
                    "origin",
                ],
                null,
                ct).ConfigureAwait(false);
            if (!result.Success)
            {
                var text = result.StandardError.Length > 0 ? result.StandardError : result.StandardOutput;
                var reason = (result.TimedOut ? "gh repo create timed out." : "gh repo create failed: " + text.Trim())
                             + " The repository may already exist on GitHub; if it does, pair it by URL instead of creating it again.";
                return (false, reason);
            }

            return (true, "Created " + trimmed + " on GitHub and added it as origin.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return (false, exception.Message);
        }
    }
}
