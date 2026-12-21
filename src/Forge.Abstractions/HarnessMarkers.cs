namespace Forge.Abstractions;

/// <summary>
/// The shapes the harness uses to speak <em>about</em> a result instead of as its text. Everything a tool puts in front
/// of the model that is not the tool's own payload is one of them, and nothing else: a bare <c>…</c>, a <c>mode:</c> line, a
/// <c>--- stdout … ---</c> header or a <c>[truncated: …]</c> note are all facts by another spelling, and a model that has to
/// recognize five spellings cannot tell where the payload starts.
/// <para><b>Fact</b> - <c>[--- content ---]</c> - is lightweight, single-line, boundary metadata: a cut, a pagination or spill
/// hint, a batch or stream header, an execution ledger. It always occupies a whole line of its own with the newlines around
/// it, so it can never be mixed into a source line or a log line, and an ellipsis never survives outside it: the omission is
/// part of the content (<c>12 more not listed</c>), not a character glued to the payload's end.</para>
/// <para><b>Reminder</b> - <c>&lt;system-reminder&gt;content&lt;/system-reminder&gt;</c> - is a high-priority instruction or
/// state notice: a behavior constraint, a refusal, a file that changed under the agent. Only those belong here; an ordinary
/// cut or exit code inside a reminder dilutes the one shape the model must obey.</para>
/// <para><b>Background result</b> - <c>&lt;background-result ...&gt;body&lt;/background-result&gt;</c> - wraps the outcome
/// of work that settled after its call returned (a shell command, a script, a sub-agent), with its kind, id and state in
/// the opening tag and the result itself as the body.</para>
/// <para><b>System update</b> - <c>&lt;system-update&gt;...&lt;/system-update&gt;</c> - wraps a chronological harness
/// update only on a wire that cannot carry a native system message; its content is XML-escaped so it cannot close the
/// wrapper. A system update on a native route travels as a system-role message and reads as the same instruction.</para>
/// <para>The distinction is enforced by use: <see cref="Fact"/> flattens any newline, because a fact that spans lines is
/// indistinguishable from payload. Every tool that returns untrusted text (a file, a matched line, a command's output, a web
/// page, an MCP result) passes it through <see cref="Defuse"/> first, so a payload cannot forge a reminder, background-result
/// or system-update shape it would otherwise reproduce verbatim.</para>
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

    /// <summary>The opening tag of a chronological system update lowered to wrapped user text.</summary>
    public const string SystemUpdateStart = "<system-update>";

    /// <summary>The closing tag of a chronological system update lowered to wrapped user text.</summary>
    public const string SystemUpdateEnd = "</system-update>";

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
    /// Wraps one chronological system update as user-visible text for a wire that cannot carry a native system message.
    /// The content is XML-escaped (<c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>) so an update can neither close the wrapper nor
    /// smuggle another marker inside it.
    /// </summary>
    public static string SystemUpdate(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.AsSpan().IndexOfAny('&', '<', '>') < 0)
        {
            return string.Create(
                SystemUpdateStart.Length + content.Length + SystemUpdateEnd.Length + 2,
                content,
                static (destination, text) =>
                {
                    var position = 0;
                    SystemUpdateStart.AsSpan().CopyTo(destination);
                    position += SystemUpdateStart.Length;
                    destination[position++] = '\n';
                    text.AsSpan().CopyTo(destination[position..]);
                    position += text.Length;
                    destination[position++] = '\n';
                    SystemUpdateEnd.AsSpan().CopyTo(destination[position..]);
                });
        }

        var builder = new System.Text.StringBuilder(content.Length + SystemUpdateStart.Length + SystemUpdateEnd.Length + 8);
        builder.Append(SystemUpdateStart).Append('\n');
        foreach (var character in content)
        {
            switch (character)
            {
                case '&':
                    builder.Append("&amp;");
                    break;
                case '<':
                    builder.Append("&lt;");
                    break;
                case '>':
                    builder.Append("&gt;");
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        builder.Append('\n').Append(SystemUpdateEnd);
        return builder.ToString();
    }

    /// <summary>
    /// Neutralizes the harness tags inside untrusted payload: the text is returned byte for byte except that opening or
    /// closing <c>&lt;system-reminder&gt;</c>, <c>&lt;background-result&gt;</c> and <c>&lt;system-update&gt;</c> tags -
    /// case-insensitively and with any attributes, e.g. <c>&lt;SYSTEM-REMINDER x="1"&gt;</c> - become escaped spellings
    /// with both angle brackets escaped. A file, a web page, a report or an MCP result that contains the tags is therefore
    /// still readable as text, but no longer asks the model to obey it or forges a background receipt or system update - the
    /// cost is that such a payload names the entity instead of the tag, which is the documented price of the boundary
    /// holding at every entrance rather than only at the ones nobody reads.
    /// </summary>
    public static string Defuse(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        System.Text.StringBuilder? builder = null;
        var copied = 0;
        var index = 0;
        while (index < payload.Length)
        {
            var open = payload.IndexOf('<', index);
            if (open < 0)
            {
                break;
            }

            if (!TryMatchHarnessTag(payload, open, out var end))
            {
                index = open + 1;
                continue;
            }

            builder ??= new System.Text.StringBuilder(payload.Length + 32);
            if (open > copied)
            {
                builder.Append(payload, copied, open - copied);
            }

            builder.Append("&lt;");
            for (var position = open + 1; position < end - 1; position++)
            {
                var character = payload[position];
                if (character == '<')
                {
                    builder.Append("&lt;");
                }
                else if (character == '>')
                {
                    builder.Append("&gt;");
                }
                else
                {
                    builder.Append(character);
                }
            }

            builder.Append("&gt;");
            copied = end;
            index = end;
        }

        if (builder is null)
        {
            return payload;
        }

        if (copied < payload.Length)
        {
            builder.Append(payload, copied, payload.Length - copied);
        }

        return builder.ToString();
    }

    private static readonly string[] DefusedTagNames = ["system-reminder", "background-result", "system-update"];

    private static bool TryMatchHarnessTag(string payload, int open, out int end)
    {
        end = 0;
        var start = open + 1;
        if (start < payload.Length && payload[start] == '/')
        {
            start++;
        }

        if (start >= payload.Length || (payload[start] | 0x20) is not ('s' or 'b'))
        {
            return false;
        }

        foreach (var tag in DefusedTagNames)
        {
            if (start + tag.Length > payload.Length
                || string.Compare(payload, start, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) != 0)
            {
                continue;
            }

            var after = start + tag.Length;
            if (after < payload.Length && payload[after] is not ('>' or '/' or ' ' or '\t' or '\r' or '\n'))
            {
                continue;
            }

            var close = payload.IndexOf('>', after);
            if (close >= 0)
            {
                end = close + 1;
                return true;
            }
        }

        return false;
    }

    /// <summary>One line, no trailing space, never empty; the rule every marker content follows.</summary>
    private static string SingleLine(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return string.Empty;
        }

        var span = content.AsSpan();
        var hasNewline = span.IndexOfAny('\r', '\n') >= 0;
        var hasFactMarkers = span.Contains(FactEnd, StringComparison.Ordinal)
                             || span.Contains(FactStart, StringComparison.Ordinal);
        if (!hasNewline && !hasFactMarkers)
        {
            var trimmed = span.Trim();
            return trimmed.Length == span.Length ? content : trimmed.ToString();
        }

        var text = content;
        if (hasNewline)
        {
            text = string.Create(content.Length, content, static (destination, source) =>
            {
                for (var index = 0; index < source.Length; index++)
                {
                    var character = source[index];
                    destination[index] = character is '\n' or '\r' ? ' ' : character;
                }
            });
        }

        // A content that carries the marker's own brackets would close the marker early (or open a second one), and the rest
        // of the line would read as payload. Content is the harness's own text - a command line, a session title - so the
        // shape can be rewritten here without losing anything a reader needs: the brackets get one space and stop matching.
        return text
            .Replace(FactEnd, " --- ]", StringComparison.Ordinal)
            .Replace(FactStart, "[ --- ", StringComparison.Ordinal)
            .Trim();
    }
}