using System.Buffers;
using System.Text;

namespace Forge.Mcp;

internal readonly record struct SseEvent(string? Id, string? Name, string Data);

/// <summary>
/// Reads server-sent events from a UTF-8 byte stream without materializing per-line strings; blank lines terminate an event.
/// </summary>
internal sealed class SseEventStream : IDisposable
{
    private const int BufferSize = 8192;
    private const int MaxRetainedEventBytes = 64 * 1024;
    private static readonly UTF8Encoding SharedUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly Stream stream;
    private byte[]? buffer;
    private ArrayBufferWriter<byte> lineBuffer = new(256);
    private ArrayBufferWriter<byte> dataBuffer = new(512);

    private int offset;
    private int available;
    private bool endOfStream;
    private bool finished;
    private bool skipLineFeed;

    private string? eventId;
    private string? eventName;
    private bool sawData;

    public SseEventStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.stream = stream;
        buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    }

    public ValueTask<SseEvent?> ReadAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<SseEvent?>(ct);
        }

        if (finished)
        {
            return default;
        }

        if (TryReadBuffered(out var evt))
        {
            return new ValueTask<SseEvent?>(evt);
        }

        return ReadSlowAsync(ct);
    }

    private async ValueTask<SseEvent?> ReadSlowAsync(CancellationToken ct)
    {
        while (!finished)
        {
            if (TryReadBuffered(out var evt))
            {
                return evt;
            }

            if (endOfStream)
            {
                return FinishStream();
            }

            var buf = buffer;
            if (buf is null)
            {
                finished = true;
                return null;
            }

            var read = await stream.ReadAsync(buf.AsMemory(0, BufferSize), ct).ConfigureAwait(false);
            if (read == 0)
            {
                endOfStream = true;
                return FinishStream();
            }

            offset = 0;
            available = read;
        }

        return null;
    }

    private bool TryReadBuffered(out SseEvent? dispatched)
    {
        var buf = buffer;
        if (buf is null)
        {
            finished = true;
            dispatched = null;
            return true;
        }

        while (offset < available)
        {
            if (skipLineFeed)
            {
                skipLineFeed = false;
                if (buf[offset] == (byte)'\n')
                {
                    offset++;
                    continue;
                }
            }

            var span = buf.AsSpan(offset, available - offset);
            var terminator = span.IndexOfAny((byte)'\r', (byte)'\n');
            if (terminator < 0)
            {
                lineBuffer.Write(span);
                offset = available;
                dispatched = null;
                return false;
            }

            offset += terminator + 1;
            skipLineFeed = span[terminator] == (byte)'\r';

            ReadOnlySpan<byte> line;
            if (lineBuffer.WrittenCount == 0)
            {
                line = span[..terminator];
            }
            else
            {
                if (terminator > 0)
                {
                    lineBuffer.Write(span[..terminator]);
                }

                line = lineBuffer.WrittenSpan;
            }

            var evt = AcceptLine(line);
            if (lineBuffer.WrittenCount > 0)
            {
                ResetLineBuffer();
            }

            if (evt is not null)
            {
                dispatched = evt;
                return true;
            }
        }

        if (endOfStream)
        {
            dispatched = FinishStream();
            return true;
        }

        dispatched = null;
        return false;
    }

    private SseEvent? FinishStream()
    {
        finished = true;
        if (lineBuffer.WrittenCount > 0)
        {
            var flushed = AcceptLine(lineBuffer.WrittenSpan);
            ResetLineBuffer();
            if (flushed is not null)
            {
                return flushed;
            }
        }

        return BuildAndResetEvent();
    }

    private SseEvent? AcceptLine(ReadOnlySpan<byte> line)
    {
        if (line.IsEmpty)
        {
            return BuildAndResetEvent();
        }

        if (line[0] == (byte)':')
        {
            return null;
        }

        var colon = line.IndexOf((byte)':');
        ReadOnlySpan<byte> field;
        ReadOnlySpan<byte> value;
        if (colon < 0)
        {
            field = line;
            value = default;
        }
        else
        {
            field = line[..colon];
            value = line[(colon + 1)..];
            if (!value.IsEmpty && value[0] == (byte)' ')
            {
                value = value[1..];
            }
        }

        if (field.SequenceEqual("data"u8))
        {
            if (sawData)
            {
                var nl = dataBuffer.GetSpan(1);
                nl[0] = (byte)'\n';
                dataBuffer.Advance(1);
            }

            sawData = true;
            if (!value.IsEmpty)
            {
                dataBuffer.Write(value);
            }
        }
        else if (field.SequenceEqual("id"u8))
        {
            eventId = value.IsEmpty ? string.Empty : SharedUtf8.GetString(value);
        }
        else if (field.SequenceEqual("event"u8))
        {
            eventName = DecodeEventName(value);
        }

        return null;
    }

    private SseEvent? BuildAndResetEvent()
    {
        var id = eventId;
        var name = eventName;
        var hadData = sawData;

        eventId = null;
        eventName = null;
        sawData = false;

        if (dataBuffer.WrittenCount > 0)
        {
            var payload = SharedUtf8.GetString(dataBuffer.WrittenSpan);
            if (dataBuffer.Capacity > MaxRetainedEventBytes)
            {
                dataBuffer = new ArrayBufferWriter<byte>(512);
            }
            else
            {
                dataBuffer.ResetWrittenCount();
            }

            return new SseEvent(id, name, payload);
        }

        return hadData || id is not null ? new SseEvent(id, name, string.Empty) : null;
    }

    private void ResetLineBuffer()
    {
        if (lineBuffer.Capacity > MaxRetainedEventBytes)
        {
            lineBuffer = new ArrayBufferWriter<byte>(256);
        }
        else
        {
            lineBuffer.ResetWrittenCount();
        }
    }

    private static string DecodeEventName(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return string.Empty;
        }

        if (value.SequenceEqual("message"u8))
        {
            return "message";
        }

        if (value.SequenceEqual("endpoint"u8))
        {
            return "endpoint";
        }

        return SharedUtf8.GetString(value);
    }

    public void Dispose()
    {
        var buf = buffer;
        if (buf is not null)
        {
            buffer = null;
            ArrayPool<byte>.Shared.Return(buf);
        }

        stream.Dispose();
    }
}
