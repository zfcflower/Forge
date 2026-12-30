using System.Globalization;
using Forge.Abstractions;
using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

/// <summary>Presentation text shared by the automation runtime, the workbench and the settings page.</summary>
internal static class ForgeAutomationText
{
    public static string DisplayName(string automationId, string name) => automationId switch
    {
        BuiltInAutomations.QuotaResume => Loc.Instance["automations.builtin.quotaResume"],
        BuiltInAutomations.CiChain => Loc.Instance["automations.builtin.ciChain"],
        BuiltInAutomations.SessionWatch => Loc.Instance["automations.builtin.sessionWatch"],
        BuiltInAutomations.ModelCatalogRefresh => Loc.Instance["automations.builtin.modelCatalog"],
        BuiltInAutomations.Housekeeping => Loc.Instance["automations.builtin.housekeeping"],
        _ => name,
    };

    /// <summary>Time left until a quota resume, rounded up to the minute: "shortly", "in about 5 min", "in about 2 h 05 min".</summary>
    public static string BannerRemaining(TimeSpan left)
    {
        if (left <= TimeSpan.FromSeconds(30))
        {
            return Loc.Instance["automations.banner.soon"];
        }

        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        return minutes < 60
            ? Loc.Instance.Format("automations.banner.inMinutes", minutes.ToString(CultureInfo.InvariantCulture))
            : Loc.Instance.Format(
                "automations.banner.inHours",
                (minutes / 60).ToString(CultureInfo.InvariantCulture),
                (minutes % 60).ToString("00", CultureInfo.InvariantCulture));
    }

    /// <summary>The session banner for an active run; the quota countdown is relative to <paramref name="now"/>.</summary>
    public static string Banner(AutomationRun run, DateTimeOffset now)
    {
        var name = DisplayName(run.AutomationId, run.AutomationName);
        return run.Status switch
        {
            AutomationRunStatus.WaitingQuota when run.ResumeAt is { } at =>
                Loc.Instance.Format("automations.banner.waitingQuota", TextFormat.ShortStamp(at), BannerRemaining(at - now)),
            AutomationRunStatus.WaitingQuota => Loc.Instance["automations.banner.waitingQuotaProbe"],
            AutomationRunStatus.WaitingIdle => Loc.Instance.Format("automations.banner.waitingIdle", name),
            _ => Loc.Instance.Format("automations.banner.running", name),
        };
    }
}
