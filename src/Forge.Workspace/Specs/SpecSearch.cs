using System.Globalization;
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

    private const string Word = @"[\p{L}\p{N}][\p{L}\p{M}\p{N}]*";
    private const string CamelBoundary = @"(?<=[\p{Ll}\p{N}])(?=\p{Lu})|(?<=\p{Lu})(?=\p{Lu}\p{Ll})";

    private static readonly Regex Chunk = new($"{Word}(?:[_-]{Word})*", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Separator = new("[_-]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Camel = new(@"[\p{Ll}\p{N}]\p{Lu}|\p{Lu}\p{Lu}\p{Ll}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CamelSplit = new(CamelBoundary, RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NonWord = new(@"[^\p{L}\p{M}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AsciiWord = new("^[a-z]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "any", "are", "as", "at", "be", "been", "being", "both", "but", "by", "can", "could", "did",
        "do", "does", "each", "for", "from", "had", "has", "have", "he", "her", "his", "how", "if", "in", "into", "is",
        "it", "its", "me", "my", "no", "nor", "not", "of", "on", "onto", "or", "our", "she", "so", "such", "than", "that",
        "the", "their", "them", "then", "there", "these", "they", "this", "those", "to", "too", "us", "very", "was", "we",
        "were", "what", "when", "where", "which", "while", "who", "whom", "why", "will", "with", "would", "you", "your",
    };

    public static IReadOnlyList<SpecToken> Tokenize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var tokens = new List<SpecToken>();
        foreach (Match match in Chunk.Matches(text))
        {
            var chunk = match.Value;
            var at = match.Index;
            var pieces = new List<(string Text, int Start)>();
            var offset = at;
            foreach (var part in Separator.Split(chunk))
            {
                if (Camel.IsMatch(part))
                {
                    var inner = offset;
                    foreach (var piece in CamelSplit.Split(part))
                    {
                        pieces.Add((piece, inner));
                        inner += piece.Length;
                    }
                }
                else
                {
                    pieces.Add((part, offset));
                }

                offset += part.Length + 1;
            }

            if (pieces.Count > 1)
            {
                Push(string.Concat(pieces.Select(static piece => Fold(piece.Text))), at, at + chunk.Length, joined: true);
            }

            foreach (var piece in pieces)
            {
                Push(Fold(piece.Text), piece.Start, piece.Start + piece.Text.Length, joined: false);
            }
        }

        return tokens;

        void Push(string surface, int start, int end, bool joined)
        {
            if (surface.Length < MinTokenLength || Stopwords.Contains(surface))
            {
                return;
            }

            tokens.Add(new SpecToken(Stem(surface), surface, start, end, joined));
        }
    }

    /// <summary>The text lowercased, diacritics stripped and every non-word run collapsed to one space, trimmed.</summary>
    public static string Flatten(string text) => NonWord.Replace(Fold(text), " ").Trim();

    public static string Fold(string text)
    {
        var lower = text.ToLowerInvariant();
        var ascii = true;
        foreach (var ch in lower)
        {
            if (ch >= '\u0080')
            {
                ascii = false;
                break;
            }
        }

        if (ascii)
        {
            return lower;
        }

        var decomposed = lower.Normalize(NormalizationForm.FormD);
        var stripped = new System.Text.StringBuilder(decomposed.Length);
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
        if (word.Length < 3 || !AsciiWord.IsMatch(word))
        {
            return word;
        }

        var w = word;
        if (w.EndsWith("sses", StringComparison.Ordinal) || w.EndsWith("ies", StringComparison.Ordinal))
        {
            w = w[..^2];
        }
        else if (w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal)
                 && !w.EndsWith("us", StringComparison.Ordinal) && !w.EndsWith("is", StringComparison.Ordinal))
        {
            w = w[..^1];
        }

        var suffixed = false;
        if (w.EndsWith("eed", StringComparison.Ordinal))
        {
            if (Measure(w[..^3]) > 0)
            {
                w = w[..^1];
            }
        }
        else if (w.EndsWith("ed", StringComparison.Ordinal) && HasVowel(w[..^2]))
        {
            w = w[..^2];
            suffixed = true;
        }
        else if (w.EndsWith("ing", StringComparison.Ordinal) && HasVowel(w[..^3]))
        {
            w = w[..^3];
            suffixed = true;
        }

        if (suffixed)
        {
            if (w.EndsWith("at", StringComparison.Ordinal) || w.EndsWith("bl", StringComparison.Ordinal)
                || w.EndsWith("iz", StringComparison.Ordinal))
            {
                w += "e";
            }
            else if (EndsDoubleConsonant(w) && !(w.EndsWith('l') || w.EndsWith('s') || w.EndsWith('z')))
            {
                w = w[..^1];
            }
            else if (Measure(w) == 1 && EndsCvc(w))
            {
                w += "e";
            }
        }

        if (w.Length > 2 && w.EndsWith('y') && !"aeiouy".Contains(w[^2]))
        {
            w = string.Concat(w.AsSpan(0, w.Length - 1), "i");
        }

        if (w.Length >= 6 && w.EndsWith("li", StringComparison.Ordinal) && "cdeghkmnrt".Contains(w[^3]))
        {
            w = w[..^2];
        }

        if (w.EndsWith('e'))
        {
            var b = w[..^1];
            var m = Measure(b);
            if (m > 1 || (m == 1 && !EndsCvc(b)))
            {
                w = b;
            }
        }

        if (w.EndsWith("ll", StringComparison.Ordinal) && Measure(w) > 1)
        {
            w = w[..^1];
        }

        return w;
    }

    private static bool IsConsonant(string word, int at)
    {
        var ch = word[at];
        if (ch is 'a' or 'e' or 'i' or 'o' or 'u')
        {
            return false;
        }

        return ch != 'y' || (at != 0 && IsConsonant(word, at - 1));
    }

    private static int Measure(string stem)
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

    private static bool HasVowel(string stem)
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

    private static bool EndsDoubleConsonant(string word)
    {
        var last = word.Length - 1;
        return last > 0 && word[last] == word[last - 1] && IsConsonant(word, last);
    }

    private static bool EndsCvc(string word)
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
        var lines = TextLines.Split(body).ToArray();
        var headings = new List<(int Level, string Title, int Line)>();
        foreach (var (index, text) in SpecSections.ProseLines(lines))
        {
            var trimmed = text.TrimStart();
            var level = trimmed.Length - trimmed.TrimStart('#').Length;
            if (level >= 2 && level <= 6 && trimmed.Length > level && trimmed[level] == ' ')
            {
                headings.Add((level, trimmed[level..].Trim().TrimEnd('#').TrimEnd(), index));
            }
        }

        var sections = new List<SpecTextSection>();
        var trail = new List<(int Level, string Title)>();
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
            Push([.. trail.Select(static entry => entry.Title)], heading.Line, heading.Line + 1, end, bodyStartLine);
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

            var body = lines[bodyFrom..end];
            if (preamble && body.All(static line => line.Trim().Length == 0))
            {
                return;
            }

            sections.Add(new SpecTextSection(
                trailTitles,
                bodyStartLine + (preamble ? 0 : headingLine),
                bodyStartLine + end - 1,
                body,
                bodyStartLine + bodyFrom));
        }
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
internal sealed class SpecSearchIndex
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
    private static readonly Regex FenceLine = new(@"^ {0,3}(`{3,}|~{3,})", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ListMarker = new(@"^\s*(?:[-*+]|\d+[.)])\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex QuoteMarker = new(@"^\s*>\s?", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex InlineLink = new(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WikiLink = new(@"\[\[([^\]]+)\]\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Backticks = new("`+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Emphasis = new(@"\*\*|__", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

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
        var indexed = new List<IndexedFile>(sources.Count);
        foreach (var source in sources)
        {
            indexed.Add(IndexFile(source));
        }

        files = [.. indexed.OrderBy(static file => file.Path, StringComparer.Ordinal)];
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

        sorted = [.. Enumerable.Range(0, df.Length).Where(index => df[index] > 0).OrderBy(index => terms[index], StringComparer.Ordinal)];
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
        var texts = query.Texts.Select(static text => text.Trim())
            .Where(static text => text.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var parsed = texts.Select(ParseQuery).ToArray();
        var fused = new Dictionary<IndexedSection, Fused>();
        foreach (var phrasing in parsed)
        {
            var ranked = Rank(phrasing, query.Filter);
            for (var position = 0; position < ranked.Count; position++)
            {
                var scored = ranked[position];
                var share = parsed.Length == 1 ? scored.Score : 1.0 / (RrfK + position + 1);
                if (!fused.TryGetValue(scored.Section, out var known))
                {
                    fused[scored.Section] = new Fused(scored, phrasing, share, position);
                    continue;
                }

                known.Score += share;
                if (position < known.Position)
                {
                    known.Position = position;
                    known.Scored = scored;
                    known.Query = phrasing;
                }
            }
        }

        var ordered = fused.Values
            .OrderByDescending(static entry => entry.Score)
            .ThenBy(static entry => entry.Scored, ScoredComparer.Instance)
            .ToArray();
        var hits = ordered.Take(query.Limit).Select(static entry => HitOf(entry.Scored, entry.Query)).ToArray();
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

    private IndexedFile IndexFile(SpecSearchSource source)
    {
        var title = source.Title;
        var (titleTerms, titleLength) = Field($"{title} {source.Id}");
        var sections = new List<IndexedSection>();
        foreach (var section in SpecTextSections.Split(source.Body, source.BodyStartLine))
        {
            var heading = string.Join(' ', section.Trail);
            var body = string.Join('\n', section.BodyLines);
            var (headingTerms, headingLength) = Field(heading);
            var (bodyTerms, bodyLength) = Field(body);
            if (headingLength + bodyLength == 0)
            {
                continue;
            }

            sections.Add(new IndexedSection(
                section,
                headingTerms,
                bodyTerms,
                $" {SpecTokenizer.Flatten($"{heading} {body}")}"));
        }

        return new IndexedFile(
            source.Path,
            source.Id,
            title,
            source.Type,
            source.Frontmatter,
            source.BodyStartLine,
            [.. TextLines.Split(source.Body)],
            titleTerms,
            sections);
    }

    private (SpecPostings Postings, int Length) Field(string text)
    {
        var counts = new Dictionary<int, int>();
        var tokens = SpecTokenizer.Tokenize(text);
        foreach (var token in tokens)
        {
            var id = IdOf(token.Term);
            counts[id] = counts.GetValueOrDefault(id) + 1;
        }

        var ids = counts.Keys.ToArray();
        Array.Sort(ids);
        var values = new int[ids.Length];
        for (var index = 0; index < ids.Length; index++)
        {
            values[index] = Math.Min(MaxCount, counts[ids[index]]);
        }

        return (new SpecPostings(ids, values, tokens.Count), tokens.Count);
    }

    private int IdOf(string term)
    {
        if (vocabulary.TryGetValue(term, out var id))
        {
            return id;
        }

        id = terms.Count;
        terms.Add(term);
        vocabulary[term] = id;
        return id;
    }

    private int? Known(string term) =>
        vocabulary.TryGetValue(term, out var id) && df[id] > 0 ? id : null;

    private double Idf(int documentFrequency) =>
        Math.Log(1 + ((sectionCount - documentFrequency + 0.5) / (documentFrequency + 0.5)));

    private List<SpecTermOption> Expand(string surface)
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
            var options = known is { } id
                ? [new SpecTermOption(id, Idf(df[id]), 1)]
                : token.Surface.Length >= PrefixMinLength ? Expand(token.Surface) : [];
            var weight = options.Count > 0 ? options.Max(static option => option.Idf) : 0;
            parsed.Add(new SpecQueryTerm(token.Joined, weight != 0 ? weight : Idf(0), options));
        }

        var words = parsed.Where(static term => !term.Joined).ToArray();
        var phrase = SpecTokenizer.Flatten(text);
        var matchTerms = new HashSet<string>(
            parsed.SelectMany(static term => term.Options.Select(option => option.Term)).Select(term => terms[term]),
            StringComparer.Ordinal);
        return new SpecQuery(
            parsed,
            words.Length,
            words.Sum(static term => term.Weight),
            phrase.Length >= PrefixMinLength ? " " + phrase : null,
            matchTerms);
    }

    private List<ScoredSection> Rank(SpecQuery query, SpecSearchFilter? filter)
    {
        var scored = new List<ScoredSection>();
        if (query.Terms.All(static term => term.Options.Count == 0))
        {
            return scored;
        }

        foreach (var file in files)
        {
            if (!Matches(file, filter))
            {
                continue;
            }

            var titleNorm = LengthNorm(file.TitleTerms.Length, averageTitle);
            foreach (var section in file.Sections)
            {
                var headingNorm = LengthNorm(section.Heading.Length, averageHeading);
                var bodyNorm = LengthNorm(section.Body.Length, averageBody);
                double score = 0;
                double covered = 0;
                var matched = 0;
                foreach (var term in query.Terms)
                {
                    double best = 0;
                    foreach (var option in term.Options)
                    {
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

    private static SpecSearchHit HitOf(ScoredSection scored, SpecQuery query)
    {
        var section = scored.Section.Text;
        var heading = string.Join(" \u203A ", section.Trail);
        var snippet = SnippetOf(scored.Section, query);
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

    private static SpecSnippet SnippetOf(IndexedSection section, SpecQuery query)
    {
        var text = section.Text;
        Candidate? best = null;
        (string Text, int Line)? fallback = null;
        for (var offset = 0; offset < text.BodyLines.Length; offset++)
        {
            var raw = text.BodyLines[offset];
            if (FenceLine.IsMatch(raw))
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
            var matches = SpecTokenizer.Tokenize(line).Where(token => query.MatchTerms.Contains(token.Term)).ToArray();
            if (matches.Length == 0)
            {
                continue;
            }

            var candidate = new Candidate(
                line,
                lineNumber,
                RangesIn(line, query.MatchTerms),
                matches.Select(static token => token.Term).Distinct(StringComparer.Ordinal).Count(),
                query.Phrase is not null && $" {SpecTokenizer.Flatten(line)}".Contains(query.Phrase, StringComparison.Ordinal));
            if (best is null || Better(candidate, best))
            {
                best = candidate;
            }
        }

        if (best is not null)
        {
            var shown = Cut(best.Text, best.Ranges);
            return new SpecSnippet(shown.Text, best.Line);
        }

        return fallback is { } plain
            ? new SpecSnippet(Cut(plain.Text, []).Text, plain.Line)
            : new SpecSnippet(string.Empty, text.Line);
    }

    private static bool Better(Candidate candidate, Candidate best)
    {
        if (candidate.Distinct != best.Distinct)
        {
            return candidate.Distinct > best.Distinct;
        }

        return candidate.Phrase != best.Phrase ? candidate.Phrase : candidate.Ranges.Length > best.Ranges.Length;
    }

    private static string DisplayLine(string line) =>
        CleanInline(ListMarker.Replace(QuoteMarker.Replace(line, string.Empty), string.Empty));

    private static string CleanInline(string text) => Spaces.Replace(
        Emphasis.Replace(
            Backticks.Replace(
                InlineLink.Replace(WikiLink.Replace(text, "$1"), "$1"),
                string.Empty),
            string.Empty),
        " ").Trim();

    private static (int Start, int End)[] RangesIn(string text, HashSet<string> matchTerms)
    {
        var ranges = SpecTokenizer.Tokenize(text)
            .Where(token => matchTerms.Contains(token.Term))
            .Select(static token => (Start: token.Start, End: token.End))
            .OrderBy(static range => range.Start)
            .ThenByDescending(static range => range.End)
            .ToArray();
        var merged = new List<(int Start, int End)>();
        foreach (var range in ranges)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End)
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }

        return [.. merged];
    }

    /// <summary>
    /// The line trimmed to the snippet window: a match near the middle when there is one, the whole line when it fits,
    /// ellipses where text was cut.
    /// </summary>
    private static (string Text, (int Start, int End)[] Ranges) Cut(string text, (int Start, int End)[] ranges)
    {
        if (text.Length <= SnippetChars)
        {
            return (text, ranges);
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
        var shifted = ranges
            .Where(range => range.End > start && range.Start < start + body.Length)
            .Select(range => (
                Start: Math.Max(range.Start, start) - start + prefix.Length,
                End: Math.Min(range.End, start + body.Length) - start + prefix.Length))
            .ToArray();
        var suffix = end < text.Length ? "\u2026" : string.Empty;
        return ($"{prefix}{body}{suffix}", shifted);
    }

    private sealed record SpecSnippet(string Text, int Line);

    private sealed record Candidate(string Text, int Line, (int Start, int End)[] Ranges, int Distinct, bool Phrase);

    private sealed class Fused(ScoredSection scored, SpecQuery query, double score, int position)
    {
        public ScoredSection Scored { get; set; } = scored;

        public SpecQuery Query { get; set; } = query;

        public double Score { get; set; } = score;

        public int Position { get; set; } = position;
    }

    private sealed class ScoredSection(IndexedFile file, IndexedSection section, double score, int matched)
    {
        public IndexedFile File { get; } = file;

        public IndexedSection Section { get; } = section;

        public double Score { get; } = score;

        public int Matched { get; } = matched;
    }

    private sealed class ScoredComparer : IComparer<ScoredSection>
    {
        public static readonly ScoredComparer Instance = new();

        public int Compare(ScoredSection? x, ScoredSection? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return 1;
            }

            if (y is null)
            {
                return -1;
            }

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

    private sealed record SpecTermOption(int Term, double Idf, double Weight);

    private sealed record SpecQueryTerm(bool Joined, double Weight, IReadOnlyList<SpecTermOption> Options);

    private sealed record SpecQuery(IReadOnlyList<SpecQueryTerm> Terms, int Words, double Weight, string? Phrase, HashSet<string> MatchTerms);

    private sealed class IndexedSection(SpecTextSection text, SpecPostings heading, SpecPostings body, string flat)
    {
        public SpecTextSection Text { get; } = text;

        public SpecPostings Heading { get; } = heading;

        public SpecPostings Body { get; } = body;

        public string Flat { get; } = flat;
    }

    private sealed class IndexedFile(
        string path,
        string id,
        string title,
        string type,
        SpecFrontmatter frontmatter,
        int bodyStartLine,
        string[] bodyLines,
        SpecPostings titleTerms,
        IReadOnlyList<IndexedSection> sections)
    {
        public string Path { get; } = path;

        public string Id { get; } = id;

        public string Title { get; } = title;

        public string Type { get; } = type;

        public SpecFrontmatter Frontmatter { get; } = frontmatter;

        public int BodyStartLine { get; } = bodyStartLine;

        public string[] BodyLines { get; } = bodyLines;

        public SpecPostings TitleTerms { get; } = titleTerms;

        public IReadOnlyList<IndexedSection> Sections { get; } = sections;
    }
}
