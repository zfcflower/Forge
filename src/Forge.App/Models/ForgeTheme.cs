using Microsoft.Win32;
using Forge.App.UI.Theme;
using Forge.Logging;

namespace Forge.App.Models;

internal static class ForgeTheme
{
    public static Theme Light { get; } = ForgeThemeFactory.CreateLight(ForgePalette.Light);

    public static Theme Dark { get; } = ForgeThemeFactory.CreateDark(ForgePalette.Dark);

    public static Theme System { get; } = Theme.Follow(Light, Dark);

    public static bool ResolveIsDark(int themeMode, bool hostFallbackDark)
    {
        if (themeMode == 1)
        {
            return true;
        }

        if (themeMode == 0)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("AppsUseLightTheme") is int value)
                {
                    return value == 0;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("theme", "reading the Windows theme preference failed: " + ex.Message, ex);
            }
        }

        return hostFallbackDark;
    }
}
