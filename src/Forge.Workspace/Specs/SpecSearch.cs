using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Workspace;

/// <summary>
/// One token of the spec search vocabulary: the stemmed <see cref="Term"/>, the folded <see cref="Surface"/> it came
/// from and its offsets in the text. <see cref="Joined"/> marks the whole-identifier token of a compound
/// (<c>renameSession</c>, <c>rename_session</c>), which the split parts also produce.
/// </summary>
internal readonly record struct SpecToken(string Term, string Surface, int Start, int End, bool Joined);

/// <summary>
/// The word splitter behind spec search: words are folded (case, diacritics, final sigma), stopwords dropped, word
/// forms stemmed (<c>renaming</c> → <c>renam</c>) and identifiers split on <c>_</c>, <c>-</c> and camelCase, so
/// <c>renameSession</c>, <c>rename_session</c> and <c>rename session</c> all reach the same terms.
/// </summary>
internal static class SpecTokenizer
{
    public const int MinTokenLength = 2;

    private static readonly FrozenSet<string> Stopwords = new HashSet<string>(StringComparer.Ordinal)
    {
        "a", "an", "and", "any", "are", "as", "at", "be", "been", "being", "both", "but", "by", "can", "could", "did",
        "do", "does", "each", "for", "from", "had", "has", "have", "he", "her", "his", "how", "if", "in", "into", "is",
        "it", "its", "me", "my", "no", "nor", "not", "of", "on", "onto", "or", "our", "she", "so", "such", "than", "that",
        "the", "their", "them", "then", "there", "these", "they", "this", "those", "to", "too", "us", "very", "was", "we",
        "were", "what", "when", "where", "which", "while", "who", "whom", "why", "will", "with", "would", "you", "your",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> StopwordsLookup =
        Stopwords.GetAlternateLookup<ReadOnlySpan<char>>();

    public static IReadOnlyList<SpecToken> Tokenize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<SpecToken>();
        TokenizeInto(text, tokens);
        return tokens;
    }

    /// <summary>
    /// Appends tokens of <paramref name="text"/> into <paramref name="destination"/> so callers can reuse one list across
    /// lines without per-line list churn.
    /// </summary>
    public static void TokenizeInto(string text, List<SpecToken> destination)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(destination);
        ScanChunks(text.AsSpan(), static (ReadOnlySpan<char> termSpan, ReadOnlySpan<char> surfaceSpan, int start, int end, bool joined, List<SpecToken> target) =>
        {
            var surface = surfaceSpan.ToString();
            var term = termSpan.SequenceEqual(surfaceSpan) ? surface : termSpan.ToString();
            target.Add(new SpecToken(term, surface, start, end, joined));
        }, destination);
    }

    /// <summary>
    /// Scans <paramref name="text"/> and counts term IDs directly via <paramref name="vocabulary"/> alternate span lookup,
    /// avoiding per-token string and <see cref="SpecToken"/> allocations on the indexing hot path.
    /// </summary>
    public static int CountTerms(
        ReadOnlySpan<char> text,
        Dictionary<string, int> vocabulary,
        List<string> terms,
        Dictionary<int, int> counts)
    {
        var state = new CountState(vocabulary, terms, counts);
        ScanChunks(text, static (ReadOnlySpan<char> termSpan, ReadOnlySpan<char> _, int _, int _, bool _, CountState s) =>
        {
            var id = s.IdOf(termSpan);
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(s.Counts, id, out _);
            slot++;
            s.Total++;
        }, state);
        return state.Total;
    }

    /// <summary>
    /// Scans <paramref name="text"/> and collects matched terms and offsets against <paramref name="matchTerms"/>
    /// using alternate span lookup, avoiding per-token string and <see cref="SpecToken"/> allocations during snippet selection.
    /// </summary>
    public static void CollectMatchingSpans(
        ReadOnlySpan<char> text,
        HashSet<string> matchTerms,
        HashSet<string> distinctMatched,
        List<(int Start, int End)> ranges)
    {
        var state = new MatchState(matchTerms, distinctMatched, ranges);
        ScanChunks(text, static (ReadOnlySpan<char> termSpan, ReadOnlySpan<char> _, int start, int end, bool _, MatchState s) =>
        {
            if (s.Lookup.TryGetValue(termSpan, out var matched))
            {
                s.DistinctMatched.Add(matched);
                s.Ranges.Add((start, end));
            }
        }, state);
    }

    private sealed class MatchState(HashSet<string> matchTerms, HashSet<string> distinctMatched, List<(int Start, int End)> ranges)
    {
        public HashSet<string>.AlternateLookup<ReadOnlySpan<char>> Lookup { get; } = matchTerms.GetAlternateLookup<ReadOnlySpan<char>>();

        public HashSet<string> DistinctMatched { get; } = distinctMatched;

        public List<(int Start, int End)> Ranges { get; } = ranges;
    }

    private sealed class CountState(Dictionary<string, int> vocabulary, List<string> terms, Dictionary<int, int> counts)
    {
        private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup =
            vocabulary.GetAlternateLookup<ReadOnlySpan<char>>();

        public Dictionary<int, int> Counts { get; } = counts;

        public int Total { get; set; }

        public int IdOf(ReadOnlySpan<char> term)
        {
            if (lookup.TryGetValue(term, out var id))
            {
                return id;
            }

            var materialized = term.ToString();
            id = terms.Count;
            terms.Add(materialized);
            vocabulary[materialized] = id;
            return id;
        }
    }

    private delegate void TokenSink<TState>(ReadOnlySpan<char> term, ReadOnlySpan<char> surface, int start, int end, bool joined, TState state);

    /// <summary>
    /// Single-pass scanner equivalent to <c>[\p{L}\p{N}][\p{L}\p{M}\p{N}]*(?:[_-][\p{L}\p{N}][\p{L}\p{M}\p{N}]*)*</c>,
    /// splitting compounds on <c>_</c>, <c>-</c> and camelCase boundaries using stack buffers for common identifier sizes.
    /// </summary>
    private static void ScanChunks<TState>(ReadOnlySpan<char> text, TokenSink<TState> sink, TState state)
    {
        // Stack scratch for compound pieces (covers >99% of identifiers without heap allocation).
        Span<(int Start, int Length)> stackPieces = stackalloc (int, int)[16];
        List<(int Start, int Length)>? overflowPieces = null;
        Span<char> foldBuf = stackalloc char[128];
        Span<char> stemBuf = stackalloc char[128];
        Span<char> joinedBuf = stackalloc char[128];

        var len = text.Length;
        var pos = 0;
        while (pos < len)
        {
            if (!IsWordStart(text[pos]))
            {
                pos++;
                continue;
            }

            var chunkStart = pos;
            var pieceCount = 0;
            overflowPieces?.Clear();

            while (true)
            {
                var partStart = pos;
                pos++;
                while (pos < len && IsWordContinue(text[pos]))
                {
                    pos++;
                }

                var partEnd = pos;
                SplitCamel(text, partStart, partEnd, stackPieces, ref overflowPieces, ref pieceCount);

                // Continue the compound chunk only when '_' or '-' is immediately followed by another word start.
                if (pos + 1 < len && (text[pos] == '_' || text[pos] == '-') && IsWordStart(text[pos + 1]))
                {
                    pos++;
                    continue;
                }

                break;
            }

            var chunkEnd = pos;

            if (pieceCount == 1)
            {
                var (pStart, pLen) = stackPieces[0];
                EmitToken(text.Slice(pStart, pLen), pStart, pStart + pLen, joined: false, foldBuf, stemBuf, sink, state);
                continue;
            }

            // Emit the joined compound token first, folding each piece into a single contiguous buffer.
            var totalChars = 0;
            for (var i = 0; i < pieceCount; i++)
            {
                var piece = overflowPieces is null ? stackPieces[i] : overflowPieces[i];
                totalChars += piece.Length;
            }

            char[]? rentedJoined = null;
            // Non-ASCII decomposition rarely changes length; give modest headroom and grow if needed.
            var joinedTarget = totalChars <= joinedBuf.Length
                ? joinedBuf
                : (rentedJoined = ArrayPool<char>.Shared.Rent(totalChars * 2));
            try
            {
                var joinedLen = 0;
                for (var i = 0; i < pieceCount; i++)
                {
                    var piece = overflowPieces is null ? stackPieces[i] : overflowPieces[i];
                    var folded = FoldToSpan(text.Slice(piece.Start, piece.Length), foldBuf, out var rentedFold);
                    try
                    {
                        if (joinedLen + folded.Length > joinedTarget.Length)
                        {
                            var grown = ArrayPool<char>.Shared.Rent(Math.Max(joinedTarget.Length * 2, joinedLen + folded.Length));
                            joinedTarget[..joinedLen].CopyTo(grown);
                            if (rentedJoined is not null)
                            {
                                ArrayPool<char>.Shared.Return(rentedJoined);
                            }

                            rentedJoined = grown;
                            joinedTarget = grown;
                        }

                        folded.CopyTo(joinedTarget.Slice(joinedLen));
                        joinedLen += folded.Length;
                    }
                    finally
                    {
                        if (rentedFold is not null)
                        {
                            ArrayPool<char>.Shared.Return(rentedFold);
                        }
                    }
                }

                EmitFolded(joinedTarget[..joinedLen], chunkStart, chunkEnd, joined: true, stemBuf, sink, state);
            }
            finally
            {
                if (rentedJoined is not null)
                {
                    ArrayPool<char>.Shared.Return(rentedJoined);
                }
            }

            for (var i = 0; i < pieceCount; i++)
            {
                var piece = overflowPieces is null ? stackPieces[i] : overflowPieces[i];
                EmitToken(text.Slice(piece.Start, piece.Length), piece.Start, piece.Start + piece.Length, joined: false, foldBuf, stemBuf, sink, state);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitToken<TState>(
        ReadOnlySpan<char> raw,
        int start,
        int end,
        bool joined,
        Span<char> foldBuf,
        Span<char> stemBuf,
        TokenSink<TState> sink,
        TState state)
    {
        var folded = FoldToSpan(raw, foldBuf, out var rentedFold);
        try
        {
            EmitFolded(folded, start, end, joined, stemBuf, sink, state);
        }
        finally
        {
            if (rentedFold is not null)
            {
                ArrayPool<char>.Shared.Return(rentedFold);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitFolded<TState>(
        ReadOnlySpan<char> surface,
        int start,
        int end,
        bool joined,
        Span<char> stemBuf,
        TokenSink<TState> sink,
        TState state)
    {
        if (surface.Length < MinTokenLength || StopwordsLookup.Contains(surface))
        {
            return;
        }

        var term = StemToSpan(surface, stemBuf, out var rentedStem);
        try
        {
            sink(term, surface, start, end, joined, state);
        }
        finally
        {
            if (rentedStem is not null)
            {
                ArrayPool<char>.Shared.Return(rentedStem);
            }
        }
    }

    private static void SplitCamel(
        ReadOnlySpan<char> text,
        int partStart,
        int partEnd,
        Span<(int Start, int Length)> stackPieces,
        ref List<(int Start, int Length)>? overflowPieces,
        ref int pieceCount)
    {
        var segStart = partStart;
        for (var i = partStart + 1; i < partEnd; i++)
        {
            var prev = text[i - 1];
            var curr = text[i];
            var boundary = (IsLowerOrNum(prev) && IsUpper(curr))
                || (IsUpper(prev) && IsUpper(curr) && i + 1 < partEnd && IsLower(text[i + 1]));
            if (boundary)
            {
                AddPiece((segStart, i - segStart), stackPieces, ref overflowPieces, ref pieceCount);
                segStart = i;
            }
        }

        AddPiece((segStart, partEnd - segStart), stackPieces, ref overflowPieces, ref pieceCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPiece(
        (int Start, int Length) piece,
        Span<(int Start, int Length)> stackPieces,
        ref List<(int Start, int Length)>? overflowPieces,
        ref int pieceCount)
    {
        if (overflowPieces is null)
        {
            if (pieceCount < stackPieces.Length)
            {
                stackPieces[pieceCount++] = piece;
                return;
            }

            overflowPieces = new List<(int, int)>(stackPieces.Length * 2);
            for (var i = 0; i < pieceCount; i++)
            {
                overflowPieces.Add(stackPieces[i]);
            }
        }

        overflowPieces.Add(piece);
        pieceCount++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordStart(char ch)
    {
        if (ch < 128)
        {
            return (uint)(ch - 'a') <= 25 || (uint)(ch - 'A') <= 25 || (uint)(ch - '0') <= 9;
        }

        return CharUnicodeInfo.GetUnicodeCategory(ch) is
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordContinue(char ch)
    {
        if (ch < 128)
        {
            return (uint)(ch - 'a') <= 25 || (uint)(ch - 'A') <= 25 || (uint)(ch - '0') <= 9;
        }

        return CharUnicodeInfo.GetUnicodeCategory(ch) is
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUpper(char ch) =>
        ch < 128 ? (uint)(ch - 'A') <= 25 : CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.UppercaseLetter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLower(char ch) =>
        ch < 128 ? (uint)(ch - 'a') <= 25 : CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.LowercaseLetter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLowerOrNum(char ch)
    {
        if (ch < 128)
        {
            return (uint)(ch - 'a') <= 25 || (uint)(ch - '0') <= 9;
        }

        return CharUnicodeInfo.GetUnicodeCategory(ch) is
            UnicodeCategory.LowercaseLetter or UnicodeCategory.DecimalDigitNumber
            or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
    }

    /// <summary>The text lowercased, diacritics stripped and every non-word run collapsed to one space, trimmed.</summary>
    public static string Flatten(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return FlattenCore(text.AsSpan(), leadingSpace: false);
    }

    /// <summary>
    /// Flattens <paramref name="text"/> with a single leading space (for exact phrase substring checks), avoiding
    /// intermediate fold/regex/concat allocations.
    /// </summary>
    public static string FlattenWithLeadingSpace(ReadOnlySpan<char> text) => FlattenCore(text, leadingSpace: true);

    /// <summary>
    /// Checks whether <paramref name="text"/> flattened with a leading space contains <paramref name="leadingSpacePhrase"/>
    /// using a stack/pooled buffer on the ASCII fast path to avoid heap allocations per snippet line.
    /// </summary>
    public static bool ContainsFlattenedPhrase(ReadOnlySpan<char> text, ReadOnlySpan<char> leadingSpacePhrase)
    {
        var ascii = true;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] >= '')
            {
                ascii = false;
                break;
            }
        }

        if (!ascii)
        {
            return FlattenCore(text, leadingSpace: true).Contains(leadingSpacePhrase, StringComparison.Ordinal);
        }

        Span<char> stackBuf = stackalloc char[256];
        char[]? rented = null;
        var target = text.Length + 1 <= stackBuf.Length
            ? stackBuf
            : (rented = ArrayPool<char>.Shared.Rent(text.Length + 1));
        try
        {
            var len = 0;
            target[len++] = ' ';
            var needSpace = false;
            var hasWord = false;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if ((uint)(ch - 'A') <= 25)
                {
                    ch = (char)(ch + 32);
                }

                if ((uint)(ch - 'a') <= 25 || (uint)(ch - '0') <= 9)
                {
                    if (needSpace && hasWord)
                    {
                        target[len++] = ' ';
                        needSpace = false;
                    }

                    target[len++] = ch;
                    hasWord = true;
                }
                else if (hasWord)
                {
                    needSpace = true;
                }
            }

            return target[..len].Contains(leadingSpacePhrase, StringComparison.Ordinal);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Flattens a section's heading trail and body lines into a single leading-space-prefixed phrase string without
    /// materializing intermediate joined heading/body strings.
    /// </summary>
    public static string FlattenSectionWithLeadingSpace(string[] trail, string[] bodyLines)
    {
        var estimated = 1;
        for (var i = 0; i < trail.Length; i++)
        {
            estimated += trail[i].Length + 1;
        }

        for (var i = 0; i < bodyLines.Length; i++)
        {
            estimated += bodyLines[i].Length + 1;
        }

        var sb = new StringBuilder(estimated);
        sb.Append(' ');
        var needSpace = false;
        var hasWord = false;
        for (var i = 0; i < trail.Length; i++)
        {
            AppendFlattened(trail[i].AsSpan(), sb, ref needSpace, ref hasWord);
            if (hasWord)
            {
                needSpace = true;
            }
        }

        for (var i = 0; i < bodyLines.Length; i++)
        {
            AppendFlattened(bodyLines[i].AsSpan(), sb, ref needSpace, ref hasWord);
            if (hasWord)
            {
                needSpace = true;
            }
        }

        return sb.ToString();
    }

    private static string FlattenCore(ReadOnlySpan<char> text, bool leadingSpace)
    {
        var sb = new StringBuilder(text.Length + (leadingSpace ? 1 : 0));
        if (leadingSpace)
        {
            sb.Append(' ');
        }

        var needSpace = false;
        var hasWord = false;
        AppendFlattened(text, sb, ref needSpace, ref hasWord);
        return sb.ToString();
    }

    private static void AppendFlattened(ReadOnlySpan<char> text, StringBuilder sb, ref bool needSpace, ref bool hasWord)
    {
        // Fast path: pure ASCII text needs no Unicode normalization or combining-mark stripping.
        var ascii = true;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] >= '\u0080')
            {
                ascii = false;
                break;
            }
        }

        ReadOnlySpan<char> source = ascii ? text : Fold(text.ToString()).AsSpan();
        for (var i = 0; i < source.Length; i++)
        {
            var ch = source[i];
            if (ascii && (uint)(ch - 'A') <= 25)
            {
                ch = (char)(ch + 32);
            }

            if (IsWordContinue(ch))
            {
                if (needSpace && hasWord)
                {
                    sb.Append(' ');
                    needSpace = false;
                }

                sb.Append(ch);
                hasWord = true;
            }
            else if (hasWord)
            {
                needSpace = true;
            }
        }
    }

    public static string Fold(string text)
    {
        var hasUpper = false;
        var ascii = true;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch >= '\u0080')
            {
                ascii = false;
                break;
            }

            if ((uint)(ch - 'A') <= 25)
            {
                hasUpper = true;
            }
        }

        if (ascii)
        {
            if (!hasUpper)
            {
                return text;
            }

            return string.Create(text.Length, text, static (dst, src) =>
            {
                for (var i = 0; i < src.Length; i++)
                {
                    var ch = src[i];
                    dst[i] = (uint)(ch - 'A') <= 25 ? (char)(ch + 32) : ch;
                }
            });
        }

        return FoldNonAscii(text);
    }

    private static ReadOnlySpan<char> FoldToSpan(ReadOnlySpan<char> text, Span<char> scratch, out char[]? rented)
    {
        rented = null;
        var hasUpper = false;
        var ascii = true;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch >= '\u0080')
            {
                ascii = false;
                break;
            }

            if ((uint)(ch - 'A') <= 25)
            {
                hasUpper = true;
            }
        }

        if (ascii)
        {
            if (!hasUpper)
            {
                return text;
            }

            var target = text.Length <= scratch.Length ? scratch : (rented = ArrayPool<char>.Shared.Rent(text.Length));
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                target[i] = (uint)(ch - 'A') <= 25 ? (char)(ch + 32) : ch;
            }

            return target[..text.Length];
        }

        var folded = FoldNonAscii(text.ToString());
        return folded.AsSpan();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string FoldNonAscii(string text)
    {
        var lower = text.ToLowerInvariant();
        var decomposed = lower.Normalize(NormalizationForm.FormD);
        var stripped = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (ch is < '\u0300' or > '\u036f')
            {
                stripped.Append(ch);
            }
        }

        return stripped.ToString().Normalize(NormalizationForm.FormC).Replace('\u03c2', '\u03c3');
    }

    /// <summary>The Porter-style suffix stripping of the search vocabulary; ASCII words of three letters and up only.</summary>
    public static string Stem(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (!IsAsciiLowerWord(word.AsSpan()))
        {
            return word;
        }

        Span<char> scratch = stackalloc char[128];
        var stemmed = StemToSpan(word.AsSpan(), scratch, out var rented);
        try
        {
            return stemmed.SequenceEqual(word.AsSpan()) ? word : stemmed.ToString();
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiLowerWord(ReadOnlySpan<char> word)
    {
        if (word.Length < 3)
        {
            return false;
        }

        for (var i = 0; i < word.Length; i++)
        {
            if ((uint)(word[i] - 'a') > 25)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Runs the Porter-style stemmer in-place on <paramref name="scratch"/> (or a rented buffer for words longer than
    /// <c>scratch.Length - 1</c>), eliminating all intermediate substring allocations.
    /// </summary>
    private static ReadOnlySpan<char> StemToSpan(ReadOnlySpan<char> word, Span<char> scratch, out char[]? rented)
    {
        rented = null;
        if (!IsAsciiLowerWord(word))
        {
            return word;
        }

        // At most +1 char may be appended ('e'), so reserve word.Length + 1.
        var buf = word.Length + 1 <= scratch.Length
            ? scratch
            : (rented = ArrayPool<char>.Shared.Rent(word.Length + 1));
        word.CopyTo(buf);
        var len = word.Length;

        if (EndsWith(buf, len, "sses") || EndsWith(buf, len, "ies"))
        {
            len -= 2;
        }
        else if (buf[len - 1] == 's' && !EndsWith(buf, len, "ss") && !EndsWith(buf, len, "us") && !EndsWith(buf, len, "is"))
        {
            len -= 1;
        }

        var suffixed = false;
        if (EndsWith(buf, len, "eed"))
        {
            if (Measure(buf[..(len - 3)]) > 0)
            {
                len -= 1;
            }
        }
        else if (EndsWith(buf, len, "ed") && HasVowel(buf[..(len - 2)]))
        {
            len -= 2;
            suffixed = true;
        }
        else if (EndsWith(buf, len, "ing") && HasVowel(buf[..(len - 3)]))
        {
            len -= 3;
            suffixed = true;
        }

        if (suffixed)
        {
            if (EndsWith(buf, len, "at") || EndsWith(buf, len, "bl") || EndsWith(buf, len, "iz"))
            {
                buf[len++] = 'e';
            }
            else if (EndsDoubleConsonant(buf[..len]) && buf[len - 1] is not ('l' or 's' or 'z'))
            {
                len -= 1;
            }
            else if (Measure(buf[..len]) == 1 && EndsCvc(buf[..len]))
            {
                buf[len++] = 'e';
            }
        }

        if (len > 2 && buf[len - 1] == 'y' && buf[len - 2] is not ('a' or 'e' or 'i' or 'o' or 'u' or 'y'))
        {
            buf[len - 1] = 'i';
        }

        if (len >= 6 && EndsWith(buf, len, "li") && buf[len - 3] is 'c' or 'd' or 'e' or 'g' or 'h' or 'k' or 'm' or 'n' or 'r' or 't')
        {
            len -= 2;
        }

        if (len > 0 && buf[len - 1] == 'e')
        {
            var baseSpan = buf[..(len - 1)];
            var m = Measure(baseSpan);
            if (m > 1 || (m == 1 && !EndsCvc(baseSpan)))
            {
                len -= 1;
            }
        }

        if (EndsWith(buf, len, "ll") && Measure(buf[..len]) > 1)
        {
            len -= 1;
        }

        return buf[..len];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EndsWith(ReadOnlySpan<char> buf, int len, ReadOnlySpan<char> suffix) =>
        len >= suffix.Length && buf.Slice(len - suffix.Length, suffix.Length).SequenceEqual(suffix);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsConsonant(ReadOnlySpan<char> word, int at)
    {
        var ch = word[at];
        if (ch is 'a' or 'e' or 'i' or 'o' or 'u')
        {
            return false;
        }

        return ch != 'y' || (at != 0 && IsConsonant(word, at - 1));
    }

    private static int Measure(ReadOnlySpan<char> stem)
    {
        var count = 0;
        var at = 0;
        while (at < stem.Length && IsConsonant(stem, at))
        {
            at++;
        }

        while (at < stem.Length)
        {
            while (at < stem.Length && !IsConsonant(stem, at))
            {
                at++;
            }

            if (at >= stem.Length)
            {
                break;
            }

            while (at < stem.Length && IsConsonant(stem, at))
            {
                at++;
            }

            count++;
        }

        return count;
    }

    private static bool HasVowel(ReadOnlySpan<char> stem)
    {
        for (var at = 0; at < stem.Length; at++)
        {
            if (!IsConsonant(stem, at))
            {
                return true;
            }
        }

        return false;
    }

    private static bool EndsDoubleConsonant(ReadOnlySpan<char> word)
    {
        var last = word.Length - 1;
        return last > 0 && word[last] == word[last - 1] && IsConsonant(word, last);
    }

    private static bool EndsCvc(ReadOnlySpan<char> word)
    {
        var last = word.Length - 1;
        if (last < 2)
        {
            return false;
        }

        var ch = word[last];
        return IsConsonant(word, last - 2) && !IsConsonant(word, last - 1) && IsConsonant(word, last)
               && ch != 'w' && ch != 'x' && ch != 'y';
    }
}

/// <summary>
/// One searchable section of a spec body: its heading trail (empty for the preamble before the first <c>##</c>),
/// the file lines it spans, and the raw lines below the heading.
/// </summary>
internal sealed record SpecTextSection(string[] Trail, int Line, int EndLine, string[] BodyLines, int BodyStartLine);

/// <summary>
/// Splits a spec body into sections at its <c>##</c>-and-deeper headings, outside fenced code blocks. Unlike
/// <see cref="SpecSections.Outline"/> a section ends at the next heading of <em>any</em> level, so every line belongs
/// to exactly one section and ranking cannot count a subsection's words twice.
/// </summary>
internal static class SpecTextSections
{
    public static IReadOnlyList<SpecTextSection> Split(string body, int bodyStartLine)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Split([.. TextLines.Split(body)], bodyStartLine);
    }

    public static IReadOnlyList<SpecTextSection> Split(string[] lines, int bodyStartLine)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var headings = new List<(int Level, string Title, int Line)>();
        foreach (var (index, text) in SpecSections.ProseLines(lines))
        {
            var trimmed = text.AsSpan().TrimStart();
            var level = 0;
            while (level < trimmed.Length && trimmed[level] == '#')
            {
                level++;
            }

            if (level >= 2 && level <= 6 && trimmed.Length > level && trimmed[level] == ' ')
            {
                var titleSpan = trimmed[level..].Trim().TrimEnd('#').TrimEnd();
                headings.Add((level, titleSpan.ToString(), index));
            }
        }

        var sections = new List<SpecTextSection>(headings.Count + 1);
        var trail = new List<(int Level, string Title)>(6);
        Push([], -1, 0, headings.Count > 0 ? headings[0].Line : lines.Length, bodyStartLine);
        for (var at = 0; at < headings.Count; at++)
        {
            var heading = headings[at];
            var end = at + 1 < headings.Count ? headings[at + 1].Line : lines.Length;
            while (trail.Count > 0 && trail[^1].Level >= heading.Level)
            {
                trail.RemoveAt(trail.Count - 1);
            }

            trail.Add((heading.Level, heading.Title));
            var trailTitles = new string[trail.Count];
            for (var t = 0; t < trail.Count; t++)
            {
                trailTitles[t] = trail[t].Title;
            }

            Push(trailTitles, heading.Line, heading.Line + 1, end, bodyStartLine);
        }

        return sections;

        void Push(string[] trailTitles, int headingLine, int bodyFrom, int end, int bodyStartLine)
        {
            var preamble = headingLine < 0;
            if (end <= bodyFrom)
            {
                if (preamble)
                {
                    return;
                }

                sections.Add(new SpecTextSection(trailTitles, bodyStartLine + headingLine, bodyStartLine + headingLine, [], bodyStartLine + bodyFrom));
                return;
            }

            if (preamble && IsAllWhiteSpace(lines, bodyFrom, end))
            {
                return;
            }

            var body = lines[bodyFrom..end];
            sections.Add(new SpecTextSection(
                trailTitles,
                bodyStartLine + (preamble ? 0 : headingLine),
                bodyStartLine + end - 1,
                body,
                bodyStartLine + bodyFrom));
        }
    }

    private static bool IsAllWhiteSpace(string[] lines, int from, int end)
    {
        for (var i = from; i < end; i++)
        {
            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>What the index needs of one active spec: identity, metadata for the filters, and the body text.</summary>
internal sealed record SpecSearchSource(string Path, string Id, string Title, string Type, SpecFrontmatter Frontmatter, string Body, int BodyStartLine);

/// <summary>
/// The section index behind <c>spec_search</c>: a port of ThinkRail 0.5.0's spec-graph search. Each section is scored
/// with BM25 over three fields (the spec's title and id ×3, the heading trail ×2, the section body ×1), scaled by the
/// square of the share of the query's words it matched and doubled when the exact phrase occurs; a word the corpus
/// does not know expands to the known terms it prefixes. Several phrasings of one question are ranked separately and
/// fused by reciprocal rank, so synonyms widen recall without one phrasing's scale drowning the other.
/// </summary>
internal sealed partial class SpecSearchIndex
{
    private const int MaxCount = 65535;
    private const double K1 = 1.2;
    private const double B = 0.75;
    private const double TitleWeight = 3;
    private const double HeadingWeight = 2;
    private const double BodyWeight = 1;
    private const double PhraseBoost = 2;
    private const double RrfK = 60;
    private const int PrefixMinLength = 3;
    private const int PrefixExpansions = 32;
    private const double PrefixWeight = 0.7;
    private const int SnippetChars = 160;
    private const int SnippetLead = 48;
    private const int SnippetWordSlack = 16;

    private static readonly (string Typed, string Suffix)[] PartialSuffixTails = [("i", "ng"), ("in", "g")];

    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex ListMarkerRegex();

    [GeneratedRegex(@"^\s*>\s?", RegexOptions.CultureInvariant)]
    private static partial Regex QuoteMarkerRegex();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex InlineLinkRegex();

    [GeneratedRegex(@"\[\[([^\]]+)\]\]", RegexOptions.CultureInvariant)]
    private static partial Regex WikiLinkRegex();

    [GeneratedRegex("`+", RegexOptions.CultureInvariant)]
    private static partial Regex BackticksRegex();

    [GeneratedRegex(@"\*\*|__", RegexOptions.CultureInvariant)]
    private static partial Regex EmphasisRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SpacesRegex();

    private readonly Dictionary<string, int> vocabulary = new(StringComparer.Ordinal);
    private readonly List<string> terms = [];
    private readonly IndexedFile[] files;
    private readonly int[] df;
    private readonly int[] sorted;
    private readonly int sectionCount;
    private readonly double averageTitle;
    private readonly double averageHeading;
    private readonly double averageBody;

    private SpecSearchIndex(IReadOnlyList<SpecSearchSource> sources)
    {
        var scratchCounts = new Dictionary<int, int>(64);
        var indexed = new IndexedFile[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            indexed[i] = IndexFile(sources[i], scratchCounts);
        }

        Array.Sort(indexed, static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        files = indexed;
        df = new int[terms.Count];
        double title = 0, heading = 0, body = 0;
        foreach (var file in files)
        {
            foreach (var section in file.Sections)
            {
                sectionCount++;
                title += file.TitleTerms.Length;
                heading += section.Heading.Length;
                body += section.Body.Length;
                foreach (var term in file.TitleTerms.Ids)
                {
                    df[term]++;
                }

                foreach (var term in section.Heading.Ids)
                {
                    if (file.TitleTerms.CountOf(term) == 0)
                    {
                        df[term]++;
                    }
                }

                foreach (var term in section.Body.Ids)
                {
                    if (file.TitleTerms.CountOf(term) == 0 && section.Heading.CountOf(term) == 0)
                    {
                        df[term]++;
                    }
                }
            }
        }

        var nonZeroCount = 0;
        for (var i = 0; i < df.Length; i++)
        {
            if (df[i] > 0)
            {
                nonZeroCount++;
            }
        }

        sorted = new int[nonZeroCount];
        var sIdx = 0;
        for (var i = 0; i < df.Length; i++)
        {
            if (df[i] > 0)
            {
                sorted[sIdx++] = i;
            }
        }

        var termList = terms;
        Array.Sort(sorted, (a, b) => string.CompareOrdinal(termList[a], termList[b]));
        averageTitle = Mean(title);
        averageHeading = Mean(heading);
        averageBody = Mean(body);
    }

    public static SpecSearchIndex Build(IReadOnlyList<SpecSearchSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return new SpecSearchIndex(sources);
    }

    public SpecSearchResult Search(SpecSearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var texts = new List<string>(query.Texts.Count);
        var seenTexts = query.Texts.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        for (var i = 0; i < query.Texts.Count; i++)
        {
            var trimmed = query.Texts[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (seenTexts is null || seenTexts.Add(trimmed))
            {
                texts.Add(trimmed);
            }
        }

        if (texts.Count == 0)
        {
            return new SpecSearchResult([], 0);
        }

        var snippetScratch = new SnippetScratch();
        if (texts.Count == 1)
        {
            var phrasing = ParseQuery(texts[0]);
            var ranked = Rank(phrasing, query.Filter);
            var singleHitCount = Math.Min(query.Limit, ranked.Count);
            var singleHits = new SpecSearchHit[singleHitCount];
            for (var i = 0; i < singleHitCount; i++)
            {
                singleHits[i] = HitOf(ranked[i], phrasing, snippetScratch);
            }

            return new SpecSearchResult(singleHits, ranked.Count);
        }

        var parsed = new SpecQuery[texts.Count];
        for (var i = 0; i < texts.Count; i++)
        {
            parsed[i] = ParseQuery(texts[i]);
        }

        var fused = new Dictionary<IndexedSection, Fused>(Math.Min(sectionCount, 256));
        for (var p = 0; p < parsed.Length; p++)
        {
            var phrasing = parsed[p];
            var ranked = Rank(phrasing, query.Filter);
            for (var position = 0; position < ranked.Count; position++)
            {
                var scored = ranked[position];
                var share = 1.0 / (RrfK + position + 1);
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(fused, scored.Section, out var exists);
                if (!exists)
                {
                    slot = new Fused(scored, phrasing, share, position);
                    continue;
                }

                slot.Score += share;
                if (position < slot.Position)
                {
                    slot.Position = position;
                    slot.Scored = scored;
                    slot.Query = phrasing;
                }
            }
        }

        var ordered = new Fused[fused.Count];
        fused.Values.CopyTo(ordered, 0);
        Array.Sort(ordered, static (a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : ScoredComparer.Instance.Compare(a.Scored, b.Scored);
        });

        var hitCount = Math.Min(query.Limit, ordered.Length);
        var hits = new SpecSearchHit[hitCount];
        for (var i = 0; i < hitCount; i++)
        {
            hits[i] = HitOf(ordered[i].Scored, ordered[i].Query, snippetScratch);
        }

        return new SpecSearchResult(hits, ordered.Length);
    }

    public SpecGrepResult Grep(SpecGrepQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var matcher = Matcher(query);
        var matches = new List<SpecGrepMatch>();
        var skipped = 0;
        foreach (var file in files)
        {
            if (!Matches(file, query.Filter))
            {
                continue;
            }

            for (var index = 0; index < file.BodyLines.Length; index++)
            {
                var line = file.BodyLines[index];
                if (!matcher(line))
                {
                    continue;
                }

                if (skipped < query.Offset)
                {
                    skipped++;
                    continue;
                }

                if (matches.Count >= query.Limit)
                {
                    return new SpecGrepResult(matches, Truncated: true, NextOffset: query.Offset + matches.Count);
                }

                matches.Add(new SpecGrepMatch(file.Path, file.BodyStartLine + index, line.Trim()));
            }
        }

        return new SpecGrepResult(matches, Truncated: false, NextOffset: null);
    }

    private static Func<string, bool> Matcher(SpecGrepQuery query)
    {
        if (query.Regex)
        {
            var regex = new Regex(
                query.Pattern,
                RegexOptions.CultureInvariant | (query.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None),
                TimeSpan.FromSeconds(2));
            return regex.IsMatch;
        }

        return query.IgnoreCase
            ? line => line.Contains(query.Pattern, StringComparison.OrdinalIgnoreCase)
            : line => line.Contains(query.Pattern, StringComparison.Ordinal);
    }

    private static bool Matches(IndexedFile file, SpecSearchFilter? filter)
    {
        if (filter is null)
        {
            return true;
        }

        return (filter.Type is null || string.Equals(file.Type, filter.Type, StringComparison.Ordinal))
               && (filter.Parent is null || string.Equals(file.Frontmatter.Parent, filter.Parent, StringComparison.Ordinal))
               && (filter.Tag is null || file.Frontmatter.Tags.Contains(filter.Tag, StringComparer.Ordinal))
               && (filter.DependsOn is null || file.Frontmatter.DependsOn.Contains(filter.DependsOn, StringComparer.Ordinal));
    }

    private double Mean(double total) => sectionCount > 0 && total > 0 ? total / sectionCount : 1;

    private IndexedFile IndexFile(SpecSearchSource source, Dictionary<int, int> scratchCounts)
    {
        var title = source.Title;
        var (titleTerms, _) = FieldPair(title.AsSpan(), source.Id.AsSpan(), scratchCounts);
        var bodyLines = TextLines.Split(source.Body).ToArray();
        var rawSections = SpecTextSections.Split(bodyLines, source.BodyStartLine);
        var sections = new List<IndexedSection>(rawSections.Count);
        for (var i = 0; i < rawSections.Count; i++)
        {
            var section = rawSections[i];
            var (headingTerms, headingLength) = FieldLines(section.Trail, scratchCounts);
            var (bodyTerms, bodyLength) = FieldLines(section.BodyLines, scratchCounts);
            if (headingLength + bodyLength == 0)
            {
                continue;
            }

            sections.Add(new IndexedSection(
                section,
                headingTerms,
                bodyTerms,
                SpecTokenizer.FlattenSectionWithLeadingSpace(section.Trail, section.BodyLines)));
        }

        return new IndexedFile(
            source.Path,
            source.Id,
            title,
            source.Type,
            source.Frontmatter,
            source.BodyStartLine,
            bodyLines,
            titleTerms,
            [.. sections]);
    }

    private (SpecPostings Postings, int Length) FieldPair(ReadOnlySpan<char> first, ReadOnlySpan<char> second, Dictionary<int, int> scratchCounts)
    {
        scratchCounts.Clear();
        var total = SpecTokenizer.CountTerms(first, vocabulary, terms, scratchCounts);
        total += SpecTokenizer.CountTerms(second, vocabulary, terms, scratchCounts);
        return BuildPostings(scratchCounts, total);
    }

    private (SpecPostings Postings, int Length) FieldLines(string[] lines, Dictionary<int, int> scratchCounts)
    {
        scratchCounts.Clear();
        var total = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            total += SpecTokenizer.CountTerms(lines[i].AsSpan(), vocabulary, terms, scratchCounts);
        }

        return BuildPostings(scratchCounts, total);
    }

    private static (SpecPostings Postings, int Length) BuildPostings(Dictionary<int, int> counts, int totalLength)
    {
        if (counts.Count == 0)
        {
            return (SpecPostings.Empty, 0);
        }

        var ids = new int[counts.Count];
        var at = 0;
        foreach (var key in counts.Keys)
        {
            ids[at++] = key;
        }

        Array.Sort(ids);
        var values = new int[ids.Length];
        for (var index = 0; index < ids.Length; index++)
        {
            values[index] = Math.Min(MaxCount, counts[ids[index]]);
        }

        return (new SpecPostings(ids, values, totalLength), totalLength);
    }

    private int? Known(string term) =>
        vocabulary.TryGetValue(term, out var id) && df[id] > 0 ? id : null;

    private double Idf(int documentFrequency) =>
        Math.Log(1 + ((sectionCount - documentFrequency + 0.5) / (documentFrequency + 0.5)));

    private SpecTermOption[] Expand(string surface)
    {
        var found = new HashSet<int>();
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (string.CompareOrdinal(terms[sorted[mid]], surface) < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        for (var at = low; at < sorted.Length; at++)
        {
            var term = sorted[at];
            if (!terms[term].StartsWith(surface, StringComparison.Ordinal))
            {
                break;
            }

            found.Add(term);
        }

        foreach (var (typed, suffix) in PartialSuffixTails)
        {
            if (surface.EndsWith(typed, StringComparison.Ordinal) && Known(SpecTokenizer.Stem(surface + suffix)) is { } term)
            {
                found.Add(term);
            }
        }

        return [.. found
            .OrderBy(term => terms[term].Length)
            .ThenByDescending(term => df[term])
            .ThenBy(term => terms[term], StringComparer.Ordinal)
            .Take(PrefixExpansions)
            .Select(term => new SpecTermOption(term, Idf(df[term]), PrefixWeight))];
    }

    private SpecQuery ParseQuery(string text)
    {
        var parsed = new List<SpecQueryTerm>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in SpecTokenizer.Tokenize(text))
        {
            if (!seen.Add(token.Term))
            {
                continue;
            }

            var known = Known(token.Term);
            SpecTermOption[] options = known is { } id
                ? [new SpecTermOption(id, Idf(df[id]), 1)]
                : token.Surface.Length >= PrefixMinLength ? Expand(token.Surface) : [];
            double weight = 0;
            for (var i = 0; i < options.Length; i++)
            {
                if (options[i].Idf > weight)
                {
                    weight = options[i].Idf;
                }
            }

            parsed.Add(new SpecQueryTerm(token.Joined, weight != 0 ? weight : Idf(0), options));
        }

        var wordCount = 0;
        double wordWeight = 0;
        var matchTerms = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < parsed.Count; i++)
        {
            var term = parsed[i];
            if (!term.Joined)
            {
                wordCount++;
                wordWeight += term.Weight;
            }

            for (var o = 0; o < term.Options.Length; o++)
            {
                matchTerms.Add(terms[term.Options[o].Term]);
            }
        }

        var phrase = SpecTokenizer.Flatten(text);
        return new SpecQuery(
            [.. parsed],
            wordCount,
            wordWeight,
            phrase.Length >= PrefixMinLength ? " " + phrase : null,
            matchTerms);
    }

    private List<ScoredSection> Rank(SpecQuery query, SpecSearchFilter? filter)
    {
        var queryTerms = query.Terms;
        var hasAnyOption = false;
        for (var i = 0; i < queryTerms.Length; i++)
        {
            if (queryTerms[i].Options.Length > 0)
            {
                hasAnyOption = true;
                break;
            }
        }

        if (!hasAnyOption)
        {
            return [];
        }

        var scored = new List<ScoredSection>(Math.Min(sectionCount, 256));
        for (var f = 0; f < files.Length; f++)
        {
            var file = files[f];
            if (!Matches(file, filter))
            {
                continue;
            }

            var titleNorm = LengthNorm(file.TitleTerms.Length, averageTitle);
            var fileSections = file.Sections;
            for (var s = 0; s < fileSections.Length; s++)
            {
                var section = fileSections[s];
                var headingNorm = LengthNorm(section.Heading.Length, averageHeading);
                var bodyNorm = LengthNorm(section.Body.Length, averageBody);
                double score = 0;
                double covered = 0;
                var matched = 0;
                for (var t = 0; t < queryTerms.Length; t++)
                {
                    var term = queryTerms[t];
                    var options = term.Options;
                    double best = 0;
                    for (var o = 0; o < options.Length; o++)
                    {
                        var option = options[o];
                        var tf = (TitleWeight * file.TitleTerms.CountOf(option.Term) / titleNorm)
                                 + (HeadingWeight * section.Heading.CountOf(option.Term) / headingNorm)
                                 + (BodyWeight * section.Body.CountOf(option.Term) / bodyNorm);
                        if (tf > 0)
                        {
                            best = Math.Max(best, option.Weight * option.Idf * tf / (K1 + tf));
                        }
                    }

                    if (best == 0)
                    {
                        continue;
                    }

                    score += best;
                    if (!term.Joined)
                    {
                        matched++;
                        covered += term.Weight;
                    }
                }

                if (score == 0)
                {
                    continue;
                }

                var coverage = query.Weight > 0 ? covered / query.Weight : 1;
                var phrase = query.Phrase is not null && section.Flat.Contains(query.Phrase, StringComparison.Ordinal);
                scored.Add(new ScoredSection(file, section, score * coverage * coverage * (phrase ? PhraseBoost : 1), matched));
            }
        }

        scored.Sort(ScoredComparer.Instance);
        return scored;
    }

    private static double LengthNorm(int length, double average) => 1 - B + (B * length / average);

    private static SpecSearchHit HitOf(ScoredSection scored, SpecQuery query, SnippetScratch scratch)
    {
        var section = scored.Section.Text;
        var heading = string.Join(" \u203A ", section.Trail);
        var snippet = SnippetOf(scored.Section, query, scratch);
        return new SpecSearchHit(
            scored.File.Path,
            scored.File.Id,
            scored.File.Title,
            scored.File.Type,
            heading,
            section.Line,
            section.EndLine,
            snippet.Text,
            snippet.Line,
            scored.Matched,
            query.Words);
    }

    private static SpecSnippet SnippetOf(IndexedSection section, SpecQuery query, SnippetScratch scratch)
    {
        var text = section.Text;
        var hasBest = false;
        string bestText = string.Empty;
        var bestLine = 0;
        var bestDistinct = 0;
        var bestPhrase = false;
        var bestRanges = scratch.BestRanges;
        bestRanges.Clear();
        (string Text, int Line)? fallback = null;
        var distinctTerms = scratch.DistinctTerms;
        var rawRanges = scratch.RawRanges;
        var mergedScratch = scratch.MergedScratch;
        for (var offset = 0; offset < text.BodyLines.Length; offset++)
        {
            var raw = text.BodyLines[offset];
            if (IsFenceLine(raw))
            {
                continue;
            }

            var line = DisplayLine(raw);
            if (line.Length == 0)
            {
                continue;
            }

            var lineNumber = text.BodyStartLine + offset;
            fallback ??= (line, lineNumber);

            // Zero-allocation span scan against MatchTerms; skips string materialization for every word on the line.
            distinctTerms.Clear();
            rawRanges.Clear();
            SpecTokenizer.CollectMatchingSpans(line.AsSpan(), query.MatchTerms, distinctTerms, rawRanges);
            if (rawRanges.Count == 0)
            {
                continue;
            }

            var distinctCount = distinctTerms.Count;
            if (hasBest && distinctCount < bestDistinct)
            {
                continue;
            }

            var hasPhrase = query.Phrase is not null && SpecTokenizer.ContainsFlattenedPhrase(line.AsSpan(), query.Phrase.AsSpan());
            if (hasBest && distinctCount == bestDistinct && hasPhrase != bestPhrase && !hasPhrase)
            {
                continue;
            }

            MergeRangesInto(rawRanges, mergedScratch);
            if (!hasBest || Better(distinctCount, hasPhrase, mergedScratch.Count, bestDistinct, bestPhrase, bestRanges.Count))
            {
                hasBest = true;
                bestText = line;
                bestLine = lineNumber;
                bestDistinct = distinctCount;
                bestPhrase = hasPhrase;
                bestRanges.Clear();
                for (var r = 0; r < mergedScratch.Count; r++)
                {
                    bestRanges.Add(mergedScratch[r]);
                }
            }
        }

        if (hasBest)
        {
            var shown = Cut(bestText, CollectionsMarshal.AsSpan(bestRanges));
            return new SpecSnippet(shown.Text, bestLine);
        }

        return fallback is { } plain
            ? new SpecSnippet(Cut(plain.Text, []).Text, plain.Line)
            : new SpecSnippet(string.Empty, text.Line);
    }

    private static bool Better(int distinct, bool phrase, int rangeCount, int bestDistinct, bool bestPhrase, int bestRangeCount)
    {
        if (distinct != bestDistinct)
        {
            return distinct > bestDistinct;
        }

        return phrase != bestPhrase ? phrase : rangeCount > bestRangeCount;
    }

    private static bool IsFenceLine(string raw)
    {
        var spaces = 0;
        while (spaces < raw.Length && spaces < 3 && raw[spaces] == ' ')
        {
            spaces++;
        }

        if (spaces + 2 >= raw.Length)
        {
            return false;
        }

        var ch = raw[spaces];
        return (ch == '`' || ch == '~') && raw[spaces + 1] == ch && raw[spaces + 2] == ch;
    }

    private static string DisplayLine(string line)
    {
        if (line.Contains('>'))
        {
            line = QuoteMarkerRegex().Replace(line, string.Empty);
        }

        if (line.Length > 0)
        {
            var firstNonSpace = line.AsSpan().TrimStart();
            if (firstNonSpace.Length > 0 && (firstNonSpace[0] is '-' or '*' or '+' || char.IsAsciiDigit(firstNonSpace[0])))
            {
                line = ListMarkerRegex().Replace(line, string.Empty);
            }
        }

        return CleanInline(line);
    }

    private static string CleanInline(string text)
    {
        if (text.Contains("[[", StringComparison.Ordinal))
        {
            text = WikiLinkRegex().Replace(text, "$1");
        }

        if (text.Contains("](", StringComparison.Ordinal))
        {
            text = InlineLinkRegex().Replace(text, "$1");
        }

        if (text.Contains('`'))
        {
            text = BackticksRegex().Replace(text, string.Empty);
        }

        if (text.Contains("**", StringComparison.Ordinal) || text.Contains("__", StringComparison.Ordinal))
        {
            text = EmphasisRegex().Replace(text, string.Empty);
        }

        return SpacesRegex().Replace(text, " ").Trim();
    }

    private static void MergeRangesInto(List<(int Start, int End)> ranges, List<(int Start, int End)> merged)
    {
        ranges.Sort(static (a, b) =>
        {
            var byStart = a.Start.CompareTo(b.Start);
            return byStart != 0 ? byStart : b.End.CompareTo(a.End);
        });

        merged.Clear();
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            if (merged.Count > 0 && range.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }
    }

    /// <summary>
    /// The line trimmed to the snippet window: a match near the middle when there is one, the whole line when it fits,
    /// ellipses where text was cut.
    /// </summary>
    private static (string Text, (int Start, int End)[] Ranges) Cut(string text, ReadOnlySpan<(int Start, int End)> ranges)
    {
        if (text.Length <= SnippetChars)
        {
            return (text, []);
        }

        var first = ranges.Length > 0 ? ranges[0].Start : 0;
        var start = Math.Max(0, Math.Min(first - SnippetLead, text.Length - SnippetChars));
        if (start > 0)
        {
            var space = text.LastIndexOf(' ', start);
            if (space != -1 && start - space <= SnippetWordSlack)
            {
                start = space + 1;
            }
        }

        var end = Math.Min(text.Length, start + SnippetChars);
        if (end < text.Length)
        {
            var space = text.LastIndexOf(' ', end);
            if (space > first && end - space <= SnippetWordSlack)
            {
                end = space;
            }
        }

        var prefix = start > 0 ? "\u2026" : string.Empty;
        var body = text[start..end].TrimEnd();
        var suffix = end < text.Length ? "\u2026" : string.Empty;
        return ($"{prefix}{body}{suffix}", []);
    }

    private sealed class SnippetScratch
    {
        public HashSet<string> DistinctTerms { get; } = new(StringComparer.Ordinal);

        public List<(int Start, int End)> RawRanges { get; } = new(16);

        public List<(int Start, int End)> MergedScratch { get; } = new(16);

        public List<(int Start, int End)> BestRanges { get; } = new(16);
    }

    private sealed record IndexedFile(
        string Path,
        string Id,
        string Title,
        string Type,
        SpecFrontmatter Frontmatter,
        int BodyStartLine,
        string[] BodyLines,
        SpecPostings TitleTerms,
        IndexedSection[] Sections);

    private sealed record IndexedSection(SpecTextSection Text, SpecPostings Heading, SpecPostings Body, string Flat);

    private readonly record struct SpecSnippet(string Text, int Line);

    private struct Fused(ScoredSection scored, SpecQuery query, double score, int position)
    {
        public ScoredSection Scored = scored;
        public SpecQuery Query = query;
        public double Score = score;
        public int Position = position;
    }

    private readonly record struct ScoredSection(IndexedFile File, IndexedSection Section, double Score, int Matched);

    private sealed class ScoredComparer : IComparer<ScoredSection>
    {
        public static readonly ScoredComparer Instance = new();

        public int Compare(ScoredSection x, ScoredSection y)
        {
            var byScore = y.Score.CompareTo(x.Score);
            if (byScore != 0)
            {
                return byScore;
            }

            var byPath = string.CompareOrdinal(x.File.Path, y.File.Path);
            return byPath != 0 ? byPath : x.Section.Text.Line.CompareTo(y.Section.Text.Line);
        }
    }

    private sealed class SpecPostings(int[] ids, int[] counts, int length)
    {
        public static readonly SpecPostings Empty = new([], [], 0);

        public int[] Ids { get; } = ids;

        public int[] Counts { get; } = counts;

        public int Length { get; } = length;

        public int CountOf(int termId)
        {
            var low = 0;
            var high = Ids.Length - 1;
            while (low <= high)
            {
                var mid = (low + high) >> 1;
                var at = Ids[mid];
                if (at == termId)
                {
                    return Counts[mid];
                }

                if (at < termId)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            return 0;
        }
    }

    private readonly record struct SpecTermOption(int Term, double Idf, double Weight);

    private readonly record struct SpecQueryTerm(bool Joined, double Weight, SpecTermOption[] Options);

    private sealed record SpecQuery(SpecQueryTerm[] Terms, int Words, double Weight, string? Phrase, HashSet<string> MatchTerms);
}
