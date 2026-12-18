using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace Forge.App.Logging;

/// <summary>
/// One line per moment a heap compaction would consider running: start-up, a turn's end, a closed session, the window
/// losing focus, exit. Choosing that compaction's threshold needs the gap between what the GC heap has committed and what
/// it actually carries, measured in a real session — so the rows are written at those moments and nowhere else. A timer
/// would bury them in noise, and a collection here would destroy the very figure it is meant to observe: every value comes
/// from <see cref="GC.GetGCMemoryInfo"/>, which reads a snapshot and never collects.
/// <para>The shape is fixed because the trail is read as a column, after the fact: `heap &lt;moment&gt; committed=…
/// objects=… gap=… fragmented=… gen2=… pauseMs=…`, one mebibyte with one decimal; <c>pauseMs</c> is the total pause of the
/// last collection, which is the cost a move of the settle point would be trading against.</para>
/// </summary>
internal static class HeapReadout
{
    /// <summary>Writes the row for <paramref name="moment"/>; the name is the point the figures were taken at.</summary>
    internal static void Row(string moment)
    {
        var info = GC.GetGCMemoryInfo();
        var pause = 0d;
        if (!info.PauseDurations.IsEmpty)
        {
            foreach (var duration in info.PauseDurations)
            {
                pause += duration.TotalMilliseconds;
            }
        }

        using var process = Process.GetCurrentProcess();
        AppLogs.Memory.ZLogInformation(
            $"heap {moment} committed={Megabytes(info.TotalCommittedBytes)} objects={Megabytes(info.HeapSizeBytes)}"
            + $" gap={Megabytes(info.TotalCommittedBytes - info.HeapSizeBytes)} fragmented={Megabytes(info.FragmentedBytes)}"
            + $" gen2={GC.CollectionCount(2).ToString(CultureInfo.InvariantCulture)}"
            + $" pauseMs={pause.ToString("F1", CultureInfo.InvariantCulture)}"
            + $" ws={Megabytes(Environment.WorkingSet)} private={Megabytes(process.PrivateMemorySize64)}");
    }

    private static string Megabytes(long bytes) =>
        (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);
}
