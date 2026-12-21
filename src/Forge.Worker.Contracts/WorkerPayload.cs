using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Forge.Worker.Contracts;

/// <summary>
/// One UTF-8 JSON payload on the worker wire. Payloads own a pooled buffer while they cross the channel and are
/// deserialized directly from UTF-8, so a request/response is serialized and parsed once and never becomes a
/// <see cref="JsonElement"/> intermediate.
/// </summary>
public readonly struct WorkerPayload
{
    private readonly byte[]? owner;
    private readonly ReadOnlyMemory<byte> memory;

    private WorkerPayload(byte[]? owner, ReadOnlyMemory<byte> memory)
    {
        this.owner = owner;
        this.memory = memory;
    }

    public static WorkerPayload Empty => default;

    public bool IsEmpty => memory.IsEmpty;

    public ReadOnlyMemory<byte> Bytes => memory;

    public T Deserialize<T>(JsonTypeInfo<T> info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (memory.IsEmpty)
        {
            throw new WorkerProtocolException($"The '{typeof(T).Name}' payload is missing.");
        }

        try
        {
            return JsonSerializer.Deserialize(memory.Span, info)
                ?? throw new WorkerProtocolException($"The '{typeof(T).Name}' payload is null or could not be read.");
        }
        catch (JsonException exception)
        {
            throw new WorkerProtocolException($"The '{typeof(T).Name}' payload is not valid JSON: {exception.Message}", exception);
        }
    }

    private static readonly JsonEncodedText RunIdProperty = JsonEncodedText.Encode("runId");
    private static readonly JsonEncodedText ToolNameProperty = JsonEncodedText.Encode("toolName");
    private static readonly JsonEncodedText ArgumentsProperty = JsonEncodedText.Encode("arguments");

    [ThreadStatic]
    private static Utf8JsonWriter? threadWriter;

    [ThreadStatic]
    private static PooledBufferWriter? threadBuffer;

    private static PooledBufferWriter AcquireBuffer(int initialCapacity)
    {
        var bufferWriter = threadBuffer ??= new PooledBufferWriter();
        bufferWriter.Reset(initialCapacity);
        return bufferWriter;
    }

    private static Utf8JsonWriter AcquireWriter(IBufferWriter<byte> output)
    {
        var writer = threadWriter;
        if (writer is null)
        {
            writer = new Utf8JsonWriter(output);
            threadWriter = writer;
        }
        else
        {
            writer.Reset(output);
        }

        return writer;
    }

    private static void ReleaseWriter(Utf8JsonWriter writer) => writer.Reset(NullBufferWriter.Instance);

    private static void DiscardWriter()
    {
        var writer = threadWriter;
        threadWriter = null;
        writer?.Dispose();
    }

    public static WorkerPayload From<T>(T value, JsonTypeInfo<T> info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var bufferWriter = AcquireBuffer(256);
        try
        {
            var writer = AcquireWriter(bufferWriter);
            JsonSerializer.Serialize(writer, value, info);
            writer.Flush();
            ReleaseWriter(writer);
            return bufferWriter.TakePayload();
        }
        catch
        {
            DiscardWriter();
            bufferWriter.Dispose();
            throw;
        }
    }

    /// <summary>Builds a <c>host.tool_call</c> payload with raw UTF-8 JSON arguments embedded directly.</summary>
    public static WorkerPayload CreateToolCall(string runId, string toolName, ReadOnlyMemory<byte> argumentsUtf8)
    {
        ArgumentNullException.ThrowIfNull(runId);
        ArgumentNullException.ThrowIfNull(toolName);
        var bufferWriter = AcquireBuffer(Math.Max(256, argumentsUtf8.Length + 96));
        try
        {
            var writer = AcquireWriter(bufferWriter);
            writer.WriteStartObject();
            writer.WriteString(RunIdProperty, runId);
            writer.WriteString(ToolNameProperty, toolName);
            writer.WritePropertyName(ArgumentsProperty);
            if (argumentsUtf8.IsEmpty)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteRawValue(argumentsUtf8.Span, skipInputValidation: false);
            }

            writer.WriteEndObject();
            writer.Flush();
            ReleaseWriter(writer);
            return bufferWriter.TakePayload();
        }
        catch
        {
            DiscardWriter();
            bufferWriter.Dispose();
            throw;
        }
    }

    /// <summary>Builds a <c>host.tool_call</c> payload from a parsed JSON element without string-escaping its JSON text.</summary>
    public static WorkerPayload CreateToolCall(string runId, string toolName, JsonElement arguments)
    {
        ArgumentNullException.ThrowIfNull(runId);
        ArgumentNullException.ThrowIfNull(toolName);
        var bufferWriter = AcquireBuffer(256);
        try
        {
            var writer = AcquireWriter(bufferWriter);
            writer.WriteStartObject();
            writer.WriteString(RunIdProperty, runId);
            writer.WriteString(ToolNameProperty, toolName);
            writer.WritePropertyName(ArgumentsProperty);
            if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
            else
            {
                arguments.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.Flush();
            ReleaseWriter(writer);
            return bufferWriter.TakePayload();
        }
        catch
        {
            DiscardWriter();
            bufferWriter.Dispose();
            throw;
        }
    }

    private sealed class NullBufferWriter : IBufferWriter<byte>
    {
        public static readonly NullBufferWriter Instance = new();

        public void Advance(int count)
        {
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public Span<byte> GetSpan(int sizeHint = 0) => throw new NotSupportedException();
    }

    /// <summary>
    /// Decodes a <c>host.tool_call</c> payload directly from its raw UTF-8 JSON. The embedded arguments value is sliced
    /// and decoded once into the JSON text the tool receives, without constructing a DOM or unescaping a JSON string.
    /// </summary>
    public ToolCallRequest DeserializeToolCall()
    {
        if (memory.IsEmpty)
        {
            throw new WorkerProtocolException("The 'host.tool_call' payload is missing.");
        }

        try
        {
            var reader = new Utf8JsonReader(memory.Span);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new WorkerProtocolException("The 'host.tool_call' payload must be a JSON object.");
            }

            var runId = string.Empty;
            var toolName = string.Empty;
            var arguments = "{}";
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    throw new WorkerProtocolException("The 'host.tool_call' payload has an invalid property token.");
                }

                var isRunId = reader.ValueTextEquals("runId"u8);
                var isToolName = !isRunId && reader.ValueTextEquals("toolName"u8);
                var isArguments = !isRunId && !isToolName && reader.ValueTextEquals("arguments"u8);
                if (!reader.Read())
                {
                    throw new WorkerProtocolException("The 'host.tool_call' payload ends after a property name.");
                }

                if (isRunId)
                {
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        throw new WorkerProtocolException("The 'host.tool_call' runId must be a string.");
                    }

                    runId = reader.GetString() ?? string.Empty;
                }
                else if (isToolName)
                {
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        throw new WorkerProtocolException("The 'host.tool_call' toolName must be a string.");
                    }

                    toolName = reader.GetString() ?? string.Empty;
                }
                else if (isArguments)
                {
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        arguments = reader.GetString() ?? "{}";
                        continue;
                    }

                    var start = checked((int)reader.TokenStartIndex);
                    SkipValue(ref reader);
                    var end = checked((int)reader.BytesConsumed);
                    var argSpan = memory.Span[start..end];
                    arguments = argSpan.SequenceEqual("{}"u8) ? "{}" : Encoding.UTF8.GetString(argSpan);
                }
                else
                {
                    SkipValue(ref reader);
                }
            }

            return new ToolCallRequest
            {
                RunId = runId,
                ToolName = toolName,
                ArgumentsJson = arguments,
            };
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw new WorkerProtocolException($"The 'host.tool_call' payload is not valid JSON: {exception.Message}", exception);
        }
    }

    private static void SkipValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
        {
            return;
        }

        var depth = 0;
        while (true)
        {
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                depth++;
            }
            else if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray)
            {
                depth--;
                if (depth == 0)
                {
                    return;
                }
            }

            if (!reader.Read())
            {
                throw new WorkerProtocolException("The 'host.tool_call' payload contains an incomplete JSON value.");
            }
        }
    }

    internal static WorkerPayload Owned(byte[] buffer, int length) =>
        new(buffer, new ReadOnlyMemory<byte>(buffer, 0, length));

    internal void Release() => PooledBufferWriter.Return(owner);
}

internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[]? buffer;
    private int written;

    public PooledBufferWriter()
    {
    }

    public PooledBufferWriter(int initialCapacity)
    {
        buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16, initialCapacity));
    }

    public void Reset(int initialCapacity)
    {
        Return(buffer);
        buffer = ArrayPool<byte>.Shared.Rent(Math.Max(16, initialCapacity));
        written = 0;
    }

    public int WrittenLength => written;

    public ReadOnlyMemory<byte> WrittenMemory =>
        buffer is { } owned ? owned.AsMemory(0, written) : ReadOnlyMemory<byte>.Empty;

    public void Advance(int count)
    {
        if (count < 0 || count > Capacity - written)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return buffer!.AsMemory(written, buffer.Length - written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return buffer!.AsSpan(written, buffer.Length - written);
    }

    public void PatchInt32(int offset, int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset + sizeof(int) > written)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buffer!.AsSpan(offset, sizeof(int)), value);
    }

    public WorkerPayload TakePayload()
    {
        var owned = buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));
        var length = written;
        buffer = null;
        written = 0;
        return WorkerPayload.Owned(owned, length);
    }

    public void Dispose()
    {
        var owned = buffer;
        buffer = null;
        written = 0;
        Return(owned);
    }

    internal static void Return(byte[]? owned)
    {
        if (owned is not null)
        {
            ArrayPool<byte>.Shared.Return(owned);
        }
    }

    private int Capacity => buffer?.Length ?? 0;

    [MemberNotNull(nameof(buffer))]
    private void Ensure(int sizeHint)
    {
        ObjectDisposedException.ThrowIf(buffer is null, this);

        var required = written + Math.Max(sizeHint, 1);
        if (required <= buffer.Length)
        {
            return;
        }

        var grown = ArrayPool<byte>.Shared.Rent(Math.Max(required, buffer.Length * 2));
        buffer.AsSpan(0, written).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = grown;
    }
}
