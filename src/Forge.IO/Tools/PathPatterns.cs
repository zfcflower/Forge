using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// Turns the path arguments of <c>copy</c>, <c>move</c> and <c>delete</c> into real paths: a plain path is resolved as the
/// tool's own rule says, a pattern is expanded against the workspace the way a shell would have expanded it before
/// <c>cp</c>, <c>mv</c> or <c>rm</c> saw it. <c>*</c>, <c>?</c>, <c>[..]</c>, <c>**</c> and <c>{a,b}</c> are understood; a name
/// that starts with a dot is only matched by a segment that itself starts with a dot, and the .git directory is never
/// matched or entered. A match below another match is dropped (the directory already covers it).
/// <para>The pattern syntax is <see cref="GlobSet"/>'s, not a second dialect: the brace groups are expanded there and each
/// alternative is compiled by <see cref="GlobMatcher"/> with the shell's hidden-name rule. What stays here is the walk —
/// where a pattern's literal prefix lets it start, and how deep it descends.</para>
/// </summary>
internal static class PathPatterns
{
    /// <summary>What makes an argument a pattern at all, as <see cref="CallScope"/> also reads it.</summary>
    private static readonly char[] Wildcards = ['*', '?', '[', '{'];

    /// <summary>What survives brace expansion as a wildcard inside one alternative: a leftover <c>{</c> is literal text.</summary>
    private static readonly char[] SegmentWildcards = ['*', '?', '['];

    internal static bool IsPattern(string argument) => argument.AsSpan().IndexOfAny(Wildcards) >= 0;

    /// <summary>
    /// The literal part a pattern starts from: the text before its first wildcard, cut back to the last separator
    /// (<c>src/**/*.cs</c> → <c>src</c>); empty when the pattern starts at the workspace root. Used by
    /// <see cref="CallScope"/> to judge a pattern's directory without expanding it.
    /// </summary>
    internal static string LiteralPrefix(string pattern)
    {
        var wildcard = pattern.AsSpan().IndexOfAny(Wildcards);
        if (wildcard < 0)
        {
            return pattern;
        }

        if (wildcard == 0)
        {
            return string.Empty;
        }

        var separator = pattern.LastIndexOfAny(['/', '\\'], wildcard - 1);
        return separator < 0 ? pattern[..wildcard] : pattern[..separator];
    }

    /// <summary>The paths the arguments name, in order, without duplicates; a pattern that matches nothing is an error.</summary>
    /// <param name="resolvePlain">Resolves a path that is not a pattern; it decides whether a final link is followed.</param>
    /// <param name="includeLinks">Whether a link found by a pattern is a match (move and delete act on the link itself; copy skips links).</param>
    /// <param name="allowOutside">Expands patterns outside the workspace too, for the one call the user allowed across it.</param>
    /// <param name="ignore">What a pattern must not match - <c>delete</c>'s ignore rules; null expands everything, which is the
    /// shell's own behaviour and what <c>copy</c> and <c>move</c> keep. A plain path is never filtered: naming a file is an
    /// explicit request, and naming one inside an ignored directory is how build output is removed on purpose.</param>
    internal static List<string> Expand(
        string root,
        IReadOnlyList<string> arguments,
        Func<string, string> resolvePlain,
        bool includeLinks,
        CancellationToken ct,
        bool allowOutside = false,
        Func<string, IPathFilter?>? ignore = null)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(WorkspacePath.Comparer);
        foreach (var argument in arguments)
        {
            if (!IsPattern(argument))
            {
                var path = resolvePlain(argument);
                if (seen.Add(path))
                {
                    result.Add(path);
                }

                continue;
            }

            var matches = Match(root, argument, includeLinks, allowOutside, ignore, ct);
            if (matches.Count == 0)
            {
                throw new ToolArgumentException($"the pattern '{argument}' matches nothing.");
            }

            foreach (var match in matches)
            {
                if (seen.Add(match))
                {
                    result.Add(match);
                }
            }
        }

        // A match inside another match is covered by it: copying, moving or deleting the directory already includes it.
        result.Sort(StringComparer.Ordinal);
        var kept = new List<string>(result.Count);
        foreach (var path in result)
        {
            if (kept.Count > 0 && WorkspacePath.IsUnder(path, kept[^1]) && !string.Equals(path, kept[^1], WorkspacePath.Comparison))
            {
                continue;
            }

            kept.Add(path);
        }

        return kept;
    }

    private static List<string> Match(
        string root,
        string pattern,
        bool includeLinks,
        bool allowOutside,
        Func<string, IPathFilter?>? ignore,
        CancellationToken ct)
    {
        var matches = new List<string>();
        var normalized = Path.DirectorySeparatorChar == '/' ? pattern : pattern.Replace(Path.DirectorySeparatorChar, '/');
        foreach (var alternative in GlobSet.Expand(normalized))
        {
            var anchor = Path.IsPathRooted(alternative) ? Path.GetPathRoot(alternative.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty : string.Empty;
            var segments = alternative[anchor.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            var literal = 0;
            while (literal < segments.Length - 1 && segments[literal].AsSpan().IndexOfAny(SegmentWildcards) < 0)
            {
                literal++;
            }

            var prefix = anchor + string.Join('/', segments.Take(literal));
            var baseDirectory = prefix.Length == 0 ? root : WorkspacePath.Resolve(root, prefix, rootIsReal: true, allowOutside);
            if (!Directory.Exists(baseDirectory))
            {
                continue;
            }

            var rest = segments.Skip(literal).ToArray();
            var matcher = GlobMatcher.Compile(string.Join('/', rest), dotNames: false);
            var deep = rest.Contains("**");

            // The hidden-name rule itself lives in the matcher, per segment. The walk only applies its consequence to
            // descent: when no segment of this alternative can start with a dot, no hidden entry below can match, so walking
            // into one would cost a subtree for nothing (and `*` in a repository is where that subtree is largest).
            var mayMatchDotNames = rest.Any(static segment => segment.StartsWith('.'));
            // The rules a filter applies are workspace-relative while the walk below is base-relative, so the prefix is added
            // here, once per alternative, instead of at every entry. A start outside the workspace has no workspace-relative
            // form at all (the rules do not describe it either), so the allowed outside call expands unfiltered.
            var relativeBase = string.Empty;
            var outside = false;
            try
            {
                relativeBase = WorkspacePath.RelativeTo(root, baseDirectory);
            }
            catch (WorkspacePathException)
            {
                outside = true;
            }

            var filter = outside ? null : ignore?.Invoke(baseDirectory);
            Walk(
                baseDirectory,
                string.Empty,
                deep ? 64 : rest.Length,
                matcher,
                mayMatchDotNames,
                includeLinks,
                filter is null ? null : new PrefixedFilter(filter, relativeBase),
                matches,
                ct);
        }

        return matches;
    }

    /// <summary>An <see cref="IPathFilter"/> whose entries are relative to a directory below the workspace.</summary>
    private sealed class PrefixedFilter(IPathFilter inner, string prefix) : IPathFilter
    {
        public bool IsIgnored(string relativePath, bool isDirectory) =>
            inner.IsIgnored(prefix.Length == 0 ? relativePath : prefix + "/" + relativePath, isDirectory);
    }

    private static void Walk(
        string directory,
        string relative,
        int depthLeft,
        GlobMatcher matcher,
        bool mayMatchDotNames,
        bool includeLinks,
        IPathFilter? ignore,
        List<string> matches,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            var name = entry.Name;
            if (name.Equals(".git", WorkspacePath.Comparison) || (!mayMatchDotNames && name.StartsWith('.')))
            {
                continue;
            }

            var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
            var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
            var path = relative.Length == 0 ? name : relative + "/" + name;
            // An ignored entry is neither a match nor a place to walk into: the same rule the search tools follow, so `**/*`
            // over a repository cannot reach what the project declared out of it.
            var ignored = ignore is not null && ignore.IsIgnored(path, isDirectory);
            if (!ignored && matcher.IsMatch(path) && (includeLinks || !isLink))
            {
                matches.Add(entry.FullName);
            }

            if (isDirectory && !isLink && !ignored && depthLeft > 1)
            {
                Walk(entry.FullName, path, depthLeft - 1, matcher, mayMatchDotNames, includeLinks, ignore, matches, ct);
            }
        }
    }
}
