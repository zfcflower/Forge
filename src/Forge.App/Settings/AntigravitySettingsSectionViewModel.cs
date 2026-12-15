using System.Windows.Input;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Preferences;
using Forge.App.ViewModels;
using ZLogger;

namespace Forge.App.Settings;

/// <summary>One entry of the model picker: the id a delegation sends, and the label the CLI shows for it.</summary>
internal sealed record AntigravityModelOption(string Id, string Label);

/// <summary>
/// The <c>antigravity</c> section: the model a delegated task runs on when the caller names none, and where the CLI lives.
/// <para>
/// The list is read from the installed CLI every time the page opens (about half a second, in the background): it belongs to
/// the CLI's version, not to Forge, so a stored copy would be wrong as soon as Antigravity updates. An empty selection follows
/// whatever the agent reports as its current model, which is what a fresh install does; the thinking level is part of an id
/// (<c>gemini-4-neon-high</c>), because that is how the CLI lists them.
/// </para>
/// </summary>
internal sealed class AntigravitySettingsSectionViewModel : ObservableObject, IReloadableSettingsSection, IDisposable
{
    private readonly AppPreferences preferences;
    private readonly AntigravityServices? services;
    private readonly string workspace;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private AntigravityModelOption[] models;
    private ICommand? reloadCommand;
    private bool loading;
    private bool failed;
    private int loadVersion;
    private bool disposed;

    public AntigravitySettingsSectionViewModel(AppPreferences preferences, AntigravityServices? services)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;
        this.services = services;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        workspace = string.IsNullOrWhiteSpace(home) ? AppContext.BaseDirectory : home;
        models = [FollowOption()];
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>False when this machine has no <c>agy</c>: the section then explains that instead of offering a list.</summary>
    public bool IsInstalled => services is not null;

    /// <summary>The CLI's absolute path, shown read-only so a PATH problem is diagnosable.</summary>
    public string Executable => services?.Executable ?? string.Empty;

    /// <summary>The picker's entries: "follow the agent" first, then what the CLI lists.</summary>
    public IReadOnlyList<AntigravityModelOption> Models => models;

    public bool IsLoading => loading;

    /// <summary>True after a load that produced no list: the CLI failed, or printed nothing this reader knows.</summary>
    public bool HasProblem => failed;

    public ICommand ReloadCommand => reloadCommand ??= new RelayCommand(() => _ = LoadAsync());

    /// <summary>The model a delegation uses when the caller names none; an empty id follows the agent's own current model.</summary>
    public AntigravityModelOption? SelectedModel
    {
        get => Find(preferences.AntigravityModel) ?? models[0];
        set
        {
            if (value is null || string.Equals(value.Id, preferences.AntigravityModel, StringComparison.Ordinal))
            {
                return;
            }

            preferences.AntigravityModel = value.Id;
            OnPropertyChanged();
        }
    }

    /// <summary>Reads the CLI's model list; called when the page opens, and by the refresh button.</summary>
    public void Reload() => _ = LoadAsync();

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private async Task LoadAsync()
    {
        if (services is not { } installed)
        {
            return;
        }

        var version = Interlocked.Increment(ref loadVersion);
        loading = true;
        failed = false;
        OnUi(() =>
        {
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(HasProblem));
        });

        IReadOnlyList<Forge.IO.Antigravity.AntigravityModel> listed = [];
        try
        {
            listed = await Task.Run(() => installed.ReadModelsAsync(workspace, CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            AppLogs.Settings.ZLogWarning($"antigravity: the model list could not be read: {exception.Message}");
        }

        if (disposed || version != loadVersion)
        {
            return;
        }

        var options = BuildOptions(listed);
        OnUi(() =>
        {
            models = options;
            loading = false;
            failed = listed.Count == 0;
            OnPropertyChanged(nameof(Models));
            OnPropertyChanged(nameof(SelectedModel));
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(HasProblem));
        });
    }

    private AntigravityModelOption[] BuildOptions(IReadOnlyList<Forge.IO.Antigravity.AntigravityModel> listed)
    {
        var options = new List<AntigravityModelOption>(listed.Count + 2) { FollowOption() };
        foreach (var model in listed)
        {
            options.Add(new AntigravityModelOption(model.Id, model.Name));
        }

        // A saved id the CLI no longer lists stays selectable: silently moving the user to another model would change what a
        // delegation runs on without saying so, and the label says why.
        var saved = preferences.AntigravityModel;
        if (saved.Length > 0 && !options.Exists(option => string.Equals(option.Id, saved, StringComparison.Ordinal)))
        {
            options.Add(new AntigravityModelOption(saved, AntigravityStrings.AntigravityNotListed(saved)));
        }

        return [.. options];
    }

    private AntigravityModelOption? Find(string id)
    {
        foreach (var option in models)
        {
            if (string.Equals(option.Id, id, StringComparison.Ordinal))
            {
                return option;
            }
        }

        return null;
    }

    private static AntigravityModelOption FollowOption() =>
        new(string.Empty, AntigravityStrings.AntigravityModelFollow);

    private void OnLanguageChanged(object? sender, EventArgs e) => OnUi(() =>
    {
        if (disposed)
        {
            return;
        }

        models = [FollowOption(), .. models.Where(static option => option.Id.Length > 0)];
        OnPropertyChanged(nameof(Models));
        OnPropertyChanged(nameof(SelectedModel));
    });

    private void OnUi(Action action)
    {
        if (Environment.CurrentManagedThreadId == uiThread)
        {
            action();
            return;
        }

        UiThreadDispatcher.Instance.Post(action);
    }
}
