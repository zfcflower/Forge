using System.Globalization;

namespace Forge.Abstractions;

/// <summary>
/// The text that stands in for a binary block anywhere text is wanted (search, summaries, retrieval, the flattened text of a
/// tool result): <c>[image: image/png, 123 KB]</c>, or the block's name when known. Never the base64 itself.
/// </summary>
public static class ContentPlaceholders
{
    /// <summary><c>[image: photo.png, 123 KB]</c>, or the media type when the image has no name.</summary>
    public static string ImagePlaceholder(ImageBlock image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return FormatPlaceholder("image", image.Name, image.MediaType, image.Data, image.Media);
    }

    /// <summary><c>[file: report.pdf, 123 KB]</c>, or the media type when the file has no name.</summary>
    public static string FilePlaceholder(FileBlock file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return FormatPlaceholder("file", file.Name, file.MediaType, file.Data, file.Media);
    }

    private static string FormatPlaceholder(string kind, string? name, string mediaType, string data, MediaRef? media)
    {
        var label = string.IsNullOrWhiteSpace(name) ? mediaType : name;
        return string.Concat("[", kind, ": ", label, ", ", Kilobytes(media is { } external ? external.SizeBytes : DecodedLength(data)), " KB]");
    }

    /// <summary>Decoded byte count of a base64 string, from its length and padding alone (nothing is decoded).</summary>
    public static long DecodedLength(string base64)
    {
        ArgumentNullException.ThrowIfNull(base64);
        var length = base64.Length;
        if (length == 0)
        {
            return 0;
        }

        var padding = base64[length - 1] == '=' ? (length > 1 && base64[length - 2] == '=' ? 2 : 1) : 0;
        return Math.Max(0, (long)length / 4 * 3 + (length % 4 * 3 / 4) - padding);
    }

    private static string Kilobytes(long decodedBytes) =>
        Math.Max(1, (decodedBytes + 1023) / 1024).ToString(CultureInfo.InvariantCulture);
}
