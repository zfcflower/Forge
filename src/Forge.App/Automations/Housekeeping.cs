using System.Globalization;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.IO;
using ZLogger;

namespace Forge.App.Automations;

/// <summary>
/// <see cref="BuiltInAutomations.Housekeeping"/> (daily at 04:00): prunes stale worktree records of every repository project,
/// removes empty General scratch folders and stale per-session scratch folders, trims the run history, and archives the root
/// sessions the configured <see cref="IdleArchiveSettings"/> selects (by default automation-created ones idle for
/// <see cref="ArchiveAfter"/>) that are not open. Every step is best effort: one failing step does not stop the others.
/// </summary>
internal sealed class HousekeepingRunner(
    IProjectRegistry projects,
    ISessionCatalog catalog,
    IAutomationRunStore runs,
    IAutomationDefinitionStore definitions,
    Func<string, CancellationToken, Task> pruneWorktrees,
    Func<IReadOnlySet<string>> openSessions,
    TimeProvider time,
    Func<IReadOnlyList<string>, Task>? archivedSessions = null,
    Func<IdleArchiveSettings>? archive = null) : IAutomationRunner
{
    /// <summary>The default idle window of the archive step; a configured <see cref="IdleArchiveSettings.After"/> replaces it.</summary>
    public static readonly TimeSpan ArchiveAfter = TimeSpan.FromDays(7);

    /// <summary>
    /// A scratch folder younger than this is never removed: a run that just created it may not have its catalog row yet.
    /// </summary>
    public static readonly TimeSpan ScratchMinAge = TimeSpan.FromHours(1);

    public const int RunsPerAutomation = 200;

    public const int RunsTotal = 2000;

    /// <summary>Read once per run, so a settings change applies from the next run. A null factory keeps the previous behaviour.</summary>
    private readonly Func<IdleArchiveSettings> idleArchive = archive ?? (static () => IdleArchiveSettings.Default);

    public async Task<AutomationRunOutcome> RunAsync(IAutomationRunContext context, CancellationToken ct)
    {
        var all = await projects.ListAsync(ct).ConfigureAwait(false);
        var pruned = 0;
        foreach (var project in all)
        {
            if (project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            try
            {
                await pruneWorktrees(project.RootPath, ct).ConfigureAwait(false);
                pruned++;
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                AppLogs.Housekeeping.ZLogWarning($"prune failed for {project.RootPath}: {exception.Message}");
            }
        }

        var sessions = await catalog.QueryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        var folders = 0;
        if (all.FirstOrDefault(static p => p.Kind == ProjectKind.General) is { } general)
        {
            folders = await RemoveEmptyScratchAsync(general.RootPath, sessions, ct).ConfigureAwait(false);
        }

        var sessionScratches = RemoveStaleSessionScratch(all, sessions);

        var trimmed = await runs.TrimAsync(RunsPerAutomation, RunsTotal, ct).ConfigureAwait(false);
        var archived = await ArchiveIdleAsync(sessions, ct).ConfigureAwait(false);
        return AutomationRunOutcome.Completed(AutomationStrings.AutomationsHousekeepingSummary(            pruned.ToString(CultureInfo.InvariantCulture),             folders.ToString(CultureInfo.InvariantCulture),             sessionScratches.ToString(CultureInfo.InvariantCulture),             trimmed.ToString(CultureInfo.InvariantCulture),             archived.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Reclaims the per-session temporary folders (<c>WorkspaceLayout.SessionScratchPath</c>) of sessions that are no longer
    /// open: a session's release deletes its own folder, so what is left here is the residue of a crash, of a sub-agent that
    /// outlived its parent, or of a file a child process still held at release time. The same threshold and the same
    /// "unused" test as the general scratch folders, but recursive - a session's scratch is where temporary files live, so
    /// "empty" would never be true. Only folders named like a session id are touched, so a draft folder an agent put in
    /// <c>_work/</c> itself is left alone.
    /// </summary>
    private int RemoveStaleSessionScratch(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<SessionInfo> sessions)
    {
        var open = openSessions();
        var live = LiveSessionIds(sessions, open);
        var now = time.GetUtcNow();
        var removed = 0;
        foreach (var scratchRoot in ScratchRoots(projects, sessions))
        {
            if (!Directory.Exists(scratchRoot))
            {
                continue;
            }

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(scratchRoot);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Housekeeping.ZLogWarning($"session scratch folders kept: {exception.Message}");
                continue;
            }

            foreach (var folder in folders)
            {
                var sessionId = Path.GetFileName(folder);
                if (!Guid.TryParseExact(sessionId, "N", out _) || live.Contains(sessionId))
                {
                    continue;
                }

                try
                {
                    if (IsYoung(folder, now) || !SessionScratch.Remove(folder))
                    {
                        continue;
                    }

                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    AppLogs.Housekeeping.ZLogWarning($"session scratch folder kept: {exception.Message}");
                }
            }
        }

        return removed;
    }

    /// <summary>
    /// Every <c>_work/</c> a session's files can land in: a project's own context folder, the directory each catalog session
    /// actually works in, and the General project's scratch sessions - a session there lives in
    /// <c>&lt;general&gt;/scratch/&lt;x&gt;</c>, which no project root reaches and where a session whose row is already gone would
    /// otherwise leave its folder behind for good.
    /// </summary>
    private static IEnumerable<string> ScratchRoots(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<SessionInfo> sessions)
    {
        var roots = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var project in projects)
        {
            roots.Add(project.RootPath);
            if (project.Kind == ProjectKind.General)
            {
                foreach (var scratch in Directories(Path.Combine(project.RootPath, "scratch")))
                {
                    roots.Add(scratch);
                }
            }
        }

        foreach (var session in sessions)
        {
            roots.Add(session.WorkspacePath);
            if (session.WorktreePath is { Length: > 0 } worktree)
            {
                roots.Add(worktree);
            }
        }

        foreach (var root in roots)
        {
            yield return Path.Combine(WorkspaceLayout.ContextPath(root), WorkspaceLayout.ScratchFolder);
        }
    }

    private static string[] Directories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Housekeeping.ZLogWarning($"scratch folders unreadable: {exception.Message}");
            return [];
        }
    }

    /// <summary>
    /// The sessions whose scratch folder is still in use: an open session, and every session below one - a sub-agent writes
    /// into its own folder while the session that spawned it is open, and its own tab is not necessarily open at all.
    /// </summary>
    private static HashSet<string> LiveSessionIds(IReadOnlyList<SessionInfo> sessions, IReadOnlySet<string> open)
    {
        var byId = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            byId[session.Id] = session;
        }

        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            if (live.Contains(session.Id))
            {
                continue;
            }

            // A chain longer than the tree is deep means a cycle in the store; stop rather than loop.
            SessionInfo? current = session;
            for (var hops = 0; current is not null && hops <= 64; hops++)
            {
                if (open.Contains(current.Id))
                {
                    live.Add(session.Id);
                    break;
                }

                current = current.ParentSessionId is { Length: > 0 } parent && byId.TryGetValue(parent, out var next) ? next : null;
            }
        }

        return live;
    }

    /// <summary>
    /// Finds empty, old, unused scratch folders, then re-reads the catalog and deletes only those still unused: a scratch run
    /// that started during the scan gets its catalog row after our first snapshot.
    /// </summary>
    private async Task<int> RemoveEmptyScratchAsync(string generalRoot, IReadOnlyList<SessionInfo> sessions, CancellationToken ct)
    {
        var candidates = FindEmptyScratchFolders(generalRoot, sessions, time.GetUtcNow());
        if (candidates.Count == 0)
        {
            return 0;
        }

        var fresh = await catalog.QueryAsync(new SessionQuery(), ct).ConfigureAwait(false);
        return DeleteUnusedFolders(candidates, fresh, time.GetUtcNow());
    }

    private static HashSet<string> UsedPaths(IReadOnlyList<SessionInfo> sessions)
    {
        var used = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            used.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.WorkspacePath)));
        }

        return used;
    }

    private static bool IsYoung(string folder, DateTimeOffset now)
    {
        var newest = new DateTimeOffset(
            DateTime.SpecifyKind(
                Directory.GetCreationTimeUtc(folder) > Directory.GetLastWriteTimeUtc(folder) ? Directory.GetCreationTimeUtc(folder) : Directory.GetLastWriteTimeUtc(folder),
                DateTimeKind.Utc));
        return now - newest < ScratchMinAge;
    }

    private static List<string> FindEmptyScratchFolders(string generalRoot, IReadOnlyList<SessionInfo> sessions, DateTimeOffset now)
    {
        var found = new List<string>();
        var scratchRoot = Path.Combine(generalRoot, "scratch");
        if (!Directory.Exists(scratchRoot))
        {
            return found;
        }

        var used = UsedPaths(sessions);
        foreach (var folder in Directory.EnumerateDirectories(scratchRoot))
        {
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (!used.Contains(full) && !IsYoung(full, now) && !Directory.EnumerateFileSystemEntries(full).Any())
                {
                    found.Add(full);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Housekeeping.ZLogWarning($"scratch folder kept: {exception.Message}");
            }
        }

        return found;
    }

    private static int DeleteUnusedFolders(List<string> candidates, IReadOnlyList<SessionInfo> sessions, DateTimeOffset now)
    {
        var used = UsedPaths(sessions);
        var removed = 0;
        foreach (var full in candidates)
        {
            try
            {
                // Re-checked right before the delete; Directory.Delete(recursive: false) still refuses a folder that gained content.
                if (used.Contains(full) || IsYoung(full, now) || Directory.EnumerateFileSystemEntries(full).Any())
                {
                    continue;
                }

                Directory.Delete(full, recursive: false);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLogs.Housekeeping.ZLogWarning($"scratch folder kept: {exception.Message}");
            }
        }

        return removed;
    }

    /// <summary>Session ids that weekly (fixed-fork) automations reuse: <c>fork.session:&lt;definition id&gt;</c> state of every configured definition.</summary>
    private async Task<HashSet<string>?> ReferencedForkSessionsAsync(CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // The run store cannot list keys by prefix, so look up each configured definition's key.
            var load = await definitions.LoadAsync(ct).ConfigureAwait(false);
            foreach (var definition in load.Config.Definitions)
            {
                if (await runs.GetStateAsync(CatalogAutomationSessions.ForkStatePrefix + definition.Id, ct).ConfigureAwait(false) is { Length: > 0 } id)
                {
                    ids.Add(id);
                }
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            AppLogs.Housekeeping.ZLogWarning($"fork references unreadable: {exception.Message}");
            return null;
        }

        return ids;
    }

    private async Task<int> ArchiveIdleAsync(IReadOnlyList<SessionInfo> sessions, CancellationToken ct)
    {
        var settings = idleArchive();
        if (!settings.Enabled)
        {
            return 0; // nothing to look up either: the fork references only matter to a step that archives
        }

        var cutoff = time.GetUtcNow() - settings.After;
        var open = openSessions();
        if (await ReferencedForkSessionsAsync(ct).ConfigureAwait(false) is not { } forks)
        {
            return 0; // cannot tell which sessions a weekly automation reuses: archive nothing rather than abandon its branch
        }

        var archived = new List<string>();
        foreach (var session in sessions)
        {
            // The automation-created condition is the scope; every other exemption stays as it was, whatever the scope.
            if (session is not { Status: SessionStatus.Active, ParentSessionId: null } ||
                (settings.Scope == IdleArchiveScope.AutomationSessions && session.AutomationId is null) ||
                session.LastActiveAt > cutoff ||
                open.Contains(session.Id) ||
                forks.Contains(session.Id))
            {
                continue;
            }

            // The archive hands the workspace to the root's newest agent session when it has one (forge-core
            // `ArchiveAndPromoteAsync`); either way the root itself leaves Active. One failing session does not stop the rest.
            try
            {
                await catalog.ArchiveAndPromoteAsync(session.Id, null, ct).ConfigureAwait(false);
                archived.Add(session.Id);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                AppLogs.Housekeeping.ZLogWarning($"archive of '{session.Id}' failed: {exception.Message}");
            }
        }

        // The sessions are not open, but terminals and runtimes may still be bound to them: the window applies the same
        // cleanup as a UI archive and refreshes the tree. Best effort: the archive itself already happened.
        if (archived.Count > 0 && archivedSessions is not null)
        {
            try
            {
                await archivedSessions(archived).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                AppLogs.Housekeeping.ZLogWarning($"archive cleanup failed: {exception.Message}");
            }
        }

        return archived.Count;
    }
}
