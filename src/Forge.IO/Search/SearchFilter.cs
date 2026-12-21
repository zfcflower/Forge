namespace Forge.IO;

/// <summary>
/// What a walk skips: the workspace's ignore rules (<see cref="GitIgnore"/>) plus the directories named as build output
/// (<see cref="Tools.ToolOptions.IgnoredDirectories"/>). Both apply to everything below the path a caller named and never
/// to that path itself, so searching <c>src</c> prunes <c>src/**/obj</c> while searching <c>obj</c> still searches it.
/// <para>The rule used to be "a named path is searched as it is", which made a search of <c>src</c> walk every
/// <c>bin</c>/<c>obj</c> below it (61% of the files in this repository). The name list is a preference, not a constant,
/// because the conventional output directory differs by toolchain.</para>
/// <para>A caller that asks for <c>includeIgnored</c> gets a filter with both rules switched off for that one call: "also
/// search what the project ignores" has no other expression, and narrowing it to one directory would still leave the
/// rules of the directories below. The VCS directory stays skipped — it is not an ignore rule but the repository's own
/// bookkeeping — and so does a symbolic link, which is the walker's decision rather than this type's.</para>
/// </summary>
public sealed class SearchFilter : IScopedPathFilter
{
    private readonly GitIgnore? rules;
    private readonly HashSet<string> names;
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup;
    private readonly string startRelative;
    private readonly string? bypassBlanketTarget;
    private readonly bool includeIgnored;

    /// <param name="root">The workspace root the ignore rules and the reported paths belong to.</param>
    /// <param name="ignoredDirectories">Directory names never descended into; empty disables the name rule.</param>
    public SearchFilter(string root, IReadOnlyList<string> ignoredDirectories)
        : this(root, ignoredDirectories, startRelative: string.Empty, bypassBlanketTarget: null, rules: null)
    {
    }

    private SearchFilter(
        string root,
        IReadOnlyList<string> ignoredDirectories,
        string startRelative,
        string? bypassBlanketTarget,
        GitIgnore? rules,
        bool includeIgnored = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(ignoredDirectories);
        this.rules = includeIgnored ? null : rules ?? new GitIgnore(root);
        names = new HashSet<string>(ignoredDirectories, StringComparer.OrdinalIgnoreCase);
        lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        this.startRelative = startRelative;
        this.bypassBlanketTarget = bypassBlanketTarget;
        this.includeIgnored = includeIgnored;
    }

    /// <summary>
    /// Builds the path filter for a search starting at <paramref name="startPath"/>, returning <c>null</c> only when the
    /// caller explicitly named a file. When naming a directory, rules and <paramref name="ignoredDirectories"/> that match
    /// that directory itself (or blanket-ignore all entries under it) are bypassed while deeper build-output directories and
    /// deeper <c>.gitignore</c> rules strictly below it still apply.
    /// </summary>
    /// <param name="includeIgnored">
    /// Switches off both rules for this call (<c>find</c>/<c>grep</c>'s <c>includeIgnored</c>): a project's build output and
    /// its ignored files are what the caller asked to see. <c>.git</c> is still skipped.
    /// </param>
    public static SearchFilter? ForSearch(
        string root,
        string startPath,
        IReadOnlyList<string> ignoredDirectories,
        bool includeIgnored = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(startPath);
        ArgumentNullException.ThrowIfNull(ignoredDirectories);

        if (File.Exists(startPath))
        {
            return null;
        }

        if (includeIgnored)
        {
            return new SearchFilter(
                root,
                ignoredDirectories,
                startRelative: string.Empty,
                bypassBlanketTarget: null,
                rules: null,
                includeIgnored: true);
        }

        var filter = new SearchFilter(root, ignoredDirectories);
        var startRelative = WorkspacePath.RelativeTo(root, startPath);
        if (startRelative.Length == 0)
        {
            return filter;
        }

        var bypassBlanket = filter.rules!.IgnoresAllUnder(startRelative) ? startRelative : null;
        return new SearchFilter(root, ignoredDirectories, startRelative, bypassBlanket, filter.rules);
    }

    /// <summary>
    /// Whether <paramref name="ignoredDirectoryName"/> should be excluded globally via ripgrep's <c>--glob !&lt;name&gt;/</c>;
    /// returns <c>false</c> when that directory name is already part of the explicitly requested start path, letting
    /// post-filtering still prune nested copies below it.
    /// </summary>
    internal bool ShouldPassGlobToRipgrep(string ignoredDirectoryName)
    {
        // Nothing is pruned for this call, so ripgrep must not prune it either.
        if (includeIgnored)
        {
            return false;
        }

        if (string.IsNullOrEmpty(startRelative))
        {
            return true;
        }

        var remaining = startRelative.AsSpan();
        while (!remaining.IsEmpty)
        {
            var slash = remaining.IndexOf('/');
            var segment = slash < 0 ? remaining : remaining[..slash];
            if (segment.Equals(ignoredDirectoryName.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (slash < 0)
            {
                break;
            }

            remaining = remaining[(slash + 1)..];
        }

        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The VCS directory is skipped unconditionally, whatever the preference or the ignore files say: it is the
    /// repository's own bookkeeping, never part of the project.
    /// </remarks>
    object? IScopedPathFilter.PrepareDirectory(string relativeDirectory) =>
        includeIgnored || rules is null ? null : rules.PrepareDirectoryNode(relativeDirectory);

    bool IScopedPathFilter.IsIgnored(object? directoryState, string relativeDirectory, ReadOnlySpan<char> entryName, bool isDirectory)
    {
        if (isDirectory && IsVcs(entryName))
        {
            return true;
        }

        if (includeIgnored)
        {
            return false;
        }

        if (isDirectory
            && !EqualsRelative(relativeDirectory, entryName, startRelative)
            && IsBuildOutput(entryName))
        {
            return true;
        }

        return directoryState is GitIgnore.RuleNode node
            && rules!.IsIgnoredWithNode(node, relativeDirectory, entryName, isDirectory, bypassBlanketTarget);
    }

    public bool IsIgnored(string relativePath, bool isDirectory)
    {
        if (isDirectory && IsVcs(Name(relativePath)))
        {
            return true;
        }

        if (includeIgnored)
        {
            return false;
        }

        if (isDirectory
            && !string.Equals(relativePath, startRelative, WorkspacePath.Comparison)
            && IsBuildOutput(Name(relativePath)))
        {
            return true;
        }

        return rules!.IsIgnored(relativePath, isDirectory, bypassBlanketTarget);
    }

    /// <summary>
    /// True when the path or one of its parent directories strictly below <see cref="startRelative"/> is skipped. A walk never
    /// needs this (a skipped directory is not entered), but ripgrep reports files only, so a file below <c>obj</c> has to be
    /// recognized by its ancestors.
    /// </summary>
    public bool IsIgnoredWithAncestors(string relativePath, bool isDirectory) =>
        HasVcsAncestor(relativePath)
        || (!includeIgnored
            && (HasBuildOutputAncestor(relativePath, isDirectory)
                || rules!.IsIgnoredWithAncestors(relativePath, isDirectory, startRelative, bypassBlanketTarget)));

    private static bool EqualsRelative(string relativeDirectory, ReadOnlySpan<char> entryName, string target)
    {
        if (target.Length == 0)
        {
            return false;
        }

        if (relativeDirectory.Length == 0)
        {
            return entryName.Equals(target.AsSpan(), WorkspacePath.Comparison);
        }

        return target.Length == relativeDirectory.Length + 1 + entryName.Length
            && target[relativeDirectory.Length] == '/'
            && target.AsSpan(0, relativeDirectory.Length).Equals(relativeDirectory.AsSpan(), WorkspacePath.Comparison)
            && target.AsSpan(relativeDirectory.Length + 1).Equals(entryName, WorkspacePath.Comparison);
    }

    /// <summary>The name of one directory path, without the separators around it.</summary>
    private static ReadOnlySpan<char> Name(ReadOnlySpan<char> relativePath)
    {
        var separator = relativePath.LastIndexOfAny('/', '\\');
        return separator < 0 ? relativePath : relativePath[(separator + 1)..];
    }

    /// <summary>Whether <paramref name="name"/> is the VCS directory, compared like every other name here.</summary>
    private static bool IsVcs(ReadOnlySpan<char> name) =>
        name.Equals(FileWalker.VcsDirectory, WorkspacePath.Comparison);

    /// <summary>True when any ancestor, or the path itself, is the VCS directory.</summary>
    private static bool HasVcsAncestor(ReadOnlySpan<char> relativePath)
    {
        var end = relativePath.Length;
        while (end > 0)
        {
            var start = relativePath[..end].LastIndexOfAny('/', Path.DirectorySeparatorChar) + 1;
            if (IsVcs(relativePath[start..end]))
            {
                return true;
            }

            if (start == 0)
            {
                return false;
            }

            end = start - 1;
        }

        return false;
    }

    private bool HasBuildOutputAncestor(ReadOnlySpan<char> relativePath, bool isDirectory)
    {
        if (names.Count == 0)
        {
            return false;
        }

        var slice = relativePath;
        if (!string.IsNullOrEmpty(startRelative))
        {
            if (relativePath.Equals(startRelative.AsSpan(), WorkspacePath.Comparison))
            {
                return false;
            }

            if (relativePath.Length > startRelative.Length
                && relativePath[startRelative.Length] is '/' or '\\'
                && relativePath.StartsWith(startRelative.AsSpan(), WorkspacePath.Comparison))
            {
                slice = relativePath[(startRelative.Length + 1)..];
            }
        }

        var end = slice.Length;
        while (end > 0)
        {
            var start = slice[..end].LastIndexOfAny('/', Path.DirectorySeparatorChar) + 1;
            if ((isDirectory || start < end) && IsBuildOutput(slice[start..end]))
            {
                return true;
            }

            end = start == 0 ? 0 : start - 1;
        }

        return false;
    }

    private bool IsBuildOutput(ReadOnlySpan<char> name) => name.Length > 0 && lookup.Contains(name);
}
