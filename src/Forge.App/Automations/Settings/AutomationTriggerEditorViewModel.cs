using System.Collections.ObjectModel;
using System.Globalization;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Automations.Settings;

/// <summary>One weekday check box of a weekly trigger.</summary>
internal sealed class AutomationDayToggleViewModel : ObservableObject
{
    private readonly Action changed;
    private bool isChecked;

    public AutomationDayToggleViewModel(DayOfWeek day, bool isChecked, Action changed)
    {
        Day = day;
        this.isChecked = isChecked;
        this.changed = changed;
    }

    public DayOfWeek Day { get; }

    public string Label => AutomationText.DayName(Day);

    public bool IsChecked
    {
        get => isChecked;
        set
        {
            if (Set(ref isChecked, value))
            {
                changed();
            }
        }
    }
}

/// <summary>
/// One trigger row of the editor: a kind and the text fields of that kind. <see cref="TryBuild"/> validates the fields and
/// produces the <see cref="AutomationTrigger"/>; cron syntax itself is validated by the engine's preview.
/// </summary>
internal sealed class AutomationTriggerEditorViewModel : NotifyingObject
{
    private static readonly AutomationTriggerKind[] Kinds =
        [AutomationTriggerKind.Hourly, AutomationTriggerKind.Daily, AutomationTriggerKind.Weekly, AutomationTriggerKind.Cron];

    private static readonly char[] TimeSeparators = [',', ';', ' '];

    /// <summary>The hourly trigger's bounds, and the one source of them: the two number fields take them as
    /// <c>Minimum</c>/<c>Maximum</c> and <see cref="TryBuild"/> re-checks against them, so the field's range and the saved
    /// value can never disagree (Forge.Abstractions/Automations.cs states the same 1-12 / 0-59 for the wire shape).</summary>
    public const int MinIntervalHours = 1;
    public const int MaxIntervalHours = 12;
    public const int MinMinute = 0;
    public const int MaxMinute = 59;

    /// <summary>The same four bounds in the type a number field takes them in (<c>Minimum</c>/<c>Maximum</c> are
    /// <c>decimal</c>). Spelled out rather than handing the view the domain's <c>int</c>, which would leave the widening to
    /// the XAML layer.</summary>
    public static decimal MinIntervalHoursBound => MinIntervalHours;

    public static decimal MaxIntervalHoursBound => MaxIntervalHours;

    public static decimal MinMinuteBound => MinMinute;

    public static decimal MaxMinuteBound => MaxMinute;

    private readonly Action changed;
    private AutomationTriggerKind kind;
    private decimal? interval = MinIntervalHours;
    private decimal? minute = MinMinute;
    private string timesText = "09:00";
    private string cronText = string.Empty;

    public AutomationTriggerEditorViewModel(AutomationTrigger? source, Action changed, Action<AutomationTriggerEditorViewModel> remove)
    {
        this.changed = changed;
        var days = source?.Days ?? [];
        Days = [.. AutomationText.WeekOrder.Select(day => new AutomationDayToggleViewModel(day, days.Contains(day), changed))];
        kind = source?.Kind ?? AutomationTriggerKind.Daily;
        if (source is not null)
        {
            interval = source.IntervalHours;
            minute = source.Minute;
            timesText = string.Join(", ", source.Times.Select(AutomationText.Time));
            cronText = source.Cron ?? string.Empty;
        }
        else
        {
            foreach (var day in Days.Where(static d => d.Day is >= DayOfWeek.Monday and <= DayOfWeek.Friday))
            {
                day.IsChecked = false;
            }
        }

        RemoveCommand = new RelayCommand(() => remove(this));
    }

    public RelayCommand RemoveCommand { get; }

    public string RemoveText => AutomationSettingsStrings.AutomationsSettingsEditorRemoveTrigger;

    public ObservableCollection<AutomationDayToggleViewModel> Days { get; }

    public IReadOnlyList<string> KindOptions { get; } =
    [
        AutomationSettingsStrings.AutomationsSettingsEditorKindHourly,
        AutomationSettingsStrings.AutomationsSettingsEditorKindDaily,
        AutomationSettingsStrings.AutomationsSettingsEditorKindWeekly,
        AutomationSettingsStrings.AutomationsSettingsEditorKindCron,
    ];

    public AutomationTriggerKind Kind
    {
        get => kind;
        set
        {
            if (SetAndNotify(ref kind, value, nameof(KindIndex)))
            {
                OnPropertyChanged(nameof(IsHourly));
                OnPropertyChanged(nameof(ShowsTimes));
                OnPropertyChanged(nameof(IsWeekly));
                OnPropertyChanged(nameof(IsCron));
                changed();
            }
        }
    }

    /// <summary>The combo box position of <see cref="Kind"/>.</summary>
    public int KindIndex
    {
        get => Array.IndexOf(Kinds, kind);
        set
        {
            if (value >= 0 && value < Kinds.Length)
            {
                Kind = Kinds[value];
            }
        }
    }

    public bool IsHourly => kind == AutomationTriggerKind.Hourly;

    public bool ShowsTimes => kind is AutomationTriggerKind.Daily or AutomationTriggerKind.Weekly;

    public bool IsWeekly => kind == AutomationTriggerKind.Weekly;

    public bool IsCron => kind == AutomationTriggerKind.Cron;

    /// <summary>Every how many hours, for the hourly kind. A number field: <c>null</c> is an empty box, which cannot be saved.</summary>
    public decimal? Interval
    {
        get => interval;
        set
        {
            if (Set(ref interval, IntegerField.Of(value)))
            {
                changed();
            }
        }
    }

    /// <summary>The minute past the hour, for the hourly kind; empty cannot be saved.</summary>
    public decimal? Minute
    {
        get => minute;
        set
        {
            if (Set(ref minute, IntegerField.Of(value)))
            {
                changed();
            }
        }
    }

    public string TimesText
    {
        get => timesText;
        set
        {
            if (Set(ref timesText, value ?? string.Empty))
            {
                changed();
            }
        }
    }

    public string CronText
    {
        get => cronText;
        set
        {
            if (Set(ref cronText, value ?? string.Empty))
            {
                changed();
            }
        }
    }

    /// <summary>Validates the fields of the current kind; <c>null</c> trigger plus the reason when something is wrong.</summary>
    public (AutomationTrigger? Trigger, string? Error) TryBuild()
    {
        var loc = Loc.Instance;
        switch (kind)
        {
            case AutomationTriggerKind.Hourly:
                // A number field's range is the control's (Minimum/Maximum), so what is left to decide here is only whether
                // the box has a number at all - and the range check keeps the value correct even if a caller ever builds this
                // row without the two bounds.
                if (Interval is not { } intervalHours || intervalHours is < MinIntervalHours or > MaxIntervalHours)
                {
                    return (null, loc[AutomationSettingsStrings.Keys.AutomationsSettingsErrorInterval]);
                }

                if (Minute is not { } minuteOfHour || minuteOfHour is < MinMinute or > MaxMinute)
                {
                    return (null, loc[AutomationSettingsStrings.Keys.AutomationsSettingsErrorMinute]);
                }

                return (new AutomationTrigger(kind) { IntervalHours = (int)intervalHours, Minute = (int)minuteOfHour }, null);

            case AutomationTriggerKind.Daily:
            case AutomationTriggerKind.Weekly:
                var times = ParseTimes(TimesText, out var badTime);
                if (badTime is not null)
                {
                    return (null, loc.Format(AutomationSettingsStrings.Keys.AutomationsSettingsErrorTime, badTime));
                }

                if (times.Count == 0)
                {
                    return (null, loc[AutomationSettingsStrings.Keys.AutomationsSettingsErrorNeedTime]);
                }

                if (kind == AutomationTriggerKind.Daily)
                {
                    return (new AutomationTrigger(kind) { Times = times }, null);
                }

                var days = Days.Where(static d => d.IsChecked).Select(static d => d.Day).ToList();
                return days.Count == 0
                    ? (null, loc[AutomationSettingsStrings.Keys.AutomationsSettingsErrorNeedDay])
                    : (new AutomationTrigger(kind) { Times = times, Days = days }, null);

            default:
                var cron = CronText.Trim();
                return cron.Length == 0
                    ? (null, loc[AutomationSettingsStrings.Keys.AutomationsSettingsErrorNeedCron])
                    : (new AutomationTrigger(kind) { Cron = cron }, null);
        }
    }

    private static bool TryInt(string text, int min, int max, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    /// <summary>Parses "HH:mm" entries separated by comma, semicolon or space; sorted and distinct. <paramref name="bad"/> is the first bad entry.</summary>
    private static List<AutomationTime> ParseTimes(string text, out string? bad)
    {
        bad = null;
        var result = new List<AutomationTime>();
        foreach (var part in text.Split(TimeSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pieces = part.Split(':');
            if (pieces.Length != 2 || !TryInt(pieces[0], 0, 23, out var hour) || !TryInt(pieces[1], 0, 59, out var minute) ||
                pieces[1].Length != 2)
            {
                bad = part;
                return result;
            }

            var time = new AutomationTime(hour, minute);
            if (!result.Contains(time))
            {
                result.Add(time);
            }
        }

        result.Sort(static (a, b) => (a.Hour * 60 + a.Minute).CompareTo(b.Hour * 60 + b.Minute));
        return result;
    }
}
