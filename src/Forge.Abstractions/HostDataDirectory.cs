namespace Forge.Abstractions;

/// <summary>
/// The extension host's state directory — one folder shared by the host, its plugin workers and its script executors.
/// The host is told where it is (<c>--data</c>) and passes the same value on to every process it spawns, so a custom root
/// never splits one incident across two directories; <see cref="Resolve"/> is the single place that default lives.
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
