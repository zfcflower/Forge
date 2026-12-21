using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The <c>agents</c> settings section (<see cref="SettingsSectionIds.Agents"/>): parallel sub-agent limit,
/// model defaults and context compaction (<see cref="Defaults"/>), and conversation context controls (<see cref="Chat"/>).
/// Review gates live on the <c>verification</c> page.
/// </summary>
internal sealed class AgentsSettingsSectionViewModel : ObservableObject, IReloadableSettingsSection, IDisposable
{
    private readonly AppPreferences preferences;

    public AgentsSettingsSectionViewModel(AppPreferences preferences, ModelDefaultsSettingsViewModel defaults)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(defaults);
        this.preferences = preferences;
        Defaults = defaults;
        Chat = new ChatSettingsSectionViewModel(preferences);
    }

    /// <summary>Global default context window, automatic compaction thresholds and each built-in agent's model and effort.</summary>
    public ModelDefaultsSettingsViewModel Defaults { get; }

    /// <summary>Conversation context settings (tool images to model, artifact spill bytes).</summary>
    public ChatSettingsSectionViewModel Chat { get; }

    /// <summary>Re-reads the blocks when the page is shown.</summary>
    public void Reload()
    {
        Defaults.Reload();
        Chat.Reload();
        OnPropertyChanged(nameof(MaxParallel));
    }

    public void Dispose() => Defaults.Dispose();

    /// <summary>Smallest cap the field offers; zero permits would never admit the root agent.</summary>
    public int MinParallel => AppPreferences.MinAgentsMaxParallelSubAgents;

    /// <summary>Largest cap the field offers.</summary>
    public int MaxParallelLimit => AppPreferences.MaxAgentsMaxParallelSubAgents;

    /// <summary>Agents of one session tree that may run at once (1 to 16).</summary>
    public int MaxParallel
    {
        get => preferences.AgentsMaxParallelSubAgents;
        set
        {
            preferences.AgentsMaxParallelSubAgents = value;
            OnPropertyChanged();
        }
    }
}
