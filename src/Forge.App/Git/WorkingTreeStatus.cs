using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// One read of a directory's git status: the repository root it sits in and the entries (repository-relative paths, untracked
/// files included). A file-system change reads it once, in the file panel, and hands it to the change review and the Git dock,
/// which would otherwise each start the same git processes for the same answer.
/// </summary>
/// <param name="Started">When the read began (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>): what it can be newer or older than.</param>
internal sealed record WorkingTreeStatus(string WorkingDirectory, string Root, IReadOnlyList<GitStatusEntry> Entries, long Started)
{
    /// <summary>The status of <paramref name="workingDirectory"/>, or null when it has no working tree to describe.</summary>
    public static async Task<WorkingTreeStatus?> ReadAsync(GitCli git, string workingDirectory, CancellationToken ct)
    {
        // The root read is the repository check too: it fails wherever there is no working tree, so asking "is this a
        // repository" first would only start one more process.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var root = await git.GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        return root is null
            ? null
            : new WorkingTreeStatus(workingDirectory, root, await git.GetStatusAsync(workingDirectory, ct).ConfigureAwait(false), started);
    }

    /// <summary>
    /// What turns a repository-relative path into a session-relative one: empty at the root, <c>sub/dir/</c> for a session in
    /// a subdirectory (<c>docs/</c>, the general workspace's <c>scratch/…</c>).
    /// </summary>
    public string Prefix
    {
        get
        {
            var relative = Path.GetRelativePath(Root, WorkingDirectory).Replace(Path.DirectorySeparatorChar, '/');
            return string.Equals(relative, ".", StringComparison.Ordinal) ? string.Empty : relative + "/";
        }
    }

    /// <summary>Whether this read describes <paramref name="workingDirectory"/>; a read of another directory is not reused.</summary>
    public bool Describes(string workingDirectory) => string.Equals(WorkingDirectory, workingDirectory, StringComparison.Ordinal);
}
