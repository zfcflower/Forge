using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Services;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The chat settings block of the merged <c>agents</c> page (<see cref="SettingsSectionIds.Agents"/>): whether a tool result's
/// images reach the model, and which Mermaid diagram types are drawn (wave W11). Edits <see cref="AppPreferences"/> directly, so
/// the next request or diagram render reads the new values and the preferences store persists them on its debounce.
/// <para>The labels and hints are <see cref="Loc"/> keys bound in XAML and the heading comes from the section's title
/// key, so a language switch re-renders all of them without this view model raising anything — it holds no
/// subscription and needs no disposal.</para>
/// </summary>
internal sealed class ChatSettingsSectionViewModel : ObservableObject
{
    private readonly AppPreferences preferences;

    public ChatSettingsSectionViewModel(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;
        MermaidTypes = new MermaidTypesFieldViewModel(preferences);
    }

    /// <summary>
    /// Whether a tool result's images are sent to the model. Off keeps them in the transcript and sends the text
    /// placeholder the result already carries; the transcript always shows the images either way.
    /// </summary>
    public bool SendToolImagesToModel
    {
        get => preferences.ChatToolImagesToModel;
        set
        {
            preferences.ChatToolImagesToModel = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// The Mermaid allowlist as a multi-select field: the chosen diagram types become tags and the preference is rewritten on
    /// every edit. A type left unchosen stays an ordinary code block; an empty field means nothing is drawn.
    /// </summary>
    public MermaidTypesFieldViewModel MermaidTypes { get; }
}
