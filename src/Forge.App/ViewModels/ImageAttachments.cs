using Avalonia.Media.Imaging;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels.Preview;
using SkiaSharp;

namespace Forge.App.ViewModels;

/// <summary>
/// The limits and format checks an attached image passes before it reaches a message: OpenCode's image normalization
/// (2000x2000 maximum per edge, 5 MiB maximum base64 size, automatic resize/convert, PNG passthrough rules).
/// </summary>
internal static class ImageAttachmentRules
{
    /// <summary>Images one message may carry.</summary>
    public const int MaxImagesPerMessage = 10;

    /// <summary>Largest width or height a normalized image is scaled to.</summary>
    public const int MaxWidth = 2_000;

    public const int MaxHeight = 2_000;

    /// <summary>Largest base64-encoded length (ASCII characters, rounded as base64) accepted after normalization.</summary>
    public const int MaxBase64Bytes = 5 * 1024 * 1024;

    /// <summary>An unchanged PNG under this base64 size is passed through without an opaque re-encode.</summary>
    public const int PngPassthroughMaxBase64Bytes = 384 * 1024;

    /// <summary>Images with at most this many pixels try PNG before JPEG when normalized.</summary>
    public const int SmallPngMaxPixels = 256 * 256;

    /// <summary>The JPEG qualities tried in order, matching OpenCode's normalizer.</summary>
    public static readonly int[] JpegQualities = [80, 70, 55, 40];

    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string Gif = "image/gif";
    public const string Webp = "image/webp";

    /// <summary>Base64 length (4 bytes per 3 input bytes, including padding) without allocating a string.</summary>
    public static long Base64Length(long rawBytes) => ((rawBytes + 2) / 3) * 4;

    /// <summary>The extensions the attach button's picker offers and a dropped file is recognised by.</summary>
    public static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".gif", ".webp"];

    /// <summary>The media type from the file's leading bytes, or null when it is none of the four supported formats.</summary>
    public static string? SniffMediaType(ReadOnlySpan<byte> data)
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

    /// <summary>Whether <paramref name="path"/> names a file the composer accepts by its extension.</summary>
    public static bool HasImageExtension(string? path)
    {
        var extension = Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension))
        {
            return false;
        }

        foreach (var candidate in Extensions)
        {
            if (string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an image of <paramref name="width"/> x <paramref name="height"/> and <paramref name="base64Length"/>
    /// already fits OpenCode's limits and is left unchanged by auto-resize.
    /// </summary>
    public static bool Fits(int width, int height, long base64Length) =>
        width <= MaxWidth && height <= MaxHeight && base64Length <= MaxBase64Bytes;

    /// <summary>
    /// OpenCode's candidate dimensions for an image outside the limits: the first 2000-bounded scale rounded to nearest,
    /// then each candidate 75% of the previous (floored, at least 1) until the pair repeats or 32 candidates exist.
    /// </summary>
    public static List<(int Width, int Height)> FitSizes(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var scale = Math.Min(1d, Math.Min(MaxWidth / (double)width, MaxHeight / (double)height));
        var sizes = new List<(int Width, int Height)>(32);
        var current = (
            Width: Math.Max(1, (int)Math.Floor(width * scale + 0.5)),
            Height: Math.Max(1, (int)Math.Floor(height * scale + 0.5)));
        while (sizes.Count < 32)
        {
            if (!sizes.Contains(current))
            {
                sizes.Add(current);
            }

            var next = (
                Width: current.Width <= 1 ? 1 : Math.Max(1, (int)Math.Floor(current.Width * 0.75)),
                Height: current.Height <= 1 ? 1 : Math.Max(1, (int)Math.Floor(current.Height * 0.75)));
            if (next == current)
            {
                break;
            }

            current = next;
        }

        return sizes;
    }

    /// <summary>Whole kilobytes, rounded up and never zero, for captions.</summary>
    public static long Kilobytes(long bytes) => Math.Max(1, (bytes + 1023) / 1024);
}

/// <summary>An image could not be normalized under the dimensions/base64 limits; the composer shows the too-large refusal.</summary>
internal sealed class ImageTooLargeException(string message) : Exception(message);

/// <summary>An image ready for a message: its final media type and encoded bytes, plus a small preview when one was made.</summary>
internal sealed record PreparedImage(string MediaType, byte[] Bytes, Bitmap? Thumbnail);

/// <summary>Decoding, scaling and re-encoding behind the composer; it can be swapped for one without a renderer.</summary>
internal interface IImageCodec
{
    /// <summary>
    /// Decodes <paramref name="data"/> (already sniffed as <paramref name="mediaType"/>) and normalizes it the way
    /// OpenCode's photon normalizer does: pass through when it fits 2000x2000 and 5 MiB base64 (with PNG's passthrough
    /// and opaque-to-JPEG rule), otherwise shrink/encode until it fits. Throws <see cref="InvalidDataException"/> when
    /// the data does not decode and <see cref="ImageTooLargeException"/> when no candidate fits. Called off the UI thread.
    /// </summary>
    PreparedImage Prepare(byte[] data, string mediaType);

    /// <summary>A small preview of an encoded image, or null when it cannot be decoded. Called off the UI thread.</summary>
    Bitmap? Thumbnail(byte[] data);

    /// <summary>
    /// A preview whose long edge is at most <paramref name="maxLongEdge"/> pixels, or null when it cannot be decoded.
    /// The default member falls back to the codec's own default size, so existing implementors keep
    /// compiling and behave as before. Called off the UI thread.
    /// </summary>
    Bitmap? Thumbnail(byte[] data, int maxLongEdge) => Thumbnail(data);
}

/// <summary>The production codec: Skia for decoding, scaling and encoding (as OpenCode's photon normalizer does), Avalonia only for preview bitmaps.</summary>
internal sealed class AvaloniaImageCodec : IImageCodec
{
    private const int ThumbnailWidth = 128;

    private static readonly SKSamplingOptions Sampling = new(SKCubicResampler.Mitchell);

    public static AvaloniaImageCodec Instance { get; } = new();

    public PreparedImage Prepare(byte[] data, string mediaType)
    {
        ArgumentNullException.ThrowIfNull(data);
        var headerKnown = ImageHeader.TryReadSize(data, out var headerWidth, out var headerHeight);
        var oversized = headerKnown && Math.Max(headerWidth, headerHeight) > Math.Max(ImageAttachmentRules.MaxWidth, ImageAttachmentRules.MaxHeight);
        SKBitmap? decoded = null;
        try
        {
            if (oversized)
            {
                // Decode straight to the bound so an 8K screenshot never allocates its full-resolution pixel buffer; the
                // header dimensions still drive the OpenCode scale calculation below.
                var scale = Math.Min(
                    ImageAttachmentRules.MaxWidth / (double)headerWidth,
                    ImageAttachmentRules.MaxHeight / (double)headerHeight);
                var info = new SKImageInfo(
                    Math.Max(1, (int)Math.Round(headerWidth * scale, MidpointRounding.AwayFromZero)),
                    Math.Max(1, (int)Math.Round(headerHeight * scale, MidpointRounding.AwayFromZero)),
                    SKColorType.Bgra8888,
                    SKAlphaType.Premul);
                decoded = SKBitmap.Decode(data, info);
            }

            decoded ??= SKBitmap.Decode(data);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            decoded?.Dispose();
            throw new InvalidDataException(exception.Message, exception);
        }

        if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
        {
            decoded?.Dispose();
            throw new InvalidDataException("The image could not be decoded.");
        }

        using (decoded)
        {
            var width = headerKnown ? headerWidth : decoded.Width;
            var height = headerKnown ? headerHeight : decoded.Height;
            var originalBase64 = ImageAttachmentRules.Base64Length(data.Length);
            var fits = ImageAttachmentRules.Fits(width, height, originalBase64);
            var isPng = string.Equals(mediaType, ImageAttachmentRules.Png, StringComparison.Ordinal);
            var smallPng = originalBase64 <= ImageAttachmentRules.PngPassthroughMaxBase64Bytes
                           || (long)width * height <= ImageAttachmentRules.SmallPngMaxPixels;
            if (fits && (!isPng || smallPng))
            {
                return new PreparedImage(mediaType, data, Thumbnail(data));
            }

            var transparent = !string.Equals(mediaType, ImageAttachmentRules.Jpeg, StringComparison.Ordinal)
                              && HasTransparency(decoded);

            // A fitting PNG that is neither small nor transparent only changes when JPEG makes it smaller (OpenCode).
            if (fits)
            {
                if (transparent)
                {
                    return new PreparedImage(mediaType, data, Thumbnail(data));
                }

                var jpeg = Encode(decoded, ImageAttachmentRules.Jpeg, ImageAttachmentRules.JpegQualities[0]);
                if (ImageAttachmentRules.Base64Length(jpeg.Length) < originalBase64)
                {
                    return new PreparedImage(ImageAttachmentRules.Jpeg, jpeg, Thumbnail(jpeg));
                }

                return new PreparedImage(mediaType, data, Thumbnail(data));
            }

            var sizes = ImageAttachmentRules.FitSizes(width, height);
            foreach (var (targetWidth, targetHeight) in sizes)
            {
                var size = new SKSizeI(targetWidth, targetHeight);
                SKBitmap? resized = null;
                try
                {
                    var target = targetWidth == decoded.Width && targetHeight == decoded.Height
                        ? decoded
                        : resized = decoded.Resize(
                            new SKImageInfo(targetWidth, targetHeight, decoded.ColorType, decoded.AlphaType),
                            Sampling);
                    if (target is null)
                    {
                        continue;
                    }

                    var pngFirst = transparent || (long)size.Width * size.Height <= ImageAttachmentRules.SmallPngMaxPixels;
                    if (pngFirst)
                    {
                        var png = Encode(target, ImageAttachmentRules.Png, 0);
                        if (ImageAttachmentRules.Base64Length(png.Length) <= ImageAttachmentRules.MaxBase64Bytes)
                        {
                            return new PreparedImage(ImageAttachmentRules.Png, png, Thumbnail(png));
                        }

                        if (TryJpeg(target, out var jpegFirst))
                        {
                            return jpegFirst;
                        }
                    }
                    else
                    {
                        if (TryJpeg(target, out var jpegFirst))
                        {
                            return jpegFirst;
                        }

                        var png = Encode(target, ImageAttachmentRules.Png, 0);
                        if (ImageAttachmentRules.Base64Length(png.Length) <= ImageAttachmentRules.MaxBase64Bytes)
                        {
                            return new PreparedImage(ImageAttachmentRules.Png, png, Thumbnail(png));
                        }
                    }
                }
                finally
                {
                    resized?.Dispose();
                }
            }

            throw new ImageTooLargeException("Image could not be resized under the configured limits.");

            bool TryJpeg(SKBitmap source, out PreparedImage result)
            {
                foreach (var quality in ImageAttachmentRules.JpegQualities)
                {
                    var jpeg = Encode(source, ImageAttachmentRules.Jpeg, quality);
                    if (ImageAttachmentRules.Base64Length(jpeg.Length) <= ImageAttachmentRules.MaxBase64Bytes)
                    {
                        result = new PreparedImage(ImageAttachmentRules.Jpeg, jpeg, Thumbnail(jpeg));
                        return true;
                    }
                }

                result = null!;
                return false;
            }
        }
    }

    private static byte[] Encode(SKBitmap bitmap, string mediaType, int quality)
    {
        using var data = bitmap.Encode(
            string.Equals(mediaType, ImageAttachmentRules.Jpeg, StringComparison.Ordinal)
                ? SKEncodedImageFormat.Jpeg
                : SKEncodedImageFormat.Png,
            quality);
        if (data is null || data.Size == 0)
        {
            throw new InvalidDataException("The image could not be encoded.");
        }

        return data.ToArray();
    }

    /// <summary>OpenCode's 64x64 grid sample: more than 5% of sampled pixels have alpha below 250.</summary>
    private static bool HasTransparency(SKBitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var columns = Math.Min(64, width);
        var rows = Math.Min(64, height);
        var transparent = 0;
        for (var row = 0; row < rows; row++)
        {
            var y = (int)Math.Floor((row + 0.5) * height / rows);
            for (var column = 0; column < columns; column++)
            {
                var x = (int)Math.Floor((column + 0.5) * width / columns);
                if (bitmap.GetPixel(x, y).Alpha < 250)
                {
                    transparent++;
                }
            }
        }

        return transparent / (double)(columns * rows) > 0.05;
    }

    public Bitmap? Thumbnail(byte[] data)
    {
        try
        {
            using var input = new MemoryStream(data, writable: false);
            return Bitmap.DecodeToWidth(input, ThumbnailWidth, BitmapInterpolationMode.MediumQuality);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public Bitmap? Thumbnail(byte[] data, int maxLongEdge)
    {
        if (maxLongEdge <= 0)
        {
            // Zero means the caller wants the codec's own default size.
            return Thumbnail(data);
        }

        try
        {
            // The header gives the size, so a large image is decoded straight to the bound (one pass, never a full-size
            // bitmap) and a small one at its own size rather than blown up to the edge.
            return ImageHeader.DecodeBounded(data, maxLongEdge, BitmapInterpolationMode.MediumQuality);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }
}

/// <summary>
/// An image with a lazily decoded preview: the thumbnail is decoded off the UI thread the first time a view asks for it, so
/// replaying a long history with many images does not decode them all up front. A preview handed in up front is used as is.
/// </summary>
internal abstract class ImageThumbnailViewModel : ObservableObject
{
    private readonly int maxLongEdge;
    private Bitmap? thumbnail;
    private bool loading;
    private bool released;
    private bool suspended;
    private int attachedViews;

    /// <summary>
    /// <paramref name="maxLongEdge"/> bounds the long edge of the lazily decoded preview; 0 keeps the codec's own
    /// default size. Subclasses that do not care pass nothing and keep working.
    /// </summary>
    protected ImageThumbnailViewModel(ImageBlock block, long encodedBytes, Bitmap? thumbnail, int maxLongEdge = 0)
    {
        ArgumentNullException.ThrowIfNull(block);
        Block = block;
        EncodedBytes = encodedBytes;
        this.thumbnail = Count(thumbnail);
        this.maxLongEdge = maxLongEdge;
    }

    /// <summary>Accounts a decoded bitmap the instance now holds.</summary>
    private static Bitmap? Count(Bitmap? decoded)
    {
        return decoded;
    }

    /// <summary>The decoder behind lazily loaded previews; it may be replaced.</summary>
    internal static IImageCodec Codec { get; set; } = AvaloniaImageCodec.Instance;

    /// <summary>See <c>FileChipViewModel.Workspace</c>: where this picture's file copy belongs.</summary>
    internal string? Workspace { get; init; }

    public ImageBlock Block { get; }

    public long EncodedBytes { get; }

    /// <summary>"PNG · 123 KB", the tooltip of the thumbnail.</summary>
    public string Caption => ImageStrings.Caption(Block.MediaType, ImageAttachmentRules.Kilobytes(EncodedBytes));

    public Bitmap? Thumbnail
    {
        get
        {
            if (thumbnail is null && !loading && !released)
            {
                loading = true;
                suspended = false;
                Decoding = LoadAsync();
            }

            return thumbnail;
        }
    }

    /// <summary>The decode the getter started, so a caller that must wait for it (a test, a diagnostics probe) can await it.</summary>
    internal Task? Decoding { get; private set; }

    /// <summary>One thumbnail control attached to this row: the decoded bitmap is kept while at least one is showing it.</summary>
    internal void AttachView()
    {
        attachedViews++;
        suspended = false;
    }

    /// <summary>
    /// The last thumbnail control left the visual tree (virtualized row, closed drawer, inactive tab): dispose the decoded
    /// bitmap so off-screen rows do not keep pixels alive. The block keeps the encoded data, so attaching again decodes it
    /// lazily. A final <see cref="Release"/> still disposes for good.
    /// </summary>
    internal void DetachView()
    {
        if (attachedViews > 0)
        {
            attachedViews--;
        }

        if (attachedViews > 0 || released)
        {
            return;
        }

        suspended = true;
        if (thumbnail is { } decoded)
        {
            thumbnail = null;
            decoded.Dispose();
            OnPropertyChanged(nameof(Thumbnail));
        }
    }

    /// <summary>
    /// Forgets the decoded preview and disposes its bitmap: the row is gone (a rebuilt transcript, a closed tab) and nothing
    /// will show it again. Idempotent and final — the getter never starts a decode afterwards, so a released row cannot come
    /// back to life through a binding that still points at it, and the pixels are returned now instead of at the next GC.
    /// </summary>
    internal void Release()
    {
        if (released)
        {
            return;
        }

        released = true;
        if (thumbnail is { } decoded)
        {
            thumbnail = null;
            decoded.Dispose();
            OnPropertyChanged(nameof(Thumbnail));
        }
    }

    public void RefreshText() => OnPropertyChanged(nameof(Caption));

    private async Task LoadAsync()
    {
        var data = Block.Data;
        var codec = Codec;
        var maxEdge = maxLongEdge;
        var decoded = await Task.Run(() =>
        {
            try
            {
                var bytes = Convert.FromBase64String(data);
                return maxEdge > 0 ? codec.Thumbnail(bytes, maxEdge) : codec.Thumbnail(bytes);
            }
            catch (FormatException)
            {
                return null;
            }
        }).ConfigureAwait(true);
        loading = false;
        if (decoded is null)
        {
            return;
        }

        if (released || (suspended && attachedViews == 0))
        {
            // The row or its last view was released while the decode ran: nobody will show this bitmap.
            decoded.Dispose();
            return;
        }

        thumbnail = Count(decoded);
        OnPropertyChanged(nameof(Thumbnail));
    }
}

/// <summary>One image waiting in the composer: a thumbnail, its size caption, a remove button and the click that previews it.</summary>
internal sealed class PendingImageViewModel : ImageThumbnailViewModel, IAttachmentFile
{
    public PendingImageViewModel(ImageBlock block, long encodedBytes, Bitmap? thumbnail, Action<PendingImageViewModel> remove)
        : base(block, encodedBytes, thumbnail)
    {
        ArgumentNullException.ThrowIfNull(remove);
        RemoveCommand = new RelayCommand(() => remove(this));
        OpenCommand = new AsyncRelayCommand(_ => AttachmentOpener.OpenAsync(this));
    }

    public RelayCommand RemoveCommand { get; }

    /// <summary>Previews the picture in FORGE's own preview, exactly as a picture of a sent message is.</summary>
    public AsyncRelayCommand OpenCommand { get; }

    AttachmentKind IAttachmentFile.Kind => AttachmentKind.Image;

    string? IAttachmentFile.Materialize() => AttachmentFiles.Materialize(Block, Workspace);
}

/// <summary>An image of a message - a sent bubble in the transcript, or a chip waiting above the input: its thumbnail, and the
/// click that opens it.</summary>
internal sealed class MessageImageViewModel : ImageThumbnailViewModel, IAttachmentFile
{
    public MessageImageViewModel(ImageBlock block)
        : base(block, ContentPlaceholders.DecodedLength(block.Data), thumbnail: null)
    {
        OpenCommand = new AsyncRelayCommand(_ => AttachmentOpener.OpenAsync(this));
    }

    /// <summary>Opens the picture in FORGE's own preview.</summary>
    public AsyncRelayCommand OpenCommand { get; }

    AttachmentKind IAttachmentFile.Kind => AttachmentKind.Image;

    string? IAttachmentFile.Materialize() => AttachmentFiles.Materialize(Block, Workspace);
}
