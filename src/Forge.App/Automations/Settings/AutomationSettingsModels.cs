using System.Globalization;
using Forge.Abstractions;
using Forge.App.Localization;

namespace Forge.App.Automations.Settings;

/// <summary>Next fire times of a trigger (local clock), or why the trigger is invalid.</summary>
internal sealed record AutomationPreview(IReadOnlyList<DateTimeOffset> Next, string? Error);

/// <summary>A project the editor can pick; only repository projects can host a fixed fork or a CI auto-push switch.</summary>
internal sealed record AutomationProjectChoice(string Id, string Name, bool IsRepository);

/// <summary>An active root session a Scout run can attach to.</summary>
internal sealed record AutomationSessionChoice(string Id, string Title, string? ProjectName)
{
    public string Display => string.IsNullOrEmpty(ProjectName) ? Title : Title + " - " + ProjectName;
}

/// <summary>Human text for triggers, statuses and times; shared by the list, the run history and the editor.</summary>
internal static class AutomationText
{
    internal const string TimeFormat = "yyyy-MM-dd HH:mm";

    /// <summary>Built-ins that only ever run from an event and need a target, so "run now" does not apply.</summary>
    public static bool IsEventOnly(string automationId) =>
        automationId is BuiltInAutomations.QuotaResume or BuiltInAutomations.CiChain or BuiltInAutomations.SessionWatch;

    public static string DisplayName(AutomationDefinition definition) => definition.Id switch
    {
        BuiltInAutomations.QuotaResume => AutomationSettingsStrings.AutomationsSettingsBuiltinQuotaResume,
        BuiltInAutomations.CiChain => AutomationSettingsStrings.AutomationsSettingsBuiltinCiChain,
        BuiltInAutomations.SessionWatch => AutomationSettingsStrings.AutomationsSettingsBuiltinSessionWatch,
        BuiltInAutomations.ModelCatalogRefresh => AutomationSettingsStrings.AutomationsSettingsBuiltinModelCatalog,
        BuiltInAutomations.Housekeeping => AutomationSettingsStrings.AutomationsSettingsBuiltinHousekeeping,
        _ => definition.Name,
    };

    public static string Time(AutomationTime time) =>
        time.Hour.ToString("00", CultureInfo.InvariantCulture) + ":" + time.Minute.ToString("00", CultureInfo.InvariantCulture);

    public static string Moment(DateTimeOffset moment) => moment.ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture);

    public static string DayName(DayOfWeek day) => Loc.Instance[day switch
    {
        DayOfWeek.Monday => AutomationSettingsStrings.Keys.AutomationsSettingsDayMon,
        DayOfWeek.Tuesday => AutomationSettingsStrings.Keys.AutomationsSettingsDayTue,
        DayOfWeek.Wednesday => AutomationSettingsStrings.Keys.AutomationsSettingsDayWed,
        DayOfWeek.Thursday => AutomationSettingsStrings.Keys.AutomationsSettingsDayThu,
        DayOfWeek.Friday => AutomationSettingsStrings.Keys.AutomationsSettingsDayFri,
        DayOfWeek.Saturday => AutomationSettingsStrings.Keys.AutomationsSettingsDaySat,
        _ => AutomationSettingsStrings.Keys.AutomationsSettingsDaySun,
    }];

    /// <summary>Monday first, the way a week reads in a settings page.</summary>
    public static readonly DayOfWeek[] WeekOrder =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday,
        DayOfWeek.Sunday,
    ];

    public static string Summarize(AutomationTrigger trigger)
    {
        var loc = Loc.Instance;
        var times = string.Join(", ", trigger.Times.Select(Time));
        switch (trigger.Kind)
        {
            case AutomationTriggerKind.Hourly:
                var minute = trigger.Minute.ToString(CultureInfo.InvariantCulture);
                return trigger.IntervalHours <= 1
                    ? loc.Format(AutomationSettingsStrings.Keys.AutomationsSettingsTriggerHourlyOne, minute)
                    : loc.Format(AutomationSettingsStrings.Keys.AutomationsSettingsTriggerHourlyMany, trigger.IntervalHours.ToString(CultureInfo.InvariantCulture), minute);
            case AutomationTriggerKind.Daily:
                return loc.Format(AutomationSettingsStrings.Keys.AutomationsSettingsTriggerDaily, times);
            case AutomationTriggerKind.Weekly:
                var days = string.Join(
                    loc[AutomationSettingsStrings.Keys.AutomationsSettingsDaySeparator],
                    WeekOrder.Where(trigger.Days.Contains).Select(DayName));
                return loc.Format(AutomationSettingsStrings.Keys.AutomationsSettingsTriggerWeekly, days, times);
            default:
                return loc.Format(AutomationSettingsStrings.Keys.AutomationsSettingsTriggerCron, trigger.Cron ?? string.Empty);
        }
    }

    /// <summary>All triggers of a definition joined, or "manual only" / "event-driven" when it has none.</summary>
    public static string Summarize(AutomationDefinition definition)
    {
        if (definition.Triggers.Count == 0)
        {
            return IsEventOnly(definition.Id)
                ? AutomationSettingsStrings.AutomationsSettingsTriggerEvent
                : AutomationSettingsStrings.AutomationsSettingsTriggerManual;
        }

        return string.Join("; ", definition.Triggers.Select(Summarize));
    }

    public static string Status(AutomationRunStatus status) => Loc.Instance[status switch
    {
        AutomationRunStatus.Running => AutomationSettingsStrings.Keys.AutomationsSettingsStatusRunning,
        AutomationRunStatus.WaitingIdle => AutomationSettingsStrings.Keys.AutomationsSettingsStatusWaitingIdle,
        AutomationRunStatus.WaitingQuota => AutomationSettingsStrings.Keys.AutomationsSettingsStatusWaitingQuota,
        AutomationRunStatus.Completed => AutomationSettingsStrings.Keys.AutomationsSettingsStatusCompleted,
        AutomationRunStatus.Failed => AutomationSettingsStrings.Keys.AutomationsSettingsStatusFailed,
        AutomationRunStatus.Cancelled => AutomationSettingsStrings.Keys.AutomationsSettingsStatusCancelled,
        AutomationRunStatus.Interrupted => AutomationSettingsStrings.Keys.AutomationsSettingsStatusInterrupted,
        _ => AutomationSettingsStrings.Keys.AutomationsSettingsStatusSkipped,
    }];

    public static string Source(AutomationTriggerSource source) => Loc.Instance[source switch
    {
        AutomationTriggerSource.Schedule => AutomationSettingsStrings.Keys.AutomationsSettingsSourceSchedule,
        AutomationTriggerSource.CatchUp => AutomationSettingsStrings.Keys.AutomationsSettingsSourceCatchUp,
        AutomationTriggerSource.Manual => AutomationSettingsStrings.Keys.AutomationsSettingsSourceManual,
        AutomationTriggerSource.Event => AutomationSettingsStrings.Keys.AutomationsSettingsSourceEvent,
        _ => AutomationSettingsStrings.Keys.AutomationsSettingsSourceChain,
    }];
}
