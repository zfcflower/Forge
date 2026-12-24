using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// <c>ls</c>: one line per entry directly below a directory, <c>d path/</c> for a directory and <c>f path</c> for a file, with
/// workspace-relative paths (absolute ones for a directory outside the workspace) sorted ordinally so two runs print the same
/// listing. One level only: walking deeper is <c>find</c>'s job, so the model never has to choose between two tools that do the
/// same thing. Ignore rules deliberately hide nothing (<see cref="FileWalker"/> still refuses to enter the version control
/// directory): an explicitly listed directory shows what is on disk, and an entry the project ignores is marked. The listing
/// stops at <see cref="ToolOptions.ListMaxEntries"/> entries and says so.
/// </summary>
public sealed class ListTool : ToolBase
{
    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"Directory to list, or a file path to print `f <path>` (default: workspace root)."},"totalBytes":{"type":"integer","description":"UTF-8 byte budget (default/max: session inline budget; 2000 lines max)."},"includeIgnored":{"type":"boolean","description":"Suppress the trailing note that names ignored entries (default false; the listing itself is unchanged)."}},"additionalProperties":false}""";

    private readonly Func<ToolOptions> options;

    public ListTool()
        : this(ToolOptions.Default)
    {
    }

    public ListTool(ToolOptions options)
        : this(Fixed(options))
    {
    }

    public ListTool(Func<ToolOptions> options)
        : base(
            "ls",
            "List one directory level sorted by path: `d <path>/`, `f <path>`, `l <path>` (use `find` for deeper levels; the `.git` entry is omitted and links are listed but never followed). "
            + "Adds one trailing note naming the entries the project ignores unless `includeIgnored: true`, which only suppresses that note - the listing is the same either way. "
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
        var requested = ToolJson.OptionalPath(arguments, "path");
        var root = WorkspacePath.ResolveRealPath(Root(context));
        var start = WorkspacePath.ResolveReadable(root, requested);
        var (anchor, absolute) = FileOps.ReadFrame(root, start);
        if (File.Exists(start))
        {
            return new ValueTask<ToolResult>(new ToolResult("f " + FileOps.Display(root, start)));
        }

        if (!Directory.Exists(start))
        {
            return new ValueTask<ToolResult>(new ToolResult($"ls: '{requested}' does not exist.", IsError: true));
        }

        // The session's entry guard is a memory bound, not an argument: the caller shapes the answer with `totalBytes`, and a
        // directory bigger than this is counted out in the last line instead of held in memory.
        var maximum = Math.Clamp(bounds.ListMaxEntries, 1, ToolOptions.MaxListMaxEntries);
        // Bytes, not entries: see BoundedOutput.Fit, with the line ceiling as the other bound. The cap is the loop's
        // inline output budget, so the answer is complete by construction and never needs a spill file.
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
        // Used only to mark an entry as ignored: nothing is walked below this level, so the filter never prunes anything.
        var ignore = includeIgnored ? null : SearchFilter.ForSearch(anchor, start, bounds.IgnoredDirectories, includeIgnored: false);
        var entries = new List<(WalkEntry Entry, bool Ignored)>(64);
        var omitted = 0;
        foreach (var entry in FileWalker.Walk(anchor, start, 1, filter: null, ct))
        {
            if (entries.Count == maximum)
            {
                omitted++;
                continue;
            }

            entries.Add((entry, ignore is not null && ignore.IsIgnored(entry.RelativePath, entry.IsDirectory)));
        }

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Entry.RelativePath, right.Entry.RelativePath));

        var lines = new List<string>(entries.Count + 2);
        // An ignored entry is listed like any other line: the note that it is ignored rides one fact line at the end,
        // because a suffix glued to a path is harness text inside the payload.
        var ignoredNames = new List<string>(2);
        foreach (var (entry, ignored) in entries)
        {
            var shown = absolute ? entry.FullPath : entry.RelativePath;
            var line = entry switch
            {
                { IsLink: true } => "l " + shown,
                { IsDirectory: true } => "d " + shown + "/",
                _ => "f " + shown,
            };
            lines.Add(line);
            if (ignored)
            {
                ignoredNames.Add(entry.IsDirectory ? shown + "/" : shown);
            }
        }

        // The budget decides how many of the sorted entries are named; the rest are counted in the last line. Every line that
        // follows the entries is counted into that budget first: the tool promises the loop never has to spill a path list,
        // and a note appended past the budget would break that promise at the smallest allowed budget.
        var raisedFact = totalBytes.Note is { } totalBytesNote ? HarnessMarkers.Fact(totalBytesNote) : null;
        var ignoredFact = ignoredNames.Count > 0 ? IgnoredFact(ignoredNames) : null;
        var collected = lines.Count;
        var reservedLines = (raisedFact is null ? 0 : 1) + (ignoredFact is null ? 0 : 1) + 1;
        var contentLineLimit = Math.Max(0, maxLines - reservedLines);
        var fit = BoundedOutput.Fit(
            lines,
            totalBytes.Value,
            maxLines,
            TruncationReserve + FactLength(raisedFact) + FactLength(ignoredFact),
            reservedLines);
        var overBudget = collected - fit;
        var leaveWhole = overBudget > 0 && fit == 0;
        if (overBudget > 0 && !leaveWhole)
        {
            lines.RemoveRange(fit, overBudget);
            var lineLimited = fit >= contentLineLimit;
            var raise = lineLimited
                ? "narrow path"
                : totalBytes.Value < inlineBudget ? "raise totalBytes or narrow path" : "narrow path";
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
            // Same sentence find uses: what was left out, and the way to see the rest.
            lines.Add(FileOps.TruncatedEntries(leaveWhole ? collected : fit, omitted, "narrow path"));
        }

        if (lines.Count == 0)
        {
            lines.Add("(empty)");
        }

        if (raisedFact is not null)
        {
            lines.Add(raisedFact);
        }

        if (ignoredFact is not null)
        {
            lines.Add(ignoredFact);
        }

        // The answer is built to fit the inline budget, so the loop does not spill a path list: what did not fit is stated in
        // its own last line. A path too large for even one entry (or notes larger than the budget) is left to the loop.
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

    /// <summary>
    /// The one line that says which listed entries the project ignores, never a suffix glued to a path: at most ten names,
    /// then a count, so a tree with two hundred ignored directories still costs one line.
    /// </summary>
    private static string IgnoredFact(List<string> names)
    {
        const int shown = 10;
        var text = new StringBuilder(64);
        text.Append(names.Count).Append(names.Count == 1 ? " ignored entry" : " ignored entries").Append(": ");
        for (var index = 0; index < names.Count && index < shown; index++)
        {
            if (index > 0)
            {
                text.Append(", ");
            }

            text.Append(names[index]);
        }

        if (names.Count > shown)
        {
            text.Append(", ").Append(names.Count - shown).Append(" more not listed");
        }

        return HarnessMarkers.Fact(text.ToString());
    }
}
