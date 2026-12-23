using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The duration bar's geometry: square-root shares of the steps' durations, narrow neighbours merged into one target, a failure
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
        var total = 0d;
        var visible = 0;
        for (var slot = 0; slot < count; slot++)
        {
            var width = slots[slot].Width;
            if (width <= 0)
            {
                continue;
            }

            if (visible++ > 0)
            {
                total += TurnBarLayout.Gap;
            }

            total += width;
        }

        return total;
    }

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
            Assert.Equal(24.25, slot.Width, 3);
        }
    }

    [Fact]
    public void A_step_four_times_as_long_as_its_neighbour_is_twice_as_wide()
    {
        var (count, slots) = Compute([4000, 1000], [0, 0], 202);

        Assert.Equal(2, count);
        Assert.Equal(202, Span(count, slots), 3);
        Assert.Equal(2 * slots[1].Width, slots[0].Width, 3);
    }

    [Fact]
    public void A_failure_is_never_merged_and_its_thin_neighbours_keep_their_own_target()
    {
        // 10s, 2ms, 2ms (failed), 2ms, 10s at 200px: the failed step is exempt, the two 2ms neighbours have no narrow
        // companion on the side the failure separates them from, so each stays a (minimum-width) target of its own.
        var (count, slots) = Compute(
            [10000, 2, 2, 2, 10000],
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

    [Fact]
    public void Two_narrow_neighbours_become_one_cluster_wide_enough_to_click()
    {
        var (count, slots) = Compute([10000, 2, 2, 10000], [0, 0, 0, 0], 240);

        Assert.Equal(3, count);
        Assert.Equal(1, slots[1].First);
        Assert.Equal(2, slots[1].Count);
        Assert.True(slots[1].IsCluster);
        Assert.True(slots[1].Width >= TurnBarLayout.ClusterMin, $"a cluster must stay clickable, got {slots[1].Width}");
        Assert.Equal(240, Span(count, slots), 3);
    }

    [Fact]
    public void A_running_step_is_never_merged_into_a_cluster()
    {
        var (count, slots) = Compute(
            [10000, 2, 2, 10000],
            [0, TurnBarLayout.FlagActive, TurnBarLayout.FlagActive, 0],
            220);

        Assert.Equal(4, count);
        Assert.All(slots.AsSpan(0, count).ToArray(), slot => Assert.Equal(1, slot.Count));
        Assert.True(slots[1].Width >= TurnBarLayout.ActiveMin);
        Assert.True(slots[2].Width >= TurnBarLayout.ActiveMin);
        Assert.Equal(220, Span(count, slots), 3);
    }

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

    [Fact]
    public void A_zero_length_step_keeps_a_thin_slot_instead_of_disappearing()
    {
        var (count, slots) = Compute([0, 1000], [0, 0], 100);

        Assert.Equal(2, count);
        Assert.True(slots[0].Width > 0);
        Assert.True(slots[1].Width > slots[0].Width);
        Assert.Equal(100, Span(count, slots), 3);
    }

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

    [Fact]
    public void A_cluster_is_weighted_by_the_square_root_of_its_combined_duration()
    {
        // Twenty 2ms steps merge beside one 10s step at 400px: weighting by sqrt(40) keeps the cluster compact (~23.67px),
        // whereas summing individual square roots would inflate it by subadditivity (~87.87px).
        var durations = new double[21];
        Array.Fill(durations, 2, 0, 20);
        durations[20] = 10000;

        var (count, slots) = Compute(durations, new byte[21], 400);

        var expectedCluster = Math.Sqrt(40) / (Math.Sqrt(40) + Math.Sqrt(10000)) * (400 - TurnBarLayout.Gap);
        Assert.Equal(2, count);
        Assert.Equal(0, slots[0].First);
        Assert.Equal(20, slots[0].Count);
        Assert.True(slots[0].IsCluster);
        Assert.Equal(expectedCluster, slots[0].Width, 3);
        Assert.Equal(400 - TurnBarLayout.Gap - expectedCluster, slots[1].Width, 3);
        Assert.Equal(400, Span(count, slots), 3);
    }

    [Fact]
    public void Floor_water_filling_converges_across_multiple_passes_and_keeps_free_slots_proportional()
    {
        // Weights [1, 4, 10, 20] (sum 35), floors [18, 9, 6, 6], budget 87 (90px minus 3×1px gaps):
        // pass 1 (lambda = 87/35 ≈ 2.486) clamps only slot 0 (2.486 <= 18) while slot 1 is above its floor (9.943 > 9);
        // pass 2 (lambda = (87-18)/34 = 69/34 ≈ 2.029) pulls slot 1 below its floor (276/34 ≈ 8.118 <= 9) and clamps it too;
        // pass 3 (lambda = (87-27)/30 = 2.0) gives exact widths [18, 9, 20, 40] with slots 2 and 3 in exact 1:2 ratio.
        var (count, slots) = Compute(
            [1, 16, 100, 400],
            [TurnBarLayout.FlagActive, TurnBarLayout.FlagError, 0, 0],
            90);

        Assert.Equal(4, count);
        Assert.All(slots.AsSpan(0, count).ToArray(), slot =>
        {
            Assert.False(slot.IsCluster);
            Assert.Equal(1, slot.Count);
        });
        Assert.Equal(18, slots[0].Width, 6);
        Assert.Equal(9, slots[1].Width, 6);
        Assert.Equal(20, slots[2].Width, 6);
        Assert.Equal(40, slots[3].Width, 6);
        Assert.Equal(90, Span(count, slots), 6);
    }

    [Fact]
    public void A_background_job_segment_is_fixed_width_and_excluded_from_duration_shares()
    {
        // 1s + 9s + 4s at 506px with the middle step a fixed background job: the 104px job slot is reserved, and the two
        // timed steps share only the remaining width in their 1:2 square-root ratio (sqrt(1000):sqrt(4000)).
        var (count, slots) = Compute(
            [1000, 9000, 4000],
            [0, TurnBarLayout.FlagFixed, 0],
            506);

        Assert.Equal(3, count);
        Assert.Equal(TurnBarLayout.FixedWidth, slots[1].Width, 3);
        Assert.False(slots[1].IsCluster);
        Assert.Equal(1, slots[1].Count);
        Assert.Equal(1, slots[1].First);

        var remaining = 506 - (TurnBarLayout.Gap * 2) - TurnBarLayout.FixedWidth;
        Assert.Equal(remaining / 3, slots[0].Width, 3);
        Assert.Equal(remaining * 2 / 3, slots[2].Width, 3);
        Assert.Equal(506, Span(count, slots), 3);

        // A background segment is never absorbed into a narrow cluster even when its call took almost no time.
        var (narrowCount, narrowSlots) = Compute(
            [1000, 1, 1, 1000],
            [0, TurnBarLayout.FlagFixed, 0, 0],
            240);
        Assert.True(narrowCount >= 3);
        Assert.Equal(TurnBarLayout.FixedWidth, narrowSlots[1].Width, 3);
        Assert.Equal(1, narrowSlots[1].Count);
        Assert.Equal(240, Span(narrowCount, narrowSlots), 3);
    }

    [Fact]
    public void A_stage_of_background_jobs_alone_shares_the_bar_between_them()
    {
        // No timed step to weigh: three background jobs at 600px had no owner for the width left over after their 3×104px,
        // and the bar stopped at 316px of its container.
        var (count, slots) = Compute(
            [1000, 2000, 3000],
            [TurnBarLayout.FlagFixed, TurnBarLayout.FlagFixed, TurnBarLayout.FlagFixed],
            600);

        Assert.Equal(3, count);
        Assert.Equal(600, Span(count, slots), 3);
        foreach (var slot in slots.AsSpan(0, count))
        {
            Assert.False(slot.IsCluster);
            Assert.Equal(1, slot.Count);
            Assert.Equal((600 - (TurnBarLayout.Gap * 2)) / 3, slot.Width, 3);
        }
    }

    [Fact]
    public void A_background_segment_never_takes_a_timed_segment_below_its_minimum()
    {
        // Ten failed steps (9px floor each) around a background job in a 120px bar: the job used to claim the whole bar and
        // the failures were laid out 0px wide, leaving nothing to see or click.
        var durations = new double[11];
        var flags = new byte[11];
        for (var index = 0; index < durations.Length; index++)
        {
            durations[index] = 1000;
            flags[index] = TurnBarLayout.FlagError;
        }

        flags[5] = TurnBarLayout.FlagFixed;

        var (count, slots) = Compute(durations, flags, 120);

        Assert.Equal(11, count);
        Assert.Equal(20, slots[5].Width, 3);
        for (var index = 0; index < count; index++)
        {
            if (index == 5)
            {
                Assert.Equal(1, slots[index].Count);
                Assert.Equal(TurnBarLayout.FlagFixed, flags[slots[index].First]);
                continue;
            }

            Assert.Equal(TurnBarLayout.ErrorMin, slots[index].Width, 3);
        }

        Assert.Equal(120, Span(count, slots), 3);
    }

    [Fact]
    public void A_zero_width_fixed_slot_frees_its_gap_for_the_visible_segments()
    {
        // Twelve failed steps (9px floor each = 108px) plus one fixed background job in a 120px bar:
        // with 12 gaps of 1px the room left for the fixed slot is 0px, so it disappears and its 1px gap returns to the
        // twelve visible error slots (120 - 11×1 = 109px total, 109/12 each).
        var durations = new double[13];
        var flags = new byte[13];
        for (var index = 0; index < durations.Length; index++)
        {
            durations[index] = 1000;
            flags[index] = TurnBarLayout.FlagError;
        }

        flags[6] = TurnBarLayout.FlagFixed;

        var (count, slots) = Compute(durations, flags, 120);

        Assert.Equal(13, count);
        Assert.Equal(0, slots[6].Width, 6);
        Assert.Equal(1, slots[6].Count);
        Assert.Equal(TurnBarLayout.FlagFixed, flags[slots[6].First]);

        const double expectedErrorWidth = 109d / 12;
        for (var index = 0; index < count; index++)
        {
            if (index == 6)
            {
                continue;
            }

            Assert.Equal(expectedErrorWidth, slots[index].Width, 6);
            Assert.True(slots[index].Width >= TurnBarLayout.ErrorMin);
        }

        Assert.Equal(120, Span(count, slots), 6);
    }

    [Fact]
    public void Stage_name_picks_highest_frequency_tool_and_breaks_interleaved_ties_by_first_appearance()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        var at = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        transcript.AddUserMessage("go", at);
        var card = transcript.BeginTurn(at);

        foreach (var (id, name) in new[] { ("1", "read"), ("2", "bash"), ("3", "grep"), ("4", "bash"), ("5", "read") })
        {
            var call = new ToolCall(id, name, "{}");
            card.AddTool(call, at);
            card.CompleteTool(call, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), at.AddSeconds(1));
        }

        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        // read and bash are tied at 2 each, interleaved by grep; read appeared first so it wins the tie.
        Assert.Equal("read", bar.StageName);

        var extra = new ToolCall("6", "bash", "{}");
        card.AddTool(extra, at.AddSeconds(1));
        card.CompleteTool(extra, new ToolResult([new Forge.Abstractions.TextBlock("ok")]), at.AddSeconds(2));
        // bash now has 3 vs read's 2, so StageName updates cleanly.
        Assert.Equal("bash", bar.StageName);
    }
}
