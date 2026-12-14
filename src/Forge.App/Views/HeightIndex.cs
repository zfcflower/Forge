using System.Numerics;

namespace Forge.App.Views;

/// <summary>
/// Fenwick-tree (Binary Indexed Tree) index over per-row heights: maintains exact measured heights and deterministic
/// estimated heights with O(log N) prefix sums, O(log N) offset-to-index lookup, O(log N) height updates, and zero
/// allocations in steady state.
/// </summary>
internal sealed class HeightIndex
{
    private double[] heights = [];
    private double[] bit = [];
    private byte[] measured = [];
    private int count;
    private double totalHeight;

    public int Count => count;

    public double TotalHeight => totalHeight;

    public double GetHeight(int index) => heights[index];

    public bool IsMeasured(int index) => measured[index] != 0;

    /// <summary>Returns the sum of heights in <c>[0, prefixCount)</c> in O(log N).</summary>
    public double PrefixSum(int prefixCount)
    {
        if (prefixCount <= 0)
        {
            return 0;
        }

        if (prefixCount >= count)
        {
            return totalHeight;
        }

        var sum = 0d;
        var i = prefixCount;
        var b = bit;
        while (i > 0)
        {
            sum += b[i];
            i -= i & -i;
        }

        return sum;
    }

    /// <summary>Updates row <paramref name="index"/> height and returns the signed delta.</summary>
    public double SetHeight(int index, double height, bool isMeasured)
    {
        height = Math.Max(0, height);
        if (isMeasured)
        {
            measured[index] = 1;
        }

        var old = heights[index];
        var delta = height - old;
        if (Math.Abs(delta) <= 1e-9)
        {
            return 0;
        }

        heights[index] = height;
        totalHeight += delta;

        var i = index + 1;
        var n = count;
        var b = bit;
        while (i <= n)
        {
            b[i] += delta;
            i += i & -i;
        }

        return delta;
    }

    /// <summary>Finds the row index containing vertical content offset <paramref name="y"/> in O(log N).</summary>
    public int FindIndexAtY(double y)
    {
        if (count == 0)
        {
            return -1;
        }

        if (y <= 0)
        {
            return 0;
        }

        if (y >= totalHeight)
        {
            return count - 1;
        }

        var pos = 0;
        var sum = 0d;
        var mask = 1 << BitOperations.Log2((uint)count);
        var b = bit;
        var n = count;
        while (mask > 0)
        {
            var next = pos + mask;
            if (next <= n && sum + b[next] <= y)
            {
                sum += b[next];
                pos = next;
            }

            mask >>= 1;
        }

        return Math.Clamp(pos, 0, n - 1);
    }

    public void InsertRange(int index, ReadOnlySpan<double> initialHeights)
    {
        var added = initialHeights.Length;
        if (added == 0)
        {
            return;
        }

        EnsureCapacity(count + added);
        var tail = count - index;
        if (tail > 0)
        {
            Array.Copy(heights, index, heights, index + added, tail);
            Array.Copy(measured, index, measured, index + added, tail);
        }

        initialHeights.CopyTo(heights.AsSpan(index, added));
        Array.Clear(measured, index, added);
        count += added;
        RebuildBit();
    }

    public void RemoveRange(int index, int removeCount)
    {
        if (removeCount <= 0)
        {
            return;
        }

        var tail = count - (index + removeCount);
        if (tail > 0)
        {
            Array.Copy(heights, index + removeCount, heights, index, tail);
            Array.Copy(measured, index + removeCount, measured, index, tail);
        }

        count -= removeCount;
        Array.Clear(measured, count, removeCount);
        RebuildBit();
    }

    public void Reset(ReadOnlySpan<double> initialHeights)
    {
        var nextCount = initialHeights.Length;
        EnsureCapacity(nextCount);
        initialHeights.CopyTo(heights.AsSpan(0, nextCount));
        if (nextCount > 0)
        {
            Array.Clear(measured, 0, nextCount);
        }

        count = nextCount;
        RebuildBit();
    }

    public void ClearMeasured()
    {
        if (count > 0)
        {
            Array.Clear(measured, 0, count);
        }
    }

    private void EnsureCapacity(int required)
    {
        if (heights.Length >= required)
        {
            return;
        }

        var capacity = Math.Max(32, heights.Length == 0 ? 64 : heights.Length * 2);
        while (capacity < required)
        {
            capacity *= 2;
        }

        Array.Resize(ref heights, capacity);
        Array.Resize(ref measured, capacity);
        Array.Resize(ref bit, capacity + 1);
    }

    private void RebuildBit()
    {
        var n = count;
        var h = heights;
        var b = bit;
        var sum = 0d;
        for (var i = 1; i <= n; i++)
        {
            var value = h[i - 1];
            b[i] = value;
            sum += value;
        }

        for (var i = 1; i <= n; i++)
        {
            var parent = i + (i & -i);
            if (parent <= n)
            {
                b[parent] += b[i];
            }
        }

        totalHeight = sum;
    }
}
