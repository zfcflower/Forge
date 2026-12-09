using System.Text;

namespace Forge.IO;

/// <summary>
/// One glob that may also carry brace alternation (<c>*.{cs,ts}</c>), compiled once and matched many times: the braces are
/// expanded into the patterns they stand for at compile time and a path matches when any of them does. Everything else —
/// the tokenizer, <c>**</c>, character classes, escapes, the hidden-name rule — is <see cref="GlobMatcher"/>, so a tool that
/// offers a glob cannot end up with a second dialect.
/// <para>A group with no comma (<c>{a}</c>), or one that is never closed, stays literal text: the shell expands neither, and
/// a name is allowed to contain a brace. Alternation nests.</para>
/// </summary>
public sealed class GlobSet
{
    private readonly GlobMatcher[] alternatives;

    private GlobSet(string pattern, GlobMatcher[] alternatives)
    {
        Pattern = pattern;
        this.alternatives = alternatives;
    }

    /// <summary>The pattern as it was passed to <see cref="Compile"/>.</summary>
    public string Pattern { get; }

    /// <summary>Compiles <paramref name="pattern"/>, one alternative per brace group.</summary>
    /// <param name="dotNames">Whether a name starting with <c>.</c> is matched like any other name (<see cref="GlobMatcher"/>).</param>
    /// <exception cref="ArgumentException">The pattern is empty, or an alternative names no path segment.</exception>
    public static GlobSet Compile(string pattern, bool dotNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        var sources = Expand(pattern);
        var matchers = new GlobMatcher[sources.Count];
        for (var index = 0; index < matchers.Length; index++)
        {
            matchers[index] = GlobMatcher.Compile(sources[index], dotNames);
        }

        return new GlobSet(pattern, matchers);
    }

    /// <summary>Matches the whole <paramref name="path"/> against every alternative.</summary>
    public bool IsMatch(string path)
    {
        foreach (var matcher in alternatives)
        {
            if (matcher.IsMatch(path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Matches <paramref name="path"/> against every alternative, with the git pathspec rule for each of them.</summary>
    public bool IsPathMatch(string path)
    {
        foreach (var matcher in alternatives)
        {
            if (matcher.IsPathMatch(path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The patterns <paramref name="pattern"/> stands for, in written order: one per combination of brace groups. A caller
    /// that has to split a pattern before it can compile it (path expansion starts its walk at the literal prefix, which
    /// differs per alternative) expands here first and compiles the alternatives itself.
    /// </summary>
    public static IReadOnlyList<string> Expand(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);

        var group = FindGroup(pattern);
        if (group is not { } found)
        {
            return [pattern];
        }

        var head = pattern[..found.Open];
        var tail = pattern[(found.Close + 1)..];
        var result = new List<string>();
        var start = found.Open + 1;
        foreach (var stop in found.Commas.Append(found.Close))
        {
            foreach (var item in Expand(pattern[start..stop]))
            {
                result.AddRange(Expand(new StringBuilder(head).Append(item).Append(tail).ToString()));
            }

            start = stop + 1;
        }

        return result;
    }

    /// <inheritdoc />
    public override string ToString() => Pattern;

    /// <summary>
    /// The first expandable group: the opening brace, the brace that closes it, and the commas directly inside it. A brace
    /// quoted with a backslash is a character, not a group, and a group needs at least one comma to be an alternative.
    /// </summary>
    private static (int Open, int Close, List<int> Commas)? FindGroup(string pattern)
    {
        var open = -1;
        var depth = 0;
        var close = -1;
        var commas = new List<int>();
        for (var index = 0; index < pattern.Length; index++)
        {
            switch (pattern[index])
            {
                case '\\' when index + 1 < pattern.Length:
                    index++;
                    break;
                case '{':
                    if (depth == 0)
                    {
                        open = index;
                        commas.Clear();
                    }

                    depth++;
                    break;
                case '}' when depth > 0:
                    depth--;
                    if (depth == 0)
                    {
                        close = index;
                    }

                    break;
                case ',' when depth == 1:
                    commas.Add(index);
                    break;
            }

            if (close >= 0)
            {
                break;
            }
        }

        return close > open && open >= 0 && commas.Count > 0 ? (open, close, commas) : null;
    }
}
