using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.Logging;
using Forge.Workspace;
using Forge.App.Backend;
using Forge.App.Models;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private enum SidebarAction
    {
        NewSession,
        ForkWorkspace,
        LinkWorkspace,
        RenameProject,
        Reveal,
        OpenInVsCode,
        CloseProject,
        MergeBack,
        Sync,
        AbortMerge,
        RenameBranch,
        RemoveWorkspace,
        RestoreWorkspace,
        RenameSession,
        ForkSession,
        ArchiveSession,
        RestoreSession,
        RemoveSession,
        PairRemote,
    }

    private enum SidebarDialogKind
    {
        None,
        Message,
        ConfirmCloseProject,
        ConfirmRemoveSession,
        ConfirmRemoveWorkspace,
        ConfirmMerge,
        ConfirmRenameBranchUpstream,
        ConfirmLinkDetached,
        ConfirmPushFork,
        MergeConflictChoice,
        MergeOfferRemove,
        NewWorkspace,
        ForkWorkspace,
        RenameBranch,
        RenameProject,
        RenameSession,
        PairProjectRemoteChoice,
        PairProjectRemote,
        PairProjectRemoteName,
        PairProjectRemoteVisibility,
        LinkWorkspace,
    }

    private SidebarDialogKind _sidebarDialog;
    private string _sidebarDialogKey = string.Empty;
    private string _sidebarDialogTitle = string.Empty;
    private string _sidebarDialogMessage = string.Empty;
    private string _sidebarDialogError = string.Empty;
    private string _sidebarDialogBranchText = string.Empty;
    private bool _sidebarDialogBusy;
    private bool _sidebarDialogCheck;
    private bool _sidebarDialogCheckDisabled;
    private string _sidebarDialogCheckReason = string.Empty;
    private string _sidebarDialogCheckLabel = string.Empty;
    private string _sidebarDialogActiveSessionTitle = string.Empty;
    private string _sidebarDialogPrimaryLabel = string.Empty;
    private string _sidebarDialogCancelLabel = string.Empty;
    private CancellationTokenSource? _sidebarDialogCts;
    private readonly List<ForgeGuardReason> _sidebarRemovalGuard = [];
    private bool _sidebarRemovalMissing;
    private string _sidebarRemovalBranch = string.Empty;
    private string _sidebarRemovalBaseBranch = string.Empty;
    private ProjectInfo? _sidebarRemovalProject;
    private string _sidebarRemovalDirectory = string.Empty;
    private bool _sidebarRemovalFromMergeOffer;
    private ProjectInfo? _sidebarPendingPushProject;
    private string _sidebarPendingPushForkBranch = string.Empty;
    private string _sidebarPendingPushTitle = string.Empty;
    private readonly TextEditor _sidebarDialogInput = new() { Multiline = false };
    private readonly List<ForgeLinkableWorkspace> _sidebarLinkCandidates = [];
    private readonly List<string> _sidebarLinkCandidateIds = [];
    private readonly List<string> _sidebarLinkCandidateLabels = [];
    private int _sidebarLinkSelectedIndex = -1;
    private readonly List<ForgeBranchChoice> _sidebarWorkspaceBranches = [];
    private readonly List<string> _sidebarWorkspaceBranchLabels = [];
    private readonly List<string> _sidebarWorkspaceBranchRowIds = [];
    private readonly List<string> _sidebarWorkspaceBranchShortNames = [];
    private readonly List<string> _sidebarWorkspaceBranchRemoteNames = [];
    private readonly List<string> _sidebarWorkspaceRemoteHeaderIds = [];
    private readonly TextEditor _sidebarWorkspaceBranchSearch = new() { Multiline = false };
    private string _sidebarWorkspaceBranchSearchText = string.Empty;
    private int _sidebarWorkspaceBranchIndex = -1;
    private bool _sidebarBranchMenuOpen;
    private bool _sidebarWorkspaceBranchesLoading;
    private string _sidebarPairName = string.Empty;
    private string _sidebarForkSourceBranch = string.Empty;
    private string _sidebarForkStartCommit = string.Empty;
    private int _sidebarForkUncommitted;
    private bool _sidebarForkSparse;
    private ForgeMergePreview? _sidebarPendingMergePreview;
    private ProjectInfo? _sidebarPendingMergeProject;
    private string _sidebarPendingMergeForkDirectory = string.Empty;
    private string _sidebarForkSourceSessionId = string.Empty;
    private string _sidebarForkSourceSessionTitle = string.Empty;
    private bool _sidebarSparseEnabled;
    private bool _sidebarSparseLoading;
    private string _sidebarSparseError = string.Empty;
    private readonly List<string> _sidebarSparseDirectories = [];
    private readonly List<bool> _sidebarSparseSelected = [];
    private readonly List<string> _sidebarSparseIds = [];
    private string _sidebarWorkspaceHint = string.Empty;
    private SidebarNameState _sidebarNameState = SidebarNameState.Pending;
    private int _sidebarNameValidationGeneration;
    private int _sidebarSparseGeneration;
    private long _sidebarDialogAsyncGeneration;
    private long _sidebarReloadGeneration;

    private enum SidebarNameState
    {
        Pending,
        Required,
        Invalid,
        Taken,
        Unverified,
        Ok,
    }
    private bool _leftProjectCanMinimize = true;
    private bool _leftGeneralCanMinimize = true;

    private bool _activeLiveSessionReadOnly;

    private void RefreshLeftMinimizeStates()
    {
        var projectHasPeer = !_leftGeneralMinimized;
        if (_leftProjectMinimized && !projectHasPeer)
        {
            _leftProjectMinimized = false;
        }

        _leftProjectCanMinimize = _leftProjectMinimized || projectHasPeer;

        var generalHasPeer = !_leftProjectMinimized;
        if (_leftGeneralMinimized && !generalHasPeer)
        {
            _leftGeneralMinimized = false;
        }

        _leftGeneralCanMinimize = _leftGeneralMinimized || generalHasPeer;
    }

    internal bool IsLeftPinnedForTest => _leftPinned;
    internal bool IsLeftProjectMinimizedForTest => _leftProjectMinimized;
    internal bool IsLeftGeneralMinimizedForTest => _leftGeneralMinimized;
    internal int LeftDrawerPanelForTest => _leftDrawerPanel;
    internal int SidebarProjectRowCountForTest => _sidebarProjectRows.Count;
    internal int SidebarGeneralRowCountForTest => _sidebarGeneralRows.Count;
    internal bool IsSidebarNodeExpandedForTest(string key) => FindSidebarNode(key) is { } node && IsSidebarNodeExpanded(node);
    internal string? SidebarNodeTitleForTest(string key) => FindSidebarNode(key)?.Title;

    internal void SeedSidebarProjectSessionTreeForTest()
    {
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var project = new ProjectInfo("verify-project", "Verify Project", "verify-project-root", ProjectKind.Repository, 0, at);
        var root = new SessionInfo("verify-root", project.RootPath, "Verify Main Session", at)
        {
            ProjectId = project.Id,
            WorktreePath = project.RootPath,
            Status = SessionStatus.Active,
            LastActiveAt = at,
        };
        var child = new SessionInfo("verify-child", project.RootPath, "Verify Sub Session", at)
        {
            ProjectId = project.Id,
            WorktreePath = project.RootPath,
            ParentSessionId = root.Id,
            AgentKind = "verify-child",
            AgentId = "Worker-3",
            Status = SessionStatus.Active,
            LastActiveAt = at,
        };
        var snapshot = new ForgeProjectSnapshot(
            project,
            [root, child],
            [],
            IsRepository: false,
            NeedsRemote: false,
            DefaultBranch: null,
            HasVsCode: false,
            EmptySidebarSessionDirectories);
        RefreshSidebarProjectAndSessionLists([snapshot]);
    }

    internal void SeedSidebarBranchActionsForTest()
    {
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var project = new ProjectInfo("verify-branch-project", "Verify Branch Project", "verify-branch-root", ProjectKind.Repository, 0, at);
        var snapshot = new ForgeProjectSnapshot(
            project,
            [],
            [
                new ForgeWorktreeSnapshot(project.RootPath, "main", IsMainCheckout: true, ForgeTreeRowMark.None, null, GitHeadKind.Branch, false, false, false),
                new ForgeWorktreeSnapshot("verify-branch-linked", "forge/fork-a", IsMainCheckout: false, ForgeTreeRowMark.None, null, GitHeadKind.Branch, false, false, false),
                new ForgeWorktreeSnapshot("verify-branch-detached", "forge/detached", IsMainCheckout: false, ForgeTreeRowMark.None, null, GitHeadKind.Detached, false, false, false),
                new ForgeWorktreeSnapshot("verify-branch-missing", "forge/missing", IsMainCheckout: false, ForgeTreeRowMark.Missing, null, GitHeadKind.Branch, false, false, false),
            ],
            IsRepository: true,
            NeedsRemote: false,
            DefaultBranch: "main",
            HasVsCode: false,
            EmptySidebarSessionDirectories);
        RefreshSidebarProjectAndSessionLists([snapshot]);
    }

    internal (bool ForkShown, bool ForkDisabled, string ForkTooltip, bool NewSessionDisabled, string NewSessionTooltip) SidebarBranchActionsForTest(string key)
    {
        if (FindSidebarNode(key) is not { } node)
        {
            return (false, false, string.Empty, false, string.Empty);
        }

        var actions = SidebarBranchActionState(node);
        return (actions.ForkShown, actions.ForkDisabled, actions.ForkTooltip, actions.NewSessionDisabled, actions.NewSessionTooltip);
    }

    internal string SidebarDialogForTest => _sidebarDialog.ToString();

    internal string SidebarDialogTitleForTest => _sidebarDialogTitle;

    internal void DismissSidebarDialogForTest() => CloseSidebarDialogCore();

    internal double LeftSplitRatioForTest => _leftSplitRatio;

    private void RefreshSidebarFromModel() => RebuildSidebarRows();

    private void ClearSidebarMenus()
    {
        _sidebarContextRowKey = null;
        _sidebarContextBusyReason = null;
    }

    private SidebarNode? FindSidebarNodeBySessionId(string sessionId)
    {
        foreach (var node in _sidebarNodesByKey.Values)
        {
            if (node.Kind == SidebarNodeKind.Session && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal))
            {
                return node;
            }
        }

        return null;
    }

    private bool SidebarNodeIsConflicted(SidebarNode node) =>
        node.IsConflicted
        || (node.DirectoryKey.Length > 0 && _sidebarConflictedDirectories.Contains(node.DirectoryKey));

    private static bool SidebarNodeInGeneralPanel(SidebarNode node) =>
        (node.LiveProject?.Kind == ProjectKind.General
            && node.Kind is SidebarNodeKind.Project or SidebarNodeKind.Session or SidebarNodeKind.SubAgent or SidebarNodeKind.History);

    private void SetSidebarNodePanelStatus(SidebarNode node, string message)
    {
        if (SidebarNodeInGeneralPanel(node))
        {
            _sidebarGeneralStatus = message;
        }
        else
        {
            _sidebarProjectStatus = message;
        }
    }

    private string? SidebarSelectedKey(int panelIndex) =>
        panelIndex == 1 ? _sidebarGeneralSelectedKey : _sidebarProjectSelectedKey;

    private void SetSidebarSelectedKey(int panelIndex, string? key)
    {
        if (panelIndex == 1)
        {
            _sidebarGeneralSelectedKey = key;
        }
        else
        {
            _sidebarProjectSelectedKey = key;
        }
    }

    [Command]
    private void ClearSidebarSelection(int panelIndex) => SetSidebarSelectedKey(panelIndex, null);

    private void SyncSidebarSelectionToActiveSessionIfChanged()
    {
        var activeId = CurrentActiveSidebarSessionId();
        if (string.Equals(_sidebarSyncedActiveSessionId, activeId, StringComparison.Ordinal))
        {
            return;
        }

        _sidebarSyncedActiveSessionId = activeId;
        _sidebarProjectSelectedKey = null;
        _sidebarGeneralSelectedKey = null;
        if (activeId.Length == 0)
        {
            return;
        }

        SidebarNode? target = null;
        foreach (var node in _sidebarNodesByKey.Values)
        {
            if (node.Kind != SidebarNodeKind.Session || !string.Equals(node.SessionId, activeId, StringComparison.Ordinal))
            {
                continue;
            }

            if (node.SessionStatus == SessionStatus.Active || target is null)
            {
                target = node;
                if (node.SessionStatus == SessionStatus.Active)
                {
                    break;
                }
            }
        }

        if (target is not null)
        {
            SetSidebarSelectedKey(target.PanelIndex, target.Key);
        }
    }

    [Command]
    private void SidebarRowKey(int panelAndCode, int rowIndex)
    {
        var panelIndex = (panelAndCode >> 4) & 1;
        var code = panelAndCode & 15;
        var rows = panelIndex == 1 ? _sidebarGeneralRows : _sidebarProjectRows;
        if (code == 4)
        {
            if ((uint)rowIndex < (uint)rows.Count)
            {
                ActivateSidebarRow(rows[rowIndex].Key);
            }

            return;
        }

        if (code == 5)
        {
            SetSidebarSelectedKey(panelIndex, null);
            return;
        }

        if (rows.Count == 0)
        {
            return;
        }

        var currentKey = SidebarSelectedKey(panelIndex);
        var currentIndex = -1;
        if (currentKey is not null)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (string.Equals(rows[i].Key, currentKey, StringComparison.Ordinal))
                {
                    currentIndex = i;
                    break;
                }
            }
        }

        var pageRows = Math.Max(1, panelIndex == 1 ? _sidebarGeneralPageRows : _sidebarProjectPageRows);
        int target;
        if (currentIndex < 0)
        {
            target = code == 0 ? rows.Count - 1 : 0;
        }
        else
        {
            target = code switch
            {
                0 => Math.Max(0, currentIndex - 1),
                1 => Math.Min(rows.Count - 1, currentIndex + 1),
                2 => 0,
                3 => rows.Count - 1,
                6 => Math.Max(0, currentIndex - pageRows),
                7 => Math.Min(rows.Count - 1, currentIndex + pageRows),
                _ => currentIndex,
            };
        }

        var rowKey = rows[target].Key;
        var rowId = SidebarRowElementId(rowKey);
        SetSidebarSelectedKey(panelIndex, rowKey);
        Focus(rowId);
        ScrollIntoView(rowId);
    }

    [Command]
    private void NewRegularChat() => CreateLiveRegularChat();

    [Command]
    private void SelectRegularChat(int index)
    {
        if (index < 0 || index >= _regularChats.Count)
        {
            return;
        }

        ClearSidebarMenus();
        if (_regularChats[index].LiveSession is { } live)
        {
            OpenLiveSidebarSession(live);
        }
    }

    [Command]
    private void ToggleLeftPin()
    {
        _leftPinned = !_leftPinned;
        _leftDrawerPanel = -1;
        ClearSidebarMenus();
        RefreshLeftMinimizeStates();
        _statusMessage = _leftPinned ? "已固定左侧面板" : "左侧面板已切换为自动隐藏停靠条";
    }

    [Command]
    private void ToggleLeftProjectMinimize()
    {
        if (!_leftProjectCanMinimize)
        {
            return;
        }

        _leftProjectMinimized = !_leftProjectMinimized;
        RefreshLeftMinimizeStates();
        ClearSidebarMenus();
    }

    [Command]
    private void ToggleLeftGeneralMinimize()
    {
        if (!_leftGeneralCanMinimize)
        {
            return;
        }

        _leftGeneralMinimized = !_leftGeneralMinimized;
        RefreshLeftMinimizeStates();
        ClearSidebarMenus();
    }

    [Command]
    private void ToggleLeftDrawer(int panelIndex)
    {
        if (_leftPinned || panelIndex is not (0 or 1))
        {
            return;
        }

        ClearSidebarMenus();
        if (_leftDrawerPanel == panelIndex)
        {
            _leftDrawerPanel = -1;
            return;
        }

        if (panelIndex == 0)
        {
            if (_leftProjectMinimized)
            {
                _leftProjectMinimized = false;
                RefreshLeftMinimizeStates();
            }
        }
        else if (_leftGeneralMinimized)
        {
            _leftGeneralMinimized = false;
            RefreshLeftMinimizeStates();
        }

        _leftDrawerPanel = panelIndex;
        Focus("sidebar_drawer");
    }

    [Command]
    private void DismissLeftDrawer()
    {
        if (FocusIsIn(SidebarStripTabIds[0]) || FocusIsIn(SidebarStripTabIds[1]))
        {
            return;
        }

        _leftDrawerPanel = -1;
        ClearSidebarMenus();
    }

    [Command]
    private void DismissLeftDrawerIfOpen()
    {
        if (_leftPinned || _leftDrawerPanel < 0)
        {
            return;
        }

        _leftDrawerPanel = -1;
        ClearSidebarMenus();
    }

    [Command]
    private void DragLeftDrawerSplitter()
    {
        if (_splitterLeftDrawerDrag.Phase == DragPhase.Down)
        {
            _dragStartSidebarWidth = _sidebarWidth;
            return;
        }

        if (_splitterLeftDrawerDrag.Phase != DragPhase.Move)
        {
            return;
        }

        const float collapseOvershoot = 0.5f;
        var deltaX = _splitterLeftDrawerDrag.WindowPoint.X - _splitterLeftDrawerDrag.StartWindowPoint.X;
        var deltaWidth = LeftRegionOnRightEdge() ? -deltaX : deltaX;
        var desired = _dragStartSidebarWidth + deltaWidth;
        if (desired < SidebarMinWidth - (collapseOvershoot * SidebarMinWidth))
        {
            _leftDrawerPanel = -1;
            ClearSidebarMenus();
            return;
        }

        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var maxWidth = MathF.Max(SidebarMinWidth, MathF.Min(SidePanelMaxWidth, LeftDrawerAnchor(windowWidth).Available));
        _sidebarWidth = Math.Clamp(desired, SidebarMinWidth, maxWidth);
    }

    [Command]
    private void DragLeftSplitSplitter()
    {
        if (_splitterLeftSplitDrag.Phase == DragPhase.Down)
        {
            _dragStartLeftSplitRatio = _leftSplitRatio;
            return;
        }

        if (_splitterLeftSplitDrag.Phase != DragPhase.Move)
        {
            return;
        }

        var track = _lastLeftRegionHeight;
        if (track <= 2f * SidebarPanelMinHeight)
        {
            return;
        }

        var deltaY = _splitterLeftSplitDrag.WindowPoint.Y - _splitterLeftSplitDrag.StartWindowPoint.Y;
        var minimum = SidebarPanelMinHeight / track;
        _leftSplitRatio = Math.Clamp(_dragStartLeftSplitRatio + (deltaY / track), minimum, 1d - minimum);
    }

    [Command]
    private void RefreshProjectsTree()
    {
        ClearSidebarMenus();
        var preferred = _activeLiveSession?.Id;
        ReloadLiveSidebarAsync(preferred, openPreferred: false, "已刷新项目与会话树");
    }

    [Command]
    private void OpenSidebarRowContextMenu(string key)
    {
        if (FindSidebarNode(key) is not { } node || !SidebarNodeHasContextMenu(node))
        {
            return;
        }

        DismissAllContextMenus();
        _sidebarContextRowKey = key;
        _sidebarContextBusyReason = node.Kind switch
        {
            SidebarNodeKind.Session => SidebarSessionBusyReason(node),
            SidebarNodeKind.Worktree => SidebarBusyReason(node),
            _ => null,
        };
    }

    [Command]
    private void DismissSidebarRowContextMenu() => _sidebarContextRowKey = null;

    [Command]
    private void SidebarPlusClicked(string key) => RunSidebarAction(key, (int)SidebarAction.NewSession);

    [Command]
    private void ActivateSidebarRow(string key)
    {
        if (FindSidebarNode(key) is not { } node)
        {
            return;
        }

        SetSidebarSelectedKey(node.PanelIndex, node.Key);
        Focus(SidebarRowElementId(key));
        ClearSidebarMenus();
        if (node.Kind is SidebarNodeKind.Project or SidebarNodeKind.Worktree)
        {
            ShowHomePage(node.ProjectId);
            return;
        }

        if (node.Kind == SidebarNodeKind.SubAgent)
        {
            ActivateSidebarAgent(node);
            return;
        }

        if (node.Kind == SidebarNodeKind.Session)
        {
            if (node.LiveSession is { } live)
            {
                OpenLiveSidebarSession(live);
            }

            return;
        }

        if (node.HasToggle)
        {
            ToggleSidebarNode(node);
        }
    }

    [Command]
    private void ToggleSidebarNodeDisclosure(string key)
    {
        if (FindSidebarNode(key) is not { } node || !node.HasToggle)
        {
            return;
        }

        ClearSidebarMenus();
        ToggleSidebarNode(node);
    }

    private void ToggleSidebarNode(SidebarNode node)
    {
        if (!node.HasToggle)
        {
            return;
        }

        _sidebarExpanded[node.Key] = !IsSidebarNodeExpanded(node);
        RebuildSidebarRows();
    }

    private void ActivateSidebarAgent(SidebarNode node)
    {
        var parent = FindAnyLiveSidebarSessionById(node.AgentSessionId);
        if (parent is not null && !string.Equals(_activeLiveSession?.Id, parent.Id, StringComparison.Ordinal))
        {
            _pendingSidebarSubAgentNode = node;
            OpenLiveSidebarSession(parent);
            return;
        }

        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (string.Equals(sub.ParentSessionId, node.AgentSessionId, StringComparison.Ordinal)
                && (string.Equals(sub.AgentId, node.AgentId, StringComparison.Ordinal)
                    || string.Equals(sub.ChildSessionId, node.ChildSessionId, StringComparison.Ordinal)))
            {
                EnsureSubAgentHistoryLoaded(sub);
                OpenSubAgentTab(sub, reveal: true);
                RefreshLiveSidebarTree();
                return;
            }
        }

        if (EnsureSubAgentForSidebarNode(node) is { } created)
        {
            EnsureSubAgentHistoryLoaded(created);
            OpenSubAgentTab(created, reveal: true);
            RefreshLiveSidebarTree();
        }
    }

    private SessionInfo? FindLiveSessionById(string sessionId)
    {
        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                return _liveSessions[i];
            }
        }

        return null;
    }

    [Command]
    private void OpenRenameSidebarNodeModal(string key)
    {
        if (FindSidebarNode(key) is not { } node)
        {
            return;
        }

        StartSidebarRenameDialog(node);
    }

    private void StartSidebarRenameDialog(SidebarNode node)
    {
        if (node.Kind == SidebarNodeKind.Project)
        {
            if (node.LiveProject is null)
            {
                return;
            }

            OpenSidebarDialog(
                SidebarDialogKind.RenameProject,
                node.Key,
                Loc.Instance["project.renameProjectTitle"],
                string.Empty,
                node.FullTitle.Length > 0 ? node.FullTitle : node.Title,
                check: false);
            return;
        }

        if (node.Kind != SidebarNodeKind.Session || node.SessionStatus == SessionStatus.Deleted)
        {
            return;
        }

        OpenSidebarDialog(
            SidebarDialogKind.RenameSession,
            node.Key,
            Loc.Instance["project.renameSessionTitle"],
            string.Empty,
            node.FullTitle.Length > 0 ? node.FullTitle : node.Title,
            check: false);
    }

    private void OpenSidebarDialog(
        SidebarDialogKind kind,
        string key,
        string title,
        string message,
        string inputText,
        bool check,
        string? branchText = null,
        bool checkDisabled = false,
        string? checkReason = null,
        string? activeSessionTitle = null)
    {
        ClearSidebarMenus();
        CancelSidebarDialogToken();
        _sidebarDialog = kind;
        _sidebarDialogKey = key;
        _sidebarDialogTitle = title;
        _sidebarDialogMessage = message;
        _sidebarDialogError = string.Empty;
        _sidebarDialogBusy = false;
        _sidebarDialogCheck = check && !checkDisabled;
        _sidebarDialogCheckDisabled = checkDisabled;
        _sidebarDialogCheckReason = checkReason ?? string.Empty;
        _sidebarDialogActiveSessionTitle = activeSessionTitle ?? string.Empty;
        _sidebarDialogBranchText = branchText ?? string.Empty;
        _sidebarDialogCheckLabel = branchText is { Length: > 0 } ? ForgeSidebarText.RemoveBranchOption(branchText) : string.Empty;
        _sidebarDialogPrimaryLabel = activeSessionTitle is { Length: > 0 } ? ForgeSidebarText.RemoveArchiveAndRemove(activeSessionTitle) : string.Empty;
        _sidebarDialogCancelLabel = string.Empty;
        _sidebarDialogInput.SetText(inputText);
        if (kind is SidebarDialogKind.NewWorkspace
            or SidebarDialogKind.ForkWorkspace
            or SidebarDialogKind.RenameBranch
            or SidebarDialogKind.RenameProject
            or SidebarDialogKind.RenameSession
            or SidebarDialogKind.PairProjectRemote
            or SidebarDialogKind.PairProjectRemoteName)
        {
            Focus("sidebar_dialog_input");
            if (kind != SidebarDialogKind.ForkWorkspace)
            {
                SelectAllText("sidebar_dialog_input");
            }
        }

        _sidebarBranchMenuOpen = false;
        _sidebarWorkspaceBranches.Clear();
        _sidebarWorkspaceBranchLabels.Clear();
        _sidebarWorkspaceBranchRowIds.Clear();
        _sidebarWorkspaceBranchShortNames.Clear();
        _sidebarWorkspaceBranchRemoteNames.Clear();
        _sidebarWorkspaceRemoteHeaderIds.Clear();
        _sidebarWorkspaceBranchSearchText = string.Empty;
        _sidebarWorkspaceBranchSearch.SetText(string.Empty);
        _sidebarWorkspaceBranchIndex = -1;
        _sidebarWorkspaceBranchesLoading = false;
        _sidebarSparseEnabled = false;
        _sidebarSparseLoading = false;
        _sidebarSparseError = string.Empty;
        _sidebarSparseDirectories.Clear();
        _sidebarSparseSelected.Clear();
        _sidebarSparseIds.Clear();
        _sidebarWorkspaceHint = string.Empty;
        _sidebarNameState = SidebarNameState.Pending;
        var generation = Interlocked.Increment(ref _sidebarDialogAsyncGeneration);
        Interlocked.Increment(ref _sidebarNameValidationGeneration);
        Interlocked.Increment(ref _sidebarSparseGeneration);
        if (kind == SidebarDialogKind.LinkWorkspace)
        {
            _sidebarLinkCandidates.Clear();
            _sidebarLinkCandidateIds.Clear();
            _sidebarLinkCandidateLabels.Clear();
            _sidebarLinkSelectedIndex = -1;
        }
        else if (kind == SidebarDialogKind.NewWorkspace)
        {
            if (FindSidebarNode(key) is { LiveProject: { } project })
            {
                _sidebarWorkspaceBranchesLoading = true;
                _sidebarWorkspaceHint = ForgeSidebarText.NewBranchLoading();
                StartLoadSidebarWorkspaceBranches(key, project, generation, null);
            }
            else if (FindSidebarNode(key) is { } demoNode)
            {
                var initial = string.IsNullOrWhiteSpace(demoNode.DefaultBranch) ? "main" : demoNode.DefaultBranch!;
                AddSidebarWorkspaceBranch(new ForgeBranchChoice(initial, "refs/heads/" + initial, false, true));
                _sidebarWorkspaceBranchIndex = 0;
                ValidateSidebarWorkspaceName();
            }
        }
    }

    private void AddSidebarWorkspaceBranch(ForgeBranchChoice branch)
    {
        var slash = branch.IsRemote ? branch.Name.IndexOf('/', StringComparison.Ordinal) : -1;
        _sidebarWorkspaceBranchLabels.Add(branch.Name);
        _sidebarWorkspaceBranchRowIds.Add("sidebar_workspace_branch_" + _sidebarWorkspaceBranches.Count.ToString(CultureInfo.InvariantCulture));
        _sidebarWorkspaceBranchShortNames.Add(slash > 0 ? branch.Name[(slash + 1)..] : branch.Name);
        _sidebarWorkspaceBranchRemoteNames.Add(slash > 0 ? branch.Name[..slash] : string.Empty);
        _sidebarWorkspaceRemoteHeaderIds.Add("sidebar_workspace_remote_header_" + _sidebarWorkspaceBranches.Count.ToString(CultureInfo.InvariantCulture));
        _sidebarWorkspaceBranches.Add(branch);
    }

    private void StartLoadSidebarWorkspaceBranches(string key, ProjectInfo project, long generation, string? preferredRef)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var list = await _backend!.LoadNewWorkspaceBranchesAsync(project).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (generation != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                        || _sidebarDialog != SidebarDialogKind.NewWorkspace
                        || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _sidebarWorkspaceBranchesLoading = false;
                    _sidebarWorkspaceBranches.Clear();
                    _sidebarWorkspaceBranchLabels.Clear();
                    _sidebarWorkspaceBranchRowIds.Clear();
                    _sidebarWorkspaceBranchShortNames.Clear();
                    _sidebarWorkspaceBranchRemoteNames.Clear();
                    _sidebarWorkspaceRemoteHeaderIds.Clear();
                    for (var i = 0; i < list.Branches.Count; i++)
                    {
                        AddSidebarWorkspaceBranch(list.Branches[i]);
                    }

                    var selected = RestoreSidebarWorkspaceBranchIndex(preferredRef, list.DefaultBranch);
                    _sidebarWorkspaceBranchIndex = selected;
                    if (_sidebarSparseEnabled && selected >= 0)
                    {
                        StartLoadSidebarSparseDirectories();
                    }
                    else
                    {
                        ValidateSidebarWorkspaceName();
                    }
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"could not load new-workspace branches: {exception.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (generation != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                        || _sidebarDialog != SidebarDialogKind.NewWorkspace
                        || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _sidebarWorkspaceBranchesLoading = false;
                    if (_sidebarWorkspaceBranches.Count == 0)
                    {
                        _sidebarWorkspaceBranchIndex = -1;
                        _sidebarWorkspaceHint = ForgeSidebarText.NewBranchNoBase();
                    }

                    UpdateSidebarWorkspaceHint();
                });
            }
        });
    }

    private int RestoreSidebarWorkspaceBranchIndex(string? preferredRef, string? defaultBranch)
    {
        if (_sidebarWorkspaceBranches.Count == 0)
        {
            return -1;
        }

        if (!string.IsNullOrEmpty(preferredRef))
        {
            for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
            {
                if (string.Equals(_sidebarWorkspaceBranches[i].RefName, preferredRef, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        if (!string.IsNullOrEmpty(defaultBranch))
        {
            for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
            {
                if (_sidebarWorkspaceBranches[i].IsRemote
                    && string.Equals(_sidebarWorkspaceBranches[i].Name, defaultBranch, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
            {
                if (string.Equals(_sidebarWorkspaceBranches[i].Name, defaultBranch, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        return 0;
    }

    [Command]
    private void ToggleSidebarWorkspaceBranchMenu()
    {
        if (_sidebarDialog != SidebarDialogKind.NewWorkspace)
        {
            return;
        }

        _sidebarBranchMenuOpen = !_sidebarBranchMenuOpen;
    }

    [Command]
    private void DismissSidebarWorkspaceBranchMenu() => _sidebarBranchMenuOpen = false;

    [Command]
    private void SelectSidebarWorkspaceBranch(int index)
    {
        _sidebarBranchMenuOpen = false;
        if (index < 0 || index >= _sidebarWorkspaceBranches.Count)
        {
            return;
        }

        _sidebarWorkspaceBranchIndex = index;
        if (_sidebarSparseEnabled)
        {
            StartLoadSidebarSparseDirectories();
        }
        else
        {
            UpdateSidebarWorkspaceHint();
        }
    }

    [Command]
    private void ReloadSidebarWorkspaceBranches()
    {
        if (_backend is null
            || _sidebarDialog != SidebarDialogKind.NewWorkspace
            || FindSidebarNode(_sidebarDialogKey) is not { LiveProject: { } project })
        {
            return;
        }

        var preferred = _sidebarWorkspaceBranchIndex >= 0 && _sidebarWorkspaceBranchIndex < _sidebarWorkspaceBranches.Count
            ? _sidebarWorkspaceBranches[_sidebarWorkspaceBranchIndex].RefName
            : null;
        _sidebarWorkspaceBranchesLoading = true;
        UpdateSidebarWorkspaceHint();
        StartLoadSidebarWorkspaceBranches(
            _sidebarDialogKey,
            project,
            Interlocked.Read(ref _sidebarDialogAsyncGeneration),
            preferred);
    }

    [Command]
    private void SidebarWorkspaceBranchSearchChanged()
    {
        _sidebarWorkspaceBranchSearchText = _sidebarWorkspaceBranchSearch.Text.ToString().Trim();
    }

    [Command]
    private void SidebarWorkspaceNameChanged() => ScheduleSidebarWorkspaceNameValidation(immediate: false);

    [Command]
    private void ToggleSidebarWorkspaceSparse()
    {
        _sidebarSparseEnabled = !_sidebarSparseEnabled;
        if (_sidebarSparseEnabled)
        {
            StartLoadSidebarSparseDirectories();
        }
        else
        {
            Interlocked.Increment(ref _sidebarSparseGeneration);
            _sidebarSparseLoading = false;
            _sidebarSparseError = string.Empty;
            _sidebarSparseDirectories.Clear();
            _sidebarSparseSelected.Clear();
            _sidebarSparseIds.Clear();
            UpdateSidebarWorkspaceHint();
        }
    }

    [Command]
    private void ToggleSidebarWorkspaceSparseDirectory(int index)
    {
        if (index < 0 || index >= _sidebarSparseSelected.Count)
        {
            return;
        }

        _sidebarSparseSelected[index] = !_sidebarSparseSelected[index];
        UpdateSidebarWorkspaceHint();
    }

    [Command]
    private void ToggleSidebarWorkspaceRootSession()
    {
        _sidebarDialogCheck = !_sidebarDialogCheck;
    }

    private void StartLoadSidebarSparseDirectories()
    {
        var generation = Interlocked.Increment(ref _sidebarSparseGeneration);
        _sidebarSparseDirectories.Clear();
        _sidebarSparseSelected.Clear();
        _sidebarSparseIds.Clear();
        _sidebarSparseError = string.Empty;
        _sidebarSparseLoading = false;
        var branchIndex = _sidebarWorkspaceBranchIndex;
        if (branchIndex < 0 || branchIndex >= _sidebarWorkspaceBranches.Count)
        {
            UpdateSidebarWorkspaceHint();
            return;
        }

        var branch = _sidebarWorkspaceBranches[branchIndex];
        if (_backend is null || FindSidebarNode(_sidebarDialogKey) is not { LiveProject: { } project })
        {
            UpdateSidebarWorkspaceHint();
            return;
        }

        _sidebarSparseLoading = true;
        UpdateSidebarWorkspaceHint();
        var key = _sidebarDialogKey;
        var dialogGeneration = Interlocked.Read(ref _sidebarDialogAsyncGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                var directories = await _backend.LoadTopLevelDirectoriesAsync(project, branch.RefName).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (generation != Volatile.Read(ref _sidebarSparseGeneration)
                        || dialogGeneration != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                        || _sidebarDialog != SidebarDialogKind.NewWorkspace
                        || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _sidebarSparseLoading = false;
                    _sidebarSparseDirectories.Clear();
                    _sidebarSparseSelected.Clear();
                    _sidebarSparseIds.Clear();
                    for (var i = 0; i < directories.Count; i++)
                    {
                        _sidebarSparseDirectories.Add(directories[i]);
                        _sidebarSparseSelected.Add(false);
                        _sidebarSparseIds.Add("sidebar_sparse_dir_" + i.ToString(CultureInfo.InvariantCulture));
                    }

                    UpdateSidebarWorkspaceHint();
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"could not list top-level directories: {exception.Message}");
                EnqueueUiUpdate(() =>
                {
                    if (generation != Volatile.Read(ref _sidebarSparseGeneration)
                        || dialogGeneration != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                        || _sidebarDialog != SidebarDialogKind.NewWorkspace
                        || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _sidebarSparseLoading = false;
                    _sidebarSparseError = ForgeSidebarText.SparseLoadFailed(exception.Message);
                    UpdateSidebarWorkspaceHint();
                });
            }
        });
    }

    private void ScheduleSidebarWorkspaceNameValidation(bool immediate)
    {
        var generation = Interlocked.Increment(ref _sidebarNameValidationGeneration);
        var dialogGeneration = Interlocked.Read(ref _sidebarDialogAsyncGeneration);
        var key = _sidebarDialogKey;
        if (immediate || _backend is null)
        {
            ValidateSidebarWorkspaceNameCore(generation, dialogGeneration, key);
            return;
        }

        _sidebarNameState = SidebarNameState.Pending;
        UpdateSidebarWorkspaceHint();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"branch name validation delay failed: {exception.Message}");
                return;
            }

            if (generation != Volatile.Read(ref _sidebarNameValidationGeneration)
                || dialogGeneration != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                || _sidebarDialog != SidebarDialogKind.NewWorkspace
                || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
            {
                return;
            }

            EnqueueUiUpdate(() =>
            {
                if (generation != Volatile.Read(ref _sidebarNameValidationGeneration)
                    || dialogGeneration != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                    || _sidebarDialog != SidebarDialogKind.NewWorkspace
                    || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
                {
                    return;
                }

                ValidateSidebarWorkspaceNameCore(generation, dialogGeneration, key);
            });
        });
    }

    private void ValidateSidebarWorkspaceName()
    {
        ScheduleSidebarWorkspaceNameValidation(immediate: true);
    }

    private void ValidateSidebarWorkspaceNameCore(int generation, long dialogGeneration, string key)
    {
        if (_sidebarWorkspaceBranchesLoading)
        {
            _sidebarNameState = SidebarNameState.Pending;
            UpdateSidebarWorkspaceHint();
            return;
        }

        if (_sidebarWorkspaceBranchIndex < 0 || _sidebarWorkspaceBranchIndex >= _sidebarWorkspaceBranches.Count)
        {
            _sidebarNameState = SidebarNameState.Pending;
            UpdateSidebarWorkspaceHint();
            return;
        }

        var name = _sidebarDialogInput.Text.ToString().Trim();
        if (name.Length == 0)
        {
            _sidebarNameState = SidebarNameState.Required;
            UpdateSidebarWorkspaceHint();
            return;
        }

        for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
        {
            if (!_sidebarWorkspaceBranches[i].IsRemote
                && string.Equals(_sidebarWorkspaceBranches[i].Name, name, StringComparison.Ordinal))
            {
                _sidebarNameState = SidebarNameState.Taken;
                UpdateSidebarWorkspaceHint();
                return;
            }
        }

        if (_backend is null || FindSidebarNode(_sidebarDialogKey) is not { LiveProject: { } project })
        {
            _sidebarNameState = SidebarNameState.Ok;
            UpdateSidebarWorkspaceHint();
            return;
        }

        _sidebarNameState = SidebarNameState.Pending;
        UpdateSidebarWorkspaceHint();
        _ = Task.Run(async () =>
        {
            SidebarNameState state;
            try
            {
                state = await _backend.IsValidBranchNameAsync(project, name).ConfigureAwait(false)
                    ? SidebarNameState.Ok
                    : SidebarNameState.Invalid;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ForgeLog.Warn("tree", $"could not validate branch name: {exception.Message}");
                state = SidebarNameState.Unverified;
            }

            EnqueueUiUpdate(() =>
            {
                if (generation != Volatile.Read(ref _sidebarNameValidationGeneration)
                    || dialogGeneration != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                    || _sidebarDialog != SidebarDialogKind.NewWorkspace
                    || !string.Equals(_sidebarDialogKey, key, StringComparison.Ordinal))
                {
                    return;
                }

                _sidebarNameState = state;
                UpdateSidebarWorkspaceHint();
            });
        });
    }

    private void UpdateSidebarWorkspaceHint()
    {
        if (_sidebarDialog != SidebarDialogKind.NewWorkspace)
        {
            return;
        }

        if (_sidebarWorkspaceBranchesLoading)
        {
            _sidebarWorkspaceHint = ForgeSidebarText.NewBranchLoading();
            return;
        }

        if (_sidebarWorkspaceBranchIndex < 0 || _sidebarWorkspaceBranchIndex >= _sidebarWorkspaceBranches.Count)
        {
            _sidebarWorkspaceHint = ForgeSidebarText.NewBranchNoBase();
            return;
        }

        switch (_sidebarNameState)
        {
            case SidebarNameState.Required:
                _sidebarWorkspaceHint = ForgeSidebarText.NewBranchNameRequired();
                return;
            case SidebarNameState.Invalid:
                _sidebarWorkspaceHint = ForgeSidebarText.NewBranchNameInvalid();
                return;
            case SidebarNameState.Taken:
                _sidebarWorkspaceHint = ForgeSidebarText.NewBranchNameTaken();
                return;
        }

        if (_sidebarSparseEnabled)
        {
            if (_sidebarSparseLoading)
            {
                _sidebarWorkspaceHint = ForgeSidebarText.SparseLoading();
                return;
            }

            if (_sidebarSparseError.Length > 0)
            {
                _sidebarWorkspaceHint = _sidebarSparseError;
                return;
            }

            if (_sidebarSparseDirectories.Count == 0)
            {
                _sidebarWorkspaceHint = ForgeSidebarText.SparseNoDirectories();
                return;
            }

            var anySelected = false;
            for (var i = 0; i < _sidebarSparseSelected.Count; i++)
            {
                if (_sidebarSparseSelected[i])
                {
                    anySelected = true;
                    break;
                }
            }

            if (!anySelected)
            {
                _sidebarWorkspaceHint = ForgeSidebarText.SparseNoneSelected();
                return;
            }
        }

        _sidebarWorkspaceHint = string.Empty;
    }

    private bool SidebarWorkspaceCanConfirm()
    {
        if (_sidebarWorkspaceBranchesLoading || _sidebarWorkspaceBranchIndex < 0 || _sidebarWorkspaceBranchIndex >= _sidebarWorkspaceBranches.Count)
        {
            return false;
        }

        if (_sidebarNameState != SidebarNameState.Ok)
        {
            return false;
        }

        if (!_sidebarSparseEnabled)
        {
            return true;
        }

        if (_sidebarSparseLoading || _sidebarSparseError.Length > 0 || _sidebarSparseDirectories.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < _sidebarSparseSelected.Count; i++)
        {
            if (_sidebarSparseSelected[i])
            {
                return true;
            }
        }

        return false;
    }

    private void ShowSidebarMessage(string title, string message)
    {
        OpenSidebarDialog(SidebarDialogKind.Message, string.Empty, title, message, string.Empty, check: false);
    }

    private void CloseSidebarDialogCore()
    {
        CancelSidebarDialogToken();
        Interlocked.Increment(ref _sidebarDialogAsyncGeneration);
        Interlocked.Increment(ref _sidebarNameValidationGeneration);
        Interlocked.Increment(ref _sidebarSparseGeneration);
        _sidebarDialog = SidebarDialogKind.None;
        _sidebarDialogKey = string.Empty;
        _sidebarDialogTitle = string.Empty;
        _sidebarDialogMessage = string.Empty;
        _sidebarDialogError = string.Empty;
        _sidebarDialogBusy = false;
        _sidebarDialogCheck = false;
        _sidebarDialogCheckDisabled = false;
        _sidebarDialogCheckReason = string.Empty;
        _sidebarDialogCheckLabel = string.Empty;
        _sidebarDialogActiveSessionTitle = string.Empty;
        _sidebarDialogPrimaryLabel = string.Empty;
        _sidebarDialogCancelLabel = string.Empty;
        _sidebarDialogBranchText = string.Empty;
        _sidebarBranchMenuOpen = false;
        _sidebarWorkspaceBranches.Clear();
        _sidebarWorkspaceBranchLabels.Clear();
        _sidebarWorkspaceBranchRowIds.Clear();
        _sidebarWorkspaceBranchShortNames.Clear();
        _sidebarWorkspaceBranchRemoteNames.Clear();
        _sidebarWorkspaceRemoteHeaderIds.Clear();
        _sidebarWorkspaceBranchSearchText = string.Empty;
        _sidebarWorkspaceBranchSearch.SetText(string.Empty);
        _sidebarWorkspaceBranchIndex = -1;
        _sidebarWorkspaceBranchesLoading = false;
        _sidebarSparseEnabled = false;
        _sidebarSparseLoading = false;
        _sidebarSparseError = string.Empty;
        _sidebarSparseDirectories.Clear();
        _sidebarSparseSelected.Clear();
        _sidebarSparseIds.Clear();
        _sidebarWorkspaceHint = string.Empty;
        _sidebarNameState = SidebarNameState.Pending;
        _sidebarForkSourceBranch = string.Empty;
        _sidebarForkStartCommit = string.Empty;
        _sidebarForkUncommitted = 0;
        _sidebarForkSparse = false;
        _sidebarForkSourceSessionId = string.Empty;
        _sidebarForkSourceSessionTitle = string.Empty;
        _sidebarPendingMergePreview = null;
        _sidebarPendingMergeProject = null;
        _sidebarPendingMergeForkDirectory = string.Empty;
        _sidebarLinkCandidates.Clear();
        _sidebarLinkCandidateIds.Clear();
        _sidebarLinkCandidateLabels.Clear();
        _sidebarLinkSelectedIndex = -1;
        _sidebarRemovalGuard.Clear();
        _sidebarRemovalMissing = false;
        _sidebarRemovalBranch = string.Empty;
        _sidebarRemovalBaseBranch = string.Empty;
        _sidebarRemovalProject = null;
        _sidebarRemovalDirectory = string.Empty;
        _sidebarRemovalFromMergeOffer = false;
        _sidebarPendingPushProject = null;
        _sidebarPendingPushForkBranch = string.Empty;
        _sidebarPendingPushTitle = string.Empty;
    }

    private void CancelSidebarDialogToken()
    {
        if (_sidebarDialogCts is { } cts)
        {
            _sidebarDialogCts = null;
            cts.Cancel();
        }
    }

    [Command]
    private void CloseSidebarDialog()
    {
        if (_sidebarDialogBusy)
        {
            if (_sidebarDialog == SidebarDialogKind.ForkWorkspace)
            {
                CancelSidebarDialogToken();
                CloseSidebarDialogCore();
            }

            return;
        }

        CloseSidebarDialogCore();
    }

    [Command]
    private void CancelSidebarFork()
    {
        if (_sidebarDialog == SidebarDialogKind.ForkWorkspace && _sidebarDialogBusy)
        {
            CancelSidebarDialogToken();
            return;
        }

        CloseSidebarDialogCore();
    }

    [Command]
    private void ToggleSidebarDialogCheck()
    {
        if (_sidebarDialogBusy || _sidebarDialogCheckDisabled)
        {
            return;
        }

        _sidebarDialogCheck = !_sidebarDialogCheck;
    }

    [Command]
    private void SelectSidebarLinkCandidate(int index)
    {
        if (index < 0 || index >= _sidebarLinkCandidates.Count || _sidebarLinkCandidates[index].DisabledReason is not null)
        {
            return;
        }

        _sidebarLinkSelectedIndex = index;
    }

    [Command]
    private void SidebarDialogPrimary() => SubmitSidebarDialog();

    [Command]
    private void SubmitSidebarDialog()
    {
        if (_sidebarDialogBusy || _sidebarDialog == SidebarDialogKind.None)
        {
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.Message)
        {
            CloseSidebarDialogCore();
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.LinkWorkspace)
        {
            ConfirmSidebarLinkWorkspace();
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.ConfirmPushFork)
        {
            SubmitSidebarPushFork();
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.MergeConflictChoice)
        {
            SubmitSidebarMergeConflictAbort();
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.MergeOfferRemove)
        {
            SubmitSidebarMergeOfferRemove();
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.ConfirmRemoveWorkspace)
        {
            SubmitSidebarRemoveWorkspace();
            return;
        }

        var node = FindSidebarNode(_sidebarDialogKey);
        if (node is null)
        {
            CloseSidebarDialogCore();
            return;
        }

        switch (_sidebarDialog)
        {
            case SidebarDialogKind.RenameProject:
                SubmitSidebarRename(node, project: true);
                break;
            case SidebarDialogKind.RenameSession:
                SubmitSidebarRename(node, project: false);
                break;
            case SidebarDialogKind.NewWorkspace:
                SubmitSidebarNewWorkspace(node);
                break;
            case SidebarDialogKind.ForkWorkspace:
                SubmitSidebarForkWorkspace(node);
                break;
            case SidebarDialogKind.RenameBranch:
                SubmitSidebarRenameBranch(node);
                break;
            case SidebarDialogKind.PairProjectRemote:
                SubmitSidebarPairRemote(node);
                break;
            case SidebarDialogKind.PairProjectRemoteName:
                SubmitSidebarPairRemoteName(node);
                break;
            case SidebarDialogKind.ConfirmCloseProject:
                SubmitSidebarCloseProject(node);
                break;
            case SidebarDialogKind.ConfirmRemoveSession:
                SubmitSidebarRemoveSession(node);
                break;
            case SidebarDialogKind.ConfirmMerge:
                SubmitSidebarMerge();
                break;
            case SidebarDialogKind.ConfirmRenameBranchUpstream:
                ContinueSidebarRenameBranch(node);
                break;
            case SidebarDialogKind.ConfirmLinkDetached:
                CreateSidebarLinkedSessionForDialog(node);
                break;
        }
    }

    private void SubmitSidebarRename(SidebarNode node, bool project)
    {
        var title = _sidebarDialogInput.Text.ToString().Trim();
        if (title.Length == 0)
        {
            CloseSidebarDialogCore();
            return;
        }

        if (_backend is null)
        {
            CloseSidebarDialogCore();
            return;
        }

        var sessionId = node.LiveSession?.Id ?? node.SessionId;
        var projectId = node.LiveProject?.Id ?? node.ProjectId;
        CloseSidebarDialogCore();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = project
                    ? await _backend.RenameProjectAsync(projectId, title).ConfigureAwait(false)
                    : await _backend.RenameSessionAsync(sessionId, title).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!result.Ok)
                    {
                        if (FindSidebarNode(node.Key) is { } current)
                        {
                            SetSidebarNodePanelStatus(current, result.Message);
                        }

                        return;
                    }

                    _statusMessage = result.Message;
                    if (!project)
                    {
                        UpdateSessionTabTitle(sessionId, title);
                        if (_activeLiveSession is { } active && string.Equals(active.Id, sessionId, StringComparison.Ordinal))
                        {
                            _activeLiveSession = active with { Title = title, TitleSource = SessionTitleSource.User };
                            UpdatePrimaryTabTitle(title);
                        }
                    }

                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, result.Message, reuseStaleGitState: !project);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    if (FindSidebarNode(node.Key) is { } current)
                    {
                        SetSidebarNodePanelStatus(current, exception.Message);
                    }
                });
            }
        });
    }

    private void SubmitSidebarNewWorkspace(SidebarNode node)
    {
        var branch = _sidebarDialogInput.Text.ToString().Trim();
        if (branch.Length == 0)
        {
            _sidebarNameState = SidebarNameState.Required;
            UpdateSidebarWorkspaceHint();
            return;
        }

        if (_backend is null || node.LiveProject is not { } project || !SidebarWorkspaceCanConfirm())
        {
            UpdateSidebarWorkspaceHint();
            return;
        }

        var startPoint = _sidebarWorkspaceBranches[_sidebarWorkspaceBranchIndex].RefName;
        List<string>? sparseDirectories = null;
        if (_sidebarSparseEnabled)
        {
            sparseDirectories = [];
            for (var i = 0; i < _sidebarSparseSelected.Count && i < _sidebarSparseDirectories.Count; i++)
            {
                if (_sidebarSparseSelected[i])
                {
                    sparseDirectories.Add(_sidebarSparseDirectories[i]);
                }
            }
        }

        var createSession = _sidebarDialogCheck;
        CloseSidebarDialogCore();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend.CreateWorktreeSessionAsync(project, branch, startPoint, sparseDirectories, createSession).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!result.Ok)
                    {
                        _sidebarProjectStatus = result.Message;
                        return;
                    }

                    if (result.Session is { } created)
                    {
                        ReloadLiveSidebarAsync(created.Id, openPreferred: true, null);
                    }
                    else
                    {
                        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                    }
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => _sidebarProjectStatus = exception.Message);
            }
        });
    }

    private void SubmitSidebarForkWorkspace(SidebarNode node)
    {
        var branch = _sidebarDialogInput.Text.ToString().Trim();
        if (branch.Length == 0)
        {
            _sidebarDialogError = ForgeSidebarText.ForkBranchRequired();
            return;
        }

        if (_backend is null || node.LiveProject is not { } project || _sidebarDialogBusy)
        {
            return;
        }

        var directory = node.Directory;
        var sourceSessionId = _sidebarForkSourceSessionId;
        var sourceSessionTitle = _sidebarForkSourceSessionTitle;
        var generation = _sidebarDialogAsyncGeneration;
        var cts = new CancellationTokenSource();
        _sidebarDialogCts?.Cancel();
        _sidebarDialogCts = cts;
        _sidebarDialogBusy = true;
        _sidebarDialogError = string.Empty;
        _sidebarDialogCancelLabel = ForgeSidebarText.HandoverStop();
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend
                    .ForkWorkspaceAsync(
                        project,
                        directory,
                        branch,
                        sourceSessionId.Length > 0 ? sourceSessionId : null,
                        sourceSessionTitle,
                        token)
                    .ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (ReferenceEquals(_sidebarDialogCts, cts))
                    {
                        _sidebarDialogCts = null;
                    }

                    cts.Dispose();
                    if (generation != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                        || _sidebarDialog != SidebarDialogKind.ForkWorkspace)
                    {
                        return;
                    }

                    _sidebarDialogBusy = false;
                    _sidebarDialogCancelLabel = string.Empty;
                    if (!result.Ok)
                    {
                        _sidebarDialogError = result.Message;
                        return;
                    }

                    CloseSidebarDialogCore();
                    _statusMessage = result.Message;
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, result.Message);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    if (ReferenceEquals(_sidebarDialogCts, cts))
                    {
                        _sidebarDialogCts = null;
                    }

                    cts.Dispose();
                    if (generation != Interlocked.Read(ref _sidebarDialogAsyncGeneration)
                        || _sidebarDialog != SidebarDialogKind.ForkWorkspace)
                    {
                        return;
                    }

                    _sidebarDialogBusy = false;
                    _sidebarDialogCancelLabel = string.Empty;
                    _sidebarDialogError = ForgeSidebarText.ForkCreateFailed(exception.Message);
                });
            }
        });
    }

    private void SubmitSidebarRenameBranch(SidebarNode node)
    {
        var newName = _sidebarDialogInput.Text.ToString().Trim();
        var oldName = node.Branch ?? string.Empty;
        if (newName.Length == 0 || string.Equals(newName, oldName, StringComparison.Ordinal))
        {
            CloseSidebarDialogCore();
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            CloseSidebarDialogCore();
            return;
        }

        var backend = _backend;
        var directory = node.Directory;
        CloseSidebarDialogCore();
        if (SidebarWorkspaceBusyReason(directory, SidebarOpenRootSessionsAt(directory)) is { } busy)
        {
            ShowSidebarMessage(
                ForgeSidebarText.RenameBranchTitle(),
                ForgeSidebarText.RenameBranchBusy("• " + busy));
            return;
        }

        var dirKey = SidebarPathKey(directory);
        if (!_sidebarOperatingDirectories.Add(dirKey))
        {
            ShowSidebarMessage(
                ForgeSidebarText.RenameBranchTitle(),
                ForgeSidebarText.RenameBranchBusy("• " + ForgeSidebarText.BusyWorkspaceOperating()));
            return;
        }

        var handoverId = BeginSidebarHandover(directory);
        BuildSidebarRowsAfterOperatingChange();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await backend.RenameBranchAsync(project, directory, oldName, newName).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    if (!result.Ok)
                    {
                        ShowSidebarMessage(ForgeSidebarText.RenameBranchTitle(), result.Message);
                        return;
                    }

                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarMessage(ForgeSidebarText.RenameBranchTitle(), ForgeSidebarText.RenameBranchFailed(exception.Message));
                });
            }
        });
    }

    [Command]
    private void PairRemoteChooseUrl()
    {
        if (_sidebarDialog != SidebarDialogKind.PairProjectRemoteChoice)
        {
            return;
        }

        var key = _sidebarDialogKey;
        OpenSidebarDialog(
            SidebarDialogKind.PairProjectRemote,
            key,
            ForgeSidebarText.PairRemoteUrlPrompt(),
            string.Empty,
            string.Empty,
            check: false);
    }

    [Command]
    private void PairRemoteChooseGitHub()
    {
        if (_sidebarDialog != SidebarDialogKind.PairProjectRemoteChoice)
        {
            return;
        }

        var key = _sidebarDialogKey;
        var suggested = string.Empty;
        if (FindSidebarNode(key) is { } node)
        {
            suggested = string.Join('-', Path.GetFileName(node.RootPath.TrimEnd('\\', '/')).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }

        OpenSidebarDialog(
            SidebarDialogKind.PairProjectRemoteName,
            key,
            ForgeSidebarText.PairRemoteNamePrompt(),
            string.Empty,
            suggested,
            check: false);
    }

    [Command]
    private void PairRemoteCreatePrivate() => SubmitSidebarPairRemoteGitHub(isPublic: false);

    [Command]
    private void PairRemoteCreatePublic() => SubmitSidebarPairRemoteGitHub(isPublic: true);

    private void SubmitSidebarPairRemote(SidebarNode node)
    {
        var url = _sidebarDialogInput.Text.ToString().Trim();
        if (url.Length == 0)
        {
            CloseSidebarDialogCore();
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            CloseSidebarDialogCore();
            return;
        }

        CloseSidebarDialogCore();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend.AddOriginRemoteAsync(project, url).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!result.Ok)
                    {
                        ShowSidebarMessage(ForgeSidebarText.PairRemoteTitle(), ForgeSidebarText.PairRemoteFailed(result.Message));
                        return;
                    }

                    var done = ForgeSidebarText.PairRemoteDone(project.Name);
                    _statusMessage = done;
                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Success,
                        new LocText("project.pairRemote.doneTitle"),
                        new LocText("project.pairRemote.done", [project.Name]),
                        "remote-paired:" + project.Id);
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, done);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(Loc.Instance["project.pairRemote.title"], "配对失败，没有改动任何配置：" + exception.Message));
            }
        });
    }

    private void SubmitSidebarPairRemoteName(SidebarNode node)
    {
        var name = _sidebarDialogInput.Text.ToString().Trim();
        if (name.Length == 0)
        {
            CloseSidebarDialogCore();
            return;
        }

        _sidebarPairName = name;
        OpenSidebarDialog(
            SidebarDialogKind.PairProjectRemoteVisibility,
            node.Key,
            ForgeSidebarText.PairRemoteVisibilityTitle(),
            ForgeSidebarText.PairRemoteVisibilityQuestion(name),
            string.Empty,
            check: false);
    }

    private void SubmitSidebarPairRemoteGitHub(bool isPublic)
    {
        var name = _sidebarPairName;
        var key = _sidebarDialogKey;
        CloseSidebarDialogCore();
        if (name.Length == 0 || _backend is null || FindSidebarNode(key) is not { } node || node.LiveProject is not { } project)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await ForgeBackendService.CreateGitHubRepoAndPairAsync(project, name, isPublic).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!result.Ok)
                    {
                        ShowSidebarMessage(ForgeSidebarText.PairRemoteTitle(), ForgeSidebarText.PairRemoteFailed(result.Message));
                        return;
                    }

                    var done = ForgeSidebarText.PairRemoteDone(project.Name);
                    _statusMessage = done;
                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Success,
                        new LocText("project.pairRemote.doneTitle"),
                        new LocText("project.pairRemote.done", [project.Name]),
                        "remote-paired:" + project.Id);
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, done);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(Loc.Instance["project.pairRemote.title"], "配对失败，没有改动任何配置：" + exception.Message));
            }
        });
    }

    private async void SubmitSidebarCloseProject(SidebarNode node)
    {
        if (_backend is null || node.LiveProject is not { } project)
        {
            CloseSidebarDialogCore();
            return;
        }

        var backend = _backend;
        var busy = SidebarProjectBusyReason(project.Id);
        CloseSidebarDialogCore();
        if (busy is not null)
        {
            ShowSidebarMessage(ForgeSidebarText.CloseTitle(), ForgeSidebarText.CloseBusy(busy));
            return;
        }

        if (!await ConfirmCloseProjectAsync(project).ConfigureAwait(true))
        {
            return;
        }

        if (SidebarProjectBusyReason(project.Id) is { } busyAfter)
        {
            ShowSidebarMessage(ForgeSidebarText.CloseTitle(), ForgeSidebarText.CloseBusy(busyAfter));
            return;
        }

        string? handoverId = null;
        if (_activeLiveSession is { Status: SessionStatus.Active } held
            && string.Equals(held.ProjectId, project.Id, StringComparison.Ordinal)
            && _sidebarHandingOverSessionIds.Add(held.Id))
        {
            handoverId = held.Id;
            BuildSidebarRowsAfterOperatingChange();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await backend.CloseProjectAsync(project.Id).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    if (!result.Ok)
                    {
                        ShowSidebarMessage(ForgeSidebarText.CloseTitle(), result.Message);
                        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                        return;
                    }

                    var closedSessions = new HashSet<string>(StringComparer.Ordinal);
                    for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
                    {
                        var snapshot = _lastSidebarSnapshots[p];
                        if (!string.Equals(snapshot.Project.Id, project.Id, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var sessions = snapshot.Sessions;
                        for (var i = 0; i < sessions.Count; i++)
                        {
                            CloseTerminalTabsForSession(sessions[i].Id);
                            closedSessions.Add(sessions[i].Id);
                        }
                    }

                    CloseConversationTabsForSessions(closedSessions);

                    var activeInProject = _activeLiveSession is { } live
                        && string.Equals(live.ProjectId, project.Id, StringComparison.Ordinal);
                    if (activeInProject)
                    {
                        DetachActiveWorkspaceFiles();
                    }

                    var preferred = activeInProject ? null : _activeLiveSession?.Id;
                    ReloadLiveSidebarAsync(preferred, openPreferred: false, null);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarMessage(ForgeSidebarText.CloseTitle(), ForgeSidebarText.CloseFailed(exception.Message));
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                });
            }
        });
    }

    private void SubmitSidebarRemoveSession(SidebarNode node)
    {
        if (IsRevertNavigationBlocked || _forkOperationRunning)
        {
            CloseSidebarDialogCore();
            ShowSidebarMessage(ForgeSidebarText.RemoveSessionTitle(), Loc.Instance["session.localCommandBusy"]);
            return;
        }

        if (_backend is null || node.LiveSession is not { } session)
        {
            CloseSidebarDialogCore();
            return;
        }

        var backend = _backend;
        var directory = session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath;
        var busy = SidebarWorkspaceBusyReason(directory, [session]);
        CloseSidebarDialogCore();
        if (busy is not null)
        {
            ShowSidebarMessage(ForgeSidebarText.RemoveSessionTitle(), ForgeSidebarText.RemoveBusy(busy));
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await backend.DeleteSessionAsync(session.Id).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!result.Ok)
                    {
                        if (string.Equals(result.Message, ForgeSidebarText.RemoveArchiveFirst(), StringComparison.Ordinal)
                            || string.Equals(result.Message, ForgeSidebarText.RemoveChanged(), StringComparison.Ordinal))
                        {
                            ShowSidebarMessage(ForgeSidebarText.RemoveSessionTitle(), result.Message);
                            ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                            return;
                        }

                        ShowSidebarMessage(ForgeSidebarText.RemoveFailedTitle(), result.Message);
                        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                        return;
                    }

                    CloseTerminalTabsForSession(session.Id);
                    CloseConversationTabsForSession(session.Id);
                    DropSessionUi(session.Id);
                    if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                    {
                        ResetActiveSessionUi();
                    }

                    if (result.Message.Length > 0)
                    {
                        ShowSidebarMessage(ForgeSidebarText.RemoveSessionTitle(), result.Message);
                    }

                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    ShowSidebarMessage(ForgeSidebarText.RemoveFailedTitle(), exception.Message);
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                });
            }
        });
    }

    private async void SubmitSidebarRemoveWorkspace()
    {
        if (_backend is null || _sidebarRemovalProject is not { } project)
        {
            CloseSidebarDialogCore();
            return;
        }

        var directory = _sidebarRemovalDirectory;
        var deleteBranch = _sidebarDialogCheck && !_sidebarDialogCheckDisabled;
        var branch = _sidebarRemovalBranch;
        var baseBranch = _sidebarRemovalBaseBranch;
        var planMissing = _sidebarRemovalMissing;
        var guard = new List<ForgeGuardReason>(_sidebarRemovalGuard);
        var fromMergeOffer = _sidebarRemovalFromMergeOffer;
        var hasActiveSession = _sidebarDialogActiveSessionTitle.Length > 0
            || (_activeLiveSession is { } active
                && SidebarSameDirectory(active.WorktreePath ?? active.WorkspacePath, directory));
        var deletion = branch.Length > 0
            ? new ForgeWorkspaceBranchDeletion(branch, _sidebarDialogCheckReason.Length > 0 ? _sidebarDialogCheckReason : null)
            : null;
        CloseSidebarDialogCore();
        if (hasActiveSession && !await ConfirmArchiveDirectoryAsync(directory).ConfigureAwait(true))
        {
            return;
        }

        if (SidebarWorkspaceBusyReason(directory, SidebarOpenRootSessionsAt(directory)) is { } busyAfter)
        {
            ShowSidebarRemovalFailure(ForgeSidebarText.RemoveBusy(busyAfter), fromMergeOffer);
            return;
        }

        var dirKey = SidebarPathKey(directory);
        if (!_sidebarOperatingDirectories.Add(dirKey))
        {
            ShowSidebarRemovalFailure(ForgeSidebarText.RemoveBusy(ForgeSidebarText.BusyWorkspaceOperating()), fromMergeOffer);
            return;
        }

        var handoverId = BeginSidebarHandover(directory);
        BuildSidebarRowsAfterOperatingChange();
        DetachWorkspaceFilesForDirectory(directory);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend
                    .RemoveWorkspaceWithPlanAsync(project, directory, branch, baseBranch, planMissing, deleteBranch, guard, deletion)
                    .ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    var affectedSessions = new List<string>();
                    for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
                    {
                        var sessions = _lastSidebarSnapshots[p].Sessions;
                        for (var i = 0; i < sessions.Count; i++)
                        {
                            var removed = sessions[i];
                            var removedDirectory = removed.WorktreePath is { Length: > 0 } worktree
                                ? worktree
                                : removed.WorkspacePath;
                            if (SidebarSameDirectory(removedDirectory, directory))
                            {
                                CloseTerminalTabsForSession(removed.Id);
                                affectedSessions.Add(removed.Id);
                            }
                        }
                    }

                    var preferred = _activeLiveSession is { } live
                                    && SidebarSameDirectory(live.WorktreePath ?? live.WorkspacePath, directory)
                        ? null
                        : _activeLiveSession?.Id;
                    if (!result.Ok)
                    {
                        ShowSidebarRemovalFailure(result.Message, fromMergeOffer);
                        ReloadLiveSidebarAsync(preferred, openPreferred: false, null);
                        return;
                    }

                    CloseConversationTabsForSessions(affectedSessions);
                    for (var i = 0; i < affectedSessions.Count; i++)
                    {
                        DropSessionUi(affectedSessions[i]);
                    }

                    if (_activeLiveSession is { } active
                        && SidebarSameDirectory(active.WorktreePath ?? active.WorkspacePath, directory))
                    {
                        ResetActiveSessionUi();
                    }

                    if (result.Message.Length > 0)
                    {
                        ShowSidebarRemovalFailure(result.Message, fromMergeOffer);
                    }

                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, _statusMessage);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarRemovalFailure(exception.Message, fromMergeOffer);
                    var preferred = _activeLiveSession is { } live
                                    && SidebarSameDirectory(live.WorktreePath ?? live.WorkspacePath, directory)
                        ? null
                        : _activeLiveSession?.Id;
                    ReloadLiveSidebarAsync(preferred, openPreferred: false, null);
                });
            }
        });
    }

    [Command]
    private void RunSidebarAction(string key, int actionInt)
    {
        if (FindSidebarNode(key) is not { } node)
        {
            return;
        }

        ClearSidebarMenus();
        var action = (SidebarAction)actionInt;
        switch (action)
        {
            case SidebarAction.NewSession:
                ActionNewSession(node);
                break;
            case SidebarAction.ForkWorkspace:
                ActionForkWorkspace(node);
                break;
            case SidebarAction.LinkWorkspace:
                ActionLinkWorkspace(node);
                break;
            case SidebarAction.RenameProject:
                StartSidebarRenameDialog(node);
                break;
            case SidebarAction.Reveal:
                ActionReveal(node);
                break;
            case SidebarAction.OpenInVsCode:
                ActionOpenInVsCode(node);
                break;
            case SidebarAction.CloseProject:
                ActionCloseProject(node);
                break;
            case SidebarAction.MergeBack:
                ActionMerge(node, mergeBack: true);
                break;
            case SidebarAction.Sync:
                ActionMerge(node, mergeBack: false);
                break;
            case SidebarAction.AbortMerge:
                ActionAbortMerge(node);
                break;
            case SidebarAction.RenameBranch:
                ActionRenameBranch(node);
                break;
            case SidebarAction.RemoveWorkspace:
                ActionRemoveWorkspace(node);
                break;
            case SidebarAction.RestoreWorkspace:
                ActionRestoreWorkspace(node);
                break;
            case SidebarAction.RenameSession:
                StartSidebarRenameDialog(node);
                break;
            case SidebarAction.ForkSession:
                ActionForkSession(node);
                break;
            case SidebarAction.ArchiveSession:
                ActionArchiveSession(node);
                break;
            case SidebarAction.RestoreSession:
                ActionRestoreSession(node);
                break;
            case SidebarAction.RemoveSession:
                ActionRemoveSession(node);
                break;
            case SidebarAction.PairRemote:
                ActionPairRemote(node);
                break;
            default:
                break;
        }
    }

    [Command]
    private void NewSessionInCurrentBranch()
    {
        if (ResolveCurrentBranchSidebarNode() is { } branch)
        {
            ActionNewSession(branch);
        }
    }

    private SidebarNode? ResolveCurrentBranchSidebarNode()
    {
        if (_activeLiveSession is { } active)
        {
            var directory = active.WorktreePath is { Length: > 0 } worktreePath ? worktreePath : active.WorkspacePath;
            foreach (var node in _sidebarNodesByKey.Values)
            {
                if (node.Kind == SidebarNodeKind.Worktree
                    && SidebarSameDirectory(node.Directory, directory)
                    && (string.IsNullOrEmpty(active.ProjectId)
                        || string.Equals(node.ProjectId, active.ProjectId, StringComparison.Ordinal)))
                {
                    return node;
                }
            }

            if (!string.IsNullOrEmpty(active.ProjectId)
                && FindSidebarNode("project:" + active.ProjectId) is { } activeProject)
            {
                return FirstSidebarBranchNode(activeProject);
            }
        }

        if (_homePageActive
            && ResolveHomeProject() is { } homeProject
            && FindSidebarNode("project:" + homeProject.Id) is { } homeNode)
        {
            return FirstSidebarBranchNode(homeNode);
        }

        for (var i = 0; i < _sidebarProjectRoots.Count; i++)
        {
            if (FirstSidebarBranchNode(_sidebarProjectRoots[i]) is { } branch)
            {
                return branch;
            }
        }

        return null;
    }

    private static SidebarNode? FirstSidebarBranchNode(SidebarNode projectNode)
    {
        SidebarNode? first = null;
        for (var i = 0; i < projectNode.Children.Count; i++)
        {
            var child = projectNode.Children[i];
            if (child.Kind != SidebarNodeKind.Worktree)
            {
                continue;
            }

            if (child.IsMainCheckout)
            {
                return child;
            }

            first ??= child;
        }

        return first;
    }

    private void ActionNewSession(SidebarNode node)
    {
        if (node.Kind == SidebarNodeKind.Project)
        {
            if (!node.IsRepository)
            {
                _sidebarProjectStatus = ForgeSidebarText.NotAGitRepository();
                return;
            }

            OpenSidebarDialog(
                SidebarDialogKind.NewWorkspace,
                node.Key,
                ForgeSidebarText.NewBranchTitle(),
                string.Empty,
                "forge/session-" + DateTime.Now.ToString("MMdd-HHmmss", CultureInfo.InvariantCulture),
                check: true);
            return;
        }

        if (node.Kind != SidebarNodeKind.Worktree
            || node.RowMark == ForgeTreeRowMark.Recycled
            || SidebarFirstGroupBlock(node) is not null)
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            return;
        }

        var directory = node.Directory;
        var branch = node.Branch;
        var key = node.Key;
        var dirKey = SidebarPathKey(directory);
        if (!_sidebarOperatingDirectories.Add(dirKey))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend.CreateSessionInWorkspaceAsync(
                    project,
                    directory,
                    directory,
                    branch,
                    "会话 " + DateTime.Now.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    _statusMessage = "已创建会话：" + created.Title;
                    ReloadLiveSidebarAsync(created.Id, openPreferred: true, _statusMessage);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    if (FindSidebarNode(key) is { } current)
                    {
                        SetSidebarNodePanelStatus(current, exception.Message);
                        BuildSidebarRowsAfterOperatingChange();
                    }
                });
            }
        });
    }

    private void BuildSidebarRowsAfterOperatingChange() => RebuildSidebarRows();

    private void ActionForkWorkspace(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Worktree)
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            _sidebarForkSourceBranch = node.Branch ?? string.Empty;
            _sidebarForkStartCommit = string.Empty;
            _sidebarForkSourceSessionId = string.Empty;
            _sidebarForkSourceSessionTitle = string.Empty;
            OpenForkWorkspaceDialog(node, node.Branch ?? "HEAD");
            return;
        }

        var key = node.Key;
        var directory = node.Directory;
        var activeRoot = SidebarActiveRootSessionNode(node);
        var sourceSessionId = activeRoot?.SessionId ?? string.Empty;
        var sourceSessionTitle = activeRoot is null
            ? string.Empty
            : activeRoot.LiveSession?.Title ?? activeRoot.FullTitle;
        _ = Task.Run(async () =>
        {
            try
            {
                var prep = await _backend
                    .PrepareForkWorkspaceAsync(project, directory, sourceSessionId.Length > 0 ? sourceSessionId : null, sourceSessionTitle)
                    .ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!prep.Ok)
                    {
                        ShowSidebarMessage(ForgeSidebarText.ForkTitle(), prep.Error);
                        if (sourceSessionId.Length > 0)
                        {
                            ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                        }

                        return;
                    }

                    if (FindSidebarNode(key) is not { } current)
                    {
                        return;
                    }

                    _sidebarForkSourceBranch = prep.Branch;
                    _sidebarForkStartCommit = prep.Commit;
                    _sidebarForkUncommitted = prep.Uncommitted;
                    _sidebarForkSparse = prep.IsSparse;
                    _sidebarForkSourceSessionId = sourceSessionId;
                    _sidebarForkSourceSessionTitle = sourceSessionTitle;
                    OpenForkWorkspaceDialog(current, prep.Branch);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(ForgeSidebarText.ForkTitle(), ForgeSidebarText.ForkReadFailed(exception.Message)));
            }
        });
    }

    private void OpenForkWorkspaceDialog(SidebarNode node, string sourceBranch)
    {
        var shortCommit = _sidebarForkStartCommit.Length > 10 ? _sidebarForkStartCommit[..10] : _sidebarForkStartCommit;
        var message = _sidebarForkStartCommit.Length > 0
            ? ForgeSidebarText.ForkIntro(sourceBranch, shortCommit)
            : "从当前工作区 HEAD 创建新分支和新工作区；未提交的改动不会带过去。";
        OpenSidebarDialog(
            SidebarDialogKind.ForkWorkspace,
            node.Key,
            ForgeSidebarText.ForkTitle(),
            message,
            "forge/fork-" + DateTime.Now.ToString("MMdd-HHmmss", CultureInfo.InvariantCulture),
            check: false);
    }

    private void ActionLinkWorkspace(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Project)
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            return;
        }

        var key = node.Key;
        _ = Task.Run(async () =>
        {
            try
            {
                var candidates = await _backend.LoadLinkableWorkspacesAsync(project).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (candidates.Count == 0)
                    {
                        ShowSidebarMessage(ForgeSidebarText.LinkTitle(), ForgeSidebarText.LinkNone());
                        return;
                    }

                    OpenSidebarDialog(SidebarDialogKind.LinkWorkspace, key, ForgeSidebarText.LinkTitle(), string.Empty, string.Empty, check: false);
                    _sidebarLinkCandidates.AddRange(candidates);
                    _sidebarLinkCandidateIds.Clear();
                    _sidebarLinkCandidateLabels.Clear();
                    for (var i = 0; i < candidates.Count; i++)
                    {
                        var candidate = candidates[i];
                        _sidebarLinkCandidateIds.Add("sidebar_link_candidate_" + i.ToString(CultureInfo.InvariantCulture));
                        var branchLabel = candidate.IsDetached || candidate.Branch is null
                            ? ForgeSidebarText.LinkDetachedLabel()
                            : candidate.Branch;
                        _sidebarLinkCandidateLabels.Add(SidebarPathKey(candidate.Path) + "  ·  " + branchLabel);
                    }

                    _sidebarLinkSelectedIndex = -1;
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(ForgeSidebarText.LinkTitle(), ForgeSidebarText.LinkFailed(exception.Message)));
            }
        });
    }

    private void ConfirmSidebarLinkWorkspace()
    {
        if (_sidebarLinkSelectedIndex < 0
            || _sidebarLinkSelectedIndex >= _sidebarLinkCandidates.Count
            || _sidebarLinkCandidates[_sidebarLinkSelectedIndex].DisabledReason is not null
            || FindSidebarNode(_sidebarDialogKey) is not { } node
            || node.LiveProject is not { } project
            || _backend is null)
        {
            return;
        }

        var candidate = _sidebarLinkCandidates[_sidebarLinkSelectedIndex];
        if (candidate.IsDetached)
        {
            var path = SidebarPathKey(candidate.Path);
            OpenSidebarDialog(
                SidebarDialogKind.ConfirmLinkDetached,
                node.Key,
                ForgeSidebarText.LinkTitle(),
                ForgeSidebarText.LinkDetachedWarning(path),
                string.Empty,
                check: false);
            return;
        }

        CreateSidebarLinkedSession(node, project, candidate);
    }

    private void CreateSidebarLinkedSessionForDialog(SidebarNode node)
    {
        if (_sidebarLinkSelectedIndex < 0
            || _sidebarLinkSelectedIndex >= _sidebarLinkCandidates.Count
            || _sidebarLinkCandidates[_sidebarLinkSelectedIndex].DisabledReason is not null
            || node.LiveProject is not { } project
            || _backend is null)
        {
            CloseSidebarDialogCore();
            return;
        }

        CreateSidebarLinkedSession(node, project, _sidebarLinkCandidates[_sidebarLinkSelectedIndex]);
    }

    private void CreateSidebarLinkedSession(SidebarNode node, ProjectInfo project, ForgeLinkableWorkspace candidate)
    {
        CloseSidebarDialogCore();
        var key = node.Key;
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend!.CreateLinkedWorkspaceSessionAsync(project, candidate).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _statusMessage = "已在关联工作区中创建会话：" + created.Title;
                    ReloadLiveSidebarAsync(created.Id, openPreferred: true, _statusMessage);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(ForgeSidebarText.LinkTitle(), ForgeSidebarText.LinkFailed(exception.Message)));
            }
        });
    }

    private void ActionReveal(SidebarNode node)
    {
        var path = node.Kind switch
        {
            SidebarNodeKind.Project => node.RootPath,
            SidebarNodeKind.Worktree => node.Directory,
            SidebarNodeKind.Session => node.WorkspacePath,
            SidebarNodeKind.SubAgent => node.WorkspacePath,
            _ => node.RootPath,
        };
        var result = ForgeBackendService.RevealInExplorer(path);
        _statusMessage = result.Message;
    }

    private void ActionOpenInVsCode(SidebarNode node)
    {
        var path = node.Kind switch
        {
            SidebarNodeKind.Project => node.RootPath,
            SidebarNodeKind.Worktree => node.Directory,
            SidebarNodeKind.Session => node.WorkspacePath,
            _ => node.RootPath,
        };
        var result = ForgeBackendService.OpenInVsCode(path);
        _statusMessage = result.Message;
    }

    private void ActionCloseProject(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Project)
        {
            return;
        }

        OpenSidebarDialog(
            SidebarDialogKind.ConfirmCloseProject,
            node.Key,
            ForgeSidebarText.CloseTitle(),
            ForgeSidebarText.CloseQuestion(node.FullTitle.Length > 0 ? node.FullTitle : node.Title),
            string.Empty,
            check: false);
    }

    private void ActionMerge(SidebarNode node, bool mergeBack)
    {
        if (node.Kind != SidebarNodeKind.Worktree || string.IsNullOrEmpty(node.ForkOfBranch))
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project || string.IsNullOrEmpty(node.Branch))
        {
            return;
        }

        var backend = _backend;
        var key = node.Key;
        var forkDirectory = node.Directory;
        var forkBranch = node.Branch;
        var sourceBranch = node.ForkOfBranch;
        var forkBaseSha = node.ForkBaseSha;
        _ = Task.Run(async () =>
        {
            try
            {
                var preview = await backend
                    .PrepareMergeAsync(project, forkDirectory, forkBranch, sourceBranch, forkBaseSha, mergeBack)
                    .ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    var title = mergeBack ? ForgeSidebarText.MergeBackTitle() : ForgeSidebarText.MergeSyncTitle();
                    if (!string.IsNullOrEmpty(preview.Error))
                    {
                        ShowSidebarMessage(title, preview.Error);
                        return;
                    }

                    if (preview.TargetDirectory is null)
                    {
                        if (!mergeBack)
                        {
                            ShowSidebarMessage(title, ForgeSidebarText.MergeTargetMissing(preview.SourceBranch, preview.ForkBranch));
                            return;
                        }

                        _sidebarPendingPushProject = project;
                        _sidebarPendingPushForkBranch = preview.ForkBranch;
                        _sidebarPendingPushTitle = title;
                        OpenSidebarDialog(
                            SidebarDialogKind.ConfirmPushFork,
                            key,
                            title,
                            ForgeSidebarText.MergeTargetMissing(preview.SourceBranch, preview.ForkBranch),
                            string.Empty,
                            check: false);
                        _sidebarDialogPrimaryLabel = ForgeSidebarText.MergePushFork(preview.ForkBranch);
                        return;
                    }

                    if (preview.AlreadyDone)
                    {
                        ShowSidebarMessage(
                            title,
                            mergeBack
                                ? ForgeSidebarText.MergeAlreadyMerged(preview.ForkBranch, preview.SourceBranch)
                                : ForgeSidebarText.MergeUpToDate(preview.ForkBranch, preview.SourceBranch));
                        return;
                    }

                    if (TrySidebarTargetBusy(preview.TargetDirectory, out var busyMessage))
                    {
                        ShowSidebarMessage(title, busyMessage);
                        return;
                    }

                    _sidebarPendingMergePreview = preview;
                    _sidebarPendingMergeProject = project;
                    _sidebarPendingMergeForkDirectory = forkDirectory;
                    OpenSidebarDialog(
                        SidebarDialogKind.ConfirmMerge,
                        key,
                        title,
                        SidebarMergeMessage(preview),
                        string.Empty,
                        check: false);
                    _sidebarDialogPrimaryLabel = mergeBack ? ForgeSidebarText.MergeMerge() : ForgeSidebarText.MergeSync();
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    var title = mergeBack ? ForgeSidebarText.MergeBackTitle() : ForgeSidebarText.MergeSyncTitle();
                    ShowSidebarMessage(title, ForgeSidebarText.MergePreviewFailed(exception.Message));
                });
            }
        });
    }

    private static string SidebarMergeMessage(ForgeMergePreview preview)
    {
        var builder = new System.Text.StringBuilder(512);
        builder.Append(preview.MergeBack
            ? ForgeSidebarText.MergeBackIntro(preview.ForkBranch, preview.SourceBranch, preview.TargetDirectory ?? string.Empty)
            : ForgeSidebarText.MergeSyncIntro(preview.SourceBranch, preview.ForkBranch));
        if (preview.CommitCount > 0)
        {
            builder.Append("\n\n")
                .Append(ForgeSidebarText.MergeCommits(preview.CommitCount.ToString(CultureInfo.InvariantCulture)));
            for (var i = 0; i < preview.Commits.Count; i++)
            {
                builder.Append('\n').Append(preview.Commits[i].ShortId).Append("  ").Append(preview.Commits[i].Subject);
            }

            if (preview.CommitCount > preview.Commits.Count)
            {
                builder.Append('\n').Append(ForgeSidebarText.MergeMoreCommits(
                    (preview.CommitCount - preview.Commits.Count).ToString(CultureInfo.InvariantCulture)));
            }
        }

        return builder.ToString();
    }

    private bool TrySidebarTargetBusy(string directory, out string message)
    {
        var reasons = new List<string>(6);
        var titleName = directory;
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var snapshot = _lastSidebarSnapshots[p];
            if (snapshot.Project.Kind != ProjectKind.Repository)
            {
                continue;
            }

            var sessions = snapshot.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.ParentSessionId is not null
                    || session.Status != SessionStatus.Active
                    || !SidebarSameDirectory(
                        session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath,
                        directory))
                {
                    continue;
                }

                if (reasons.Count == 0)
                {
                    titleName = session.Title;
                }

                var sessionReasons = SidebarSessionBusyReasons(session.Id);
                for (var r = 0; r < sessionReasons.Count; r++)
                {
                    if (!reasons.Contains(sessionReasons[r]))
                    {
                        reasons.Add(sessionReasons[r]);
                    }
                }
            }
        }

        if (SidebarOperating(directory) && !reasons.Contains(ForgeSidebarText.BusyWorkspaceOperating()))
        {
            reasons.Add(ForgeSidebarText.BusyWorkspaceOperating());
        }

        if (SidebarDirectoryConflicted(directory) && !reasons.Contains(ForgeSidebarText.BusyMergeConflict()))
        {
            reasons.Add(ForgeSidebarText.BusyMergeConflict());
        }

        if (reasons.Count == 0)
        {
            message = string.Empty;
            return false;
        }

        var lines = new List<string>(reasons.Count);
        for (var i = 0; i < reasons.Count; i++)
        {
            lines.Add("• " + reasons[i]);
        }

        message = ForgeSidebarText.MergeBusy(titleName, string.Join("\n", lines));
        return true;
    }

    private void SubmitSidebarMerge()
    {
        var preview = _sidebarPendingMergePreview;
        var project = _sidebarPendingMergeProject;
        var forkDirectory = _sidebarPendingMergeForkDirectory;
        var key = _sidebarDialogKey;
        var title = preview?.MergeBack == true ? ForgeSidebarText.MergeBackTitle() : ForgeSidebarText.MergeSyncTitle();
        CloseSidebarDialogCore();
        if (preview is null || project is null || preview.TargetDirectory is null || _backend is null)
        {
            return;
        }

        var backend = _backend;
        var target = preview.TargetDirectory;
        if (TrySidebarTargetBusy(target, out var busyMessage))
        {
            ShowSidebarMessage(title, busyMessage);
            return;
        }

        var dirKey = SidebarPathKey(target);
        if (!_sidebarOperatingDirectories.Add(dirKey))
        {
            ShowSidebarMessage(title, ForgeSidebarText.MergeBusy(target, "• " + ForgeSidebarText.BusyWorkspaceOperating()));
            return;
        }

        var handoverId = BeginSidebarHandover(target);
        BuildSidebarRowsAfterOperatingChange();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await backend
                    .ExecuteMergeAsync(target, preview.TargetBranch, preview.Revision)
                    .ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    _sidebarPendingMergePreview = preview;
                    _sidebarPendingMergeProject = project;
                    _sidebarPendingMergeForkDirectory = forkDirectory;
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                    if (result.Kind == ForgeMergeOutcomeKind.Conflict)
                    {
                        _sidebarConflictedDirectories.Add(dirKey);
                        OpenSidebarDialog(
                            SidebarDialogKind.MergeConflictChoice,
                            key,
                            title,
                            result.Message,
                            string.Empty,
                            check: false);
                        _sidebarDialogPrimaryLabel = ForgeSidebarText.MergeMenuAbort();
                        _sidebarDialogCancelLabel = ForgeSidebarText.MergeLater();
                        return;
                    }

                    if (result.Kind == ForgeMergeOutcomeKind.Merged && preview.MergeBack)
                    {
                        OpenSidebarDialog(
                            SidebarDialogKind.MergeOfferRemove,
                            key,
                            title,
                            result.Message,
                            string.Empty,
                            check: false);
                        _sidebarDialogPrimaryLabel = ForgeSidebarText.MergeOfferRemove();
                        _sidebarDialogCancelLabel = ForgeSidebarText.MergeKeepFork();
                        return;
                    }

                    ShowSidebarMessage(title, result.Message);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    EndSidebarHandover(handoverId);
                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarMessage(title, ForgeSidebarText.MergeFailed(exception.Message));
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                });
            }
        });
    }

    private void SubmitSidebarMergeConflictAbort()
    {
        var directory = _sidebarPendingMergePreview?.TargetDirectory ?? string.Empty;
        CloseSidebarDialogCore();
        if (directory.Length == 0)
        {
            return;
        }

        RunSidebarAbortMerge(directory);
    }

    private void SubmitSidebarMergeOfferRemove()
    {
        var preview = _sidebarPendingMergePreview;
        var project = _sidebarPendingMergeProject;
        var forkDirectory = _sidebarPendingMergeForkDirectory;
        CloseSidebarDialogCore();
        if (preview is null || project is null || forkDirectory.Length == 0)
        {
            return;
        }

        var key = "worktree:" + project.Id + "|" + forkDirectory;
        StartSidebarRemoveWorkspacePlan(
            project,
            key,
            forkDirectory,
            preview.ForkBranch,
            preview.SourceBranch,
            fromMergeOffer: true);
    }

    private void SubmitSidebarPushFork()
    {
        var project = _sidebarPendingPushProject;
        var forkBranch = _sidebarPendingPushForkBranch;
        var title = _sidebarPendingPushTitle.Length > 0 ? _sidebarPendingPushTitle : ForgeSidebarText.MergeBackTitle();
        CloseSidebarDialogCore();
        if (project is null || forkBranch.Length == 0 || _backend is null)
        {
            return;
        }

        var backend = _backend;
        _ = Task.Run(async () =>
        {
            try
            {
                var failure = await backend.PushForkAsync(project.RootPath, forkBranch).ConfigureAwait(false);
                EnqueueUiUpdate(() => ShowSidebarMessage(title, failure ?? ForgeSidebarText.MergePushed(forkBranch)));
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(title, ForgeSidebarText.MergePushFailed(exception.Message)));
            }
        });
    }

    private void ActionAbortMerge(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Worktree || _backend is null)
        {
            return;
        }

        RunSidebarAbortMerge(node.Directory);
    }

    private void RunSidebarAbortMerge(string directory)
    {
        if (_backend is not { } backend)
        {
            return;
        }

        var dirKey = SidebarPathKey(directory);
        if (!_sidebarOperatingDirectories.Add(dirKey))
        {
            ShowSidebarMessage(
                ForgeSidebarText.MergeMenuAbort(),
                ForgeSidebarText.MergeBusy(directory, "• " + ForgeSidebarText.BusyWorkspaceOperating()));
            return;
        }

        BuildSidebarRowsAfterOperatingChange();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await backend.AbortMergeAsync(directory).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    if (result.Ok)
                    {
                        _sidebarConflictedDirectories.Remove(dirKey);
                        WakeSidebarBlockedSessions();
                    }

                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarMessage(ForgeSidebarText.MergeMenuAbort(), result.Message);
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarMessage(ForgeSidebarText.MergeMenuAbort(), ForgeSidebarText.MergeAbortFailed(exception.Message));
                });
            }
        });
    }

    private void ActionRenameBranch(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Worktree || string.IsNullOrWhiteSpace(node.Branch))
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            ContinueSidebarRenameBranch(node);
            return;
        }

        if (SidebarWorkspaceBusyReason(node.Directory, SidebarOpenRootSessionsAt(node.Directory)) is { } busy)
        {
            ShowSidebarMessage(
                ForgeSidebarText.RenameBranchTitle(),
                ForgeSidebarText.RenameBranchBusy("• " + busy));
            return;
        }

        var key = node.Key;
        var directory = node.Directory;
        var branch = node.Branch!;
        _ = Task.Run(async () =>
        {
            try
            {
                var precheck = await _backend.PrecheckRenameBranchAsync(project, directory, branch).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (FindSidebarNode(key) is not { } current)
                    {
                        return;
                    }

                    if (!precheck.Ok || precheck.IsDefault)
                    {
                        ShowSidebarMessage(ForgeSidebarText.RenameBranchTitle(), precheck.Message);
                        return;
                    }

                    if (precheck.Remote is { Length: > 0 } remote)
                    {
                        OpenSidebarDialog(
                            SidebarDialogKind.ConfirmRenameBranchUpstream,
                            key,
                            ForgeSidebarText.RenameBranchTitle(),
                            ForgeSidebarText.RenameBranchUpstream(branch, remote),
                            string.Empty,
                            check: false);
                        return;
                    }

                    ContinueSidebarRenameBranch(current);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarMessage(ForgeSidebarText.RenameBranchTitle(), ForgeSidebarText.RenameBranchFailed(exception.Message)));
            }
        });
    }

    private void ContinueSidebarRenameBranch(SidebarNode node)
    {
        if (node.Branch is not { Length: > 0 } branch)
        {
            CloseSidebarDialogCore();
            return;
        }

        OpenSidebarDialog(
            SidebarDialogKind.RenameBranch,
            node.Key,
            ForgeSidebarText.RenameBranchTitle(),
            string.Empty,
            branch,
            check: false);
    }

    private void ActionRemoveWorkspace(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Worktree || node.IsMainCheckout || !node.IsLinkedWorkspace)
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            return;
        }

        StartSidebarRemoveWorkspacePlan(project, node.Key, node.Directory, node.Branch, node.ForkOfBranch, fromMergeOffer: false);
    }

    private void StartSidebarRemoveWorkspacePlan(
        ProjectInfo project,
        string key,
        string directory,
        string? branch,
        string? baseBranch,
        bool fromMergeOffer)
    {
        var backend = _backend;
        if (backend is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var planned = await backend
                    .PlanWorkspaceRemovalAsync(project, directory, branch, baseBranch)
                    .ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!planned.Ok || planned.Plan is not { } plan)
                    {
                        ShowSidebarRemovalFailure(planned.Message, fromMergeOffer);
                        return;
                    }

                    if (SidebarWorkspaceBusyReason(directory, plan.Sessions) is { } busy)
                    {
                        ShowSidebarRemovalFailure(ForgeSidebarText.RemoveBusy(busy), fromMergeOffer);
                        return;
                    }

                    var message = plan.Missing
                        ? ForgeSidebarText.RemoveWorkspaceMissing()
                        : ForgeSidebarText.RemoveWorkspaceTrash(directory, SidebarTrashName());
                    if (plan.Active is { } active)
                    {
                        message += "\n\n" + ForgeSidebarText.RemoveWorkspaceActive(active.Title);
                    }

                    if (plan.Guard.Count > 0)
                    {
                        var reasons = new List<string>(plan.Guard.Count);
                        for (var i = 0; i < plan.Guard.Count; i++)
                        {
                            reasons.Add("• " + plan.Guard[i].Text);
                        }

                        message += "\n\n" + ForgeSidebarText.RemoveReasons() + "\n" + string.Join("\n", reasons);
                    }

                    if (plan.UnmergedForks.Count > 0)
                    {
                        message += "\n\n" + ForgeSidebarText.RemoveUnmergedForks(string.Join(", ", plan.UnmergedForks));
                    }

                    var anyway = plan.Guard.Count > 0;
                    var primary = plan.Active is { } holder
                        ? anyway
                            ? ForgeSidebarText.RemoveArchiveAndRemoveAnyway(holder.Title)
                            : ForgeSidebarText.RemoveArchiveAndRemove(holder.Title)
                        : anyway
                            ? ForgeSidebarText.RemoveRemoveAnyway()
                            : ForgeSidebarText.RemoveRemove();
                    _sidebarRemovalGuard.Clear();
                    _sidebarRemovalGuard.AddRange(plan.Guard);
                    _sidebarRemovalProject = project;
                    _sidebarRemovalDirectory = directory;
                    _sidebarRemovalMissing = plan.Missing;
                    _sidebarRemovalBranch = plan.BranchDeletion?.Branch ?? string.Empty;
                    _sidebarRemovalBaseBranch = baseBranch ?? string.Empty;
                    _sidebarRemovalFromMergeOffer = fromMergeOffer;
                    OpenSidebarDialog(
                        SidebarDialogKind.ConfirmRemoveWorkspace,
                        key,
                        ForgeSidebarText.RemoveWorkspaceTitle(),
                        message,
                        string.Empty,
                        check: false,
                        branchText: plan.BranchDeletion?.Branch,
                        checkDisabled: plan.BranchDeletion is { Allowed: false },
                        checkReason: plan.BranchDeletion?.BlockedReason,
                        activeSessionTitle: plan.Active?.Title);
                    _sidebarDialogPrimaryLabel = primary;
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => ShowSidebarRemovalFailure(ForgeSidebarText.RemoveCheckFailed(exception.Message), fromMergeOffer));
            }
        });
    }

    private void ShowSidebarRemovalFailure(string message, bool fromMergeOffer)
    {
        if (fromMergeOffer)
        {
            ShowSidebarMessage(ForgeSidebarText.MergeBackTitle(), ForgeSidebarText.MergeRemoveFailed(message));
            return;
        }

        ShowSidebarMessage(ForgeSidebarText.RemoveFailedTitle(), message);
    }

    private static string SidebarTrashName() =>
        OperatingSystem.IsMacOS() ? Loc.Instance["lifecycle.trash.mac"] : Loc.Instance["lifecycle.trash.windows"];

    private int SidebarDescendantCount(string sessionId)
    {
        var all = new List<SessionInfo>();
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var sessions = _lastSidebarSnapshots[p].Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                all.Add(sessions[i]);
            }
        }

        return SidebarDescendantCountCore(sessionId, all, new HashSet<string>(StringComparer.Ordinal));
    }

    private static int SidebarDescendantCountCore(string sessionId, List<SessionInfo> all, HashSet<string> seen)
    {
        var count = 0;
        for (var i = 0; i < all.Count; i++)
        {
            var session = all[i];
            if (!string.Equals(session.ParentSessionId, sessionId, StringComparison.Ordinal) || !seen.Add(session.Id))
            {
                continue;
            }

            count++;
            count += SidebarDescendantCountCore(session.Id, all, seen);
        }

        return count;
    }

    private string SidebarActiveSessionTitle(string directory)
    {
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var sessions = _lastSidebarSnapshots[p].Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.ParentSessionId is null
                    && session.Status == SessionStatus.Active
                    && SidebarSameDirectory(session.WorktreePath ?? session.WorkspacePath, directory))
                {
                    return session.Title;
                }
            }
        }

        return string.Empty;
    }

    private List<SessionInfo> SidebarOpenRootSessionsAt(string directory)
    {
        var roots = new List<SessionInfo>();
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var sessions = _lastSidebarSnapshots[p].Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.ParentSessionId is null
                    && session.Status == SessionStatus.Active
                    && SidebarSameDirectory(
                        session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath,
                        directory))
                {
                    roots.Add(session);
                }
            }
        }

        return roots;
    }

    private string? SidebarProjectBusyReason(string projectId)
    {
        var lines = new List<string>();
        for (var p = 0; p < _lastSidebarSnapshots.Count; p++)
        {
            var snapshot = _lastSidebarSnapshots[p];
            if (!string.Equals(snapshot.Project.Id, projectId, StringComparison.Ordinal))
            {
                continue;
            }

            var sessions = snapshot.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.Status == SessionStatus.Deleted)
                {
                    continue;
                }

                var reasons = SidebarSessionBusyReasons(session.Id);
                var directory = session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath;
                if (SidebarOperating(directory) && !reasons.Contains(ForgeSidebarText.BusyWorkspaceOperating()))
                {
                    reasons.Add(ForgeSidebarText.BusyWorkspaceOperating());
                }

                if (SidebarDirectoryConflicted(directory) && !reasons.Contains(ForgeSidebarText.BusyMergeConflict()))
                {
                    reasons.Add(ForgeSidebarText.BusyMergeConflict());
                }

                if (reasons.Count > 0)
                {
                    lines.Add(session.Title + ": " + string.Join(", ", reasons));
                }
            }
        }

        return lines.Count == 0 ? null : string.Join("; ", lines);
    }

    private void ActionRestoreWorkspace(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Worktree)
        {
            return;
        }

        if (_backend is null || node.LiveProject is not { } project)
        {
            return;
        }

        var directory = node.Directory;
        var branch = node.Branch;
        var dirKey = SidebarPathKey(directory);
        if (!_sidebarOperatingDirectories.Add(dirKey))
        {
            ShowSidebarMessage(
                ForgeSidebarText.RestoreFailedTitle(),
                ForgeSidebarText.RemoveBusy(ForgeSidebarText.BusyWorkspaceOperating()));
            return;
        }

        BuildSidebarRowsAfterOperatingChange();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend.RestoreWorkspaceAsync(project, directory, branch).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    _statusMessage = result.Message;
                    if (!result.Ok)
                    {
                        ShowSidebarMessage(ForgeSidebarText.RestoreFailedTitle(), result.Message);
                        BuildSidebarRowsAfterOperatingChange();
                        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                        return;
                    }

                    ShowSidebarMessage(ForgeSidebarText.RestoreTitle(), result.Message);
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, result.Message);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(dirKey);
                    WakeSidebarBlockedSessions();
                    ShowSidebarMessage(
                        ForgeSidebarText.RestoreFailedTitle(),
                        ForgeSidebarText.RestoreRebuildFailed(directory, exception.Message));
                    BuildSidebarRowsAfterOperatingChange();
                });
            }
        });
    }

    private void ActionForkSession(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Session || node.SessionStatus != SessionStatus.Active)
        {
            return;
        }

        if (_backend is null || node.LiveSession is not { } source)
        {
            return;
        }

        if (_forkOperationRunning || IsRevertNavigationBlocked)
        {
            _statusMessage = Loc.Instance[IsRevertNavigationBlocked
                ? "session.message.revertInProgress"
                : "session.localCommandBusy"];
            return;
        }

        if (string.Equals(_activeLiveSession?.Id, source.Id, StringComparison.Ordinal) &&
            (_isRunning || _composerCompacting || _composerLocalCommandRunning || _composerRedirectPrompt is not null))
        {
            _statusMessage = Loc.Instance["session.localCommandBusy"];
            return;
        }

        _forkOperationRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var created = await _backend.ForkSessionFullAsync(source).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _forkOperationRunning = false;
                    _statusMessage = "已分叉对话：" + created.Title;
                    ReloadLiveSidebarAsync(created.Id, openPreferred: true, _statusMessage, reuseStaleGitState: true);
                    FlushPendingSessionMessages(source.Id);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _forkOperationRunning = false;
                    ForgeNotificationCenter.Current.Notify(
                        ForgeNotificationLevel.Error,
                        new LocText("session.message.forkFailedTitle"),
                        LocText.Literal(exception.Message),
                        "fork-failed:" + source.Id);
                    FlushPendingSessionMessages(source.Id);
                });
            }
        });
    }

    private async void ActionArchiveSession(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Session || node.SessionStatus != SessionStatus.Active)
        {
            return;
        }

        if (IsRevertNavigationBlocked || _forkOperationRunning)
        {
            _statusMessage = Loc.Instance["session.localCommandBusy"];
            return;
        }

        if (!await ConfirmArchiveDirectoryAsync(node.Directory).ConfigureAwait(true))
        {
            return;
        }

        if (_backend is null || node.LiveSession is not { } session)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend.ArchiveSessionAsync(session.Id).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    if (!result.Ok)
                    {
                        SetSidebarNodePanelStatus(FindSidebarNode(node.Key) ?? node, result.Message);
                        return;
                    }

                    CloseTerminalTabsForSession(session.Id);
                    CloseConversationTabsForSession(session.Id);
                    DropSessionUi(session.Id);
                    if (string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal))
                    {
                        ResetActiveSessionUi();
                    }

                    var preferred = _activeLiveSession?.Id;
                    _statusMessage = "已归档会话：" + session.Title;
                    ReloadLiveSidebarAsync(preferred, openPreferred: false, _statusMessage, reuseStaleGitState: true);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() => SetSidebarNodePanelStatus(FindSidebarNode(node.Key) ?? node, exception.Message));
            }
        });
    }

    private void ActionRestoreSession(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Session || node.SessionStatus == SessionStatus.Active)
        {
            return;
        }

        if (_backend is null || node.LiveSession is not { } session)
        {
            return;
        }

        var restoreDirectory = session.WorktreePath is { Length: > 0 } restoreWorktree
            ? restoreWorktree
            : session.WorkspacePath;
        var restoreDirKey = SidebarPathKey(restoreDirectory);
        if (!_sidebarOperatingDirectories.Add(restoreDirKey))
        {
            ShowSidebarMessage(
                ForgeSidebarText.RestoreFailedTitle(),
                ForgeSidebarText.RemoveBusy(ForgeSidebarText.BusyWorkspaceOperating()));
            return;
        }

        BuildSidebarRowsAfterOperatingChange();
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _backend.RestoreSessionAsync(session.Id).ConfigureAwait(false);
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(restoreDirKey);
                    WakeSidebarBlockedSessions();
                    BuildSidebarRowsAfterOperatingChange();
                    if (!result.Ok)
                    {
                        ShowSidebarMessage(
                            result.SessionMissing ? ForgeSidebarText.RestoreTitle() : ForgeSidebarText.RestoreFailedTitle(),
                            result.Message);
                        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null, reuseStaleGitState: true);
                        return;
                    }

                    if (!string.Equals(result.Message, "已是活动会话", StringComparison.Ordinal))
                    {
                        _statusMessage = "已恢复会话：" + session.Title;
                    }
                    if (string.Equals(result.Message, ForgeSidebarText.RemoveChanged(), StringComparison.Ordinal))
                    {
                        ShowSidebarMessage(ForgeSidebarText.RestoreTitle(), result.Message);
                    }
                    else if (!string.Equals(result.Message, "已恢复会话", StringComparison.Ordinal)
                             && !string.Equals(result.Message, "已是活动会话", StringComparison.Ordinal))
                    {
                        ShowSidebarMessage(ForgeSidebarText.RestoreTitle(), result.Message);
                    }

                    ReloadLiveSidebarAsync(session.Id, openPreferred: true, _statusMessage, reuseStaleGitState: true);
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarOperatingDirectories.Remove(restoreDirKey);
                    WakeSidebarBlockedSessions();
                    BuildSidebarRowsAfterOperatingChange();
                    ShowSidebarMessage(ForgeSidebarText.RestoreFailedTitle(), exception.Message);
                    ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null, reuseStaleGitState: true);
                });
            }
        });
    }

    private void ActionRemoveSession(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Session || node.SessionStatus == SessionStatus.Active)
        {
            return;
        }

        if (node.LiveSession is { } session)
        {
            var directory = session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath;
            if (SidebarWorkspaceBusyReason(directory, [session]) is { } busy)
            {
                ShowSidebarMessage(ForgeSidebarText.RemoveSessionTitle(), ForgeSidebarText.RemoveBusy(busy));
                return;
            }
        }

        var sessionTitle = node.FullTitle.Length > 0 ? node.FullTitle : node.Title;
        var message = ForgeSidebarText.RemoveSessionQuestion(sessionTitle)
                      + "\n\n"
                      + ForgeSidebarText.RemoveSessionBody(SidebarTrashName());
        var children = SidebarDescendantCount(node.SessionId);
        if (children > 0)
        {
            message += "\n\n" + ForgeSidebarText.RemoveChildren(children.ToString(CultureInfo.InvariantCulture));
        }

        OpenSidebarDialog(
            SidebarDialogKind.ConfirmRemoveSession,
            node.Key,
            ForgeSidebarText.RemoveSessionTitle(),
            message,
            string.Empty,
            check: false);
    }

    private void ActionPairRemote(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Project || !node.NeedsRemote)
        {
            return;
        }

        OpenSidebarDialog(
            SidebarDialogKind.PairProjectRemoteChoice,
            node.Key,
            ForgeSidebarText.PairRemoteTitle(),
            ForgeSidebarText.PairRemoteQuestion(node.FullTitle.Length > 0 ? node.FullTitle : node.Title),
            string.Empty,
            check: false);
    }

    private void SyncOpenSessionTabTitles()
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.Kind != WorkbenchTabKind.Conversation || tab.SessionId.Length == 0)
            {
                continue;
            }

            if (FindAnyLiveSidebarSessionById(tab.SessionId) is { } session &&
                !string.IsNullOrWhiteSpace(session.Title) &&
                !string.Equals(tab.Title, session.Title, StringComparison.Ordinal))
            {
                tab.Title = session.Title;
            }
        }
    }

    private void RebuildLiveProjectAndSessionLists(
        IReadOnlyList<ForgeProjectSnapshot> snapshots,
        SessionInfo? preferredSession)
    {
        snapshots = IncludeActiveSessionInSnapshots(snapshots);
        RefreshSidebarProjectAndSessionLists(snapshots);
        SyncOpenSessionTabTitles();

        SessionInfo? target = null;
        if (preferredSession is not null)
        {
            for (var p = 0; p < snapshots.Count && target is null; p++)
            {
                var sessions = snapshots[p].Sessions;
                for (var s = 0; s < sessions.Count; s++)
                {
                    if (string.Equals(sessions[s].Id, preferredSession.Id, StringComparison.Ordinal))
                    {
                        target = sessions[s];
                        break;
                    }
                }
            }
        }

        target ??= FindInitialLiveSession(snapshots);
        if (target is null)
        {
            _selectedSessionIndex = -1;
            _selectedRegularChatIndex = -1;
            _activeLiveSession = null;
            _activeLiveSessionReadOnly = false;
            ClearPanelsForNoActiveSession();
            return;
        }

        if (_clearedUnreadIds.Contains(target.Id))
        {
            target = target with { Unread = false };
        }
        else if (_locallyUnreadIds.Contains(target.Id))
        {
            target = target with { Unread = true };
        }

        SetLiveSelectionIndices(target);
        _activeLiveSession = target;
        _activeLiveSessionReadOnly = target.Status != SessionStatus.Active;
        SyncSidebarSelectionToActiveSessionIfChanged();
    }

    private static SessionInfo? FindInitialLiveSession(IReadOnlyList<ForgeProjectSnapshot> snapshots)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            for (var p = 0; p < snapshots.Count; p++)
            {
                var snapshot = snapshots[p];
                if (pass == 0 && snapshot.Project.Kind == ProjectKind.General)
                {
                    continue;
                }

                for (var s = 0; s < snapshot.Sessions.Count; s++)
                {
                    var session = snapshot.Sessions[s];
                    if (!MatchesPass(session, pass))
                    {
                        continue;
                    }

                    return session;
                }
            }
        }

        return null;
    }

    private static bool MatchesPass(SessionInfo session, int pass) => pass switch
    {
        0 => session.Status == SessionStatus.Active && session.ParentSessionId is null,
        1 => session.Status == SessionStatus.Active,
        _ => session.Status != SessionStatus.Deleted,
    };

    private void SetLiveSelectionIndices(SessionInfo session)
    {
        var liveIndex = _liveSessions.FindIndex(s => string.Equals(s.Id, session.Id, StringComparison.Ordinal));
        if (liveIndex >= 0)
        {
            _selectedSessionIndex = liveIndex;
            _selectedRegularChatIndex = -1;
            return;
        }

        var regularIndex = _regularChats.FindIndex(r => string.Equals(r.Id, session.Id, StringComparison.Ordinal));
        if (regularIndex >= 0)
        {
            _selectedSessionIndex = -1;
            _selectedRegularChatIndex = regularIndex;
            return;
        }

        _selectedSessionIndex = -1;
        _selectedRegularChatIndex = -1;
    }

    private SessionInfo? FindAnyLiveSidebarSessionById(string sessionId)
    {
        for (var i = 0; i < _regularChats.Count; i++)
        {
            if (string.Equals(_regularChats[i].Id, sessionId, StringComparison.Ordinal) &&
                _regularChats[i].LiveSession is { } regular)
            {
                return regular;
            }
        }

        return FindLiveSessionById(sessionId);
    }

    private void OpenLiveSidebarSession(SessionInfo session, Action? afterLoaded = null, Action? afterLoadFailed = null)
    {
        if (IsRevertNavigationBlocked)
        {
            _statusMessage = Loc.Instance["session.message.revertInProgress"];
            return;
        }

        ClearSidebarMenus();
        var hadUnread = session.Unread || _locallyUnreadIds.Contains(session.Id);
        ClearUnreadLocally(session.Id);
        if (hadUnread && _backend is not null)
        {
            var id = session.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _backend.SetSessionUnreadAsync(id, false).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    EnqueueUiUpdate(() => _statusMessage = "清除未读状态失败：" + exception.Message);
                }
            });
        }

        SaveBottomGroupWishForActiveSession();
        SetLiveSelectionIndices(session);
        _activeLiveSessionReadOnly = session.Status != SessionStatus.Active;
        EnsureSessionTab(session, activate: true);
        var activeLiveWork = string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal)
            && (_liveSessionLoading
                || _isRunning
                || _liveTurn is { Finalized: false }
                || (_backend?.HasActiveTurn(session.Id) ?? false));
        if (!activeLiveWork)
        {
            LoadLiveSessionCore(session, afterLoaded, afterLoadFailed);
        }

        SyncTerminalTabsForActiveSession();
        RefreshLiveSidebarTree();
        SyncSidebarSelectionToActiveSessionIfChanged();
        _statusMessage = session.Status == SessionStatus.Deleted
            ? "已打开已移除会话（只读）：" + session.Title
            : session.Status == SessionStatus.Archived
                ? "已打开历史会话（只读）：" + session.Title
                : "已切换会话：" + session.Title;
    }

    private void ClearUnreadLocally(string sessionId)
    {
        _locallyUnreadIds.Remove(sessionId);
        _clearedUnreadIds.Add(sessionId);
        for (var i = 0; i < _liveSessions.Count; i++)
        {
            if (string.Equals(_liveSessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                _liveSessions[i] = _liveSessions[i] with { Unread = false };
                break;
            }
        }

        for (var i = 0; i < _sessions.Count; i++)
        {
            if (string.Equals(_sessions[i].Id, sessionId, StringComparison.Ordinal))
            {
                _sessions[i].HasUnread = false;
                break;
            }
        }

        for (var i = 0; i < _regularChats.Count; i++)
        {
            if (string.Equals(_regularChats[i].Id, sessionId, StringComparison.Ordinal))
            {
                _regularChats[i].HasUnread = false;
                break;
            }
        }

        if (_activeLiveSession is { } active && string.Equals(active.Id, sessionId, StringComparison.Ordinal))
        {
            _activeLiveSession = active with { Unread = false };
        }

        foreach (var node in _sidebarNodesByKey.Values)
        {
            if (node.Kind == SidebarNodeKind.Session && string.Equals(node.SessionId, sessionId, StringComparison.Ordinal))
            {
                node.IsUnread = false;
            }
        }
    }

    private void ReloadLiveSidebarAsync(
        string? preferredSessionId,
        bool openPreferred,
        string? statusMessage,
        bool reuseStaleGitState = false)
    {
        if (_backend is null)
        {
            return;
        }

        var generation = Interlocked.Increment(ref _sidebarReloadGeneration);
        var preferred = preferredSessionId;
        _ = Task.Run(async () =>
        {
            try
            {
                var load = await _backend
                    .LoadProjectsAndSessionsWithStaleAsync(reuseStaleGitState)
                    .ConfigureAwait(false);
                var snapshots = load.Snapshots;
                EnqueueUiUpdate(() =>
                {
                    if (generation != Interlocked.Read(ref _sidebarReloadGeneration))
                    {
                        return;
                    }

                    SessionInfo? FindSessionInSnapshots(string? id)
                    {
                        if (string.IsNullOrEmpty(id))
                        {
                            return null;
                        }

                        for (var p = 0; p < snapshots.Count; p++)
                        {
                            for (var s = 0; s < snapshots[p].Sessions.Count; s++)
                            {
                                if (string.Equals(snapshots[p].Sessions[s].Id, id, StringComparison.Ordinal))
                                {
                                    return snapshots[p].Sessions[s];
                                }
                            }
                        }

                        return null;
                    }

                    var previousActiveId = _activeLiveSession?.Id;
                    var preferredSession = openPreferred
                        ? FindSessionInSnapshots(preferred)
                        : (FindSessionInSnapshots(previousActiveId) ?? FindSessionInSnapshots(preferred));
                    _sidebarProjectStatus = string.Empty;
                    _sidebarGeneralStatus = string.Empty;
                    RebuildLiveProjectAndSessionLists(snapshots, preferredSession);
                    if (statusMessage is { Length: > 0 })
                    {
                        _statusMessage = statusMessage;
                    }

                    if (previousActiveId is not null &&
                        !string.Equals(_activeLiveSession?.Id, previousActiveId, StringComparison.Ordinal))
                    {
                        TrimTranscriptItemsForCache(_transcriptItems);
                        TrimSubAgentsForCache(_liveSubAgentList);
                        ClearLiveSessionTranscriptState();
                        _transcriptItems.Clear();
                        _transcriptRows.Reset(0);
                        _pendingRevert = null;
                        _contextMenuRowIndex = -1;
                        if (string.Equals(_runningLiveSessionId, previousActiveId, StringComparison.Ordinal))
                        {
                            _runningLiveSessionId = null;
                        }

                        SignalSessionIdle(previousActiveId);
                        FlushPendingSessionMessages(previousActiveId);
                    }

                    if (_activeLiveSession is { } active
                        && (openPreferred || !string.Equals(active.Id, previousActiveId, StringComparison.Ordinal)))
                    {
                        OpenLiveSidebarSession(active);
                    }

                    if (reuseStaleGitState && load.UsedStaleGitState)
                    {
                        ReloadLiveSidebarAsync(_activeLiveSession?.Id, openPreferred: false, null);
                    }

                    SignalAllSessionsIdle();
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                EnqueueUiUpdate(() =>
                {
                    _sidebarProjectStatus = ForgeSidebarText.ProjectTreeFailed(exception.Message);
                    _statusMessage = _sidebarProjectStatus;
                });
            }
        });
    }

}
