using Forge.App.Preferences;

namespace Forge.App.ViewModels;

/// <summary>
/// The title-bar entry for the environment check: a chip that only exists while something blocking or recommended is
/// missing, opening Settings › Environment. The state itself lives on <see cref="StatusBarViewModel"/> so the chip and the
/// window cannot disagree about what is missing.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private RelayCommand? openEnvironmentCommand;

    /// <summary>Opens Settings › Environment; no-op while the chip is hidden.</summary>
    public RelayCommand OpenEnvironmentCommand =>
        openEnvironmentCommand ??= new RelayCommand(() => OpenSettingsSection(SettingsSectionIds.Environment));
}
