using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.ViewModels;
using Forge.Workspace;

namespace Forge.App.Git;

/// <summary>
/// The <c>git</c> settings section (<see cref="SettingsSectionIds.Git"/>). Edits <see cref="AppPreferences"/> directly, so
/// every change applies to the next git operation and is persisted by the preferences store's debounce.
/// <para>Preferences contract (fields in <see cref="AppPreferences"/>, JSON in the <c>preferences</c> section):
/// <c>gitPullStrategy</c> = <c>"ff-only"</c> (default) | <c>"rebase"</c> | <c>"merge"</c>, unknown tokens fall back to the
/// default; <c>gitNetworkTimeoutSeconds</c> = integer clamped to [10, 600], default 120; <c>gitStepCommits</c> = boolean,
/// default <c>true</c> (a TODO item marked done commits that step; missing means the default);
/// <c>gitChecksPollSeconds</c> = integer clamped to [10, 300], default 30 (wait mode: time between two polls);
/// <c>gitChecksMaxWaitMinutes</c> = integer clamped to [1, 180], default 30 (wait mode: longest wait);
/// <c>gitChecksNoChecksConfirmations</c> = integer clamped to [1, 10], default 3 (wait mode: polls in a row that must find
/// no checks before it concludes there is no CI); <c>gitChecksFailureLogTailLines</c> = integer clamped to [20, 2000],
/// default 200 (lines of a failed check's log handed to the agent);
/// <c>gitReviewDiffMaxChars</c> = integer clamped to [1000, 500000], default 48000, <c>gitReviewMaxCommits</c> = [5, 500],
/// default 50, <c>gitReviewMaxFiles</c> = [20, 2000], default 200 and <c>gitReviewFieldMaxChars</c> = [200, 20000],
/// default 2000 (how much of a change set the review package for <c>request_review</c> carries, read for each review);
/// <c>reviewMode</c> = <c>"subagent"</c> (default) | <c>"manual"</c>, the review mode of wave W17b (who reviews a step), and
/// <c>reviewAfterStepCommit</c> = boolean, default <c>false</c> (whether a committed step asks its session's agent for a
/// review automatically, read at each commit);
/// <c>gitGhPath</c> = string, default empty meaning <c>gh</c> from PATH, trimmed (the GitHub adapter's own configuration,
/// edited as the neutral "command line tool path" row of the hosting platform block).
/// The end of a wait is one notification through <see cref="INotifications"/>; whether notifications are wanted at all is
/// the <c>notifications</c> switch of the notification section, not a git preference.</para>
/// <para>The "hosting platform" rows (App SPEC "托管平台绑定与设置") show, for the active session's project, whether the platform's
/// command line tool is found and who is signed in, and offer the adapter's install page and its sign-in command, run in
/// the built-in terminal. The rows and their wording are Forge's and the same on every platform; only the adapter's
/// detail line names the platform. Nothing here signs out or switches accounts: the tool's login belongs to the machine.</para>
/// </summary>
internal sealed class GitSettingsSectionViewModel : ObservableObject, IDisposable
{
    private readonly AppPreferences preferences;

    private IPrPlatform? platform;
    private Func<string?>? workingDirectory;
    private Func<IReadOnlyList<string>, Action, bool>? runInTerminal;
    private CancellationTokenSource? platformCheck;
    private PlatformView platformView = PlatformView.NotChecked;
    private RelayCommand? checkPlatformCommand;
    private RelayCommand? signInCommand;
    private RelayCommand? openSetupPageCommand;

    /// <summary>The thread the section was built on (the UI thread); a language notification from another one is not ours.</summary>
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    /// <summary>Replaced (not mutated) on a language switch: the picker only re-reads its items for a new list.</summary>
    private GitPullStrategyOption[] options = CreateOptions();

    /// <summary>Same rule as <see cref="options"/>: the review mode picker re-reads its labels from a new list.</summary>
    private GitReviewModeOption[] reviewModes = CreateReviewModes();

    private bool disposed;

    public GitSettingsSectionViewModel(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;

        // The picker's labels are <see cref="Loc"/> keys and have to be re-read after a language switch, like the
        // section heading itself. The section is disposed with the composition (which disposes every IDisposable
        // settings section), and Dispose drops this subscription so the process-wide Loc does not keep it alive.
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
        platformCheck?.Cancel();
        platformCheck?.Dispose();
        platformCheck = null;
    }

    /// <summary>
    /// Connects the hosting platform rows: the platform to ask, the active session's working directory (null without one)
    /// and a way to run a program with its arguments in a new terminal of that session, calling back once it ended (false
    /// when none could be opened). Called once by the main window, which owns the sessions and the terminals; without it the
    /// rows say there is nothing to check.
    /// </summary>
    public void AttachPlatform(
        IPrPlatform pullRequests,
        string toolName,
        Func<string?> activeWorkingDirectory,
        Func<IReadOnlyList<string>, Action, bool> runProgramInTerminal)
    {
        ArgumentNullException.ThrowIfNull(pullRequests);
        ArgumentNullException.ThrowIfNull(toolName);
        ArgumentNullException.ThrowIfNull(activeWorkingDirectory);
        ArgumentNullException.ThrowIfNull(runProgramInTerminal);
        platform = pullRequests;
        workingDirectory = activeWorkingDirectory;
        runInTerminal = runProgramInTerminal;
        PlatformToolPlaceholder = toolName;
        OnPropertyChanged(nameof(PlatformToolPlaceholder));
    }

    /// <summary>One line: no project, not bound, checking, not found, not signed in, or the account signed in.</summary>
    public string PlatformStatusText => platformView.Status;

    /// <summary>
    /// The adapter's own explanation (what to install, how to sign in); empty when there is nothing to fix. A signed-in
    /// platform says so in the status line, and its tool's full report adds nothing the user has to act on.
    /// </summary>
    public string PlatformDetail => platformView.Availability is { IsReady: false } availability
        ? availability.Detail.Trim()
        : string.Empty;

    public bool HasPlatformDetail => PlatformDetail.Length > 0;

    public bool CanCheckPlatform => !platformView.Checking;

    /// <summary>Offered when the adapter named a sign-in command and a terminal can run it.</summary>
    public bool CanSignIn => !platformView.Checking && platformView.Availability?.LoginCommand is { Count: > 0 } && runInTerminal is not null;

    /// <summary>Offered when the adapter named an install page.</summary>
    public bool HasSetupUrl => platformView.Availability?.SetupUrl is { Length: > 0 };

    public RelayCommand CheckPlatformCommand => checkPlatformCommand ??= new RelayCommand(() => _ = CheckPlatformAsync());

    public RelayCommand SignInCommand => signInCommand ??= new RelayCommand(SignIn);

    public RelayCommand OpenSetupPageCommand => openSetupPageCommand ??= new RelayCommand(OpenSetupPage);

    /// <summary>
    /// Reads the platform state for the active session's project now; a newer check cancels an older one. Called when the
    /// section is shown, by its "check again" button and when a sign-in terminal ends. Never throws: a failure is the status
    /// line.
    /// </summary>
    public async Task CheckPlatformAsync()
    {
        platformCheck?.Cancel();
        platformCheck?.Dispose();
        var source = new CancellationTokenSource();
        platformCheck = source;
        var token = source.Token;

        if (platform is null || workingDirectory?.Invoke() is not { Length: > 0 } directory)
        {
            ShowPlatform(new PlatformView(GitStrings.GitSettingsPlatformNoProject, null, false));
            return;
        }

        var remote = RepositoryRemotes.PrimaryRemoteUrl(directory);
        if (!PrPlatformBinding.IsBound(remote))
        {
            ShowPlatform(new PlatformView(
                GitRemoteAddress.Host(remote) is null ? GitStrings.GitSettingsPlatformNoRemote : GitStrings.GitShipPlatformUnsupported,
                null,
                false));
            return;
        }

        ShowPlatform(new PlatformView(GitStrings.GitSettingsPlatformChecking, null, true));
        var asked = platform;
        PlatformView result;
        try
        {
            var availability = await Task.Run(() => asked.GetAvailabilityAsync(directory, token), token).ConfigureAwait(true);
            var account = availability.IsReady
                ? await Task.Run(() => asked.GetCurrentUserAsync(directory, token), token).ConfigureAwait(true)
                : null;
            result = new PlatformView(StatusOf(availability, account), availability, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer check or the disposal of the section took over; it shows its own state.
            return;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            result = new PlatformView(GitStrings.GitSettingsPlatformCheckFailed(exception.Message), null, false);
        }

        if (!token.IsCancellationRequested)
        {
            ShowPlatform(result);
        }
    }

    /// <summary>
    /// Runs the sign-in program of the adapter in a new terminal of the active session; the user finishes it there, and the
    /// rows check again once it ends.
    /// </summary>
    public void SignIn()
    {
        if (platformView.Availability?.LoginCommand is not { Count: > 0 } program || runInTerminal is null)
        {
            return;
        }

        var started = runInTerminal(program, () => _ = CheckPlatformAsync());
        ShowPlatform(platformView with
        {
            Status = started ? GitStrings.GitSettingsPlatformSigningIn : GitStrings.GitSettingsPlatformNoTerminal,
        });
    }

    /// <summary>Opens the adapter's install page in the browser.</summary>
    public void OpenSetupPage()
    {
        if (platformView.Availability?.SetupUrl is not { Length: > 0 } url)
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowPlatform(platformView with { Status = GitStrings.GitSettingsPlatformNoBrowser(url) });
        }
    }

    private static string StatusOf(PrPlatformAvailability availability, string? account) => availability.State switch
    {
        PrPlatformState.Ready => account is { Length: > 0 }
            ? GitStrings.GitSettingsPlatformSignedInAs(account)
            : GitStrings.GitSettingsPlatformSignedIn,
        PrPlatformState.NotInstalled => GitStrings.GitSettingsPlatformNotInstalled,
        _ => availability.Failure is GitRemoteFailureKind.Network or GitRemoteFailureKind.TimedOut
            ? GitStrings.GitSettingsPlatformUnverified
            : GitStrings.GitSettingsPlatformNotSignedIn,
    };

    private void ShowPlatform(PlatformView view)
    {
        platformView = view;
        OnPropertyChanged(nameof(PlatformStatusText));
        OnPropertyChanged(nameof(PlatformDetail));
        OnPropertyChanged(nameof(HasPlatformDetail));
        OnPropertyChanged(nameof(CanCheckPlatform));
        OnPropertyChanged(nameof(CanSignIn));
        OnPropertyChanged(nameof(HasSetupUrl));
    }

    /// <summary>What the hosting platform rows show; replaced whole, so the lines never mix two checks.</summary>
    private sealed record PlatformView(string Status, PrPlatformAvailability? Availability, bool Checking)
    {
        public static PlatformView NotChecked { get; } = new(string.Empty, null, false);
    }

    /// <summary>The three strategies in display order, with localized labels.</summary>
    public IReadOnlyList<GitPullStrategyOption> PullStrategies => options;

    public GitPullStrategyOption SelectedPullStrategy
    {
        get => ChoiceOf(GitPreferences.ParseStrategy(preferences.GitPullStrategy));
        set
        {
            if (value is null)
            {
                return;
            }

            preferences.GitPullStrategy = GitPreferences.StrategyToken(value.Value);

            // The picker also has to re-read the clamped/defaulted value the setter settled on.
            OnPropertyChanged();
        }
    }

    public int NetworkTimeoutSeconds
    {
        get => preferences.GitNetworkTimeoutSeconds;
        set
        {
            preferences.GitNetworkTimeoutSeconds = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Whether marking a TODO item done commits that step's changes to the session branch.</summary>
    public bool StepCommits
    {
        get => preferences.GitStepCommits;
        set
        {
            preferences.GitStepCommits = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Seconds between two polls of a pull request's checks in wait mode (10 to 300).</summary>
    public int ChecksPollSeconds
    {
        get => preferences.GitChecksPollSeconds;
        set
        {
            preferences.GitChecksPollSeconds = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Longest wait mode keeps polling, in minutes (1 to 180).</summary>
    public int ChecksMaxWaitMinutes
    {
        get => preferences.GitChecksMaxWaitMinutes;
        set
        {
            preferences.GitChecksMaxWaitMinutes = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Polls in a row that must find no checks before wait mode concludes there is no CI (1 to 10).</summary>
    public int ChecksNoChecksConfirmations
    {
        get => preferences.GitChecksNoChecksConfirmations;
        set
        {
            preferences.GitChecksNoChecksConfirmations = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Lines of a failed check's log handed to the agent (20 to 2000).</summary>
    public int ChecksFailureLogTailLines
    {
        get => preferences.GitChecksFailureLogTailLines;
        set
        {
            preferences.GitChecksFailureLogTailLines = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Characters of diff a review package carries before it cuts and says so (1000 to 500000).</summary>
    public int ReviewDiffMaxChars
    {
        get => preferences.GitReviewDiffMaxChars;
        set
        {
            preferences.GitReviewDiffMaxChars = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Commit lines a review package lists (5 to 500).</summary>
    public int ReviewMaxCommits
    {
        get => preferences.GitReviewMaxCommits;
        set
        {
            preferences.GitReviewMaxCommits = value;
            OnPropertyChanged();
        }
    }

    /// <summary>File lines a review package lists (20 to 2000).</summary>
    public int ReviewMaxFiles
    {
        get => preferences.GitReviewMaxFiles;
        set
        {
            preferences.GitReviewMaxFiles = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Characters kept of each intent, step text, focus, commit subject and the narrowed-to path list in a review package (200 to 20000).</summary>
    public int ReviewFieldMaxChars
    {
        get => preferences.GitReviewFieldMaxChars;
        set
        {
            preferences.GitReviewFieldMaxChars = value;
            OnPropertyChanged();
        }
    }

    /// <summary>The two review modes in display order, with localized labels.</summary>
    public IReadOnlyList<GitReviewModeOption> ReviewModes => reviewModes;

    /// <summary>Who reviews a step: the sub-agent (default) or by hand. Written to <see cref="AppPreferences.ReviewMode"/>.</summary>
    public GitReviewModeOption SelectedReviewMode
    {
        get => ReviewModeOf(preferences.ReviewMode);
        set
        {
            if (value is null)
            {
                return;
            }

            preferences.ReviewMode = value.Token;

            // The preference normalizes an unknown token to the default, so the picker re-reads what it settled on.
            OnPropertyChanged();
        }
    }

    /// <summary>Whether a committed TODO step asks its session's agent for a review automatically (off by default).</summary>
    public bool ReviewAfterStepCommit
    {
        get => preferences.ReviewAfterStepCommit;
        set
        {
            preferences.ReviewAfterStepCommit = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Full path of the hosting platform's command line tool; empty means the tool's own name looked up on PATH. Stored in
    /// the adapter's preference (<c>gitGhPath</c> for the GitHub adapter, the only one) and picked up by the next platform
    /// call (see <see cref="ConfiguredGh"/>). Deliberately raises no <c>PropertyChanged</c>: the box is edited character by
    /// character, and pushing the trimmed value back would swallow the space typed inside "Program Files".
    /// </summary>
    public string PlatformToolPath
    {
        get => preferences.GitGhPath;
        set => preferences.GitGhPath = value;
    }

    /// <summary>The tool's own name, the placeholder of an empty path box; given by the adapter when the rows are attached.</summary>
    public string PlatformToolPlaceholder { get; private set; } = string.Empty;

    /// <summary>
    /// Re-reads the picker's labels. The items are immutable records that read <see cref="Loc"/> on every
    /// <see cref="GitPullStrategyOption.Label"/> get, so the list itself is replaced; re-assigning the same instance would
    /// leave the realized item containers on the old text.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        // A notification from another thread belongs to a window that is gone: the picker bound to
        // these properties lives on its own thread.
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        options = CreateOptions();
        OnPropertyChanged(nameof(PullStrategies));
        OnPropertyChanged(nameof(SelectedPullStrategy));

        reviewModes = CreateReviewModes();
        OnPropertyChanged(nameof(ReviewModes));
        OnPropertyChanged(nameof(SelectedReviewMode));
    }

    private static GitPullStrategyOption[] CreateOptions() =>
    [
        new(GitPullStrategy.FastForwardOnly, GitStrings.Keys.GitSettingsPullStrategyFfOnly),
        new(GitPullStrategy.Rebase, GitStrings.Keys.GitSettingsPullStrategyRebase),
        new(GitPullStrategy.Merge, GitStrings.Keys.GitSettingsPullStrategyMerge),
    ];

    private static GitReviewModeOption[] CreateReviewModes() =>
    [
        new(StepReviewSettings.SubAgentModeToken, GitStrings.Keys.GitSettingsReviewModeSubagent),
        new(StepReviewSettings.ManualModeToken, GitStrings.Keys.GitSettingsReviewModeManual),
    ];

    /// <summary>The picker item for the stored token; the preference setter keeps it one of the two, so the default wins.</summary>
    private GitReviewModeOption ReviewModeOf(string token) =>
        string.Equals(token, StepReviewSettings.ManualModeToken, StringComparison.Ordinal) ? reviewModes[1] : reviewModes[0];

    private GitPullStrategyOption ChoiceOf(GitPullStrategy strategy) => strategy switch
    {
        GitPullStrategy.Rebase => options[1],
        GitPullStrategy.Merge => options[2],
        _ => options[0],
    };
}

/// <summary>One choice in the pull-strategy picker; <see cref="Label"/> is re-read on a language switch.</summary>
internal sealed record GitPullStrategyOption(GitPullStrategy Value, string LabelKey)
{
    public string Label => Localization.Loc.Instance[LabelKey];
}

/// <summary>
/// One choice in the review mode picker (wave W17b): the value written to <see cref="AppPreferences.ReviewMode"/> and the
/// <see cref="Loc"/> key of its label, re-read on a language switch like <see cref="GitPullStrategyOption"/>.
/// </summary>
internal sealed record GitReviewModeOption(string Token, string LabelKey)
{
    public string Label => Localization.Loc.Instance[LabelKey];
}
