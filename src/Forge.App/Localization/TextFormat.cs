using System.Globalization;

namespace Forge.App.Localization;

/// <summary>
/// Formatting shared by every table: numbers, clock times and elapsed time use the current language's format package, so a
/// language that groups differently or writes the clock differently says so in its own <c>&lt;tag&gt;.resx</c>. Identifiers
/// (process ids, line numbers) never go through <see cref="Number(long)"/> because they must not be grouped.
/// <para>Prices stay in US dollars: a currency is not part of a language.</para>
/// </summary>
internal static class TextFormat
{
    /// <summary>Shown instead of a value the provider did not report.</summary>
    public const string None = "—";

    /// <summary>Grouped count in the current language: <c>49,712</c>.</summary>
    public static string Number(long value) => value.ToString("N0", Loc.Instance.NumberFormat);

    /// <summary>A count the provider may not have reported; <see cref="None"/> when it did not.</summary>
    public static string Number(long? value) => value is { } known ? Number(known) : None;

    /// <summary>An identifier: never grouped (<c>49712</c>).</summary>
    public static string Id(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A commit id as shown in the UI: its first 10 characters, unchanged when it is shorter.</summary>
    public static string ShortSha(string sha) => sha.Length > 10 ? sha[..10] : sha;

    /// <summary>Local wall-clock time in the current language's pattern: <c>12:30:45</c>.</summary>
    public static string Clock(DateTimeOffset at) =>
        at.ToLocalTime().ToString(Loc.Instance.Language.ClockPattern, CultureInfo.InvariantCulture);

    /// <summary>Local month-day and minute in the current language's pattern: <c>11-05 12:30</c>.</summary>
    public static string ShortStamp(DateTimeOffset at) =>
        at.ToLocalTime().ToString(Loc.Instance.Language.ShortStampPattern, CultureInfo.InvariantCulture);

    /// <summary>A diagnostic git may not have given; it shows as a dash then.</summary>
    public static string Reason(string? reason) => string.IsNullOrWhiteSpace(reason) ? "-" : reason;

    /// <summary>59.95 s: from here the one-decimal seconds would display as 60.0, so it switches to minutes.</summary>
    private const long MinuteRoundsUpTicks = 599_500_000;

    /// <summary>
    /// Elapsed time in the current language: under a minute <c>4.2 秒</c> / <c>4.2s</c>, otherwise
    /// <c>3 分 05 秒</c> / <c>3m 05s</c>. The branch is decided on the value as displayed (rounded to 0.1 s), so 59.96 s is
    /// <c>1m 00s</c>, never 60.0s; the minutes branch truncates seconds, so it can never show 60.
    /// </summary>
    public static string Elapsed(TimeSpan elapsed)
    {
        long ticks = elapsed.Ticks;
        if (ticks < MinuteRoundsUpTicks)
        {
            return FormatStrings.FormatElapsedSeconds(elapsed.TotalSeconds.ToString("0.0", Loc.Instance.NumberFormat));
        }

        // [59.95 s, 60 s) displays as exactly one minute; beyond that minutes and seconds are truncated.
        bool roundedUp = ticks < TimeSpan.TicksPerMinute;
        return FormatStrings.FormatElapsedMinutesSeconds(
            roundedUp ? "1" : ((long)elapsed.TotalMinutes).ToString(CultureInfo.InvariantCulture),
            roundedUp ? "00" : elapsed.Seconds.ToString("00", CultureInfo.InvariantCulture));
    }
}
