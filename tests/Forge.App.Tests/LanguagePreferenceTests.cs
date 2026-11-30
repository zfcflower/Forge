using Forge.App.Localization;
using Forge.App.Preferences;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// forge-app-localization 「偏好」: <c>preferences.language</c> holds <c>system</c> or a shipped tag. The three values older
/// versions wrote are user data, so they are translated once on read; a value that names no shipped language is reported and
/// behaves as <c>system</c> instead of silently pinning a language.
/// </summary>
public sealed class LanguagePreferenceTests
{
    [Theory]
    [InlineData("system", Loc.System)]
    [InlineData("", Loc.System)]
    [InlineData("   ", Loc.System)]
    [InlineData("chinese", "zh-Hans")]
    [InlineData("zh", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-hans", "zh-Hans")]
    [InlineData("english", "en")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    [InlineData("EN-gb", "en")]
    [InlineData("zh-Hant-TW", "zh-Hans")]
    public void A_stored_language_reads_as_the_tag_it_means(string stored, string expected)
    {
        Assert.True(AppPreferences.TryParseLanguage(stored, out var parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("klingon")]
    public void A_stored_language_that_names_nothing_is_reported(string stored)
    {
        Assert.False(AppPreferences.TryParseLanguage(stored, out var parsed));
        Assert.Equal(Loc.System, parsed);
    }
}
