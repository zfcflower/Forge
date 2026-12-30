using System.Globalization;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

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
/// One repository's planned rewind: the restored paths, their current (pre-rewind) content tree for Undo and the
/// pre-reverted-turns tree the rewind will restore. Both trees are path-scoped snapshots so they compare directly with a
/// fresh <c>SnapshotPathsTreeAsync</c> of the worktree.
/// </summary>
internal sealed record TurnRewindPart(
    string RepositoryRoot,
    IReadOnlyList<string> Paths,
    string OriginalTree,
    string BaselineTree);

/// <summary>A validated rewind plan ready to be written ahead and applied.</summary>
internal sealed record TurnRewindPlan(IReadOnlyList<TurnRewindPart> Parts);

/// <summary>
/// Records the tree hash before and after every main-session turn through <see cref="GitCli.SnapshotTreeAsync(string, GitSnapshotPolicy, CancellationToken)"/>,
/// so a turn's changes are the diff between two trees. Both sides use the session's shared
/// <see cref="GitSnapshotPolicy.ForDirectory"/> policy, which confines untracked files to the session directory and leaves
/// out untracked files over 2 MiB (tracked files stay repository-wide); every comparison against a checkpoint tree must
/// use the same policy or an omitted file would look like a change. A directory that is not a git repository, or whose
/// snapshot fails, is skipped with a diagnostic line instead of failing the turn.
/// </summary>
internal sealed class ForgeTurnCheckpointService : ISubAgentCheckpoint, ISessionWriteJournal
{
    private readonly GitCli _git;
    private readonly ITurnCheckpointStore _store;
    private readonly ITurnMetricsStore _metrics;
    private readonly Action<string, string>? _onBeginFailed;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _repositoryRoots = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public ForgeTurnCheckpointService(
        GitCli git,
        ITurnCheckpointStore store,
        ITurnMetricsStore metrics,
        Action<string, string>? onBeginFailed = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(metrics);
        _git = git;
        _store = store;
        _metrics = metrics;
        _onBeginFailed = onBeginFailed;
    }

    private static void Report(bool failure, string message)
    {
        if (failure)
        {
            ForgeLog.Warn("checkpoint", message);
        }
        else
        {
            ForgeLog.Info("checkpoint", message);
        }
    }

    /// <summary>Snapshots the tree the turn starts from; cheap enough to await before the model call.</summary>
    public Task BeginAsync(string sessionId, int turn, string workingDirectory, CancellationToken ct) =>
        BeginCoreAsync(sessionId, sessionId, turn, workingDirectory, ct);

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

        await _store.RecordWrittenPathsAsync(sessionId, root, mapped, ct).ConfigureAwait(false);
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
        if (_repositoryRoots.TryGetValue(directory, out var cached))
        {
            return cached;
        }

        var root = await _git.GetRepositoryRootAsync(directory, ct).ConfigureAwait(false);
        if (root is not null)
        {
            _repositoryRoots[directory] = root;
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
                Report(false, "skipped turn " + turn.ToString(CultureInfo.InvariantCulture) + ": no git tree in " + workingDirectory);
            }

            return false;
        }

        await _store.BeginAsync(sessionId, turn, workingDirectory, tree, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        return true;
    }

    internal void ReportBeginFailure(string sessionId, string reason)
    {
        if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(reason))
        {
            _onBeginFailed?.Invoke(sessionId, reason);
        }
    }

    /// <summary>
    /// The next turn number neither table has yet: the highest recorded turn of <c>turn_checkpoints</c> and of
    /// <c>turn_metrics</c>, plus one. A session without a git worktree records no checkpoint at all, so its reopened
    /// numbering continues from the metrics table instead of starting over at 1 - and a session with both continues from
    /// whichever got further (a crashed turn can leave a metrics row with no checkpoint, and a turn cancelled before its
    /// first request the other way round).
    /// </summary>
    public async Task<int> NextTurnNumberAsync(string sessionId, CancellationToken ct)
    {
        var stored = await _store.ListAsync(sessionId, ct).ConfigureAwait(false);
        var highest = 0;
        foreach (var checkpoint in stored)
        {
            highest = Math.Max(highest, checkpoint.Turn);
        }

        highest = Math.Max(highest, await _metrics.MaxTurnAsync(sessionId, ct).ConfigureAwait(false));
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

        await _store.CompleteAsync(sessionId, turn, tree, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Plans the file restore of a rewind: validates the divergence guard and snapshots the pre-rewind content without
    /// touching the worktree, so the caller can persist a write-ahead row before applying it. Null when the session has no
    /// checkpointed git turn at that boundary or those turns changed no files.
    /// </summary>
    public async Task<TurnRewindPlan?> PlanRewindFilesAsync(
        string sessionId,
        int boundaryTurn,
        long boundarySeq,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (boundarySeq > 0)
        {
            foreach (var metric in await _metrics.ListAsync(sessionId, ct).ConfigureAwait(false))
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

        var stored = await _store.ListAsync(sessionId, ct).ConfigureAwait(false);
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

        var parts = new List<TurnRewindPart>();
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
                        var directory = string.IsNullOrWhiteSpace(checkpoint.WorktreePath) ? root : checkpoint.WorktreePath;
                        currentTree ??= await _git.SnapshotTreeAsync(
                            directory,
                            GitSnapshotPolicy.ForDirectory(directory),
                            ct).ConfigureAwait(false);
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

                foreach (var path in await _git.GetTreeDiffPathsAsync(root, checkpoint.TreeBefore, after, ct).ConfigureAwait(false))
                {
                    paths.Add(path);
                }
            }

            // A path another session recorded in this shared worktree, and this session never wrote, is that session's
            // change rather than this rewind's; leave it alone.
            var writes = await _store.ListWrittenPathsAsync(root, ct).ConfigureAwait(false);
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
            var original = await _git.SnapshotPathsTreeAsync(root, ordered, ct).ConfigureAwait(false);
            if (finalTree is not null)
            {
                var expected = await _git.SnapshotRevisionPathsTreeAsync(root, finalTree, ordered, ct).ConfigureAwait(false);
                var diverged = await _git.GetTreeDiffPathsAsync(root, expected, original, ct).ConfigureAwait(false);
                if (diverged.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Cannot rewind because these files changed after the reverted turns: " + string.Join(", ", diverged));
                }
            }

            var baseline = await _git.SnapshotRevisionPathsTreeAsync(root, turns[0].TreeBefore, ordered, ct).ConfigureAwait(false);
            parts.Add(new TurnRewindPart(root, ordered, original, baseline));
        }

        return parts.Count == 0 ? null : new TurnRewindPlan(parts);
    }

    /// <summary>
    /// Paths in the planned rewind whose current worktree bytes no longer match the plan's baseline tree. A repeated rewind
    /// checks this before restoring the previous plan's original tree, so post-revert edits are reported instead of
    /// silently overwritten.
    /// </summary>
    public async Task<IReadOnlyList<string>> FindDivergedFromBaselineAsync(TurnRewindPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var diverged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in plan.Parts)
        {
            var current = await _git.SnapshotPathsTreeAsync(part.RepositoryRoot, part.Paths, ct).ConfigureAwait(false);
            var expected = await _git.SnapshotRevisionPathsTreeAsync(part.RepositoryRoot, part.BaselineTree, part.Paths, ct).ConfigureAwait(false);
            foreach (var path in await _git.GetTreeDiffPathsAsync(part.RepositoryRoot, expected, current, ct).ConfigureAwait(false))
            {
                if (seen.Add(path))
                {
                    diverged.Add(path);
                }
            }
        }

        return diverged;
    }

    /// <summary>
    /// Applies a planned rewind: restores each repository's paths to its baseline tree. A failed restore rolls the already
    /// applied parts back to their pre-rewind content (the same rollback the single-step rewind always did) and rethrows.
    /// </summary>
    public async Task ApplyRewindPlanAsync(TurnRewindPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var applied = 0;
        try
        {
            for (; applied < plan.Parts.Count; applied++)
            {
                var part = plan.Parts[applied];
                await _git.RestoreTreePathsAsync(part.RepositoryRoot, part.BaselineTree, part.Paths, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            for (var index = 0; index <= applied && index < plan.Parts.Count; index++)
            {
                var part = plan.Parts[index];
                try
                {
                    await _git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, part.Paths, CancellationToken.None)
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
    }

    /// <summary>
    /// Restores one planned part's original content after a crash, skipping any path whose bytes match neither the
    /// baseline nor the original snapshot (a user edit after the crash must not be clobbered). Returns the skipped warning
    /// or null when every path was recovered.
    /// </summary>
    internal async Task<string?> RecoverRewindPartAsync(TurnRewindPart part, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(part);
        var currentTree = await _git.SnapshotPathsTreeAsync(part.RepositoryRoot, part.Paths, ct).ConfigureAwait(false);
        var divergedFromBaseline = await _git.GetTreeDiffPathsAsync(part.RepositoryRoot, currentTree, part.BaselineTree, ct).ConfigureAwait(false);
        if (divergedFromBaseline.Count == 0)
        {
            await _git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, part.Paths, ct).ConfigureAwait(false);
            return null;
        }

        var restore = new List<string>(part.Paths.Count);
        var warnings = new List<string>();
        foreach (var path in part.Paths)
        {
            var current = await _git.SnapshotPathsTreeAsync(part.RepositoryRoot, [path], ct).ConfigureAwait(false);
            var baseline = await _git.SnapshotRevisionPathsTreeAsync(part.RepositoryRoot, part.BaselineTree, [path], ct).ConfigureAwait(false);
            if (string.Equals(current, baseline, StringComparison.Ordinal))
            {
                restore.Add(path);
                continue;
            }

            var original = await _git.SnapshotRevisionPathsTreeAsync(part.RepositoryRoot, part.OriginalTree, [path], ct).ConfigureAwait(false);
            if (!string.Equals(current, original, StringComparison.Ordinal))
            {
                warnings.Add(path);
            }
        }

        if (restore.Count > 0)
        {
            await _git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, restore, ct).ConfigureAwait(false);
        }

        return warnings.Count == 0
            ? null
            : "left files that changed after the rewind untouched: " + string.Join(", ", warnings);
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
        var plan = await PlanRewindFilesAsync(sessionId, boundaryTurn, boundarySeq, ct).ConfigureAwait(false);
        if (plan is null)
        {
            return null;
        }

        await ApplyRewindPlanAsync(plan, ct).ConfigureAwait(false);
        return new TurnFileRestore([.. plan.Parts.Select(static part => new TurnFileRestorePart(part.RepositoryRoot, part.Paths, part.OriginalTree))]);
    }

    /// <summary>Puts back the files a rewind changed, using the snapshot <see cref="RewindFilesAsync"/> answered.</summary>
    public async Task RestoreFilesAsync(TurnFileRestore restore, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(restore);
        foreach (var part in restore.Parts)
        {
            await _git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, part.Paths, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Restores every planned part's pre-rewind content (the explicit Undo of a staged rewind).</summary>
    public async Task RestoreRewindOriginalAsync(TurnRewindPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var part in plan.Parts)
        {
            await _git.RestoreTreePathsAsync(part.RepositoryRoot, part.OriginalTree, part.Paths, ct).ConfigureAwait(false);
        }
    }

    private async Task<(string? Tree, string? Failure)> SnapshotWithReasonAsync(string workingDirectory, CancellationToken ct)
    {
        try
        {
            if (!await _git.IsRepositoryAsync(workingDirectory, ct).ConfigureAwait(false))
            {
                return (null, null);
            }

            return (await _git.SnapshotTreeAsync(
                workingDirectory,
                GitSnapshotPolicy.ForDirectory(workingDirectory),
                ct).ConfigureAwait(false), null);
        }
        catch (GitException exception)
        {
            Report(true, "snapshot failed in " + workingDirectory + ": " + exception.Message);
            return (null, exception.Message);
        }
    }
}
