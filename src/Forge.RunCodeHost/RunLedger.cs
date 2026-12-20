using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Plugin.Sdk;

namespace Forge.RunCodeHost;

/// <summary>
/// The inner calls of one <c>run_code</c> run, in the order they ended, kept on the control-plane side so the record
/// survives whatever happens to the worker. Appended to every result as a footer, so the model always knows which edits
/// already landed even when the script fails.
/// </summary>
public sealed class RunLedger
{
    /// <summary>Lines kept in the appended ledger; the rest are counted in the header, not listed.</summary>
    public const int MaxLines = 50;

    private readonly object gate = new();
    private readonly List<Entry> notOk = [];
    private readonly List<Entry> ok = [];
    private int total;
    private int failed;
    private int denied;
    private int refused;

    /// <summary>Takes the next number in this run, counting from 1, when the call arrives.</summary>
    public int Reserve()
    {
        lock (gate)
        {
            return ++total;
        }
    }

    /// <summary>Records one call and answers the number it was given within this run, counting from 1.</summary>
    public int Add(InnerToolCall call)
    {
        var number = Reserve();
        Record(number, call);
        return number;
    }

    /// <summary>Records a call under the number <see cref="Reserve"/> already gave it, when it ends.</summary>
    public void Record(int number, InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(number, 0);
        lock (gate)
        {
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

            var kept = call.Outcome == InnerCallOutcome.Ok ? ok : notOk;
            if (kept.Count < MaxLines)
            {
                kept.Add(new Entry(number, call));
            }
        }
    }

    /// <summary>The ledger as the footer a result carries, or null when the script made no call.</summary>
    public string? Footer()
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

        var text = new StringBuilder(64 + (listed * 64));
        text.Append(HarnessMarkers.FactJoin(
                "calls " + count.ToString(CultureInfo.InvariantCulture) + " total",
                fails != 0 ? fails.ToString(CultureInfo.InvariantCulture) + " failed" : string.Empty,
                denials != 0 ? denials.ToString(CultureInfo.InvariantCulture) + " denied" : string.Empty,
                refusals != 0 ? refusals.ToString(CultureInfo.InvariantCulture) + " refused" : string.Empty))
            .Append('\n');
        for (var index = 0; index < listed; index++)
        {
            var entry = index < listedFailures ? failures[index] : successes[index - listedFailures];
            text.Append(InnerCallText.Line(entry.Number, entry.Call)).Append('\n');
        }

        if (count > listed)
        {
            text.Append(HarnessMarkers.Fact((count - listed).ToString(CultureInfo.InvariantCulture) + " more not listed"))
                .Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }

    private readonly record struct Entry(int Number, InnerToolCall Call);
}

/// <summary>
/// How one inner call is written in a <c>[--- calls … ---]</c> ledger line (<c>#N name · outcome · subject — detail</c>).
/// </summary>
public static class InnerCallText
{
    private const int MaxSummaryChars = 120;
    private const string StatusTool = "shell";

    public static string Word(InnerCallOutcome outcome) => outcome switch
    {
        InnerCallOutcome.Ok => "ok",
        InnerCallOutcome.Failed => "failed",
        InnerCallOutcome.Denied => "denied",
        _ => "refused",
    };

    /// <summary>What a call worked on (a path, else its command, address or query); for one that did not succeed, why.</summary>
    public static string Summary(InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return call.Outcome == InnerCallOutcome.Ok
            ? FirstLine(ToolCallSubject.Of(call.ArgumentsJson) ?? string.Empty)
            : FirstLine(call.Content);
    }

    /// <summary>One ledger line: what the call was, how it ended, what it worked on, and the detail when it matters.</summary>
    public static string Line(int number, InnerToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var text = new StringBuilder(96);
        text.Append('#').Append(number.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(call.Name)
            .Append(" · ").Append(Word(call.Outcome));

        if (ToolCallSubject.Of(call.ArgumentsJson) is { Length: > 0 } subject)
        {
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
    }
}
