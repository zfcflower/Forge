using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Core.Providers;

internal static class PdfPassword
{
    private const string FileKeyPaddingHex = "28bf4e5e4e758a4164004e56fffa01082e2e00b6d0683e802f0ca9fe6453697a";

    private static readonly byte[] Padding = Convert.FromHexString(FileKeyPaddingHex);

    private const int MaxParseDepth = 64;

    private static readonly Regex NumberPattern = new(@"^[+-]?(\d+\.?\d*|\.\d+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Checks a base64-encoded PDF without materializing its decoded bytes (or the Latin-1 text of the whole file):
    /// decode in bounded blocks only far enough to see whether the <c>/Encrypt</c> marker exists, and run the full
    /// parser only for the encrypted file that actually needs it.
    /// </summary>
    public static bool NeedsPassword(string base64)
    {
        ArgumentNullException.ThrowIfNull(base64);
        return ContainsEncryptMarker(base64) && NeedsPassword(DecodeBase64(base64));
    }

    /// <summary>
    /// Checks a raw stored PDF stream: scans the bytes for the <c>/Encrypt</c> marker without decoding or copying the whole
    /// file, and only reads the complete bytes when the marker is present and the security dictionary has to be parsed.
    /// </summary>
    public static bool NeedsPassword(Stream stream, long expectedBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ReadOnlySpan<byte> marker = "/Encrypt"u8;
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            var carry = 0;
            var found = false;
            while (true)
            {
                var read = stream.Read(buffer, carry, buffer.Length - carry);
                if (read == 0)
                {
                    break;
                }

                var total = carry + read;
                if (buffer.AsSpan(0, total).IndexOf(marker) >= 0)
                {
                    found = true;
                    break;
                }

                carry = Math.Min(marker.Length - 1, total);
                Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
            }

            if (!found)
            {
                return false;
            }

            if (expectedBytes <= 0 || expectedBytes > int.MaxValue || !stream.CanSeek)
            {
                return false;
            }

            stream.Position = 0;
            var bytes = new byte[(int)expectedBytes];
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read == 0)
                {
                    return false;
                }

                offset += read;
            }

            return stream.ReadByte() == -1 && NeedsPassword(bytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool ContainsEncryptMarker(string base64)
    {
        ReadOnlySpan<byte> marker = "/Encrypt"u8;
        Span<char> chars = stackalloc char[4096];
        Span<byte> decoded = stackalloc byte[3072];
        Span<byte> combined = stackalloc byte[3079];
        Span<byte> carry = stackalloc byte[8];
        var charCount = 0;
        var carryLength = 0;
        foreach (var c in base64)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            chars[charCount++] = c;
            if (charCount < chars.Length)
            {
                continue;
            }

            if (!Convert.TryFromBase64Chars(chars, decoded, out var byteCount))
            {
                // Keep the invalid-input contract of the full decode: malformed base64 still throws FormatException.
                _ = DecodeBase64(base64);
                return false;
            }

            if (SearchDecodedBlock(marker, decoded[..byteCount], carry, ref carryLength, combined))
            {
                return true;
            }

            charCount = 0;
        }

        if (charCount > 0)
        {
            if (!Convert.TryFromBase64Chars(chars[..charCount], decoded, out var byteCount))
            {
                _ = DecodeBase64(base64);
                return false;
            }

            return SearchDecodedBlock(marker, decoded[..byteCount], carry, ref carryLength, combined);
        }

        return false;
    }

    private static bool SearchDecodedBlock(
        ReadOnlySpan<byte> marker,
        ReadOnlySpan<byte> block,
        Span<byte> carry,
        ref int carryLength,
        Span<byte> combined)
    {
        carry[..carryLength].CopyTo(combined);
        block.CopyTo(combined[carryLength..]);
        var total = carryLength + block.Length;
        if (combined[..total].IndexOf(marker) >= 0)
        {
            return true;
        }

        carryLength = Math.Min(marker.Length - 1, total);
        combined.Slice(total - carryLength, carryLength).CopyTo(carry);
        return false;
    }

    private static byte[] DecodeBase64(string value)
    {
        var hasWhitespace = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                hasWhitespace = true;
                break;
            }
        }

        if (!hasWhitespace)
        {
            return Convert.FromBase64String(value);
        }

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(c);
            }
        }

        return Convert.FromBase64String(builder.ToString());
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "The PDF standard security handler's revision 2-4 empty-password check is defined with MD5.")]
    public static bool NeedsPassword(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0 || bytes.AsSpan().IndexOf("/Encrypt"u8) < 0)
        {
            return false;
        }

        var text = Encoding.Latin1.GetString(bytes);
        var encrypt = EncryptDictionary(text);
        if (encrypt is null)
        {
            return false;
        }

        if (encrypt.TryGetValue("Filter", out var filter)
            && filter is PdfName { Value: var filterName }
            && filterName != "/Standard")
        {
            // Public-key handlers open only with the recipient's certificate.
            return true;
        }

        if (!encrypt.TryGetValue("R", out var revisionValue)
            || revisionValue is not PdfNumber { Value: var revisionNumber }
            || !encrypt.TryGetValue("O", out var ownerValue)
            || ownerValue is not PdfBytes { Value: var owner }
            || !encrypt.TryGetValue("U", out var userValue)
            || userValue is not PdfBytes { Value: var user })
        {
            return false;
        }

        if (revisionNumber >= 5)
        {
            if (user.Length < 40 || owner.Length < 32)
            {
                return false;
            }

            var expected = Hardened(user.AsSpan(32, 8).ToArray(), revisionNumber);
            return !user.AsSpan(0, 32).SequenceEqual(expected.AsSpan(0, 32));
        }

        var idValue = LastValue(text, "ID", value => value is PdfArray { Items.Count: > 0 } array && array.Items[0] is PdfBytes);
        var id = idValue is PdfArray { Items.Count: > 0 } idArray && idArray.Items[0] is PdfBytes { Value: var firstId }
            ? firstId
            : [];

        var version = encrypt.TryGetValue("V", out var versionValue) && versionValue is PdfNumber { Value: var versionNumber }
            ? versionNumber
            : (double?)null;
        var length = encrypt.TryGetValue("Length", out var lengthValue) && lengthValue is PdfNumber { Value: var lengthNumber }
            ? lengthNumber
            : (double?)null;
        var permissions = encrypt.TryGetValue("P", out var permissionValue) && permissionValue is PdfNumber { Value: var permissionNumber }
            ? permissionNumber
            : (double?)null;
        var metadata = !(encrypt.TryGetValue("EncryptMetadata", out var metadataValue)
                         && metadataValue is PdfBool { Value: false });

        var keyLength = version == 4 || (version is { } v && Math.Abs(v - 4) < double.Epsilon)
            ? 16
            : (Math.Abs(revisionNumber - 2) < double.Epsilon || length is null)
                ? 5
                : (int)(length.Value / 8);
        if (keyLength <= 0)
        {
            keyLength = 5;
        }

        var key = FileKey(owner, permissions, id, revisionNumber, keyLength, metadata);
        if (Math.Abs(revisionNumber - 2) < double.Epsilon)
        {
            if (user.Length < 32)
            {
                return false;
            }

            return !Rc4(key, Padding).AsSpan(0, 32).SequenceEqual(user.AsSpan(0, 32));
        }

        var checkInput = new byte[Padding.Length + id.Length];
        Padding.CopyTo(checkInput, 0);
        id.CopyTo(checkInput, Padding.Length);
        var check = MD5.HashData(checkInput);
        for (var round = 0; round < 20; round++)
        {
            var roundKey = new byte[key.Length];
            for (var index = 0; index < key.Length; index++)
            {
                roundKey[index] = (byte)(key[index] ^ round);
            }

            check = Rc4(roundKey, check);
        }

        if (user.Length < 16)
        {
            return false;
        }

        return !check.AsSpan(0, 16).SequenceEqual(user.AsSpan(0, 16));
    }

    private static PdfDictionary? EncryptDictionary(string text)
    {
        var value = LastValue(text, "Encrypt", accept: null);
        if (value is PdfDictionary dictionary)
        {
            return dictionary;
        }

        if (value is not PdfRef reference)
        {
            return null;
        }

        var pattern = $@"(?<![0-9]){reference.ObjectNumber}\s+{reference.Generation}\s+obj(?![A-Za-z0-9])";
        var matches = Regex.Matches(text, pattern, RegexOptions.CultureInvariant);
        if (matches.Count == 0)
        {
            return null;
        }

        var match = matches[^1];
        var parsed = Parse(text, match.Index + match.Length, 0);
        return parsed?.Value as PdfDictionary;
    }

    private static PdfValue? LastValue(string text, string key, Func<PdfValue?, bool>? accept)
    {
        var needle = "/" + key;
        var matches = new List<int>();
        for (var index = 0; index + needle.Length <= text.Length;)
        {
            var found = text.IndexOf(needle, index, StringComparison.Ordinal);
            if (found < 0)
            {
                break;
            }

            var after = found + needle.Length;
            if (after >= text.Length || !IsWordCharacter(text[after]))
            {
                matches.Add(found);
            }

            index = found + 1;
        }

        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var value = Parse(text, matches[i] + needle.Length, 0)?.Value;
            if (accept is null || accept(value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool IsWordCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c == '#';

    private static byte[] Hardened(byte[] salt, double revisionNumber)
    {
        var key = SHA256.HashData(salt);
        if (Math.Abs(revisionNumber - 5) < double.Epsilon)
        {
            return key;
        }

        var last = (byte)0;
        for (var round = 0; round < 64 || last > round - 32; round++)
        {
            using var aes = Aes.Create();
            aes.Key = key.AsSpan(0, 16).ToArray();
            var plaintext = new byte[key.Length * 64];
            for (var index = 0; index < 64; index++)
            {
                key.CopyTo(plaintext, index * key.Length);
            }

            var encrypted = aes.EncryptCbc(plaintext, key.AsSpan(16, 16), PaddingMode.None);
            var sum = 0;
            for (var index = 0; index < 16; index++)
            {
                sum += encrypted[index];
            }

            key = (sum % 3) switch
            {
                0 => SHA256.HashData(encrypted),
                1 => SHA384.HashData(encrypted),
                _ => SHA512.HashData(encrypted),
            };
            last = encrypted[^1];
        }

        return key.AsSpan(0, 32).ToArray();
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms",
        Justification = "ISO 32000-1 Algorithm 2 key derivation for PDF encryption is defined with MD5.")]
    private static byte[] FileKey(
        byte[] owner,
        double? permissions,
        byte[] id,
        double revisionNumber,
        int length,
        bool metadata)
    {
        var permissionBytes = new byte[4];
        var permission = permissions is { } value ? unchecked((int)(long)Math.Truncate(value)) : 0;
        BinaryPrimitives.WriteInt32LittleEndian(permissionBytes, permission);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        hash.AppendData(Padding);
        hash.AppendData(owner, 0, Math.Min(32, owner.Length));
        hash.AppendData(permissionBytes);
        hash.AppendData(id);
        if (revisionNumber >= 4 && !metadata)
        {
            hash.AppendData([0xFF, 0xFF, 0xFF, 0xFF]);
        }

        var digest = hash.GetHashAndReset();
        var keyLength = Math.Clamp(length, 1, digest.Length);
        var key = digest.AsSpan(0, keyLength).ToArray();
        if (revisionNumber < 3)
        {
            return key;
        }

        for (var round = 0; round < 50; round++)
        {
            key = MD5.HashData(key).AsSpan(0, keyLength).ToArray();
        }

        return key;
    }

    private static byte[] Rc4(byte[] key, byte[] data)
    {
        var state = new byte[256];
        for (var index = 0; index < 256; index++)
        {
            state[index] = (byte)index;
        }

        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + state[i] + key[i % key.Length]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
        }

        var output = new byte[data.Length];
        for (int index = 0, i = 0, j = 0; index < data.Length; index++)
        {
            i = (i + 1) & 255;
            j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            output[index] = (byte)(data[index] ^ state[(state[i] + state[j]) & 255]);
        }

        return output;
    }

    private static Parsed? Parse(string text, int start, int depth)
    {
        if (depth > MaxParseDepth)
        {
            return null;
        }

        var index = Skip(text, start);
        if (index >= text.Length)
        {
            return null;
        }

        var ch = text[index];
        if (ch == '<' && index + 1 < text.Length && text[index + 1] == '<')
        {
            var map = new Dictionary<string, PdfValue?>(StringComparer.Ordinal);
            var at = Skip(text, index + 2);
            while (at < text.Length && !(text[at] == '>' && at + 1 < text.Length && text[at + 1] == '>'))
            {
                var key = Parse(text, at, depth + 1);
                if (key?.Value is not PdfName { Value: var name } || !name.StartsWith('/'))
                {
                    return null;
                }

                var value = Parse(text, key.End, depth + 1);
                if (value is null)
                {
                    return null;
                }

                map[name[1..]] = value.Value;
                at = Skip(text, value.End);
            }

            return new Parsed(new PdfDictionary(map), at + 2);
        }

        if (ch == '<')
        {
            var close = text.IndexOf('>', index);
            if (close < 0)
            {
                return null;
            }

            var hex = new StringBuilder(close - index - 1);
            for (var at = index + 1; at < close; at++)
            {
                if (char.IsAsciiHexDigit(text[at]))
                {
                    hex.Append(text[at]);
                }
            }

            if (hex.Length % 2 == 1)
            {
                hex.Append('0');
            }

            var bytes = hex.Length == 0 ? [] : Convert.FromHexString(hex.ToString());
            return new Parsed(new PdfBytes(bytes), close + 1);
        }

        if (ch == '(')
        {
            return Literal(text, index);
        }

        if (ch == '[')
        {
            var items = new List<PdfValue?>();
            var at = Skip(text, index + 1);
            while (at < text.Length && text[at] != ']')
            {
                var item = Parse(text, at, depth + 1);
                if (item is null)
                {
                    return null;
                }

                items.Add(item.Value);
                at = Skip(text, item.End);
            }

            return new Parsed(new PdfArray(items), at + 1);
        }

        var tokenEnd = index;
        if (text[tokenEnd] == '/')
        {
            tokenEnd++;
        }

        while (tokenEnd < text.Length && !IsTokenBoundary(text[tokenEnd]))
        {
            tokenEnd++;
        }

        var token = text[index..tokenEnd];
        if (token.Length == 0)
        {
            return null;
        }

        if (token[0] == '/')
        {
            return new Parsed(new PdfName(token), tokenEnd);
        }

        if (token == "true")
        {
            return new Parsed(new PdfBool(true), tokenEnd);
        }

        if (token == "false")
        {
            return new Parsed(new PdfBool(false), tokenEnd);
        }

        if (!NumberPattern.IsMatch(token))
        {
            return new Parsed(null, tokenEnd);
        }

        if (token.All(char.IsAsciiDigit)
            && TryReference(text, tokenEnd, out var generation, out var referenceEnd))
        {
            return new Parsed(new PdfRef(token, generation), referenceEnd);
        }

        return new Parsed(
            new PdfNumber(double.Parse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)),
            tokenEnd);
    }

    private static bool TryReference(string text, int end, out int generation, out int referenceEnd)
    {
        generation = 0;
        referenceEnd = end;
        var at = end;
        var whitespace = 0;
        while (at < text.Length && IsWhitespace(text[at]))
        {
            at++;
            whitespace++;
        }

        if (whitespace == 0)
        {
            return false;
        }

        var generationStart = at;
        while (at < text.Length && char.IsAsciiDigit(text[at]))
        {
            at++;
        }

        if (at == generationStart)
        {
            return false;
        }

        var generationText = text[generationStart..at];
        whitespace = 0;
        while (at < text.Length && IsWhitespace(text[at]))
        {
            at++;
            whitespace++;
        }

        if (whitespace == 0 || at >= text.Length || text[at] != 'R')
        {
            return false;
        }

        var after = at + 1;
        if (after < text.Length && !IsTokenBoundary(text[after]))
        {
            return false;
        }

        if (!int.TryParse(generationText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out generation))
        {
            return false;
        }

        referenceEnd = after;
        return true;
    }

    private static Parsed? Literal(string text, int start)
    {
        var bytes = new List<byte>();
        var depth = 1;
        for (var at = start + 1; at < text.Length; at++)
        {
            var ch = text[at];
            if (ch == ')' && --depth == 0)
            {
                return new Parsed(new PdfBytes([.. bytes]), at + 1);
            }

            if (ch == '(')
            {
                depth++;
            }

            if (ch != '\\')
            {
                bytes.Add((byte)ch);
                continue;
            }

            var nextIndex = ++at;
            if (nextIndex >= text.Length)
            {
                return null;
            }

            var next = text[nextIndex];
            if (next is >= '0' and <= '7')
            {
                var octal = 1;
                while (octal < 3 && nextIndex + octal < text.Length && text[nextIndex + octal] is >= '0' and <= '7')
                {
                    octal++;
                }

                bytes.Add((byte)(Convert.ToInt32(text.Substring(nextIndex, octal), 8) & 255));
                at += octal - 1;
                continue;
            }

            if (next == '\r' && nextIndex + 1 < text.Length && text[nextIndex + 1] == '\n')
            {
                at++;
                continue;
            }

            if (next is '\r' or '\n')
            {
                continue;
            }

            bytes.Add(next switch
            {
                'n' => 10,
                'r' => 13,
                't' => 9,
                'b' => 8,
                'f' => 12,
                _ => (byte)next,
            });
        }

        return null;
    }

    private static int Skip(string text, int start)
    {
        var at = start;
        while (at < text.Length)
        {
            if (IsWhitespace(text[at]))
            {
                at++;
                continue;
            }

            if (text[at] != '%')
            {
                return at;
            }

            while (at < text.Length && text[at] is not ('\n' or '\r'))
            {
                at++;
            }
        }

        return at;
    }

    private static bool IsWhitespace(char c) => c is '\0' or '\t' or '\n' or '\f' or '\r' or ' ';

    private static bool IsTokenBoundary(char c) => IsWhitespace(c) || c is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    private sealed record Parsed(PdfValue? Value, int End);

    private abstract record PdfValue;

    private sealed record PdfName(string Value) : PdfValue;

    private sealed record PdfNumber(double Value) : PdfValue;

    private sealed record PdfBool(bool Value) : PdfValue;

    private sealed record PdfBytes(byte[] Value) : PdfValue;

    private sealed record PdfArray(List<PdfValue?> Items) : PdfValue;

    private sealed record PdfDictionary(Dictionary<string, PdfValue?> Map) : PdfValue
    {
        public bool TryGetValue(string key, out PdfValue? value) => Map.TryGetValue(key, out value);
    }

    private sealed record PdfRef(string ObjectNumber, int Generation) : PdfValue;
}
