using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// The working tree's changed files over git (<c>status --porcelain=v2 --untracked-files=all</c>), each stamped with its
/// size and write time so a file changed again shows as a new change. Paths outside the session's directory are left out.
/// </summary>
internal sealed class ForgeGitWorkingTreeChanges(GitCli git) : IWorkingTreeChanges
{
    private static readonly IReadOnlyDictionary<string, FileVersion> EmptySnapshot =
        new Dictionary<string, FileVersion>(0, StringComparer.Ordinal);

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
            Forge.Logging.ForgeLog.Warn("working-tree", $"working tree snapshot of '{workingDirectory}' failed: {exception.Message}", exception);
            return null;
        }

        if (entries.Count == 0)
        {
            return EmptySnapshot;
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sameRoot = string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)),
            Path.TrimEndingDirectorySeparator(repository),
            pathComparison);
        var files = new Dictionary<string, FileVersion>(entries.Count, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            string full;
            string key;
            if (sameRoot)
            {
                full = Path.Combine(repository, entry.Path);
                key = entry.Path.Contains('\\', StringComparison.Ordinal)
                    ? entry.Path.Replace('\\', '/')
                    : entry.Path;
            }
            else
            {
                full = Path.GetFullPath(Path.Combine(repository, entry.Path));
                var relative = Path.GetRelativePath(workingDirectory, full);
                if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                {
                    continue;
                }

                key = relative.Contains('\\', StringComparison.Ordinal)
                    ? relative.Replace('\\', '/')
                    : relative;
            }

            var info = new FileInfo(full);
            files[key] = info.Exists
                ? new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks)
                : new FileVersion(-1, 0);
        }

        return files;
    }
}
