using System.Buffers.Text;
using System.Text;

namespace Forge.App.ViewModels.Preview;

/// <summary>
/// The parsed fields of a Git LFS pointer file. Every field is optional: a pointer that lacks the <c>size</c> line (or
/// one that was truncated by the peek) still previews with what it has.
/// </summary>
internal readonly record struct LfsPointer(string? Oid, long? Size, string? Version)
{
    public bool HasOid => !string.IsNullOrEmpty(Oid);

    public bool HasSize => Size is not null;

    public bool HasVersion => !string.IsNullOrEmpty(Version);
}

/// <summary>Reads the three pointer lines (<c>version</c>, <c>oid sha256:…</c>, <c>size</c>) from the first bytes.</summary>
internal static class LfsPointerParser
{
    public static LfsPointer Parse(ReadOnlySpan<byte> firstBytes)
    {
        string? oid = null;
        long? size = null;
        string? version = null;
        var remaining = firstBytes;
        while (!remaining.IsEmpty)
        {
            var lf = remaining.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line;
            if (lf < 0)
            {
                line = remaining;
                remaining = default;
            }
            else
            {
                line = remaining[..lf];
                remaining = remaining[(lf + 1)..];
            }

            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            if (line.StartsWith("version "u8))
            {
                version = Encoding.UTF8.GetString(TrimEndAsciiWhitespace(line["version "u8.Length..]));
            }
            else if (line.StartsWith("oid sha256:"u8))
            {
                oid = Encoding.UTF8.GetString(TrimEndAsciiWhitespace(line["oid "u8.Length..]));
            }
            else if (line.StartsWith("size "u8)
                     && Utf8Parser.TryParse(line["size "u8.Length..], out long parsed, out var consumed)
                     && consumed == line.Length - "size "u8.Length
                     && parsed >= 0)
            {
                size = parsed;
            }
        }

        return new LfsPointer(oid, size, version);
    }

    private static ReadOnlySpan<byte> TrimEndAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        var end = span.Length;
        while (end > 0 && span[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r')
        {
            end--;
        }

        return span[..end];
    }
}
