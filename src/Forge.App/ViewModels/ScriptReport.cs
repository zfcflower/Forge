using System.Globalization;
using Forge.Abstractions;
using Forge.HostClient;

namespace Forge.App.ViewModels;

/// <summary>One tool call a script made, as its ledger line (<c>#N name · outcome · subject — detail</c>) or its live event tells it.</summary>
internal sealed record ScriptCallRow(string Name, string Outcome, string Summary)
{
    public static ScriptCallRow From(InnerToolCall call) =>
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
internal sealed record ScriptTarget(string Text, string? Path)
{
    public bool IsFile => Path is not null;

    public bool IsText => Path is null;

    public string ToolTip => Path ?? Text;

    /// <summary>A path as a link: its file name, the full path in the tooltip.</summary>
    public static ScriptTarget File(string path)
    {
        var name = System.IO.Path.GetFileName(path.TrimEnd('/', '\\'));
        return new ScriptTarget(name.Length > 0 ? name : path, path);
    }
}

/// <summary>The successful calls of one tool, merged into one row: how many, and each distinct thing they touched.</summary>
internal sealed record ScriptCallGroup(string Tool, int Count, IReadOnlyList<ScriptTarget> Targets)
{
    public string CountText => "×" + Count.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A tool result split into what the tool said and the two blocks the harness appends to it: a script's calls ledger
/// ledger (<c>#N name · outcome · subject — detail</c> lines) and the <c>[changed N files]</c> paths a command left in the working
/// tree. Parsed from the stored text, so a reopened session shows the same rows; text that does not have the exact shape stays body.
/// </summary>
internal sealed record ScriptReport(
    string Body,
    IReadOnlyList<ScriptCallRow> Calls,
    int CallsTotal,
    int CallsNotOk,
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

    /// <summary>The listed calls that did not succeed, in the order they ran; each keeps its own row with the reason.</summary>
    public IReadOnlyList<ScriptCallRow> Failed => [.. Calls.Where(static call => !call.IsOk)];

    /// <summary>
    /// The listed successful calls merged per tool, the most frequent first (ties keep the order the tools first ran in); each
    /// group lists every distinct thing its calls touched once. A summary cut short (it ends in …) is not a path to open.
    /// </summary>
    public IReadOnlyList<ScriptCallGroup> Groups =>
    [
        .. Calls.Where(static call => call.IsOk)
            .GroupBy(static call => call.Name, StringComparer.Ordinal)
            .OrderByDescending(static group => group.Count())
            .Select(static group => new ScriptCallGroup(
                group.Key,
                group.Count(),
                [
                    .. group.Select(static call => call.Summary)
                        .Where(static summary => summary.Length > 0)
                        .Distinct(StringComparer.Ordinal)
                        .Select(summary => FileTools.Contains(group.Key) && !summary.EndsWith('…')
                            ? ScriptTarget.File(summary)
                            : new ScriptTarget(summary, null)),
                ])),
    ];

    /// <summary>How many distinct files the script read (successful <c>read</c> calls among the listed ones).</summary>
    public int ReadFiles => Calls.Where(static call => call.IsOk && call.Name == "read")
        .Select(static call => call.Summary)
        .Where(static summary => summary.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .Count();

    /// <summary>How many shell commands the script ran (listed <c>shell</c> calls, whatever their outcome).</summary>
    public int Commands => Calls.Count(static call => call.Name == "shell");

    /// <summary>How many calls the ledger counted but did not list.</summary>
    public int Unlisted => CallsTotal - Calls.Count;

    /// <summary>The changed files as links, the whole path shown (they share no common tool to group under).</summary>
    public IReadOnlyList<ScriptTarget> ChangedTargets => [.. Changed.Select(static path => new ScriptTarget(path, path))];

    public static ScriptReport Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var end = lines.Length;
        while (end > 0 && lines[end - 1].Length == 0)
        {
            end--;
        }

        IReadOnlyList<string> changed = [];
        var changedTotal = 0;
        if (ChangedHeader(lines, 0, end) is { } changedAt
            && Block(lines, changedAt.Index + 1, end, ChangedPath) is { } paths)
        {
            changed = paths;
            changedTotal = changedAt.Count;
            end = Before(lines, changedAt.Index);
        }

        IReadOnlyList<ScriptCallRow> calls = [];
        var callsTotal = 0;
        var callsNotOk = 0;
        if (CallsHeader(lines, 0, end) is { } callsAt
            && Block(lines, callsAt.Index + 1, end, Call) is { } rows)
        {
            calls = rows;
            callsTotal = callsAt.Total;
            callsNotOk = callsAt.NotOk;
            end = Before(lines, callsAt.Index);
        }

        var body = string.Join('\n', lines, 0, end).TrimEnd();
        return new ScriptReport(body, calls, callsTotal, callsNotOk, changed, changedTotal);
    }

    /// <summary>The index a block ends before: its own header, with the blank lines that separate it from the block above
    /// left out - a header is written with one blank line before it, and that line is not a row of the block above.</summary>
    private static int Before(string[] lines, int headerIndex)
    {
        var end = headerIndex;
        while (end > 0 && lines[end - 1].Length == 0)
        {
            end--;
        }

        return end;
    }

    /// <summary>
    /// The calls ledger's header fact (<c>[--- calls 4 total · 1 failed · 1 denied ---]</c>): the total first, then one count per
    /// outcome that happened, which is how the ledger writes it.
    /// </summary>
    private static (int Index, int Total, int NotOk)? CallsHeader(string[] lines, int from, int to)
    {
        const string TotalWord = " total";
        for (var index = to - 1; index >= from; index--)
        {
            if (Fact(lines[index]) is not { } content || !content.StartsWith("calls ", StringComparison.Ordinal))
            {
                continue;
            }

            var rest = content.AsSpan("calls ".Length);
            var (total, afterTotal) = LeadingCount(rest);
            if (total <= 0 || afterTotal == 0 || !rest[afterTotal..].StartsWith(TotalWord, StringComparison.Ordinal))
            {
                continue;
            }

            var notOk = 0;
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
                    foreach (var part in counts[HarnessMarkers.FactSeparator.Length..].ToString()
                                 .Split(HarnessMarkers.FactSeparator, StringSplitOptions.None))
                    {
                        var (count, length) = LeadingCount(part);
                        if (length == 0 || length >= part.Length || part[length] != ' ')
                        {
                            readable = false;
                            break;
                        }

                        notOk += count;
                    }
                }
            }

            if (readable)
            {
                return (index, total, notOk);
            }
        }

        return null;
    }

    /// <summary>What a one-line fact marker holds, or null when the line is not one.</summary>
    private static string? Fact(string line)
    {
        var start = HarnessMarkers.FactStart.Length;
        var end = HarnessMarkers.FactEnd.Length;
        if (line.Length < start + end
            || !line.StartsWith(HarnessMarkers.FactStart, StringComparison.Ordinal)
            || !line.EndsWith(HarnessMarkers.FactEnd, StringComparison.Ordinal))
        {
            return null;
        }

        return line[start..^end];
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
    private static (int Index, int Count)? ChangedHeader(string[] lines, int from, int to)
    {
        for (var index = to - 1; index >= from; index--)
        {
            if (Fact(lines[index]) is not { } content || !content.StartsWith("changed ", StringComparison.Ordinal))
            {
                continue;
            }

            var rest = content.AsSpan("changed ".Length);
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
    private static string? ChangedPath(string line) =>
        line.StartsWith("- ", StringComparison.Ordinal) && line.Length > 2 ? line[2..] : null;

    /// <summary>
    /// Every line in [from, to) parsed, the last one allowed to be the fact that says how many were left out
    /// (<c>[--- 12 more not listed ---]</c>); null when any line does not fit.
    /// </summary>
    private static List<T>? Block<T>(string[] lines, int from, int to, Func<string, T?> parse)
        where T : class
    {
        var items = new List<T>(to - from);
        for (var index = from; index < to; index++)
        {
            if (index == to - 1 && Fact(lines[index]) is { } tail && tail.EndsWith(" more not listed", StringComparison.Ordinal))
            {
                return items;
            }

            if (parse(lines[index]) is not { } item)
            {
                return null;
            }

            items.Add(item);
        }

        return items.Count == 0 ? null : items;
    }

    /// <summary>One ledger line: <c>#N name · outcome · subject — detail</c>. The reason a call did not succeed is what its
    /// own row shows, so a failed or denied call reads by its detail and a successful one by what it touched.</summary>
    private static ScriptCallRow? Call(string line)
    {
        if (!line.StartsWith('#'))
        {
            return null;
        }

        var space = line.IndexOf(' ');
        if (space <= 1 || !int.TryParse(line.AsSpan(1, space - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number <= 0)
        {
            return null;
        }

        var parts = line[(space + 1)..].Split(Separator, 3);
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1] is not ("ok" or "failed" or "denied" or "refused"))
        {
            return null;
        }

        var rest = parts.Length == 3 ? parts[2] : string.Empty;
        var dash = rest.IndexOf(" — ", StringComparison.Ordinal);
        var subject = dash < 0 ? rest : rest[..dash];
        var detail = dash < 0 ? string.Empty : rest[(dash + 3)..];
        return new ScriptCallRow(
            parts[0],
            parts[1],
            parts[1] == "ok" || detail.Length == 0 ? subject : detail);
    }
}
