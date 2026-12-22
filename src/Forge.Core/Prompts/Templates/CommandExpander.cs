using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Core.Prompts.Templates;

/// <summary>
/// Turns <c>/name arguments</c> into the text that is sent, the way PI and Claude Code command files work:
/// <list type="bullet">
/// <item><c>$ARGUMENTS</c> and <c>$@</c> become the whole argument string (trimmed);</item>
/// <item><c>$N</c> and <c>${N:-default}</c> become the n-th argument (whitespace-separated, <c>"double"</c> or <c>'single'</c> quotes group), empty or the default when absent;</item>
/// <item><c>${@:N}</c> and <c>${@:N:L}</c> become the argument slice from N (1-based), optionally L arguments long;</item>
/// <item>when the body uses none of them and arguments were given, they are appended after a blank line so nothing typed is lost.</item>
/// </list>
/// Substitution is a single left-to-right pass: an argument that itself contains <c>$1</c> is not expanded again.
/// </summary>
public static class CommandExpander
{
    /// <summary>
    /// Splits a message that starts with <c>/</c> into a lower-case command name and the rest. False when the message
    /// does not start with <c>/</c> or the name is not a valid template id (so <c>/usr/bin</c> is just text).
    /// </summary>
    public static bool TryParse(string? message, out string name, out string arguments)
    {
        name = string.Empty;
        arguments = string.Empty;
        if (message is null)
        {
            return false;
        }

        var text = message.TrimStart();
        if (text.Length < 2 || text[0] != '/')
        {
            return false;
        }

        var end = 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        var candidate = text[1..end].ToLowerInvariant();
        if (!PromptTemplateIds.IsValid(candidate))
        {
            return false;
        }

        name = candidate;
        arguments = text[end..].Trim();
        return true;
    }

    public static string Expand(string body, string? arguments)
    {
        ArgumentNullException.ThrowIfNull(body);
        var args = arguments?.Trim() ?? string.Empty;
        string[]? positional = null;
        var used = false;
        var builder = new StringBuilder(body.Length + args.Length);
        var cursor = 0;
        foreach (Match match in TemplatePlaceholderPattern.Regex().Matches(body))
        {
            builder.Append(body, cursor, match.Index - cursor);
            cursor = match.Index + match.Length;
            used = true;
            if (match.Groups[1].Success)
            {
                positional ??= Split(args);
                var value = Positional(positional, match.Groups[1].Value);
                builder.Append(value.Length > 0 ? value : match.Groups[2].Value);
            }
            else if (match.Groups[3].Success)
            {
                positional ??= Split(args);
                var start = RangeStart(match.Groups[3].Value);
                var count = match.Groups[4].Success ? ParseIndex(match.Groups[4].Value, 0) : positional.Length - start;
                var end = Math.Min(positional.Length, start + Math.Max(count, 0));
                for (var index = start; index < end; index++)
                {
                    if (index > start)
                    {
                        builder.Append(' ');
                    }

                    builder.Append(positional[index]);
                }
            }
            else if (match.Groups[5].Success)
            {
                var simple = match.Groups[5].Value;
                if (simple is "ARGUMENTS" or "@")
                {
                    builder.Append(args);
                }
                else
                {
                    positional ??= Split(args);
                    builder.Append(Positional(positional, simple));
                }
            }
        }

        builder.Append(body, cursor, body.Length - cursor);
        if (!used && args.Length > 0)
        {
            var trimmed = builder.ToString().TrimEnd();
            return trimmed.Length == 0 ? args : trimmed + "\n\n" + args;
        }

        return builder.ToString();
    }

    private static int ParseIndex(string value, int fallback) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : fallback;

    private static string Positional(string[] positional, string rawNumber)
    {
        var number = ParseIndex(rawNumber, 0);
        return number >= 1 && number <= positional.Length ? positional[number - 1] : string.Empty;
    }

    private static int RangeStart(string rawNumber)
    {
        var number = ParseIndex(rawNumber, int.MaxValue);
        return Math.Max(number, 1) - 1;
    }

    /// <summary>Whitespace-separated arguments; a quoted run is one argument without its quotes.</summary>
    internal static string[] Split(string arguments)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var inToken = false;
        foreach (var c in arguments)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                inToken = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(c);
                inToken = true;
            }
        }

        if (inToken)
        {
            parts.Add(current.ToString());
        }

        return [.. parts];
    }
}
