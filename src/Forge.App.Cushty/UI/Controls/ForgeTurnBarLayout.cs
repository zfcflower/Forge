using System.Buffers;

namespace Forge.UI.Cushty;

/// <summary>
/// One laid-out visual slot produced by <see cref="ForgeTurnBarLayout.Compute"/>.
/// A single slot represents either one step (<see cref="Count"/> == 1) or a merged cluster of adjacent narrow steps (<see cref="IsCluster"/> == true).
/// </summary>
public struct ForgeTurnBarSlot
{
    public int First { get; set; }
    public int Count { get; set; }
    public float Width { get; set; }
    public bool IsCluster { get; set; }
}

/// <summary>
/// Allocation-free 1:1 port of legacy <c>TurnBarLayout</c> (<c>Forge.App/ViewModels/Transcript.Steps.cs</c>):
/// square-root duration weighting, narrow-neighbour clustering (<see cref="MergeBelow"/>),
/// fixed-width background job segments (<see cref="FixedWidth"/>), and exact floor water-filling.
/// </summary>
public static class ForgeTurnBarLayout
{
    public const double Gap = 1.0;
    public const double MergeBelow = 6.0;
    public const double ClusterMin = 16.0;
    public const double ErrorMin = 9.0;
    public const double ActiveMin = 18.0;
    public const double FixedWidth = 104.0;

    public const byte FlagError = 1;
    public const byte FlagActive = 2;
    public const byte FlagFixed = 4;

    private const int StackLimit = 64;

    public static int Compute(
        ReadOnlySpan<double> durationsMs,
        ReadOnlySpan<byte> flags,
        double width,
        Span<ForgeTurnBarSlot> slots)
    {
        var count = Math.Min(durationsMs.Length, flags.Length);
        if (count == 0 || slots.Length == 0 || width <= 0)
        {
            return 0;
        }

        var total = 0d;
        var fixedCount = 0;
        for (var i = 0; i < count; i++)
        {
            if ((flags[i] & FlagFixed) != 0)
            {
                fixedCount++;
                continue;
            }

            total += Weight(durationsMs[i]);
        }

        var usable = Math.Max(0d, width - (Gap * (count - 1)) - (fixedCount * FixedWidth));
        var natural = total > 0 ? usable / total : 0d;

        var slotCount = 0;
        var open = -1;
        for (var i = 0; i < count; i++)
        {
            var isFixed = (flags[i] & FlagFixed) != 0;
            var isExempt = isFixed || (flags[i] & (FlagError | FlagActive)) != 0;
            var tooNarrow = !isFixed && Weight(durationsMs[i]) * natural < MergeBelow;
            if (!isExempt && tooNarrow)
            {
                if (open < 0)
                {
                    if (slotCount >= slots.Length)
                    {
                        break;
                    }

                    open = slotCount++;
                    slots[open] = new ForgeTurnBarSlot { First = i, Count = 0, IsCluster = false };
                }

                slots[open].Count++;
                continue;
            }

            if (slotCount >= slots.Length)
            {
                break;
            }

            open = -1;
            slots[slotCount++] = new ForgeTurnBarSlot { First = i, Count = 1, IsCluster = false };
        }

        var totalAvailable = Math.Max(0d, width - (Gap * (slotCount - 1)));
        var fixedSlotCount = 0;
        var weightedSlotCount = 0;
        var weightedFloorTotal = 0d;
        for (var s = 0; s < slotCount; s++)
        {
            ref var geometry = ref slots[s];
            if (geometry.Count == 1 && (flags[geometry.First] & FlagFixed) != 0)
            {
                fixedSlotCount++;
                continue;
            }

            weightedSlotCount++;
            weightedFloorTotal += Floor(geometry, flags);
        }

        var fixedWidth = FixedWidth;
        if (fixedSlotCount > 0)
        {
            if (weightedSlotCount == 0)
            {
                fixedWidth = totalAvailable / fixedSlotCount;
            }
            else
            {
                var room = Math.Max(0d, totalAvailable - weightedFloorTotal);
                if (fixedSlotCount * FixedWidth > room)
                {
                    fixedWidth = room / fixedSlotCount;
                }
            }
        }

        if (weightedSlotCount == 0)
        {
            for (var s = 0; s < slotCount; s++)
            {
                slots[s].Width = (float)fixedWidth;
                slots[s].IsCluster = false;
            }

            return slotCount;
        }

        var weightedAvailable = fixedSlotCount > 0 && fixedWidth <= 0
            ? Math.Max(0d, width - (Gap * (weightedSlotCount - 1)))
            : Math.Max(0d, totalAvailable - (fixedSlotCount * fixedWidth));

        var activeSlots = slots[..slotCount];
        if (weightedSlotCount <= StackLimit)
        {
            Span<double> scratch = stackalloc double[weightedSlotCount * 2];
            AssignWeightedWidths(
                durationsMs,
                flags,
                activeSlots,
                weightedSlotCount,
                weightedAvailable,
                fixedWidth,
                scratch[..weightedSlotCount],
                scratch[weightedSlotCount..]);
        }
        else
        {
            var pooled = ArrayPool<double>.Shared.Rent(weightedSlotCount * 2);
            try
            {
                var scratch = pooled.AsSpan(0, weightedSlotCount * 2);
                AssignWeightedWidths(
                    durationsMs,
                    flags,
                    activeSlots,
                    weightedSlotCount,
                    weightedAvailable,
                    fixedWidth,
                    scratch[..weightedSlotCount],
                    scratch[weightedSlotCount..]);
            }
            finally
            {
                ArrayPool<double>.Shared.Return(pooled);
            }
        }

        return slotCount;
    }

    private static void AssignWeightedWidths(
        ReadOnlySpan<double> durationsMs,
        ReadOnlySpan<byte> flags,
        Span<ForgeTurnBarSlot> slots,
        int weightedSlotCount,
        double weightedAvailable,
        double fixedWidth,
        Span<double> weights,
        Span<double> floors)
    {
        var sumWeights = 0d;
        var sumFloors = 0d;
        var wi = 0;
        for (var s = 0; s < slots.Length; s++)
        {
            ref var geometry = ref slots[s];
            if (geometry.Count == 1 && (flags[geometry.First] & FlagFixed) != 0)
            {
                geometry.Width = (float)fixedWidth;
                geometry.IsCluster = false;
                continue;
            }

            geometry.IsCluster = geometry.Count > 1;
            var w = 0d;
            for (var k = 0; k < geometry.Count; k++)
            {
                w += Weight(durationsMs[geometry.First + k]);
            }

            var fl = Floor(geometry, flags);
            weights[wi] = w;
            floors[wi] = fl;
            sumWeights += w;
            sumFloors += fl;
            wi++;
        }

        // Exact floor water-filling: if floors exceed available space, scale floors proportionally;
        // otherwise lock any slot whose proportional share falls below its floor and redistribute remainder.
        if (sumFloors >= weightedAvailable && sumFloors > 0)
        {
            var scale = weightedAvailable / sumFloors;
            wi = 0;
            for (var s = 0; s < slots.Length; s++)
            {
                if (slots[s].Count == 1 && (flags[slots[s].First] & FlagFixed) != 0)
                {
                    continue;
                }

                slots[s].Width = (float)(floors[wi++] * scale);
            }

            return;
        }

        // Iterative water-filling (converges in <= weightedSlotCount passes, typically 1-2)
        bool[]? rentedLocked = null;
        Span<bool> locked = weightedSlotCount <= StackLimit
            ? stackalloc bool[weightedSlotCount]
            : (rentedLocked = ArrayPool<bool>.Shared.Rent(weightedSlotCount)).AsSpan(0, weightedSlotCount);
        if (rentedLocked is not null)
        {
            locked.Clear();
        }

        try
        {
            var remainingWidth = weightedAvailable;
            var remainingWeight = sumWeights;

            for (var pass = 0; pass < weightedSlotCount; pass++)
            {
                var anyNewlyLocked = false;
                var unit = remainingWeight > 0 ? remainingWidth / remainingWeight : 0d;
                for (var i = 0; i < weightedSlotCount; i++)
                {
                    if (locked[i])
                    {
                        continue;
                    }

                    if (weights[i] * unit < floors[i])
                    {
                        locked[i] = true;
                        remainingWidth = Math.Max(0d, remainingWidth - floors[i]);
                        remainingWeight = Math.Max(0d, remainingWeight - weights[i]);
                        anyNewlyLocked = true;
                    }
                }

                if (!anyNewlyLocked)
                {
                    break;
                }
            }

            var finalUnit = remainingWeight > 0 ? remainingWidth / remainingWeight : 0d;
            wi = 0;
            for (var s = 0; s < slots.Length; s++)
            {
                if (slots[s].Count == 1 && (flags[slots[s].First] & FlagFixed) != 0)
                {
                    continue;
                }

                var wVal = locked[wi] ? floors[wi] : Math.Max(floors[wi], weights[wi] * finalUnit);
                slots[s].Width = (float)wVal;
                wi++;
            }
        }
        finally
        {
            if (rentedLocked is not null)
            {
                ArrayPool<bool>.Shared.Return(rentedLocked);
            }
        }
    }

    private static double Weight(double durationMs) => Math.Sqrt(Math.Max(durationMs, 15.0));

    private static double Floor(in ForgeTurnBarSlot slot, ReadOnlySpan<byte> flags)
    {
        if (slot.Count > 1)
        {
            return ClusterMin;
        }

        var f = flags[slot.First];
        if ((f & FlagActive) != 0)
        {
            return ActiveMin;
        }

        if ((f & FlagError) != 0)
        {
            return ErrorMin;
        }

        return MergeBelow;
    }
}
