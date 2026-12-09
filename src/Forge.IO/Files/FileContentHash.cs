using System.Buffers;
using System.IO.Hashing;

namespace Forge.IO;

/// <summary>
/// The hash the read/write gate compares (<see cref="Abstractions.FileVersion.ContentHash"/>): XxHash64 over a file's raw bytes,
/// computed the same way by <see cref="TextFileReader"/> as it decodes them and here when a record has to be checked against
/// what is on disk.
/// </summary>
/// <remarks>
/// Only one caller reads a whole file for it, and only when the cheap identity (length, modification time) already said the
/// file moved: the hot path pays nothing. 64 KiB blocks keep the read sequential and the allocation one buffer, and a pooled
/// buffer keeps it off the garbage collector.
/// </remarks>
internal static class FileContentHash
{
    private const int BlockBytes = 64 * 1024;

    /// <summary>The hash of <paramref name="path"/>'s bytes as they are now.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be read.</exception>
    public static ulong OfFile(string path)
    {
        using var stream = new FileStream(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.SequentialScan,
                BufferSize = 0,
            });

        var buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            var hash = new XxHash64();
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.Append(buffer.AsSpan(0, read));
            }

            return hash.GetCurrentHashAsUInt64();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
