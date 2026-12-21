using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Verification;
using Forge.App.ViewModels;
using IOPath = Forge.IO.WorkspacePath;

namespace Forge.App.Settings;

/// <summary>
/// The <c>verification</c> settings section: the two verification modes, the advanced guardrails and the global/current
/// workspace scope switch. Every edit writes the active scope immediately through <see cref="VerificationPolicyService"/>
/// and re-reads its effective state, so the page, the title-row badge and later verification layers share one answer.
/// <para>The workspace scope edits the active session's working directory (falling back to the startup workspace). It shows
/// inherited global values until the first edit creates <c>.forge/verification.json</c>; a clear action removes the file
/// and restores inheritance. A malformed file is never overwritten and reports its problem inline.</para>
/// </summary>
internal sealed class VerificationSettingsSectionViewModel : ObservableObject, IReloadableSettingsSection, IDisposable
{
    private readonly VerificationPolicyService service;
    private readonly Func<string?> workspace;
    private readonly string fallbackWorkspace;
    private readonly AppPreferences? preferences;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private VerificationScope scope = VerificationScope.Global;
    private string workspaceDirectory;
    private VerificationPolicy shown = VerificationPolicy.Default;
    private bool hasWorkspaceOverride;
    private string rawProblem = string.Empty;
    private bool disposed;

    public VerificationSettingsSectionViewModel(
        VerificationPolicyService service,
        Func<string?> workspace,
        string fallbackWorkspace,
        AppPreferences? preferences = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackWorkspace);
        this.service = service;
        this.workspace = workspace;
        this.fallbackWorkspace = IOPath.Normalize(fallbackWorkspace);
        this.preferences = preferences;
        ClearWorkspaceOverrideCommand = new RelayCommand(ClearWorkspaceOverride, () => HasWorkspaceOverride);
        workspaceDirectory = ResolveWorkspace();
        LoadState();
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    public bool IsGlobalScope
    {
        get => scope == VerificationScope.Global;
        set
        {
            if (!value || scope == VerificationScope.Global)
            {
                return;
            }

            scope = VerificationScope.Global;
            LoadState();
        }
    }

    public bool IsWorkspaceScope
    {
        get => scope == VerificationScope.Workspace;
        set
        {
            if (!value || scope == VerificationScope.Workspace)
            {
                return;
            }

            scope = VerificationScope.Workspace;
            workspaceDirectory = ResolveWorkspace();
            LoadState();
        }
    }

    public bool IsHybrid
    {
        get => shown.Mode == VerificationMode.Hybrid;
        set
        {
            if (!value || shown.Mode == VerificationMode.Hybrid)
            {
                return;
            }

            Apply(shown with { Mode = VerificationMode.Hybrid });
        }
    }

    public bool IsFormalE2E
    {
        get => shown.Mode == VerificationMode.FormalE2E;
        set
        {
            if (!value || shown.Mode == VerificationMode.FormalE2E)
            {
                return;
            }

            Apply(shown with { Mode = VerificationMode.FormalE2E });
        }
    }

    public bool FreezeSpecsAndInvariants
    {
        get => shown.FreezeSpecsAndInvariants;
        set
        {
            if (shown.FreezeSpecsAndInvariants == value)
            {
                return;
            }

            Apply(shown with { FreezeSpecsAndInvariants = value });
        }
    }

    public bool RequireFullTraceability
    {
        get => shown.RequireFullTraceability;
        set
        {
            if (shown.RequireFullTraceability == value)
            {
                return;
            }

            Apply(shown with { RequireFullTraceability = value });
        }
    }

    public bool RejectVacuousProofs
    {
        get => shown.RejectVacuousProofs;
        set
        {
            if (shown.RejectVacuousProofs == value)
            {
                return;
            }

            Apply(shown with { RejectVacuousProofs = value });
        }
    }

    public bool ExemptLegacyUnitTests
    {
        get => shown.ExemptLegacyUnitTests;
        set
        {
            if (shown.ExemptLegacyUnitTests == value)
            {
                return;
            }

            Apply(shown with { ExemptLegacyUnitTests = value });
        }
    }

    /// <summary>Whether the workspace scope currently has its own <c>.forge/verification.json</c>.</summary>
    public bool HasWorkspaceOverride => hasWorkspaceOverride;

    /// <summary>True while the workspace scope is displaying inherited global values (no override file yet).</summary>
    public bool UsesInheritedPolicy => scope == VerificationScope.Workspace && !hasWorkspaceOverride;

    /// <summary>The workspace target, localized with its absolute path.</summary>
    public string WorkspacePathText => VerificationStrings.VerificationScopeWorkspacePath(workspaceDirectory);

    /// <summary>The current scope's load or save problem, localized; empty when clean.</summary>
    public string Problem => rawProblem.Length == 0 ? string.Empty : VerificationStrings.VerificationProblem(rawProblem);

    public bool HasProblem => rawProblem.Length > 0;

    public RelayCommand ClearWorkspaceOverrideCommand { get; }

    // ---- Review workflow gates & package limits (migrated from Agents & Git) ----

    public bool HasReviewPreferences => preferences is not null;

    public int MinReviewRounds => AppPreferences.MinReviewAutoFixMaxRounds;

    public int MaxReviewRounds => AppPreferences.MaxReviewAutoFixMaxRounds;

    public bool ReviewToolEnabled
    {
        get => preferences?.ReviewToolEnabled ?? true;
        set
        {
            if (preferences is null) return;
            preferences.ReviewToolEnabled = value;
            OnPropertyChanged();
        }
    }

    public bool StepReviewRequired
    {
        get => preferences?.StepReviewRequired ?? false;
        set
        {
            if (preferences is null) return;
            preferences.StepReviewRequired = value;
            OnPropertyChanged();
        }
    }

    public bool PlanApprovalRequired
    {
        get => preferences?.PlanApprovalRequired ?? false;
        set
        {
            if (preferences is null) return;
            preferences.PlanApprovalRequired = value;
            OnPropertyChanged();
        }
    }

    public bool ReviewAutoFix
    {
        get => preferences?.ReviewAutoFix ?? true;
        set
        {
            if (preferences is null) return;
            preferences.ReviewAutoFix = value;
            OnPropertyChanged();
        }
    }

    public bool ReviewAutoRereview
    {
        get => preferences?.ReviewAutoRereview ?? true;
        set
        {
            if (preferences is null) return;
            preferences.ReviewAutoRereview = value;
            OnPropertyChanged();
        }
    }

    public int ReviewAutoFixMaxRounds
    {
        get => preferences?.ReviewAutoFixMaxRounds ?? 3;
        set
        {
            if (preferences is null) return;
            preferences.ReviewAutoFixMaxRounds = value;
            OnPropertyChanged();
        }
    }

    public int ReviewDiffMaxChars
    {
        get => preferences?.GitReviewDiffMaxChars ?? 48_000;
        set
        {
            if (preferences is null) return;
            preferences.GitReviewDiffMaxChars = value;
            OnPropertyChanged();
        }
    }

    public int ReviewMaxCommits
    {
        get => preferences?.GitReviewMaxCommits ?? 50;
        set
        {
            if (preferences is null) return;
            preferences.GitReviewMaxCommits = value;
            OnPropertyChanged();
        }
    }

    public int ReviewMaxFiles
    {
        get => preferences?.GitReviewMaxFiles ?? 200;
        set
        {
            if (preferences is null) return;
            preferences.GitReviewMaxFiles = value;
            OnPropertyChanged();
        }
    }

    public int ReviewFieldMaxChars
    {
        get => preferences?.GitReviewFieldMaxChars ?? 2_000;
        set
        {
            if (preferences is null) return;
            preferences.GitReviewFieldMaxChars = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Re-reads hand edits from disk and reloads the active scope; called when the section is shown.</summary>
    public void Reload()
    {
        if (disposed)
        {
            return;
        }

        service.Refresh();
        workspaceDirectory = ResolveWorkspace();
        LoadState();
        OnPropertyChanged(nameof(ReviewToolEnabled));
        OnPropertyChanged(nameof(StepReviewRequired));
        OnPropertyChanged(nameof(PlanApprovalRequired));
        OnPropertyChanged(nameof(ReviewAutoFix));
        OnPropertyChanged(nameof(ReviewAutoRereview));
        OnPropertyChanged(nameof(ReviewAutoFixMaxRounds));
        OnPropertyChanged(nameof(ReviewDiffMaxChars));
        OnPropertyChanged(nameof(ReviewMaxCommits));
        OnPropertyChanged(nameof(ReviewMaxFiles));
        OnPropertyChanged(nameof(ReviewFieldMaxChars));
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

    private void Apply(VerificationPolicy policy)
    {
        try
        {
            if (scope == VerificationScope.Global)
            {
                service.SaveGlobal(policy);
            }
            else
            {
                service.SaveWorkspace(workspaceDirectory, policy);
            }

            LoadState();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            LoadState(exception.Message);
        }
    }

    private void ClearWorkspaceOverride()
    {
        try
        {
            service.ClearWorkspace(workspaceDirectory);
            LoadState();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            LoadState(exception.Message);
        }
    }

    private void LoadState(string? problemOverride = null)
    {
        var state = service.WorkspaceState(workspaceDirectory);
        shown = scope == VerificationScope.Global ? service.Global : state.Policy;
        hasWorkspaceOverride = state.HasOverride;
        rawProblem = problemOverride
            ?? (scope == VerificationScope.Global ? service.GlobalProblem : state.Problem)
            ?? string.Empty;
        OnPropertyChanged(nameof(IsGlobalScope));
        OnPropertyChanged(nameof(IsWorkspaceScope));
        OnPropertyChanged(nameof(IsHybrid));
        OnPropertyChanged(nameof(IsFormalE2E));
        OnPropertyChanged(nameof(FreezeSpecsAndInvariants));
        OnPropertyChanged(nameof(RequireFullTraceability));
        OnPropertyChanged(nameof(RejectVacuousProofs));
        OnPropertyChanged(nameof(ExemptLegacyUnitTests));
        OnPropertyChanged(nameof(HasWorkspaceOverride));
        OnPropertyChanged(nameof(UsesInheritedPolicy));
        OnPropertyChanged(nameof(WorkspacePathText));
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(HasProblem));
        ClearWorkspaceOverrideCommand.NotifyCanExecuteChanged();
    }

    private string ResolveWorkspace()
    {
        var active = workspace()?.Trim();
        return IOPath.Normalize(string.IsNullOrEmpty(active) ? fallbackWorkspace : active);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(WorkspacePathText));
        OnPropertyChanged(nameof(Problem));
    }

    private enum VerificationScope
    {
        Global,
        Workspace,
    }
}
