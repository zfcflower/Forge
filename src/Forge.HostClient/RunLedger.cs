using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Plugin.Sdk;

namespace Forge.HostClient;

/// <summary>
/// The inner calls of one <c>run_code</c> run, in the order they ended, kept on the main-program side so the record survives
/// whatever happens to the executor (a throw, a timeout, a killed process). Appended to every result the run returns as a
/// footer, so the model always knows which edits already landed - a script has partial effects even when it fails.
/// <para>The header carries the totals of every outcome and names the calls that did not succeed; the lines carry every call
/// that did not succeed and, in the room left, the successful ones. A failure is the line a reader needs, so it is never the
/// line that got dropped: a script that makes thousands of calls keeps its failures named and loses only successful noise.</para>
/// <para>Numbers are assigned here, once per call, and travel back to the executor in the call's result, so a script's log
/// header and this ledger name the same call by the same number.</para>
/// </summary>
internal sealed class RunLedger
{
    /// <summary>Lines kept in the appended ledger; the rest are counted in the header, not listed.</summary>
    internal const int MaxLines = 50;

    /// <summary>Numbers named in the header before it stops listing them; the counts stay exact.</summary>
    internal const int MaxHeaderNumbers = 12;

    private readonly object gate = new();
    private readonly List<Entry> notOk = [];
    private readonly List<Entry> ok = [];
    private int total;
    private int failed;
    private int denied;
    private int refused;

    /// <summary>Records one call and answers the number it was given within this run, counting from 1.</summary>
    internal int Add(InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        lock (gate)
        {
            var number = ++total;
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
                kept.Add(new Entry(number, call));
            }

            return number;
        }
    }

    /// <summary>The ledger as the footer a result carries, or null when the script made no call.</summary>
    internal string? Footer()
    {
        Entry[] failures;
        Entry[] successes;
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
            return null;
        }

        var listedFailures = Math.Min(failures.Length, MaxLines);
        var listedOk = Math.Min(successes.Length, MaxLines - listedFailures);
        var listed = listedFailures + listedOk;

        var text = new StringBuilder(48 + (listed * 64));
        text.Append("[calls ").Append(count.ToString(CultureInfo.InvariantCulture)).Append(" total");
        AppendCount(text, fails, "failed");
        AppendCount(text, denials, "denied");
        AppendCount(text, refusals, "refused");
        AppendNumbers(text, failures);
        text.Append("]\n");
        for (var index = 0; index < listed; index++)
        {
            var entry = index < listedFailures ? failures[index] : successes[index - listedFailures];
            text.Append(InnerCallText.Line(entry.Number, entry.Call)).Append('\n');
        }

        if (count > listed)
        {
            text.Append("… ").Append((count - listed).ToString(CultureInfo.InvariantCulture)).Append(" more\n");
        }

        return text.ToString().TrimEnd('\n');
    }

    /// <summary>One non-zero outcome count, or nothing when it did not happen; see <see cref="InnerCallText.Word"/>.</summary>
    private static void AppendCount(StringBuilder text, int value, string word)
    {
        if (value != 0)
        {
            text.Append(", ").Append(value.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(word);
        }
    }

    /// <summary>The numbers of the calls that did not succeed, bounded; the counts above stay exact either way.</summary>
    private static void AppendNumbers(StringBuilder text, Entry[] failures)
    {
        if (failures.Length == 0)
        {
            return;
        }

        text.Append(" (");
        for (var index = 0; index < failures.Length && index < MaxHeaderNumbers; index++)
        {
            if (index > 0)
            {
                text.Append(", ");
            }

            text.Append('#').Append(failures[index].Number.ToString(CultureInfo.InvariantCulture));
        }

        if (failures.Length > MaxHeaderNumbers)
        {
            text.Append(", …");
        }

        text.Append(')');
    }

    private readonly record struct Entry(int Number, InnerToolCall Call);
}

/// <summary>
/// How one inner call is written in a <c>[calls]</c> ledger line (<c>#N name · outcome · subject — detail</c>), shared by the
/// ledger and by the transcript's live list so the two always read the same.
/// </summary>
public static class InnerCallText
{
    private const int MaxSummaryChars = 120;
    /// <summary>The tool's own status that is worth a line even when the call succeeded: <c>shell</c> answers with its exit
    /// code and duration first, which is the result of the call a reader checks a build or a test run for.</summary>
    private const string StatusTool = "shell";

    public static string Word(InnerCallOutcome outcome) => outcome switch
    {
        InnerCallOutcome.Ok => "ok",
        InnerCallOutcome.Failed => "failed",
        InnerCallOutcome.Denied => "denied",
        _ => "refused",
    };

    /// <summary>What a call worked on (a path, else its command, address or query); for one that did not succeed, why. One
    /// line either way, cut at a readable length - the transcript's live list shows one row per call and has no number.</summary>
    public static string Summary(InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return call.Outcome == InnerCallOutcome.Ok
            ? FirstLine(ToolCallSubject.Of(call.ArgumentsJson) ?? string.Empty)
            : FirstLine(call.Content);
    }

    /// <summary>One ledger line: what the call was, how it ended, what it worked on, and — for one that did not succeed, or
    /// one whose own status matters — why. One line, cut at a readable length.</summary>
    public static string Line(int number, InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var text = new StringBuilder(96);
        text.Append('#').Append(number.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(call.Name)
            .Append(" · ").Append(Word(call.Outcome));

        if (ToolCallSubject.Of(call.ArgumentsJson) is { Length: > 0 } subject)
        {
            // Already one bounded line: ToolCallSubject folds whitespace and cuts, so the ledger and a script's block header
            // print the same name at the same length.
            text.Append(" · ").Append(subject);
        }

        var detail = call.Outcome != InnerCallOutcome.Ok || string.Equals(call.Name, StatusTool, StringComparison.Ordinal)
            ? FirstLine(call.Content)
            : string.Empty;
        if (detail.Length > 0)
        {
            text.Append(" — ").Append(detail);
        }

        return text.ToString();
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.AsSpan().Trim();
        var end = trimmed.IndexOfAny('\r', '\n');
        var line = end < 0 ? trimmed : trimmed[..end];
        return line.Length <= MaxSummaryChars ? line.ToString() : string.Concat(line[..MaxSummaryChars], "…");
    }}
