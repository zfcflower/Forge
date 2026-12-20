namespace Forge.App.Services;

/// <summary>How much room the managed heap is taking relative to the memory governor's budgets.</summary>
internal enum MemoryPressureLevel
{
    Normal,
    Elevated,
    High,
}

/// <summary>
/// Process-wide memory governance for the AOT main program: it turns the GC's own committed/live figures into a
/// pressure level, sheds rebuildable caches first, and only then asks <see cref="HeapSettle"/> for a compacting pause at
/// a quiet moment. All callers are UI-thread events (turn end, window deactivation, session close), which is also the
/// thread the picture and diagram caches belong to; the compacting collection itself still runs on the thread pool.
/// </summary>
internal static class MemoryGovernor
{
    /// <summary>Committed managed heap above which rebuildable caches are trimmed and idle histories released.</summary>
    internal const long SoftLimitBytes = 160L * 1024 * 1024;

    /// <summary>Committed managed heap above which every rebuildable cache is dropped and smaller settle thresholds apply.</summary>
    internal const long HighLimitBytes = 320L * 1024 * 1024;

    /// <summary>
    /// Reclaimable bytes that justify a compacting collection while the heap is above <see cref="HighLimitBytes"/>.
    /// Below the high limit the stricter <see cref="HeapSettle.ThresholdBytes"/> still applies.
    /// </summary>
    internal const long PressureReclaimableBytes = 32L * 1024 * 1024;

    /// <summary>Picture-cache budget kept while under elevated pressure; the normal budget is larger.</summary>
    internal const int ElevatedPictureEntries = 8;
    internal const long ElevatedPictureBytes = 16L * 1024 * 1024;

    internal static MemoryPressureLevel LevelFor(long committedBytes) =>
        committedBytes >= HighLimitBytes
            ? MemoryPressureLevel.High
            : committedBytes >= SoftLimitBytes
                ? MemoryPressureLevel.Elevated
                : MemoryPressureLevel.Normal;

    /// <summary>Compile-time literal name for structured logging; avoids ZLogger's reflection-backed enum cache under NativeAOT.</summary>
    internal static string Name(MemoryPressureLevel level) => level switch
    {
        MemoryPressureLevel.Normal => "Normal",
        MemoryPressureLevel.Elevated => "Elevated",
        MemoryPressureLevel.High => "High",
        _ => "Unknown",
    };

    /// <summary>
    /// Whether a compacting collection is justified: the measured-session rule, or the smaller pressure rule while the
    /// heap is above the high limit. Both still require a full collection since the previous look and respect the
    /// cooldown, so a compaction can never run on back-to-back events or on a stale fragmentation figure.
    /// </summary>
    internal static bool ShouldCompact(
        MemoryPressureLevel level,
        long reclaimableBytes,
        int collections,
        int collectionsAtLastLook,
        TimeSpan sinceLastSettle) =>
        HeapSettle.ShouldSettle(reclaimableBytes, collections, collectionsAtLastLook, sinceLastSettle)
        || (level == MemoryPressureLevel.High
            && reclaimableBytes >= PressureReclaimableBytes
            && collections != collectionsAtLastLook
            && sinceLastSettle >= HeapSettle.Cooldown);

    /// <summary>The pressure level the previous cache sweep saw; the caches are purged on entering or escalating pressure.</summary>
    private static int lastReclaimedLevel;

    /// <summary>
    /// Drops or shrinks process-wide rebuildable caches under pressure. Their content is re-read or re-rendered on demand,
    /// so this trades a future cache miss for memory and never changes what the session owns. Purges run when pressure
    /// enters or escalates so a sustained level does not clear newly rendered diagrams or pictures on every check.
    /// </summary>
    internal static void ReclaimRebuildableCaches(MemoryPressureLevel level)
    {
        var previous = (MemoryPressureLevel)Interlocked.Exchange(ref lastReclaimedLevel, (int)level);
        if (level == MemoryPressureLevel.Normal)
        {
            ChatPictures.ResetBudget();
            return;
        }

        if (level != previous)
        {
            MermaidRenderService.Current.ClearCache();
        }

        if (level == MemoryPressureLevel.High)
        {
            // Keep the budget at one entry and drop every cached picture when the heap first reaches this level; a tile
            // already drawing keeps its own reference, and the shrunken budget stays in force until pressure passes.
            ChatPictures.TrimCache(1, ElevatedPictureBytes);
            if (previous != MemoryPressureLevel.High)
            {
                ChatPictures.ClearCache();
            }
        }
        else
        {
            ChatPictures.TrimCache(ElevatedPictureEntries, ElevatedPictureBytes);
        }
    }
}
