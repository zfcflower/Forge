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
            // One number for the inline answer budget: the read tool caps at it, and the loop spills anything longer (ls/
            // find/shell included) at the same point, so the user edits one setting instead of two that can disagree.
            ReadMaxBytes = ReadMaxBytes(preferences),
            IgnoredDirectories = ToolOptions.ParseIgnoredDirectories(preferences.ToolsIgnoredDirectories),
            ShellPath = Empty(preferences.ToolsShellPath),
            RipgrepPath = Empty(preferences.ToolsRipgrepPath),
        };
    }

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// The inline answer budget this session's tools page at: <c>chatArtifactSpillBytes</c> inside the tool's own hard limits.
    /// One expression, because three readers need the same number - the tools above, the loop's spill threshold (the same
    /// preference, read at host build) and the floor of a script's inner result bound.
    /// </summary>
    public static int ReadMaxBytes(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return Math.Clamp(
            preferences.ChatArtifactSpillBytes,
            ToolOptions.MinReadMaxBytes,
            ToolOptions.MaxReadMaxBytes);
    }

}
