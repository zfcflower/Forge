using System.Globalization;
using Forge.Abstractions;
using Forge.HostClient;

namespace Forge.App.ViewModels;

/// <summary>One tool call a script made, as its <c>[calls]</c> ledger line or its live event tells it.</summary>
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
/// A tool result split into what the tool said and the two blocks the harness appends to it: a script's <c>[calls]</c>
/// ledger (<c>name · outcome · summary</c> lines) and the <c>[changed]</c> files a command left in the working tree. Parsed
/// from the stored text, so a reopened session shows the same rows; text that does not have the exact shape stays body.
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
        if (Header(lines, 0, end, "[changed] ") is { } changedAt
            && Block(lines, changedAt.Index + 1, end, static line => line.Length > 0 ? line : null) is { } paths)
        {
            changed = paths;
            changedTotal = changedAt.Count;
            end = changedAt.Index;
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
            end = callsAt.Index;
        }

        var body = string.Join('\n', lines, 0, end).TrimEnd();
        return new ScriptReport(body, calls, callsTotal, callsNotOk, changed, changedTotal);
    }

    /// <summary>
    /// The <c>[calls]</c> header: the total and the non-zero outcome counts the ledger writes after it
    /// (<c>[calls] 61 (1 failed, 2 denied)</c>). Older transcripts carry the total alone, so a missing tail reads as zero
    /// rather than unreadable.
    /// </summary>
    private static (int Index, int Total, int NotOk)? CallsHeader(string[] lines, int from, int to)
    {
        const string Prefix = "[calls] ";
        for (var index = to - 1; index >= from; index--)
        {
            if (!lines[index].StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = lines[index].AsSpan(Prefix.Length);
            var digits = 0;
            while (digits < rest.Length && char.IsAsciiDigit(rest[digits]))
            {
                digits++;
            }

            if (digits == 0
                || !int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var total)
                || total <= 0)
            {
                continue;
            }

            var notOk = 0;
            var tail = rest[digits..];
            var close = tail.IndexOf(')');
            if (tail.StartsWith(" (") && close > 2)
            {
                foreach (var part in tail[2..close].ToString().Split(", "))
                {
                    var space = part.IndexOf(' ');
                    if (space > 0 && int.TryParse(part[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                    {
                        notOk += count;
                    }
                }
            }

            return (index, total, notOk);
        }

        return null;
    }

    /// <summary>The last line in [from, to) that is <paramref name="prefix"/> plus a count.</summary>
    private static (int Index, int Count)? Header(string[] lines, int from, int to, string prefix)
    {
        for (var index = to - 1; index >= from; index--)
        {
            if (lines[index].StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(lines[index].AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                && count > 0)
            {
                return (index, count);
            }
        }

        return null;
    }

    /// <summary>Every line in [from, to) parsed, the last one allowed to be <c>... N more</c>; null when any line does not fit.</summary>
    private static List<T>? Block<T>(string[] lines, int from, int to, Func<string, T?> parse)
        where T : class
    {
        var items = new List<T>(to - from);
        for (var index = from; index < to; index++)
        {
            if (index == to - 1 && lines[index].StartsWith("... ", StringComparison.Ordinal) && lines[index].EndsWith(" more", StringComparison.Ordinal))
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

    private static ScriptCallRow? Call(string line)
    {
        var parts = line.Split(Separator, 3);
        return parts.Length >= 2 && parts[0].Length > 0 && parts[1] is "ok" or "failed" or "denied" or "refused"
            ? new ScriptCallRow(parts[0], parts[1], parts.Length == 3 ? parts[2] : string.Empty)
            : null;
    }
}
