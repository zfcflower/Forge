using Forge.App.Preferences;

namespace Forge.App.ViewModels;

/// <summary>
/// The title-bar verification mode badge: always present, opening Settings › Verification. Its text and tooltip live on
/// <see cref="StatusBarViewModel.Verification"/> so the badge and the settings page read the same policy source.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private RelayCommand? openVerificationCommand;

    /// <summary>Opens Settings › Verification.</summary>
    public RelayCommand OpenVerificationCommand =>
        openVerificationCommand ??= new RelayCommand(() => OpenSettingsSection(SettingsSectionIds.Verification));
}
