using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>
/// The deliveries one user message owes, because the user pointed at another session with the <c>@</c> picker: which
/// targets still owe a delivery, and the mark the message's bubble wears once one happened. The mention token itself stays
/// in the user's message as the model's address, and the structured session mention block carries the per-message rule; no
/// extra per-turn context is added.
/// <para>
/// The mention is the user's authorization, not a dispatch: the message itself is delivered by the model through
/// <c>message_session</c> (see the app spec, "会话点名"). A successful call names its target by session id or name, and
/// this type reads the tool's answer back to mark the bubble and to say, at the turn's end, which target nothing was sent
/// to. No delivery is started here.
/// </para>
/// </summary>
internal sealed partial class MentionDelivery
{
    private readonly UserMessageViewModel row;
    private readonly List<Target> targets;

    private MentionDelivery(UserMessageViewModel row, List<Target> targets)
    {
        this.row = row;
        this.targets = targets;
    }

    /// <summary>
    /// The deliveries the <paramref name="mentions"/> owe for one outgoing message, or null when the user pointed at nothing.
    /// The model reads the structured <see cref="SessionMentionBlock"/> projected from the same pick; no extra per-turn
    /// context is added beyond that message block.
    /// </summary>
    public static MentionDelivery? Begin(IReadOnlyList<SessionMention>? mentions, UserMessageViewModel row)
    {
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

            targets.Add(new Target(mention));
        }

        return targets.Count == 0 ? null : new MentionDelivery(row, targets);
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
            !candidate.Delivered && Matches(candidate.Mention, target));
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

    /// <summary>The tool's target names a session by id or by the name the user picked; surrounding whitespace is ignored.</summary>
    private static bool Matches(SessionMention mention, string target)
    {
        var trimmed = target.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var name = mention.Name.Trim();
        return string.Equals(mention.SessionId, trimmed, StringComparison.Ordinal)
            || string.Equals(mention.SessionId, trimmed, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, trimmed, StringComparison.Ordinal)
            || string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase);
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

    private sealed record Target(SessionMention Mention, bool Delivered = false);
}
