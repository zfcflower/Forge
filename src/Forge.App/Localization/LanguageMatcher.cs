namespace Forge.App.Localization;

/// <summary>
/// Resolves a BCP-47 language tag — the platform's answer, a locale variable, a stored preference — to the one shipped
/// language it means, or <see langword="null"/> when none is close enough. Pure: no I/O, no culture lookup, every
/// comparison <see cref="StringComparison.OrdinalIgnoreCase"/>.
/// <para>The steps, in order: normalize (trim, drop a POSIX <c>.encoding</c> or <c>@modifier</c> suffix, turn
/// <c>_</c> into <c>-</c>), then an exact tag, then the Chinese script/region rule, then the same-primary-subtag
/// fallback. An empty, <c>C</c> or <c>POSIX</c> value means "a value was given but it matches nothing" and answers
/// <see langword="null"/> rather than falling through to a generic answer.</para>
/// </summary>
internal static class LanguageMatcher
{
    /// <summary>The shipped language <paramref name="candidate"/> means, or <see langword="null"/> when none is close enough.</summary>
    /// <param name="candidate">A BCP-47 tag, possibly decorated POSIX-style (<c>zh_CN.UTF-8</c>, <c>en_US@euro</c>); may be null or blank.</param>
    /// <param name="shipped">The languages this build carries, in preference order; may be empty.</param>
    public static string? Match(string? candidate, IReadOnlyList<LanguageInfo> shipped)
    {
        // 1. Normalize. An empty result, C and POSIX say nothing about the user's choice and must not fall through.
        var value = Normalize(candidate);
        if (value is null)
        {
            return null;
        }

        // 2. Exact tag: "zh-Hans", "EN" — whatever the picker stored or the platform reported, spelled as shipped.
        foreach (var language in shipped)
        {
            if (string.Equals(language.Tag, value, StringComparison.OrdinalIgnoreCase))
            {
                return language.Tag;
            }
        }

        // 3. Chinese: the script decides, then the region. Hant, or a Traditional-writing region, means zh-Hant;
        //    everything else means zh-Hans. Both only when shipped — otherwise the primary-subtag fallback below
        //    sends zh-TW to a lone zh-Hans, the same answer today's detector gives.
        if (PrimarySubtagIs(value, "zh"))
        {
            var preferred = WritesTraditional(value) ? "zh-Hant" : "zh-Hans";
            foreach (var language in shipped)
            {
                if (string.Equals(language.Tag, preferred, StringComparison.OrdinalIgnoreCase))
                {
                    return language.Tag;
                }
            }
        }

        // 4. Same primary subtag, first hit in the order the languages were given: en-US and en-GB both mean "the en".
        var primaryEnd = value.IndexOf('-');
        var primaryLength = primaryEnd < 0 ? value.Length : primaryEnd;
        foreach (var language in shipped)
        {
            if (PrimarySubtagHasLength(language.Tag, primaryLength) &&
                string.Compare(language.Tag, 0, value, 0, primaryLength, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return language.Tag;
            }
        }

        // 5. Nothing this build ships is close enough.
        return null;
    }

    /// <summary>
    /// The candidate trimmed and undecorated, or <see langword="null"/> when nothing of it is left. Only the POSIX
    /// furniture is removed (<c>.UTF-8</c>, <c>@euro</c>); the subtags themselves are kept as given, case and all.
    /// </summary>
    private static string? Normalize(string? candidate)
    {
        var value = candidate?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var cut = value.Length;
        var encoding = value.IndexOf('.');
        if (encoding >= 0 && encoding < cut)
        {
            cut = encoding;
        }

        var modifier = value.IndexOf('@');
        if (modifier >= 0 && modifier < cut)
        {
            cut = modifier;
        }

        if (cut < value.Length)
        {
            value = value.Substring(0, cut);
        }

        value = value.Replace('_', '-');
        if (value.Length == 0 ||
            string.Equals(value, "C", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "POSIX", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value;
    }

    /// <summary>True when <paramref name="value"/>'s first subtag is <paramref name="primary"/>, case-insensitive.</summary>
    private static bool PrimarySubtagIs(string value, string primary) =>
        value.Length >= primary.Length &&
        string.Compare(value, 0, primary, 0, primary.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
        (value.Length == primary.Length || value[primary.Length] == '-');

    /// <summary>
    /// True when a <c>zh</c> value writes Traditional: a script subtag <c>Hant</c> (<c>zh-Hant</c>,
    /// <c>zh-Hant-TW</c>), or a region subtag <c>TW</c>, <c>HK</c> or <c>MO</c> (<c>zh-TW</c>). A two-letter subtag
    /// is a region, a three-digit one is a region, anything else counts as a script.
    /// </summary>
    private static bool WritesTraditional(string value)
    {
        for (var start = value.IndexOf('-') + 1; start > 0 && start < value.Length;)
        {
            var end = value.IndexOf('-', start);
            if (end < 0)
            {
                end = value.Length;
            }

            var length = end - start;
            if (IsRegion(value, start, length))
            {
                if (SubtagIs(value, start, length, "TW") || SubtagIs(value, start, length, "HK") || SubtagIs(value, start, length, "MO"))
                {
                    return true;
                }
            }
            else if (SubtagIs(value, start, length, "Hant"))
            {
                return true;
            }

            start = end + 1;
        }

        return false;
    }

    /// <summary>A two-letter subtag, or a three-digit one: <c>TW</c> and <c>Sgp</c> are regions, <c>Hans</c> is not.</summary>
    private static bool IsRegion(string value, int start, int length) =>
        length == 2 || (length == 3 && char.IsDigit(value, start));

    /// <summary>True when the subtag of <paramref name="value"/> at <paramref name="start"/> equals <paramref name="subtag"/>, case-insensitive.</summary>
    private static bool SubtagIs(string value, int start, int length, string subtag) =>
        length == subtag.Length &&
        string.Compare(value, start, subtag, 0, length, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>True when <paramref name="tag"/>'s primary subtag is exactly <paramref name="primaryLength"/> characters long.</summary>
    private static bool PrimarySubtagHasLength(string tag, int primaryLength)
    {
        var end = tag.IndexOf('-');
        return (end < 0 ? tag.Length : end) == primaryLength;
    }
}
