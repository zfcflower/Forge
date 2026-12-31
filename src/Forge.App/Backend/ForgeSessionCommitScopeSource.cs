using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.Workspace;

namespace Forge.App.Backend;

/// <summary>
/// Answers <see cref="ISessionCommitScopeSource"/> from the session row: an independent main session owns only the paths its
/// own turns changed, while a model-spawned sub-agent owns nothing - it inherits its parent's worktree, so committing there
/// would sweep the parent's work into the child's step.
/// <para>Own paths come from the session's own turn checkpoints: every turn records the tree before and after it, so the
/// files of that window are what the session changed (leaving pre-existing WIP in the worktree untouched). The turn still
/// running has no after-tree yet, so it is measured against the worktree as it is now - otherwise the work of the very step
/// being committed would be missing from its own commit. Both checkpoints and that current-worktree comparison use the
/// shared <see cref="GitSnapshotPolicy.ForDirectory"/> snapshot policy, so an omitted untracked file cannot look like a
/// change. The diffs are whole-tree diffs, so a path another session wrote
/// concurrently in the same window counts as this session's too; the sessions' write journals (the paths each session's
/// own tool calls recorded in the same worktree, see <c>ITurnCheckpointStore.ListWrittenPathsAsync</c>) take those out - a
/// path is kept only when this session's own subtree recorded it and no other session did, so a file two sessions' journals
/// both claim is left to the session that owns it. A path nobody recorded keeps the window attribution.</para>
/// </summary>
internal sealed class ForgeSessionCommitScopeSource(
    ISessionStore sessions,
    ITurnCheckpointStore checkpoints,
    GitCli git)
    : ISessionCommitScopeSource
{
    /// <summary>
    /// The union over a session's *finished* turns, folded per tracked session: completed checkpoints are append-only, so a
    /// newly completed turn only diffs that one checkpoint and merges its paths into the cached union instead of re-diffing
    /// every turn the session ever ran. The turn still running is measured afresh on every call, because its own work keeps
    /// landing; a changed or shortened checkpoint list falls back to a full recompute for that tracked session.
    /// </summary>
    private const int MaxCachedSessions = 64;

    private readonly Lock cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string SessionId, FinishedState State)>> finished = new(StringComparer.Ordinal);
    private readonly LinkedList<(string SessionId, FinishedState State)> finishedOrder = new();
    private readonly Dictionary<string, string> checkpointFailures = new(StringComparer.Ordinal);

    /// <summary>One completed checkpoint's identity: the diff inputs plus the directory they belong to.</summary>
    private sealed record CheckpointIdentity(int Turn, string Directory, string TreeBefore, string TreeAfter);

    /// <summary>One tracked session's completed checkpoints and the union of the paths their diffs touched, in first-seen order.</summary>
    private sealed class TrackedFinished
    {
        public required IReadOnlyList<CheckpointIdentity> Completed { get; init; }

        public required IReadOnlyList<string> Paths { get; init; }
    }

    /// <summary>The finished-turn cache of one root session, per tracked session.</summary>
    private sealed class FinishedState
    {
        public required IReadOnlyDictionary<string, TrackedFinished> Tracked { get; init; }
    }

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

        return SessionCommitScope.None(ModelChildReason);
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
    /// The paths this session's own turns — plus its model-spawned (<c>parent_session_id IS NOT NULL</c>) descendants'
    /// runs — touched, in no particular order. Completed turns use the tree they recorded (without letting an orphaned
    /// unclosed earlier turn hide later completed turns); if a tracked session's newest turn is still running (no after-tree),
    /// it is measured against the current worktree at most once per directory per answer. Other main sessions own their own
    /// scopes and are never traversed here. That turn window only proposes candidates: a path is this session's own when the
    /// session's write journal records it too, so a file somebody else changed while the turn ran (the user in their editor,
    /// an IDE save) stays out of the step commit.
    /// </summary>
    private async Task<IReadOnlyList<string>> OwnPathsAsync(string sessionId, string worktree, CancellationToken ct)
    {
        var tracked = await OwnedCheckpointSessionsAsync(sessionId, ct).ConfigureAwait(false);
        var storedBySession = new List<(string SessionId, IReadOnlyList<TurnCheckpoint> Stored)>(tracked.Count);
        var open = new List<TurnCheckpoint>();
        var hasCompleted = false;
        foreach (var trackedSessionId in tracked)
        {
            var stored = await checkpoints.ListAsync(trackedSessionId, ct).ConfigureAwait(false);
            if (stored.Count == 0)
            {
                continue;
            }

            storedBySession.Add((trackedSessionId, stored));
            if (!hasCompleted)
            {
                hasCompleted = HasCompleted(stored);
            }

            // Only the newest checkpoint of each tracked session can represent a turn/run still in flight: an older row left
            // unclosed by an earlier crash or snapshot failure must not sweep later external edits into the session.
            var latest = stored[^1];
            if (string.IsNullOrWhiteSpace(latest.TreeAfter) && !string.IsNullOrWhiteSpace(latest.TreeBefore))
            {
                open.Add(latest);
            }
        }

        if (!hasCompleted && open.Count == 0)
        {
            return [];
        }

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (hasCompleted)
        {
            TryGetFinished(sessionId, out var cachedState);
            var exactHit = cachedState is not null;
            var completedSessions = 0;
            foreach (var (trackedSessionId, stored) in storedBySession)
            {
                if (!HasCompleted(stored))
                {
                    continue;
                }

                completedSessions++;
                if (exactHit && (cachedState is null
                                 || !cachedState.Tracked.TryGetValue(trackedSessionId, out var cached)
                                 || !MatchesCompleted(stored, worktree, cached.Completed)))
                {
                    exactHit = false;
                }
            }

            if (exactHit && cachedState is not null && cachedState.Tracked.Count == completedSessions)
            {
                // The common dock-refresh hit: the whole state is unchanged, so reuse every cached path list as-is.
                foreach (var (trackedSessionId, _) in storedBySession)
                {
                    if (cachedState.Tracked.TryGetValue(trackedSessionId, out var cached))
                    {
                        foreach (var path in cached.Paths)
                        {
                            if (seen.Add(path))
                            {
                                paths.Add(path);
                            }
                        }
                    }
                }
            }
            else
            {
                var trackedStates = new Dictionary<string, TrackedFinished>(completedSessions, StringComparer.Ordinal);
                foreach (var (trackedSessionId, stored) in storedBySession)
                {
                    if (!HasCompleted(stored))
                    {
                        continue;
                    }

                    TrackedFinished? cached = null;
                    if (cachedState is not null)
                    {
                        cachedState.Tracked.TryGetValue(trackedSessionId, out cached);
                    }

                    if (cached is not null && MatchesCompleted(stored, worktree, cached.Completed))
                    {
                        trackedStates[trackedSessionId] = cached;
                        foreach (var path in cached.Paths)
                        {
                            if (seen.Add(path))
                            {
                                paths.Add(path);
                            }
                        }

                        continue;
                    }

                    var completed = new List<CheckpointIdentity>();
                    foreach (var checkpoint in stored)
                    {
                        if (string.IsNullOrWhiteSpace(checkpoint.TreeAfter))
                        {
                            continue;
                        }

                        completed.Add(new CheckpointIdentity(
                            checkpoint.Turn,
                            CheckpointDirectory(checkpoint, worktree),
                            checkpoint.TreeBefore ?? string.Empty,
                            checkpoint.TreeAfter));
                    }

                    var prefixMatches = cached is not null && IsPrefix(cached.Completed, completed);
                    var sessionPaths = new List<string>();
                    if (prefixMatches)
                    {
                        sessionPaths.AddRange(cached!.Paths);
                    }

                    var sessionSeen = new HashSet<string>(sessionPaths, StringComparer.Ordinal);
                    for (var index = prefixMatches ? cached!.Completed.Count : 0; index < completed.Count; index++)
                    {
                        var checkpoint = completed[index];
                        if (string.IsNullOrWhiteSpace(checkpoint.TreeBefore))
                        {
                            continue;
                        }

                        foreach (var path in await git.GetTreeDiffPathsAsync(
                                     checkpoint.Directory,
                                     checkpoint.TreeBefore,
                                     checkpoint.TreeAfter,
                                     ct).ConfigureAwait(false))
                        {
                            if (sessionSeen.Add(path))
                            {
                                sessionPaths.Add(path);
                            }
                        }
                    }

                    trackedStates[trackedSessionId] = new TrackedFinished { Completed = completed, Paths = sessionPaths };
                    foreach (var path in sessionPaths)
                    {
                        if (seen.Add(path))
                        {
                            paths.Add(path);
                        }
                    }
                }

                SetFinished(sessionId, new FinishedState { Tracked = trackedStates });
            }
        }

        if (open.Count > 0)
        {
            var currentTrees = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var latest in open)
            {
                var directory = CheckpointDirectory(latest, worktree);
                if (!currentTrees.TryGetValue(directory, out var currentTree))
                {
                    currentTree = await git.SnapshotTreeAsync(
                        directory,
                        GitSnapshotPolicy.ForDirectory(directory),
                        ct).ConfigureAwait(false);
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

        return await OnlyOwnWrittenPathsAsync(tracked, worktree, paths, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps only the candidate paths this session (or a model-spawned descendant it owns) recorded writing and no other
    /// session recorded: the turn window says what changed while the turn ran, the write journal says who changed it. A
    /// command's working-tree snapshot records whatever changed while it ran, so a file another session wrote at the same
    /// time is in this journal too: neither session's step commit carries it and the session that owns it commits it. A
    /// path no session recorded - a hand edit in the user's editor, an IDE save, any writer that does not name its paths -
    /// was not this session's work, so a step commit must not carry it.
    /// </summary>
    private async Task<IReadOnlyList<string>> OnlyOwnWrittenPathsAsync(
        IReadOnlyList<string> tracked,
        string worktree,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        if (paths.Count == 0)
        {
            return paths;
        }

        var writes = await checkpoints.ListWrittenPathsAsync(worktree, ct).ConfigureAwait(false);
        if (writes.Count == 0)
        {
            return [];
        }

        var owned = new HashSet<string>(tracked, StringComparer.Ordinal);
        var mine = new HashSet<string>(StringComparer.Ordinal);
        var foreign = new HashSet<string>(StringComparer.Ordinal);
        foreach (var write in writes)
        {
            (owned.Contains(write.SessionId) ? mine : foreign).Add(write.Path);
        }

        mine.ExceptWith(foreign);
        if (mine.Count == 0)
        {
            return [];
        }

        var kept = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (mine.Contains(path))
            {
                kept.Add(path);
            }
        }

        return kept;
    }

    /// <summary>Whether any stored row of the tracked session is completed (has an after-tree).</summary>
    private static bool HasCompleted(IReadOnlyList<TurnCheckpoint> stored)
    {
        foreach (var checkpoint in stored)
        {
            if (!string.IsNullOrWhiteSpace(checkpoint.TreeAfter))
            {
                return true;
            }
        }

        return false;
    }

    private static string CheckpointDirectory(TurnCheckpoint checkpoint, string fallbackWorktree) =>
        string.IsNullOrWhiteSpace(checkpoint.WorktreePath) ? fallbackWorktree : checkpoint.WorktreePath;

    /// <summary>True when the stored completed rows are exactly the cached identities, in the same order.</summary>
    private static bool MatchesCompleted(IReadOnlyList<TurnCheckpoint> stored, string fallbackWorktree, IReadOnlyList<CheckpointIdentity> cached)
    {
        var index = 0;
        foreach (var checkpoint in stored)
        {
            if (string.IsNullOrWhiteSpace(checkpoint.TreeAfter))
            {
                continue;
            }

            if (index >= cached.Count)
            {
                return false;
            }

            var identity = cached[index];
            if (identity.Turn != checkpoint.Turn
                || !string.Equals(identity.Directory, CheckpointDirectory(checkpoint, fallbackWorktree), StringComparison.Ordinal)
                || !string.Equals(identity.TreeBefore, checkpoint.TreeBefore ?? string.Empty, StringComparison.Ordinal)
                || !string.Equals(identity.TreeAfter, checkpoint.TreeAfter, StringComparison.Ordinal))
            {
                return false;
            }

            index++;
        }

        return index == cached.Count;
    }

    /// <summary>
    /// <paramref name="sessionId"/> followed by all of its model-spawned descendant session ids in deterministic ordinal
    /// order.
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
                    if (!visited.Add(child.Id))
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
                if (string.IsNullOrEmpty(candidate.ParentSessionId))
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

    /// <summary>True when the cached identity list is a prefix of the current one (completed turns are append-only).</summary>
    private static bool IsPrefix(IReadOnlyList<CheckpointIdentity> cached, IReadOnlyList<CheckpointIdentity> current)
    {
        if (cached.Count > current.Count)
        {
            return false;
        }

        for (var index = 0; index < cached.Count; index++)
        {
            if (cached[index] != current[index])
            {
                return false;
            }
        }

        return true;
    }

    private bool TryGetFinished(string sessionId, out FinishedState? state)
    {
        lock (cacheGate)
        {
            if (finished.TryGetValue(sessionId, out var node))
            {
                finishedOrder.Remove(node);
                finishedOrder.AddFirst(node);
                state = node.Value.State;
                return true;
            }
        }

        state = null;
        return false;
    }

    private void SetFinished(string sessionId, FinishedState state)
    {
        lock (cacheGate)
        {
            if (finished.TryGetValue(sessionId, out var existing))
            {
                existing.Value = (sessionId, state);
                finishedOrder.Remove(existing);
                finishedOrder.AddFirst(existing);
                return;
            }

            var node = finishedOrder.AddFirst((sessionId, state));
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
            // The carried paths become the new session's own: without this record, the old session's write journal would
            // take them for another session's work and drop them from the carried session's scope.
            await checkpoints.RecordWrittenPathsAsync(newSessionId, directory, carriedPaths, ct).ConfigureAwait(false);
        }
    }
}
