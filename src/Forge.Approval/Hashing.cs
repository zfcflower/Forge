using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Forge.Approval;

/// <summary>One plugin dependency as it enters the dependency hash (a NuGet id plus its exact version).</summary>
public sealed record Dependency(string Name, string Version);

/// <summary>
/// Stable SHA-256 helpers for the approval engine. Source text is normalized (CRLF and lone CR become LF, one
/// trailing newline is dropped) so an editor or OS that rewrites line endings does not invalidate an approval.
/// Every result is lowercase hex.
/// </summary>
public static class Hashing
{
    private const int StackUtf8Limit = 512;

    /// <summary>Hash of plugin source after <see cref="NormalizeSource"/>.</summary>
    public static string SourceHash(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var span = source.AsSpan();
        if (!span.Contains('\r'))
        {
            if (span.Length > 0 && span[^1] == '\n')
            {
                span = span[..^1];
            }

            return Sha256Hex(span);
        }

        // Normalize CRLF and lone CR to LF in a single pass into a pooled char buffer so hashing avoids two
        // intermediate full-source string allocations.
        var rented = ArrayPool<char>.Shared.Rent(span.Length);
        try
        {
            var written = NormalizeInto(span, rented);
            return Sha256Hex(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Canonical dependency hash: entries are ordered by name then version (ordinal), duplicate entries collapse,
    /// and each entry is written as <c>name@version</c> separated by a newline.
    /// </summary>
    public static string DependencyHash(IEnumerable<Dependency> dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);

        var capacity = dependencies switch
        {
            ICollection<Dependency> collection => collection.Count,
            IReadOnlyCollection<Dependency> readOnly => readOnly.Count,
            _ => 0,
        };
        var entries = capacity > 0 ? new List<Dependency>(capacity) : new List<Dependency>();
        foreach (var dependency in dependencies)
        {
            ArgumentNullException.ThrowIfNull(dependency);
            entries.Add(dependency);
        }

        if (entries.Count == 0)
        {
            return Sha256Hex(ReadOnlySpan<char>.Empty);
        }

        entries.Sort(CompareDependencies);

        var maxBytes = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            maxBytes += Encoding.UTF8.GetMaxByteCount(entry.Name.Length)
                + Encoding.UTF8.GetMaxByteCount(entry.Version.Length)
                + 2; // '@' and optional '\n'
        }

        byte[]? rented = null;
        Span<byte> buffer = maxBytes <= StackUtf8Limit
            ? stackalloc byte[StackUtf8Limit]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var offset = 0;
            Dependency? previous = null;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (previous is not null &&
                    string.Equals(previous.Name, entry.Name, StringComparison.Ordinal) &&
                    string.Equals(previous.Version, entry.Version, StringComparison.Ordinal))
                {
                    continue;
                }

                if (offset != 0)
                {
                    buffer[offset++] = (byte)'\n';
                }

                offset += Encoding.UTF8.GetBytes(entry.Name, buffer[offset..]);
                buffer[offset++] = (byte)'@';
                offset += Encoding.UTF8.GetBytes(entry.Version, buffer[offset..]);
                previous = entry;
            }

            return Sha256HexBytes(buffer[..offset]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>The single hash an approval covers: source, dependencies and the SDK version they compile against.</summary>
    public static string ApprovalFingerprint(string sourceHash, string dependencyHash, string sdkVersion)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        ComputeApprovalDigest(sourceHash, dependencyHash, sdkVersion, digest);
        return Convert.ToHexStringLower(digest);
    }

    internal static bool ApprovalFingerprintEquals(
        string? expectedHex,
        string sourceHash,
        string dependencyHash,
        string sdkVersion)
    {
        if (expectedHex is not { Length: SHA256.HashSizeInBytes * 2 })
        {
            return false;
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        ComputeApprovalDigest(sourceHash, dependencyHash, sdkVersion, digest);
        Span<char> actualHex = stackalloc char[SHA256.HashSizeInBytes * 2];
        Convert.TryToHexStringLower(digest, actualHex, out _);
        return expectedHex.AsSpan().SequenceEqual(actualHex);
    }

    private static void ComputeApprovalDigest(
        string sourceHash,
        string dependencyHash,
        string sdkVersion,
        Span<byte> digest)
    {
        ArgumentNullException.ThrowIfNull(sourceHash);
        ArgumentNullException.ThrowIfNull(dependencyHash);
        ArgumentNullException.ThrowIfNull(sdkVersion);

        var maxBytes = Encoding.UTF8.GetMaxByteCount(sourceHash.Length)
            + Encoding.UTF8.GetMaxByteCount(dependencyHash.Length)
            + Encoding.UTF8.GetMaxByteCount(sdkVersion.Length)
            + 2;

        byte[]? rented = null;
        Span<byte> buffer = maxBytes <= StackUtf8Limit
            ? stackalloc byte[StackUtf8Limit]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var offset = Encoding.UTF8.GetBytes(sourceHash, buffer);
            buffer[offset++] = (byte)'\n';
            offset += Encoding.UTF8.GetBytes(dependencyHash, buffer[offset..]);
            buffer[offset++] = (byte)'\n';
            offset += Encoding.UTF8.GetBytes(sdkVersion, buffer[offset..]);
            SHA256.HashData(buffer[..offset], digest);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Line-ending and trailing-newline normalization applied before hashing source text.</summary>
    public static string NormalizeSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = source.Contains('\r')
            ? source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            : source;
        return normalized.EndsWith('\n') ? normalized[..^1] : normalized;
    }

    private static int NormalizeInto(ReadOnlySpan<char> source, Span<char> destination)
    {
        // Use vectorized IndexOf('\r') + CopyTo chunks so CRLF/CR normalization beats two-pass string.Replace
        // in both latency and allocations.
        var written = 0;
        var remaining = source;
        while (!remaining.IsEmpty)
        {
            var cr = remaining.IndexOf('\r');
            if (cr < 0)
            {
                remaining.CopyTo(destination[written..]);
                written += remaining.Length;
                break;
            }

            if (cr > 0)
            {
                remaining[..cr].CopyTo(destination[written..]);
                written += cr;
            }

            destination[written++] = '\n';
            var advance = cr + 1 < remaining.Length && remaining[cr + 1] == '\n' ? cr + 2 : cr + 1;
            remaining = remaining[advance..];
        }

        if (written > 0 && destination[written - 1] == '\n')
        {
            written--;
        }

        return written;
    }

    private static int CompareDependencies(Dependency left, Dependency right)
    {
        var byName = string.CompareOrdinal(left.Name, right.Name);
        return byName != 0 ? byName : string.CompareOrdinal(left.Version, right.Version);
    }

    private static string Sha256Hex(ReadOnlySpan<char> text)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = null;
        Span<byte> buffer = maxBytes <= StackUtf8Limit
            ? stackalloc byte[StackUtf8Limit]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes));
        try
        {
            var written = Encoding.UTF8.GetBytes(text, buffer);
            return Sha256HexBytes(buffer[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static string Sha256HexBytes(ReadOnlySpan<byte> utf8)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(utf8, digest);
        return Convert.ToHexStringLower(digest);
    }
}
