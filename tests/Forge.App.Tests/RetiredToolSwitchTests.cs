using Forge.App.Preferences;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A saved tool switch that names a tool the catalog no longer has must not silently switch its replacement on
/// (forge-app-settings "工具目录与开关"). The one case so far: <c>extension_create</c> and <c>extension_update</c> shared a
/// schema and became the single <c>extension_stage</c>, so a list that still names either of them has to disable the merged
/// tool - the user threw that switch, and re-enabling is one click.
/// </summary>
public sealed class RetiredToolSwitchTests
{
    private static AppPreferences Loaded(params string[] toolsDisabled)
    {
        var preferences = new AppPreferences();
        preferences.ApplyLoaded(
            new PreferencesSection { ToolsDisabled = [.. toolsDisabled] },
            Localization.Loc.System);
        return preferences;
    }

    [Theory]
    [InlineData("extension_create")]
    [InlineData("extension_update")]
    public void A_retired_name_switches_its_replacement_off(string retired)
    {
        var preferences = Loaded("read", retired);

        Assert.Equal(["extension_stage", "read"], preferences.ToolsDisabled);
        Assert.False(preferences.IsToolEnabled("extension_stage"));
        // Only the retired name moved: the rest of the saved list is untouched, and a name it never had stays enabled.
        Assert.False(preferences.IsToolEnabled("read"));
        Assert.True(preferences.IsToolEnabled("shell"));
    }

    [Fact]
    public void Both_retired_names_fold_into_one_entry()
    {
        var preferences = Loaded("extension_create", "extension_update", "extension_manage");

        Assert.Equal(["extension_manage", "extension_stage"], preferences.ToolsDisabled);
        Assert.False(preferences.IsToolEnabled("extension_stage"));
    }

    [Fact]
    public void A_current_name_is_left_alone()
    {
        var preferences = Loaded("extension_stage", "shell");

        Assert.Equal(["extension_stage", "shell"], preferences.ToolsDisabled);
        Assert.False(preferences.IsToolEnabled("extension_stage"));
        Assert.True(preferences.IsToolEnabled("extension_list"));
    }
}
