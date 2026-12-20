using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Scripting.Tools;
using HarnessMarkers = Forge.Abstractions.HarnessMarkers;
using OutputText = Forge.Abstractions.OutputText;

namespace Forge.Scripting;

/// <summary>Captured <c>Log(...)</c> output of one script run, bounded to <c>limit</c> UTF-8 bytes.</summary>
internal sealed class ScriptLog(int limit)
{
    private readonly StringBuilder buffer = new();
    private readonly Lock gate = new();
    private int bytes;
    private bool truncated;

    /// <summary>Appends one block. Blocks are separated by a blank line: each one starts with its own header, and the reader
    /// must see where the block begins instead of only where the previous body stopped.</summary>
    private const string Gap = "\n\n";

    private const int GapBytes = 2;

    public void Write(object? value)
    {
        var line = value?.ToString() ?? "null";
        lock (gate)
        {
            if (bytes >= limit)
            {
                truncated = true;
                return;
            }

            var room = limit - bytes;
            var lineBytes = OutputText.ByteCount(line);
            if (lineBytes + GapBytes > room)
            {
                var keptLength = OutputText.PrefixWithinBytes(line.AsSpan(), room, out var keptBytes);
                buffer.Append(line, 0, keptLength);
                bytes += keptBytes;
                truncated = true;
                return;
            }

            buffer.Append(line).Append(Gap);
            bytes += lineBytes + GapBytes;
        }
    }

    public string Snapshot()
    {
        lock (gate)
        {
            var len = buffer.Length;
            if (len == 0)
            {
                return string.Empty;
            }

            while (len > 0 && buffer[len - 1] == '\n')
            {
                len--;
            }

            return truncated
                ? buffer.ToString(0, len) + "\n" + HarnessMarkers.Fact(
                    "log truncated at " + limit.ToString(CultureInfo.InvariantCulture) + " bytes")
                : buffer.ToString(0, len);
        }
    }
}

/// <summary>Turns a script's return value into the text the model sees, and describes script exceptions compactly.</summary>
internal static class ScriptOutput
{
    /// <summary>The file name the compiled entry point maps its source lines to, so a stack frame names the script.</summary>
    internal const string SourcePath = "script.csx";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    /// <summary>
    /// How many items one log block shows. A sequence is what a script logs most often and what it can least afford to have
    /// read in full by accident: the serializer behind <see cref="Format"/> has no item limit of its own, it stops only when
    /// the sequence ends, so an unbounded iterator (or a four-million-row projection) would be enumerated and materialized
    /// before the log's UTF-8 byte bound ever runs. The answer is still formatted whole - it is the run's result - while a
    /// log is evidence, and evidence names the slice it shows.
    /// </summary>
    internal const int LogItemCap = 200;

    /// <summary>
    /// Formats one <c>Log</c> body: the same text <see cref="Format"/> gives, except that a sequence is read only up to
    /// <see cref="LogItemCap"/> items and the block says so. A string, a <see cref="IDictionary"/> and a JSON value keep the
    /// serialized shape the answer would have (bounding those would turn an object into an array of pairs); every other
    /// enumerable is a sequence and is bounded.
    /// </summary>
    public static string FormatLog(object? value)
    {
        if (value is not IEnumerable sequence || value is string or IDictionary || value is JsonElement or JsonNode)
        {
            return Format(value);
        }

        var items = new List<object?>(LogItemCap);
        var more = false;
        foreach (var item in sequence)
        {
            if (items.Count == LogItemCap)
            {
                more = true;
                break;
            }

            items.Add(item);
        }

        var body = Format(items);
        return more
            ? body + "\n" + HarnessMarkers.FactJoin(
                "first " + LogItemCap.ToString(CultureInfo.InvariantCulture) + " items",
                "more not read: log a count, or Take(n) for the ones you want")
            : body;
    }

    public static string Format(object? value)
    {
        switch (value)
        {
            case null:
                return "null";
            case string text:
                return text;
            case JsonElement element:
                return element.GetRawText();
            case JsonDocument document:
                return document.RootElement.GetRawText();
            case JsonNode node:
                return node.ToJsonString(JsonOptions);
            case bool flag:
                return flag ? "true" : "false";
            case char character:
                return character.ToString();
            case ToolResult toolResult:
                return FormatToolResult(in toolResult);

            // An exception is logged at least as often as anything else, and JSON has nothing to say about one: serializing
            // it yields `{}` and loses the message the block exists to carry.
            case Exception error:
                return error.ToString();
        }

        try
        {
            return JsonSerializer.Serialize(value, value.GetType(), JsonOptions);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null";
        }
    }

    /// <summary>
    /// One call's outcome as the body of a log block: the tool's own text on success, <c>Error: …</c> on failure. This is
    /// the same text <see cref="ToolResult.ToString"/> gives, so logging through <c>Log(in ToolResult)</c> (no boxing) and
    /// logging a boxed result inside a collection print the identical block body.
    /// </summary>
    public static string FormatToolResult(in ToolResult result) => result.ToString();

    public static string Describe(Exception exception)
    {
        var text = new StringBuilder(512);
        Append(text, exception);
        if (exception is AggregateException aggregate && aggregate.InnerException is { } inner)
        {
            text.Append("\ncaused by ");
            Append(text, inner);
        }

        return text.ToString();
    }

    /// <summary>
    /// The wrapper's entry frame. It carries <c>script.csx</c> only because the body is line-mapped into its caller, so it
    /// reports a line the script never wrote (the fixed line of the generated <c>Run</c> method); dropping it leaves the
    /// frames that are the script's own.
    /// </summary>
    private static readonly string WrapperFrame =
        Forge.ScriptRuntime.ScriptArtifact.DefaultEntryPointType + "." + Forge.ScriptRuntime.ScriptArtifact.DefaultEntryPointMethod + "(";

    private static void Append(StringBuilder text, Exception exception)
    {
        text.Append(exception.GetType().Name);
        if (!string.IsNullOrWhiteSpace(exception.Message))
        {
            text.Append(": ").Append(exception.Message.Trim());
        }

        var stack = (exception.StackTrace ?? string.Empty).Split('\n');
        var frames = new List<string>(8);
        foreach (var raw in stack)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("---", StringComparison.Ordinal) ||
                line.Contains("System.Runtime.CompilerServices", StringComparison.Ordinal) ||
                line.Contains(WrapperFrame, StringComparison.Ordinal))
            {
                continue;
            }

            frames.Add(line);
        }

        var inScript = frames.FindAll(static line => line.Contains(SourcePath, StringComparison.Ordinal));
        var shown = inScript.Count > 0 ? inScript : frames;
        var limit = inScript.Count > 0 ? 4 : 2;
        for (var i = 0; i < shown.Count; i++)
        {
            if (i >= limit)
            {
                text.Append("\n  ...");
                break;
            }

            text.Append('\n').Append(shown[i]);
        }
    }
}

/// <summary>
/// Text cut to a prefix of at most <c>maxBytes</c> UTF-8 bytes, with a trailing note when bytes were dropped. The note is
/// appended after the prefix and therefore adds its own length beyond <c>maxBytes</c>.
/// </summary>
public static class TextBounds
{
    public static string Truncate(string text, int maxBytes, string what)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(what);
        if (maxBytes <= 0)
        {
            return string.Empty;
        }

        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= maxBytes)
        {
            return text;
        }

        var keptLength = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes, out var keptBytes);
        return new StringBuilder(keptLength + 96)
            .Append(text, 0, keptLength)
            .Append('\n')
            .Append(HarnessMarkers.FactJoin(
                what + " truncated",
                "kept " + keptBytes.ToString(CultureInfo.InvariantCulture) +
                    " of " + totalBytes.ToString(CultureInfo.InvariantCulture) + " bytes"))
            .ToString();
    }
}
