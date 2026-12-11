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
/// Wave W4's composition module: the chat (tool images) and files (viewer limits) sections, plus the two live projections
/// those features read. <see cref="FeatureComposition.RegisterAll"/> already calls it, so the wave never edits
/// <c>AppComposition.cs</c>. Section ids and orders are in <see cref="SettingsSectionIds"/>.
/// </summary>
internal static class ViewerSettingsComposition
{
    public static void Register(AppComposition composition, SettingsSections settings)
    {
        ArgumentNullException.ThrowIfNull(composition);
        ArgumentNullException.ThrowIfNull(settings);

        var preferences = composition.Preferences;

        // A file document's limits and a tool row's thumbnail edge are projections of the live preferences, like the editor
        // options: both are read when a document or a row is built, so a change in the settings page applies to the next one.
        // Bound here, before the first window opens; a host without preferences keeps the built-in defaults.
        FilePreviewSettings.Current = new FilePreviewSettings(preferences);

        // Wave W11: a Mermaid block is built by the Markdown renderer and cannot be handed the preferences, so the whitelist it
        // reads is a projection of the live preference. The render timeout is a constant, not a setting.
        MermaidSettings.DiagramTypes = () => preferences.ChatMermaidDiagramTypes;

        // The section bodies come from this module's own views: SectionViewTemplate is the one data template App.axaml keeps
        // for the waves' settings sections, so registering the factory here is what replaced editing that frozen file.
        SectionViewTemplate.Register<EditorSettingsSectionViewModel>(static () => new EditorSettingsSectionView());

        // The chat settings (tool images, Mermaid) are a block of the merged `agents` page, registered by the runtime module.

        // The file-preview limits are a block of the editor section, whose body is a view of this module: the section itself is
        // registered by the composition root, its view here where the files view lives.

    }
}
