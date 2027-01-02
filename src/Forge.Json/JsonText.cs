using System.Text;

namespace Forge.Json;

/// <summary>
/// The text-level JSON work Odinson does not do: comments and trailing commas in configuration files, and a depth bound.
/// </summary>
public static class JsonText
{
    /// <summary>Drops <c>//</c> and <c>/* */</c> comments and commas that stand before a closing brace or bracket.</summary>
    public static string Clean(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var text = new StringBuilder(json.Length);
        var index = 0;
        while (index < json.Length)
        {
            var current = json[index];
            if (current == '"')
            {
                var end = SkipString(json, index);
                text.Append(json, index, end - index);
                index = end;
                continue;
            }

            if (current == '/' && index + 1 < json.Length && json[index + 1] is '/' or '*')
            {
                index = json[index + 1] == '/' ? SkipLineComment(json, index) : SkipBlockComment(json, index);
                continue;
            }

            if (current == ',' && IsTrailing(json, index + 1))
            {
                index++;
                continue;
            }

            text.Append(current);
            index++;
        }

        return text.ToString();
    }

    /// <summary>The same for UTF-8 bytes; a byte order mark is dropped.</summary>
    public static string Clean(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            utf8 = utf8[3..];
        }

        return Clean(Encoding.UTF8.GetString(utf8));
    }

    /// <summary>Whether the document nests no deeper than <paramref name="maxDepth"/>.</summary>
    public static bool IsWithinDepth(string json, int maxDepth)
    {
        ArgumentNullException.ThrowIfNull(json);
        var depth = 0;
        var index = 0;
        while (index < json.Length)
        {
            var current = json[index];
            if (current == '"')
            {
                index = SkipString(json, index);
                continue;
            }

            if (current is '{' or '[')
            {
                depth++;
                if (depth > maxDepth)
                {
                    return false;
                }
            }
            else if (current is '}' or ']')
            {
                depth--;
            }

            index++;
        }

        return true;
    }

    // Starts at the opening quote and answers the place after the closing one.
    private static int SkipString(string json, int index)
    {
        index++;
        while (index < json.Length)
        {
            var current = json[index];
            index++;
            if (current == '\\' && index < json.Length)
            {
                index++;
                continue;
            }

            if (current == '"')
            {
                return index;
            }
        }

        return index;
    }

    private static int SkipLineComment(string json, int index)
    {
        index += 2;
        while (index < json.Length && json[index] != '\n')
        {
            index++;
        }

        return index;
    }

    private static int SkipBlockComment(string json, int index)
    {
        index += 2;
        while (index + 1 < json.Length && !(json[index] == '*' && json[index + 1] == '/'))
        {
            index++;
        }

        return Math.Min(json.Length, index + 2);
    }

    // A comma belongs to the value before it unless only white space stands between it and the end of the container.
    private static bool IsTrailing(string json, int index)
    {
        while (index < json.Length && char.IsWhiteSpace(json[index]))
        {
            index++;
        }

        return index < json.Length && json[index] is '}' or ']';
    }
}
