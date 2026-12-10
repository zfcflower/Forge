using Forge.App.Preferences;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A saved tool switch that names a tool the catalog no longer has must not silently switch its replacement on
/// (forge-app-settings "工具目录与开关"). Three renames so far: <c>bash</c> became <c>shell</c>; <c>extension_create</c> and
/// <c>extension_update</c> shared a schema and became <c>extension_stage</c>; <c>extension_disable</c> and
/// <c>extension_delete</c> became <c>extension_manage</c>. A list that still names one of them has to disable its replacement -
/// the user threw that switch, and re-enabling is one click.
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
    [InlineData("bash", "shell")]
    [InlineData("extension_create", "extension_stage")]
    [InlineData("extension_update", "extension_stage")]
    [InlineData("extension_disable", "extension_manage")]
    [InlineData("extension_delete", "extension_manage")]
    public void A_retired_name_switches_its_replacement_off(string retired, string current)
    {
        var preferences = Loaded("read", retired);

        Assert.Equal(new[] { current, "read" }.Order(StringComparer.Ordinal), preferences.ToolsDisabled);
        Assert.False(preferences.IsToolEnabled(current));
        // Only the retired name moved: the rest of the saved list is untouched, and a name it never had stays enabled.
        Assert.False(preferences.IsToolEnabled("read"));
        Assert.True(preferences.IsToolEnabled("grep"));
    }

    [Fact]
    public void Both_retired_names_of_one_replacement_fold_into_one_entry()
    {
        // create+update -> extension_stage and disable+delete -> extension_manage, each pair collapsing to one entry.
        var preferences = Loaded("extension_create", "extension_update", "extension_disable", "extension_delete");

        Assert.Equal(["extension_manage", "extension_stage"], preferences.ToolsDisabled);
        Assert.False(preferences.IsToolEnabled("extension_stage"));
        Assert.False(preferences.IsToolEnabled("extension_manage"));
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
