using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Notifications;

/// <summary>
/// The <c>notifications</c> settings section (<see cref="SettingsSectionIds.Notifications"/>): one switch for the whole
/// notification surface - the toasts in the window and the desktop notifications raised while the app is in the
/// background - and, below it, what the system's permission currently is and the two actions that change it
/// (<see cref="Permission"/>). It edits <see cref="AppPreferences"/> directly, so the next notification reads the new value
/// and the preferences store persists it after its debounce; nothing is cached here.
/// <para>The switch's texts (label and hint) are <see cref="Loc"/> keys bound in XAML, so a language switch re-renders them
/// without this view model raising anything; the permission block formats its own sentence and is disposed with this one.</para>
/// </summary>
internal sealed class NotificationsSettingsViewModel : ObservableObject, IReloadableSettingsSection, IDisposable
{
    private readonly AppPreferences preferences;

    public NotificationsSettingsViewModel(AppPreferences preferences, NotificationPermissionSettingsViewModel permission)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(permission);
        this.preferences = preferences;
        Permission = permission;
    }

    /// <summary>
    /// The system permission: what the last probe said, a real test notification and the way into the platform's settings.
    /// It lives on this page because both answer the same question - whether a notification can arrive at all.
    /// </summary>
    public NotificationPermissionSettingsViewModel Permission { get; }

    /// <summary>Re-reads the permission, which has no change event of its own, when the page is shown.</summary>
    public void Reload() => Permission.Reload();

    public void Dispose() => Permission.Dispose();

    public bool Enabled
    {
        get => preferences.Notifications;
        set
        {
            if (preferences.Notifications == value)
            {
                return;
            }

            preferences.Notifications = value;
            OnPropertyChanged();
        }
    }
}
