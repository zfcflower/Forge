using System.Buffers;
using System.IO.Compression;
using System.Net;

namespace Forge.Core.Providers;

/// <summary>
/// A payload of a few megabytes kept in chunks below the large object heap's threshold: a provider request body (written by
/// the adapter, sent with its length) and the model catalog download (read off the response, parsed as a sequence). Both used
/// to live in one growing array copied out at the end, which cost several times the payload per use, all of it on the large
/// object heap, where it stays until a full collection (<c>tools/Forge.Bench -- provider.request</c>, <c>catalog.fetch</c>).
/// Chunks are written once, read in order and left to the young generation; nothing is pooled, so a request body still being
/// sent after its response arrived can never be overwritten by another.
/// <para>Not thread-safe: one buffer is written on one thread, then only read.</para>
/// </summary>
internal sealed class ChunkedBuffer : IBufferWriter<byte>, IDisposable
{
    /// <summary>Starts small so short chat requests do not allocate 80 KiB up front, growing up to <see cref="MaxChunkSize"/>.</summary>
    private const int InitialChunkSize = 4 * 1024;

    /// <summary>Below the 85 000-byte large object threshold with room for the array header.</summary>
    private const int MaxChunkSize = 80 * 1024;

    /// <summary>Exact power-of-two <see cref="ArrayPool{T}"/> bucket below the 85 000-byte LOH threshold for pooled buffers.</summary>
    private const int MaxPooledChunkSize = 64 * 1024;

    private readonly bool pooled;
    private readonly List<(byte[] Chunk, int Used)> full = [];
    private byte[] current = [];
    private int used;
    private int nextChunkSize = InitialChunkSize;
    private bool disposed;

    public ChunkedBuffer() : this(pooled: false)
    {
    }

    private ChunkedBuffer(bool pooled)
    {
        this.pooled = pooled;
    }

    /// <summary>
    /// Creates a pooled buffer whose chunks are rented from <see cref="ArrayPool{T}.Shared"/> and returned on
    /// <see cref="Dispose"/>. Use only when the buffer's lifetime is strictly scoped (for example, download + synchronous
    /// parse) and never escapes into an <see cref="HttpContent"/>.
    /// </summary>
    public static ChunkedBuffer CreatePooled() => new(pooled: true);

    /// <summary>The bytes written so far.</summary>
    public long Length { get; private set; }

    /// <summary>
    /// The number of UTF-16 code units the written UTF-8 bytes decode to, without decoding: JavaScript's
    /// <c>string.length</c> for the same JSON, which OpenCode compares against its 2 MB fast-gzip threshold. The buffer
    /// always holds valid UTF-8 (a <see cref="System.Text.Json.Utf8JsonWriter"/> wrote it). Stops as soon as the count
    /// is above <paramref name="stopAfter"/>, which is all a caller testing a threshold needs.
    /// </summary>
    public long Utf16Length(long stopAfter = long.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stopAfter);
        long units = 0;
        for (var i = 0; i < full.Count; i++)
        {
            if (CountUtf16(full[i].Chunk.AsSpan(0, full[i].Used), ref units, stopAfter))
            {
                return units;
            }
        }

        if (used > 0)
        {
            CountUtf16(current.AsSpan(0, used), ref units, stopAfter);
        }

        return units;

        static bool CountUtf16(ReadOnlySpan<byte> span, ref long count, long stopAfter)
        {
            foreach (var value in span)
            {
                // Continuation bytes are not code points; a 4-byte UTF-8 sequence is a surrogate pair (two units).
                if ((value & 0xC0) != 0x80)
                {
                    count += value >= 0xF0 ? 2 : 1;
                    if (count > stopAfter)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    public void Advance(int count)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, current.Length - used);
        used += count;
        Length += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return current.AsMemory(used);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Reserve(sizeHint);
        return current.AsSpan(used);
    }

    /// <summary>
    /// Starts a new chunk when the current one cannot take <paramref name="sizeHint"/> more bytes. A writer asks for its worst
    /// case up front (an escaped string's), so one very large value still gets a chunk of its own size.
    /// </summary>
    private void Reserve(int sizeHint)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var needed = Math.Max(sizeHint, 1);
        if (current.Length - used >= needed)
        {
            return;
        }

        if (used > 0)
        {
            full.Add((current, used));
        }
        else if (pooled && current.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(current);
        }

        var maxChunk = pooled ? MaxPooledChunkSize : MaxChunkSize;
        var size = needed > nextChunkSize
            ? Math.Max(maxChunk, needed)
            : nextChunkSize;
        current = pooled
            ? ArrayPool<byte>.Shared.Rent(size)
            : GC.AllocateUninitializedArray<byte>(size);
        used = 0;
        nextChunkSize = size >= maxChunk
            ? maxChunk
            : Math.Min(nextChunkSize * 4, maxChunk);
    }

    /// <summary>
    /// Reads <paramref name="source"/> to its end. False, with the buffer left partial, as soon as it would exceed
    /// <paramref name="maxBytes"/>: the limit has to hold before the bytes are kept.
    /// </summary>
    public async Task<bool> ReadFromAsync(Stream source, long maxBytes, CancellationToken ct)
    {
        while (true)
        {
            var read = await source.ReadAsync(GetMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return true;
            }

            if (Length + read > maxBytes)
            {
                return false;
            }

            Advance(read);
        }
    }

    /// <summary>The bytes as one sequence over the chunks, for a reader that takes segmented input.</summary>
    public ReadOnlySequence<byte> AsSequence()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (full.Count == 0)
        {
            return new ReadOnlySequence<byte>(current, 0, used);
        }

        var first = new Segment(full[0].Chunk.AsMemory(0, full[0].Used), 0);
        var last = first;
        for (var i = 1; i < full.Count; i++)
        {
            last = last.Append(full[i].Chunk.AsMemory(0, full[i].Used));
        }

        if (used > 0)
        {
            last = last.Append(current.AsMemory(0, used));
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    /// <summary>Writes the bytes to <paramref name="destination"/>, chunk by chunk.</summary>
    public void CopyTo(Stream destination)
    {
        foreach (var (chunk, length) in full)
        {
            destination.Write(chunk, 0, length);
        }

        if (used > 0)
        {
            destination.Write(current, 0, used);
        }
    }

    private async Task CopyToAsync(Stream destination, CancellationToken ct)
    {
        foreach (var (chunk, length) in full)
        {
            await destination.WriteAsync(chunk.AsMemory(0, length), ct).ConfigureAwait(false);
        }

        if (used > 0)
        {
            await destination.WriteAsync(current.AsMemory(0, used), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The bytes as request content, with its length known so the request carries a <c>Content-Length</c>.</summary>
    public HttpContent ToContent()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (pooled)
        {   
            throw new InvalidOperationException("Pooled ChunkedBuffer cannot be wrapped in HttpContent.");
        }

        return new Content(this);
    }

    /// <summary>Returns any pooled chunks to <see cref="ArrayPool{T}.Shared"/>; a no-op for unpooled buffers.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (pooled)
        {
            for (var i = 0; i < full.Count; i++)
            {
                ArrayPool<byte>.Shared.Return(full[i].Chunk);
            }

            if (current.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(current);
            }
        }

        full.Clear();
        current = [];
        used = 0;
        Length = 0;
    }

    /// <summary>Appends bytes, splitting across chunks at <see cref="MaxChunkSize"/> so no chunk reaches the large object heap.</summary>
    public void Write(ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var span = GetSpan(Math.Min(source.Length, MaxChunkSize));
            var count = Math.Min(span.Length, source.Length);
            source[..count].CopyTo(span);
            Advance(count);
            source = source[count..];
        }
    }

    /// <summary>Compresses the buffered bytes into a new gzip buffer without materializing the body as one array.</summary>
    public async Task<ChunkedBuffer> GzipAsync(CompressionLevel level, CancellationToken ct)
    {
        var output = new ChunkedBuffer();
        await using (var gzip = new GZipStream(new BufferStream(output), level, leaveOpen: true))
        {
            await CopyToAsync(gzip, ct).ConfigureAwait(false);
        }

        return output;
    }

    /// <summary>Write-only sink over a buffer, for compression streams that push encoded bytes.</summary>
    private sealed class BufferStream(ChunkedBuffer target) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => target.Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => target.Write(buffer);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            target.Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            target.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    private sealed class Content(ChunkedBuffer body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            body.CopyToAsync(stream, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            body.CopyToAsync(stream, cancellationToken);

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            body.CopyTo(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return true;
        }
    }
}
