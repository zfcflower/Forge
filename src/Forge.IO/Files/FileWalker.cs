using System.IO.Enumeration;

namespace Forge.IO;

/// <summary>
/// One entry a walk visits: its full path, its workspace-relative form with forward slashes, whether it is a directory,
/// and whether it is a link (symbolic link, junction or any other reparse point).
/// </summary>
public readonly record struct WalkEntry(string FullPath, string RelativePath, bool IsDirectory, bool IsLink = false);

/// <summary>
/// Decides whether a walk enters an entry. The path is relative to the walk's root (the workspace, or an outside start's own
/// directory) and uses forward slashes; the callback is made
/// once per entry, so an implementation that parses rules must cache the per-directory state it accumulates.
/// </summary>
public interface IPathFilter
{
    bool IsIgnored(string relativePath, bool isDirectory);
}

/// <summary>
/// Optional internal fast path for <see cref="IPathFilter"/> implementations that cache rule state per directory.
/// Preparing the directory once avoids per-entry lock acquisition, dictionary hashing, and parent-path slicing inside
/// <see cref="FileWalker"/>.
/// </summary>
internal interface IScopedPathFilter : IPathFilter
{
    object? PrepareDirectory(string relativeDirectory);

    bool IsIgnored(object? directoryState, string relativeDirectory, ReadOnlySpan<char> entryName, bool isDirectory);
}

/// <summary>
/// Depth-first file system traversal below a starting directory. Lazy (only one directory level is classified at a time),
/// skips the version control directory, and never walks through a link: a linked directory is yielded as an entry but not
/// entered, so walking a workspace cannot enumerate files outside it. Within a level the directories come first and the
/// files after them, which keeps <c>ls</c> readable without sorting.
/// <para>Entry type and the link bit come from the directory enumeration itself (<see cref="FileSystemEnumerator{T}"/> over
/// <see cref="FileSystemEntry"/>), so classifying a level costs no extra stat per entry.</para>
/// </summary>
public static class FileWalker
{
    /// <summary>The name of the version control directory, which no walk enters.</summary>
    public const string VcsDirectory = ".git";

    private static readonly EnumerationOptions WalkOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.PlatformDefault,
    };

    /// <summary>
    /// Walks <paramref name="startDirectory"/> (full path, must be inside <paramref name="root"/>), yielding entries at
    /// most <paramref name="maxDepth"/> levels below it: depth 1 is its direct children. <paramref name="maxDepth"/> is
    /// clamped to <c>[0, 64]</c>.
    /// </summary>
    /// <param name="filter">Decides which entries are skipped; <c>null</c> keeps everything.</param>
    public static IEnumerable<WalkEntry> Walk(
        string root,
        string startDirectory,
        int maxDepth,
        IPathFilter? filter,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(startDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        var depthLimit = Math.Clamp(maxDepth, 0, 64);
        if (depthLimit == 0)
        {
            yield break;
        }

        var start = WorkspacePath.RelativeTo(root, startDirectory);
        var scopedFilter = filter as IScopedPathFilter;
        var pending = new Stack<(string Directory, string Relative, int Depth)>();
        pending.Push((startDirectory, start, 0));

        var level = new Level();
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, relative, depth) = pending.Pop();
            if (depth >= depthLimit)
            {
                continue;
            }

            level.Clear();
            Classify(directory, relative, depth + 1, filter, scopedFilter, level);

            for (var index = 0; index < level.Directories.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return level.Directories[index];
            }

            for (var index = 0; index < level.Files.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return level.Files[index];
            }

            // Pushed in reverse so the subtree of the first sub-directory is walked next: a depth-first order that also
            // groups a directory's subtree together, which is what a reader of `ls -R` expects.
            for (var index = level.Pending.Count - 1; index >= 0; index--)
            {
                pending.Push(level.Pending[index]);
            }
        }
    }

    /// <summary>
    /// Classifies one directory level: its entries in enumeration order, its sub-directories to descend into, and the
    /// filter applied once per entry. A linked directory is reported but never queued.
    /// </summary>
    private static void Classify(
        string directory,
        string relative,
        int childDepth,
        IPathFilter? filter,
        IScopedPathFilter? scopedFilter,
        Level level)
    {
        var directoryState = scopedFilter is not null ? scopedFilter.PrepareDirectory(relative) : null;
        try
        {
            // Subclassing FileSystemEnumerator directly lets us inspect FileName as a ReadOnlySpan<char>, filter before
            // allocating RelativePath/FullPath, and avoid per-entry Entry.Name string allocations on nested files.
            using var scanner = new DirectoryClassifier(
                directory,
                relative,
                childDepth,
                filter,
                scopedFilter,
                directoryState,
                level);
            while (scanner.MoveNext())
            {
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // An unreadable directory is skipped, not fatal: a walk of a big tree must not die on one permission error.
        }
    }

    private sealed class DirectoryClassifier(
        string directory,
        string relative,
        int childDepth,
        IPathFilter? filter,
        IScopedPathFilter? scopedFilter,
        object? directoryState,
        Level level) : FileSystemEnumerator<bool>(directory, WalkOptions)
    {
        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            var name = entry.FileName;
            if (name.IsEmpty || name.Equals(VcsDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var isDirectory = entry.IsDirectory;
            string childRelative;
            if (scopedFilter is not null)
            {
                if (scopedFilter.IsIgnored(directoryState, relative, name, isDirectory))
                {
                    return false;
                }

                childRelative = relative.Length == 0 ? name.ToString() : string.Concat(relative, "/", name);
            }
            else if (filter is not null)
            {
                childRelative = relative.Length == 0 ? name.ToString() : string.Concat(relative, "/", name);
                if (filter.IsIgnored(childRelative, isDirectory))
                {
                    return false;
                }
            }
            else
            {
                childRelative = relative.Length == 0 ? name.ToString() : string.Concat(relative, "/", name);
            }

            var fullPath = entry.ToFullPath();
            var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
            var walked = new WalkEntry(fullPath, childRelative, isDirectory, isLink);
            if (!isDirectory)
            {
                level.Files.Add(walked);
                return false;
            }

            level.Directories.Add(walked);
            if (!isLink)
            {
                level.Pending.Add((fullPath, childRelative, childDepth));
            }

            return false;
        }

        protected override bool TransformEntry(ref FileSystemEntry entry) => false;
    }

    /// <summary>The buffers one directory level is classified into; reused across levels to keep a walk allocation light.</summary>
    private sealed class Level
    {
        public List<WalkEntry> Directories { get; } = new(16);

        public List<WalkEntry> Files { get; } = new(64);

        public List<(string Directory, string Relative, int Depth)> Pending { get; } = new(16);

        public void Clear()
        {
            Directories.Clear();
            Files.Clear();
            Pending.Clear();
        }
    }
}
