using System.Buffers;
using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.IO;

/// <summary>What one stream produced: the decoded text, every byte the child wrote, and whether the cap dropped the rest.</summary>
internal readonly record struct CapturedStream(string Text, long TotalBytes, bool Truncated);

/// <summary>
/// The bounded store behind one captured stream. It keeps the first half of <c>capacity</c> in lazy pooled chunks capped
/// below the LOH threshold (at most 64 KiB per chunk, zero arrays rented for empty streams) and the last half in one ring
/// buffer, and counts every byte read including the middle it drops: the pump has to keep reading after the cap, or a child
/// that writes more than the cap blocks forever on a full pipe.
/// <para>Both ends, not just the head: the end of a stream is where a failure says what went wrong (a build's error lines, a
/// test run's failing summary), and a head-only cap showed the model the first 512 KiB of a 900 KiB log and nothing that
/// mattered. The two halves together still never exceed the cap.</para>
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

    /// <summary>What the head may hold: half the budget, so the tail's half is always there to be filled.</summary>
    private readonly int headCapacity;

    /// <summary>What the ring holds: the rest of the budget.</summary>
    private readonly int tailCapacity;

    private List<Chunk>? chunks;
    private int written;
    private byte[]? tail;
    private int tailStart;
    private int tailCount;
    private long total;
    private bool truncated;
    private bool abandoned;
    private bool released;

    private struct Chunk(byte[] buffer)
    {
        public readonly byte[] Buffer = buffer;
        public int Count;
    }

    public ProcessOutputCollector(int capacity)
    {
        this.capacity = Math.Max(0, capacity);
        tailCapacity = this.capacity / 2;
        headCapacity = this.capacity - tailCapacity;
    }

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

            var room = headCapacity - written;
            if (room > 0)
            {
                var take = Math.Min(room, chunk.Length);
                WriteLocked(chunk[..take], room);
                written += take;
                if (take < chunk.Length)
                {
                    // The head is full: the rest of this chunk and everything after it belongs to the tail.
                    truncated = true;
                    AppendTailLocked(chunk[take..]);
                }
            }
            else
            {
                truncated = true;
                AppendTailLocked(chunk);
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

    /// <summary>
    /// Keeps the newest bytes in the ring, overwriting the oldest: the cap holds the end of the stream, which is the part a
    /// failure is read from. One rented array of <c>tailCapacity</c> and two spans per append - no shifting, no second copy.
    /// </summary>
    private void AppendTailLocked(ReadOnlySpan<byte> data)
    {
        if (tailCapacity == 0 || data.IsEmpty)
        {
            return;
        }

        if (data.Length >= tailCapacity)
        {
            // The chunk alone outlasts the whole ring: keep its last bytes and drop what it replaced.
            tail ??= ArrayPool<byte>.Shared.Rent(tailCapacity);
            data[^tailCapacity..].CopyTo(tail);
            tailStart = 0;
            tailCount = tailCapacity;
            return;
        }

        tail ??= ArrayPool<byte>.Shared.Rent(tailCapacity);
        var overflow = data.Length - (tailCapacity - tailCount);
        if (overflow > 0)
        {
            tailStart = (tailStart + overflow) % tailCapacity;
            tailCount -= overflow;
        }

        var at = (tailStart + tailCount) % tailCapacity;
        var first = Math.Min(data.Length, tailCapacity - at);
        data[..first].CopyTo(tail.AsSpan(at, first));
        if (first < data.Length)
        {
            data[first..].CopyTo(tail);
        }

        tailCount += data.Length;
    }

    /// <summary>The text and byte count as they stand now. A still-running pump may append more after this call, which the
    /// caller only does when it is about to abandon that pump.</summary>
    public CapturedStream Capture()
    {
        lock (gate)
        {
            if (written == 0 && tailCount == 0)
            {
                return new CapturedStream(string.Empty, total, truncated);
            }

            // Each side is decoded on its own and the marker is text between them: joining the bytes first would put a cut
            // UTF-8 character against the marker and hand the whole stream to the OEM decoder (an incomplete sequence is only
            // forgiven at the very end of a buffer).
            var head = DecodeHead();
            var dropped = total - written - tailCount;
            var tailText = DecodeTail();
            var marker = truncated && dropped > 0
                ? "\n" + HarnessMarkers.Fact(dropped.ToString(CultureInfo.InvariantCulture) + " bytes cut") + "\n"
                : string.Empty;

            return new CapturedStream(head + marker + tailText, total, truncated);
        }
    }

    /// <summary>The head bytes in order; a cut character at its end decodes as the replacement character, not as OEM text.</summary>
    private string DecodeHead()
    {
        if (written == 0 || chunks is null)
        {
            return string.Empty;
        }

        if (chunks.Count == 1)
        {
            var single = chunks[0];
            return Decode(single.Buffer.AsSpan(0, single.Count), cutAtTail: true);
        }

        var head = GC.AllocateUninitializedArray<byte>(written);
        var position = 0;
        for (var index = 0; index < chunks.Count; index++)
        {
            var item = chunks[index];
            item.Buffer.AsSpan(0, item.Count).CopyTo(head.AsSpan(position, item.Count));
            position += item.Count;
        }

        return Decode(head, cutAtTail: true);
    }

    /// <summary>The newest bytes in order, from the ring, decoded as its own buffer.</summary>
    private string DecodeTail()
    {
        if (tailCount == 0 || tail is null)
        {
            return string.Empty;
        }

        var first = Math.Min(tailCount, tailCapacity - tailStart);
        if (first == tailCount)
        {
            return Decode(tail.AsSpan(tailStart, tailCount), cutAtStart: true);
        }

        var ordered = GC.AllocateUninitializedArray<byte>(tailCount);
        tail.AsSpan(tailStart, first).CopyTo(ordered);
        tail.AsSpan(0, tailCount - first).CopyTo(ordered.AsSpan(first));
        return Decode(ordered, cutAtStart: true);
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

        byte[]? ring;
        lock (gate)
        {
            ring = tail;
            tail = null;
        }

        if (ring is not null)
        {
            ArrayPool<byte>.Shared.Return(ring);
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

    private static string Decode(ReadOnlySpan<byte> bytes, bool cutAtTail = false, bool cutAtStart = false)
    {
        ReadOnlySpan<byte> preamble = [0xEF, 0xBB, 0xBF];
        if (bytes.StartsWith(preamble))
        {
            bytes = bytes[3..];
        }

        // Invalid sequences decode to U+FFFD rather than throwing: half a multi-byte character at the truncation point is
        // expected output, not a failure of the run.
        return ProcessTextDecoding.Decode(bytes, cutAtTail, cutAtStart);
    }
}