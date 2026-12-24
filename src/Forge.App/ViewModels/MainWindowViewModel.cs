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

/// <summary>The shell's modal interactions, implemented by the view so the view models stay free of window types.</summary>
internal interface IDialogService
{
    Task<string?> PickFolderAsync(string title);

    Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText);

    /// <summary>
    /// The remove-workspace confirmation (7.3): the message the shell composed and the "delete the local branch as well"
    /// switch, off by default and greyed out with its reason when the branch must not go. Null means the user cancelled and
    /// nothing is removed; a host that cannot show the dialog answers null as well.
    /// </summary>
    Task<WorkspaceRemovalChoice?> ConfirmWorkspaceRemovalAsync(WorkspaceRemovalDialogRequest request, CancellationToken ct) =>
        Task.FromResult<WorkspaceRemovalChoice?>(null);

    Task<string?> PromptTextAsync(string title, string initial);

    /// <summary>Asks for the start point and the name of a new worktree branch; null means the user cancelled.</summary>
    Task<NewBranchChoice?> PickNewBranchAsync(NewBranchRequest request, CancellationToken ct);

    /// <summary>
    /// Asks for the pull request's title, body and draft flag, prefilled from <paramref name="draft"/>; null means the user
    /// cancelled and nothing is created. A host that cannot show it (a recording double) answers null, so
    /// the row reports "this host cannot show the dialog" instead of creating something nobody described.
    /// </summary>
    Task<Git.PullRequestDraft?> ComposePullRequestAsync(Git.PullRequestDraft draft, CancellationToken ct) =>
        Task.FromResult<Git.PullRequestDraft?>(null);

    /// <summary>
    /// An information message with a single OK button. The host builds it itself: a notice is not a question, so it must not
    /// borrow the confirm dialog and end up with two buttons carrying the same label.
    /// </summary>
    Task NotifyAsync(string title, string message);

    /// <summary>
    /// A question with several buttons; the last option is the cancel button. Returns the chosen index, -1 when the
    /// dialog was closed. The default offers the first and the last option only.
    /// </summary>
    async Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> options) =>
        await ConfirmAsync(title, message, options[0], options[^1]).ConfigureAwait(true) ? 0 : -1;

    /// <summary>
    /// The add-project dialog (wave W9): a clone or a brand-new repository, described and run by
    /// <paramref name="model"/>. Answers the created directory, or null when the user cancelled and nothing was created. A
    /// host that cannot show it (a recording double) answers null, so no project appears that nobody asked
    /// for.
    /// </summary>
    Task<string?> RunProjectCreationAsync(ProjectCreationViewModel model, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// The parallel fork dialog (lifecycle 6.5): true = forked, false = cancelled; null = this host cannot show it.
    /// </summary>
    Task<bool?> RunForkAsync(ForkDialogModel model, CancellationToken ct) => Task.FromResult<bool?>(null);

    /// <summary>
    /// A single choice from a list (7.10); entries with a <see cref="PickEntry.DisabledReason"/> are shown greyed out with
    /// that reason and cannot be chosen. Returns the chosen index, -1 when cancelled. The default offers the enabled
    /// entries as buttons of <see cref="ChooseAsync"/> (with the default <see cref="ChooseAsync"/> only the first of them),
    /// and with none enabled shows every entry's reason.
    /// </summary>
    async Task<int> PickAsync(string title, string message, IReadOnlyList<PickEntry> entries)
    {
        var enabled = new List<int>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].DisabledReason is null)
            {
                enabled.Add(i);
            }
        }

        if (enabled.Count == 0)
        {
            var reasons = entries.Select(static entry => "• " + entry.Label + "\n  " + entry.DisabledReason);
            await NotifyAsync(title, message + "\n" + string.Join("\n", reasons)).ConfigureAwait(true);
            return -1;
        }

        var options = enabled.Select(i => entries[i].Label).Append(ShellStrings.DialogCancel).ToArray();
        var choice = await ChooseAsync(title, message, options).ConfigureAwait(true);
        return choice >= 0 && choice < enabled.Count ? enabled[choice] : -1;
    }

    /// <summary>
    /// The same one choice, drawn as the capsule the appearance page's theme switch uses: the labels are the segments, nothing
    /// is chosen to begin with, and a footer's confirm button carries the answer. Returns the chosen index, -1 when cancelled.
    /// A host that cannot show it answers -1, so no mode is ever picked on the user's behalf.
    /// </summary>
    Task<int> PickSegmentAsync(string title, string question, IReadOnlyList<string> labels) => Task.FromResult(-1);
}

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

    /// <summary>Set once the restored layout's bottom-group state has been handed to the first attached session.</summary>
    private bool bottomMinimizeAdopted;

    /// <summary>The session whose wish the bottom group currently serves; a change of it ends a hand-opened empty body.</summary>
    private SessionWorkspaceViewModel? bottomPointedAt;
    private bool disposed;
    private SettingsWindow? settingsWindow;
    private bool closing;

    public MainWindowViewModel(AppComposition composition)
    {
        this.composition = composition;
        turnDone = new TurnDoneNotifier(IsOnScreen, AnnounceTurnDone);
        deferredReleases = new DeferredRuntimeRelease(
            sessionId => sessions.ContainsKey(sessionId),
            sessionId => composition.Runtimes.Release(sessionId),
            sessionId => turnDone.AnnouncePending(sessionId));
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
                sessions.Values.Where(static session => session.IsRunning).Select(static session => session.SessionId),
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

    // ---------------------------------------------------------------- sessions

    internal Task OpenSessionByIdAsync(string sessionId, CancellationToken ct) =>
        OpenSessionByIdAsync(sessionId, activate: true, ct);

    /// <summary>
    /// Opens the session by the role the store holds for it. <paramref name="activate"/> false brings it on screen without
    /// taking the focus: a role that moved behind a background tab is repaired in place, not brought forward.
    /// </summary>
    internal Task OpenSessionByIdAsync(string sessionId, bool activate, CancellationToken ct) =>
        OpenSessionByIdCoreAsync(sessionId, activate, deferHistory: false, index: null, ct);

    private async Task OpenSessionByIdCoreAsync(string sessionId, bool activate, bool deferHistory, int? index, CancellationToken ct)
    {
        var sessions = composition.Sessions;
        var info = await BackgroundRead.RunAsync(token => sessions.GetSessionAsync(sessionId, token), ct)
            .ConfigureAwait(true);
        if (info is null)
        {
            return;
        }

        if (info.ParentSessionId is not null)
        {
            // Only model-spawned sub-agents have a parent; they live inside their main session's sub-agent panel, not a tab.
            return;
        }

        await OpenSessionAsync(info, activate, ct, deferHistory, index).ConfigureAwait(true);
    }

    private async Task OpenSessionAsync(SessionInfo info, CancellationToken ct, bool deferHistory = false, int? index = null) =>
        await OpenSessionAsync(info, activate: true, ct, deferHistory, index).ConfigureAwait(true);

    private async Task OpenSessionAsync(SessionInfo info, bool activate, CancellationToken ct, bool deferHistory = false, int? index = null)
    {
        ComposerCarry? carried = null;
        if (sessions.TryGetValue(info.Id, out var existing))
        {
            var action = existing.HasActiveTurn
                ? SessionRoleAction.Keep
                : SessionRoleRules.ActionFor(info, existing.IsReadOnlyView);
            if (action == SessionRoleAction.Keep)
            {
                ShowSessionTab(existing, activate);
                openTabs.Add(info.Id);
                if (activate)
                {
                    ActiveSession = existing;
                }

                ScheduleLayoutSave();
                return;
            }

            if (action == SessionRoleAction.ReadOnly)
            {
                // The row left Active behind the tab's back: the tab becomes the read-only history view of the row it is now.
                existing.EnterReadOnly(info);
                ShowSessionTab(existing, activate);
                openTabs.Add(info.Id);
                if (activate)
                {
                    ActiveSession = existing;
                }

                ScheduleLayoutSave();
                return;
            }

            if (!TryRetireView(existing, out carried))
            {
                ShowSessionTab(existing, activate);
                openTabs.Add(info.Id);
                ScheduleLayoutSave();
                return;
            }
        }

        var readOnly = info.Status != SessionStatus.Active;
        // A tab built for a new session (or a reopened/restored one) can change what the @ pickers offer.
        InvalidateMentionTargets();
        var session = BuildSession(info, readOnly, carried);

        // A remembered read-only tab keeps its history in the store until it is first shown (SessionWorkspaceViewModel
        // .EnsureHistoryAsync). A tab that can run turns never defers: a live turn would append rows under the replay.
        var deferred = deferHistory && readOnly;

        if (deferred)
        {
            // The tab exists and is titled from its stored row; the transcript stays empty until it is first shown.
            ShowSessionTab(session, activate: false, index);
            openTabs.Add(info.Id);
            if (activeSession is null)
            {
                ActiveSession = session;
            }

            ScheduleLayoutSave();
            return;
        }

        await session.LoadHistoryAsync(ct).ConfigureAwait(true);
        ShowSessionTab(session, activate, index);
        openTabs.Add(info.Id);
        if (activate || activeSession is null)
        {
            ActiveSession = session;
        }

        ScheduleLayoutSave();
    }

    /// <summary>
    /// Takes an open view out of its tab and out of every table this window keeps, and hands back the draft and queue it
    /// held so a view built for the row can take them over. A view is retired when the role, the root or the row's status
    /// moved under it: its runtime, its turn gate and its tool surface were all chosen for the answer that no longer holds.
    /// <para>False when a turn is still running in a root view: a closed root tab stops nothing in flight and is released at
    /// its turn's end, so it is left where that release can find it (the tab it showed is then already showing the new
    /// role, and the old view finishes out of sight).</para>
    /// </summary>
    private bool TryRetireView(SessionWorkspaceViewModel view, out ComposerCarry? carried)
    {
        ArgumentNullException.ThrowIfNull(view);
        carried = null;
        if (view.HasActiveTurn)
        {
            return false;
        }

        carried = view.TakeComposerState();
        var wasActive = ReferenceEquals(activeSession, view);
        sessions.Remove(view.SessionId);
        openTabs.Remove(view.SessionId);
        UnhookRemoteSessionEvents(view);
        view.BecameReadOnly -= OnSessionBecameReadOnly;
        view.TurnCompleted -= OnTurnCompleted;
        view.SubAgentsChanged -= OnSubAgentsChanged;
        view.AgentTreeChanged -= OnAgentTreeChanged;
        view.TabTitleChanged -= OnSessionTabTitleChanged;
        view.TitleChanged -= OnSessionTitleChanged;
        view.WorkspaceDirectoryChanged -= OnSessionWorkspaceDirectoryChanged;
        view.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
        view.ProviderConfigurationRequested -= OnProviderPromptRequested;
        UnhookAutomations(view);
        turnDone.Detach(view);
        turnDone.Clear(view.SessionId);
        deferredReleases.Clear(view.SessionId);
        view.Dispose();
        if (wasActive)
        {
            ActiveSession = null;
        }

        composition.Runtimes.Release(view.SessionId);
        return true;
    }

    /// <summary>
    /// The view model of one session tab plus the handlers the shell owns, registered where every opener needs them. Reading
    /// the history is the caller's business: restore builds every tab in one UI pass and only lets the one on screen replay it.
    /// </summary>
    private SessionWorkspaceViewModel BuildSession(SessionInfo info, bool readOnly, ComposerCarry? carried)
    {
        var catalog = composition.Catalog;
        if (readOnly)
        {
            // A read-only view never owns a runtime: a deferred runtime left by a closed live tab must be cancelled and
            // released instead of being orphaned behind a cleared deferred hook.
            deferredReleases.Clear(info.Id);
            composition.Runtimes.Release(info.Id);
        }

        SessionWorkspaceViewModel? created = null;
        var session = new SessionWorkspaceViewModel(
            info,
            readOnly ? null : composition.Runtimes.Get(info),
            composition.Checkpoints,
            composition.Sessions,
            composition.Providers,
            OnSubAgentToolRequested,
            instrumentSources: instruments,
            preferences: composition.Preferences,
            openInspector: OpenInspector,
            openSession: () => ActivateSessionTab(info.Id),
            sessionMentions: () => created is null ? [] : SessionMentionTargetsFor(created),
            saveAsInstruction: OpenPromptFromMessage,
            catalog: composition.Catalog,
            uiState: composition.UiState,
            sessionReverts: composition.SessionReverts)
        {
            ChildQuery = readOnly
                ? (parent, token) => catalog.QueryAsync(new SessionQuery { ParentSessionId = parent }, token)
                : null,
        };
        created = session;
        if (!readOnly)
        {
            session.TurnGate = token => CheckTurnAsync(session, token);
        }

        turnDone.Attach(session);
        session.BecameReadOnly += OnSessionBecameReadOnly;
        session.TurnCompleted += OnTurnCompleted;
        session.WorkspaceDirectoryChanged += OnSessionWorkspaceDirectoryChanged;
        HookRemoteSessionEvents(session);
        if (!readOnly)
        {
            HookAutomations(session);
        }

        session.SubAgentsChanged += OnSubAgentsChanged;
        session.SubAgentRegionRevealRequested += OnSubAgentRegionReveal;
        session.AgentTreeChanged += OnAgentTreeChanged;
        session.BackgroundJobsChanged += OnSessionBackgroundJobsChanged;
        session.ProviderConfigurationRequested += OnProviderPromptRequested;
        session.OpenForkedSession = OpenForkedSessionAsync;
        sessions[info.Id] = session;
        SyncPendingQuestion(session);
        if (!readOnly)
        {
            // The live view now owns the runtime and its event sink is installed; drop the closed-tab release hook only
            // after that handover so a job settling during construction cannot be lost or release the runtime under it.
            deferredReleases.Clear(info.Id);
        }

        // The constructor's first fill runs before `created` is assigned and can only answer empty: ask again now that the
        // view is registered and can name itself, so a freshly opened (or role-rebuilt) tab starts on the @ picker its role gives it.
        session.RefreshSessionMentions();
        if (carried is { } state)
        {
            session.RestoreComposerState(state);
        }

        // A closed tab can leave an announcement pending while its runtime keeps working; a view rebuilt over it once the
        // session is already quiet announces it here instead of waiting for a pulse that already happened.
        turnDone.Flush(session);
        return session;
    }

    /// <summary>
    /// Restores the remembered root sessions as one batch: every stored row is read first (concurrently, off the dispatcher) and
    /// then every tab is built in a single UI pass with nothing awaited between them, so the strip appears at once instead of
    /// one tab per read. Only the session that ends up on screen replays its history (its activation does it); the rest defer
    /// that to their first activation. Agent-session tabs need their root's row too and keep the single-tab path.
    /// </summary>
    private async Task RestoreSessionTabsAsync(IReadOnlyList<string> order, string? activeId)
    {
        var store = composition.Sessions;
        var rows = await Task.WhenAll(order.Select(id => ReadSessionRowAsync(store, id))).ConfigureAwait(true);

        var lastRestored = (string?)null;
        for (var i = 0; i < order.Count; i++)
        {
            if (rows[i] is not { } info || info.ParentSessionId is not null)
            {
                continue;
            }

            if (sessions.TryGetValue(info.Id, out var existing))
            {
                if (SessionRoleRules.ActionFor(info, existing.IsReadOnlyView) == SessionRoleAction.Keep)
                {
                    ShowSessionTab(existing, activate: false);
                    openTabs.Add(info.Id);
                    lastRestored = info.Id;
                    continue;
                }

                TryRetireView(existing, out _);
            }

            var readOnly = info.Status != SessionStatus.Active;
            var session = BuildSession(info, readOnly, carried: null);
            ShowSessionTab(session, activate: false, index: i);
            openTabs.Add(info.Id);
            lastRestored = info.Id;
        }

        ScheduleLayoutSave();

        if (activeId is { } active && sessions.TryGetValue(active, out var activeSession))
        {
            ActivateSessionTab(activeSession.SessionId);
            ActiveSession = activeSession;
        }
        else if (lastRestored is { } last && sessions.TryGetValue(last, out var fallback))
        {
            // The stored active session is gone (archived, deleted, or its tab failed to open): the last tab restored is what
            // the window used to end up on, so it stays the one on screen.
            ActivateSessionTab(fallback.SessionId);
            ActiveSession = fallback;
        }
    }

    /// <summary>
    /// What this session's assistant messages say: the text the artifacts panel matches a file against to decide whether the
    /// agent pointed at it. Read off the dispatcher, one pass, and a failure answers nothing rather than failing the panel.
    /// </summary>
    private Task<IReadOnlyList<string>> SessionRepliesAsync(string sessionId, CancellationToken ct) =>
        BackgroundRead.RunAsync(
            token => Services.SessionReplyTexts.ReadAsync(composition.Sessions, sessionId, token),
            ct);

    /// <summary>One session row for the batch above; a store failure skips that tab instead of failing the whole restore.</summary>
    private static async Task<SessionInfo?> ReadSessionRowAsync(ISessionStore store, string sessionId)
    {
        try
        {
            return await BackgroundRead
                .RunAsync(token => store.GetSessionAsync(sessionId, token), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Layout.ZLogWarning($"skipped session {sessionId}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The turn-start check (6.3), read off the dispatcher: the store must still have the session as Active (a handover
    /// or a restore elsewhere may have replaced it), and its workspace must be neither in an operation (a merge back /
    /// sync running in it: this also covers a tab opened after the operation began) nor in a merge conflict (the snapshot
    /// the tree refresh keeps; no git runs here). A store failure lets the turn start: the check guards against a stale tab,
    /// it is not a second source of truth.
    /// </summary>
    private Task<TurnRejection> CheckTurnAsync(SessionWorkspaceViewModel session, CancellationToken ct) =>
        CheckTurnAsync(session.SessionId, ct);

    /// <summary>
    /// The same check by session id: an agent-session tab gates its turns on the row of its root (the child's own row says
    /// nothing about the root having been taken over or archived).
    /// </summary>
    private async Task<TurnRejection> CheckTurnAsync(string id, CancellationToken ct)
    {
        var store = composition.Sessions;
        SessionInfo? current;
        try
        {
            current = await BackgroundRead.RunAsync(token => store.GetSessionAsync(id, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Turn.ZLogWarning($"status check failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleTurnCheckFailedText(exception.Message));
            return TurnRejection.None;
        }

        if (current is null || current.Status == SessionStatus.Deleted)
        {
            return TurnRejection.Removed;
        }

        if (current.Status != SessionStatus.Active)
        {
            return TurnRejection.TakenOver;
        }

        var directory = current.WorktreePath ?? current.WorkspacePath;
        if (composition.WorkspaceStates.IsOperating(directory))
        {
            return TurnRejection.WorkspaceOperating;
        }

        return composition.WorkspaceStates.IsConflicted(directory)
            ? TurnRejection.MergeConflict
            : TurnRejection.None;
    }

    /// <summary>A live tab found taken over at turn start: its runtime goes, the tab stays as a read-only view.</summary>
    private void OnSessionBecameReadOnly(SessionWorkspaceViewModel session)
    {
        turnDone.Detach(session);
        turnDone.Clear(session.SessionId);
        deferredReleases.Clear(session.SessionId);
        composition.Runtimes.Release(session.SessionId);
        _ = RefreshTreesAfterLifecycleAsync();
    }

    /// <summary>A live tab's <c>/cd</c> moved its working directory: rebind the panels and future terminals for the active tab.</summary>
    private void OnSessionWorkspaceDirectoryChanged(SessionWorkspaceViewModel session)
    {
        if (disposed || !ReferenceEquals(activeSession, session))
        {
            return;
        }

        ApplyPanelContext();
        SyncProblemsWorkspace();
        terminals.OnActiveSessionChanged(session.SessionId, session.WorkDir);
    }

    /// <summary>
    /// Why an existing directory cannot be used again (6.3), or null: it is a repository worktree that git marks prunable
    /// or does not list (a turn there would run git against a broken or an enclosing repository). A folder that is gone
    /// blocks nothing: restore rebuilds it first. A worktree list that cannot be read is unknown and blocks nothing: it is
    /// neither healthy nor stale, and the turn's own git calls report what is wrong. Runs off the dispatcher.
    /// </summary>
    internal Task<string?> RestoreBlockAsync(SessionInfo info, CancellationToken ct)
    {
        var git = composition.Git;
        var projects = composition.Projects;
        return Task.Run(
            async () =>
            {
                var directory = info.WorktreePath ?? info.WorkspacePath;
                if (!Directory.Exists(directory))
                {
                    return null;
                }

                if (info.ProjectId is not { } projectId || string.IsNullOrEmpty(info.WorktreePath))
                {
                    return null;
                }

                var project = (await projects.ListAsync(ct).ConfigureAwait(false))
                    .FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
                if (project is not { Kind: ProjectKind.Repository } || RemovalFlow.SameDirectory(directory, project.RootPath))
                {
                    return null;
                }

                IReadOnlyList<GitWorktree>? list = null;
                try
                {
                    list = await git.ListWorktreesAsync(project.RootPath, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    AppLogs.Lifecycle.ZLogWarning($"could not list the worktrees of '{project.RootPath}': {exception.Message}");
                }

                return WorktreeList.Judge(list, directory) switch
                {
                    (WorktreeRegistration.Prunable, var prunableReason) => LifecycleStrings.LifecycleWorktreePrunable(TextFormat.Reason(prunableReason)),
                    (WorktreeRegistration.Unregistered, _) => LifecycleStrings.LifecycleWorktreeUnregistered,
                    _ => (string?)null,
                };
            },
            ct);
    }

    private static void Merge(List<string> reasons, IReadOnlyList<string> extra)
    {
        foreach (var reason in extra)
        {
            if (!reasons.Contains(reason))
            {
                reasons.Add(reason);
            }
        }
    }

    /// <summary>
    /// Why the session is not idle (section 2, "the busy reasons are merged into the root"): the busy sources of its open
    /// tab first, then those of the agent sessions running under it - they run turns and write tools in its worktree whether
    /// or not their tabs, or its own, are open. The tree reads this one list for both the disabled entries and the flyout
    /// text, so the two never disagree; a reason shared with an agent session appears once. In memory only.
    /// </summary>
    private List<string> SessionBusyReasons(string sessionId)
    {
        var reasons = new List<string>(5);
        if (sessions.TryGetValue(sessionId, out var view))
        {
            reasons.AddRange(view.BusyReasons());
        }

        return reasons;
    }

    /// <summary>
    /// Why <paramref name="holder"/> cannot be taken over now (section 2, idle): the busy sources of its open tab, the busy
    /// reasons of the agent sessions running under it (they run turns and write tools in the holder's worktree, and they do so
    /// whether or not the holder's own tab is open), a handover already running for it, and the workspace-level states (an
    /// operation under way, a merge conflict). The holder's own reasons come first; a reason shared with its agent sessions
    /// appears once.
    /// </summary>
    private List<string> HandoverBusyReasons(SessionInfo holder, SessionWorkspaceViewModel? holderView)
    {
        var reasons = new List<string>(holderView?.BusyReasons() ?? []);

        if (handingOver.Contains(holder.Id) && !reasons.Contains(HandoverStrings.LifecycleHandoverBusyHandingOver))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyHandingOver);
        }

        var directory = holder.WorktreePath ?? holder.WorkspacePath;
        if (composition.WorkspaceStates.IsOperating(directory))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating);
        }

        if (composition.WorkspaceStates.IsConflicted(directory))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyMergeConflict);
        }

        return reasons;
    }

    /// <summary>
    /// Archives the fork session and removes its workspace after a merge back (6.6 step 6), through the removal pipeline
    /// (7.3) with <c>baseBranch</c> = the fork's source branch; returns null on success (or a cancel), else the reason.
    /// Wired to <see cref="RemoveForkWorkspaceAsync"/>; settable so it can be substituted.
    /// </summary>
    internal Func<ForkRelation, string, CancellationToken, Task<string?>>? RemoveForkWorkspace { get; set; }

    /// <summary>Hands a tree the lifecycle callbacks (6.5, 6.6) and the in-memory states its menus read (I3).</summary>
    private void WireLifecycle(ProjectTreeViewModel tree)
    {
        var states = composition.WorkspaceStates;
        tree.ForkWorkspace = ForkWorkspaceAsync;
        tree.MergeFork = MergeForkAsync;
        tree.AbortMerge = AbortMergeAsync;
        tree.IsWorkspaceBlocked = directory => states.IsOperating(directory) || states.IsConflicted(directory);
        tree.IsWorkspaceConflicted = states.IsConflicted;
        tree.IsSessionBusy = IsSessionBusy;
        tree.IsWorkspaceBusy = IsWorkspaceBusy;
        WireRemoval(tree);
        WirePairing(tree);
        WireMenu(tree);
        RemoveForkWorkspace ??= RemoveForkWorkspaceAsync;
    }

    /// <summary>
    /// The busy flags of a session's open tab, a handover running for it, and the agent sessions under it (their turns, queue
    /// and interjections live in the same worktree) - the same reasons the tree names when an entry is disabled; in memory only.
    /// </summary>
    private bool IsSessionBusy(string sessionId) =>
        handingOver.Contains(sessionId) || SessionBusyReasons(sessionId).Count > 0;

    /// <summary>True when any live tab of the directory is busy or handing over (several main sessions may share one worktree).</summary>
    private bool IsWorkspaceBusy(string directory)
    {
        var key = OccupancyKey.Compute(null, directory);
        foreach (var session in sessions.Values)
        {
            if (session.IsReadOnlyView
                || OccupancyKey.Compute(null, session.Info.WorktreePath ?? session.Info.WorkspacePath) != key)
            {
                continue;
            }

            if (HandoverBusyReasons(session.Info, session).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The parallel fork (6.5) of <paramref name="source"/>: reads the live HEAD, changes and sparse config off the UI
    /// thread (detached / unborn / not a repository refuse with a notice), then runs the fork dialog. A busy source only
    /// changes are only warned about - nothing is committed and nothing is carried. A successful fork creates the branch and
    /// its worktree only, so the trees refresh and the status bar names the new workspace; the source session goes on
    /// untouched.
    /// </summary>
    internal async Task ForkWorkspaceAsync(ForkSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(ForkStrings.LifecycleForkUnavailable));
            return;
        }

        var flow = composition.Fork;
        var preparation = await Task.Run(() => flow.PrepareAsync(source, ct), ct).ConfigureAwait(true);
        if (!preparation.CanFork)
        {
            await dialogs.NotifyAsync(ForkStrings.LifecycleForkTitle, preparation.Error!).ConfigureAwait(true);
            if (source.Session is not null)
            {
                // A stale source is the tree's: let it show the workspace's current session.
                await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
            }

            return;
        }

        ForkAttempt? done = null;
        var model = new ForkDialogModel(
            preparation.Branch!,
            preparation.StartCommit!,
            preparation.Uncommitted.Count,
            preparation.Sparse is not null,
            ForkFlow.DefaultBranchName(composition.Worktrees.Manager.Options.BranchPrefix),
            async (choice, token) =>
            {
                var attempt = await Task.Run(() => flow.ExecuteAsync(source, choice, token), CancellationToken.None)
                    .ConfigureAwait(true);
                if (!attempt.Succeeded)
                {
                    return attempt.Error;
                }

                done = attempt;
                return null;
            });
        var shown = await dialogs.RunForkAsync(model, ct).ConfigureAwait(true);
        if (shown is null && done is null)
        {
            await dialogs.NotifyAsync(ForkStrings.LifecycleForkTitle, ForkStrings.LifecycleForkUnavailable).ConfigureAwait(true);
            return;
        }

        if (done is not { Succeeded: true })
        {
            return;
        }

        // The fork is the branch and its checkout: no session was created there, so the tree is all there is to refresh.
        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
        if (done.Workspace is { } workspace)
        {
            Status.SetWorkspaceProblem(LocText.Literal(ForkStrings.LifecycleForkCreated(workspace)));
        }
    }

    /// <summary>
    /// Merge back / sync (6.6): the preview read off the UI thread (an unplannable merge is a notice; a merge back with
    /// no workspace on the source branch degrades to pushing the fork branch; nothing to merge is a notice), the target
    /// workspace's idle check, the confirmation listing the commits, then the merge with the target in the "operation in
    /// progress" state. A conflict marks the target conflicted (its session cannot start a turn) and offers to abort now
    /// or later; a merge back that went through offers to remove the fork when <see cref="RemoveForkWorkspace"/> is set.
    /// </summary>
    internal async Task MergeForkAsync(ForkRelation relation, MergeDirection direction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(relation);
        var title = direction == MergeDirection.MergeBack ? ForkStrings.LifecycleMergeMergeBackTitle : ForkStrings.LifecycleMergeSyncTitle;
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(ForkStrings.LifecycleForkUnavailable));
            return;
        }

        var flow = composition.Merge;
        var preview = await Task.Run(() => flow.PreviewAsync(relation, direction, ct), ct).ConfigureAwait(true);
        if (preview.Error is { } error)
        {
            await dialogs.NotifyAsync(title, error).ConfigureAwait(true);
            return;
        }

        if (preview.TargetMissing)
        {
            await OfferPushForkAsync(relation, preview, title, ct).ConfigureAwait(true);
            return;
        }

        if (preview.AlreadyDone)
        {
            await dialogs.NotifyAsync(
                    title,
                    direction == MergeDirection.MergeBack
                        ? ForkStrings.LifecycleMergeAlreadyMerged(preview.ForkBranch, preview.SourceBranch)
                        : ForkStrings.LifecycleMergeUpToDate(preview.ForkBranch, preview.SourceBranch))
                .ConfigureAwait(true);
            return;
        }

        var target = preview.TargetDirectory!;
        if (await ShowTargetBusyAsync(title, target).ConfigureAwait(true))
        {
            return;
        }

        var choice = await dialogs.ChooseAsync(
                title,
                MergeMessage(preview),
                [direction == MergeDirection.MergeBack ? ForkStrings.LifecycleMergeMerge : ForkStrings.LifecycleMergeSync, ShellStrings.DialogCancel])
            .ConfigureAwait(true);
        if (choice != 0)
        {
            return;
        }

        // The confirmation awaited a dialog: the target may have started something meanwhile. The UI thread owns every
        // busy source, so nothing starts between this check and the operation flag.
        var states = composition.WorkspaceStates;
        if (await ShowTargetBusyAsync(title, target).ConfigureAwait(true))
        {
            return;
        }

        if (!states.TryBeginOperation(target))
        {
            await dialogs.NotifyAsync(title, ForkStrings.Busy(target, [HandoverStrings.LifecycleHandoverBusyWorkspaceOperating])).ConfigureAwait(true);
            return;
        }

        // Step 3: the target's live session is held in the handing-over state for the merge (nothing can be sent or
        // queued; what is already queued stays); a tab opened meanwhile is stopped by the turn-start check.
        MergeOutcome outcome;
        var held = HoldWorkspaceSessions(target);
        NotifyTreeCommandStates();
        try
        {
            outcome = await Task.Run(() => flow.ExecuteAsync(preview), CancellationToken.None).ConfigureAwait(true);
            if (outcome.Kind == MergeOutcomeKind.Conflict)
            {
                // Step 5: the conflict state takes over from "operation in progress" and keeps blocking by itself.
                states.SetConflicted(target, true);
            }
        }
        finally
        {
            states.EndOperation(target);
            ReleaseWorkspaceSessions(held);
            NotifyTreeCommandStates();
        }

        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
        switch (outcome.Kind)
        {
            case MergeOutcomeKind.Conflict:
                if (await dialogs.ChooseAsync(title, outcome.Message, [ForkStrings.LifecycleMergeMenuAbort, ForkStrings.LifecycleMergeLater]).ConfigureAwait(true) == 0)
                {
                    await AbortMergeAsync(target, CancellationToken.None).ConfigureAwait(true);
                }

                break;
            case MergeOutcomeKind.Merged when direction == MergeDirection.MergeBack && RemoveForkWorkspace is { } remove:
                if (await dialogs.ChooseAsync(title, outcome.Message, [ForkStrings.LifecycleMergeOfferRemove, ForkStrings.LifecycleMergeKeepFork]).ConfigureAwait(true) == 0)
                {
                    // baseBranch is the fork's source branch, which the fork was just merged into (6.6 step 6).
                    if (await remove(relation, preview.SourceBranch, CancellationToken.None).ConfigureAwait(true) is { } reason)
                    {
                        await dialogs.NotifyAsync(title, ForkStrings.LifecycleMergeRemoveFailed(reason)).ConfigureAwait(true);
                    }

                    await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
                }

                break;
            default:
                await dialogs.NotifyAsync(title, outcome.Message).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>
    /// <c>merge --abort</c> in a conflicted workspace (6.6 step 5), with the workspace in the "operation in progress" state
    /// while it runs; success clears the conflict flag, a failure keeps it and says why.
    /// </summary>
    internal async Task AbortMergeAsync(string directory, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var states = composition.WorkspaceStates;
        if (!states.TryBeginOperation(directory))
        {
            await NotifyOrReportAsync(ForkStrings.LifecycleMergeMenuAbort, ForkStrings.Busy(directory, [HandoverStrings.LifecycleHandoverBusyWorkspaceOperating]))
                .ConfigureAwait(true);
            return;
        }

        string? error;
        NotifyTreeCommandStates();
        try
        {
            var flow = composition.Merge;
            error = await Task.Run(() => flow.AbortAsync(directory), CancellationToken.None).ConfigureAwait(true);
            if (error is null)
            {
                states.SetConflicted(directory, false);
            }
        }
        finally
        {
            states.EndOperation(directory);
            NotifyTreeCommandStates();
        }

        await NotifyOrReportAsync(ForkStrings.LifecycleMergeMenuAbort, error ?? ForkStrings.LifecycleMergeAborted).ConfigureAwait(true);
        await RefreshTreesAfterLifecycleAsync().ConfigureAwait(true);
    }

    /// <summary>Puts every live tab of the workspace into the handing-over state; returns the ones this call set.</summary>
    private List<SessionWorkspaceViewModel> HoldWorkspaceSessions(string directory)
    {
        var key = OccupancyKey.Compute(null, directory);
        var held = new List<SessionWorkspaceViewModel>();
        foreach (var session in sessions.Values)
        {
            if (!session.IsReadOnlyView
                && OccupancyKey.Compute(null, session.Info.WorktreePath ?? session.Info.WorkspacePath) == key
                && handingOver.Add(session.SessionId))
            {
                session.IsHandingOver = true;
                held.Add(session);
            }
        }

        return held;
    }

    private void ReleaseWorkspaceSessions(List<SessionWorkspaceViewModel> held)
    {
        foreach (var session in held)
        {
            handingOver.Remove(session.SessionId);
            session.IsHandingOver = false;
        }
    }

    private async Task NotifyOrReportAsync(string title, string message)
    {
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(LocText.Literal(message));
            return;
        }

        await dialogs.NotifyAsync(title, message).ConfigureAwait(true);
    }

    /// <summary>The degraded merge back (6.6): no workspace has the source branch, so only pushing the fork branch is offered.</summary>
    private async Task OfferPushForkAsync(ForkRelation relation, MergePreview preview, string title, CancellationToken ct)
    {
        var choice = await dialogs!.ChooseAsync(
                title,
                ForkStrings.LifecycleMergeTargetMissing(preview.SourceBranch, preview.ForkBranch),
                [ForkStrings.LifecycleMergePushFork(preview.ForkBranch), ShellStrings.DialogCancel])
            .ConfigureAwait(true);
        if (choice != 0)
        {
            return;
        }

        var flow = composition.Merge;
        var forkBranch = preview.ForkBranch;
        var failure = await Task.Run(() => flow.PushForkAsync(relation, forkBranch, ct), CancellationToken.None).ConfigureAwait(true);
        await dialogs.NotifyAsync(title, failure ?? ForkStrings.LifecycleMergePushed(forkBranch)).ConfigureAwait(true);
    }

    /// <summary>
    /// The idle check of the merge target (section 2): the busy sources of a session open in that workspace, the busy
    /// reasons of the agent sessions working in it (their tabs, and their roots' tabs, may all be closed while their turns go
    /// on), and the workspace's own states. When busy, lists the reasons and returns true; nothing is queued or forced. With
    /// no session of that workspace on screen the dialog names the target itself - a path, not a session title.
    /// </summary>
    private async Task<bool> ShowTargetBusyAsync(string title, string target)
    {
        var key = OccupancyKey.Compute(null, target);
        var reasons = new List<string>(5);
        var titleName = target;
        foreach (var session in sessions.Values)
        {
            if (session.IsReadOnlyView
                || OccupancyKey.Compute(null, session.Info.WorktreePath ?? session.Info.WorkspacePath) != key)
            {
                continue;
            }

            if (reasons.Count == 0)
            {
                titleName = session.Info.Title;
            }

            foreach (var reason in HandoverBusyReasons(session.Info, session))
            {
                if (!reasons.Contains(reason))
                {
                    reasons.Add(reason);
                }
            }
        }

        var states = composition.WorkspaceStates;
        if (states.IsOperating(target) && !reasons.Contains(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyWorkspaceOperating);
        }

        if (states.IsConflicted(target) && !reasons.Contains(HandoverStrings.LifecycleHandoverBusyMergeConflict))
        {
            reasons.Add(HandoverStrings.LifecycleHandoverBusyMergeConflict);
        }

        if (reasons.Count == 0)
        {
            return false;
        }

        await dialogs!.NotifyAsync(title, ForkStrings.Busy(titleName, reasons)).ConfigureAwait(true);
        return true;
    }

    /// <summary>The confirmation text: what merges where, and the commits it brings in (the newest listed, the rest counted).</summary>
    internal static string MergeMessage(MergePreview preview)
    {
        var builder = new System.Text.StringBuilder(512);
        builder.Append(preview.Direction == MergeDirection.MergeBack
            ? ForkStrings.LifecycleMergeMergeBackIntro(preview.ForkBranch, preview.SourceBranch, preview.TargetDirectory ?? string.Empty)
            : ForkStrings.LifecycleMergeSyncIntro(preview.SourceBranch, preview.ForkBranch));
        if (preview.CommitCount > 0)
        {
            builder.Append("\n\n").Append(ForkStrings.LifecycleMergeCommits(preview.CommitCount));
            foreach (var commit in preview.Commits)
            {
                builder.Append('\n').Append(commit.ShortId).Append("  ").Append(commit.Subject);
            }

            if (preview.CommitCount > preview.Commits.Count)
            {
                builder.Append('\n').Append(ForkStrings.LifecycleMergeMoreCommits(preview.CommitCount - preview.Commits.Count));
            }
        }

        return builder.ToString();
    }

    /// <summary>The repository's own checkout: a project session with no worktree of its own, or whose worktree is the project root.</summary>
    private bool IsRootCheckout(SessionInfo session)
    {
        if (session.ProjectId is null)
        {
            return false;
        }

        if (session.WorktreePath is null)
        {
            return true;
        }

        return projectRoots.TryGetValue(session.ProjectId, out var root)
               && string.Equals(
                   OccupancyKey.Compute(null, root),
                   OccupancyKey.Compute(session.WorktreePath, session.WorkspacePath),
                   StringComparison.Ordinal);
    }

    /// <param name="gitChanged">
    /// The flow moved a branch, a checkout, a worktree or a merge, so the menus' cached git reads are stale now. A flow
    /// that only changed session rows (a restore into an existing directory, an archive, a session removal) passes false:
    /// the rebuild then serves the cached reads even past their lifetime so the rows move at once, and a fresh rebuild
    /// follows in the background to pick up whatever changed outside Forge. The conflict snapshot is workspace git state
    /// too, so only a changed checkout refreshes it here; the next turn end or manual refresh reads it anyway.
    /// </param>
    private async Task RefreshTreesAfterLifecycleAsync(bool gitChanged = true)
    {
        if (gitChanged)
        {
            Projects.InvalidateGitState();
            GeneralChats.InvalidateGitState();
        }

        try
        {
            await RefreshTreesAsync(CancellationToken.None, reuseStaleGitReads: !gitChanged, refreshConflicts: gitChanged).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            AppLogs.Lifecycle.ZLogWarning($"refresh failed: {exception.Message}");
        }
    }

    /// <summary>
    /// The files an earlier permanent delete could not clean up (7.5) are cleaned up now; what still fails is a status-bar
    /// problem and is tried again at the next start.
    /// </summary>
    internal async Task RetryPurgeCleanupAsync()
    {
        var cleanup = composition.PurgeCleanup;
        if (cleanup is null)
        {
            return;
        }

        IReadOnlyList<string> failures;
        try
        {
            failures = await BackgroundRead.RunAsync(token => cleanup.RetryPendingAsync(token), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            AppLogs.Lifecycle.ZLogWarning($"the purge cleanup retry failed: {exception.Message}");
            failures = [exception.Message];
        }

        if (failures.Count > 0)
        {
            var problem = LocText.Literal(RemovalStrings.LifecyclePurgeRetryFailed(string.Join("; ", failures.Distinct(StringComparer.Ordinal))));
            Status.SetWorkspaceProblem(problem);
            composition.Notifications.Notify(
                NotificationLevel.Warning,
                NotificationsStrings.NotificationsTitleStartupProblemText(),
                problem,
                "purge-cleanup");
        }
    }

    /// <summary>
    /// Startup, after the migration and before the trees load (7.6, R6): heal sessions whose workspace folder is gone,
    /// then show every unacknowledged storage notice (the v5 de-duplication, the heal) once and acknowledge it. A shell
    /// without dialogs acknowledges nothing, so the notices wait for a window that can show them, and only notice kinds
    /// this build shows are acknowledged. A heal or notice failure is a status-bar problem (R6); the tidy-up never stops
    /// the window from opening.
    /// </summary>
    private async Task RunStartupLifecycleAsync()
    {
        var lifecycle = composition.SessionLifecycle;
        try
        {
            await BackgroundRead.RunAsync(
                    token => lifecycle.HealMissingDirectoriesAsync(Directory.Exists, Directory.Exists, token),
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"self-heal failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleStartupFailedText(exception.Message));
        }

        await RetryPurgeCleanupAsync().ConfigureAwait(true);

        // Feature #2: staged rewinds left by a crash are restored to their pre-rewind files and cleared before any tab reads them.
        await BackgroundRead.RunAsync(
                token => composition.SessionReverts.RecoverStagedAsync(token),
                CancellationToken.None)
            .ConfigureAwait(true);

        IReadOnlyList<StorageNotice> notices;
        try
        {
            notices = await BackgroundRead.RunAsync(token => lifecycle.ReadNoticesAsync(token), CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"notices failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleStartupFailedText(exception.Message));
            return;
        }

        if (notices.Count == 0 || dialogs is null)
        {
            return;
        }

        // Only the kinds this build can show are acknowledged; a kind it does not know waits for a build that does.
        var lines = new List<string>();
        var shown = new List<long>();
        foreach (var notice in notices)
        {
            switch (notice.Kind)
            {
                case StorageNoticeKinds.DedupeArchived:
                    lines.Add(LifecycleStrings.LifecycleNoticeDedupeArchived(notice.SessionIds.Count));
                    shown.Add(notice.Id);
                    break;
                case StorageNoticeKinds.HealDeleted:
                    lines.Add(LifecycleStrings.LifecycleNoticeHealDeleted(notice.SessionIds.Count));
                    shown.Add(notice.Id);
                    break;
            }
        }

        if (lines.Count > 0)
        {
            await dialogs.NotifyAsync(LifecycleStrings.LifecycleNoticeTitle, string.Join(Environment.NewLine, lines)).ConfigureAwait(true);
        }

        if (shown.Count == 0)
        {
            return;
        }

        var ids = shown.ToArray();
        try
        {
            await BackgroundRead.RunAsync(
                    async token =>
                    {
                        await lifecycle.AcknowledgeNoticesAsync(ids, token).ConfigureAwait(false);
                        return true;
                    },
                    CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLogs.Lifecycle.ZLogWarning($"acknowledge failed: {exception.Message}");
            Status.SetWorkspaceProblem(LifecycleStrings.LifecycleStartupFailedText(exception.Message));
        }
    }

    /// <summary>
    /// Shows the tab of one session. A session has at most one tab: the match is by session id, so a tab left over from an
    /// earlier view model of the same session is re-bound instead of a second <c>session:</c> tab being added.
    /// </summary>
    private void ShowSessionTab(SessionWorkspaceViewModel session, bool activate = true, int? index = null)
    {
        var id = WorkbenchIds.SessionTab(session.SessionId);
        if (Workbench.FindTab(id) is { } existing)
        {
            if (!ReferenceEquals(existing.Content, session))
            {
                if (existing.Content is SessionWorkspaceViewModel previous)
                {
                    previous.TabTitleChanged -= OnSessionTabTitleChanged;
                    previous.TitleChanged -= OnSessionTitleChanged;
                }

                existing.Content = session;
                session.TabTitleChanged += OnSessionTabTitleChanged;
                session.TitleChanged += OnSessionTitleChanged;
            }

            existing.Title = session.TabTitle;
            if (activate)
            {
                WorkbenchLayout.ActivateTab(existing);
            }

            return;
        }

        Workbench.OpenTab(
            Workbench.MainTabs, id, TabKind.Session, session, session.TabTitle, activate: activate, index: index);
        session.TabTitleChanged += OnSessionTabTitleChanged;
        session.TitleChanged += OnSessionTitleChanged;
    }

    private void ActivateSessionTab(string sessionId)
    {
        if (Workbench.FindTab(WorkbenchIds.SessionTab(sessionId)) is { } tab)
        {
            WorkbenchLayout.ActivateTab(tab);
        }
    }

    private void CloseSessionTab(string sessionId)
    {
        if (Workbench.FindTab(WorkbenchIds.SessionTab(sessionId)) is { } tab)
        {
            Workbench.CloseTab(tab);
        }
    }

    private void OnSessionTabTitleChanged(object? sender, EventArgs e)
    {
        if (sender is SessionWorkspaceViewModel session
            && Workbench.FindTab(WorkbenchIds.SessionTab(session.SessionId)) is { } tab)
        {
            tab.Title = session.TabTitle;
        }
    }

    private void OnSessionTitleChanged(object? sender, EventArgs e)
    {
        if (sender is not SessionWorkspaceViewModel session)
        {
            return;
        }

        // A generated or typed title lands here as the store accepted it: the tree row and the @ picker's names follow.
        Retitle(session.SessionId, session.Info.Title, session.Info.TitleSource);
    }

    private void Retitle(string sessionId, string title, string? titleSource)
    {
        GeneralChats.RenameSession(sessionId, title);
        Projects.RenameSession(sessionId, title);
        if (sessions.TryGetValue(sessionId, out var view)
            && (!string.Equals(view.Info.Title, title, StringComparison.Ordinal)
                || (titleSource is not null && view.Info.TitleSource != titleSource)))
        {
            view.ApplyStoredTitle(title, titleSource);
        }

        RenameMentionTarget(sessionId, title);
        RefreshSessionMentionsOf(sessionId);
        PublishRemoteEvent("session.updated", sessionId, writer =>
        {
            writer.WriteString("title", title);
            if (titleSource is not null)
            {
                writer.WriteString("titleSource", titleSource);
            }
        });
    }

    private void OnSessionRenamed(string sessionId, string title) => Retitle(sessionId, title, SessionTitleSource.User);

    private bool IsSessionUnread(string sessionId) =>
        sessions.TryGetValue(sessionId, out var view) && view.HasUnread;

    private void OnTurnCompleted(SessionWorkspaceViewModel session)
    {
        SetTreeRunning(session.SessionId, false);
        PublishTurnCompletedEvent(session);
        NotifyAutomationsTurnCompleted(session);
        if (!openTabs.Contains(session.SessionId))
        {
            ReleaseClosedSession(session);
        }

        GitSync.NotifyTurnCompleted(session.SessionId);
        Todos.NotifyTurnCompleted(session.SessionId);
        HeapReadout.Row("turn-completed");
        var turnMemoryLevel = MemoryGovernor.LevelFor(GC.GetGCMemoryInfo().TotalCommittedBytes);
        if (turnMemoryLevel != MemoryPressureLevel.Normal)
        {
            RelieveMemoryPressure(turnMemoryLevel);
        }

        HeapSettle.OnQuietMoment("turn-completed");
        _ = RefreshAfterTurnAsync(session);
    }

    /// <summary>
    /// Says the answer is waiting: unread mark (tab, tree row, stored flag), remote push and the turn-done toast. The live
    /// view is null when the announcement outlived a closed tab whose runtime kept running for its last work; the
    /// <see cref="TurnDoneNotifier"/> has already checked the turn outcome and whether the user is looking.
    /// </summary>
    private void AnnounceTurnDone(string sessionId, string title, SessionWorkspaceViewModel? session)
    {
        if (session is not null)
        {
            session.HasUnread = true;
        }

        SetSessionUnread(sessionId, unread: true);
        PersistUnread(sessionId, unread: true, "turn");
        NotifyRemoteTurnDone(sessionId, title);
        composition.Notifications.Notify(
            NotificationLevel.Success,
            NotificationsStrings.NotificationsTitleTurnDoneText(),
            NotificationsStrings.NotificationsBodyTurnDoneText(title),
            "turn-done:" + sessionId,
            sound: true);
    }

    /// <summary>A tab closed while its turn ran keeps running; once the turn ends nothing references it any more.</summary>
    private void ReleaseClosedSession(SessionWorkspaceViewModel session)
    {
        if (session.HasActiveTurn || !sessions.Remove(session.SessionId))
        {
            return;
        }

        lastTreeRunning.Remove(session.SessionId);
        // A persisted unread flag survives the closed tab: the row keeps its dot from the stored session row.
        UnhookRemoteSessionEvents(session);
        UnhookAutomations(session);
        session.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
        session.ProviderConfigurationRequested -= OnProviderPromptRequested;
        turnDone.Detach(session);
        session.Dispose();
        var sessionId = session.SessionId;
        var runtime = session.Runtime;
        if (runtime is not null && DeferredRuntimeRelease.IsWorking(runtime))
        {
            // Work outlives the view: keep its runtime alive until the last job or child settles, then release it if the
            // session still has no open tab - and only then settle the held turn-done announcement.
            deferredReleases.Defer(sessionId, runtime);
            SyncBackgroundJobsTab();
            return;
        }

        // Nothing is left that could keep the work going: a held announcement goes with the released runtime.
        turnDone.Clear(sessionId);
        composition.Runtimes.Release(sessionId);
        SyncBackgroundJobsTab();
    }

    /// <summary>
    /// Whether an open agent-session tab <em>runs</em> under this root. A read-only history tab of one of its agent sessions
    /// keeps no runtime: it runs nothing, and its root's runtime may go when that root's own tab closes.
    /// </summary>
    /// <summary>
    /// An archived session leaves the tree together with its tab: the tab is closed first, so no dead tab survives the
    /// view model it shows, and a later reopen finds no duplicate <c>session:</c> tab. Archiving a root takes its agent
    /// sessions with it: their tabs close too, and the root's runtime is released once they are gone.
    /// </summary>
    /// <summary>An archived session leaves the tree together with its tab.</summary>
    private void OnSessionArchived(string sessionId)
    {
        var workspace = sessions.TryGetValue(sessionId, out var archived) ? archived.WorkDir : null;
        OnMessageTargetClosed(sessionId);
        terminals.OnSessionArchived(sessionId);
        CloseSessionTab(sessionId);
        openTabs.Remove(sessionId);

        if (sessions.TryGetValue(sessionId, out var session) && !session.HasActiveTurn)
        {
            sessions.Remove(sessionId);
            UnhookRemoteSessionEvents(session);
            UnhookAutomations(session);
            session.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
            session.ProviderConfigurationRequested -= OnProviderPromptRequested;
            turnDone.Detach(session);
            session.Dispose();
        }

        turnDone.Clear(sessionId);
        deferredReleases.Clear(sessionId);
        composition.Runtimes.Release(sessionId);
        _ = ReleaseWorkspaceServerIfUnusedAsync(workspace);
    }

    /// <summary>
    /// Releases the language server of a workspace no session tab and no open file tab uses any more: a session leaving the
    /// tree is not the workspace closing, and cutting the server while another session of the same directory is open would
    /// make its next edit pay a cold start.
    /// </summary>
    private async Task ReleaseWorkspaceServerIfUnusedAsync(string? workspace)
    {
        if (string.IsNullOrEmpty(workspace) || composition.Editor is not { } editor)
        {
            return;
        }

        foreach (var open in sessions.Values)
        {
            if (open.WorkDir is { Length: > 0 } directory && WorkspacePath.SamePath(directory, workspace))
            {
                return;
            }
        }

        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel { Workspace: { Length: > 0 } tabWorkspace } &&
                WorkspacePath.SamePath(tabWorkspace, workspace))
            {
                return;
            }
        }

        try
        {
            await editor.Sessions.CloseWorkspaceAsync(workspace).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Editor.ZLogWarning($"releasing the language server of '{workspace}' failed: {exception.Message}");
        }
    }
    private async Task RefreshAfterTurnAsync(SessionWorkspaceViewModel session)
    {
        try
        {
            await Files.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            if (ReferenceEquals(session, activeSession))
            {
                await Reviews.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            }

            await RefreshTreesAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            AppLogs.Turn.ZLogWarning($"refresh failed: {exception.Message}");
        }
    }

    private void OnSubAgentsChanged()
    {
        SyncSubAgentRegion();
        RefreshTreeAgents();
    }

    private void OnSessionBackgroundJobsChanged() => SyncBackgroundJobsTab();

    /// <summary>
    /// Mirrors the active session's job list onto the bottom group's one background-jobs tab: docked without stealing the
    /// active tab while the session has running or retained jobs, removed when none remain. The transcript segment stays
    /// the primary entry; this singleton tab is the panel-level one.
    /// </summary>
    private void SyncBackgroundJobsTab()
    {
        var session = activeSession;
        var panel = session?.BackgroundJobsPanel;
        var existing = Workbench.FindTab(WorkbenchIds.BackgroundJobsTab);
        if (session is null || panel is null || !session.HasBackgroundJobs)
        {
            if (existing is not null)
            {
                Workbench.CloseTab(existing);
            }

            return;
        }

        var title = panel.Title;
        if (existing is not null && ReferenceEquals(existing.Content, panel) && string.Equals(existing.Title, title, StringComparison.Ordinal))
        {
            return;
        }

        Workbench.OpenTab(
            Workbench.BottomTabs,
            WorkbenchIds.BackgroundJobsTab,
            TabKind.BackgroundJobs,
            panel,
            title,
            activate: false,
            closable: false);
    }

    /// <summary>
    /// The composer's chip asked for the region. The session's wish is recorded first, then - only when that session is
    /// the one on screen, since a floated view's chip is not the group's to move - the body opens the way the title bar's
    /// own restore opens it, the empty state included.
    /// </summary>
    private void OnSubAgentRegionReveal(SessionWorkspaceViewModel session)
    {
        session.SubAgentsCollapsed = false;
        if (ReferenceEquals(activeSession, session))
        {
            Workbench.RevealBottomBody();
        }
    }

    /// <summary>
    /// Reveals the bottom group for <paramref name="session"/> - the one door every "show me this" entry uses (a sub-agent
    /// row in the tree, the new-terminal tool). It writes the session's flag and lets <see cref="SyncSubAgentRegion"/> push
    /// it onto the layout, so the panel never has a second writer; only the title bar's own restore button reports back the
    /// other way, because that button lives in the panel.
    /// </summary>
    private static void RevealBottomGroup(SessionWorkspaceViewModel? session)
    {
        if (session is { SubAgentsCollapsed: true })
        {
            session.SubAgentsCollapsed = false;
        }
    }

    private void OnAgentTreeChanged() => Dispatcher.UIThread.Post(RefreshTreeAgents);

    private void OnSubAgentToolRequested(SubAgentViewModel agent)
    {
        // A child belongs to the session that spawned it. The bottom group can only ever show the active session's
        // children, so a background session's spawning agent may not dock a tab there: it would surface under an
        // unrelated session and stay until that session's own sync pruned it. Nothing is lost - the tab is docked the
        // moment the user switches to the session it belongs to, because SyncSubAgentRegion docks everything on the
        // roster. A child of the session on screen docks as it always has.
        if (OwnsSubAgentTab(activeSession, agent))
        {
            OpenSubAgentTab(agent);
        }
    }

    /// <summary>
    /// Whether the bottom group is this child's to enter right now: the group serves the session on screen, so only that
    /// session's own sub-agents may open a tab in it. A child of any other session waits for the switch instead of
    /// appearing under a session it does not belong to.
    /// </summary>
    internal static bool OwnsSubAgentTab(SessionWorkspaceViewModel? active, SubAgentViewModel agent) =>
        active is not null && string.Equals(agent.SessionId, active.SessionId, StringComparison.Ordinal);

    /// <summary>Opens (or re-binds) the bottom-group tab of one sub-agent.</summary>
    private void OpenSubAgentTab(SubAgentViewModel agent, bool activate = true)
    {
        Workbench.OpenTab(
            Workbench.BottomTabs,
            WorkbenchIds.SubAgentTab(agent.SessionId, agent.AgentId),
            TabKind.SubAgent,
            agent,
            agent.TabTitle,
            activate);
    }

    /// <summary>
    /// Brings the bottom group in line with the active session: the finished dropdown, the manual collapse state (which
    /// belongs to the session, so it survives a switch), and one tab per live sub-agent. Tabs of another session and tabs
    /// whose sub-agent is gone leave the group; a read-only tab chosen from the dropdown stays until it is closed. A
    /// minimized group keeps its whole title bar - tabs, the finished menu and the new-terminal tool included.
    /// </summary>
    private void SyncSubAgentRegion()
    {
        var session = activeSession;
        if (!ReferenceEquals(bottomPointedAt, session))
        {
            // The group is being pointed at a (possibly another) session: its wish takes over, and a hand-opened empty
            // body from the session before is a moment that does not travel along.
            bottomPointedAt = session;
            Workbench.DropBottomHandOpen();
        }

        SyncFinishedMenu(session);
        if (session is null)
        {
            PruneSubAgentTabs(null, []);
            SyncTreeActiveAgent();
            return;
        }

        // The restored layout owns the first attach: a session stores no collapse of its own, so without this the bottom group
        // would pop open on every start no matter what the snapshot said. After that the session's own choice wins, which is
        // what keeps a hand-minimized area minimized when the user switches back to it.
        if (!bottomMinimizeAdopted)
        {
            bottomMinimizeAdopted = true;
            session.SubAgentsCollapsed = Workbench.IsBottomMinimized;
        }

        Workbench.IsBottomMinimized = session.SubAgentsCollapsed;

        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in session.SubAgents)
        {
            live.Add(agent.AgentId);
        }

        PruneSubAgentTabs(session, live);

        foreach (var agent in session.SubAgents)
        {
            // Docking a child never activates it: the roster holds finished children too now, and syncing on every
            // member change would otherwise drag the user's selection onto the last one in the list. A tab that just
            // started announces itself through OpenSubAgentTabAsync instead.
            OpenSubAgentTab(agent, activate: false);
        }

        // The chip's accent reads the real thing, not the wish: a session whose sub-agents have all left the roster docks
        // no tab, so the group folds to its title bar (its finished menu stays) and the accent rests until a tab lands
        // again - while the click stays live either way. A child that finished a moment ago is still on the roster, so
        // its tab is still there.
        session.SubAgentRegionOpen = Workbench.IsBottomBodyOpen;
        SyncTreeActiveAgent();
    }

    /// <summary>
    /// Re-reads the tree's current sub-agent row from the bottom group once the tab set has settled. Pruning closes tabs, and
    /// closing the active one activates a neighbour - which re-announces that neighbour as "on screen" while it still belongs
    /// to the session that just left; an emptied group reports nothing at all, because a null active tab raises no change.
    /// Taking the group's real state last is what keeps the tree free of a row the user cannot see.
    /// </summary>
    private void SyncTreeActiveAgent()
    {
        if (Workbench.BottomTabs.ActiveTab?.Content is SubAgentViewModel agent)
        {
            SetTreesActiveAgent(agent.SessionId, agent.AgentId);
            return;
        }

        SetTreesActiveAgent(null, null);
    }

    private void PruneSubAgentTabs(SessionWorkspaceViewModel? session, HashSet<string> live)
    {
        var tabs = Workbench.BottomTabs.Tabs;
        for (var i = tabs.Count - 1; i >= 0; i--)
        {
            if (tabs[i].Content is not SubAgentViewModel agent)
            {
                continue;
            }

            var sameSession = session is not null &&
                              string.Equals(agent.SessionId, session.SessionId, StringComparison.Ordinal);
            if (!sameSession || (!live.Contains(agent.AgentId) && !agent.IsReadOnly))
            {
                // A close the shell decided on says nothing about the topic: only the user's own close retires a child.
                prunedSubAgentTabs.Add(agent);
                Workbench.CloseTab(tabs[i]);
            }
        }
    }

    /// <summary>Points the bottom group's finished dropdown at the active session; without one it shows an empty menu.</summary>
    private void SyncFinishedMenu(SessionWorkspaceViewModel? session)
    {
        var menu = session?.FinishedMenu ?? emptyFinishedMenu;
        var tools = Workbench.BottomTabs.HeaderTools;
        if (tools.Count != 2 || !ReferenceEquals(tools[0], menu) || !ReferenceEquals(tools[1], newTerminalButton))
        {
            tools.Clear();
            tools.Add(menu);
            tools.Add(newTerminalButton);
        }

        WatchFinishedMenu(session, menu);
    }

    /// <summary>The bottom group's "new terminal" tool; rebuilt on a language switch so its tooltip follows.</summary>
    private PanelToolButton CreateNewTerminalButton() =>
        new(NewTerminalToolId, TerminalStrings.TerminalNew, "IconPlus", NewTerminalCommand);

    /// <summary>
    /// The project panel's primary tool: adding a project. It is the only way to add one - the button that used to sit at the
    /// top of the panel body repeated this action a few pixels below it - so it is the one icon of the bar drawn in the accent
    /// colour. Its size is the bar's own: a hero icon beside 14 px ones reads as a second, larger bar.
    /// </summary>
    private PanelToolButton CreateAddProjectTool() =>
        new(AddProjectToolId, ProjectStrings.ProjectAddProjectTooltip, "IconProjectNew", Projects.AddProjectCommand)
        {
            IsAccent = true,
        };

    /// <summary>The project panel's refresh tool; rebuilt on a language switch so its tooltip follows.</summary>
    private PanelToolButton CreateRefreshProjectsTool() =>
        new(RefreshProjectsToolId, ProjectStrings.ProjectRefreshProjectsName, "IconRefresh", Projects.RefreshCommand);

    /// <summary>
    /// The general-chats panel's "new chat" tool. It is the panel's primary action, so it wears the same accent colour as the
    /// projects panel's add-project tool; rebuilt on a language switch so its tooltip follows.
    /// </summary>
    private PanelToolButton CreateNewGeneralSessionTool() =>
        new(NewGeneralSessionToolId, ProjectStrings.ProjectNewGeneralSession, "IconPlus", GeneralChats.GeneralSessionCommand)
        {
            IsAccent = true,
        };

    /// <summary>
    /// Replaces the left column's header tools in place, keeping their positions in the two title bars: a language switch
    /// rebuilds each tool because its tooltip is a resolved string.
    /// </summary>
    private void RefreshProjectTools()
    {
        var tools = Workbench.ProjectPanel.HeaderTools;
        if (addProjectTool is { } projectTool && tools.IndexOf(projectTool) is var projectIndex && projectIndex >= 0)
        {
            addProjectTool = CreateAddProjectTool();
            tools[projectIndex] = addProjectTool;
        }

        if (refreshProjectsTool is { } refreshTool && tools.IndexOf(refreshTool) is var refreshIndex && refreshIndex >= 0)
        {
            refreshProjectsTool = CreateRefreshProjectsTool();
            tools[refreshIndex] = refreshProjectsTool;
        }

        if (Workbench.GeneralPanel is not { } generalPanel)
        {
            return;
        }

        var generalTools = generalPanel.HeaderTools;
        if (newGeneralSessionTool is { } sessionTool && generalTools.IndexOf(sessionTool) is var sessionIndex && sessionIndex >= 0)
        {
            newGeneralSessionTool = CreateNewGeneralSessionTool();
            generalTools[sessionIndex] = newGeneralSessionTool;
        }
    }

    /// <summary>
    /// Runs <paramref name="program"/> (the executable, then its arguments) as its own terminal tab in the active session,
    /// so the user can answer its questions there; no shell parses it. <paramref name="ended"/> runs on the UI thread once the
    /// program has exited or could not start. False when there is no active session.
    /// </summary>
    /// <summary>Runs <paramref name="program"/> in a new terminal tab without environment overrides.</summary>
    private bool RunInNewTerminal(IReadOnlyList<string> program, Action ended) =>
        OpenProgramTerminal(program, environment: null, ended);

    /// <summary>Runs <paramref name="program"/> in a new terminal tab with sign-in environment overrides.</summary>
    private bool RunInNewTerminal(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string> environment,
        Action ended) =>
        OpenProgramTerminal(program, environment, ended);

    private bool OpenProgramTerminal(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string>? environment,
        Action ended)
    {
        if (terminals.OpenTerminal(program, environment) is not { } terminal)
        {
            return false;
        }

        void OnStatus(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TerminalViewModel.Status) && terminal.Status is TerminalStatus.Exited or TerminalStatus.Failed)
            {
                terminal.PropertyChanged -= OnStatus;
                ended();
            }
        }

        terminal.PropertyChanged += OnStatus;
        return true;
    }

    /// <summary>Opens a terminal in the active session, or says in the status bar why it cannot.</summary>
    private void OpenTerminal()
    {
        if (terminals.OpenTerminal() is null)
        {
            Status.SetWorkspaceProblem(TerminalStrings.TerminalFailureNoSessionText());
        }
    }

    /// <summary>
    /// Follows the watched menu and its session into <see cref="TabGroupModel.KeepsVisibleWhenEmpty"/>: the bottom group
    /// stays in the layout while the session has any sub-agent activity at all, so its title bar - with the restore button
    /// that opens even an empty body - never leaves with it.
    /// </summary>
    private void WatchFinishedMenu(SessionWorkspaceViewModel? session, FinishedSubAgentsViewModel menu)
    {
        if (!ReferenceEquals(watchedFinishedMenu, menu))
        {
            if (watchedFinishedMenu is not null)
            {
                watchedFinishedMenu.Items.CollectionChanged -= OnFinishedItemsChanged;
            }

            watchedFinishedMenu = menu;
            menu.Items.CollectionChanged += OnFinishedItemsChanged;
        }

        watchedMenuSession = session;
        UpdateBottomGroupContent();
    }

    private void OnFinishedItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateBottomGroupContent();

    private void UpdateBottomGroupContent() =>
        Workbench.BottomTabs.KeepsVisibleWhenEmpty = KeepsBottomGroupVisible(watchedFinishedMenu, watchedMenuSession);

    /// <summary>
    /// Whether the bottom group must stay in the layout with no tab docked: a finished sub-agent the title bar can still
    /// open, or a live-roster child whose tab the user closed or floated while it runs - its tab comes back when the run
    /// ends, and until then the group folds to its title bar instead of taking the restore button with it. A session
    /// without any sub-agent activity gives the group nothing to carry, so it leaves the layout as before.
    /// </summary>
    internal static bool KeepsBottomGroupVisible(FinishedSubAgentsViewModel? menu, SessionWorkspaceViewModel? session) =>
        menu is { Items.Count: > 0 } || session is { HasSubAgents: true };

    /// <summary>
    /// The bottom group's own restore button minimizes it; the session keeps that state so it is not popped up again. Its
    /// body coming and going (a tab docks, the last one leaves) is mirrored too, for the composer's chip: the accent follows
    /// whether the body is on screen - the click itself is always live, so it needs no gate.
    /// </summary>
    private void OnWorkbenchPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkbenchLayout.IsBottomBodyOpen))
        {
            if (activeSession is { } open)
            {
                open.SubAgentRegionOpen = Workbench.IsBottomBodyOpen;
            }

            return;
        }

        if (e.PropertyName != nameof(WorkbenchLayout.IsBottomMinimized) || activeSession is not { } session)
        {
            // The restored layout announces its own state before any session is attached; that announcement is what the
            // first attach adopts, so it must not count as the session having chosen.
            return;
        }

        bottomMinimizeAdopted = true;
        if (session.SubAgentsCollapsed != Workbench.IsBottomMinimized)
        {
            session.SubAgentsCollapsed = Workbench.IsBottomMinimized;
        }
    }

    private void OnTabClosed(object? sender, TabModel tab)
    {
        if (tab.Content is FileDocumentViewModel file)
        {
            file.PropertyChanged -= OnFileDocumentChanged;
            file.PinPreviewTabRequested -= OnFileDocumentPinRequested;
            DetachEditorNavigation(file);
            file.DisposeReview();
            _ = file.ReleaseDocumentAsync();
        }

        if (tab.Kind == TabKind.Session && tab.Content is SessionWorkspaceViewModel session)
        {
            session.TabTitleChanged -= OnSessionTabTitleChanged;
            session.TitleChanged -= OnSessionTitleChanged;
            openTabs.Remove(session.SessionId);

            if (!session.HasActiveTurn)
            {
                ReleaseClosedSession(session);
            }
        }

        if (tab.Kind == TabKind.SubAgent && tab.Content is SubAgentViewModel agent)
        {
            // Closing a child's own tab is the user ending that topic: it leaves the roster now instead of when its reuse
            // window closes, and its report moves to the finished menu. Core still holds the instance, so the scheduler may
            // hand it the next task of the same kind - that pulls it back out of the menu and re-docks the tab.
            // Remove() consumes the marker of a bookkeeping close; a read-only tab is already retired.
            var pruned = prunedSubAgentTabs.Remove(agent);
            if (!pruned && !agent.IsReadOnly && sessions.TryGetValue(agent.SessionId, out var owner))
            {
                owner.RetireSubAgent(agent);
            }
            else if (agent.IsReadOnly)
            {
                // A history tab that was opened from the finished menu is closed: its replayed transcript goes unless the
                // scheduler may still resume this child (a resumed run must continue the same transcript and round counter).
                if (sessions.TryGetValue(agent.SessionId, out var historyOwner))
                {
                    historyOwner.OnReadOnlySubAgentTabClosed(agent);
                }
                else
                {
                    agent.UnloadTranscript();
                }
            }
        }

        ScheduleLayoutSave();
    }

    private void OnLayoutChanged(object? sender, EventArgs e) => ScheduleLayoutSave();

    private void OnActiveTabChanged(object? sender, TabModel tab)
    {
        ScheduleLayoutSave();

        // The tree mirrors what is on screen: a sub-agent tab marks its row, anything else clears the mark.
        var subAgent = tab.Content as SubAgentViewModel;
        SetTreesActiveAgent(subAgent?.SessionId, subAgent?.AgentId);

        if (tab.Content is not SessionWorkspaceViewModel session)
        {
            return;
        }

        // The tab that is on screen has nothing unread: the mark it may carry goes now - an agent session's ended turn and a
        // receipt another session delivered to this one both raise the same one - and its tree row with it. The row is cleared
        // unconditionally, not by the flag: a tab closed before it was ever looked at took the flag with it, and the row the
        // direct write left behind would otherwise outlive the view that explains it.
        session.MarkSeen();
        SetSessionUnread(session.SessionId, unread: false);
        PersistUnread(session.SessionId, unread: false, "desktop");

        if (!ReferenceEquals(session, activeSession))
        {
            ActiveSession = session;
        }
    }

    // ---------------------------------------------------------------- panels and documents

    private void ApplyPanelContext()
    {
        var session = activeSession;
        if (session is null)
        {
            Changes.Attach(PanelContext.Empty);
            Files.Attach(PanelContext.Empty);
            Todos.Attach(null);
            Reviews.Attach(PanelContext.Empty);
            Specs.Attach(PanelContext.Empty);
            Artifacts.Attach(PanelContext.Empty);
            GitSync.Attach(PanelContext.Empty);
            // Same tail as the non-empty path: the finished menu, the sub-agent tabs and the tree's current row go together.
            SyncSubAgentRegion();
            ReapplyReviewOwners();
            return;
        }

        var projectRoot = session.Info.ProjectId is { } projectId && projectRoots.TryGetValue(projectId, out var root)
            ? root
            : null;

        var context = new PanelContext(session.SessionId, session.WorkDir, projectRoot)
        {
            GitWrites = true,
            GitCommits = true,
        };
        Changes.Attach(context);
        Files.Attach(context);
        Todos.Attach(session.SessionId);
        Reviews.Attach(context);
        Specs.Attach(context);
        Artifacts.Attach(context);
        GitSync.Attach(context);
        ReapplyReviewOwners();
        SyncSubAgentRegion();
    }

    /// <summary>
    /// The fixed changes tab's name carries the range the document lists: one tab shows different
    /// comparisons, so the tab is the only place outside the panel that says which one is in front.
    /// </summary>
    private void OnChangesPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(ChangesViewModel.ScopeLabel), StringComparison.Ordinal))
        {
            Workbench.ChangesTabTitle = Changes.TabTitle;
        }
    }

    /// <summary>
    /// The files panel's git row feeds the composer's strip: the branch in the title row and the ahead/behind markers. The
    /// CI marker went away with the Git panel — a pull request is a conversation topic now, not a status readout.
    /// </summary>
    private void OnGitSyncPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(GitSyncViewModel.BranchLabel):
                OnPropertyChanged(nameof(ActiveBranchText));
                OnPropertyChanged(nameof(HasActiveBranch));
                break;
            case nameof(GitSyncViewModel.AheadBehindText):
                Status.SetAheadBehind(GitSync.AheadBehindText);
                break;
        }
    }

    /// <summary>
    /// The description the 打开 PR dialog starts with: the plan summary plus
    /// the generated plan), rendered from this session's plan. Nothing is sent until the dialog is confirmed.
    /// </summary>
    private async Task<string?> DescribePullRequestAsync()
    {
        if (activeSession is not { } session)
        {
            return null;
        }

        try
        {
            // Three store reads: awaited, so the UI thread is free while they run.
            var todos = composition.Todos;
            var plan = await composition.Plans.GetPlanSummaryAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            var steps = await todos.ListAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            var groups = await composition.TodoGroups.ListGroupsAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);
            var body = Forge.Workspace.PrBodyRenderer.Render(plan, steps, groups);
            return body.Length > 0 ? body : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Ship.ZLogWarning($"could not render the plan for the pull request body: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// The row's own confirmations (a merge commit, deleting the remote branch) go through the same shell dialog as every other
    /// question, so nothing destructive happens without one modal.
    /// </summary>
    private Task<bool> ConfirmGitRowActionAsync(string title, string message) =>
        dialogs is null ? Task.FromResult(false) : dialogs.ConfirmAsync(title, message, ShellStrings.DialogOk, ShellStrings.DialogCancel);

    /// <summary>
    /// What the commit form starts with: the subject the step being worked on would commit under (its own commit subject, else
    /// its title). A loose queue item is not a step, and a failed read means no suggestion rather than an error.
    /// </summary>
    private async Task<string?> SuggestCommitMessageAsync(string sessionId)
    {
        try
        {
            var items = await composition.Todos.ListAsync(sessionId, CancellationToken.None).ConfigureAwait(true);
            var step = items.FirstOrDefault(static item => item.Status == TodoStatus.InProgress && item.GroupId is not null);
            return step is null ? null : step.CommitSubject ?? step.Title;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The dock's "打开 PR…": the dialog lives in the view, the row only gets the answer.</summary>
    private Task<Git.PullRequestDraft?> ComposePullRequestAsync(Git.PullRequestDraft draft) =>
        dialogs is null ? Task.FromResult<Git.PullRequestDraft?>(null) : dialogs.ComposePullRequestAsync(draft, CancellationToken.None);

    private void OpenFile(string path, bool newTab) => _ = OpenFileAsync(path, newTab, CancellationToken.None);

    /// <summary>
    /// Opens or reuses a file tab. The two overrides are independent on purpose: a caller that knows which workspace owns the
    /// file (a stored diagnostic, a definition target) can pass it without also claiming a review owner, and a caller that
    /// knows the review owner does not have to know the workspace.
    /// </summary>
    private async Task OpenFileAsync(
        string path, bool newTab, CancellationToken ct, string? workspaceOverride = null,
        Review.ReviewOwner? reviewOwnerOverride = null, bool hasReviewOwnerOverride = false,
        bool hasWorkspaceOverride = false)
    {
        var resolved = ResolveFilePath(path);
        if (resolved is null)
        {
            return;
        }

        var id = newTab ? WorkbenchIds.PinnedFileTab(resolved) : WorkbenchIds.PreviewTab;
        var workspace = hasWorkspaceOverride ? workspaceOverride : activeSession?.WorkDir;
        if (FindFileTab(resolved) is { Content: FileDocumentViewModel same } sameTab)
        {
            if (!same.IsDirty && !same.IsSaving)
            {
                await same.LoadAsync(resolved, ct).ConfigureAwait(true);
                sameTab.Title = same.TabTitle;
            }

            if (newTab && same.IsPreviewTab)
            {
                // "Open in new tab" on the file the preview tab shows pins that tab in place and brings its server up.
                same.IsPreviewTab = false;
                Workbench.RekeyTab(sameTab, WorkbenchIds.PinnedFileTab(resolved));
                same.StartEditorLsp();
            }

            WorkbenchLayout.ActivateTab(sameTab);
            return;
        }

        if (Workbench.FindTab(id) is { Content: FileDocumentViewModel open } tab)
        {
            if (open.IsDirty && !await ConfirmDiscardManyAsync(() => [open]).ConfigureAwait(true))
            {
                return;
            }

            open.Workspace = workspace;
            open.IsPreviewTab = !newTab;
            ConfigureReview(open, reviewOwnerOverride, hasReviewOwnerOverride);
            await open.LoadAsync(resolved, ct, discardEdits: true).ConfigureAwait(true);
            tab.Title = open.TabTitle;
            WorkbenchLayout.ActivateTab(tab);
            return;
        }

        var document = FileDocumentViewModel.Create(composition.Editor?.Grammars, composition.Editor?.Sessions);
        document.Workspace = workspace;
        document.IsPreviewTab = !newTab;
        document.FindOpenDocument = path => FindFileTab(path)?.Content as FileDocumentViewModel;
        document.PinPreviewTabRequested += OnFileDocumentPinRequested;
        ConfigureReview(document, reviewOwnerOverride, hasReviewOwnerOverride);
        var opened = false;
        try
        {
            await document.LoadAsync(resolved, ct).ConfigureAwait(true);
            if (Workbench.FindTab(id) is not null || FindFileTab(resolved) is not null)
            {
                return;
            }

            Workbench.OpenTab(Workbench.PreviewTabs, id, TabKind.FilePreview, document, document.TabTitle);
            document.PropertyChanged += OnFileDocumentChanged;
            AttachEditorNavigation(document);
            opened = true;
        }
        finally
        {
            if (!opened)
            {
                document.DisposeReview();
                await document.ReleaseDocumentAsync().ConfigureAwait(true);
            }
        }
    }

    private void ConfigureReview(FileDocumentViewModel document, Review.ReviewOwner? ownerOverride = null, bool hasOverride = false)
    {
        // The opener either pins an owner (a stored diagnostic, a definition target) or leaves the document to the tab on
        // screen: a preview has no owner of its own, so every tab switch re-resolves it (ApplyPanelContext).
        document.PinReviewOwner(hasOverride ? ownerOverride : null);
        document.ConfigureReview(CreateReviewServices(), hasOverride ? ownerOverride : ActiveReviewOwner());
    }

    /// <summary>
    /// The session a preview's review comments belong to: the one on screen, same as the review panel and the diff view, so
    /// an opinion written in A's preview is A's and is gone after switching to B (forge-app "Agent 会话的界面与接线").
    /// </summary>
    private Review.ReviewOwner? ActiveReviewOwner()
    {
        if (activeSession is not { WorkDir.Length: > 0 } session)
        {
            return null;
        }

        return new Review.ReviewOwner(session.WorkDir, session.SessionId);
    }

    /// <summary>
    /// Hands every open preview the owner of the tab on screen again. Without this, a document keeps the owner it was opened
    /// under, and a comment written in one agent session's preview would be filed - and shown - under another session.
    /// </summary>
    private void ReapplyReviewOwners()
    {
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is not FileDocumentViewModel document)
            {
                continue;
            }

            var owner = document.PinnedReviewOwner ?? ActiveReviewOwner();
            if (document.ReviewOwner != owner)
            {
                document.ConfigureReview(CreateReviewServices(), owner);
            }
        }
    }

    /// <summary>The review panel, the file previews and the changes view share one review store, delivery path and panel refresh.</summary>
    private Review.ReviewServices CreateReviewServices() =>
        reviewServices ??= new(
            reviews,
            (sessionId, text, withdrawn) => sessions.TryGetValue(sessionId, out var target) && target.TryQueueMessage(text, withdrawn),
            () => _ = RefreshReviewsAsync(),
            // The step a comment written over a file belongs to: the in-progress row of the session that owns the comment,
            // read from the plan store when the draft is created (null when nothing is in progress). It is the owner's plan,
            // not the active tab's, because the problem list opens files from other sessions.
            CurrentStepAsync)
        {
            // Unified review comment routing: active root / user-driven Agent session -> itself,
            // model-spawned child -> parent Agent session, archived/removed -> active root session.
            ResolveTargetSession = ResolveReviewTargetSessionAsync,
            Todos = composition.Todos,
        };

    /// <summary>
    /// The step a review comment belongs to: the session's own in-progress checklist row, read from the plan store rather than
    /// from a panel that may never have been attached. Null when that session has nothing in progress, which is the honest
    /// answer - a comment written after the step finished belongs to no step and cannot hold one back.
    /// </summary>
    private async Task<string?> CurrentStepAsync(string sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var items = await composition.Todos.ListAsync(sessionId, ct).ConfigureAwait(true);
        foreach (var item in items)
        {
            if (item.Status == TodoStatus.InProgress)
            {
                return item.Id;
            }
        }

        return null;
    }

    private async Task RefreshReviewsAsync()
    {
        try
        {
            await Reviews.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            AppLogs.Review.ZLogWarning($"panel refresh failed: {exception.Message}");
        }
    }

    private TabModel? FindFileTab(string resolved)
    {
        var full = Path.GetFullPath(resolved);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel file && string.Equals(file.Path, full, comparison))
            {
                return tab;
            }
        }

        return null;
    }

    private void OnFileDocumentChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FileDocumentViewModel.TabTitle) || sender is not FileDocumentViewModel file)
        {
            return;
        }

        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (ReferenceEquals(tab.Content, file))
            {
                tab.Title = file.TabTitle;
            }
        }
    }

    /// <summary>
    /// A preview file tab the user edited or asked a semantic question in becomes a pinned tab: the same view model, editor
    /// and language session stay, only the tab id changes, so a later click on another file no longer replaces the edited
    /// buffer (and the saved layout keeps it as a pinned file).
    /// </summary>
    private void OnFileDocumentPinRequested(object? sender, EventArgs e)
    {
        if (sender is not FileDocumentViewModel document || string.IsNullOrEmpty(document.Path))
        {
            return;
        }

        var id = WorkbenchIds.PinnedFileTab(Path.GetFullPath(document.Path));
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (ReferenceEquals(tab.Content, document))
            {
                Workbench.RekeyTab(tab, id);
                return;
            }
        }
    }

    private async Task<bool> ConfirmDiscardAsync(FileDocumentViewModel file, bool archive = false)
    {
        if (dialogs is null)
        {
            Status.SetWorkspaceProblem(InspectorStrings.FilesUnsavedText());
            return false;
        }

        var name = Path.GetFileName(file.Path);
        return await dialogs.ConfirmAsync(
archive ? InspectorStrings.FilesArchiveTitle : InspectorStrings.FilesDiscardTitle,
                archive ? InspectorStrings.FilesArchiveMessage(name) : InspectorStrings.FilesDiscardMessage(name),
archive ? InspectorStrings.FilesArchiveConfirm : InspectorStrings.FilesDiscardConfirm,
                ShellStrings.DialogCancel)
            .ConfigureAwait(true);
    }

    private async Task<bool> ConfirmDiscardManyAsync(Func<List<FileDocumentViewModel>> collect, bool archive = false)
    {
        for (var round = 0; round < 2; round++)
        {
            var snapshot = new List<(FileDocumentViewModel File, string Text)>();
            foreach (var file in collect())
            {
                if (file.IsSaving)
                {
                    Status.SetWorkspaceProblem(InspectorStrings.FilesBusyText());
                    return false;
                }

                if (file.IsDirty)
                {
                    snapshot.Add((file, file.EditText));
                }
            }

            if (snapshot.Count == 0)
            {
                return true;
            }

            foreach (var (file, _) in snapshot)
            {
                if (!await ConfirmDiscardAsync(file, archive).ConfigureAwait(true))
                {
                    return false;
                }
            }

            if (SnapshotStillCurrent(snapshot, collect()))
            {
                return true;
            }
        }

        Status.SetWorkspaceProblem(InspectorStrings.FilesUnsavedText());
        return false;
    }

    private static bool SnapshotStillCurrent(List<(FileDocumentViewModel File, string Text)> snapshot, List<FileDocumentViewModel> now)
    {
        foreach (var file in now)
        {
            if (!file.IsDirty)
            {
                continue;
            }

            var found = false;
            foreach (var (known, text) in snapshot)
            {
                if (ReferenceEquals(known, file))
                {
                    found = string.Equals(text, file.EditText, StringComparison.Ordinal);
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    private List<FileDocumentViewModel> DirtyFiles(string? underRoot)
    {
        var result = new List<FileDocumentViewModel>();
        string? prefix = null;
        if (!string.IsNullOrEmpty(underRoot))
        {
            prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(underRoot)) + Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var tab in Workbench.PreviewTabs.Tabs)
        {
            if (tab.Content is FileDocumentViewModel { IsDirty: true } file
                && (prefix is null || file.Path.StartsWith(prefix, comparison)))
            {
                result.Add(file);
            }
        }

        return result;
    }

    private async Task<bool> ConfirmCloseTabAsync(TabModel tab)
    {
        // The one unconditional refusal: a live sub-agent's tab is the window onto a run, so no user gesture closes it
        // (the strip hides its close box; this stands in for the middle click and whatever else reaches the guard).
        if (TabModel.BlocksUserClose(tab))
        {
            return false;
        }

        return tab.Content is not FileDocumentViewModel { IsDirty: true } file
            || await ConfirmDiscardManyAsync(() => [file]).ConfigureAwait(true);
    }

    private Task<bool> ConfirmArchiveAsync(string sessionId)
    {
        if (!sessions.TryGetValue(sessionId, out var session) || string.IsNullOrEmpty(session.WorkDir))
        {
            return Task.FromResult(true);
        }

        var root = session.WorkDir;
        return ConfirmDiscardManyAsync(() => DirtyFiles(root), archive: true);
    }
    public bool HasUnsavedFiles
    {
        get
        {
            foreach (var tab in Workbench.PreviewTabs.Tabs)
            {
                if (tab.Content is FileDocumentViewModel { IsDirty: true })
                {
                    return true;
                }
            }

            return false;
        }
    }

    public Task<bool> ConfirmCloseWindowAsync() => ConfirmDiscardManyAsync(() => DirtyFiles(null));

    /// <summary>
    /// File-panel rows carry workspace-relative paths, while spec-tree rows and restored snapshots are already absolute.
    /// A relative path is resolved against the active session's working directory so the document never depends on the
    /// process working directory. Without an active session there is nothing to resolve against: the open is skipped with
    /// a status-bar hint instead of throwing.
    /// </summary>
    private string? ResolveFilePath(string path)
    {
        if (Path.IsPathFullyQualified(path))
        {
            return path;
        }

        if (activeSession is null || activeSession.WorkDir.Length == 0)
        {
            Status.SetWorkspaceProblem(ShellStrings.ShellNoOpenSessionText());
            return null;
        }

        return Path.GetFullPath(Path.Combine(activeSession.WorkDir, path));
    }

    private void ShowChangesAsync(string? path) => _ = ShowChangesCoreAsync(path);

    /// <summary>Opens the fixed changes tab of the preview group and optionally jumps to one file's diff.</summary>
    private async Task ShowChangesCoreAsync(string? path)
    {
        if (!await EnsureRequiredEnvironmentAsync(CancellationToken.None).ConfigureAwait(true))
        {
            return;
        }

        ShowChangesTab(activate: true);
        if (path is null)
        {
            await Changes.LoadAsync(CancellationToken.None).ConfigureAwait(true);
            return;
        }

        await Changes.ShowFileAsync(path, CancellationToken.None).ConfigureAwait(true);
    }

    private void ShowChangesTab(bool activate)
    {
        Workbench.OpenTab(
            Workbench.PreviewTabs,
            WorkbenchIds.ChangesTab,
            TabKind.Changes,
            Changes,
            Changes.TabTitle,
            activate: activate,
            closable: false);
    }

    // ---------------------------------------------------------------- commands

    /// <summary>
    /// The add-project button: an existing folder, a clone or a new repository. The flow itself lives in
    /// <c>MainWindowViewModel.Projects.cs</c> (wave W9), next to the creation dialog and the registration every branch shares;
    /// this method only keeps the name the command and the panel button were wired to.
    /// </summary>
    private Task AddProjectAsync(CancellationToken ct) => AddProjectFlowAsync(ct);

    /// <summary>
    /// Creates the root session a tree row asked for and opens it - the click (or the new-workspace dialog's switch) is the
    /// confirmation, so nothing asks a second time. The occupied cases still need the shell: a branch that gained a session in
    /// the meantime goes through the handover dialog, a workspace occupied by another session through the occupied notice.
    /// </summary>
    private async Task<bool> CreateRootSessionAsync(Func<CancellationToken, Task<SessionInfo>> factory)
    {
        try
        {
            var session = await factory(CancellationToken.None).ConfigureAwait(true);
            await OpenSessionAsync(session, CancellationToken.None).ConfigureAwait(true);
            return true;
        }
        catch (Exception exception) when (exception is GitException or InvalidOperationException or IOException or ArgumentException)
        {
            Status.SetWorkspaceProblem(LocText.Literal(exception.Message));
            return false;
        }
    }
    private async Task<string?> PromptTextAsync(string title, string initial) =>
        dialogs is null ? null : await dialogs.PromptTextAsync(title, initial).ConfigureAwait(true);

    /// <summary>Opens the new-branch dialog; a shell without dialogs (a headless host) creates nothing.</summary>
    private async Task<NewBranchChoice?> PickNewBranchAsync(NewBranchRequest request, CancellationToken ct) =>
        dialogs is null ? null : await dialogs.PickNewBranchAsync(request, ct).ConfigureAwait(true);

    /// <summary>
    /// Opens the settings page on one section: the click target of the app's "open settings" links. The window is created on
    /// demand and reused; selecting the section before showing it means the window opens on the right page.
    /// </summary>
    private void OpenSettingsSection(string sectionId)
    {
        Settings.SelectSection(sectionId);
        var window = ShowSettingsWindow();
        window.Activate();
    }

    /// <summary>
    /// The composer's Chat History hands one message over as a new instruction: the prompts section opens with a fresh
    /// command editor already holding the text. A composition without that section (a headless host) only gets the window.
    /// </summary>
    private void OpenPromptFromMessage(string message)
    {
        if (Settings.Sections.Items.FirstOrDefault(
                section => string.Equals(section.Id, Forge.App.Preferences.SettingsSectionIds.Prompts, StringComparison.Ordinal))?.ViewModel
            is Forge.App.Settings.Prompts.PromptsSettingsViewModel prompts)
        {
            prompts.NewFromText(message);
        }

        OpenSettingsSection(Forge.App.Preferences.SettingsSectionIds.Prompts);
    }

    /// <summary>The gear button: closes the window when it is open, otherwise opens (or re-focuses) it.</summary>
    private void ToggleSettings()
    {
        if (settingsWindow is { } open && open.IsVisible)
        {
            open.Close();
            return;
        }

        ShowSettingsWindow();
    }

    /// <summary>
    /// Creates the settings window unless it already exists, then shows it. Both entry points go through here so there is
    /// only ever one, and closing it flips <see cref="SettingsViewModel.IsOpen"/> back in one place.
    /// </summary>
    private SettingsWindow ShowSettingsWindow()
    {
        if (settingsWindow is { } existing)
        {
            if (!existing.IsVisible)
            {
                if (SettingsOwner?.Invoke() is { } existingOwner)
                {
                    existing.Show(existingOwner);
                }
                else
                {
                    existing.Show();
                }
            }

            return existing;
        }

        var window = new SettingsWindow(Settings);
        settingsWindow = window;
        window.Closed += OnSettingsWindowClosed;
        var owner = SettingsOwner?.Invoke();
        if (owner is not null)
        {
            window.Show(owner);
        }
        else
        {
            window.Show();
        }

        return window;
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (settingsWindow is { } window)
        {
            window.Closed -= OnSettingsWindowClosed;
        }

        settingsWindow = null;
        Settings.IsOpen = false;
    }

    private static Task RevealAsync(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            else if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "/select,\"" + path + "\"", UseShellExecute = true });
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ForgeLog.Report("shell.open", exception);
        }

        return Task.CompletedTask;
    }

    private void OnCommandFailed(Exception exception) => Status.SetWorkspaceProblem(LocText.Literal(exception.Message));

    private void OnClockTick(object? sender, EventArgs e)
    {
        foreach (var session in sessions.Values)
        {
            session.Tick();
        }

        foreach (var session in sessions.Values)
        {
            var running = session.IsRunning;
            if (!lastTreeRunning.TryGetValue(session.SessionId, out var prev) || prev != running)
            {
                SetTreeRunning(session.SessionId, running);
            }
        }

        TickAutomationBanners();

        // A long turn can raise the heap before any quiet moment arrives (turn end, window deactivation); checking the
        // pressure every five seconds lets rebuildable caches and inactive read-only histories go while it runs.
        if (++memoryCheckTick % 5 == 0)
        {
            var level = MemoryGovernor.LevelFor(GC.GetGCMemoryInfo().TotalCommittedBytes);
            MemoryGovernor.ReclaimRebuildableCaches(level);
            if (level != MemoryPressureLevel.Normal)
            {
                RelieveMemoryPressure(level);
            }
        }
    }

    private void OnPluginSurfaceChanged() => Dispatcher.UIThread.Post(RefreshInventory);

    /// <summary>
    /// Only the texts this view model computes have to be re-raised: the workbench titles belong to
    /// <see cref="WorkbenchLayout"/>, the status bar to <see cref="StatusBarViewModel"/> and the settings page to
    /// <see cref="SettingsViewModel"/>, each of which listens on its own.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(ActiveSessionTitle));
        OnPropertyChanged(nameof(ProviderNotice));
        RefreshOpenChangesTool();
        RefreshProjectTools();

        // The bottom group's "new terminal" tool carries its tooltip as a plain string too; rebuild it and re-sync the row.
        newTerminalButton = CreateNewTerminalButton();
        SyncFinishedMenu(activeSession);
        SyncBackgroundJobsTab();
        OnPropertyChanged(nameof(TerminalButtonText));
    }

    /// <summary>
    /// The open-changes header tool carries its tooltip as a plain string on the model, so a language switch replaces
    /// that one item in place; the collection is a view model the panel binds to, not a control built here.
    /// </summary>
    private void RefreshOpenChangesTool()
    {
        if (openChangesTool is not { } existing)
        {
            return;
        }

        var tools = Workbench.InspectorFiles.HeaderTools;
        var index = tools.IndexOf(existing);
        if (index < 0)
        {
            return;
        }

        openChangesTool = new PanelToolButton(
            OpenChangesToolId,
            ShellStrings.ShellOpenChangesTooltip,
            "IconChangesDocument",
            ShowChangesCommand);
        tools[index] = openChangesTool;
    }

    private void RefreshInventory()
    {
        if (composition.PluginTools is not { } pluginTools)
        {
            return;
        }

        _ = Task.Run(
            async () =>
            {
                var inventory = await pluginTools.ReadInventoryAsync(CancellationToken.None).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    Status.SetInventory(inventory);
                    composition.Inventory = inventory;
                });
            });
    }

    private void ReloadSettings()
    {
        var provider = composition.ReloadProvider();
        OnPropertyChanged(nameof(ProviderNotice));
        OnPropertyChanged(nameof(ShowProviderNotice));
        Status.ApplyProvider(provider);
        Settings.Rebuild();
        _ = Status.RefreshApprovalsAsync();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        closing = true;
        CloseSetupPrompt();
        if (settingsWindow is { } window)
        {
            window.Closed -= OnSettingsWindowClosed;
            window.Close();
            settingsWindow = null;
        }

        clock.Stop();
        layoutSaveTimer.Stop();

        // Terminals are ended before the final layout capture, so no terminal tab can end up in a snapshot, and before the
        // composition root tears the worker runtime down.
        ShutdownTerminals();
        SaveLayoutOnShutdown();

        disposed = true;
        DisposePlan();

        if (composition.PluginTools is { } pluginTools)
        {
            pluginTools.Changed -= OnPluginSurfaceChanged;
        }

        if (composition.Approvals is { } approvals)
        {
            approvals.Changed -= OnPluginSurfaceChanged;
        }

        // The overlay reads every open session's live work; it goes before the sessions it reads do.
        CloseInspector();

        DetachAutomations();
        foreach (var session in sessions.Values)
        {
            UnhookAutomations(session);
            session.BackgroundJobsChanged -= OnSessionBackgroundJobsChanged;
            session.ProviderConfigurationRequested -= OnProviderPromptRequested;
            turnDone.Detach(session);
            session.Dispose();
        }

        deferredReleases.ClearAll();
        turnDone.ClearAll();

        // An archived session leaves the tree together with its tab.
        openTabs.Clear();

        if (watchedFinishedMenu is not null)
        {
            watchedFinishedMenu.Items.CollectionChanged -= OnFinishedItemsChanged;
            watchedFinishedMenu = null;
        }

        watchedMenuSession = null;

        // Every runtime is released before the composition root tears its stores down.
        composition.Runtimes.Dispose();

        Workbench.TabClosed -= OnTabClosed;
        Workbench.ContentCloseGuard = null;
        Workbench.ActiveTabChanged -= OnActiveTabChanged;
        Workbench.LayoutChanged -= OnLayoutChanged;
        Workbench.PropertyChanged -= OnWorkbenchPropertyChanged;
        GitSync.PropertyChanged -= OnGitSyncPropertyChanged;
        GitSync.Dispose();

        // The long-lived owners subscribe to the string table themselves; they drop it with the window.
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        PropertyChanged -= OnPaletteActiveSessionChanged;
        paletteViewModel.PropertyChanged -= OnPaletteOpenChanged;
        paletteViewModel.Dispose();
        Status.Dispose();
        Settings.Dispose();
        Projects.Dispose();
        GeneralChats.Dispose();
        Files.Dispose();
        Artifacts.Dispose();
        Changes.Dispose();
        Todos.Dispose();
        Reviews.Dispose();
        Specs.Dispose();
        DisposeSpeech();
        ClosePlan();
        PropertyChanged -= OnPlanActiveSessionChanged;
        Problems.Dispose();
        problemsDiagnostics?.Dispose();
        Workbench.Dispose();

        // The final layout capture and the disposals above can still raise a layout change, which restarts the save
        // timer. Stop() only disables a DispatcherTimer: the Dispatcher drops it from its list on its next pass, so a
        // dispatcher that is not pumped any more (a closed headless session) would keep the entry, its Tick handler,
        // this view model and through the dialogs owner the whole window alive. Unhooking Tick ends that reference.
        clock.Stop();
        layoutSaveTimer.Stop();
        clock.Tick -= OnClockTick;
        layoutSaveTimer.Tick -= OnLayoutSaveTick;
    }

    /// <summary>
    /// Ends every terminal with a bounded wait. The terminal host is disposed right after this, so the wait is only about
    /// letting the graceful stop finish; a host that does not answer cannot hold the window open.
    /// </summary>
    private void ShutdownTerminals()
    {
        if (questionQueue is { } queue)
        {
            queue.Questions.CollectionChanged -= OnQuestionsChanged;
        }

        try
        {
            if (!terminals.DisposeAsync().AsTask().Wait(TerminalShutdownBudget))
            {
                AppLogs.Terminal.ZLogWarning($"shutdown timed out");
            }
        }
        catch (AggregateException exception)
        {
            AppLogs.Terminal.ZLogError(exception, $"shutdown failed");
        }
    }

    /// <summary>
    /// Told by the window before it closes: from here on a floating window keeps its place in the layout snapshot, so the
    /// final capture still sees the tab that was floating rather than one the layout already docked back.
    /// </summary>
    public void PrepareForShutdown() => Workbench.IsShuttingDown = true;

    /// <summary>Number of tabs currently open; used by the status bar.</summary>
    public int OpenTabCount => openTabs.Count;

    public string LayoutSummary =>
        (activeSession is null ? ShellStrings.ShellNoOpenSession : activeSession.WorkDir) + " · " +
        openTabs.Count.ToString(CultureInfo.InvariantCulture) + " tabs";

    public IReadOnlyCollection<string> OpenTabIds => openTabs;
}
