using Microsoft.Win32;
using Forge.Logging;
using Forge.UI.Cushty;

namespace Forge.App.Cushty.Models;

/// <summary>
/// Step family categories matching Forge.App's exact 13 duration bar families in Tokens.axaml.
/// </summary>
internal enum StepFamily
{
    Thinking,
    Script,
    Files,
    Retrieval,
    Edit,
    Delete,
    Execute,
    Web,
    Git,
    Session,
    Agents,
    Extensions,
    Other,
}

/// <summary>
/// Backwards-compatible alias subtype over <see cref="ForgePalette"/> so both legacy prototype
/// views (<c>Colors.App&lt;ForgeColors&gt;()</c>) and the unified <c>Forge.UI.Cushty</c> library
/// (<c>ui.Palette()</c>) read the exact same <c>Tokens.axaml</c> instance.
/// </summary>
internal sealed record ForgeColors : ForgePalette
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    private ForgeColors(ForgePalette source)
        : base(source)
    {
    }

    public static (ColorF Fill, ColorF Edge, ColorF Ink) GetSegmentColors(StepFamily family) =>
        ForgePalette.GetSegmentColors((ForgeStepFamily)family);

    public new static ForgeColors Light { get; } = new(ForgePalette.Light);

    public new static ForgeColors Dark { get; } = new(ForgePalette.Dark);
}

internal static class ForgeTheme
{
    public static Theme Light { get; } = ForgeThemeFactory.CreateLight(ForgeColors.Light);

    public static Theme Dark { get; } = ForgeThemeFactory.CreateDark(ForgeColors.Dark);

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
