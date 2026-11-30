namespace Forge.App.Localization;

/// <summary>The CLDR plural categories, in the order every plural slot table is indexed by.</summary>
internal enum PluralCategory
{
    Zero,
    One,
    Two,
    Few,
    Many,
    Other,
}

/// <summary>
/// The plural rules this build knows, keyed by the <c>language.plural</c> metadata of a language's <c>&lt;tag&gt;.resx</c>.
/// <para>One method of selection per rule family, taken from CLDR. A language that needs a family not listed here adds
/// one entry, which the generator then accepts; a language that uses a listed family needs no code at all.</para>
/// <para>Shared verbatim with the generator (it compiles this file in) so a rule id the runtime cannot select is a
/// build error rather than a wrong sentence at run time. It therefore depends on the BCL only and compiles as
/// <c>netstandard2.0</c>: no spans, no ranges, no collection expressions.</para>
/// </summary>
internal static class PluralRules
{
    /// <summary>Every category a language using <paramref name="ruleId"/> may translate; the order is the slot order.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The rule id is not one this build knows.</exception>
    public static IReadOnlyList<PluralCategory> Categories(string ruleId) => ruleId switch
    {
        RuleOther => OtherCategories,
        RuleOneOther => OneOtherCategories,
        _ => throw new ArgumentOutOfRangeException(nameof(ruleId), ruleId, "unknown plural rule"),
    };

    /// <summary>The category <paramref name="count"/> falls in for <paramref name="ruleId"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The rule id is not one this build knows.</exception>
    public static PluralCategory Select(string ruleId, long count) => ruleId switch
    {
        // zh, ja, ko and the other languages that never inflect a counted noun: one form for every number.
        RuleOther => PluralCategory.Other,

        // en and the languages that separate exactly one: 1 file / 0 files / 2 files.
        RuleOneOther => count == 1 ? PluralCategory.One : PluralCategory.Other,
        _ => throw new ArgumentOutOfRangeException(nameof(ruleId), ruleId, "unknown plural rule"),
    };

    /// <summary>No plural category is ever chosen: the language has one form for every count.</summary>
    public const string RuleOther = "other";

    /// <summary>Exactly one is separate from everything else (English, German, Spanish, …).</summary>
    public const string RuleOneOther = "one-other";

    private static readonly PluralCategory[] OtherCategories = [PluralCategory.Other];

    private static readonly PluralCategory[] OneOtherCategories = [PluralCategory.One, PluralCategory.Other];
}
