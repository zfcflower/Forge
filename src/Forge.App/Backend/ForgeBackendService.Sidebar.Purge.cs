using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Backend;

internal sealed record SidebarContextCleanup(string Directory, bool Whole, IReadOnlyList<string> Files);

internal sealed record SidebarPurgeRecord(string SessionId, SidebarContextCleanup? Context = null, string WorkspacePath = "");

internal sealed partial class ForgeBackendService
{
    private async Task<IReadOnlyList<SessionInfo>> AllSidebarSessionsAsync(string? projectId, CancellationToken ct)
    {
        var query = new SessionQuery { ProjectId = projectId };
        var live = await _sessions.QueryAsync(query, ct).ConfigureAwait(false);
        var history = await _sessions.ListHistoryAsync(query, ct).ConfigureAwait(false);
        var removed = new List<SessionInfo>();
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Status == SessionStatus.Deleted)
            {
                removed.Add(history[i]);
            }
        }

        if (removed.Count == 0)
        {
            return live;
        }

        var combined = new List<SessionInfo>(live.Count + removed.Count);
        combined.AddRange(live);
        combined.AddRange(removed);
        return combined;
    }

    private static List<SessionInfo> SidebarDescendants(string sessionId, IReadOnlyList<SessionInfo> all)
    {
        var byParent = new Dictionary<string, List<SessionInfo>>(StringComparer.Ordinal);
        for (var i = 0; i < all.Count; i++)
        {
            var session = all[i];
            if (session.ParentSessionId is not { Length: > 0 } parent)
            {
                continue;
            }

            if (!byParent.TryGetValue(parent, out var children))
            {
                children = [];
                byParent[parent] = children;
            }

            children.Add(session);
        }

        var found = new List<SessionInfo>();
        var pending = new Stack<string>();
        pending.Push(sessionId);
        while (pending.Count > 0)
        {
            if (!byParent.TryGetValue(pending.Pop(), out var children))
            {
                continue;
            }

            for (var i = 0; i < children.Count; i++)
            {
                found.Add(children[i]);
                pending.Push(children[i].Id);
            }
        }

        return found;
    }

    private async Task<IReadOnlyList<string>> ReadSidebarReplyTextsAsync(string sessionId, CancellationToken ct)
    {
        var texts = new List<string>();
        await foreach (var stored in _sessions.ReadAsync(sessionId, 1, null, ct).ConfigureAwait(false))
        {
            if (stored.Message.Role != MessageRole.Assistant)
            {
                continue;
            }

            foreach (var block in stored.Message.Content)
            {
                if (block is TextBlock text && text.Text.Length > 0)
                {
                    texts.Add(text.Text);
                }
            }
        }

        return texts;
    }

    private async Task<string?> ReadSidebarRepliesTextAsync(string sessionId, CancellationToken ct)
    {
        var texts = await ReadSidebarReplyTextsAsync(sessionId, ct).ConfigureAwait(false);
        return texts.Count == 0 ? string.Empty : string.Join(' ', texts);
    }

    private static string SidebarContextKey(string relative) => WorkspaceLayout.ContextDirectory + "/" + relative;

    private static bool SidebarRepliesName(string repliesText, string relative) =>
        repliesText.Length > 0
        && relative.Length > 0
        && repliesText.Contains(SidebarContextKey(relative), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> SidebarContextFiles(string contextDirectory)
    {
        if (!Directory.Exists(contextDirectory))
        {
            return [];
        }

        try
        {
            var root = Path.GetFullPath(contextDirectory);
            var files = new List<string>();
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (relative.Length > 0 && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal))
                {
                    files.Add(relative);
                }
            }

            files.Sort(StringComparer.Ordinal);
            return files;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("tree", $"could not list the workspace context files under '{contextDirectory}': {exception.Message}");
            return [];
        }
    }

    private async Task<IReadOnlyDictionary<string, SidebarPurgeRecord>> PlanSidebarPurgeCleanupAsync(
        SessionInfo session,
        IReadOnlyList<SessionInfo> all,
        CancellationToken ct)
    {
        var removed = new List<SessionInfo>(SidebarDescendants(session.Id, all)) { session };
        var removedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < removed.Count; i++)
        {
            removedIds.Add(removed[i].Id);
        }

        var survivors = new List<SessionInfo>();
        for (var i = 0; i < all.Count; i++)
        {
            if (!removedIds.Contains(all[i].Id))
            {
                survivors.Add(all[i]);
            }
        }

        var groups = new Dictionary<string, List<SessionInfo>>(PathComparer);
        for (var i = 0; i < removed.Count; i++)
        {
            var directory = NormalizeDirectory(SidebarSessionDirectory(removed[i]));
            if (!groups.TryGetValue(directory, out var members))
            {
                members = [];
                groups[directory] = members;
            }

            members.Add(removed[i]);
        }

        var records = new Dictionary<string, SidebarPurgeRecord>(StringComparer.Ordinal);
        foreach (var pair in groups)
        {
            var members = pair.Value;
            var directory = SidebarSessionDirectory(members[0]);
            var contextDirectory = WorkspaceLayout.ContextPath(directory);
            SidebarContextCleanup? cleanup = null;
            if (Directory.Exists(contextDirectory))
            {
                var files = SidebarContextFiles(contextDirectory);
                if (files.Count > 0)
                {
                    var directorySurvivors = new List<SessionInfo>();
                    for (var i = 0; i < survivors.Count; i++)
                    {
                        if (SameDirectory(SidebarSessionDirectory(survivors[i]), directory))
                        {
                            directorySurvivors.Add(survivors[i]);
                        }
                    }

                    if (directorySurvivors.Count == 0)
                    {
                        cleanup = new SidebarContextCleanup(directory, true, []);
                    }
                    else
                    {
                        cleanup = await SharedSidebarDirectoryCleanupAsync(
                            members,
                            files,
                            directory,
                            directorySurvivors,
                            ct).ConfigureAwait(false);
                    }
                }
            }

            for (var i = 0; i < members.Count; i++)
            {
                records[members[i].Id] = new SidebarPurgeRecord(
                    members[i].Id,
                    cleanup,
                    ResolveSessionWorkingDirectory(members[i]));
            }
        }

        return records;
    }

    private async Task<SidebarContextCleanup?> SharedSidebarDirectoryCleanupAsync(
        IReadOnlyList<SessionInfo> removed,
        IReadOnlyList<string> files,
        string directory,
        IReadOnlyList<SessionInfo> survivors,
        CancellationToken ct)
    {
        var survivorNamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < survivors.Count; i++)
        {
            string? text;
            try
            {
                text = await ReadSidebarRepliesTextAsync(survivors[i].Id, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"could not read the replies of '{survivors[i].Id}' for its context cleanup: {exception.Message}");
                return null;
            }

            if (text is null)
            {
                return null;
            }

            for (var f = 0; f < files.Count; f++)
            {
                if (SidebarRepliesName(text, files[f]))
                {
                    survivorNamed.Add(files[f]);
                }
            }
        }

        var removedNamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < removed.Count; i++)
        {
            string? text;
            try
            {
                text = await ReadSidebarRepliesTextAsync(removed[i].Id, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"could not read the replies of '{removed[i].Id}' for its context cleanup: {exception.Message}");
                continue;
            }

            if (text is null)
            {
                continue;
            }

            for (var f = 0; f < files.Count; f++)
            {
                if (SidebarRepliesName(text, files[f]))
                {
                    removedNamed.Add(files[f]);
                }
            }
        }

        var named = new List<string>();
        for (var i = 0; i < files.Count; i++)
        {
            if (removedNamed.Contains(files[i]) && !survivorNamed.Contains(files[i]))
            {
                named.Add(files[i]);
            }
        }

        return named.Count == 0 ? null : new SidebarContextCleanup(directory, false, named);
    }

    private async Task<(IReadOnlyList<string> Removed, string? Warning, string? Error)> PurgeSidebarSessionAsync(
        SessionInfo session,
        CancellationToken ct)
    {
        IReadOnlyDictionary<string, SidebarPurgeRecord> plans;
        IReadOnlyList<string> purged;
        try
        {
            var all = await AllSidebarSessionsAsync(session.ProjectId, ct).ConfigureAwait(false);
            plans = await PlanSidebarPurgeCleanupAsync(session, all, ct).ConfigureAwait(false);
            purged = await _sessions.PurgeAsync(session.Id, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var reason = exception is OperationCanceledException ? ForgeSidebarText.Cancelled() : exception.Message;
            return ([], null, ForgeSidebarText.PurgeFailed(session.Title, reason));
        }

        var failures = new List<string>();
        for (var i = 0; i < purged.Count; i++)
        {
            var id = purged[i];
            ReleaseSidebarSessionHosts(id);
            try
            {
                var record = plans.TryGetValue(id, out var planned) ? planned : new SidebarPurgeRecord(id);
                await CleanUpSidebarPurgedAsync(record, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"purge cleanup of '{id}' failed: {exception.Message}");
                failures.Add(purged.Count > 1 ? id + ": " + exception.Message : exception.Message);
            }
        }

        var warning = failures.Count == 0
            ? null
            : ForgeSidebarText.PurgePartial(string.Join("; ", failures.Distinct(StringComparer.Ordinal)));
        return (purged, warning, null);
    }

    internal bool ReleaseIdleSessionHost(string sessionId) => TryDisposeIdleSessionHosts(sessionId);

    private bool TryDisposeIdleSessionHosts(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        List<AgentHost> hosts = [];
        lock (_sessionHostLifecycleLock)
        {
            if (IsSessionOpenInUi(sessionId) || HasLiveWork(sessionId))
            {
                return false;
            }

            foreach (var candidate in HostsForSession(sessionId))
            {
                if (candidate.HasLiveSubAgents || (SurfaceOf(candidate)?.ActiveLeases ?? 0) > 0)
                {
                    return false;
                }
            }

            DetachSessionHostsLocked(sessionId, hosts);
        }

        FinalizeDisposedSessionHosts(sessionId, hosts);
        return true;
    }

    private void DetachSessionHostsLocked(string sessionId, List<AgentHost> hosts)
    {
        var prefix = sessionId + "|";
        if (_sessionHosts.Remove(sessionId, out var tracked))
        {
            foreach (var host in tracked)
            {
                if (!hosts.Contains(host))
                {
                    hosts.Add(host);
                }
            }
        }

        foreach (var key in _hostByKey.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) && _hostByKey.TryRemove(key, out var host))
            {
                if (!hosts.Contains(host))
                {
                    hosts.Add(host);
                }
            }
        }

        if (_hostBySession.TryRemove(sessionId, out var live) && !hosts.Contains(live))
        {
            hosts.Add(live);
        }

        foreach (var key in _detachedHosts.Where(pair => string.Equals(pair.Value, sessionId, StringComparison.Ordinal))
                     .Select(static pair => pair.Key)
                     .ToArray())
        {
            _detachedHosts.Remove(key);
        }

        _sessionHostSnapshots.TryRemove(sessionId, out _);

        foreach (var key in _hostModels.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _hostModels.TryRemove(key, out _);
            }
        }

        _rootBySession.TryRemove(sessionId, out _);
    }

    private void FinalizeDisposedSessionHosts(string sessionId, List<AgentHost> hosts)
    {
        for (var i = 0; i < hosts.Count; i++)
        {
            var host = hosts[i];
            ReleaseHostSurface(sessionId, host);
            host.CloseBackgroundChildren("the session is closing");
            host.Dispose();
        }

        ReleaseAcpHandlesForSession(sessionId);
        PruneSubAgentMetricStates(sessionId);
        _sessionEventCallbacks.TryRemove(sessionId, out _);
        _pendingDeliveries.TryRemove(new KeyValuePair<string, int>(sessionId, 0));
        StopPromptWatcher(sessionId);
    }

    private void SetPendingHostReleaseLocked(string sessionId, byte reason)
    {
        if (!_pendingHostReleases.TryGetValue(sessionId, out var current) || current != 0)
        {
            _pendingHostReleases[sessionId] = reason;
        }
    }

    private void ReleaseSidebarSessionHosts(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        List<AgentHost> hosts = [];
        lock (_sessionHostLifecycleLock)
        {
            if (IsSessionOpenInUi(sessionId) || HasLiveWork(sessionId))
            {
                // Work still owns this session's host, or the tab is still open for it: releasing it now would pull the host
                // out from under that work or leave an open tab pointing at a disposed host. Remember the unconditional
                // archive/purge release (reason 0, never downgraded by a UI close) and let the settle/close path retry.
                SetPendingHostReleaseLocked(sessionId, 0);
                return;
            }

            _pendingHostReleases.TryRemove(sessionId, out _);
            DetachSessionHostsLocked(sessionId, hosts);
            _uiOpenSessions.TryRemove(sessionId, out _);
            _sessionEventCallbacks.TryRemove(sessionId, out _);
            _pendingDeliveries.TryRemove(sessionId, out _);
        }

        // The session is going away (archived, purged): a background child or shell job that outlived its turn must not keep
        // running with nobody able to stop it or read its report. Neither is delivered - there is no reader left.
        _backgroundJobTracker.Stop(sessionId, deliver: false);
        FinalizeDisposedSessionHosts(sessionId, hosts);
        _approvalHandler.ReleaseSession(sessionId);
        _questionHandler.ReleaseSession(sessionId);
    }

    /// <summary>
    /// Releases a session that was archived, purged or closed in the UI while it still had work or an open tab, once that
    /// work has settled and the tab is closed. Every place work ends calls it - a turn, a background job, a spawned child,
    /// a receipt hand-over - and repeated calls are idempotent.
    /// </summary>
    private void RetryPendingHostRelease(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        byte reason;
        lock (_sessionHostLifecycleLock)
        {
            if (!_pendingHostReleases.TryGetValue(sessionId, out reason))
            {
                return;
            }

            if (_uiOpenSessions.ContainsKey(sessionId))
            {
                if (reason == 1)
                {
                    _pendingHostReleases.TryRemove(sessionId, out _);
                }

                return;
            }

            if (HasLiveWork(sessionId))
            {
                return;
            }
        }

        if (reason == 0)
        {
            ReleaseSidebarSessionHosts(sessionId);
            return;
        }

        if (TryDisposeIdleSessionHosts(sessionId))
        {
            lock (_sessionHostLifecycleLock)
            {
                if (_pendingHostReleases.TryGetValue(sessionId, out var current) && current == 1)
                {
                    _pendingHostReleases.TryRemove(sessionId, out _);
                }
            }
        }
    }

    private async Task CleanUpSidebarPurgedAsync(
        SidebarPurgeRecord record,
        CancellationToken ct)
    {
        List<Exception>? failures = null;
        try
        {
            await _stepCommitter.RemoveSessionAsync(record.SessionId, ct).ConfigureAwait(false);
            await RunReviewMutationAsync(
                    record.WorkspacePath,
                    () => _reviews.DeleteSessionAsync(record.SessionId, ct),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            (failures ??= []).Add(exception);
        }

        ct.ThrowIfCancellationRequested();
        if (record.Context is { } context)
        {
            try
            {
                await PurgeSidebarContextAsync(context, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            var messages = new List<string>(failures.Count);
            for (var i = 0; i < failures.Count; i++)
            {
                messages.Add(failures[i].Message);
            }

            throw new IOException(
                string.Join("; ", messages),
                failures.Count == 1 ? failures[0] : new AggregateException(failures));
        }
    }

    private static async Task PurgeSidebarContextAsync(SidebarContextCleanup cleanup, CancellationToken ct)
    {
        var contextDirectory = WorkspaceLayout.ContextPath(cleanup.Directory);
        if (!Directory.Exists(contextDirectory))
        {
            return;
        }

        var root = Path.GetFullPath(contextDirectory);
        if (cleanup.Whole)
        {
            await SharedTrash.MoveToTrashAsync(root, ct).ConfigureAwait(false);
            return;
        }

        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var i = 0; i < cleanup.Files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var relative = cleanup.Files[i];
            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(prefix, comparison))
            {
                throw new IOException($"Context file '{relative}' resolves outside '{root}'.");
            }

            if (File.Exists(full))
            {
                await SharedTrash.MoveToTrashAsync(full, ct).ConfigureAwait(false);
            }
        }

        PruneEmptySidebarContextDirectories(root);
    }

    private static void PruneEmptySidebarContextDirectories(string root)
    {
        string[] directories;
        try
        {
            directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("tree", $"could not list the context subfolders of '{root}' to prune them: {exception.Message}");
            return;
        }

        Array.Sort(directories, static (left, right) =>
            right.Count(static ch => ch == Path.DirectorySeparatorChar)
                .CompareTo(left.Count(static ch => ch == Path.DirectorySeparatorChar)));
        for (var i = 0; i < directories.Length; i++)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directories[i]).Any())
                {
                    Directory.Delete(directories[i]);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("tree", $"could not prune the context folder '{directories[i]}': {exception.Message}");
            }
        }
    }
}
