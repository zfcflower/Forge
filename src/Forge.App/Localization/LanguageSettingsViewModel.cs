using System.ComponentModel;
using Forge.App.ViewModels;

namespace Forge.App.Localization;

/// <summary>
/// The <c>language</c> settings section: "follow the system" plus every language this build ships, written straight to
/// <see cref="Preferences.AppPreferences.Language"/>. The composition root owns the rest of the path — its preference
/// handler pushes the value into <see cref="Loc"/>, which refreshes every bound text — so this class never detects the
/// system language itself and never touches the settings file.
/// <para>The choices come from <see cref="LanguagePicker"/>, which the first-run wizard uses too, so the two lists cannot
/// drift and a new language appears in both without a code change.</para>
/// <para>Long-lived: the section lives as long as the settings page, and <see cref="Dispose"/> exists so the composition
/// root can drop the subscriptions instead of leaking them.</para>
/// </summary>
internal sealed class LanguageSettingsViewModel : ObservableObject, IDisposable
{
    private readonly LanguagePicker picker;

    public LanguageSettingsViewModel(Preferences.AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        picker = new LanguagePicker(preferences);
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>"Follow the system" first, then every shipped language.</summary>
    public IReadOnlyList<LanguageChoice> Choices => picker.Choices;

    /// <summary>The currently selected language choice.</summary>
    public LanguageChoice? SelectedChoice
    {
        get => picker.SelectedChoice;
        set => picker.SelectedChoice = value;
    }

    /// <summary>The grey line that says what the setting does.</summary>
    public string Hint => LanguageStrings.LanguageHint;

    /// <summary>Drops the subscriptions; a disposed section no longer follows the language.</summary>
    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        picker.Dispose();
    }

    /// <summary>
    /// The hint follows the UI language; the list rebuilds itself, and its first entry renames the language "follow the
    /// system" now resolves to.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(Choices));
        OnPropertyChanged(nameof(SelectedChoice));
        OnPropertyChanged(nameof(Hint));
    }
}
