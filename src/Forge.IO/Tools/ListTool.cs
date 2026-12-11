using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// <c>ls</c>: one line per entry below a directory, <c>d path/</c> for a directory and <c>f path</c> for a file, with
/// workspace-relative paths (absolute ones for a directory outside the workspace) sorted ordinally so two runs print the same
/// listing. Ignore rules deliberately do not
/// apply: an explicitly listed directory shows what is on disk (<see cref="FileWalker"/> still refuses to enter the
/// version control directory). The listing stops at <see cref="ToolOptions.ListMaxEntries"/> entries and says so.
/// </summary>
public sealed class ListTool : ToolBase
{
    private const int DefaultDepth = 1;
    private const int MaxDepth = 5;

    /// <summary>
    /// How many entries one call names before it stops and says how many are left. Deep listings are the tool most likely to
    /// bury the answer a model actually reads: at 200 the listing usually fits inline, and the last line says exactly how to
    /// see the rest instead of handing back a thousand paths that have to be spilled and read back.
    /// </summary>
    private const int DefaultLimit = 200;

    private const string Schema =
        """{"type":"object","properties":{"path":{"type":"string","description":"Directory to list: workspace-relative, absolute (inside or outside the workspace), or `~/…`; default the root."},"depth":{"type":"integer","description":"Levels to descend: 1 lists the direct children; default 1, at most 5 (a larger value is capped, and the answer says so).","minimum":1},"limit":{"type":"integer","description":"Hard ceiling on entries to name; default and maximum the session's listing cap. How many are actually named is decided by `total_chars`; use a small limit only for a short list.","minimum":1},"total_chars":{"type":"integer","description":"Character budget for the whole answer; the default and the ceiling are this session's inline answer budget, and a larger value is capped. The listing fills it and says what it left out.","minimum":1000},"include_ignored":{"type":"boolean","description":"Also descend into what the project ignores: .gitignore rules and the build-output directory list stand down for this call. `.git` is never entered and links are never followed, whatever this says; default false. An ignored entry is still listed (marked `(ignored)`) — this only decides whether its contents are walked."}},"additionalProperties":false}""";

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
            "List a directory, sorted by path: `d <path>/` for directories, `f <path>` for files, `l <path>` for links. "
            + "Every entry on disk is listed, and one the project ignores says `(ignored)`; with depth above 1 such a directory is "
            + "not entered unless include_ignored is set, so a deep listing does not walk into build output. Never enters .git. "
            + "Returns workspace-relative paths (absolute outside the workspace; reading needs no approval). The answer fills its "
            + "character budget (`total_chars`, the session's inline budget by default) and says how many entries it left out; "
            + "`limit` is only a hard ceiling.",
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
        // A depth above the ceiling is clamped, not refused: the answer cannot tell how deep the tree goes, so the ceiling
        // itself is the fact the last line reports (see ToolNumber).
        var depth = ToolNumber.Capped(
            "depth",
            ToolJson.OptionalInt(arguments, "depth", DefaultDepth, 1, int.MaxValue),
            MaxDepth);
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

        // The session's listing cap is the ceiling, never a floor: a call may ask for fewer entries, and a larger value is
        // clamped with the sentence that says what actually ran.
        var ceiling = Math.Clamp(bounds.ListMaxEntries, 1, ToolOptions.MaxListMaxEntries);
        var limit = ToolNumber.Capped(
            "limit",
            ToolJson.OptionalInt(arguments, "limit", DefaultLimit, 1, int.MaxValue),
            ceiling);
        var maximum = limit.Value;
        // Characters, not entries: see BoundedOutput.Fit. The cap is the session's inline budget, the same number the loop
        // would spill at, so the answer is complete by construction instead of becoming an artifact.
        var inlineBudget = Math.Clamp(bounds.ReadMaxChars, 1_000, ToolOptions.MaxReadMaxChars);
        var totalChars = ToolNumber.Capped(
            "total_chars",
            ToolJson.OptionalInt(arguments, "total_chars", inlineBudget, 1_000, int.MaxValue),
            inlineBudget);
        var includeIgnored = ToolJson.OptionalBool(arguments, "include_ignored", false);
        // What a deeper walk must not enter. Null with include_ignored: nothing stands in the way of a listing then.
        var ignore = includeIgnored ? null : SearchFilter.ForSearch(anchor, start, bounds.IgnoredDirectories, includeIgnored: false);
        var entries = new List<(WalkEntry Entry, bool Ignored)>(64);
        var omitted = 0;

        void Add(WalkEntry entry)
        {
            if (entries.Count == maximum)
            {
                omitted++;
                return;
            }

            entries.Add((entry, ignore is not null && ignore.IsIgnored(entry.RelativePath, entry.IsDirectory)));
        }

        // Every level is listed as it is on disk - an ignored entry is part of "what is here", and says so - and only the walk
        // *below* an ignored directory stands down. Passing the filter to the walker instead would hide ignored files on level
        // two and deeper, which is more than "do not descend": the listing would claim they are not there.
        void WalkLevel(string directory, int levelsLeft)
        {
            if (levelsLeft <= 0)
            {
                return;
            }

            foreach (var entry in FileWalker.Walk(anchor, directory, 1, filter: null, ct))
            {
                Add(entry);
                if (levelsLeft > 1
                    && entry is { IsDirectory: true, IsLink: false }
                    && (ignore is null || !ignore.IsIgnored(entry.RelativePath, isDirectory: true)))
                {
                    WalkLevel(entry.FullPath, levelsLeft - 1);
                }
            }
        }

        WalkLevel(start, depth.Value);

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Entry.RelativePath, right.Entry.RelativePath));

        var lines = new List<string>(entries.Count + 2);
        foreach (var (entry, ignored) in entries)
        {
            var shown = absolute ? entry.FullPath : entry.RelativePath;
            var line = entry switch
            {
                { IsLink: true } => "l " + shown,
                { IsDirectory: true } => "d " + shown + "/",
                _ => "f " + shown,
            };
            lines.Add(ignored ? line + " (ignored)" : line);
        }

        // The budget decides how many of the sorted entries are named; the rest are counted in the last line.
        var collected = lines.Count;
        var fit = BoundedOutput.Fit(lines, totalChars.Value, 200);
        // One entry longer than the whole budget is still named: an empty listing would say less than the one path it holds.
        fit = collected > 0 ? Math.Max(1, fit) : fit;
        var overBudget = collected - fit;
        if (overBudget > 0)
        {
            lines.RemoveRange(fit, overBudget);
            var raise = totalChars.Value < inlineBudget ? "raise total_chars or narrow path" : "narrow path";
            lines.Add($"… (truncated: showing {fit} of {collected + omitted} entries; "
                + $"total_chars={totalChars.Value} reached — {raise})");
        }
        else if (omitted > 0)
        {
            // Same sentence find uses: what was left out, and the two ways to see it.
            lines.Add(FileOps.TruncatedEntries(maximum, omitted, ceiling, "narrow path"));
        }

        if (lines.Count == 0)
        {
            lines.Add("(empty)");
        }

        if (limit.Note is { } limitNote)
        {
            // The clamp is a fact about this call, so it is printed even when the listing happened to fit.
            lines.Add(limitNote);
        }

        if (depth.Note is { } depthNote)
        {
            lines.Add(depthNote);
        }

        if (totalChars.Note is { } totalCharsNote)
        {
            lines.Add(totalCharsNote);
        }

        // The answer is built to fit the inline budget, so the loop does not spill a path list: what did not fit is stated in
        // its own last line.
        return new ValueTask<ToolResult>(new ToolResult(string.Join('\n', lines)));
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;
}
