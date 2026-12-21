using System.Buffers;

namespace Forge.IO;

/// <summary>
/// The ignore rules of one workspace, with full <c>.gitignore</c> semantics: <c>#</c> comments, <c>\</c> escapes,
/// escaped trailing spaces, <c>!</c> negation, a leading <c>/</c> or an inner separator anchoring a pattern to the
/// directory of the file it came from, a trailing <c>/</c> restricting a pattern to directories, and <c>**</c>.
/// <para>Rules come from every directory's <c>.gitignore</c> (parents first, deeper files later, later rules winning
/// inside one file) plus the root <c>.git/info/exclude</c>, which has the lowest precedence. The global
/// <c>core.excludesFile</c> is deliberately not read: that needs the git configuration.</para>
/// <para>The type is an <see cref="IPathFilter"/> for <see cref="FileWalker"/> and is safe to call from several
/// threads: the per-directory rule stacks are cached behind a lock, so a walk reads each <c>.gitignore</c> once.</para>
/// </summary>
public sealed class GitIgnore : IScopedPathFilter
{
    private const string RulesFileName = ".gitignore";
    private static readonly SearchValues<char> WildcardChars = SearchValues.Create("*?[\\");

    private readonly string root;
    private readonly Lock gate = new();
    private readonly Dictionary<string, RuleNode?> nodes;
    private readonly Dictionary<string, RuleNode?>.AlternateLookup<ReadOnlySpan<char>> lookup;
    private readonly RuleNode? rootNode;

    /// <summary>Loads (lazily) the ignore rules that apply below <paramref name="root"/>.</summary>
    public GitIgnore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);

        this.root = WorkspacePath.Normalize(root);
        nodes = new Dictionary<string, RuleNode?>(WorkspacePath.Comparer);
        lookup = nodes.GetAlternateLookup<ReadOnlySpan<char>>();

        // Compress empty rule files out of the parent chain so directories with no active rules resolve directly to null.
        var excludeRules = ReadRules(Path.Combine(this.root, FileWalker.VcsDirectory, "info", "exclude"));
        var exclude = excludeRules.Length == 0 ? null : new RuleNode(parent: null, excludeRules, baseOffset: 0);
        var rootRules = ReadRules(Path.Combine(this.root, RulesFileName));
        rootNode = rootRules.Length == 0 ? exclude : new RuleNode(exclude, rootRules, baseOffset: 0);
        nodes[string.Empty] = rootNode;
    }

    /// <summary>The workspace root the rules belong to.</summary>
    public string Root => root;

    /// <inheritdoc />
    public bool IsIgnored(string relativePath, bool isDirectory) =>
        IsIgnored(relativePath, isDirectory, bypassBlanketTarget: null);

    object? IScopedPathFilter.PrepareDirectory(string relativeDirectory) => Node(relativeDirectory.AsSpan());

    bool IScopedPathFilter.IsIgnored(object? directoryState, string relativeDirectory, ReadOnlySpan<char> entryName, bool isDirectory) =>
        directoryState is RuleNode node && IsIgnoredWithNode(node, relativeDirectory, entryName, isDirectory, bypassBlanketTarget: null);

    internal RuleNode? PrepareDirectoryNode(string relativeDirectory) => Node(relativeDirectory.AsSpan());

    internal bool IsIgnoredWithNode(
        RuleNode? node,
        string relativeDirectory,
        ReadOnlySpan<char> entryName,
        bool isDirectory,
        string? bypassBlanketTarget)
    {
        if (node is null || entryName.IsEmpty)
        {
            return false;
        }

        if (relativeDirectory.Length == 0)
        {
            return EvaluateNode(node, entryName, isDirectory, bypassBlanketTarget);
        }

        var totalLength = relativeDirectory.Length + 1 + entryName.Length;
        char[]? rented = null;
        Span<char> buffer = totalLength <= 256
            ? stackalloc char[256]
            : (rented = ArrayPool<char>.Shared.Rent(totalLength));
        try
        {
            relativeDirectory.AsSpan().CopyTo(buffer);
            buffer[relativeDirectory.Length] = '/';
            entryName.CopyTo(buffer[(relativeDirectory.Length + 1)..]);
            return EvaluateNode(node, buffer[..totalLength], isDirectory, bypassBlanketTarget);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    internal bool IsIgnored(string relativePath, bool isDirectory, string? bypassBlanketTarget)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        var separator = relativePath.LastIndexOf('/');
        var directory = separator < 0 ? default : relativePath.AsSpan(0, separator);
        var node = Node(directory);
        return node is not null && EvaluateNode(node, relativePath.AsSpan(), isDirectory, bypassBlanketTarget);
    }

    private static bool EvaluateNode(
        RuleNode node,
        ReadOnlySpan<char> path,
        bool isDirectory,
        string? bypassBlanketTarget)
    {
        var target = string.IsNullOrEmpty(bypassBlanketTarget) ? default : bypassBlanketTarget.AsSpan();
        for (var current = node; current is not null; current = current.Parent)
        {
            var rules = current.Rules;
            var candidate = path[current.BaseOffset..];
            var bypassHere = !target.IsEmpty && current.BaseOffset <= target.Length + 1;
            var targetSubPath = bypassHere && current.BaseOffset <= target.Length ? target[current.BaseOffset..] : default;
            for (var index = rules.Length - 1; index >= 0; index--)
            {
                var rule = rules[index];
                if (rule.DirectoryOnly && !isDirectory)
                {
                    continue;
                }

                if (bypassHere
                    && !rule.Negated
                    && !rule.DirectoryOnly
                    && IsBlanketMatch(rule.Pattern, targetSubPath))
                {
                    continue;
                }

                if (rule.Matcher.IsPathMatch(candidate))
                {
                    return !rule.Negated;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="relativePath"/> or one of its parent directories is ignored. A walk never needs this
    /// (an ignored directory is not entered, so nothing below it is ever offered), but an enumeration that only reports
    /// files, such as the ripgrep backend, does: git takes an ignored directory with everything inside it.
    /// </summary>
    public bool IsIgnoredWithAncestors(string relativePath, bool isDirectory) =>
        IsIgnoredWithAncestors(relativePath, isDirectory, startRelative: string.Empty, bypassBlanketTarget: null);

    internal bool IsIgnoredWithAncestors(
        string relativePath,
        bool isDirectory,
        string startRelative,
        string? bypassBlanketTarget)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        // Ancestors first: an ignored directory takes everything inside it with it, which is exactly what a walk does
        // by not entering the directory, so a deeper negation cannot re-include something inside it. When scoped below a
        // caller-named start directory, only ancestors strictly below startRelative are checked.
        var minAncestorLength = string.IsNullOrEmpty(startRelative) ? 0 : startRelative.Length;
        var end = relativePath.Length;
        while (true)
        {
            var separator = relativePath.LastIndexOf('/', end - 1);
            if (separator <= minAncestorLength)
            {
                break;
            }

            if (IsIgnored(relativePath[..separator], isDirectory: true, bypassBlanketTarget))
            {
                return true;
            }

            end = separator;
        }

        return IsIgnored(relativePath, isDirectory, bypassBlanketTarget);
    }

    /// <summary>
    /// True when a <c>.gitignore</c> rule ignores every entry inside <paramref name="relativeDirectory"/> (for example,
    /// <c>.forge/context/.gitignore</c> containing <c>*</c>, or <c>dir/*</c> / <c>dir/**</c> in an ancestor
    /// <c>.gitignore</c>), without a later negation rule re-including anything inside it.
    /// </summary>
    public bool IgnoresAllUnder(string relativeDirectory)
    {
        if (string.IsNullOrEmpty(relativeDirectory))
        {
            return false;
        }

        var path = relativeDirectory.AsSpan();
        var node = Node(path);
        for (var current = node; current is not null; current = current.Parent)
        {
            var rules = current.Rules;
            var subPath = current.BaseOffset <= path.Length ? path[current.BaseOffset..] : default;
            for (var index = rules.Length - 1; index >= 0; index--)
            {
                var rule = rules[index];
                if (rule.Negated)
                {
                    if (CanNegationMatchUnder(rule, subPath))
                    {
                        return false;
                    }

                    continue;
                }

                if (!rule.DirectoryOnly && IsBlanketMatch(rule.Pattern, subPath))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool CanNegationMatchUnder(Rule rule, ReadOnlySpan<char> subPath)
    {
        if (string.Equals(rule.Pattern, RulesFileName, WorkspacePath.Comparison)
            || string.Equals(rule.Pattern, "/" + RulesFileName, WorkspacePath.Comparison))
        {
            return false;
        }

        if (subPath.IsEmpty || rule.Matcher.IsSegmentPattern)
        {
            return true;
        }

        var pattern = rule.Pattern.AsSpan();
        if (pattern.StartsWith('/'))
        {
            pattern = pattern[1..];
        }

        var wildcard = pattern.IndexOfAny(WildcardChars);
        ReadOnlySpan<char> literalPrefix;
        if (wildcard < 0)
        {
            literalPrefix = pattern;
        }
        else
        {
            var slashBeforeWildcard = pattern[..wildcard].LastIndexOf('/');
            if (slashBeforeWildcard < 0)
            {
                return true;
            }

            literalPrefix = pattern[..slashBeforeWildcard];
        }

        return literalPrefix.Equals(subPath, WorkspacePath.Comparison)
            || (literalPrefix.Length > subPath.Length
                && literalPrefix[subPath.Length] == '/'
                && literalPrefix.StartsWith(subPath, WorkspacePath.Comparison))
            || (subPath.Length > literalPrefix.Length
                && subPath[literalPrefix.Length] == '/'
                && subPath.StartsWith(literalPrefix, WorkspacePath.Comparison));
    }

    private static bool IsBlanketMatch(string pattern, ReadOnlySpan<char> subPath)
    {
        var trimmed = pattern.StartsWith('/') ? pattern.AsSpan(1) : pattern.AsSpan();
        if (trimmed is "*" or "**" or "**/*")
        {
            return true;
        }

        if (subPath.IsEmpty)
        {
            return false;
        }

        if (trimmed.EndsWith("/**/*", StringComparison.Ordinal))
        {
            var prefix = trimmed[..^5];
            return MatchesPrefixOrDescendant(prefix, subPath);
        }

        if (trimmed.EndsWith("/**", StringComparison.Ordinal))
        {
            var prefix = trimmed[..^3];
            return MatchesPrefixOrDescendant(prefix, subPath);
        }

        if (trimmed.EndsWith("/*", StringComparison.Ordinal))
        {
            var prefix = trimmed[..^2];
            return subPath.Equals(prefix, WorkspacePath.Comparison);
        }

        return false;
    }

    private static bool MatchesPrefixOrDescendant(ReadOnlySpan<char> prefix, ReadOnlySpan<char> subPath) =>
        subPath.Equals(prefix, WorkspacePath.Comparison)
        || (subPath.Length > prefix.Length
            && subPath[prefix.Length] == '/'
            && subPath.StartsWith(prefix, WorkspacePath.Comparison));

    private RuleNode? Node(ReadOnlySpan<char> relativeDirectory)
    {
        lock (gate)
        {
            if (lookup.TryGetValue(relativeDirectory, out var cached))
            {
                return cached;
            }

            var relative = relativeDirectory.ToString();
            var separator = relative.LastIndexOf('/');
            var parent = separator < 0 ? rootNode : Node(relative.AsSpan(0, separator));
            var baseOffset = relative.Length == 0 ? 0 : relative.Length + 1;
            var directory = relative.Length == 0 ? root : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            var rules = ReadRules(Path.Combine(directory, RulesFileName));
            var node = rules.Length == 0 ? parent : new RuleNode(parent, rules, baseOffset);
            nodes[relative] = node;
            return node;
        }
    }

    private static Rule[] ReadRules(string file)
    {
        string text;
        try
        {
            if (!File.Exists(file))
            {
                return [];
            }

            text = File.ReadAllText(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }

        return Parse(text);
    }

    private static Rule[] Parse(string text)
    {
        var rules = new List<Rule>();
        var remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            var line = newline < 0 ? remaining : remaining[..newline];
            remaining = newline < 0 ? default : remaining[(newline + 1)..];

            if (!line.IsEmpty && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (TryParseLine(line) is { } rule)
            {
                rules.Add(rule);
            }
        }

        return rules.Count == 0 ? [] : rules.ToArray();
    }

    private static Rule? TryParseLine(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty || line[0] == '#')
        {
            return null;
        }

        var negated = false;
        if (line[0] == '!')
        {
            negated = true;
            line = line[1..];
        }

        line = TrimUnescapedTrailingSpaces(line);
        var directoryOnly = false;
        if (!line.IsEmpty && line[^1] == '/')
        {
            directoryOnly = true;
            line = line[..^1];
        }

        if (line.IsEmpty)
        {
            return null;
        }

        var pattern = line.ToString();
        GlobMatcher matcher;
        try
        {
            matcher = GlobMatcher.Compile(pattern);
        }
        catch (ArgumentException)
        {
            return null;
        }

        return new Rule(matcher, pattern, negated, directoryOnly);
    }

    /// <summary>Drops the spaces at the end of a line unless a backslash quotes them.</summary>
    private static ReadOnlySpan<char> TrimUnescapedTrailingSpaces(ReadOnlySpan<char> line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] == ' ')
        {
            var backslashes = 0;
            while (backslashes < end - 1 && line[end - 2 - backslashes] == '\\')
            {
                backslashes++;
            }

            if ((backslashes & 1) != 0)
            {
                break;
            }

            end--;
        }

        return line[..end];
    }

    internal sealed class Rule(GlobMatcher matcher, string pattern, bool negated, bool directoryOnly)
    {
        public GlobMatcher Matcher { get; } = matcher;

        public string Pattern { get; } = pattern;

        public bool Negated { get; } = negated;

        public bool DirectoryOnly { get; } = directoryOnly;
    }

    internal sealed class RuleNode(RuleNode? parent, Rule[] rules, int baseOffset)
    {
        public RuleNode? Parent { get; } = parent;

        public Rule[] Rules { get; } = rules;

        /// <summary>Length of the workspace-relative directory plus its separator, so rules can be matched below it.</summary>
        public int BaseOffset { get; } = baseOffset;
    }
}
