using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Media;
using Forge.App.Appearance;
using Forge.App.Localization;
using Forge.App.Preferences;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The appearance page's font chain: what the tags field writes into <c>settings.json</c>. The order of the chain is the
/// fallback priority and an empty chain means "the system default font", so both are pinned on the persisted text rather
/// than on the tags the view happens to show.
/// </summary>
public sealed class AppearanceFontChainTests
{

    private static readonly string[] ChainNames = ["Segoe UI", "Microsoft YaHei"];
    private static readonly int[] ChainTagOrders = [1, 2];
    private static readonly string[] RemainingNames = ["Microsoft YaHei"];
    private static readonly string[] InstalledChainNames = ["PingFang SC", "Segoe UI"];
    private static readonly string[] ExpectedDefaultUiChain = OperatingSystem.IsWindows()
        ? ["Segoe UI"]
        : OperatingSystem.IsMacOS() ? ["Helvetica Neue"] : ["Noto Sans", "DejaVu Sans"];
    private static readonly string[] StaticUiChain = ["Segoe UI", "Helvetica Neue", "Noto Sans", "DejaVu Sans", "sans-serif"];

    private const string XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void The_default_ui_chain_names_only_the_latin_face_and_leaves_cjk_to_system_fallback()
    {
        var chain = FontFamilyChain.Split(AppPreferences.DefaultUiFontFamily);

        Assert.Equal(ExpectedDefaultUiChain, chain);
        Assert.DoesNotContain(chain, static name => name.Contains("YaHei", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(chain, static name => name.Contains("PingFang", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_static_font_token_is_the_cjk_free_cross_platform_chain()
    {
        var fontUi = LoadTokens().Descendants()
            .Single(static element => element.Name.LocalName == "FontFamily"
                && (string?)element.Attribute(XName.Get("Key", XamlNamespace)) == "FontUi")
            .Value;

        Assert.Equal(StaticUiChain, FontFamilyChain.Split(fontUi));
    }

    [Fact]
    public void A_missing_ui_chain_takes_the_new_platform_default()
    {
        var preferences = new AppPreferences();
        preferences.ApplyLoaded(new PreferencesSection(), Localization.Loc.System);

        Assert.Equal(AppPreferences.DefaultUiFontFamily, preferences.UiFontFamily);
        Assert.Equal(ExpectedDefaultUiChain, FontFamilyChain.Split(preferences.UiFontFamily));
    }

    [Fact]
    public void A_saved_old_default_chain_is_kept_and_reset_writes_the_new_platform_default()
    {
        var preferences = new AppPreferences();
        preferences.ApplyLoaded(new PreferencesSection { UiFontFamily = "Segoe UI, Microsoft YaHei" }, Localization.Loc.System);

        Assert.Equal("Segoe UI, Microsoft YaHei", preferences.UiFontFamily);
        var group = new FontGroupViewModel(preferences, FontGroupKind.Ui);
        Assert.Equal(ChainNames, group.Tags.Select(static tag => tag.Name).ToArray());

        group.ResetCommand.Execute(null);

        Assert.Equal(AppPreferences.DefaultUiFontFamily, preferences.UiFontFamily);
        Assert.Equal(ExpectedDefaultUiChain, group.Tags.Select(static tag => tag.Name).ToArray());
        Assert.Equal(AppPreferences.DefaultUiFontSize, preferences.UiFontSize);
    }

    [Fact]
    public void The_applier_installs_the_new_default_chain_on_the_ui_font_token()
    {
        var preferences = new AppPreferences();
        var resources = new ResourceDictionary();
        using var applier = new AppearanceApplier(preferences, resources);

        var font = Assert.IsType<FontFamily>(applier.Tokens[FontResourceKeys.Ui]);
        Assert.Equal(ExpectedDefaultUiChain, font.FamilyNames);
        Assert.Same(font, applier.Tokens["ContentControlThemeFontFamily"]);
        Assert.Contains(applier.Tokens, resources.MergedDictionaries);
    }

    [Fact]
    public void Picking_families_appends_them_in_order_and_dropping_one_keeps_the_rest()
    {
        var preferences = new AppPreferences { UiFontFamily = string.Empty };
        var group = new FontGroupViewModel(preferences, FontGroupKind.Ui);

        group.Add("Segoe UI");
        group.Add("Microsoft YaHei");

        Assert.Equal("Segoe UI, Microsoft YaHei", preferences.UiFontFamily);
        Assert.Equal(ChainNames, group.Tags.Select(tag => tag.Name).ToArray());
        Assert.Equal(ChainTagOrders, group.Tags.Select(tag => tag.Order).ToArray());

        group.Remove(group.Tags[0]);

        Assert.Equal("Microsoft YaHei", preferences.UiFontFamily);
        Assert.Equal(RemainingNames, group.Tags.Select(tag => tag.Name).ToArray());
        Assert.Equal(1, group.Tags[0].Order);
    }

    [Fact]
    public void Picking_a_family_the_chain_already_has_changes_nothing()
    {
        var preferences = new AppPreferences { CodeFontFamily = "Consolas" };
        var group = new FontGroupViewModel(preferences, FontGroupKind.Code);

        // Same family, other casing: the chain carries names as typed, so a second entry would be the same font twice.
        group.Add("consolas");

        Assert.Equal("Consolas", preferences.CodeFontFamily);
        Assert.Single(group.Tags);
    }

    [Fact]
    public void Dropping_every_family_stores_an_empty_chain_meaning_the_system_default()
    {
        var preferences = new AppPreferences { UiFontFamily = "Segoe UI, Microsoft YaHei" };
        var group = new FontGroupViewModel(preferences, FontGroupKind.Ui);

        group.Remove(group.Tags[0]);
        group.Remove(group.Tags[0]);

        Assert.Equal(string.Empty, preferences.UiFontFamily);
        Assert.Empty(group.Tags);
        Assert.Same(FontFamily.Default, group.PreviewFamily);

        // A reloaded section keeps the explicit "no family picked" state instead of restoring the default chain.
        var reloaded = new AppPreferences();
        reloaded.ApplyLoaded(new PreferencesSection { UiFontFamily = string.Empty }, Localization.Loc.System);
        Assert.Equal(string.Empty, reloaded.UiFontFamily);
    }

    [Fact]
    public void A_chain_stops_at_six_families()
    {
        var preferences = new AppPreferences { UiFontFamily = string.Empty };
        var group = new FontGroupViewModel(preferences, FontGroupKind.Ui);

        foreach (var family in new[] { "Arial", "Calibri", "Cambria", "Consolas", "Tahoma", "Verdana", "Meiryo" })
        {
            group.Add(family);
        }

        Assert.Equal(6, group.Tags.Count);
        Assert.False(group.CanAdd);
        Assert.Equal("Arial, Calibri, Cambria, Consolas, Tahoma, Verdana", preferences.UiFontFamily);
    }

    [Fact]
    public void A_saved_family_this_system_lacks_stays_a_tag_and_is_marked_missing()
    {
        var preferences = new AppPreferences { UiFontFamily = "PingFang SC, Segoe UI" };
        var group = new FontGroupViewModel(preferences, FontGroupKind.Ui);

        group.SetFamilies(["Consolas", "Segoe UI"]);

        Assert.Equal(InstalledChainNames, group.Tags.Select(tag => tag.Name).ToArray());
        Assert.False(group.Tags[0].Installed);
        Assert.True(group.Tags[1].Installed);

        // Dropping it is the only way out, and it leaves the rest of the chain alone.
        group.Remove(group.Tags[0]);
        Assert.Equal("Segoe UI", preferences.UiFontFamily);
    }

    private static XDocument LoadTokens()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "src", "Forge.App", "Resources", "Tokens.axaml");
            if (File.Exists(path))
            {
                return XDocument.Load(path);
            }
        }

        throw new InvalidOperationException("Tokens.axaml was not found above " + AppContext.BaseDirectory);
    }
}
