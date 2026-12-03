using Forge.App.Preferences;

namespace Forge.App.Skills;

/// <summary>
/// Everything the skill preferences say, read once when a session host is built: the folders the user added, the names
/// switched off everywhere, and the per-collection sets. A snapshot rather than the live preferences, because the skill index
/// is bytes of a cached prompt prefix: a change applies to the next host or a reload.
/// </summary>
internal sealed record SkillPreferences(
    IReadOnlyList<string> Imports,
    IReadOnlyList<string> Disabled,
    IReadOnlyList<string> Sets)
{
    /// <summary>No added folders, nothing switched off: the state a runtime assembled without a settings store is in.</summary>
    public static SkillPreferences Default { get; } = new([], [], []);

    public static SkillPreferences From(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return new SkillPreferences(
            preferences.SkillImports,
            preferences.SkillsDisabled,
            preferences.SkillSets);
    }
}
