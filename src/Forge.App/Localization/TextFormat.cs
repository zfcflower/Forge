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
    /// The unit a duration is printed in: the largest one the value fills, so a reading never has to be decoded as a number
    /// alone. <see cref="Duration"/> and <see cref="Elapsed"/> are the two renderings of this one decision - the compact unit
    /// letters used by every reading and table cell, and the localized unit words used inside prose.
    /// </summary>
    internal enum DurationUnit
    {
        Milliseconds,
        Seconds,
        Minutes,
        Hours,
        Days,
    }

    /// <summary>
    /// One duration split into the unit it is printed in: <paramref name="Major"/> is whole milliseconds/seconds/minutes/
    /// hours/days (the last digit of the seconds unit being fractional), <paramref name="Minor"/> is the zero-padded digit of
    /// the next smaller unit (seconds under minutes, minutes under hours, hours under days).
    /// </summary>
    internal readonly record struct DurationReading(DurationUnit Unit, long Major, long Minor, double Seconds);

    /// <summary>
    /// Zero-allocation value key matching the exact string <see cref="Duration"/> produces, so live clocks and label
    /// caches can detect whether the printed duration changed without formatting a string.
    /// </summary>
    internal readonly record struct DurationStamp(DurationUnit Unit, long Major, long Minor);

    /// <summary>Returns the exact display key for <see cref="Duration(TimeSpan)"/> without allocating.</summary>
    internal static DurationStamp DurationStampOf(TimeSpan elapsed)
    {
        var reading = Read(elapsed);
        return reading.Unit switch
        {
            DurationUnit.Milliseconds => new(DurationUnit.Milliseconds, reading.Major, 0),
            DurationUnit.Seconds => new(DurationUnit.Seconds, (long)Math.Round(reading.Seconds * 10), 0),
            _ => new(reading.Unit, reading.Major, reading.Minor),
        };
    }

    /// <summary>
    /// Picks the unit: <c>320ms</c>, <c>4.2s</c>, <c>3m 05s</c>, <c>2h 41m</c>, <c>3d 04h</c>. A tier boundary is decided on
    /// the value as displayed, so 59.96 s is <c>1m 00s</c> and never a rounded <c>60.0s</c>; the compound tiers truncate the
    /// smaller unit, so it can never show 60 of it either.
    /// </summary>
    internal static DurationReading Read(TimeSpan elapsed)
    {
        var ticks = Math.Max(0, elapsed.Ticks);
        if (ticks < TimeSpan.TicksPerSecond)
        {
            var milliseconds = (long)Math.Round(ticks / (double)TimeSpan.TicksPerMillisecond);
            if (milliseconds < 1000)
            {
                return new(DurationUnit.Milliseconds, milliseconds, 0, 0);
            }

            // 999.6 ms rounds to 1000: that is a second as displayed, so it is printed in the next tier instead of "1000ms".
            ticks = TimeSpan.TicksPerSecond;
        }

        if (ticks < MinuteRoundsUpTicks)
        {
            return new(DurationUnit.Seconds, 0, 0, ticks / (double)TimeSpan.TicksPerSecond);
        }

        if (ticks < TimeSpan.TicksPerHour)
        {
            // [59.95 s, 60 s) displays as exactly one minute; beyond that minutes and seconds are truncated.
            var roundedUp = ticks < TimeSpan.TicksPerMinute;
            return new(
                DurationUnit.Minutes,
                roundedUp ? 1 : ticks / TimeSpan.TicksPerMinute,
                roundedUp ? 0 : (ticks % TimeSpan.TicksPerMinute) / TimeSpan.TicksPerSecond,
                0);
        }

        return ticks < TimeSpan.TicksPerDay
            ? new(DurationUnit.Hours, ticks / TimeSpan.TicksPerHour, (ticks % TimeSpan.TicksPerHour) / TimeSpan.TicksPerMinute, 0)
            : new(DurationUnit.Days, ticks / TimeSpan.TicksPerDay, (ticks % TimeSpan.TicksPerDay) / TimeSpan.TicksPerHour, 0);
    }

    /// <summary>
    /// A duration as every reading prints it: the compact unit letters, one string in every language, so a column of these
    /// lines lines up and a segment label stays short. <c>320ms</c>, <c>4.2s</c>, <c>3m 05s</c>, <c>2h 41m</c>, <c>3d 04h</c>.
    /// </summary>
    public static string Duration(TimeSpan elapsed)
    {
        var stamp = DurationStampOf(elapsed);
        Span<char> buffer = stackalloc char[32];
        int written;
        switch (stamp.Unit)
        {
            case DurationUnit.Milliseconds:
                stamp.Major.TryFormat(buffer, out written, default, CultureInfo.InvariantCulture);
                buffer[written++] = 'm';
                buffer[written++] = 's';
                return new string(buffer[..written]);
            case DurationUnit.Seconds:
                (stamp.Major / 10).TryFormat(buffer, out written, default, CultureInfo.InvariantCulture);
                buffer[written++] = '.';
                buffer[written++] = (char)('0' + (stamp.Major % 10));
                buffer[written++] = 's';
                return new string(buffer[..written]);
            case DurationUnit.Minutes:
                return FormatCompound(buffer, stamp.Major, 'm', stamp.Minor, 's');
            case DurationUnit.Hours:
                return FormatCompound(buffer, stamp.Major, 'h', stamp.Minor, 'm');
            default:
                return FormatCompound(buffer, stamp.Major, 'd', stamp.Minor, 'h');
        }
    }

    private static string FormatCompound(Span<char> buffer, long major, char majorUnit, long minor, char minorUnit)
    {
        major.TryFormat(buffer, out var written, default, CultureInfo.InvariantCulture);
        buffer[written++] = majorUnit;
        buffer[written++] = ' ';
        buffer[written++] = (char)('0' + (minor / 10));
        buffer[written++] = (char)('0' + (minor % 10));
        buffer[written++] = minorUnit;
        return new string(buffer[..written]);
    }

    /// <summary>
    /// Elapsed time in the current language, the prose rendering of <see cref="Read"/>: <c>320 毫秒</c>, <c>4.2 秒</c>,
    /// <c>3 分 05 秒</c>, <c>2 小时 41 分</c>, <c>3 天 04 小时</c>.
    /// </summary>
    public static string Elapsed(TimeSpan elapsed)
    {
        var reading = Read(elapsed);
        return reading.Unit switch
        {
            DurationUnit.Milliseconds => FormatStrings.FormatElapsedMilliseconds(
                reading.Major.ToString(CultureInfo.InvariantCulture)),
            DurationUnit.Seconds => FormatStrings.FormatElapsedSeconds(
                reading.Seconds.ToString("0.0", Loc.Instance.NumberFormat)),
            DurationUnit.Minutes => FormatStrings.FormatElapsedMinutesSeconds(
                reading.Major.ToString(CultureInfo.InvariantCulture),
                reading.Minor.ToString("00", CultureInfo.InvariantCulture)),
            DurationUnit.Hours => FormatStrings.FormatElapsedHoursMinutes(
                reading.Major.ToString(CultureInfo.InvariantCulture),
                reading.Minor.ToString("00", CultureInfo.InvariantCulture)),
            _ => FormatStrings.FormatElapsedDaysHours(
                reading.Major.ToString(CultureInfo.InvariantCulture),
                reading.Minor.ToString("00", CultureInfo.InvariantCulture)),
        };
    }
}
