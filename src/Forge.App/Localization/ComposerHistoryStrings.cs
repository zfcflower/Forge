#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ComposerHistoryStrings
{
    /// <summary>
    /// A message's age as the row shows it: "just now" inside a minute, minutes inside the hour, the wall clock for anything
    /// earlier the same day, "yesterday + clock", and the short date beyond that - so the newest rows read as an age and the
    /// old ones as a timestamp.
    /// </summary>
    public static string Relative(DateTimeOffset at, DateTimeOffset? now = null)
    {
        var local = at.ToLocalTime();
        var today = (now ?? DateTimeOffset.Now).ToLocalTime();
        var age = today - local;
        if (age < TimeSpan.FromMinutes(1) && age > TimeSpan.FromMinutes(-1))
        {
            return SessionHistoryJustNow;
        }

        if (local.Date == today.Date)
        {
            return age < TimeSpan.FromHours(1)
                ? SessionHistoryMinutesAgo(Math.Max(1, (int)age.TotalMinutes))
                : TextFormat.Clock(at)[..5];
        }

        return local.Date == today.Date.AddDays(-1)
            ? SessionHistoryYesterday(TextFormat.Clock(at)[..5])
            : TextFormat.ShortStamp(at);
    }

}