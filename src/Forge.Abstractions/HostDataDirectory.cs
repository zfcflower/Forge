namespace Forge.Abstractions;

/// <summary>
/// The runtime data directory (the folder name is kept for existing installations) — one folder shared by the app's
/// plugin/script runtime and its CLR worker processes. The app passes its host data directory to each worker as
/// <c>--data</c>, so a custom data root keeps worker state and logs beside the app's data; <see cref="Resolve"/> is the
/// single place that default lives for a worker started by hand.
/// </summary>
public static class HostDataDirectory
{
    public const string FolderName = "extension-host";

    /// <summary>The directory that was asked for, or the product default when a process was started by hand.</summary>
    public static string Resolve(string? directory) =>
        string.IsNullOrWhiteSpace(directory) ? Default() : directory;

    /// <summary><c>%LOCALAPPDATA%/Forge/extension-host</c>, or a temp-rooted folder when the profile has no local app data.</summary>
    public static string Default()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(local)
            ? Path.Combine(Path.GetTempPath(), "Forge", FolderName)
            : Path.Combine(local, "Forge", FolderName);
    }
}
