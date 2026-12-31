using CushtyUI;
using Forge.Editor.Lsp;
using Forge.Editor.Text;

namespace Forge.App.UI.Controls;

/// <summary>Where an inlay hint part's definition link goes.</summary>
public sealed record ForgeLspTarget(string Path, int Line, int Character, PositionEncoding Encoding);

/// <summary>One segment of a multi-part inlay hint label, with its own tooltip and definition target.</summary>
public sealed record ForgeInlayHintPart(string Text, string? Tooltip, ForgeLspTarget? Target);

/// <summary>
/// One inlay hint mapped to a document offset. <see cref="DisplayText"/> already carries the server's left/right
/// padding spaces; <see cref="Label"/> stays the raw label for hover fallbacks.
/// </summary>
public sealed record ForgeInlayHint(
    int Line,
    int Offset,
    string Label,
    string DisplayText,
    InlayHintKind? Kind,
    bool PaddingLeft,
    bool PaddingRight,
    string? Tooltip,
    IReadOnlyList<ForgeInlayHintPart>? Parts);

/// <summary>
/// Inlay hints bucketed per document line so a visible line reads one array and never scans the document. Hints at the
/// same offset keep the first one, matching the old editor's one-zero-length-element-per-offset rule.
/// </summary>
public sealed class ForgeInlayHintIndex
{
    private static readonly ForgeInlayHint[] NoHints = [];
    private readonly ForgeInlayHint[][] _lines;

    private ForgeInlayHintIndex(ForgeInlayHint[][] lines, int version, int hintCount, int dropped)
    {
        _lines = lines;
        Version = version;
        HintCount = hintCount;
        Dropped = dropped;
    }

    public static ForgeInlayHintIndex Empty { get; } = new([], -1, 0, 0);

    public int Version { get; }

    public int HintCount { get; }

    public int Dropped { get; }

    public bool IsEmpty => HintCount == 0;

    public int LineCount => _lines.Length;

    public ReadOnlySpan<ForgeInlayHint> GetLine(int line) =>
        (uint)line < (uint)_lines.Length ? _lines[line] : NoHints;

    public static ForgeInlayHintIndex Build(IReadOnlyList<ForgeInlayHint> hints, int lineCount, int version)
    {
        ArgumentNullException.ThrowIfNull(hints);
        if (lineCount <= 0 || hints.Count == 0)
        {
            return new ForgeInlayHintIndex([], version, 0, hints.Count);
        }

        var buckets = new Dictionary<int, List<ForgeInlayHint>>(Math.Min(hints.Count, 64));
        var dropped = 0;
        var count = 0;
        for (var i = 0; i < hints.Count; i++)
        {
            var hint = hints[i];
            if (hint.Line < 0 || hint.Line >= lineCount || hint.Label.Length == 0 || hint.DisplayText.Length == 0)
            {
                dropped++;
                continue;
            }

            if (!buckets.TryGetValue(hint.Line, out var bucket))
            {
                bucket = new List<ForgeInlayHint>(2);
                buckets[hint.Line] = bucket;
            }
            else if (bucket[^1].Offset == hint.Offset)
            {
                dropped++;
                continue;
            }

            bucket.Add(hint);
            count++;
        }

        if (count == 0)
        {
            return new ForgeInlayHintIndex([], version, 0, dropped);
        }

        var lines = new ForgeInlayHint[lineCount][];
        foreach (var (line, bucket) in buckets)
        {
            bucket.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
            // Sorting can put two hints with one offset together; the old renderer only drew one there.
            var unique = new List<ForgeInlayHint>(bucket.Count);
            for (var i = 0; i < bucket.Count; i++)
            {
                if (unique.Count > 0 && unique[^1].Offset == bucket[i].Offset)
                {
                    dropped++;
                    count--;
                    continue;
                }

                unique.Add(bucket[i]);
            }

            if (unique.Count > 0)
            {
                lines[line] = [.. unique];
            }
        }

        return new ForgeInlayHintIndex(lines, version, count, dropped);
    }

    public static string FormatLabel(string label, bool paddingLeft, bool paddingRight) => (paddingLeft, paddingRight) switch
    {
        (false, false) => label,
        (true, false) => " " + label,
        (false, true) => label + " ",
        _ => string.Concat(" ", label, " "),
    };

    public const int MaxPackedPart = 255;
    public const int MaxPackedOffset = 0x00FF_FFFF;

    public static long PackKey(int line, int offset, int part) =>
        ((long)(uint)line << 32) | ((long)(uint)(offset & MaxPackedOffset) << 8) | (uint)(part & MaxPackedPart);

    public static void UnpackKey(long key, out int line, out int offset, out int part)
    {
        line = (int)(key >> 32);
        offset = (int)((key >> 8) & MaxPackedOffset);
        part = (int)(key & MaxPackedPart);
    }
}
