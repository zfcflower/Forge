using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Prerequisites;
using Forge.App.Settings;
using Forge.App.Views;

namespace Forge.App.Composition;

/// <summary>
/// The <c>environment</c> settings section: the rows the startup probe produces, with the actions that are useful for each
/// of them. The section view model is the single instance the first-run wizard shows too, so the two surfaces never disagree
/// about what is missing.
/// </summary>
internal static class PrerequisitesComposition
{
    public static void Register(AppComposition composition, SettingsSections settings)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        SectionViewTemplate.Register<EnvironmentSettingsSectionViewModel>(static () => new EnvironmentSettingsSectionView());
        var section = new EnvironmentSettingsSectionViewModel(composition.Prerequisites, AppContext.BaseDirectory);
        composition.EnvironmentSection = section;

        // Avalonia's font manager only answers on the UI thread, so the CJK row starts as "not checked" and the
        // answer arrives as a second report (the first one is already in flight from the service's construction).
        _ = composition.Prerequisites.Refresh(CjkFontProbe.Check());
        settings.Add(new SettingsSection(
            SettingsSectionIds.Environment,
            EnvironmentStrings.Keys.EnvironmentSettingsTitle,
            SettingsSectionIds.EnvironmentOrder,
            section,
            SettingsGroups.System,
            "IconInfo"));
    }
}
