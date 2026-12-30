using System.Globalization;
using Forge.Abstractions;
using Forge.Core.Storage;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

internal sealed record ForgeGitCommitOption(
    string Sha,
    string ShortSha,
    string Subject,
    DateTimeOffset AuthorDate,
    string? ParentSha);

internal sealed record ForgeGitTurnOption(
    int Turn,
    DateTimeOffset StartedAt,
    int? FileCount);

internal sealed record ForgeGitDiscardEntry(
    string Path,
    bool IsNewFile,
    string? OriginalPath);

internal sealed partial class ForgeBackendService
{
    private SqliteTurnCheckpointStore? _turnCheckpoints;

    private SqliteTurnCheckpointStore TurnCheckpoints =>
        _turnCheckpoints ??= new SqliteTurnCheckpointStore(_paths.UserDataDirectory);

    public async Task<IReadOnlyList<ForgeGitCommitOption>> LoadGitCommitsAsync(
        string workingDirectory,
        string excludeRef,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)
            || !Directory.Exists(workingDirectory)
            || string.IsNullOrWhiteSpace(excludeRef))
        {
            return [];
        }

        try
        {
            var commits = await _git.GetCommitsAsync(workingDirectory, excludeRef, "HEAD", 200, ct).ConfigureAwait(false);
            var result = new List<ForgeGitCommitOption>(commits.Count);
            for (var i = 0; i < commits.Count; i++)
            {
                var commit = commits[i];
                result.Add(new ForgeGitCommitOption(
                    commit.Sha,
                    commit.ShortSha,
                    commit.Subject.Trim(),
                    commit.AuthorDate,
                    commit.ParentShas.Count > 0 ? commit.ParentShas[0] : null));
            }

            return result;
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<ForgeGitTurnOption>> LoadGitTurnsAsync(
        string workingDirectory,
        string sessionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)
            || !Directory.Exists(workingDirectory)
            || string.IsNullOrWhiteSpace(sessionId))
        {
            return [];
        }

        IReadOnlyList<TurnCheckpoint> stored;
        try
        {
            stored = await TurnCheckpoints.ListAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return [];
        }

        var result = new List<ForgeGitTurnOption>();
        for (var i = stored.Count - 1; i >= 0; i--)
        {
            var checkpoint = stored[i];
            if (checkpoint.Turn <= 0 || checkpoint.TreeAfter is not { Length: > 0 })
            {
                continue;
            }

            int? fileCount = null;
            try
            {
                var changes = await _git
                    .GetTreeChangesAsync(workingDirectory, checkpoint.TreeBefore, checkpoint.TreeAfter, ct)
                    .ConfigureAwait(false);
                fileCount = changes.Count;
            }
            catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // A turn whose trees can no longer be read keeps its turn number and age only.
            }

            result.Add(new ForgeGitTurnOption(checkpoint.Turn, checkpoint.StartedAt, fileCount));
        }

        return result;
    }

    public async Task<ForgeGitChangeSnapshot> LoadTurnChangesAsync(
        string workingDirectory,
        string sessionId,
        int turn,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new ForgeGitChangeSnapshot(null, [], Loc.Instance["backend.workspaceMissing"]);
        }

        TurnCheckpoint? checkpoint = null;
        try
        {
            var stored = await TurnCheckpoints.ListAsync(sessionId, ct).ConfigureAwait(false);
            for (var i = 0; i < stored.Count; i++)
            {
                if (stored[i].Turn == turn)
                {
                    checkpoint = stored[i];
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return new ForgeGitChangeSnapshot(null, [], ex.Message);
        }

        if (checkpoint is null || checkpoint.TreeAfter is not { Length: > 0 } after)
        {
            return new ForgeGitChangeSnapshot(null, [], Loc.Instance["backend.restore.snapshotGone"]);
        }

        try
        {
            var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
            var diffs = await _git
                .GetTreeDiffAsync(workingDirectory, checkpoint.TreeBefore, after, 0, ct)
                .ConfigureAwait(false);
            return SnapshotFromDiffs(diffs, checkpoint.TreeBefore, after, scope?.Prefix ?? string.Empty);
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new ForgeGitChangeSnapshot(null, [], ex.Message);
        }
    }

    public async Task<ForgeGitChangeSnapshot> LoadCommitChangesAsync(
        string workingDirectory,
        string sha,
        string? parentSha,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return new ForgeGitChangeSnapshot(null, [], Loc.Instance["backend.workspaceMissing"]);
        }

        try
        {
            var scope = await ResolveGitRepoScopeAsync(workingDirectory, ct).ConfigureAwait(false);
            var diffs = await _git
                .GetTreeDiffAsync(workingDirectory, parentSha, sha, 0, ct)
                .ConfigureAwait(false);
            return SnapshotFromDiffs(diffs, parentSha, sha, scope?.Prefix ?? string.Empty);
        }
        catch (Exception ex) when (ex is GitException or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new ForgeGitChangeSnapshot(null, [], ex.Message);
        }
    }

    private static ForgeGitChangeSnapshot SnapshotFromDiffs(
        IReadOnlyList<FileDiff> diffs,
        string? fromRef,
        string? toRef,
        string prefix = "")
    {
        var changes = new List<ForgeGitFileChange>(diffs.Count);
        for (var i = 0; i < diffs.Count; i++)
        {
            var diff = diffs[i];
            var status = diff.Status switch
            {
                FileDiffStatus.Added => "A",
                FileDiffStatus.Deleted => "D",
                FileDiffStatus.Renamed => "R",
                FileDiffStatus.Copied => "C",
                _ => "M",
            };
            changes.Add(new ForgeGitFileChange(
                StripGitScopePathIfPresent(diff.Path, prefix),
                diff.OldPath is { Length: > 0 } oldPath ? StripGitScopePathIfPresent(oldPath, prefix) : null,
                status,
                IsStaged: false,
                IsUnstaged: false,
                IsUntracked: false,
                diff.IsBinary,
                diff.IsBinary ? 0 : diff.AddedLineCount,
                diff.IsBinary ? 0 : diff.RemovedLineCount,
                DiffBlocks.Fingerprint(diff),
                diff.Status is FileDiffStatus.Added or FileDiffStatus.Renamed or FileDiffStatus.Copied));
        }

        return new ForgeGitChangeSnapshot(
            null,
            [],
            null,
            HasRepository: true,
            FileChanges: changes,
            FromRef: fromRef,
            ToRef: toRef);
    }

    public async Task<(bool Ok, string Message)> CommitScopedAsync(
        string workingDirectory,
        string message,
        IReadOnlyList<string> paths,
        IReadOnlyList<string>? alsoCommitted,
        bool amend,
        bool push,
        bool hasUpstream = false,
        CancellationToken ct = default)
    {
        if (!amend && string.IsNullOrWhiteSpace(message))
        {
            return (false, Loc.Instance["backend.commitMessageRequired"]);
        }

        if (paths.Count == 0)
        {
            return (false, Loc.Instance["backend.todo.noChanges"]);
        }

        try
        {
            if (amend)
            {
                await _git.AmendAsync(workingDirectory, paths, alsoCommitted, ct).ConfigureAwait(false);
            }
            else
            {
                await _git.CommitPathsAsync(workingDirectory, paths, message, alsoCommitted, ct).ConfigureAwait(false);
            }

            if (push)
            {
                var pushRes = await PushAsync(workingDirectory, setUpstream: !hasUpstream, ct).ConfigureAwait(false);
                return pushRes.Ok
                    ? (true, Loc.Instance["backend.committedAndPushed"])
                    : (false, Loc.Instance.Format("backend.committedPushFailed", pushRes.Message));
            }

            return (true, amend ? Loc.Instance["git.dock.resultAmended"] : Loc.Instance["backend.committed"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.commitFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> StashScopedAsync(
        string workingDirectory,
        IReadOnlyList<string>? paths,
        CancellationToken ct = default)
    {
        try
        {
            await _git.StashAsync(workingDirectory, paths, ct).ConfigureAwait(false);
            return (true, Loc.Instance["git.dock.resultStashed"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.stashFailed", ex.Message));
        }
    }

    public async Task<(bool Ok, string Message)> DiscardEntriesAsync(
        string workingDirectory,
        IReadOnlyList<ForgeGitDiscardEntry> entries,
        CancellationToken ct = default)
    {
        try
        {
            var restore = new List<string>();
            var forget = new List<string>();
            var dirty = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < entries.Count; i++)
            {
                dirty.Add(entries[i].Path);
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.IsNewFile)
                {
                    if (TryResolveWithinRoot(workingDirectory, entry.Path, out var full) && Path.Exists(full))
                    {
                        await SharedTrash.MoveToTrashAsync(full, ct).ConfigureAwait(false);
                    }

                    forget.Add(entry.Path);
                }
                else
                {
                    restore.Add(entry.Path);
                }

                if (entry.OriginalPath is { Length: > 0 } original && !dirty.Contains(original))
                {
                    restore.Add(original);
                }
            }

            await _git.DiscardPathsAsync(workingDirectory, restore, forget, ct).ConfigureAwait(false);
            return (true, Loc.Instance["git.dock.resultDiscarded"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Loc.Instance.Format("backend.discardAllFailed", ex.Message));
        }
    }
}
