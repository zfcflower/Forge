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

    public static async Task ReadAsync(Stream input, Action<ReadOnlyMemory<byte>> onLine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(onLine);

        var readBuffer = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
        var line = new byte[InitialLineBytes];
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

                var chunk = readBuffer.AsSpan(0, read);
                while (!chunk.IsEmpty)
                {
                    var newline = chunk.IndexOf((byte)'\n');
                    var segment = newline < 0 ? chunk : chunk[..newline];
                    if (!TryAppend(ref line, ref length, segment))
                    {
                        throw new AcpProtocolException($"A line of the ACP agent's output exceeded {MaxLineBytes / (1024 * 1024)} MiB.");
                    }

                    if (newline < 0)
                    {
                        break;
                    }

                    chunk = chunk[(newline + 1)..];
                    if (length > 0 && line[length - 1] == (byte)'\r')
                    {
                        length--;
                    }

                    onLine(line.AsMemory(0, length));
                    length = 0;
                }
            }

            if (length > 0)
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
        }
    }

    private static bool TryAppend(ref byte[] line, ref int length, ReadOnlySpan<byte> segment)
    {
        if (length + segment.Length > line.Length)
        {
            var size = Math.Min(MaxLineBytes, Math.Max(line.Length * 2, length + segment.Length));
            if (size < length + segment.Length)
            {
                return false;
            }

            Array.Resize(ref line, size);
        }

        segment.CopyTo(line.AsSpan(length));
        length += segment.Length;
        return true;
    }
}

/// <summary>The agent's output is not the protocol this client speaks (a line past the cap, a shape that cannot be read).</summary>
public sealed class AcpProtocolException(string message) : Exception(message);
