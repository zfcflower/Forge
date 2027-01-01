using System.Buffers;
using System.Text;

namespace Forge.Core.Providers;

/// <summary>
/// A dispatched SSE event whose <see cref="Data"/> slice points directly into <see cref="SseReader"/>'s
/// internal UTF-8 buffer and remains valid until the next read call on the same reader.
/// </summary>
internal readonly record struct SseUtf8Event(string? Event, ReadOnlyMemory<byte> Data);

/// <summary>
/// Incremental server-sent-events parser. One <see cref="ReadUtf8Async"/> call yields one dispatched
/// event, so callers can consume a response body without materialising lines.
/// </summary>
public sealed class SseReader
{
    private const int DefaultBufferSize = 8192;
    private const int BomLength = 3;
    private const int MaxRetainedEventBytes = 64 * 1024;

    private readonly Stream _stream;
    private readonly byte[] _buffer;
    private ArrayBufferWriter<byte> _line;
    private ArrayBufferWriter<byte> _data;

    private int _offset;
    private int _available;
    private bool _endOfStream;
    private bool _finished;
    private bool _bomChecked;
    private bool _skipLineFeed;
    private bool _hasData;
    private string? _eventName;

    public SseReader(Stream stream, int bufferSize = DefaultBufferSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, 128);
        _stream = stream;
        _buffer = new byte[bufferSize];
        _line = new ArrayBufferWriter<byte>(256);
        _data = new ArrayBufferWriter<byte>(512);
    }

    internal Stream BaseStream => _stream;

    internal async ValueTask<SseUtf8Event?> ReadUtf8Async(CancellationToken ct)
    {
        // Previous event's payload slice is only valid until the next read starts.
        if (_data.WrittenCount > 0)
        {
            if (_data.Capacity > MaxRetainedEventBytes)
            {
                _data = new ArrayBufferWriter<byte>(512);
            }
            else
            {
                _data.ResetWrittenCount();
            }
        }

        while (!_finished)
        {
            if (!_bomChecked)
            {
                if (_available - _offset >= BomLength)
                {
                    _bomChecked = true;
                    if (_buffer[_offset] == 0xEF && _buffer[_offset + 1] == 0xBB && _buffer[_offset + 2] == 0xBF)
                    {
                        _offset += BomLength;
                    }

                    continue;
                }

                if (!_endOfStream)
                {
                    await FillAsync(ct).ConfigureAwait(false);
                    continue;
                }

                _bomChecked = true;
                continue;
            }

            if (_offset >= _available)
            {
                if (_endOfStream)
                {
                    _finished = true;
                    SseUtf8Event? flushed = null;
                    if (_line.WrittenCount > 0)
                    {
                        flushed = AcceptLine(_line.WrittenSpan);
                        ResetLine();
                    }

                    return flushed ?? Dispatch();
                }

                await FillAsync(ct).ConfigureAwait(false);
                continue;
            }

            if (_skipLineFeed)
            {
                _skipLineFeed = false;
                if (_buffer[_offset] == (byte)'\n')
                {
                    _offset++;
                    continue;
                }
            }

            var span = _buffer.AsSpan(_offset, _available - _offset);
            var terminator = span.IndexOfAny((byte)'\r', (byte)'\n');
            if (terminator < 0)
            {
                _line.Write(span);
                _offset = _available;
                continue;
            }

            _offset += terminator + 1;
            _skipLineFeed = span[terminator] == (byte)'\r';

            ReadOnlySpan<byte> line;
            if (_line.WrittenCount == 0)
            {
                line = span[..terminator];
            }
            else
            {
                if (terminator > 0)
                {
                    _line.Write(span[..terminator]);
                }

                line = _line.WrittenSpan;
            }

            var dispatched = AcceptLine(line);
            if (_line.WrittenCount > 0)
            {
                ResetLine();
            }

            if (dispatched is { } sse)
            {
                return sse;
            }
        }

        return null;
    }

    private void ResetLine()
    {
        if (_line.Capacity > MaxRetainedEventBytes)
        {
            _line = new ArrayBufferWriter<byte>(256);
        }
        else
        {
            _line.ResetWrittenCount();
        }
    }

    private async ValueTask FillAsync(CancellationToken ct)
    {
        if (_offset > 0)
        {
            var remaining = _available - _offset;
            if (remaining > 0)
            {
                _buffer.AsSpan(_offset, remaining).CopyTo(_buffer);
            }

            _available = remaining;
            _offset = 0;
        }

        var read = await _stream.ReadAsync(_buffer.AsMemory(_available), ct).ConfigureAwait(false);
        if (read == 0)
        {
            _endOfStream = true;
            return;
        }

        _available += read;
    }

    private SseUtf8Event? AcceptLine(ReadOnlySpan<byte> rawLine)
    {
        if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
        {
            rawLine = rawLine[..^1];
        }

        if (rawLine.IsEmpty)
        {
            return Dispatch();
        }

        if (rawLine[0] == (byte)':')
        {
            return null;
        }

        var colon = rawLine.IndexOf((byte)':');
        ReadOnlySpan<byte> field;
        ReadOnlySpan<byte> value;
        if (colon < 0)
        {
            field = rawLine;
            value = ReadOnlySpan<byte>.Empty;
        }
        else
        {
            field = rawLine[..colon];
            value = rawLine[(colon + 1)..];
            if (value.Length > 0 && value[0] == (byte)' ')
            {
                value = value[1..];
            }
        }

        if (field.SequenceEqual("data"u8))
        {
            if (_hasData)
            {
                var newline = _data.GetSpan(1);
                newline[0] = (byte)'\n';
                _data.Advance(1);
            }

            if (!value.IsEmpty)
            {
                _data.Write(value);
            }

            _hasData = true;
        }
        else if (field.SequenceEqual("event"u8))
        {
            _eventName = DecodeEventName(value);
        }

        return null;
    }

    private static string DecodeEventName(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return string.Empty;
        }

        // Fast-path well-known SSE event names used by Anthropic and OpenAI Responses to avoid per-event string allocations.
        return value switch
        {
            var v when v.SequenceEqual("content_block_delta"u8) => "content_block_delta",
            var v when v.SequenceEqual("content_block_start"u8) => "content_block_start",
            var v when v.SequenceEqual("content_block_stop"u8) => "content_block_stop",
            var v when v.SequenceEqual("message_delta"u8) => "message_delta",
            var v when v.SequenceEqual("message_start"u8) => "message_start",
            var v when v.SequenceEqual("message_stop"u8) => "message_stop",
            var v when v.SequenceEqual("ping"u8) => "ping",
            var v when v.SequenceEqual("error"u8) => "error",
            var v when v.SequenceEqual("response.output_text.delta"u8) => "response.output_text.delta",
            var v when v.SequenceEqual("response.function_call_arguments.delta"u8) => "response.function_call_arguments.delta",
            var v when v.SequenceEqual("response.reasoning_summary_text.delta"u8) => "response.reasoning_summary_text.delta",
            var v when v.SequenceEqual("response.reasoning_text.delta"u8) => "response.reasoning_text.delta",
            var v when v.SequenceEqual("response.completed"u8) => "response.completed",
            _ => Encoding.UTF8.GetString(value),
        };
    }

    private SseUtf8Event? Dispatch()
    {
        if (!_hasData && _eventName is null)
        {
            return null;
        }

        var evt = new SseUtf8Event(_eventName, _data.WrittenMemory);
        _eventName = null;
        _hasData = false;
        return evt;
    }
}
