using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The <c>palette</c> section: how many rows one source may list. The editor writes through to the live
/// <see cref="AppPreferences"/>, which the palette reads when it builds a list, so a change applies to the next keystroke -
/// no reload, no restart. Which directories the content search skips is the tools page's one setting, not a second copy here.
/// </summary>
internal sealed class PaletteSettingsSectionViewModel : NotifyingObject
{
    private readonly AppPreferences preferences;

    public PaletteSettingsSectionViewModel(AppPreferences preferences)
    {
        this.preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
    }

    /// <summary>The section's heading; the settings page reads it as a <see cref="Loc"/> key.</summary>
    public static string SectionTitle => PaletteStrings.Keys.PaletteSettingsTitle;

    /// <summary>Rows one source may list; the preference clamps it, and the bounds are what the editor allows.</summary>
    public int ResultLimit
    {
        get => preferences.PalettePerSourceLimit;
        set
        {
            if (preferences.PalettePerSourceLimit == value)
            {
                return;
            }

            preferences.PalettePerSourceLimit = value;
            OnPropertyChanged();
        }
    }

    public double MinimumLimit => AppPreferences.MinPalettePerSourceLimit;

    public double MaximumLimit => AppPreferences.MaxPalettePerSourceLimit;
}
