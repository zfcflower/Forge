using Forge.App.Backend;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Saving verification settings with the workspace scope but no workspace must refuse: it used to fall through and
/// write the workspace's values into the global settings file.
/// </summary>
public sealed class VerificationSettingsTests : IDisposable
{
    private readonly string Root = TempDirectories.Create("forge-verification-settings-");

    public void Dispose() => TempDirectories.Delete(Root);

    [Fact]
    public void Workspace_scope_without_a_workspace_refuses_and_leaves_the_global_file_alone()
    {
        var settingsPath = Path.Combine(Root, "settings.json");
        File.WriteAllText(settingsPath, """{"verification":{"mode":"hybrid"}}""");
        var before = File.ReadAllText(settingsPath);

        var result = ForgeSettingsStore.SaveVerificationSettings(
            settingsPath,
            workspaceDirectory: null,
            workspaceScope: true,
            new ForgeVerificationSettings(Mode: "formal-e2e", RequireFullTraceability: false));

        Assert.False(result.Ok);
        Assert.Equal(before, File.ReadAllText(settingsPath));
    }

    [Fact]
    public void Workspace_override_is_detected_from_the_workspace_file()
    {
        var workspace = Path.Combine(Root, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".forge"));
        Assert.False(ForgeSettingsStore.HasWorkspaceVerificationOverride(workspace));

        File.WriteAllText(Path.Combine(workspace, ".forge", "verification.json"), """{"mode":"formal-e2e"}""");

        Assert.True(ForgeSettingsStore.HasWorkspaceVerificationOverride(workspace));
        Assert.False(ForgeSettingsStore.HasWorkspaceVerificationOverride(null));
    }
}
