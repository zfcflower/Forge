using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The three per-operation extension authoring tools were merged into <c>extension</c>. A settings file written before the
/// merge must keep the tool off instead of silently turning it back on.
/// </summary>
public sealed class PreferencesToolMigrationTests
{
    [Fact]
    public void A_stored_legacy_extension_tool_switch_disables_the_merged_extension_tool()
    {
        var preferences = new AppPreferences();
        preferences.ApplyLoaded(
            new PreferencesSection
            {
                ToolsDisabled = ["extension_list", "extension_stage", "extension_manage", "copy"],
            },
            Loc.System);

        Assert.False(preferences.IsToolEnabled(ExtensionToolNames.Extension));
        Assert.False(preferences.IsToolEnabled("copy"));
        Assert.DoesNotContain("extension_list", preferences.ToolsDisabled);
        Assert.DoesNotContain("extension_stage", preferences.ToolsDisabled);
        Assert.DoesNotContain("extension_manage", preferences.ToolsDisabled);
        Assert.Equal(["copy", ExtensionToolNames.Extension], preferences.ToolsDisabled);
    }

    [Fact]
    public void An_explicit_empty_stored_switch_list_stays_empty()
    {
        var preferences = new AppPreferences();
        preferences.ApplyLoaded(new PreferencesSection { ToolsDisabled = [] }, Loc.System);

        Assert.True(preferences.IsToolEnabled(ExtensionToolNames.Extension));
        Assert.Empty(preferences.ToolsDisabled);
    }
}
