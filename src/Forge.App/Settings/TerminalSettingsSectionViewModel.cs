using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The <c>terminal</c> settings section (<see cref="SettingsSectionIds.Terminal"/>): interactive terminal font,
/// shell executable, arguments and scrollback lines. Edits <see cref="AppPreferences"/> directly so changes apply to
/// newly opened terminals without a restart.
/// </summary>
internal sealed class TerminalSettingsSectionViewModel : NotifyingObject, IReloadableSettingsSection
{
    private readonly AppPreferences preferences;

    public TerminalSettingsSectionViewModel(AppPreferences preferences)
    {
        this.preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
    }

    public string TerminalFontFamily
    {
        get => preferences.TerminalFontFamily;
        set
        {
            if (string.Equals(preferences.TerminalFontFamily, value, StringComparison.Ordinal))
            {
                return;
            }

            preferences.TerminalFontFamily = value;
            OnPropertyChanged();
        }
    }

    public decimal MinTerminalFontSize => (decimal)AppPreferences.MinTerminalFontSize;

    public decimal MaxTerminalFontSize => (decimal)AppPreferences.MaxTerminalFontSize;

    public decimal? TerminalFontSize
    {
        get => (decimal?)preferences.TerminalFontSize;
        set
        {
            double? normalized = value is { } size && size > 0
                ? Math.Clamp((double)size, AppPreferences.MinTerminalFontSize, AppPreferences.MaxTerminalFontSize)
                : null;
            if (preferences.TerminalFontSize == normalized)
            {
                return;
            }

            preferences.TerminalFontSize = normalized;
            OnPropertyChanged();
        }
    }

    public string TerminalShell
    {
        get => preferences.TerminalShell;
        set
        {
            if (string.Equals(preferences.TerminalShell, value, StringComparison.Ordinal))
            {
                return;
            }

            preferences.TerminalShell = value;
            OnPropertyChanged();
        }
    }

    public string TerminalArguments
    {
        get => preferences.TerminalArguments;
        set
        {
            if (string.Equals(preferences.TerminalArguments, value, StringComparison.Ordinal))
            {
                return;
            }

            preferences.TerminalArguments = value;
            OnPropertyChanged();
        }
    }

    public decimal MinTerminalScrollbackLines => AppPreferences.MinScrollbackLines;

    public decimal MaxTerminalScrollbackLines => AppPreferences.MaxScrollbackLines;

    public decimal TerminalScrollbackLines
    {
        get => preferences.TerminalScrollbackLines;
        set
        {
            var clamped = (int)Math.Clamp(
                Math.Round(value, MidpointRounding.AwayFromZero),
                AppPreferences.MinScrollbackLines,
                AppPreferences.MaxScrollbackLines);
            if (preferences.TerminalScrollbackLines == clamped)
            {
                return;
            }

            preferences.TerminalScrollbackLines = clamped;
            OnPropertyChanged();
        }
    }

    public void Reload()
    {
        OnPropertyChanged(nameof(TerminalFontFamily));
        OnPropertyChanged(nameof(TerminalFontSize));
        OnPropertyChanged(nameof(TerminalShell));
        OnPropertyChanged(nameof(TerminalArguments));
        OnPropertyChanged(nameof(TerminalScrollbackLines));
    }
}
