using System.Globalization;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Notifications;

/// <summary>
/// One toast on screen: its severity, the two lines of text, and how many times the same notification arrived while it was
/// visible (<c>×3</c>). Built by <see cref="NotificationCenter"/>, which also owns the timers, and shown by
/// <c>Views/NotificationOverlay</c>; nothing here decides when the item leaves.
/// <para>The stored texts are <see cref="LocText"/> values, so the item re-resolves them after a language switch
/// (<see cref="RefreshText"/>, called by the center); <see cref="Key"/> stays the identity it was de-duplicated by, because
/// the wording of an already-visible notification is not a new notification.</para>
/// </summary>
internal sealed class NotificationItemViewModel : ObservableObject
{
    private readonly LocText title;
    private readonly LocText body;
    private readonly NotificationAction? action;
    private int count = 1;
    private bool isLeaving;

    /// <param name="level">Severity: colour of the level bar and of the level word.</param>
    /// <param name="title">Bold first line.</param>
    /// <param name="body">Text under the title.</param>
    /// <param name="key">De-duplication identity, already resolved by the center.</param>
    /// <param name="action">The one button this toast offers, or null for a toast that only says something.</param>
    /// <param name="dismiss">Closes this toast; called by the × on a toast that never leaves by itself.</param>
    public NotificationItemViewModel(
        NotificationLevel level,
        LocText title,
        LocText body,
        string key,
        NotificationAction? action,
        Action<NotificationItemViewModel> dismiss)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(dismiss);

        Level = level;
        this.title = title;
        this.body = body;
        this.action = action;
        Key = key;
        DismissCommand = new RelayCommand(() => dismiss(this));
        ActionCommand = new RelayCommand(() =>
        {
            // The button means "do that" once: the toast goes with it, whatever the action did.
            action?.Invoke();
            dismiss(this);
        });
    }

    public NotificationLevel Level { get; }

    /// <summary>
    /// True when this toast has no stay at all and waits for its own × to be closed (an error). Together with
    /// <see cref="HasAction"/> it decides whether the card takes the pointer at all (see <see cref="IsInteractive"/>).
    /// </summary>
    public bool IsSticky => action is { Persistent: true } || NotificationCenter.StayOf(Level, HasAction) is null;

    /// <summary>Whether this toast offers a button (see <see cref="NotificationAction"/>).</summary>
    public bool HasAction => action is not null;

    /// <summary>The button's text, resolved now.</summary>
    public string ActionLabel => action is null || action.Label.IsEmpty ? string.Empty : action.Label.Resolve();

    /// <summary>Runs <see cref="NotificationAction.Invoke"/> and closes this toast.</summary>
    public RelayCommand ActionCommand { get; }

    /// <summary>
    /// Whether the card takes the pointer: a toast that waits for its own × or that the user has to press. Every other toast
    /// stays out of the pointer's way - otherwise a 380 px band would sit between the pointer and the workbench under it.
    /// </summary>
    public bool IsInteractive => IsSticky || HasAction;

    /// <summary>Closes this toast; bound by the × the sticky card shows.</summary>
    public RelayCommand DismissCommand { get; }

    /// <summary>The identity two notifications were merged by; never changes for the lifetime of the item.</summary>
    public string Key { get; }

    public string Title => title.IsEmpty ? string.Empty : title.Resolve();

    public string Body => body.IsEmpty ? string.Empty : body.Resolve();

    /// <summary>The localized severity word shown above the title.</summary>
    public string LevelText => Level switch
    {
        NotificationLevel.Success => NotificationsStrings.NotificationsLevelSuccess,
        NotificationLevel.Warning => NotificationsStrings.NotificationsLevelWarning,
        NotificationLevel.Error => NotificationsStrings.NotificationsLevelError,
        _ => NotificationsStrings.NotificationsLevelInfo,
    };

    public bool IsInfo => Level == NotificationLevel.Info;

    public bool IsSuccess => Level == NotificationLevel.Success;

    public bool IsWarning => Level == NotificationLevel.Warning;

    public bool IsError => Level == NotificationLevel.Error;

    /// <summary>How many times this notification arrived while it was visible; 1 for a single occurrence.</summary>
    public int Count => count;

    /// <summary>The <c>×N</c> badge is only drawn for a repeat.</summary>
    public bool HasCount => count > 1;

    public string CountText => "×" + count.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// True from the moment the item started leaving (its timer ran out, it was evicted, or its toast is being animated
    /// away) until the center removes it. The view fades the item out on this flag and the center drops it afterwards.
    /// </summary>
    public bool IsLeaving
    {
        get => isLeaving;
        internal set => Set(ref isLeaving, value);
    }

    /// <summary>Counts one more occurrence of the same notification.</summary>
    internal void Increment()
    {
        count++;
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasCount));
        OnPropertyChanged(nameof(CountText));
    }

    /// <summary>Re-resolves the stored texts after a language switch.</summary>
    internal void RefreshText()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Body));
        OnPropertyChanged(nameof(LevelText));
        OnPropertyChanged(nameof(ActionLabel));
    }
}
