using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>What <see cref="TurnResultElision.Collapse"/> moved out of a turn so far: its seq range and how many messages.</summary>
internal readonly record struct CollapsedRange(long From, long To, int Messages);

/// <summary>
/// What shrinks the turn in flight once folding has nothing left: folding only ever removes finished turns, and a turn has no
/// request cap, so a long one keeps growing until this moves its old parts out. Two steps, each in the instance's memory only
/// - the stored messages are untouched, so nothing is lost, no model is called and nothing is summarized, the same rule the
/// fold follows:
/// <list type="number">
/// <item><see cref="Apply"/>: every old big tool result (or one with an image) becomes its first line plus the call that reads
/// it back, and every old big tool-call input (a long script, a whole file written) becomes a note naming the same call.</item>
/// <item><see cref="Collapse"/>: when that is not enough, the oldest part of the turn's exchange - its assistant and tool
/// messages - becomes one note naming the seq range that reads it back. The user's own messages (the task, a steer, an
/// interjection, a delivery) stay: they say what the work is for, and they are small.</item>
/// </list>
/// <para>The newest batches stay verbatim - they are what the model is working from: <see cref="Ladder"/> says how many, four
/// first, then fewer only when the newest four alone are still over the line. Each step rewrites the request prefix from its
/// first change on, which is why it runs only past the line (or after the provider refused the request), and takes every
/// eligible part in one go rather than a little per request. Both are idempotent on what they already moved.</para>
/// </summary>

internal static class TurnResultElision
{
    /// <summary>How many of the turn's newest tool messages (one per batch) stay verbatim while that is enough.</summary>
    public const int KeepNewestBatches = 4;

    /// <summary>
    /// The batches kept verbatim, step by step: each step is tried in full (<see cref="Apply"/>, then <see cref="Collapse"/>)
    /// before the next keeps fewer. The newest batch always stays - it holds the results the next request answers.
    /// </summary>
    public static ReadOnlySpan<int> Ladder => [KeepNewestBatches, 2, 1];

    /// <summary>A result or an input with less text than this costs less than its own note is worth.</summary>
    public const int MinElidedChars = 4_000;

    private const int MaxHeadChars = 160;

    /// <summary>
    /// The history with the old big tool results and tool-call inputs of the turn in flight (everything from
    /// <paramref name="firstInFlight"/> on, but its newest <paramref name="keep"/> batches) replaced by notes, or null when there
    /// was nothing to replace. Messages the store never numbered keep their text: without a seq there is no call that reads them
    /// back.
    /// </summary>
    public static List<AgentMessage>? Apply(IReadOnlyList<AgentMessage> history, int firstInFlight, int keep)
    {
        ArgumentNullException.ThrowIfNull(history);
        var kept = KeptFrom(history, firstInFlight, keep);
        List<AgentMessage>? result = null;
        for (var index = Math.Max(0, firstInFlight); index < kept; index++)
        {
            var held = history[index];
            if (held.Seq <= 0)
            {
                continue;
            }

            var replaced = held.Message.Role switch
            {
                MessageRole.Tool => ElideResults(held),
                MessageRole.Assistant => ElideInputs(held),
                _ => null,
            };
            if (replaced is null)
            {
                continue;
            }

            result ??= [.. history];
            result[index] = replaced.Value;
        }

        return result;
    }

    /// <summary>
    /// The history with the assistant and tool messages of the turn in flight that come before its newest <paramref name="keep"/>
    /// batches moved out,
    /// or null when there is nothing new to move (too few batches, or a message there the store never numbered). The cut ends
    /// right before the call that opened the oldest kept batch, so every call still in the request keeps its result. A turn
    /// carries one note however often it collapses: <paramref name="previous"/> is what earlier collapses of it moved, and
    /// <paramref name="range"/> answers the whole of it, which the one note names.
    /// </summary>
    public static List<AgentMessage>? Collapse(
        IReadOnlyList<AgentMessage> history, int firstInFlight, int keep, CollapsedRange? previous, out CollapsedRange range)
    {
        ArgumentNullException.ThrowIfNull(history);
        range = previous ?? default;
        var start = Math.Max(0, firstInFlight);
        var end = KeptFrom(history, firstInFlight, keep);
        var from = previous?.From ?? long.MaxValue;
        var to = previous?.To ?? 0;
        var moved = 0;
        for (var index = start; index < end; index++)
        {
            var held = history[index];
            if (held.Message.Role == MessageRole.User)
            {
                continue;
            }

            if (held.Seq <= 0)
            {
                return null;
            }

            from = Math.Min(from, held.Seq);
            to = Math.Max(to, held.Seq);
            moved++;
        }

        if (moved == 0)
        {
            return null;
        }

        range = new CollapsedRange(from, to, (previous?.Messages ?? 0) + moved);
        // The earlier note is the one unnumbered user message in the range (every message the store numbered carries a seq):
        // it gives way to the note that names the whole range.
        return Moved(
            history,
            (index, held) => index >= start && index < end
                && (held.Message.Role != MessageRole.User || (previous is not null && held.Seq <= 0)),
            range);
    }

    /// <summary>
    /// A reloaded history with what <see cref="Collapse"/> already moved out of the turn moved out again, under the same one
    /// note: the reload reads the store, which still holds every message, and without this the next request would carry the
    /// whole range back and collapse it a second time. Unchanged when none of the range is in it any more.
    /// </summary>
    public static List<AgentMessage> Restore(List<AgentMessage> history, CollapsedRange range)
    {
        ArgumentNullException.ThrowIfNull(history);
        var moves = (int _, AgentMessage held) =>
            held.Message.Role != MessageRole.User && held.Seq >= range.From && held.Seq <= range.To;
        return history.Exists(held => moves(0, held)) ? Moved(history, moves, range) : history;
    }

    /// <summary>The history without the messages <paramref name="moves"/> picks, and the one note standing where the first was.</summary>
    private static List<AgentMessage> Moved(
        IReadOnlyList<AgentMessage> history, Func<int, AgentMessage, bool> moves, CollapsedRange range)
    {
        var result = new List<AgentMessage>(history.Count);
        var noted = false;
        for (var index = 0; index < history.Count; index++)
        {
            var held = history[index];
            if (!moves(index, held))
            {
                result.Add(held);
                continue;
            }

            if (!noted)
            {
                result.Add(new AgentMessage(ChatMessage.User(CollapseNote(range.Messages, range.From, range.To)), 0));
                noted = true;
            }
        }

        return result;
    }

    /// <summary>
    /// Where the part that stays verbatim begins: the call that opened the oldest of the turn's newest <paramref name="keep"/>
    /// batches. A turn with fewer batches keeps them all, and one with none keeps everything.
    /// </summary>
    private static int KeptFrom(IReadOnlyList<AgentMessage> history, int firstInFlight, int keep)
    {
        var start = Math.Max(0, firstInFlight);
        var batches = 0;
        var from = start;
        for (var index = history.Count - 1; index >= start && batches < keep; index--)
        {
            if (history[index].Message.Role == MessageRole.Tool)
            {
                batches++;
                from = index > start && history[index - 1].Message.Role == MessageRole.Assistant ? index - 1 : index;
            }
        }

        return batches < keep ? start : from;
    }

    private static AgentMessage? ElideResults(AgentMessage held)
    {
        List<ContentBlock>? content = null;
        for (var index = 0; index < held.Message.Content.Count; index++)
        {
            if (held.Message.Content[index] is not ToolResultBlock result)
            {
                continue;
            }

            var text = result.Text;
            if (text.Length < MinElidedChars && !result.HasImages)
            {
                continue;
            }

            content ??= [.. held.Message.Content];
            content[index] = new ToolResultBlock(result.CallId, ResultNote(text, held.Seq), result.IsError);
        }

        return content is null ? null : held with { Message = held.Message with { Content = content } };
    }

    /// <summary>A call keeps its id and name - its result still answers it - and its long input becomes a JSON note.</summary>
    private static AgentMessage? ElideInputs(AgentMessage held)
    {
        List<ContentBlock>? content = null;
        for (var index = 0; index < held.Message.Content.Count; index++)
        {
            if (held.Message.Content[index] is not ToolCallBlock call || call.ArgumentsJson.Length < MinElidedChars)
            {
                continue;
            }

            content ??= [.. held.Message.Content];
            content[index] = call with
            {
                ArgumentsJson = string.Concat(
                    "{\"moved_out_of_context\":\"",
                    call.ArgumentsJson.Length.ToString("N0", CultureInfo.InvariantCulture),
                    " characters of input · ",
                    ReadBack(held.Seq, held.Seq).Replace("\"", "\\\"", StringComparison.Ordinal),
                    "\"}"),
            };
        }

        return content is null ? null : held with { Message = held.Message with { Content = content } };
    }

    /// <summary>The first line of the original (a read's header names its file) and the exact call that returns the whole of it.</summary>
    private static string ResultNote(string text, long seq)
    {
        var head = FirstLine(text);
        return new StringBuilder(head.Length + 160)
            .Append(head.Length == 0 ? "(no text)" : head)
            .Append("\n[result moved out of context · ")
            .Append(text.Length.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" characters · ").Append(ReadBack(seq, seq)).Append(']')
            .ToString();
    }

    private static string CollapseNote(int messages, long from, long to) =>
        string.Concat(
            "[earlier part of this turn moved out of context · ",
            messages.ToString(CultureInfo.InvariantCulture),
            " tool-call and result messages · ",
            ReadBack(from, to),
            "]");

    private static string ReadBack(long from, long to) =>
        string.Concat(
            "read_history {\"from_seq\":",
            from.ToString(CultureInfo.InvariantCulture),
            ",\"to_seq\":",
            to.ToString(CultureInfo.InvariantCulture),
            "}");

    private static string FirstLine(string text)
    {
        var span = text.AsSpan().TrimStart();
        var end = span.IndexOf('\n');
        if (end >= 0)
        {
            span = span[..end];
        }

        span = span.TrimEnd();
        if (span.Length > MaxHeadChars)
        {
            var cut = MaxHeadChars;
            if (char.IsHighSurrogate(span[cut - 1]))
            {
                cut--;
            }

            return string.Concat(span[..cut], "…");
        }

        return span.ToString();
    }
}
