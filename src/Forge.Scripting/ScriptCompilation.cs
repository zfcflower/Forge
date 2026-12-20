using Forge.Plugin.Sdk;

namespace Forge.Scripting;

/// <summary>
/// Bounded LRU of <see cref="ScriptCompilation"/> values, including failed compilations so a malformed script does not
/// re-enter Roslyn. Keyed by <see cref="ScriptCodeCompiler.CacheKey"/>, which covers the whole compile surface, not just
/// the source. The capacity follows the newest request's validated
/// <see cref="CodeExecutionOptions.CompilationCacheCapacity"/>.
/// </summary>
internal sealed class ScriptCompilationCache
{
    private readonly Dictionary<string, LinkedListNode<Entry>> byKey = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> order = new();
    private readonly Lock gate = new();
    private int capacity;

    public bool TryGet(string key, out ScriptCompilation value)
    {
        lock (gate)
        {
            if (byKey.TryGetValue(key, out var node))
            {
                order.Remove(node);
                order.AddFirst(node);
                value = node.Value.Script;
                return true;
            }
        }

        value = null!;
        return false;
    }

    public void Set(string key, ScriptCompilation value, int capacityLimit)
    {
        lock (gate)
        {
            if (capacityLimit != capacity)
            {
                capacity = capacityLimit;
                Trim();
            }

            if (capacity == 0)
            {
                return;
            }

            if (byKey.TryGetValue(key, out var existing))
            {
                existing.Value = new Entry(key, value);
                order.Remove(existing);
                order.AddFirst(existing);
                return;
            }

            byKey[key] = order.AddFirst(new Entry(key, value));
            Trim();
        }
    }

    private void Trim()
    {
        while (byKey.Count > capacity)
        {
            var last = order.Last!;
            order.RemoveLast();
            byKey.Remove(last.Value.Key);
        }
    }

    private sealed class Entry(string key, ScriptCompilation script)
    {
        public string Key { get; } = key;

        public ScriptCompilation Script { get; set; } = script;
    }
}
