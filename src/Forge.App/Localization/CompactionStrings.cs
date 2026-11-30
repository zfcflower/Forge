#nullable enable
using Forge.App.Agents;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class CompactionStrings
{
    public static string SettingsKeepRecentTurnsHint =>
        CompactionSettingsKeepRecentTurnsHint(CompactionSettings.MinKeepRecentTurns, CompactionSettings.MaxKeepRecentTurns, CompactionSettings.DefaultKeepRecentTurns);

    public static string SettingsKeepRecentTurnsInvalid =>
        CompactionSettingsKeepRecentTurnsInvalid(            CompactionSettings.MinKeepRecentTurns,             CompactionSettings.MaxKeepRecentTurns);

    public static string SettingsTriggerInvalid => CompactionSettingsTriggerInvalid(50, 95);

    /// <summary>Transcript notice: nothing is left to fold and the context is still above the line.</summary>
    public static LocText Blocked(int contextTokens, int triggerTokens) =>
        CompactionBlockedText(TextFormat.Number(contextTokens), TextFormat.Number(triggerTokens));

}