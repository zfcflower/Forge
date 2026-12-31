using CushtyUI.Text;

namespace Forge.App.UI.Controls;

/// <summary>
/// Bounded LRU cache of parsed <see cref="MarkdownDocument"/> instances for transcript rows so scrolled-off
/// assistant responses and collapsed compaction summaries do not pin parsed ASTs in memory.
/// </summary>
internal static class ForgeMarkdownCache
{
    private const int Capacity = 24;

    private readonly struct Entry(ForgeTranscriptItem item, bool isCompaction)
    {
        public readonly ForgeTranscriptItem Item = item;
        public readonly bool IsCompaction = isCompaction;

        public bool Matches(ForgeTranscriptItem item, bool isCompaction) =>
            ReferenceEquals(Item, item) && IsCompaction == isCompaction;
    }

    private static readonly Lock Gate = new();
    private static readonly List<Entry> Lru = new(Capacity + 1);

    internal static MarkdownDocument? GetOrParse(ForgeTranscriptItem item, bool isCompaction, string? workspaceRoot)
    {
        var existing = isCompaction ? item.CompactionSummaryDoc : item.MarkdownDoc;
        if (existing is not null)
        {
            Touch(item, isCompaction);
            return existing;
        }

        var text = isCompaction ? item.CompactionSummary : item.Text;
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var prepared = ForgeMath.ContainsMathDelimiters(text) ? ForgeMath.PreprocessMarkdownForMath(text) : text;
        var parsed = ForgeMarkdownImages.Parse(prepared);
        ForgeMarkdownPaths.Linkify(parsed, workspaceRoot);
        if (isCompaction)
        {
            item.CompactionSummaryDoc = parsed;
        }
        else
        {
            item.MarkdownDoc = parsed;
        }

        Track(item, isCompaction);
        return parsed;
    }

    internal static void Track(ForgeTranscriptItem item, bool isCompaction)
    {
        lock (Gate)
        {
            var index = FindIndexLocked(item, isCompaction);
            if (index >= 0)
            {
                if (index != Lru.Count - 1)
                {
                    var entry = Lru[index];
                    Lru.RemoveAt(index);
                    Lru.Add(entry);
                }

                return;
            }

            Lru.Add(new Entry(item, isCompaction));
            EvictExcessLocked();
        }
    }

    internal static void Remove(ForgeTranscriptItem item)
    {
        lock (Gate)
        {
            for (var i = Lru.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(Lru[i].Item, item))
                {
                    Lru.RemoveAt(i);
                }
            }
        }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            for (var i = 0; i < Lru.Count; i++)
            {
                var entry = Lru[i];
                if (entry.IsCompaction)
                {
                    entry.Item.CompactionSummaryDoc = null;
                }
                else
                {
                    entry.Item.MarkdownDoc = null;
                }
            }

            Lru.Clear();
        }
    }

    internal static void ClearIfOver(int keepRecent)
    {
        lock (Gate)
        {
            while (Lru.Count > keepRecent)
            {
                var oldest = Lru[0];
                Lru.RemoveAt(0);
                if (oldest.IsCompaction)
                {
                    oldest.Item.CompactionSummaryDoc = null;
                }
                else
                {
                    oldest.Item.MarkdownDoc = null;
                }
            }
        }
    }

    private static void Touch(ForgeTranscriptItem item, bool isCompaction)
    {
        lock (Gate)
        {
            var count = Lru.Count;
            if (count > 0 && Lru[count - 1].Matches(item, isCompaction))
            {
                return;
            }

            var index = FindIndexLocked(item, isCompaction);
            if (index >= 0)
            {
                var entry = Lru[index];
                Lru.RemoveAt(index);
                Lru.Add(entry);
            }
            else
            {
                Lru.Add(new Entry(item, isCompaction));
                EvictExcessLocked();
            }
        }
    }

    private static int FindIndexLocked(ForgeTranscriptItem item, bool isCompaction)
    {
        for (var i = Lru.Count - 1; i >= 0; i--)
        {
            if (Lru[i].Matches(item, isCompaction))
            {
                return i;
            }
        }

        return -1;
    }

    private static void EvictExcessLocked()
    {
        while (Lru.Count > Capacity)
        {
            var oldest = Lru[0];
            Lru.RemoveAt(0);
            if (oldest.IsCompaction)
            {
                oldest.Item.CompactionSummaryDoc = null;
            }
            else
            {
                oldest.Item.MarkdownDoc = null;
            }
        }
    }
}
