using System.Text;

namespace Forge.Mcp;

internal readonly record struct SseEvent(string? Id, string? Name, string Data);

/// <summary>Reads server-sent events until the stream ends; blank lines terminate an event.</summary>
internal sealed class SseEventStream : IDisposable
{
    private static readonly UTF8Encoding SharedUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly StreamReader reader;
    private StringBuilder? data;

    public SseEventStream(Stream stream)
    {
        reader = new StreamReader(stream, SharedUtf8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: false);
    }

    public async ValueTask<SseEvent?> ReadAsync(CancellationToken ct)
    {
        data?.Clear();
        string? singleData = null;
        string? id = null;
        string? name = null;
        var sawData = false;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return BuildEvent(id, name, singleData, data, sawData);
            }

            if (line.Length == 0)
            {
                var finished = BuildEvent(id, name, singleData, data, sawData);
                if (finished is not null)
                {
                    return finished;
                }

                id = null;
                name = null;
                sawData = false;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var span = line.AsSpan();
            var colon = span.IndexOf(':');
            ReadOnlySpan<char> field;
            ReadOnlySpan<char> value;
            if (colon < 0)
            {
                field = span;
                value = default;
            }
            else
            {
                field = span[..colon];
                value = span[(colon + 1)..];
                if (!value.IsEmpty && value[0] == ' ')
                {
                    value = value[1..];
                }
            }

            // Span-based field dispatch plus a single-line data fast path avoids 3 substring allocations per line and
            // bypasses StringBuilder copying on single-data JSON-RPC SSE events.
            if (field.SequenceEqual("data"))
            {
                sawData = true;
                if (data is not null && data.Length > 0)
                {
                    data.Append('\n').Append(value);
                }
                else if (singleData is not null)
                {
                    data ??= new StringBuilder(singleData.Length + value.Length + 1);
                    data.Append(singleData).Append('\n').Append(value);
                    singleData = null;
                }
                else if (!value.IsEmpty)
                {
                    singleData = value.ToString();
                }
            }
            else if (field.SequenceEqual("id"))
            {
                id = value.IsEmpty ? string.Empty : value.ToString();
            }
            else if (field.SequenceEqual("event"))
            {
                name = value.IsEmpty ? string.Empty : value.ToString();
            }
        }
    }

    private static SseEvent? BuildEvent(string? id, string? name, string? singleData, StringBuilder? multiData, bool sawData)
    {
        if (multiData is not null && multiData.Length > 0)
        {
            return new SseEvent(id, name, multiData.ToString());
        }

        if (singleData is not null)
        {
            return new SseEvent(id, name, singleData);
        }

        return sawData || id is not null ? new SseEvent(id, name, string.Empty) : null;
    }

    public void Dispose() => reader.Dispose();
}
