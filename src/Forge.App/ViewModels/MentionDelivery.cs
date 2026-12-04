using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>
/// The deliveries one user message owes, because the user pointed at another session with the <c>@</c> picker: what the
/// model is told for the turn, which targets still owe a delivery, and the mark the message's bubble wears once one happened.
/// <para>
/// The mention is the user's authorization, not a dispatch: the message itself is delivered by the model through
/// <c>message_session</c> (see the app spec, "会话点名"). This type carries the turn's instruction - the verbatim text per
/// target as the requirement rather than as the wire text, so the sender writes the task itself - and reads the tool's answer
/// back to mark the bubble and to say, at the
/// turn's end, which target nothing was sent to. No delivery is started here.
/// </para>
/// </summary>
internal sealed partial class MentionDelivery
{
    /// <summary>How long a target's body may be in the instruction: a whole reply is fine, a pasted log is cut with a marker.</summary>
    private const int BodyLimit = 6_000;

    private readonly UserMessageViewModel row;
    private readonly List<Target> targets;

    private MentionDelivery(UserMessageViewModel row, List<Target> targets, string note)
    {
        this.row = row;
        this.targets = targets;
        Note = note;
    }

    /// <summary>The instruction added to this turn's requests only (never stored): null when nothing was pointed at.</summary>
    public string? Note { get; }

    /// <summary>
    /// The deliveries <paramref name="mentions"/> owe for one outgoing message, or null when the user pointed at nothing.
    /// Each target's body is the message with that target's own <c>@name</c> token dropped - the token addresses the message,
    /// it is not part of what the target should read.
    /// </summary>
    public static MentionDelivery? Begin(IReadOnlyList<SessionMention>? mentions, string text, UserMessageViewModel row)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(row);
        if (mentions is not { Count: > 0 })
        {
            return null;
        }

        var targets = new List<Target>(mentions.Count);
        foreach (var mention in mentions)
        {
            if (targets.Exists(target => string.Equals(target.Mention.SessionId, mention.SessionId, StringComparison.Ordinal)))
            {
                continue;
            }

            targets.Add(new Target(mention, Body(text, mention.Token)));
        }

        return targets.Count == 0 ? null : new MentionDelivery(row, targets, Instruction(targets));
    }

    /// <summary>
    /// One finished tool call: a successful <c>message_session</c> to a target this message pointed at marks the bubble with
    /// the dispatch number its receipt will carry. An error result dispatched nothing and is left to the model to report.
    /// </summary>
    public void Delivered(ToolCall call, ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsError || !string.Equals(call.Name, "message_session", StringComparison.Ordinal))
        {
            return;
        }

        var (target, _) = Arguments(call.ArgumentsJson);
        if (target.Length == 0 || Dispatch().Match(result.Content) is not { Success: true } match)
        {
            return;
        }

        var pending = targets.FindIndex(candidate =>
            !candidate.Delivered
            && (string.Equals(candidate.Mention.Name, target, StringComparison.Ordinal)
                || string.Equals(candidate.Mention.Name, target, StringComparison.OrdinalIgnoreCase)));
        if (pending < 0)
        {
            return;
        }

        targets[pending] = targets[pending] with { Delivered = true };
        row.SetDeliveryMark(SessionStrings.MentionDelivered(
            targets[pending].Mention.Name,
            long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// The transcript line for a delivery call: the tool's own verb (delivered or queued), the target, the dispatch number and
    /// the first line of what was sent. The tool's answer names only the number, and the row is where the user matches that
    /// number to what went out; null when the call was not a delivery or the answer carried no number.
    /// </summary>
    public static string? ToolLine(string argumentsJson, string resultContent)
    {
        ArgumentNullException.ThrowIfNull(argumentsJson);
        ArgumentNullException.ThrowIfNull(resultContent);
        var (target, message) = Arguments(argumentsJson);
        if (target.Length == 0 || Dispatch().Match(resultContent) is not { Success: true } match)
        {
            return null;
        }

        return SessionStrings.MentionsRow(
            target,
            long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            Digest(message));
    }

    /// <summary>The message's first line, cut to what fits a row; the whole text is in the expanded body.</summary>
    private static string Digest(string message)
    {
        // One line, whatever the message had: the row shows a single line, the expanded body holds the whole text.
        var line = message.Replace((char)13, ' ').Replace((char)10, ' ').Trim();
        return line.Length <= 60 ? line : line[..60] + "…";
    }

    /// <summary>The targets this turn delivered nothing to, by the name the user sees; empty when every one was sent.</summary>
    public IReadOnlyList<string> Undelivered()
    {
        List<string>? missing = null;
        foreach (var target in targets)
        {
            if (!target.Delivered)
            {
                (missing ??= []).Add(target.Mention.Name);
            }
        }

        return missing is null ? [] : missing;
    }

    /// <summary>The message without the token that named <paramref name="target"/>; one token, first occurrence.</summary>
    private static string Body(string text, string token)
    {
        var at = token.Length == 0 ? -1 : text.IndexOf(token, StringComparison.Ordinal);
        var body = at < 0 ? text : text.Remove(at, token.Length);
        body = body.Trim();
        return body.Length <= BodyLimit ? body : body[..BodyLimit] + "\n[truncated]";
    }

    /// <summary>
    /// What the model reads for this turn: who was pointed at, that the authorization is in place, the exact body to send and
    /// what to do afterwards. One block per target, so a message pointing at two sessions delivers to both.
    /// </summary>
    private static string Instruction(List<Target> targets)
    {
        var note = new StringBuilder();
        note.AppendLine(
            "The user's message points at another session with the @ picker. Before you answer, deliver to every session listed "
            + "below with `message_session`.");
        foreach (var target in targets)
        {
            note.AppendLine();
            note.AppendLine($"- target: \"{target.Mention.Name}\"");
            note.AppendLine("  what the user said, as the requirement (not the text to send, and without the @ token):");
            note.AppendLine("  <<<");
            foreach (var line in target.Body.Split('\n'))
            {
                note.AppendLine("  " + line);
            }

            note.AppendLine("  >>>");
            note.AppendLine("  message: write the task yourself - say what that session should do, in your own words, with as much detail as it needs to start.");
            note.AppendLine("  Keep for yourself whatever the user asked *you* to do (review, check, report back): that part is not that session's task.");
        }

        note.AppendLine();
        note.Append(
            "Every call answers with a dispatch number (\"delivered #7\"); the receipt that follows opens with the same number. "
            + "Then say one short line with the number and status of each delivery and stop - the target sessions answer, not you. "
            + "Call it once per target: a second identical call in the same turn is answered from the first one and would be a duplicate.");
        return note.ToString();
    }

    /// <summary>The call's own target and message, read the way the tool reads them.</summary>
    private static (string Target, string Message) Arguments(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (string.Empty, string.Empty);
            }

            return (Text("target"), Text("message"));

            string Text(string name) =>
                document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
        }
        catch (JsonException)
        {
            return (string.Empty, string.Empty);
        }
    }

    /// <summary>The dispatch number the tool's own answer carries; the receipt is built from the same one.</summary>
    [GeneratedRegex(@"#(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex Dispatch();

    private sealed record Target(SessionMention Mention, string Body, bool Delivered = false);
}
