using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Forge.App.Services;

/// <summary>
/// The temp files FORGE hands to something that opens files: a preview tab, the OS application behind "open externally", a
/// picture the preview steps through. Everything inline in a message (a chat picture, an attachment, a stored report) has to
/// become a file first, so it lands under one folder of its own, named by a hash of its content — the same content always
/// reaches the same path, so a second click reuses the file instead of piling up copies — and each run sweeps what earlier
/// runs left behind.
/// </summary>
internal static class TempFiles
{
    /// <summary>The folders already swept by this run: one pass each, the first time anything is written to them.</summary>
    private static readonly HashSet<string> Swept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder under the temp directory that one feature owns; nothing else writes there.</summary>
    internal static string Folder(string name) => Path.Combine(Path.GetTempPath(), name);

    /// <summary>
    /// The path for <paramref name="key"/> in <paramref name="folder"/>: the key's hash, then <paramref name="suffix"/> — the
    /// reader's own name for the file, extension included, since that is what a preview and the OS read. Written once.
    /// Callers clean <paramref name="suffix"/> to a bare file name first.
    /// </summary>
    internal static string PathFor(string folder, string key, string suffix)
    {
        var hash = HashKey(key);
        return Path.Combine(folder, suffix.Length == 0 ? hash : hash + "-" + suffix);
    }

    /// <summary>
    /// Streams a '|'-separated multi-part key into SHA-256 without concatenating giant strings (such as multi-megabyte
    /// base64 attachments) or allocating a full-length UTF-8 buffer on the LOH. Produces the exact same hash as
    /// <see cref="PathFor(string, string, string)"/> on <c>string.Join('|', parts)</c>.
    /// </summary>
    internal static string PathForParts(string folder, string suffix, params ReadOnlySpan<string> parts)
    {
        var hash = HashParts(parts);
        return Path.Combine(folder, suffix.Length == 0 ? hash : hash + "-" + suffix);
    }

    private static string HashKey(string key) => HashParts([key]);

    private static string HashParts(ReadOnlySpan<string> parts)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var encoder = Encoding.UTF8.GetEncoder();
        ReadOnlySpan<byte> separator = [(byte)'|'];
        try
        {
            for (var index = 0; index < parts.Length; index++)
            {
                if (index > 0)
                {
                    hasher.AppendData(separator);
                }

                var remaining = parts[index].AsSpan();
                while (!remaining.IsEmpty)
                {
                    encoder.Convert(remaining, buffer, flush: false, out var charsUsed, out var bytesUsed, out _);
                    if (bytesUsed > 0)
                    {
                        hasher.AppendData(buffer, 0, bytesUsed);
                    }

                    remaining = remaining[charsUsed..];
                }

                encoder.Convert([], buffer, flush: true, out _, out var flushed, out _);
                if (flushed > 0)
                {
                    hasher.AppendData(buffer, 0, flushed);
                }

                encoder.Reset();
            }

            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            hasher.GetHashAndReset(digest);
            return Convert.ToHexStringLower(digest)[..16];
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Whether the file is already there, so a caller can skip decoding and writing the same bytes again.</summary>
    internal static bool Exists(string path) => File.Exists(path);

    /// <summary>
    /// Once per run and folder: removes what earlier runs left that is over a week old, so the temp directory does not grow
    /// with every click. A folder that cannot be listed or a file that cannot be deleted is the OS's business, never the
    /// caller's — the write that follows matters more.
    /// </summary>
    internal static void Sweep(string folder)
    {
        lock (Swept)
        {
            if (!Swept.Add(folder))
            {
                return;
            }
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7))
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // An expired temp file that cannot be deleted goes on the next sweep.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A locked temp entry is skipped; the sweep is housekeeping, not an assertion about the disk.
        }
    }
}
