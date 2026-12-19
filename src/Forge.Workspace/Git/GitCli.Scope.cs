using System.Globalization;
using System.Text;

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

        var root = await RequireRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        return await WriteTreeInTempIndexAsync(
                root,
                "forge-scope-",
                async (environment, token) =>
                {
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
                        var add = Args("--literal-pathspecs", "add", "-A", "-f", "--");
                        add.AddRange(present);
                        await RunCheckedAsync(root, add, environment, token).ConfigureAwait(false);
                    }
                },
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Restores exactly <paramref name="paths"/> in the worktree to their state in <paramref name="tree"/>: paths present in
    /// the tree are checked out with their stored bytes and mode, and paths absent from it are removed from disk. The checkout
    /// runs through a temporary index read from the tree, so the user's index, HEAD, refs, stash and all other files are
    /// untouched. A path must be repository-relative; a list that cannot escape the repository is rejected before any write.
    /// </summary>
    public async Task RestoreTreePathsAsync(
        string workingDirectory,
        string tree,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        Reference(tree, nameof(tree));
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return;
        }

        var root = await RequireRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        var normalized = new List<string>(paths.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var value = NormalizeTreePath(path);
            if (seen.Add(value))
            {
                normalized.Add(value);
            }
        }

        var present = await ListTreePathsAsync(root, tree, normalized, ct).ConfigureAwait(false);
        var presentSet = new HashSet<string>(present, StringComparer.Ordinal);
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var missingSet = normalized
            .Where(path => !presentSet.Contains(path))
            .Select(path => FullWorktreePath(root, path))
            .ToHashSet(pathComparer);

        // Preflight file/directory conflicts before touching anything: a target file may replace a directory only when
        // everything under that directory is one of the files this restore removes, never an unrelated/ignored file.
        foreach (var path in present)
        {
            var full = FullWorktreePath(root, path);
            if (!Directory.Exists(full))
            {
                continue;
            }

            var blocked = Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                .Select(Path.GetFullPath)
                .FirstOrDefault(file => !missingSet.Contains(file));
            blocked ??= Directory.EnumerateDirectories(full, "*", SearchOption.AllDirectories)
                .FirstOrDefault(directory => !Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any());
            if (blocked is not null)
            {
                throw new GitException(
                    $"Cannot restore '{path}': the path is a directory that still holds '{blocked}'.",
                    Args("checkout-index", "--force", "--", path),
                    1,
                    string.Empty);
            }
        }

        foreach (var path in normalized)
        {
            var full = FullWorktreePath(root, path);
            if (!presentSet.Contains(path))
            {
                DeleteWorktreePath(root, full);
            }
            else if (File.Exists(full))
            {
                ClearReadOnly(full);
            }
        }

        if (present.Count == 0)
        {
            return;
        }

        var temporaryIndex = Path.Combine(
            Path.GetTempPath(),
            "forge-restore-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" +
            Guid.NewGuid().ToString("n") + ".index");
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIT_INDEX_FILE"] = temporaryIndex,

            // Optional locks are refreshes of the real index (and rlimits); a restore must not take them.
            ["GIT_OPTIONAL_LOCKS"] = "0",
        };
        try
        {
            await RunCheckedAsync(root, Args("read-tree", Reference(tree, nameof(tree))), environment, ct).ConfigureAwait(false);
            var checkout = Args("--literal-pathspecs", "checkout-index", "--force", "--");
            checkout.AddRange(present);
            await RunCheckedAsync(root, checkout, environment, ct).ConfigureAwait(false);
        }
        finally
        {
            DeleteQuietly(temporaryIndex);
            DeleteQuietly(temporaryIndex + ".lock");
        }
    }

    private static string NormalizeTreePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(normalized)
            || normalized.Split('/').Any(static segment => segment.Length == 0 || segment is "." or ".."))
        {
            throw new ArgumentException($"'{path}' is not a repository-relative path.", nameof(path));
        }

        return normalized;
    }

    private static string FullWorktreePath(string root, string relative)
    {
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, comparison))
        {
            throw new ArgumentException($"'{relative}' leaves the repository root.", nameof(relative));
        }

        // Lexical containment is not enough under a symlinked/junctioned parent: an existing link on the way must resolve
        // to a target that also stays inside the repository before any delete or checkout follows it.
        var realRoot = RealPath(fullRoot);
        var realPrefix = realRoot + Path.DirectorySeparatorChar;
        var current = fullRoot;
        foreach (var segment in relative.Split('/'))
        {
            current = Path.Combine(current, segment.Replace('/', Path.DirectorySeparatorChar));
            var isDirectory = Directory.Exists(current);
            if (!isDirectory && !File.Exists(current))
            {
                break;
            }

            FileSystemInfo info = isDirectory ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is null)
            {
                continue;
            }

            var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            if (resolved is null)
            {
                throw new ArgumentException($"'{relative}' contains a link that cannot be resolved.", nameof(relative));
            }

            var target = Path.GetFullPath(resolved);
            if (!string.Equals(target, realRoot, comparison) && !target.StartsWith(realPrefix, comparison))
            {
                throw new ArgumentException($"'{relative}' follows a link outside the repository root.", nameof(relative));
            }
        }

        return full;
    }

    private static string RealPath(string path)
    {
        var resolved = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        return Path.GetFullPath(resolved ?? path);
    }

    private static void DeleteWorktreePath(string root, string full)
    {
        if (File.Exists(full))
        {
            ClearReadOnly(full);
            File.Delete(full);
        }
        else if (Directory.Exists(full))
        {
            // A path that is a directory may only hold children of the target tree (a file replaced by a directory in
            // another version, or an unrelated ignored file): remove it only when empty so nothing untracked is lost.
            if (Directory.EnumerateFileSystemEntries(full).Any())
            {
                return;
            }

            Directory.Delete(full, recursive: false);
        }
        else
        {
            return;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullRoot = Path.GetFullPath(root);
        var parent = Path.GetDirectoryName(full);
        while (parent is not null && !string.Equals(parent, fullRoot, comparison))
        {
            if (!Directory.Exists(parent) || Directory.EnumerateFileSystemEntries(parent).Any())
            {
                break;
            }

            var next = Path.GetDirectoryName(parent);
            Directory.Delete(parent, recursive: false);
            parent = next;
        }
    }

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
    }

    /// <summary>
    /// Fingerprint for an <c>Own</c> scope: combines the tree of existing paths in
    /// <paramref name="paths"/> with a marker tree of deleted/renamed-away tracked paths present in <paramref name="changes"/>
    /// (<c>&lt;presentTree&gt;+&lt;deletedTree&gt;</c> when any tracked deletion exists), so deleting another tracked file changes the
    /// fingerprint even though the file no longer exists on disk.
    /// </summary>
    public async Task<string> SnapshotOwnedFingerprintAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        IReadOnlyList<GitStatusEntry> changes,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(changes);

        var root = await RequireRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        var presentTree = await SnapshotPathsTreeAsync(root, paths, ct).ConfigureAwait(false);

        var deletedSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in changes)
        {
            if ((entry.IndexStatus == GitEntryStatus.Deleted || entry.WorkTreeStatus == GitEntryStatus.Deleted)
                && IsAbsentOnDisk(root, entry.Path))
            {
                deletedSet.Add(entry.Path.Replace('\\', '/'));
            }

            if (entry is { Kind: GitStatusKind.Renamed, OriginalPath: { Length: > 0 } original }
                && IsAbsentOnDisk(root, original))
            {
                deletedSet.Add(original.Replace('\\', '/'));
            }
        }

        if (deletedSet.Count == 0)
        {
            return presentTree;
        }

        var deletedList = deletedSet.ToList();
        deletedList.Sort(StringComparer.Ordinal);
        var deletedTree = await SnapshotPathMarkersTreeAsync(root, deletedList, ct).ConfigureAwait(false);
        return presentTree + "+" + deletedTree;
    }

    /// <summary>
    /// A deterministic tree object encoding only the sorted set of repository-relative <paramref name="paths"/> (each mapped to
    /// the empty blob), used as the deletion-set component of an owned scope fingerprint.
    /// </summary>
    public async Task<string> SnapshotPathMarkersTreeAsync(
        string workingDirectory,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return EmptyTreeSha;
        }

        var root = await RequireRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        var hashArgs = Args("hash-object", "-w", "--stdin");
        var hashResult = await RunCoreAsync(root, hashArgs, new GitRunOptions(), null, ct, standardInput: string.Empty)
            .ConfigureAwait(false);
        if (!hashResult.Success)
        {
            throw Failure(hashResult, hashArgs);
        }

        var emptyBlob = hashResult.StandardOutput.Trim();
        var unique = new HashSet<string>(paths.Count, StringComparer.Ordinal);
        var payload = new StringBuilder();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var normalized = path.Replace('\\', '/');
            if (unique.Add(normalized))
            {
                payload.Append("100644 ").Append(emptyBlob).Append('\t').Append(normalized).Append('\0');
            }
        }

        if (payload.Length == 0)
        {
            return EmptyTreeSha;
        }

        return await WriteTreeFromIndexInfoAsync(root, "forge-markers-", payload.ToString(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A tree object holding only the entries of <paramref name="paths"/> as they exist in <paramref name="revision"/> (or
    /// <see cref="EmptyTreeSha"/> when the revision does not resolve or contains none of those paths).
    /// </summary>
    public async Task<string> SnapshotRevisionPathsTreeAsync(
        string workingDirectory,
        string revision,
        IReadOnlyList<string> paths,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return EmptyTreeSha;
        }

        var root = await RequireRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        var treeSha = await RevParseAsync(root, revision.Trim() + "^{tree}", ct).ConfigureAwait(false);
        if (treeSha is null)
        {
            return EmptyTreeSha;
        }

        var lsArgs = Args("--literal-pathspecs", "ls-tree", "-r", "-z", "--end-of-options", treeSha, "--");
        lsArgs.AddRange(paths);
        var lsOutput = await RunCheckedAsync(root, lsArgs, ct).ConfigureAwait(false);
        if (lsOutput.Length == 0)
        {
            return EmptyTreeSha;
        }

        var payload = new StringBuilder();
        foreach (var entry in lsOutput.Split('\0'))
        {
            var tab = entry.IndexOf('\t');
            if (tab <= 0 || tab + 1 >= entry.Length)
            {
                continue;
            }

            var meta = entry[..tab];
            var firstSpace = meta.IndexOf(' ');
            var secondSpace = firstSpace >= 0 ? meta.IndexOf(' ', firstSpace + 1) : -1;
            if (firstSpace <= 0 || secondSpace <= firstSpace + 1)
            {
                continue;
            }

            var mode = meta[..firstSpace];
            var objectSha = meta[(secondSpace + 1)..];
            var entryPath = entry[(tab + 1)..];
            payload.Append(mode).Append(' ').Append(objectSha).Append('\t').Append(entryPath).Append('\0');
        }

        if (payload.Length == 0)
        {
            return EmptyTreeSha;
        }

        return await WriteTreeFromIndexInfoAsync(root, "forge-revscope-", payload.ToString(), ct).ConfigureAwait(false);
    }

    private async Task<string> RequireRepositoryRootAsync(string workingDirectory, CancellationToken ct) =>
        await GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false)
            ?? throw new GitException(
                $"'{workingDirectory}' is not inside a git repository.",
                Args("rev-parse", "--show-toplevel"),
                1,
                string.Empty);

    private static bool IsAbsentOnDisk(string root, string relativePath) =>
        !File.Exists(Path.Combine(root, relativePath)) && !Directory.Exists(Path.Combine(root, relativePath));

    private Task<string> WriteTreeFromIndexInfoAsync(
        string root,
        string tempPrefix,
        string indexInfoPayload,
        CancellationToken ct) =>
        WriteTreeInTempIndexAsync(
            root,
            tempPrefix,
            async (environment, token) =>
            {
                var updateArgs = Args("update-index", "-z", "--index-info");
                var updateResult = await RunCoreAsync(root, updateArgs, new GitRunOptions(), environment, token, standardInput: indexInfoPayload)
                    .ConfigureAwait(false);
                if (!updateResult.Success)
                {
                    throw Failure(updateResult, updateArgs);
                }
            },
            ct);

    private async Task<string> WriteTreeInTempIndexAsync(
        string root,
        string tempPrefix,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task> populate,
        CancellationToken ct)
    {
        var temporaryIndex = Path.Combine(
            Path.GetTempPath(),
            tempPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" +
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
            await populate(environment, ct).ConfigureAwait(false);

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
