using System.Text.Encodings.Web;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

internal static class ProviderJson
{
    /// <summary>
    /// Maximum UTF-16 chars written in one string segment. Keeping segments at 2 KiB chars caps
    /// <see cref="Utf8JsonWriter"/>'s worst-case 6x span request at ~12 KiB so <see cref="ChunkedBuffer"/>'s
    /// 80 KiB chunks pack to ~85-90% utilization instead of abandoning 35-45% tail slack per chunk.
    /// </summary>
    private const int StringSegmentChars = 2 * 1024;

    private static readonly JsonWriterOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = false,
    };

    /// <summary>Serialises with a fixed property order so identical requests stay byte-identical.</summary>
    internal static ChunkedBuffer Write(Action<Utf8JsonWriter> body)
    {
        var buffer = new ChunkedBuffer();
        using (var writer = new Utf8JsonWriter(buffer, Options))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer;
    }

    internal static void WriteRaw(Utf8JsonWriter writer, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        writer.WriteRawValue(json, skipInputValidation: false);
    }

    /// <summary>
    /// Writes a string property that may be large (tool output, base64 attachment, long prompt) in bounded segments
    /// so <see cref="Utf8JsonWriter"/> never asks <see cref="ChunkedBuffer"/> for an LOH-sized contiguous span.
    /// </summary>
    internal static void WriteLongString(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, string value)
    {
        if (value.Length <= StringSegmentChars)
        {
            writer.WriteString(propertyName, value);
            return;
        }

        writer.WritePropertyName(propertyName);
        WriteStringSegments(writer, value.AsSpan(), isFinal: true);
    }

    /// <summary>
    /// Streams a <c>data:&lt;mediaType&gt;;base64,&lt;data&gt;</c> JSON string property directly into the writer
    /// without concatenating a temporary LOH string or forcing an LOH write buffer.
    /// </summary>
    internal static void WriteDataUrl(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, string mediaType, string data)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStringValueSegment("data:", isFinalSegment: false);
        WriteStringSegments(writer, mediaType.AsSpan(), isFinal: false);
        writer.WriteStringValueSegment(";base64,", isFinalSegment: false);
        WriteStringSegments(writer, data.AsSpan(), isFinal: true);
    }

    private static void WriteStringSegments(Utf8JsonWriter writer, ReadOnlySpan<char> value, bool isFinal)
    {
        if (value.IsEmpty)
        {
            if (isFinal)
            {
                writer.WriteStringValueSegment(ReadOnlySpan<char>.Empty, isFinalSegment: true);
            }

            return;
        }

        var offset = 0;
        while (offset < value.Length)
        {
            var remaining = value.Length - offset;
            var take = Math.Min(remaining, StringSegmentChars);
            if (take < remaining && char.IsHighSurrogate(value[offset + take - 1]))
            {
                take--;
            }

            var lastChunk = offset + take == value.Length;
            writer.WriteStringValueSegment(value.Slice(offset, take), isFinalSegment: isFinal && lastChunk);
            offset += take;
        }
    }

    internal static string? Text(IReadOnlyList<ContentBlock> blocks)
    {
        string? first = null;
        System.Text.StringBuilder? builder = null;
        foreach (var block in blocks)
        {
            var text = block switch
            {
                TextBlock t => t.Text,
                ArtifactRefBlock a => RenderArtifact(a),
                _ => null,
            };
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (first is null)
            {
                first = text;
                continue;
            }

            if (builder is null)
            {
                builder = new System.Text.StringBuilder(first.Length + text.Length + 1);
                builder.Append(first);
            }

            builder.Append('\n');
            builder.Append(text);
        }

        return builder is not null ? builder.ToString() : first;
    }

    /// <summary>
    /// Fails loudly when a request carries a provider-native compaction window to a wire format that cannot replay it.
    /// Extracting only the text blocks would silently omit the checkpoint and let the next request run without its context.
    /// </summary>
    internal static void RejectNativeCompaction(IReadOnlyList<ChatMessage> messages, string providerKind)
    {
        foreach (var message in messages)
        {
            foreach (var block in message.Content)
            {
                if (block is NativeCompactionBlock window)
                {
                    throw new ProviderException(
                        $"{providerKind}: cannot replay native compaction window format '{window.Format}'; use the model/provider that produced it or compact again.",
                        retryable: false);
                }
            }
        }
    }

    internal static bool HasNativeCompaction(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            foreach (var block in message.Content)
            {
                if (block is NativeCompactionBlock)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether any message in the range carries an image or a file, which needs the content-array form.</summary>
    internal static bool HasMedia(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        for (var i = start; i <= end; i++)
        {
            if (HasMedia(messages[i].Content))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasMedia(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ImageBlock or FileBlock)
            {
                return true;
            }
        }

        return false;
    }

    internal static string RenderArtifact(ArtifactRefBlock artifact) =>
        $"[artifact {artifact.ArtifactId}] {artifact.Description} ({artifact.SizeBytes} bytes)";

    internal static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static string? Str(JsonElement element, ReadOnlySpan<byte> name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var parsed)
            ? parsed
            : null;

    internal static int? Int(JsonElement element, ReadOnlySpan<byte> name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var parsed)
            ? parsed
            : null;
}
