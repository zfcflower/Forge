using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The duration bar's geometry: linear shares of the steps' durations, narrow neighbours merged into one target, a failure
/// never merged and never thinner than its minimum, and a bar that always ends exactly at its container's edge - the four
/// rules a reader sees as "the bar shows where the time went".
/// </summary>
public sealed class TurnBarLayoutTests
{
    private static (int Count, TurnBarSlot[] Slots) Compute(double[] durations, byte[] flags, double width)
    {
        var slots = new TurnBarSlot[durations.Length];
        var count = TurnBarLayout.Compute(durations, flags, width, slots);
        return (count, slots);
    }

    private static double Span(int count, TurnBarSlot[] slots)
    {
        var total = TurnBarLayout.Gap * (count - 1);
        for (var slot = 0; slot < count; slot++)
        {
            total += slots[slot].Width;
        }

        return total;
    }

    // forge-app-sessions/R16
    [Fact]
    public void Four_equal_steps_share_the_width_equally()
    {
        var (count, slots) = Compute([1000, 1000, 1000, 1000], [0, 0, 0, 0], 100);

        Assert.Equal(4, count);
        Assert.Equal(100, Span(count, slots), 3);
        foreach (var slot in slots.AsSpan(0, count))
        {
            Assert.False(slot.IsCluster);
            Assert.Equal(1, slot.Count);
            Assert.Equal(23.5, slot.Width, 3);
        }
    }

    // forge-app-sessions/R16
    [Fact]
    public void A_step_twice_as_long_as_its_neighbour_is_twice_as_wide()
    {
        var (count, slots) = Compute([3000, 1000], [0, 0], 202);

        Assert.Equal(2, count);
        Assert.Equal(202, Span(count, slots), 3);
        Assert.Equal(3 * slots[1].Width, slots[0].Width, 3);
    }

    // forge-app-sessions/R17
    [Fact]
    public void A_failure_is_never_merged_and_its_thin_neighbours_keep_their_own_target()
    {
        // 1s, 20ms, 20ms (failed), 20ms, 1s at 200px: the failed step is exempt, the two 20ms neighbours have no narrow
        // companion on the side the failure separates them from, so each stays a (minimum-width) target of its own.
        var (count, slots) = Compute(
            [1000, 20, 20, 20, 1000],
            [0, 0, TurnBarLayout.FlagError, 0, 0],
            200);

        Assert.Equal(5, count);
        Assert.Equal(2, slots[2].First);
        Assert.Equal(1, slots[2].Count);
        Assert.False(slots[2].IsCluster);
        Assert.True(slots[2].Width >= TurnBarLayout.ErrorMin, $"a failure must stay clickable, got {slots[2].Width}");
        Assert.All(slots.AsSpan(0, count).ToArray(), slot => Assert.True(slot.Width >= TurnBarLayout.MergeBelow - 0.001));
        Assert.Equal(200, Span(count, slots), 3);
    }

    // forge-app-sessions/R17
    [Fact]
    public void Two_narrow_neighbours_become_one_cluster_wide_enough_to_click()
    {
        var (count, slots) = Compute([1000, 20, 20, 1000], [0, 0, 0, 0], 240);

        Assert.Equal(3, count);
        Assert.Equal(1, slots[1].First);
        Assert.Equal(2, slots[1].Count);
        Assert.True(slots[1].IsCluster);
        Assert.True(slots[1].Width >= TurnBarLayout.ClusterMin, $"a cluster must stay clickable, got {slots[1].Width}");
        Assert.Equal(240, Span(count, slots), 3);
    }

    // forge-app-sessions/R17
    [Fact]
    public void A_running_step_is_never_merged_into_a_cluster()
    {
        var (count, slots) = Compute(
            [1000, 10, 10, 1000],
            [0, TurnBarLayout.FlagActive, TurnBarLayout.FlagActive, 0],
            220);

        Assert.Equal(4, count);
        Assert.All(slots.AsSpan(0, count).ToArray(), slot => Assert.Equal(1, slot.Count));
        Assert.True(slots[1].Width >= TurnBarLayout.ActiveMin);
        Assert.True(slots[2].Width >= TurnBarLayout.ActiveMin);
        Assert.Equal(220, Span(count, slots), 3);
    }

    // forge-app-sessions/R16
    [Fact]
    public void A_hundred_steps_still_fill_the_container_exactly()
    {
        var durations = new double[120];
        var flags = new byte[120];
        for (var index = 0; index < durations.Length; index++)
        {
            durations[index] = 10 + (index % 7) * 15;
            flags[index] = index % 23 == 0 ? TurnBarLayout.FlagError : (byte)0;
        }

        var (count, slots) = Compute(durations, flags, 640);

        // A failure step is never inside a cluster, and the bar closes on the container's edge whatever the merge did.
        var step = 0;
        for (var slot = 0; slot < count; slot++)
        {
            if (!slots[slot].IsCluster)
            {
                Assert.Equal(1, slots[slot].Count);
            }

            for (var offset = 0; offset < slots[slot].Count; offset++)
            {
                if ((flags[step + offset] & TurnBarLayout.FlagError) != 0)
                {
                    Assert.Equal(1, slots[slot].Count);
                }
            }

            step += slots[slot].Count;
        }

        Assert.Equal(durations.Length, step);
        Assert.Equal(640, Span(count, slots), 3);
        Assert.True(count < durations.Length, "the narrow steps should have merged into fewer targets");
    }

    // forge-app-sessions/R16
    [Fact]
    public void A_zero_length_step_keeps_a_thin_slot_instead_of_disappearing()
    {
        var (count, slots) = Compute([0, 1000], [0, 0], 100);

        Assert.Equal(2, count);
        Assert.True(slots[0].Width > 0);
        Assert.True(slots[1].Width > slots[0].Width);
        Assert.Equal(100, Span(count, slots), 3);
    }

    // forge-app-sessions/R17
    [Fact]
    public void When_the_minimums_alone_would_overflow_the_bar_shrinks_them_instead()
    {
        var durations = new double[6];
        var flags = new byte[6];
        for (var index = 0; index < 6; index++)
        {
            durations[index] = 5;
            flags[index] = TurnBarLayout.FlagError;
        }

        var (count, slots) = Compute(durations, flags, 30);

        Assert.Equal(6, count);
        Assert.Equal(30, Span(count, slots), 3);
        Assert.All(slots.AsSpan(0, count).ToArray(), slot => Assert.True(slot.Width > 0));
    }
}
