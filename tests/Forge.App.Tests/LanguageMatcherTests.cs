using Forge.App.Localization;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A reported or stored tag resolves to the shipped language it means — normalization first (POSIX decoration,
/// underscores, surrounding blanks), then the exact tag, then the Chinese script/region rule, then the same-primary
/// fallback. Everything that says nothing about the user's choice answers null instead of a generic default, because
/// the caller must stay free to fall back to its own order of sources.
/// </summary>
public sealed class LanguageMatcherTests
{
    /// <summary>The three languages the app of these tests ships, in the order the real <c>LocTable.Languages</c> gives them.</summary>
    private static readonly IReadOnlyList<LanguageInfo> Shipped =
    [
        Language("en", "English", PluralRules.RuleOneOther),
        Language("zh-Hans", "中文(简体)", PluralRules.RuleOther),
        Language("zh-Hant", "中文(繁體)", PluralRules.RuleOther),
    ];

    [Theory]
    [InlineData("en", "en")]
    [InlineData("zh-Hans", "zh-Hans")]
    [InlineData("zh-Hant", "zh-Hant")]
    [InlineData("En", "en")]
    [InlineData("ZH-hans", "zh-Hans")]
    [InlineData("ZH_hans", "zh-Hans")]
    [InlineData("zh-Hant-TW", "zh-Hant")]
    [InlineData("en_US@euro", "en")]
    [InlineData("zh_CN.UTF-8", "zh-Hans")]
    [InlineData("  zh-Hans  ", "zh-Hans")]
    [InlineData(" C.UTF-8 ", null)]
    public void Normalized_or_exact_values_resolve_to_the_shipped_tag(string candidate, string? expected)
    {
        Assert.Equal(expected, LanguageMatcher.Match(candidate, Shipped));
    }

    [Theory]
    [InlineData("zh-TW")]
    [InlineData("zh-HK")]
    [InlineData("zh-MO")]
    [InlineData("zh-Hant-TW")]
    [InlineData("zh_tw.UTF-8")]
    public void Traditional_regions_and_script_resolve_to_zh_Hant_when_it_is_shipped(string candidate)
    {
        Assert.Equal("zh-Hant", LanguageMatcher.Match(candidate, Shipped));
    }

    [Theory]
    [InlineData("zh-TW")]
    [InlineData("zh-Hant-TW")]
    public void Traditional_candidates_fall_to_zh_Hans_when_only_it_is_shipped(string candidate)
    {
        // The same answer today's detector gives: a build without zh-Hant still speaks Chinese to a zh-TW user.
        var simplifiedOnly = new[] { Language("en", "English", PluralRules.RuleOneOther), Language("zh-Hans", "中文(简体)", PluralRules.RuleOther) };

        Assert.Equal("zh-Hans", LanguageMatcher.Match(candidate, simplifiedOnly));
    }

    [Theory]
    [InlineData("zh")]
    [InlineData("zh-CN")]
    [InlineData("zh-SG")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hans-CN")]
    public void Simplified_chinese_variants_resolve_to_zh_Hans(string candidate)
    {
        Assert.Equal("zh-Hans", LanguageMatcher.Match(candidate, Shipped));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("en-GB")]
    [InlineData("en_US")]
    public void A_region_only_changes_which_primary_subtag_is_wanted(string candidate)
    {
        Assert.Equal("en", LanguageMatcher.Match(candidate, Shipped));
        Assert.Equal("en", LanguageMatcher.Match(candidate, new[] { Language("en", "English", PluralRules.RuleOneOther) }));
    }

    [Fact]
    public void The_same_primary_subtag_picks_the_first_shipped_hit()
    {
        // Several languages ship but only one has the candidate's primary subtag; order decides when more do.
        var shipped = new[] { Language("fr-CA", "français (Canada)", PluralRules.RuleOneOther), Language("fr-FR", "français", PluralRules.RuleOneOther) };

        Assert.Equal("fr-CA", LanguageMatcher.Match("fr-BE", shipped));
        Assert.Equal("fr-FR", LanguageMatcher.Match("fr-fr", new[] { Language("fr-FR", "français", PluralRules.RuleOneOther) }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("C")]
    [InlineData("POSIX")]
    [InlineData(".UTF-8")]
    [InlineData("fr")]
    [InlineData("ja")]
    [InlineData("zhx")]
    public void A_value_that_matches_nothing_answers_null(string? candidate)
    {
        Assert.Null(LanguageMatcher.Match(candidate, Shipped));
    }

    [Fact]
    public void An_empty_shipped_list_answers_null()
    {
        Assert.Null(LanguageMatcher.Match("zh-Hans", []));
        Assert.Null(LanguageMatcher.Match(null, []));
    }

    private static LanguageInfo Language(string tag, string endonym, string pluralRule) =>
        LanguageInfo.Create(tag, endonym, "en", pluralRule, ",", ".", "HH:mm:ss", "MM-dd HH:mm", static () => []);
}
