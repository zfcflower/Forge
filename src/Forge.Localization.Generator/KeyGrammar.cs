using System.Text;

namespace Forge.Localization.Generator;

/// <summary>
/// The key grammar, member naming and plural classification the tables are built from:
/// <c>[a-z][A-Za-z0-9]*(\.[a-z0-9][A-Za-z0-9]*)*</c>, ASCII only, and the six CLDR categories as trailing segments.
/// </summary>
internal static class KeyGrammar
{
    /// <summary>The six plural categories, in the order <see cref="PluralRules"/> indexes the slot table by.</summary>
    internal static readonly string[] Categories = ["zero", "one", "two", "few", "many", "other"];

    /// <summary>The key's member name: every dot-separated segment with its first character uppercased, concatenated.</summary>
    internal static string MemberName(string key)
    {
        var sb = new StringBuilder();
        foreach (var segment in key.Split('.'))
        {
            sb.Append(char.ToUpperInvariant(segment[0]));
            if (segment.Length > 1) sb.Append(segment, 1, segment.Length - 1);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Validates the grammar and finds the plural shape: a key whose last segment is a category is a plural entry for
    /// the base key without it, and a category anywhere but at the end is an error.
    /// </summary>
    internal static KeyClassification Classify(string key)
    {
        var result = new KeyClassification();
        if (!IsLegalKey(key))
        {
            result.SyntaxError = "it does not match the grammar [a-z][A-Za-z0-9]*(\\.[a-z0-9][A-Za-z0-9]*)*";
            return result;
        }

        var segments = key.Split('.');
        for (var i = 0; i < segments.Length - 1; i++)
            if (IsCategory(segments[i]))
            {
                result.SyntaxError = $"'{segments[i]}' is a plural category outside a plural entry";
                return result;
            }

        var last = segments[segments.Length - 1];
        if (IsCategory(last))
        {
            result.IsPlural = true;
            result.Category = last;
            result.BaseKey = string.Join(".", segments, 0, segments.Length - 1);
            if (result.BaseKey.Length == 0)
                result.SyntaxError = "it is a plural category without a base key";
        }

        // A base key whose own last segment would also be a category was caught above: that segment is not the last of
        // the full key.
        return result;
    }

    /// <summary>A run of one of the six category words, which may appear only as the last segment of a key.</summary>
    internal static bool IsCategory(string segment) => Array.IndexOf(Categories, segment) >= 0;

    private static bool IsLegalKey(string key)
    {
        var first = true;
        foreach (var segment in key.Split('.'))
        {
            if (segment.Length == 0) return false;
            var head = segment[0];
            if (first ? head < 'a' || head > 'z' : !IsLowerDigit(head)) return false;
            first = false;
            for (var i = 1; i < segment.Length; i++)
                if (!IsLetterDigit(segment[i])) return false;
        }

        return true;
    }

    private static bool IsLowerDigit(char c) => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    private static bool IsLetterDigit(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}

/// <summary>What a key is: either legal (normal, or plural with its base key and category) or an error with a reason.</summary>
internal sealed class KeyClassification
{
    internal string? SyntaxError { get; set; }
    internal bool IsPlural { get; set; }
    internal string BaseKey { get; set; } = "";
    internal string Category { get; set; } = "";
}
