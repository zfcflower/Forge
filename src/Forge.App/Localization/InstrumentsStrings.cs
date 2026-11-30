#nullable enable
using Forge.Abstractions;
using Forge.App.ViewModels;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class InstrumentsStrings
{
    public static string QuotaOverageState(RateLimitStatus status) => status switch
    {
        RateLimitStatus.Allowed => SessionStripQuotaOverageAllowed,
        RateLimitStatus.AllowedWarning => SessionStripQuotaOverageWarning,
        RateLimitStatus.Rejected => SessionStripQuotaOverageRejected,
        _ => SessionStripQuotaOverageUnknown,
    };

    public static string QuotaWindowName(RateLimitWindow window) => window switch
    {
        RateLimitWindow.FiveHour => SessionStripQuotaFiveHourName,
        _ => SessionStripQuotaWeeklyName,
    };

    /// <summary>
    /// A countdown to a window reset, compact because the strip has one line: <c>47m</c>, <c>2h41m</c>, <c>3d</c>. Latin
    /// units in both languages on purpose — the strip is a readout, and these units are the ones people read on quota
    /// meters everywhere. Rounded up, so "soon" never means "already passed".
    /// </summary>
    public static string QuotaCountdown(TimeSpan left)
    {
        if (left <= TimeSpan.FromSeconds(5))
        {
            return SessionStripQuotaSoon;
        }

        // Seconds before minutes: a rate limit that rolls over in twelve seconds is exactly the case where "soon" would be the
        // least useful thing to print.
        var seconds = (long)Math.Ceiling(left.TotalSeconds);
        if (seconds < 90)
        {
            return seconds.ToString(CultureInfo.InvariantCulture) + "s";
        }

        if (left >= TimeSpan.FromDays(1))
        {
            return ((long)Math.Ceiling(left.TotalDays)).ToString(CultureInfo.InvariantCulture) + "d";
        }

        var minutes = (long)Math.Ceiling(left.TotalMinutes);
        return minutes < 60
            ? minutes.ToString(CultureInfo.InvariantCulture) + "m"
            : (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h"
              + (minutes % 60).ToString("00", CultureInfo.InvariantCulture) + "m";
    }

    /// <summary>Title of a built-in group (<see cref="Forge.Abstractions.ToolGroups"/>); an unknown group shows its id.</summary>
    public static string ToolsGroup(string group) => group switch
    {
        Forge.Abstractions.ToolGroups.Files => SettingsToolsGroupFiles,
        Forge.Abstractions.ToolGroups.Git => SettingsToolsGroupGit,
        Forge.Abstractions.ToolGroups.PullRequests => SettingsToolsGroupPr,
        Forge.Abstractions.ToolGroups.Web => SettingsToolsGroupWeb,
        Forge.Abstractions.ToolGroups.Session => SettingsToolsGroupSession,
        Forge.Abstractions.ToolGroups.Agents => SettingsToolsGroupAgents,
        Forge.Abstractions.ToolGroups.Retrieval => SettingsToolsGroupRetrieval,
        Forge.Abstractions.ToolGroups.Extensions => SettingsToolsGroupExtensions,
        _ => group,
    };

    public static string ToolsInventory(int plugins, int tools, int commands) =>
        SettingsToolsInventory(            TextFormat.Number(plugins),             TextFormat.Number(tools),             TextFormat.Number(commands));

}