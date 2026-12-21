using System.Buffers;

namespace Forge.Acp.Protocol;

/// <summary>
/// Reads newline-delimited protocol lines from a stream as bytes, on one pump, and hands each complete line to the transport
/// before the read buffer is reused: a large result is parsed without a detour through a string. The line buffer grows to
/// <see cref="MaxLineBytes"/>; past it the output is not the protocol this client speaks, and the pump throws instead of
/// letting the heap grow at the agent's chosen rate.
/// <para><see cref="MaxLineBytes"/> is 32 MiB. The consequence of hitting it is a failed connection (and a new agent session
/// the next turn): a tool result bigger than that cannot be read by this client at all.</para>
/// </summary>
internal static class AcpLinePump
{
    /// <summary>The longest single protocol line accepted; a bigger one is a broken agent, not a message to buffer.</summary>
    internal const int MaxLineBytes = 32 * 1024 * 1024;

    private const int ReadChunkBytes = 64 * 1024;
    private const int InitialLineBytes = 8 * 1024;
    private const int MaxRetainedLineBytes = 64 * 1024;

    public static async Task ReadAsync(Stream input, Action<ReadOnlyMemory<byte>> onLine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(onLine);

        var readBuffer = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        byte[]? line = null;
        var length = 0;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(readBuffer.AsMemory(0, ReadChunkBytes), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var offset = 0;
                while (offset < read)
                {
                    var remaining = readBuffer.AsSpan(offset, read - offset);
                    var newline = remaining.IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        if (!TryAppend(ref line, ref length, remaining))
                        {
                            throw new AcpProtocolException($"A line of the ACP agent's output exceeded {MaxLineBytes / (1024 * 1024)} MiB.");
                        }

                        break;
                    }

                    if (length == 0)
                    {
                        // Zero-copy fast path: the complete line already sits contiguously inside readBuffer.
                        var segLen = newline;
                        if (segLen > 0 && readBuffer[offset + segLen - 1] == (byte)'\r')
                        {
                            segLen--;
                        }

                        onLine(readBuffer.AsMemory(offset, segLen));
                    }
                    else
                    {
                        if (!TryAppend(ref line, ref length, remaining[..newline]))
                        {
                            throw new AcpProtocolException($"A line of the ACP agent's output exceeded {MaxLineBytes / (1024 * 1024)} MiB.");
                        }

                        if (length > 0 && line![length - 1] == (byte)'\r')
                        {
                            length--;
                        }

                        onLine(line.AsMemory(0, length));
                        length = 0;
                        if (line is not null && line.Length > MaxRetainedLineBytes)
                        {
                            ArrayPool<byte>.Shared.Return(line);
                            line = null;
                        }
                    }

                    offset += newline + 1;
                }
            }

            if (length > 0 && line is not null)
            {
                if (line[length - 1] == (byte)'\r')
                {
                    length--;
                }

                onLine(line.AsMemory(0, length));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
            if (line is not null)
            {
                ArrayPool<byte>.Shared.Return(line);
            }
        }
    }

    private static bool TryAppend(ref byte[]? line, ref int length, ReadOnlySpan<byte> segment)
    {
        var needed = length + segment.Length;
        if (needed > MaxLineBytes)
        {
            return false;
        }

        if (line is null)
        {
            line = ArrayPool<byte>.Shared.Rent(Math.Max(InitialLineBytes, needed));
        }
        else if (needed > line.Length)
        {
            var size = Math.Min(MaxLineBytes, Math.Max(line.Length * 2, needed));
            var grown = ArrayPool<byte>.Shared.Rent(size);
            line.AsSpan(0, length).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(line);
            line = grown;
        }

        segment.CopyTo(line.AsSpan(length));
        length = needed;
        return true;
    }
}

/// <summary>The agent's output is not the protocol this client speaks (a line past the cap, a shape that cannot be read).</summary>
public sealed class AcpProtocolException(string message) : Exception(message);
