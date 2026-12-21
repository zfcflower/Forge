using System.Globalization;

namespace Forge.Workspace;

/// <summary>One problem met while parsing a unified diff; the affected file is still reported when possible.</summary>
public sealed record DiffParseIssue(string Message, string? Path = null);

/// <summary>Parsed files plus the problems met while parsing them.</summary>
public sealed record DiffParseResult(IReadOnlyList<FileDiff> Files, IReadOnlyList<DiffParseIssue> Issues)
{
    public bool IsClean => Issues.Count == 0;
}

/// <summary>
/// Parses <c>git diff</c> unified output into files, hunks and numbered lines. Handles rename/copy headers,
/// mode-only changes, quoted paths, binary markers, CRLF line endings and "no newline at end of file" markers.
/// Hunk bodies are checked against the counts in their header, and a header path that cannot be split
/// unambiguously is reported instead of guessed.
/// </summary>
public static class UnifiedDiffParser
{
    private const string DiffHeader = "diff --git ";
    private const string NewSidePrefix = " b/";

    public static IReadOnlyList<FileDiff> Parse(string unifiedDiff)
    {
        ArgumentNullException.ThrowIfNull(unifiedDiff);
        var state = new ParserState(issues: null);
        ConsumeAllLines(unifiedDiff.AsSpan(), ref state);
        return state.Finish();
    }

    public static IReadOnlyList<FileDiff> Parse(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var state = new ParserState(issues: null);
        while (reader.ReadLine() is { } line)
        {
            state.Consume(line.AsSpan());
        }

        return state.Finish();
    }

    public static async Task<IReadOnlyList<FileDiff>> ParseAsync(TextReader reader, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        // Stream line-by-line rather than ReadToEndAsync to avoid materializing multi-megabyte diffs on the LOH.
        var state = new ParserState(issues: null);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            state.Consume(line.AsSpan());
        }

        return state.Finish();
    }

    public static DiffParseResult ParseDetailed(string unifiedDiff)
    {
        ArgumentNullException.ThrowIfNull(unifiedDiff);
        var issues = new List<DiffParseIssue>();
        var state = new ParserState(issues);
        ConsumeAllLines(unifiedDiff.AsSpan(), ref state);
        return new DiffParseResult(state.Finish(), issues);
    }

    public static DiffParseResult ParseDetailed(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var issues = new List<DiffParseIssue>();
        var state = new ParserState(issues);
        while (reader.ReadLine() is { } line)
        {
            state.Consume(line.AsSpan());
        }

        return new DiffParseResult(state.Finish(), issues);
    }

    public static IEnumerable<string> SplitLines(string text) => TextLines.Split(text);

    /// <summary>
    /// Walks <paramref name="text"/> line by line as <see cref="ReadOnlySpan{T}"/> slices (matching
    /// <see cref="TextLines.Split"/>: split on <c>\n</c>, drop trailing <c>\r</c>, no trailing empty line) so headers
    /// and metadata never allocate intermediate line strings and hunk lines materialize once.
    /// </summary>
    private static void ConsumeAllLines(ReadOnlySpan<char> text, ref ParserState state)
    {
        var start = 0;
        while (start < text.Length)
        {
            var remaining = text[start..];
            var nl = remaining.IndexOf('\n');
            ReadOnlySpan<char> line;
            if (nl < 0)
            {
                line = remaining;
                start = text.Length;
            }
            else
            {
                line = remaining[..nl];
                start += nl + 1;
            }

            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            state.Consume(line);
        }
    }

    private struct ParserState(List<DiffParseIssue>? issues)
    {
        private readonly List<FileDiff> files = [];
        private Section? section;

        public void Consume(ReadOnlySpan<char> line)
        {
            if (line.StartsWith(DiffHeader, StringComparison.Ordinal))
            {
                if (section is not null)
                {
                    files.Add(section.Build());
                }

                section = new Section(issues);
                section.ReadHeaderPaths(line);
                return;
            }

            if (section is null || section.Skip)
            {
                return;
            }

            if (line.IsEmpty)
            {
                section.FinishHunk();
                return;
            }

            if (section.Hunk is not null)
            {
                if (section.TryReadHunkLine(line))
                {
                    return;
                }

                section.FinishHunk();
            }

            switch (line[0])
            {
                case '@':
                    section.ReadHunkHeader(line);
                    break;
                case '-':
                    section.ReadMinusLine(line);
                    break;
                case '+':
                    if (line.StartsWith("+++ ", StringComparison.Ordinal))
                    {
                        section.ReadPlusLine(line);
                    }

                    break;
                case '\\':
                    break;
                default:
                    section.ReadMetaLine(line);
                    break;
            }
        }

        public List<FileDiff> Finish()
        {
            if (section is not null)
            {
                files.Add(section.Build());
                section = null;
            }

            return files;
        }
    }

    private static string? ParsePath(ReadOnlySpan<char> value, ReadOnlySpan<char> prefix, string? existing)
    {
        var tab = value.IndexOf('\t');
        if (tab >= 0)
        {
            value = value[..tab];
        }

        if (value.IsEmpty)
        {
            return null;
        }

        if (value.Length >= 2 && value[0] == '"')
        {
            var unquoted = GitQuoting.Unquote(value.ToString());
            if (unquoted == "/dev/null")
            {
                return null;
            }

            if (!prefix.IsEmpty && unquoted.AsSpan().StartsWith(prefix, StringComparison.Ordinal) && unquoted.Length > prefix.Length)
            {
                return unquoted[prefix.Length..];
            }

            return unquoted;
        }

        if (value.SequenceEqual("/dev/null"))
        {
            return null;
        }

        if (!prefix.IsEmpty && value.StartsWith(prefix, StringComparison.Ordinal) && value.Length > prefix.Length)
        {
            value = value[prefix.Length..];
        }

        return existing is not null && value.SequenceEqual(existing.AsSpan()) ? existing : value.ToString();
    }

    private static bool TryParseRange(ReadOnlySpan<char> token, out int start, out int count)
    {
        start = 0;
        count = 1;
        if (token.Length < 2 || token[0] is not ('-' or '+'))
        {
            return false;
        }

        var body = token[1..];
        var comma = body.IndexOf(',');
        var startSpan = comma < 0 ? body : body[..comma];
        if (!int.TryParse(startSpan, NumberStyles.None, CultureInfo.InvariantCulture, out start))
        {
            return false;
        }

        if (comma >= 0 && !int.TryParse(body[(comma + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out count))
        {
            return false;
        }

        return IsSaneRange(start, count);
    }

    /// <summary>
    /// Ranges must be non-negative and leave room for one more line number, so numbering a hunk can never
    /// overflow a 32-bit line counter.
    /// </summary>
    private static bool IsSaneRange(int start, int count) =>
        start >= 0 && count >= 0 && start <= int.MaxValue - count - 1;

    private sealed class Section(List<DiffParseIssue>? issues)
    {
        public string? OldPath;
        public string? NewPath;
        public string? OldMode;
        public string? NewMode;
        public int? Similarity;
        public bool IsNew;
        public bool IsDeleted;
        public bool IsRename;
        public bool IsCopy;
        public bool IsBinary;
        public bool Skip;
        public HunkBuilder? Hunk;
        public readonly List<DiffHunk> Hunks = [];

        private bool hasExplicitPaths;
        private bool headerPathsAmbiguous;

        private string PathForIssues => NewPath ?? OldPath ?? string.Empty;

        public void ReadHeaderPaths(ReadOnlySpan<char> line)
        {
            var (oldPath, newPath, ambiguous) = SplitHeaderPaths(line);
            OldPath = oldPath;
            NewPath = newPath;
            headerPathsAmbiguous = ambiguous;
        }

        public void ReadMetaLine(ReadOnlySpan<char> line)
        {
            if (line.StartsWith("old mode ", StringComparison.Ordinal))
            {
                OldMode = line["old mode ".Length..].Trim().ToString();
            }
            else if (line.StartsWith("new mode ", StringComparison.Ordinal))
            {
                NewMode = line["new mode ".Length..].Trim().ToString();
            }
            else if (line.StartsWith("new file mode ", StringComparison.Ordinal))
            {
                IsNew = true;
                NewMode = line["new file mode ".Length..].Trim().ToString();
            }
            else if (line.StartsWith("deleted file mode ", StringComparison.Ordinal))
            {
                IsDeleted = true;
                OldMode = line["deleted file mode ".Length..].Trim().ToString();
            }
            else if (line.StartsWith("similarity index ", StringComparison.Ordinal) || line.StartsWith("dissimilarity index ", StringComparison.Ordinal))
            {
                var percentIndex = line.IndexOf('%');
                var startIndex = percentIndex > 0 ? line[..percentIndex].LastIndexOf(' ') + 1 : -1;
                if (startIndex > 0 && percentIndex > startIndex
                    && int.TryParse(line.Slice(startIndex, percentIndex - startIndex), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent))
                {
                    Similarity = percent;
                }
            }
            else if (line.StartsWith("rename from ", StringComparison.Ordinal))
            {
                IsRename = true;
                OldPath = UnquoteSpan(line["rename from ".Length..]);
                hasExplicitPaths = true;
            }
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
            {
                IsRename = true;
                NewPath = UnquoteSpan(line["rename to ".Length..]);
                hasExplicitPaths = true;
            }
            else if (line.StartsWith("copy from ", StringComparison.Ordinal))
            {
                IsCopy = true;
                OldPath = UnquoteSpan(line["copy from ".Length..]);
                hasExplicitPaths = true;
            }
            else if (line.StartsWith("copy to ", StringComparison.Ordinal))
            {
                IsCopy = true;
                NewPath = UnquoteSpan(line["copy to ".Length..]);
                hasExplicitPaths = true;
            }
            else if (line.StartsWith("Binary files ", StringComparison.Ordinal) || line.SequenceEqual("GIT binary patch"))
            {
                IsBinary = true;
            }
            else if (line.StartsWith("diff --cc ", StringComparison.Ordinal) || line.StartsWith("diff --combined ", StringComparison.Ordinal))
            {
                Skip = true;
            }
            else if (line.StartsWith("Submodule ", StringComparison.Ordinal))
            {
                IsBinary = true;
            }
        }

        public void ReadMinusLine(ReadOnlySpan<char> line)
        {
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (!hasExplicitPaths)
                {
                    OldPath = ParsePath(line[4..], "a/", OldPath);
                }

                return;
            }

            ReadMetaLine(line);
        }

        public void ReadPlusLine(ReadOnlySpan<char> line)
        {
            if (!hasExplicitPaths)
            {
                NewPath = ParsePath(line[4..], "b/", NewPath);
            }
        }

        public void ReadHunkHeader(ReadOnlySpan<char> line)
        {
            if (line.StartsWith("@@@", StringComparison.Ordinal))
            {
                Skip = true;
                return;
            }

            var closingOffset = line.Length > 2 ? line[2..].IndexOf("@@", StringComparison.Ordinal) : -1;
            if (closingOffset < 0)
            {
                issues?.Add(new DiffParseIssue($"Hunk header '{line.ToString()}' has no closing marker; the hunk was dropped.", PathForIssues));
                return;
            }

            var headerRange = line.Slice(2, closingOffset);
            if (!TryReadNextSpaceToken(ref headerRange, out var firstToken)
                || !TryReadNextSpaceToken(ref headerRange, out var secondToken)
                || !TryParseRange(firstToken, out var oldStart, out var oldCount)
                || !TryParseRange(secondToken, out var newStart, out var newCount))
            {
                issues?.Add(new DiffParseIssue($"Hunk header '{line.ToString()}' has an invalid line range; the hunk was dropped.", PathForIssues));
                return;
            }

            Hunk = new HunkBuilder(oldStart, oldCount, newStart, newCount);
        }

        private static bool TryReadNextSpaceToken(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> token)
        {
            remaining = remaining.TrimStart(' ');
            if (remaining.IsEmpty)
            {
                token = default;
                return false;
            }

            var space = remaining.IndexOf(' ');
            if (space < 0)
            {
                token = remaining;
                remaining = default;
            }
            else
            {
                token = remaining[..space];
                remaining = remaining[(space + 1)..];
            }

            return true;
        }

        public void FinishHunk()
        {
            if (Hunk is null)
            {
                return;
            }

            var hunk = Hunk.Build();
            Hunk = null;
            Hunks.Add(hunk);
            if (hunk.IsCorrupt)
            {
                issues?.Add(new DiffParseIssue(
                    $"Hunk '{hunk.Header}' of '{PathForIssues}' does not match its declared line counts; its contents are marked corrupt.",
                    PathForIssues));
            }
        }

        public bool TryReadHunkLine(ReadOnlySpan<char> line)
        {
            if (Hunk is null)
            {
                return false;
            }

            switch (line[0])
            {
                case ' ':
                    Hunk.AddContext(line[1..].ToString());
                    return true;
                case '+':
                    Hunk.AddAdded(line[1..].ToString());
                    return true;
                case '-':
                    Hunk.AddRemoved(line[1..].ToString());
                    return true;
                case '\\':
                    Hunk.MarkNoNewLineAtEnd();
                    return true;
                default:
                    return false;
            }
        }

        public FileDiff Build()
        {
            FinishHunk();
            if (headerPathsAmbiguous && !hasExplicitPaths && (OldPath is null || NewPath is null))
            {
                issues?.Add(new DiffParseIssue(
                    $"A {DiffHeader.TrimEnd()} header could not be split into two paths unambiguously; the file is reported without a path.",
                    OldPath ?? NewPath));
            }

            var status = IsNew
                ? FileDiffStatus.Added
                : IsDeleted
                    ? FileDiffStatus.Deleted
                    : IsCopy
                        ? FileDiffStatus.Copied
                        : IsRename
                            ? FileDiffStatus.Renamed
                            : FileDiffStatus.Modified;

            var oldPath = status == FileDiffStatus.Added ? null : OldPath;
            var newPath = status == FileDiffStatus.Deleted ? null : NewPath;

            return new FileDiff(oldPath, newPath, status, IsBinary, Hunks)
            {
                OldMode = OldMode,
                NewMode = NewMode,
                Similarity = Similarity,
            };
        }

        /// <summary>
        /// Splits the two paths of a <c>diff --git a/&lt;p&gt; b/&lt;p&gt;</c> header. Git does not quote spaces, so
        /// the first <c> b/</c> is not necessarily the separator: for a same-path header the halves are identical,
        /// which resolves a path that itself contains <c> b/</c>. When several different splits are possible the
        /// header is reported as ambiguous instead of guessing; the <c>---</c>/<c>+++</c>, rename and copy lines
        /// then supply the real paths.
        /// </summary>
        private static (string? Old, string? New, bool Ambiguous) SplitHeaderPaths(ReadOnlySpan<char> line)
        {
            var rest = line.Length > DiffHeader.Length ? line[DiffHeader.Length..] : ReadOnlySpan<char>.Empty;
            if (rest.IsEmpty)
            {
                return (null, null, false);
            }

            if (rest[0] == '"')
            {
                var consumed = 0;
                var first = ReadQuoted(rest, ref consumed);
                while (consumed < rest.Length && rest[consumed] == ' ')
                {
                    consumed++;
                }

                var second = ReadQuoted(rest, ref consumed);
                return (StripPrefix(first, "a/"), StripPrefix(second, "b/"), false);
            }

            if (!rest.StartsWith("a/", StringComparison.Ordinal))
            {
                return (null, null, true);
            }

            var singleOld = ReadOnlySpan<char>.Empty;
            var singleNew = ReadOnlySpan<char>.Empty;
            var splits = 0;
            var searchOffset = 0;
            while (searchOffset < rest.Length)
            {
                var rel = rest[searchOffset..].IndexOf(NewSidePrefix, StringComparison.Ordinal);
                if (rel < 0)
                {
                    break;
                }

                var search = searchOffset + rel;
                if (search > 0)
                {
                    var candidateOld = rest["a/".Length..search];
                    var candidateNew = rest[(search + NewSidePrefix.Length)..];
                    if (candidateOld.Length == candidateNew.Length
                        && candidateOld.SequenceEqual(candidateNew))
                    {
                        var shared = candidateOld.ToString();
                        return (shared, shared, false);
                    }

                    splits++;
                    singleOld = candidateOld;
                    singleNew = candidateNew;
                }

                searchOffset = search + 1;
            }

            return splits == 1 ? (singleOld.ToString(), singleNew.ToString(), false) : (null, null, true);
        }

        private static string ReadQuoted(ReadOnlySpan<char> text, ref int consumed)
        {
            var start = consumed;
            var inQuotes = false;
            while (consumed < text.Length)
            {
                var ch = text[consumed];
                if (ch == '\\' && inQuotes)
                {
                    consumed += 2;
                    continue;
                }

                if (ch == '"')
                {
                    inQuotes = !inQuotes;
                    consumed++;
                    if (!inQuotes)
                    {
                        break;
                    }

                    continue;
                }

                if (ch == ' ' && !inQuotes)
                {
                    break;
                }

                consumed++;
            }

            var raw = text[start..Math.Min(consumed, text.Length)];
            return UnquoteSpan(raw);
        }

        private static string UnquoteSpan(ReadOnlySpan<char> raw) =>
            raw.Length >= 2 && raw[0] == '"' ? GitQuoting.Unquote(raw.ToString()) : raw.ToString();

        private static string StripPrefix(string path, string prefix) =>
            path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length ? path[prefix.Length..] : path;
    }

    private sealed class HunkBuilder(int oldStart, int oldCount, int newStart, int newCount)
    {
        // Pre-size from the hunk header's declared line counts (clamped against malformed headers) to avoid list resizes.
        private readonly List<DiffLine> lines = new(Math.Min(Math.Max(oldCount, newCount) + 4, 4096));

        public int OldStart { get; } = oldStart;

        public int OldCount { get; } = oldCount;

        public int NewStart { get; } = newStart;

        public int NewCount { get; } = newCount;

        private int oldLine = oldStart;
        private int newLine = newStart;
        private int oldLineCount;
        private int newLineCount;

        public void AddContext(string text)
        {
            lines.Add(new DiffLine(DiffLineKind.Context, oldLine++, newLine++, text));
            oldLineCount++;
            newLineCount++;
        }

        public void AddAdded(string text)
        {
            lines.Add(new DiffLine(DiffLineKind.Added, 0, newLine++, text));
            newLineCount++;
        }

        public void AddRemoved(string text)
        {
            lines.Add(new DiffLine(DiffLineKind.Removed, oldLine++, 0, text));
            oldLineCount++;
        }

        public void MarkNoNewLineAtEnd()
        {
            if (lines.Count > 0)
            {
                lines[^1] = lines[^1] with { NoNewLineAtEnd = true };
            }
        }

        public DiffHunk Build() =>
            new(OldStart, OldCount, NewStart, NewCount, lines)
            {
                IsCorrupt = oldLineCount != OldCount || newLineCount != NewCount,
            };
    }
}
