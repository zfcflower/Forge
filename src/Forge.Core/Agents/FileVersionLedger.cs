using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// What one agent instance has seen of the files it read, held in memory for the life of the instance and never persisted:
/// <c>read</c> records the state it stat'ed before reading, <c>write</c> compares it before replacing an existing file,
/// <c>edit</c> and <c>append</c> move it forward only when the state they wrote over was still the one the agent had read.
/// <para>The record is per instance, not per session id: a rebuilt agent has not seen what its predecessor read, and the
/// context it inherits may hold text older than the disk. There is no cap and no eviction on purpose - dropping an entry
/// would make a file the agent already read suddenly demand a second read, while the memory grows only with the number of
/// distinct files one agent touched. Keys arrive normalized (<c>WorkspacePath.Normalize</c>), so the table only has to
/// apply the platform's case rule (the same one <c>PathGate</c> uses).</para>
/// </summary>
internal sealed class FileVersionLedger : IFileVersionLedger
{
    /// <summary>What one agent knows of one file: its identity, and the line ranges it has actually read.</summary>
    private sealed class Entry
    {
        public FileVersion Version;

        /// <summary>Merged, sorted, 1-based inclusive line ranges read so far.</summary>
        public readonly List<(int First, int Last)> Covered = [];

        public bool ReachedEnd;
    }

    private readonly Dictionary<string, Entry> versions =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly Lock gate = new();

    public bool TryGet(string path, out FileVersion version)
    {
        lock (gate)
        {
            if (versions.TryGetValue(path, out var entry))
            {
                version = entry.Version with { Complete = Complete(entry) };
                return true;
            }

            version = default;
            return false;
        }
    }

    public void Record(string path, FileVersion version)
    {
        lock (gate)
        {
            var entry = EntryFor(path);
            entry.Version = version;
        }
    }

    public void RecordWrite(string path, FileVersion version)
    {
        lock (gate)
        {
            var entry = EntryFor(path);
            entry.Version = version;
            entry.Covered.Clear();
            entry.ReachedEnd = true;
        }
    }

    public void RecordRead(string path, FileVersion version, int first, int last, bool reachedEnd)
    {
        lock (gate)
        {
            var entry = EntryFor(path);
            entry.Version = version;
            if (last >= first)
            {
                Add(entry.Covered, first, last);
            }

            entry.ReachedEnd |= reachedEnd;
        }
    }

    public IReadOnlyList<(int First, int Last)> UnreadLines(string path)
    {
        lock (gate)
        {
            if (!versions.TryGetValue(path, out var entry) || Complete(entry))
            {
                return [];
            }

            var gaps = new List<(int First, int Last)>();
            var next = 1;
            foreach (var (first, last) in entry.Covered)
            {
                if (first > next)
                {
                    gaps.Add((next, first - 1));
                }

                next = Math.Max(next, last + 1);
            }

            if (!entry.ReachedEnd || next <= entry.Covered[^1].Last)
            {
                gaps.Add((next, int.MaxValue));
            }

            return gaps;
        }
    }

    public void Forget(string path)
    {
        lock (gate)
        {
            versions.Remove(path);
        }
    }

    private Entry EntryFor(string path)
    {
        if (!versions.TryGetValue(path, out var entry))
        {
            entry = new Entry();
            versions[path] = entry;
        }

        return entry;
    }

    /// <summary>Complete only when the read that reached the end also started at the first line: a window in the middle leaves gaps.</summary>
    private static bool Complete(Entry entry) =>
        entry.ReachedEnd
        && (entry.Covered.Count == 0 || (entry.Covered.Count == 1 && entry.Covered[0].First == 1));

    private static void Add(List<(int First, int Last)> covered, int first, int last)
    {
        covered.Add((first, last));
        covered.Sort(static (left, right) => left.First.CompareTo(right.First));
        var merged = new List<(int First, int Last)>(covered.Count);
        foreach (var range in covered)
        {
            if (merged.Count > 0 && range.First <= merged[^1].Last + 1)
            {
                merged[^1] = (merged[^1].First, Math.Max(merged[^1].Last, range.Last));
                continue;
            }

            merged.Add(range);
        }

        covered.Clear();
        covered.AddRange(merged);
    }
}
