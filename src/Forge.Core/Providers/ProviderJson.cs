using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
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

        // Write a parsed value token by token: WriteRawValue(string) asks the writer for one contiguous buffer the size
        // of the whole value, which made a large tool-call argument request an LOH-sized chunk (and copied it once more).
        // The writer allows nesting up to 1000 levels; the document parser must accept the same range.
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 1000 });
        WriteElement(writer, document.RootElement);
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteElement(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteElement(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                WriteJsonStringElement(writer, element);
                break;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            default:
                throw new JsonException($"Unsupported JSON value kind '{element.ValueKind}'.");
        }
    }

    private static void WriteJsonStringElement(Utf8JsonWriter writer, JsonElement element)
    {
        ReadOnlySpan<byte> raw;
        try
        {
            raw = JsonMarshal.GetRawUtf8Value(element);
        }
        catch (InvalidOperationException)
        {
            WriteLongStringValue(writer, element.GetString() ?? string.Empty);
            return;
        }

        if (raw.Length < 2 || raw[0] != (byte)'"' || raw[^1] != (byte)'"')
        {
            WriteLongStringValue(writer, element.GetString() ?? string.Empty);
            return;
        }

        var index = 1;
        var end = raw.Length - 1;
        Span<byte> utf8Buffer = stackalloc byte[4];
        while (index < end)
        {
            var relative = raw[index..end].IndexOf((byte)'\\');
            var runEnd = relative < 0 ? end : index + relative;
            if (runEnd > index)
            {
                WriteUtf8StringSegments(writer, raw[index..runEnd]);
                index = runEnd;
            }

            if (index >= end)
            {
                break;
            }

            if (index + 1 >= end)
            {
                break;
            }

            var escape = raw[index + 1];
            if (escape == (byte)'u')
            {
                if (!TryReadHex4(raw, index + 2, end, out var codeUnit))
                {
                    WriteLongStringValue(writer, element.GetString() ?? string.Empty);
                    return;
                }

                index += 6;
                int codePoint = codeUnit;
                if (codeUnit is >= 0xD800 and <= 0xDBFF
                    && index + 6 <= end
                    && raw[index] == (byte)'\\'
                    && raw[index + 1] == (byte)'u'
                    && TryReadHex4(raw, index + 2, end, out var low)
                    && low is >= 0xDC00 and <= 0xDFFF)
                {
                    codePoint = 0x10000 + ((codeUnit - 0xD800) << 10) + (low - 0xDC00);
                    index += 6;
                }
                else if (codeUnit is >= 0xD800 and <= 0xDFFF)
                {
                    codePoint = 0xFFFD;
                }

                var written = new Rune(codePoint).EncodeToUtf8(utf8Buffer);
                writer.WriteStringValueSegment(utf8Buffer[..written], isFinalSegment: false);
                continue;
            }

            byte decoded = escape switch
            {
                (byte)'"' => (byte)'"',
                (byte)'\\' => (byte)'\\',
                (byte)'/' => (byte)'/',
                (byte)'b' => (byte)'\b',
                (byte)'f' => (byte)'\f',
                (byte)'n' => (byte)'\n',
                (byte)'r' => (byte)'\r',
                (byte)'t' => (byte)'\t',
                _ => 0,
            };
            if (decoded == 0)
            {
                WriteLongStringValue(writer, element.GetString() ?? string.Empty);
                return;
            }

            utf8Buffer[0] = decoded;
            writer.WriteStringValueSegment(utf8Buffer[..1], isFinalSegment: false);
            index += 2;
        }

        writer.WriteStringValueSegment(ReadOnlySpan<byte>.Empty, isFinalSegment: true);
    }

    private static void WriteUtf8StringSegments(Utf8JsonWriter writer, ReadOnlySpan<byte> value)
    {
        const int segmentBytes = 2 * 1024;
        var offset = 0;
        while (offset < value.Length)
        {
            var take = Math.Min(segmentBytes, value.Length - offset);
            while (offset + take < value.Length && take > 0 && (value[offset + take] & 0xC0) == 0x80)
            {
                take--;
            }

            writer.WriteStringValueSegment(value.Slice(offset, take), isFinalSegment: false);
            offset += take;
        }
    }

    private static bool TryReadHex4(ReadOnlySpan<byte> raw, int start, int end, out int value)
    {
        if (start + 4 > end)
        {
            value = 0;
            return false;
        }

        value = 0;
        for (var offset = 0; offset < 4; offset++)
        {
            var digit = raw[start + offset];
            int nibble = digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - (byte)'0',
                >= (byte)'a' and <= (byte)'f' => digit - (byte)'a' + 10,
                >= (byte)'A' and <= (byte)'F' => digit - (byte)'A' + 10,
                _ => -1,
            };
            if (nibble < 0)
            {
                value = 0;
                return false;
            }

            value = (value << 4) | nibble;
        }

        return true;
    }

    private static void WriteLongStringValue(Utf8JsonWriter writer, string value)
    {
        if (value.Length <= StringSegmentChars)
        {
            writer.WriteStringValue(value);
            return;
        }

        WriteStringSegments(writer, value.AsSpan(), isFinal: true);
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
        => WriteDataUrl(writer, propertyName, mediaType, data, media: null, store: null);

    internal static void WriteDataUrl(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> propertyName,
        string mediaType,
        string data,
        MediaRef? media,
        IMediaStore? store)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStringValueSegment("data:", isFinalSegment: false);
        WriteStringSegments(writer, mediaType.AsSpan(), isFinal: false);
        writer.WriteStringValueSegment(";base64,", isFinalSegment: false);
        WriteMediaBase64(writer, data, media, store);
    }

    /// <summary>
    /// Writes a base64 string property, reading an external media blob through the store in bounded segments instead of
    /// materialising its whole base64 string in memory.
    /// </summary>
    internal static void WriteMediaString(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> propertyName,
        string data,
        MediaRef? media,
        IMediaStore? store)
    {
        if (media is not null && string.IsNullOrEmpty(data) && store is IMediaStreamStore streamStore)
        {
            writer.WritePropertyName(propertyName);
            using var stream = streamStore.OpenMedia(media)
                ?? throw new ProviderException($"media blob '{media.Id}' is missing or unreadable.", retryable: false);
            WriteBase64StreamSegments(writer, stream, media.SizeBytes);
            return;
        }

        WriteLongString(writer, propertyName, ResolveMediaData(data, media, store));
    }

    private static void WriteMediaBase64(Utf8JsonWriter writer, string data, MediaRef? media, IMediaStore? store)
    {
        if (media is not null && string.IsNullOrEmpty(data) && store is IMediaStreamStore streamStore)
        {
            using var stream = streamStore.OpenMedia(media)
                ?? throw new ProviderException($"media blob '{media.Id}' is missing or unreadable.", retryable: false);
            WriteBase64StreamSegments(writer, stream, media.SizeBytes);
            return;
        }

        WriteStringSegments(writer, ResolveMediaData(data, media, store).AsSpan(), isFinal: true);
    }

    private static string ResolveMediaData(string data, MediaRef? media, IMediaStore? store)
    {
        if (media is null || !string.IsNullOrEmpty(data))
        {
            return data;
        }

        var base64 = store?.ReadBase64(media);
        if (string.IsNullOrEmpty(base64))
        {
            throw new ProviderException($"media blob '{media.Id}' is missing or unreadable.", retryable: false);
        }

        return base64;
    }

    private static void WriteBase64StreamSegments(Utf8JsonWriter writer, Stream stream, long expectedBytes)
    {
        const int chunkBytes = 3 * 1024;
        var bytes = ArrayPool<byte>.Shared.Rent(chunkBytes);
        var chars = ArrayPool<char>.Shared.Rent(chunkBytes / 3 * 4);
        try
        {
            long total = 0;
            var pending = 0;
            while (true)
            {
                var read = stream.Read(bytes, pending, chunkBytes - pending);
                if (read == 0)
                {
                    break;
                }

                total += read;
                var available = pending + read;
                if (available <= 3)
                {
                    pending = available;
                    continue;
                }

                var encode = available - 3;
                encode -= encode % 3;
                if (!Convert.TryToBase64Chars(bytes.AsSpan(0, encode), chars, out var written))
                {
                    throw new IOException("media blob could not be base64 encoded.");
                }

                writer.WriteStringValueSegment(chars.AsSpan(0, written), isFinalSegment: false);
                pending = available - encode;
                bytes.AsSpan(encode, pending).CopyTo(bytes);
            }

            if (total != expectedBytes)
            {
                throw new IOException("media blob does not match its recorded size.");
            }

            if (pending > 0)
            {
                if (!Convert.TryToBase64Chars(bytes.AsSpan(0, pending), chars, out var written))
                {
                    throw new IOException("media blob could not be base64 encoded.");
                }

                writer.WriteStringValueSegment(chars.AsSpan(0, written), isFinalSegment: true);
            }
            else
            {
                writer.WriteStringValueSegment(ReadOnlySpan<char>.Empty, isFinalSegment: true);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    internal static void WriteStringSegments(Utf8JsonWriter writer, ReadOnlySpan<char> value, bool isFinal)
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
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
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
    /// The text of one chronological system update. The harness only ever stores text blocks in a system message; any
    /// other block is a broken contract, not something a provider may silently drop.
    /// </summary>
    internal static string SystemUpdateText(string providerKind, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string? first = null;
        System.Text.StringBuilder? builder = null;
        for (var index = 0; index < message.Content.Count; index++)
        {
            var block = message.Content[index];
            if (block is not TextBlock text)
            {
                throw new ProviderException(
                    $"{providerKind}: a system update only carries text, not '{block.GetType().Name}'.",
                    retryable: false);
            }

            if (text.Text.Length == 0)
            {
                continue;
            }

            if (first is null)
            {
                first = text.Text;
                continue;
            }

            if (builder is null)
            {
                builder = new System.Text.StringBuilder(first.Length + text.Text.Length + 1);
                builder.Append(first);
            }

            builder.Append('\n');
            builder.Append(text.Text);
        }

        return builder is not null ? builder.ToString() : first ?? string.Empty;
    }

    /// <summary>The user-text fallback for a chronological system update on a wire without a native system message.</summary>
    internal static string WrappedSystemUpdate(string text) => HarnessMarkers.SystemUpdate(text);

    /// <summary>
    /// Fails loudly when a request carries a provider-native compaction window to a wire format that cannot replay it.
    /// Extracting only the text blocks would silently omit the checkpoint and let the next request run without its context.
    /// </summary>
    internal static void RejectNativeCompaction(IReadOnlyList<ChatMessage> messages, string providerKind)
    {
        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var content = messages[messageIndex].Content;
            for (var index = 0; index < content.Count; index++)
            {
                if (content[index] is NativeCompactionBlock window)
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
        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var content = messages[messageIndex].Content;
            for (var index = 0; index < content.Count; index++)
            {
                if (content[index] is NativeCompactionBlock)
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
        for (var index = 0; index < blocks.Count; index++)
        {
            if (blocks[index] is ImageBlock or FileBlock)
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
