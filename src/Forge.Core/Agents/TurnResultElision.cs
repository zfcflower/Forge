using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// The last thing that can shrink a request: the tool results of the turn in flight. Folding only ever removes finished turns,
/// so a single long turn - a hundred calls, each at the floor the turn budget leaves - has nothing left to fold and would end
/// on the provider's refusal. This moves the old results out instead: each one that is big (or carries an image) is replaced,
/// in the instance's memory only, by its first line and the call that reads the original back. The stored message is untouched,
/// so nothing is lost; no model is called and nothing is summarized, the same rule the fold follows.
/// <para>The newest results stay verbatim - they are what the model is working from - and a result that is already small stays
/// too, which makes the pass idempotent: a second run finds only notes. It rewrites the request prefix from the first note on,
/// which is why it runs only at the emergency line (or after the provider refused the request), once, and takes every eligible
/// result in one go rather than a few per request.</para>
/// </summary>
internal static class TurnResultElision
{
    /// <summary>How many of the turn's newest tool messages (one per batch) are never touched.</summary>
    public const int KeepNewestBatches = 4;

    /// <summary>A result with less text than this costs less than its own note is worth.</summary>
    public const int MinElidedChars = 4_000;

    private const int MaxHeadChars = 160;

    /// <summary>
    /// The history with the old tool results of the turn in flight (everything from <paramref name="firstInFlight"/> on) replaced
    /// by notes, or null when there was nothing to replace. Messages the store never numbered keep their text: without a seq
    /// there is no call that reads them back.
    /// </summary>
    public static List<AgentMessage>? Apply(IReadOnlyList<AgentMessage> history, int firstInFlight)
    {
        ArgumentNullException.ThrowIfNull(history);
        var kept = 0;
        var oldestKept = history.Count;
        for (var index = history.Count - 1; index >= firstInFlight && kept < KeepNewestBatches; index--)
        {
            if (history[index].Message.Role == MessageRole.Tool)
            {
                kept++;
                oldestKept = index;
            }
        }

        List<AgentMessage>? result = null;
        for (var index = Math.Max(0, firstInFlight); index < oldestKept; index++)
        {
            var held = history[index];
            if (held.Message.Role != MessageRole.Tool || held.Seq <= 0 || Elide(held) is not { } replaced)
            {
                continue;
            }

            result ??= [.. history];
            result[index] = replaced;
        }

        return result;
    }

    private static AgentMessage? Elide(AgentMessage held)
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
            content[index] = new ToolResultBlock(result.CallId, Note(text, held.Seq), result.IsError);
        }

        return content is null ? null : held with { Message = held.Message with { Content = content } };
    }

    /// <summary>The first line of the original (a read's header names its file) and the exact call that returns the whole of it.</summary>
    private static string Note(string text, long seq)
    {
        var head = FirstLine(text);
        var number = seq.ToString(CultureInfo.InvariantCulture);
        return new StringBuilder(head.Length + 160)
            .Append(head.Length == 0 ? "(no text)" : head)
            .Append("\n[result moved out of context · ")
            .Append(text.Length.ToString("N0", CultureInfo.InvariantCulture))
            .Append(" characters · read_history(from_seq=").Append(number).Append(", to_seq=").Append(number).Append(")]")
            .ToString();
    }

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
