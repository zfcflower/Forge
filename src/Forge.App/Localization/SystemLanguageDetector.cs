using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Microsoft.Win32;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Localization;

/// <summary>
/// Resolves "follow the system" to one of the shipped languages. The build keeps <c>InvariantGlobalization</c> (no ICU),
/// so the culture properties are usually the invariant culture; the platform's own answer is asked first, then the
/// Windows registry (BCL <c>Microsoft.Win32.Registry</c>, no P/Invoke), then the POSIX locale variables.
/// <para>Order: platform language → culture names → Windows registry → <c>LC_ALL</c> → <c>LC_MESSAGES</c> → <c>LANG</c> →
/// English. The platform language leads because Avalonia reads it from the OS instead of the runtime
/// (<c>IPlatformSettings.PreferredApplicationLanguage</c>, WinRT on Windows), which is what makes it usable at all under
/// invariant globalization; it also beats the locale variables for the same reason the registry does — Git Bash exports
/// <c>LANG=en_US.UTF-8</c>, and a Chinese Windows started from there must stay Chinese.</para>
/// <para>Each step decides as soon as it has a value: a Windows display language or a locale variable that exists is
/// authoritative, not merely consulted for "is it Chinese". Only the culture-name step looks for Chinese alone, because
/// under invariant globalization both names are the invariant culture and never decide anything.</para>
/// </summary>
internal static class SystemLanguageDetector
{
    /// <summary>The <c>HKCU</c> subkey that holds the display language the user picked, when it exists.</summary>
    private const string DesktopKey = @"Control Panel\Desktop";

    /// <summary>The <c>HKCU</c> subkey that caches the languages the machine was set up with.</summary>
    private const string MuiCachedKey = @"Control Panel\Desktop\MuiCached";

    /// <summary>The <c>HKCU</c> subkey that holds the regional format settings.</summary>
    private const string InternationalKey = @"Control Panel\International";

    /// <summary>Everything the decision depends on, read once by <see cref="ReadCurrent"/>. </summary>
    /// <param name="PlatformLanguage">
    /// <c>IPlatformSettings.PreferredApplicationLanguage</c>, a BCP 47 tag the platform reads from the operating system.
    /// Empty when there is no application yet or the platform reports none (X11 and macOS fall back to the runtime's
    /// installed culture, which is the invariant culture in this build).
    /// </param>
    /// <param name="CurrentUiCulture"><c>CultureInfo.CurrentUICulture.Name</c> (empty under invariant globalization).</param>
    /// <param name="InstalledUiCulture"><c>CultureInfo.InstalledUICulture.Name</c>.</param>
    /// <param name="WindowsUiLanguage">
    /// Windows only: the first entry of the first registry value that exists, in this order -
    /// <c>HKCU\Control Panel\Desktop</c> <c>PreferredUILanguages</c> (multi-string, set when the user picked a display
    /// language), <c>HKCU\Control Panel\Desktop\MuiCached</c> <c>MachinePreferredUILanguages</c> (multi-string),
    /// <c>HKCU\Control Panel\International</c> <c>LocaleName</c> (string). <see langword="null"/> elsewhere, when none
    /// exists, or when reading failed.
    /// </param>
    /// <param name="LcAll">The <c>LC_ALL</c> variable.</param>
    /// <param name="LcMessages">The <c>LC_MESSAGES</c> variable.</param>
    /// <param name="Lang">The <c>LANG</c> variable.</param>
    internal readonly record struct Inputs(
        string? PlatformLanguage,
        string? CurrentUiCulture,
        string? InstalledUiCulture,
        string? WindowsUiLanguage,
        string? LcAll,
        string? LcMessages,
        string? Lang);

    /// <summary>
    /// The shipped tag the platform asks for, or the neutral language when nothing decides. Each step decides as soon as
    /// it has a value: a value that matches none of the shipped languages still decides ("English"), because the user did
    /// make a choice — the one exception is the culture-name step, which only decides when it matches, since under
    /// invariant globalization both names are the invariant culture and say nothing.
    /// </summary>
    public static string Resolve(in Inputs inputs)
    {
        // 0. What the platform says the user wants, read from the OS by Avalonia: authoritative wherever it exists, and
        //    the only step that survives invariant globalization on Windows without touching the registry.
        if (HasValue(inputs.PlatformLanguage))
        {
            return Decide(inputs.PlatformLanguage);
        }

        // 1. The culture names. Only a match decides: this build has no ICU data, so both are the invariant culture and
        //    an empty name must not be read as "English was chosen".
        if (LanguageMatcher.Match(inputs.CurrentUiCulture, LocTable.Languages) is { } current)
        {
            return current;
        }

        if (LanguageMatcher.Match(inputs.InstalledUiCulture, LocTable.Languages) is { } installed)
        {
            return installed;
        }

        // 2. Windows: the registry is the display language the user actually picked, so it decides even when it names a
        //    language this build does not ship - a locale variable from the launching shell must not override it.
        if (HasValue(inputs.WindowsUiLanguage))
        {
            return Decide(inputs.WindowsUiLanguage);
        }

        // 3. Elsewhere (and on a Windows account whose registry has nothing): the POSIX variables, highest priority
        //    first. LC_ALL overrides the more specific variables by POSIX definition, so the first one that is set and
        //    names an unknown language means the neutral one even if a lower-priority one is shipped.
        if (HasValue(inputs.LcAll))
        {
            return Decide(inputs.LcAll);
        }

        if (HasValue(inputs.LcMessages))
        {
            return Decide(inputs.LcMessages);
        }

        if (HasValue(inputs.Lang))
        {
            return Decide(inputs.Lang);
        }

        // 4. Nothing to go on: the app's built-in default.
        return LocTable.Languages[0].Tag;
    }

    /// <summary>The shipped tag a candidate names, or the neutral language when it names none of them.</summary>
    private static string Decide(string? candidate) =>
        LanguageMatcher.Match(candidate, LocTable.Languages) ?? LocTable.Languages[0].Tag;

    /// <summary>
    /// Reads the current process's inputs. Never throws: a registry read that fails (security, IO, a value of the wrong
    /// kind) counts as "not present".
    /// </summary>
    public static Inputs ReadCurrent() =>
        new(
            ReadPlatformLanguage(),
            CultureInfo.CurrentUICulture.Name,
            CultureInfo.InstalledUICulture.Name,
            ReadWindowsUiLanguage(),
            ReadVariable("LC_ALL"),
            ReadVariable("LC_MESSAGES"),
            ReadVariable("LANG"));

    /// <summary>
    /// The preferred application language Avalonia read from the platform, or null when there is no application yet or the
    /// platform reports none. Never throws: a platform without settings support answers null.
    /// </summary>
    private static string? ReadPlatformLanguage() =>
        Application.Current?.PlatformSettings?.PreferredApplicationLanguage;

    private static bool HasValue(string? candidate) => !string.IsNullOrWhiteSpace(candidate);

    /// <summary>
    /// An environment variable, trimmed; <see langword="null"/> when it is unset, empty or blank (a variable set to
    /// nothing carries no choice).
    /// </summary>
    private static string? ReadVariable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return HasValue(value) ? value!.Trim() : null;
    }

    /// <summary>
    /// The Windows display language, or <see langword="null"/> when the platform is not Windows or no value could be
    /// read. The order is the user's own pick first, then the machine's, then the regional format's language.
    /// </summary>
    private static string? ReadWindowsUiLanguage()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return ReadFirstEntry(DesktopKey, "PreferredUILanguages")
            ?? ReadFirstEntry(MuiCachedKey, "MachinePreferredUILanguages")
            ?? ReadSingleValue(InternationalKey, "LocaleName");
    }

    /// <summary>The first non-blank entry of a <c>REG_MULTI_SZ</c> value; <see langword="null"/> when absent or not a multi-string.</summary>
    [SupportedOSPlatform("windows")]
    private static string? ReadFirstEntry(string path, string name)
    {
        if (ReadValue(path, name) is not string[] { Length: > 0 } entries)
        {
            return null;
        }

        foreach (var entry in entries)
        {
            if (HasValue(entry))
            {
                return entry.Trim();
            }
        }

        return null;
    }

    /// <summary>A <c>REG_SZ</c> value, trimmed; <see langword="null"/> when absent or not a string.</summary>
    [SupportedOSPlatform("windows")]
    private static string? ReadSingleValue(string path, string name)
    {
        if (ReadValue(path, name) is not string value)
        {
            return null;
        }

        return HasValue(value) ? value.Trim() : null;
    }

    /// <summary>
    /// The raw value under <c>HKCU</c>, or <see langword="null"/> when it cannot be read. Environment names are not
    /// expanded: a locale name is never an <c>%VAR%</c> reference, and expansion could only corrupt one.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static object? ReadValue(string path, string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
            return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Security, IO, a hive that does not exist for this account: the UI language is a preference, so a value
            // that cannot be read is "not present" instead of a start-up failure. Reported once per read, not swallowed.
            AppLogs.Loc.ZLogWarning($"reading HKCU\\{path}\\{name} failed: {exception.Message}");
            return null;
        }
    }
}
