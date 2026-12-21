using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>One choice of the archive scope picker: the stored token and its label in the current language.</summary>
internal sealed record IdleArchiveScopeOption(string Token, string Label);

/// <summary>
/// The <c>projects</c> settings section: where a cloned or created project goes, how long a clone may run, and
/// idle-workspace archiving (merged from the former standalone <c>idle-archive</c> section).
/// </summary>
internal sealed class ProjectsSettingsSectionViewModel : NotifyingObject, IDisposable
{
    private readonly AppPreferences preferences;
    private readonly string fallbackParentDirectory;
    private string cloneDirectory = string.Empty;
    private InputError? cloneDirectoryError;
    private IdleArchiveScopeOption[] idleArchiveOptions = CreateIdleArchiveOptions();
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool disposed;

    public ProjectsSettingsSectionViewModel(AppPreferences preferences, string fallbackParentDirectory)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackParentDirectory);
        this.preferences = preferences;
        this.fallbackParentDirectory = fallbackParentDirectory;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        cloneDirectory = preferences.ProjectsCloneDirectory;
        SetCloneDirectoryError(InputRules.ValidateAbsolutePath(cloneDirectory, allowEmpty: true));
        BrowseCommand = new RelayCommand(() => BrowseRequested?.Invoke(this, EventArgs.Empty));
        ClearCommand = new RelayCommand(() => CloneDirectory = string.Empty, () => CloneDirectory.Length > 0);
    }

    /// <summary>The view opens the folder picker for this request; the answer arrives through <see cref="CloneDirectory"/>.</summary>
    public event EventHandler? BrowseRequested;

    /// <summary>Longest a clone may run in seconds; <c>0</c> means no timeout at all.</summary>
    public int CloneTimeoutSeconds
    {
        get => preferences.ProjectsCloneTimeoutSeconds;
        set
        {
            if (preferences.ProjectsCloneTimeoutSeconds == value)
            {
                return;
            }

            preferences.ProjectsCloneTimeoutSeconds = value;
            OnPropertyChanged();
        }
    }

    public int MinCloneTimeoutSeconds => AppPreferences.MinProjectsCloneTimeoutSeconds;

    public int MaxCloneTimeoutSeconds => AppPreferences.MaxProjectsCloneTimeoutSeconds;

    /// <summary>Where new project folders are created; empty means <see cref="EffectiveDirectoryText"/>.</summary>
    public string CloneDirectory
    {
        get => cloneDirectory;
        set
        {
            var text = value ?? string.Empty;
            if (!Set(ref cloneDirectory, text))
            {
                return;
            }

            var trimmed = text.Trim();
            SetCloneDirectoryError(InputRules.ValidateAbsolutePath(trimmed, allowEmpty: true));
            if (cloneDirectoryError is null)
            {
                preferences.ProjectsCloneDirectory = trimmed;
            }

            OnPropertyChanged(nameof(EffectiveDirectoryText));
            OnPropertyChanged(nameof(UsesDefaultDirectory));
            ClearCommand.NotifyCanExecuteChanged();
        }
    }

    public string? CloneDirectoryError => cloneDirectoryError is null ? null : InputValidationStrings.Describe(cloneDirectoryError);

    public bool HasCloneDirectoryError => cloneDirectoryError is not null;

    public bool UsesDefaultDirectory => CloneDirectory.Length == 0;

    public string EffectiveDirectoryText => UsesDefaultDirectory ? fallbackParentDirectory : CloneDirectory;

    public RelayCommand BrowseCommand { get; }

    public RelayCommand ClearCommand { get; }

    // ---- Idle-workspace archiving (merged from idle-archive) ----

    public int MinIdleArchiveDays => AppPreferences.MinIdleArchiveDays;

    public int MaxIdleArchiveDays => AppPreferences.MaxIdleArchiveDays;

    public IReadOnlyList<IdleArchiveScopeOption> IdleArchiveScopes => idleArchiveOptions;

    public bool IdleArchiveEnabled
    {
        get => preferences.IdleArchiveEnabled;
        set
        {
            preferences.IdleArchiveEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfigureIdleArchive));
        }
    }

    public bool CanConfigureIdleArchive => preferences.IdleArchiveEnabled;

    public int IdleArchiveDays
    {
        get => preferences.IdleArchiveDays;
        set
        {
            preferences.IdleArchiveDays = value;
            OnPropertyChanged();
        }
    }

    public IdleArchiveScopeOption SelectedIdleArchiveScope
    {
        get => OptionOf(preferences.IdleArchiveScope);
        set
        {
            if (value is null)
            {
                return;
            }

            preferences.IdleArchiveScope = value.Token;
            OnPropertyChanged();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private IdleArchiveScopeOption OptionOf(string token) =>
        idleArchiveOptions.FirstOrDefault(option => string.Equals(option.Token, token, StringComparison.Ordinal)) ?? idleArchiveOptions[0];

    private static IdleArchiveScopeOption[] CreateIdleArchiveOptions() =>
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

        OnPropertyChanged(nameof(CloneDirectoryError));
        OnPropertyChanged(nameof(HasCloneDirectoryError));
        idleArchiveOptions = CreateIdleArchiveOptions();
        OnPropertyChanged(nameof(IdleArchiveScopes));
        OnPropertyChanged(nameof(SelectedIdleArchiveScope));
    }

    private void SetCloneDirectoryError(InputError? value)
    {
        if (Nullable.Equals(cloneDirectoryError, value))
        {
            return;
        }

        cloneDirectoryError = value;
        OnPropertyChanged(nameof(CloneDirectoryError));
        OnPropertyChanged(nameof(HasCloneDirectoryError));
    }
}
