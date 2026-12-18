using System;
using System.Collections.Generic;

namespace Forge.App.Services;

/// <summary>
/// The order a bounded cache's entries are dropped in: oldest first, each key at most once. A cache that clears its whole
/// map when full throws away the answers it just learned, and one that keeps keys its map no longer holds grows without a
/// bound — the two failures this type is the answer to. A key leaves the order when its entry leaves the map, and a key
/// that comes back is queued again at the back, so "the oldest entry" is never a key the cache already dropped and never
/// the entry that was just added. A linked list with node lookup (rather than a queue with stale slots) is what makes a
/// re-added key unable to alias an old slot of the same name.
/// </summary>
internal sealed class KeyOrder(IEqualityComparer<string>? comparer = null)
{
    private readonly LinkedList<string> order = new();
    private readonly Dictionary<string, LinkedListNode<string>> nodes = new(comparer ?? StringComparer.Ordinal);

    /// <summary>How many keys still wait: the keys the map would hold.</summary>
    public int Count => nodes.Count;

    /// <summary>Records <paramref name="key"/> as the newest entry; a key already waiting keeps its place.</summary>
    public void Add(string key)
    {
        if (!nodes.ContainsKey(key))
        {
            nodes[key] = order.AddLast(key);
        }
    }

    /// <summary>Forgets a key whose entry left the cache, so no later eviction acts on it.</summary>
    public bool Remove(string key)
    {
        if (!nodes.Remove(key, out var node))
        {
            return false;
        }

        order.Remove(node);
        return true;
    }

    /// <summary>The oldest key the cache still holds; false when none is left.</summary>
    public bool TryTakeOldest(out string key)
    {
        if (order.First is not { } oldest)
        {
            key = string.Empty;
            return false;
        }

        key = oldest.Value;
        order.RemoveFirst();
        nodes.Remove(key);
        return true;
    }

    public void Clear()
    {
        order.Clear();
        nodes.Clear();
    }
}
