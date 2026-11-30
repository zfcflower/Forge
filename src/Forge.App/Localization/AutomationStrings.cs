#nullable enable
using Forge.Abstractions;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class AutomationStrings
{
    /// <summary>The shown name of an automation: built-ins are localized, user definitions keep their own name.</summary>
    public static string DisplayName(string automationId, string name) => automationId switch
    {
        BuiltInAutomations.QuotaResume => AutomationsBuiltinQuotaResume,
        BuiltInAutomations.CiChain => AutomationsBuiltinCiChain,
        BuiltInAutomations.SessionWatch => AutomationsBuiltinSessionWatch,
        BuiltInAutomations.ModelCatalogRefresh => AutomationsBuiltinModelCatalog,
        BuiltInAutomations.Housekeeping => AutomationsBuiltinHousekeeping,
        _ => name,
    };

    /// <summary>The description of a built-in; null for a user definition.</summary>
    public static string? BuiltInDescription(string automationId) => automationId switch
    {
        BuiltInAutomations.QuotaResume => AutomationsBuiltinQuotaResumeDescription,
        BuiltInAutomations.CiChain => AutomationsBuiltinCiChainDescription,
        BuiltInAutomations.SessionWatch => AutomationsBuiltinSessionWatchDescription,
        BuiltInAutomations.ModelCatalogRefresh => AutomationsBuiltinModelCatalogDescription,
        BuiltInAutomations.Housekeeping => AutomationsBuiltinHousekeepingDescription,
        _ => null,
    };

    public static string CiRefusal(Forge.App.Automations.CiPushRefusal refusal, string branch) => refusal switch
    {
        Forge.App.Automations.CiPushRefusal.DetachedHead => AutomationsCiRefuseDetached,
        Forge.App.Automations.CiPushRefusal.BranchMismatch => AutomationsCiRefuseMismatch(branch),
        Forge.App.Automations.CiPushRefusal.NotDescended => AutomationsCiRefuseNotDescended(branch),
        Forge.App.Automations.CiPushRefusal.ProtectedBranch => AutomationsCiRefuseProtected(branch),
        _ => AutomationsCiRefuseHead,
    };

    /// <summary>Time left until a quota resume, rounded up to the minute: "shortly", "in about 5 min", "in about 2 h 05 min".</summary>
    public static string BannerRemaining(TimeSpan left)
    {
        if (left <= TimeSpan.FromSeconds(30))
        {
            return AutomationsBannerSoon;
        }

        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        return minutes < 60
            ? AutomationsBannerInMinutes(minutes.ToString(CultureInfo.InvariantCulture))
            : AutomationsBannerInHours(                (minutes / 60).ToString(CultureInfo.InvariantCulture),                 (minutes % 60).ToString("00", CultureInfo.InvariantCulture));
    }

    /// <summary>The session banner for an active run; the quota countdown is relative to <paramref name="now"/>.</summary>
    public static string Banner(AutomationRun run, DateTimeOffset now)
    {
        var name = DisplayName(run.AutomationId, run.AutomationName);
        return run.Status switch
        {
            AutomationRunStatus.WaitingQuota when run.ResumeAt is { } at => AutomationsBannerWaitingQuota(TextFormat.ShortStamp(at), BannerRemaining(at - now)),
            AutomationRunStatus.WaitingQuota => AutomationsBannerWaitingQuotaProbe,
            AutomationRunStatus.WaitingIdle => AutomationsBannerWaitingIdle(name),
            _ => AutomationsBannerRunning(name),
        };
    }

}