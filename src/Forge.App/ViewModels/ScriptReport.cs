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
/// A tool result split into what the tool said and the two blocks the harness appends to it: a script's <c>[calls]</c>
/// ledger (<c>name · outcome · summary</c> lines) and the <c>[changed]</c> files a command left in the working tree. Parsed
/// from the stored text, so a reopened session shows the same rows; text that does not have the exact shape stays body.
/// </summary>
internal sealed record ScriptReport(
    string Body,
    IReadOnlyList<ScriptCallRow> Calls,
    int CallsTotal,
    IReadOnlyList<string> Changed,
    int ChangedTotal)
{
    private const string Separator = " · ";

    public bool HasBlocks => CallsTotal > 0 || ChangedTotal > 0;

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
        if (Header(lines, 0, end, "[calls] ") is { } callsAt
            && Block(lines, callsAt.Index + 1, end, Call) is { } rows)
        {
            calls = rows;
            callsTotal = callsAt.Count;
            end = callsAt.Index;
        }

        var body = string.Join('\n', lines, 0, end).TrimEnd();
        return new ScriptReport(body, calls, callsTotal, changed, changedTotal);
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
