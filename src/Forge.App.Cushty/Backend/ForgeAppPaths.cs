namespace Forge.App.Cushty.Backend;

/// <summary>
/// Resolves FORGE's data root (<c>forge.db</c>, <c>settings.json</c>) and default workspace directories,
/// matching <c>Forge.App.Composition.AppPaths</c> so the CushtyUI frontend shares the exact same database
/// and settings files as the existing Avalonia installation (and respects <c>FORGE_DATA_DIR</c> for isolation).
/// </summary>
internal sealed record ForgeAppPaths(
    string UserDataDirectory,
    string SettingsPath,
    string WorkspaceDirectory,
    string GeneralWorkspaceDirectory)
{
    public const string DataVariable = "FORGE_DATA_DIR";
    public const string WorkspaceVariable = "FORGE_WORKSPACE";
    public const string GeneralVariable = "FORGE_GENERAL_WORKSPACE";

    public string DatabasePath => Path.Combine(UserDataDirectory, "forge.db");

    public static ForgeAppPaths Create(string? dataDirectoryOverride = null, string? workspaceDirectoryOverride = null)
    {
        var data = !string.IsNullOrWhiteSpace(dataDirectoryOverride)
            ? dataDirectoryOverride
            : Environment.GetEnvironmentVariable(DataVariable);

        string root;
        if (!string.IsNullOrWhiteSpace(data))
        {
            root = Path.GetFullPath(data);
        }
        else
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            root = string.IsNullOrEmpty(local)
                ? Path.Combine(Path.GetTempPath(), "Forge")
                : Path.Combine(local, "Forge");
        }

        var workspace = !string.IsNullOrWhiteSpace(workspaceDirectoryOverride)
            ? workspaceDirectoryOverride
            : Environment.GetEnvironmentVariable(WorkspaceVariable);
        var workspaceDir = string.IsNullOrWhiteSpace(workspace)
            ? Environment.CurrentDirectory
            : workspace;
        workspaceDir = Path.GetFullPath(workspaceDir);

        var general = Environment.GetEnvironmentVariable(GeneralVariable);
        var generalDir = string.IsNullOrWhiteSpace(general)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Forge", "General")
            : general;
        generalDir = Path.GetFullPath(generalDir);

        return new ForgeAppPaths(
            root,
            Path.Combine(root, "settings.json"),
            workspaceDir,
            generalDir);
    }
}
