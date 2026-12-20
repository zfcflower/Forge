using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Forge.Scripting;

/// <summary>Normalizes script source before hashing it.</summary>
internal static class RequestIdentity
{
    public static string SourceHash(string? source) => Hashing.Sha256Hex(Normalize(source));

    public static string Normalize(string? source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return string.Empty;
        }

        var start = source[0] == '\uFEFF' ? 1 : 0;
        var span = source.AsSpan(start);
        string normalized;
        if (span.IndexOf('\r') < 0)
        {
            normalized = start == 0 ? source : span.ToString();
        }
        else
        {
            var builder = new StringBuilder(source.Length);
            for (var i = start; i < source.Length; i++)
            {
                var c = source[i];
                if (c == '\r')
                {
                    builder.Append('\n');
                    if (i + 1 < source.Length && source[i + 1] == '\n')
                    {
                        i++;
                    }
                }
                else
                {
                    builder.Append(c);
                }
            }

            normalized = builder.ToString();
        }

        return normalized.Length > 0 && normalized[^1] == '\n' ? normalized[..^1] : normalized;
    }
}

/// <summary>Length-prefixed hash fields for cache and surface fingerprints.</summary>
internal static class Hashing
{
    public static string Sha256Hex(string text)
    {
        var max = Encoding.UTF8.GetMaxByteCount(text.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(max);
        try
        {
            var written = Encoding.UTF8.GetBytes(text.AsSpan(), buffer);
            return Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, written)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public sealed class Builder
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        private byte[] buffer = new byte[256];

        public void Add(string field)
        {
            var required = Encoding.UTF8.GetMaxByteCount(field.Length) + 4;
            if (buffer.Length < required)
            {
                Array.Resize(ref buffer, required);
            }

            BinaryPrimitives.WriteInt32LittleEndian(buffer, field.Length);
            var written = Encoding.UTF8.GetBytes(field.AsSpan(), buffer.AsSpan(4));
            hash.AppendData(buffer, 0, written + 4);
        }

        public string Finish()
        {
            try
            {
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            finally
            {
                hash.Dispose();
            }
        }
    }
}
