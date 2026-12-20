using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.IO.Tools;

/// <summary>
/// <c>grep</c>: matching lines of the files below a directory (or of one file), as <c>path:line:text</c>, with
/// <c>path-line-text</c> for context lines. The managed engine is the default; when <see cref="ToolOptions.RipgrepPath"/>
/// names an existing executable the call goes through <see cref="RipgrepBackend"/> first and falls back to the managed
/// engine, with the reason, whenever ripgrep cannot be trusted. A query without a hit returns <c>no matches</c> and is
/// not an error.
/// </summary>
public sealed class GrepTool : ToolBase
{
    private const int MaxContextLines = ToolOptions.MaxGrepContextLines;

    private const string Schema =
        """{"type":"object","properties":{"pattern":{"type":"string","description":"Literal text or .NET regex (`regex: true`)."},"path":{"type":"string","description":"Directory or file to search (default: workspace root)."},"glob":{"type":"string","description":"Filter paths (`*` segment, `**` recursive, `?`, `[...]`, `{a,b}`; without `/` matches name at any depth)."},"regex":{"type":"boolean","description":"Interpret `pattern` as .NET regex (default false)."},"caseSensitive":{"type":"boolean","description":"Case-sensitive match (default true)."},"context":{"type":"integer","description":"Context lines before/after match (default 0, max 5).","maximum":5},"limit":{"type":"integer","description":"Max matching lines (default 100, max 10000).","minimum":1},"filesOnly":{"type":"boolean","description":"Return only `path: N matching line(s)` per file (default false)."},"totalBytes":{"type":"integer","description":"UTF-8 byte budget for whole answer (default/max: session inline budget; trims densest file first; 2000 lines max)."},"includeIgnored":{"type":"boolean","description":"Search `.gitignore`/build-output directories too (default false; `.git`/symlinks stay skipped)."}},"required":["pattern"],"additionalProperties":false}""";

    private readonly Func<ToolOptions> options;
    private readonly IProcessRunner? runner;

    public GrepTool()
        : this(ToolOptions.Default, null)
    {
    }

    public GrepTool(ToolOptions options, IProcessRunner? runner = null)
        : this(Fixed(options), runner)
    {
    }

    public GrepTool(Func<ToolOptions> options, IProcessRunner? runner = null)
        : base(
            "grep",
            "Search files for a literal string (default) or .NET regex (`regex: true`); returns sorted `path:line:text` (context: `path-line-text`). "
            + "Applies `.gitignore`/build-dir exclusions below `path` (never to `path` itself; `includeIgnored: true` disables them; `.git`/symlinks always skipped), skips binary/oversized files with counts. "
            + "Zero hits is not an error (reports scanned count). Shape large output with `filesOnly` or `totalBytes` (trims densest file first with omitted counts; answer stays within the budget and 2000 lines).",
            Schema,
            ToolSideEffect.ReadOnly)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
        this.runner = runner;
    }

    protected override async ValueTask<ToolResult> InvokeCoreAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken ct)
    {
        var bounds = options();
        var pattern = ToolJson.RequiredString(arguments, "pattern");
        var requested = ToolJson.OptionalPath(arguments, "path");
        var glob = NormalizeGlob(ToolJson.OptionalString(arguments, "glob"));
        var includeIgnored = ToolJson.OptionalBool(arguments, "includeIgnored", false);
        var regex = ToolJson.OptionalBool(arguments, "regex", false);
        var caseSensitive = ToolJson.OptionalBool(arguments, "caseSensitive", true);
        var (contextLines, contextNote) = ContextLines(arguments);
        // The three budgets below are clamped and reported; only a value under its floor is a malformed call. See ToolNumber
        // for why the answer cannot simply say "raise it" when it is already at the ceiling.
        var limit = ToolNumber.Capped(
            "limit",
            ToolJson.OptionalInt(
                arguments,
                "limit",
                Math.Clamp(bounds.GrepMaxResults, 1, ToolOptions.MaxGrepMaxResults),
                1,
                int.MaxValue),
            ToolOptions.MaxGrepMaxResults);
        // The answer budget of one grep is the loop's inline output budget (the same number the loop would shorten at):
        // grep pages itself and marks the result self-bounded, so a result can never be larger than the loop's own limit. A
        // configured value under the tool's floor is raised to it and reported rather than refused.
        var active = context.Budget is { Spills: true } loopBudget ? loopBudget : (OutputBudget?)null;
        var answerBudget = active is { } budget
            ? Math.Max(1, budget.InlineBytes)
            : Math.Clamp(bounds.ReadMaxBytes, ToolOptions.MinAnswerBytes, ToolOptions.MaxReadMaxBytes);
        var maxLines = Math.Max(1, active?.MaxLines ?? OutputBudget.DefaultMaxLines);
        var floor = Math.Min(ToolOptions.MinAnswerBytes, answerBudget);
        var totalBytes = ToolNumber.Bounded(
            "totalBytes",
            ToolJson.OptionalInt(arguments, "totalBytes", answerBudget, int.MinValue, int.MaxValue),
            floor,
            answerBudget);
        // Which files lose lines when the budget is reached is decided by FitBudget alone (densest file first): a second,
        // per-file knob was the same rule by hand and the two could contradict each other.
        var shaping = new Shaping(
            FilesOnly: ToolJson.OptionalBool(arguments, "filesOnly", false),
            TotalBytes: totalBytes.Value,
            MaxLines: maxLines);
        var capNotes = new List<string>(2);
        if (totalBytes.Note is { } totalBytesNote)
        {
            capNotes.Add(totalBytesNote);
        }

        if (contextNote is not null)
        {
            capNotes.Add(contextNote + " · use read for more context");
        }

        var root = WorkspacePath.ResolveRealPath(Root(context));
        var start = WorkspacePath.ResolveReadable(root, requested);
        if (!Directory.Exists(start) && !File.Exists(start))
        {
            return new ToolResult($"grep: '{requested}' does not exist.", IsError: true);
        }

        // A read is not bounded by the workspace: a start inside it reports workspace-relative paths (as before), an outside
        // start is searched under its own directory and reports absolute paths, which is the only form `read` and `edit` can
        // take back.
        var (anchor, absolute) = FileOps.ReadFrame(root, start);

        var request = new GrepRequest
        {
            Root = anchor,
            StartPath = start,
            Pattern = pattern,
            Glob = glob,
            Regex = regex,
            CaseSensitive = caseSensitive,
            ContextLines = contextLines,
            Limit = limit.Value,
            MaxFileBytes = Math.Max(1, bounds.GrepMaxFileBytes),
            Concurrency = bounds.SearchConcurrency,
            // A path the caller named is searched as it is (only its contents are pruned): both backends build the same
            // filter, so they return the same hits. `includeIgnored` drops the prune for this call; `.git` and links stay out.
            IgnoredDirectories = bounds.IgnoredDirectories,
            IncludeIgnored = includeIgnored,
        };

        GrepResult result;
        string? fallback = null;
        if (runner is not null && RipgrepBackend.IsAvailable(bounds.RipgrepPath))
        {
            var outcome = await RipgrepBackend
                .SearchAsync(request, bounds.RipgrepPath!, runner, ct)
                .ConfigureAwait(false);
            if (outcome is { Succeeded: true, Result: { } fast })
            {
                result = fast;
            }
            else
            {
                fallback = outcome.FailureReason ?? "ripgrep was not used";
                result = await GrepEngine.SearchAsync(request, ct).ConfigureAwait(false);
            }
        }
        else
        {
            result = await GrepEngine.SearchAsync(request, ct).ConfigureAwait(false);
        }

        var text = Format(result, request, fallback, capNotes, limit, absolute ? anchor : null, shaping);
        return new ToolResult(text)
        {
            SelfBounded = !OutputText.Exceeds(text, shaping.TotalBytes, shaping.MaxLines),
        };
    }

    /// <summary>
    /// Context lines to carry around each match, and the line that says a larger request was clipped. Clipping rather than
    /// refusing is the point: this is a presentation parameter — it changes how much surrounding text arrives, never what
    /// matched — so the call still produces something, and saying the value was clipped keeps the answer honest. Refusing it
    /// cost a production run six turns, one per retry.
    /// </summary>
    private static (int Lines, string? Note) ContextLines(JsonElement arguments)
    {
        var requested = ToolJson.OptionalInt(arguments, "context", 0, int.MinValue, int.MaxValue);
        var lines = ToolNumber.Capped("context", requested, MaxContextLines);
        // A negative count is a floor rather than a ceiling question and just means "no context".
        return (Math.Clamp(lines.Value, 0, MaxContextLines), lines.Note);
    }

    /// <summary>What the caller asked the answer to look like: a file list, and the total UTF-8 byte and line budgets.</summary>
    private readonly record struct Shaping(bool FilesOnly, int TotalBytes, int MaxLines);

    /// <summary>
    /// The result: one line per match, and for a query with no hit the facts that make it actionable — how many files were
    /// read, whether anything was searched at all, and whether the pattern could ever have matched as written. The hit path
    /// gains nothing from them, so they are written only when there is no hit.
    /// <para>Matches come out in path order, not in the search's own completion order: the files are read concurrently, so an
    /// answer over a hundred files arrived as a shuffle, and a model that could not see which file held what simply called
    /// grep again. Sorting costs one pass over at most <c>limit</c> lines.</para>
    /// </summary>
    private static string Format(
        GrepResult result,
        GrepRequest request,
        string? fallback,
        List<string> notes,
        ToolNumber limit,
        string? absoluteRoot,
        Shaping shaping)
    {
        var lines = new List<string>(result.Lines.Count + 4);
        var shapingNotes = new List<string>(2);

        if (result.Lines.Count == 0)
        {
            lines.Add("no matches");
            lines.Add(result.FilesScanned == 0
                ? "scanned 0 files: the path is empty or excluded by .gitignore — verify with ls"
                : $"scanned {result.FilesScanned} file(s)");
            if (!request.Regex && LooksLikeRegex(request.Pattern))
            {
                // Written as the call to make, not as a description of what happened: the reader's next act is to send this
                // exact call, and an explanation of the failure made it re-derive one (six lost turns in one session).
                lines.Add("no literal match: call again with `regex: true` for the same pattern");
            }

            if (request.CaseSensitive && HasUpper(request.Pattern))
            {
                lines.Add("`caseSensitive` is true (pass `caseSensitive: false` to ignore case)");
            }
        }

        // Every fact that follows the hits is collected first, so the hit-shaping pass counts its UTF-8 bytes and lines
        // against the answer budget instead of appending them past it.
        var afterShaping = new List<string>(4);
        if (result.Truncated)
        {
            // The count alone said how much was left out, not what to do about it: raising `limit` or narrowing with a glob is
            // the next step, and saying it costs a few bytes. A limit already at its ceiling is not something to raise,
            // so that line reports the cap instead of pointing at a value the caller already exceeded.
            var next = limit.Note is null ? "raise limit or narrow with glob" : limit.Note + " · narrow with glob";
            afterShaping.Add(HarnessMarkers.FactJoin(
                "truncated",
                result.TotalMatches is { } total
                    ? $"showing {request.Limit} of {total} matching lines"
                    : $"showing {request.Limit} of at least {request.Limit + 1} matching lines",
                next));
        }
        else if (limit.Note is { } limitNote)
        {
            afterShaping.Add(HarnessMarkers.Fact(limitNote));
        }

        foreach (var note in notes)
        {
            afterShaping.Add(HarnessMarkers.Fact(note));
        }

        if (result.FilesSkippedTooLarge > 0)
        {
            afterShaping.Add(HarnessMarkers.Fact($"{result.FilesSkippedTooLarge} file(s) skipped: larger than {request.MaxFileBytes} bytes"));
        }

        if (result.FilesSkippedBinary > 0)
        {
            afterShaping.Add(HarnessMarkers.Fact($"{result.FilesSkippedBinary} file(s) skipped: binary"));
        }

        foreach (var file in result.RegexTimeoutFiles)
        {
            afterShaping.Add(HarnessMarkers.Fact($"regex match timeout: {(absoluteRoot is null ? file : Shown(absoluteRoot, file))}"));
        }

        if (fallback is not null)
        {
            afterShaping.Add(HarnessMarkers.Fact($"ripgrep not used: {fallback}"));
        }

        var tailBytes = 0;
        foreach (var line in afterShaping)
        {
            tailBytes += LineCost(line);
        }

        var tailLines = afterShaping.Count;
        if (result.Lines.Count != 0)
        {
            if (shaping.FilesOnly)
            {
                AppendFilesOnly(lines, result, absoluteRoot, shaping, shapingNotes, tailBytes, tailLines);
            }
            else
            {
                AppendHits(lines, result, absoluteRoot, shaping, shapingNotes, tailBytes, tailLines);
            }
        }

        var hits = lines.Count;
        foreach (var note in shapingNotes)
        {
            lines.Add(HarnessMarkers.Fact(note));
        }

        lines.AddRange(afterShaping);
        return BoundedOutput.Join(
            lines,
            "Narrow with `path`, `glob` or a more specific `pattern`.",
            shaping.TotalBytes,
            lines.Count - hits,
            shaping.MaxLines);
    }

    /// <summary>
    /// The hits as they are, grouped by file so the shaping parameters act on whole files rather than on the flat list: the
    /// answer keeps the path order the engine's output already has, and a file that loses lines is the one with the most.
    /// </summary>
    private static void AppendHits(
        List<string> lines,
        GrepResult result,
        string? absoluteRoot,
        Shaping shaping,
        List<string> notes,
        int tailBytes,
        int tailLines)
    {
        var groups = new List<(string Path, List<GrepLine> Lines)>();
        foreach (var line in Ordered(result.Lines))
        {
            if (groups.Count == 0 || !string.Equals(groups[^1].Path, line.Path, StringComparison.Ordinal))
            {
                groups.Add((line.Path, []));
            }

            groups[^1].Lines.Add(line);
        }

        var rendered = new List<List<string>>(groups.Count);
        string? cutPointer = null;
        foreach (var group in groups)
        {
            rendered.Add(Render(group.Path, group.Lines, absoluteRoot, ref cutPointer));
        }

        if (cutPointer is not null)
        {
            // The count alone would leave the model with a prefix and no address to the rest of the line: the one thing a
            // minified file needs is where to continue, and `read` already takes that column.
            notes.Add(cutPointer);
            tailBytes += LineCost(HarnessMarkers.Fact(cutPointer));
            tailLines++;
        }

        var hitBytes = 0;
        var hitLines = 0;
        foreach (var file in rendered)
        {
            foreach (var line in file)
            {
                hitBytes += LineCost(line);
                hitLines++;
            }
        }

        var maxLines = shaping.MaxLines;
        if (hitBytes <= shaping.TotalBytes - tailBytes && hitLines <= maxLines - tailLines)
        {
            foreach (var file in rendered)
            {
                lines.AddRange(file);
            }

            return;
        }

        var lineBudget = Math.Max(0, maxLines - tailLines - 1);
        var noteReserve = Math.Max(
            LineCost(HarnessMarkers.Fact(TrimNote(false, hitLines, shaping.TotalBytes, maxLines))),
            LineCost(HarnessMarkers.Fact(TrimNote(true, hitLines, shaping.TotalBytes, maxLines))));
        var overBudget = new int[groups.Count];
        FitBudget(rendered, shaping.TotalBytes - tailBytes - noteReserve, lineBudget, overBudget);
        var trimmed = overBudget.Sum();
        var keptLines = hitLines - trimmed;
        foreach (var file in rendered)
        {
            lines.AddRange(file);
        }

        notes.Add(TrimNote(keptLines >= lineBudget, trimmed, shaping.TotalBytes, maxLines));
    }

    private static int LineCost(string line) => OutputText.ByteCount(line) + 1;

    private static string TrimNote(bool lineLimited, int trimmed, int budgetBytes, int maxLines) =>
        lineLimited
            ? string.Concat(
                maxLines.ToString(CultureInfo.InvariantCulture),
                " lines reached · ",
                trimmed.ToString(CultureInfo.InvariantCulture),
                " more line(s) left out · narrow with glob")
            : string.Concat(
                "totalBytes=",
                budgetBytes.ToString(CultureInfo.InvariantCulture),
                " · ",
                trimmed.ToString(CultureInfo.InvariantCulture),
                " more line(s) left out · raise totalBytes or narrow with glob");


    /// <summary>One file's lines as the model reads them: <c>path:line:text</c>, <c>path-line-text</c> for context.</summary>
    private static List<string> Render(string path, List<GrepLine> source, string? absoluteRoot, ref string? cutPointer)
    {
        var shown = absoluteRoot is null ? path : Shown(absoluteRoot, path);
        var rendered = new List<string>(source.Count);
        foreach (var line in source)
        {
            var text = line.Text;
            if (BoundedOutput.CutLine(line.Text, ToolOptions.MaxGrepLineChars) is { } cut)
            {
                // One line, cut once, with the address of the rest: a 2 MB minified bundle used to fit no line at all and the
                // answer showed nothing. The first cut is the one the pointer names; later ones are visible in the marker.
                cutPointer ??= string.Join(
                    HarnessMarkers.FactSeparator,
                    string.Concat(
                        "line ", shown, ":", line.LineNumber.ToString(CultureInfo.InvariantCulture),
                        " cut at ", cut.PrefixRunes.ToString(CultureInfo.InvariantCulture), " chars"),
                    cut.OmittedRunes.ToString(CultureInfo.InvariantCulture) + " more chars not shown",
                    Continuation.Next("read", Continuation.Arguments(
                        Continuation.Json("path", shown),
                        Continuation.Json("offset", line.LineNumber),
                        Continuation.Json("column", cut.PrefixRunes))));
                text = cut.Prefix;
            }

            var separator = line.IsMatch ? ':' : '-';
            var builder = new StringBuilder(shown.Length + text.Length + 16);
            builder.Append(shown).Append(separator).Append(line.LineNumber).Append(separator).Append(text);
            rendered.Add(builder.ToString());
        }

        return rendered;
    }

    /// <summary>
    /// Trims the answer to <paramref name="budgetBytes"/> UTF-8 bytes and <paramref name="maxLines"/> lines by taking lines
    /// from the files that have the most of them, so a dense file cannot eat the budget on its own and the files that
    /// disappear first are the ones with the most lines rather than the ones that came last. Ties take the later file: path
    /// order is what the answer reads in, and the files the caller named first keep the benefit of the doubt.
    /// </summary>
    private static void FitBudget(List<List<string>> rendered, int budgetBytes, int maxLines, int[] dropped)
    {
        long totalBytes = 0;
        var totalLines = 0;
        foreach (var file in rendered)
        {
            foreach (var line in file)
            {
                totalBytes += LineCost(line);
                totalLines++;
            }
        }

        if (totalBytes <= budgetBytes && totalLines <= maxLines)
        {
            return;
        }

        var queue = new PriorityQueue<int, (int Count, int Index)>();
        for (var index = 0; index < rendered.Count; index++)
        {
            if (rendered[index].Count > 0)
            {
                queue.Enqueue(index, (-rendered[index].Count, -index));
            }
        }

        while ((totalBytes > budgetBytes || totalLines > maxLines) && queue.TryDequeue(out var target, out _))
        {
            var file = rendered[target];
            if (file.Count == 0)
            {
                continue;
            }

            totalBytes -= LineCost(file[^1]);
            totalLines--;
            file.RemoveAt(file.Count - 1);
            dropped[target]++;
            if (file.Count > 0)
            {
                queue.Enqueue(target, (-file.Count, -target));
            }
        }
    }

    /// <summary>
    /// The file list alone: what a caller wants when the next step is "read these", and the answer that costs a few hundred
    /// bytes instead of the matching lines' text. It honours <c>totalBytes</c> and the line ceiling as well, so the list can
    /// never grow past the budget either.
    /// </summary>
    private static void AppendFilesOnly(
        List<string> lines,
        GrepResult result,
        string? absoluteRoot,
        Shaping shaping,
        List<string> notes,
        int tailBytes,
        int tailLines)
    {
        var order = new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in Ordered(result.Lines))
        {
            if (!line.IsMatch)
            {
                continue;
            }

            if (counts.TryGetValue(line.Path, out var count))
            {
                counts[line.Path] = count + 1;
            }
            else
            {
                counts[line.Path] = 1;
                order.Add(line.Path);
            }
        }

        var entries = new List<string>(order.Count);
        var totalBytes = 0;
        foreach (var path in order)
        {
            var shown = absoluteRoot is null ? path : Shown(absoluteRoot, path);
            var count = counts[path];
            var entry = $"{shown}: {count} matching line{(count == 1 ? string.Empty : "s")}";
            entries.Add(entry);
            totalBytes += LineCost(entry);
        }

        if (entries.Count == 0)
        {
            return;
        }

        var maxLines = shaping.MaxLines;
        if (totalBytes <= shaping.TotalBytes - tailBytes && entries.Count <= maxLines - tailLines)
        {
            lines.AddRange(entries);
            return;
        }

        var lineBudget = Math.Max(0, maxLines - tailLines - 1);
        var noteReserve = Math.Max(
            LineCost(HarnessMarkers.Fact(FileTrimNote(false, entries.Count, shaping.TotalBytes, maxLines))),
            LineCost(HarnessMarkers.Fact(FileTrimNote(true, entries.Count, shaping.TotalBytes, maxLines))));
        var byteLimit = shaping.TotalBytes - tailBytes - noteReserve;
        var used = 0;
        var listed = 0;
        while (listed < entries.Count && listed < lineBudget)
        {
            var cost = LineCost(entries[listed]);
            if (used + cost > byteLimit)
            {
                break;
            }

            lines.Add(entries[listed]);
            used += cost;
            listed++;
        }

        notes.Add(FileTrimNote(listed >= lineBudget, entries.Count - listed, shaping.TotalBytes, maxLines));
    }

    private static string FileTrimNote(bool lineLimited, int notListed, int budgetBytes, int maxLines) =>
        lineLimited
            ? string.Concat(
                maxLines.ToString(CultureInfo.InvariantCulture),
                " lines reached · ",
                notListed.ToString(CultureInfo.InvariantCulture),
                " more file(s) not listed · narrow with glob")
            : string.Concat(
                "totalBytes=",
                budgetBytes.ToString(CultureInfo.InvariantCulture),
                " · ",
                notListed.ToString(CultureInfo.InvariantCulture),
                " more file(s) not listed · raise totalBytes or narrow with glob");

    /// <summary>An outside search's own directory put back in front of the relative path the engine reported.</summary>
    private static string Shown(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// The matches in path order, each file's lines ascending: one call's answer becomes something that can be read from the
    /// top down rather than a shuffle of concurrently finished files.
    /// </summary>
    private static IReadOnlyList<GrepLine> Ordered(IReadOnlyList<GrepLine> found)
    {
        if (found.Count < 2)
        {
            return found;
        }

        var ordered = new GrepLine[found.Count];
        for (var index = 0; index < found.Count; index++)
        {
            ordered[index] = found[index];
        }

        Array.Sort(ordered, static (left, right) =>
        {
            var byPath = string.Compare(left.Path, right.Path, WorkspacePath.Comparison);
            return byPath != 0 ? byPath : left.LineNumber.CompareTo(right.LineNumber);
        });

        return ordered;
    }

    /// <summary>
    /// Whether the pattern carries an upper-case letter, the only case in which "nothing matched" is worth a note about the
    /// case-sensitivity switch. A lower-case pattern gains nothing from turning it off.
    /// </summary>
    private static bool HasUpper(ReadOnlySpan<char> pattern)
    {
        foreach (var character in pattern)
        {
            if (char.IsUpper(character))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the pattern carries regular-expression syntax a literal search could never honour: alternation, an escape
    /// that only a regular expression reads (an escaped letter rather than a whole path), an inline option group, or one of
    /// the unambiguous two-character forms. Deliberately conservative — a lone `.`, `*`, `+` or `[` stays literal, because
    /// those are ordinary characters in a file name.
    /// </summary>
    private static bool LooksLikeRegex(ReadOnlySpan<char> pattern)
    {
        if (pattern.IsEmpty)
        {
            return false;
        }

        if (pattern.IndexOf('|') >= 0 || pattern[0] == '^' || pattern[^1] == '$')
        {
            return true;
        }

        if (pattern.Contains("(?".AsSpan(), StringComparison.Ordinal)
            || pattern.Contains(".*".AsSpan(), StringComparison.Ordinal)
            || pattern.Contains("[^".AsSpan(), StringComparison.Ordinal))
        {
            return true;
        }

        for (var index = 0; index < pattern.Length - 1; index++)
        {
            if (pattern[index] == '\\' && pattern[index + 1] is 's' or 'S' or 'd' or 'D' or 'w' or 'W' or 'b' or 'B' or '\\')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Drops a leading separator: a glob with a separator is already anchored to the workspace root, and both backends
    /// agree only on the form without it.
    /// </summary>
    private static string? NormalizeGlob(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob))
        {
            return null;
        }

        var value = glob.Trim();
        return value.TrimStart('/') is { Length: > 0 } trimmed ? trimmed : null;
    }

    private static Func<ToolOptions> Fixed(ToolOptions options) => () => options;
}