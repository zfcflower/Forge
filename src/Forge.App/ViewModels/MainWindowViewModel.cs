using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.Logging;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Services;
using Forge.App.Settings;
using Forge.App.Terminal;
using Forge.App.Git;
using Forge.App.Workbench;
using Forge.App.Lifecycle;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Editor.Lsp;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// Root view model: owns the workbench layout, the open sessions, the panels and the persistence of the layout and the
/// open tabs. Every background task is started here; the view only renders.
/// </summary>
internal sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private const string OpenChangesToolId = "files-open-changes";

    /// <summary>Automation id (and header tool id) of the bottom group's "new terminal" button.</summary>
    private const string NewTerminalToolId = "terminal-new";

    /// <summary>Automation id (and header tool id) of the project panel's "add project" button.</summary>
    private const string AddProjectToolId = "add-project";

    /// <summary>Automation id (and header tool id) of the general-chats panel's "new chat" button.</summary>
    private const string NewGeneralSessionToolId = "new-general-session";

    /// <summary>Automation id (and header tool id) of the project panel's refresh button.</summary>
    private const string RefreshProjectsToolId = "refresh-projects";

    private readonly Dictionary<string, bool> lastTreeRunning = new(StringComparer.Ordinal);
    private static readonly TimeSpan LayoutSaveDelay = TimeSpan.FromMilliseconds(800);

    /// <summary>Upper bound of the shutdown wait for the terminals; the coordinator itself stops waiting after four.</summary>
    private static readonly TimeSpan TerminalShutdownBudget = TimeSpan.FromSeconds(5);

    private readonly AppComposition composition;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private readonly LayoutStateLoader layoutState;

    private readonly Dictionary<string, SessionWorkspaceViewModel> sessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> handingOver = new(StringComparer.Ordinal);
    private readonly HashSet<string> openTabs = new(StringComparer.Ordinal);

    /// <summary>
    /// Sub-agent tabs the shell itself closed while syncing the roster. Their close is bookkeeping, not the user ending a
    /// topic, so <see cref="OnTabClosed"/> must not retire the child out of the roster because of it.
    /// </summary>
    private readonly HashSet<SubAgentViewModel> prunedSubAgentTabs = [];
    private readonly FinishedSubAgentsViewModel emptyFinishedMenu = new();
    private readonly Dictionary<string, string> projectRoots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> projectNames = new(StringComparer.Ordinal);

    private readonly SessionInstrumentSources instruments;
    private readonly DispatcherTimer clock;
    private readonly DispatcherTimer layoutSaveTimer;
    private int memoryCheckTick;
    private readonly TerminalWorkbench terminals;

    /// <summary>The queue this window mirrors into the trees; null when the shell runs without an approval layer.</summary>
    private readonly ApprovalQueue? questionQueue;

    /// <summary>Sessions the trees currently draw as "asking", so a queue change only touches the rows that moved.</summary>
    private readonly HashSet<string> askingSessions = new(StringComparer.Ordinal);
    private readonly WorkspaceDiagnostics? problemsDiagnostics;
    private PanelToolButton newTerminalButton;
    private ReviewStore reviews;

    /// <summary>
    /// The one review wiring every preview and the changes view deliver through; built on first use so a tab switch can
    /// re-resolve a document's owner without allocating a new one (the controller compares it by reference).
    /// </summary>
    private Review.ReviewServices? reviewServices;
    private PanelToolButton? openChangesTool;
    private readonly FileClipboard fileClipboard;
    private PanelToolButton? addProjectTool;
    private PanelToolButton? refreshProjectsTool;
    private PanelToolButton? newGeneralSessionTool;
    private SessionWorkspaceViewModel? activeSession;
    private FinishedSubAgentsViewModel? watchedFinishedMenu;
    /// <summary>Keeps a closed tab's runtime alive until its last job or child settles.</summary>
    private readonly DeferredRuntimeRelease deferredReleases;

    /// <summary>Holds turn-done announcements until the session has actually finished its work.</summary>
    private readonly TurnDoneNotifier turnDone;

    /// <summary>The session whose menu <see cref="watchedFinishedMenu"/> is; its live roster keeps the group's title bar alive.</summary>
    private SessionWorkspaceViewModel? watchedMenuSession;
    private IDialogService? dialogs;

    /// <summary>The session whose wish the bottom group currently serves; a change of it ends a hand-opened empty body.</summary>
    private SessionWorkspaceViewModel? bottomPointedAt;
    private bool disposed;
    private SettingsWindow? settingsWindow;
    private bool closing;

    public MainWindowViewModel(AppComposition composition)
    {
        this.composition = composition;
        turnDone = new TurnDoneNotifier(IsFacingSession, AnnounceTurnDone);
        deferredReleases = new DeferredRuntimeRelease(
            sessionId => sessions.ContainsKey(sessionId),
            sessionId => composition.Runtimes.Release(sessionId),
            sessionId =>
            {
                // The deferred runtime's last job or child settled: the closed session's row stops running and its held
                // announcement goes out.
                SetTreeRunning(sessionId, false);
                lastTreeRunning.Remove(sessionId);
                turnDone.AnnouncePending(sessionId);
            });
        // The session hosts read this when a message_session delivery happens; installing it before any runtime exists means
        // the very first host already has the seam.
        InitializeSessionMessages();
        layoutState = new LayoutStateLoader(composition.UiState);
        reviews = composition.ReviewComments ?? composition.Workspace?.Reviews ?? new ReviewStore(composition.Paths.ReviewsDirectory);

        Status = new StatusBarViewModel(composition);
        Settings = new SettingsViewModel(composition);
        instruments = new SessionInstrumentSources(composition);
        composition.ActiveSessionWorkspace = () => activeSession?.WorkDir;
        Projects = new ProjectTreeViewModel(
            composition.Projects,
            composition.Catalog,
            composition.Worktrees,
            composition.Worktrees.GetHeadAsync,
            OpenSessionByIdAsync,
            CreateRootSessionAsync,
            PromptTextAsync,
            PickNewBranchAsync,
            RevealAsync,
            AddProjectAsync,
            TreeScope.Projects)
        {
            RunningSessions = () => new HashSet<string>(
                sessions.Values.Where(static session => session.HasRunningWork).Select(static session => session.SessionId),
                StringComparer.Ordinal),
        };
        Projects.SessionArchived = OnSessionArchived;
        Projects.ForkSession = ForkSessionFullHistoryAsync;
        Projects.ArchiveGuard = ConfirmArchiveAsync;
        Projects.HasVsCode = instruments.HasVsCode;
        Projects.OpenInVsCode = instruments.OpenInVsCode;
        Projects.IsSessionUnread = IsSessionUnread;
        Projects.SessionRenamed = OnSessionRenamed;
        WireLifecycle(Projects);
        Projects.EnsureRequiredEnvironment = EnsureRequiredEnvironmentAsync;
        Projects.AgentTrees = sessionId =>
            sessions.TryGetValue(sessionId, out var session) ? session.AgentSnapshots() : [];
        Projects.OpenSubAgent = OpenSubAgentTabAsync;

        // The general chats are their own panel above the projects; it is a second tree over the same registry, scoped to
        // the general workspace so neither panel has to hide the other's rows.
        GeneralChats = new ProjectTreeViewModel(
            composition.Projects,
            composition.Catalog,
            composition.Worktrees,
            composition.Worktrees.GetHeadAsync,
            OpenSessionByIdAsync,
            CreateRootSessionAsync,
            PromptTextAsync,
            PickNewBranchAsync,
            RevealAsync,
            AddProjectAsync,
            TreeScope.General)
        {
            RunningSessions = Projects.RunningSessions,
            AgentTrees = Projects.AgentTrees,
            OpenSubAgent = OpenSubAgentTabAsync,
            SessionArchived = OnSessionArchived,
            ArchiveGuard = ConfirmArchiveAsync,
            HasVsCode = instruments.HasVsCode,
            OpenInVsCode = instruments.OpenInVsCode,
            IsSessionUnread = IsSessionUnread,
            SessionRenamed = OnSessionRenamed,
            ForkSession = ForkSessionFullHistoryAsync,
        };
        WireLifecycle(GeneralChats);
        Changes = new ChangesViewModel(
            composition.Git,
            composition.TurnCheckpoints,
            path => OpenFile(path, newTab: false),
            composition.Notifications,
            new ChangesStateStore(composition.UiState));
        Changes.PropertyChanged += OnChangesPropertyChanged;
        Changes.ConfigureReview(
            CreateReviewServices(),
            (title, message, confirm, cancel) => dialogs is null
                ? Task.FromResult(false)
                : dialogs.ConfirmAsync(title, message, confirm, cancel));
        GitSync = new GitSyncViewModel(
            composition.Git,
            composition.GitPanelSettings,
            path => OpenFile(path, newTab: false),
            composition.Notifications,
            composition.Gh.PullRequests,
            composition.Gh.GitLab,
            ComposePullRequestAsync,
            ConfirmGitRowActionAsync,
            DescribePullRequestAsync,
            (path, ct) => composition.Trash.MoveToTrashAsync(path, ct),
            SuggestCommitMessageAsync,
            composition.CommitScopes);
        // One clipboard for both inspector trees: a report copied in the artifacts page pastes beside a source file.
        fileClipboard = new FileClipboard();
        Files = new FilesPanelViewModel(
            composition.Git,
            path => OpenFile(path, newTab: false),
            path => OpenFile(path, newTab: true),
            path => ShowChangesAsync(path),
            changeReview: Changes,
            gitSync: GitSync,
            reveal: RevealAsync,
            trash: (path, ct) => composition.Trash.MoveToTrashAsync(path, ct),
            clipboard: fileClipboard,
            notifications: composition.Notifications);
        Services.EditorFileOpener.Handler = path => OpenFile(path, newTab: false);
        Todos = new TodoListViewModel(composition.Todos, composition.TodoStepCommitter, this);
        Reviews = new ReviewPanelViewModel(
            reviews,
            OpenReviewTarget,
            () => CreateReviewServices(),
            // The panel reads the session's checklist to mark stale findings and to refuse finishing a file that still holds
            // queued findings; starting a review belongs to the plan panel alone.
            composition.Todos,
            // The panel's own per-file "done" writes the mark the changes view writes, so it asks that document for the
            // fingerprint instead of deriving one the view would never match.
            new FileReviewSeam(Changes.FingerprintOf)
            {
                ContentHashOf = (workspace, path) => ViewModels.Preview.FilePreviewViewModel.ContentHashOf(
                    System.IO.Path.Combine(workspace, path)),
            });
        Specs = new SpecTreeViewModel(root => new SpecGraph(root), path => OpenFile(path, newTab: false));
        Artifacts = new ArtifactsPanelViewModel(
            // The named set is what the agent's own replies point at: one read of this session's messages, nothing cached.
            (sessionId, ct) => SessionRepliesAsync(sessionId, ct),
            path => OpenFile(path, newTab: false),
            RevealAsync,
            (path, ct) => composition.Trash.MoveToTrashAsync(path, ct),
            fileClipboard,
            path => OpenFile(path, newTab: true));

        // One aggregator for every language session of the app: the pool spans workspaces, so the list does too. Null when
        // there is no editor layer at all (a headless composition), and the panel then simply has nothing to show.
        problemsDiagnostics = composition.Editor is { } editor ? new WorkspaceDiagnostics(editor.Sessions) : null;
        Problems = new ProblemsPanelViewModel(problemsDiagnostics, OpenProblem, HandOffProblems);
        SyncProblemsWorkspace();
        ShowChangesCommand = new RelayCommand(() => ShowChangesAsync(null));
        NewTerminalCommand = new RelayCommand(OpenTerminal);
        AddProjectCommand = new AsyncRelayCommand(AddProjectAsync, () => !disposed, OnCommandFailed);
        Home = CreateHome();
        Projects.ProjectFocused = project => Home.Follow(project.Id);
        Workbench = new WorkbenchLayout(Projects, Files, Artifacts, Todos, Reviews, Specs, GeneralChats, Home)
        {
            ChangesTabTitle = Changes.TabTitle,
        };
        Workbench.MainTabs.PropertyChanged += OnMainTabsChanged;
        terminals = new TerminalWorkbench(
            Workbench,
            composition.Preferences,
            composition.TerminalHost,
            () => RevealBottomGroup(activeSession));
        composition.GitSettings.AttachPlatform(composition.Gh, () => activeSession?.WorkDir, RunInNewTerminal);
        composition.Providers.RunInTerminal = RunInNewTerminal;
        if (ApprovalServices.Current is { } questionServices)
        {
            // A pending question is a state of the session that asked it, not only of the tab it is docked in: the trees mark
            // that session's row, and the active session's own view docks the card above its composer.
            questionQueue = questionServices.Queue;
            questionQueue.Questions.CollectionChanged += OnQuestionsChanged;
            Projects.IsSessionQuestion = IsSessionQuestion;
            GeneralChats.IsSessionQuestion = IsSessionQuestion;
            SyncQuestions();
        }

        newTerminalButton = CreateNewTerminalButton();

        GitSync.PropertyChanged += OnGitSyncPropertyChanged;
        openChangesTool = new PanelToolButton(
            OpenChangesToolId,
            ShellStrings.ShellOpenChangesTooltip,
            "IconChangesDocument",
            ShowChangesCommand);
        Workbench.InspectorFiles.HeaderTools.Add(openChangesTool);
        // Each left-column panel keeps its own tools in its title bar: the panel chrome owns the bar, so a toolbar inside the
        // body would read as a second, broken title row. General chats add a chat, projects add a project and refresh the tree.
        addProjectTool = CreateAddProjectTool();
        refreshProjectsTool = CreateRefreshProjectsTool();
        newGeneralSessionTool = CreateNewGeneralSessionTool();
        Workbench.ProjectPanel.HeaderTools.Add(addProjectTool);
        Workbench.ProjectPanel.HeaderTools.Add(refreshProjectsTool);
        if (Workbench.GeneralPanel is { } generalPanel)
        {
            generalPanel.HeaderTools.Add(newGeneralSessionTool);
        }
        Workbench.BottomTabs.HeaderTools.Add(emptyFinishedMenu);
        Workbench.BottomTabs.HeaderTools.Add(newTerminalButton);
        Workbench.TabClosed += OnTabClosed;
        Workbench.ContentCloseGuard = ConfirmCloseTabAsync;
        Workbench.ActiveTabChanged += OnActiveTabChanged;
        Workbench.LayoutChanged += OnLayoutChanged;
        Workbench.PropertyChanged += OnWorkbenchPropertyChanged;
        Loc.Instance.LanguageChanged += OnLanguageChanged;

        ToggleSettingsCommand = new RelayCommand(ToggleSettings);
        ReloadSettingsCommand = new RelayCommand(ReloadSettings);
        RevealGeneralCommand = new AsyncRelayCommand(
            ct => RevealAsync(composition.Paths.GeneralWorkspaceDirectory),
            () => true,
            OnCommandFailed);

        // The resource inspector's panel and the row of the strip's resources menu that opens it (wave W8). Created before
        // the window binds anything, because the sessions built below are handed OpenInspector as a callback.
        InitializeInspector();

        // The plan panel's view model and the command that opens it (wave W7). Created before the window binds, so the
        // overlay in MainWindow.axaml has its data context from the first frame.
        InitializePlan();

        // The palette's view model and its three opening gestures. Created here, before the window binds, so the overlay
        // in MainWindow.axaml has its data context from the first frame.
        InitializePalette();

        // Speech input's controller and view model: created before the window binds, so the speech control in the window
        // reads a live state from the first frame.
        InitializeSpeech();

        clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += OnClockTick;
        clock.Start();

        layoutSaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = LayoutSaveDelay };
        layoutSaveTimer.Tick += OnLayoutSaveTick;

        if (composition.PluginTools is { } pluginTools)
        {
            pluginTools.Changed += OnPluginSurfaceChanged;
            RefreshInventory();
        }

        if (composition.Approvals is { } approvals)
        {
            // The inventory also covers a plugin with no tools (or only commands), where the tool snapshot is unchanged.
            approvals.Changed += OnPluginSurfaceChanged;
        }

        if (composition.Mcp is { } mcp)
        {
            _ = Task.Run(mcp.StartAsync);
        }
    }

    public StatusBarViewModel Status { get; }

    public SettingsViewModel Settings { get; }

    /// <summary>
    /// The window the settings window is centred over; set by the shell once it exists, so the view model can open a
    /// window without holding a reference to the window it lives in (which would be a cycle).
    /// </summary>
    public Func<Avalonia.Controls.Window?>? SettingsOwner { get; set; }

    public ProjectTreeViewModel Projects { get; }

    /// <summary>The general-chats tree of the panel above the projects.</summary>
    public ProjectTreeViewModel GeneralChats { get; }

    public FilesPanelViewModel Files { get; }

    public TodoListViewModel Todos { get; }

    public ReviewPanelViewModel Reviews { get; }

    /// <summary>The Problems tab: every diagnostic the language sessions hold, across workspaces.</summary>
    public ProblemsPanelViewModel Problems { get; }

    public SpecTreeViewModel Specs { get; }

    /// <summary>The artifacts tree: what the agent produced for the user, per session or across the project.</summary>
    public ArtifactsPanelViewModel Artifacts { get; }

    public ChangesViewModel Changes { get; }

    /// <summary>
    /// The git row at the bottom of the files panel: the active worktree's branch state, the three sync verbs and the last
    /// result. Its ahead/behind and branch also feed the composer strip and the session title row.
    /// </summary>

    public GitSyncViewModel GitSync { get; }

    public WorkbenchLayout Workbench { get; }

    public AsyncRelayCommand AddProjectCommand { get; }

    public RelayCommand ToggleSettingsCommand { get; }

    public RelayCommand ReloadSettingsCommand { get; }

    public RelayCommand ShowChangesCommand { get; }

    /// <summary>Opens a terminal in the active session; the status bar button, the bottom group's "+" and Ctrl+` use it.</summary>
    public RelayCommand NewTerminalCommand { get; }

    /// <summary>Text of the status-bar terminal button; re-read after a language switch.</summary>
    public string TerminalButtonText => TerminalStrings.TerminalStatusButton;

    public AsyncRelayCommand RevealGeneralCommand { get; }

    public string ProviderNotice => composition.Providers.StatusText.Resolve();

    public bool ShowProviderNotice => !composition.Providers.IsConfigured;

    public string GeneralWorkspaceText => composition.Paths.GeneralWorkspaceDirectory;

    public SessionWorkspaceViewModel? ActiveSession
    {
        get => activeSession;
        private set
        {
            var previous = activeSession;
            if (Set(ref activeSession, value))
            {
                // A tab restored at start-up replays its history here, on the first time it is shown, rather than during
                // restore (SessionWorkspaceViewModel.EnsureHistoryAsync never throws and runs once per tab).
                if (value is { } shown)
                {
                    _ = shown.EnsureHistoryAsync(CancellationToken.None);
                    if (shown.Info.ProjectId is { } projectId)
                    {
                        Home.Follow(projectId);
                    }
                }

                SetTreesActiveSession(activeSession?.SessionId);
                OnPropertyChanged(nameof(HasActiveSession));
                OnPropertyChanged(nameof(ActiveSessionTitle));
                ApplyPanelContext();
                SyncProblemsWorkspace();
                Status.Verification.Refresh();
                terminals.OnActiveSessionChanged(activeSession?.SessionId, activeSession?.WorkDir);
                SyncBackgroundJobsTab();
                var memoryLevel = MemoryGovernor.LevelFor(GC.GetGCMemoryInfo().TotalCommittedBytes);
                if (memoryLevel != MemoryPressureLevel.Normal)
                {
                    RelieveMemoryPressure(memoryLevel);
                }
            }
        }
    }

    public bool HasActiveSession => activeSession is not null;

    /// <summary>
    /// Whether this session's transcript is in front of the user right now. <see cref="activeSession"/> does not answer it:
    /// every open, restore and retire writes that field, so it says which session the shell last dealt with.
    /// </summary>
    private bool IsOnScreen(SessionWorkspaceViewModel session) => SessionsOnScreen().Contains(session);

    /// <summary>
    /// Whether the user is facing this session's transcript right now: the tab shows and the app is in front. A window in
    /// the background (or minimized) is not facing anything - its turn-done toast is a desktop notification.
    /// </summary>
    private bool IsFacingSession(SessionWorkspaceViewModel session) =>
        !composition.Notifications.IsBackground && IsOnScreen(session);

    /// <summary>
    /// Every session transcript showing right now: the main group's active tab, and each tab floated into a window of its
    /// own (that window shows nothing else).
    /// </summary>
    private IEnumerable<SessionWorkspaceViewModel> SessionsOnScreen()
    {
        if (Workbench.MainTabs.ActiveTab?.Content is SessionWorkspaceViewModel shown)
        {
            yield return shown;
        }

        var floating = Workbench.Floating;
        for (var i = 0; i < floating.Count; i++)
        {
            if (floating[i].Tab.Content is SessionWorkspaceViewModel floated)
            {
                yield return floated;
            }
        }
    }

    /// <summary>
    /// Called when the window loses focus, before the heap settle's compaction is scheduled: drops the idle caches and
    /// histories first so the compacting collection runs on the smaller live set.
    /// </summary>
    internal void RelieveMemoryOnDeactivation()
    {
        var level = MemoryGovernor.LevelFor(GC.GetGCMemoryInfo().TotalCommittedBytes);
        if (level != MemoryPressureLevel.Normal)
        {
            RelieveMemoryPressure(level);
        }
    }

    /// <summary>
    /// Under memory pressure, drops the replayed history of read-only session tabs that are not on screen and trims idle
    /// sub-agent histories of every open session runtime down to the pressure's allowance. Session messages stay in the
    /// store; the next activation or spawn rebuilds from it (SessionWorkspaceViewModel.UnloadHistoryForReuse,
    /// AgentHost.TrimIdleSubAgents). Live tabs are never cleared: they append to the transcript and own the conversation in
    /// memory. Sub-agents dropped here are still continuable: at <see cref="MemoryPressureLevel.Elevated"/> each owning
    /// session keeps its most recent <see cref="AgentOptions.DefaultSubAgentIdleLimit"/> idle children, at
    /// <see cref="MemoryPressureLevel.High"/> the idle pool is emptied; either way a later spawn or a <c>resumeId</c>
    /// rebuilds the chosen child from its stored state.
    /// </summary>
    private void RelieveMemoryPressure(MemoryPressureLevel level)
    {
        var onScreen = SessionsOnScreen().ToHashSet();
        foreach (var session in sessions.Values)
        {
            if (!onScreen.Contains(session) && session.IsReadOnlyView)
            {
                session.UnloadHistoryForReuse();
            }
        }

        // Finished sub-agent histories are the largest idle retention the scheduler holds; under pressure they shrink to the
        // allowance instead of being dropped from the reuse pool: a trimmed child stays continuable from its stored state.
        var keep = level == MemoryPressureLevel.High ? 0 : AgentOptions.DefaultSubAgentIdleLimit;
        foreach (var session in sessions.Values)
        {
            session.TrimIdleSubAgents(keep);
        }
    }

    public string ActiveSessionTitle => activeSession?.Title ?? ShellStrings.ShellNoOpenSession;

    /// <summary>The active session's branch as the Git tab last read it; empty outside a repository.</summary>
    public string ActiveBranchText => activeSession is null ? string.Empty : GitSync.BranchLabel;

    public bool HasActiveBranch => ActiveBranchText.Length > 0;

    public void AttachDialogs(IDialogService dialogService) => dialogs = dialogService;

    /// <summary>The git reader the shell's dialogs use: the new-branch dialog lists that repository's branches.</summary>
    internal GitCli GitClient => composition.Git;

    /// <summary>Awaits the schema migration, registers the general workspace, restores the layout and the open tabs.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            await (InitializationStep ?? (() => composition.Initialization))().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            Status.SetWorkspaceProblem(ShellStrings.DiagDatabaseText(exception.Message));
            composition.Notifications.Notify(
                NotificationLevel.Error,
                NotificationsStrings.NotificationsTitleStartupProblemText(),
                ShellStrings.DiagDatabaseText(exception.Message),
                "startup-failed");
            return;
        }

        // The settings file falling back to defaults is silent everywhere else (the settings page shows it, but only to a
        // user who opens it), and losing every preference without a word is worse than one toast.
        if (composition.PreferencesProblem is { Length: > 0 } preferencesProblem)
        {
            composition.Notifications.Notify(
                NotificationLevel.Warning,
                NotificationsStrings.NotificationsTitlePreferencesProblemText(),
                LocText.Literal(preferencesProblem),
                "preferences-problem");
        }

        // Invalid network values silently falling back to the system resolver or proxy would route traffic somewhere the
        // user did not choose, so it gets the same one toast.
        if (composition.NetworkProblem is { Length: > 0 } networkProblem)
        {
            composition.Notifications.Notify(
                NotificationLevel.Warning,
                NetworkStrings.NetworkLoadProblemTitleText(),
                LocText.Literal(NetworkStrings.NetworkLoadProblem(networkProblem)),
                "network-problem");
        }

        await RunStartupLifecycleAsync().ConfigureAwait(true);
        RefreshProjectCacheAsync();
        await Projects.InitializeAsync(composition.Paths.GeneralWorkspaceDirectory, CancellationToken.None).ConfigureAwait(true);
        await GeneralChats.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
        await RestoreAsync().ConfigureAwait(true);
        AttachAutomations();

        // The sessions (and with them the agent trees of each session) only exist after the tabs are restored, while the
        // tree was built before that: without this second pass a session row shows no chevron until the first click
        // refreshes the whole tree.
        RefreshTreeAgents();
    }

    /// <summary>
    /// The two trees of the left column answer the same questions about the same sessions; every "refresh", "mark running"
    /// or "active session" notification has to reach both, or one panel shows stale rows.
    /// </summary>
    private async Task RefreshTreesAsync(CancellationToken ct, bool reuseStaleGitReads = false, bool refreshConflicts = true)
    {
        await Task.WhenAll(
                GeneralChats.RefreshAsync(ct, reuseStaleGitReads),
                Projects.RefreshAsync(ct, reuseStaleGitReads))
            .ConfigureAwait(true);
        if (refreshConflicts)
        {
            await RefreshConflictSnapshotAsync(ct).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Refreshes the merge-conflict flag (section 2) of every repository workspace row in the trees and of the workspace
    /// of every live project session tab, off the dispatcher (<c>MERGE_HEAD</c> in the checkout's own git dir, four reads
    /// at a time), then lets the trees re-read it (the "abort the merge" entry, the disabled items). Only the checked
    /// workspaces are updated, so a flag a flow set elsewhere stays; a workspace git cannot read keeps its previous flag,
    /// and a read that overlapped an operation in that workspace is dropped (<see cref="WorkspaceStates.Epoch"/>).
    /// </summary>
    private async Task RefreshConflictSnapshotAsync(CancellationToken ct)
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<string>();
        void Add(string directory)
        {
            if (directories.Add(OccupancyKey.Compute(null, directory)))
            {
                unique.Add(directory);
            }
        }

        foreach (var directory in Projects.WorkspaceDirectories())
        {
            Add(directory);
        }

        foreach (var session in sessions.Values)
        {
            if (!session.IsReadOnlyView && session.Info.ProjectId is not null)
            {
                Add(session.Info.WorktreePath ?? session.Info.WorkspacePath);
            }
        }

        if (unique.Count > 0)
        {
            var git = composition.Git;
            var states = composition.WorkspaceStates;
            await Task.Run(
                    () => Parallel.ForEachAsync(
                        unique,
                        new ParallelOptions { MaxDegreeOfParallelism = ConflictReadConcurrency, CancellationToken = ct },
                        async (directory, token) =>
                        {
                            // A workspace a flow is working in is the flow's to flag; a read that raced an operation
                            // (started, or ended with its own flag, while git ran) is dropped, not written over it.
                            var epoch = states.Epoch(directory);
                            if (states.IsOperating(directory))
                            {
                                return;
                            }

                            try
                            {
                                var inMerge = await git.HasMergeInProgressAsync(directory, token).ConfigureAwait(false);
                                states.TrySetConflictedFromRead(directory, inMerge, epoch);
                            }
                            catch (Exception exception) when (exception is GitException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                            {
                                AppLogs.Lifecycle.ZLogWarning($"merge state read failed: {exception.Message}");
                            }
                        }),
                    ct)
                .ConfigureAwait(true);
        }

        NotifyTreeCommandStates();
    }

    /// <summary>Concurrent <c>MERGE_HEAD</c> reads of the conflict snapshot.</summary>
    private const int ConflictReadConcurrency = 4;

    private void NotifyTreeCommandStates()
    {
        GeneralChats.NotifyCommandStates();
        Projects.NotifyCommandStates();
    }

    private void RefreshTreeAgents()
    {
        GeneralChats.RefreshAgentTrees();
        Projects.RefreshAgentTrees();
    }

    private void SetTreeRunning(string sessionId, bool isRunning)
    {
        lastTreeRunning[sessionId] = isRunning;
        var changed = GeneralChats.MarkRunning(sessionId, isRunning)
                      | Projects.MarkRunning(sessionId, isRunning);
        if (changed)
        {
            // A session going busy or idle changes whether its fork / merge entries can run.
            NotifyTreeCommandStates();
        }
    }

    /// <summary>
    /// The unread mark of one session's rows, both sides of it: the flag lives on the open view, and a row is repainted in
    /// place - no tree read, and none of the expansion it would rebuild.
    /// </summary>
    private void SetSessionUnread(string sessionId, bool unread)
    {
        GeneralChats.MarkSessionUnread(sessionId, unread);
        Projects.MarkSessionUnread(sessionId, unread);
    }

    /// <summary>Whether a pending question card belongs to <paramref name="sessionId"/>; read by a tree when it applies a row.</summary>
    private bool IsSessionQuestion(string sessionId) =>
        questionQueue is { } queue
        && queue.Questions.Any(card => string.Equals(card.SessionId, sessionId, StringComparison.Ordinal));

    /// <summary>A question card came or went: the trees follow the sessions that started or stopped asking.</summary>
    private void OnQuestionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncQuestions();

    /// <summary>
    /// Mirrors the queue's question cards onto the session rows. The queue shows at most one card per session, so the set of
    /// asking sessions is the diff to apply - a row is written only when its own answer changed, and the approval queue is the
    /// one owner of the fact.
    /// </summary>
    private void SyncQuestions()
    {
        var asking = questionQueue is { } queue
            ? queue.Questions.Select(static card => card.SessionId).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var sessionId in askingSessions.Where(id => !asking.Contains(id)).ToArray())
        {
            SetTreeQuestion(sessionId, isAsking: false);
        }

        foreach (var sessionId in asking.Where(id => !askingSessions.Contains(id)))
        {
            SetTreeQuestion(sessionId, isAsking: true);
        }

        askingSessions.Clear();
        askingSessions.UnionWith(asking);

        foreach (var session in sessions.Values)
        {
            SyncPendingQuestion(session);
        }
    }

    /// <summary>Docks the shown question card of one session above its composer (or clears it when answered or withdrawn).</summary>
    private void SyncPendingQuestion(SessionWorkspaceViewModel session)
    {
        UserQuestionCardViewModel? card = null;
        if (questionQueue is { } queue)
        {
            foreach (var candidate in queue.Questions)
            {
                if (string.Equals(candidate.SessionId, session.SessionId, StringComparison.Ordinal))
                {
                    card = candidate;
                    break;
                }
            }
        }

        if (card is not null)
        {
            card.OpenFile ??= path => OpenFile(path, newTab: false);
        }

        session.SetPendingQuestion(card);
    }

    private void SetTreeQuestion(string sessionId, bool isAsking)
    {
        GeneralChats.MarkQuestion(sessionId, isAsking);
        Projects.MarkQuestion(sessionId, isAsking);
    }

    private void SetTreesActiveSession(string? sessionId)
    {
        GeneralChats.SetActiveSession(sessionId);
        Projects.SetActiveSession(sessionId);
    }

    private void SetTreesActiveAgent(string? sessionId, string? agentId)
    {
        GeneralChats.SetActiveAgent(sessionId, agentId);
        Projects.SetActiveAgent(sessionId, agentId);
    }

    /// <summary>
    /// An agent row of the project tree was clicked: bring its session to the front of the main region (opening it when it is
    /// not loaded), reopen the bottom group if the user had collapsed it, and select that agent's tab there. Finished agents
    /// live only in the bottom group's dropdown, so the lookup falls back to the finished list.
    /// <para>The session always comes first: with its tab already open it is brought forward without touching the store, and
    /// with the tab closed (or the view not built yet) it is opened again - a click that only lit the agent's row while the
    /// main region stayed on another session left the tree marking a row the user could not see.</para>
    /// </summary>
    private async Task OpenSubAgentTabAsync(string sessionId, string agentId, CancellationToken ct)
    {
        if (sessions.ContainsKey(sessionId) && Workbench.FindTab(WorkbenchIds.SessionTab(sessionId)) is { } tab)
        {
            WorkbenchLayout.ActivateTab(tab);
        }
        else
        {
            await OpenSessionByIdAsync(sessionId, ct).ConfigureAwait(true);
        }

        if (!sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        // The row is what opened the group, so the session's own "never pop up" choice does not apply to this click.
        RevealBottomGroup(session);

        var agent = FindSubAgent(session, agentId);
        if (agent is null)
        {
            return;
        }

        // Exactly what choosing it in the bottom group's dropdown does: a finished agent opens read-only and its transcript
        // is replayed from the store, so the tab has content even after a restart.
        if (session.Finished.Contains(agent))
        {
            session.OpenFinished(agent);
        }
        else
        {
            OpenSubAgentTab(agent);
        }

        SetTreesActiveAgent(agent.SessionId, agent.AgentId);
    }

    /// <summary>
    /// Matches by the agent's own id or by the child session it ran in: an agent row drawn from the store before this session
    /// was loaded only knows the child session id.
    /// </summary>
    private static SubAgentViewModel? FindSubAgent(SessionWorkspaceViewModel session, string agentId)
    {
        foreach (var agent in session.SubAgents)
        {
            if (MatchesAgent(agent, agentId))
            {
                return agent;
            }
        }

        foreach (var agent in session.Finished)
        {
            if (MatchesAgent(agent, agentId))
            {
                return agent;
            }
        }

        return null;

        static bool MatchesAgent(SubAgentViewModel agent, string id) =>
            string.Equals(agent.AgentId, id, StringComparison.Ordinal)
            || string.Equals(agent.ChildSessionId, id, StringComparison.Ordinal);
    }

    /// <summary>
    /// The project-list read behind the tree's id→root cache; settable so it can be made to fail the way a store
    /// that cannot answer does, and pin the announcement of that failure. Null reads through the composition.
    /// </summary>
    internal Func<CancellationToken, Task<IReadOnlyList<ProjectInfo>>>? ProjectListRead { get; set; }

    /// <summary>
    /// The initialization step the shell awaits on startup; settable so a fault can be injected the way the database
    /// catch in <see cref="InitializeAsync"/> does not handle, exercising the shell's outer startup-failed fallback
    /// (MainWindow.InitializeAsync). Null awaits the composition's own initialization.
    /// </summary>
    internal Func<Task>? InitializationStep { get; set; }

    private void RefreshProjectCacheAsync() =>
        _ = Task.Run(
            async () =>
            {
                try
                {
                    var projects = await (ProjectListRead ?? composition.Projects.ListAsync)(CancellationToken.None)
                        .ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        projectRoots.Clear();
                        projectNames.Clear();
                        foreach (var project in projects)
                        {
                            projectRoots[project.Id] = project.RootPath;
                            projectNames[project.Id] = project.Name;
                        }
                    });
                }
                catch (Exception exception) when (exception is InvalidOperationException or IOException)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        var problem = ShellStrings.DiagProjectsText(exception.Message);
                        Status.SetWorkspaceProblem(problem);
                        composition.Notifications.Notify(
                            NotificationLevel.Warning,
                            NotificationsStrings.NotificationsTitleStartupProblemText(),
                            problem,
                            "projects-problem");
                    });
                }
            });

    private async Task RestoreAsync()
    {
        var layout = await layoutState.ReadLayoutAsync(CancellationToken.None).ConfigureAwait(true);
        LayoutSnapshot? restored = null;
        if (layout is not null)
        {
            restored = layout;
            try
            {
                Workbench.Apply(layout);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                AppLogs.Layout.ZLogWarning($"restore failed, using the default layout: {exception.Message}");
                return;
            }
        }

        var tabs = await layoutState.ReadOpenTabsAsync(CancellationToken.None).ConfigureAwait(true);
        if (tabs is null)
        {
            ApplyFloating(restored);
            return;
        }

        // Every remembered tab first, in one UI pass: the rows are read concurrently and the tabs are then built without an
        // await between them, so the strip appears at once. Only the stored active session replays its history (its
        // activation does that); the rest defer it to their first activation.
        var order = new List<string>(tabs.Sessions.Count);
        if (tabs.ActiveSession is { } activeFirst && tabs.Sessions.Contains(activeFirst))
        {
            order.Add(activeFirst);
        }

        foreach (var id in tabs.Sessions)
        {
            if (!string.Equals(id, tabs.ActiveSession, StringComparison.Ordinal))
            {
                order.Add(id);
            }
        }

        await RestoreSessionTabsAsync(order, tabs.ActiveSession).ConfigureAwait(true);

        if (tabs.PreviewFile is { } file && File.Exists(file))
        {
            await OpenFileAsync(file, newTab: false, CancellationToken.None).ConfigureAwait(true);
        }

        foreach (var pinned in tabs.PinnedFiles)
        {
            if (File.Exists(pinned))
            {
                await OpenFileAsync(pinned, newTab: true, CancellationToken.None).ConfigureAwait(true);
            }
        }

        if (tabs.ChangesOpen)
        {
            ShowChangesTab(activate: false);
        }

        // The stored active session was restored (and activated) with the batch above; the preview and the floating windows
        // then take the foreground in the same order they were saved in.
        if (tabs.ActivePreview is { } previewId && Workbench.FindTab(previewId) is { } previewTab)
        {
            WorkbenchLayout.ActivateTab(previewTab);
        }

        ApplyFloating(restored);
    }

    /// <summary>A floating window can only be restored once the tab it holds exists again.</summary>
    private void ApplyFloating(LayoutSnapshot? restored)
    {
        if (restored is null)
        {
            return;
        }

        try
        {
            Workbench.ApplyFloating(restored);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            AppLogs.Layout.ZLogWarning($"floating restore failed: {exception.Message}");
        }
    }

    /// <summary>
    /// Captures the layout on the UI thread (the layout model is not thread safe) and writes it on the caller's thread. The
    /// shutdown path passes a pool thread, so the dispatcher never blocks on the database.
    /// </summary>
    private async Task SaveLayoutAsync(CancellationToken ct)
    {
        if (disposed && ct.IsCancellationRequested)
        {
            return;
        }

        var state = CaptureState();
        await WriteStateAsync(state, ct).ConfigureAwait(false);
    }

    private (LayoutSnapshot Layout, OpenTabsSnapshot Tabs) CaptureState() =>
        (
            Workbench.Capture(),
            new OpenTabsSnapshot
            {
                Sessions = [.. openTabs],
                ActiveSession = activeSession?.SessionId,
                PreviewFile = PreviewFilePath(),
                PinnedFiles = PinnedFilePaths(),
                ChangesOpen = Workbench.FindTab(WorkbenchIds.ChangesTab) is not null,
                ActivePreview = Workbench.PreviewTabs.ActiveTab?.Id,
            });

    private string? PreviewFilePath() =>
        Workbench.FindTab(WorkbenchIds.PreviewTab)?.Content is FileDocumentViewModel { Path.Length: > 0 } file
            ? file.Path
            : null;

    private List<string> PinnedFilePaths()
    {
        var paths = new List<string>();
        var tabs = Workbench.PreviewTabs.Tabs;
        for (var i = 0; i < tabs.Count; i++)
        {
            if (tabs[i].Id is { } id && id.StartsWith(WorkbenchIds.PinnedFileTabPrefix, StringComparison.Ordinal))
            {
                paths.Add(id[WorkbenchIds.PinnedFileTabPrefix.Length..]);
            }
        }

        return paths;
    }

    private async Task WriteStateAsync((LayoutSnapshot Layout, OpenTabsSnapshot Tabs) state, CancellationToken ct)
    {
        await layoutState.WriteLayoutAsync(state.Layout, ct).ConfigureAwait(false);
        await layoutState.WriteOpenTabsAsync(state.Tabs, ct).ConfigureAwait(false);
    }

    /// <summary>Final save: snapshot on the UI thread, write on a pool thread, bounded wait.</summary>
    private void SaveLayoutOnShutdown()
    {
        var state = CaptureState();
        try
        {
            if (!Task.Run(() => WriteStateAsync(state, CancellationToken.None), CancellationToken.None)
                    .Wait(TimeSpan.FromSeconds(3)))
            {
                AppLogs.Layout.ZLogWarning($"final save timed out");
            }
        }
        catch (Exception exception) when (exception is AggregateException or OperationCanceledException)
        {
            AppLogs.Layout.ZLogError(exception, $"final save failed");
        }
    }

    private void OnLayoutSaveTick(object? sender, EventArgs e)
    {
        layoutSaveTimer.Stop();
        _ = SaveLayoutAsync(CancellationToken.None);
    }

    private void ScheduleLayoutSave()
    {
        // Teardown ends the terminals, and every terminal tab that closes raises TabClosed: after closing began, a save
        // would only be scheduled for a window that is already gone.
        if (disposed || closing)
        {
            return;
        }

        layoutSaveTimer.Stop();
        layoutSaveTimer.Start();
    }
}
