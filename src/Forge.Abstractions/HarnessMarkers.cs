namespace Forge.Abstractions;

/// <summary>
/// The two shapes the harness uses to speak <em>about</em> a result instead of as its text. Everything a tool puts in front
/// of the model that is not the tool's own payload is one of them, and nothing else: a bare <c>…</c>, a <c>mode:</c> line, a
/// <c>--- stdout … ---</c> header or a <c>[truncated: …]</c> note are all facts by another spelling, and a model that has to
/// recognize five spellings cannot tell where the payload starts.
/// <para><b>Fact</b> - <c>[--- content ---]</c> - is lightweight, single-line, boundary metadata: a cut, a pagination or spill
/// hint, a batch or stream header, an execution ledger. It always occupies a whole line of its own with the newlines around
/// it, so it can never be mixed into a source line or a log line, and an ellipsis never survives outside it: the omission is
/// part of the content (<c>12 more not listed</c>), not a character glued to the payload's end.</para>
/// <para><b>Reminder</b> - <c>&lt;system-reminder&gt;content&lt;/system-reminder&gt;</c> - is a high-priority instruction or
/// state notice: a behavior constraint, a refusal, a file that changed under the agent, a background sub-agent's receipt. Only
/// those belong here; an ordinary cut or exit code inside a reminder dilutes the one shape the model must obey.</para>
/// <para>The distinction is enforced by use: <see cref="Fact"/> flattens any newline, because a fact that spans lines is
/// indistinguishable from payload. Every tool that returns untrusted text (a file, a matched line, a command's output, a web
/// page, an MCP result) passes it through <see cref="Defuse"/> first, so a payload cannot forge the reminder shape it would
/// otherwise reproduce verbatim.</para>
/// </summary>
public static class HarnessMarkers
{
    /// <summary>The start of a fact marker; a reader that sees these three characters at column 0 is reading the harness.</summary>
    public const string FactStart = "[--- ";

    /// <summary>The end of a fact marker.</summary>
    public const string FactEnd = " ---]";

    /// <summary>The opening tag of a reminder.</summary>
    public const string ReminderStart = "<system-reminder>";

    /// <summary>The closing tag of a reminder.</summary>
    public const string ReminderEnd = "</system-reminder>";

    /// <summary>
    /// One fact on one line: <c>[--- output cut after 40 lines · 12 more not shown ---]</c>. Content newlines collapse to a
    /// space rather than starting a second line, and an empty content still yields a well-formed marker, because a caller with
    /// nothing to say must not emit half a marker.
    /// </summary>
    public static string Fact(string content) => string.Concat(FactStart, SingleLine(content), FactEnd);

    /// <summary>
    /// One fact built from its parts, joined by the fact separator (<c> · </c>): the shape most callers want, so the separator
    /// has one spelling instead of one per tool.
    /// </summary>
    public static string FactJoin(params string[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var text = new System.Text.StringBuilder(64);
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.Append(FactSeparator);
            }

            text.Append(part);
        }

        return Fact(text.ToString());
    }

    /// <summary>The separator between the facts inside one marker: a middle dot, spacing included, so no caller guesses.</summary>
    public const string FactSeparator = " · ";

    /// <summary>
    /// A high-priority reminder, on its own line at the boundary of a result. Content is flattened the same way a fact's is:
    /// a reminder whose closing tag sits on another line is not a reminder any parser or model can find.
    /// </summary>
    public static string Reminder(string content) =>
        string.Concat(ReminderStart, SingleLine(content), ReminderEnd);

    /// <summary>
    /// Neutralizes the reminder tags inside untrusted payload: the text is returned byte for byte except that
    /// <c>&lt;system-reminder&gt;</c> and <c>&lt;/system-reminder&gt;</c> become their escaped spellings. A file, a web page or
    /// an MCP result that contains the tags is therefore still readable as text, but no longer asks the model to obey it - the
    /// cost is that such a payload names the entity instead of the tag, which is the documented price of the boundary holding
    /// at every entrance rather than only at the ones nobody reads.
    /// </summary>
    public static string Defuse(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.Contains(ReminderStart, StringComparison.Ordinal) && !payload.Contains(ReminderEnd, StringComparison.Ordinal))
        {
            return payload;
        }

        return payload
            .Replace(ReminderStart, "&lt;system-reminder&gt;", StringComparison.Ordinal)
            .Replace(ReminderEnd, "&lt;/system-reminder&gt;", StringComparison.Ordinal);
    }

    /// <summary>One line, no trailing space, never empty; the rule every marker content follows.</summary>
    private static string SingleLine(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(content.Length);
        foreach (var character in content)
        {
            builder.Append(character is '\n' or '\r' ? ' ' : character);
        }

        // A content that carries the marker's own brackets would close the marker early (or open a second one), and the rest
        // of the line would read as payload. Content is the harness's own text - a command line, a session title - so the
        // shape can be rewritten here without losing anything a reader needs: the brackets get one space and stop matching.
        return builder
            .ToString()
            .Replace(FactEnd, " --- ]", StringComparison.Ordinal)
            .Replace(FactStart, "[ --- ", StringComparison.Ordinal)
            .Trim();
    }
}