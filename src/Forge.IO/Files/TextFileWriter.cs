using System.Buffers;
using System.Text;

namespace Forge.IO;

/// <summary>
/// Whole-file and append writes for text, always UTF-8 (preserving a UTF-8 BOM only when <c>utf8Bom</c> is requested)
/// and applying the requested <see cref="TextLineEnding"/> (default LF). The whole-file write goes through
/// <see cref="AtomicFile"/> (temporary file in the same directory, fsync, rename), so a read-only destination is refused
/// and a failed write never leaves a half file; the append is a plain <see cref="FileStream"/> and is not atomic, and it
/// normalizes only its own text. Callers serialize operations on the same path with <see cref="PathGate"/>.
/// </summary>
public static class TextFileWriter
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding Utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
    private static readonly byte[] Utf8BomBytes = [0xEF, 0xBB, 0xBF];

    /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/> (no BOM, LF); returns the bytes written.</summary>
    public static ValueTask<long> WriteAsync(string path, string content, CancellationToken cancellationToken) =>
        WriteAsync(path, content, utf8Bom: false, TextLineEnding.Lf, cancellationToken);

    /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/> using <paramref name="lineEnding"/> and optional UTF-8 BOM; returns the bytes written.</summary>
    public static async ValueTask<long> WriteAsync(
        string path,
        string content,
        bool utf8Bom,
        TextLineEnding lineEnding,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        EnsureDirectory(path);
        content = LineEndings.Apply(LineEndings.Normalize(content), lineEnding);
        var bomLength = utf8Bom ? Utf8BomBytes.Length : 0;
        var byteCount = Utf8.GetByteCount(content);
        var totalBytes = bomLength + byteCount;
        if (totalBytes == 0)
        {
            await AtomicFile.WriteAllBytesAsync(path, ReadOnlyMemory<byte>.Empty, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return 0;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            if (utf8Bom)
            {
                Utf8BomBytes.CopyTo(buffer, 0);
            }

            var written = bomLength + (byteCount > 0 ? Utf8.GetBytes(content, buffer.AsSpan(bomLength)) : 0);
            await AtomicFile.WriteAllBytesAsync(path, buffer.AsMemory(0, written), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return written;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Appends <paramref name="content"/> using <paramref name="lineEnding"/> and <paramref name="encoding"/> to <paramref name="path"/>; returns the bytes written.</summary>
    public static async ValueTask<long> AppendAsync(
        string path,
        string content,
        TextLineEnding lineEnding,
        TextFileEncoding encoding,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        EnsureDirectory(path);
        content = LineEndings.Apply(LineEndings.Normalize(content), lineEnding);
        Encoding targetEncoding = encoding switch
        {
            TextFileEncoding.Utf16Le => Utf16Le,
            TextFileEncoding.Utf16Be => Utf16Be,
            _ => Utf8,
        };
        var byteCount = targetEncoding.GetByteCount(content);
        if (byteCount == 0)
        {
            return 0;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = targetEncoding.GetBytes(content, buffer);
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
            await stream.WriteAsync(buffer.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return written;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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
