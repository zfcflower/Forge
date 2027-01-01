using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using CushtyUI;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Backend.Prerequisites;
using Forge.App.Backend.Updates;
using Forge.App.UI.Theme;
using Forge.App.Models;
using Forge.Core.Net;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Shared state for the repository/system sections
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private sealed record EnvRowView(string Title, string Level, string State, string Impact, string Required, string Detail, bool IsReady, bool HasInstall, bool HasDownload, string Kind, string RowId, string InstallId, string DownloadId);
    private sealed record EnvDependencyView(InstalledDependency Model, string Caption, string SizeText, string RowId);
    private sealed record EnvPathView(string Label, string Value);

    // Git
    private readonly TextEditor _gitGhPathEditor = new() { Multiline = false };
    private string _gitPlatformStatus = string.Empty;
    private string _gitPlatformDetail = string.Empty;
    private bool _gitPlatformCanSignIn;
    private bool _gitPlatformHasSetup;
    private bool _gitPlatformChecking;
    private CancellationTokenSource? _gitPlatformCheckCts;

    // Projects
    private readonly TextEditor _projectsDirectoryEditor = new() { Multiline = false };
    private string _projectsCloneDirError = string.Empty;
    private string _projectsEffectiveDirectory = string.Empty;
    private string _projectsFallbackDirectory = string.Empty;

    // Network
    private readonly TextEditor _netServersEditor = new() { Multiline = true };
    private readonly TextEditor _netDohEditor = new() { Multiline = false };
    private readonly TextEditor _netProxyUrlEditor = new() { Multiline = false };
    private readonly TextEditor _netBypassEditor = new() { Multiline = true };
    private readonly TextEditor _netTestHostEditor = new() { Multiline = false };
    private bool _netTestHostSeeded;
    private string _netDnsMode = "system";
    private string _netProxyMode = "system";
    private string _networkLoadProblemText = string.Empty;
    private string _netServersError = string.Empty;
    private string _netDohError = string.Empty;
    private string _netProxyError = string.Empty;
    private string _netBypassError = string.Empty;
    private string _netStatusText = string.Empty;
    private bool _netShowsSocks4Hint;
    private bool _netShowsDohNameHint;

    // Notifications
    private bool _notificationSendingTest;

    // Updates
    private string _updateManifestDisplay = string.Empty;
    private string _updateCurrentVersion = string.Empty;
    private string _updateLastCheckText = Loc.Instance["updates.settings.lastCheckNever"];
    private DateTimeOffset? _updateLastCheckAt;
    private LocText _updateResult;
    private string _updateResultText = string.Empty;
    private LocText _updateProgress;
    private string _updateProgressText = string.Empty;
    private LocText _updateInstall;
    private string _updateInstallText = string.Empty;
    private string _updateNotes = string.Empty;
    private MarkdownDocument? _updateNotesDoc;
    private bool _updateChecking;
    private bool _updateInstalling;
    private bool _updateConfirmOpen;
    private string _updateConfirmVersion = string.Empty;
    private string _updateConfirmMessage = string.Empty;
    private ForgeUpdateService? _updateService;
    private bool _updateServiceStarted;
    private bool _ownsUpdateService;
    private CancellationTokenSource? _updateCheckCts;

    // Environment
    private PrerequisiteService? _prerequisiteService;
    private HttpClient? _prerequisiteHttp;
    private bool _ownsPrerequisiteService;
    private bool _environmentProbeStarted;
    private bool _environmentReportReady;
    private EnvironmentReport? _lastEnvironmentReport;
    private readonly List<EnvRowView> _environmentRows = [];
    private readonly List<EnvDependencyView> _environmentDependencies = [];
    private readonly List<EnvPathView> _environmentPaths = [];
    private bool _editorPathLoadStarted;
    private bool _editorPathAvailable;
    private int _editorPathLanguageCount;
    private int _editorPathGrammarCount;
    private string _editorPathProblem = string.Empty;
    private bool _environmentHasPending;
    private bool _environmentInstalling;
    private PrerequisiteKind _environmentPendingKind;
    private string _environmentPendingDirectory = string.Empty;
    private long _environmentPendingSizeBytes;
    private string _environmentPendingTitle = string.Empty;
    private string _environmentPendingUrl = string.Empty;
    private string _environmentPendingTarget = string.Empty;
    private string _environmentPendingSize = string.Empty;
    private LocText _environmentInstallStatusLoc;
    private string _environmentInstallStatus = string.Empty;
    private int _environmentPendingPercent;
    private int _environmentProgressPercent;
    private CancellationTokenSource? _environmentInstallCts;

    // Automations
    private AutomationConfig _automationConfig = new();
    private List<AutomationDefinitionError> _automationErrors = [];
    private readonly List<string> _automationErrorTexts = [];
    private string _automationProblem = string.Empty;
    private (string Id, string Name, string Trigger)[] _builtInAutomationRows = [];
    private string _selectedAutomationId = string.Empty;
    private bool _automationCiExpanded;
    private List<ProjectInfo> _automationCiProjects = [];
    private readonly Dictionary<string, AutomationRun> _automationLastRuns = new(StringComparer.Ordinal);
    private readonly List<AutomationRunRowView> _automationRunRows = [];
    private bool _automationEditing;
    private string _automationEditId = string.Empty;
    private bool _automationEditIsNew;
    private readonly TextEditor _automationNameEditor = new() { Multiline = false };
    private readonly TextEditor _automationPromptEditor = new() { Multiline = true };
    private readonly TextEditor _automationModelEditor = new() { Multiline = false };
    private readonly TextEditor _automationProviderEditor = new() { Multiline = false };
    private bool _automationEditEnabled = true;
    private int _automationEditAction;
    private int _automationEditPlacement;
    private bool _automationEditReadOnly;
    private bool _automationEditCatchUp;
    private string _automationEditError = string.Empty;
    private string _automationEditProjectId = string.Empty;
    private string _automationEditSessionId = string.Empty;
    private readonly List<ProjectInfo> _automationEditorProjects = [];
    private readonly List<ProjectInfo> _automationAllProjects = [];
    private readonly List<SessionInfo> _automationEditorSessions = [];
    private readonly List<string> _automationEditorProjectLabels = [];
    private readonly List<string> _automationEditorSessionLabels = [];
    private readonly List<string> _automationPreviewLines = [];
    private string _automationPreviewError = string.Empty;
    private readonly List<AutomationTriggerDraft> _automationTriggerDrafts = [];
    private string _automationConfirmDeleteId = string.Empty;
    private bool _automationSaving;

    private void SyncRepositoryFromDisk()
    {
        _gitGhPathEditor.SetText(_prefs.GitGhPath);
        _projectsFallbackDirectory = ParentDirectoryOf(GeneralWorkspaceDirectory());
        RefreshProjectDirectoryState();

        SyncNetworkFromState();

        var automationLoad = ForgeSettingsStore.LoadAutomationConfig(DataDir);
        _automationConfig = automationLoad.Config;
        _automationErrors = BuildAutomationErrors(automationLoad);
        RefreshAutomationLocalizedCaches();
        _automationEditing = false;
        _automationConfirmDeleteId = string.Empty;
        _automationProblem = string.Empty;
        _automationRunRows.Clear();
        if (_selectedAutomationId.Length == 0 || !AutomationExists(_selectedAutomationId))
        {
            _selectedAutomationId = string.Empty;
        }
    }

    private void SyncSystemFromDisk()
    {
        _updateManifestDisplay = _prefs.UpdatesManifestUrl;
        _updateCurrentVersion = ForgeSettingsStore.CurrentAppVersion();
        _updateResult = default;
        _updateResultText = string.Empty;
        _updateProgress = default;
        _updateProgressText = string.Empty;
        _updateInstall = default;
        _updateInstallText = string.Empty;
        _updateNotes = string.Empty;
        _updateNotesDoc = null;
        _updateChecking = false;
        _updateInstalling = false;
        _updateConfirmOpen = false;
        if (!string.IsNullOrWhiteSpace(DataDir))
        {
            EnsureUpdateService(startPump: true, useFallbackDataDir: false);
        }

        BuildEnvironmentPaths();
    }

    private async Task StartPostShownAsync()
    {
        OnSectionShown(_activeSectionKey);
        BeginLoadInstalledFonts();
        StartEnvironmentProbe();
        await RefreshLastUpdateCheckAsync().ConfigureAwait(true);
        await ReloadAutomationsAsync().ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(DataDir) && _host is not null && _sharedRuntime is null)
        {
            _ = Task.Run(() => UpdateApplyStartup.RunAfterMainWindowShown(DataDir, Environment.GetCommandLineArgs()));
        }
    }

    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Git
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private static readonly ForgeLocalizedLabels GitPullLabels = new("git.settings.pullStrategy.ffOnly", "git.settings.pullStrategy.rebase", "git.settings.pullStrategy.merge");
    private static readonly string[] GitPullTokens = ["ff-only", "rebase", "merge"];

    private void RenderGitSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["git.settings.section"], Loc.Instance["git.settings.networkTimeoutHint"]);

        using (BeginGroupCard(ui, p, Loc.Instance["git.settings.section"], "git_behavior"))
        {
            RenderDropdownRow(ui, p, Loc.Instance["git.settings.pullStrategy"], string.Empty, GitPullLabels.Value, GitPullIndex(_prefs.GitPullStrategy), 40, SelectGitPullStrategyCommand, minWidth: 180f);
            RenderGroupDivider(ui, p, 1);
            RenderNumericRow(ui, p, Loc.Instance["git.settings.networkTimeout"], Loc.Instance["git.settings.networkTimeoutHint"], _prefs.GitNetworkTimeoutSeconds, 10, 600, 10, "git_timeout");
            RenderGroupDivider(ui, p, 2);
            RenderToggleRow(ui, p, Loc.Instance["git.settings.stepCommits"], Loc.Instance["git.settings.stepCommitsHint"], _prefs.GitStepCommits, 1, ToggleGitStepCommitsCommand);
        }

        using (BeginGroupCard(ui, p, Loc.Instance["git.settings.platform"], "git_platform"))
        {
            using (ui.Row(id: "git_platform_status_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(4f))
                {
                    ui.Text(_gitPlatformStatus.Length > 0 ? _gitPlatformStatus : Loc.Instance["git.settings.platformNoProject"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Wrap();
                    if (_gitPlatformDetail.Length > 0)
                    {
                        ui.Text(_gitPlatformDetail).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    }
                }

                using (ui.Row().Gap(6f).ItemsCenter())
                {
                    ui.ForgeButton(Loc.Instance["git.settings.platformCheck"], CheckGitPlatformCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _gitPlatformChecking, id: "git_platform_check");
                    if (_gitPlatformCanSignIn)
                    {
                        ui.ForgeButton(Loc.Instance["git.settings.platformSignIn"], GitPlatformSignInCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "git_platform_signin");
                    }

                    if (_gitPlatformHasSetup)
                    {
                        ui.ForgeButton(Loc.Instance["git.settings.platformSetup"], OpenGitSetupPageCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "git_platform_setup");
                    }
                }
            }

            RenderGroupDivider(ui, p, 1);
            using (ui.Row(id: "git_tool_path_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["git.settings.platformToolPath"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["git.settings.platformToolPathHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(300f))
                {
                    ui.ForgeTextField(_gitGhPathEditor, "gh", onChange: GitTextFieldsChangedCommand, id: "git_platform_tool_path", ariaLabel: Loc.Instance["git.settings.platformToolPath"], mono: true);
                }
            }
        }
    }

    private static int GitPullIndex(string token) => token switch
    {
        "rebase" => 1,
        "merge" => 2,
        _ => 0,
    };

    [Command]
    private void SelectGitPullStrategy(int idx)
    {
        var clamped = Math.Clamp(idx, 0, GitPullTokens.Length - 1);
        _openDropdownId = 0;
        _prefs = _prefs with { GitPullStrategy = GitPullTokens[clamped] };
        SavePreferences(string.Empty);
    }

    [Command]
    private void ToggleGitStepCommits()
    {
        _prefs = _prefs with { GitStepCommits = !_prefs.GitStepCommits };
        SavePreferences(string.Empty);
    }

    [Command]
    private void GitTextFieldsChanged()
    {
        _prefs = _prefs with { GitGhPath = _gitGhPathEditor.Text.ToString().Trim() };
        SavePreferences(string.Empty);
    }

    [Command]
    private async void CheckGitPlatform()
    {
        CancelGitPlatformCheck();
        var source = new CancellationTokenSource();
        _gitPlatformCheckCts = source;
        var token = source.Token;

        var workspace = WorkspaceDir;
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            _gitPlatformChecking = false;
            _gitPlatformStatus = Loc.Instance["git.settings.platformNoProject"];
            _gitPlatformDetail = string.Empty;
            _gitPlatformCanSignIn = false;
            _gitPlatformHasSetup = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(PrimaryRemoteHost(workspace)))
        {
            _gitPlatformChecking = false;
            _gitPlatformStatus = Loc.Instance["git.settings.platformNoRemote"];
            _gitPlatformDetail = string.Empty;
            _gitPlatformCanSignIn = false;
            _gitPlatformHasSetup = false;
            return;
        }

        _gitPlatformChecking = true;
        _gitPlatformStatus = Loc.Instance["git.settings.platformChecking"];
        _gitPlatformDetail = string.Empty;
        _gitPlatformCanSignIn = false;
        _gitPlatformHasSetup = false;
        try
        {
            var configured = string.IsNullOrWhiteSpace(_prefs.GitGhPath) ? null : _prefs.GitGhPath;
            var timeout = TimeSpan.FromSeconds(Math.Clamp(_prefs.GitNetworkTimeoutSeconds, 10, 600));
            var result = await Task.Run(
                () => new GhCli(configured, new GitCli()) { NetworkTimeout = () => timeout }.GetAvailabilityAsync(workspace, token),
                token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                return;
            }

            switch (result.State)
            {
                case GhAvailability.Ready:
                    _gitPlatformStatus = Loc.Instance["git.settings.platformSignedIn"];
                    _gitPlatformDetail = string.Empty;
                    break;
                case GhAvailability.NotInstalled:
                    _gitPlatformStatus = Loc.Instance["git.settings.platformNotInstalled"];
                    _gitPlatformDetail = result.Detail.Trim();
                    _gitPlatformHasSetup = true;
                    break;
                default:
                    _gitPlatformStatus = result.Failure is GitRemoteFailureKind.Network or GitRemoteFailureKind.TimedOut
                        ? Loc.Instance["git.settings.platformUnverified"]
                        : Loc.Instance["git.settings.platformNotSignedIn"];
                    _gitPlatformDetail = result.Detail.Trim();
                    _gitPlatformCanSignIn = _host is IForgeSettingsShellHost;
                    break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _gitPlatformStatus = string.Format(Loc.Instance["git.settings.platformCheckFailed"], ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_gitPlatformCheckCts, source))
            {
                _gitPlatformChecking = false;
            }
        }
    }

    private void CancelGitPlatformCheck()
    {
        var cts = _gitPlatformCheckCts;
        _gitPlatformCheckCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private static string? PrimaryRemoteHost(string directory)
    {
        var config = FindGitConfig(directory);
        if (config is null)
        {
            return null;
        }

        string? section = null;
        string? first = null;
        try
        {
            foreach (var raw in File.ReadLines(config))
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    section = RemoteSectionName(line);
                    continue;
                }

                var equals = line.IndexOf('=');
                if (section is null || equals <= 0 || !line.AsSpan(0, equals).Trim().Equals("url", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var url = line[(equals + 1)..].Trim().Trim('"');
                if (string.Equals(section, "origin", StringComparison.Ordinal))
                {
                    return GitRemoteAddress.Host(url);
                }

                first ??= url;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "reading the git config failed: " + ex.Message, ex);
            return null;
        }

        return GitRemoteAddress.Host(first);
    }

    private static string? FindGitConfig(string workingDirectory)
    {
        try
        {
            for (var directory = new DirectoryInfo(workingDirectory); directory is not null; directory = directory.Parent)
            {
                var dotGit = Path.Combine(directory.FullName, ".git");
                string? common = null;
                if (Directory.Exists(dotGit))
                {
                    common = dotGit;
                }
                else if (File.Exists(dotGit))
                {
                    var line = File.ReadLines(dotGit).FirstOrDefault(static l => l.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase));
                    if (line is not null)
                    {
                        var gitDir = Path.GetFullPath(Path.Combine(directory.FullName, line["gitdir:".Length..].Trim()));
                        var commonFile = Path.Combine(gitDir, "commondir");
                        common = File.Exists(commonFile)
                            ? Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(commonFile).Trim()))
                            : gitDir;
                    }
                }

                if (common is not null)
                {
                    var config = Path.Combine(common, "config");
                    return File.Exists(config) ? config : null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "finding the git config failed: " + ex.Message, ex);
        }

        return null;
    }

    private static string? RemoteSectionName(string header)
    {
        var inner = header.TrimStart('[').TrimEnd(']').Trim();
        if (!inner.StartsWith("remote", StringComparison.OrdinalIgnoreCase) || inner.Length < 8)
        {
            return null;
        }

        var rest = inner[6..].TrimStart();
        if (rest.Length >= 2 && rest[0] == '"' && rest[^1] == '"')
        {
            return rest[1..^1];
        }

        return inner[6] == '.' ? inner[7..] : null;
    }

    [Command]
    private void GitPlatformSignIn()
    {
        if (!_gitPlatformCanSignIn)
        {
            return;
        }

        var executable = string.IsNullOrWhiteSpace(_prefs.GitGhPath) ? "gh" : _prefs.GitGhPath;
        var started = _host is IForgeSettingsShellHost shell &&
                      shell.RunInTerminal([executable, "auth", "login", "--web"], null, () => Post(CheckGitPlatformCommand));
        _gitPlatformStatus = started
            ? Loc.Instance["git.settings.platformSigningIn"]
            : Loc.Instance["git.settings.platformNoTerminal"];
        _gitPlatformDetail = string.Empty;
    }

    [Command]
    private void OpenGitSetupPage()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = "https://cli.github.com/", UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _gitPlatformStatus = string.Format(Loc.Instance["git.settings.platformNoBrowser"], "https://cli.github.com/");
        }
    }

    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Projects
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private static readonly ForgeLocalizedLabels IdleArchiveScopeLabels = new("idleArchive.scopeAutomation", "idleArchive.scopeAll");
    private static readonly string[] IdleArchiveScopeTokens = ["automation", "all"];

    private static string GeneralWorkspaceDirectory()
    {
        var env = Environment.GetEnvironmentVariable("FORGE_GENERAL_WORKSPACE");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Loc.Instance["lifecycle.alreadyRunning.title"], "General");
    }

    private static string ParentDirectoryOf(string directory)
    {
        var trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) ? trimmed : parent;
    }

    private void RefreshProjectDirectoryState()
    {
        var text = _prefs.ProjectsCloneDirectory.Trim();
        if (text.Length == 0)
        {
            _projectsCloneDirError = string.Empty;
            _projectsEffectiveDirectory = _projectsFallbackDirectory;
        }
        else if (!Path.IsPathFullyQualified(text))
        {
            _projectsCloneDirError = Loc.Instance["validation.absolutePath"];
            _projectsEffectiveDirectory = _projectsFallbackDirectory;
        }
        else
        {
            _projectsCloneDirError = string.Empty;
            _projectsEffectiveDirectory = text;
        }

        _projectsDirectoryEditor.SetText(_projectsEffectiveDirectory);
    }

    private void RenderProjectsSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["projectFlow.sectionTitle"], Loc.Instance["settings.projects.directoryHint"]);

        using (BeginGroupCard(ui, p, Loc.Instance["projectFlow.sectionTitle"], "projects_clone"))
        {
            using (ui.Column(id: "projects_directory_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["settings.projects.directoryLabel"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                using (ui.Row(id: "settings_projects_directory_row").FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.ForgeTextField(_projectsDirectoryEditor, string.Empty, grow: true, id: "settings_projects_directory", ariaLabel: Loc.Instance["settings.projects.directoryLabel"], mono: true, readOnly: true);
                    ui.ForgeButton(Loc.Instance["settings.projects.browse"], BrowseProjectsCloneDirectoryCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "settings_projects_browse");
                    ui.ForgeButton(Loc.Instance["settings.projects.clear"], ClearProjectsCloneDirectoryCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _prefs.ProjectsCloneDirectory.Length == 0, id: "settings_projects_clear");
                }

                if (_projectsCloneDirError.Length > 0)
                {
                    ui.Text(_projectsCloneDirError).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
                }
            }

            RenderGroupDivider(ui, p, 1);
            RenderNumericRow(ui, p, Loc.Instance["settings.projects.timeoutLabel"], Loc.Instance["settings.projects.timeoutHint"], _prefs.ProjectsCloneTimeoutSeconds, 10, 3600, 1, "settings_projects_timeout");
        }

        using (BeginGroupCard(ui, p, Loc.Instance["idleArchive.section"], "projects_idle_archive"))
        {
            RenderToggleRow(ui, p, Loc.Instance["idleArchive.enabled"], Loc.Instance["idleArchive.enabledHint"], _prefs.IdleArchiveEnabled, 1, ToggleIdleArchiveEnabledCommand);
            RenderGroupDivider(ui, p, 1);
            RenderNumericRow(ui, p, Loc.Instance["idleArchive.days"], Loc.Instance["idleArchive.daysHint"], _prefs.IdleArchiveDays, 1, 365, 1, "idle_archive_days", disabled: !_prefs.IdleArchiveEnabled);
            RenderGroupDivider(ui, p, 2);
            RenderDropdownRow(ui, p, Loc.Instance["idleArchive.scope"], Loc.Instance["idleArchive.scopeHint"], IdleArchiveScopeLabels.Value, IdleArchiveScopeIndex(_prefs.IdleArchiveScope), 41, SelectIdleArchiveScopeCommand, minWidth: 180f, disabled: !_prefs.IdleArchiveEnabled);
        }
    }

    private static int IdleArchiveScopeIndex(string token) =>
        string.Equals(token, "all", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    [Command]
    private async void BrowseProjectsCloneDirectory()
    {
        var answer = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Folder,
            Location = Directory.Exists(_projectsEffectiveDirectory) ? _projectsEffectiveDirectory : _projectsFallbackDirectory,
        });
        foreach (var path in answer.Paths)
        {
            var text = path.Trim();
            if (Path.IsPathFullyQualified(text))
            {
                _prefs = _prefs with { ProjectsCloneDirectory = text };
                RefreshProjectDirectoryState();
                SavePreferences(string.Empty);
            }

            break;
        }
    }

    [Command]
    private void ClearProjectsCloneDirectory()
    {
        _prefs = _prefs with { ProjectsCloneDirectory = string.Empty };
        RefreshProjectDirectoryState();
        SavePreferences(string.Empty);
    }

    [Command]
    private void ToggleIdleArchiveEnabled()
    {
        _prefs = _prefs with { IdleArchiveEnabled = !_prefs.IdleArchiveEnabled };
        SavePreferences(string.Empty);
    }

    [Command]
    private void SelectIdleArchiveScope(int idx)
    {
        var clamped = Math.Clamp(idx, 0, IdleArchiveScopeTokens.Length - 1);
        _openDropdownId = 0;
        _prefs = _prefs with { IdleArchiveScope = IdleArchiveScopeTokens[clamped] };
        SavePreferences(string.Empty);
    }

    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Network
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private void SyncNetworkFromState()
    {
        _netDnsMode = _network.Dns is "servers" or "doh" ? _network.Dns : "system";
        _netProxyMode = _network.Proxy is "none" or "manual" ? _network.Proxy : "system";
        _netServersEditor.SetText(_network.DnsServersText);
        _netDohEditor.SetText(_network.DohUrl);
        _netProxyUrlEditor.SetText(_network.ProxyUrl);
        _netBypassEditor.SetText(_network.ProxyBypassText);
        if (!_netTestHostSeeded)
        {
            _netTestHostSeeded = true;
            _netTestHostEditor.SetText("api.anthropic.com");
        }

        RefreshNetworkLoadProblemText();
        _netStatusText = string.Empty;
        ValidateNetworkInputs();
    }

    private void RefreshNetworkLoadProblemText()
    {
        _networkLoadProblemText = _network.LoadProblem is { Length: > 0 } problem
            ? string.Format(Loc.Instance["network.loadProblem"], problem)
            : string.Empty;
    }

    [Command]
    private void SelectNetworkDnsMode(int mode)
    {
        _netDnsMode = mode == 1 ? "servers" : mode == 2 ? "doh" : "system";
        ValidateNetworkInputs();
    }

    [Command]
    private void SelectNetworkProxyMode(int mode)
    {
        _netProxyMode = mode == 1 ? "none" : mode == 2 ? "manual" : "system";
        ValidateNetworkInputs();
    }

    [Command]
    private void NetworkFieldsChanged()
    {
        ValidateNetworkInputs();
        _netStatusText = string.Empty;
    }

    private void ValidateNetworkInputs()
    {
        var serversText = _netServersEditor.Text.ToString();
        var dohText = _netDohEditor.Text.ToString().Trim();
        var proxyText = _netProxyUrlEditor.Text.ToString().Trim();
        var bypassText = _netBypassEditor.Text.ToString();

        _netServersError = string.Empty;
        if (_netDnsMode == "servers")
        {
            var servers = NetworkSettingsRules.SplitList(serversText);
            if (servers.Count == 0)
            {
                _netServersError = Loc.Instance["network.error.serversEmpty"];
            }
            else
            {
                foreach (var server in servers)
                {
                    if (!NetworkSettingsRules.TryParseServer(server, out _))
                    {
                        _netServersError = string.Format(Loc.Instance["network.error.server"], server);
                        break;
                    }
                }
            }
        }

        _netDohError = _netDnsMode == "doh" && !NetworkSettingsRules.IsValidDohUrl(dohText)
            ? Loc.Instance["network.error.doh"]
            : string.Empty;

        _netProxyError = string.Empty;
        if (_netProxyMode == "manual" && !NetworkSettingsRules.TryParseProxyUrl(proxyText, out _, out _))
        {
            _netProxyError = Loc.Instance["network.error.proxy"];
        }

        _netBypassError = string.Empty;
        if (_netProxyMode == "manual")
        {
            foreach (var pattern in NetworkSettingsRules.SplitList(bypassText))
            {
                if (!NetworkSettingsRules.IsValidBypassPattern(pattern))
                {
                    _netBypassError = string.Format(Loc.Instance["network.error.bypass"], pattern);
                    break;
                }
            }
        }

        _netShowsSocks4Hint = _netProxyMode == "manual" &&
                              NetworkSettingsRules.TryParseProxyUrl(proxyText, out var parsedProxy, out _) &&
                              string.Equals(parsedProxy.Scheme, "socks4", StringComparison.OrdinalIgnoreCase);
        _netShowsDohNameHint = _netDnsMode == "doh" &&
                               NetworkSettingsRules.IsValidDohUrl(dohText) &&
                               Uri.TryCreate(dohText, UriKind.Absolute, out var dohUri) &&
                               dohUri.HostNameType == UriHostNameType.Dns;
    }

    private bool NetworkInputsValid =>
        _netServersError.Length == 0 && _netDohError.Length == 0 && _netProxyError.Length == 0 && _netBypassError.Length == 0;

    private ForgeNetworkSettings BuildNetworkCandidate()
    {
        ValidateNetworkInputs();
        if (!NetworkInputsValid)
        {
            return _network;
        }

        var stored = _network;
        var serversText = _netServersEditor.Text.ToString();
        var servers = NetworkSettingsRules.SplitList(serversText);
        var dohText = _netDohEditor.Text.ToString().Trim();
        var proxyText = _netProxyUrlEditor.Text.ToString().Trim();
        var bypassText = _netBypassEditor.Text.ToString();
        var bypass = NetworkSettingsRules.SplitList(bypassText);
        return new ForgeNetworkSettings(
            Dns: _netDnsMode,
            DnsServersText: servers.All(static s => NetworkSettingsRules.TryParseServer(s, out _)) ? serversText : stored.DnsServersText,
            DohUrl: dohText.Length == 0 || NetworkSettingsRules.IsValidDohUrl(dohText) ? dohText : stored.DohUrl,
            Proxy: _netProxyMode,
            ProxyUrl: proxyText.Length == 0 || NetworkSettingsRules.TryParseProxyUrl(proxyText, out _, out _) ? proxyText : stored.ProxyUrl,
            ProxyBypassText: bypass.All(NetworkSettingsRules.IsValidBypassPattern) ? bypassText : stored.ProxyBypassText,
            LoadProblem: stored.LoadProblem);
    }

    [Command]
    private async void ApplyNetworkSettings()
    {
        var candidate = BuildNetworkCandidate();
        if (!NetworkInputsValid)
        {
            _netStatusText = Loc.Instance["network.status.invalid"];
            return;
        }

        var settingsPath = SettingsPath;
        var res = await Task.Run(() => ForgeSettingsStore.SaveNetworkSettings(settingsPath, candidate)).ConfigureAwait(true);
        if (!res.Ok)
        {
            _netStatusText = string.Format(Loc.Instance["network.status.saveFailed"], res.Message);
            return;
        }

        ForgeNetworkRuntime.Apply(candidate);
        _network = candidate with { LoadProblem = null };
        RefreshNetworkLoadProblemText();
        _netStatusText = Loc.Instance["network.status.applied"];
    }

    [Command]
    private async void TestNetworkResolution()
    {
        ValidateNetworkInputs();
        if (!NetworkInputsValid)
        {
            _netStatusText = Loc.Instance["network.status.invalid"];
            return;
        }

        var host = _netTestHostEditor.Text.ToString().Trim();
        if (host.Length == 0)
        {
            _netStatusText = Loc.Instance["network.status.testHostMissing"];
            return;
        }

        var candidate = BuildNetworkCandidate().ToCore();
        _netStatusText = string.Format(Loc.Instance["network.status.testing"], host);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            using var stack = new NetworkStack(candidate);
            var addresses = await stack.ResolveAsync(host, timeout.Token).ConfigureAwait(true);
            _netStatusText = string.Format(Loc.Instance["network.status.testOk"], host, string.Join(", ", addresses.Select(static a => a.ToString())));
        }
        catch (OperationCanceledException)
        {
            _netStatusText = string.Format(Loc.Instance["network.status.testFailed"], host, new TimeoutException().Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _netStatusText = string.Format(Loc.Instance["network.status.testFailed"], host, ex.Message);
        }
    }

    private void RenderNetworkSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["network.section"], Loc.Instance["network.hint"]);

        if (_networkLoadProblemText.Length > 0)
        {
            using (ui.Column(id: "network_load_problem").FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.StatusErrorEdge))
            {
                using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
                {
                    ui.Text(_networkLoadProblemText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["network.dns"], "network_dns"))
        {
            using (ui.Row(id: "network_dns_modes").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(16f).ItemsCenter())
            {
                ui.ForgeRadioButton(Loc.Instance["network.dns.system"], _netDnsMode == "system", SelectNetworkDnsModeCommand(0), id: "network_dns_system");
                ui.ForgeRadioButton(Loc.Instance["network.dns.servers"], _netDnsMode == "servers", SelectNetworkDnsModeCommand(1), id: "network_dns_servers");
                ui.ForgeRadioButton(Loc.Instance["network.dns.doh"], _netDnsMode == "doh", SelectNetworkDnsModeCommand(2), id: "network_dns_doh");
            }

            if (_netDnsMode == "servers")
            {
                RenderGroupDivider(ui, p, 1);
                using (ui.Column(id: "network_dns_servers_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                {
                    var serversLabel = Loc.Instance["network.dns.servers.label"];
                    ui.Text(serversLabel).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    ui.ForgeTextArea(_netServersEditor, "1.1.1.1", ariaLabel: serversLabel, minHeight: 64f, maxHeight: 120f, errorText: _netServersError, onChange: NetworkFieldsChangedCommand, id: "network_dns_servers_text", mono: true);
                }
            }

            if (_netDnsMode == "doh")
            {
                RenderGroupDivider(ui, p, 2);
                using (ui.Column(id: "network_dns_doh_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                {
                    var dohLabel = Loc.Instance["network.dns.doh.label"];
                    ui.Text(dohLabel).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                    ui.ForgeTextField(_netDohEditor, "https://1.1.1.1/dns-query", ariaLabel: dohLabel, errorText: _netDohError, onChange: NetworkFieldsChangedCommand, id: "network_doh_url", mono: true);
                    ui.Text(Loc.Instance["network.dns.doh.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    if (_netShowsDohNameHint)
                    {
                        ui.Text(Loc.Instance["network.dns.doh.nameHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusWarning).Wrap();
                    }
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["network.proxy"], "network_proxy"))
        {
            using (ui.Row(id: "network_proxy_modes").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(16f).ItemsCenter())
            {
                ui.ForgeRadioButton(Loc.Instance["network.proxy.system"], _netProxyMode == "system", SelectNetworkProxyModeCommand(0), id: "network_proxy_system");
                ui.ForgeRadioButton(Loc.Instance["network.proxy.none"], _netProxyMode == "none", SelectNetworkProxyModeCommand(1), id: "network_proxy_none");
                ui.ForgeRadioButton(Loc.Instance["network.proxy.manual"], _netProxyMode == "manual", SelectNetworkProxyModeCommand(2), id: "network_proxy_manual");
            }

            if (_netProxyMode == "manual")
            {
                RenderGroupDivider(ui, p, 1);
                using (ui.Column(id: "network_proxy_manual_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                {
                    var proxyLabel = Loc.Instance["network.proxy.url"];
                    ui.Text(proxyLabel).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.ForgeTextField(_netProxyUrlEditor, "socks5://127.0.0.1:1080", ariaLabel: proxyLabel, errorText: _netProxyError, onChange: NetworkFieldsChangedCommand, id: "network_proxy_url", mono: true);
                    ui.Text(Loc.Instance["network.proxy.url.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    if (_netShowsSocks4Hint)
                    {
                        ui.Text(Loc.Instance["network.proxy.socks4.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusWarning).Wrap();
                    }

                    var bypassLabel = Loc.Instance["network.proxy.bypass"];
                    ui.Text(bypassLabel).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Pad(new Edges(0f, 6f, 0f, 0f));
                    ui.ForgeTextArea(_netBypassEditor, "*.corp.example", ariaLabel: bypassLabel, minHeight: 64f, maxHeight: 120f, errorText: _netBypassError, onChange: NetworkFieldsChangedCommand, id: "network_proxy_bypass", mono: true);
                }
            }
        }

        using (BeginGroupCard(ui, p, string.Empty, "network_actions"))
        {
            using (ui.Column(id: "network_actions_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f))
            {
                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                {
                    using (ui.Column().Width(220f))
                    {
                        ui.ForgeTextField(_netTestHostEditor, Loc.Instance["network.test.host"], id: "network_test_host");
                    }

                    ui.ForgeButton(Loc.Instance["network.apply"], ApplyNetworkSettingsCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Small, disabled: !NetworkInputsValid, id: "network_apply");
                    ui.ForgeButton(Loc.Instance["network.test"], TestNetworkResolutionCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: !NetworkInputsValid, id: "network_test");
                }

                if (_netStatusText.Length > 0)
                {
                    ui.Text(_netStatusText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }
        }
    }

    private string NotificationPermissionStateKey() =>
        _notificationCenter.PermissionState switch
        {
            ForgeNotificationPermissionState.Granted => "notifications.permission.state.granted",
            ForgeNotificationPermissionState.Denied => "notifications.permission.state.denied",
            ForgeNotificationPermissionState.NotApplicable => "notifications.permission.state.notApplicable",
            _ => "notifications.permission.state.unknown",
        };

    [Command]
    private void ToggleNotificationsEnabled()
    {
        if (!string.IsNullOrWhiteSpace(SettingsPath))
        {
            _notificationCenter.ConfigureSettingsPath(SettingsPath);
        }

        _prefs = _prefs with { Notifications = !_prefs.Notifications };
        SavePreferences(string.Empty);
        Invalidate();
    }

    [Command]
    private void ToggleNotificationReprompt()
    {
        _prefs = _prefs with { NotificationPermissionReprompt = !_prefs.NotificationPermissionReprompt };
        SavePreferences(string.Empty);
        Invalidate();
    }

    [Command]
    private async void SendNotificationTest()
    {
        if (_notificationSendingTest)
        {
            return;
        }

        _notificationSendingTest = true;
        try
        {
            await _notificationCenter.TryShowDesktopTestAsync(
                new LocText("notifications.permission.testTitle"),
                new LocText("notifications.permission.testBody")).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("notify", "the test notification failed: " + ex.Message, ex);
        }
        finally
        {
            _notificationSendingTest = false;
            Invalidate();
        }
    }

    [Command]
    private async void OpenNotificationSystemSettings()
    {
        try
        {
            await _notificationCenter.OpenSystemSettingsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("notify", "opening notification settings failed: " + ex.Message, ex);
        }
    }

    private void RenderNotificationsSection(Ui<Command> ui, ForgePalette p)
    {
        using (BeginGroupCard(ui, p, string.Empty, "notif_master"))
        {
            RenderToggleRow(ui, p, Loc.Instance["notifications.enabled"], Loc.Instance["notifications.enabledHint"], _prefs.Notifications, 1, ToggleNotificationsEnabledCommand);
        }

        using (BeginGroupCard(ui, p, Loc.Instance["notifications.permission.section"], "notif_permission"))
        {
            using (ui.Column(id: "notif_permission_state_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f))
            {
                ui.Text(Loc.Instance[NotificationPermissionStateKey()]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Wrap();
                using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.ForgeButton(_notificationSendingTest ? Loc.Instance["notifications.permission.testRunning"] : Loc.Instance["notifications.permission.test"], SendNotificationTestCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _notificationSendingTest, id: "notification_permission_test");
                    if (_notificationCenter.CanOpenSystemSettings)
                    {
                        ui.ForgeButton(Loc.Instance["notifications.permission.openSettings"], OpenNotificationSystemSettingsCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "notification_permission_open_settings");
                    }
                }
            }

            RenderGroupDivider(ui, p, 1);
            RenderToggleRow(ui, p, Loc.Instance["notifications.permission.reprompt"], Loc.Instance["notifications.permission.repromptHint"], _prefs.NotificationPermissionReprompt, 2, ToggleNotificationRepromptCommand);
        }
    }

    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Updates
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private static readonly ForgeLocalizedLabels UpdateFrequencyLabels = new("updates.settings.frequencyDaily", "automations.settings.editor.kindWeekly", "updates.settings.frequencyNever");
    private static readonly string[] UpdateFrequencyTokens = ["daily", "weekly", "never"];
    private static readonly ForgeLocalizedLabels UpdateChannelLabels = new("updates.settings.channelStable", "updates.settings.channelBeta");
    private static readonly string[] UpdateChannelTokens = ["stable", "beta"];

    private ForgeUpdateService? EnsureUpdateService(bool startPump, bool useFallbackDataDir)
    {
        if (_sharedRuntime is not null)
        {
            _updateService = _sharedRuntime.EnsureUpdateService(startPump);
            _ownsUpdateService = false;
            return _updateService;
        }

        if (_updateService is null)
        {
            var directory = !string.IsNullOrWhiteSpace(DataDir)
                ? DataDir
                : useFallbackDataDir ? ForgeAppPaths.Create().UserDataDirectory : string.Empty;
            if (directory.Length == 0)
            {
                return null;
            }

            var version = _updateCurrentVersion.Length > 0 ? _updateCurrentVersion : ForgeSettingsStore.CurrentAppVersion();
            _updateService = new ForgeUpdateService(
                directory,
                version,
                () => _prefs.UpdatesManifestUrl,
                () => _prefs.UpdatesChannel,
                () => _prefs.UpdatesCheckFrequency);
            _ownsUpdateService = true;
        }

        if (startPump && !_updateServiceStarted && !string.IsNullOrWhiteSpace(DataDir))
        {
            _updateServiceStarted = true;
            _updateService.Start();
        }

        return _updateService;
    }

    private async Task RefreshLastUpdateCheckAsync()
    {
        try
        {
            var service = EnsureUpdateService(startPump: false, useFallbackDataDir: false);
            var at = service is null
                ? await ForgeSettingsStore.LoadLastUpdateCheckAsync(DataDir).ConfigureAwait(true)
                : await service.GetLastCheckAsync(CancellationToken.None).ConfigureAwait(true);
            _updateLastCheckAt = at;
            _updateLastCheckText = at is { } moment
                ? TextFormat.ShortStamp(moment)
                : Loc.Instance["updates.settings.lastCheckNever"];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _updateLastCheckAt = null;
            _updateLastCheckText = Loc.Instance["updates.settings.lastCheckNever"];
            Forge.Logging.ForgeLog.Warn("settings", "reading the last update check failed: " + ex.Message, ex);
        }
    }

    [Command]
    private void SelectUpdateFrequency(int idx)
    {
        var clamped = Math.Clamp(idx, 0, UpdateFrequencyTokens.Length - 1);
        _openDropdownId = 0;
        _prefs = _prefs with { UpdatesCheckFrequency = UpdateFrequencyTokens[clamped] };
        SavePreferences(string.Empty);
    }

    [Command]
    private void SelectUpdateChannel(int idx)
    {
        var clamped = Math.Clamp(idx, 0, UpdateChannelTokens.Length - 1);
        _openDropdownId = 0;
        _prefs = _prefs with { UpdatesChannel = UpdateChannelTokens[clamped] };
        SavePreferences(string.Empty);
    }

    [Command]
    private void CancelUpdateCheck()
    {
        _updateCheckCts?.Cancel();
    }

    private sealed record UpdateProgressPayload(long BytesRead, long? TotalBytes);

    [Command]
    private void UpdateProgressTick(UpdateProgressPayload payload)
    {
        if (!_updateChecking)
        {
            return;
        }

        _updateProgress = new LocText("updates.settings.progress", [TextFormat.Number(payload.BytesRead), TextFormat.Number(payload.TotalBytes)]);
        _updateProgressText = _updateProgress.Resolve();
    }

    [Command]
    private async void CheckForUpdates()
    {
        if (_updateChecking)
        {
            return;
        }

        var service = EnsureUpdateService(startPump: false, useFallbackDataDir: true);
        if (service is null)
        {
            return;
        }

        _updateChecking = true;
        _updateResult = default;
        _updateResultText = string.Empty;
        _updateProgress = default;
        _updateProgressText = string.Empty;
        _updateNotes = string.Empty;
        _updateNotesDoc = null;
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource();
        var token = _updateCheckCts.Token;
        try
        {
            var outcome = await service.CheckForUpdateAsync(
                    manual: true,
                    token,
                    progress => Post(UpdateProgressTickCommand(new UpdateProgressPayload(progress.BytesRead, progress.TotalBytes))))
                .ConfigureAwait(true);
            _updateResult = outcome.Message;
            _updateResultText = _updateResult.Resolve();
            _updateNotes = outcome.Offer?.Notes ?? string.Empty;
            _updateNotesDoc = _updateNotes.Length > 0 ? MarkdownDocument.Parse(_updateNotes) : null;
            _updateLastCheckAt = DateTimeOffset.Now;
            _updateLastCheckText = TextFormat.ShortStamp(_updateLastCheckAt.Value);
        }
        catch (OperationCanceledException)
        {
            _updateResult = new LocText("updates.result.cancelled");
            _updateResultText = _updateResult.Resolve();
            _updateNotes = string.Empty;
            _updateNotesDoc = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _updateResult = new LocText("updates.error.checkFailed", [ex.Message]);
            _updateResultText = _updateResult.Resolve();
            _updateNotes = string.Empty;
            _updateNotesDoc = null;
        }
        finally
        {
            _updateChecking = false;
            _updateProgress = default;
            _updateProgressText = string.Empty;
        }
    }

    [Command]
    private void OpenUpdateDownloadLocation()
    {
        _updateService?.OpenDownloadLocation();
    }

    [Command]
    private void InstallUpdateAndRestart()
    {
        var service = _updateService;
        if (service?.StagedOffer is null || _updateChecking || _updateInstalling)
        {
            return;
        }

        _updateConfirmVersion = service.StagedOffer.Version;
        _updateConfirmMessage = string.Format(Loc.Instance["updates.install.confirmMessage"], _updateConfirmVersion);
        _updateConfirmOpen = true;
    }

    [Command]
    private void CancelUpdateInstallConfirm()
    {
        _updateConfirmOpen = false;
    }

    [Command]
    private async void ConfirmUpdateInstall()
    {
        _updateConfirmOpen = false;
        var service = _updateService;
        if (service?.StagedOffer is null || _updateInstalling)
        {
            return;
        }

        if (_updateChecking)
        {
            _updateInstall = new LocText("updates.install.errorBusy");
            _updateInstallText = _updateInstall.Resolve();
            return;
        }

        _updateInstalling = true;
        _updateInstall = new LocText("updates.install.starting");
        _updateInstallText = _updateInstall.Resolve();
        try
        {
            var outcome = await service.InstallAndRestartAsync(CancellationToken.None).ConfigureAwait(true);
            _updateInstall = outcome.Message;
            _updateInstallText = _updateInstall.Resolve();
            if (outcome.Started)
            {
                Quit();
            }
        }
        catch (OperationCanceledException)
        {
            _updateInstall = new LocText("updates.result.cancelled");
            _updateInstallText = _updateInstall.Resolve();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _updateInstall = new LocText("updates.install.errorFailed", [ex.Message]);
            _updateInstallText = _updateInstall.Resolve();
        }
        finally
        {
            _updateInstalling = false;
        }
    }

    private void RenderUpdateConfirmDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_updateConfirmOpen)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            Loc.Instance["updates.install.confirmTitle"],
            CancelUpdateInstallConfirmCommand,
            ForgeIcons.Close,
            width: 460f,
            id: "update_install_confirm"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(_updateConfirmMessage)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextPrimary)
                    .Wrap();
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelUpdateInstallConfirmCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "update_confirm_cancel");
                ui.ForgeButton(Loc.Instance["updates.install.confirmAction"], ConfirmUpdateInstallCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "update_confirm_ok");
            }
        }
    }

    private void RenderUpdatesSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionSubtitle(ui, p, Loc.Instance["updates.settings.hint"]);

        using (BeginGroupCard(ui, p, string.Empty, "updates_settings"))
        {
            using (ui.Column(id: "updates_manifest_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(4f))
            {
                ui.Text(Loc.Instance["updates.settings.manifestUrl"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                ui.Text(_updateManifestDisplay).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Wrap().Selectable(true);
                ui.Text(Loc.Instance["updates.settings.manifestUrlHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }

            RenderGroupDivider(ui, p, 1);
            RenderDropdownRow(ui, p, Loc.Instance["updates.settings.frequency"], string.Empty, UpdateFrequencyLabels.Value, Array.IndexOf(UpdateFrequencyTokens, _prefs.UpdatesCheckFrequency) is var f && f >= 0 ? f : 0, 42, SelectUpdateFrequencyCommand, minWidth: 180f);
            RenderGroupDivider(ui, p, 2);
            RenderDropdownRow(ui, p, Loc.Instance["updates.settings.channel"], string.Empty, UpdateChannelLabels.Value, string.Equals(_prefs.UpdatesChannel, "beta", StringComparison.Ordinal) ? 1 : 0, 43, SelectUpdateChannelCommand, minWidth: 180f);
        }

        var service = _updateService;
        var hasStagedPath = service?.StagedPackagePath is not null;
        var hasStagedOffer = service?.StagedOffer is not null;
        using (BeginGroupCard(ui, p, string.Empty, "updates_actions"))
        {
            using (ui.Row(id: "updates_current_version").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(16f).ItemsCenter())
            {
                ui.Text(Loc.Instance["updates.settings.currentVersion"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                ui.Text(_updateCurrentVersion).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary);
            }

            RenderGroupDivider(ui, p, 1);
            RenderInfoRow(ui, p, Loc.Instance["updates.settings.lastCheck"], _updateLastCheckText, rowId: "updates_last_check");
            RenderGroupDivider(ui, p, 2);
            using (ui.Column().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f))
            {
                using (ui.Row(id: "updates_actions_row").FillWidth().Gap(8f).Wrap().ItemsCenter())
                {
                    ui.ForgeButton(Loc.Instance["updates.settings.checkNow"], CheckForUpdatesCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _updateChecking, id: "updates_check_now");
                    if (_updateChecking)
                    {
                        ui.ForgeButton(Loc.Instance["updates.settings.cancel"], CancelUpdateCheckCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "updates_cancel");
                    }

                    if (hasStagedPath)
                    {
                        ui.ForgeButton(Loc.Instance["updates.settings.openDownloadLocation"], OpenUpdateDownloadLocationCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "updates_open_download_location");
                    }

                    ui.ForgeButton(Loc.Instance["updates.settings.install"], InstallUpdateAndRestartCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Small, disabled: _updateChecking || _updateInstalling || !hasStagedOffer, id: "updates_install_restart");
                }

                ui.Text(Loc.Instance["updates.settings.installHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                if (_updateInstallText.Length > 0)
                {
                    ui.Text(_updateInstallText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                }

                if (_updateChecking && _updateProgressText.Length > 0)
                {
                    ui.Text(_updateProgressText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                }

                if (_updateResultText.Length > 0)
                {
                    ui.Text(_updateResultText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                }

                if (_updateNotesDoc is not null)
                {
                    ForgeTranscript.RenderMarkdownDocument<Command>(ui, p, _updateNotesDoc, ForgeTranscript.GetRichTextStyle(p), null, 7_001_000, enableCodeBlocks: false);
                }
            }
        }
    }

    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Environment
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private bool UiUsesCjkGlyphs()
    {
        var language = _prefs.Language.ToLowerInvariant();
        if (language.StartsWith("en", StringComparison.Ordinal) || language == "english")
        {
            return false;
        }

        if (language.StartsWith("zh", StringComparison.Ordinal) || language == "chinese")
        {
            return true;
        }

        return string.Equals(SystemLanguageEndonym(), "中文(简体)", StringComparison.Ordinal);
    }

    private void BuildEnvironmentPaths()
    {
        _environmentPaths.Clear();
        _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.file"], SettingsPath));
        _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.data"], DataDir));
        _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.workspace"], WorkspaceDir));
        _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.generalWorkspace"], GeneralWorkspaceDirectory()));
        _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.hostData"], Path.Combine(DataDir, "extension-host")));
        _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.plugins"], Path.Combine(DataDir, "extension-host", "plugins")));
        var preferenceProblem = ForgeSettingsStore.ProbePreferencesFile(SettingsPath);
        if (preferenceProblem is { Length: > 0 })
        {
            _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.preferences"], preferenceProblem));
        }

        if (_extUnavailable.Length > 0)
        {
            _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.host"], _extUnavailable));
        }

        if (!string.IsNullOrWhiteSpace(SettingsPath))
        {
            // _mcpServers is only filled while the MCP section is open (and is cleared at startup under a host), so the
            // environment page reads the files itself instead of reporting an empty list.
            var mcp = _host is null ? null : LoadMcpListSnapshot(DataDir, WorkspaceDir);
            _environmentPaths.Add(new EnvPathView(
                Loc.Instance["settings.path.mcp"],
                string.Format(
                    Loc.Instance["diag.mcpDetail"],
                    TextFormat.Number(mcp?.Servers.Count ?? _mcpServers.Count),
                    TextFormat.Number(mcp?.FileDiagnostics.Count ?? _mcpDiagnostics.Count))));
        }

        if (_editorPathAvailable)
        {
            var detail = _editorPathProblem.Length > 0
                ? string.Format(
                    Loc.Instance["diag.editorDetailWithProblem"],
                    TextFormat.Number(_editorPathLanguageCount),
                    TextFormat.Number(_editorPathGrammarCount),
                    _editorPathProblem)
                : string.Format(
                    Loc.Instance["diag.editorDetail"],
                    TextFormat.Number(_editorPathLanguageCount),
                    TextFormat.Number(_editorPathGrammarCount));
            _environmentPaths.Add(new EnvPathView(Loc.Instance["settings.path.editor"], detail));
        }
    }

    private void RefreshEnvironmentLocalizedPaths()
    {
        if (_environmentPaths.Count > 0)
        {
            BuildEnvironmentPaths();
        }
    }

    private async Task LoadEditorEnvironmentInfoAsync()
    {
        try
        {
            var workspace = WorkspaceDir;
            var info = await Task.Run(async () =>
            {
                var languages = await Forge.Editor.Languages.LanguageRegistry.LoadAsync(workspacePath: null).ConfigureAwait(false);
                IReadOnlyList<Forge.Editor.Languages.DiscoveredLanguageServer> discovered = [];
                try
                {
                    discovered = Forge.Editor.Languages.LanguageServerDiscovery.Discover();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Forge.Logging.ForgeLog.Warn("settings", "language server discovery failed: " + ex.Message, ex);
                }

                languages = languages.WithDiscoveredServers(discovered);
                var problem = languages.LoadErrors.Count == 0 ? string.Empty : languages.LoadErrors[0];
                var grammarCount = Enum.GetValues<ForgeCodeLanguage>().Length - 1;
                return (LanguageCount: languages.Languages.Count, GrammarCount: grammarCount, Problem: problem);
            }).ConfigureAwait(true);
            _editorPathAvailable = true;
            _editorPathLanguageCount = info.LanguageCount;
            _editorPathGrammarCount = info.GrammarCount;
            _editorPathProblem = info.Problem;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _editorPathAvailable = false;
            Forge.Logging.ForgeLog.Warn("settings", "editor environment details could not be read: " + ex.Message, ex);
        }

        BuildEnvironmentPaths();
        if (!_closed)
        {
            Invalidate();
        }
    }

    private void RefreshEnvironmentSection()
    {
        BuildEnvironmentPaths();
        if (!_editorPathLoadStarted)
        {
            _editorPathLoadStarted = true;
            _ = LoadEditorEnvironmentInfoAsync();
        }

        ReloadEnvironmentDependencies();
        if (!_environmentProbeStarted)
        {
            StartEnvironmentProbe();
        }
        else if (_prerequisiteService is not null)
        {
            _ = _prerequisiteService.Refresh(ForgeCjkFontProbe.Check());
        }
    }

    private PrerequisiteService EnsurePrerequisiteService()
    {
        if (_prerequisiteService is not null)
        {
            return _prerequisiteService;
        }

        if (_sharedRuntime is not null)
        {
            var shared = _sharedRuntime.EnsurePrerequisites();
            shared.Changed += OnEnvironmentReportChanged;
            _prerequisiteService = shared;
            _ownsPrerequisiteService = false;
            return shared;
        }

        var root = !string.IsNullOrWhiteSpace(DataDir)
            ? DataDir
            : Path.Combine(Path.GetTempPath(), "forge-settings-environment");
        var http = new HttpClient(
            ForgeNetworkRuntime.Stack.CreateHandler(new NetworkHandlerOptions
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            }),
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _prerequisiteHttp = http;
        var installer = new DependencyInstaller(http, root);
        var service = PrerequisiteService.Start(root, installer, http, UiUsesCjkGlyphs, () => _prefs.GitGhPath);
        service.Changed += OnEnvironmentReportChanged;
        _prerequisiteService = service;
        _ownsPrerequisiteService = true;
        return service;
    }

    private void OnEnvironmentReportChanged(EnvironmentReport report)
    {
        Post(ApplyEnvironmentReportCommand(report));
    }

    private void DisposeEnvironmentRuntime()
    {
        _environmentInstallCts?.Cancel();
        _environmentInstallCts?.Dispose();
        _environmentInstallCts = null;
        var service = _prerequisiteService;
        var owned = _ownsPrerequisiteService;
        _prerequisiteService = null;
        _ownsPrerequisiteService = false;
        if (service is not null)
        {
            service.Changed -= OnEnvironmentReportChanged;
            if (owned)
            {
                service.Dispose();
            }
        }

        _prerequisiteHttp?.Dispose();
        _prerequisiteHttp = null;
    }

    private static string EnvironmentKindToken(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.Git => "git",
        PrerequisiteKind.PowerShell => "pwsh",
        PrerequisiteKind.GitHubCli => "gh",
        _ => "fonts",
    };

    private static PrerequisiteKind ParseEnvironmentKind(string kind) => kind switch
    {
        "git" => PrerequisiteKind.Git,
        "pwsh" => PrerequisiteKind.PowerShell,
        "gh" => PrerequisiteKind.GitHubCli,
        _ => PrerequisiteKind.CjkFonts,
    };

    private static string EnvironmentTitle(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.Git => Loc.Instance["environment.item.git"],
        PrerequisiteKind.PowerShell => Loc.Instance["environment.item.pwsh"],
        PrerequisiteKind.GitHubCli => Loc.Instance["environment.item.gh"],
        _ => Loc.Instance["environment.item.fonts"],
    };

    private static string EnvironmentLevelText(PrerequisiteLevel level) => level switch
    {
        PrerequisiteLevel.Blocking => Loc.Instance["environment.level.blocking"],
        PrerequisiteLevel.Recommended => Loc.Instance["environment.level.recommended"],
        _ => Loc.Instance["environment.level.optional"],
    };

    private static string EnvironmentStateText(PrerequisiteState state) => state switch
    {
        PrerequisiteState.Ready => Loc.Instance["environment.state.ready"],
        PrerequisiteState.NotOnPath => Loc.Instance["environment.state.notOnPath"],
        PrerequisiteState.TooOld => Loc.Instance["environment.state.tooOld"],
        PrerequisiteState.Unknown => Loc.Instance["environment.state.unknown"],
        _ => Loc.Instance["environment.state.notInstalled"],
    };

    private static string EnvironmentImpactText(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.Git => Loc.Instance["environment.impact.git"],
        PrerequisiteKind.PowerShell => Loc.Instance["environment.impact.pwsh"],
        PrerequisiteKind.GitHubCli => Loc.Instance["environment.impact.gh"],
        _ => Loc.Instance["environment.impact.fonts"],
    };

    private void StartEnvironmentProbe()
    {
        if (_environmentProbeStarted)
        {
            return;
        }

        _environmentProbeStarted = true;
        var service = EnsurePrerequisiteService();
        _ = service.Refresh(ForgeCjkFontProbe.Check());
    }

    [Command]
    private void ApplyEnvironmentReport(EnvironmentReport report)
    {
        _lastEnvironmentReport = report;
        _environmentReportReady = report.Items.Count > 0 && !report.HasProblems;
        _environmentRows.Clear();
        foreach (var item in report.Items)
        {
            var isReady = item.State == PrerequisiteState.Ready;
            var detail = new List<string>(3);
            if (item.Path is { Length: > 0 } path)
            {
                var prefix = item.Version is { Length: > 0 } version ? version + " · " : string.Empty;
                detail.Add(string.Format(Loc.Instance["environment.settings.using"], prefix + path));
            }
            else if (item.Version is { Length: > 0 } onlyVersion)
            {
                detail.Add(string.Format(Loc.Instance["environment.settings.using"], onlyVersion));
            }

            if (!isReady && item.Searched.Count > 0)
            {
                var shown = item.Searched.Take(4).ToList();
                var text = string.Join(" · ", shown);
                if (item.Searched.Count > shown.Count)
                {
                    text += " · …";
                }

                detail.Add(string.Format(Loc.Instance["environment.settings.searched"], text));
            }

            var kindToken = EnvironmentKindToken(item.Kind);
            _environmentRows.Add(new EnvRowView(
                EnvironmentTitle(item.Kind),
                EnvironmentLevelText(item.Level),
                EnvironmentStateText(item.State),
                EnvironmentImpactText(item.Kind),
                item.Kind == PrerequisiteKind.Git ? string.Format(Loc.Instance["environment.settings.required"], "2.25+") : string.Empty,
                string.Join(Environment.NewLine, detail),
                isReady,
                HasInstall: item.Kind == PrerequisiteKind.Git && !isReady,
                HasDownload: item.Kind != PrerequisiteKind.CjkFonts,
                kindToken,
                "env_row_" + kindToken,
                "environment_install_" + kindToken,
                "environment_download_" + kindToken));
        }

        ReloadEnvironmentDependencies();
    }

    private void ReloadEnvironmentDependencies()
    {
        _environmentDependencies.Clear();
        var service = _prerequisiteService;
        if (service is null)
        {
            return;
        }

        foreach (var installed in service.Installed)
        {
            var caption = installed.Label + " " + installed.Version;
            var size = string.Format(Loc.Instance["environment.cleanup.size"], TextFormat.Number(installed.Bytes / (1024 * 1024)));
            _environmentDependencies.Add(new EnvDependencyView(
                installed,
                caption,
                size,
                "env_dep_" + _environmentDependencies.Count.ToString(CultureInfo.InvariantCulture)));
        }
    }

    [Command]
    private async void RefreshPrerequisites()
    {
        var service = _prerequisiteService;
        if (service is null)
        {
            StartEnvironmentProbe();
            return;
        }

        await service.Refresh(ForgeCjkFontProbe.Check()).ConfigureAwait(true);
    }

    [Command]
    private void BeginEnvironmentInstall(string kind)
    {
        var prerequisite = ParseEnvironmentKind(kind);
        if (prerequisite != PrerequisiteKind.Git || _environmentInstalling)
        {
            return;
        }

        var service = EnsurePrerequisiteService();
        _environmentPendingKind = prerequisite;
        _environmentPendingDirectory = service.InstallDirectory(prerequisite);
        _environmentPendingTitle = EnvironmentTitle(prerequisite);
        _environmentPendingUrl = string.Empty;
        _environmentPendingSizeBytes = 0;
        UpdateEnvironmentPendingTexts();
        SetEnvironmentInstallStatus(new LocText("environment.install.preparing"));
        _environmentHasPending = true;
        _ = FillEnvironmentPendingAsync(prerequisite);
    }

    private async Task FillEnvironmentPendingAsync(PrerequisiteKind kind)
    {
        var service = _prerequisiteService;
        if (service is null)
        {
            return;
        }

        var entry = (await service.CatalogAsync(CancellationToken.None).ConfigureAwait(true)).Tool("git", DependencyInstaller.Rid);
        if (_environmentInstalling || !_environmentHasPending || _environmentPendingKind != kind)
        {
            return;
        }

        if (entry is null)
        {
            SetEnvironmentInstallStatus(new LocText("environment.install.noPayload"));
            return;
        }

        _environmentPendingUrl = entry.Url;
        _environmentPendingSizeBytes = entry.SizeBytes;
        UpdateEnvironmentPendingTexts();
        ClearEnvironmentInstallStatus();
    }

    private void UpdateEnvironmentPendingTexts()
    {
        if (_environmentPendingDirectory.Length == 0)
        {
            return;
        }

        _environmentPendingTitle = EnvironmentTitle(_environmentPendingKind);
        _environmentPendingTarget = string.Format(Loc.Instance["environment.install.target"], _environmentPendingDirectory);
        _environmentPendingSize = _environmentPendingSizeBytes > 0
            ? string.Format(Loc.Instance["environment.install.size"], TextFormat.Number(_environmentPendingSizeBytes / (1024 * 1024)))
            : string.Empty;
    }

    private void SetEnvironmentInstallStatus(LocText text)
    {
        _environmentInstallStatusLoc = text;
        _environmentInstallStatus = text.Resolve();
    }

    private void ClearEnvironmentInstallStatus()
    {
        _environmentInstallStatusLoc = default;
        _environmentInstallStatus = string.Empty;
    }

    [Command]
    private async void ConfirmEnvironmentInstall()
    {
        var service = _prerequisiteService;
        if (!_environmentHasPending || _environmentInstalling || service is null)
        {
            return;
        }

        _environmentInstalling = true;
        _environmentPendingPercent = 0;
        _environmentProgressPercent = 0;
        _environmentInstallCts?.Dispose();
        var cts = new CancellationTokenSource();
        _environmentInstallCts = cts;
        var token = cts.Token;
        try
        {
            var catalog = await service.CatalogAsync(token).ConfigureAwait(true);
            if (catalog.Tool("git", DependencyInstaller.Rid) is null)
            {
                SetEnvironmentInstallStatus(new LocText("environment.install.noPayload"));
                return;
            }

            SetEnvironmentInstallStatus(new LocText("environment.install.downloading", ["0%"]));
            await service.InstallAsync(PrerequisiteKind.Git, OnEnvironmentInstallProgress, token).ConfigureAwait(true);
            _environmentProgressPercent = 100;
            SetEnvironmentInstallStatus(new LocText("environment.install.done"));
            _environmentHasPending = false;
        }
        catch (OperationCanceledException)
        {
            SetEnvironmentInstallStatus(new LocText("environment.install.cancelled"));
        }
        catch (PayloadFetchException exception)
        {
            SetEnvironmentInstallStatus(new LocText("environment.install.failed", [DescribeEnvironmentInstallFailure(exception)]));
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SetEnvironmentInstallStatus(new LocText("environment.install.failed", [exception.Message]));
        }
        finally
        {
            _environmentInstalling = false;
            ReloadEnvironmentDependencies();
        }
    }

    private void OnEnvironmentInstallProgress(PayloadProgress value)
    {
        if (value.Total is not { } total || total <= 0)
        {
            return;
        }

        var percent = (int)Math.Min(100L, value.Bytes * 100L / total);
        if (percent != Volatile.Read(ref _environmentPendingPercent))
        {
            Volatile.Write(ref _environmentPendingPercent, percent);
            Post(ApplyEnvironmentInstallProgressCommand);
        }
    }

    [Command]
    private void ApplyEnvironmentInstallProgress()
    {
        if (!_environmentInstalling)
        {
            return;
        }

        var percent = Volatile.Read(ref _environmentPendingPercent);
        _environmentProgressPercent = percent;
        SetEnvironmentInstallStatus(new LocText("environment.install.downloading", [percent.ToString(CultureInfo.InvariantCulture) + "%"]));
    }

    private static LocText DescribeEnvironmentInstallFailure(PayloadFetchException exception) => exception.Failure switch
    {
        PayloadFailure.Http => new LocText("environment.install.http", [exception.StatusCode.ToString(CultureInfo.InvariantCulture)]),
        PayloadFailure.TooLarge => new LocText("environment.install.tooLarge"),
        PayloadFailure.Empty => new LocText("environment.install.empty"),
        PayloadFailure.SizeMismatch => new LocText("environment.install.sizeMismatch"),
        PayloadFailure.HashMismatch => new LocText("environment.install.hashMismatch"),
        _ => LocText.Literal(exception.Message),
    };

    [Command]
    private void CancelEnvironmentInstall()
    {
        _environmentInstallCts?.Cancel();
    }

    [Command]
    private void DismissEnvironmentInstall()
    {
        if (!_environmentInstalling)
        {
            _environmentHasPending = false;
        }
    }

    [Command]
    private void OpenEnvironmentDownloadPage(string kind)
    {
        _openDropdownId = 0;
        var prerequisite = ParseEnvironmentKind(kind);
        var url = prerequisite switch
        {
            PrerequisiteKind.Git => "https://git-scm.com/downloads",
            PrerequisiteKind.PowerShell => "https://github.com/PowerShell/PowerShell/releases",
            PrerequisiteKind.GitHubCli => "https://cli.github.com/",
            _ => string.Empty,
        };
        if (url.Length == 0)
        {
            return;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "opening the environment download page failed: " + exception.Message, exception);
        }
    }

    [Command]
    private async void RemoveEnvironmentDependency(int index)
    {
        if (index < 0 || index >= _environmentDependencies.Count || _prerequisiteService is null)
        {
            return;
        }

        var dependency = _environmentDependencies[index];
        try
        {
            await _prerequisiteService.RemoveAsync(dependency.Model, CancellationToken.None).ConfigureAwait(true);
            SetEnvironmentInstallStatus(new LocText("environment.cleanup.done", [TextFormat.Number(dependency.Model.Bytes / (1024 * 1024))]));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetEnvironmentInstallStatus(new LocText("environment.cleanup.failed", [exception.Message]));
        }
        finally
        {
            ReloadEnvironmentDependencies();
        }
    }

    private void RenderEnvironmentSection(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Row(id: "environment_header").FillWidth().Gap(16f).ItemsCenter())
        {
            using (ui.Column().Grow().MinWidth(0f).Gap(4f))
            {
                ui.Text(Loc.Instance["environment.settings.title"]).FontSize(18f).UiBold().TextColor(p.TextPrimary);
                ui.Text(Loc.Instance["environment.settings.hint"])
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextSecondary)
                    .Wrap();
            }

            ui.ForgeButton(Loc.Instance["environment.action.recheck"], RefreshPrerequisitesCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "environment_recheck");
        }

        using (BeginGroupCard(ui, p, string.Empty, "environment_rows_card"))
        {
            if (_environmentRows.Count == 0)
            {
                using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
                {
                    ui.Text(Loc.Instance["environment.settings.empty"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }
            else
            {
                if (_environmentReportReady)
                {
                    using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).ItemsCenter())
                    {
                        ui.ForgeGroupBadge(Loc.Instance["environment.settings.ready"], ForgeTone.Success);
                    }

                    RenderGroupDivider(ui, p, 7000);
                }

                for (var i = 0; i < _environmentRows.Count; i++)
                {
                    var row = _environmentRows[i];
                    using (ui.Column(id: row.RowId).FillWidth().BorderBottom(1f, p.DividerSubtle).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                    {
                        using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                        {
                            ui.Text(row.Title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                            ui.ForgeGroupBadge(row.Level, ForgeTone.Neutral);
                            if (row.Required.Length > 0)
                            {
                                ui.Text(row.Required).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                            }

                            ui.Spacer();
                            ui.ForgeGroupBadge(row.State, ForgeTone.Info);
                        }

                        ui.Text(row.Impact).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        if (row.Detail.Length > 0)
                        {
                            ui.Text(row.Detail).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }

                        if (row.HasInstall || row.HasDownload)
                        {
                            using (ui.Row().Gap(8f).ItemsCenter())
                            {
                                if (row.HasInstall)
                                {
                                    ui.ForgeButton(Loc.Instance["environment.install.start"], BeginEnvironmentInstallCommand(row.Kind), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: row.InstallId);
                                }

                                if (row.HasDownload)
                                {
                                    ui.ForgeButton(Loc.Instance["environment.action.download"], OpenEnvironmentDownloadPageCommand(row.Kind), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: row.DownloadId);
                                }
                            }
                        }
                    }
                }
            }
        }

        if (_environmentHasPending)
        {
            using (BeginGroupCard(ui, p, string.Empty, "environment_install_confirm"))
            {
                using (ui.Column().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                {
                    ui.Text(_environmentPendingTitle).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    if (_environmentPendingUrl.Length > 0)
                    {
                        ui.Text(_environmentPendingUrl).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    }

                    ui.Text(_environmentPendingTarget).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    if (_environmentPendingSize.Length > 0)
                    {
                        ui.Text(_environmentPendingSize).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    }

                    if (_environmentInstallStatus.Length > 0)
                    {
                        ui.Text(_environmentInstallStatus).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    }

                    if (_environmentInstalling)
                    {
                        ui.Progress(_environmentProgressPercent / 100f).FillWidth().Height(6f).Radius(3f).Label(Loc.Instance["environment.install.downloading"]);
                    }

                    using (ui.Row().Gap(8f).ItemsCenter())
                    {
                        if (!_environmentInstalling)
                        {
                            ui.ForgeButton(Loc.Instance["environment.install.confirm"], ConfirmEnvironmentInstallCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "environment_install_run");
                        }
                        else
                        {
                            ui.ForgeButton(Loc.Instance["environment.install.cancelDownload"], CancelEnvironmentInstallCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "environment_install_cancel");
                        }

                        if (!_environmentInstalling)
                        {
                            ui.ForgeButton(Loc.Instance["environment.install.cancel"], DismissEnvironmentInstallCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "environment_install_dismiss");
                        }
                    }
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["settings.diagnostics.group"], "environment_diagnostics"))
        {
            RenderNumericRow(ui, p, Loc.Instance["resources.settings.tailLines"], Loc.Instance["resources.settings.tailLinesHint"], _prefs.InspectorLogTailLines, 20, 1000, 50, "inspector_tail_lines");
        }

        using (BeginGroupCard(ui, p, Loc.Instance["settings.section.paths"], "environment_paths"))
        {
            for (var i = 0; i < _environmentPaths.Count; i++)
            {
                var line = _environmentPaths[i];
                using (ui.Row(id: line.Label).FillWidth().BorderBottom(1f, p.DividerSubtle).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(16f).ItemsCenter())
                {
                    ui.Text(line.Label).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary).Width(180f);
                    ui.Text(line.Value).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextMuted).Ellipsis().Grow().Tooltip(line.Value);
                }
            }
        }

        using (ui.Column(id: "environment_cleanup_group").FillWidth().Gap(6f))
        {
            ui.Text(Loc.Instance["environment.cleanup.title"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
            using (ui.Column(id: "environment_cleanup").FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.StatusErrorEdge).Clip())
            {
                if (_environmentDependencies.Count == 0)
                {
                    using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
                    {
                        ui.Text(Loc.Instance["environment.cleanup.empty"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    }
                }
                else
                {
                    for (var i = 0; i < _environmentDependencies.Count; i++)
                    {
                        var dep = _environmentDependencies[i];
                        using (ui.Row(id: dep.RowId).FillWidth().BorderBottom(1f, p.DividerSubtle).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f).ItemsCenter())
                        {
                            ui.Text(dep.Caption).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                            ui.ForgeGroupBadge(dep.SizeText, ForgeTone.Neutral);
                            ui.Spacer();
                            ui.ForgeButton(Loc.Instance["environment.cleanup.remove"], RemoveEnvironmentDependencyCommand(i), tier: ForgeButtonTier.Danger, size: ForgeButtonSize.Small, id: "environment_cleanup_remove");
                        }
                    }
                }
            }
        }
    }

    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━
    // Automations
    // ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━

    private static readonly ForgeLocalizedLabels AutomationActionLabels = new("automations.settings.editor.actionPrompt", "automations.settings.editor.actionRemind");
    private static readonly ForgeLocalizedLabels AutomationPlacementLabels = new("automations.settings.editor.placementScratch", "automations.settings.editor.placementFork", "automations.settings.editor.placementScout");
    private static readonly ForgeLocalizedLabels AutomationTriggerKindLabels = new("automations.settings.editor.kindHourly", "automations.settings.editor.kindDaily", "automations.settings.editor.kindWeekly", "automations.settings.editor.kindCron");
    private static readonly ForgeLocalizedLabels AutomationDaysLabels =
        new("automations.settings.day.mon", "automations.settings.day.tue", "automations.settings.day.wed", "automations.settings.day.thu", "automations.settings.day.fri", "automations.settings.day.sat", "automations.settings.day.sun");
    private static readonly int[] AutomationDayOrder = [1, 2, 3, 4, 5, 6, 0];

    private sealed record AutomationRunRowView(string Status, string Source, string Time, string Usage, string Message, string SessionId);

    private sealed class AutomationTriggerDraft
    {
        public int Kind; // 0 = hourly, 1 = daily, 2 = weekly, 3 = cron
        public int IntervalHours = 1;
        public int Minute;
        public bool[] Days = new bool[7];
        public string TimesText = "09:00";
        public string CronText = string.Empty;
        public readonly TextEditor TimesEditor = new() { Multiline = false };
        public readonly TextEditor CronEditor = new() { Multiline = false };
        public readonly NumberState IntervalState = new(1, 1, 12, 1);
        public readonly NumberState MinuteState = new(0, 0, 59, 1);
    }

    private bool AutomationExists(string id)
    {
        if (BuiltInAutomations.IsBuiltIn(id))
        {
            return true;
        }

        foreach (var def in _automationConfig.Definitions)
        {
            if (string.Equals(def.Id, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsBuiltInAutomationEnabled(string id) =>
        !_automationConfig.DisabledBuiltIns.Contains(id, StringComparer.Ordinal);

    private AutomationDefinition? FindUserAutomation(string id)
    {
        foreach (var def in _automationConfig.Definitions)
        {
            if (string.Equals(def.Id, id, StringComparison.Ordinal))
            {
                return def;
            }
        }

        return null;
    }

    private static List<AutomationDefinitionError> BuildAutomationErrors(AutomationConfigLoad load)
    {
        var errors = new List<AutomationDefinitionError>(load.Errors);
        for (var index = 0; index < load.Config.Definitions.Count; index++)
        {
            var definition = load.Config.Definitions[index];
            for (var triggerIndex = 0; triggerIndex < definition.Triggers.Count; triggerIndex++)
            {
                if (!Forge.Core.Automations.AutomationSchedule.TryCreate(definition.Triggers[triggerIndex], out _, out var error))
                {
                    var position = (triggerIndex + 1).ToString(CultureInfo.InvariantCulture);
                    var detail = error ?? string.Empty;
                    errors.Add(new AutomationDefinitionError(
                        index,
                        definition.Id,
                        string.Format(CultureInfo.InvariantCulture, "Trigger {0}: {1}", position, detail))
                    {
                        MessageKey = "automations.settings.error.trigger",
                        MessageArgs = [position, detail],
                    });
                }
            }
        }

        return errors;
    }

    private void RefreshAutomationLocalizedCaches()
    {
        var eventTrigger = Loc.Instance["automations.settings.trigger.event"];
        _builtInAutomationRows =
        [
            (BuiltInAutomations.QuotaResume, Loc.Instance["automations.settings.builtin.quotaResume"], eventTrigger),
            (BuiltInAutomations.CiChain, Loc.Instance["automations.settings.builtin.ciChain"], eventTrigger),
            (BuiltInAutomations.SessionWatch, Loc.Instance["automations.settings.builtin.sessionWatch"], eventTrigger),
            (BuiltInAutomations.Housekeeping, Loc.Instance["automations.settings.builtin.housekeeping"], string.Format(Loc.Instance["automations.settings.trigger.daily"], "04:00")),
            (BuiltInAutomations.ModelCatalogRefresh, Loc.Instance["automations.settings.builtin.modelCatalog"], string.Format(Loc.Instance["automations.settings.trigger.daily"], "05:00")),
        ];

        _automationErrorTexts.Clear();
        for (var i = 0; i < _automationErrors.Count; i++)
        {
            var error = _automationErrors[i];
            var message = error.MessageKey is { Length: > 0 } key
                ? Loc.Instance.Format(key, [.. error.MessageArgs])
                : error.Message;
            _automationErrorTexts.Add(error.Index < 0
                ? string.Format(Loc.Instance["automations.settings.list.configFileError"], message)
                : string.Format(
                    Loc.Instance["automations.settings.list.configError"],
                    (error.Index + 1).ToString(CultureInfo.InvariantCulture),
                    error.Id ?? "?",
                    message));
        }
    }

    private void RefreshUpdatesLocalizedCache()
    {
        _updateLastCheckText = _updateLastCheckAt is { } at
            ? TextFormat.ShortStamp(at)
            : Loc.Instance["updates.settings.lastCheckNever"];
        _updateResultText = _updateResult.Resolve();
        _updateProgressText = _updateProgress.Resolve();
        _updateInstallText = _updateInstall.Resolve();
        if (_updateConfirmOpen)
        {
            _updateConfirmMessage = string.Format(Loc.Instance["updates.install.confirmMessage"], _updateConfirmVersion);
        }

        UpdateEnvironmentPendingTexts();
        _environmentInstallStatus = _environmentInstallStatusLoc.Resolve();
    }

    private async Task<bool> PersistAutomationConfigAsync()
    {
        if (CanPersist && !string.IsNullOrWhiteSpace(DataDir))
        {
            try
            {
                // Through the one automation runtime: it persists the file and tells the running scheduler, so an edit
                // cannot land in settings that the engine still ignores.
                await EnsureAutomationRuntime().UpdateConfigAsync(_automationConfig, CancellationToken.None).ConfigureAwait(true);
                _automationProblem = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _automationProblem = string.Format(Loc.Instance["automations.settings.list.actionFailed"], ex.Message);
                return false;
            }
        }

        var res = ForgeSettingsStore.SaveAutomationConfig(DataDir, _automationConfig);
        _automationProblem = res.Ok ? string.Empty : string.Format(Loc.Instance["automations.settings.list.actionFailed"], res.Message);
        return res.Ok;
    }

    private async void PersistAutomationConfig()
    {
        await PersistAutomationConfigAsync().ConfigureAwait(true);
    }

    private static string AutomationStatusText(AutomationRunStatus status) => status switch
    {
        AutomationRunStatus.Running => Loc.Instance["automations.settings.status.running"],
        AutomationRunStatus.WaitingIdle => Loc.Instance["automations.settings.status.waitingIdle"],
        AutomationRunStatus.WaitingQuota => Loc.Instance["automations.settings.status.waitingQuota"],
        AutomationRunStatus.Completed => Loc.Instance["automations.settings.status.completed"],
        AutomationRunStatus.Failed => Loc.Instance["automations.settings.status.failed"],
        AutomationRunStatus.Cancelled => Loc.Instance["automations.settings.status.cancelled"],
        AutomationRunStatus.Interrupted => Loc.Instance["automations.settings.status.interrupted"],
        _ => Loc.Instance["automations.settings.status.skipped"],
    };

    private static string AutomationSourceText(AutomationTriggerSource source) => source switch
    {
        AutomationTriggerSource.Schedule => Loc.Instance["automations.settings.source.schedule"],
        AutomationTriggerSource.CatchUp => Loc.Instance["automations.settings.source.catchUp"],
        AutomationTriggerSource.Manual => Loc.Instance["automations.settings.source.manual"],
        AutomationTriggerSource.Event => Loc.Instance["automations.settings.source.event"],
        _ => Loc.Instance["automations.settings.source.chain"],
    };

    private static string AutomationMoment(DateTimeOffset moment) =>
        moment.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string AutomationTimeText(AutomationTime time) =>
        time.Hour.ToString("00", CultureInfo.InvariantCulture) + ":" + time.Minute.ToString("00", CultureInfo.InvariantCulture);

    private static bool IsEventOnlyAutomation(string id) =>
        id is BuiltInAutomations.QuotaResume or BuiltInAutomations.CiChain or BuiltInAutomations.SessionWatch;

    private static string SummarizeAutomationTrigger(AutomationTrigger trigger)
    {
        var loc = Loc.Instance;
        var times = string.Join(", ", trigger.Times.Select(AutomationTimeText));
        switch (trigger.Kind)
        {
            case AutomationTriggerKind.Hourly:
                var minute = trigger.Minute.ToString(CultureInfo.InvariantCulture);
                return trigger.IntervalHours <= 1
                    ? string.Format(loc["automations.settings.trigger.hourlyOne"], minute)
                    : string.Format(loc["automations.settings.trigger.hourlyMany"], trigger.IntervalHours.ToString(CultureInfo.InvariantCulture), minute);
            case AutomationTriggerKind.Daily:
                return string.Format(loc["automations.settings.trigger.daily"], times);
            case AutomationTriggerKind.Weekly:
                var days = new List<string>(7);
                foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
                {
                    if (trigger.Days.Contains(day))
                    {
                        days.Add(loc[day switch
                        {
                            DayOfWeek.Monday => "automations.settings.day.mon",
                            DayOfWeek.Tuesday => "automations.settings.day.tue",
                            DayOfWeek.Wednesday => "automations.settings.day.wed",
                            DayOfWeek.Thursday => "automations.settings.day.thu",
                            DayOfWeek.Friday => "automations.settings.day.fri",
                            DayOfWeek.Saturday => "automations.settings.day.sat",
                            _ => "automations.settings.day.sun",
                        }]);
                    }
                }

                return string.Format(
                    loc["automations.settings.trigger.weekly"],
                    string.Join(loc["automations.settings.day.separator"], days),
                    times);
            default:
                return string.Format(loc["automations.settings.trigger.cron"], trigger.Cron ?? string.Empty);
        }
    }

    private static string SummarizeAutomationTriggers(IReadOnlyList<AutomationTrigger> triggers) =>
        triggers.Count == 0 ? Loc.Instance["automations.settings.trigger.manual"] : string.Join("; ", triggers.Select(SummarizeAutomationTrigger));

    private string AutomationNextText(string id, bool enabled, IReadOnlyList<AutomationTrigger> triggers)
    {
        if (_automationConfig.Paused || !enabled || triggers.Count == 0)
        {
            return Loc.Instance["automations.settings.list.none"];
        }

        DateTimeOffset? best = null;
        var now = DateTimeOffset.Now;
        foreach (var trigger in triggers)
        {
            if (!Forge.Core.Automations.AutomationSchedule.TryCreate(trigger, out var schedule, out _) || schedule is null)
            {
                continue;
            }

            if (schedule.Next(now, TimeZoneInfo.Local) is { } next && (best is null || next < best))
            {
                best = next;
            }
        }

        return best is { } moment ? AutomationMoment(moment) : Loc.Instance["automations.settings.list.none"];
    }

    private string AutomationLastText(string id) =>
        _automationLastRuns.TryGetValue(id, out var run)
            ? AutomationStatusText(run.Status) + " " + AutomationMoment(run.StartedAt)
            : Loc.Instance["automations.settings.list.neverRan"];

    private static IReadOnlyList<AutomationTrigger> BuiltInAutomationTriggers(string id) => id switch
    {
        BuiltInAutomations.Housekeeping =>
            [new AutomationTrigger(AutomationTriggerKind.Daily) { Times = [new AutomationTime(4, 0)] }],
        BuiltInAutomations.ModelCatalogRefresh =>
            [new AutomationTrigger(AutomationTriggerKind.Daily) { Times = [new AutomationTime(5, 0)] }],
        _ => [],
    };

    private async Task ReloadAutomationsAsync()
    {
        if (string.IsNullOrWhiteSpace(DataDir))
        {
            return;
        }

        SyncAutomationStateFromRuntime();
        try
        {
            using (var store = new Forge.Core.Storage.SqliteAutomationRunStore(DataDir))
            {
                var recent = await store.QueryAsync(new AutomationRunQuery { Limit = 500 }, CancellationToken.None).ConfigureAwait(true);
                _automationLastRuns.Clear();
                foreach (var run in recent)
                {
                    _automationLastRuns.TryAdd(run.AutomationId, run);
                }
            }

            if (_selectedAutomationId.Length > 0)
            {
                await LoadAutomationRunsAsync(_selectedAutomationId).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _automationProblem = string.Format(Loc.Instance["automations.settings.list.actionFailed"], ex.Message);
        }
    }

    private void SyncAutomationStateFromRuntime()
    {
        if (_automationRuntime is not { } runtime)
        {
            return;
        }

        var config = runtime.Config;
        var errors = runtime.ConfigErrors;
        if (ReferenceEquals(config, _automationConfig) && errors.SequenceEqual(_automationErrors))
        {
            return;
        }

        _automationConfig = config;
        _automationErrors = [.. errors];
        RefreshAutomationLocalizedCaches();
        if (_selectedAutomationId.Length > 0 && !AutomationExists(_selectedAutomationId))
        {
            _selectedAutomationId = string.Empty;
            _automationRunRows.Clear();
        }
    }

    private async Task LoadAutomationCiProjectsAsync()
    {
        if (string.IsNullOrWhiteSpace(DataDir))
        {
            _automationCiProjects = [];
            return;
        }

        using var registry = new Forge.Core.Storage.SqliteProjectRegistry(DataDir);
        var projects = await registry.ListAsync(CancellationToken.None).ConfigureAwait(true);
        var repositories = new List<ProjectInfo>();
        foreach (var project in projects)
        {
            if (project.Kind == ProjectKind.Repository)
            {
                repositories.Add(project);
            }
        }

        _automationCiProjects = repositories;
    }

    [Command]
    private void ToggleAutomationPaused()
    {
        _automationConfig = _automationConfig with { Paused = !_automationConfig.Paused };
        PersistAutomationConfig();
    }

    [Command]
    private void ToggleAutomationEnabled(string id)
    {
        if (BuiltInAutomations.IsBuiltIn(id))
        {
            var disabled = _automationConfig.DisabledBuiltIns.ToList();
            if (!disabled.Remove(id))
            {
                disabled.Add(id);
            }

            _automationConfig = _automationConfig with { DisabledBuiltIns = disabled };
            PersistAutomationConfig();
            return;
        }

        var defs = _automationConfig.Definitions.ToList();
        var idx = defs.FindIndex(d => string.Equals(d.Id, id, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        defs[idx] = defs[idx] with { Enabled = !defs[idx].Enabled };
        _automationConfig = _automationConfig with { Definitions = defs };
        PersistAutomationConfig();
    }

    [Command]
    private async void ToggleAutomationCiExpanded()
    {
        _automationCiExpanded = !_automationCiExpanded;
        if (!_automationCiExpanded)
        {
            return;
        }

        try
        {
            await LoadAutomationCiProjectsAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _automationProblem = string.Format(Loc.Instance["automations.settings.list.actionFailed"], ex.Message);
        }
    }

    [Command]
    private void ToggleAutomationCiProjectPush(string projectId)
    {
        var off = _automationConfig.CiAutoPushOffProjects.ToList();
        if (!off.Remove(projectId))
        {
            off.Add(projectId);
        }

        _automationConfig = _automationConfig with { CiAutoPushOffProjects = off };
        PersistAutomationConfig();
    }

    [Command]
    private async void SelectAutomationRow(string id)
    {
        _selectedAutomationId = id;
        await LoadAutomationRunsAsync(id).ConfigureAwait(true);
    }

    private async Task LoadAutomationRunsAsync(string id)
    {
        _automationRunRows.Clear();
        if (string.IsNullOrWhiteSpace(DataDir))
        {
            return;
        }

        try
        {
            using var store = new Forge.Core.Storage.SqliteAutomationRunStore(DataDir);
            var runs = await store.QueryAsync(new AutomationRunQuery { AutomationId = id, Limit = 100 }, CancellationToken.None).ConfigureAwait(true);
            foreach (var run in runs)
            {
                var started = AutomationMoment(run.StartedAt);
                var time = run.EndedAt is { } ended
                    ? string.Format(Loc.Instance["automations.settings.runs.range"], started, AutomationMoment(ended))
                    : string.Format(Loc.Instance["automations.settings.runs.started"], started);
                var usage = run.Usage is { } value
                    ? string.Format(
                        Loc.Instance["automations.settings.runs.usage"],
                        TextFormat.Number((long)value.InputTokens),
                        TextFormat.Number((long)value.OutputTokens))
                    : string.Empty;
                var message = !string.IsNullOrEmpty(run.Message) ? run.Message : run.Detail ?? string.Empty;
                var sessionId = !string.IsNullOrEmpty(run.SessionId) ? run.SessionId : run.TargetSessionId ?? string.Empty;
                _automationRunRows.Add(new AutomationRunRowView(
                    AutomationStatusText(run.Status),
                    AutomationSourceText(run.Source),
                    time,
                    usage,
                    message,
                    sessionId));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _automationProblem = string.Format(Loc.Instance["automations.settings.list.actionFailed"], ex.Message);
        }
    }

    [Command]
    private void OpenAutomationRunSession(string sessionId)
    {
        if (sessionId.Length == 0)
        {
            return;
        }

        if (_host is IForgeSettingsSessionHost sessionHost)
        {
            sessionHost.OpenSession(sessionId);
        }
    }

    [Command]
    private async void RunAutomationNow(string id)
    {
        if (!CanPersist || string.IsNullOrWhiteSpace(DataDir) || string.IsNullOrWhiteSpace(SettingsPath))
        {
            _automationProblem = string.Format(
                Loc.Instance["automations.settings.list.startRefused"],
                Loc.Instance["environment.state.unusable"]);
            return;
        }

        try
        {
            var runtime = EnsureAutomationRuntime();
            var result = await runtime.RunNowAsync(id, _automationConfig, CancellationToken.None).ConfigureAwait(true);
            _automationProblem = result.Status switch
            {
                AutomationStartStatus.Started => string.Empty,
                AutomationStartStatus.Busy => Loc.Instance["automations.settings.list.startBusy"],
                _ => string.Format(Loc.Instance["automations.settings.list.startRefused"], result.Status.ToString()),
            };
            if (result.Status == AutomationStartStatus.Started)
            {
                await ReloadAutomationsAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _automationProblem = string.Format(Loc.Instance["automations.settings.list.actionFailed"], ex.Message);
        }
    }

    [Command]
    private void RequestDeleteAutomation(string id) => _automationConfirmDeleteId = id;

    [Command]
    private void CancelDeleteAutomation() => _automationConfirmDeleteId = string.Empty;

    [Command]
    private void ConfirmDeleteAutomation(string id)
    {
        _automationConfirmDeleteId = string.Empty;
        if (BuiltInAutomations.IsBuiltIn(id))
        {
            return;
        }

        _automationConfig = _automationConfig with
        {
            Definitions = [.. _automationConfig.Definitions.Where(d => !string.Equals(d.Id, id, StringComparison.Ordinal))],
        };
        if (string.Equals(_selectedAutomationId, id, StringComparison.Ordinal))
        {
            _selectedAutomationId = string.Empty;
            _automationRunRows.Clear();
        }

        PersistAutomationConfig();
    }

    [Command]
    private async void OpenNewAutomationEditor()
    {
        await OpenNewAutomationEditorAsync().ConfigureAwait(true);
    }

    private async Task OpenNewAutomationEditorAsync()
    {
        _automationEditing = true;
        _automationEditIsNew = true;
        _automationEditId = "user." + Guid.NewGuid().ToString("N");
        _automationNameEditor.SetText(string.Empty);
        _automationPromptEditor.SetText(string.Empty);
        _automationModelEditor.SetText(string.Empty);
        _automationProviderEditor.SetText(string.Empty);
        _automationEditProjectId = string.Empty;
        _automationEditSessionId = string.Empty;
        _automationEditEnabled = true;
        _automationEditAction = 0;
        _automationEditPlacement = 0;
        _automationEditReadOnly = false;
        _automationEditCatchUp = false;
        _automationEditError = string.Empty;
        _openDropdownId = 0;
        _automationTriggerDrafts.Clear();
        if (!await LoadAutomationEditorChoicesAsync().ConfigureAwait(true))
        {
            _automationEditing = false;
            return;
        }

        RecomputeAutomationPreview();
        ShowAutomationEditorWindow();
    }

    [Command]
    private async void OpenEditAutomationEditor(string id)
    {
        await OpenEditAutomationEditorAsync(id).ConfigureAwait(true);
    }

    private async Task OpenEditAutomationEditorAsync(string id)
    {
        if (BuiltInAutomations.IsBuiltIn(id) || FindUserAutomation(id) is not { } def)
        {
            return;
        }

        _automationEditing = true;
        _automationEditIsNew = false;
        _automationEditId = def.Id;
        _automationNameEditor.SetText(def.Name);
        _automationPromptEditor.SetText(def.Prompt);
        _automationModelEditor.SetText(def.Model?.Model ?? string.Empty);
        _automationProviderEditor.SetText(def.Model?.ProviderId ?? string.Empty);
        _automationEditProjectId = def.ProjectId ?? string.Empty;
        _automationEditSessionId = def.TargetSessionId ?? string.Empty;
        _automationEditEnabled = def.Enabled;
        _automationEditAction = def.Action == AutomationAction.Remind ? 1 : 0;
        _automationEditPlacement = def.Placement switch
        {
            AutomationPlacement.FixedFork => 1,
            AutomationPlacement.Scout => 2,
            _ => 0,
        };
        _automationEditReadOnly = def.ReadOnlyTools;
        _automationEditCatchUp = def.CatchUp;
        _automationEditError = string.Empty;
        _openDropdownId = 0;
        _automationTriggerDrafts.Clear();
        foreach (var trigger in def.Triggers)
        {
            _automationTriggerDrafts.Add(NewTriggerDraft(trigger));
        }

        if (!await LoadAutomationEditorChoicesAsync().ConfigureAwait(true))
        {
            _automationEditing = false;
            return;
        }

        RecomputeAutomationPreview();
        ShowAutomationEditorWindow();
    }

    private async Task<bool> LoadAutomationEditorChoicesAsync()
    {
        _automationEditorProjects.Clear();
        _automationEditorProjectLabels.Clear();
        _automationAllProjects.Clear();
        _automationEditorSessions.Clear();
        _automationEditorSessionLabels.Clear();
        if (string.IsNullOrWhiteSpace(DataDir))
        {
            return true;
        }

        try
        {
            using (var registry = new Forge.Core.Storage.SqliteProjectRegistry(DataDir))
            {
                var projects = await registry.ListAsync(CancellationToken.None).ConfigureAwait(true);
                foreach (var project in projects)
                {
                    _automationAllProjects.Add(project);
                    if (project.Kind == ProjectKind.Repository)
                    {
                        _automationEditorProjects.Add(project);
                        _automationEditorProjectLabels.Add(project.Name);
                    }
                }
            }

            using (var store = new Forge.Core.Storage.SqliteSessionStore(DataDir))
            {
                var sessions = await store.QueryAsync(
                    new SessionQuery { Status = SessionStatus.Active, ParentSessionId = string.Empty },
                    CancellationToken.None).ConfigureAwait(true);
                var projectNames = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var project in _automationAllProjects)
                {
                    projectNames[project.Id] = project.Name;
                }

                var foundTarget = false;
                foreach (var session in sessions)
                {
                    _automationEditorSessions.Add(session);
                    var projectName = session.ProjectId is { } projectId ? projectNames.GetValueOrDefault(projectId) : null;
                    _automationEditorSessionLabels.Add(string.IsNullOrEmpty(projectName)
                        ? session.Title
                        : session.Title + " - " + projectName);
                    if (string.Equals(session.Id, _automationEditSessionId, StringComparison.Ordinal))
                    {
                        foundTarget = true;
                    }
                }

                if (_automationEditSessionId.Length > 0 && !foundTarget)
                {
                    _automationEditorSessions.Insert(0, new SessionInfo(_automationEditSessionId, string.Empty, _automationEditSessionId, DateTimeOffset.MinValue));
                    _automationEditorSessionLabels.Insert(0, _automationEditSessionId);
                }
            }

            if (_automationEditProjectId.Length > 0)
            {
                var projectFound = false;
                foreach (var project in _automationEditorProjects)
                {
                    if (string.Equals(project.Id, _automationEditProjectId, StringComparison.Ordinal))
                    {
                        projectFound = true;
                        break;
                    }
                }

                if (!projectFound)
                {
                    _automationEditProjectId = string.Empty;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _automationProblem = string.Format(Loc.Instance["automations.settings.list.actionFailed"], ex.Message);
            return false;
        }
    }

    private static AutomationTriggerDraft NewTriggerDraft(AutomationTrigger? source)
    {
        var draft = new AutomationTriggerDraft
        {
            Kind = source is null ? 1 : (int)source.Kind,
            IntervalHours = source?.IntervalHours ?? 1,
            Minute = source?.Minute ?? 0,
        };
        if (source is not null)
        {
            foreach (var day in source.Days)
            {
                var idx = (int)day;
                if (idx is >= 0 and < 7)
                {
                    draft.Days[idx] = true;
                }
            }

            draft.TimesText = string.Join(", ", source.Times.Select(AutomationTimeText));
            draft.CronText = source.Cron ?? string.Empty;
        }

        draft.TimesEditor.SetText(draft.TimesText);
        draft.CronEditor.SetText(draft.CronText);
        draft.IntervalState.Set(draft.IntervalHours);
        draft.MinuteState.Set(draft.Minute);
        return draft;
    }

    [Command]
    private void CancelAutomationEditor()
    {
        CancelAutomationEditorCore();
        CloseAutomationEditorWindowOnly();
    }

    private void CancelAutomationEditorCore()
    {
        _automationEditing = false;
        _automationEditError = string.Empty;
        _openDropdownId = 0;
        _automationTriggerDrafts.Clear();
    }

    [Command]
    private void ToggleAutomationEditEnabled() => _automationEditEnabled = !_automationEditEnabled;

    [Command]
    private void ToggleAutomationEditReadOnly() => _automationEditReadOnly = !_automationEditReadOnly;

    [Command]
    private void ToggleAutomationEditCatchUp() => _automationEditCatchUp = !_automationEditCatchUp;

    [Command]
    private void SelectAutomationEditAction(int idx)
    {
        _openDropdownId = 0;
        _automationEditAction = Math.Clamp(idx, 0, 1);
    }

    [Command]
    private void SelectAutomationEditPlacement(int idx)
    {
        _openDropdownId = 0;
        _automationEditPlacement = Math.Clamp(idx, 0, 2);
    }

    [Command]
    private void SelectAutomationEditProject(int idx)
    {
        _openDropdownId = 0;
        _automationEditProjectId = idx >= 0 && idx < _automationEditorProjects.Count
            ? _automationEditorProjects[idx].Id
            : string.Empty;
    }

    [Command]
    private void SelectAutomationEditSession(int idx)
    {
        _openDropdownId = 0;
        _automationEditSessionId = idx >= 0 && idx < _automationEditorSessions.Count
            ? _automationEditorSessions[idx].Id
            : string.Empty;
    }

    [Command]
    private void AddAutomationTrigger()
    {
        _automationTriggerDrafts.Add(NewTriggerDraft(null));
        RecomputeAutomationPreview();
    }

    [Command]
    private void RemoveAutomationTrigger(int idx)
    {
        if (idx >= 0 && idx < _automationTriggerDrafts.Count)
        {
            _automationTriggerDrafts.RemoveAt(idx);
            RecomputeAutomationPreview();
        }
    }

    [Command]
    private void AutomationPreviewChanged() => RecomputeAutomationPreview();

    private Func<int, Command> AutomationTriggerKindSelector(int triggerIndex) =>
        kind => SelectAutomationTriggerKindCommand((triggerIndex * 4) + kind);

    [Command]
    private void SelectAutomationTriggerKind(int packed)
    {
        _openDropdownId = 0;
        var idx = packed / 4;
        var kind = packed % 4;
        if (idx >= 0 && idx < _automationTriggerDrafts.Count)
        {
            _automationTriggerDrafts[idx].Kind = kind;
            RecomputeAutomationPreview();
        }
    }

    [Command]
    private void ToggleAutomationTriggerDay(int packed)
    {
        var idx = packed / 8;
        var day = packed % 8;
        if (idx >= 0 && idx < _automationTriggerDrafts.Count && day is >= 0 and < 7)
        {
            _automationTriggerDrafts[idx].Days[day] = !_automationTriggerDrafts[idx].Days[day];
            RecomputeAutomationPreview();
        }
    }

    [Command]
    private void CommitAutomationTriggerNumber(int packed)
    {
        var idx = packed / 2;
        var which = packed % 2;
        if (idx < 0 || idx >= _automationTriggerDrafts.Count)
        {
            return;
        }

        var draft = _automationTriggerDrafts[idx];
        if (which == 0)
        {
            draft.IntervalHours = (int)draft.IntervalState.Value;
        }
        else
        {
            draft.Minute = (int)draft.MinuteState.Value;
        }

        RecomputeAutomationPreview();
    }

    private static readonly char[] AutomationTimeSeparators = [',', ';', ' '];

    private static bool TryAutomationInt(string text, int min, int max, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;

    private static List<AutomationTime> ParseAutomationTimes(string text, out string? badPart)
    {
        badPart = null;
        var result = new List<AutomationTime>();
        foreach (var part in text.Split(AutomationTimeSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pieces = part.Split(':');
            if (pieces.Length != 2 ||
                !TryAutomationInt(pieces[0], 0, 23, out var hour) ||
                !TryAutomationInt(pieces[1], 0, 59, out var minute) ||
                pieces[1].Length != 2)
            {
                badPart = part;
                return result;
            }

            var time = new AutomationTime(hour, minute);
            if (!result.Contains(time))
            {
                result.Add(time);
            }
        }

        result.Sort(static (a, b) => (a.Hour * 60 + a.Minute).CompareTo(b.Hour * 60 + b.Minute));
        return result;
    }

    private static bool TryBuildAutomationTrigger(AutomationTriggerDraft draft, out AutomationTrigger? trigger, out string? error)
    {
        trigger = null;
        error = null;
        var kind = (AutomationTriggerKind)draft.Kind;
        switch (kind)
        {
            case AutomationTriggerKind.Hourly:
                if (draft.IntervalHours is < 1 or > 12)
                {
                    error = Loc.Instance["automations.settings.error.interval"];
                    return false;
                }

                if (draft.Minute is < 0 or > 59)
                {
                    error = Loc.Instance["automations.settings.error.minute"];
                    return false;
                }

                trigger = new AutomationTrigger(kind) { IntervalHours = draft.IntervalHours, Minute = draft.Minute };
                return true;

            case AutomationTriggerKind.Daily:
            case AutomationTriggerKind.Weekly:
                var times = ParseAutomationTimes(draft.TimesEditor.Text.ToString(), out var badPart);
                if (badPart is not null)
                {
                    error = string.Format(Loc.Instance["automations.settings.error.time"], badPart);
                    return false;
                }

                if (times.Count == 0)
                {
                    error = Loc.Instance["automations.settings.error.needTime"];
                    return false;
                }

                if (kind == AutomationTriggerKind.Daily)
                {
                    trigger = new AutomationTrigger(kind) { Times = times };
                    return true;
                }

                var days = new List<DayOfWeek>();
                foreach (var dayIndex in AutomationDayOrder)
                {
                    if (draft.Days[dayIndex])
                    {
                        days.Add((DayOfWeek)dayIndex);
                    }
                }

                if (days.Count == 0)
                {
                    error = Loc.Instance["automations.settings.error.needDay"];
                    return false;
                }

                trigger = new AutomationTrigger(kind) { Times = times, Days = days };
                return true;

            default:
                var cron = draft.CronEditor.Text.ToString().Trim();
                if (cron.Length == 0)
                {
                    error = Loc.Instance["automations.settings.error.needCron"];
                    return false;
                }

                trigger = new AutomationTrigger(kind) { Cron = cron };
                return true;
        }
    }

    private void RecomputeAutomationPreview()
    {
        _automationPreviewLines.Clear();
        _automationPreviewError = string.Empty;
        var moments = new List<DateTimeOffset>();
        foreach (var draft in _automationTriggerDrafts)
        {
            if (!TryBuildAutomationTrigger(draft, out var trigger, out _) || trigger is null)
            {
                continue;
            }

            if (Forge.Core.Automations.AutomationSchedule.TryCreate(trigger, out var schedule, out var scheduleError) && schedule is not null)
            {
                moments.AddRange(schedule.NextOccurrences(DateTimeOffset.Now, TimeZoneInfo.Local, 5));
            }
            else if (_automationPreviewError.Length == 0 && !string.IsNullOrEmpty(scheduleError))
            {
                _automationPreviewError = scheduleError;
            }
        }

        var sorted = moments.Distinct().Order().Take(5).ToList();
        foreach (var moment in sorted)
        {
            _automationPreviewLines.Add(AutomationMoment(moment));
        }
    }

    private bool IsProviderSelectableOutsideRoot(string providerId)
    {
        var providers = _host?.EditableProviders
            ?? ForgeSettingsStore.ListEditableProviders(SettingsPath, DataDir);
        ForgeEditableProvider? chosen = null;
        for (var i = 0; i < providers.Count; i++)
        {
            if (string.Equals(providers[i].Id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                chosen = providers[i];
                break;
            }
        }

        if (chosen is null)
        {
            for (var i = 0; i < providers.Count; i++)
            {
                if (providers[i].IsDefault)
                {
                    chosen = providers[i];
                    break;
                }
            }
        }

        chosen ??= providers.Count > 0 ? providers[0] : null;
        return chosen is not null && !chosen.IsAcp && !string.Equals(chosen.Protocol, "acp", StringComparison.OrdinalIgnoreCase);
    }

    [Command]
    private async void SaveAutomationEditor()
    {
        await SaveAutomationEditorAsync().ConfigureAwait(true);
    }

    private async Task SaveAutomationEditorAsync()
    {
        try
        {
            await SaveAutomationEditorCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            _automationEditorWindowApp?.Invalidate();
        }
    }

    private async Task SaveAutomationEditorCoreAsync()
    {
        if (_automationSaving)
        {
            return;
        }

        var name = _automationNameEditor.Text.ToString().Trim();
        if (name.Length == 0)
        {
            _automationEditError = Loc.Instance["automations.settings.error.needName"];
            return;
        }

        var triggers = new List<AutomationTrigger>();
        for (var i = 0; i < _automationTriggerDrafts.Count; i++)
        {
            var draft = _automationTriggerDrafts[i];
            if (!TryBuildAutomationTrigger(draft, out var trigger, out var triggerError) || trigger is null)
            {
                _automationEditError = string.Format(
                    Loc.Instance["automations.settings.error.trigger"],
                    (i + 1).ToString(CultureInfo.InvariantCulture),
                    triggerError ?? string.Empty);
                return;
            }

            if (!Forge.Core.Automations.AutomationSchedule.TryCreate(trigger, out var schedule, out var scheduleError) || schedule is null)
            {
                _automationEditError = string.Format(
                    Loc.Instance["automations.settings.error.trigger"],
                    (i + 1).ToString(CultureInfo.InvariantCulture),
                    scheduleError ?? string.Empty);
                return;
            }

            triggers.Add(trigger);
        }

        var prompt = _automationPromptEditor.Text.ToString().Trim();
        if (prompt.Length == 0)
        {
            _automationEditError = Loc.Instance["automations.settings.error.needPrompt"];
            return;
        }

        var placement = _automationEditAction == 1
            ? AutomationPlacement.Scratch
            : _automationEditPlacement switch
            {
                1 => AutomationPlacement.FixedFork,
                2 => AutomationPlacement.Scout,
                _ => AutomationPlacement.Scratch,
            };
        if (placement == AutomationPlacement.FixedFork && _automationEditProjectId.Length == 0)
        {
            _automationEditError = Loc.Instance["automations.settings.error.needProject"];
            return;
        }

        if (placement == AutomationPlacement.Scout && _automationEditSessionId.Length == 0)
        {
            _automationEditError = Loc.Instance["automations.settings.error.needSession"];
            return;
        }

        var modelText = _automationModelEditor.Text.ToString().Trim();
        var providerText = _automationProviderEditor.Text.ToString().Trim();
        if (providerText.Length > 0 && !IsProviderSelectableOutsideRoot(providerText))
        {
            _automationEditError = string.Format(Loc.Instance["automations.settings.error.providerRootOnly"], providerText);
            return;
        }

        var existing = FindUserAutomation(_automationEditId);
        ModelSettings? model = modelText.Length == 0
            ? null
            : (existing?.Model ?? new ModelSettings(modelText)) with
            {
                Model = modelText,
                ProviderId = providerText.Length == 0 ? null : providerText,
            };
        var definition = (existing ?? new AutomationDefinition(_automationEditId, name)) with
        {
            Name = name,
            Enabled = _automationEditEnabled,
            Triggers = triggers,
            Action = _automationEditAction == 1 ? AutomationAction.Remind : AutomationAction.Prompt,
            Prompt = prompt,
            Placement = placement,
            ProjectId = placement == AutomationPlacement.FixedFork ? _automationEditProjectId : null,
            TargetSessionId = placement == AutomationPlacement.Scout ? _automationEditSessionId : null,
            ReadOnlyTools = placement == AutomationPlacement.Scratch && _automationEditAction != 1 && _automationEditReadOnly,
            Model = _automationEditAction == 1 ? null : model,
            CatchUp = _automationEditCatchUp,
        };

        var updated = _automationConfig.Definitions.ToList();
        var index = updated.FindIndex(d => string.Equals(d.Id, definition.Id, StringComparison.Ordinal));
        if (index >= 0)
        {
            updated[index] = definition;
        }
        else
        {
            updated.Add(definition);
        }

        var nextConfig = _automationConfig with { Definitions = updated };
        _automationSaving = true;
        Invalidate();
        _automationEditorWindowApp?.Invalidate();
        try
        {
            if (CanPersist && !string.IsNullOrWhiteSpace(DataDir))
            {
                try
                {
                    await EnsureAutomationRuntime().UpdateConfigAsync(nextConfig, CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _automationEditError = string.Format(Loc.Instance["automations.settings.editor.saveFailed"], ex.Message);
                    return;
                }
            }
            else
            {
                var res = ForgeSettingsStore.SaveAutomationConfig(DataDir, nextConfig);
                if (!res.Ok)
                {
                    _automationEditError = string.Format(Loc.Instance["automations.settings.editor.saveFailed"], res.Message);
                    return;
                }
            }

            _automationConfig = nextConfig;
            _automationEditing = false;
            _automationEditError = string.Empty;
            _openDropdownId = 0;
            _automationTriggerDrafts.Clear();
            _automationProblem = string.Empty;
        }
        finally
        {
            _automationSaving = false;
            Invalidate();
        }
    }

    private void RenderAutomationDeleteConfirmDialog(Ui<Command> ui, ForgePalette p)
    {
        if (_automationConfirmDeleteId.Length == 0)
        {
            return;
        }

        var name = _automationConfirmDeleteId;
        for (var i = 0; i < _automationConfig.Definitions.Count; i++)
        {
            if (string.Equals(_automationConfig.Definitions[i].Id, _automationConfirmDeleteId, StringComparison.Ordinal))
            {
                name = _automationConfig.Definitions[i].Name;
                break;
            }
        }

        var message = string.Format(Loc.Instance["automations.settings.list.deleteConfirm"], name);
        using (ui.BeginForgeDialog(
            Loc.Instance["automations.settings.section.title"],
            CancelDeleteAutomationCommand,
            ForgeIcons.Close,
            width: 460f,
            id: "automation_delete_confirm_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(message)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextPrimary)
                    .Wrap();
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelDeleteAutomationCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "automation_delete_cancel");
                ui.ForgeButton(Loc.Instance["automations.settings.list.delete"], ConfirmDeleteAutomationCommand(_automationConfirmDeleteId), tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "automation_delete_confirm");
            }
        }
    }

    private void RenderAutomationsSection(Ui<Command> ui, ForgePalette p)
    {
        using (BeginGroupCard(ui, p, string.Empty, "automations_global"))
        {
            using (ui.Row(id: "automations_global_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(14f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(_automationConfig.Paused ? Loc.Instance["automations.settings.global.paused"] : Loc.Instance["automations.settings.global.running"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["automations.settings.global.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                ui.ForgeToggleSwitch(!_automationConfig.Paused, ToggleAutomationPausedCommand, _automationConfig.Paused ? Loc.Instance["automations.settings.global.paused"] : Loc.Instance["automations.settings.global.running"], id: "automations_global_switch");
                ui.ForgeButton(Loc.Instance["automations.settings.list.new"], OpenNewAutomationEditorCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "automations_new");
            }
        }

        for (var i = 0; i < _automationErrorTexts.Count; i++)
        {
            ui.Text(_automationErrorTexts[i]).Id(6000 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusWarning).Wrap();
        }

        if (_automationProblem.Length > 0)
        {
            ui.Text(_automationProblem).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
        }

        using (BeginGroupCard(ui, p, string.Empty, "automations_list"))
        {
            for (var b = 0; b < _builtInAutomationRows.Length; b++)
            {
                var builtIn = _builtInAutomationRows[b];
                RenderAutomationRow(
                    ui,
                    p,
                    builtIn.Id,
                    builtIn.Name,
                    builtIn.Trigger,
                    true,
                    IsBuiltInAutomationEnabled(builtIn.Id),
                    canEdit: false,
                    BuiltInAutomationTriggers(builtIn.Id));
            }

            for (var i = 0; i < _automationConfig.Definitions.Count; i++)
            {
                var def = _automationConfig.Definitions[i];
                RenderAutomationRow(
                    ui,
                    p,
                    def.Id,
                    def.Name,
                    SummarizeAutomationTriggers(def.Triggers),
                    false,
                    def.Enabled,
                    canEdit: true,
                    def.Triggers);
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["automations.settings.runs.title"], "automations_runs"))
        {
            using (ui.Column().FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Gap(6f))
            {
                if (_selectedAutomationId.Length == 0)
                {
                    ui.Text(Loc.Instance["automations.settings.runs.selectHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                }
                else if (_automationRunRows.Count == 0)
                {
                    ui.Text(Loc.Instance["automations.settings.runs.none"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                }
                else
                {
                    using (ui.Column(id: "automation_runs_list").FillWidth().Gap(0f))
                    {
                        for (var r = 0; r < _automationRunRows.Count; r++)
                        {
                            var run = _automationRunRows[r];
                            var canOpen = run.SessionId.Length > 0;
                            var runRow = ui.Column(id: 9000 + r, role: Role.Button, label: run.Message.Length > 0 ? run.Message : run.Status)
                                .FillWidth()
                                .MinHeight(28f)
                                .Pad(new Edges(8f, 2f, 8f, 2f))
                                .Gap(0f);
                            if (canOpen)
                            {
                                runRow.HoverFill(p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .Focusable(true)
                                    .FocusRing(true)
                                    .OnClick(OpenAutomationRunSessionCommand(run.SessionId));
                            }
                            else
                            {
                                runRow.Opacity(0.45f);
                            }

                            if (run.Message.Length > 0)
                            {
                                runRow.Tooltip(run.Message);
                            }

                            using (runRow)
                            {
                                using (ui.Row().FillWidth().Gap(12f).ItemsCenter())
                                {
                                    ui.Text(run.Status).Id(9100 + r).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                    ui.Text(run.Source).Id(9200 + r).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                    ui.Text(run.Time).Id(9300 + r).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                    if (run.Usage.Length > 0)
                                    {
                                        ui.Text(run.Usage).Id(9400 + r).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                    }
                                }

                                if (run.Message.Length > 0)
                                {
                                    ui.Text(run.Message).Id(9500 + r).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private void RenderAutomationRow(
        Ui<Command> ui,
        ForgePalette p,
        string id,
        string name,
        string summary,
        bool isBuiltIn,
        bool enabled,
        bool canEdit,
        IReadOnlyList<AutomationTrigger> triggers)
    {
        var selected = string.Equals(_selectedAutomationId, id, StringComparison.Ordinal);
        var canRunNow = !IsEventOnlyAutomation(id);
        using (ui.Column(id: id.GetHashCode(StringComparison.Ordinal)).FillWidth().Fill(selected ? p.SurfaceSelected : ColorF.Transparent))
        {
            using (ui.Column().FillWidth().BorderBottom(1f, p.Border).Pad(new Edges(10f, 10f, 10f, 10f)).Gap(6f))
            {
                using (ui.Row(id: id, role: Role.Tab, label: name)
                    .FillWidth()
                    .Gap(8f)
                    .ItemsCenter()
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .OnClick(SelectAutomationRowCommand(id)))
                {
                    using (ui.Column(id: id.GetHashCode(StringComparison.Ordinal) ^ 0x3C3C3C3C).Grow().MinWidth(0f).Gap(2f))
                    {
                        using (ui.Row().Gap(8f).ItemsCenter())
                        {
                            ui.Text(name).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                            if (isBuiltIn)
                            {
                                ui.ForgeGroupBadge(Loc.Instance["automations.settings.list.builtIn"], ForgeTone.Brand);
                            }
                        }

                        ui.Text(summary).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                        using (ui.Row().Gap(12f).ItemsCenter())
                        {
                            ui.Text(AutomationNextText(id, enabled, triggers)).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                            ui.Text(AutomationLastText(id)).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                        }
                    }

                    ui.ForgeToggleSwitch(enabled, ToggleAutomationEnabledCommand(id), name, id: "automation_enabled");
                    ui.ForgeButton(Loc.Instance["automations.settings.list.runNow"], RunAutomationNowCommand(id), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: !canRunNow, id: "automation_run");

                    if (canEdit)
                    {
                        ui.ForgeButton(Loc.Instance["automations.settings.list.edit"], OpenEditAutomationEditorCommand(id), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "automation_edit");
                        ui.ForgeDangerLinkButton(Loc.Instance["automations.settings.list.delete"], RequestDeleteAutomationCommand(id), id: "automation_delete");
                    }
                }

                if (string.Equals(id, BuiltInAutomations.CiChain, StringComparison.Ordinal))
                {
                    using (ui.Column(id: "automation_ci_section").FillWidth().Gap(4f))
                    {
                        ui.ForgeButton(_automationCiExpanded ? Loc.Instance["automations.settings.ci.collapse"] : Loc.Instance["automations.settings.ci.expand"], ToggleAutomationCiExpandedCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "automation_ci_expand");
                        if (_automationCiExpanded)
                        {
                            using (ui.Column().FillWidth().Pad(new Edges(12f, 0f, 0f, 0f)).Gap(4f))
                            {
                                ui.Text(Loc.Instance["automations.settings.ci.hint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                                if (_automationCiProjects.Count == 0)
                                {
                                    ui.Text(Loc.Instance["automations.settings.ci.noProjects"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                }
                                else
                                {
                                    for (var pIdx = 0; pIdx < _automationCiProjects.Count; pIdx++)
                                    {
                                        var project = _automationCiProjects[pIdx];
                                        var autoPush = !_automationConfig.CiAutoPushOffProjects.Contains(project.Id, StringComparer.Ordinal);
                                        ui.ForgeCheckbox(project.Name, autoPush, ToggleAutomationCiProjectPushCommand(project.Id), ForgeIcons.Check, id: 6100 + pIdx);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private int AutomationSelectedProjectIndex()
    {
        for (var i = 0; i < _automationEditorProjects.Count; i++)
        {
            if (string.Equals(_automationEditorProjects[i].Id, _automationEditProjectId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private int AutomationSelectedSessionIndex()
    {
        for (var i = 0; i < _automationEditorSessions.Count; i++)
        {
            if (string.Equals(_automationEditorSessions[i].Id, _automationEditSessionId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
