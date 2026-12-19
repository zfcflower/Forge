using System.Diagnostics;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Agents;

/// <summary>
/// One repository's part of a rewind's file snapshot: the repository root, the restored repository-relative paths and a tree
/// holding their original contents (absent paths were absent on disk).
/// </summary>
internal sealed record TurnFileRestorePart(string RepositoryRoot, IReadOnlyList<string> Paths, string OriginalTree);

/// <summary>
/// The worktree states captured before a rewind restored files, one per repository its reverted turns touched: restoring
/// every part puts the files back for Undo.
/// </summary>
internal sealed record TurnFileRestore(IReadOnlyList<TurnFileRestorePart> Parts);

/// <summary>
/// Records the tree hash before and after every main-session turn through <see cref="GitCli.SnapshotTreeAsync"/>, so a
/// turn's changes are the diff between two trees. The snapshot uses a temporary index inside the workspace layer and
/// therefore never touches the user's index, HEAD or stash. A directory that is not a git repository, or whose snapshot
/// fails, is skipped with a diagnostic line instead of failing the turn.
/// </summary>
internal sealed class TurnCheckpointService : ISubAgentCheckpoint, ISessionWriteJournal
{
    private readonly GitCli git;
    private readonly ITurnCheckpointStore store;
    private readonly ITurnMetricsStore metrics;
    private readonly Action<string>? diagnostic;
    private readonly Action<string, string>? onBeginFailed;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> repositoryRoots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public TurnCheckpointService(
        GitCli git,
        ITurnCheckpointStore store,
        ITurnMetricsStore metrics,
        Action<string>? diagnostic = null,
        Action<string, string>? onBeginFailed = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metrics);
        this.git = git;
        this.store = store;
        this.metrics = metrics;
        this.diagnostic = diagnostic;
        this.onBeginFailed = onBeginFailed;
    }

    /// <summary>An injected diagnostic gets every line; otherwise a lost checkpoint is a Warning and a skip is Information.</summary>
    private void Report(bool failure, string message)
    {
        if (diagnostic is not null)
        {
            diagnostic(message);
        }
        else if (failure)
        {
            AppLogs.Checkpoint.ZLogWarning($"{message}");
        }
        else
        {
            AppLogs.Checkpoint.ZLogInformation($"{message}");
        }
    }

    /// <summary>Snapshots the tree the turn starts from; cheap enough to await before the model call.</summary>
    public async Task BeginAsync(string sessionId, int turn, string workingDirectory, CancellationToken ct) =>
        await BeginCoreAsync(sessionId, sessionId, turn, workingDirectory, ct).ConfigureAwait(false);

    async Task<int> ISubAgentCheckpoint.BeginAsync(
        string childSessionId,
        string owningSessionId,
        string workingDirectory,
        CancellationToken ct)
    {
        var turn = await NextTurnNumberAsync(childSessionId, ct).ConfigureAwait(false);
        var recorded = await BeginCoreAsync(childSessionId, owningSessionId, turn, workingDirectory, ct).ConfigureAwait(false);
        return recorded ? turn : 0;
    }

    Task ISubAgentCheckpoint.CompleteAsync(string childSessionId, int turn, string workingDirectory, CancellationToken ct) =>
        turn <= 0 ? Task.CompletedTask : CompleteAsync(childSessionId, turn, workingDirectory, ct);

    /// <summary>
    /// Records the paths the loop's own calls changed, mapped from the session's directory to repository-relative paths -
    /// the shape the turn checkpoints' tree diffs use, so the scope source can take other sessions' writes out of this
    /// session's window diff. A directory that is not inside a git repository records nothing (its sessions have no scope).
    /// </summary>
    public async Task RecordAsync(string sessionId, string workingDirectory, IReadOnlyList<string> paths, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return;
        }

        var directory = Path.GetFullPath(workingDirectory);
        var root = await RepositoryRootAsync(directory, ct).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        var mapped = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(directory, path));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            var relative = Path.GetRelativePath(root, full);
            if (IsOutside(relative))
            {
                continue;
            }

            mapped.Add(relative.Replace('\\', '/'));
        }

        if (mapped.Count == 0)
        {
            return;
        }

        await store.RecordWrittenPathsAsync(sessionId, root, mapped, ct).ConfigureAwait(false);
    }

    /// <summary>True when a repository-relative path climbs out of the root; a name like <c>..notes.txt</c> is inside.</summary>
    private static bool IsOutside(string relative) =>
        relative == ".."
        || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
        || Path.IsPathRooted(relative);

    /// <summary>The repository root of a directory, cached per directory; null when it is not inside a repository.</summary>
    private async Task<string?> RepositoryRootAsync(string directory, CancellationToken ct)
    {
        if (repositoryRoots.TryGetValue(directory, out var cached))
        {
            return cached;
        }

        var root = await git.GetRepositoryRootAsync(directory, ct).ConfigureAwait(false);
        if (root is not null)
        {
            repositoryRoots[directory] = root;
        }

        return root;
    }

    private async Task<bool> BeginCoreAsync(
        string sessionId,
        string failureOwnerSessionId,
        int turn,
        string workingDirectory,
        CancellationToken ct)
    {
        var (tree, failure) = await SnapshotWithReasonAsync(workingDirectory, ct).ConfigureAwait(false);
        if (tree is null)
        {
            if (failure is not null)
            {
                ReportBeginFailure(failureOwnerSessionId, failure);
            }
            else
            {
                Report(false, "skipped turn " + turn.ToString(System.Globalization.CultureInfo.InvariantCulture) + ": no git tree in " + workingDirectory);
            }

            return false;
        }

        await store.BeginAsync(sessionId, turn, workingDirectory, tree, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        return true;
    }

    internal void ReportBeginFailure(string sessionId, string reason)
    {
        if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(reason))
        {
            onBeginFailed?.Invoke(sessionId, reason);
        }
    }

    /// <summary>
    /// The next turn number neither table has yet: the highest recorded turn of <c>turn_checkpoints</c> and of
    /// <c>turn_metrics</c>, plus one. A session without a git worktree records no checkpoint at all, so its reopened
    /// numbering continues from the metrics table instead of starting over at 1 — and a session with both continues from
    /// whichever got further (a crashed turn can leave a metrics row with no checkpoint, and a turn cancelled before its
    /// first request the other way round).
    /// </summary>
    public async Task<int> NextTurnNumberAsync(string sessionId, CancellationToken ct)
    {
        var stored = await store.ListAsync(sessionId, ct).ConfigureAwait(false);
        var highest = 0;
        foreach (var checkpoint in stored)
        {
            highest = Math.Max(highest, checkpoint.Turn);
        }

        highest = Math.Max(highest, await metrics.MaxTurnAsync(sessionId, ct).ConfigureAwait(false));
        return highest + 1;
    }

    /// <summary>Snapshots the tree after the turn ended, on success, failure and cancellation alike.</summary>
    public async Task CompleteAsync(string sessionId, int turn, string workingDirectory, CancellationToken ct)
    {
        var (tree, _) = await SnapshotWithReasonAsync(workingDirectory, ct).ConfigureAwait(false);
        if (tree is null)
        {
            return;
        }

        await store.CompleteAsync(sessionId, turn, tree, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Restores files changed by the session's turns from <paramref name="boundaryTurn"/> onward to their state before that
    /// boundary turn, and returns what puts them back to their current state for Undo. Null when the session has no
    /// checkpointed git turn at that boundary or those turns changed no files. The restore is rolled back and the exception
    /// rethrown when it fails.
    /// </summary>
    public async Task<TurnFileRestore?> RewindFilesAsync(
        string sessionId,
        int boundaryTurn,
        long boundarySeq,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (boundarySeq > 0)
        {
            foreach (var metric in await metrics.ListAsync(sessionId, ct).ConfigureAwait(false))
            {
                if (metric.LastSeq is { } lastSeq && lastSeq >= boundarySeq)
                {
                    boundaryTurn = metric.Turn;
                    break;
                }
            }
        }

        if (boundaryTurn <= 0)
        {
            return null;
        }

        var stored = await store.ListAsync(sessionId, ct).ConfigureAwait(false);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var groups = new List<(string Root, List<TurnCheckpoint> Turns)>();
        foreach (var checkpoint in stored)
        {
            if (checkpoint.Turn < boundaryTurn || string.IsNullOrWhiteSpace(checkpoint.TreeBefore))
            {
                continue;
            }

            var root = await RepositoryRootAsync(checkpoint.WorktreePath, ct).ConfigureAwait(false);
            if (root is null)
            {
                continue;
            }

            var group = groups.FindIndex(group => string.Equals(group.Root, root, comparison));
            if (group < 0)
            {
                groups.Add((root, [checkpoint]));
            }
            else
            {
                groups[group].Turns.Add(checkpoint);
            }
        }

        var staged = new List<(TurnFileRestorePart Part, string Baseline)>();
        foreach (var (root, turns) in groups)
        {
            turns.Sort(static (left, right) => left.Turn.CompareTo(right.Turn));
            var paths = new HashSet<string>(StringComparer.Ordinal);
            string? currentTree = null;
            string? finalTree = null;
            for (var index = 0; index < turns.Count; index++)
            {
                var checkpoint = turns[index];
                var after = checkpoint.TreeAfter;
                if (string.IsNullOrWhiteSpace(after))
                {
                    if (index + 1 < turns.Count)
                    {
                        after = turns[index + 1].TreeBefore;
                    }
                    else
                    {
                        currentTree ??= await git.SnapshotTreeAsync(root, ct).ConfigureAwait(false);
                        after = currentTree;
                    }
                }

                if (string.IsNullOrWhiteSpace(after))
                {
                    continue;
                }

                finalTree = after;
                if (string.Equals(after, checkpoint.TreeBefore, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var path in await git.GetTreeDiffPathsAsync(root, checkpoint.TreeBefore, after, ct).ConfigureAwait(false))
                {
                    paths.Add(path);
                }
            }

            // A path another session recorded in this shared worktree, and this session never wrote, is that session's
            // change rather than this rewind's; leave it alone.
            var writes = await store.ListWrittenPathsAsync(root, ct).ConfigureAwait(false);
            var mine = new HashSet<string>(StringComparer.Ordinal);
            var foreign = new HashSet<string>(StringComparer.Ordinal);
            foreach (var write in writes)
            {
                (string.Equals(write.SessionId, sessionId, StringComparison.Ordinal) ? mine : foreign).Add(write.Path);
            }

            if (foreign.Count > 0)
            {
                paths.RemoveWhere(path => foreign.Contains(path) && !mine.Contains(path));
            }

            if (paths.Count == 0)
            {
                continue;
            }

            var ordered = paths.Order(StringComparer.Ordinal).ToList();
            var original = await git.SnapshotPathsTreeAsync(root, ordered, ct).ConfigureAwait(false);
            if (finalTree is not null)
            {
                var expected = await git.SnapshotRevisionPathsTreeAsync(root, finalTree, ordered, ct).ConfigureAwait(false);
                var diverged = await git.GetTreeDiffPathsAsync(root, expected, original, ct).ConfigureAwait(false);
                if (diverged.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Cannot rewind because these files changed after the reverted turns: " + string.Join(", ", diverged));
                }
            }

            staged.Add((new TurnFileRestorePart(root, ordered, original), turns[0].TreeBefore));
        }

        if (staged.Count == 0)
        {
            return null;
        }

        var applied = 0;
        try
        {
            for (; applied < staged.Count; applied++)
            {
                var (part, baseline) = staged[applied];
                await git.RestoreTreePathsAsync(part.RepositoryRoot, baseline, part.Paths, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            for (var index = 0; index <= applied && index < staged.Count; index++)
            {
                var part = staged[index].Part;
                try
                {
                    await git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, part.Paths, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception rollbackException) when (rollbackException is not OutOfMemoryException)
                {
                    Report(true, "rewind rollback failed in " + part.RepositoryRoot + ": " + rollbackException.Message);
                }
            }

            Report(true, "rewind restore failed: " + exception.Message);
            throw;
        }

        return new TurnFileRestore([.. staged.Select(static item => item.Part)]);
    }

    /// <summary>Puts back the files a rewind changed, using the snapshot <see cref="RewindFilesAsync"/> answered.</summary>
    public async Task RestoreFilesAsync(TurnFileRestore restore, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(restore);
        foreach (var part in restore.Parts)
        {
            await git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, part.Paths, ct).ConfigureAwait(false);
        }
    }

    private async Task<(string? Tree, string? Failure)> SnapshotWithReasonAsync(string workingDirectory, CancellationToken ct)
    {
        try
        {
            if (!await git.IsRepositoryAsync(workingDirectory, ct).ConfigureAwait(false))
            {
                return (null, null);
            }

            return (await git.SnapshotTreeAsync(workingDirectory, ct).ConfigureAwait(false), null);
        }
        catch (GitException exception)
        {
            Report(true, "snapshot failed in " + workingDirectory + ": " + exception.Message);
            return (null, exception.Message);
        }
    }
}
