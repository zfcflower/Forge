using System.Globalization;

namespace Forge.Workspace;

/// <summary>
/// The path-scoped half of <see cref="GitCli"/>: the same repository, narrowed to the paths one session changed. A session
/// that shares its worktree with another one (an agent session under its root) commits, checks and fingerprints only its
/// own paths, so the other session's work is neither swept into its commit nor able to move its fingerprint. Paths are
/// repository-relative, which is what a tree diff yields and what every command here is handed.
/// </summary>
public sealed partial class GitCli
{
    /// <summary>
    /// The paths that differ between two trees (commit-ish accepted on either side; null means the empty tree), one entry per
    /// path, sorted by git. Renames are not folded: a rename lists both its old and its new path, because a path-scoped commit
    /// needs both sides or it splits the rename. A deletion lists its gone path - a pathspec a commit can take.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetTreeDiffPathsAsync(
        string workingDirectory,
        string? fromTree,
        string toTree,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(toTree);

        var root = await GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false)
            ?? throw new GitException(
                $"'{workingDirectory}' is not inside a git repository.",
                Args("rev-parse", "--show-toplevel"),
                1,
                string.Empty);

        var arguments = Args("diff", "--name-only", "--no-renames", "-z", fromTree ?? EmptyTreeSha, toTree, "--");
        var output = await RunCheckedAsync(root, arguments, ct).ConfigureAwait(false);
        if (output.Length == 0)
        {
            return [];
        }

        var paths = new List<string>();
        foreach (var entry in output.Split('\0'))
        {
            if (entry.Length > 0 && !paths.Contains(entry, StringComparer.Ordinal))
            {
                paths.Add(entry);
            }
        }

        return paths;
    }

    /// <summary>
    /// The uncommitted entries of exactly <paramref name="paths"/> (untracked files included); everything else in the worktree
    /// is invisible to it. An empty path list means nothing was touched, so the answer is empty without asking git.
    /// </summary>
    public async Task<IReadOnlyList<GitStatusEntry>> GetStatusAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return [];
        }

        var root = await GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false)
            ?? throw new GitException(
                $"'{workingDirectory}' is not inside a git repository.",
                Args("rev-parse", "--show-toplevel"),
                1,
                string.Empty);

        var arguments = Args(
            "--literal-pathspecs",
            "--no-optional-locks",
            "status",
            "--porcelain=v2",
            "-z",
            "--untracked-files=all",
            "--no-ahead-behind",
            "--");
        arguments.AddRange(paths);

        var output = await RunCheckedAsync(root, arguments, ct).ConfigureAwait(false);
        return GitStatusParser.Parse(output);
    }

    /// <summary>
    /// A tree object holding only the current content of <paramref name="paths"/> and nothing else: two calls answer the same
    /// hash while those paths' bytes are unchanged, whatever else moved in the worktree, the index, HEAD or another branch.
    /// Builds the tree in a temporary empty index, so the real index is untouched; a path that is gone from the worktree and
    /// from HEAD is simply absent from the tree.
    /// </summary>
    public async Task<string> SnapshotPathsTreeAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);

        var root = await GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false)
            ?? throw new GitException(
                $"'{workingDirectory}' is not inside a git repository.",
                Args("rev-parse", "--show-toplevel"),
                1,
                string.Empty);

        var temporaryIndex = Path.Combine(
            Path.GetTempPath(),
            "forge-scope-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" +
            Guid.NewGuid().ToString("n") + ".index");
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_INDEX_FILE"] = temporaryIndex,

            // Optional locks are refreshes of the real index (and rlimits); a snapshot must not take them.
            ["GIT_OPTIONAL_LOCKS"] = "0",
        };

        try
        {
            await RunCheckedAsync(root, Args("read-tree", "--empty"), environment, ct).ConfigureAwait(false);

            // Only paths that exist as a file or a directory can be added; an absent path is already represented by having no
            // entry, and 'git add' would otherwise refuse the whole call over a pathspec that matches nothing.
            var present = new List<string>(paths.Count);
            foreach (var path in paths)
            {
                if (Directory.Exists(Path.Combine(root, path)) || File.Exists(Path.Combine(root, path)))
                {
                    present.Add(path);
                }
            }

            if (present.Count > 0)
            {
                var add = Args("--literal-pathspecs", "add", "-A", "--");
                add.AddRange(present);
                await RunCheckedAsync(root, add, environment, ct).ConfigureAwait(false);
            }

            var output = await RunCheckedAsync(root, Args("write-tree"), environment, ct).ConfigureAwait(false);
            var tree = output.Trim();
            if (tree.Length == 0)
            {
                throw new GitException("git write-tree returned no tree hash.", Args("write-tree"), 0, string.Empty);
            }

            return tree;
        }
        finally
        {
            DeleteQuietly(temporaryIndex);
            DeleteQuietly(temporaryIndex + ".lock");
        }
    }

    /// <summary>
    /// The pathspecs a path-scoped commit of <paramref name="changes"/> needs: the paths themselves, and - apart from them - the
    /// old side of every rename among them, which is already staged as a deletion and cannot be given to <c>git add</c> but must
    /// be in the commit or the rename is split in two. A copy's source still exists and an old name reused for a new file is a
    /// file of its own - neither belongs to the renamed file, so neither is included.
    /// </summary>
    public static (IReadOnlyList<string> Paths, IReadOnlyList<string> AlsoCommitted) CommitPathsOf(
        IReadOnlyList<GitStatusEntry> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var paths = new List<string>(changes.Count);
        var dirty = new HashSet<string>(changes.Count, StringComparer.Ordinal);
        foreach (var entry in changes)
        {
            paths.Add(entry.Path);
            dirty.Add(entry.Path);
        }

        var also = new List<string>();
        foreach (var entry in changes)
        {
            if (entry is { Kind: GitStatusKind.Renamed, OriginalPath: { Length: > 0 } old } && !dirty.Contains(old))
            {
                also.Add(old);
            }
        }

        return (paths, also);
    }

    /// <summary>
    /// The mixed reset of exactly <paramref name="paths"/> to HEAD: what a refused commit staged of them goes back to unstaged,
    /// and every other staged path - the user's, another session's - keeps its staged state. Worktree files are not touched.
    /// An empty path list does nothing.
    /// </summary>
    public async Task ResetPathsAsync(string workingDirectory, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return;
        }

        var arguments = Args("--literal-pathspecs", "reset", "--quiet", "HEAD", "--");
        arguments.AddRange(paths);
        await RunCheckedAsync(workingDirectory, arguments, ct).ConfigureAwait(false);
    }
}
