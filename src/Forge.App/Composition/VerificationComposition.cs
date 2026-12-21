using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Settings;
using Forge.App.Views;

namespace Forge.App.Composition;

/// <summary>
/// Registers the <c>verification</c> settings section and its view. The section edits the policy service the composition
/// root already created, so the settings page, the title-row badge and later verification layers share one source.
/// </summary>
internal static class VerificationComposition
{
    public static void Register(AppComposition composition, SettingsSections settings)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        var section = new VerificationSettingsSectionViewModel(
            composition.Verification,
            () => composition.ActiveSessionWorkspace(),
            composition.WorkspaceDirectory,
            composition.Preferences);
        settings.Add(new SettingsSection(
            SettingsSectionIds.Verification,
            VerificationStrings.Keys.VerificationSection,
            SettingsSectionIds.VerificationOrder,
            section,
            SettingsGroups.Agent,
            "IconShieldCheck"));
        SectionViewTemplate.Register<VerificationSettingsSectionViewModel>(static () => new VerificationSettingsView());
    }
}
