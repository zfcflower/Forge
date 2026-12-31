namespace Forge.App.Backend.Prerequisites;

/// <summary>
/// Whether the system has a font that can draw CJK glyphs; the environment settings row shows the answer as
/// "not checked" until this probe lands.
/// </summary>
internal static class ForgeCjkFontProbe
{
    private static readonly string[] CjkFontHints =
    [
        "YaHei", "SimSun", "SimHei", "DengXian", "FangSong", "KaiTi", "JhengHei", "MingLiU",
        "Noto Sans CJK", "Noto Serif CJK", "Source Han", "WenQuanYi", "Droid Sans Fallback",
        "PingFang", "Hiragino", "STHeiti", "Songti", "Yu Gothic", "Meiryo", "MS Gothic", "Malgun Gothic",
    ];

    public static bool? Check()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return HasWindowsCjkFont();
            }

            if (OperatingSystem.IsMacOS())
            {
                return File.Exists("/System/Library/Fonts/PingFang.ttc") ||
                       File.Exists("/System/Library/Fonts/Hiragino Sans GB.ttc") ||
                       Directory.Exists("/System/Library/Fonts/Supplemental") && Directory.EnumerateFiles("/System/Library/Fonts/Supplemental", "*Song*").Any();
            }

            if (OperatingSystem.IsLinux())
            {
                foreach (var root in new[] { "/usr/share/fonts", "/usr/local/share/fonts" })
                {
                    if (!Directory.Exists(root))
                    {
                        continue;
                    }

                    foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    {
                        var name = Path.GetFileName(file);
                        if (name.Contains("CJK", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("wqy", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Noto", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("DroidSansFallback", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        return false;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasWindowsCjkFont()
    {
        var names = new List<string>();
        ReadFontNames(Microsoft.Win32.Registry.LocalMachine, names);
        ReadFontNames(Microsoft.Win32.Registry.CurrentUser, names);
        foreach (var name in names)
        {
            foreach (var hint in CjkFontHints)
            {
                if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ReadFontNames(Microsoft.Win32.RegistryKey root, List<string> names)
    {
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
        if (key is null)
        {
            return;
        }

        foreach (var valueName in key.GetValueNames())
        {
            names.Add(valueName);
        }
    }
}
