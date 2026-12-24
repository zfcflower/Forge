using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Prerequisites;
using Forge.App.Providers;

namespace Forge.App.ViewModels;

/// <summary>What a <see cref="SetupPromptViewModel"/> is asking the user to configure.</summary>
internal enum SetupPromptKind
{
    /// <summary>No model provider is configured: the message every launch shows until one is.</summary>
    Provider,

    /// <summary>A required prerequisite (Git) is missing when the user first uses a feature that needs it.</summary>
    RequiredEnvironment,
}

/// <summary>
/// The single setup prompt card: either the startup provider reminder (every launch while no provider is configured) or
/// the on-demand required-environment prompt shown when a feature that needs Git is used. It is not a wizard: no steps, no
/// ordering, no "seen" record. The card follows the live state it reads — connecting a provider or installing Git in the
/// settings window flips it to ready and turns the primary button into "Go to workbench" — and it owns no storage and no
/// process of its own. Every sentence is resolved on access so a language switch applies to an open card.
/// </summary>
internal sealed class SetupPromptViewModel : NotifyingObject, IDisposable
{
    private readonly ProviderServices providers;
    private readonly IEnvironmentStatus environment;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private bool disposed;

    public SetupPromptViewModel(ProviderServices providers, IEnvironmentStatus environment, SetupPromptKind kind)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(environment);
        this.providers = providers;
        this.environment = environment;
        Kind = kind;
        PrimaryCommand = new RelayCommand(RunPrimary);
        DismissCommand = new RelayCommand(RaiseDismissed);

        if (kind == SetupPromptKind.Provider)
        {
            providers.Changed += OnProvidersChanged;
        }
        else
        {
            environment.Changed += OnEnvironmentChanged;
        }

        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>Raised by the primary button while the requirement is still missing: the shell opens the settings window.</summary>
    public event EventHandler? OpenSettingsRequested;

    /// <summary>Raised by "Later" or by the primary button once the requirement is met: the shell hides the card.</summary>
    public event EventHandler? DismissRequested;

    public SetupPromptKind Kind { get; }

    /// <summary>The requirement is satisfied now (the provider is connected / no required prerequisite is missing).</summary>
    public bool IsReady => Kind == SetupPromptKind.Provider
        ? providers.IsConfigured
        : environment.Current.Items.Count > 0 && !environment.Current.HasBlocking;

    public string Title => Kind == SetupPromptKind.Provider
        ? (IsReady ? ProviderStrings.ProviderPromptReadyTitle : ProviderStrings.ProviderPromptTitle)
        : (IsReady ? EnvironmentStrings.EnvironmentPromptReadyTitle : EnvironmentStrings.EnvironmentPromptTitle);

    public string Intro => Kind == SetupPromptKind.Provider
        ? ProviderStrings.ProviderPromptIntro
        : EnvironmentStrings.EnvironmentPromptIntro;

    public string Detail => Kind == SetupPromptKind.Provider
        ? (IsReady ? ProviderStrings.ProviderPromptReadyDetail : ProviderStrings.ProviderPromptDetail)
        : (IsReady ? EnvironmentStrings.EnvironmentPromptReadyDetail : EnvironmentStrings.EnvironmentPromptDetail);

    public string StatusText => Kind == SetupPromptKind.Provider
        ? providers.StatusText.Resolve()
        : EnvironmentStatus();

    /// <summary>The primary button's text: open the relevant settings page while missing, else continue into the workbench.</summary>
    public string PrimaryText => IsReady
        ? SetupStrings.SetupPromptContinue
        : (Kind == SetupPromptKind.Provider ? ProviderStrings.ProviderPromptOpen : EnvironmentStrings.EnvironmentPromptOpen);

    /// <summary>"Later" is offered only while there is still something to configure.</summary>
    public bool ShowDismiss => !IsReady;

    public RelayCommand PrimaryCommand { get; }

    public RelayCommand DismissCommand { get; }

    /// <summary>Drops the subscriptions and the in-flight dispatcher posts of a prompt the shell has closed.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (Kind == SetupPromptKind.Provider)
        {
            providers.Changed -= OnProvidersChanged;
        }
        else
        {
            environment.Changed -= OnEnvironmentChanged;
        }

        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private void RunPrimary()
    {
        if (IsReady)
        {
            RaiseDismissed();
            return;
        }

        OpenSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseDismissed() => DismissRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The missing required items, named for the current language; only required (blocking) items are ever listed.</summary>
    private string EnvironmentStatus()
    {
        if (IsReady)
        {
            return EnvironmentStrings.EnvironmentPromptReady;
        }

        var missing = environment.Current.MissingRequired;
        var names = missing.Count > 0
            ? string.Join(" · ", missing.Select(static item => NameOf(item.Kind)))
            : EnvironmentStrings.EnvironmentItemGit;
        return EnvironmentStrings.EnvironmentPromptMissing(names);
    }

    private static string NameOf(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.Git => EnvironmentStrings.EnvironmentItemGit,
        PrerequisiteKind.PowerShell => EnvironmentStrings.EnvironmentItemPwsh,
        PrerequisiteKind.GitHubCli => EnvironmentStrings.EnvironmentItemGh,
        _ => EnvironmentStrings.EnvironmentItemFonts,
    };

    private void OnProvidersChanged(object? sender, EventArgs e) => RefreshOnUi(RefreshState);

    private void OnEnvironmentChanged(EnvironmentReport report) => RefreshOnUi(RefreshState);

    private void RefreshOnUi(Action refresh)
    {
        if (disposed)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId == uiThread)
        {
            refresh();
            return;
        }

        // The catalogue is reloaded on the pool when the settings page saves; the bindings live on the UI thread.
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed)
            {
                refresh();
            }
        });
    }

    private void RefreshState()
    {
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(ShowDismiss));
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Intro));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PrimaryText));
    }
}
