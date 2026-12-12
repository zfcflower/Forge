using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// <c>find</c>: every entry below a directory whose path (workspace-relative, or absolute for a directory outside the workspace)
/// matches a glob, in walk order (the search is not sorted, so it never buffers a whole tree). A glob may carry
/// <c>{a,b}</c> alternation and <c>**</c> across segments (<see cref="GlobSet"/>, the same engine <c>grep</c> and the path
/// arguments of <c>copy</c>/<c>move</c>/<c>delete</c> compile). Ignore rules apply through <see cref="SearchFilter.ForSearch"/> below
/// the path the caller named, while explicitly targeting an ignored or blanket-ignored directory searches inside it (still
/// pruning deeper ignored subdirectories and nested ignore rules); <c>includeIgnored</c> drops the rules for the call.
/// Directories are printed with a trailing <c>/</c>. The listing stops at its character budget and says how many entries it left out.
/// </summary>
public sealed class FindTool : ToolBase
{
    private const string DefaultPattern = "*";

    private const string Schema =
        """{"type":"object","properties":{"glob":{"type":"string","description":"Path glob, matched against the path relative to the workspace root (or to the searched directory when `path` lies outside it): `*` matches inside one path segment, `**` across segments, `?` one character, `[...]` a class, `{a,b}` either alternative. A pattern without `/` matches a name at any depth; default `*`."},"path":{"type":"string","description":"Directory to search: workspace-relative, absolute (inside or outside the workspace), or `~/…`; default the root."},"depth":{"type":"integer","description":"Levels to descend; default 16, at most 64 (a larger value is capped, and the answer says so).","minimum":1},"totalChars":{"type":"integer","description":"Character budget for the whole answer; the default and the ceiling are this session's inline answer budget, and a larger value is capped. The listing fills it and says what it left out."},"includeIgnored":{"type":"boolean","description":"Also search what the project ignores: .gitignore rules and the build-output directory list stand down for this call. `.git` is never entered and links are never followed, whatever this says; default false."}},"additionalProperties":false}""";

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
            + "(not a content search; use `grep` for text) "
            + "order. Applies .gitignore and the build-output directory list below the path it is given, never to that "
            + "path itself: a path named in full is searched as-is, like `ls`; `includeIgnored` searches those ignored "
            + "directories too. Paths are workspace-relative, and absolute for a "
            + "directory outside the workspace (reading there needs no approval). Directories end with `/`. The answer fills "
            + "its character budget (`totalChars`, the session's inline budget by default) and says how many entries it left out.",
            Schema,
            ToolSideEffect.ReadOnly)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
    }

    protected override ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, ToolContext context, CancellationToken ct)
    {
        var bounds = options();
        var pattern = ToolJson.OptionalString(arguments, "glob");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            pattern = DefaultPattern;
        }

        var requested = ToolJson.OptionalPath(arguments, "path");
        // Both bounds are budgets: a request above them is clamped and reported, because the answer cannot tell whether the
        // tree was deeper or the walk wider than what came back (see ToolNumber).
        var depth = ToolNumber.Capped(
            "depth",
            ToolJson.OptionalInt(
                arguments,
                "depth",
                Math.Clamp(ToolOptions.DefaultWalkDepth, 1, ToolOptions.MaxWalkDepth),
                1,
                int.MaxValue),
            ToolOptions.MaxWalkDepth);
        // The collection guard is a memory bound, not an argument: how many entries are shown is decided by the character
        // budget below, because one entry can be three times as long as another (same rule as `grep`'s totalChars).
        var maximum = Math.Clamp(bounds.FindMaxResults, 1, ToolOptions.MaxFindMaxResults);
        var inlineBudget = Math.Clamp(bounds.ReadMaxChars, ToolOptions.MinAnswerChars, ToolOptions.MaxReadMaxChars);
        var totalChars = ToolNumber.Bounded(
            "totalChars",
            ToolJson.OptionalInt(arguments, "totalChars", inlineBudget, int.MinValue, int.MaxValue),
            ToolOptions.MinAnswerChars,
            inlineBudget);

        var includeIgnored = ToolJson.OptionalBool(arguments, "includeIgnored", false);

        var matcher = GlobSet.Compile(pattern, dotNames: true);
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
        // `grep` and `ls` do too. `includeIgnored` drops both rules for this call; `.git` and links stay out either way.
        var ignore = SearchFilter.ForSearch(anchor, start, bounds.IgnoredDirectories, includeIgnored);
        var lines = new List<string>(Math.Min(maximum, 256));
        var walked = 0;
        var omitted = 0;
        foreach (var entry in FileWalker.Walk(anchor, start, depth.Value, ignore, ct))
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

            if (lines.Count == maximum)
            {
                // Past the guard entries are only counted, so the answer can say how many there are.
                omitted++;
                continue;
            }

            var shown = absolute ? entry.FullPath : entry.RelativePath;
            lines.Add(entry.IsDirectory ? shown + "/" : shown);
        }

        // The budget decides how many of the collected entries are shown; the rest are counted, never silently dropped. The
        // facts that follow them are counted into it first, so the answer stays inside the budget it promised at the smallest
        // allowed value (the loop then never has to spill a path list).
        var depthFact = depth.Note is { } depthNote ? HarnessMarkers.Fact(depthNote) : null;
        var raisedFact = totalChars.Note is { } totalCharsNote ? HarnessMarkers.Fact(totalCharsNote) : null;
        var collected = lines.Count;
        var fit = BoundedOutput.Fit(
            lines,
            totalChars.Value,
            TruncationReserve + FactLength(depthFact) + FactLength(raisedFact));
        // A single path longer than the whole budget must still be named: an empty answer with a "showing 0" note tells the
        // caller nothing, and one oversized line is exactly what the loop's spill handles.
        fit = collected > 0 ? Math.Max(1, fit) : fit;
        var overBudget = collected - fit;
        if (overBudget > 0)
        {
            lines.RemoveRange(fit, overBudget);
        }

        if (overBudget > 0)
        {
            var raise = totalChars.Value < inlineBudget ? "raise totalChars or narrow glob" : "narrow glob";
            lines.Add(HarnessMarkers.FactJoin(
                "truncated",
                $"showing {fit} of {collected + omitted} entries",
                $"totalChars={totalChars.Value} reached",
                raise));
        }
        else if (omitted > 0)
        {
            // Past the guard entries are only counted, so the answer can say how many there are. Raising `totalChars` would not
            // show them - this bound is memory, not budget - so the sentence points at narrowing alone.
            lines.Add(FileOps.TruncatedEntries(maximum, omitted, "narrow glob"));
        }

        if (lines.Count == 0)
        {
            // "(empty)" alone could not tell "your glob matched nothing" from "nothing was walked at all"; the count and the
            // one likely reason separate them. Same rule the grep answer follows.
            lines.Add(walked == 0
                ? "no entries: the directory is empty or excluded by .gitignore — verify with ls"
                : $"no entry matched '{pattern}' (walked {walked} entries)");
        }

        // The answer is built to fit the inline budget, so the loop does not have to spill it: what did not fit is stated in
        // its own last line instead of moving to an artifact nobody would read back for a path list.
        if (depthFact is not null)
        {
            lines.Add(depthFact);
        }

        if (raisedFact is not null)
        {
            lines.Add(raisedFact);
        }

        return new ValueTask<ToolResult>(new ToolResult(string.Join('\n', lines)));
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;

    /// <summary>Room kept for the truncation line itself, which is written after the entries are trimmed.</summary>
    private const int TruncationReserve = 200;

    /// <summary>What a trailing fact costs inside the budget: its own characters plus the newline in front of it.</summary>
    private static int FactLength(string? fact) => fact is null ? 0 : fact.Length + 1;
}