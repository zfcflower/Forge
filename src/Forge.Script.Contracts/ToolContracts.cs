// These tool contracts live in the AOT-safe Forge.Script.Contracts assembly but keep the Forge.Plugin.Sdk namespace so
// plugin sources, scripts and tests that already import it stay source-compatible.
using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Forge.Plugin.Sdk;

public enum ToolSideEffect { ReadOnly, Write, Execute }

/// <summary>Static metadata for a tool a script may call. The input schema is passed through to the script verbatim.</summary>
public sealed record ToolDeclaration(string Name, string Description, string InputSchemaJson, ToolSideEffect SideEffect);

/// <summary>
/// The argument that names what a call worked on, in the order they are looked for: the target of a copy or move, a path,
/// then what a tool without one acts on (a command, an address, a query). One rule in one place, because the main
/// program's call ledger and a script's log header both print it.
/// </summary>
public static class ToolCallSubject
{
    /// <summary>How much of a name one line carries: a header names what a call worked on, it is not a copy of the
    /// arguments. Both writers of such a line - the main program's call ledger and a script's log block header - cut here.</summary>
    public const int MaxLineChars = 120;

    /// <summary>Zero-DOM UTF-8 scan of <paramref name="argumentsUtf8"/> for the naming argument, skipping nested values
    /// and large payload fields such as <c>content</c>.</summary>
    public static string? OfUtf8(ReadOnlySpan<byte> argumentsUtf8)
    {
        if (argumentsUtf8.IsEmpty)
        {
            return null;
        }

        try
        {
            var reader = new Utf8JsonReader(argumentsUtf8);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            var bestRank = int.MaxValue;
            string? bestValue = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var rank = RankOf(ref reader);
                if (!reader.Read())
                {
                    break;
                }

                if (rank < bestRank && reader.TokenType == JsonTokenType.String)
                {
                    bestValue = reader.GetString() ?? string.Empty;
                    bestRank = rank;
                    if (bestRank == 0)
                    {
                        break;
                    }
                }
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }

            return bestValue is null ? null : OneLine(bestValue);
        }
        catch (JsonException)
        {
            return null;
        }

        static int RankOf(ref Utf8JsonReader reader)
        {
            if (reader.ValueTextEquals("to"u8))
            {
                return 0;
            }

            if (reader.ValueTextEquals("path"u8))
            {
                return 1;
            }

            if (reader.ValueTextEquals("command"u8))
            {
                return 2;
            }

            if (reader.ValueTextEquals("url"u8))
            {
                return 3;
            }

            return reader.ValueTextEquals("query"u8) ? 4 : int.MaxValue;
        }
    }

    /// <summary>The naming argument of <paramref name="argumentsJson"/> as one line (whitespace folded, cut at
    /// <see cref="MaxLineChars"/> with <c>…</c>), or null when it carries none (not an object, not a string, undecodable
    /// JSON). One line because a multi-line command would otherwise end the header early and read as the logged value.</summary>
    public static string? Of(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(argumentsJson.Length);
        if (maxBytes <= 512)
        {
            Span<byte> stack = stackalloc byte[512];
            var written = Encoding.UTF8.GetBytes(argumentsJson, stack);
            return OfUtf8(stack[..written]);
        }

        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(argumentsJson, rented);
            return OfUtf8(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Text as one bounded line: runs of whitespace (newlines included) become a single space, and anything past
    /// <see cref="MaxLineChars"/> is cut with <c>…</c>. The rule a harness-written line follows wherever it names something.</summary>
    public static string OneLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (IsAlreadyNormalized(text))
        {
            return text;
        }

        Span<char> buffer = stackalloc char[MaxLineChars + 1];
        var written = 0;
        var pendingSpace = false;
        var truncated = false;

        foreach (var ch in text.AsSpan())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (written > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                if (written == MaxLineChars)
                {
                    truncated = true;
                    break;
                }

                buffer[written++] = ' ';
                pendingSpace = false;
            }

            if (written == MaxLineChars)
            {
                truncated = true;
                break;
            }

            buffer[written++] = ch;
        }

        if (truncated)
        {
            buffer[MaxLineChars] = '…';
            written = MaxLineChars + 1;
        }

        return written == 0 ? string.Empty : new string(buffer[..written]);
    }

    private static bool IsAlreadyNormalized(string text)
    {
        if (text.Length > MaxLineChars)
        {
            return false;
        }

        var span = text.AsSpan();
        if (char.IsWhiteSpace(span[0]) || char.IsWhiteSpace(span[^1]))
        {
            return false;
        }

        var prevSpace = false;
        foreach (var ch in span)
        {
            if (ch == ' ')
            {
                if (prevSpace)
                {
                    return false;
                }

                prevSpace = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                return false;
            }
            else
            {
                prevSpace = false;
            }
        }

        return true;
    }
}
