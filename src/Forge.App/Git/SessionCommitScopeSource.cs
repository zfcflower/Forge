using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// Answers <see cref="ISessionCommitScopeSource"/> from the session row: both a root session and a user-driven child
/// session (<c>child_driver = user</c>) own only the paths their own turns changed, while a model-spawned sub-agent owns
/// nothing - it inherits its parent's worktree, so committing there would sweep the parent's work into the child's step.
/// <para>Own paths come from the session's own turn checkpoints, never from a store of their own: every turn records the tree
/// before and after it, so the files of that window are exactly what the session changed (leaving pre-existing WIP in the
/// worktree untouched). The turn still running has no after-tree yet, so it is measured against the worktree as it is now -
/// otherwise the work of the very step being committed would be missing from its own commit. Both are whole-tree diffs, so
/// a file touched concurrently in the same window counts as this session's too: the worktree is shared and the split cannot
/// be finer than the turn.</para>
/// </summary>
internal sealed class SessionCommitScopeSource(
    ISessionStore sessions,
    ITurnCheckpointStore checkpoints,
    GitCli git)
    : ISessionCommitScopeSource
{
    /// <summary>
    /// The union over a session's *finished* turns, keyed by the checksum of the checkpoint list it came from. Finished turns are
    /// append-only, so a matching key means the same answer; the turn still running is measured afresh on every call, because
    /// its own work keeps landing. Without this, a dock refresh after every turn would re-diff every turn the session ever ran.
    /// </summary>
    private const int MaxCachedSessions = 64;

    private readonly Lock cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string SessionId, string Key, IReadOnlyList<string> Paths)>> finished =
        new(StringComparer.Ordinal);
    private readonly LinkedList<(string SessionId, string Key, IReadOnlyList<string> Paths)> finishedOrder = new();
    private readonly Dictionary<string, string> checkpointFailures = new(StringComparer.Ordinal);

    /// <summary>Sessions with nothing to commit here, and the sentence the agent and the TODO row read as the reason.</summary>
    internal const string ModelChildReason =
        "This session was spawned by an agent, and it shares its parent's worktree, so nothing is committed here.";

    internal const string NoWorktreeReason =
        "The session has no worktree of its own, so nothing is committed here.";

    internal const string UnknownSessionReason =
        "The session is not in the store, so there is no worktree to commit into.";

    public async Task<SessionCommitScope> ResolveAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return SessionCommitScope.None(UnknownSessionReason);
        }

        var session = await sessions.GetSessionAsync(sessionId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return SessionCommitScope.None(UnknownSessionReason);
        }

        if (string.IsNullOrWhiteSpace(session.WorktreePath))
        {
            return SessionCommitScope.None(NoWorktreeReason);
        }

        if (string.IsNullOrWhiteSpace(session.ParentSessionId))
        {
            await EnsureHealthyOrCleanAsync(sessionId, session.WorktreePath, ct).ConfigureAwait(false);
            return SessionCommitScope.Own(session.WorktreePath, await OwnPathsAsync(sessionId, session.WorktreePath, ct).ConfigureAwait(false));
        }

        if (!string.Equals(session.ChildDriver, ViewModels.AgentSessionKinds.ChildDriverUser, StringComparison.Ordinal))
        {
            return SessionCommitScope.None(ModelChildReason);
        }

        await EnsureHealthyOrCleanAsync(sessionId, session.WorktreePath, ct).ConfigureAwait(false);
        return SessionCommitScope.Own(session.WorktreePath, await OwnPathsAsync(sessionId, session.WorktreePath, ct).ConfigureAwait(false));
    }

    /// <summary>Records that a turn failed to snapshot its start checkpoint so a dirty worktree fails closed until clean.</summary>
    internal void NoteCheckpointFailure(string sessionId, string reason)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(reason))
        {
            return;
        }

        lock (cacheGate)
        {
            checkpointFailures[sessionId] = reason;
        }
    }

    internal void ClearCheckpointFailure(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (cacheGate)
        {
            checkpointFailures.Remove(sessionId);
        }
    }

    private async Task EnsureHealthyOrCleanAsync(string sessionId, string worktree, CancellationToken ct)
    {
        string? failureReason;
        lock (cacheGate)
        {
            checkpointFailures.TryGetValue(sessionId, out failureReason);
        }

        if (failureReason is null)
        {
            return;
        }

        var anyChanges = await git.GetStatusAsync(worktree, includeUntracked: true, ct).ConfigureAwait(false);
        if (anyChanges.Count == 0)
        {
            ClearCheckpointFailure(sessionId);
            return;
        }

        throw new InvalidOperationException(
            $"Turn checkpoint failed ({failureReason}); cannot isolate this session's changes safely while the worktree has uncommitted changes.");
    }

    /// <summary>
    /// The paths this session's own turns — plus its model-spawned (<c>child_driver IS NULL</c>) descendants' runs — touched,
    /// in no particular order. Completed turns use the tree they recorded (without letting an orphaned unclosed earlier turn
    /// hide later completed turns); if a tracked session's newest turn is still running (no after-tree), it is measured against
    /// the current worktree at most once per directory per answer. User-driven child sessions (<c>child_driver = user</c>) own
    /// their own scopes and are never traversed here.
    /// </summary>
    private async Task<IReadOnlyList<string>> OwnPathsAsync(string sessionId, string worktree, CancellationToken ct)
    {
        var tracked = await OwnedCheckpointSessionsAsync(sessionId, ct).ConfigureAwait(false);
        var completed = new List<TurnCheckpoint>();
        var open = new List<TurnCheckpoint>();
        var keyBuilder = new StringBuilder();
        foreach (var trackedSessionId in tracked)
        {
            var stored = await checkpoints.ListAsync(trackedSessionId, ct).ConfigureAwait(false);
            if (stored.Count == 0)
            {
                continue;
            }

            foreach (var checkpoint in stored)
            {
                if (string.IsNullOrWhiteSpace(checkpoint.TreeAfter))
                {
                    continue;
                }

                completed.Add(checkpoint);
                keyBuilder
                    .Append(checkpoint.SessionId)
                    .Append(':')
                    .Append(checkpoint.Turn.ToString(CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(checkpoint.TreeAfter)
                    .Append(';');
            }

            // Only the newest checkpoint of each tracked session can represent a turn/run still in flight: an older row left
            // unclosed by an earlier crash or snapshot failure must not sweep later external edits into the session.
            var latest = stored[^1];
            if (string.IsNullOrWhiteSpace(latest.TreeAfter) && !string.IsNullOrWhiteSpace(latest.TreeBefore))
            {
                open.Add(latest);
            }
        }

        if (completed.Count == 0 && open.Count == 0)
        {
            return [];
        }

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (completed.Count > 0)
        {
            var key = keyBuilder.ToString();
            if (TryGetFinished(sessionId, key, out var cachedPaths))
            {
                foreach (var path in cachedPaths)
                {
                    if (seen.Add(path))
                    {
                        paths.Add(path);
                    }
                }
            }
            else
            {
                var fromFinished = new List<string>();
                foreach (var checkpoint in completed)
                {
                    if (string.IsNullOrWhiteSpace(checkpoint.TreeBefore))
                    {
                        continue;
                    }

                    var directory = string.IsNullOrWhiteSpace(checkpoint.WorktreePath) ? worktree : checkpoint.WorktreePath;
                    foreach (var path in await git.GetTreeDiffPathsAsync(directory, checkpoint.TreeBefore, checkpoint.TreeAfter ?? string.Empty, ct).ConfigureAwait(false))
                    {
                        if (seen.Add(path))
                        {
                            fromFinished.Add(path);
                        }
                    }
                }

                SetFinished(sessionId, key, fromFinished);
                paths.AddRange(fromFinished);
            }
        }

        if (open.Count > 0)
        {
            var currentTrees = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var latest in open)
            {
                var directory = string.IsNullOrWhiteSpace(latest.WorktreePath) ? worktree : latest.WorktreePath;
                if (!currentTrees.TryGetValue(directory, out var currentTree))
                {
                    currentTree = await git.SnapshotTreeAsync(directory, ct).ConfigureAwait(false);
                    currentTrees[directory] = currentTree;
                }

                foreach (var path in await git.GetTreeDiffPathsAsync(directory, latest.TreeBefore, currentTree, ct).ConfigureAwait(false))
                {
                    if (seen.Add(path))
                    {
                        paths.Add(path);
                    }
                }
            }
        }

        return paths;
    }

    /// <summary>
    /// <paramref name="sessionId"/> followed by all of its model-spawned (<c>child_driver IS NULL</c>) descendant session ids
    /// in deterministic ordinal order. Stops at user-driven child sessions (<c>child_driver = user</c>), which own their own
    /// commit scope and their own model-spawned descendants.
    /// </summary>
    private async Task<IReadOnlyList<string>> OwnedCheckpointSessionsAsync(string sessionId, CancellationToken ct)
    {
        var descendants = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { sessionId };
        var queue = new Queue<string>();
        queue.Enqueue(sessionId);

        if (sessions is ISessionCatalog catalog)
        {
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                var children = await catalog.QueryAsync(new SessionQuery { ParentSessionId = parent }, ct).ConfigureAwait(false);
                foreach (var child in children)
                {
                    if (!string.IsNullOrEmpty(child.ChildDriver) || !visited.Add(child.Id))
                    {
                        continue;
                    }

                    descendants.Add(child.Id);
                    queue.Enqueue(child.Id);
                }
            }
        }
        else
        {
            var all = await sessions.ListSessionsAsync(workspacePath: null, ct).ConfigureAwait(false);
            var byParent = new Dictionary<string, List<SessionInfo>>(StringComparer.Ordinal);
            foreach (var candidate in all)
            {
                if (string.IsNullOrEmpty(candidate.ParentSessionId) || !string.IsNullOrEmpty(candidate.ChildDriver))
                {
                    continue;
                }

                if (!byParent.TryGetValue(candidate.ParentSessionId, out var list))
                {
                    list = [];
                    byParent[candidate.ParentSessionId] = list;
                }

                list.Add(candidate);
            }

            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                if (!byParent.TryGetValue(parent, out var children))
                {
                    continue;
                }

                foreach (var child in children)
                {
                    if (!visited.Add(child.Id))
                    {
                        continue;
                    }

                    descendants.Add(child.Id);
                    queue.Enqueue(child.Id);
                }
            }
        }

        if (descendants.Count == 0)
        {
            return [sessionId];
        }

        descendants.Sort(StringComparer.Ordinal);
        var result = new List<string>(descendants.Count + 1) { sessionId };
        result.AddRange(descendants);
        return result;
    }

    private bool TryGetFinished(string sessionId, string key, out IReadOnlyList<string> paths)
    {
        lock (cacheGate)
        {
            if (finished.TryGetValue(sessionId, out var node) && string.Equals(node.Value.Key, key, StringComparison.Ordinal))
            {
                finishedOrder.Remove(node);
                finishedOrder.AddFirst(node);
                paths = node.Value.Paths;
                return true;
            }
        }

        paths = [];
        return false;
    }

    private void SetFinished(string sessionId, string key, IReadOnlyList<string> paths)
    {
        lock (cacheGate)
        {
            if (finished.TryGetValue(sessionId, out var existing))
            {
                existing.Value = (sessionId, key, paths);
                finishedOrder.Remove(existing);
                finishedOrder.AddFirst(existing);
                return;
            }

            var node = finishedOrder.AddFirst((sessionId, key, paths));
            finished[sessionId] = node;
            while (finished.Count > MaxCachedSessions && finishedOrder.Last is { } oldest)
            {
                finishedOrder.RemoveLast();
                finished.Remove(oldest.Value.SessionId);
            }
        }
    }

    /// <summary>
    /// Records a <c>turn = 0</c> baseline checkpoint on <paramref name="newSessionId"/> carrying only the uncommitted paths
    /// owned by <paramref name="oldSessionId"/> (never unrelated worktree WIP).
    /// </summary>
    internal static async Task CarryBaselineAsync(
        ISessionCommitScopeSource scopes,
        ITurnCheckpointStore checkpoints,
        GitCli git,
        string directory,
        string oldSessionId,
        string newSessionId,
        CancellationToken ct)
    {
        var oldScope = await scopes.ResolveAsync(oldSessionId, ct).ConfigureAwait(false);
        var merged = new HashSet<string>(StringComparer.Ordinal);
        if (oldScope.Kind == SessionCommitScopeKind.Own && oldScope.Paths is { Count: > 0 } oldPaths)
        {
            foreach (var path in oldPaths)
            {
                merged.Add(path);
            }
        }

        var existing = await checkpoints.ListAsync(newSessionId, ct).ConfigureAwait(false);
        foreach (var checkpoint in existing)
        {
            if (checkpoint.Turn == 0
                && !string.IsNullOrWhiteSpace(checkpoint.TreeBefore)
                && !string.IsNullOrWhiteSpace(checkpoint.TreeAfter))
            {
                var baseDirectory = string.IsNullOrWhiteSpace(checkpoint.WorktreePath) ? directory : checkpoint.WorktreePath;
                foreach (var path in await git.GetTreeDiffPathsAsync(baseDirectory, checkpoint.TreeBefore, checkpoint.TreeAfter, ct).ConfigureAwait(false))
                {
                    merged.Add(path);
                }
            }
        }

        if (merged.Count == 0)
        {
            return;
        }

        var carriedPaths = merged.ToList();
        carriedPaths.Sort(StringComparer.Ordinal);
        var treeBefore = await git.SnapshotRevisionPathsTreeAsync(directory, "HEAD", carriedPaths, ct).ConfigureAwait(false);
        var treeAfter = await git.SnapshotPathsTreeAsync(directory, carriedPaths, ct).ConfigureAwait(false);
        if (!string.Equals(treeBefore, treeAfter, StringComparison.Ordinal))
        {
            await checkpoints.SetBaselineAsync(newSessionId, directory, treeBefore, treeAfter, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }
    }
}
