using System.Collections.ObjectModel;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The <c>agents</c> settings section (<see cref="SettingsSectionIds.Agents"/>): the cap on how many agents of one session's
/// spawn tree may run at once, and whether a session may spawn sub-agents at all. It edits <see cref="AppPreferences"/>
/// directly, and <c>SessionRuntime</c> reads both values before every turn, so a change reaches a running session without a
/// restart; the range shown by the field is the range the preference setter clamps to, so the two cannot disagree.
/// <para>The page is merged: it also holds the model defaults a conversation starts from (<see cref="Defaults"/>: the
/// global context window, automatic compaction and the built-in agents' models), the review settings (the
/// <c>spawn_agent</c> Reviewer's review arguments, the step gate and the auto-fix loop) and the conversation display settings
/// (<see cref="Chat"/>, formerly the separate <c>chat</c> section).</para>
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

    /// <summary>
    /// What a conversation starts from: the global default context window, the automatic compaction thresholds and each
    /// built-in agent's model and effort. Moved here from the provider page — none of the three describes a provider.
    /// </summary>
    public ModelDefaultsSettingsViewModel Defaults { get; }

    /// <summary>The conversation display settings (tool images, Mermaid) shown as the last block of the page.</summary>
    public ChatSettingsSectionViewModel Chat { get; }

    /// <summary>Re-reads the three moved blocks when the page is shown; the provider catalogue is read then, never on a timer.</summary>
    public void Reload() => Defaults.Reload();

    public void Dispose() => Defaults.Dispose();

    /// <summary>Smallest auto-fix round cap the field offers.</summary>
    public int MinReviewRounds => AppPreferences.MinReviewAutoFixMaxRounds;

    /// <summary>Largest auto-fix round cap the field offers.</summary>
    public int MaxReviewRounds => AppPreferences.MaxReviewAutoFixMaxRounds;

    /// <summary>Whether the review arguments exist for agents; read when a session's agent is built (new sessions).</summary>
    public bool ReviewToolEnabled
    {
        get => preferences.ReviewToolEnabled;
        set
        {
            preferences.ReviewToolEnabled = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Whether committing a fix re-reviews it automatically (<c>reviewAutoRereview</c>); read at every step commit. It costs no
    /// turn: the host starts the review itself.
    /// </summary>
    public bool ReviewAutoRereview
    {
        get => preferences.ReviewAutoRereview;
        set
        {
            preferences.ReviewAutoRereview = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Whether a step may only be completed after an approving review; read at every completion attempt.</summary>
    public bool StepReviewRequired
    {
        get => preferences.StepReviewRequired;
        set
        {
            preferences.StepReviewRequired = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Whether a plan's steps wait for the user's approval in the plan panel; read at every attempt.</summary>
    public bool PlanApprovalRequired
    {
        get => preferences.PlanApprovalRequired;
        set
        {
            preferences.PlanApprovalRequired = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Whether the agent fixes review findings on its own; off means it reports them and waits.</summary>
    public bool ReviewAutoFix
    {
        get => preferences.ReviewAutoFix;
        set
        {
            preferences.ReviewAutoFix = value;
            OnPropertyChanged();
        }
    }

    /// <summary>How many automatic fix-and-re-review rounds one step gets before the agent must ask the user.</summary>
    public int ReviewAutoFixMaxRounds
    {
        get => preferences.ReviewAutoFixMaxRounds;
        set
        {
            preferences.ReviewAutoFixMaxRounds = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Smallest cap the field offers; zero permits would never admit the root agent.</summary>
    public int MinParallel => AppPreferences.MinAgentsMaxParallelSubAgents;

    /// <summary>Largest cap the field offers.</summary>
    public int MaxParallelLimit => AppPreferences.MaxAgentsMaxParallelSubAgents;

    /// <summary>Agents of one session tree that may run at once (1 to 16). Re-read after writing, so the field shows the clamped value.</summary>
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

/// <summary>One choice of the archive scope picker: the stored token and its label in the current language.</summary>
internal sealed record IdleArchiveScopeOption(string Token, string Label);

/// <summary>
/// The <c>idle-archive</c> settings section (<see cref="SettingsSectionIds.IdleArchive"/>): whether housekeeping archives
/// idle sessions at all, how many idle days it waits, and whether it may touch every root session or only the ones an
/// automation created. It edits <see cref="AppPreferences"/> directly; the runner reads the values through a factory once
/// per run, so a change applies from the next nightly run. The other exemptions of the step (open sessions, sub-sessions,
/// branches a weekly automation reuses) are not configurable and are listed in the hint.
/// </summary>
internal sealed class IdleArchiveSettingsSectionViewModel : ObservableObject, IDisposable
{
    private readonly AppPreferences preferences;

    /// <summary>The thread the section was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <summary>Replaced (not mutated) on a language switch: the picker only re-reads its items for a new list.</summary>
    private IdleArchiveScopeOption[] options = CreateOptions();

    private bool disposed;

    public IdleArchiveSettingsSectionViewModel(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>Drops the <see cref="Loc.LanguageChanged"/> subscription; idempotent.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    public int MinDays => AppPreferences.MinIdleArchiveDays;

    public int MaxDays => AppPreferences.MaxIdleArchiveDays;

    /// <summary>The two scopes in display order, with localized labels.</summary>
    public IReadOnlyList<IdleArchiveScopeOption> Scopes => options;

    public bool Enabled
    {
        get => preferences.IdleArchiveEnabled;
        set
        {
            preferences.IdleArchiveEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfigure));
        }
    }

    /// <summary>The window and scope only matter while archiving is on, so the body greys them out instead of hiding them.</summary>
    public bool CanConfigure => preferences.IdleArchiveEnabled;

    /// <summary>Days without activity before a session is archived (1 to 365).</summary>
    public int Days
    {
        get => preferences.IdleArchiveDays;
        set
        {
            preferences.IdleArchiveDays = value;
            OnPropertyChanged();
        }
    }

    public IdleArchiveScopeOption SelectedScope
    {
        get => OptionOf(preferences.IdleArchiveScope);
        set
        {
            if (value is null)
            {
                return;
            }

            preferences.IdleArchiveScope = value.Token;

            // The picker also has to re-read the value the setter accepted, which is the default for an unknown token.
            OnPropertyChanged();
        }
    }

    private IdleArchiveScopeOption OptionOf(string token) =>
        options.FirstOrDefault(option => string.Equals(option.Token, token, StringComparison.Ordinal)) ?? options[0];

    private static IdleArchiveScopeOption[] CreateOptions() =>
    [
        new(Forge.App.Automations.IdleArchiveSettings.AutomationScopeToken, AgentSettingsStrings.IdleArchiveScopeAutomation),
        new(Forge.App.Automations.IdleArchiveSettings.AllScopeToken, AgentSettingsStrings.IdleArchiveScopeAll),
    ];

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        options = CreateOptions();
        OnPropertyChanged(nameof(Scopes));
        OnPropertyChanged(nameof(SelectedScope));
    }
}
