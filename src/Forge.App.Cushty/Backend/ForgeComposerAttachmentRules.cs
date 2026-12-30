using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using CushtyUI.Diagnostics;
using CushtyUI.Imaging;
using CushtyUI.Imaging.Codecs;
using Forge.Abstractions;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Logging;
using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

internal enum ForgeAttachmentKind
{
    Image,
    Pdf,
    Audio,
    Video,
    Text,
}

internal enum ForgeAttachmentRejection
{
    None,
    Unsupported,
    TooLarge,
    TooMany,
    ModelRejects,
    WireUnsupported,
    NotText,
}

internal readonly record struct ForgeAttachmentType(ForgeAttachmentKind Kind, string MediaType);

internal sealed record ForgePreparedImage(string MediaType, byte[] Bytes, byte[]? ThumbnailRgba, int ThumbnailWidth, int ThumbnailHeight);

internal sealed record ForgeDecodedThumbnail(byte[] Rgba, int Width, int Height);

/// <summary>
/// Attachment rules mirrored 1:1 from <c>Forge.App.ViewModels.FileAttachmentRules</c> /
/// <c>ImageAttachmentRules</c> without bringing the Avalonia app's SkiaSharp dependency into the Cushty app.
/// </summary>
internal static class ForgeAttachmentRules
{
    public const int MaxImagesPerMessage = 10;
    public const int MaxFilesPerMessage = 10;
    public const int ImageMaxWidth = 2_000;
    public const int ImageMaxHeight = 2_000;
    public const int ImageMaxBase64Bytes = 5 * 1024 * 1024;
    public const long MaxPdfBytes = 32L * 1024 * 1024;
    public const long MaxAudioBytes = 20L * 1024 * 1024;
    public const long MaxVideoBytes = 20L * 1024 * 1024;
    public const long MaxTextBytes = 256L * 1024;
    public const int ThumbnailWidth = 128;

    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string Gif = "image/gif";
    public const string Webp = "image/webp";

    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp"];
    public static readonly string[] PdfExtensions = [".pdf"];
    public static readonly string[] AudioExtensions = [".wav", ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".oga", ".opus", ".weba"];
    public static readonly string[] VideoExtensions = [".mp4", ".m4v", ".mov", ".webm", ".mkv", ".ogv", ".avi", ".mpeg", ".mpg"];
    public static readonly string[] TextExtensions =
    [
        ".txt", ".md", ".markdown", ".rst", ".log", ".csv", ".tsv", ".json", ".jsonl", ".xml", ".yaml", ".yml", ".toml", ".ini",
        ".cfg", ".conf", ".env", ".properties", ".html", ".htm", ".css", ".scss", ".less", ".svg", ".sql", ".graphql", ".proto",
        ".cs", ".csx", ".fs", ".vb", ".axaml", ".xaml", ".csproj", ".props", ".targets", ".sln", ".slnx", ".razor", ".cshtml",
        ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp", ".hh", ".m", ".mm", ".swift", ".java", ".kt", ".kts", ".scala", ".groovy",
        ".gradle", ".go", ".rs", ".py", ".pyi", ".rb", ".php", ".pl", ".lua", ".r", ".jl", ".dart", ".js", ".mjs", ".cjs",
        ".jsx", ".ts", ".tsx", ".vue", ".svelte", ".sh", ".bash", ".zsh", ".fish", ".ps1", ".psm1", ".bat", ".cmd",
        ".dockerfile", ".tf", ".hcl", ".nix", ".zig", ".hs", ".ex", ".exs", ".erl", ".clj", ".elm", ".ml", ".mli", ".tex",
        ".diff", ".patch", ".gitignore", ".editorconfig",
    ];

    public static ForgeAttachmentKind? KindFromExtension(string? path)
    {
        var extension = Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension))
        {
            return null;
        }

        if (HasImageExtension(path))
        {
            return ForgeAttachmentKind.Image;
        }

        return Contains(PdfExtensions, extension) ? ForgeAttachmentKind.Pdf
            : Contains(AudioExtensions, extension) ? ForgeAttachmentKind.Audio
            : Contains(VideoExtensions, extension) ? ForgeAttachmentKind.Video
            : Contains(TextExtensions, extension) ? ForgeAttachmentKind.Text
            : null;
    }

    public static long MaxBytes(ForgeAttachmentKind kind) => kind switch
    {
        ForgeAttachmentKind.Image => ImageMaxBase64Bytes * 16L,
        ForgeAttachmentKind.Pdf => MaxPdfBytes,
        ForgeAttachmentKind.Audio => MaxAudioBytes,
        ForgeAttachmentKind.Video => MaxVideoBytes,
        _ => MaxTextBytes,
    };

    public static long ReadLimit(string? path) =>
        KindFromExtension(path) is { } kind ? MaxBytes(kind) : MaxPdfBytes;

    public static ModelInputs Flag(ForgeAttachmentKind kind) => kind switch
    {
        ForgeAttachmentKind.Image => ModelInputs.Image,
        ForgeAttachmentKind.Pdf => ModelInputs.Pdf,
        ForgeAttachmentKind.Audio => ModelInputs.Audio,
        ForgeAttachmentKind.Video => ModelInputs.Video,
        _ => ModelInputs.Text,
    };

    public static ForgeAttachmentType? Classify(ReadOnlySpan<byte> data, string? name)
    {
        if (SniffImageMediaType(data) is { } image)
        {
            return new(ForgeAttachmentKind.Image, image);
        }

        if (SniffBinary(data, Path.GetExtension(name)) is { } binary)
        {
            return binary;
        }

        return LooksLikeText(data) ? new(ForgeAttachmentKind.Text, "text/plain") : null;
    }

    public static bool TryDecodeText(ReadOnlySpan<byte> data, out string text)
    {
        text = string.Empty;
        if (data.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        if (data.StartsWith(Utf8Bom))
        {
            data = data[Utf8Bom.Length..];
        }

        if (!Utf8.IsValid(data))
        {
            return false;
        }

        text = Encoding.UTF8.GetString(data);
        return true;
    }

    public static string Label(string? name, string mediaType)
    {
        var extension = Path.GetExtension(name);
        if (!string.IsNullOrEmpty(extension) && extension.Length <= 9)
        {
            return extension[1..].ToUpperInvariant();
        }

        var slash = mediaType.IndexOf('/');
        return (slash < 0 ? mediaType : mediaType[(slash + 1)..]).ToUpperInvariant();
    }

    public static ForgeAttachmentKind KindOf(FileBlock file) => ProviderAttachments.KindOf(file.MediaType) switch
    {
        ModelInputs.Image => ForgeAttachmentKind.Image,
        ModelInputs.Pdf => ForgeAttachmentKind.Pdf,
        ModelInputs.Audio => ForgeAttachmentKind.Audio,
        ModelInputs.Text => ForgeAttachmentKind.Text,
        _ => ForgeAttachmentKind.Video,
    };

    public static bool HasImageExtension(string? path)
    {
        var extension = Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension))
        {
            return false;
        }

        foreach (var candidate in ImageExtensions)
        {
            if (string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string? SniffImageMediaType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G' &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            return Png;
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return Jpeg;
        }

        if (data.Length >= 6 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8' &&
            (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            return Gif;
        }

        if (data.Length >= 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            return Webp;
        }

        return null;
    }

    public static long Base64Length(long rawBytes) => ((rawBytes + 2) / 3) * 4;

    public static long Kilobytes(long bytes) => Math.Max(1, (bytes + 1023) / 1024);

    public static string? PrepareImage(byte[] data, string mediaType, out ForgePreparedImage? prepared)
    {
        prepared = null;
        if (data.LongLength > MaxBytes(ForgeAttachmentKind.Image))
        {
            return "tooLarge";
        }

        if (SniffImageMediaType(data) is null)
        {
            return "unsupported";
        }

        try
        {
            long? width = null;
            long? height = null;
            if (ImageHeader.TryReadSize(data, out var hw, out var hh))
            {
                width = hw;
                height = hh;
            }

            var originalBase64 = Base64Length(data.LongLength);
            if (width is { } w && height is { } h &&
                w <= ImageMaxWidth && h <= ImageMaxHeight && originalBase64 <= ImageMaxBase64Bytes)
            {
                var thumb = BuildThumbnail(data, (int)w, (int)h);
                prepared = new ForgePreparedImage(mediaType, data, thumb.Rgba, thumb.Width, thumb.Height);
                return null;
            }

            if (!ImageCodec.TryDecode(data, 64_000_000, out var decoded, out _))
            {
                return "unsupported";
            }

            var dw = decoded.Width;
            var dh = decoded.Height;
            var rgba = decoded.Rgba;

            var scale = Math.Min(1.0, Math.Min((double)ImageMaxWidth / dw, (double)ImageMaxHeight / dh));
            var currentW = Math.Max(1, (int)Math.Floor(dw * scale + 0.5));
            var currentH = Math.Max(1, (int)Math.Floor(dh * scale + 0.5));
            var currentRgba = scale < 1.0 ? ResizeRgba(rgba, dw, dh, currentW, currentH) : rgba;

            byte[]? encoded = null;
            for (var attempt = 0; attempt < 32; attempt++)
            {
                encoded = EncodePng(currentW, currentH, currentRgba);
                if (Base64Length(encoded.LongLength) <= ImageMaxBase64Bytes)
                {
                    break;
                }

                if (currentW <= 1 && currentH <= 1)
                {
                    encoded = null;
                    break;
                }

                var nextW = Math.Max(1, (int)Math.Floor(currentW * 0.75));
                var nextH = Math.Max(1, (int)Math.Floor(currentH * 0.75));
                currentRgba = ResizeRgba(currentRgba, currentW, currentH, nextW, nextH);
                currentW = nextW;
                currentH = nextH;
            }

            if (encoded is null)
            {
                return "tooLarge";
            }

            var thumbScale = Math.Min(1.0, Math.Min((double)ThumbnailWidth / currentW, (double)ThumbnailWidth / currentH));
            var thumbW = Math.Max(1, (int)Math.Floor(currentW * thumbScale + 0.5));
            var thumbH = Math.Max(1, (int)Math.Floor(currentH * thumbScale + 0.5));
            var thumbRgba = thumbW == currentW && thumbH == currentH
                ? currentRgba
                : ResizeRgba(currentRgba, currentW, currentH, thumbW, thumbH);

            prepared = new ForgePreparedImage(Png, encoded, thumbRgba, thumbW, thumbH);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "unsupported";
        }
    }

    /// <summary>
    /// Decodes the preview of an already-normalised draft image off the UI thread; mirrors the lazy thumbnail decode old
    /// <c>ImageThumbnailViewModel</c> performs when a restored draft tile first enters the visual tree.
    /// </summary>
    public static ForgeDecodedThumbnail? DecodeThumbnailFromEncoded(string base64)
    {
        try
        {
            var data = Convert.FromBase64String(base64);
            if (SniffImageMediaType(data) is null)
            {
                return null;
            }

            if (ImageHeader.TryReadSize(data, out var width, out var height) && width > 0 && height > 0)
            {
                var thumb = BuildThumbnail(data, (int)Math.Min(width, int.MaxValue), (int)Math.Min(height, int.MaxValue));
                return thumb.Rgba is null ? null : new ForgeDecodedThumbnail(thumb.Rgba, thumb.Width, thumb.Height);
            }

            if (!ImageCodec.TryDecode(data, 64_000_000, out var decoded, out _))
            {
                return null;
            }

            var scale = Math.Min(1.0, Math.Min((double)ThumbnailWidth / decoded.Width, (double)ThumbnailWidth / decoded.Height));
            var thumbW = Math.Max(1, (int)Math.Floor(decoded.Width * scale + 0.5));
            var thumbH = Math.Max(1, (int)Math.Floor(decoded.Height * scale + 0.5));
            var rgba = thumbW == decoded.Width && thumbH == decoded.Height
                ? decoded.Rgba
                : ResizeRgba(decoded.Rgba, decoded.Width, decoded.Height, thumbW, thumbH);
            return new ForgeDecodedThumbnail(rgba, thumbW, thumbH);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
        {
            ForgeLog.Warn("composer", "draft image thumbnail could not be decoded: " + ex.Message, ex);
            return null;
        }
    }

    private static (byte[]? Rgba, int Width, int Height) BuildThumbnail(byte[] data, int width, int height)
    {
        _ = width;
        _ = height;
        if (!ImageCodec.TryDecode(data, 64_000_000, out var decoded, out _))
        {
            return (null, 0, 0);
        }

        var scale = Math.Min(1.0, Math.Min((double)ThumbnailWidth / decoded.Width, (double)ThumbnailWidth / decoded.Height));
        var thumbW = Math.Max(1, (int)Math.Floor(decoded.Width * scale + 0.5));
        var thumbH = Math.Max(1, (int)Math.Floor(decoded.Height * scale + 0.5));
        var rgba = thumbW == decoded.Width && thumbH == decoded.Height
            ? decoded.Rgba
            : ResizeRgba(decoded.Rgba, decoded.Width, decoded.Height, thumbW, thumbH);
        return (rgba, thumbW, thumbH);
    }

    private static byte[] ResizeRgba(byte[] source, int srcW, int srcH, int dstW, int dstH)
    {
        var result = new byte[dstW * dstH * 4];
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
        {
            return result;
        }

        // Bilinear sampling keeps thumbnails crisp without bringing a native resizer into the Cushty project.
        for (var y = 0; y < dstH; y++)
        {
            var sy = (y + 0.5) * srcH / dstH - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            var y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            var fy = Math.Clamp((float)(sy - y0), 0f, 1f);
            for (var x = 0; x < dstW; x++)
            {
                var sx = (x + 0.5) * srcW / dstW - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                var x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                var fx = Math.Clamp((float)(sx - x0), 0f, 1f);
                var i00 = ((y0 * srcW) + x0) * 4;
                var i10 = ((y0 * srcW) + x1) * 4;
                var i01 = ((y1 * srcW) + x0) * 4;
                var i11 = ((y1 * srcW) + x1) * 4;
                var o = ((y * dstW) + x) * 4;
                for (var c = 0; c < 4; c++)
                {
                    var a = (float)source[i00 + c];
                    var top = a + (((float)source[i10 + c] - a) * fx);
                    var b = (float)source[i01 + c];
                    var bottom = b + (((float)source[i11 + c] - b) * fx);
                    result[o + c] = (byte)Math.Clamp((int)MathF.Round(top + ((bottom - top) * fy)), 0, 255);
                }
            }
        }

        return result;
    }

    private static byte[] EncodePng(int width, int height, byte[] rgba)
    {
        var image = new RgbaImage(width, height);
        var pixels = image.Pixels;
        Buffer.BlockCopy(rgba, 0, pixels, 0, Math.Min(rgba.Length, pixels.Length));
        using var stream = new MemoryStream();
        CushtyUI.Diagnostics.Png.Write(image, stream);
        return stream.ToArray();
    }

    private static ForgeAttachmentType? SniffBinary(ReadOnlySpan<byte> data, string? extension)
    {
        if (data.StartsWith("%PDF-"u8))
        {
            return new(ForgeAttachmentKind.Pdf, ProviderAttachments.Pdf);
        }

        if (data.Length >= 12 && data.StartsWith("RIFF"u8))
        {
            var form = data.Slice(8, 4);
            if (form.SequenceEqual("WAVE"u8))
            {
                return new(ForgeAttachmentKind.Audio, "audio/wav");
            }

            if (form.SequenceEqual("AVI "u8))
            {
                return new(ForgeAttachmentKind.Video, "video/x-msvideo");
            }
        }

        if (data.StartsWith("ID3"u8))
        {
            return new(ForgeAttachmentKind.Audio, "audio/mpeg");
        }

        if (data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xE0) == 0xE0 && (data[1] & 0x06) == 0x02 &&
            Is(extension, ".mp3"))
        {
            return new(ForgeAttachmentKind.Audio, "audio/mpeg");
        }

        if (data.StartsWith("fLaC"u8))
        {
            return new(ForgeAttachmentKind.Audio, "audio/flac");
        }

        if (data.StartsWith("OggS"u8))
        {
            return Is(extension, ".ogv") ? new(ForgeAttachmentKind.Video, "video/ogg") : new(ForgeAttachmentKind.Audio, "audio/ogg");
        }

        if (data.Length >= 4 && data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
        {
            return Is(extension, ".weba") ? new(ForgeAttachmentKind.Audio, "audio/webm")
                : Is(extension, ".mkv") ? new(ForgeAttachmentKind.Video, "video/x-matroska")
                : new(ForgeAttachmentKind.Video, "video/webm");
        }

        if (data.Length >= 12 && data.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = data.Slice(8, 4);
            if (brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("M4B "u8) || Is(extension, ".m4a"))
            {
                return new(ForgeAttachmentKind.Audio, "audio/mp4");
            }

            return brand.SequenceEqual("qt  "u8)
                ? new(ForgeAttachmentKind.Video, "video/quicktime")
                : new(ForgeAttachmentKind.Video, "video/mp4");
        }

        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1 && (data[3] == 0xBA || data[3] == 0xB3))
        {
            return new(ForgeAttachmentKind.Video, "video/mpeg");
        }

        return null;
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return false;
        }

        const int probe = 8192;
        var head = data.Length > probe ? data[..probe] : data;
        return head.IndexOf((byte)0) < 0 && data.IndexOf((byte)0) < 0 && Utf8.IsValid(data);
    }

    private static bool Is(string? extension, string expected) =>
        string.Equals(extension, expected, StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string[] extensions, string extension)
    {
        foreach (var candidate in extensions)
        {
            if (string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];
}

/// <summary>
/// Content-addressed copies of sent attachments under <c>.forge/context/attachments</c>, matching
/// <c>Forge.App.Services.AttachmentFiles</c>.
/// </summary>
internal static class ForgeAttachmentFiles
{
    public static void Persist(IReadOnlyList<ContentBlock> blocks, string? workspaceRoot)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            TryMaterialize(blocks[i], workspaceRoot);
        }
    }

    public static string? TryMaterialize(ContentBlock block, string? workspaceRoot)
    {
        try
        {
            string name;
            byte[] bytes;
            string key;
            switch (block)
            {
                case ImageBlock image:
                    name = string.IsNullOrWhiteSpace(image.Name) ? "image" + ExtensionOf(image.MediaType, ".png") : image.Name;
                    bytes = Convert.FromBase64String(image.Data);
                    key = "image|" + image.MediaType + "|" + image.Data;
                    break;
                case FileBlock file:
                    name = string.IsNullOrWhiteSpace(file.Name) ? "attachment" + ExtensionOf(file.MediaType, ".bin") : file.Name;
                    bytes = Convert.FromBase64String(file.Data);
                    key = "file|" + file.MediaType + "|" + file.Data;
                    break;
                case TextBlock text when TextAttachment.TryParse(text.Text, out var parsedName, out _):
                    if (!TextAttachment.TryExtract(text.Text, out var extractName, out var content))
                    {
                        return null;
                    }

                    name = extractName;
                    bytes = Encoding.UTF8.GetBytes(content);
                    key = "text|" + extractName + "|" + content;
                    break;
                default:
                    return null;
            }

            var folder = string.IsNullOrWhiteSpace(workspaceRoot)
                ? Path.Combine(Path.GetTempPath(), "forge-attachments")
                : Path.Combine(WorkspaceLayout.ContextPath(workspaceRoot!), WorkspaceLayout.AttachmentsFolder);
            var safeName = CleanName(name);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
            var path = Path.Combine(folder, hash + "_" + safeName);
            if (File.Exists(path))
            {
                return path;
            }

            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                WorkspaceSeed.EnsureContextIgnore(workspaceRoot);
            }

            Directory.CreateDirectory(folder);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string CleanName(string? name)
    {
        var bare = string.IsNullOrWhiteSpace(name) ? "attachment" : Path.GetFileName(name.Trim());
        var builder = new StringBuilder(bare.Length);
        foreach (var ch in bare)
        {
            builder.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 || ch is '/' or '\\' ? '_' : ch);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        if (result.Length == 0)
        {
            result = "attachment";
        }

        return result.Length > 96 ? result[..96] : result;
    }

    private static string ExtensionOf(string mediaType, string fallback) => mediaType.ToLowerInvariant() switch
    {
        "application/pdf" => ".pdf",
        "text/plain" => ".txt",
        "image/png" => ".png",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "audio/mpeg" => ".mp3",
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/mp4" or "audio/x-m4a" => ".m4a",
        "audio/ogg" => ".ogg",
        "audio/flac" => ".flac",
        "video/mp4" => ".mp4",
        "video/quicktime" => ".mov",
        "video/webm" => ".webm",
        "video/x-matroska" => ".mkv",
        _ => fallback,
    };
}
