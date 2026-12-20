using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Forge.App.Logging;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace Forge.App.Services;

/// <summary>
/// Gives back the room a closed session leaves behind. A full collection frees the objects but keeps every segment that still
/// holds a survivor, so after a few sessions the managed heap is two to three times its live size and stays there — a real
/// 63 minute session reached 302 MB committed with ~111 MB live. Only a compacting collection packs the survivors and
/// decommits the rest.
/// <para>It runs where the pause costs nothing — the window losing focus, a turn's end — and never on a timer or the moment a
/// tab closes: closing a tab is something the user watches, and three tabs in a row are one release. Each look is gated three
/// ways: the amount that would come back must clear <see cref="ThresholdBytes"/> (measured: every firing moment in that
/// session returned 107–192 MB, and the threshold below it only doubles the count for half the gain), a full collection must
/// have happened since the previous look (<see cref="GCMemoryInfo.FragmentedBytes"/> is the last collection's figure and a
/// young collection's answer says nothing about the old generation), and at most one compaction per
/// <see cref="Cooldown"/>.</para>
/// </summary>
internal static class HeapSettle
{
    /// <summary>The committed bytes that would come back, below which the pause is not worth taking.</summary>
    internal const long ThresholdBytes = 96L * 1024 * 1024;

    /// <summary>At most one compaction per this interval: the debris of three closed tabs is still one release.</summary>
    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

    private static readonly Lock Gate = new();

    private static long lastSettledTicks;
    private static int gen2AtLastLook = -1;

    /// <summary>
    /// What one compacting collection would give back right now: the committed bytes that carry no object. Fragmentation is
    /// the space between objects, so the live heap is <paramref name="heapSizeBytes"/> minus it — the same figure
    /// <c>GC.GetTotalMemory(false)</c> reports, and one this estimate was checked against a real compaction.
    /// </summary>
    internal static long ReclaimableBytes(long committedBytes, long heapSizeBytes, long fragmentedBytes) =>
        committedBytes - (heapSizeBytes - fragmentedBytes);

    /// <summary>What <see cref="ReclaimableBytes"/> says about the heap as the GC last reported it.</summary>
    internal static long ReclaimableBytes(GCMemoryInfo info) =>
        ReclaimableBytes(info.TotalCommittedBytes, info.HeapSizeBytes, info.FragmentedBytes);

    /// <summary>Whether the figures justify the pause.</summary>
    /// <param name="reclaimableBytes">What the collection would give back, from <see cref="ReclaimableBytes(long, long, long)"/>.</param>
    /// <param name="collections">Full collections so far, <c>GC.CollectionCount(2)</c>.</param>
    /// <param name="collectionsAtLastLook">
    /// The same count when the previous settle ran; equal means the fragmentation figure is stale, since it belongs to the last
    /// collection and the one that follows a settle is the settle's own.
    /// </param>
    /// <param name="sinceLastSettle">Time since the last compaction this process ran.</param>
    internal static bool ShouldSettle(long reclaimableBytes, int collections, int collectionsAtLastLook, TimeSpan sinceLastSettle) =>
        reclaimableBytes >= ThresholdBytes && collections != collectionsAtLastLook && sinceLastSettle >= Cooldown;

    /// <summary>
    /// One compacting collection of both the old generation and the large object heap; returns what it saw before and after and
    /// how long the world stood still.
    /// </summary>
    internal static (long Before, long After, TimeSpan Pause) Compact()
    {
        var before = GC.GetGCMemoryInfo().TotalCommittedBytes;
        var pause = Stopwatch.StartNew();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        pause.Stop();
        return (before, GC.GetGCMemoryInfo().TotalCommittedBytes, pause.Elapsed);
    }

    /// <summary>
    /// A moment where a stop-the-world pause costs the user nothing. Evaluates, and when the guards pass runs one compaction on
    /// the thread pool: the collection stops the world either way, but the dispatcher need not wait on it.
    /// </summary>
    /// <param name="moment">What just happened, for the trail: <c>window-deactivated</c>, <c>turn-completed</c>.</param>
    internal static void OnQuietMoment(string moment)
    {
        var info = GC.GetGCMemoryInfo();
        var reclaimable = ReclaimableBytes(info);
        var level = MemoryGovernor.LevelFor(info.TotalCommittedBytes);
        MemoryGovernor.ReclaimRebuildableCaches(level);
        if (level != MemoryPressureLevel.Normal)
        {
            AppLogs.Memory.ZLogInformation(
                $"memory pressure {MemoryGovernor.Name(level)} at {moment}: committed={Megabytes(info.TotalCommittedBytes)}MB"
                + $" reclaimable={Megabytes(reclaimable)}MB caches=reclaimed");
        }

        var collections = GC.CollectionCount(2);
        var now = DateTimeOffset.UtcNow;
        lock (Gate)
        {
            var since = lastSettledTicks == 0
                ? TimeSpan.MaxValue
                : TimeSpan.FromTicks(now.UtcTicks - lastSettledTicks);
            if (!MemoryGovernor.ShouldCompact(level, reclaimable, collections, gen2AtLastLook, since))
            {
                return;
            }

            gen2AtLastLook = collections;
            lastSettledTicks = now.UtcTicks;
        }

        AppLogs.Memory.ZLogInformation(
            $"heap settling at {moment}: committed={Megabytes(info.TotalCommittedBytes)}MB"
            + $" reclaimable={Megabytes(reclaimable)}MB gen2={collections.ToString(CultureInfo.InvariantCulture)}");
        _ = Task.Run(() =>
        {
            try
            {
                var (before, after, pause) = Compact();
                AppLogs.Memory.ZLogInformation(
                    $"heap settled before={Megabytes(before)}MB after={Megabytes(after)}MB"
                    + $" reclaimed={Megabytes(before - after)}MB paused={pause.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}ms");
                HeapReadout.Row("settled");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLogs.Memory.ZLogWarning($"settling the heap failed: {ex.Message}");
            }
        });
    }

    private static string Megabytes(long bytes) =>
        (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture);
}
