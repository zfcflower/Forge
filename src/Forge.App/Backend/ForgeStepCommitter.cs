using System.Collections.Concurrent;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Backend;

/// <summary>
/// Owns the per-step work window in a session's worktree (aligned with ThinkRail's step commit flow):
/// <list type="bullet">
/// <item>Starting a step (<c>in_progress</c>) captures the worktree's current uncommitted paths and HEAD. If any other
/// session in the same worktree already has an open window, both windows are marked <c>shared</c> (sticky).</item>
/// <item>Finishing a step (<c>done</c>) commits exactly the paths that appeared since the baseline — never everything dirty —
/// and only when a baseline exists, every baseline path is clean again, the window was never shared, no other window is open,
/// and the delta is non-empty. Commits that landed in the window are adopted into the step's commit artifacts first.</item>
/// <item>When a commit cannot be proven safe, the delta is attached as path-list <c>change</c> artifacts instead, and the
/// caller drops the step's review watermark because a path list cannot be watermarked by commit shas.</item>
/// </list>
/// The sidecar lives in the app data directory so it agrees across host restarts and never collides with the workspace's
/// user-facing <c>.forge/context</c> deliverables.
/// </summary>
internal sealed class ForgeStepCommitter : IStepCommitter
{
    internal const int CommitListLimit = 200;
    private const string FallbackSubject = "Complete step";
    private const string AppStatePrefix = WorkspaceLayout.ContextDirectory + "/";

    private readonly GitCli git;
    private readonly ITodoStore store;
    private readonly ISessionStore sessions;
    private readonly ITurnCheckpointStore checkpoints;
    private readonly Func<bool> isEnabled;
    private readonly ForgeStepWorkWindowStore windows;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.OrdinalIgnoreCase);

    public ForgeStepCommitter(
        GitCli git,
        ITodoStore store,
        ISessionStore sessions,
        ITurnCheckpointStore checkpoints,
        Func<bool> isEnabled,
        string windowDirectory)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentNullException.ThrowIfNull(isEnabled);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowDirectory);
        this.git = git;
        this.store = store;
        this.sessions = sessions;
        this.checkpoints = checkpoints;
        this.isEnabled = isEnabled;
        windows = new ForgeStepWorkWindowStore(windowDirectory);
    }

    public async Task StepStartedAsync(TodoItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        try
        {
            var root = await ResolveWorktreeAsync(item.SessionId, ct).ConfigureAwait(false);
            if (root is null)
            {
                return;
            }

            var gate = Gate(root);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await CaptureWindowLockedAsync(item, root, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("step-window", $"could not capture the work window of step '{item.Id}': {exception.Message}");
        }
    }

    public async Task<StepCommitResult> CommitStepAsync(TodoItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        try
        {
            var root = await ResolveWorktreeAsync(item.SessionId, ct).ConfigureAwait(false);
            if (root is null)
            {
                return new StepCommitResult(StepCommitOutcome.Skipped, null, "The session has no worktree to commit the step in.");
            }

            var gate = Gate(root);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await ReconcileLockedAsync(item, root, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var message = "The step could not be committed: " + exception.Message;
            ForgeLog.Warn("step-commit", $"step '{item.Id}' could not be committed: {exception.Message}");
            await TryRecordFailureAsync(item.Id, message).ConfigureAwait(false);
            return new StepCommitResult(StepCommitOutcome.Failed, null, message);
        }
    }

    private async Task TryRecordFailureAsync(string id, string message)
    {
        try
        {
            await store.SetCommitResultAsync(id, null, message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("step-commit", $"could not record the failure of step '{id}': {exception.Message}");
        }
    }

    public async Task StepRemovedAsync(TodoItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        try
        {
            var root = await ResolveWorktreeAsync(item.SessionId, ct).ConfigureAwait(false);
            if (root is null)
            {
                return;
            }

            var gate = Gate(root);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var file = windows.Read(item.SessionId, root);
                if (!SameWorktree(file.WorktreePath, root) || !file.Items.ContainsKey(item.Id))
                {
                    return;
                }

                var items = new Dictionary<string, StepWorkWindow>(file.Items, StringComparer.Ordinal);
                items.Remove(item.Id);
                windows.Write(item.SessionId, root, items);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("step-window", $"could not drop the work window of step '{item.Id}': {exception.Message}");
        }
    }

    /// <summary>Drops a session's persisted work windows when the session leaves the workspace.</summary>
    internal async Task RemoveSessionAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var file = windows.Read(sessionId, string.Empty);
        SemaphoreSlim? gate = null;
        if (!string.IsNullOrWhiteSpace(file.WorktreePath))
        {
            try
            {
                gate = Gate(Path.GetFullPath(file.WorktreePath));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                ForgeLog.Warn("step-window", $"session '{sessionId}' has an invalid worktree path in its windows: {exception.Message}");
            }
        }

        if (gate is null)
        {
            windows.RemoveSession(sessionId);
            return;
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            windows.RemoveSession(sessionId);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task CaptureWindowLockedAsync(TodoItem item, string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = await store.ListAsync(item.SessionId, ct).ConfigureAwait(false);
        var current = items.FirstOrDefault(candidate => string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
        if (current is not { Status: TodoStatus.InProgress })
        {
            return;
        }

        var file = windows.Read(item.SessionId, root);
        var map = SameWorktree(file.WorktreePath, root)
            ? new Dictionary<string, StepWorkWindow>(file.Items, StringComparer.Ordinal)
            : new Dictionary<string, StepWorkWindow>(StringComparer.Ordinal);
        if (map.ContainsKey(item.Id))
        {
            return;
        }

        var paths = await ReadUncommittedPathsAsync(root, ct).ConfigureAwait(false);
        var head = await git.RevParseAsync(root, "HEAD", ct).ConfigureAwait(false);
        var shared = HasOtherOpenWindow(root, item.SessionId);
        map[item.Id] = new StepWorkWindow(paths, head, shared);
        windows.Write(item.SessionId, root, map);
        if (shared)
        {
            MarkOtherSessionsShared(root, item.SessionId);
        }
    }

    private async Task<StepCommitResult> ReconcileLockedAsync(TodoItem item, string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var items = await store.ListAsync(item.SessionId, ct).ConfigureAwait(false);
        var existing = items.FirstOrDefault(candidate => string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
        if (existing is null)
        {
            var stale = windows.Read(item.SessionId, root);
            if (SameWorktree(stale.WorktreePath, root) && stale.Items.ContainsKey(item.Id))
            {
                var left = new Dictionary<string, StepWorkWindow>(stale.Items, StringComparer.Ordinal);
                left.Remove(item.Id);
                windows.Write(item.SessionId, root, left);
            }

            return new StepCommitResult(StepCommitOutcome.Skipped, null, "The TODO no longer exists.");
        }

        var file = windows.Read(item.SessionId, root);
        var baselines = SameWorktree(file.WorktreePath, root)
            ? new Dictionary<string, StepWorkWindow>(file.Items, StringComparer.Ordinal)
            : new Dictionary<string, StepWorkWindow>(StringComparer.Ordinal);
        PruneMissingBaselines(baselines, items);
        if (await CaptureMissingWindowsLockedAsync(item.SessionId, root, items, baselines, ct).ConfigureAwait(false))
        {
            windows.Write(item.SessionId, root, baselines);
        }

        // The Thinkrail reconcile walks the whole plan: a done step can have a surviving baseline (for example when the
        // process stopped between marking done and committing), and every such step is reconciled now. The window-id
        // snapshot is taken before any baseline is consumed so `soleWindow` sees every window that was open together.
        var windowIds = new HashSet<string>(baselines.Keys, StringComparer.Ordinal);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var todo in items)
        {
            foreach (var sha in todo.AllCommitIds())
            {
                owned.Add(sha);
            }
        }

        StepCommitResult? current = null;
        var pathFallbackIds = new List<string>();
        foreach (var todo in items)
        {
            ct.ThrowIfCancellationRequested();
            if (todo.Status == TodoStatus.InProgress)
            {
                continue;
            }

            if (todo.Status != TodoStatus.Done)
            {
                if (baselines.Remove(todo.Id))
                {
                    windows.Write(item.SessionId, root, baselines);
                }

                continue;
            }

            baselines.TryGetValue(todo.Id, out var baseline);
            baselines.Remove(todo.Id);
            var result = await ReconcileTodoLockedAsync(todo, baseline, windowIds, owned, root, ct).ConfigureAwait(false);
            windows.Write(item.SessionId, root, baselines);
            if (result.ChangePathsAttached)
            {
                pathFallbackIds.Add(todo.Id);
            }

            if (string.Equals(todo.Id, item.Id, StringComparison.Ordinal))
            {
                current = result;
            }
        }

        if (current is not null)
        {
            return current with { PathFallbackStepIds = pathFallbackIds };
        }

        return new StepCommitResult(
            StepCommitOutcome.NoChanges,
            existing.CommitId,
            "The step is not done; no step commit was reconciled.");
    }

    private async Task<bool> CaptureMissingWindowsLockedAsync(
        string sessionId,
        string root,
        IReadOnlyList<TodoItem> items,
        Dictionary<string, StepWorkWindow> baselines,
        CancellationToken ct)
    {
        var changed = false;
        foreach (var todo in items)
        {
            if (todo.Status != TodoStatus.InProgress || baselines.ContainsKey(todo.Id))
            {
                continue;
            }

            var paths = await ReadUncommittedPathsAsync(root, ct).ConfigureAwait(false);
            var head = await git.RevParseAsync(root, "HEAD", ct).ConfigureAwait(false);
            var shared = HasOtherOpenWindow(root, sessionId);
            baselines[todo.Id] = new StepWorkWindow(paths, head, shared);
            changed = true;
            if (shared)
            {
                MarkOtherSessionsShared(root, sessionId);
            }
        }

        return changed;
    }

    private async Task<StepCommitResult> ReconcileTodoLockedAsync(
        TodoItem existing,
        StepWorkWindow? baseline,
        HashSet<string> windowIds,
        HashSet<string> owned,
        string root,
        CancellationToken ct)
    {
        if (baseline is null && HasChangeSet(existing.Artifacts))
        {
            return await NoChangesAsync(existing.Id, existing, "No fresh work window; the step's change set is unchanged.", ct).ConfigureAwait(false);
        }

        var currentEntries = await git.GetStatusAsync(root, includeUntracked: true, ct).ConfigureAwait(false);
        var currentPaths = PathsOf(currentEntries);
        var pathComparer = PathComparer;
        var currentSet = new HashSet<string>(currentPaths, pathComparer);
        IReadOnlyList<string> baselinePaths = baseline is null ? [] : baseline.Paths;
        var baselineSet = new HashSet<string>(baselinePaths, pathComparer);
        var deltaPaths = new List<string>();
        foreach (var path in currentPaths)
        {
            if (baseline is not null && !baselineSet.Contains(path))
            {
                deltaPaths.Add(path);
            }
        }

        var exclusive = baseline is not null
                        && !baseline.Shared
                        && !HasOtherOpenWindow(root, existing.SessionId);
        var soleWindow = windowIds.Count == 1 && windowIds.Contains(existing.Id);

        var adopted = new List<TodoArtifact>();
        if (baseline?.Head is { Length: > 0 } baselineHead && exclusive && soleWindow)
        {
            foreach (var commit in await CommitsSinceOldestAsync(root, baselineHead, ct).ConfigureAwait(false))
            {
                if (owned.Add(commit.Sha))
                {
                    adopted.Add(new TodoArtifact(TodoArtifactKind.Commit, commit.Sha));
                }
            }
        }

        if (deltaPaths.Count == 0 && adopted.Count == 0)
        {
            return await NoChangesAsync(existing.Id, existing, "No uncommitted changes beyond this step's work window.", ct).ConfigureAwait(false);
        }

        var artifacts = new List<TodoArtifact>((existing.Artifacts?.Count ?? 0) + adopted.Count + deltaPaths.Count + 1);
        if (existing.Artifacts is not null)
        {
            foreach (var artifact in existing.Artifacts)
            {
                if (artifact.Kind != TodoArtifactKind.Change)
                {
                    artifacts.Add(artifact);
                }
            }
        }

        artifacts.AddRange(adopted);

        TodoArtifact? deltaCommit = null;
        string? subject = null;
        var commitAttempted = false;
        if (isEnabled()
            && baseline is not null
            && deltaPaths.Count > 0
            && baselinePaths.All(path => !currentSet.Contains(path))
            && exclusive)
        {
            commitAttempted = true;
            subject = BuildMessage(existing);
            try
            {
                var commit = await git.TryCommitPathsExactAsync(root, deltaPaths, subject, ct).ConfigureAwait(false);
                if (commit is not null)
                {
                    deltaCommit = new TodoArtifact(TodoArtifactKind.Commit, commit);
                }
            }
            catch (GitException exception)
            {
                ForgeLog.Warn("step-commit", $"step '{existing.Id}' commit was refused: {exception.Message}");
            }
        }

        var pathFallback = deltaCommit is null && deltaPaths.Count > 0;
        if (deltaCommit is not null)
        {
            owned.Add(deltaCommit.Value);
            artifacts.Add(deltaCommit);
        }
        else if (pathFallback)
        {
            foreach (var path in deltaPaths)
            {
                artifacts.Add(new TodoArtifact(TodoArtifactKind.Change, path));
            }

            if (commitAttempted)
            {
                ForgeLog.Warn("step-commit", $"step '{existing.Id}' attached its changed paths because git did not make the step commit.");
            }
        }

        // The stored CommitId names the commit this reconcile produced (or adopted); a pure path-list fallback on a reopened
        // step leaves it empty instead of re-pointing at an older revision's commit.
        var newCommitId = deltaCommit?.Value
                          ?? (adopted.Count > 0 ? adopted[^1].Value : existing.CommitId);
        var updated = await store.SetStepArtifactsAsync(existing.Id, artifacts, newCommitId, null, ct).ConfigureAwait(false);
        if (updated is null)
        {
            return new StepCommitResult(StepCommitOutcome.Skipped, null, "The TODO disappeared before its step result was stored.");
        }

        if (deltaCommit is not null)
        {
            await ReleaseCommittedClaimsAsync(root, deltaPaths).ConfigureAwait(false);
            return new StepCommitResult(
                StepCommitOutcome.Committed,
                deltaCommit.Value,
                $"Committed {Short(deltaCommit.Value)}: {subject}"
                + (adopted.Count > 0 ? $" (adopted {adopted.Count} earlier commit{(adopted.Count == 1 ? string.Empty : "s")})" : string.Empty));
        }

        if (adopted.Count > 0)
        {
            return new StepCommitResult(
                StepCommitOutcome.Committed,
                newCommitId,
                $"Adopted {adopted.Count} commit{(adopted.Count == 1 ? string.Empty : "s")} in the step window."
                + (pathFallback ? " The remaining delta is attached as changed paths." : string.Empty))
            {
                ChangePathsAttached = pathFallback,
            };
        }

        return new StepCommitResult(
            StepCommitOutcome.NoChanges,
            newCommitId,
            $"Attached {deltaPaths.Count} changed path{(deltaPaths.Count == 1 ? string.Empty : "s")} for review instead of a commit.")
        {
            ChangePathsAttached = true,
        };
    }

    private async Task<StepCommitResult> NoChangesAsync(string id, TodoItem existing, string message, CancellationToken ct)
    {
        if (existing.CommitError is not null)
        {
            await store.SetStepArtifactsAsync(id, existing.Artifacts, existing.CommitId, null, ct).ConfigureAwait(false);
        }

        return new StepCommitResult(StepCommitOutcome.NoChanges, existing.CommitId, message);
    }

    private async Task<string?> ResolveWorktreeAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var session = await sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null
            || !string.IsNullOrWhiteSpace(session.ParentSessionId)
            || string.IsNullOrWhiteSpace(session.WorktreePath))
        {
            return null;
        }

        string root;
        try
        {
            root = Path.GetFullPath(session.WorktreePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            ForgeLog.Warn("step-window", $"session '{sessionId}' has an invalid worktree path: {exception.Message}");
            return null;
        }

        if (!Directory.Exists(root) || !await git.IsRepositoryAsync(root, ct).ConfigureAwait(false))
        {
            return null;
        }

        return root;
    }

    private async Task<IReadOnlyList<string>> ReadUncommittedPathsAsync(string root, CancellationToken ct)
    {
        var entries = await git.GetStatusAsync(root, includeUntracked: true, ct).ConfigureAwait(false);
        return PathsOf(entries);
    }

    private static IReadOnlyList<string> PathsOf(IReadOnlyList<GitStatusEntry> entries)
    {
        var paths = new List<string>(entries.Count);
        var seen = new HashSet<string>(PathComparer);
        foreach (var entry in entries)
        {
            Add(entry.Path);
            if (entry.Kind == GitStatusKind.Renamed && !string.IsNullOrWhiteSpace(entry.OriginalPath))
            {
                Add(entry.OriginalPath);
            }
        }

        return paths;

        void Add(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || IsAppStatePath(path))
            {
                return;
            }

            if (seen.Add(path))
            {
                paths.Add(path);
            }
        }
    }

    private static bool IsAppStatePath(string path) =>
        string.Equals(path, WorkspaceLayout.ContextDirectory, PathComparison)
        || path.StartsWith(AppStatePrefix, PathComparison);

    private bool HasOtherOpenWindow(string root, string sessionId)
    {
        foreach (var file in windows.ReadAll())
        {
            if (IsOtherOpenWindow(file, root, sessionId))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOtherOpenWindow(StepWorkWindowFile file, string root, string sessionId) =>
        !string.Equals(file.SessionId, sessionId, StringComparison.Ordinal)
        && file.Items.Count > 0
        && SameWorktree(file.WorktreePath, root);

    private void MarkOtherSessionsShared(string root, string sessionId)
    {
        foreach (var file in windows.ReadAll())
        {
            if (!IsOtherOpenWindow(file, root, sessionId)
                || file.Items.Values.All(static window => window.Shared))
            {
                continue;
            }

            var updated = new Dictionary<string, StepWorkWindow>(StringComparer.Ordinal);
            foreach (var (id, window) in file.Items)
            {
                updated[id] = window.Shared ? window : window with { Shared = true };
            }

            windows.Write(file.SessionId, root, updated);
        }
    }

    private async Task<IReadOnlyList<GitCommitInfo>> CommitsSinceOldestAsync(
        string root,
        string sinceSha,
        CancellationToken ct)
    {
        if (await git.RevParseAsync(root, sinceSha, ct).ConfigureAwait(false) is not { } resolved
            || await git.RevParseAsync(root, "HEAD", ct).ConfigureAwait(false) is not { } head)
        {
            return [];
        }

        try
        {
            var commits = await git.GetCommitsAsync(root, resolved, head, CommitListLimit, ct).ConfigureAwait(false);
            var oldest = new List<GitCommitInfo>(commits.Count);
            for (var index = commits.Count - 1; index >= 0; index--)
            {
                oldest.Add(commits[index]);
            }

            return oldest;
        }
        catch (GitException exception)
        {
            ForgeLog.Warn("step-window", $"could not read the commits since {Short(sinceSha)}: {exception.Message}");
            return [];
        }
    }

    private async Task ReleaseCommittedClaimsAsync(string root, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            await checkpoints.ReleaseWrittenPathsAsync(root, paths, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("step-commit", $"could not release the write journal claims of '{root}': {exception.Message}");
        }
    }

    private static void PruneMissingBaselines(Dictionary<string, StepWorkWindow> baselines, IReadOnlyList<TodoItem> items)
    {
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            live.Add(item.Id);
        }

        List<string>? dead = null;
        foreach (var id in baselines.Keys)
        {
            if (!live.Contains(id))
            {
                (dead ??= []).Add(id);
            }
        }

        if (dead is null)
        {
            return;
        }

        foreach (var id in dead)
        {
            baselines.Remove(id);
        }
    }

    private static bool HasChangeSet(IReadOnlyList<TodoArtifact>? artifacts)
    {
        if (artifacts is null)
        {
            return false;
        }

        foreach (var artifact in artifacts)
        {
            if (artifact.Kind is TodoArtifactKind.Commit or TodoArtifactKind.Change
                && !string.IsNullOrWhiteSpace(artifact.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildMessage(TodoItem item) =>
        FirstLine(item.CommitSubject) ?? FirstLine(item.Title) ?? FallbackSubject;

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return null;
    }

    private static bool SameWorktree(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                PathComparison);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Short(string sha) => sha.Length <= 7 ? sha : sha[..7];

    private SemaphoreSlim Gate(string root) =>
        gates.GetOrAdd(Path.TrimEndingDirectorySeparator(root), static _ => new SemaphoreSlim(1, 1));
}
