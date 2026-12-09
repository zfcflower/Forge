using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.HostClient;

/// <summary>
/// The inner calls of one <c>run_code</c> run, in the order they ended, kept on the main-program side so the record survives
/// whatever happens to the executor (a throw, a timeout, a killed process). Appended to every result the run returns, so the
/// model always knows which edits already landed - a script has partial effects even when it fails.
/// <para>The header carries the totals of every outcome; the lines carry every call that did not succeed and, in the room
/// left, the successful ones. A failure is the line a reader needs, so it is never the number that got dropped: a script
/// that makes thousands of calls keeps its failures named and loses only successful noise.</para>
/// </summary>
internal sealed class RunLedger
{
    /// <summary>Lines kept in the appended ledger; the rest are counted in the header, not listed.</summary>
    internal const int MaxLines = 50;

    private readonly object gate = new();
    private readonly List<InnerToolCall> notOk = [];
    private readonly List<InnerToolCall> ok = [];
    private int total;
    private int failed;
    private int denied;
    private int refused;

    internal void Add(InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        lock (gate)
        {
            total++;
            switch (call.Outcome)
            {
                case InnerCallOutcome.Failed:
                    failed++;
                    break;
                case InnerCallOutcome.Denied:
                    denied++;
                    break;
                case InnerCallOutcome.Refused:
                    refused++;
                    break;
            }

            // Both lists are bounded: a script that calls a tool in a loop must not grow the record with the call count. The
            // header keeps the exact totals either way, so a call cut off the list is counted, never lost.
            var kept = call.Outcome == InnerCallOutcome.Ok ? ok : notOk;
            if (kept.Count < MaxLines)
            {
                kept.Add(call);
            }
        }
    }

    /// <summary><paramref name="content"/> with the ledger appended, or unchanged when the script made no call.</summary>
    internal string AppendTo(string content)
    {
        InnerToolCall[] failures;
        InnerToolCall[] successes;
        int count;
        int fails;
        int denials;
        int refusals;
        lock (gate)
        {
            failures = [.. notOk];
            successes = [.. ok];
            count = total;
            fails = failed;
            denials = denied;
            refusals = refused;
        }

        if (count == 0)
        {
            return content;
        }

        var listedFailures = Math.Min(failures.Length, MaxLines);
        var listedOk = Math.Min(successes.Length, MaxLines - listedFailures);
        var listed = listedFailures + listedOk;

        var text = new StringBuilder(content.Length + 96 + (listed * 48));
        text.Append(content);
        if (content.Length > 0 && content[^1] != '\n')
        {
            text.Append('\n');
        }

        text.Append("[calls] ").Append(count.ToString(CultureInfo.InvariantCulture));
        AppendCounts(text, fails, "failed", denials, "denied", refusals, "refused");
        text.Append('\n');
        for (var index = 0; index < listed; index++)
        {
            var call = index < listedFailures ? failures[index] : successes[index - listedFailures];
            text.Append(call.Name).Append(" · ").Append(InnerCallText.Word(call.Outcome));
            var summary = InnerCallText.Summary(call);
            if (summary.Length > 0)
            {
                text.Append(" · ").Append(summary);
            }

            text.Append('\n');
        }

        if (count > listed)
        {
            text.Append("... ").Append((count - listed).ToString(CultureInfo.InvariantCulture)).Append(" more\n");
        }

        return text.ToString();
    }

    /// <summary>One parenthesised tail of non-zero outcome counts, or nothing when every call succeeded.</summary>
    private static void AppendCounts(
        StringBuilder text, int failed, string failedWord, int denied, string deniedWord, int refused, string refusedWord)
    {
        if (failed == 0 && denied == 0 && refused == 0)
        {
            return;
        }

        text.Append(" (");
        var first = true;
        Append(failed, failedWord);
        Append(denied, deniedWord);
        Append(refused, refusedWord);
        text.Append(')');

        void Append(int value, string word)
        {
            if (value == 0)
            {
                return;
            }

            if (!first)
            {
                text.Append(", ");
            }

            text.Append(value.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(word);
            first = false;
        }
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
