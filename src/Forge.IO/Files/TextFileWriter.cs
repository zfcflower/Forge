using System.Buffers;
using System.Text;

namespace Forge.IO;

/// <summary>
/// Whole-file and append writes for text, in the file's own encoding (UTF-8 with an optional BOM, UTF-16LE/BE with their
/// BOM, GBK or Windows-1252) and exactly the characters given: text the encoding cannot store is an error, never a
/// replacement character. The whole-file write goes through <see cref="AtomicFile"/> (temporary file in the same
/// directory, fsync, rename), so a read-only destination is refused and a failed write never leaves a half file; the
/// append is a plain <see cref="FileStream"/> and is not atomic, and it normalizes only its own text. Callers serialize
/// operations on the same path with <see cref="PathGate"/>.
/// </summary>
public static class TextFileWriter
{
    private static readonly byte[] Utf8BomBytes = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LeBomBytes = [0xFF, 0xFE];
    private static readonly byte[] Utf16BeBomBytes = [0xFE, 0xFF];

    /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/> exactly as given, in UTF-8 without a BOM; returns the bytes written.</summary>
    public static ValueTask<long> WriteAsync(string path, string content, CancellationToken cancellationToken) =>
        WriteAsync(path, content, TextFileEncoding.Utf8, utf8Bom: false, cancellationToken);

    /// <summary>
    /// Atomically replaces <paramref name="path"/> with <paramref name="content"/> in <paramref name="encoding"/> and
    /// exactly as given - line endings included; returns the bytes written. UTF-16 is always written with its BOM (that
    /// is how it is recognised); <paramref name="utf8Bom"/> is its own BOM and applies to UTF-8 only.
    /// </summary>
    /// <exception cref="TextNotEncodableException">The text holds a character the encoding cannot store.</exception>
    public static async ValueTask<long> WriteAsync(
        string path,
        string content,
        TextFileEncoding encoding,
        bool utf8Bom,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var codec = TextCodecs.Of(encoding);
        var bom = BomFor(encoding, utf8Bom);
        var byteCount = ByteCount(codec, encoding, content);
        var totalBytes = bom.Length + byteCount;
        if (totalBytes == 0)
        {
            EnsureDirectory(path);
            await AtomicFile.WriteAllBytesAsync(path, ReadOnlyMemory<byte>.Empty, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return 0;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            bom.CopyTo(buffer, 0);
            codec.GetBytes(content, buffer.AsSpan(bom.Length));
            EnsureDirectory(path);
            await AtomicFile.WriteAllBytesAsync(path, buffer.AsMemory(0, totalBytes), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return totalBytes;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Appends <paramref name="content"/> in <paramref name="encoding"/> to <paramref name="path"/>; returns the bytes written.</summary>
    /// <exception cref="TextNotEncodableException">The text holds a character the encoding cannot store.</exception>
    public static async ValueTask<long> AppendAsync(
        string path,
        string content,
        TextFileEncoding encoding,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var codec = TextCodecs.Of(encoding);
        var byteCount = ByteCount(codec, encoding, content);
        if (byteCount == 0)
        {
            return 0;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            codec.GetBytes(content, buffer);
            EnsureDirectory(path);
            await using var stream = new FileStream(
                path,
                new FileStreamOptions
                {
                    Mode = FileMode.Append,
                    Access = FileAccess.Write,
                    Share = FileShare.Read,
                    Options = FileOptions.Asynchronous,
                    BufferSize = 0,
                });
            await stream.WriteAsync(buffer.AsMemory(0, byteCount), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return byteCount;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The BOM bytes <paramref name="encoding"/> is written with; UTF-16 always carries its BOM.</summary>
    private static byte[] BomFor(TextFileEncoding encoding, bool utf8Bom) => encoding switch
    {
        TextFileEncoding.Utf16Le => Utf16LeBomBytes,
        TextFileEncoding.Utf16Be => Utf16BeBomBytes,
        TextFileEncoding.Utf8 when utf8Bom => Utf8BomBytes,
        _ => [],
    };

    /// <summary>The encoded size of <paramref name="content"/>, refusing a character the encoding cannot store.</summary>
    private static int ByteCount(Encoding codec, TextFileEncoding encoding, string content)
    {
        try
        {
            return codec.GetByteCount(content);
        }
        catch (EncoderFallbackException failure)
        {
            throw TextNotEncodableException.From(encoding, failure);
        }
    }

    private static void EnsureDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
