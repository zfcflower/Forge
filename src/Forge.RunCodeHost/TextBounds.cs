using System.Globalization;
using System.Text;
using Forge.Abstractions;

namespace Forge.RunCodeHost;

/// <summary>Control-plane truncation of callback results and script output, bounded in UTF-8 bytes.</summary>
public static class TextBounds
{
    /// <summary>
    /// Cuts <paramref name="text"/> to a prefix of at most <paramref name="maxBytes"/> UTF-8 bytes and appends the
    /// bracketed truncation note; the note itself is extra, so the returned string can exceed <paramref name="maxBytes"/>
    /// by the note's length. Use <see cref="TruncateWithin"/> for a hard total bound.
    /// </summary>
    public static string Truncate(string text, int maxBytes, string what)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(what);
        if (maxBytes <= 0)
        {
            return string.Empty;
        }

        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= maxBytes)
        {
            return text;
        }

        var keptLength = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes, out var keptBytes);
        return new StringBuilder(keptLength + 96)
            .Append(text, 0, keptLength)
            .Append('\n')
            .Append(HarnessMarkers.FactJoin(
                what + " truncated",
                "kept " + keptBytes.ToString(CultureInfo.InvariantCulture) +
                    " of " + totalBytes.ToString(CultureInfo.InvariantCulture) + " bytes"))
            .ToString();
    }

    /// <summary>A text whose bytes, including any truncation note, never exceed <paramref name="maxBytes"/>.</summary>
    public static string TruncateWithin(string text, int maxBytes, string what)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(what);
        if (maxBytes <= 0)
        {
            return string.Empty;
        }

        var totalBytes = OutputText.ByteCount(text);
        if (totalBytes <= maxBytes)
        {
            return text;
        }

        var reserve = 1 + OutputText.ByteCount(HarnessMarkers.FactJoin(
            what + " truncated",
            "kept " + maxBytes.ToString(CultureInfo.InvariantCulture)
                + " of " + totalBytes.ToString(CultureInfo.InvariantCulture) + " bytes"));
        if (reserve > maxBytes)
        {
            var bareLength = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes, out _);
            return text[..bareLength];
        }

        var keptLength = OutputText.PrefixWithinBytes(text.AsSpan(), maxBytes - reserve, out var keptBytes);
        return new StringBuilder(keptLength + reserve)
            .Append(text, 0, keptLength)
            .Append('\n')
            .Append(HarnessMarkers.FactJoin(
                what + " truncated",
                "kept " + keptBytes.ToString(CultureInfo.InvariantCulture) +
                    " of " + totalBytes.ToString(CultureInfo.InvariantCulture) + " bytes"))
            .ToString();
    }
}
