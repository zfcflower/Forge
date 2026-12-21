using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Forge.Mcp;

/// <summary>Builds JSON-RPC 2.0 envelopes as UTF-8 bytes.</summary>
internal static class RpcJson
{
    internal const string Version = "2.0";

    private const int MaxRetainedBufferBytes = 64 * 1024;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
        SkipValidation = false,
    };

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? threadBuffer;

    [ThreadStatic]
    private static Utf8JsonWriter? threadWriter;

    public static byte[] Request(long id, string method, Action<Utf8JsonWriter>? writeParams)
    {
        var (buffer, writer) = RentWriter();
        try
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WriteNumber("id"u8, id);
            writer.WriteString("method"u8, method);
            WriteParams(writer, writeParams);
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ReleaseWriter(buffer);
        }
    }

    public static byte[] Notification(string method, Action<Utf8JsonWriter>? writeParams)
    {
        var (buffer, writer) = RentWriter();
        try
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WriteString("method"u8, method);
            WriteParams(writer, writeParams);
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ReleaseWriter(buffer);
        }
    }

    public static byte[] Result(JsonElement id, string resultJson)
    {
        var (buffer, writer) = RentWriter();
        try
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("id"u8);
            id.WriteTo(writer);
            writer.WritePropertyName("result"u8);
            JsonText.WriteCompact(writer, resultJson);
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ReleaseWriter(buffer);
        }
    }

    public static byte[] Error(JsonElement id, int code, string message)
    {
        var (buffer, writer) = RentWriter();
        try
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WritePropertyName("id"u8);
            id.WriteTo(writer);
            writer.WriteStartObject("error"u8);
            writer.WriteNumber("code"u8, code);
            writer.WriteString("message"u8, message);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            ReleaseWriter(buffer);
        }
    }

    private static void WriteParams(Utf8JsonWriter writer, Action<Utf8JsonWriter>? writeParams)
    {
        if (writeParams is null)
        {
            return;
        }

        writer.WriteStartObject("params"u8);
        writeParams(writer);
        writer.WriteEndObject();
    }

    // Reuses a per-thread ArrayBufferWriter + Utf8JsonWriter to eliminate per-frame buffer, writer, and closure
    // allocations; oversized buffers (> 64 KiB) are dropped on release so a single large payload never pins memory.
    internal static (ArrayBufferWriter<byte> Buffer, Utf8JsonWriter Writer) RentWriter()
    {
        var buffer = threadBuffer;
        if (buffer is null)
        {
            buffer = new ArrayBufferWriter<byte>(512);
            threadBuffer = buffer;
        }
        else
        {
            buffer.ResetWrittenCount();
        }

        var writer = threadWriter;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(buffer, WriterOptions);
            threadWriter = writer;
        }
        else
        {
            writer.Reset(buffer);
        }

        return (buffer, writer);
    }

    internal static void ReleaseWriter(ArrayBufferWriter<byte> buffer)
    {
        if (buffer.Capacity > MaxRetainedBufferBytes)
        {
            threadBuffer = null;
        }
    }
}

internal static class JsonText
{
    /// <summary>
    /// Writes a pre-built JSON object into an enclosing document. Line-delimited stdio framing forbids
    /// embedded newlines, so formatted input is re-serialised compactly; already compact input is copied.
    /// </summary>
    public static void WriteCompact(Utf8JsonWriter writer, ReadOnlySpan<char> json)
    {
        if (json.IsWhiteSpace())
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
            return;
        }

        if (json.IndexOfAny('\n', '\r') < 0)
        {
            writer.WriteRawValue(json, skipInputValidation: false);
            return;
        }

        using var document = JsonDocument.Parse(json.ToString());
        document.RootElement.WriteTo(writer);
    }

    public static string Compact(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{}";
        }

        if (json.AsSpan().IndexOfAny('\n', '\r') < 0)
        {
            return json;
        }

        var buffer = new ArrayBufferWriter<byte>(json.Length);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            using var document = JsonDocument.Parse(json);
            document.RootElement.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static byte[] ToUtf8(JsonElement element)
    {
        var (buffer, writer) = RpcJson.RentWriter();
        try
        {
            element.WriteTo(writer);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            RpcJson.ReleaseWriter(buffer);
        }
    }
}
