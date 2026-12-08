using System.Globalization;
using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// Answers <see cref="ISessionCommitScopeSource"/> from the session row: a root session owns its whole worktree, a session the
/// user opened under it (a child with <c>child_driver = user</c>) owns only the paths its own turns changed, and a
/// model-spawned sub-agent owns nothing - it inherits its parent's worktree, so committing there would sweep the parent's work
/// into the child's step.
/// <para>Own paths come from the session's own turn checkpoints, never from a store of their own: every turn records the tree
/// before and after it, so the files of that window are exactly what the session changed. The turn still running has no
/// after-tree yet, so it is measured against the worktree as it is now - otherwise the work of the very step being committed
/// would be missing from its own commit. Both are whole-tree diffs, so a file another session happened to change in the same
/// window counts as this session's too: the worktree is shared and the split cannot be finer than the turn.</para>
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
            return SessionCommitScope.Root(session.WorktreePath);
        }

        if (!string.Equals(session.ChildDriver, ViewModels.AgentSessionKinds.ChildDriverUser, StringComparison.Ordinal))
        {
            return SessionCommitScope.None(ModelChildReason);
        }

        return SessionCommitScope.Own(session.WorktreePath, await OwnPathsAsync(sessionId, session.WorktreePath, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The paths this session's own turns touched, in no particular order. Completed turns use the tree they recorded; the turn
    /// still running (no after-tree) is measured against the current worktree, which is taken at most once per answer.
    /// </summary>
    private async Task<IReadOnlyList<string>> OwnPathsAsync(string sessionId, string worktree, CancellationToken ct)
    {
        var stored = await checkpoints.ListAsync(sessionId, ct).ConfigureAwait(false);
        if (stored.Count == 0)
        {
            return [];
        }

        var finishedCount = 0;
        string? lastFinishedTree = null;
        foreach (var checkpoint in stored)
        {
            if (string.IsNullOrWhiteSpace(checkpoint.TreeAfter))
            {
                break;
            }

            finishedCount++;
            lastFinishedTree = checkpoint.TreeAfter;
        }

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var key = finishedCount.ToString(CultureInfo.InvariantCulture) + "|" + (lastFinishedTree ?? string.Empty);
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
            for (var index = 0; index < finishedCount; index++)
            {
                var checkpoint = stored[index];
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

        // The turn still running: measured against the worktree as it is now, because its after-tree does not exist yet.
        if (finishedCount < stored.Count)
        {
            var running = stored[finishedCount];
            if (!string.IsNullOrWhiteSpace(running.TreeBefore))
            {
                var directory = string.IsNullOrWhiteSpace(running.WorktreePath) ? worktree : running.WorktreePath;
                var currentTree = await git.SnapshotTreeAsync(directory, ct).ConfigureAwait(false);
                foreach (var path in await git.GetTreeDiffPathsAsync(directory, running.TreeBefore, currentTree, ct).ConfigureAwait(false))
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
}
