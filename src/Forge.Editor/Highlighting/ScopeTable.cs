// Governed by THIRD_PARTY_NOTICES.md.

using Forge.Editor.TextMate;

namespace Forge.Editor.Highlighting;

// Interns scope stacks so tokens carry an id instead of a scope list. Ids are stable for the lifetime of a table, which
// a tokenizer keeps for as long as it highlights one document. A published table is immutable, so a UI thread can read
// it while the tokenizer adds stacks.
public sealed class ScopeTable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string[], int> _ids = new(ScopeComparer.Instance);
    private string[][] _stacks = [];
    private int _count;

    public int Count => Volatile.Read(ref _count);

    internal int Intern(AttributedScopeStack scopes)
    {
        var names = scopes.GetScopeNames();
        lock (_lock)
        {
            if (_ids.TryGetValue(names, out var id))
            {
                return id;
            }

            var current = _stacks;
            id = _count;
            if (id == current.Length)
            {
                // Grow geometrically (O(N) amortized) instead of copying on every new scope id (O(N^2)).
                var grown = new string[current.Length == 0 ? 16 : current.Length * 2][];
                Array.Copy(current, grown, current.Length);
                grown[id] = names;
                Volatile.Write(ref _stacks, grown);
            }
            else
            {
                current[id] = names;
            }

            _ids.Add(names, id);
            // Publish _count after _stacks[id] so lock-free readers observe a valid slot once count includes id.
            Volatile.Write(ref _count, id + 1);
            return id;
        }
    }

    // The scope names of an id, root first.
    public ReadOnlySpan<string> GetScopes(int id)
    {
        var count = Volatile.Read(ref _count);
        if ((uint)id >= (uint)count)
        {
            return [];
        }

        var stacks = Volatile.Read(ref _stacks);
        return stacks[id];
    }

    private sealed class ScopeComparer : IEqualityComparer<string[]>
    {
        public static readonly ScopeComparer Instance = new();

        public bool Equals(string[]? x, string[]? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }

            if (x is null || y is null || x.Length != y.Length)
            {
                return false;
            }

            return x.AsSpan().SequenceEqual(y);
        }

        public int GetHashCode(string[] obj)
        {
            var hash = new HashCode();
            foreach (var scope in obj)
            {
                hash.Add(scope, StringComparer.Ordinal);
            }

            return hash.ToHashCode();
        }
    }
}
