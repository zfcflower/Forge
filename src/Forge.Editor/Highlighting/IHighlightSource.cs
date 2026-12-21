// Governed by THIRD_PARTY_NOTICES.md.

namespace Forge.Editor.Highlighting;

// The lines a highlighter reads: an immutable text snapshot, a diff view or a single string. Line text carries no line
// terminator.
public interface IHighlightSource
{
    int LineCount { get; }

    ReadOnlySpan<char> GetLine(int index);
}

// Indexes line spans inside a string without allocating per-line substrings, so callers without a document snapshot
// can highlight text directly via ReadOnlySpan<char>.
public sealed class StringHighlightSource : IHighlightSource
{
    private readonly string _text;
    private readonly LineSpan[] _lines;

    public StringHighlightSource(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _text = text;
        _lines = BuildLineSpans(text);
    }

    public int LineCount => _lines.Length;

    public ReadOnlySpan<char> GetLine(int index)
    {
        var line = _lines[index];
        return _text.AsSpan(line.Start, line.Length);
    }

    private readonly record struct LineSpan(int Start, int Length);

    private static LineSpan[] BuildLineSpans(string text)
    {
        var span = text.AsSpan();
        var lines = new List<LineSpan>(Math.Max(16, (span.Length / 48) + 1));
        var start = 0;
        while (start <= span.Length)
        {
            var index = span[start..].IndexOfAny('\r', '\n');
            if (index < 0)
            {
                break;
            }

            var at = start + index;
            lines.Add(new LineSpan(start, at - start));
            start = at + 1;
            if (span[at] == '\r' && start < span.Length && span[start] == '\n')
            {
                start++;
            }
        }

        lines.Add(new LineSpan(start, span.Length - start));
        return [.. lines];
    }

    public static string[] SplitLines(string text)
    {
        var lines = new List<string>();
        var span = text.AsSpan();
        var start = 0;
        while (start <= span.Length)
        {
            var index = span[start..].IndexOfAny('\r', '\n');
            if (index < 0)
            {
                break;
            }

            var at = start + index;
            lines.Add(text.Substring(start, at - start));
            start = at + 1;
            if (span[at] == '\r' && start < span.Length && span[start] == '\n')
            {
                start++;
            }
        }

        lines.Add(text.Substring(start));
        return [.. lines];
    }
}
