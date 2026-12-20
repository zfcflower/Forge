using System.Globalization;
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
/// Directories are printed with a trailing <c>/</c>. The listing stops at its UTF-8 byte budget and line ceiling and says how many entries it left out.
/// </summary>
public sealed class FindTool : ToolBase
{
    private const string DefaultPattern = "*";

    private const string Schema =
        """{"type":"object","properties":{"glob":{"type":"string","description":"Path glob (`*`, `**`, `?`, `[...]`, `{a,b}`; without `/` matches name at any depth; default `*`)."},"path":{"type":"string","description":"Directory to search (default: workspace root)."},"depth":{"type":"integer","description":"Max levels to descend (default 16, max 64).","minimum":1},"totalBytes":{"type":"integer","description":"UTF-8 byte budget (default/max: session inline budget; 2000 lines max)."},"includeIgnored":{"type":"boolean","description":"Include `.gitignore`/build-output entries (default false; `.git`/symlinks stay skipped)."}},"additionalProperties":false}""";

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
            "Find files and directories by path glob below a directory in walk order, one path per line (dirs end with `/`; use `grep` for content). "
            + "Applies `.gitignore`/build-dir exclusions below `path` (never to `path` itself; `includeIgnored: true` disables them; `.git`/symlinks always skipped). "
            + "Returns workspace-relative paths (absolute outside workspace) up to `totalBytes` and 2000 lines, reporting omitted count.",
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
        // The collection guard is a memory bound, not an argument: how many entries are shown is decided by the UTF-8 byte
        // budget below and the 2,000-line ceiling, because one entry can be three times as long as another (same rule as
        // `grep`'s totalBytes).
        var maximum = Math.Clamp(bounds.FindMaxResults, 1, ToolOptions.MaxFindMaxResults);
        var active = context.Budget is { Spills: true } loopBudget ? loopBudget : (OutputBudget?)null;
        var inlineBudget = active is { } budget
            ? Math.Max(1, budget.InlineBytes)
            : Math.Clamp(bounds.ReadMaxBytes, ToolOptions.MinAnswerBytes, ToolOptions.MaxReadMaxBytes);
        var maxLines = Math.Max(1, active?.MaxLines ?? OutputBudget.DefaultMaxLines);
        var floor = Math.Min(ToolOptions.MinAnswerBytes, inlineBudget);
        var totalBytes = ToolNumber.Bounded(
            "totalBytes",
            ToolJson.OptionalInt(arguments, "totalBytes", inlineBudget, int.MinValue, int.MaxValue),
            floor,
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
        // facts that follow them are counted into it first, so the answer stays inside the byte and line limits it promised
        // at the smallest allowed value (the loop then never has to spill a path list).
        var depthFact = depth.Note is { } depthNote ? HarnessMarkers.Fact(depthNote) : null;
        var raisedFact = totalBytes.Note is { } totalBytesNote ? HarnessMarkers.Fact(totalBytesNote) : null;
        var collected = lines.Count;
        var reservedLines = (depthFact is null ? 0 : 1) + (raisedFact is null ? 0 : 1) + 1;
        var contentLineLimit = Math.Max(0, maxLines - reservedLines);
        var fit = BoundedOutput.Fit(
            lines,
            totalBytes.Value,
            maxLines,
            TruncationReserve + FactLength(depthFact) + FactLength(raisedFact),
            reservedLines);
        var overBudget = collected - fit;
        var leaveWhole = overBudget > 0 && fit == 0;
        if (overBudget > 0 && !leaveWhole)
        {
            lines.RemoveRange(fit, overBudget);
            var lineLimited = fit >= contentLineLimit;
            var raise = lineLimited
                ? "narrow glob"
                : totalBytes.Value < inlineBudget ? "raise totalBytes or narrow glob" : "narrow glob";
            lines.Add(HarnessMarkers.FactJoin(
                "truncated",
                $"showing {fit} of {collected + omitted} entries",
                lineLimited
                    ? maxLines.ToString(CultureInfo.InvariantCulture) + " lines reached"
                    : $"totalBytes={totalBytes.Value} reached",
                raise));
        }
        else if (omitted > 0)
        {
            // Past the guard entries are only counted, so the answer can say how many there are. Raising `totalBytes` would not
            // show them - this bound is memory, not budget - so the sentence points at narrowing alone.
            lines.Add(FileOps.TruncatedEntries(leaveWhole ? collected : fit, omitted, "narrow glob"));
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
        // its own last line instead of moving to a file nobody would read back for a path list.
        if (depthFact is not null)
        {
            lines.Add(depthFact);
        }

        if (raisedFact is not null)
        {
            lines.Add(raisedFact);
        }

        var text = string.Join('\n', lines);
        return new ValueTask<ToolResult>(new ToolResult(text)
        {
            SelfBounded = !leaveWhole && !OutputText.Exceeds(text, totalBytes.Value, maxLines),
        });
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;

    /// <summary>Room kept for the truncation line itself, which is written after the entries are trimmed.</summary>
    private const int TruncationReserve = 200;

    /// <summary>What a trailing fact costs inside the UTF-8 byte budget: its own bytes plus the newline in front of it.</summary>
    private static int FactLength(string? fact) => fact is null ? 0 : OutputText.ByteCount(fact) + 1;
}