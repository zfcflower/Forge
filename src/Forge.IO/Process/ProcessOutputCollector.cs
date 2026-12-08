using System.Buffers;
using System.Text;

namespace Forge.IO;

/// <summary>What one stream produced: the decoded text, every byte the child wrote, and whether the cap dropped the rest.</summary>
internal readonly record struct CapturedStream(string Text, long TotalBytes, bool Truncated);

/// <summary>
/// The bounded store behind one captured stream. It keeps the first <c>capacity</c> bytes in lazy pooled chunks capped
/// below the LOH threshold (at most 64 KiB per chunk, zero arrays rented for empty streams) and counts every byte read,
/// including the ones it drops: the pump has to keep reading after the cap, or a child that writes more than the cap
/// blocks forever on a full pipe.
/// <para>The pump and the caller can be alive at the same time only when a descendant keeps the pipe open past the wait
/// budget. <see cref="Abandon"/> closes that window: after it, the pump's appends become no-ops, so <see cref="Release"/>
/// can put the pooled chunks back safely even though the pump task has not finished.</para>
/// </summary>
internal sealed class ProcessOutputCollector
{
    private const int InitialChunkBytes = 4 * 1024;
    private const int MaxChunkBytes = 64 * 1024;

    private readonly Lock gate = new();
    private readonly int capacity;
    private List<Chunk>? chunks;
    private int written;
    private long total;
    private bool truncated;
    private bool abandoned;
    private bool released;

    private struct Chunk(byte[] buffer)
    {
        public readonly byte[] Buffer = buffer;
        public int Count;
    }

    public ProcessOutputCollector(int capacity) => this.capacity = Math.Max(0, capacity);

    /// <summary>Stores what fits and counts the rest. Only the pump calls this, so every counter has one writer.</summary>
    public void Append(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        lock (gate)
        {
            if (abandoned || released)
            {
                return;
            }

            var room = capacity - written;
            if (room > 0)
            {
                var take = Math.Min(room, chunk.Length);
                WriteLocked(chunk[..take], room);
                written += take;
                if (take < chunk.Length)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }

            total += chunk.Length;
        }
    }

    private void WriteLocked(ReadOnlySpan<byte> data, int remainingRoom)
    {
        chunks ??= new List<Chunk>(4);
        var offset = 0;
        while (offset < data.Length)
        {
            if (chunks.Count == 0 || chunks[^1].Count == chunks[^1].Buffer.Length)
            {
                var needed = data.Length - offset;
                var target = chunks.Count == 0
                    ? Math.Max(InitialChunkBytes, needed)
                    : Math.Min(MaxChunkBytes, Math.Max(chunks[^1].Buffer.Length * 2, needed));
                var rentSize = Math.Clamp(Math.Min(target, remainingRoom - offset), 1, MaxChunkBytes);
                chunks.Add(new Chunk(ArrayPool<byte>.Shared.Rent(rentSize)));
            }

            var lastIndex = chunks.Count - 1;
            var current = chunks[lastIndex];
            var free = current.Buffer.Length - current.Count;
            var copy = Math.Min(free, data.Length - offset);
            data.Slice(offset, copy).CopyTo(current.Buffer.AsSpan(current.Count, copy));
            current.Count += copy;
            chunks[lastIndex] = current;
            offset += copy;
        }
    }

    /// <summary>The text and byte count as they stand now. A still-running pump may append more after this call, which the
    /// caller only does when it is about to abandon that pump.</summary>
    public CapturedStream Capture()
    {
        lock (gate)
        {
            if (written == 0 || chunks is null || chunks.Count == 0)
            {
                return new CapturedStream(string.Empty, total, truncated);
            }

            if (chunks.Count == 1)
            {
                var single = chunks[0];
                return new CapturedStream(Decode(single.Buffer.AsSpan(0, single.Count), truncated), total, truncated);
            }

            var combined = GC.AllocateUninitializedArray<byte>(written);
            var position = 0;
            for (var index = 0; index < chunks.Count; index++)
            {
                var item = chunks[index];
                item.Buffer.AsSpan(0, item.Count).CopyTo(combined.AsSpan(position, item.Count));
                position += item.Count;
            }

            return new CapturedStream(Decode(combined, truncated), total, truncated);
        }
    }

    /// <summary>
    /// Stops accepting output. Called when the pump outlived its wait budget: the process tree is gone, but a descendant may
    /// still hold the pipe, and this is what makes it safe to hand the arrays back to the pool before that pump finishes.
    /// </summary>
    public void Abandon()
    {
        lock (gate)
        {
            abandoned = true;
        }
    }

    /// <summary>Returns every pooled chunk, once. Safe after <see cref="Abandon"/>; otherwise only once no pump can append.</summary>
    public void Release()
    {
        List<Chunk>? toReturn;
        lock (gate)
        {
            if (released)
            {
                return;
            }

            released = true;
            toReturn = chunks;
            chunks = null;
        }

        if (toReturn is null)
        {
            return;
        }

        for (var index = 0; index < toReturn.Count; index++)
        {
            ArrayPool<byte>.Shared.Return(toReturn[index].Buffer);
        }
    }

    private static string Decode(ReadOnlySpan<byte> bytes, bool truncated)
    {
        ReadOnlySpan<byte> preamble = [0xEF, 0xBB, 0xBF];
        if (bytes.StartsWith(preamble))
        {
            bytes = bytes[3..];
        }

        // Invalid sequences decode to U+FFFD rather than throwing: half a multi-byte character at the truncation point is
        // expected output, not a failure of the run.
        return ProcessTextDecoding.Decode(bytes, truncated);
    }
}
