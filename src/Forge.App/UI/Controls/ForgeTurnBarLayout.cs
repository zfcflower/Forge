using System.Buffers;

namespace Forge.App.UI.Controls;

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
/// Allocation-free turn bar layout:
/// square-root duration weighting, narrow-neighbour clustering (<see cref="MergeBelow"/>) and exact floor water-filling.
/// </summary>
public static class ForgeTurnBarLayout
{
    public const double Gap = 1.0;
    public const double MergeBelow = 6.0;
    public const double ClusterMin = 16.0;
    public const double ErrorMin = 9.0;
    public const double ActiveMin = 18.0;

    public const byte FlagError = 1;
    public const byte FlagActive = 2;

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
        for (var i = 0; i < count; i++)
        {
            total += Weight(durationsMs[i]);
        }

        var usable = Math.Max(0d, width - (Gap * (count - 1)));
        var natural = total > 0 ? usable / total : 0d;

        var slotCount = 0;
        var open = -1;
        for (var i = 0; i < count; i++)
        {
            var tooNarrow = Weight(durationsMs[i]) * natural < MergeBelow;
            if ((flags[i] & (FlagError | FlagActive)) == 0 && tooNarrow)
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

        var available = Math.Max(0d, width - (Gap * (slotCount - 1)));
        var activeSlots = slots[..slotCount];
        if (slotCount <= StackLimit)
        {
            Span<double> scratch = stackalloc double[slotCount * 2];
            AssignWeightedWidths(
                durationsMs,
                flags,
                activeSlots,
                available,
                scratch[..slotCount],
                scratch[slotCount..]);
        }
        else
        {
            var pooled = ArrayPool<double>.Shared.Rent(slotCount * 2);
            try
            {
                var scratch = pooled.AsSpan(0, slotCount * 2);
                AssignWeightedWidths(
                    durationsMs,
                    flags,
                    activeSlots,
                    available,
                    scratch[..slotCount],
                    scratch[slotCount..]);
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
        double available,
        Span<double> weights,
        Span<double> floors)
    {
        var sumWeights = 0d;
        var sumFloors = 0d;
        for (var s = 0; s < slots.Length; s++)
        {
            ref var geometry = ref slots[s];
            geometry.IsCluster = geometry.Count > 1;
            var w = 0d;
            for (var k = 0; k < geometry.Count; k++)
            {
                w += Weight(durationsMs[geometry.First + k]);
            }

            var fl = Floor(geometry, flags);
            weights[s] = w;
            floors[s] = fl;
            sumWeights += w;
            sumFloors += fl;
        }

        // Exact floor water-filling: if floors exceed available space, scale floors proportionally;
        // otherwise lock any slot whose proportional share falls below its floor and redistribute remainder.
        if (sumFloors >= available && sumFloors > 0)
        {
            var scale = available / sumFloors;
            for (var s = 0; s < slots.Length; s++)
            {
                slots[s].Width = (float)(floors[s] * scale);
            }

            return;
        }

        // Iterative water-filling (converges in <= slot count passes, typically 1-2)
        bool[]? rentedLocked = null;
        Span<bool> locked = slots.Length <= StackLimit
            ? stackalloc bool[slots.Length]
            : (rentedLocked = ArrayPool<bool>.Shared.Rent(slots.Length)).AsSpan(0, slots.Length);
        if (rentedLocked is not null)
        {
            locked.Clear();
        }

        try
        {
            var remainingWidth = available;
            var remainingWeight = sumWeights;

            for (var pass = 0; pass < slots.Length; pass++)
            {
                var anyNewlyLocked = false;
                var unit = remainingWeight > 0 ? remainingWidth / remainingWeight : 0d;
                for (var i = 0; i < slots.Length; i++)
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
            for (var s = 0; s < slots.Length; s++)
            {
                slots[s].Width = (float)(locked[s] ? floors[s] : Math.Max(floors[s], weights[s] * finalUnit));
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
