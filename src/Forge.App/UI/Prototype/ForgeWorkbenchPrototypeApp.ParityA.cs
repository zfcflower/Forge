using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp : IForgeSettingsWindowHost, IForgeSettingsShellHost, IForgeSettingsRuntimeHost, IForgeSettingsSessionHost, IForgeFloatingPanelHost, IForgeFloatingBottomTabHost
{
    private sealed class RegularChatEntry
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required string TimeText { get; init; }
        public SessionInfo? LiveSession { get; init; }
        public bool IsRunning { get; set; }
        public bool HasUnread { get; set; }
        public bool IsArchived { get; set; }
    }

    private enum GitDockMode
    {
        Idle = 0,
        Composing = 1,
        ConfirmingDiscard = 2,
    }

    private enum GitPrimaryKind
    {
        None = 0,
        Commit = 1,
        Push = 2,
        OpenPullRequest = 3,
    }

    private enum GitRunningVerb
    {
        None = 0,
        Fetch = 1,
        Pull = 2,
        Push = 3,
        Commit = 4,
        Other = 5,
    }

    private sealed class SubAgentTreeEntry
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required bool IsCompleted { get; init; }
        public bool IsRunning { get; init; }
        public bool IsFailed { get; init; }
        public int SessionIndex { get; init; } = -1;
    }

    private enum PanelContextTarget
    {
        None = 0,
        ProjectGroup = 1,
        ProjectSession = 2,
        RegularChat = 3,
        FileTreeNode = 4,
        WorktreeBranch = 5,
        HistorySession = 6,
        ChangedTreeNode = 7,
        ArtifactItem = 8,
    }

    private static readonly ElementId SplitterLeftSplitId = "workbench_splitter_left_split";
    private static readonly ElementId SplitterRightSplitId = "workbench_splitter_right_split";
    private static readonly ElementId TodoInlineInputId = "right_todo_inline_input";
    private static readonly ElementId GitCommitInputId = "right_git_commit_input";
    private static readonly ElementId CommandPaletteInputId = "titlebar_command_palette_input";

    // Item 1: TitleBar real logo & status state
    private bool _isDisposing;
    private ImageSource? _logoLightImage;
    private ImageSource? _logoDarkImage;
    private string _verificationPolicy = "Hybrid";
    private int _automationTaskCount;
    private bool _isCommandPaletteOpen;
    private readonly TextEditor _commandPaletteEditor = new() { Multiline = false };

    // Item 8: Independent native Settings window (1:1 prototype)
    private AppWindow? _settingsWindow;
    private ForgeSettingsWindowApp? _settingsWindowApp;

    // Item 2: Left Sidebar (Projects tree + Regular Chats only, 1px horizontal splitter)
    private readonly PointerDrag _splitterLeftSplitDrag = new();
    private readonly Dictionary<string, List<SubAgentTreeEntry>> _sessionSubAgents = new(StringComparer.Ordinal);
    private readonly List<RegularChatEntry> _regularChats = [];
    private int _selectedRegularChatIndex = -1;

    internal void FloatPanelForTest(ForgeDockPanelKind kind) => FloatPanel((int)kind);


    private void UpdateSessionTabTitle(string sessionId, string title)
    {
        var index = FindSessionTabIndex(sessionId);
        if (index >= 0)
        {
            _tabs[index].Title = title;
        }
    }

    private void UpdatePrimaryTabTitle(string title)
    {
        var sessionId = _activeLiveSession?.Id;
        if (!string.IsNullOrEmpty(sessionId))
        {
            UpdateSessionTabTitle(sessionId, title);
            return;
        }

        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count &&
            _tabs[_activeTabIndex].Kind == WorkbenchTabKind.Conversation)
        {
            _tabs[_activeTabIndex].Title = title;
        }
    }

    // Item 3: Right Sidebar (Top: 文件 | 产物, Bottom: TODO | 评审 | 规格树, 1px horizontal splitter)
    private bool _rightPinned = true;
    private bool _rightTopMinimized;
    private bool _rightBottomMinimized;
    private int _rightTopTabIndex; // 0 = 文件, 1 = 产物
    private int _rightFilesSubTabIndex; // 0 = 全部, 1 = 已改动
    private int _rightArtifactsSubTabIndex; // 0 = 本次会话, 1 = 所有会话
    private int _rightBottomTabIndex; // 0 = TODO, 1 = 评审, 2 = 规格树
    private int _rightTopContextTabPage = -1;
    private int _rightBottomContextTabPage = -1;
    private float _rightTopPaneHeight = 410f;
    private float _dragStartRightTopHeight;
    private readonly PointerDrag _splitterRightSplitDrag = new();
    private readonly TextEditor _todoInlineEditor = new() { Multiline = false };
    private readonly List<ForgeChromeTabSpec<Command>> _rightTopTabSpecBuffer = new(2);
    private readonly List<ForgeChromeTabSpec<Command>> _rightBottomTabSpecBuffer = new(3);
    private readonly List<int> _rightTopTabOrder = [0, 1];
    private readonly List<int> _rightBottomTabOrder = [0, 1, 2];
    private readonly List<int> _rightTopOverflowTabIndices = [];
    private bool _rightTopOverflowOpen;
    private long _rightTopOverflowSignature = -1;
    private readonly List<int> _rightBottomOverflowTabIndices = [];
    private bool _rightBottomOverflowOpen;
    private long _rightBottomOverflowSignature = -1;
    private readonly List<ForgeFileTreeItem> _artifactThisSessionRoots = [];
    private readonly List<ForgeFileTreeItem> _artifactAllSessionsRoots = [];
    private readonly List<ForgeFileTreeItem> _flattenedArtifactTree = [];
    private readonly List<ForgeArtifactFileEntry> _lastLoadedArtifacts = [];
    private bool _artifactTreeDirty = true;
    private bool _hideUnnamedArtifacts;
    private string? _selectedArtifactTreePath;
    private int _artifactsThisSessionCount;
    private int _artifactsAllSessionsCount;
    private long _artifactLoadGeneration;
    private readonly List<ForgeArtifactFileEntry> _artifactThisSessionBuffer = [];
    private readonly List<ForgeArtifactFileEntry> _artifactAllSessionsBuffer = [];
    private readonly HashSet<string> _artifactSeenFullPathsBuffer = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> _artifactNamedPathsBuffer = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Ws, string Rel), ForgeFileTreeItem> _artifactDirMapBuffer = [];
    private string? _fileClipboardPath;

    // Git Dock split button & caret menu state
    private GitDockMode _gitDockMode = GitDockMode.Idle;
    private bool _gitDockMenuOpen;
    private GitDockMode _gitDockMenuFrozenMode = GitDockMode.Idle;
    private bool _gitDockRunning;
    private GitRunningVerb _gitRunningVerb;
    private string _gitDockRunningLabel = string.Empty;
    private readonly List<ChangedFileEntry> _gitDiscardFrozenEntries = [];
    private readonly List<ChangedFileEntry> _gitCommitFrozenEntries = [];
    private readonly TextEditor _gitCommitMessageEditor = new() { Multiline = true };
    private bool _gitDeleteRemoteConfirmOpen;
    private string _gitDeleteRemoteConfirmTitle = string.Empty;
    private string _gitDeleteRemoteConfirmMessage = string.Empty;
    private string _gitDeleteRemoteConfirmRemote = string.Empty;
    private string _gitDeleteRemoteConfirmBranch = string.Empty;
    private bool _gitMergeCommitConfirmOpen;
    private string _gitMergeCommitConfirmTitle = string.Empty;
    private string _gitMergeCommitConfirmMessage = string.Empty;
    private string _gitMergeConfirmWorkspace = string.Empty;
    private string _gitMergeConfirmTarget = string.Empty;
    private bool _gitSharedPushConfirmOpen;
    private string _gitSharedPushConfirmTitle = string.Empty;
    private string _gitSharedPushConfirmMessage = string.Empty;

    // Cached dynamic labels to eliminate per-frame string allocations in Render().
    private int _gitConfirmDiscardCachedCount = -1;
    private string _gitConfirmDiscardLabelCache = "确认丢弃 0 个";
    private string _gitDiscardBodyCache = string.Empty;
    private int _gitPushCachedCount = -1;
    private string _gitPushLabelCache = "推送 0 个提交";
    private int _gitCommitSelectedCacheCount = -1;
    private string _gitCommitSelectedCache = string.Empty;
    private int _gitCommitSelectedEllipsisCacheCount = -1;
    private string _gitCommitSelectedEllipsisCache = string.Empty;
    private int _gitIdleReadoutCacheKey = int.MinValue;
    private string _gitIdleReadoutCache = string.Empty;

    // Context menu state for Left & Right panel trees
    private PanelContextTarget _panelContextTarget = PanelContextTarget.None;
    private int _panelContextIndex = -1;

    // Item 4: Panel Windowing (Minimize/Restore & Float to New Window)
    private bool _bottomDockMinimized = true;
    private readonly Dictionary<ForgeFloatingItem, AppWindow> _floatingItemWindows = new();
    private readonly Dictionary<ForgeFloatingItem, ForgeFloatingPanelWindowApp> _floatingItemApps = new();
    private readonly bool[] _floatedRightTopPages = new bool[2];
    private readonly bool[] _floatedRightBottomPages = new bool[3];

    private void InitializeParityA()
    {
        _automationTaskCount = 0;
        _logoLightImage = LoadLogo("forge.png");
        _logoDarkImage = LoadLogo("forge-dark.png");
    }

    private ImageSource? CurrentLogoImage => _isDark
        ? _logoDarkImage ?? _logoLightImage
        : _logoLightImage ?? _logoDarkImage;

    private static ImageSource? LoadLogo(string fileName)
    {
        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(logoPath))
        {
            return null;
        }

        try
        {
            return ImageSource.Load(logoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private void DisposeParityA()
    {
        _isDisposing = true;
        DisposeFloatingBottomTabWindow();
        DisposeCodeLsp();
        DisposeParityWidgets();
        DisposeArtifactWatchers();
        DisposeWorkspaceWatcher();
        if (_backend is not null)
        {
            _backend.TodoChanged -= OnBackendTodoChanged;
            _backend.ReviewsChanged -= OnBackendReviewChanged;
            _backend.PlanReviewPendingChanged -= OnBackendPlanReviewPendingChanged;
            _backend.ReviewCompleted -= OnBackendReviewCompleted;
            _backend.SessionTitled -= OnBackendSessionTitled;
            _backend.SessionLiveWorkSettled -= OnBackendSessionLiveWorkSettled;
            _backend.SessionLiveWorkChanged -= OnBackendSessionLiveWorkChanged;
            _backend.SessionsArchived -= OnBackendSessionsArchived;
            _backend.ResourceStateChanged -= OnBackendResourceStateChanged;
            _backend.ModelCatalogRefreshed -= OnBackendModelCatalogRefreshed;
            _backend.AutomationTurnRunner = null;
            _backend.AutomationSessionVisibility = null;
            DisposeAutomationUi();
        }

        _logoLightImage?.Dispose();
        _logoLightImage = null;
        _logoDarkImage?.Dispose();
        _logoDarkImage = null;

        var settingsWin = _settingsWindow;
        _settingsWindow = null;
        _settingsWindowApp = null;
        try
        {
            settingsWin?.Close();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "closing the settings window during workbench disposal failed: " + ex.Message, ex);
        }

        CloseAllFloatingItemWindows();
    }

    private void SyncChildWindowThemes()
    {
        _settingsWindowApp?.SyncThemeFromHost(_isDark);
        foreach (var app in _floatingItemApps.Values)
        {
            app.SyncTheme(_isDark);
        }

        foreach (var app in _floatingBottomTabApps.Values)
        {
            app.SyncTheme(_isDark);
        }
    }

    // ─── IForgeSettingsWindowHost ─────────────────────────────────────────
    bool IForgeSettingsWindowHost.IsDarkTheme => _isDark;
    string IForgeSettingsWindowHost.SettingsFilePath => _backend?.Paths.SettingsPath ?? string.Empty;
    string IForgeSettingsWindowHost.DataDirectory => _backend is not null ? (Path.GetDirectoryName(_backend.Paths.SettingsPath) ?? string.Empty) : string.Empty;
    string IForgeSettingsWindowHost.WorkspaceDirectory => _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? @"D:\FORGE\forge";
    string IForgeSettingsWindowHost.VerificationPolicy => _verificationPolicy;
    IReadOnlyList<ForgeEditableProvider> IForgeSettingsWindowHost.EditableProviders => _editableProviders;

    ForgeAppRuntime? IForgeSettingsRuntimeHost.Runtime => _backend?.Runtime;

    void IForgeSettingsWindowHost.OnSettingsThemeChanged(int themeMode)
    {
        ApplyThemeModeFromSettings(themeMode);
    }

    void IForgeSettingsWindowHost.OnSettingsVerificationPolicyChanged(string policy)
    {
        _verificationPolicy = policy;
        _statusMessage = "已更新验证策略：" + policy;
        Invalidate();
    }

    void IForgeSettingsWindowHost.OnSettingsPreferencesChanged(ForgePreferencesSnapshot preferences)
    {
        // The editor's right-click menu is the only writer of these nine switches, and the settings window keeps the
        // copy it loaded when it opened: applying its push would revert whatever the editor toggled since.
        ApplyWorkbenchUiPreferences(preferences with
        {
            EditorAutoFolding = _editorAutoFolding,
            EditorShowInlayHints = _editorShowInlayHints,
            EditorShowSpaces = _editorShowSpaces,
            EditorShowTabs = _editorShowTabs,
            EditorShowEndOfLine = _editorShowEndOfLine,
            EditorShowControlCharacters = _editorShowControlCharacters,
            EditorHighlightCurrentLine = _editorHighlightCurrentLine,
            EditorScrollBelowDocument = _editorScrollBelowDocument,
            EditorHyperlinks = _editorHyperlinks,
        });
        ApplyTerminalPreferences(preferences);
    }

    void IForgeSettingsWindowHost.OnSettingsWindowClosed()
    {
        _settingsWindow = null;
        _settingsWindowApp = null;
        if (!_isDisposing)
        {
            RefreshTerminalPreferencesFromSettings();
            RefreshGitTooltipPreferences();
            RefreshGitTextCaches();
            // Closing the non-modal settings window leaves Windows minimizing the main window instead of activating
            // it (CushtyUI only raises the parent when a modal child closes), so the workbench takes the keyboard back.
            Window.Raise();
            Invalidate();
        }
    }

    void IForgeSettingsWindowHost.OnSettingsRefreshRequested() => ApplySettingsRefreshRequested();

    private void ApplySettingsRefreshRequested()
    {
        ReloadLiveProviders();
        RefreshEditableProviders();
        ReloadComposerPinnedModelsFromSettings();
        _backend?.ReloadCompactionPolicySettings();
        RefreshComposerCompactionBuffer();
        RefreshComposerContextWindow();
        RefreshTerminalPreferencesFromSettings();
        RefreshGitTooltipPreferences();
        RefreshGitTextCaches();
        Invalidate();
    }

    bool IForgeSettingsShellHost.OpenInEditor(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        {
            return false;
        }

        var root = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory;
        var relative = Path.GetFileName(fullPath);
        if (!string.IsNullOrWhiteSpace(root))
        {
            try
            {
                var candidate = Path.GetRelativePath(root, fullPath);
                if (!string.IsNullOrWhiteSpace(candidate) && !candidate.StartsWith("..", StringComparison.Ordinal))
                {
                    relative = candidate;
                }
            }
            catch (ArgumentException)
            {
                relative = Path.GetFileName(fullPath);
            }
        }

        OpenCodeFileTab(fullPath, relative, workspaceRootOverride: root);
        _statusMessage = "已打开技能文件：" + relative;
        return true;
    }

    bool IForgeSettingsShellHost.RunInTerminal(
        IReadOnlyList<string> program,
        IReadOnlyDictionary<string, string>? environment,
        Action? onExited) =>
        RunTerminalProgram(program, environment, onExited);

    bool IForgeSettingsSessionHost.OpenSession(string sessionId) => OpenLiveSidebarSessionById(sessionId);

    private bool OpenLiveSidebarSessionById(string sessionId)
    {
        for (var i = 0; i < _regularChats.Count; i++)
        {
            if (string.Equals(_regularChats[i].Id, sessionId, StringComparison.Ordinal) &&
                _regularChats[i].LiveSession is { } regular)
            {
                OpenLiveSidebarSession(regular);
                return true;
            }
        }

        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                OpenLiveSidebarSession(_liveSessions[i]);
                return true;
            }
        }

        return false;
    }

    [Command]
    private void OpenSettingsWindow(int sectionIndex)
    {
        var sectionKey = sectionIndex switch
        {
            1 => "verification",
            2 => "automations",
            3 => "provider",
            _ => "appearance",
        };
        OpenOrFocusSettingsWindow(sectionKey);
    }

    private void OpenOrFocusSettingsWindow(string sectionKey)
    {
        _composerPopup = ForgeComposerPopupKind.None;
        _isCommandPaletteOpen = false;
        RefreshEditableProviders();

        if (_settingsWindow is { IsOpen: true } existing && _settingsWindowApp is not null)
        {
            _settingsWindowApp.NavigateToSection(sectionKey);
            existing.Raise();
            _statusMessage = "已切换到设置窗口：" + sectionKey;
            return;
        }

        var settingsApp = new ForgeSettingsWindowApp(this, sectionKey);
        try
        {
            var win = OpenWindow(settingsApp, new WindowOptions
            {
                Title = Loc.Instance["settings.title"],
                Width = 1040,
                Height = 760,
                MinWidth = 720,
                MinHeight = 480,
                Frame = WindowFrame.Custom,
            });
            _settingsWindowApp = settingsApp;
            _settingsWindow = win;
            _statusMessage = "已打开独立设置窗口（1:1 原型）";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            settingsApp.Dispose();
            Forge.Logging.ForgeLog.Warn("settings", "opening the settings window failed: " + ex.Message, ex);
            _statusMessage = ex.Message;
        }
    }

    [Command]
    private void ToggleCommandPalette()
    {
        if (_isCommandPaletteOpen)
        {
            _isCommandPaletteOpen = false;
            return;
        }

        OpenPaletteWithSource(PaletteSourceKind.Files);
    }

    [Command]
    private void CloseCommandPalette()
    {
        _isCommandPaletteOpen = false;
        CancelPaletteAsyncWork();
    }

    [Command]
    private void FocusOrToggleTerminal() => OpenNewTerminalTab();


















    [Command]
    private void ToggleRightPin()
    {
        _rightPinned = !_rightPinned;
        _rightDrawerPanel = -1;
        _statusMessage = _rightPinned ? "已固定右侧面板" : "右侧面板已切换为自动隐藏停靠条";
    }


    [Command]
    private void ExpandRightPanel(int section)
    {
        _rightPinned = true;
        _rightDrawerPanel = -1;
        if (section == 0)
        {
            _rightTopMinimized = false;
        }
        else
        {
            _rightBottomMinimized = false;
        }

        _statusMessage = section == 0 ? "已固定并展开文件与产物面板" : "已固定并展开 TODO / 评审 / 规格树面板";
    }

    [Command]
    private void ToggleRightTopMinimize() => _rightTopMinimized = !_rightTopMinimized;

    [Command]
    private void ToggleRightBottomMinimize() => _rightBottomMinimized = !_rightBottomMinimized;

    [Command]
    private void ToggleBottomDockMinimize() => ToggleBottomGroupMinimize();

    [Command]
    private void FloatPanel(int kindInt)
    {
        var kind = (ForgeDockPanelKind)kindInt;
        if (kind == ForgeDockPanelKind.BottomDock)
        {
            // The bottom group floats its active tab, not the whole panel (old PanelChrome.OnFloatClick).
            FloatActiveBottomTab();
            return;
        }

        if (kind == ForgeDockPanelKind.RightTop)
        {
            FloatRightTopActivePage();
            return;
        }

        if (kind == ForgeDockPanelKind.RightBottom)
        {
            FloatRightBottomActivePage();
        }
    }

    [Command]
    private void DockPanelBack(int kindInt)
    {
        var kind = (ForgeDockPanelKind)kindInt;
        if (kind == ForgeDockPanelKind.RightTop)
        {
            for (var i = 0; i < _floatedRightTopPages.Length; i++)
            {
                if (_floatedRightTopPages[i])
                {
                    DockFloatingItem(new ForgeFloatingItem(ForgeFloatingItemKind.RightTopPage, i), closeWindow: true);
                }
            }
        }
        else if (kind == ForgeDockPanelKind.RightBottom)
        {
            for (var i = 0; i < _floatedRightBottomPages.Length; i++)
            {
                if (_floatedRightBottomPages[i])
                {
                    DockFloatingItem(new ForgeFloatingItem(ForgeFloatingItemKind.RightBottomPage, i), closeWindow: true);
                }
            }
        }
        else
        {
            return;
        }

        _statusMessage = "面板已停靠回主窗口";
        Invalidate();
    }

    // ─── Commands: Right Sidebar Tabs, Splitter, TODO Input, Git Footer ───
    [Command]
    private void SelectRightTopTab(int index)
    {
        if (index < 0 || index > 1 || _floatedRightTopPages[index])
        {
            return;
        }

        _rightTopTabIndex = index;
        _rightTopMinimized = false;
    }

    [Command]
    private void SelectRightFilesSubTab(int index)
    {
        _rightFilesSubTabIndex = index == 1 ? 1 : 0;
        if (_rightFilesSubTabIndex == 0 && _fileTreeRoots.Count == 0 && _backend is not null)
        {
            var rootDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
            LoadLiveWorkspaceFileTreeRoot(rootDir);
        }
    }

    [Command]
    private void SelectRightArtifactsSubTab(int index)
    {
        _rightArtifactsSubTabIndex = index == 1 ? 1 : 0;
        _artifactTreeDirty = true;
    }

    [Command]
    private void SelectRightBottomTab(int index)
    {
        if (index < 0 || index > 2 || _floatedRightBottomPages[index])
        {
            return;
        }

        _rightBottomTabIndex = index;
        _rightBottomMinimized = false;
    }

    [Command]
    private void OpenRightTopTabContextMenu(int page)
    {
        if (page < 0 || page >= _floatedRightTopPages.Length || _floatedRightTopPages[page])
        {
            return;
        }

        DismissAllContextMenus();
        _rightTopContextTabPage = page;
    }

    [Command]
    private void DismissRightTopTabContextMenu() => _rightTopContextTabPage = -1;

    [Command]
    private void FloatRightTopTabFromMenu(int page)
    {
        _rightTopContextTabPage = -1;
        FloatRightTopPage(page);
    }

    [Command]
    private void OpenRightBottomTabContextMenu(int page)
    {
        if (page < 0 || page >= _floatedRightBottomPages.Length || _floatedRightBottomPages[page])
        {
            return;
        }

        DismissAllContextMenus();
        _rightBottomContextTabPage = page;
    }

    [Command]
    private void DismissRightBottomTabContextMenu() => _rightBottomContextTabPage = -1;

    [Command]
    private void FloatRightBottomTabFromMenu(int page)
    {
        _rightBottomContextTabPage = -1;
        FloatRightBottomPage(page);
    }

    private static string RightTopTabId(int page) =>
        page == 0 ? "right_top_tab_files" : "right_top_tab_artifacts";

    private static string RightTopTabTitle(int page) =>
        page == 0 ? Loc.Instance["files.name"] : Loc.Instance["artifacts.title"];

    private static long RightTopTabDragKey(int page) => RightTopTabDragKeyBase + page;

    private static string RightBottomTabId(int index) =>
        index switch
        {
            0 => "right_bottom_tab_todo",
            1 => "right_bottom_tab_review",
            _ => "right_bottom_tab_spec",
        };

    private static string RightBottomTabTitle(int index) =>
        index switch
        {
            0 => Loc.Instance["workbench.todo"],
            1 => Loc.Instance["agents.groupReview"],
            _ => Loc.Instance["spec.tree.name"],
        };

    private static long RightBottomTabDragKey(int page) => RightBottomTabDragKeyBase + page;

    [Command]
    private void DropRightTopTab()
    {
        if ((!Drag.Active && !Drag.Dropped) || ClassifyTabDrag(Drag.Payload) != TabDragGroup.RightTop)
        {
            return;
        }

        var page = (int)(Drag.Payload - RightTopTabDragKeyBase);
        if (page < 0 || page >= _floatedRightTopPages.Length || _floatedRightTopPages[page])
        {
            return;
        }

        var fromIdx = _rightTopTabOrder.IndexOf(page);
        if (fromIdx < 0 || Drag.Slot < 0)
        {
            return;
        }

        MoveTabToSlot(_rightTopTabOrder, fromIdx, Drag.Slot, p => _floatedRightTopPages[p]);
    }

    [Command]
    private void DropRightBottomTab()
    {
        if ((!Drag.Active && !Drag.Dropped) || ClassifyTabDrag(Drag.Payload) != TabDragGroup.RightBottom)
        {
            return;
        }

        var page = (int)(Drag.Payload - RightBottomTabDragKeyBase);
        if (page < 0 || page >= _floatedRightBottomPages.Length || _floatedRightBottomPages[page])
        {
            return;
        }

        var fromIdx = _rightBottomTabOrder.IndexOf(page);
        if (fromIdx < 0 || Drag.Slot < 0)
        {
            return;
        }

        MoveTabToSlot(_rightBottomTabOrder, fromIdx, Drag.Slot, p => _floatedRightBottomPages[p]);
    }

    private void RefreshRightTopTabOverflow()
    {
        _rightTopOverflowTabIndices.Clear();
        var lane = BoundsOf("right_top_tab_strip_lane");
        var needsLayoutPass = lane.Width <= 0f;
        if (lane.Width > 0f)
        {
            var left = lane.X - 0.5f;
            var right = lane.X + lane.Width + 0.5f;
            for (var i = 0; i < _rightTopTabOrder.Count; i++)
            {
                var page = _rightTopTabOrder[i];
                if (_floatedRightTopPages[page])
                {
                    continue;
                }

                var bounds = BoundsOf(RightTopTabId(page));
                if (bounds.Width <= 0f)
                {
                    needsLayoutPass = true;
                    continue;
                }

                if (bounds.X < left || bounds.X + bounds.Width > right)
                {
                    _rightTopOverflowTabIndices.Add(page);
                }
            }
        }

        if (_rightTopOverflowTabIndices.Count == 0)
        {
            _rightTopOverflowOpen = false;
        }

        var count = _rightTopOverflowTabIndices.Count;
        var signature = count == 0
            ? 0L
            : ((long)count << 32) |
              ((long)_rightTopOverflowTabIndices[0] << 16) |
              (long)_rightTopOverflowTabIndices[count - 1];
        if (needsLayoutPass || signature != _rightTopOverflowSignature)
        {
            _rightTopOverflowSignature = signature;
            Post(RightTopTabStripResizedCommand);
        }
    }

    [Command]
    private void RightTopTabStripResized() => Invalidate();

    [Command]
    private void ToggleRightTopTabOverflow()
    {
        _rightTopOverflowOpen = !_rightTopOverflowOpen;
        if (_rightTopOverflowOpen
            && _rightTopTabIndex >= 0
            && _rightTopTabIndex < _floatedRightTopPages.Length
            && !_floatedRightTopPages[_rightTopTabIndex])
        {
            ScrollIntoView(RightTopTabId(_rightTopTabIndex));
        }
    }

    [Command]
    private void DismissRightTopTabOverflow() => _rightTopOverflowOpen = false;

    [Command]
    private void OpenRightTopOverflowTab(int page)
    {
        _rightTopOverflowOpen = false;
        if (page < 0 || page >= _floatedRightTopPages.Length || _floatedRightTopPages[page])
        {
            return;
        }

        SelectRightTopTab(page);
        ScrollIntoView(RightTopTabId(page));
    }

    private void EmitRightTopOverflowActions(Ui<Command> ui, ForgePalette p)
    {
        if (_rightTopOverflowTabIndices.Count == 0)
        {
            return;
        }

        ui.ForgeIconButton(
            ForgeIcons.EllipsisSolid,
            Loc.Instance["workbench.moreTabs"],
            ToggleRightTopTabOverflowCommand,
            size: ForgeIconButtonSize.Medium,
            isActive: _rightTopOverflowOpen,
            tooltip: Loc.Instance["workbench.moreTabs"],
            id: "right_top_tab_overflow");
        if (!_rightTopOverflowOpen)
        {
            return;
        }

        using (ui.ForgeFlyout(
            DismissRightTopTabOverflowCommand,
            placement: PopupPlacement.BelowEnd,
            minWidth: 180f,
            maxWidth: 240f,
            id: "right_top_tab_overflow_flyout"))
        {
            for (var i = 0; i < _rightTopOverflowTabIndices.Count; i++)
            {
                var page = _rightTopOverflowTabIndices[i];
                if (page < 0 || page >= _floatedRightTopPages.Length || _floatedRightTopPages[page])
                {
                    continue;
                }

                ui.ForgeMenuRow(RightTopTabTitle(page), OpenRightTopOverflowTabCommand(page), id: "tab-" + RightTopTabId(page) + "-overflow-item");
            }
        }
    }

    private void RefreshRightBottomTabOverflow()
    {
        _rightBottomOverflowTabIndices.Clear();
        var lane = BoundsOf("right_bottom_tab_strip_lane");
        var needsLayoutPass = lane.Width <= 0f;
        if (lane.Width > 0f)
        {
            var left = lane.X - 0.5f;
            var right = lane.X + lane.Width + 0.5f;
            for (var i = 0; i < _rightBottomTabOrder.Count; i++)
            {
                var page = _rightBottomTabOrder[i];
                if (_floatedRightBottomPages[page])
                {
                    continue;
                }

                var bounds = BoundsOf(RightBottomTabId(page));
                if (bounds.Width <= 0f)
                {
                    needsLayoutPass = true;
                    continue;
                }

                if (bounds.X < left || bounds.X + bounds.Width > right)
                {
                    _rightBottomOverflowTabIndices.Add(page);
                }
            }
        }

        if (_rightBottomOverflowTabIndices.Count == 0)
        {
            _rightBottomOverflowOpen = false;
        }

        var count = _rightBottomOverflowTabIndices.Count;
        var signature = count == 0
            ? 0L
            : ((long)count << 32) |
              ((long)_rightBottomOverflowTabIndices[0] << 16) |
              (long)_rightBottomOverflowTabIndices[count - 1];
        if (needsLayoutPass || signature != _rightBottomOverflowSignature)
        {
            _rightBottomOverflowSignature = signature;
            Post(RightBottomTabStripResizedCommand);
        }
    }

    [Command]
    private void RightBottomTabStripResized() => Invalidate();

    [Command]
    private void ToggleRightBottomTabOverflow()
    {
        _rightBottomOverflowOpen = !_rightBottomOverflowOpen;
        if (_rightBottomOverflowOpen
            && _rightBottomTabIndex >= 0
            && _rightBottomTabIndex < _floatedRightBottomPages.Length
            && !_floatedRightBottomPages[_rightBottomTabIndex])
        {
            ScrollIntoView(RightBottomTabId(_rightBottomTabIndex));
        }
    }

    [Command]
    private void DismissRightBottomTabOverflow() => _rightBottomOverflowOpen = false;

    [Command]
    private void OpenRightBottomOverflowTab(int page)
    {
        _rightBottomOverflowOpen = false;
        if (page < 0 || page >= _floatedRightBottomPages.Length || _floatedRightBottomPages[page])
        {
            return;
        }

        SelectRightBottomTab(page);
        ScrollIntoView(RightBottomTabId(page));
    }

    private void EmitRightBottomOverflowActions(Ui<Command> ui, ForgePalette p)
    {
        if (_rightBottomOverflowTabIndices.Count == 0)
        {
            return;
        }

        ui.ForgeIconButton(
            ForgeIcons.EllipsisSolid,
            Loc.Instance["workbench.moreTabs"],
            ToggleRightBottomTabOverflowCommand,
            size: ForgeIconButtonSize.Medium,
            isActive: _rightBottomOverflowOpen,
            tooltip: Loc.Instance["workbench.moreTabs"],
            id: "right_bottom_tab_overflow");
        if (!_rightBottomOverflowOpen)
        {
            return;
        }

        using (ui.ForgeFlyout(
            DismissRightBottomTabOverflowCommand,
            placement: PopupPlacement.BelowEnd,
            minWidth: 180f,
            maxWidth: 240f,
            id: "right_bottom_tab_overflow_flyout"))
        {
            for (var i = 0; i < _rightBottomOverflowTabIndices.Count; i++)
            {
                var page = _rightBottomOverflowTabIndices[i];
                if (page < 0 || page >= _floatedRightBottomPages.Length || _floatedRightBottomPages[page])
                {
                    continue;
                }

                ui.ForgeMenuRow(RightBottomTabTitle(page), OpenRightBottomOverflowTabCommand(page), id: "tab-" + RightBottomTabId(page) + "-overflow-item");
            }
        }
    }


    [Command]
    private void DragRightSplitSplitter()
    {
        if (_splitterRightSplitDrag.Phase == DragPhase.Down)
        {
            _dragStartRightTopHeight = _rightTopPaneHeight;
        }
        else if (_splitterRightSplitDrag.Phase == DragPhase.Move)
        {
            var deltaY = _splitterRightSplitDrag.WindowPoint.Y - _splitterRightSplitDrag.StartWindowPoint.Y;
            _rightTopPaneHeight = Math.Clamp(_dragStartRightTopHeight + deltaY, 160f, 640f);
        }
    }

    [Command]
    private void OpenPanelContextMenu(int targetInt, int index)
    {
        DismissAllContextMenus();
        _panelContextTarget = (PanelContextTarget)targetInt;
        _panelContextIndex = index;
        if (_panelContextTarget == PanelContextTarget.ChangedTreeNode
            && index >= 0
            && index < _changedTreeNodes.Count
            && CanPickChangedRows)
        {
            EnsureChangedNodePicked(_changedTreeNodes[index]);
        }
    }

    [Command]
    private void DismissPanelContextMenu()
    {
        _panelContextTarget = PanelContextTarget.None;
        _panelContextIndex = -1;
    }



    [Command]
    private void FileTreeOpenNode(int index)
    {
        DismissPanelContextMenu();
        ClickFileTreeNode(index);
    }

    [Command]
    private void FileTreeOpenNodeInNewTab(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedFileTree.Count)
        {
            var node = _flattenedFileTree[index];
            if (!node.IsDirectory)
            {
                OpenCodeFileTab(node.FullPath, node.RelativePath, node.WorkspaceRoot, newTab: true);
            }
        }
    }

    [Command]
    private void FileTreeReveal(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedFileTree.Count)
        {
            var res = ForgeBackendService.RevealInExplorer(_flattenedFileTree[index].FullPath);
            _statusMessage = res.Message;
        }
    }

    [Command]
    private void FileTreeCopyFullPath(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedFileTree.Count)
        {
            var full = _flattenedFileTree[index].FullPath;
            SetClipboard(full);
            _statusMessage = "已复制路径：" + full;
        }
    }

    [Command]
    private void FileTreeCopyRelativePath(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedFileTree.Count)
        {
            var rel = _flattenedFileTree[index].RelativePath;
            SetClipboard(rel);
            _statusMessage = "已复制相对路径：" + rel;
        }
    }

    [Command]
    private void FileTreeCopyItem(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedFileTree.Count)
        {
            var item = _flattenedFileTree[index];
            if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
            {
                _statusMessage = "无法复制，路径不存在：" + item.Name;
                return;
            }

            _fileClipboardPath = item.FullPath;
            _statusMessage = "已复制：" + item.Name;
        }
    }

    [Command]
    private void FileTreePasteItem(int index)
    {
        DismissPanelContextMenu();
        if (string.IsNullOrEmpty(_fileClipboardPath) || index < 0 || index >= _flattenedFileTree.Count)
        {
            return;
        }

        var target = _flattenedFileTree[index];
        PasteClipboardIntoTreeTarget(target, isArtifactTree: false);
    }

    [Command]
    private void FileTreeDeleteItem(int index)
    {
        DismissPanelContextMenu();
        if (index < 0 || index >= _flattenedFileTree.Count)
        {
            return;
        }

        var target = _flattenedFileTree[index];
        DeleteTreeTarget(target, isArtifactTree: false);
    }

    [Command]
    private void ChangedNodeOpenCode(int treeIndex)
    {
        DismissPanelContextMenu();
        if (treeIndex < 0 || treeIndex >= _changedTreeNodes.Count)
        {
            return;
        }

        var node = _changedTreeNodes[treeIndex];
        if (node.IsDirectory)
        {
            return;
        }

        var fileIdx = node.FileIndex;
        if (fileIdx < 0 || fileIdx >= _activeChangedFiles.Count)
        {
            return;
        }

        var rel = _activeChangedFiles[fileIdx].Path;
        var rootDir = _activeLiveSession?.WorkspacePath ?? _backend?.Paths.WorkspaceDirectory ?? string.Empty;
        var full = string.IsNullOrEmpty(rootDir) ? rel : Path.Combine(rootDir, rel);
        OpenCodeFileTab(full, rel, newTab: true);
    }

    [Command]
    private void ChangedNodeCopyPath(int treeIndex)
    {
        DismissPanelContextMenu();
        if (treeIndex >= 0 && treeIndex < _changedTreeNodes.Count)
        {
            var rel = ChangedNodePath(_changedTreeNodes[treeIndex]);
            SetClipboard(rel);
            _statusMessage = "已复制相对路径：" + rel;
        }
    }

    private readonly HashSet<string> _expandedArtifactPaths = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string>? _lastArtifactReplies;

    private void LoadLiveArtifactsTree(string currentWorkspace)
    {
        if (_backend is not { } backend)
        {
            return;
        }

        if (_activeLiveSession is not { } session)
        {
            _artifactThisSessionRoots.Clear();
            _artifactAllSessionsRoots.Clear();
            _flattenedArtifactTree.Clear();
            _artifactsThisSessionCount = 0;
            _artifactsAllSessionsCount = 0;
            _artifactTreeDirty = true;
            DisposeArtifactWatchers();
            return;
        }

        var workspace = string.IsNullOrWhiteSpace(currentWorkspace) ? session.WorkspacePath : currentWorkspace;
        var worktrees = SiblingArtifactWorktrees(workspace);
        SyncArtifactWatchers(worktrees);
        var gen = Interlocked.Increment(ref _artifactLoadGeneration);
        var sessionId = session.Id;
        BeginBackgroundLoad();
        _ = Task.Run(async () =>
        {
            var scheduled = false;
            try
            {
                var filesTask = ForgeBackendService.LoadArtifactsFilesAsync(workspace, worktrees);
                var repliesTask = backend.LoadSessionReplyTextsAsync(sessionId);
                await Task.WhenAll(filesTask, repliesTask).ConfigureAwait(false);
                var files = filesTask.Result;
                var replies = repliesTask.Result;
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    if (gen != Interlocked.Read(ref _artifactLoadGeneration))
                    {
                        return;
                    }

                    if (!string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    ApplyArtifactEntries(files, replies);
                });
                scheduled = true;
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() =>
                {
                    EndBackgroundLoad();
                    _statusMessage = "加载产物树失败：" + ex.Message;
                });
                scheduled = true;
            }
            finally
            {
                if (!scheduled)
                {
                    EndBackgroundLoad();
                }
            }
        });
    }

    private static IReadOnlyList<string> SiblingArtifactWorktrees(string workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return [];
        }

        var full = Path.GetFullPath(workspace);
        var parent = Path.GetDirectoryName(full);
        var group = parent is null ? null : Path.GetFileName(parent);
        if (group is null || !group.EndsWith(".worktrees", StringComparison.OrdinalIgnoreCase))
        {
            return [full];
        }

        var roots = new List<string> { full };
        try
        {
            foreach (var sibling in Directory.EnumerateDirectories(parent!))
            {
                var siblingFull = Path.GetFullPath(sibling);
                if (!string.Equals(siblingFull, full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    roots.Add(siblingFull);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable sibling directory simply contributes no worktree root.
        }

        return roots;
    }

    private void ApplyArtifactEntries(IReadOnlyList<ForgeArtifactFileEntry> files, IReadOnlyList<string>? replies)
    {
        if (!ReferenceEquals(files, _lastLoadedArtifacts))
        {
            _lastLoadedArtifacts.Clear();
            for (var i = 0; i < files.Count; i++)
            {
                _lastLoadedArtifacts.Add(files[i]);
            }
        }

        _lastArtifactReplies = replies;
        _artifactThisSessionBuffer.Clear();
        _artifactAllSessionsBuffer.Clear();
        _artifactSeenFullPathsBuffer.Clear();
        _artifactNamedPathsBuffer.Clear();

        var isLive = replies is not null;
        for (var i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            var fullNorm = Path.GetFullPath(entry.FullPath);
            _artifactSeenFullPathsBuffer.Add(fullNorm);
            var contextRelative = (entry.ContextRelativePath ?? entry.RelativePath).Replace('\\', '/');
            var named = isLive
                ? IsArtifactNamed(replies!, contextRelative)
                : entry.IsCurrentSession;

            if (named)
            {
                _artifactNamedPathsBuffer.Add(fullNorm);
            }

            if (entry.IsCurrentSession)
            {
                if (named)
                {
                    var rawRelative = (entry.ContextRelativePath ?? entry.RelativePath).Replace('\\', '/');
                    _artifactThisSessionBuffer.Add(new ForgeArtifactFileEntry(
                        entry.FullPath,
                        rawRelative,
                        IsCurrentSession: true,
                        entry.WorkspaceRoot,
                        entry.ContextRelativePath));
                }
            }

            if (!_hideUnnamedArtifacts || named)
            {
                _artifactAllSessionsBuffer.Add(entry);
            }
        }

        _artifactsThisSessionCount = _artifactThisSessionBuffer.Count;
        _artifactsAllSessionsCount = _artifactAllSessionsBuffer.Count;
        RebuildArtifactRoots();
        _artifactTreeDirty = true;
    }

    private static bool IsArtifactNamed(IReadOnlyList<string> replies, string contextRelative)
    {
        if (replies.Count == 0 || contextRelative.Length == 0)
        {
            return false;
        }

        var key = WorkspaceLayout.ContextDirectory + "/" + contextRelative;
        for (var i = 0; i < replies.Count; i++)
        {
            if (!string.IsNullOrEmpty(replies[i]) && replies[i].Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void RebuildArtifactRoots()
    {
        BuildArtifactTreeRoots(
            _artifactThisSessionBuffer,
            _artifactThisSessionRoots,
            _artifactNamedPathsBuffer,
            _artifactDirMapBuffer,
            showNamedDots: false);
        BuildArtifactTreeRoots(
            _artifactAllSessionsBuffer,
            _artifactAllSessionsRoots,
            _artifactNamedPathsBuffer,
            _artifactDirMapBuffer,
            showNamedDots: true);
    }

    [Command]
    private void ToggleHideUnnamedArtifacts()
    {
        _hideUnnamedArtifacts = !_hideUnnamedArtifacts;
        if (_lastLoadedArtifacts.Count > 0)
        {
            ApplyArtifactEntries(_lastLoadedArtifacts, _lastArtifactReplies);
        }


    }

    private void BuildArtifactTreeRoots(
        IReadOnlyList<ForgeArtifactFileEntry> files,
        List<ForgeFileTreeItem> outputRoots,
        HashSet<string> namedFullPaths,
        Dictionary<(string Ws, string Rel), ForgeFileTreeItem> dirMap,
        bool showNamedDots)
    {
        outputRoots.Clear();
        dirMap.Clear();
        if (files.Count == 0)
        {
            return;
        }

        for (var i = 0; i < files.Count; i++)
        {
            var entry = files[i];
            var normalized = entry.RelativePath.Replace('\\', '/');
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            var parentList = outputRoots;
            var accRel = string.Empty;
            var wsKey = entry.WorkspaceRoot ?? string.Empty;
            var fullDir = Path.GetDirectoryName(entry.FullPath) ?? string.Empty;
            for (var p = 0; p < parts.Length - 1; p++)
            {
                accRel = accRel.Length == 0 ? parts[p] : accRel + "/" + parts[p];
                var mapKey = (wsKey, accRel);
                if (!dirMap.TryGetValue(mapKey, out var dirNode))
                {
                    var remainingLevels = (parts.Length - 2) - p;
                    var computedFullDir = fullDir;
                    for (var up = 0; up < remainingLevels; up++)
                    {
                        computedFullDir = Path.GetDirectoryName(computedFullDir) ?? computedFullDir;
                    }

                    dirNode = new ForgeFileTreeItem
                    {
                        FullPath = computedFullDir,
                        RelativePath = accRel,
                        Name = parts[p],
                        IsDirectory = true,
                        Depth = p,
                        IsExpanded = false,
                        IsLoaded = true,
                        WorkspaceRoot = entry.WorkspaceRoot,
                        ElementId = "artifact_" + accRel,
                    };
                    dirMap[mapKey] = dirNode;
                    parentList.Add(dirNode);
                }

                parentList = dirNode.Children;
            }

            var fullNorm = Path.GetFullPath(entry.FullPath);
            parentList.Add(new ForgeFileTreeItem
            {
                FullPath = entry.FullPath,
                RelativePath = normalized,
                Name = parts[^1],
                IsDirectory = false,
                Depth = parts.Length - 1,
                IsExpanded = false,
                IsLoaded = true,
                WorkspaceRoot = entry.WorkspaceRoot,
                ElementId = "artifact_" + normalized,
                IsNamedInSession = showNamedDots && namedFullPaths.Contains(fullNorm),
            });
        }

        ApplyArtifactExpansion(outputRoots, string.Empty);
        SortFileTreeRecursive(outputRoots);
    }

    private void ApplyArtifactExpansion(List<ForgeFileTreeItem> nodes, string parentPath)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!node.IsDirectory)
            {
                continue;
            }

            var path = node.RelativePath.Replace('\\', '/');
            node.IsExpanded = _expandedArtifactPaths.Contains(path);
            if (node.Children.Count > 0)
            {
                ApplyArtifactExpansion(node.Children, path);
            }
        }
    }

    private static void SortFileTreeRecursive(List<ForgeFileTreeItem> nodes)
    {
        nodes.Sort(static (a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
            {
                return a.IsDirectory ? -1 : 1;
            }

            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Children.Count > 0)
            {
                SortFileTreeRecursive(nodes[i].Children);
            }
        }
    }

    private void RenderArtifactsPanelContent(Ui<Command> ui, ForgePalette p)
    {
        RebuildArtifactTreeIfDirty();
        var isEmpty = _flattenedArtifactTree.Count == 0;
        using (ui.Column().Grow().MinHeight(0f).Fill(p.CardBg))
        {
            using (ui.Row()
                .FillWidth()
                .Height(ForgeMetrics.BandHeight)
                .Pad(new Edges(8f, 0f, 8f, 0f))
                .Gap(4f)
                .Fill(p.PanelBand)
                .BorderBottom(1f, p.Border)
                .ItemsCenter())
            {
                ui.ForgeBandTab(Loc.Instance["artifacts.scope.this"], _rightArtifactsSubTabIndex == 0, SelectRightArtifactsSubTabCommand(0), count: _artifactsThisSessionCount);
                ui.ForgeBandTab(Loc.Instance["artifacts.scope.all"], _rightArtifactsSubTabIndex == 1, SelectRightArtifactsSubTabCommand(1), count: _artifactsAllSessionsCount);
                ui.Spacer();
                if (isEmpty)
                {
                    ui.Text(Loc.Instance["artifacts.empty"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Pad(new Edges(8f, 0f, 8f, 0f));
                }

                if (_rightArtifactsSubTabIndex == 1)
                {
                    ui.ForgeIconButton(
                        _hideUnnamedArtifacts ? ForgeIcons.EyeHide : ForgeIcons.Eye,
                        _hideUnnamedArtifacts ? Loc.Instance["artifacts.eye.on"] : Loc.Instance["artifacts.eye.off"],
                        ToggleHideUnnamedArtifactsCommand,
                        size: ForgeIconButtonSize.Medium,
                        tooltip: _hideUnnamedArtifacts ? Loc.Instance["artifacts.eye.show"] : Loc.Instance["artifacts.eye.hide"],
                        id: "artifacts-eye");
                }
            }

            using (ui.Column().Grow().MinHeight(0f))
            {
                if (isEmpty)
                {
                    return;
                }

                using (var list = ui.Column()
                    .Grow()
                    .MinHeight(0f)
                    .Pad(new Edges(8f, 8f, 8f, 8f))
                    .Virtualize(_flattenedArtifactTree.Count, 26f)
                    .Scrollbars(ForgeMetrics.ScrollBarSize, false))
                {
                    var window = list.RowsOnScreen;
                    for (var i = window.First; i < window.End; i++)
                    {
                        var item = _flattenedArtifactTree[i];
                        ui.RenderForgeFileTreeRow(
                            item.ElementId ?? item.RelativePath,
                            item,
                            isSelected: string.Equals(item.RelativePath, _selectedArtifactTreePath, StringComparison.OrdinalIgnoreCase),
                            onClick: ClickArtifactTreeNodeCommand(i),
                            onContextMenu: OpenPanelContextMenuCommand((int)PanelContextTarget.ArtifactItem, i));
                    }
                }
            }
        }
    }

    private void RebuildArtifactTreeIfDirty()
    {
        if (!_artifactTreeDirty)
        {
            return;
        }

        var roots = _rightArtifactsSubTabIndex == 0 ? _artifactThisSessionRoots : _artifactAllSessionsRoots;
        ForgeTrees.FlattenFileTree(roots, ReadOnlySpan<char>.Empty, _flattenedArtifactTree);
        _artifactTreeDirty = false;
    }

    [Command]
    private void ClickArtifactTreeNode(int index)
    {
        DismissPanelContextMenu();
        RebuildArtifactTreeIfDirty();
        if (index < 0 || index >= _flattenedArtifactTree.Count)
        {
            return;
        }

        var node = _flattenedArtifactTree[index];
        _selectedArtifactTreePath = node.RelativePath;
        if (node.IsDirectory)
        {
            node.IsExpanded = !node.IsExpanded;
            var key = node.RelativePath.Replace('\\', '/');
            if (node.IsExpanded)
            {
                _expandedArtifactPaths.Add(key);
            }
            else
            {
                _expandedArtifactPaths.Remove(key);
            }

            _artifactTreeDirty = true;
            return;
        }

        OpenCodeFileTab(node.FullPath, node.RelativePath, node.WorkspaceRoot);
    }

    [Command]
    private void ArtifactTreeOpenInNewTab(int index)
    {
        DismissPanelContextMenu();
        RebuildArtifactTreeIfDirty();
        if (index >= 0 && index < _flattenedArtifactTree.Count)
        {
            var node = _flattenedArtifactTree[index];
            if (!node.IsDirectory)
            {
                OpenCodeFileTab(node.FullPath, node.RelativePath, node.WorkspaceRoot, newTab: true);
            }
        }
    }

    [Command]
    private void ArtifactTreeReveal(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedArtifactTree.Count)
        {
            var res = ForgeBackendService.RevealInExplorer(_flattenedArtifactTree[index].FullPath);
            _statusMessage = res.Message;
        }
    }

    [Command]
    private void ArtifactTreeCopyFullPath(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedArtifactTree.Count)
        {
            var full = _flattenedArtifactTree[index].FullPath;
            SetClipboard(full);
            _statusMessage = "已复制路径：" + full;
        }
    }

    [Command]
    private void ArtifactTreeCopyRelativePath(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedArtifactTree.Count)
        {
            var rel = _flattenedArtifactTree[index].RelativePath;
            SetClipboard(rel);
            _statusMessage = "已复制相对路径：" + rel;
        }
    }

    [Command]
    private void ArtifactTreeCopyItem(int index)
    {
        DismissPanelContextMenu();
        if (index >= 0 && index < _flattenedArtifactTree.Count)
        {
            var item = _flattenedArtifactTree[index];
            if (!File.Exists(item.FullPath) && !Directory.Exists(item.FullPath))
            {
                _statusMessage = "无法复制，路径不存在：" + item.Name;
                return;
            }

            _fileClipboardPath = item.FullPath;
            _statusMessage = "已复制：" + item.Name;
        }
    }

    [Command]
    private void ArtifactTreePasteItem(int index)
    {
        DismissPanelContextMenu();
        if (string.IsNullOrEmpty(_fileClipboardPath) || index < 0 || index >= _flattenedArtifactTree.Count)
        {
            return;
        }

        var target = _flattenedArtifactTree[index];
        PasteClipboardIntoTreeTarget(target, isArtifactTree: true);
    }

    [Command]
    private void ArtifactTreeDeleteItem(int index)
    {
        DismissPanelContextMenu();
        if (index < 0 || index >= _flattenedArtifactTree.Count)
        {
            return;
        }

        var target = _flattenedArtifactTree[index];
        DeleteTreeTarget(target, isArtifactTree: true);
    }

    private void PasteClipboardIntoTreeTarget(ForgeFileTreeItem target, bool isArtifactTree)
    {
        if (_backend is null)
        {
            return;
        }

        var sourcePath = _fileClipboardPath;
        if (string.IsNullOrEmpty(sourcePath))
        {
            return;
        }

        var targetDir = target.IsDirectory
            ? target.FullPath
            : (Path.GetDirectoryName(target.FullPath) ?? string.Empty);
        var rootDir = (isArtifactTree && !string.IsNullOrWhiteSpace(target.WorkspaceRoot))
            ? target.WorkspaceRoot
            : (_activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory);
        var activeRoot = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await ForgeBackendService.PastePathIntoDirectoryAsync(sourcePath, targetDir, rootDir).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _statusMessage = res.Message;
                    if (res.Ok)
                    {
                        if (isArtifactTree)
                        {
                            LoadLiveArtifactsTree(activeRoot);
                        }
                        else
                        {
                            LoadLiveWorkspaceFileTreeRoot(activeRoot);
                            RefreshLiveGitSnapshot();
                            LoadLiveArtifactsTree(activeRoot);
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = "粘贴失败：" + ex.Message);
            }
        });
    }

    private static List<ForgeFileTreeItem>? FindParentList(List<ForgeFileTreeItem> nodes, string fullPath)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (string.Equals(nodes[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return nodes;
            }

            if (nodes[i].Children.Count > 0)
            {
                var found = FindParentList(nodes[i].Children, fullPath);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private void DeleteTreeTarget(ForgeFileTreeItem target, bool isArtifactTree)
    {
        if (_backend is null)
        {
            return;
        }

        var rootDir = (isArtifactTree && !string.IsNullOrWhiteSpace(target.WorkspaceRoot))
            ? target.WorkspaceRoot
            : (_activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory);
        var activeRoot = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var pathToDelete = target.FullPath;
        _ = Task.Run(async () =>
        {
            try
            {
                var res = await ForgeBackendService.MoveToTrashAsync(pathToDelete, rootDir).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _statusMessage = res.Message;
                    if (res.Ok)
                    {
                        if (isArtifactTree)
                        {
                            LoadLiveArtifactsTree(activeRoot);
                        }
                        else
                        {
                            LoadLiveWorkspaceFileTreeRoot(activeRoot);
                            RefreshLiveGitSnapshot();
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                EnqueueUiUpdate(() => _statusMessage = "删除失败：" + ex.Message);
            }
        });
    }

    private static bool RemoveTreeNodeByPath(List<ForgeFileTreeItem> nodes, string fullPath)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (string.Equals(nodes[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                nodes.RemoveAt(i);
                return true;
            }

            if (nodes[i].Children.Count > 0 && RemoveTreeNodeByPath(nodes[i].Children, fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasUnmergedUncommittedFiles()
    {
        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            if (string.Equals(_uncommittedChangedFiles[i].Code, "U", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool CanWriteGitSession => !_activeLiveSessionReadOnly;

    private bool GitCanSyncRead() =>
        _gitHasRepository && _gitOperation == GitOperationKind.None && !_gitDockRunning;

    private bool GitCanOperate() =>
        CanWriteGitSession && _gitHasRepository && _gitOperation == GitOperationKind.None && !HasUnmergedUncommittedFiles() && !_gitDockRunning;

    private List<ChangedFileEntry> GitFrozenOrCurrentScope() =>
        _gitDockMode == GitDockMode.Composing && _gitCommitFrozenEntries.Count > 0
            ? _gitCommitFrozenEntries
            : GitScopeEntries();

    private bool IsFrozenOrCurrentPartial()
    {
        if (_gitDockMode == GitDockMode.Composing && _gitCommitFrozenEntries.Count > 0)
        {
            if (_gitCommitFrozenEntries.Count != _uncommittedChangedFiles.Count)
            {
                return true;
            }

            for (var i = 0; i < _gitCommitFrozenEntries.Count; i++)
            {
                var path = NormalizeRelativePath(_gitCommitFrozenEntries[i].Path);
                var found = false;
                for (var j = 0; j < _uncommittedChangedFiles.Count; j++)
                {
                    if (string.Equals(_uncommittedChangedFiles[j].Path, path, StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return true;
                }
            }

            return false;
        }

        return IsGitPartial;
    }

    private GitPrimaryKind ResolveGitPrimaryKind()
    {
        if (!_gitHasRepository || _gitOperation != GitOperationKind.None || HasUnmergedUncommittedFiles() || !CanWriteGitSession)
        {
            return GitPrimaryKind.None;
        }

        if (_uncommittedChangedFiles.Count > 0)
        {
            return GitPrimaryKind.Commit;
        }

        if (_gitHasRemote && !_gitIsDetached && _gitAheadCount > 0)
        {
            return GitPrimaryKind.Push;
        }

        if (_gitHasRemote && _gitHasUpstream && !_gitIsDetached && _gitDefaultBranch.Length > 0)
        {
            return GitPrimaryKind.OpenPullRequest;
        }

        return GitPrimaryKind.None;
    }

    private bool HasGitCommitMessage()
    {
        var span = _gitCommitMessageEditor.Text;
        return !span.IsEmpty && !span.IsWhiteSpace();
    }

    [Command]
    private void GitCommitMessageChanged() => Invalidate();

    private string GitIdleReadout()
    {
        var key = (_gitHasRepository ? 1 : 0)
            | (_gitHasRemote ? 2 : 0)
            | (_gitHasUpstream ? 4 : 0)
            | (_gitAheadCount << 4);
        if (key == _gitIdleReadoutCacheKey)
        {
            return _gitIdleReadoutCache;
        }

        _gitIdleReadoutCacheKey = key;
        if (!_gitHasRepository)
        {
            _gitIdleReadoutCache = string.Empty;
        }
        else if (!_gitHasRemote)
        {
            _gitIdleReadoutCache = Loc.Instance["git.ship.noRemote"];
        }
        else if (_gitHasUpstream)
        {
            _gitIdleReadoutCache = string.Empty;
        }
        else
        {
            _gitIdleReadoutCache = _gitAheadCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{_gitAheadCount} 个提交待推送")
                : Loc.Instance["git.ship.remote.notPublished"];
        }

        return _gitIdleReadoutCache;
    }

    private string GetGitPushTooltip() => _gitPushTooltipCache;

    private string GetGitCommitSelectedLabel(int count)
    {
        if (count != _gitCommitSelectedCacheCount)
        {
            _gitCommitSelectedCacheCount = count;
            _gitCommitSelectedCache = string.Create(CultureInfo.InvariantCulture, $"提交所选 {count} 个");
        }

        return _gitCommitSelectedCache;
    }

    private string GetGitCommitSelectedEllipsisLabel(int count)
    {
        if (count != _gitCommitSelectedEllipsisCacheCount)
        {
            _gitCommitSelectedEllipsisCacheCount = count;
            _gitCommitSelectedEllipsisCache = string.Create(CultureInfo.InvariantCulture, $"提交所选 {count} 个…");
        }

        return _gitCommitSelectedEllipsisCache;
    }

    private bool CanGitFetchRow() => GitCanSyncRead() && _gitHasRemote;

    private bool CanGitPullRow() => GitCanOperate() && _gitHasUpstream;

    private bool CanGitPushRow() => GitCanOperate() && _gitHasRemote && !_gitIsDetached;

    private string GetGitPrimaryLabel()
    {
        if (_gitDockRunning && !string.IsNullOrEmpty(_gitDockRunningLabel))
        {
            return _gitDockRunningLabel;
        }

        if (_gitDockMode == GitDockMode.Composing)
        {
            if (IsFrozenOrCurrentPartial())
            {
                var count = _gitCommitFrozenEntries.Count > 0 ? _gitCommitFrozenEntries.Count : GitScopeCount();
                return GetGitCommitSelectedLabel(count);
            }

            return Loc.Instance["git.dock.commitSubmit"];
        }

        if (_gitDockMode == GitDockMode.ConfirmingDiscard)
        {
            var count = _gitDiscardFrozenEntries.Count;
            if (count != _gitConfirmDiscardCachedCount)
            {
                _gitConfirmDiscardCachedCount = count;
                _gitConfirmDiscardLabelCache = string.Create(CultureInfo.InvariantCulture, $"确认丢弃 {count} 个");
            }

            return _gitConfirmDiscardLabelCache;
        }

        return ResolveGitPrimaryKind() switch
        {
            GitPrimaryKind.Commit => IsGitPartial
                ? GetGitCommitSelectedEllipsisLabel(GitScopeCount())
                : Loc.Instance["git.dock.commit"],
            GitPrimaryKind.Push => _gitHasUpstream
                ? GetCachedPushLabel()
                : Loc.Instance["git.ship.publish"],
            GitPrimaryKind.OpenPullRequest => Loc.Instance["git.ship.compose"],
            _ => IdleFallbackLabel(),
        };
    }

    private string IdleFallbackLabel()
    {
        var readout = GitIdleReadout();
        return readout.Length > 0 ? readout : Loc.Instance["git.dock.nothingToDo"];
    }

    private string GetCachedPushLabel()
    {
        if (_gitAheadCount != _gitPushCachedCount)
        {
            _gitPushCachedCount = _gitAheadCount;
            _gitPushLabelCache = string.Create(CultureInfo.InvariantCulture, $"推送 {_gitAheadCount} 个提交");
        }

        return _gitPushLabelCache;
    }

    private string GetGitPrimaryTooltip()
    {
        if (_gitDockRunning || _gitDockMode != GitDockMode.Idle)
        {
            return GetGitPrimaryLabel();
        }

        return ResolveGitPrimaryKind() switch
        {
            GitPrimaryKind.Commit => GetGitPrimaryLabel(),
            GitPrimaryKind.Push => GetGitPushTooltip(),
            GitPrimaryKind.OpenPullRequest => GetGitPrimaryLabel(),
            _ => GetGitPrimaryLabel(),
        };
    }

    private bool CanExecuteGitPrimary()
    {
        if (_gitDockRunning)
        {
            return false;
        }

        return _gitDockMode switch
        {
            GitDockMode.Composing => GitCanOperate() && HasGitCommitMessage() && _gitCommitFrozenEntries.Count > 0,
            GitDockMode.ConfirmingDiscard => GitCanOperate() && _gitDiscardFrozenEntries.Count > 0,
            _ => ResolveGitPrimaryKind() != GitPrimaryKind.None && GitCanOperate(),
        };
    }

    [Command]
    private void GitDockPrimaryAction()
    {
        _gitDockMenuOpen = false;
        if (_gitDockRunning)
        {
            return;
        }

        if (_gitDockMode == GitDockMode.Composing)
        {
            GitDockSubmitCommit(0);
            return;
        }

        if (_gitDockMode == GitDockMode.ConfirmingDiscard)
        {
            GitDockConfirmDiscard();
            return;
        }

        switch (ResolveGitPrimaryKind())
        {
            case GitPrimaryKind.Commit:
                GitDockBeginCommit();
                break;
            case GitPrimaryKind.Push:
                GitPushAction();
                break;
            case GitPrimaryKind.OpenPullRequest:
                GitDockOpenPullRequest();
                break;
        }
    }

    [Command]
    private void ToggleGitDockMenu()
    {
        if (!_gitDockMenuOpen)
        {
            _gitDockMenuFrozenMode = _gitDockMode;
        }

        _gitDockMenuOpen = !_gitDockMenuOpen;
    }

    [Command]
    private void DismissGitDockMenu() => _gitDockMenuOpen = false;

    private (List<string> Paths, List<string> Renamed) GitPathsForScope(IReadOnlyList<ChangedFileEntry> scope)
    {
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            dirty.Add(NormalizeRelativePath(_uncommittedChangedFiles[i].Path));
        }

        var paths = new List<string>(scope.Count);
        var renamed = new List<string>();
        for (var i = 0; i < scope.Count; i++)
        {
            var entry = scope[i];
            var path = NormalizeRelativePath(entry.Path);
            paths.Add(path);
            if (string.Equals(entry.Code, "R", StringComparison.Ordinal)
                && entry.OriginalPath is { Length: > 0 } original
                && !dirty.Contains(NormalizeRelativePath(original)))
            {
                renamed.Add(NormalizeRelativePath(original));
            }
        }

        return (paths, renamed);
    }

    private static bool GitScopeHasRename(IReadOnlyList<ChangedFileEntry> scope)
    {
        for (var i = 0; i < scope.Count; i++)
        {
            if (string.Equals(scope[i].Code, "R", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int GitScopeNewFileCount(IReadOnlyList<ChangedFileEntry> scope)
    {
        var count = 0;
        for (var i = 0; i < scope.Count; i++)
        {
            if (scope[i].IsNewFile)
            {
                count++;
            }
        }

        return count;
    }

    private int GitScopeRestoredCount(IReadOnlyList<ChangedFileEntry> scope)
    {
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _uncommittedChangedFiles.Count; i++)
        {
            dirty.Add(NormalizeRelativePath(_uncommittedChangedFiles[i].Path));
        }

        var count = 0;
        for (var i = 0; i < scope.Count; i++)
        {
            var entry = scope[i];
            if (!entry.IsNewFile)
            {
                count++;
            }

            if (string.Equals(entry.Code, "R", StringComparison.Ordinal)
                && entry.OriginalPath is { Length: > 0 } original
                && !dirty.Contains(NormalizeRelativePath(original)))
            {
                count++;
            }
        }

        return count;
    }

    [Command]
    private void GitDockBeginCommit()
    {
        _gitDockMenuOpen = false;
        if (!GitCanOperate() || _uncommittedChangedFiles.Count == 0)
        {
            return;
        }

        _gitCommitFrozenEntries.Clear();
        _gitCommitFrozenEntries.AddRange(GitScopeEntries());
        _gitDockMode = GitDockMode.Composing;
        if (_gitCommitMessageEditor.Text.IsEmpty)
        {
            for (var i = 0; i < _todos.Count; i++)
            {
                var todo = _todos[i];
                if (todo.Status == TodoStatus.InProgress && todo.GroupId is { Length: > 0 })
                {
                    _gitCommitMessageEditor.SetText(string.IsNullOrWhiteSpace(todo.CommitSubject) ? todo.Text : todo.CommitSubject);
                    break;
                }
            }
        }
    }

    [Command]
    private void GitDockCancel()
    {
        _gitDockMenuOpen = false;
        _gitCommitFrozenEntries.Clear();
        _gitDiscardFrozenEntries.Clear();
        _gitDockMode = GitDockMode.Idle;
    }

    [Command]
    private void GitDockSubmitCommit(int pushFlag)
    {
        if (_backend is null)
        {
            return;
        }

        _gitDockMenuOpen = false;
        var message = _gitCommitMessageEditor.Text.ToString().Trim();
        if (string.IsNullOrEmpty(message) || !GitCanOperate())
        {
            return;
        }

        var scope = _gitCommitFrozenEntries.Count > 0 ? _gitCommitFrozenEntries : GitScopeEntries();
        if (scope.Count == 0)
        {
            return;
        }

        var partial = IsFrozenOrCurrentPartial();
        var push = pushFlag != 0;
        if (push && (!_gitHasRemote || _gitIsDetached))
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var scopedPaths = partial ? GitPathsForScope(scope) : default;
        var hasUpstream = _gitHasUpstream;
        var sharedPush = push && _gitHasRepository && _gitDefaultBranch.Length > 0
            && string.Equals(_activeGitBranch, _gitDefaultBranch, StringComparison.Ordinal);
        var backendPush = push && !sharedPush;
        var sharedPushTitle = string.Empty;
        var sharedPushMessage = string.Empty;
        if (sharedPush)
        {
            sharedPushTitle = $"推送到 {_gitDefaultBranch}？";
            sharedPushMessage = hasUpstream
                ? $"这会把这 {_gitAheadCount + 1} 个提交直接推到 {_gitDefaultBranch}，它是共享分支——不会有拉取请求先评审。"
                : $"这会把当前分支直接推到 {_gitDefaultBranch}，它是共享分支——不会有拉取请求先评审。";
        }

        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Commit;
        _gitDockRunningLabel = Loc.Instance["git.dock.commitRunning"];
        _ = Task.Run(async () =>
        {
            var res = partial
                ? await _backend.CommitScopedAsync(
                    workspaceDir,
                    message,
                    scopedPaths.Paths,
                    scopedPaths.Renamed,
                    amend: false,
                    push: backendPush,
                    hasUpstream: hasUpstream).ConfigureAwait(false)
                : await _backend.CommitAsync(workspaceDir, message, amend: false, push: backendPush, hasUpstream: hasUpstream).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                NotifyGitResult(
                    res.Ok,
                    "notifications.title.gitCommitted",
                    res.Message,
                    "git-commit:" + workspaceDir,
                    "git-op:" + workspaceDir);
                if (res.Ok)
                {
                    _gitCommitFrozenEntries.Clear();
                    _gitCommitMessageEditor.SetText(string.Empty);
                    _gitDockMode = GitDockMode.Idle;
                    ClearChangedPicks();
                    if (sharedPush)
                    {
                        _statusMessage = "已提交改动。";
                        _gitSharedPushConfirmTitle = sharedPushTitle;
                        _gitSharedPushConfirmMessage = sharedPushMessage;
                        _gitSharedPushConfirmOpen = true;
                    }
                    else
                    {
                        _statusMessage = res.Message;
                    }

                    RefreshLiveGitSnapshot();
                }
                else
                {
                    _statusMessage = res.Message;
                }
            });
        });
    }

    [Command]
    private void GitDockAmend()
    {
        if (_backend is null)
        {
            return;
        }

        _gitDockMenuOpen = false;
        if (!GitCanOperate() || _uncommittedChangedFiles.Count == 0 || _gitAheadCount <= 0)
        {
            return;
        }

        var scope = GitScopeEntries();
        if (scope.Count == 0)
        {
            return;
        }

        var partial = IsGitPartial;
        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var scopedPaths = partial ? GitPathsForScope(scope) : default;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Commit;
        _gitDockRunningLabel = Loc.Instance["git.dock.commitRunning"];
        _ = Task.Run(async () =>
        {
            var res = partial
                ? await _backend.CommitScopedAsync(
                    workspaceDir,
                    string.Empty,
                    scopedPaths.Paths,
                    scopedPaths.Renamed,
                    amend: true,
                    push: false).ConfigureAwait(false)
                : await _backend.CommitAsync(workspaceDir, string.Empty, amend: true, push: false).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                NotifyGitResult(
                    res.Ok,
                    "notifications.title.gitCommitted",
                    res.Message,
                    "git-commit:" + workspaceDir,
                    "git-op:" + workspaceDir);
                if (res.Ok)
                {
                    ClearChangedPicks();
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    [Command]
    private void GitDockStash()
    {
        if (_backend is null)
        {
            return;
        }

        _gitDockMenuOpen = false;
        if (!GitCanOperate() || _uncommittedChangedFiles.Count == 0)
        {
            return;
        }

        var scope = GitScopeEntries();
        if (scope.Count == 0 || (IsGitPartial && GitScopeHasRename(scope)))
        {
            return;
        }

        var partial = IsGitPartial;
        _gitDockMode = GitDockMode.Idle;
        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var scopedPaths = partial ? GitPathsForScope(scope).Paths : null;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = partial
                ? await _backend.StashScopedAsync(workspaceDir, scopedPaths).ConfigureAwait(false)
                : await _backend.StashAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                if (res.Ok)
                {
                    ClearChangedPicks();
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    [Command]
    private void GitDockStashFromConfirm()
    {
        if (_backend is null)
        {
            return;
        }

        _gitDockMenuOpen = false;
        if (!GitCanOperate() || _gitDiscardFrozenEntries.Count == 0 || GitScopeHasRename(_gitDiscardFrozenEntries))
        {
            return;
        }

        var scope = new List<ChangedFileEntry>(_gitDiscardFrozenEntries);
        var partial = !ScopeMatchesAllUncommitted(scope);
        _gitDiscardFrozenEntries.Clear();
        _gitDockMode = GitDockMode.Idle;
        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var scopedPaths = partial ? GitPathsForScope(scope).Paths : null;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = partial
                ? await _backend.StashScopedAsync(workspaceDir, scopedPaths).ConfigureAwait(false)
                : await _backend.StashAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                if (res.Ok)
                {
                    ClearChangedPicks();
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    [Command]
    private void GitDockBeginDiscard()
    {
        _gitDockMenuOpen = false;
        if (!GitCanOperate() || _uncommittedChangedFiles.Count == 0 || _gitHeadShort.Length == 0)
        {
            return;
        }

        var scope = GitScopeEntries();
        if (scope.Count == 0)
        {
            return;
        }

        _gitDiscardFrozenEntries.Clear();
        _gitDiscardFrozenEntries.AddRange(scope);
        _gitDockMode = GitDockMode.ConfirmingDiscard;
    }

    [Command]
    private void GitDockConfirmDiscard()
    {
        if (_backend is null)
        {
            return;
        }

        _gitDockMenuOpen = false;
        if (_gitDiscardFrozenEntries.Count == 0 || !GitCanOperate())
        {
            _gitDiscardFrozenEntries.Clear();
            _gitDockMode = GitDockMode.Idle;
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var entries = new List<ForgeGitDiscardEntry>(_gitDiscardFrozenEntries.Count);
        for (var i = 0; i < _gitDiscardFrozenEntries.Count; i++)
        {
            var entry = _gitDiscardFrozenEntries[i];
            entries.Add(new ForgeGitDiscardEntry(
                NormalizeRelativePath(entry.Path),
                entry.IsNewFile,
                entry.OriginalPath is { Length: > 0 } original ? NormalizeRelativePath(original) : null));
        }

        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = await _backend.DiscardEntriesAsync(workspaceDir, entries).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                if (res.Ok)
                {
                    _gitDiscardFrozenEntries.Clear();
                    _gitDockMode = GitDockMode.Idle;
                    ClearChangedPicks();
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    [Command]
    private void GitDockOpenPullRequest()
    {
        _gitDockMenuOpen = false;
        OpenPullRequestCompose(fromPlan: false);
    }

    [Command]
    private void GitDockMergeLocally()
    {
        if (_backend is null)
        {
            return;
        }

        _gitDockMenuOpen = false;
        if (string.Equals(_activeGitBranch, _gitDefaultBranch, StringComparison.Ordinal) || _gitDockRunning)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var target = _gitDefaultBranch;
        var branch = _activeGitBranch;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = "合并中…";
        _ = Task.Run(async () =>
        {
            var res = await _backend.MergeLocallyAsync(workspaceDir, target, allowMergeCommit: false).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                if (res.NeedsMergeCommitConfirmation)
                {
                    _gitMergeCommitConfirmTitle = $"合并到 {target} 需要一个合并提交";
                    _gitMergeCommitConfirmMessage = $"{branch} 与 {target} 已经分叉，无法快进：将创建一个合并提交。继续？";
                    _gitMergeConfirmWorkspace = workspaceDir;
                    _gitMergeConfirmTarget = target;
                    _gitMergeCommitConfirmOpen = true;
                    return;
                }

                _statusMessage = res.Message;
                RefreshLiveGitSnapshot();
            });
        });
    }

    [Command]
    private void DismissGitMergeCommitConfirm() => _gitMergeCommitConfirmOpen = false;

    [Command]
    private void ConfirmGitMergeCommit()
    {
        _gitMergeCommitConfirmOpen = false;
        if (_gitDockRunning || _backend is null)
        {
            return;
        }

        var workspaceDir = _gitMergeConfirmWorkspace;
        var target = _gitMergeConfirmTarget;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = "合并中…";
        _ = Task.Run(async () =>
        {
            var res = await _backend.MergeLocallyAsync(workspaceDir, target, allowMergeCommit: true).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                RefreshLiveGitSnapshot();
            });
        });
    }

    [Command]
    private void GitDockDeleteRemoteBranch()
    {
        _gitDockMenuOpen = false;
        if (!_gitHasUpstream || string.Equals(_activeGitBranch, _gitDefaultBranch, StringComparison.Ordinal) || _gitDockRunning)
        {
            return;
        }

        var upstream = _gitUpstreamText;
        var slash = upstream.IndexOf('/');
        if (slash <= 0 || slash + 1 >= upstream.Length)
        {
            return;
        }

        var remote = upstream[..slash];
        var branch = upstream[(slash + 1)..];
        _gitDeleteRemoteConfirmRemote = remote;
        _gitDeleteRemoteConfirmBranch = branch;
        _gitDeleteRemoteConfirmTitle = $"删除 {remote}/{branch}？";
        _gitDeleteRemoteConfirmMessage = Loc.Instance["git.ship.deleteRemoteMessage"];
        _gitDeleteRemoteConfirmOpen = true;
    }

    [Command]
    private void DismissGitDeleteRemoteConfirm() => _gitDeleteRemoteConfirmOpen = false;

    [Command]
    private void ConfirmGitDeleteRemote()
    {
        if (_backend is null)
        {
            return;
        }

        _gitDeleteRemoteConfirmOpen = false;
        if (_gitDockRunning)
        {
            return;
        }

        var remote = _gitDeleteRemoteConfirmRemote;
        var branch = _gitDeleteRemoteConfirmBranch;
        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Other;
        _gitDockRunningLabel = "删除远程分支中…";
        _ = Task.Run(async () =>
        {
            var res = await _backend.DeleteRemoteBranchAsync(workspaceDir, remote, branch).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                if (res.Ok)
                {
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    [Command]
    private void GitFetchAction()
    {
        if (_backend is null)
        {
            return;
        }

        if (!CanGitFetchRow())
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Fetch;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = await _backend.FetchAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                NotifyGitResult(res.Ok, "notifications.title.gitFetched", res.Message, null, "git-op:" + workspaceDir);
                RefreshLiveGitSnapshot();
            });
        });
    }

    [Command]
    private void GitPullAction()
    {
        if (_backend is null)
        {
            return;
        }

        if (_gitDockRunning || !GitCanOperate() || !_gitHasUpstream)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Pull;
        _gitDockRunningLabel = string.Empty;
        _ = Task.Run(async () =>
        {
            var res = await _backend.PullAsync(workspaceDir).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                NotifyGitResult(res.Ok, "notifications.title.gitPulled", res.Message, null, "git-op:" + workspaceDir);
                RefreshLiveGitSnapshot();
            });
        });
    }

    [Command]
    private void GitPushAction()
    {
        _gitDockMenuOpen = false;
        if (_gitDockRunning || !GitCanOperate() || !_gitHasRemote || _gitIsDetached)
        {
            return;
        }

        if (_gitHasRepository
            && _gitDefaultBranch.Length > 0
            && string.Equals(_activeGitBranch, _gitDefaultBranch, StringComparison.Ordinal)
            && (_gitAheadCount > 0 || !_gitHasUpstream))
        {
            _gitSharedPushConfirmTitle = $"推送到 {_gitDefaultBranch}？";
            _gitSharedPushConfirmMessage = _gitHasUpstream
                ? $"这会把这 {_gitAheadCount} 个提交直接推到 {_gitDefaultBranch}，它是共享分支——不会有拉取请求先评审。"
                : $"这会把当前分支直接推到 {_gitDefaultBranch}，它是共享分支——不会有拉取请求先评审。";
            _gitSharedPushConfirmOpen = true;
            return;
        }

        PerformGitPush();
    }

    private void PerformGitPush()
    {
        if (_backend is null)
        {
            return;
        }

        if (_gitDockRunning || !GitCanOperate() || !_gitHasRemote || _gitIsDetached)
        {
            return;
        }

        var workspaceDir = _activeLiveSession?.WorkspacePath ?? _backend.Paths.WorkspaceDirectory;
        var setUpstream = !_gitHasUpstream;
        _gitDockRunning = true;
        _gitRunningVerb = GitRunningVerb.Push;
        _gitDockRunningLabel = Loc.Instance["git.dock.pushRunning"];
        _ = Task.Run(async () =>
        {
            var res = await _backend.PushAsync(workspaceDir, setUpstream).ConfigureAwait(false);
            EnqueueUiUpdate(() =>
            {
                _gitDockRunning = false;
                _gitRunningVerb = GitRunningVerb.None;
                _gitDockRunningLabel = string.Empty;
                _statusMessage = res.Message;
                NotifyGitResult(res.Ok, "notifications.title.gitPushed", res.Message, null, "git-op:" + workspaceDir);
                if (res.Ok)
                {
                    RefreshLiveGitSnapshot();
                }
            });
        });
    }

    [Command]
    private void DismissGitSharedPushConfirm() => _gitSharedPushConfirmOpen = false;

    [Command]
    private void ConfirmGitSharedPush()
    {
        _gitSharedPushConfirmOpen = false;
        PerformGitPush();
    }

    // ─── Item 1: Main TitleBar ─────────────────────────────────
    private void RenderParityTitleBar(Ui<Command> ui, ForgePalette p)
    {
        using (ui.BeginForgeTitleBar())
        {
            // Exact 18x18 theme logo + FORGE wordmark
            var logo = CurrentLogoImage;
            if (logo is not null)
            {
                ui.Image(logo).Size(18f).Decorative();
            }
            else
            {
                ui.Icon(ForgeIcons.Sparkle).Size(16f).TextColor(p.BrandAction).Decorative();
            }

            ui.Text("FORGE").FontSize(ForgeMetrics.FontSizeWordmark).UiBold().TextColor(p.BrandAction);

            // Left status cluster (10px leading margin after 6px lockup gap, 2px between entries)
            ui.Box().Width(4f).Height(1f).KeepSize();
            using (ui.Row().Gap(ForgeMetrics.IconButtonGapLarge).ItemsCenter())
            {
                using (ui.Row(id: "titlebar_clr_status")
                    .Height(28f)
                    .PadX(6f)
                    .Gap(6f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .HoverFill(p.SurfaceHover)
                    .ItemsCenter()
                    .Tooltip("CLR 工作进程已连接 · 实时后端就绪"))
                {
                    ui.Box().Size(7f).Radius(3.5f).Fill(p.BrandAction);
                    ui.Text(Loc.Instance["settings.path.host"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                }

                using (ui.Row(id: "titlebar_verification_btn", role: Role.Button, label: Loc.Instance["verification.section"])
                    .Height(28f)
                    .PadX(8f)
                    .Gap(5f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .OnClick(OpenSettingsWindowCommand(1))
                    .Tooltip("点击配置验证策略"))
                {
                    ui.Icon(ForgeIcons.ShieldCheck).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(p.TextSecondary).Decorative();
                    ui.Text($"验证: {_verificationPolicy}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                }

                using (ui.Row(id: "titlebar_automations_btn", role: Role.Button, label: Loc.Instance["automations.titleBar.label"])
                    .Height(28f)
                    .PadX(8f)
                    .Gap(5f)
                    .Radius(ForgeMetrics.RadiusSm)
                    .HoverFill(p.SurfaceHover)
                    .Cursor(PointerCursor.Pointer)
                    .ItemsCenter()
                    .OnClick(OpenSettingsWindowCommand(2))
                    .Tooltip(_automationTooltip))
                {
                    ui.Icon(ForgeIcons.Bolt).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(p.StatusWarning).Decorative();
                    ui.Text(Loc.Instance["automations.titleBar.label"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                    if (_automationTaskCount > 0)
                    {
                        ui.ForgeCountBadge(_automationTaskCount);
                    }
                }
            }

            ui.Spacer();

            // Right icon cluster: 28x28 boxes, 16px icons, 4px gap + 1x15 BorderBrush separator
            using (ui.Row().Gap(ForgeMetrics.IconButtonGapLarge).ItemsCenter())
            {
                RenderTitleBarSpeechButton(ui, p);

                ui.ForgeIconButton(
                    ForgeIcons.Search,
                    Loc.Instance["keymap.action.window.openCommandPalette"],
                    ToggleCommandPaletteCommand,
                    size: ForgeIconButtonSize.Large,
                    usePrimaryInk: true,
                    tooltip: "命令面板 (Ctrl+P / Ctrl+Shift+P)");

                ui.ForgeIconButton(
                    ForgeIcons.Terminal,
                    Loc.Instance["keymap.action.window.newTerminal"],
                    OpenNewTerminalTabCommand,
                    size: ForgeIconButtonSize.Large,
                    usePrimaryInk: true,
                    tooltip: "在底部标签组打开终端 (Ctrl+`)");

                ui.ForgeIconButton(
                    ForgeIcons.Gear,
                    Loc.Instance["palette.command.openSettings"],
                    OpenSettingsWindowCommand(0),
                    size: ForgeIconButtonSize.Large,
                    usePrimaryInk: true,
                    tooltip: "打开设置窗口");

                ui.Box().Width(1f).Height(15f).Fill(p.Border);
            }
        }
    }




    // ─── Item 3: Right Sidebar (Top: 文件|产物 + Bottom: TODO|评审|规格树) ───
    private void RenderRightContextMenu(Ui<Command> ui, int? floatingRightTopPage = null)
    {
        var targetPage = _panelContextTarget switch
        {
            PanelContextTarget.FileTreeNode or PanelContextTarget.ChangedTreeNode => 0,
            PanelContextTarget.ArtifactItem => 1,
            _ => -1,
        };
        if (targetPage < 0)
        {
            return;
        }

        if (floatingRightTopPage is { } page)
        {
            if (targetPage != page)
            {
                return;
            }
        }
        else if (IsRightTopPageFloating(targetPage))
        {
            return;
        }

        if (_panelContextTarget == PanelContextTarget.FileTreeNode && _panelContextIndex >= 0 && _panelContextIndex < _flattenedFileTree.Count)
        {
            var fIdx = _panelContextIndex;
            RenderSharedFileContextMenu(
                ui,
                "right_file_ctx_menu",
                _flattenedFileTree[fIdx],
                openCommand: FileTreeOpenNodeCommand(fIdx),
                openInNewTabCommand: FileTreeOpenNodeInNewTabCommand(fIdx),
                revealCommand: FileTreeRevealCommand(fIdx),
                copyFullPathCommand: FileTreeCopyFullPathCommand(fIdx),
                copyRelativePathCommand: FileTreeCopyRelativePathCommand(fIdx),
                copyItemCommand: FileTreeCopyItemCommand(fIdx),
                pasteItemCommand: FileTreePasteItemCommand(fIdx),
                deleteItemCommand: FileTreeDeleteItemCommand(fIdx));
        }
        else if (_panelContextTarget == PanelContextTarget.ChangedTreeNode && _panelContextIndex >= 0 && _panelContextIndex < _changedTreeNodes.Count)
        {
            var tIdx = _panelContextIndex;
            var node = _changedTreeNodes[tIdx];
            var canPick = CanPickChangedRows;
            using (ui.ForgeContextMenu(DismissPanelContextMenuCommand, minWidth: 196f, maxWidth: 280f, id: "right_changed_ctx_menu"))
            {
                if (!node.IsDirectory)
                {
                    ui.ForgeMenuRow(Loc.Instance["files.openInNewTab"], ChangedNodeOpenCodeCommand(tIdx));
                }

                ui.ForgeMenuRow(Loc.Instance["files.copyRelativePath"], ChangedNodeCopyPathCommand(tIdx));
                if (canPick)
                {
                    var partial = IsGitPartial;
                    var scope = GitScopeEntries();
                    var scopeCount = partial ? scope.Count : GitScopeCount();
                    var hasRename = partial && GitScopeHasRename(scope);
                    var canOperate = GitCanOperate();
                    var canCommit = canOperate && _uncommittedChangedFiles.Count > 0;
                    var canStash = canOperate && scopeCount > 0 && !hasRename;
                    var canDiscard = canOperate && scopeCount > 0 && _gitHeadShort.Length > 0;
                    var canPickByViewed = CanPickByViewed;
                    ui.ForgeMenuDivider();
                    ui.ForgeMenuRow(
                        Loc.Instance["git.dock.pickViewed"],
                        TogglePickViewedChangedRowsCommand(1),
                        disabled: !canPickByViewed || CountViewedChangedRows(true) == 0);
                    ui.ForgeMenuRow(
                        Loc.Instance["git.dock.pickUnviewed"],
                        TogglePickViewedChangedRowsCommand(0),
                        disabled: !canPickByViewed || CountViewedChangedRows(false) == 0);
                    ui.ForgeMenuDivider();
                    ui.ForgeMenuRow(
                        partial ? GetGitCommitSelectedEllipsisLabel(scopeCount) : Loc.Instance["git.dock.commit"],
                        GitDockBeginCommitCommand,
                        disabled: !canCommit);
                    ui.ForgeMenuRow(
                        PartialStashLabel(partial, scopeCount),
                        GitDockStashCommand,
                        disabled: !canStash);
                    ui.ForgeMenuRow(
                        PartialDiscardLabel(partial, scopeCount),
                        GitDockBeginDiscardCommand,
                        disabled: !canDiscard);
                }
            }
        }
        else if (_panelContextTarget == PanelContextTarget.ArtifactItem)
        {
            RebuildArtifactTreeIfDirty();
            if (_panelContextIndex >= 0 && _panelContextIndex < _flattenedArtifactTree.Count)
            {
                var aIdx = _panelContextIndex;
                RenderSharedFileContextMenu(
                    ui,
                    "right_artifact_ctx_menu",
                    _flattenedArtifactTree[aIdx],
                    openCommand: ClickArtifactTreeNodeCommand(aIdx),
                    openInNewTabCommand: ArtifactTreeOpenInNewTabCommand(aIdx),
                    revealCommand: ArtifactTreeRevealCommand(aIdx),
                    copyFullPathCommand: ArtifactTreeCopyFullPathCommand(aIdx),
                    copyRelativePathCommand: ArtifactTreeCopyRelativePathCommand(aIdx),
                    copyItemCommand: ArtifactTreeCopyItemCommand(aIdx),
                    pasteItemCommand: ArtifactTreePasteItemCommand(aIdx),
                    deleteItemCommand: ArtifactTreeDeleteItemCommand(aIdx));
            }
        }
    }

    private void RenderSharedFileContextMenu(
        Ui<Command> ui,
        string flyoutId,
        ForgeFileTreeItem item,
        Command openCommand,
        Command openInNewTabCommand,
        Command revealCommand,
        Command copyFullPathCommand,
        Command copyRelativePathCommand,
        Command copyItemCommand,
        Command pasteItemCommand,
        Command deleteItemCommand)
    {
        var canPaste = !string.IsNullOrEmpty(_fileClipboardPath);
        using (ui.ForgeContextMenu(DismissPanelContextMenuCommand, minWidth: 196f, maxWidth: 280f, id: flyoutId))
        {
            ui.ForgeMenuRow(Loc.Instance["files.open"], openCommand);
            if (!item.IsDirectory)
            {
                ui.ForgeMenuRow(Loc.Instance["files.openInNewTab"], openInNewTabCommand);
            }

            ui.ForgeMenuRow(Loc.Instance["files.reveal"], revealCommand);
            ui.ForgeMenuDivider();
            ui.ForgeMenuRow(Loc.Instance["changes.diff.copyPath"], copyFullPathCommand);
            ui.ForgeMenuRow(Loc.Instance["files.copyRelativePath"], copyRelativePathCommand);
            ui.ForgeMenuDivider();
            ui.ForgeMenuRow(Loc.Instance["chat.selection.copy"], copyItemCommand);
            ui.ForgeMenuRow(Loc.Instance["editor.menu.paste"], pasteItemCommand, disabled: !canPaste);
            ui.ForgeMenuDivider();
            ui.ForgeMenuRow(Loc.Instance["automations.settings.list.delete"], deleteItemCommand, isWarning: true);
        }
    }

    private void RenderGitConfirmDialogs(Ui<Command> ui, ForgePalette p)
    {
        if (_gitDeleteRemoteConfirmOpen)
        {
            using (ui.BeginForgeDialog(
                _gitDeleteRemoteConfirmTitle,
                DismissGitDeleteRemoteConfirmCommand,
                ForgeIcons.Close,
                width: 420f,
                id: "git_delete_remote_confirm"))
            {
                using (ui.BeginForgeDialogBody())
                {
                    ui.Text(_gitDeleteRemoteConfirmMessage)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary)
                        .Wrap();
                }

                using (ui.BeginForgeDialogFooter())
                {
                    ui.Spacer();
                    ui.ForgeButton(Loc.Instance["automations.banner.cancel"], DismissGitDeleteRemoteConfirmCommand, ForgeButtonTier.Outlined, size: ForgeButtonSize.Small);
                    ui.ForgeButton(Loc.Instance["keymap.capture.confirm"], ConfirmGitDeleteRemoteCommand, ForgeButtonTier.Primary, size: ForgeButtonSize.Small);
                }
            }
        }

        if (_gitMergeCommitConfirmOpen)
        {
            using (ui.BeginForgeDialog(
                _gitMergeCommitConfirmTitle,
                DismissGitMergeCommitConfirmCommand,
                ForgeIcons.Close,
                width: 440f,
                id: "git_merge_commit_confirm"))
            {
                using (ui.BeginForgeDialogBody())
                {
                    ui.Text(_gitMergeCommitConfirmMessage)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary)
                        .Wrap();
                }

                using (ui.BeginForgeDialogFooter())
                {
                    ui.Spacer();
                    ui.ForgeButton(Loc.Instance["automations.banner.cancel"], DismissGitMergeCommitConfirmCommand, ForgeButtonTier.Outlined, size: ForgeButtonSize.Small);
                    ui.ForgeButton(Loc.Instance["keymap.capture.confirm"], ConfirmGitMergeCommitCommand, ForgeButtonTier.Primary, size: ForgeButtonSize.Small);
                }
            }
        }

        if (_gitSharedPushConfirmOpen)
        {
            using (ui.BeginForgeDialog(
                _gitSharedPushConfirmTitle,
                DismissGitSharedPushConfirmCommand,
                ForgeIcons.Close,
                width: 440f,
                id: "git_shared_push_confirm"))
            {
                using (ui.BeginForgeDialogBody())
                {
                    ui.Text(_gitSharedPushConfirmMessage)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .TextColor(p.TextSecondary)
                        .Wrap();
                }

                using (ui.BeginForgeDialogFooter())
                {
                    ui.Spacer();
                    ui.ForgeButton(Loc.Instance["automations.banner.cancel"], DismissGitSharedPushConfirmCommand, ForgeButtonTier.Outlined, size: ForgeButtonSize.Small);
                    ui.ForgeButton(Loc.Instance["keymap.capture.confirm"], ConfirmGitSharedPushCommand, ForgeButtonTier.Primary, size: ForgeButtonSize.Small);
                }
            }
        }

    }

    private void RenderParityRightTopPane(Ui<Command> ui, ForgePalette p, long? dragRegionKey, bool inDrawer = false)
    {
        NormalizeRightTopActiveTab();
        _rightTopTabSpecBuffer.Clear();
        for (var i = 0; i < _rightTopTabOrder.Count; i++)
        {
            var page = _rightTopTabOrder[i];
            if (_floatedRightTopPages[page])
            {
                continue;
            }

            _rightTopTabSpecBuffer.Add(new ForgeChromeTabSpec<Command>(
                Id: RightTopTabId(page),
                Title: RightTopTabTitle(page),
                IsActive: _rightTopTabIndex == page,
                OnSelect: SelectRightTopTabCommand(page),
                CanClose: false,
                OnContextMenu: OpenRightTopTabContextMenuCommand(page),
                DragKey: RightTopTabDragKey(page)));
        }

        RefreshRightTopTabOverflow();
        var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;
        var isRightTopTabDrag = ActiveTabDragGroup == TabDragGroup.RightTop;
        using (ui.BeginForgeChromeTabStrip(_rightTopTabSpecBuffer, ForgeIcons.Close, "右侧检查器标签",
            onDropTabLane: isRegionDrag ? null : DropRightTopTabCommand,
            draggedTabKey: isRightTopTabDrag ? Drag.Payload : null,
            dragRegionKey: dragRegionKey,
            dropGapId: "right_top_tab_drop_gap",
            id: "right_top_tab_strip",
            laneId: "right_top_tab_strip_lane",
            onResize: RightTopTabStripResizedCommand))
        {
            EmitRightTopOverflowActions(ui, p);
            ui.ForgeIconButton(ForgeIcons.ChangesDocument, Loc.Instance["shell.openChangesTooltip"], OpenSelectedOrFirstChangeCommand, size: ForgeIconButtonSize.Medium, tooltip: Loc.Instance["shell.openChangesTooltip"]);
            ui.ForgeIconButton(_rightPinned ? ForgeIcons.PinSolid : ForgeIcons.Pin, Loc.Instance["workbench.autoHide"], ToggleRightPinCommand, size: ForgeIconButtonSize.Medium, tooltip: Loc.Instance["workbench.autoHide"]);
            if (!inDrawer)
            {
                ui.ForgeIconButton(_rightTopMinimized ? ForgeIcons.Restore : ForgeIcons.Minimize, _rightTopMinimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"], ToggleRightTopMinimizeCommand, size: ForgeIconButtonSize.Medium, tooltip: _rightTopMinimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"]);
            }

            if (!inDrawer)
            {
                ui.ForgeIconButton(ForgeIcons.WindowExternal, Loc.Instance["workbench.float"], FloatRightTopActivePageCommand, size: ForgeIconButtonSize.Medium, tooltip: Loc.Instance["workbench.float"]);
            }

            RenderRightTopTabContextMenu(ui);
        }

        if (_rightTopMinimized || _rightTopTabIndex < 0)
        {
            return;
        }

        if (_rightTopTabIndex == 0)
        {
            RenderFilesPanelContent(ui, p);
        }
        else
        {
            RenderArtifactsPanelContent(ui, p);
        }
    }

    private void RenderRightTopTabContextMenu(Ui<Command> ui)
    {
        var page = _rightTopContextTabPage;
        if (page < 0 || page >= _floatedRightTopPages.Length || _floatedRightTopPages[page])
        {
            return;
        }

        using (ui.ForgeContextMenu(DismissRightTopTabContextMenuCommand, minWidth: 180f, maxWidth: 260f, id: "right_top_tab_ctx_menu"))
        {
            ui.ForgeMenuRow(
                Loc.Instance["workbench.float"],
                FloatRightTopTabFromMenuCommand(page));
        }
    }

    private void RenderGitDockSplitSection(Ui<Command> ui, ForgePalette p)
    {
        if (!_gitHasRepository || !CanWriteGitSession)
        {
            return;
        }

        using (ui.Column()
            .FillWidth()
            .Pad(new Edges(8f, 6f, 8f, 8f))
            .Gap(6f))
        {
            var primaryKind = ResolveGitPrimaryKind();
            var idleReadout = GitIdleReadout();
            if (_gitDockMode == GitDockMode.Idle && primaryKind != GitPrimaryKind.None && idleReadout.Length > 0)
            {
                ui.Text(idleReadout)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextMuted)
                    .FillWidth()
                    .TextAlign(TextAlign.Center)
                    .Ellipsis();
            }

            if (_gitDockMode == GitDockMode.Composing)
            {
                ui.ForgeTextArea(
                    _gitCommitMessageEditor,
                    Loc.Instance["git.dock.commitPlaceholder"],
                    minHeight: 68f,
                    maxHeight: 120f,
                    onCtrlEnter: GitDockSubmitCommitCommand(0),
                    onEscape: GitDockCancelCommand,
                    onChange: GitCommitMessageChangedCommand,
                    id: GitCommitInputId);
            }
            else if (_gitDockMode == GitDockMode.ConfirmingDiscard)
            {
                var (discardTitle, discardBody) = GitDiscardTexts();
                using (ui.Column()
                    .FillWidth()
                    .Pad(new Edges(10f, 8f, 10f, 8f))
                    .Gap(4f)
                    .Radius(8f)
                    .Fill(p.ErrorBubble)
                    .Border(1f, p.StatusError))
                {
                    ui.Text(discardTitle)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .UiBold()
                        .TextColor(p.StatusError)
                        .Wrap();
                    ui.Text(discardBody)
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap();
                }
            }

            var isDanger = _gitDockMode == GitDockMode.ConfirmingDiscard;
            var canExecute = CanExecuteGitPrimary();
            var label = GetGitPrimaryLabel();
            var tooltip = GetGitPrimaryTooltip();
            var bg = isDanger ? p.ErrorBubble : p.BrandTint;
            var hoverBg = isDanger ? p.StatusError : p.BrandTintHover;
            var border = isDanger ? p.StatusError : p.BrandTintBorder;
            var textColor = isDanger ? p.StatusError : p.BrandAction;

            using (ui.Row()
                .FillWidth()
                .Height(ForgeMetrics.ButtonHeightSmall)
                .Radius(6f)
                .Fill(bg)
                .Border(1f, border)
                .Clip()
                .ItemsCenter())
            {
                var mainBtn = ui.Row(id: "git-primary", role: Role.Button, label: label)
                    .Grow()
                    .FillHeight()
                    .MinWidth(0f)
                    .Pad(new Edges(8f, 0f, 6f, 0f))
                    .Gap(6f)
                    .ItemsCenter()
                    .Justify(Justify.Center);
                if (tooltip.Length > 0)
                {
                    mainBtn.Tooltip(tooltip);
                }

                if (!canExecute)
                {
                    mainBtn.Opacity(0.45f);
                }
                else
                {
                    mainBtn.HoverFill(hoverBg).Cursor(PointerCursor.Pointer).OnClick(GitDockPrimaryActionCommand);
                }

                using (mainBtn)
                {
                    if (_gitDockRunning && (_gitRunningVerb is GitRunningVerb.Commit or GitRunningVerb.Push))
                    {
                        ui.Box().Size(6f).Radius(3f).Fill(isDanger ? p.StatusError : p.BrandAction);
                    }

                    ui.Text(label).FontSize(ForgeMetrics.FontSizeBase).TextColor(textColor).Ellipsis();
                }

                ui.Box().Width(1f).FillHeight().Fill(border);

                var caretBtn = ui.Row(id: "git-ship-target", role: Role.Button, label: Loc.Instance["git.dock.more"])
                    .Size(ForgeMetrics.IconButtonBoxLarge)
                    .ItemsCenter()
                    .Justify(Justify.Center)
                    .Tooltip(Loc.Instance["git.dock.more"]);
                if (primaryKind == GitPrimaryKind.None && _gitDockMode == GitDockMode.Idle)
                {
                    caretBtn.Opacity(0.45f);
                }

                caretBtn.HoverFill(hoverBg).Cursor(PointerCursor.Pointer).OnClick(ToggleGitDockMenuCommand);

                using (caretBtn)
                {
                    ui.Icon(ForgeIcons.ChevronUp).Size(ForgeMetrics.IconButtonGlyphLarge).TextColor(textColor).Decorative();
                }

                if (_gitDockMenuOpen)
                {
                    RenderGitDockMenuFlyout(ui);
                }
            }
        }
    }

    private string _gitDiscardTitleCache = "丢弃 0 个文件的改动？";
    private int _gitDiscardTitleKey = -1;
    private int _gitDiscardBodyKey = -1;

    private (string Title, string Body) GitDiscardTexts()
    {
        var count = _gitDiscardFrozenEntries.Count;
        var newCount = GitScopeNewFileCount(_gitDiscardFrozenEntries);
        var restored = GitScopeRestoredCount(_gitDiscardFrozenEntries);
        if (count != _gitDiscardTitleKey)
        {
            _gitDiscardTitleKey = count;
            _gitDiscardTitleCache = string.Create(CultureInfo.InvariantCulture, $"丢弃 {count} 个文件的改动？");
        }

        var bodyKey = count * 1_000_000 + restored * 1_000 + newCount;
        if (bodyKey != _gitDiscardBodyKey)
        {
            _gitDiscardBodyKey = bodyKey;
            _gitDiscardBodyCache = string.Create(
                CultureInfo.InvariantCulture,
                $"{restored} 个已跟踪文件恢复到 HEAD，无法撤销；{newCount} 个新文件移入回收站，可以找回。");
        }

        return (_gitDiscardTitleCache, _gitDiscardBodyCache);
    }

    private void RenderGitDockMenuFlyout(Ui<Command> ui)
    {
        var hasChanges = _uncommittedChangedFiles.Count > 0;
        var isDefaultBranch = string.Equals(_activeGitBranch, _gitDefaultBranch, StringComparison.Ordinal);
        var partial = IsGitPartial;
        var scopeCount = GitScopeCount();
        var scope = GitScopeEntries();
        var hasRename = partial && GitScopeHasRename(scope);

        using (ui.ForgeFlyout(DismissGitDockMenuCommand, placement: PopupPlacement.Above, minWidth: 230f, maxWidth: 290f, id: "right_git_dock_menu"))
        {
            if (_gitDockMenuFrozenMode == GitDockMode.Composing)
            {
                var hasMessage = HasGitCommitMessage();
                var composeScope = _gitCommitFrozenEntries.Count > 0 ? _gitCommitFrozenEntries : scope;
                var canCommitPush = GitCanOperate() && hasMessage && composeScope.Count > 0 && _gitHasRemote && !_gitIsDetached;
                ui.ForgeMenuRow(
                    Loc.Instance["git.dock.commitAndPush"],
                    GitDockSubmitCommitCommand(1),
                    disabled: !canCommitPush);

                ui.ForgeMenuDivider();
                ui.ForgeMenuRow(Loc.Instance["automations.banner.cancel"], GitDockCancelCommand);
            }
            else if (_gitDockMenuFrozenMode == GitDockMode.ConfirmingDiscard)
            {
                var confirmHasRename = GitScopeHasRename(_gitDiscardFrozenEntries);
                ui.ForgeMenuRow(
                    Loc.Instance["git.dock.discardStash"],
                    GitDockStashFromConfirmCommand,
                    disabled: !GitCanOperate() || _gitDiscardFrozenEntries.Count == 0 || confirmHasRename,
                    subtitle: confirmHasRename ? Loc.Instance["git.dock.stashRename"] : null);
                ui.ForgeMenuDivider();
                ui.ForgeMenuRow(Loc.Instance["automations.banner.cancel"], GitDockCancelCommand);
            }
            else
            {
                var pushEnabled = GitCanOperate() && _gitHasRemote && !_gitIsDetached && _gitAheadCount > 0;
                var pushLabel = _gitHasUpstream ? GetCachedPushLabel() : Loc.Instance["git.ship.publish"];
                ui.ForgeMenuRow(
                    pushLabel,
                    GitPushActionCommand,
                    disabled: !pushEnabled,
                    subtitle: pushEnabled ? null : GetGitPushTooltip());

                var amendEnabled = GitCanOperate() && hasChanges && _gitAheadCount > 0 && scopeCount > 0;
                var amendReason = !hasChanges
                    ? Loc.Instance["changes.picker.uncommittedNone"]
                    : _gitAheadCount <= 0
                        ? Loc.Instance["git.dock.amendPublished"]
                        : null;
                ui.ForgeMenuRow(
                    Loc.Instance["git.dock.amend"],
                    GitDockAmendCommand,
                    disabled: !amendEnabled,
                    subtitle: amendEnabled ? null : amendReason);

                var stashEnabled = GitCanOperate() && hasChanges && !hasRename && scopeCount > 0;
                var stashReason = !hasChanges
                    ? Loc.Instance["changes.picker.uncommittedNone"]
                    : hasRename
                        ? Loc.Instance["git.dock.stashRename"]
                        : null;
                var stashLabel = PartialStashLabel(partial, scopeCount);
                ui.ForgeMenuRow(
                    stashLabel,
                    GitDockStashCommand,
                    disabled: !stashEnabled,
                    subtitle: stashEnabled ? null : stashReason);

                var discardEnabled = GitCanOperate() && hasChanges && _gitHeadShort.Length > 0;
                var discardLabel = PartialDiscardLabel(partial, scopeCount);
                ui.ForgeMenuRow(
                    discardLabel,
                    GitDockBeginDiscardCommand,
                    disabled: !discardEnabled,
                    subtitle: discardEnabled || hasChanges ? null : Loc.Instance["changes.picker.uncommittedNone"]);

                ui.ForgeMenuDivider();

                var canCompose = CanComposePullRequest();
                var composeReason = _activeLiveSessionReadOnly
                    ? "当前会话为只读视图"
                    : !_gitHasRemote
                        ? Loc.Instance["git.ship.noRemote"]
                        : !_gitHasUpstream
                            ? Loc.Instance["git.ship.publishFirst"]
                            : _gitDefaultBranch.Length == 0
                                ? Loc.Instance["git.ship.noDefaultBranch"]
                                : null;
                ui.ForgeMenuRow(
                    Loc.Instance["git.ship.compose"],
                    GitDockOpenPullRequestCommand,
                    disabled: !canCompose,
                    subtitle: canCompose ? null : composeReason);

                if (_gitLabAvailable)
                {
                    ui.ForgeMenuRow(
                        Loc.Instance["git.ship.composeMergeRequest"],
                        GitDockComposeMergeRequestCommand,
                        disabled: !canCompose,
                        subtitle: canCompose ? null : composeReason);
                }

                var canMerge = GitCanOperate() && _gitDefaultBranch.Length > 0 && !isDefaultBranch && !_gitIsDetached;
                var mergeReason = _gitDefaultBranch.Length == 0
                    ? Loc.Instance["git.ship.noDefaultBranch"]
                    : isDefaultBranch
                        ? _gitOnBranchReasonCache
                        : null;
                ui.ForgeMenuRow(
                    _gitMergeLocalLabelCache,
                    GitDockMergeLocallyCommand,
                    disabled: !canMerge,
                    subtitle: canMerge ? null : mergeReason);

                if (_gitPullRequest is { State: GhPullRequestState.Open, IsDraft: true })
                {
                    var canChange = CanChangeGitPullRequestState();
                    ui.ForgeMenuRow(
                        Loc.Instance["git.ship.ready"],
                        GitDockMarkPullRequestReadyCommand,
                        disabled: !canChange,
                        subtitle: canChange ? null : "正在执行 Git 操作");
                }

                if (_gitPullRequest is { State: GhPullRequestState.Closed })
                {
                    var canChange = CanChangeGitPullRequestState();
                    ui.ForgeMenuRow(
                        Loc.Instance["git.ship.reopen"],
                        GitDockReopenPullRequestCommand,
                        disabled: !canChange,
                        subtitle: canChange ? null : "正在执行 Git 操作");
                }

                var canDeleteRemote = GitCanOperate() && _gitHasRemote && _gitHasUpstream && !_gitIsDetached && !isDefaultBranch;
                ui.ForgeMenuRow(
                    Loc.Instance["git.ship.deleteRemote"],
                    GitDockDeleteRemoteBranchCommand,
                    disabled: !canDeleteRemote,
                    subtitle: canDeleteRemote ? null : Loc.Instance["git.ship.deleteRemoteNotYet"]);
            }
        }
    }

    private void RenderParityRightBottomPane(Ui<Command> ui, ForgePalette p, long? dragRegionKey = null, bool inDrawer = false)
    {
        NormalizeRightBottomActiveTab();
        _rightBottomTabSpecBuffer.Clear();
        for (var i = 0; i < _rightBottomTabOrder.Count; i++)
        {
            var page = _rightBottomTabOrder[i];
            if (_floatedRightBottomPages[page])
            {
                continue;
            }

            _rightBottomTabSpecBuffer.Add(new ForgeChromeTabSpec<Command>(
                Id: RightBottomTabId(page),
                Title: RightBottomTabTitle(page),
                IsActive: _rightBottomTabIndex == page,
                OnSelect: SelectRightBottomTabCommand(page),
                CanClose: false,
                OnContextMenu: OpenRightBottomTabContextMenuCommand(page),
                DragKey: RightBottomTabDragKey(page)));
        }

        RefreshRightBottomTabOverflow();
        var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;
        var isRightBottomTabDrag = ActiveTabDragGroup == TabDragGroup.RightBottom;
        using (ui.BeginForgeChromeTabStrip(_rightBottomTabSpecBuffer, ForgeIcons.Close, "右侧底部标签",
            onDropTabLane: isRegionDrag ? null : DropRightBottomTabCommand,
            draggedTabKey: isRightBottomTabDrag ? Drag.Payload : null,
            dragRegionKey: dragRegionKey,
            dropGapId: "right_bottom_tab_drop_gap",
            id: "right_bottom_tab_strip",
            laneId: "right_bottom_tab_strip_lane",
            onResize: RightBottomTabStripResizedCommand))
        {
            EmitRightBottomOverflowActions(ui, p);
            ui.ForgeIconButton(_rightPinned ? ForgeIcons.PinSolid : ForgeIcons.Pin, Loc.Instance["workbench.autoHide"], ToggleRightPinCommand, size: ForgeIconButtonSize.Medium, tooltip: Loc.Instance["workbench.autoHide"]);
            if (!inDrawer)
            {
                ui.ForgeIconButton(_rightBottomMinimized ? ForgeIcons.Restore : ForgeIcons.Minimize, _rightBottomMinimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"], ToggleRightBottomMinimizeCommand, size: ForgeIconButtonSize.Medium, tooltip: _rightBottomMinimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"]);
            }

            if (!inDrawer)
            {
                ui.ForgeIconButton(ForgeIcons.WindowExternal, Loc.Instance["workbench.float"], FloatRightBottomActivePageCommand, size: ForgeIconButtonSize.Medium, tooltip: Loc.Instance["workbench.float"]);
            }

            RenderRightBottomTabContextMenu(ui);
        }

        if (_rightBottomMinimized || _rightBottomTabIndex < 0)
        {
            return;
        }

        if (_rightBottomTabIndex == 0)
        {
            RenderTodoPanelContent(ui, p);
        }
        else if (_rightBottomTabIndex == 1)
        {
            RenderReviewPanelContent(ui, p);
        }
        else
        {
            RenderSpecsPanelContent(ui, p);
        }
    }

    private void RenderRightBottomTabContextMenu(Ui<Command> ui)
    {
        var page = _rightBottomContextTabPage;
        if (page < 0 || page >= _floatedRightBottomPages.Length || _floatedRightBottomPages[page])
        {
            return;
        }

        using (ui.ForgeContextMenu(DismissRightBottomTabContextMenuCommand, minWidth: 180f, maxWidth: 260f, id: "right_bottom_tab_ctx_menu"))
        {
            ui.ForgeMenuRow(
                Loc.Instance["workbench.float"],
                FloatRightBottomTabFromMenuCommand(page));
        }
    }

    // ─── Command Palette Overlay (opened from TitleBar Search icon) ───────
    private void RenderCommandPaletteModal(Ui<Command> ui, ForgePalette p) =>
        RenderParityCommandPaletteModal(ui, p);

    // Internal test helpers for Milestone A verification
    internal bool IsRightPinnedForTest => _rightPinned;
    internal bool IsPanelFloatedForTest(ForgeDockPanelKind kind) => kind switch
    {
        ForgeDockPanelKind.RightTop => !AnyDockedRightTopPage,
        ForgeDockPanelKind.RightBottom => !AnyDockedRightBottomPage,
        _ => false,
    };
    internal void SetThemeForTest(bool dark) => SetTheme(dark ? 1 : 0);
    internal void InjectStressForTest(int count = 100_000) => InjectStressRows(count);
    internal void ToggleLeftSidebarForTest() => _showLeftSidebar = !_showLeftSidebar;
    internal void ToggleRightInspectorForTest() => _showRightInspector = !_showRightInspector;
    internal void ToggleBottomDockForTest() => _showBottomDock = !_showBottomDock;
    internal void DockPanelBackForTest(ForgeDockPanelKind kind) => DockPanelBack((int)kind);
}
