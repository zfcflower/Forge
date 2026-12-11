using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.ViewModels;
using Forge.App.ViewModels.Preview;
using Forge.App.Views;
using Forge.App.Views.Settings;

namespace Forge.App.Composition;

/// <summary>
/// Wave W4's composition module: the file viewers' limits (a block of the <c>editor</c> section now) and the two live
/// projections those features read, plus the editor section's view. <see cref="FeatureComposition.RegisterAll"/> already
/// calls it, so the wave never edits <c>AppComposition.cs</c>.
/// </summary>
internal static class ViewerSettingsComposition
{
    public static void Register(AppComposition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);

        var preferences = composition.Preferences;

        // A file document's limits are a projection of the live preferences, like the editor options: they are read when a
        // document is built, so a change in the settings page applies to the next one. Bound here, before the first window
        // opens; a host without preferences keeps the built-in defaults.
        FilePreviewSettings.Current = new FilePreviewSettings(preferences);

        // Wave W11: a Mermaid block is built by the Markdown renderer and cannot be handed the preferences, so the whitelist it
        // reads is a projection of the live preference. The render timeout is a constant, not a setting.
        MermaidSettings.DiagramTypes = () => preferences.ChatMermaidDiagramTypes;

        // The section bodies come from this module's own views: SectionViewTemplate is the one data template App.axaml keeps
        // for the waves' settings sections, so registering the factory here is what replaced editing that frozen file.
        SectionViewTemplate.Register<EditorSettingsSectionViewModel>(static () => new EditorSettingsSectionView());

    }
}
