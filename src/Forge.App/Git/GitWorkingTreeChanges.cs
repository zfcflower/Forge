using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// The working tree's changed files over git (<c>status --porcelain=v2 --untracked-files=all</c>), each stamped with its
/// size and write time so a file changed again shows as a new change. Paths outside the session's directory (the rest of a
/// repository the session sits inside) are left out: the turn's evidence names files of its own workspace.
/// </summary>
internal sealed class GitWorkingTreeChanges(GitCli git) : IWorkingTreeChanges
{
    public async Task<IReadOnlyDictionary<string, FileVersion>?> SnapshotAsync(string workingDirectory, CancellationToken ct)
    {
        string? repository;
        IReadOnlyList<GitStatusEntry> entries;
        try
        {
            repository = await git.GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
            if (repository is null)
            {
                return null;
            }

            entries = await git.GetStatusAsync(workingDirectory, includeUntracked: true, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return null;
        }

        var files = new Dictionary<string, FileVersion>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var full = Path.GetFullPath(Path.Combine(repository, entry.Path));
            var relative = Path.GetRelativePath(workingDirectory, full);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                continue;
            }

            var info = new FileInfo(full);
            files[relative.Replace('\\', '/')] = info.Exists
                ? new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks)
                : new FileVersion(-1, 0);
        }

        return files;
    }
}
