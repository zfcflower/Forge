using Forge.App.Agents;

namespace Forge.App.Localization;

internal static partial class CompactionStrings
{
    public static string SettingsTitle => CompactionSettingsTitle;

    public static string SettingsEnabled => CompactionSettingsEnabled;

    public static string SettingsTrigger => CompactionSettingsTrigger;

    public static string SettingsTriggerHint => CompactionSettingsTriggerHint;

    public static string SettingsTarget => CompactionSettingsTarget;

    public static string SettingsTargetHint => CompactionSettingsTargetHint;

    public static string SettingsHint => CompactionSettingsHint;

    public static string SettingsBudget => CompactionSettingsBudget;

    public static string SettingsBudgetHint => CompactionSettingsBudgetHint;

    public static string SettingsKeepRecent => CompactionSettingsKeepRecent;

    public static string SettingsKeepRecentHint => CompactionSettingsKeepRecentHint;

    public static string SettingsKeepRecentInvalid =>
        CompactionSettingsKeepRecentInvalid(CompactionSettings.MinKeepRecentTokens, CompactionSettings.MaxKeepRecentTokens);

    public static string SettingsEmergency => CompactionSettingsEmergency;

    public static string SettingsEmergencyHint => CompactionSettingsEmergencyHint;

    public static string SettingsEmergencyInvalid => CompactionSettingsEmergencyInvalid;

    public static string SettingsTriggerInvalid => CompactionSettingsTriggerInvalid(50, 95);

    public static string SettingsTargetInvalid => CompactionSettingsTargetInvalid;

    public static string SettingsSaveFailed(string message) => CompactionSettingsSaveFailed(message);

    /// <summary>Transcript notice: automatic summarization stopped because the window stayed above the line.</summary>
    public static LocText Stalled(int contextTokens, int triggerTokens) =>
        CompactionStalledText(TextFormat.Number(contextTokens), TextFormat.Number(triggerTokens));

    /// <summary>Transcript notice: nothing can be dropped below the line, so no summarizer request was made.</summary>
    public static LocText Blocked(int contextTokens, int triggerTokens) =>
        CompactionBlockedText(TextFormat.Number(contextTokens), TextFormat.Number(triggerTokens));

    public static LocText Nothing() => CompactionManualNothingText();

    public static LocText Busy() => CompactionManualBusyText();

    public static LocText Failed(string message) => CompactionManualFailedText(message);
}
