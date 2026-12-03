using System;
using System.Collections.Generic;

namespace Forge.App.Services;

/// <summary>
/// The order a bounded cache's entries are dropped in: oldest first, each key at most once. A cache that clears its whole
/// map when full throws away the answers it just learned, and one that keeps keys its map no longer holds grows without a
/// bound — the two failures this type is the answer to. A key leaves the order when its entry leaves the map (a stale slot
/// is skipped when the queue reaches it) and a key that comes back is queued again at the back, so "the oldest entry" is
/// never a key the cache already dropped and never the entry that was just added.
/// </summary>
internal sealed class KeyOrder(IEqualityComparer<string>? comparer = null)
{
    private readonly Queue<string> queue = new();
    private readonly HashSet<string> present = new(comparer ?? StringComparer.Ordinal);

    /// <summary>How many keys still wait: the keys the map would hold, not the stale slots the queue keeps.</summary>
    public int Count => present.Count;

    /// <summary>Records <paramref name="key"/> as the newest entry; a key already waiting keeps its place.</summary>
    public void Add(string key)
    {
        if (present.Add(key))
        {
            queue.Enqueue(key);
        }
    }

    /// <summary>Forgets a key whose entry left the cache, so no later eviction acts on it.</summary>
    public bool Remove(string key) => present.Remove(key);

    /// <summary>The oldest key the cache still holds; false when none is left.</summary>
    public bool TryTakeOldest(out string key)
    {
        while (queue.TryDequeue(out var candidate))
        {
            if (present.Remove(candidate))
            {
                key = candidate;
                return true;
            }
        }

        key = string.Empty;
        return false;
    }

    public void Clear()
    {
        queue.Clear();
        present.Clear();
    }
}
