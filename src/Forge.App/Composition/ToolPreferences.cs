using Forge.App.Preferences;
using Forge.IO.Tools;

namespace Forge.App.Composition;

/// <summary>
/// Turns the editable preferences into the bounds the file and shell tools run with. Everything the model can send is
/// still clamped by <see cref="ToolOptions"/>' own hard limits; these values only move the defaults inside them, so a bad
/// <c>settings.json</c> cannot lift a cap.
/// </summary>
internal static class ToolPreferences
{
    public static ToolOptions From(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var defaults = ToolOptions.Default;
        return defaults with
        {
            ShellTimeoutSeconds = Math.Clamp(
                preferences.ToolsBashTimeoutSeconds,
                ToolOptions.MinShellTimeoutSeconds,
                ToolOptions.MaxShellTimeoutSeconds),
            // The complete output of a command is kept on disk in full; this in-memory cap only bounds what the answer
            // carries, so it is derived from the one inline budget the user edits rather than being a second dial.
            ShellCaptureBytes = CaptureBytes(preferences),
            // One number for the inline answer budget: the read tool caps at it, and the loop spills anything longer (ls/
            // find/shell included) at the same point, so the user edits one setting instead of two that can disagree.
            ReadMaxChars = ReadMaxChars(preferences),
            IgnoredDirectories = ToolOptions.ParseIgnoredDirectories(preferences.ToolsIgnoredDirectories),
            ShellPath = Empty(preferences.ToolsShellPath),
            RipgrepPath = Empty(preferences.ToolsRipgrepPath),
        };
    }

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// The inline answer budget this session's tools page at: <c>chatArtifactSpillChars</c> inside the tool's own hard limits.
    /// One expression, because three readers need the same number - the tools above, the loop's spill threshold (the same
    /// preference, read at host build) and the floor of a script's inner result bound.
    /// </summary>
    public static int ReadMaxChars(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return Math.Clamp(
            preferences.ChatArtifactSpillChars,
            ToolOptions.MinReadMaxChars,
            ToolOptions.MaxReadMaxChars);
    }
    /// <summary>
    /// How much of one command's output is buffered in memory, derived from the inline budget: 16 times it (a build log worth
    /// keeping is far longer than one answer), clamped to [256 KiB, 4 MiB] so a tiny budget still keeps a usable tail and a
    /// huge one cannot multiply the buffer of eight concurrent commands.
    /// </summary>
    internal static int CaptureBytes(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var inline = ReadMaxChars(preferences);
        return Math.Clamp(inline * 16, 256 * 1024, ToolOptions.MaxShellCaptureBytes);
    }

}
