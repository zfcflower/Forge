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

    public ref struct Builder
    {
        private IncrementalHash? hash;
        private byte[]? buffer;

        public Builder()
        {
            hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            buffer = ArrayPool<byte>.Shared.Rent(256);
        }

        public void Add(string field) => Add(field.AsSpan());

        public void Add(int value)
        {
            Span<char> chars = stackalloc char[16];
            if (!value.TryFormat(chars, out var written, provider: System.Globalization.CultureInfo.InvariantCulture))
            {
                Add(value.ToString(System.Globalization.CultureInfo.InvariantCulture).AsSpan());
                return;
            }

            Add(chars[..written]);
        }

        public void Add(scoped ReadOnlySpan<char> field)
        {
            var required = Encoding.UTF8.GetMaxByteCount(field.Length) + 4;
            var current = buffer!;
            if (current.Length < required)
            {
                var grown = ArrayPool<byte>.Shared.Rent(required);
                ArrayPool<byte>.Shared.Return(current);
                buffer = current = grown;
            }

            BinaryPrimitives.WriteInt32LittleEndian(current, field.Length);
            var written = Encoding.UTF8.GetBytes(field, current.AsSpan(4));
            hash!.AppendData(current, 0, written + 4);
        }

        public string Finish()
        {
            try
            {
                Span<byte> digest = stackalloc byte[32];
                hash!.GetHashAndReset(digest);
                return Convert.ToHexStringLower(digest);
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            var ownedHash = hash;
            hash = null;
            ownedHash?.Dispose();

            var ownedBuffer = buffer;
            buffer = null;
            if (ownedBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(ownedBuffer);
            }
        }
    }
}
