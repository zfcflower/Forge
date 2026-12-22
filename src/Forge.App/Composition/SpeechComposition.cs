using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Settings;
using Forge.App.Speech;
using Forge.App.Views;

namespace Forge.App.Composition;

/// <summary>
/// The <c>speech</c> settings section and its view. The section edits the same <c>speech</c> node of <c>settings.json</c>
/// and the same secret reference the shell's speech input re-reads on every toggle, so a change saved here applies without
/// a restart. Section id and order come from <see cref="SettingsSectionIds"/>.
/// </summary>
internal static class SpeechComposition
{
    public static void Register(AppComposition composition, SettingsSections settings)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        var store = new SpeechSettingsStore(composition.Paths.SettingsPath, composition.Providers.Secrets);
        settings.Add(new SettingsSection(
            SettingsSectionIds.Speech,
            SpeechStrings.Keys.SpeechSettingsTitle,
            SettingsSectionIds.SpeechOrder,
            new SpeechSettingsSectionViewModel(store),
            SettingsGroups.Interface,
            "IconMic"));
        SectionViewTemplate.Register<SpeechSettingsSectionViewModel>(static () => new SpeechSettingsSectionView());
    }
}
