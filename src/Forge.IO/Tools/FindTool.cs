using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// <c>find</c>: every entry below a directory whose path (workspace-relative, or absolute for a directory outside the workspace)
/// matches a glob, in walk order (the search is not sorted, so it never buffers a whole tree). Ignore rules apply through
/// <see cref="SearchFilter.ForSearch"/> below the path the caller named, while explicitly targeting an ignored or
/// blanket-ignored directory searches inside it (still pruning deeper ignored subdirectories and nested ignore rules).
/// Directories are printed with a trailing <c>/</c>. The listing stops at the requested limit and says so.
/// </summary>
public sealed class FindTool : ToolBase
{
    private const string DefaultPattern = "*";

    private const string Schema =
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Path glob: `*` matches inside one path segment, `**` across segments, `?` one character, `[...]` a class. A pattern without `/` matches a name at any depth; default `*`."},"path":{"type":"string","description":"Directory to search, relative to the workspace root or absolute (inside or outside it); default the root."},"depth":{"type":"integer","description":"Levels to descend; default 16, at most 64."},"limit":{"type":"integer","description":"Maximum entries; default 1000, at most 10000."}},"additionalProperties":false}""";

    private readonly Func<ToolOptions> options;

    public FindTool()
        : this(ToolOptions.Default)
    {
    }

    public FindTool(ToolOptions options)
        : this(Fixed(options))
    {
    }

    public FindTool(Func<ToolOptions> options)
        : base(
            "find",
            "Find files and directories by path glob below a directory, one path per line, in walk "
            + "order. Applies .gitignore and the build-output directory list below the path it is given, never to that "
            + "path itself: a path named in full is searched as-is, like `ls`. Paths are workspace-relative, and absolute for a "
            + "directory outside the workspace (reading there needs no approval). Directories end with `/`. Past the limit "
            + "it reports the total count.",
            Schema,
            ToolSideEffect.ReadOnly)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
    }

    protected override ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var bounds = options();
        var pattern = ToolJson.OptionalString(arguments, "pattern");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            pattern = DefaultPattern;
        }

        var requested = ToolJson.OptionalPath(arguments, "path");
        var depth = ToolJson.OptionalInt(
            arguments,
            "depth",
            Math.Clamp(ToolOptions.DefaultWalkDepth, 1, ToolOptions.MaxWalkDepth),
            1,
            ToolOptions.MaxWalkDepth);
        var limit = ToolJson.OptionalInt(
            arguments,
            "limit",
            Math.Clamp(bounds.FindMaxResults, 1, ToolOptions.MaxFindMaxResults),
            1,
            ToolOptions.MaxFindMaxResults);

        var matcher = GlobMatcher.Compile(pattern);
        var root = WorkspacePath.ResolveRealPath(Root(context));
        var start = WorkspacePath.ResolveReadable(root, requested);
        if (!Directory.Exists(start))
        {
            return new ValueTask<ToolResult>(new ToolResult(
                File.Exists(start) ? $"find: '{requested}' is a file, not a directory." : $"find: '{requested}' does not exist.",
                IsError: true));
        }

        var (anchor, absolute) = FileOps.ReadFrame(root, start);

        // The rules apply below the path the caller named, never to it: naming `obj` still searches it, which is what
        // `grep` and `ls` do too.
        var ignore = SearchFilter.ForSearch(anchor, start, bounds.IgnoredDirectories);
        var lines = new List<string>(Math.Min(limit, 256));
        var walked = 0;
        var omitted = 0;
        foreach (var entry in FileWalker.Walk(anchor, start, depth, ignore, ct))
        {
            walked++;
            // A link is reported as a file by the enumeration but never searched: ripgrep does not follow links either,
            // so skipping it keeps the two backends' result sets equal.
            if (entry.IsLink)
            {
                continue;
            }

            if (!matcher.IsPathMatch(entry.RelativePath))
            {
                continue;
            }

            if (lines.Count == limit)
            {
                // Past the limit entries are only counted, so the answer can say how many there are.
                omitted++;
                continue;
            }

            var shown = absolute ? entry.FullPath : entry.RelativePath;
            lines.Add(entry.IsDirectory ? shown + "/" : shown);
        }

        if (omitted > 0)
        {
            // Past the limit entries are only counted, so the answer can say how many there are and what to do next.
            lines.Add($"… (truncated: showing {limit} of {limit + omitted} entries; raise limit or narrow pattern)");
        }

        if (lines.Count == 0)
        {
            // "(empty)" alone could not tell "your glob matched nothing" from "nothing was walked at all"; the count and the
            // one likely reason separate them. Same rule the grep answer follows.
            lines.Add(walked == 0
                ? "no entries: the directory is empty or excluded by .gitignore — verify with ls"
                : $"no entry matched '{pattern}' (walked {walked} entries)");
        }

        // The full listing goes to the loop, which spills at the configured inline limit and keeps the whole thing in the
        // artifact; the entry cap above is the tool's own memory guard.
        return new ValueTask<ToolResult>(new ToolResult(string.Join('\n', lines)));
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;
}
