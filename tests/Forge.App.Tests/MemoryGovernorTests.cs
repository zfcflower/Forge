using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The memory governor's pressure levels and settle trigger. The budgets are the process's committed managed heap: caches
/// are shed from <see cref="MemoryGovernor.SoftLimitBytes"/> and the smaller reclaimable threshold applies only while the
/// heap is above <see cref="MemoryGovernor.HighLimitBytes"/>, still behind a full collection and the settle cooldown so a
/// quiet moment cannot run back-to-back compacting pauses.
/// </summary>
public sealed class MemoryGovernorTests
{
    [Theory]
    [InlineData(48, 0)]
    [InlineData(159, 0)]
    [InlineData(160, 1)]
    [InlineData(319, 1)]
    [InlineData(320, 2)]
    [InlineData(559, 2)]
    public void The_committed_managed_heap_selects_the_pressure_level(long committedMegabytes, int expected)
    {
        Assert.Equal((MemoryPressureLevel)expected, MemoryGovernor.LevelFor(committedMegabytes * 1024 * 1024));
    }

    [Theory]
    // Elevated pressure still uses the measured 96 MB threshold.
    [InlineData(1, 95, 12, 11, 60, false)]
    [InlineData(1, 96, 12, 11, 60, true)]
    // High pressure lowers the reclaimable threshold to 32 MB but keeps the full-collection and cooldown guards.
    [InlineData(2, 31, 12, 11, 60, false)]
    [InlineData(2, 32, 12, 12, 60, false)]
    [InlineData(2, 32, 12, 11, 59, false)]
    [InlineData(2, 32, 12, 11, 60, true)]
    // Normal pressure never compacts below the measured threshold.
    [InlineData(0, 95, 12, 11, 60, false)]
    public void High_pressure_lowers_the_reclaimable_threshold_without_removing_the_settle_guards(
        int level,
        long reclaimableMegabytes,
        int collections,
        int collectionsAtLastLook,
        int secondsSinceLastSettle,
        bool expected)
    {
        Assert.Equal(
            expected,
            MemoryGovernor.ShouldCompact(
                (MemoryPressureLevel)level,
                reclaimableMegabytes * 1024 * 1024,
                collections,
                collectionsAtLastLook,
                TimeSpan.FromSeconds(secondsSinceLastSettle)));
    }
}
