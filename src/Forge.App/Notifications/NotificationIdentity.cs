using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Forge.App.Notifications;

/// <summary>
/// Who a desktop notification is attributed to. Windows names a toast, draws its icon and lists it under
/// Settings → Notifications by the AppUserModelID (AUMID) the toast is raised with, and resolves that id from the
/// per-user registry: an unpackaged program has no identity of its own, and Forge installs nothing, so Forge writes the
/// key naming it and the shipped icon itself before it notifies. Linux takes the same icon by path on the
/// <c>notify-send</c> command line.
/// </summary>
internal static class NotificationIdentity
{
    /// <summary>The AppUserModelID Forge's toasts carry.</summary>
    internal const string AppUserModelId = "dev.forge.app";

    /// <summary>The application name Windows and Linux show for Forge's notifications.</summary>
    internal const string DisplayName = "Forge";

    /// <summary>Below <c>HKCU</c>: where Windows reads an unpackaged program's identity from.</summary>
    internal const string AppUserModelIdKey = @"Software\Classes\AppUserModelId\" + AppUserModelId;

    /// <summary>
    /// The icon the banner and the settings list show, as an absolute path: the PNG copied beside the executable. It is a
    /// file rather than an assembly resource because both platforms read it by path while Forge runs, and the install
    /// directory changes on update, so the path is wherever this process runs from.
    /// </summary>
    internal static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "forge.png");

    /// <summary>Writes Forge's display name and icon into the current user's registry; a no-op off Windows.</summary>
    internal static void RegisterWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        RegisterWindows(Registry.CurrentUser);
    }

    /// <summary>
    /// The write into <paramref name="userRoot"/> (the user's <c>HKCU</c>): its own method, so a test hands it a scratch
    /// key instead of the real one.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void RegisterWindows(RegistryKey userRoot)
    {
        using var key = userRoot.CreateSubKey(AppUserModelIdKey);
        key.SetValue("DisplayName", DisplayName);
        key.SetValue("IconUri", IconPath);
    }
}
