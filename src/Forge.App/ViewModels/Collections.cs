using System.Buffers;
using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Forge.App.ViewModels;

/// <summary>An observable list with range operations that raise one change notification per call.</summary>
internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetArgs = new(NotifyCollectionChangedAction.Reset);

    public void ReplaceAll(IReadOnlyList<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        if (Items is List<T> backing)
        {
            backing.AddRange(items);
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
            {
                Items.Add(items[i]);
            }
        }

        Raise(ResetArgs);
    }

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        var count = items.Count;
        if (count == 0)
        {
            return;
        }

        if (count == 1)
        {
            InsertSingle(index, items[0]);
            return;
        }

        CheckReentrancy();
        if (Items is List<T> backing)
        {
            backing.InsertRange(index, items);
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                Items.Insert(index + i, items[i]);
            }
        }

        IList changed = items as IList ?? new List<T>(items);
        Raise(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, changed, index));
    }

    internal void InsertSingle(int index, T item)
    {
        CheckReentrancy();
        Items.Insert(index, item);
        Raise(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, item, index));
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (count == 1)
        {
            CheckReentrancy();
            var item = Items[index];
            Items.RemoveAt(index);
            Raise(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, item, index));
            return;
        }

        CheckReentrancy();
        List<T> removed;
        if (Items is List<T> backing)
        {
            removed = backing.GetRange(index, count);
            backing.RemoveRange(index, count);
        }
        else
        {
            removed = new List<T>(count);
            for (var i = 0; i < count; i++)
            {
                removed.Add(Items[index]);
                Items.RemoveAt(index);
            }
        }

        Raise(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, (IList)removed, index));
    }

    private void Raise(NotifyCollectionChangedEventArgs args)
    {
        OnPropertyChanged(CountChangedArgs);
        OnPropertyChanged(IndexerChangedArgs);
        OnCollectionChanged(args);
    }
}

internal interface IFlatTreeNode<T> where T : class
{
    int Depth { get; }

    bool IsExpanded { get; }

    IReadOnlyList<T> Children { get; }
}

/// <summary>
/// A tree shown as one flat, virtualizable list of the currently visible rows. Expanding a node splices its visible
/// descendants in behind it, collapsing removes them; neither touches the rest of the list.
/// </summary>
internal sealed class FlatTree<T> where T : class, IFlatTreeNode<T>
{
    public RangeObservableCollection<T> Rows { get; } = [];

    /// <summary>Visible rows of <paramref name="roots"/>; safe to call off the UI thread on nodes that are not yet shown.</summary>
    public static List<T> Flatten(IReadOnlyList<T> roots)
    {
        var count = 0;
        for (var i = 0; i < roots.Count; i++)
        {
            count += CountVisible(roots[i]);
        }

        var rows = new List<T>(count);
        for (var i = 0; i < roots.Count; i++)
        {
            Append(rows, roots[i]);
        }

        return rows;
    }

    public void Replace(IReadOnlyList<T> rows) => Rows.ReplaceAll(rows);

    public void Clear() => Rows.ReplaceAll(Array.Empty<T>());

    public void ExpansionChanged(T node)
    {
        var index = Rows.IndexOf(node);
        if (index < 0)
        {
            return;
        }

        if (node.IsExpanded)
        {
            var children = node.Children;
            var count = 0;
            for (var i = 0; i < children.Count; i++)
            {
                count += CountVisible(children[i]);
            }

            if (count == 0)
            {
                return;
            }

            var added = new List<T>(count);
            for (var i = 0; i < children.Count; i++)
            {
                Append(added, children[i]);
            }

            Rows.InsertRange(index + 1, added);
            return;
        }

        var removeCount = 0;
        while (index + 1 + removeCount < Rows.Count && Rows[index + 1 + removeCount].Depth > node.Depth)
        {
            removeCount++;
        }

        Rows.RemoveRange(index + 1, removeCount);
    }

    private static int CountVisible(T node)
    {
        var total = 1;
        if (node.IsExpanded)
        {
            var children = node.Children;
            for (var i = 0; i < children.Count; i++)
            {
                total += CountVisible(children[i]);
            }
        }

        return total;
    }

    private static void Append(List<T> rows, T node)
    {
        rows.Add(node);
        if (!node.IsExpanded)
        {
            return;
        }

        var children = node.Children;
        for (var i = 0; i < children.Count; i++)
        {
            Append(rows, children[i]);
        }
    }
}

internal static class CollectionSync
{
    /// <summary>
    /// Brings <paramref name="target"/> to the content of <paramref name="source"/> with the fewest edits, keeping the
    /// existing instance wherever an equal one is already in place (so selection and scroll position survive).
    /// </summary>
    public static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source) where T : notnull
    {
        var sourceCount = source.Count;
        var targetCount = target.Count;
        var comparer = EqualityComparer<T>.Default;

        // Trim equal prefix and suffix before allocating any index maps.
        var prefix = 0;
        while (prefix < sourceCount && prefix < targetCount && comparer.Equals(target[prefix], source[prefix]))
        {
            prefix++;
        }

        if (prefix == sourceCount && prefix == targetCount)
        {
            return;
        }

        var suffix = 0;
        while (suffix < sourceCount - prefix &&
               suffix < targetCount - prefix &&
               comparer.Equals(target[targetCount - 1 - suffix], source[sourceCount - 1 - suffix]))
        {
            suffix++;
        }

        var midSourceEnd = sourceCount - suffix;
        var midTargetEnd = targetCount - suffix;
        var range = target as RangeObservableCollection<T>;

        if (midTargetEnd == prefix)
        {
            InsertSlice(target, range, prefix, source, prefix, midSourceEnd - prefix);
            return;
        }

        if (midSourceEnd == prefix)
        {
            RemoveSlice(target, range, prefix, midTargetEnd - prefix);
            return;
        }

        // Map each element in the unmatched target slice to its ascending positions via next-occurrence links.
        var midTargetLen = midTargetEnd - prefix;
        var rented = midTargetLen > 64 ? ArrayPool<int>.Shared.Rent(midTargetLen) : null;
        Span<int> stackBuf = stackalloc int[64];
        var nextSame = rented is not null ? rented.AsSpan(0, midTargetLen) : stackBuf[..midTargetLen];
        try
        {
            var head = new Dictionary<T, int>(midTargetLen);
            for (var k = midTargetLen - 1; k >= 0; k--)
            {
                var item = target[prefix + k];
                nextSame[k] = head.TryGetValue(item, out var existing) ? existing : -1;
                head[item] = k;
            }

            var tCursor = 0;
            var currentTargetIndex = prefix;
            List<T>? pendingInserts = null;

            for (var s = prefix; s < midSourceEnd; s++)
            {
                var desired = source[s];
                var found = -1;
                if (tCursor < midTargetLen && comparer.Equals(target[currentTargetIndex], desired))
                {
                    found = tCursor;
                }
                else if (head.TryGetValue(desired, out var cand))
                {
                    while (cand != -1 && cand < tCursor)
                    {
                        cand = nextSame[cand];
                    }

                    head[desired] = cand;
                    if (cand != -1)
                    {
                        found = cand;
                    }
                }

                if (found >= 0)
                {
                    FlushPendingInserts(range, pendingInserts, ref currentTargetIndex);
                    var removeCount = found - tCursor;
                    if (removeCount > 0)
                    {
                        RemoveSlice(target, range, currentTargetIndex, removeCount);
                    }

                    tCursor = found + 1;
                    currentTargetIndex++;
                }
                else if (range is not null)
                {
                    (pendingInserts ??= []).Add(desired);
                }
                else
                {
                    target.Insert(currentTargetIndex, desired);
                    currentTargetIndex++;
                }
            }

            FlushPendingInserts(range, pendingInserts, ref currentTargetIndex);
            var remaining = midTargetLen - tCursor;
            if (remaining > 0)
            {
                RemoveSlice(target, range, currentTargetIndex, remaining);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<int>.Shared.Return(rented);
            }
        }
    }

    private static void FlushPendingInserts<T>(RangeObservableCollection<T>? range, List<T>? pending, ref int index)
    {
        if (range is null || pending is null || pending.Count == 0)
        {
            return;
        }

        if (pending.Count == 1)
        {
            range.InsertSingle(index, pending[0]);
            index++;
            pending.Clear();
            return;
        }

        range.InsertRange(index, pending.ToArray());
        index += pending.Count;
        pending.Clear();
    }

    private static void InsertSlice<T>(
        ObservableCollection<T> target,
        RangeObservableCollection<T>? range,
        int targetIndex,
        IReadOnlyList<T> source,
        int sourceStart,
        int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (range is not null)
        {
            if (count == 1)
            {
                range.InsertSingle(targetIndex, source[sourceStart]);
                return;
            }

            if (sourceStart == 0 && count == source.Count)
            {
                range.InsertRange(targetIndex, source);
                return;
            }

            var slice = new List<T>(count);
            for (var i = 0; i < count; i++)
            {
                slice.Add(source[sourceStart + i]);
            }

            range.InsertRange(targetIndex, slice);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            target.Insert(targetIndex + i, source[sourceStart + i]);
        }
    }

    private static void RemoveSlice<T>(ObservableCollection<T> target, RangeObservableCollection<T>? range, int index, int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (range is not null)
        {
            range.RemoveRange(index, count);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            target.RemoveAt(index);
        }
    }
}

/// <summary>Runs store and file-system reads on the thread pool so the dispatcher only ever applies finished results.</summary>
internal static class BackgroundRead
{
    public static Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct) =>
        Task.Run(() => read(ct), ct);

    public static Task RunAsync(Func<CancellationToken, Task> read, CancellationToken ct) =>
        Task.Run(() => read(ct), ct);
}
