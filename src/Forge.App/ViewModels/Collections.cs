using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Forge.App.ViewModels;

/// <summary>An observable list with range operations that raise one change notification per call.</summary>
internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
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

        Raise(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        CheckReentrancy();
        if (Items is List<T> backing)
        {
            backing.InsertRange(index, items);
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
            {
                Items.Insert(index + i, items[i]);
            }
        }

        IList changed = items as IList ?? new List<T>(items);
        Raise(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, changed, index));
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0)
        {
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
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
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
        var rows = new List<T>();
        foreach (var root in roots)
        {
            Append(rows, root);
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
            var added = new List<T>();
            foreach (var child in node.Children)
            {
                Append(added, child);
            }

            Rows.InsertRange(index + 1, added);
            return;
        }

        var count = 0;
        while (index + 1 + count < Rows.Count && Rows[index + 1 + count].Depth > node.Depth)
        {
            count++;
        }

        Rows.RemoveRange(index + 1, count);
    }

    private static void Append(List<T> rows, T node)
    {
        rows.Add(node);
        if (!node.IsExpanded)
        {
            return;
        }

        foreach (var child in node.Children)
        {
            Append(rows, child);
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

        // Trim equal prefix and suffix before allocating any index maps.
        var prefix = 0;
        while (prefix < sourceCount && prefix < targetCount && Equals(target[prefix], source[prefix]))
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
               Equals(target[targetCount - 1 - suffix], source[sourceCount - 1 - suffix]))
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
        var nextSame = new int[midTargetLen];
        var head = new Dictionary<T, int>(midTargetLen);
        for (var k = midTargetLen - 1; k >= 0; k--)
        {
            var item = target[prefix + k];
            nextSame[k] = head.TryGetValue(item, out var existing) ? existing : -1;
            head[item] = k;
        }

        var tCursor = 0;
        var currentTargetIndex = prefix;
        List<T>? pendingInserts = range is not null ? [] : null;

        for (var s = prefix; s < midSourceEnd; s++)
        {
            var desired = source[s];
            var found = -1;
            if (tCursor < midTargetLen && Equals(target[currentTargetIndex], desired))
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
            else if (pendingInserts is not null)
            {
                pendingInserts.Add(desired);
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

    private static void FlushPendingInserts<T>(RangeObservableCollection<T>? range, List<T>? pending, ref int index)
    {
        if (range is null || pending is null || pending.Count == 0)
        {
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
