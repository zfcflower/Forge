using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.ViewModels;
using Forge.App.Views;
using Xunit;

namespace Forge.App.Tests;

/// <summary>Where the realized transcript rows sit relative to the viewport, and the per-tick wheel contract they must obey.</summary>
internal static class TranscriptScrollProbe
{
    public static Dictionary<int, (double Y, bool Visible)> Positions(TranscriptListView list, ScrollViewer scroller)
    {
        var positions = new Dictionary<int, (double Y, bool Visible)>();
        var viewport = scroller.Viewport.Height;
        foreach (var container in list.GetRealizedContainers())
        {
            if (container.TranslatePoint(default, scroller) is not { } point)
            {
                continue;
            }

            var visible = point.Y < viewport && point.Y + container.Bounds.Height > 0;
            positions[list.IndexFromContainer(container)] = (point.Y, visible);
        }

        return positions;
    }

    public static void AssertVisibleRowsMoved(
        int tick,
        TranscriptViewModel transcript,
        IReadOnlyDictionary<int, (double Y, bool Visible)> previous,
        IReadOnlyDictionary<int, (double Y, bool Visible)> current,
        double step,
        double offset)
    {
        foreach (var (index, before) in previous)
        {
            if (!current.TryGetValue(index, out var after))
            {
                Assert.False(
                    before.Visible,
                    $"tick {tick}: visible row {index} ({transcript.Rows[index].GetType().Name}) left the realized window (offset {offset:F1})");
                continue;
            }

            if (!before.Visible && !after.Visible)
            {
                continue;
            }

            Assert.True(
                Math.Abs((after.Y - before.Y) - step) <= 1,
                $"tick {tick}: row {index} ({transcript.Rows[index].GetType().Name}) moved {after.Y - before.Y:F1} instead of the wheel step {step:F1} (offset {offset:F1})");
        }
    }
}
