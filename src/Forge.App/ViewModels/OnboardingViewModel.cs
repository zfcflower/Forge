using System.ComponentModel;
using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Settings;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>The three things a first run asks for, in the order they are shown.</summary>
internal enum OnboardingStep
{
    /// <summary>The UI language, applied live so the rest of the wizard shows the choice.</summary>
    Language = 0,

    /// <summary>
    /// The environment check, skipped when everything it looks for is already in place. It comes after the language so its
    /// sentences — including the ones the probe's rows carry — resolve in the language just chosen.
    /// </summary>
    Environment = 1,

    /// <summary>Connecting a provider: without one nothing can run a turn.</summary>
    Provider = 2,

    /// <summary>The OS notification permission, and where it is granted.</summary>
    Notifications = 3,
}

/// <summary>
/// The first-run wizard: language, provider, notification permission. It edits the live preferences directly (so a language
/// choice applies at once and survives a skip), reads the provider catalogue for its status line and asks
/// <see cref="INotificationPermissionGuide"/> about the permission — it owns no storage and no OS call of its own. When the
/// last step is finished or the wizard is skipped it raises <see cref="Finished"/>; the shell persists "seen" and hides it.
/// <para>Every sentence the wizard shows is resolved on access, never cached, and re-raised on
/// <see cref="Loc.LanguageChanged"/>; the provider line is additionally re-raised on <see cref="ProviderServices.Changed"/>
/// (posted to the UI thread, because a save from the settings page raises it on the pool thread it wrote on). The wizard
/// runs on the UI thread only — all awaits keep the context so the step swap and the property notifications after them
/// stay on the thread the bindings live on.</para>
/// </summary>
internal sealed class OnboardingViewModel : NotifyingObject, IDisposable
{
    private readonly AppPreferences preferences;
    private readonly ProviderServices providers;
    private readonly INotificationPermissionGuide? guide;
    private readonly EnvironmentSettingsSectionViewModel? environment;

    /// <summary>The thread the wizard was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <summary>The language choices, shared with the settings section so the two lists cannot drift.</summary>
    private readonly LanguagePicker languagePicker;

    private OnboardingStep step = OnboardingStep.Language;

    /// <summary>The permission as the last <see cref="RefreshAsync"/> read it; Unknown until then, which is what that state is for.</summary>
    private NotificationPermissionState permission = NotificationPermissionState.Unknown;

    /// <summary>The hint after a refused <c>OpenSettingsAsync</c>; null while the last attempt opened something (or none ran).</summary>
    private string? notificationHint;

    /// <summary>Cancels the in-flight step refresh; replaced whenever a step change asks for a newer one.</summary>
    private CancellationTokenSource refresh = new();

    private bool finished;
    private bool disposed;

    /// <summary>Builds the wizard over the services the shell already owns.</summary>
    /// <param name="preferences">The live preferences; the language step writes <see cref="AppPreferences.Language"/>.</param>
    /// <param name="providers">The live provider catalogue, read for the status line and watched for a save from the settings page.</param>
    /// <param name="guide">The notification permission guide; null when the composition has none (then the step only explains).</param>
    public OnboardingViewModel(
        AppPreferences preferences,
        ProviderServices providers,
        INotificationPermissionGuide? guide,
        EnvironmentSettingsSectionViewModel? environment = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(providers);

        this.preferences = preferences;
        this.providers = providers;
        this.guide = guide;
        this.environment = environment;
        ProviderSetupCommand = new RelayCommand(RaiseProviderSetup);
        OpenNotificationSettingsCommand = new AsyncRelayCommand(OpenNotificationSettingsAsync, onError: ReportFailure);
        NextCommand = new RelayCommand(GoNext);
        BackCommand = new RelayCommand(GoBack, () => CanGoBack);
        SkipCommand = new RelayCommand(RaiseFinished);

        // The provider line has to follow a save made from the settings page the wizard opened: the catalogue is replaced
        // behind the wizard's back, so the wizard listens rather than re-reading on a timer.
        providers.Changed += OnProvidersChanged;

        // The wizard's own texts are resolved per access, so a switch only needs the properties re-raised; the picker
        // follows the preference itself.
        languagePicker = new LanguagePicker(preferences);
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>Raised once: the wizard was finished or skipped; the shell records that and closes the overlay.</summary>
    public event EventHandler? Finished;

    /// <summary>Raised by the provider step's button; the shell opens the settings page on the provider section.</summary>
    public event EventHandler? ProviderSetupRequested;

    /// <summary>The step being shown.</summary>
    public OnboardingStep Step => step;

    /// <summary>The step's position, 1-based, for "step 2 of 3".</summary>
    public int StepNumber => (int)step + 1;

    public static int StepCount => 4;

    public bool IsLanguageStep => step == OnboardingStep.Language;

    /// <summary>True while the environment step is on screen; the row list itself is the settings section's view model.</summary>
    public bool IsEnvironmentStep => step == OnboardingStep.Environment;

    /// <summary>
    /// The environment section's view model (the same instance the settings page shows), or null when the composition has
    /// no report yet — the step then shows its "nothing read yet" line instead of claiming the machine is clean.
    /// </summary>
    public EnvironmentSettingsSectionViewModel? EnvironmentSection => environment;

    /// <summary>
    /// Whether the environment step can be skipped: only when the probe finished and nothing blocking or recommended is
    /// missing. An unfinished probe counts as "not ready", so the step shows the rows it has rather than disappearing.
    /// </summary>
    public bool EnvironmentIsReady => environment is { IsReady: true };

    public bool IsProviderStep => step == OnboardingStep.Provider;

    public bool IsNotificationsStep => step == OnboardingStep.Notifications;

    /// <summary>The heading of the current step, in the current language.</summary>
    public string StepTitle => step switch
    {
        OnboardingStep.Language => OnboardingStrings.OnboardingLanguageTitle,
        OnboardingStep.Environment => OnboardingStrings.OnboardingEnvironmentTitle,
        OnboardingStep.Provider => OnboardingStrings.OnboardingProviderTitle,
        _ => OnboardingStrings.OnboardingNotificationsTitle,
    };

    /// <summary>The one sentence under the heading that says what the step is for.</summary>
    public string StepIntro => step switch
    {
        OnboardingStep.Language => OnboardingStrings.OnboardingLanguageIntro,
        OnboardingStep.Environment => OnboardingStrings.OnboardingEnvironmentIntro,
        OnboardingStep.Provider => OnboardingStrings.OnboardingProviderIntro,
        _ => OnboardingStrings.OnboardingNotificationsIntro,
    };

    /// <summary>The counter above the heading, "step 2 of 3"; re-read on every access so a switch re-renders it.</summary>
    public string StepCaption => OnboardingStrings.StepCaption(StepNumber, StepCount);

    /// <summary>
    /// "Follow the system" first, then every shipped language. Checking one writes the live preference, so the wizard
    /// itself re-renders in the chosen language.
    /// </summary>
    public IReadOnlyList<LanguageChoice> Languages => languagePicker.Choices;

    /// <summary>One sentence about the provider catalogue: connected (with the default model) or not yet.</summary>
    public string ProviderStatus => providers.Catalog.StatusText.Resolve();

    public bool IsProviderConnected => providers.Catalog.IsConfigured;

    /// <summary>Opens the provider settings section through <see cref="ProviderSetupRequested"/>.</summary>
    public RelayCommand ProviderSetupCommand { get; }

    /// <summary>One sentence about the OS notification permission, in the current language.</summary>
    public string NotificationState => guide is null
        ? OnboardingStrings.OnboardingNotificationsNoGuide
        : NotificationPermissionTexts.StateText(permission);

    /// <summary>Whether the platform has a notification switch to open at all.</summary>
    public bool CanOpenNotificationSettings => guide is not null && permission != NotificationPermissionState.NotApplicable;

    /// <summary>Asks the guide to open the OS notification settings; a refusal becomes the step's hint.</summary>
    public AsyncRelayCommand OpenNotificationSettingsCommand { get; }

    /// <summary>
    /// The sentence shown under the state when the platform refused to open its settings; empty while there is nothing to
    /// explain, which is also why <see cref="HasNotificationHint"/> carries the visibility instead of comparing to empty.
    /// </summary>
    public string NotificationHint => notificationHint ?? string.Empty;

    /// <summary>Whether the hint line is shown at all.</summary>
    public bool HasNotificationHint => notificationHint is not null;

    /// <summary>Advances a step, or finishes the wizard on the last one.</summary>
    public RelayCommand NextCommand { get; }

    /// <summary>Goes back a step; disabled on the first one.</summary>
    public RelayCommand BackCommand { get; }

    /// <summary>Closes the wizard without walking the remaining steps; the same "seen" record is written.</summary>
    public RelayCommand SkipCommand { get; }

    public bool CanGoBack => step != OnboardingStep.Language;

    public bool IsLastStep => step == OnboardingStep.Notifications;

    /// <summary>The primary button's text: "Next" or, on the last step, "Done".</summary>
    public string NextText => IsLastStep ? OnboardingStrings.OnboardingDone : OnboardingStrings.OnboardingNext;

    /// <summary>
    /// Re-reads what the current step shows (the permission, the provider catalogue); never throws for a failed read. The
    /// provider line is resolved per access so nothing is cached here; the permission is read because the wizard has no
    /// other way to learn it.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (guide is null)
        {
            return;
        }

        NotificationPermissionState read;
        try
        {
            read = await guide.GetStateAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The wizard is being disposed or a newer refresh superseded this one; the state stays what it was.
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The contract says this never throws; if it still does, the step shows the "unknown" sentence instead of
            // faulting the wizard.
            AppLogs.Notify.ZLogWarning($"the first-run wizard could not read the notification permission: {exception.Message}");
            read = NotificationPermissionState.Unknown;
        }

        permission = read;
        OnPropertyChanged(nameof(NotificationState));
        OnPropertyChanged(nameof(CanOpenNotificationSettings));
    }

    /// <summary>
    /// Drops every subscription the wizard took (the provider catalogue, the language table, the preferences) and cancels
    /// the in-flight refresh. It never raises <see cref="Finished"/>: a disposal is a teardown, not a user decision, and
    /// the shell owns the "seen" record.
    /// </summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        providers.Changed -= OnProvidersChanged;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        languagePicker.Dispose();
        refresh.Cancel();
        refresh.Dispose();
    }

    private void GoNext()
    {
        if (IsLastStep)
        {
            RaiseFinished();
            return;
        }

        // The environment step exists only when it has something to say: skip it while nothing blocking or recommended is
        // missing, and re-check on every pass (the probe may land after the wizard opened).
        do
        {
            step = (OnboardingStep)((int)step + 1);
        }
        while (step == OnboardingStep.Environment && EnvironmentIsReady);

        RaiseStep();
        RefreshCurrentStep();
    }

    private void GoBack()
    {
        if (!CanGoBack)
        {
            return;
        }

        do
        {
            step = (OnboardingStep)((int)step - 1);
        }
        while (step == OnboardingStep.Environment && EnvironmentIsReady);

        RaiseStep();
        RefreshCurrentStep();
    }

    /// <summary>
    /// Asks for a fresh read of the step that was just entered. Fire-and-forget because the button cannot wait for it:
    /// <see cref="RefreshAsync"/> never throws, so the discarded task is never an unobserved fault. A step change also
    /// cancels the refresh it interrupted — the older answer would land in the newer step's state.
    /// </summary>
    private void RefreshCurrentStep()
    {
        refresh.Cancel();
        refresh.Dispose();
        refresh = new CancellationTokenSource();
        _ = RefreshAsync(refresh.Token);
    }

    private void RaiseStep()
    {
        OnPropertyChanged(nameof(Step));
        OnPropertyChanged(nameof(StepNumber));
        OnPropertyChanged(nameof(IsLanguageStep));
        OnPropertyChanged(nameof(IsEnvironmentStep));
        OnPropertyChanged(nameof(EnvironmentSection));
        OnPropertyChanged(nameof(IsProviderStep));
        OnPropertyChanged(nameof(IsNotificationsStep));
        OnPropertyChanged(nameof(StepTitle));
        OnPropertyChanged(nameof(StepIntro));
        OnPropertyChanged(nameof(StepCaption));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(NextText));
        BackCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Finishes (or skips) the wizard; raised at most once, so a double click on "Done" does not close it twice.</summary>
    private void RaiseFinished()
    {
        if (finished)
        {
            return;
        }

        finished = true;
        Finished?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseProviderSetup() => ProviderSetupRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Opens the OS notification settings, then re-reads the state; a refusal turns into the step's hint.</summary>
    private async Task OpenNotificationSettingsAsync(CancellationToken ct)
    {
        if (guide is null || !CanOpenNotificationSettings)
        {
            return;
        }

        SetNotificationHint(null);
        bool opened;
        try
        {
            opened = await guide.OpenSettingsAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Defensive only: the contract promises no throw, and a failed attempt is the same as a refusal for the user.
            AppLogs.Notify.ZLogWarning($"the first-run wizard could not open the notification settings: {exception.Message}");
            opened = false;
        }

        if (!opened)
        {
            SetNotificationHint(OnboardingStrings.OnboardingNotificationsHint);
        }

        await RefreshAsync(ct).ConfigureAwait(true);
    }

    private void SetNotificationHint(string? value)
    {
        if (notificationHint == value)
        {
            return;
        }

        notificationHint = value;
        OnPropertyChanged(nameof(NotificationHint));
        OnPropertyChanged(nameof(HasNotificationHint));
    }

    /// <summary>The catalogue the status line reads was replaced; re-raise the two lines that quote it.</summary>
    private void OnProvidersChanged(object? sender, EventArgs e)
    {
        if (disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshProviderLines();
            return;
        }

        // A save or reload raises this on the thread it finished on (the pool), while the bindings live on the UI thread.
        Dispatcher.UIThread.Post(RefreshProviderLines);
    }

    private void RefreshProviderLines()
    {
        OnPropertyChanged(nameof(ProviderStatus));
        OnPropertyChanged(nameof(IsProviderConnected));
    }

    /// <summary>
    /// Re-reads the texts the wizard computes (labels, headings, status sentences) by rebuilding the one list that
    /// carries labels and re-raising the rest. A notification from another thread belongs to a window that is gone, so
    /// it is ignored the way the notification permission section ignores it.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Languages));
        OnPropertyChanged(nameof(StepTitle));
        OnPropertyChanged(nameof(StepIntro));
        OnPropertyChanged(nameof(StepCaption));
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(ProviderStatus));
        OnPropertyChanged(nameof(NotificationState));
        OnPropertyChanged(nameof(NotificationHint));
    }

    private static void ReportFailure(Exception exception) =>
        AppLogs.Notify.ZLogWarning($"the first-run wizard's notification action failed: {exception.Message}");
}
