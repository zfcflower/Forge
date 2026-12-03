using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.HostClient;

/// <summary>
/// The inner calls of one <c>run_code</c> run, in the order they ended, kept on the main-program side so the record survives
/// whatever happens to the executor (a throw, a timeout, a killed process). Appended to every result the run returns, so the
/// model always knows which edits already landed - a script has partial effects even when it fails.
/// </summary>
internal sealed class RunLedger
{
    /// <summary>Lines kept in the appended ledger; the rest are counted, not listed.</summary>
    internal const int MaxLines = 50;

    // At most MaxLines entries are kept and every later call is only counted: a script that calls a tool in a loop can make
    // thousands of calls, and the ledger is updated once per call, so the list must not grow with the call count.
    private readonly List<InnerToolCall> calls = [];
    private int total;

    internal void Add(InnerToolCall call)
    {
        lock (calls)
        {
            total++;
            if (calls.Count < MaxLines)
            {
                calls.Add(call);
            }
        }
    }

    /// <summary><paramref name="content"/> with the ledger appended, or unchanged when the script made no call.</summary>
    internal string AppendTo(string content)
    {
        InnerToolCall[] kept;
        int count;
        lock (calls)
        {
            kept = [.. calls];
            count = total;
        }

        if (count == 0)
        {
            return content;
        }

        var text = new StringBuilder(content.Length + 64 + (kept.Length * 48));
        text.Append(content);
        if (content.Length > 0 && content[^1] != '\n')
        {
            text.Append('\n');
        }

        text.Append("[calls] ").Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (var index = 0; index < kept.Length; index++)
        {
            var call = kept[index];
            text.Append(call.Name).Append(" · ").Append(InnerCallText.Word(call.Outcome));
            var summary = InnerCallText.Summary(call);
            if (summary.Length > 0)
            {
                text.Append(" · ").Append(summary);
            }

            text.Append('\n');
        }

        if (count > kept.Length)
        {
            text.Append("... ").Append((count - kept.Length).ToString(CultureInfo.InvariantCulture)).Append(" more\n");
        }

        return text.ToString();
    }
}

/// <summary>
/// How one inner call is written in a <c>[calls]</c> ledger line (<c>name · outcome · summary</c>), shared by the ledger and
/// by the transcript's live list so the two always read the same.
/// </summary>
public static class InnerCallText
{
    private const int MaxSummaryChars = 120;

    /// <summary>The argument that says what a call worked on, in the order they are looked for: the target of a copy or move,
    /// a path, then what a tool without one acts on (a command, an address, a query).</summary>
    private static readonly string[] SubjectArguments = ["to", "path", "command", "url", "query"];

    public static string Word(InnerCallOutcome outcome) => outcome switch
    {
        InnerCallOutcome.Ok => "ok",
        InnerCallOutcome.Failed => "failed",
        InnerCallOutcome.Denied => "denied",
        _ => "refused",
    };

    /// <summary>What a successful call worked on (a path, else its command, address or query); for one that did not
    /// succeed, why. One line either way, cut at a readable length.</summary>
    public static string Summary(InnerToolCall call) =>
        FirstLine(call.Outcome != InnerCallOutcome.Ok ? call.Content : SubjectOf(call.ArgumentsJson) ?? string.Empty);

    private static string FirstLine(string text)
    {
        var trimmed = text.AsSpan().Trim();
        var end = trimmed.IndexOfAny('\r', '\n');
        var line = end < 0 ? trimmed : trimmed[..end];
        return line.Length <= MaxSummaryChars ? line.ToString() : string.Concat(line[..MaxSummaryChars], "…");
    }

    private static string? SubjectOf(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var name in SubjectArguments)
            {
                if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }
}
