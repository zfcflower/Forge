using Forge.App.Services;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The heap settle: what a compacting collection would give back, when it is worth its pause, and that the collection really
/// gives that much back. The figures below are the shapes measured in a real session (302 MB committed with ~111 MB live,
/// i.e. ~190 MB reclaimable) and the threshold chosen from them.
/// </summary>
public sealed class HeapSettleTests
{
    [Fact]
    public void Reclaimable_bytes_are_the_committed_bytes_that_carry_no_object()
    {
        // A real session's peak: objects−fragmented is the live heap, and the rest of committed is what a compaction frees.
        Assert.Equal(192L * 1024 * 1024, HeapSettle.ReclaimableBytes(302L * 1024 * 1024, 245L * 1024 * 1024, 135L * 1024 * 1024));
    }

    [Theory]
    [InlineData(192, 12, 11, 60, true)]   // the peak of the measured session, a full collection behind it, cooldown elapsed
    [InlineData(192, 12, 12, 60, false)]  // no full collection since the last look: the fragmentation figure is a young one's
    [InlineData(192, 12, 11, 59, false)]  // inside the cooldown
    [InlineData(95, 12, 11, 60, false)]   // below the threshold the measured session justified
    public void A_settle_needs_the_threshold_a_full_collection_and_the_cooldown(
        long reclaimableMegabytes,
        int collections,
        int collectionsAtLastLook,
        int secondsSinceLastSettle,
        bool expected)
    {
        var reclaimable = reclaimableMegabytes * 1024 * 1024;
        Assert.Equal(
            expected,
            HeapSettle.ShouldSettle(reclaimable, collections, collectionsAtLastLook, TimeSpan.FromSeconds(secondsSinceLastSettle)));
    }

    [Fact]
    public void A_compaction_gives_back_the_bytes_the_estimate_promised()
    {
        // The shape a session leaves behind: waves of short-lived arrays with a survivor between them, each wave swept (not
        // compacted) by a full collection, so the old generation fills with room that only compaction returns.
        var survivors = new List<object>();
        for (var wave = 0; wave < 12; wave++)
        {
            var batch = new object[200_000];
            for (var i = 0; i < batch.Length; i++)
            {
                batch[i] = new byte[i % 32 == 0 ? 1024 : 200];
            }

            for (var i = 0; i < batch.Length; i += 32)
            {
                survivors.Add(batch[i]);
            }

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        }

        var estimate = HeapSettle.ReclaimableBytes(GC.GetGCMemoryInfo());
        var (before, after, pause) = HeapSettle.Compact();

        Assert.True(before - after >= 24L * 1024 * 1024, $"committed went {before / (1024 * 1024)} -> {after / (1024 * 1024)} MB");
        // The estimate is what the threshold is compared against, so it has to predict the collection that follows it.
        // GC retains committed region/ephemeral headroom (~17 MB observed in a full test host), so actual can trail
        // estimate by up to 24 MB; keep the underestimate side tight at 16 MB.
        var actual = before - after;
        Assert.True(
            estimate - actual <= 24L * 1024 * 1024 && actual - estimate <= 16L * 1024 * 1024,
            $"estimate {estimate / (1024 * 1024)} MB vs actual {actual / (1024 * 1024)} MB");
        Assert.True(pause > TimeSpan.Zero);
        GC.KeepAlive(survivors);
    }
}
