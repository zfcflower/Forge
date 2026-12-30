using System.Collections.Concurrent;
using CushtyUI;
using CushtyUI.Imaging;

namespace Forge.UI.Cushty;

/// <summary>
/// Cached hand-drawn wavy rule replacing legacy <c>WavyUnderline</c> (6 px period, 1.1 px amplitude) for round-end
/// and compaction dividers. The tile is wide enough for typical transcript columns and drawn with <c>ImageFit.Cover</c>
/// so the wave stays at 1:1 scale while filling the flexible left/right line stretches.
/// </summary>
internal static class ForgeWavyLine
{
    private const int TileWidth = 504;
    private const int TileHeight = 5;
    private const double WaveLength = 6.0;
    private const double Amplitude = 1.1;
    private static readonly ConcurrentDictionary<uint, ImageSource> Cache = new();

    internal static void Render<TMessage>(Ui<TMessage> ui, ColorF stroke)
        where TMessage : struct
    {
        ui.Image(Get(stroke))
            .Height(TileHeight)
            .Grow()
            .Fit(ImageFit.Cover)
            .Decorative();
    }

    private static ImageSource Get(ColorF stroke) => Cache.GetOrAdd(Pack(stroke), static key => Build(key));

    internal static void TrimCache()
    {
        if (Cache.Count <= 8)
        {
            return;
        }

        foreach (var key in Cache.Keys)
        {
            if (Cache.TryRemove(key, out var source))
            {
                source.Dispose();
            }
        }
    }

    private static uint Pack(ColorF c)
    {
        var r = (uint)Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255);
        var g = (uint)Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255);
        var b = (uint)Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255);
        var a = (uint)Math.Clamp((int)MathF.Round(c.A * 255f), 0, 255);
        return (r << 24) | (g << 16) | (b << 8) | a;
    }

    private static ImageSource Build(uint rgba)
    {
        var r = (byte)((rgba >> 24) & 0xFF);
        var g = (byte)((rgba >> 16) & 0xFF);
        var b = (byte)((rgba >> 8) & 0xFF);
        var a = (byte)(rgba & 0xFF);
        var pixels = new byte[TileWidth * TileHeight * 4];
        const double mid = (TileHeight - 1) / 2.0;
        for (var px = 0; px < TileWidth; px++)
        {
            var x = px + 0.5;
            var centerY = mid - Amplitude * Math.Sin((2.0 * Math.PI * x) / WaveLength);
            for (var py = 0; py < TileHeight; py++)
            {
                var coverage = 0.0;
                for (var sample = 0; sample < 8; sample++)
                {
                    var sy = py + (sample + 0.5) / 8.0;
                    if (Math.Abs(sy - centerY) <= 0.5)
                    {
                        coverage += 1.0 / 8.0;
                    }
                }

                if (coverage <= 0.0)
                {
                    continue;
                }

                var offset = (py * TileWidth + px) * 4;
                pixels[offset] = r;
                pixels[offset + 1] = g;
                pixels[offset + 2] = b;
                pixels[offset + 3] = (byte)Math.Clamp((int)Math.Round(a * coverage), 0, 255);
            }
        }

        return ImageSource.FromPixels(TileWidth, TileHeight, pixels, 1f);
    }
}
