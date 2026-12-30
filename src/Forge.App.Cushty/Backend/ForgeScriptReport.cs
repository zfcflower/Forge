using System.Globalization;
using Forge.Abstractions;
using Forge.RunCodeHost;

namespace Forge.App.Cushty.Backend;

/// <summary>One tool call a script made, as its ledger line (<c>#N name · outcome · subject — detail</c>) or its live event tells it.</summary>
internal sealed record ForgeScriptCallRow(string Name, string Outcome, string Summary)
{
    public static ForgeScriptCallRow From(InnerToolCall call) =>
        new(call.Name, InnerCallText.Word(call.Outcome), InnerCallText.Summary(call));

    public string Glyph => Outcome switch
    {
        "ok" => "✓",
        "failed" => "✗",
        "denied" => "⊘",
        _ => "–",
    };

    public bool IsOk => Outcome == "ok";

    public bool IsFailed => Outcome == "failed";

    public bool IsDenied => Outcome == "denied";

    /// <summary>The outcome word for a call that did not succeed (its glyph alone says "ok").</summary>
    public string OutcomeLabel => IsOk ? string.Empty : Outcome;
}

/// <summary>
/// One thing a call touched, as shown: <paramref name="Path"/> is set when it is a file the row can open (it is then shown by
/// its name and the whole path is the tooltip), null for a command, pattern or address shown as text.
/// </summary>
internal sealed record ForgeScriptTarget(string Text, string? Path)
{
    public bool IsFile => Path is not null;

    public bool IsText => Path is null;

    public string ToolTip => Path ?? Text;

    /// <summary>A path as a link: its file name, the full path in the tooltip.</summary>
    public static ForgeScriptTarget File(string path)
    {
        var name = System.IO.Path.GetFileName(path.TrimEnd('/', '\\'));
        return new ForgeScriptTarget(name.Length > 0 ? name : path, path);
    }
}

/// <summary>The successful calls of one tool, merged into one row: how many, and each distinct thing they touched.</summary>
internal sealed record ForgeScriptCallGroup(string Tool, int Count, IReadOnlyList<ForgeScriptTarget> Targets)
{
    public string CountText => "×" + Count.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A tool result split into what the tool said and the two blocks the harness appends to it: a script's calls ledger
/// ledger (<c>#N name · outcome · subject — detail</c> lines) and the <c>[changed N files]</c> paths a command left in the working
/// tree. Parsed from the stored text, so a reopened session shows the same rows; text that does not have the exact shape stays body.
/// </summary>
internal sealed record ForgeScriptReport(
    string Body,
    IReadOnlyList<ForgeScriptCallRow> Calls,
    int CallsTotal,
    IReadOnlyList<string> Changed,
    int ChangedTotal)
{
    private const string Separator = " · ";

    public bool HasBlocks => CallsTotal > 0 || ChangedTotal > 0;

    /// <summary>
    /// The tools whose summary is a file that still exists after the call (a copy or move names where it went): shown as a link.
    /// <c>delete</c> leaves nothing to open and <c>ls</c> names a directory, so theirs stay text.
    /// </summary>
    private static readonly HashSet<string> FileTools = new(StringComparer.Ordinal) { "read", "edit", "write", "copy", "move" };

    private IReadOnlyList<ForgeScriptCallRow>? failed;
    private IReadOnlyList<ForgeScriptCallGroup>? groups;
    private IReadOnlyList<ForgeScriptTarget>? changedTargets;

    /// <summary>The listed calls that did not succeed, in the order they ran; each keeps its own row with the reason.</summary>
    public IReadOnlyList<ForgeScriptCallRow> Failed => failed ??= BuildFailed();

    private IReadOnlyList<ForgeScriptCallRow> BuildFailed()
    {
        if (Calls.Count == 0)
        {
            return [];
        }

        List<ForgeScriptCallRow>? list = null;
        for (var i = 0; i < Calls.Count; i++)
        {
            var call = Calls[i];
            if (!call.IsOk)
            {
                (list ??= []).Add(call);
            }
        }

        return list is null ? [] : list;
    }

    /// <summary>
    /// The listed successful calls merged per tool, the most frequent first (ties keep the order the tools first ran in); each
    /// group lists every distinct thing its calls touched once. A summary cut short (it ends in …) is not a path to open.
    /// </summary>
    public IReadOnlyList<ForgeScriptCallGroup> Groups => groups ??= BuildGroups();

    private IReadOnlyList<ForgeScriptCallGroup> BuildGroups()
    {
        if (Calls.Count == 0)
        {
            return [];
        }

        var order = new List<string>();
        var buckets = new Dictionary<string, (int Count, List<string> Summaries, HashSet<string> Seen)>(StringComparer.Ordinal);
        for (var i = 0; i < Calls.Count; i++)
        {
            var call = Calls[i];
            if (!call.IsOk)
            {
                continue;
            }

            if (!buckets.TryGetValue(call.Name, out var bucket))
            {
                order.Add(call.Name);
                bucket = (0, [], new HashSet<string>(StringComparer.Ordinal));
            }

            bucket.Count++;
            if (call.Summary.Length > 0 && bucket.Seen.Add(call.Summary))
            {
                bucket.Summaries.Add(call.Summary);
            }

            buckets[call.Name] = bucket;
        }

        if (order.Count == 0)
        {
            return [];
        }

        var result = new ForgeScriptCallGroup[order.Count];
        for (var i = 0; i < order.Count; i++)
        {
            var tool = order[i];
            var (count, summaries, _) = buckets[tool];
            var isFileTool = FileTools.Contains(tool);
            var targets = summaries.Count == 0 ? [] : new ForgeScriptTarget[summaries.Count];
            for (var s = 0; s < summaries.Count; s++)
            {
                var summary = summaries[s];
                targets[s] = isFileTool && !summary.EndsWith('…')
                    ? ForgeScriptTarget.File(summary)
                    : new ForgeScriptTarget(summary, null);
            }

            result[i] = new ForgeScriptCallGroup(tool, count, targets);
        }

        if (result.Length > 1)
        {
            // Array.Sort isn't guaranteed stable; sort indices or keep first-seen tie-break with insertion sort (usually < 10 tools).
            for (var i = 1; i < result.Length; i++)
            {
                var key = result[i];
                var j = i - 1;
                while (j >= 0 && result[j].Count < key.Count)
                {
                    result[j + 1] = result[j];
                    j--;
                }

                result[j + 1] = key;
            }
        }

        return result;
    }

    /// <summary>How many calls the ledger counted but did not list.</summary>
    public int Unlisted => CallsTotal - Calls.Count;

    /// <summary>The changed files as links, the whole path shown (they share no common tool to group under).</summary>
    public IReadOnlyList<ForgeScriptTarget> ChangedTargets => changedTargets ??= BuildChangedTargets();

    private IReadOnlyList<ForgeScriptTarget> BuildChangedTargets()
    {
        if (Changed.Count == 0)
        {
            return [];
        }

        var result = new ForgeScriptTarget[Changed.Count];
        for (var i = 0; i < Changed.Count; i++)
        {
            var path = Changed[i];
            result[i] = new ForgeScriptTarget(path, path);
        }

        return result;
    }

    private readonly record struct LineSlice(int Start, int Length);

    public static ForgeScriptReport Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var span = text.AsSpan();
        var firstFact = span.IndexOf(HarnessMarkers.FactStart, StringComparison.Ordinal);
        if (firstFact < 0)
        {
            return new ForgeScriptReport(text.TrimEnd(), [], 0, [], 0);
        }

        // Fact headers can only appear at or after the first FactStart marker; never scan or index lines above it.
        var scanStart = firstFact == 0 ? 0 : span[..firstFact].LastIndexOf('\n') + 1;
        var tail = span[scanStart..];

        LineSlice[]? rented = null;
        Span<LineSlice> stackLines = stackalloc LineSlice[64];
        var lines = stackLines;
        var lineCount = 0;
        var pos = 0;
        while (true)
        {
            var nl = tail[pos..].IndexOf('\n');
            int lineLen;
            int nextPos;
            if (nl < 0)
            {
                lineLen = tail.Length - pos;
                nextPos = -1;
            }
            else
            {
                lineLen = nl;
                if (lineLen > 0 && tail[pos + lineLen - 1] == '\r')
                {
                    lineLen--;
                }

                nextPos = pos + nl + 1;
            }

            if (lineCount == lines.Length)
            {
                var next = System.Buffers.ArrayPool<LineSlice>.Shared.Rent(lines.Length * 2);
                lines[..lineCount].CopyTo(next);
                if (rented is not null)
                {
                    System.Buffers.ArrayPool<LineSlice>.Shared.Return(rented);
                }

                rented = next;
                lines = next;
            }

            lines[lineCount++] = new LineSlice(scanStart + pos, lineLen);
            if (nextPos < 0)
            {
                break;
            }

            pos = nextPos;
        }

        try
        {
            var activeLines = lines[..lineCount];
            var end = lineCount;
            while (end > 0 && activeLines[end - 1].Length == 0)
            {
                end--;
            }

            IReadOnlyList<string> changed = [];
            var changedTotal = 0;
            if (ChangedHeader(span, activeLines, 0, end) is { } changedAt
                && ParseChangedBlock(span, activeLines, changedAt.Index + 1, end) is { } paths)
            {
                changed = paths;
                changedTotal = changedAt.Count;
                end = Before(activeLines, changedAt.Index);
            }

            IReadOnlyList<ForgeScriptCallRow> calls = [];
            var callsTotal = 0;
            if (CallsHeader(span, activeLines, 0, end) is { } callsAt
                && ParseCallsBlock(span, activeLines, callsAt.Index + 1, end) is { } rows)
            {
                calls = rows;
                callsTotal = callsAt.Total;
                end = Before(activeLines, callsAt.Index);
            }

            var bodyEnd = end == 0 ? scanStart : activeLines[end - 1].Start + activeLines[end - 1].Length;
            var bodySpan = span[..bodyEnd].TrimEnd();
            string body;
            if (bodySpan.Length == 0)
            {
                body = string.Empty;
            }
            else if (bodySpan.IndexOf('\r') < 0)
            {
                body = bodySpan.Length == text.Length ? text : bodySpan.ToString();
            }
            else
            {
                body = bodySpan.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
            }

            return new ForgeScriptReport(body, calls, callsTotal, changed, changedTotal);
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<LineSlice>.Shared.Return(rented);
            }
        }
    }

    /// <summary>The index a block ends before: its own header, with the blank lines that separate it from the block above
    /// left out - a header is written with one blank line before it, and that line is not a row of the block above.</summary>
    private static int Before(ReadOnlySpan<LineSlice> lines, int headerIndex)
    {
        var end = headerIndex;
        while (end > 0 && lines[end - 1].Length == 0)
        {
            end--;
        }

        return end;
    }

    /// <summary>
    /// The calls ledger's header fact (<c>[--- calls 4 total · 1 failed · 1 denied ---]</c>): the total, then one count per
    /// outcome that happened. The per-outcome counts are only checked for shape - every failure already has its own row in
    /// <see cref="Failed"/> - so the sum is not carried.
    /// </summary>
    private static (int Index, int Total)? CallsHeader(ReadOnlySpan<char> source, ReadOnlySpan<LineSlice> lines, int from, int to)
    {
        const string TotalWord = " total";
        for (var index = to - 1; index >= from; index--)
        {
            var slice = lines[index];
            if (!TryFact(source.Slice(slice.Start, slice.Length), out var content)
                || !content.StartsWith("calls ", StringComparison.Ordinal))
            {
                continue;
            }

            var rest = content["calls ".Length..];
            var (total, afterTotal) = LeadingCount(rest);
            if (total <= 0 || afterTotal == 0 || !rest[afterTotal..].StartsWith(TotalWord, StringComparison.Ordinal))
            {
                continue;
            }

            var readable = true;
            var counts = rest[(afterTotal + TotalWord.Length)..];
            if (counts.Length > 0)
            {
                if (!counts.StartsWith(HarnessMarkers.FactSeparator, StringComparison.Ordinal))
                {
                    readable = false;
                }
                else
                {
                    // Every remaining part is `<count> <outcome>`; the outcome word itself says nothing the row does not.
                    var remaining = counts[HarnessMarkers.FactSeparator.Length..];
                    while (true)
                    {
                        var sep = remaining.IndexOf(HarnessMarkers.FactSeparator, StringComparison.Ordinal);
                        var part = sep < 0 ? remaining : remaining[..sep];
                        var (_, length) = LeadingCount(part);
                        if (length == 0 || length >= part.Length || part[length] != ' ')
                        {
                            readable = false;
                            break;
                        }

                        if (sep < 0)
                        {
                            break;
                        }

                        remaining = remaining[(sep + HarnessMarkers.FactSeparator.Length)..];
                    }
                }
            }

            if (readable)
            {
                return (index, total);
            }
        }

        return null;
    }

    /// <summary>What a one-line fact marker holds, or false when the line is not one.</summary>
    private static bool TryFact(ReadOnlySpan<char> line, out ReadOnlySpan<char> content)
    {
        var start = HarnessMarkers.FactStart.Length;
        var end = HarnessMarkers.FactEnd.Length;
        if (line.Length < start + end
            || !line.StartsWith(HarnessMarkers.FactStart, StringComparison.Ordinal)
            || !line.EndsWith(HarnessMarkers.FactEnd, StringComparison.Ordinal))
        {
            content = default;
            return false;
        }

        content = line[start..^end];
        return true;
    }

    /// <summary>The count at the start of <paramref name="text"/> and how many characters it took; zero when there is none.</summary>
    private static (int Value, int Length) LeadingCount(ReadOnlySpan<char> text)
    {
        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits]))
        {
            digits++;
        }

        return digits == 0 || !int.TryParse(text[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? (0, 0)
            : (value, digits);
    }

    /// <summary>The changed-files header fact (<c>[--- changed 3 files ---]</c>).</summary>
    private static (int Index, int Count)? ChangedHeader(ReadOnlySpan<char> source, ReadOnlySpan<LineSlice> lines, int from, int to)
    {
        for (var index = to - 1; index >= from; index--)
        {
            var slice = lines[index];
            if (!TryFact(source.Slice(slice.Start, slice.Length), out var content)
                || !content.StartsWith("changed ", StringComparison.Ordinal))
            {
                continue;
            }

            var rest = content["changed ".Length..];
            var (count, length) = LeadingCount(rest);
            if (count > 0 && length > 0
                && (rest[length..].SequenceEqual(" file") || rest[length..].SequenceEqual(" files")))
            {
                return (index, count);
            }
        }

        return null;
    }

    /// <summary>One path of the changed-files block (<c>- path</c>).</summary>
    private static string? ChangedPath(ReadOnlySpan<char> line) =>
        line.StartsWith("- ", StringComparison.Ordinal) && line.Length > 2 ? line[2..].ToString() : null;

    /// <summary>
    /// Every line in [from, to) parsed as a changed path, the last one allowed to be the fact that says how many were left out
    /// (<c>[--- 12 more not listed ---]</c>); null when any line does not fit.
    /// </summary>
    private static List<string>? ParseChangedBlock(ReadOnlySpan<char> source, ReadOnlySpan<LineSlice> lines, int from, int to)
    {
        var items = new List<string>(to - from);
        for (var index = from; index < to; index++)
        {
            var slice = lines[index];
            var line = source.Slice(slice.Start, slice.Length);
            if (index == to - 1 && TryFact(line, out var tail) && tail.EndsWith(" more not listed", StringComparison.Ordinal))
            {
                return items;
            }

            if (ChangedPath(line) is not { } item)
            {
                return null;
            }

            items.Add(item);
        }

        return items.Count == 0 ? null : items;
    }

    /// <summary>
    /// Every line in [from, to) parsed as a call row, the last one allowed to be the fact that says how many were left out
    /// (<c>[--- 12 more not listed ---]</c>); null when any line does not fit.
    /// </summary>
    private static List<ForgeScriptCallRow>? ParseCallsBlock(ReadOnlySpan<char> source, ReadOnlySpan<LineSlice> lines, int from, int to)
    {
        var items = new List<ForgeScriptCallRow>(to - from);
        for (var index = from; index < to; index++)
        {
            var slice = lines[index];
            var line = source.Slice(slice.Start, slice.Length);
            if (index == to - 1 && TryFact(line, out var tail) && tail.EndsWith(" more not listed", StringComparison.Ordinal))
            {
                return items;
            }

            if (Call(line) is not { } item)
            {
                return null;
            }

            items.Add(item);
        }

        return items.Count == 0 ? null : items;
    }

    /// <summary>One ledger line: <c>#N name · outcome · subject — detail</c>. The reason a call did not succeed is what its
    /// own row shows, so a failed or denied call reads by its detail and a successful one by what it touched.</summary>
    private static ForgeScriptCallRow? Call(ReadOnlySpan<char> line)
    {
        if (line.Length == 0 || line[0] != '#')
        {
            return null;
        }

        var space = line.IndexOf(' ');
        if (space <= 1 || !int.TryParse(line.Slice(1, space - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number <= 0)
        {
            return null;
        }

        var afterNumber = line[(space + 1)..];
        var sep1 = afterNumber.IndexOf(Separator, StringComparison.Ordinal);
        if (sep1 <= 0)
        {
            return null;
        }

        var nameSpan = afterNumber[..sep1];
        var afterName = afterNumber[(sep1 + Separator.Length)..];
        var sep2 = afterName.IndexOf(Separator, StringComparison.Ordinal);
        var outcomeSpan = sep2 < 0 ? afterName : afterName[..sep2];
        var outcome = outcomeSpan switch
        {
            "ok" => "ok",
            "failed" => "failed",
            "denied" => "denied",
            "refused" => "refused",
            _ => null,
        };
        if (outcome is null)
        {
            return null;
        }

        var rest = sep2 < 0 ? ReadOnlySpan<char>.Empty : afterName[(sep2 + Separator.Length)..];
        var dash = rest.IndexOf(" — ", StringComparison.Ordinal);
        var summarySpan = dash < 0
            ? rest
            : (ReferenceEquals(outcome, "ok") || dash + 3 == rest.Length ? rest[..dash] : rest[(dash + 3)..]);
        return new ForgeScriptCallRow(
            nameSpan.ToString(),
            outcome,
            summarySpan.Length == 0 ? string.Empty : summarySpan.ToString());
    }
}
