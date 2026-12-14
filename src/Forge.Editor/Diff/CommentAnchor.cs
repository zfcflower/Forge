using System.Text;
using Forge.Editor.Text;

namespace Forge.Editor.Diff;

public enum CommentAnchorKind
{
    Line,
    Block,
}

/// <summary>
/// Review comment anchor: a line or line-block range of one file plus the hash of the fragment it was written against
/// (and per-line hashes plus a short preview, which is what lets re-anchoring find the fragment again after edits).
/// </summary>
public sealed record CommentAnchor(
    string FilePath,
    int StartLine,
    int EndLine,
    string ContentHash,
    CommentAnchorKind Kind = CommentAnchorKind.Block,
    IReadOnlyList<ulong>? LineHashes = null,
    string? Preview = null)
{
    public int LineCount => EndLine - StartLine + 1;

    public (int Start, int End) Range => (StartLine, EndLine);

    public static CommentAnchor Create(
        string filePath,
        TextSnapshot snapshot,
        int startLine,
        int endLine,
        CommentAnchorKind kind = CommentAnchorKind.Block,
        int previewChars = 2000)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (startLine > endLine)
        {
            (startLine, endLine) = (endLine, startLine);
        }

        startLine = Math.Clamp(startLine, 0, Math.Max(0, snapshot.LineCount - 1));
        endLine = Math.Clamp(endLine, startLine, Math.Max(0, snapshot.LineCount - 1));

        var lines = LineHashesOf(snapshot, startLine, endLine);
        var hash = Combine(lines);
        var preview = PreviewOf(snapshot, startLine, endLine, previewChars);
        var effectiveKind = kind == CommentAnchorKind.Line || startLine == endLine ? CommentAnchorKind.Line : CommentAnchorKind.Block;
        return new CommentAnchor(filePath, startLine, endLine, hash.ToString("x16"), effectiveKind, lines, preview);
    }

    /// <summary>Relocates this anchor in a modified text; see <see cref="CommentAnchorSearch.Reanchor"/>.</summary>
    public ReanchorResult Reanchor(TextSnapshot snapshot, ReanchorOptions? options = null) =>
        CommentAnchorSearch.Reanchor(this, snapshot, options);

    /// <summary>True when the fragment at the recorded lines is byte-identical to what the comment was written against.</summary>
    public bool Matches(TextSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (StartLine < 0 || EndLine >= snapshot.LineCount)
        {
            return false;
        }

        return Combine(LineHashesOf(snapshot, StartLine, EndLine)) == ParseHash(ContentHash);
    }

    public static ulong HashLine(string text) => Rope.Fnv(text);

    public static ulong Combine(IReadOnlyList<ulong> lineHashes)
    {
        ArgumentNullException.ThrowIfNull(lineHashes);
        ulong hash = 14695981039346656037UL;
        hash = (hash ^ (ulong)lineHashes.Count) * 1099511628211UL;
        foreach (var line in lineHashes)
        {
            hash = (hash ^ line) * 1099511628211UL;
        }

        return hash;
    }

    public static IReadOnlyList<ulong> LineHashesOf(TextSnapshot snapshot, int startLine, int endLine)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var count = Math.Max(0, endLine - startLine + 1);
        var hashes = new ulong[count];
        if (count == 0)
        {
            return hashes;
        }

        var lines = snapshot.Lines;
        var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(512);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var lineIndex = startLine + i;
                var start = lines.GetLineStart(lineIndex);
                var len = lines.GetLineEnd(lineIndex) - start;
                if (len <= 0)
                {
                    hashes[i] = 14695981039346656037UL;
                    continue;
                }

                if (len > buffer.Length)
                {
                    System.Buffers.ArrayPool<char>.Shared.Return(buffer);
                    buffer = System.Buffers.ArrayPool<char>.Shared.Rent(len);
                }

                snapshot.CopyTo(start, buffer.AsSpan(0, len));
                hashes[i] = Rope.Fnv(buffer.AsSpan(0, len));
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(buffer);
        }

        return hashes;
    }

    private static string PreviewOf(TextSnapshot snapshot, int startLine, int endLine, int limit)
    {
        var builder = new StringBuilder(Math.Min(limit, 256));
        for (var line = startLine; line <= endLine && builder.Length < limit; line++)
        {
            if (line > startLine)
            {
                builder.Append('\n');
            }

            builder.Append(snapshot.GetLineText(line));
        }

        return builder.Length > limit ? builder.ToString(0, limit) : builder.ToString();
    }

    private static ulong ParseHash(string hash) =>
        ulong.TryParse(hash, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0UL;
}

public enum ReanchorStatus
{
    /// <summary>The fragment is still at the recorded lines.</summary>
    Exact,

    /// <summary>The identical fragment was found at a different line.</summary>
    Moved,

    /// <summary>A similar fragment was found and accepted by the similarity threshold.</summary>
    Fuzzy,

    /// <summary>Nothing close enough was found; the original lines are clamped into the new text.</summary>
    Lost,
}

public sealed record ReanchorOptions
{
    /// <summary>Minimum similarity for a <see cref="ReanchorStatus.Fuzzy"/> result, between 0 and 1.</summary>
    public double FuzzyThreshold { get; init; } = 0.6;

    /// <summary>How many lines away a candidate may start and still be considered; 0 means no limit.</summary>
    public int MaxDistance { get; init; }
}

/// <summary>The relocated anchor plus how it was found; the anchor already carries the new lines and hashes.</summary>
public sealed record ReanchorResult(CommentAnchor Anchor, ReanchorStatus Status, double Similarity)
{
    public int StartLine => Anchor.StartLine;

    public int EndLine => Anchor.EndLine;

    public bool Found => Status != ReanchorStatus.Lost;
}

/// <summary>
/// Relocates a <see cref="CommentAnchor"/> in a modified text: identical content first (same lines, then anywhere),
/// then the most similar window above a threshold, preferring windows near the original position.
/// </summary>
public static class CommentAnchorSearch
{
    public static ReanchorResult Reanchor(CommentAnchor anchor, TextSnapshot snapshot, ReanchorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(snapshot);
        var settings = options ?? new ReanchorOptions();
        var lineCount = Math.Max(0, snapshot.LineCount - 1);
        var window = Math.Max(1, anchor.LineCount);

        if (anchor.StartLine >= 0 && anchor.EndLine <= lineCount && anchor.Matches(snapshot))
        {
            return new ReanchorResult(anchor with { LineHashes = CommentAnchor.LineHashesOf(snapshot, anchor.StartLine, anchor.EndLine) }, ReanchorStatus.Exact, 1.0);
        }

        var totalLines = lineCount + 1;
        var fileHashes = CommentAnchor.LineHashesOf(snapshot, 0, lineCount);
        var contentHash = ParseHash(anchor.ContentHash);

        var bestExact = -1;
        var bestExactDistance = int.MaxValue;
        if (window <= totalLines)
        {
            for (var start = 0; start + window - 1 <= lineCount; start++)
            {
                var distance = Math.Abs(start - anchor.StartLine);
                if (settings.MaxDistance > 0 && distance > settings.MaxDistance)
                {
                    continue;
                }

                if (CombineSlice(fileHashes, start, window) == contentHash && distance < bestExactDistance)
                {
                    bestExactDistance = distance;
                    bestExact = start;
                }
            }
        }

        if (bestExact >= 0)
        {
            var slice = SliceHashes(fileHashes, bestExact, window);
            var relocated = anchor with
            {
                StartLine = bestExact,
                EndLine = bestExact + window - 1,
                LineHashes = slice,
                Preview = Preview(snapshot, bestExact, bestExact + window - 1, anchor.Preview?.Length ?? 2000),
            };
            return new ReanchorResult(relocated, ReanchorStatus.Moved, 1.0);
        }

        var reference = anchor.LineHashes;
        Dictionary<ulong, int>? hashToSlot = null;
        int[]? refCounts = null;
        int[]? matchedLineSlots = null;
        if (reference is { Count: > 0 })
        {
            hashToSlot = new Dictionary<ulong, int>(reference.Count);
            var tempCounts = new List<int>(reference.Count);
            foreach (var h in reference)
            {
                if (!hashToSlot.TryGetValue(h, out var slot))
                {
                    slot = tempCounts.Count;
                    hashToSlot[h] = slot;
                    tempCounts.Add(1);
                }
                else
                {
                    tempCounts[slot]++;
                }
            }

            refCounts = [.. tempCounts];
            matchedLineSlots = new int[tempCounts.Count];
        }

        var anchorPreview = anchor.Preview;
        var hasPreview = !string.IsNullOrEmpty(anchorPreview);
        Dictionary<int, int>? bigramToSlot = null;
        int[]? bigramTargets = null;
        int[]? matchedBigrams = null;
        if (hasPreview && anchorPreview!.Length >= 2)
        {
            bigramToSlot = new Dictionary<int, int>(anchorPreview.Length);
            var tempTargets = new List<int>(anchorPreview.Length);
            for (var i = 0; i < anchorPreview.Length - 1; i++)
            {
                var bg = (anchorPreview[i] << 16) | anchorPreview[i + 1];
                if (!bigramToSlot.TryGetValue(bg, out var slot))
                {
                    slot = tempTargets.Count;
                    bigramToSlot[bg] = slot;
                    tempTargets.Add(1);
                }
                else
                {
                    tempTargets[slot]++;
                }
            }

            bigramTargets = [.. tempTargets];
            matchedBigrams = new int[tempTargets.Count];
        }

        var bestScore = 0.0;
        var bestLine = -1;
        var bestWindow = window;
        var maxSize = Math.Min(window + 1, totalLines);
        var minSize = Math.Max(1, window - 1);
        var previewLimit = hasPreview ? anchorPreview!.Length + 64 : 0;
        var scratchPreview = hasPreview ? System.Buffers.ArrayPool<char>.Shared.Rent(Math.Max(256, previewLimit)) : null;

        try
        {
            for (var size = minSize; size <= maxSize; size++)
            {
                for (var start = 0; start + size - 1 <= lineCount; start++)
                {
                    var distance = Math.Abs(start - anchor.StartLine);
                    if (settings.MaxDistance > 0 && distance > settings.MaxDistance)
                    {
                        continue;
                    }

                    double lineScore;
                    if (hashToSlot is not null && refCounts is not null && matchedLineSlots is not null)
                    {
                        Array.Clear(matchedLineSlots);
                        var matches = 0;
                        for (var k = 0; k < size; k++)
                        {
                            if (hashToSlot.TryGetValue(fileHashes[start + k], out var slot) && matchedLineSlots[slot] < refCounts[slot])
                            {
                                matchedLineSlots[slot]++;
                                matches++;
                            }
                        }

                        lineScore = (double)matches / Math.Max(reference!.Count, size);
                    }
                    else
                    {
                        lineScore = 0;
                    }

                    double score;
                    if (!hasPreview)
                    {
                        score = lineScore;
                    }
                    else
                    {
                        // Upper bound pruning: Dice <= 1.0, so skip preview construction + bigram scoring when impossible to tie or beat bestScore.
                        if (bestLine >= 0 && (lineScore + 1.0) * 0.5 < bestScore - 0.0001)
                        {
                            continue;
                        }

                        var candLen = FillPreview(snapshot, start, start + size - 1, scratchPreview!, previewLimit);
                        var dice = Dice(anchorPreview!, scratchPreview!.AsSpan(0, candLen), bigramToSlot, bigramTargets, matchedBigrams);
                        score = (lineScore + dice) * 0.5;
                    }

                    if (score > bestScore || (Math.Abs(score - bestScore) < 0.0001 && bestLine >= 0 && distance < Math.Abs(bestLine - anchor.StartLine)))
                    {
                        bestScore = score;
                        bestLine = start;
                        bestWindow = size;
                    }
                }
            }
        }
        finally
        {
            if (scratchPreview is not null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(scratchPreview);
            }
        }

        if (bestLine >= 0 && bestScore >= settings.FuzzyThreshold)
        {
            var slice = SliceHashes(fileHashes, bestLine, bestWindow);
            var relocated = anchor with
            {
                StartLine = bestLine,
                EndLine = bestLine + bestWindow - 1,
                ContentHash = CommentAnchor.Combine(slice).ToString("x16"),
                LineHashes = slice,
                Preview = Preview(snapshot, bestLine, bestLine + bestWindow - 1, anchor.Preview?.Length ?? 2000),
            };
            return new ReanchorResult(relocated, ReanchorStatus.Fuzzy, bestScore);
        }

        var startLine = Math.Clamp(anchor.StartLine, 0, lineCount);
        var endLine = Math.Clamp(startLine + window - 1, startLine, lineCount);
        return new ReanchorResult(anchor with { StartLine = startLine, EndLine = endLine }, ReanchorStatus.Lost, bestScore);
    }

    private static ulong CombineSlice(IReadOnlyList<ulong> hashes, int start, int count)
    {
        ulong hash = 14695981039346656037UL;
        hash = (hash ^ (ulong)count) * 1099511628211UL;
        for (var i = 0; i < count; i++)
        {
            hash = (hash ^ hashes[start + i]) * 1099511628211UL;
        }

        return hash;
    }

    private static ulong[] SliceHashes(IReadOnlyList<ulong> source, int start, int count)
    {
        var slice = new ulong[count];
        for (var i = 0; i < count; i++)
        {
            slice[i] = source[start + i];
        }

        return slice;
    }

    private static int FillPreview(TextSnapshot snapshot, int start, int end, char[] buffer, int limit)
    {
        var lines = snapshot.Lines;
        var pos = 0;
        for (var line = start; line <= end && pos < limit; line++)
        {
            if (line > start)
            {
                buffer[pos++] = '\n';
                if (pos >= limit)
                {
                    break;
                }
            }

            var lineStart = lines.GetLineStart(line);
            var lineLen = lines.GetLineEnd(line) - lineStart;
            var take = Math.Min(lineLen, limit - pos);
            if (take > 0)
            {
                snapshot.CopyTo(lineStart, buffer.AsSpan(pos, take));
                pos += take;
            }
        }

        return pos;
    }

    private static double Dice(
        string left,
        ReadOnlySpan<char> right,
        Dictionary<int, int>? bigramToSlot,
        int[]? bigramTargets,
        int[]? matchedBigrams)
    {
        if (left.Length == 0 && right.Length == 0)
        {
            return 1.0;
        }

        if (left.Length < 2 || right.Length < 2)
        {
            return right.SequenceEqual(left.AsSpan()) ? 1.0 : 0.0;
        }

        if (bigramToSlot is null || bigramTargets is null || matchedBigrams is null)
        {
            return 0.0;
        }

        Array.Clear(matchedBigrams);
        var matches = 0;
        var total = right.Length - 1;
        for (var i = 0; i < total; i++)
        {
            var bg = (right[i] << 16) | right[i + 1];
            if (bigramToSlot.TryGetValue(bg, out var slot) && matchedBigrams[slot] < bigramTargets[slot])
            {
                matchedBigrams[slot]++;
                matches++;
            }
        }

        return 2.0 * matches / ((left.Length - 1) + total);
    }

    private static string Preview(TextSnapshot snapshot, int start, int end, int limit)
    {
        var builder = new StringBuilder(Math.Min(Math.Max(limit, 16), 256));
        for (var line = start; line <= end && builder.Length < limit; line++)
        {
            if (line > start)
            {
                builder.Append('\n');
            }

            builder.Append(snapshot.GetLineText(line));
        }

        return builder.Length > limit ? builder.ToString(0, limit) : builder.ToString();
    }

    private static ulong ParseHash(string hash) =>
        ulong.TryParse(hash, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0UL;
}
