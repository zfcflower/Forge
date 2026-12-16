using System.Diagnostics;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Agents;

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
