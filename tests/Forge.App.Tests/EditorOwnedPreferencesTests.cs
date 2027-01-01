using Forge.App.Backend;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The nine editor display switches belong to the editor's right-click menu. A snapshot taken elsewhere — the settings
/// window's copy loaded when it opened, or a push coming back from it — must never write those switches back over a
/// toggle made in the editor since.
/// </summary>
public sealed class EditorOwnedPreferencesTests : IDisposable
{
    private readonly string Root = TempDirectories.Create("forge-editor-owned-");

    public void Dispose() => TempDirectories.Delete(Root);

    [Fact]
    public void Merging_keeps_the_live_editor_switches_and_takes_everything_else_from_the_snapshot()
    {
        var snapshot = ForgeSettingsStore.CreateDefaultPreferencesSnapshot() with
        {
            UiFontSize = 16,
            EditorShowSpaces = false,
            EditorAutoFolding = false,
        };
        var live = ForgeSettingsStore.CreateDefaultPreferencesSnapshot() with
        {
            EditorShowSpaces = true,
            EditorAutoFolding = true,
            EditorHyperlinks = true,
            UiFontSize = 11,
        };

        var merged = ForgeSettingsStore.WithEditorOwnedSwitches(snapshot, live);

        Assert.True(merged.EditorShowSpaces);
        Assert.True(merged.EditorAutoFolding);
        Assert.True(merged.EditorHyperlinks);
        Assert.Equal(16, merged.UiFontSize);
    }

    [Fact]
    public void Saving_a_settings_window_snapshot_leaves_the_switch_the_editor_toggled_alone()
    {
        var settingsPath = Path.Combine(Root, "settings.json");
        var opened = ForgeSettingsStore.CreateDefaultPreferencesSnapshot();
        var saved = ForgeSettingsStore.SavePreferencesSnapshot(settingsPath, opened);
        Assert.True(saved.Ok, saved.Message);

        // The editor's context menu flips "show whitespace" while the settings window is open.
        var toggled = ForgeSettingsStore.UpdatePreferencesSnapshot(
            settingsPath,
            disk => disk with { EditorShowSpaces = true, EditorAutoFolding = true });
        Assert.True(toggled.Ok, toggled.Message);

        // The settings window then saves an unrelated change from its own (older) snapshot.
        var later = opened with { UiFontSize = 15 };
        var res = ForgeSettingsStore.UpdatePreferencesSnapshot(
            settingsPath,
            onDisk => ForgeSettingsStore.WithEditorOwnedSwitches(later, onDisk));
        Assert.True(res.Ok, res.Message);

        var onDisk = ForgeSettingsStore.LoadPreferencesSnapshot(settingsPath);
        Assert.Equal(15, onDisk.UiFontSize);
        Assert.True(onDisk.EditorShowSpaces);
        Assert.True(onDisk.EditorAutoFolding);
    }
}
