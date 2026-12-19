using System.Buffers.Binary;
using System.IO.Compression;
using Forge.App.ViewModels;
using Forge.App.ViewModels.Preview;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// OpenCode's image normalization thresholds and passthrough rules, exercised through the real Avalonia codec.
/// </summary>
[Collection("forge-app-ui")]
public sealed class ImageNormalizationTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void The_limits_match_opencode_2000_by_2000_and_five_mib_of_base64()
    {
        Assert.Equal(2_000, ImageAttachmentRules.MaxWidth);
        Assert.Equal(2_000, ImageAttachmentRules.MaxHeight);
        Assert.Equal(5 * 1024 * 1024, ImageAttachmentRules.MaxBase64Bytes);
        Assert.Equal(384 * 1024, ImageAttachmentRules.PngPassthroughMaxBase64Bytes);
        Assert.True(ImageAttachmentRules.Fits(2_000, 2_000, 5 * 1024 * 1024));
        Assert.False(ImageAttachmentRules.Fits(2_001, 1_000, 100));
        Assert.False(ImageAttachmentRules.Fits(1_000, 2_001, 100));
        Assert.False(ImageAttachmentRules.Fits(100, 100, 5 * 1024 * 1024 + 1));
        Assert.Equal(8, ImageAttachmentRules.Base64Length(4));
        Assert.Equal(8, ImageAttachmentRules.Base64Length(6));
        Assert.Equal(4, ImageAttachmentRules.Base64Length(1));
    }

    [Fact]
    public void The_resize_candidates_start_at_the_2000_bound_and_shrink_by_three_quarters()
    {
        var sizes = ImageAttachmentRules.FitSizes(2_100, 64);

        Assert.Equal((2_000, 61), sizes[0]);
        Assert.Equal((1_500, 45), sizes[1]);
        Assert.Equal((1_125, 33), sizes[2]);
        Assert.Equal((1, 1), sizes[^1]);
        Assert.All(sizes, static size => Assert.True(size.Width <= 2_000 && size.Height <= 2_000));
        Assert.Equal([(2_000, 2_000), (1_500, 1_500), (1_125, 1_125)], ImageAttachmentRules.FitSizes(4_000, 4_000).Take(3));
        // A fitting image still yields its original dimensions as the first candidate when only its byte size needs work.
        Assert.Equal((1_800, 900), ImageAttachmentRules.FitSizes(1_800, 900)[0]);
    }

    [Fact]
    public Task An_oversized_image_is_scaled_to_the_2000_edge_and_fits_the_base64_limit() => SharedUi.RunAsync(() =>
    {
        var source = MakePng(2_100, 64);
        Assert.True(ImageHeader.TryReadSize(source, out var width, out var height));
        Assert.Equal(2_100, width);

        var result = AvaloniaImageCodec.Instance.Prepare(source, ImageAttachmentRules.Png);

        Assert.Equal(ImageAttachmentRules.Jpeg, result.MediaType);
        Assert.NotEmpty(result.Bytes);
        Assert.True(ImageHeader.TryReadSize(result.Bytes, out var resultWidth, out var resultHeight));
        Assert.Equal(2_000, resultWidth);
        Assert.Equal(61, resultHeight);
        Assert.True(ImageAttachmentRules.Base64Length(result.Bytes.Length) <= ImageAttachmentRules.MaxBase64Bytes);
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_fitting_opaque_png_over_the_passthrough_size_converts_to_jpeg_when_smaller() => SharedUi.RunAsync(() =>
    {
        var source = MakePng(800, 800, noise: true);
        var sourceBase64 = ImageAttachmentRules.Base64Length(source.Length);
        Assert.True(sourceBase64 > ImageAttachmentRules.PngPassthroughMaxBase64Bytes);
        Assert.True(sourceBase64 <= ImageAttachmentRules.MaxBase64Bytes);

        var result = AvaloniaImageCodec.Instance.Prepare(source, ImageAttachmentRules.Png);

        Assert.Equal(ImageAttachmentRules.Jpeg, result.MediaType);
        Assert.True(ImageAttachmentRules.Base64Length(result.Bytes.Length) < sourceBase64);
        Assert.True(ImageHeader.TryReadSize(result.Bytes, out var width, out var height));
        Assert.Equal((800, 800), (width, height));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Unsized_fitting_png_passes_through_byte_for_byte() => SharedUi.RunAsync(() =>
    {
        var result = AvaloniaImageCodec.Instance.Prepare(OnePixelPng, ImageAttachmentRules.Png);

        Assert.Equal(ImageAttachmentRules.Png, result.MediaType);
        Assert.Same(OnePixelPng, result.Bytes);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Unreadable_image_bytes_are_rejected_as_invalid_data() => SharedUi.RunAsync(() =>
    {
        Assert.Throws<InvalidDataException>(() => AvaloniaImageCodec.Instance.Prepare([1, 2, 3, 4], ImageAttachmentRules.Png));
        return Task.CompletedTask;
    });

    private static byte[] MakePng(int width, int height, bool noise = false)
    {
        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            var state = 0x12345678u;
            for (var y = 0; y < height; y++)
            {
                row[0] = 0;
                for (var x = 0; x < width; x++)
                {
                    if (noise)
                    {
                        state = (state * 1664525u) + 1013904223u;
                        var value = (byte)(state >> 24);
                        row[1 + x * 3] = value;
                        row[2 + x * 3] = (byte)(value ^ x);
                        row[3 + x * 3] = (byte)(value + y);
                    }
                    else
                    {
                        row[1 + x * 3] = (byte)(x * 13 + y);
                        row[2 + x * 3] = (byte)(x + y * 7);
                        row[3 + x * 3] = (byte)(x * 3 + y * 11);
                    }
                }

                zlib.Write(row);
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 2;
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, pixels.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);
        output.Write(type);
        output.Write(data);
        var crc = Crc32(type, data);
        Span<byte> checksum = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, crc);
        output.Write(checksum);
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in type)
        {
            crc = Step(crc, value);
        }

        foreach (var value in data)
        {
            crc = Step(crc, value);
        }

        return ~crc;

        static uint Step(uint current, byte value)
        {
            var next = current ^ value;
            for (var bit = 0; bit < 8; bit++)
            {
                next = (next & 1) != 0 ? 0xEDB88320u ^ (next >> 1) : next >> 1;
            }

            return next;
        }
    }
}
