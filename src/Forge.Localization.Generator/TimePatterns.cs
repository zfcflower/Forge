namespace Forge.Localization.Generator;

/// <summary>
/// <see cref="global::System.DateTimeOffset"/> pattern validation for the two <c>format.time.*</c> metadata keys:
/// numeric specifiers only, because the runtime hands the pattern straight to <c>ToString</c>. <c>H h m s f F y</c>
/// are numeric at any run length; <c>M</c> and <c>d</c> are numeric at one or two and name a month or weekday beyond
/// that; quoted literals are skipped; everything else is a separator.
/// </summary>
internal static class TimePatterns
{
    /// <summary>The numeric specifiers and the longest run .NET's custom format accepts for each.</summary>
    private static readonly Dictionary<char, int> NumericSpecifiers = new()
    {
        ['H'] = 2, ['h'] = 2, ['m'] = 2, ['s'] = 2, ['f'] = 7, ['F'] = 7, ['y'] = 5,
    };

    private const string DateSpecifiers = "Md";

    /// <summary>Validates <paramref name="pattern"/>; <paramref name="reason"/> names the first illegal specifier.</summary>
    internal static bool Validate(string pattern, out string reason)
    {
        var i = 0;
        while (i < pattern.Length)
        {
            var c = pattern[i];
            if (c == '\'')
            {
                // A quoted literal; a lone quote runs to the end, the way DateTimeOffset.ToString treats it.
                i++;
                while (i < pattern.Length && pattern[i] != '\'') i++;
                if (i < pattern.Length) i++;
                continue;
            }

            if (!char.IsLetter(c))
            {
                i++;
                continue;
            }

            var run = i;
            while (run < pattern.Length && pattern[run] == c) run++;
            var specifier = pattern.Substring(i, run - i);
            if (DateSpecifiers.IndexOf(c) >= 0)
            {
                if (run - i > 2)
                {
                    reason = $"'{specifier}' names a month or a weekday, which is not a numeric specifier";
                    return false;
                }

                i = run;
                continue;
            }

            if (!NumericSpecifiers.TryGetValue(c, out var maximum))
            {
                reason = $"'{specifier}' is not a numeric time specifier";
                return false;
            }

            if (run - i > maximum)
            {
                reason = $"'{specifier}' is longer than the {maximum} characters the runtime accepts";
                return false;
            }

            i = run;
        }

        reason = "";
        return true;
    }
}
