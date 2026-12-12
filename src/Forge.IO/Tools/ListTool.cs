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
        """{"type":"object","properties":{"path":{"type":"string","description":"Directory to list: workspace-relative, absolute (inside or outside the workspace), or `~/…`; default the root."},"totalChars":{"type":"integer","description":"Character budget for the whole answer; the default and the ceiling are this session's inline answer budget, and a larger value is capped. The listing fills it and says what it left out."},"includeIgnored":{"type":"boolean","description":"Treat ignored entries as ordinary: .gitignore rules and the build-output directory list stand down, nothing is marked. At the default (false) they are still listed, and the last line names which ones the project ignores. `.git` is never entered and links are never followed, whatever this says."}},"additionalProperties":false}""";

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
            "List one directory level, sorted by path: `d <path>/` for directories, `f <path>` for files, `l <path>` for links. "
            + "Every entry on disk is listed, and the last line names the ones the project ignores. Deeper levels are `find`'s job. "
            + "Never enters .git. Returns workspace-relative paths (absolute outside the workspace; reading needs no approval). "
            + "The answer fills its character budget (`totalChars`, the session's inline budget by default) and says how many "
            + "entries it left out.",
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

        // The session's entry guard is a memory bound, not an argument: the caller shapes the answer with `totalChars`, and a
        // directory bigger than this is counted out in the last line instead of held in memory.
        var maximum = Math.Clamp(bounds.ListMaxEntries, 1, ToolOptions.MaxListMaxEntries);
        // Characters, not entries: see BoundedOutput.Fit. The cap is the session's inline budget, the same number the loop
        // would spill at, so the answer is complete by construction instead of becoming an artifact.
        var inlineBudget = Math.Clamp(bounds.ReadMaxChars, ToolOptions.MinAnswerChars, ToolOptions.MaxReadMaxChars);
        var totalChars = ToolNumber.Bounded(
            "totalChars",
            ToolJson.OptionalInt(arguments, "totalChars", inlineBudget, int.MinValue, int.MaxValue),
            ToolOptions.MinAnswerChars,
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
        // because a suffix glued to a path is harness text inside the payload (forge-io R14).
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
        var raisedFact = totalChars.Note is { } totalCharsNote ? HarnessMarkers.Fact(totalCharsNote) : null;
        var ignoredFact = ignoredNames.Count > 0 ? IgnoredFact(ignoredNames) : null;
        var collected = lines.Count;
        var fit = BoundedOutput.Fit(
            lines,
            totalChars.Value,
            TruncationReserve + FactLength(raisedFact) + FactLength(ignoredFact));
        // One entry longer than the whole budget is still named: an empty listing would say less than the one path it holds.
        fit = collected > 0 ? Math.Max(1, fit) : fit;
        var overBudget = collected - fit;
        if (overBudget > 0)
        {
            lines.RemoveRange(fit, overBudget);
            var raise = totalChars.Value < inlineBudget ? "raise totalChars or narrow path" : "narrow path";
            lines.Add(HarnessMarkers.FactJoin(
                "truncated",
                $"showing {fit} of {collected + omitted} entries",
                $"totalChars={totalChars.Value} reached",
                raise));
        }
        else if (omitted > 0)
        {
            // Same sentence find uses: what was left out, and the way to see the rest.
            lines.Add(FileOps.TruncatedEntries(maximum, omitted, "narrow path"));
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
        // its own last line.
        return new ValueTask<ToolResult>(new ToolResult(string.Join('\n', lines)));
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;

    /// <summary>Room kept for the truncation line itself, which is written after the entries are trimmed.</summary>
    private const int TruncationReserve = 200;

    /// <summary>What a trailing fact costs inside the budget: its own characters plus the newline in front of it.</summary>
    private static int FactLength(string? fact) => fact is null ? 0 : fact.Length + 1;

    /// <summary>
    /// The one line that says which listed entries the project ignores, never a suffix glued to a path: at most ten names,
    /// then a count, so a tree with two hundred ignored directories still costs one line (forge-io R14).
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
