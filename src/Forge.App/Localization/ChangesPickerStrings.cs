#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ChangesPickerStrings
{
    /// <summary>"第 14:05 轮": a turn is named by when it started.</summary>
    public static string TurnTitle(DateTimeOffset startedAt) =>
        ChangesPickerTurnTitle(startedAt.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>"上一轮 · 3 个文件", or the bare "上一轮" while the file count is not known yet.</summary>
    public static string LatestTurnShortcut(int? fileCount) =>
        fileCount is { } count
            ? ChangesPickerLatestTurnShortcut(FileCount(count))
            : ChangesPickerLatestTurn;

    /// <summary>"3 个文件" (shares the changes summary's plural forms).</summary>
    public static string FileCount(int count) =>
        InspectorStrings.ChangesSummaryFilesText(count).Resolve();

    /// <summary>"3 个文件 · 3 天前", or only the age while the count is unknown.</summary>
    public static string TurnSubtitle(int? fileCount, DateTimeOffset at, DateTimeOffset now) =>
        fileCount is { } count
            ? ChangesPickerSubtitle(FileCount(count), RelativeTime(at, now))
            : RelativeTime(at, now);

    /// <summary>"abc1234 · 3 天前".</summary>
    public static string CommitSubtitle(string shortSha, DateTimeOffset at, DateTimeOffset now) =>
        ChangesPickerSubtitle(shortSha, RelativeTime(at, now));

    /// <summary>The age of <paramref name="at"/> as of <paramref name="now"/>, in the largest whole unit.</summary>
    public static string RelativeTime(DateTimeOffset at, DateTimeOffset now)
    {
        var elapsed = now - at;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return ChangesPickerAgoNow;
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            return Ago(ChangesPickerAgoMinutes, (long)elapsed.TotalMinutes);
        }

        if (elapsed < TimeSpan.FromDays(1))
        {
            return Ago(ChangesPickerAgoHours, (long)elapsed.TotalHours);
        }

        var days = (long)elapsed.TotalDays;
        if (days < 30)
        {
            return Ago(ChangesPickerAgoDays, days);
        }

        return days < 365 ? Ago(ChangesPickerAgoMonths, days / 30) : Ago(ChangesPickerAgoYears, days / 365);
    }

    /// <summary>The plural form of one unit: the accessor formats its own count.</summary>
    private static string Ago(Func<long, string> form, long count) => form(count);

}