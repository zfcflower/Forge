using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The chat &amp; context block of the <c>agents</c> page (<see cref="SettingsSectionIds.Agents"/>): whether a tool
/// result's images reach the model, and the inline artifact spill threshold (<see cref="AppPreferences.ChatArtifactSpillBytes"/>).
/// </summary>
internal sealed class ChatSettingsSectionViewModel : ObservableObject
{
    private readonly AppPreferences preferences;

    public ChatSettingsSectionViewModel(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;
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

    public string SpillLabel => ToolsLimitsStrings.ToolsLimitsSpill;

    public string SpillHint => ToolsLimitsStrings.ToolsLimitsSpillHint;

    public int MinSpillBytes => AppPreferences.MinChatArtifactSpillBytes;

    public int MaxSpillBytes => AppPreferences.MaxChatArtifactSpillBytes;

    /// <summary>UTF-8 bytes of a tool result kept inline before spilling to an artifact file (4000 to 256000).</summary>
    public int SpillBytes
    {
        get => preferences.ChatArtifactSpillBytes;
        set
        {
            preferences.ChatArtifactSpillBytes = value;
            OnPropertyChanged();
        }
    }

    public void Reload()
    {
        OnPropertyChanged(nameof(SendToolImagesToModel));
        OnPropertyChanged(nameof(SpillBytes));
        OnPropertyChanged(nameof(SpillLabel));
        OnPropertyChanged(nameof(SpillHint));
    }
}
