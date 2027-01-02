using System.Diagnostics;
using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Motion;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Workspace;

using Forge.App.Localization;

namespace Forge.App.UI.Prototype;

/// <summary>
/// Complete CushtyUI Workbench implementation:
/// - 40px custom window title bar with top-right voice/mic toggle and native caption buttons.
/// - Strictly 1px hairline splitters between panes (turning theme <c>BrandAction</c> on hover/drag).
/// - Drag-to-reorder Left / Center / Right workbench regions AND drag-to-reorder Chrome tabs.
/// - Variable-height virtualized <see cref="ForgeTranscript"/> with overlay scrollbar (<c>Scrollbars(gutter: true)</c>),
///   100,000-row stress test, continuous 1px rail linking User -> Stage Cards -> Assistant Card, 6px dot vertically centered
///   on each 28px stage header, 24px 13-family duration bar with label &amp; timing text, flat cards (no shadow),
///   Markdown + Mermaid + syntax-highlighted code blocks, text selection, and right-click ContextMenu.
/// - Two-zone <see cref="ForgeComposer"/> (top <c>InstrumentStrip</c> + bottom <c>ComposerBody</c>,
///   shared 10px rounded 1px outline, no 2px bottom bar, voice switch in window title bar).
/// Launch via <c>dotnet run --project src/Forge.App</c>.
/// </summary>
public sealed partial class ForgeWorkbenchPrototypeApp : CushtyUI.App, IAsyncDisposable, IRenderedTextInputObserver<Command>
{
    private enum WorkbenchRegion
    {
        Sidebar = 0,
        Main = 1,
        Inspector = 2,
    }

    private enum WorkbenchTabKind
    {
        Conversation,
        CodeFile,
        Terminal,
    }

    private sealed class SessionEntry
    {
        private string? _historyRowId;
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required string Subtitle { get; init; }
        public required string TimeText { get; init; }
        public bool IsRunning { get; set; }
        public bool HasUnread { get; set; }
        public bool IsArchived { get; set; }
        public string HistoryRowId => _historyRowId ??= Id + "_h";
    }

    private sealed class WorkbenchTab
    {
        public required string Id { get; init; }
        public string SessionId { get; init; } = string.Empty;
        public required string Title { get; set; }
        public required WorkbenchTabKind Kind { get; init; }
        public required VectorPath Icon { get; init; }
        public required ForgeTabIconTone Tone { get; init; }
        public required bool CanClose { get; init; }
        public required long DragKey { get; init; }
        public bool IsDirty { get; set; }
        public string? CodePreview { get; init; }
        public CodeTabState? CodeState { get; init; }
    }

    private sealed class TodoEntry
    {
        public required string Id { get; init; }
        public required string Text { get; set; }
        public TodoStatus Status { get; set; } = TodoStatus.Pending;
        public TodoOrigin Origin { get; init; } = TodoOrigin.Agent;
        public string? GroupId { get; set; }
        public int Order { get; set; }
        public string? CommitId { get; set; }
        public string? CommitError { get; set; }
        public string? CommitSubject { get; init; }
        public string? Note { get; init; }
        public string? Summary { get; init; }
        public string SummaryPreview { get; init; } = string.Empty;
        public string[] VerificationLines { get; init; } = [];
        public string? Verification { get; init; }
        public IReadOnlyList<string> AllCommitIds { get; init; } = [];
        public bool HasReviewableChange { get; init; }
        public bool Done => Status == TodoStatus.Done;
        public bool IsUserAdded => Origin == TodoOrigin.User;
        public string CommitShort => string.IsNullOrEmpty(CommitId) ? string.Empty : CommitId[..Math.Min(7, CommitId.Length)];
    }

    private sealed class TodoGroupEntry
    {
        public required string Id { get; init; }
        public required string Title { get; set; }
        public int Order { get; set; }
        public bool IsExpanded { get; set; }
    }

    private enum TodoRowKind
    {
        GroupHeader,
        GroupStep,
        Loose,
        DoneHeader,
        DoneGroup,
        DoneGroupStep,
        DoneLoose,
    }

    private sealed class TodoDisplayRow
    {
        public required TodoRowKind Kind { get; init; }
        public TodoEntry? Item { get; init; }
        public TodoGroupEntry? Group { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Meta { get; init; } = string.Empty;
        public string DetailText { get; init; } = string.Empty;
        public bool IsDone { get; init; }
        public bool IsInProgress { get; init; }
        public bool ShowGuide { get; init; }
        public bool CanRemove { get; init; }
        public bool ShowUserMark { get; init; }
        public bool HasCommitError { get; init; }
        public string Id { get; init; } = string.Empty;
    }

    // Element IDs & Drag keys
    private static readonly ElementId TranscriptListId = "workbench_transcript_list";
    private static readonly ElementId ComposerShellId = "workbench_composer_shell";
    private static readonly ElementId ComposerEditorId = "workbench_composer_editor";
    private static readonly ElementId SidebarSearchId = "workbench_sidebar_search";
    private static readonly ElementId SplitterLeftId = "workbench_splitter_left";
    private static readonly ElementId SplitterRightId = "workbench_splitter_right";
    private static readonly ElementId SplitterBottomId = "workbench_splitter_bottom";
    private static readonly ElementId[] RegionSlotIds = ["region_slot_0", "region_slot_1", "region_slot_2"];
    private static readonly ForgeStepFamily[] AllStepFamilies = Enum.GetValues<ForgeStepFamily>();

    private const long MainTabDragKeyBase = 100_000L;
    private const long BottomTabDragKeyBase = 200_000L;
    private const long PreviewTabDragKeyBase = 300_000L;
    private const long RightTopTabDragKeyBase = 400_000L;
    private const long RightBottomTabDragKeyBase = 500_000L;
    private const long RegionDragKeyBase = 900_000L;

    private enum TabDragGroup
    {
        None,
        Main,
        Bottom,
        Preview,
        RightTop,
        RightBottom,
    }

    private static TabDragGroup ClassifyTabDrag(long payload) => payload switch
    {
        >= MainTabDragKeyBase and < BottomTabDragKeyBase => TabDragGroup.Main,
        >= BottomTabDragKeyBase and < PreviewTabDragKeyBase => TabDragGroup.Bottom,
        >= PreviewTabDragKeyBase and < RightTopTabDragKeyBase => TabDragGroup.Preview,
        >= RightTopTabDragKeyBase and < RightBottomTabDragKeyBase => TabDragGroup.RightTop,
        >= RightBottomTabDragKeyBase and < RegionDragKeyBase => TabDragGroup.RightBottom,
        _ => TabDragGroup.None,
    };

    private TabDragGroup ActiveTabDragGroup =>
        Drag.Active ? ClassifyTabDrag(Drag.Payload) : TabDragGroup.None;
    private const float SidebarMinWidth = 200f;
    private const float InspectorMinWidth = 220f;
    private const float SidePanelMaxWidth = 440f;
    private const float MainMinWidth = 360f;

    // Cached readonly callbacks (constructed once in ctor -> zero per-frame closure allocations)
    private readonly ForgeTranscriptCallbacks<Command> _transcriptCallbacks;
    private readonly ForgeComposerCallbacks<Command> _composerCallbacks;

    // Picker catalogs
    private const string DefaultCodePreview =
        "// 统一等宽代码预览 (ForgeFonts.Code)\n" +
        "public static class ForgeTranscript\n" +
        "{\n" +
        "    // CushtyUI ListRows 变高虚拟化列表 + Scrollbars(gutter: true)：支持十万级消息平滑滚动\n" +
        "    // Phase 3 将在此标签页无缝托管 Forge.Editor (Rope / TextMate / LSP / Folding / Diff)\n" +
        "}";

    // Region order (Left / Center / Right drag-to-reorder) & 1px Splitter drags
    private readonly WorkbenchRegion[] _regionOrder = [WorkbenchRegion.Sidebar, WorkbenchRegion.Main, WorkbenchRegion.Inspector];
    private float _sidebarWidth = 336f;
    private float _inspectorWidth = 296f;
    private float _bottomDockHeight = 220f;
    private float _dragStartSidebarWidth;
    private float _dragStartInspectorWidth;
    private float _dragStartInspectorTotalWidth;
    private float _dragStartBottomHeight;
    private readonly PointerDrag _splitterLeftDrag = new();
    private readonly PointerDrag _splitterRightDrag = new();
    private readonly PointerDrag _splitterBottomDrag = new();

    // Theme & Pane visibility
    private bool _isDark;
    private bool _showLeftSidebar = true;
    private bool _showBottomDock = true;
    private bool _showRightInspector = true;

    // Sidebar state
    private readonly TextEditor _searchEditor = new();
    private readonly List<SessionEntry> _sessions = [];
    private int _selectedSessionIndex;

    // Chrome Tabs state
    private readonly List<WorkbenchTab> _tabs = [];
    private readonly List<ForgeChromeTabSpec<Command>> _tabSpecBuffer = [];
    private const string MainTabStripLaneId = "main_tab_strip_lane";
    private readonly List<int> _mainOverflowTabIndices = [];
    private bool _mainOverflowOpen;
    private long _mainOverflowSignature = -1;
    private int _activeTabIndex;
    private int _contextMenuTabIndex = -1;
    private long _nextDragKey = MainTabDragKeyBase;

    // Bottom Dock (Chrome Tab-Group Panel, matches Screenshot 2) & Right Inspector state
    private readonly List<WorkbenchTab> _bottomTabs = [];
    private readonly List<ForgeChromeTabSpec<Command>> _bottomTabSpecBuffer = [];
    private int _activeBottomTabIndex;
    private long _nextBottomDragKey = BottomTabDragKeyBase;
    private bool _isSubAgentsHistoryOpen;
    private int _selectedChangedFileIndex;
    private readonly List<TodoEntry> _todos = [];

    // Virtualized Transcript state (flyweight-backed for near-0MB 100k stress memory)
    private ForgeVirtualTranscriptList _transcriptItems = new();
    private ListRows _transcriptRows = new(estimate: 76f, capacity: 256);
    private int _contextMenuRowIndex = -1;
    private char[] _selectionBuffer = new char[256];
    private string _telemetryText = Loc.Instance.Format("workbench.telemetry.ready", 0);
    private string _statusMessage = Loc.Instance["workbench.status.ready"];

    // Composer & TitleBar voice state
    private ForgeComposerDocument _composerEditor = new();
    private readonly ForgeComposerControl<Command> _composerControl;
    private readonly TextEditor _modelSearchEditor = new() { Multiline = false };
    private List<ForgeComposerAttachment> _attachments = [];
    private ForgeComposerPopupKind _composerPopup = ForgeComposerPopupKind.None;
    private bool _isRunning;
    private bool _isVoiceActive;
    private int _selectedModelIndex;
    private int _selectedEffortIndex = 1;
    private int _selectedModeIndex;
    private string _contextUsageLabel = TextFormat.None;
    private float _contextUsageRatio;
    private int _sessionInputTokens;
    private int _sessionOutputTokens;
    private int _sessionCacheReadTokens;
    private int _sessionCacheWriteTokens;
    private int _sessionCacheWrite1hTokens;
    private string _sessionCacheTtlLabel = string.Empty;
    private string _sessionUsageLabel = string.Empty;
    private readonly List<ForgeComposerOption> _liveUsageDetailRows = [];
    private readonly Dictionary<string, Forge.Abstractions.TokenUsage> _lastAgentCumulativeUsage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _lastAgentStreamElapsed = new(StringComparer.Ordinal);
    private readonly List<string> _promptHistory = [];
    private readonly List<string> _promptHistoryLabels = [];
    private int _attachCounter = 2;

    public ForgeWorkbenchPrototypeApp(
        string? dataDirectoryOverride = null,
        string? workspaceDirectoryOverride = null)
    {
        Theme = ForgeTheme.Light;

        _transcriptCallbacks = new ForgeTranscriptCallbacks<Command>(
            OnEdgesChanged: TranscriptEdgesChangedCommand,
            OnJumpToLatest: JumpToLatestCommand,
            OnOpenLink: OpenMarkdownLinkCommand,
            OnOpenImageLink: OpenMarkdownImageLinkCommand,
            OnDismissRowContextMenu: DismissRowContextMenuCommand,
            OnCopySelection: CopySelectedTextCommand,
            OnOpenRowContextMenu: OpenRowContextMenuCommand,
            OnToggleTurnSteps: ToggleTurnStepsCommand,
            OnToggleStepDetail: PackStepDetailCommand,
            OnCopyRow: CopyTranscriptRowCommand,
            OnEditUserRow: EditUserRowCommand,
            OnForkUserRow: ForkUserRowCommand,
            OnApproveRow: ApproveRowCommand,
            OnRejectRow: RejectRowCommand,
            OnApproveGrantDirectoryRow: ApproveDirectoryRowCommand,
            OnToggleApprovalArguments: ToggleApprovalArgumentsCommand,
            OnSelectQuestionOption: PackSelectQuestionOptionCommand,
            OnSubmitQuestion: SubmitQuestionCommand,
            OnToggleQuestionReceipt: ToggleQuestionReceiptCommand,
            OnToggleQuestionOptions: ToggleQuestionOptionsCommand,
            OnQuestionToggleDock: OpenDockedQuestionCommand,
            OnToggleCompaction: ToggleCompactionRowCommand,
            OnOpenTurnCluster: PackOpenTurnClusterCommand,
            OnDrillClusterStep: DrillClusterStepCommand,
            OnBackToCluster: BackToClusterCommand,
            OnCloseTurnDrawer: CloseTurnDrawerCommand,
            OnRevertUserRow: RevertUserRowCommand,
            OnRetryTurn: RetryTurnCommand,
            OnResumeTurn: ResumeTurnCommand,
            OnQuestionToggleMulti: PackQuestionToggleMultiCommand,
            OnQuestionDecline: DeclineQuestionCommand,
            OnCancelBackgroundJob: CancelBackgroundJobCommand,
            OnOpenNoticeTarget: OpenNoticeTargetCommand,
            OnSelectQuestionQuestion: PackQuestionSelectQuestionCommand,
            OnToggleNarration: ToggleNarrationCommand,
            OnLoadImage: LoadTranscriptMarkdownImage,
            OnOpenPath: OpenTranscriptPathCommand,
            OnOpenAttachment: OpenTranscriptAttachmentCommand,
            OnToggleDiagramSource: ToggleDiagramSourceCommand,
            OnSelectAllRow: SelectAllTranscriptRowCommand,
            OnDrawerGripDrag: DrawerGripDragCommand,
            OnFixMermaid: FixMermaidBlockCommand,
            OnOpenMermaidViewer: OpenMermaidViewerBlockCommand,
            OnRequestAttachmentImage: RequestReloadAttachmentImage);

        _composerCallbacks = new ForgeComposerCallbacks<Command>(
            OnFocusChange: ComposerFocusChangedCommand,
            OnTextChanged: ComposerTextChangedCommand,
            OnSend: ComposerSendCommand,
            OnStop: ComposerStopCommand,
            OnAttachClick: ComposerAttachCommand,
            OnHistoryClick: ComposerHistoryCommand,
            OnResourcesClick: ComposerResourcesCommand,
            OnToggleSubAgents: ComposerToggleSubAgentsCommand,
            OnToggleModelPicker: ComposerToggleModelPickerCommand,
            OnToggleModePicker: ComposerToggleModePickerCommand,
            OnDismissPopup: ComposerDismissPopupCommand,
            OnRemoveAttachment: ComposerRemoveAttachmentCommand,
            OnSelectModel: ComposerSelectModelCommand,
            OnSelectEffort: ComposerSelectEffortCommand,
            OnSelectMode: ComposerSelectModeCommand,
            OnSelectSuggestion: ComposerSelectSuggestionCommand,
            OnToggleUsageSummary: ComposerToggleUsageSummaryCommand,
            OnCompactContext: ComposerCompactContextCommand,
            OnRefreshModels: ComposerRefreshModelsCommand,
            OnCopyModelId: ComposerCopyModelIdCommand,
            OnSelectPromptHistory: ComposerSelectPromptHistoryCommand,
            OnQueueSend: ComposerQueueSendCommand,
            OnSteerSend: ComposerSteerSendCommand,
            OnTogglePinModel: ComposerTogglePinModelCommand,
            OnToggleProviderGroup: ComposerToggleProviderGroupCommand,
            OnSaveHistoryAsInstruction: ComposerSaveHistoryAsInstructionCommand,
            OnLocateHistoryMessage: ComposerLocateHistoryMessageCommand,
            OnOpenAttachment: ComposerOpenAttachmentCommand,
            OnWithdrawQueued: ComposerWithdrawQueuedCommand,
            OnDismissAttachmentError: ComposerDismissAttachmentErrorCommand,
            OnStepSlot: ComposerStepSlotHintCommand,
            OnOpenQueuedAttachment: ComposerOpenQueuedAttachmentCommand,
            OnEditorEscape: ComposerEditorEscapeCommand,
            OnSuggestionMoveDown: ComposerSuggestionDownCommand,
            OnSuggestionMoveUp: ComposerSuggestionUpCommand,
            OnSuggestionAccept: ComposerSuggestionAcceptCommand,
            OnSlotNext: ComposerSlotNextCommand,
            OnSlotPrev: ComposerSlotPrevCommand,
            OnListContinue: ComposerListContinueCommand,
            OnPaste: ComposerPasteCommand,
            OnFileDrop: ComposerFileDropCommand,
            OnModelSearchChanged: ComposerModelSearchChangedCommand,
            OnHistorySearchChanged: ComposerHistorySearchChangedCommand,
            OnOpenContextMenu: ComposerOpenContextMenuCommand,
            OnDismissContextMenu: ComposerDismissContextMenuCommand,
            OnCut: ComposerCutCommand,
            OnCopy: ComposerCopyCommand);

        _composerControl = new ForgeComposerControl<Command>
        {
            Document = _composerEditor,
            SendCommand = _composerCallbacks.OnSend,
            AcceptSuggestionCommand = _composerCallbacks.OnSuggestionAccept,
            MoveUpCommand = _composerCallbacks.OnSuggestionMoveUp,
            MoveDownCommand = _composerCallbacks.OnSuggestionMoveDown,
            ContinueListCommand = _composerCallbacks.OnListContinue,
            PasteCommand = _composerCallbacks.OnPaste,
            SelectAllCommand = ComposerSelectAllCommand,
        };
        _composerEditor.TypedOverSelection = MarkComposerSlotTyped;

        InitializePhase32Callbacks();
        InitializeParityA();
        _turnDone = new Forge.App.Backend.ForgeTurnDoneTracker(
            HasLiveWorkForSidebarSession,
            IsSessionShownByActiveTab,
            IsFacingSidebarSession,
            MarkSidebarSessionUnread,
            NotifyTurnDone);

        ResetSessionUsageStats();
        _tabs.Add(new WorkbenchTab { Id = "tab_session_main", Title = Loc.Instance["workbench.currentSession"], Kind = WorkbenchTabKind.Conversation, Icon = ForgeIcons.Chat, Tone = ForgeTabIconTone.Default, CanClose = true, DragKey = _nextDragKey++ });
        _backend = new Forge.App.Backend.ForgeBackendService(
            Forge.App.Backend.ForgeAppPaths.Create(dataDirectoryOverride, workspaceDirectoryOverride));
        _backend.Runtime.EnsureAutomationRuntime().AttachBackend(_backend);
        InitializeNotificationCenter();
        _backend.Runtime.StartAtAppStartup();
        InitializeParityWidgets();
        InitializeComposerEnhancements();
        InitializeLiveBackend();
        InitializeAutomationUi();
    }

    private void RefreshTelemetryText()
    {
        var atEndLabel = Loc.Instance[_transcriptRows.AtEnd ? "workbench.telemetry.atEnd" : "workbench.telemetry.browsing"];
        _telemetryText = Loc.Instance.Format(
            "workbench.telemetry.line",
            _transcriptItems.Count.ToString("N0", CultureInfo.InvariantCulture),
            atEndLabel,
            _tabs.Count.ToString(CultureInfo.InvariantCulture));
    }

    [Command]
    private void SetTheme(int mode)
    {
        _isDark = mode == 1;
        Theme = _isDark ? ForgeTheme.Dark : ForgeTheme.Light;
        SyncChildWindowThemes();
        PersistThemePreferenceIfLive();
        _statusMessage = _isDark ? Loc.Instance["workbench.status.themeDark"] : Loc.Instance["workbench.status.themeLight"];
    }

    [Command]
    private void ToggleLeftSidebar() => _showLeftSidebar = !_showLeftSidebar;

    [Command]
    private void ToggleBottomDock() => _showBottomDock = !_showBottomDock;

    [Command]
    private void ToggleRightInspector() => _showRightInspector = !_showRightInspector;

    [Command]
    private void DragLeftSplitter()
    {
        HandleVerticalSplitterDrag(_splitterLeftDrag, leftVisibleIndex: 0, rightVisibleIndex: 1);
    }

    [Command]
    private void DragRightSplitter()
    {
        HandleVerticalSplitterDrag(_splitterRightDrag, leftVisibleIndex: 1, rightVisibleIndex: 2);
    }

    private void HandleVerticalSplitterDrag(PointerDrag drag, int leftVisibleIndex, int rightVisibleIndex)
    {
        if (drag.Phase == DragPhase.Down)
        {
            _dragStartSidebarWidth = _sidebarWidth;
            _dragStartInspectorWidth = _inspectorWidth;
            _dragStartInspectorTotalWidth = GetFixedRegionWidth(WorkbenchRegion.Inspector);
            _dragStartPreviewWidth = _rightPinned ? EffectivePreviewWidth() : 0f;
            return;
        }

        if (drag.Phase != DragPhase.Move)
        {
            return;
        }

        var deltaX = drag.WindowPoint.X - drag.StartWindowPoint.X;
        var leftRegion = GetVisibleRegionAt(leftVisibleIndex);
        var rightRegion = GetVisibleRegionAt(rightVisibleIndex);
        var leftIsSide = leftRegion is WorkbenchRegion.Sidebar or WorkbenchRegion.Inspector;
        var rightIsSide = rightRegion is WorkbenchRegion.Sidebar or WorkbenchRegion.Inspector;

        if (leftIsSide && rightIsSide)
        {
            ResizeAdjacentSidesByDrag(leftRegion, deltaX);
            return;
        }

        if (leftRegion == WorkbenchRegion.Sidebar || rightRegion == WorkbenchRegion.Sidebar)
        {
            var sidebarIsLeft = leftRegion == WorkbenchRegion.Sidebar;
            ResizeSidebarByDrag(sidebarIsLeft ? deltaX : -deltaX);
        }
        else if (leftRegion == WorkbenchRegion.Inspector)
        {
            ResizeInspectorByDrag(deltaX);
        }
        else if (rightRegion == WorkbenchRegion.Inspector)
        {
            ResizeInspectorByDrag(-deltaX);
        }
    }

    private void ResizeAdjacentSidesByDrag(WorkbenchRegion leftRegion, float deltaX)
    {
        const float collapseOvershoot = 0.5f;
        var sidebarDelta = leftRegion == WorkbenchRegion.Sidebar ? deltaX : -deltaX;
        var pairWidth = _dragStartSidebarWidth + _dragStartInspectorTotalWidth;
        var preview = _dragStartPreviewWidth;
        var hasFiles = AnyDockedRightTopPage || AnyDockedRightBottomPage;
        var inspectorMin = MinInspectorPairTotalWidth(preview);
        var maxPairInspector = preview > 0f
            ? (hasFiles ? preview + 1f + SidePanelMaxWidth : pairWidth - SidebarMinWidth)
            : SidePanelMaxWidth;
        var inspectorMax = MathF.Max(inspectorMin, MathF.Min(maxPairInspector, pairWidth - SidebarMinWidth));
        var maxSidebar = MathF.Max(SidebarMinWidth, MathF.Min(SidePanelMaxWidth, pairWidth - inspectorMin));
        var minSidebar = MathF.Min(maxSidebar, MathF.Max(SidebarMinWidth, pairWidth - inspectorMax));
        var desiredSidebar = _dragStartSidebarWidth + sidebarDelta;
        if (desiredSidebar < SidebarMinWidth - (collapseOvershoot * SidebarMinWidth))
        {
            _leftPinned = false;
            _leftDrawerPanel = -1;
            return;
        }

        _leftPinned = true;
        _sidebarWidth = Math.Clamp(desiredSidebar, minSidebar, maxSidebar);
        ApplyInspectorPairTotalWidth(pairWidth - _sidebarWidth, preview);
    }

    private void ResizeSidebarByDrag(float sidebarDelta)
    {
        const float collapseOvershoot = 0.5f;
        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var visibleCount = 0;
        var gaps = 0f;
        var otherFixed = 0f;
        for (var i = 0; i < _regionOrder.Length; i++)
        {
            var region = _regionOrder[i];
            if (!IsRegionVisible(region))
            {
                continue;
            }

            if (visibleCount > 0)
            {
                gaps += 1f;
            }

            visibleCount++;
            if (region == WorkbenchRegion.Inspector)
            {
                otherFixed += GetFixedRegionWidth(WorkbenchRegion.Inspector);
            }
        }

        var availableSidebar = windowWidth - gaps - MainMinWidth - otherFixed;
        var maxSidebar = MathF.Max(SidebarMinWidth, MathF.Min(SidePanelMaxWidth, availableSidebar));
        var desired = _dragStartSidebarWidth + sidebarDelta;
        if (desired < SidebarMinWidth - (collapseOvershoot * SidebarMinWidth))
        {
            _leftPinned = false;
            _leftDrawerPanel = -1;
            return;
        }

        _leftPinned = true;
        _sidebarWidth = Math.Clamp(desired, SidebarMinWidth, maxSidebar);
    }

    private void ResizeInspectorByDrag(float delta)
    {
        const float collapseOvershoot = 0.5f;
        var preview = _dragStartPreviewWidth;
        var hasFiles = AnyDockedRightTopPage || AnyDockedRightBottomPage;
        var min = preview > 0f
            ? (hasFiles ? PreviewMinWidth + _dragStartInspectorWidth + 1f : PreviewMinWidth)
            : InspectorMinWidth;
        var max = MaxInspectorTotalWidth(preview, hasFiles, min);
        var desired = _dragStartInspectorTotalWidth + delta;
        if (desired < min - (collapseOvershoot * min))
        {
            _rightPinned = false;
            _rightDrawerPanel = -1;
            return;
        }

        var target = Math.Clamp(desired, min, max);
        if (preview > 0f)
        {
            var reserved = hasFiles ? _dragStartInspectorWidth + 1f : 0f;
            _previewWidth = MathF.Max(PreviewMinWidth, target - reserved);
            return;
        }

        _inspectorWidth = MathF.Max(InspectorMinWidth, target);
    }

    private float MinInspectorPairTotalWidth(float preview)
    {
        if (!AnyDockedRightTopPage && !AnyDockedRightBottomPage)
        {
            return preview > 0f ? PreviewMinWidth : InspectorMinWidth;
        }

        return preview > 0f ? InspectorMinWidth + preview + 1f : InspectorMinWidth;
    }

    private float MaxInspectorTotalWidth(float preview, bool hasFiles, float min)
    {
        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var sidebarWidth = 0f;
        var visibleCount = 2;
        if (IsRegionVisible(WorkbenchRegion.Sidebar))
        {
            visibleCount++;
            sidebarWidth = _leftPinned ? _sidebarWidth : DockAutoHideWidth;
        }

        var available = MathF.Max(0f, windowWidth - sidebarWidth - (visibleCount - 1) - MainMinWidth);
        var max = preview > 0f || !hasFiles ? available : SidePanelMaxWidth;
        return MathF.Max(min, MathF.Min(max, available));
    }

    private void ApplyInspectorPairTotalWidth(float targetTotalWidth, float displayedPreview)
    {
        var hasFiles = AnyDockedRightTopPage || AnyDockedRightBottomPage;
        if (displayedPreview > 0f && !hasFiles)
        {
            _previewWidth = MathF.Max(PreviewMinWidth, targetTotalWidth);
            return;
        }

        if (displayedPreview > 0f)
        {
            _previewWidth = displayedPreview;
            _inspectorWidth = Math.Clamp(targetTotalWidth - displayedPreview - 1f, InspectorMinWidth, SidePanelMaxWidth);
            return;
        }

        _inspectorWidth = Math.Clamp(targetTotalWidth, InspectorMinWidth, SidePanelMaxWidth);
    }

    [Command]
    private void DragBottomSplitter()
    {
        if (_splitterBottomDrag.Phase == DragPhase.Down)
        {
            _dragStartBottomHeight = _bottomDockHeight;
        }
        else if (_splitterBottomDrag.Phase == DragPhase.Move)
        {
            var deltaY = _splitterBottomDrag.WindowPoint.Y - _splitterBottomDrag.StartWindowPoint.Y;
            var maxHeight = Math.Max(BottomMinHeight, _centerPaneHeight - BottomMinHeight - BottomSplitterHeight);
            _bottomDockHeight = Math.Clamp(_dragStartBottomHeight - deltaY, BottomMinHeight, maxHeight);
        }
    }

    [Command]
    private void DropRegionOnSlot(int targetSlot)
    {
        if (!Drag.Active && !Drag.Dropped)
        {
            return;
        }

        var payload = Drag.Payload;
        if (payload < RegionDragKeyBase || payload >= RegionDragKeyBase + 3)
        {
            return;
        }

        var draggedRegion = (WorkbenchRegion)(payload - RegionDragKeyBase);
        var fromSlot = Array.IndexOf(_regionOrder, draggedRegion);
        if (fromSlot < 0 || targetSlot < 0 || targetSlot >= _regionOrder.Length || targetSlot == fromSlot)
        {
            return;
        }

        // Swap the dragged region with the target slot.
        (_regionOrder[fromSlot], _regionOrder[targetSlot]) = (_regionOrder[targetSlot], _regionOrder[fromSlot]);
        _statusMessage = Loc.Instance["workbench.status.regionsSwapped"];
    }

    private WorkbenchRegion GetVisibleRegionAt(int visibleIndex)
    {
        var seen = 0;
        for (var i = 0; i < _regionOrder.Length; i++)
        {
            if (IsRegionVisible(_regionOrder[i]))
            {
                if (seen == visibleIndex)
                {
                    return _regionOrder[i];
                }

                seen++;
            }
        }

        return WorkbenchRegion.Main;
    }

    private WorkbenchRegion GetLastVisibleRegion()
    {
        for (var i = _regionOrder.Length - 1; i >= 0; i--)
        {
            if (IsRegionVisible(_regionOrder[i]))
            {
                return _regionOrder[i];
            }
        }

        return WorkbenchRegion.Main;
    }

    private bool IsRegionVisible(WorkbenchRegion region) => region switch
    {
        WorkbenchRegion.Sidebar => _showLeftSidebar,
        WorkbenchRegion.Inspector => _showRightInspector && (HasPreviewTabs || AnyDockedRightTopPage || AnyDockedRightBottomPage),
        _ => true,
    };

    [Command]
    private void SelectSession(int index)
    {
        if (index < 0 || index >= _sessions.Count)
        {
            return;
        }

        ClearSidebarMenus();
        if (index < _liveSessions.Count)
        {
            OpenLiveSidebarSession(_liveSessions[index]);
        }
    }

    [Command]
    private void NewSession() => CreateLiveSession();

    private static string SessionTabId(string sessionId) => "session:" + sessionId;

    private int FindSessionTabIndex(string sessionId)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.Kind == WorkbenchTabKind.Conversation &&
                string.Equals(tab.SessionId, sessionId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private int EnsureSessionTab(SessionInfo session, bool activate)
    {
        var sessionId = session.Id;
        var title = string.IsNullOrWhiteSpace(session.Title) ? "当前会话" : session.Title;
        var index = FindSessionTabIndex(sessionId);
        if (index < 0)
        {
            var placeholder = -1;
            for (var i = 0; i < _tabs.Count; i++)
            {
                var tab = _tabs[i];
                if (tab.Kind == WorkbenchTabKind.Conversation &&
                    tab.SessionId.Length == 0 &&
                    string.Equals(tab.Id, "tab_session_main", StringComparison.Ordinal))
                {
                    placeholder = i;
                    break;
                }
            }

            if (placeholder >= 0)
            {
                var previous = _tabs[placeholder];
                _tabs[placeholder] = new WorkbenchTab
                {
                    Id = SessionTabId(sessionId),
                    SessionId = sessionId,
                    Title = title,
                    Kind = WorkbenchTabKind.Conversation,
                    Icon = previous.Icon,
                    Tone = previous.Tone,
                    CanClose = true,
                    DragKey = previous.DragKey,
                };
                index = placeholder;
            }
            else
            {
                _tabs.Add(new WorkbenchTab
                {
                    Id = SessionTabId(sessionId),
                    SessionId = sessionId,
                    Title = title,
                    Kind = WorkbenchTabKind.Conversation,
                    Icon = ForgeIcons.Chat,
                    Tone = ForgeTabIconTone.Default,
                    CanClose = true,
                    DragKey = _nextDragKey++,
                });
                index = _tabs.Count - 1;
            }
        }
        else if (!string.Equals(_tabs[index].Title, title, StringComparison.Ordinal))
        {
            _tabs[index].Title = title;
        }

        // A conversation tab keeps the session's live view open even while the tab is in the background: housekeeping
        // must treat it as open in the UI so it neither archives the session nor removes its scratch folder.
        _backend?.MarkSessionOpenInUi(sessionId);

        if (activate)
        {
            _activeTabIndex = index;
            _previewPaneActive = false;
            _contextMenuTabIndex = -1;
            ScrollIntoView(_tabs[index].Id);
        }

        return index;
    }

    private void ActivateSessionForActiveMainTab()
    {
        if (_activeTabIndex < 0 || _activeTabIndex >= _tabs.Count)
        {
            return;
        }

        var tab = _tabs[_activeTabIndex];
        if (tab.Kind != WorkbenchTabKind.Conversation ||
            tab.SessionId.Length == 0 ||
            string.Equals(_activeLiveSession?.Id, tab.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        if (IsRevertNavigationBlocked)
        {
            _statusMessage = Loc.Instance["session.message.revertInProgress"];
            return;
        }

        if (FindAnyLiveSidebarSessionById(tab.SessionId) is { } session)
        {
            OpenLiveSidebarSession(session);
        }
    }

    [Command]
    private void SelectTab(int index)
    {
        if (index < 0 || index >= _tabs.Count)
        {
            return;
        }

        var tab = _tabs[index];
        if (_floatingMainTabIds.Contains(tab.Id))
        {
            return;
        }

        if (IsRevertNavigationBlocked &&
            tab.Kind == WorkbenchTabKind.Conversation &&
            tab.SessionId.Length > 0 &&
            !string.Equals(_activeLiveSession?.Id, tab.SessionId, StringComparison.Ordinal))
        {
            _statusMessage = Loc.Instance["session.message.revertInProgress"];
            return;
        }

        _activeTabIndex = index;
        _previewPaneActive = false;
        _contextMenuTabIndex = -1;

        ScrollIntoView(tab.Id);
        if (tab.Kind == WorkbenchTabKind.Conversation &&
            tab.SessionId.Length > 0 &&
            !string.Equals(_activeLiveSession?.Id, tab.SessionId, StringComparison.Ordinal) &&
            FindAnyLiveSidebarSessionById(tab.SessionId) is { } session)
        {
            OpenLiveSidebarSession(session);
        }
    }

    [Command]
    private void CloseTab(int index)
    {
        if (index >= 0 && index < _tabs.Count)
        {
            _ = CloseTabGuardedAsync(_tabs[index]);
        }
    }

    private async Task CloseTabGuardedAsync(WorkbenchTab tab)
    {
        if (tab.CodeState is { IsDirty: true } code
            && !await ConfirmDiscardManyAsync(() => [code]).ConfigureAwait(true))
        {
            return;
        }

        var live = _tabs.IndexOf(tab);
        if (live < 0)
        {
            return;
        }

        var wasActive = live == _activeTabIndex;
        _tabs.RemoveAt(live);
        if (live < _activeTabIndex)
        {
            _activeTabIndex--;
        }
        else if (_activeTabIndex >= _tabs.Count)
        {
            _activeTabIndex = _tabs.Count - 1;
        }

        _contextMenuTabIndex = -1;
        if (wasActive)
        {
            ActivateSessionForActiveMainTab();
        }

        if (tab.CodeState is { } closingCode)
        {
            DisposeCodeLspForState(closingCode);
            closingCode.ImagePreview?.Dispose();
            closingCode.ImagePreview = null;
        }

        if (tab.Kind == WorkbenchTabKind.Conversation &&
            !string.IsNullOrEmpty(tab.SessionId) &&
            FindSessionTabIndex(tab.SessionId) < 0)
        {
            CloseSessionTab(tab.SessionId);
        }

        RefreshTelemetryText();
        Invalidate();
    }

    /// <summary>
    /// Closes the last tab of <paramref name="sessionId"/>: the session itself keeps running in the background - only the
    /// window stops showing it - and its view stays parked, so opening it again finds it as it is. Closing the last tab of
    /// the session on screen leaves the window at the project's home page.
    /// </summary>
    private void CloseSessionTab(string sessionId)
    {
        _backend?.MarkSessionClosedInUi(sessionId);
        var isActive = _activeLiveSession is { } active && string.Equals(active.Id, sessionId, StringComparison.Ordinal);
        if (!isActive || _activeTabIndex >= 0)
        {
            return;
        }

        CaptureActiveSessionUiState(sessionId);
        ClearLiveSessionTranscriptState();
        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _pendingRevert = null;
        _contextMenuRowIndex = -1;
        var projectId = _activeLiveSession?.ProjectId;
        _activeLiveSession = null;
        _activeLiveSessionReadOnly = false;
        SyncTerminalTabsForActiveSession();
        ShowHomePage(projectId);
        RefreshLiveSidebarTree();
    }

    [Command]
    private void DropMainTab()
    {
        if (!Drag.Active && !Drag.Dropped)
        {
            return;
        }

        var fromIdx = _tabs.FindIndex(t => t.DragKey == Drag.Payload);
        if (fromIdx < 0 || Drag.Slot < 0)
        {
            return;
        }

        var activeRef = _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count ? _tabs[_activeTabIndex] : null;
        MoveTabToSlot(_tabs, fromIdx, Drag.Slot, tab => _floatingMainTabIds.Contains(tab.Id));
        if (activeRef is not null)
        {
            var newActive = _tabs.IndexOf(activeRef);
            if (newActive >= 0)
            {
                _activeTabIndex = newActive;
            }
        }
    }

    private static void MoveTabToSlot<T>(List<T> tabs, int fromIndex, int slot, Func<T, bool> hidden)
    {
        if (fromIndex < 0 || fromIndex >= tabs.Count || slot < 0)
        {
            return;
        }

        var moving = tabs[fromIndex];
        tabs.RemoveAt(fromIndex);
        var insertIndex = tabs.Count;
        var lastVisibleIndex = -1;
        var visibleSeen = 0;
        var found = false;
        for (var i = 0; i < tabs.Count; i++)
        {
            if (hidden(tabs[i]))
            {
                continue;
            }

            if (visibleSeen == slot)
            {
                insertIndex = i;
                found = true;
                break;
            }

            lastVisibleIndex = i;
            visibleSeen++;
        }

        if (!found)
        {
            insertIndex = lastVisibleIndex >= 0 ? lastVisibleIndex + 1 : Math.Min(fromIndex, tabs.Count);
        }

        tabs.Insert(insertIndex, moving);
    }

    private void DismissAllContextMenus()
    {
        _sidebarContextRowKey = null;
        _panelContextTarget = PanelContextTarget.None;
        _panelContextIndex = -1;
        _contextMenuTabIndex = -1;
        _bottomContextTabIndex = -1;
        _rightTopContextTabPage = -1;
        _rightBottomContextTabPage = -1;
        _previewContextTabIndex = -1;
        _contextMenuRowIndex = -1;
        _changesDocContextMenuOpen = false;
        SetSubAgentContextMenuRow(-1);
        _composerContextMenuOpen = false;
        ForgeTextContextMenu.Dismiss(this);
        foreach (var floatingApp in _floatingItemApps.Values)
        {
            ForgeTextContextMenu.Dismiss(floatingApp);
        }

        foreach (var floatingTabApp in _floatingBottomTabApps.Values)
        {
            ForgeTextContextMenu.Dismiss(floatingTabApp);
        }

        foreach (var terminal in _terminalTabs.Values)
        {
            terminal.IsContextMenuOpen = false;
        }

        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].CodeState is { } codeState)
            {
                codeState.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
                codeState.ContextSubmenu = -1;
            }
        }

        for (var i = 0; i < _previewTabs.Count; i++)
        {
            if (_previewTabs[i].Code is { } previewCode)
            {
                previewCode.ContextMenuMode = ForgeCodeEditorMenuMode.Closed;
                previewCode.ContextSubmenu = -1;
            }
        }

        if (_floatingItemApps.Count > 0)
        {
            InvalidateFloatingPanelWindows();
        }
    }

    [Command]
    private void OpenTabContextMenu(int index)
    {
        DismissAllContextMenus();
        _contextMenuTabIndex = index;
    }

    [Command]
    private void DismissTabContextMenu() => _contextMenuTabIndex = -1;

    [Command]
    private void CloseTabFromMenu(int index)
    {
        _contextMenuTabIndex = -1;
        CloseTab(index);
    }

    [Command]
    private void CloseOtherTabs(int keepIndex)
    {
        _contextMenuTabIndex = -1;
        if (keepIndex >= 0 && keepIndex < _tabs.Count)
        {
            var keep = _tabs[keepIndex];
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (i == keepIndex)
                {
                    continue;
                }

                if (_tabs[i].CodeState is { } closingCode)
                {
                    DisposeCodeLspForState(closingCode);
                    closingCode.ImagePreview?.Dispose();
                    closingCode.ImagePreview = null;
                }

                if (_tabs[i].Kind != WorkbenchTabKind.Conversation ||
                    string.IsNullOrEmpty(_tabs[i].SessionId))
                {
                    continue;
                }

                _backend?.MarkSessionClosedInUi(_tabs[i].SessionId);
            }

            _tabs.Clear();
            _tabs.Add(keep);
            _activeTabIndex = 0;
            ActivateSessionForActiveMainTab();
            RefreshTelemetryText();
        }
    }

    [Command]
    private void SelectBottomTab(int index) => OpenBottomTabByUser(index);

    [Command]
    private void CloseBottomTab(int index)
    {
        if (index < 0 || index >= _bottomTabs.Count)
        {
            return;
        }

        var tab = _bottomTabs[index];
        if (!CanCloseBottomTab(tab))
        {
            return;
        }

        if (IsTerminalBottomTab(tab))
        {
            if (TryRequestCloseTerminalTab(index))
            {
                return;
            }

            ForceCloseTerminalTabById(tab.Id);
            return;
        }

        RemoveBottomTabAt(index, selectNeighbour: true);
    }

    [Command]
    private void DropBottomTab()
    {
        _pendingBottomDragFloatKey = 0;
        if (!Drag.Active && !Drag.Dropped)
        {
            return;
        }

        var draggedKey = Drag.Payload;
        var fromIdx = _bottomTabs.FindIndex(t => t.DragKey == draggedKey);
        if (fromIdx < 0 || Drag.Slot < 0)
        {
            return;
        }

        var activeRef = _activeBottomTabIndex >= 0 && _activeBottomTabIndex < _bottomTabs.Count ? _bottomTabs[_activeBottomTabIndex] : null;
        MoveTabToSlot(_bottomTabs, fromIdx, Drag.Slot, IsBottomTabFloating);
        if (activeRef is not null)
        {
            var newActive = _bottomTabs.IndexOf(activeRef);
            if (newActive >= 0)
            {
                _activeBottomTabIndex = newActive;
            }
        }
    }

    [Command]
    private void ToggleSubAgentsHistory()
    {
        _isBottomOverflowOpen = false;
        _bottomContextTabIndex = -1;
        _isSubAgentsHistoryOpen = !_isSubAgentsHistoryOpen;
    }

    [Command]
    private void DismissSubAgentsHistory() => _isSubAgentsHistoryOpen = false;

    [Command]
    private void FocusMainSessionFromSubAgent()
    {
        var index = _activeLiveSession is { } active ? FindSessionTabIndex(active.Id) : -1;
        if (index < 0)
        {
            for (var i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i].Kind == WorkbenchTabKind.Conversation && !_floatingMainTabIds.Contains(_tabs[i].Id))
                {
                    index = i;
                    break;
                }
            }
        }

        if (index >= 0)
        {
            SelectTab(index);
        }

        _statusMessage = Loc.Instance["workbench.status.backToMainSession"];
    }

    [Command]
    private void StopSubAgentTab() => StopActiveSubAgent();

    [Command]
    private void SelectChangedFile(int index) =>
        SelectChangedFile(index, revealLine: 0, ReviewCommentSide.Worktree);

    private void SelectChangedFile(int index, int revealLine, ReviewCommentSide revealSide, long revealCommentId = 0)
    {
        _selectedChangedFileIndex = index;
        if (index >= 0 && index < _activeChangedFiles.Count)
        {
            var path = _activeChangedFiles[index].Path;
            _statusMessage = Loc.Instance.Format("workbench.status.viewingChanges", path);
            OpenChangesDocumentTab(path, revealLine, revealSide, revealCommentId);
        }
    }

    [Command]
    private void SearchFocusChanged() => Invalidate();

    [Command]
    private void ClearSearch() => _searchEditor.SetText(string.Empty);

    [Command]
    private void TranscriptEdgesChanged() => RefreshTelemetryText();

    [Command]
    private void JumpToLatest()
    {
        ScrollTranscriptToEnd();
        RefreshTelemetryText();
    }

    // CushtyUI's ScrollToRow brings a row into view, and a row taller than the view - a long answer - comes to its
    // TOP, which drops a chat into the middle of its last message and leaves the end for good. A transcript goes to
    // its end by its end's offset instead: past the content, UiApp.ScrollTo hands a ListRows list to ListRows.GoTo
    // with the last row and a band's depth into it, which the list's next layout clamps to the very end, padding and
    // all. While the list is at its end, StickToEnd follows what comes there by itself, so nothing is asked then.
    private void ScrollTranscriptToEnd()
    {
        if (_transcriptItems.Count > 0)
        {
            ScrollTo(TranscriptListId, float.MaxValue, float.NaN);
        }
    }

    [Command]
    private void OpenMarkdownLink(int rowIndex) => OpenLinkFromTranscript(rowIndex);

    [Command]
    private void OpenRowContextMenu(int rowIndex)
    {
        DismissAllContextMenus();
        _contextMenuRowIndex = rowIndex;
    }

    [Command]
    private void DismissRowContextMenu() => _contextMenuRowIndex = -1;

    [Command]
    private void CopySelectedText()
    {
        var length = SelectedText(ref _selectionBuffer);
        if (length > 0)
        {
            SetClipboard(_selectionBuffer.AsSpan(0, length));
            _statusMessage = Loc.Instance["workbench.status.copiedSelection"];
        }

        _contextMenuRowIndex = -1;
        SetSubAgentContextMenuRow(-1);
    }

    [Command]
    private void SelectAllTranscriptRow(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count)
        {
            var item = _transcriptItems[index];
            var id = item.IsStepsExpanded
                ? ForgeTranscript.DrawerSelectableId(index)
                : ForgeTranscript.RowSelectableId(index);
            SelectAllText(id);
        }

        _contextMenuRowIndex = -1;
    }

    [Command]
    private void ToggleTurnSteps(int rowIndex, int stepIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            var wasSingleSame = item.IsStepsExpanded && item.ActiveClusterFirst < 0 && item.ActiveSegmentIndex == stepIndex;
            item.ActiveClusterFirst = -1;
            item.ActiveClusterCount = 0;
            item.DrilledFromCluster = false;
            if (wasSingleSame)
            {
                item.IsStepsExpanded = false;
            }
            else
            {
                CloseOtherTurnDrawers(rowIndex, null);
                item.IsStepsExpanded = true;
                item.ActiveSegmentIndex = stepIndex;
                LoadStepFromStoreIfNeeded(item, stepIndex, _activeLiveSession?.Id);
            }
        }
    }

    // A cluster names three things - its row, the segment it starts at and how many segments it merges - and a command
    // carries two values of 8 bytes at most, so the three share one 64-bit word: 23 bits of row (one sign bit is left so
    // a packed word stays positive beside the -1 sentinel), 20 of first segment and 20 of merged segments.
    private Command PackOpenTurnClusterCommand(int row, int first, int count)
    {
        if (row is < 0 or >= 0x800000 || first is < 0 or >= 0x100000 || count is <= 0 or > 0x100000)
        {
            return OpenTurnClusterCommand(-1);
        }

        return OpenTurnClusterCommand(((long)row << 40) | ((long)first << 20) | (uint)(count - 1));
    }

    [Command]
    private void OpenTurnCluster(long packed)
    {
        if (packed < 0)
        {
            return;
        }

        var rowIndex = (int)(packed >> 40);
        var first = (int)((packed >> 20) & 0xFFFFF);
        var count = (int)(packed & 0xFFFFF) + 1;
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            var (firstStep, stepCount) = ForgeTranscript.StepsOfCluster(item, first, count);
            if (item.IsStepsExpanded && !item.DrilledFromCluster && item.ActiveClusterFirst == firstStep && item.ActiveClusterCount == stepCount)
            {
                item.IsStepsExpanded = false;
                item.ActiveClusterFirst = -1;
                item.ActiveClusterCount = 0;
            }
            else
            {
                CloseOtherTurnDrawers(rowIndex, null);
                item.IsStepsExpanded = true;
                item.ActiveClusterFirst = firstStep;
                item.ActiveClusterCount = stepCount;
                item.ActiveSegmentIndex = firstStep;
                item.DrilledFromCluster = false;
                LoadStepFromStoreIfNeeded(item, firstStep, _activeLiveSession?.Id);
            }
        }
    }

    [Command]
    private void DrillClusterStep(int rowIndex, int stepIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            item.IsStepsExpanded = true;
            item.ActiveSegmentIndex = stepIndex;
            item.DrilledFromCluster = item.ActiveClusterFirst >= 0 && item.ActiveClusterCount > 1;
            LoadStepFromStoreIfNeeded(item, stepIndex, _activeLiveSession?.Id);
        }
    }

    [Command]
    private void BackToCluster(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            if (item.ActiveClusterFirst >= 0 && item.ActiveClusterCount > 1)
            {
                item.IsStepsExpanded = true;
                item.DrilledFromCluster = false;
            }
        }
    }

    [Command]
    private void CloseTurnDrawer(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            item.IsStepsExpanded = false;
            item.ActiveClusterFirst = -1;
            item.ActiveClusterCount = 0;
            item.DrilledFromCluster = false;
            item.ReleaseClosedDrawerDetails();
        }
    }

    [Command]
    private void ToggleCompactionRow(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            if (item.Kind == ForgeTranscriptRowKind.CompactionDivider && !string.IsNullOrWhiteSpace(item.CompactionSummary))
            {
                item.IsCompactionExpanded = !item.IsCompactionExpanded;
                if (!item.IsCompactionExpanded)
                {
                    item.ReleaseClosedDrawerDetails();
                }
            }
        }
    }

    private Command PackStepDetailCommand(int row, int step)
    {
        Debug.Assert(row is >= 0 and < 32768 && step is >= 0 and < 65536, "Step detail index out of packable range.");
        if (row is < 0 or >= 32768 || step is < 0 or >= 65536)
        {
            return ToggleStepDetailCommand(-1);
        }

        return ToggleStepDetailCommand((row << 16) | (step & 0xFFFF));
    }

    [Command]
    private void ToggleStepDetail(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        var rowIndex = (int)((uint)packed >> 16);
        var stepIndex = packed & 0xFFFF;
        if (rowIndex >= 0 && rowIndex < _transcriptItems.Count)
        {
            var steps = _transcriptItems[rowIndex].Steps;
            if (steps is not null && stepIndex >= 0 && stepIndex < steps.Count)
            {
                var step = steps[stepIndex];
                step.IsExpanded = !step.IsExpanded;
                if (!step.IsExpanded)
                {
                    step.ReleaseReloadableDetail();
                }
            }
        }
    }

    [Command]
    private void CopyTranscriptRow(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count)
        {
            var item = _transcriptItems[index];
            SetClipboard(item.Text);
            if (item.Kind is ForgeTranscriptRowKind.UserMessage or ForgeTranscriptRowKind.AssistantResponse)
            {
                MarkRowCopied(item);
            }

            _statusMessage = Loc.Instance.Format("workbench.status.copiedMessage", (index + 1).ToString(CultureInfo.InvariantCulture));
        }

        _contextMenuRowIndex = -1;
    }

    [Command]
    private void EditUserRow(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count)
        {
            _composerEditor.SetText(_transcriptItems[index].Text);
            Focus(ComposerEditorId);
            _statusMessage = Loc.Instance["workbench.status.loadedIntoComposer"];
        }

        _contextMenuRowIndex = -1;
    }

    [Command]
    private void ForkUserRow(int index)
    {
        _contextMenuRowIndex = -1;
        BeginForkFromUserRow(index);
    }

    [Command]
    private void ApproveRow(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count)
        {
            HandleLiveApprovalDecision(index, allow: true);
        }
    }

    [Command]
    private void RejectRow(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count)
        {
            HandleLiveApprovalDecision(index, allow: false);
        }
    }

    [Command]
    private void ApproveDirectoryRow(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count)
        {
            HandleLiveApprovalDecision(index, allow: true, grantDirectory: true);
        }
    }

    [Command]
    private void ToggleApprovalArguments(int index)
    {
        if (index >= 0 && index < _transcriptItems.Count && _transcriptItems.IsRealRow(index))
        {
            var item = _transcriptItems[index];
            if (item.Kind == ForgeTranscriptRowKind.ApprovalCard && item.ApprovalArgumentsLong)
            {
                item.ApprovalIsCollapsed = !item.ApprovalIsCollapsed;
            }
        }
    }

    private Command PackSelectQuestionOptionCommand(int row, int optIndex)
    {
        if (row is < 0 or >= 0xFFFFFF || optIndex is < 0 or >= 256)
        {
            return SelectQuestionOptionCommand(-1);
        }

        return SelectQuestionOptionCommand((row << 8) | (optIndex & 0xFF));
    }

    [Command]
    private void SelectQuestionOption(int packed)
    {
        if (packed < 0)
        {
            return;
        }

        var rowIndex = packed >> 8;
        var optIndex = packed & 0xFF;
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            HandlePromptSelectOption(rowIndex, optIndex);
        }
    }

    [Command]
    private void SubmitQuestion(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            HandlePromptSubmitQuestion(rowIndex);
        }
    }

    [Command]
    private void ToggleQuestionReceipt(int rowIndex)
    {
        if (_transcriptItems.IsRealRow(rowIndex))
        {
            var item = _transcriptItems[rowIndex];
            item.QuestionIsReceiptExpanded = !item.QuestionIsReceiptExpanded;
            if (item.Question is { } prompt)
            {
                prompt.IsReceiptExpanded = item.QuestionIsReceiptExpanded;
            }
        }
    }

    [Command]
    private void ComposerFocusChanged()
    {
        if (FocusIsIn(ComposerEditorId))
        {
            _pendingPreviewFocusTab = null;
        }

        if (_composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand &&
            !FocusIsIn(ComposerEditorId))
        {
            CloseComposerSuggestionPopup(clearEntries: true);
        }

        Invalidate();
    }

    [Command]
    private void ComposerTextChanged()
    {
        _composerEditor.DeleteSelectionForPreedit();
        var textChanged = _composerEditor.TextVersion != _lastNotifiedComposerTextVersion;
        ComposerInputChanged();
        _lastNotifiedComposerTextVersion = _composerEditor.TextVersion;
        if (textChanged)
        {
            ScheduleComposerDraftSave();
        }
    }

    [Command]
    private void ComposerSend()
    {
        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = Loc.Instance["workbench.status.readOnlySession"];
            return;
        }

        ComposerSendCore();
    }

    private void DispatchPrompt(string content)
    {
        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = Loc.Instance["workbench.status.readOnlySession"];
            return;
        }

        SendLivePrompt(content);
    }

    [Command]
    private void ComposerStop()
    {
        _composerRedirectPrompt = null;
        var cancelledAuxiliary = CancelComposerAuxiliaryActivities();
        // Stopping this session ends its turn only: background sub-agents (a running review, say) belong to the session and
        // keep going until their own stop button is used.
        if (_isRunning)
        {
            CancelLiveTurnUi();
            _backend?.CancelActiveTurn(_activeLiveSession?.Id);
            _statusMessage = Loc.Instance["workbench.status.stopping"];
            return;
        }

        if (cancelledAuxiliary)
        {
            _statusMessage = Loc.Instance["settings.mcp.row.stopped"];
        }
    }

    [Command]
    private void ComposerAttach() => ComposerAttachCore();

    [Command]
    private void ComposerHistory() => ComposerHistoryCore();

    [Command]
    private void ComposerSelectPromptHistory(int index) => ComposerSelectPromptHistoryCore(index);

    private void RecordPromptHistory(string prompt)
    {
        var trimmed = prompt.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        for (var i = 0; i < _promptHistory.Count; i++)
        {
            if (string.Equals(_promptHistory[i], trimmed, StringComparison.Ordinal))
            {
                _promptHistory.RemoveAt(i);
                _promptHistoryLabels.RemoveAt(i);
                break;
            }
        }

        _promptHistory.Insert(0, trimmed);
        _promptHistoryLabels.Insert(0, FormatSingleLinePromptLabel(trimmed));
        if (_promptHistory.Count > 50)
        {
            _promptHistory.RemoveRange(50, _promptHistory.Count - 50);
            _promptHistoryLabels.RemoveRange(50, _promptHistoryLabels.Count - 50);
        }
    }

    private void SeedPromptHistoryFromTranscript()
    {
        _promptHistory.Clear();
        _promptHistoryLabels.Clear();
        for (var i = _transcriptItems.Count - 1; i >= 0 && _promptHistory.Count < 50; i--)
        {
            if (_transcriptItems[i].Kind != ForgeTranscriptRowKind.UserMessage)
            {
                continue;
            }

            var trimmed = _transcriptItems[i].Text.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var exists = false;
            for (var j = 0; j < _promptHistory.Count; j++)
            {
                if (string.Equals(_promptHistory[j], trimmed, StringComparison.Ordinal))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                _promptHistory.Add(trimmed);
                _promptHistoryLabels.Add(FormatSingleLinePromptLabel(trimmed));
            }
        }

        RebuildSessionHistoryEntries();
    }

    private static string FormatSingleLinePromptLabel(string text)
    {
        const int MaxLen = 64;
        Span<char> buf = stackalloc char[MaxLen + 1];
        var len = 0;
        var prevSpace = false;
        for (var i = 0; i < text.Length && len < MaxLen; i++)
        {
            var ch = text[i];
            if (ch is '\r' or '\n' or '\t' or ' ')
            {
                if (!prevSpace && len > 0)
                {
                    buf[len++] = ' ';
                    prevSpace = true;
                }
            }
            else
            {
                buf[len++] = ch;
                prevSpace = false;
            }
        }

        while (len > 0 && buf[len - 1] == ' ')
        {
            len--;
        }

        if (len == MaxLen && text.Length > MaxLen)
        {
            buf[MaxLen - 1] = '…';
        }

        return new string(buf[..len]);
    }

    private void ResetSessionUsageStats()
    {
        _sessionInputTokens = 0;
        _sessionOutputTokens = 0;
        _sessionCacheReadTokens = 0;
        _sessionCacheWriteTokens = 0;
        _sessionCacheWrite1hTokens = 0;
        _sessionSpillCount = 0;
        _sessionSpillBytes = 0;
        _sessionTurnCount = 0;
        _composerHistoryTurnCount = 0;
        _sessionTotalDurationMs = 0;
        _usageSeedLoadInProgress = false;
        _loadedMaxMetricLastSeq = 0;
        _liveTurnsDuringSeedLoad.Clear();
        _sessionToolCallsByName.Clear();
        _lastAgentCumulativeUsage.Clear();
        _lastAgentStreamElapsed.Clear();
        _liveUsageDetailRows.Clear();
        ClearComposerQueueWithWithdrawals();
        _composerQueuedChipModels.Clear();
        _composerQueuedAttachmentModels.Clear();
        _composerQueuePaused = 0;
        _composerHasQueuedNonInterjection = false;
        _composerRedirectPrompt = null;
        _composerRateLimit = null;
        _composerRateLimitProviderId = null;
        _composerCacheTtlMeasured = false;
        _composerCacheTtlValue = string.Empty;
        _composerCacheTtlLabel = string.Empty;
        _composerCacheTtlTooltip = string.Empty;
        _composerHasContextMeasure = false;
        _composerContextTokens = 0;
        _composerUsableTokens = GetComposerCompactionWindow();
        _composerTriggerTokens = _composerUsableTokens is null ? null : GetComposerCompactionCeiling();
        _composerContextLevel = ForgeContextLevel.Normal;
        _composerContextLabel = TextFormat.None;
        _composerContextTooltip = ComposerPendingContextTooltip;
        _composerUsageTooltip = string.Empty;
        _composerCompacting = false;
        _sessionCacheTtlLabel = string.Empty;
        _sessionUsageLabel = InstrumentsStrings.SessionStripUsageTokens(
                                 ForgeUsageFormatter.Scale(0),
                                 ForgeUsageFormatter.Scale(0)) +
                             " · " + InstrumentsStrings.SessionStripCacheRead("0.0");
        _contextUsageRatio = 0f;
        _contextUsageLabel = TextFormat.None;
        SeedComposerCacheTtl();
    }

    private Forge.Abstractions.TokenUsage NoteLiveUsageDelta(
        string agentId,
        Forge.Abstractions.TokenUsage cumulativeUsage)
    {
        if (cumulativeUsage.InputTokens == 0 &&
            cumulativeUsage.OutputTokens == 0 &&
            cumulativeUsage.CacheReadTokens == 0 &&
            cumulativeUsage.CacheWriteTokens == 0 &&
            cumulativeUsage.CacheWrite1hTokens == 0)
        {
            return Forge.Abstractions.TokenUsage.Empty;
        }

        var key = string.IsNullOrEmpty(agentId) ? "_root" : agentId;
        _lastAgentCumulativeUsage.TryGetValue(key, out var prev);
        var delta = new Forge.Abstractions.TokenUsage(
            Math.Max(0, cumulativeUsage.InputTokens - prev.InputTokens),
            Math.Max(0, cumulativeUsage.OutputTokens - prev.OutputTokens),
            Math.Max(0, cumulativeUsage.CacheReadTokens - prev.CacheReadTokens),
            Math.Max(0, cumulativeUsage.CacheWriteTokens - prev.CacheWriteTokens),
            Math.Max(0, cumulativeUsage.CacheWrite1hTokens - prev.CacheWrite1hTokens));
        _lastAgentCumulativeUsage[key] = cumulativeUsage;

        if (delta.InputTokens > 0 || delta.OutputTokens > 0 || delta.CacheReadTokens > 0 || delta.CacheWriteTokens > 0 || delta.CacheWrite1hTokens > 0)
        {
            _sessionInputTokens += delta.InputTokens;
            _sessionOutputTokens += delta.OutputTokens;
            _sessionCacheReadTokens += delta.CacheReadTokens;
            _sessionCacheWriteTokens += delta.CacheWriteTokens;
            _sessionCacheWrite1hTokens += delta.CacheWrite1hTokens;
            RefreshComposerInstrumentReadout();
        }

        return delta;
    }

    private static string FormatCompactTokens(long count)
    {
        if (count >= 1_000_000L)
        {
            return (count / 1_000_000.0).ToString("F1", CultureInfo.InvariantCulture) + "M";
        }

        if (count >= 1_000L)
        {
            return (count / 1_000.0).ToString("F1", CultureInfo.InvariantCulture) + "k";
        }

        return count.ToString(CultureInfo.InvariantCulture);
    }

    private int CountRunningSubAgents()
    {
        var count = 0;
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            if (_liveSubAgentList[i].Status == SubAgentStatus.Running)
            {
                count++;
            }
        }

        return count + CountRunningBackgroundJobs();
    }

    /// <summary>The running background jobs of the session on screen, as the jobs panel badge counts them.</summary>
    private int CountRunningBackgroundJobs()
    {
        var count = 0;
        for (var i = 0; i < _liveBackgroundJobs.Count; i++)
        {
            if (_liveBackgroundJobs[i].IsRunning)
            {
                count++;
            }
        }

        return count;
    }

    [Command]
    private void ComposerResources()
    {
        _composerPopup = ForgeComposerPopupKind.None;
        if (!_isResourceInspectorOpen)
        {
            RefreshResourceSnapshot(GetComposerWorkingDirectory());
        }

        _isResourceInspectorOpen = !_isResourceInspectorOpen;
    }

    [Command]
    private void ComposerToggleSubAgents()
    {
        _composerPopup = ForgeComposerPopupKind.None;
        if (IsBottomBodyOpenNow())
        {
            // Same door as the title bar's minimize button: the body folds to the 28 px title row.
            _bottomDockMinimized = true;
            _bottomGroupOpenWhileEmpty = false;
        }
        else
        {
            _showBottomDock = true;
            RevealBottomGroupBody();
        }

    }

    [Command]
    private void ComposerToggleUsageSummary() => ComposerToggleUsageSummaryCore();

    [Command]
    private void ComposerCompactContext() => ComposerCompactContextCore();

    [Command]
    private void ComposerRefreshModels() => ComposerRefreshModelsCore();

    [Command]
    private void ComposerCopyModelId(int index) => ComposerCopyModelIdCore(index);

    [Command]
    private void ToggleVoice()
    {
        if (_speechController is not null)
        {
            _speechController.Toggle();
            return;
        }

        _isVoiceActive = !_isVoiceActive;
        _statusMessage = _isVoiceActive ? Loc.Instance["workbench.status.recording"] : Loc.Instance["workbench.status.voiceStopped"];
    }

    [Command]
    private void ComposerToggleModelPicker() => ComposerToggleModelPickerCore();

    [Command]
    private void ComposerToggleModePicker() => ComposerToggleModePickerCore();

    [Command]
    private void ComposerDismissPopup() => ComposerDismissPopupCore();

    [Command]
    private void ComposerRemoveAttachment(int index) => ComposerRemoveAttachmentCore(index);

    [Command]
    private void ComposerSelectModel(int index) => ComposerSelectModelCore(index);

    [Command]
    private void ComposerSelectEffort(int index) => ComposerSelectEffortCore(index);

    [Command]
    private void ComposerSelectMode(int index) => ComposerSelectModeCore(index);

    [Command]
    private void ComposerSelectSuggestion(int index) => ComposerSelectSuggestionCore(index);

    private void InjectStressRows(int count)
    {
        // Flyweight virtual injection: O(1) time and 0 managed ForgeTranscriptItem/string allocations
        _transcriptItems.AddVirtualStressRows(count);
        _transcriptRows.Add(count);
        _statusMessage = Loc.Instance.Format("workbench.status.stressInjected", count.ToString("N0", CultureInfo.InvariantCulture), _transcriptItems.Count.ToString("N0", CultureInfo.InvariantCulture));
        RefreshTelemetryText();
        Invalidate();
    }

    private double _lastLiveDurationRefreshTime;

    protected override void Render()
    {
        ForgeTextContextMenu.BeginRender(this);
        _speechTextInputs.Clear();
        var previousObserver = RenderedTextInputs.Observer;
        RenderedTextInputs.Observer = this;
        try
        {
            RenderWorkbench();
        }
        finally
        {
            RenderedTextInputs.Observer = previousObserver;
        }
    }

    private void RenderWorkbench()
    {
        if (_resourceSnapshotDirty)
        {
            RefreshResourceSnapshot(GetComposerWorkingDirectory());
        }

        UpdateAutomationBannerCountdownIfDue();
        if (_automationBannerRun is { Status: AutomationRunStatus.WaitingQuota, ResumeAt: not null })
        {
            RenderAt(Now + 1.0);
        }

        var runningAgentPulse = HasRunningSidebarAgentPulse();
        if (_isRunning || HasRunningLiveBackgroundJob() || runningAgentPulse)
        {
            if (_isRunning && Now - _lastLiveDurationRefreshTime >= 0.10)
            {
                _lastLiveDurationRefreshTime = Now;
                RefreshLiveStreamingDurations();
            }

            RenderAt(Now + (_isRunning || runningAgentPulse ? 0.10 : 1.0));
        }

        var ui = CurrentUi;

        RegisterWorkbenchShortcuts();
        var p = ui.Palette();

        Root.Font(ForgeFonts.UiRegular);
        using (Content("FORGE").Fill(p.WindowBg))
        {
            RenderParityTitleBar(ui, p);

            // All 3 regions stay in place during drag,
            // with translucent BrandTint drop boxes over every docked region (0.55 opacity / 1px border,
            // highlighted to 0.95 opacity / 2px border under the pointer).
            var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;

            using (ui.Row()
                .Grow()
                .MinHeight(0f)
                .MinWidth(0f)
                .Gap(0f))
            {
                var emitted = 0;
                for (var slot = 0; slot < _regionOrder.Length; slot++)
                {
                    var region = _regionOrder[slot];
                    if (!IsRegionVisible(region))
                    {
                        continue;
                    }

                    if (emitted > 0)
                    {
                        ui.ForgeVerticalSplitterGap();
                    }

                    RenderRegionSlot(ui, p, region, slot, isRegionDrag);
                    emitted++;
                }

                // Emit true 6px vertical splitter hit overlays LAST so neither adjacent pane steals hits.
                if (!isRegionDrag)
                {
                    EmitRegionSplitterOverlays(ui);
                }
            }

            RenderRightDrawerOverlay(ui, p);
            RenderPreviewCoverOverlay(ui, p);
            RenderLeftDrawerOverlay(ui, p);
            RenderActiveTabDragPreview(ui, p);
            RenderSidebarContextMenu(ui);

            RenderRightContextMenu(ui);
            RenderPhase33Modals(ui, p);
            RenderSidebarDialogs(ui, p);
            RenderGitConfirmDialogs(ui, p);
            RenderChangesDocDialogs(ui, p);
            RenderCommandPaletteModal(ui, p);
            RenderPlanOverlay(ui, p);
            RenderPullRequestComposeDialog(ui, p);
            RenderMermaidViewerModal(ui, p);
            RenderNotifications(ui, p);
            ForgeTextContextMenu.Render(ui, this);
        }
    }

    private float GetFixedRegionWidth(WorkbenchRegion region) => region switch
    {
        WorkbenchRegion.Sidebar => _leftPinned ? _sidebarWidth : DockAutoHideWidth,
        WorkbenchRegion.Inspector => _rightPinned
            ? (EffectivePreviewWidth() is var preview && preview > 0f
                ? (AnyDockedRightTopPage || AnyDockedRightBottomPage ? _inspectorWidth + preview + 1f : preview)
                : _inspectorWidth)
            : DockAutoHideWidth,
        _ => 0f,
    };

    private (float X, float Width) RegionSlotBounds(WorkbenchRegion target, float windowWidth)
    {
        var fixedTotal = 0f;
        var visible = 0;
        for (var i = 0; i < _regionOrder.Length; i++)
        {
            var region = _regionOrder[i];
            if (!IsRegionVisible(region))
            {
                continue;
            }

            if (visible > 0)
            {
                fixedTotal += 1f;
            }

            if (region != WorkbenchRegion.Main)
            {
                fixedTotal += GetFixedRegionWidth(region);
            }

            visible++;
        }

        var mainWidth = MathF.Max(0f, windowWidth - fixedTotal);
        var pen = 0f;
        visible = 0;
        for (var i = 0; i < _regionOrder.Length; i++)
        {
            var region = _regionOrder[i];
            if (!IsRegionVisible(region))
            {
                continue;
            }

            if (visible > 0)
            {
                pen += 1f;
            }

            var width = region == WorkbenchRegion.Main ? mainWidth : GetFixedRegionWidth(region);
            if (region == target)
            {
                return (pen, width);
            }

            pen += width;
            visible++;
        }

        return (0f, 0f);
    }

    private (float X, float Width) MainRegionBounds(float windowWidth) =>
        RegionSlotBounds(WorkbenchRegion.Main, windowWidth);

    private void EmitRegionSplitterOverlays(Ui<Command> ui)
    {
        Span<WorkbenchRegion> visible = stackalloc WorkbenchRegion[3];
        var visibleCount = 0;
        var mainPos = -1;
        for (var i = 0; i < _regionOrder.Length; i++)
        {
            var r = _regionOrder[i];
            if (IsRegionVisible(r))
            {
                if (r == WorkbenchRegion.Main)
                {
                    mainPos = visibleCount;
                }

                visible[visibleCount++] = r;
            }
        }

        if (visibleCount <= 1 || mainPos < 0)
        {
            return;
        }

        for (var seam = 0; seam < visibleCount - 1; seam++)
        {
            var leftRegion = visible[seam];
            var rightRegion = visible[seam + 1];
            if ((leftRegion == WorkbenchRegion.Sidebar && !_leftPinned) ||
                (rightRegion == WorkbenchRegion.Sidebar && !_leftPinned) ||
                (leftRegion == WorkbenchRegion.Inspector && !_rightPinned) ||
                (rightRegion == WorkbenchRegion.Inspector && !_rightPinned))
            {
                continue;
            }

            var isLeftOfMain = seam < mainPos;
            var anchor = isLeftOfMain ? Align.Start : Align.End;
            var seamOffset = 0f;
            if (isLeftOfMain)
            {
                for (var k = 0; k <= seam; k++)
                {
                    seamOffset += GetFixedRegionWidth(visible[k]);
                    if (k > 0)
                    {
                        seamOffset += 1f;
                    }
                }
            }
            else
            {
                for (var k = visibleCount - 1; k > seam; k--)
                {
                    seamOffset += GetFixedRegionWidth(visible[k]);
                    if (k < visibleCount - 1)
                    {
                        seamOffset += 1f;
                    }
                }
            }

            if (seam == 0)
            {
                ui.ForgeVerticalSplitterOverlay(_splitterLeftDrag, DragLeftSplitterCommand, SplitterLeftId, anchor, seamOffset, Loc.Instance["workbench.splitter.left"]);
            }
            else
            {
                ui.ForgeVerticalSplitterOverlay(_splitterRightDrag, DragRightSplitterCommand, SplitterRightId, anchor, seamOffset, Loc.Instance["workbench.splitter.right"]);
            }
        }
    }

    private void RenderActiveTabDragPreview(Ui<Command> ui, ForgePalette p)
    {
        if (!Drag.Active || ResolveTabDragPreview(Drag.Payload) is not { } preview)
        {
            return;
        }

        using (ui.DragPreview())
        {
            using (ui.Row()
                .Height(ForgeMetrics.TabHeight)
                .Pad(new Edges(10f, 0f, preview.CanClose ? 6f : 10f, 0f))
                .Gap(6f)
                .Radius(ForgeMetrics.TabTopRadius)
                .Fill(p.CardBg)
                .Border(1.5f, p.BrandAction)
                .Shadow(p.ShadowPopover)
                .ItemsCenter())
            {
                if (preview.Icon is not null)
                {
                    ui.Icon(preview.Icon).Size(ForgeMetrics.IconGlyphSize).TextColor(p.BrandAction).Decorative();
                }

                ui.Text(preview.Title).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary);
                if (preview.CanClose)
                {
                    ui.Icon(ForgeIcons.Close).Size(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Decorative();
                }
            }
        }
    }

    private (VectorPath? Icon, string Title, bool CanClose)? ResolveTabDragPreview(long payload)
    {
        switch (ClassifyTabDrag(payload))
        {
            case TabDragGroup.Main:
                for (var i = 0; i < _tabs.Count; i++)
                {
                    if (_tabs[i].DragKey == payload)
                    {
                        var tab = _tabs[i];
                        return (tab.Icon, tab.Title, tab.CanClose);
                    }
                }
                break;
            case TabDragGroup.Bottom:
                for (var i = 0; i < _bottomTabs.Count; i++)
                {
                    if (_bottomTabs[i].DragKey == payload)
                    {
                        var tab = _bottomTabs[i];
                        return (tab.Icon, tab.Title, tab.CanClose);
                    }
                }
                break;
            case TabDragGroup.Preview:
                for (var i = 0; i < _previewTabs.Count; i++)
                {
                    var tab = _previewTabs[i];
                    if (tab.DragKey == payload)
                    {
                        return (tab.IsChangesTab ? null : ForgeIcons.Document, tab.Title, !tab.IsChangesTab);
                    }
                }
                break;
            case TabDragGroup.RightTop:
            {
                var page = (int)(payload - RightTopTabDragKeyBase);
                if (page >= 0 && page < _floatedRightTopPages.Length && !_floatedRightTopPages[page])
                {
                    return (null, RightTopTabTitle(page), false);
                }
                break;
            }
            case TabDragGroup.RightBottom:
            {
                var page = (int)(payload - RightBottomTabDragKeyBase);
                if (page >= 0 && page < _floatedRightBottomPages.Length && !_floatedRightBottomPages[page])
                {
                    return (null, RightBottomTabTitle(page), false);
                }
                break;
            }
        }

        return null;
    }

    private void RenderRegionSlot(Ui<Command> ui, ForgePalette p, WorkbenchRegion region, int slot, bool isRegionDrag)
    {
        var container = ui.Column(id: RegionSlotIds[(int)region])
            .MinWidth(0f)
            .MinHeight(0f);

        switch (region)
        {
            case WorkbenchRegion.Sidebar:
                container.Width(_leftPinned ? _sidebarWidth : DockAutoHideWidth).FillHeight().KeepSize();
                break;
            case WorkbenchRegion.Main:
                container.Grow().FillHeight();
                break;
            case WorkbenchRegion.Inspector:
                container.Width(GetFixedRegionWidth(WorkbenchRegion.Inspector)).FillHeight().KeepSize();
                break;
        }

        var dropCmd = DropRegionOnSlotCommand(slot);
        container.OnDrop(dropCmd);

        using (container)
        {
            if (IsRegionInsidePinnedPreviewCover(region))
            {
                ui.Box().Grow().FillWidth().Fill(p.WindowBg);
            }
            else
            {
                switch (region)
                {
                    case WorkbenchRegion.Sidebar:
                        RenderParityLeftSidebar(ui, p, RegionDragKeyBase + (long)WorkbenchRegion.Sidebar);
                        break;
                    case WorkbenchRegion.Main:
                        RenderCenterPane(ui, p, RegionDragKeyBase + (long)WorkbenchRegion.Main);
                        break;
                    case WorkbenchRegion.Inspector:
                        RenderParityRightSidebar(ui, p, RegionDragKeyBase + (long)WorkbenchRegion.Inspector);
                        break;
                }
            }

            if (isRegionDrag)
            {
                var isHovered = ui.IsDragOver(dropCmd);
                ui.Box()
                    .Absolute(0f, 0f)
                    .FillWidth()
                    .FillHeight()
                    .HitTest(false)
                    .Radius(2f)
                    .Fill(p.BrandTint)
                    .Border(isHovered ? 2f : 1f, p.BrandAction)
                    .Opacity(isHovered ? 0.95f : 0.55f);
            }
        }
    }



    private void RenderCenterPane(Ui<Command> ui, ForgePalette p, long dragRegionKey)
    {
        using (ui.Column(id: "workbench_center_pane").Grow().MinWidth(0f).MinHeight(0f).Gap(0f))
        {
            var measuredHeight = BoundsOf("workbench_center_pane").Height;
            if (measuredHeight > 0 && MathF.Abs(measuredHeight - _centerPaneHeight) >= 0.5f)
            {
                _centerPaneHeight = measuredHeight;
            }

            NormalizeMainGroupState();
            NormalizeActiveMainTab();
            var bottomVisible = IsBottomGroupVisibleForLayout();
            var mainMinimized = IsMainGroupMinimizedNow();
            var bottomMinimized = bottomVisible && IsBottomGroupMinimizedNow();

            if (mainMinimized)
            {
                using (ui.Column().FillWidth().Height(MainTitleBarHeight).KeepSize().MinHeight(0f))
                {
                    RenderMainDocumentAndChat(ui, p, dragRegionKey, minimized: true);
                }
            }
            else
            {
                RenderMainDocumentAndChat(ui, p, dragRegionKey, minimized: false);
            }

            if (!bottomVisible)
            {
                return;
            }

            if (mainMinimized && bottomMinimized)
            {
                using (ui.Column().FillWidth().Height(BottomTitleBarHeight).KeepSize().MinHeight(0f))
                {
                    RenderBottomGroupPanel(ui, p);
                }

                ui.Box().Grow().FillWidth().Fill(p.WindowBg);
                return;
            }

            if (mainMinimized)
            {
                ui.ForgeHorizontalSplitterGap();
                using (ui.Column().Grow().FillWidth().MinHeight(0f))
                {
                    RenderBottomGroupPanel(ui, p);
                }

                return;
            }

            var maxHeight = Math.Max(BottomMinHeight, _centerPaneHeight - BottomMinHeight - BottomSplitterHeight);
            var clampedHeight = Math.Clamp(_bottomDockHeight, BottomMinHeight, maxHeight);
            if (!bottomMinimized && MathF.Abs(clampedHeight - _bottomDockHeight) >= 0.5f)
            {
                _bottomDockHeight = clampedHeight;
            }

            var bottomH = bottomMinimized ? BottomTitleBarHeight : clampedHeight;
            using (ui.Column().FillWidth().Height(bottomH + BottomSplitterHeight).MinHeight(0f))
            {
                ui.ForgeHorizontalSplitterGap();
                using (ui.Column().Grow().FillWidth().MinHeight(0f))
                {
                    RenderBottomGroupPanel(ui, p);
                }

                if (!bottomMinimized)
                {
                    // The overlay sits in the bottom group's wrapper so its seam follows the height the layout gives
                    // the group, even when a tall docked panel squeezes it below the requested height.
                    ui.ForgeHorizontalSplitterOverlay(_splitterBottomDrag, DragBottomSplitterCommand, SplitterBottomId, Align.Start, 0f, Loc.Instance["workbench.splitter.bottom"]);
                }
            }
        }
    }

    private void RefreshMainTabOverflow()
    {
        _mainOverflowTabIndices.Clear();
        if (_tabs.Count == 0)
        {
            _mainOverflowOpen = false;
            _mainOverflowSignature = 0;
            return;
        }

        var lane = BoundsOf(MainTabStripLaneId);
        var needsLayoutPass = lane.Width <= 0f;
        if (lane.Width > 0f)
        {
            var left = lane.X - 0.5f;
            var right = lane.X + lane.Width + 0.5f;
            for (var i = 0; i < _tabs.Count; i++)
            {
                var tab = _tabs[i];
                if (_floatingMainTabIds.Contains(tab.Id))
                {
                    continue;
                }

                var bounds = BoundsOf(tab.Id);
                if (bounds.Width <= 0f)
                {
                    needsLayoutPass = true;
                    continue;
                }

                if (bounds.X < left || bounds.X + bounds.Width > right)
                {
                    _mainOverflowTabIndices.Add(i);
                }
            }
        }

        if (_mainOverflowTabIndices.Count == 0)
        {
            _mainOverflowOpen = false;
        }

        var count = _mainOverflowTabIndices.Count;
        var signature = count == 0
            ? 0L
            : ((long)count << 32) |
              ((long)_mainOverflowTabIndices[0] << 16) |
              (long)_mainOverflowTabIndices[count - 1];
        if (needsLayoutPass || signature != _mainOverflowSignature)
        {
            _mainOverflowSignature = signature;
            Post(MainTabStripResizedCommand);
        }
    }

    [Command]
    private void MainTabStripResized() => Invalidate();

    [Command]
    private void ToggleMainTabOverflow()
    {
        _mainOverflowOpen = !_mainOverflowOpen;
        if (_mainOverflowOpen
            && _activeTabIndex >= 0
            && _activeTabIndex < _tabs.Count
            && !_floatingMainTabIds.Contains(_tabs[_activeTabIndex].Id))
        {
            ScrollIntoView(_tabs[_activeTabIndex].Id);
        }
    }

    [Command]
    private void DismissMainTabOverflow() => _mainOverflowOpen = false;

    [Command]
    private void OpenMainOverflowTab(int index)
    {
        _mainOverflowOpen = false;
        SelectTab(index);
        if (index >= 0 && index < _tabs.Count)
        {
            ScrollIntoView(_tabs[index].Id);
        }
    }

    private void RenderMainDocumentAndChat(Ui<Command> ui, ForgePalette p, long dragRegionKey, bool minimized)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            NormalizeActiveMainTab();
            var isRegionDrag = Drag.Active && Drag.Payload >= RegionDragKeyBase && Drag.Payload < RegionDragKeyBase + 3;
            var isMainTabDrag = ActiveTabDragGroup == TabDragGroup.Main;
            _tabSpecBuffer.Clear();
            for (var i = 0; i < _tabs.Count; i++)
            {
                var tab = _tabs[i];
                if (_floatingMainTabIds.Contains(tab.Id))
                {
                    continue;
                }

                _tabSpecBuffer.Add(new ForgeChromeTabSpec<Command>(
                    Id: tab.Id,
                    Title: tab.Title,
                    IsActive: i == _activeTabIndex,
                    OnSelect: SelectTabCommand(i),
                    Icon: tab.Icon,
                    IconTone: tab.Tone,
                    CanClose: tab.CanClose,
                    IsDirty: tab.IsDirty,
                    OnClose: CloseTabCommand(i),
                    OnContextMenu: OpenTabContextMenuCommand(i),
                    DragKey: tab.DragKey,
                    Tooltip: tab.Title));
            }

            RefreshMainTabOverflow();
            using (ui.BeginForgeChromeTabStrip(
                _tabSpecBuffer,
                ForgeIcons.Close,
                Loc.Instance["workbench.tabs.regionName"],
                onDropTabLane: isRegionDrag ? null : DropMainTabCommand,
                draggedTabKey: isMainTabDrag ? Drag.Payload : null,
                dragRegionKey: dragRegionKey,
                dropGapId: "main_tab_drop_gap",
                id: "main_tab_strip",
                laneId: MainTabStripLaneId,
                onResize: MainTabStripResizedCommand))
            {
                if (_mainOverflowTabIndices.Count > 0)
                {
                    ForgeTitleBarIconButton(
                        ui,
                        p,
                        ForgeIcons.EllipsisSolid,
                        Loc.Instance["workbench.moreTabs"],
                        ToggleMainTabOverflowCommand,
                        tooltip: Loc.Instance["workbench.moreTabs"],
                        id: "main_tab_overflow");
                    if (_mainOverflowOpen)
                    {
                        using (ui.ForgeFlyout(
                            DismissMainTabOverflowCommand,
                            placement: PopupPlacement.BelowEnd,
                            minWidth: 180f,
                            maxWidth: 240f,
                            id: "main_tab_overflow_flyout"))
                        {
                            for (var oi = 0; oi < _mainOverflowTabIndices.Count; oi++)
                            {
                                var index = _mainOverflowTabIndices[oi];
                                if (index < 0 || index >= _tabs.Count)
                                {
                                    continue;
                                }

                                var tab = _tabs[index];
                                ui.ForgeMenuRow(tab.Title, OpenMainOverflowTabCommand(index), id: "tab-" + tab.Id + "-overflow-item");
                            }
                        }
                    }
                }

                var newSessionTip = Loc.Instance["tree.branchNewSession"];
                ForgeTitleBarIconButton(
                    ui,
                    p,
                    ForgeIcons.ChatAdd,
                    newSessionTip,
                    NewSessionInCurrentBranchCommand,
                    tooltip: newSessionTip,
                    id: "main_tab_new_session");

                if (IsMainGroupMinimizableNow())
                {
                    var mainMinimized = IsMainGroupMinimizedNow();
                    var mainMinimizeTip = mainMinimized
                        ? Loc.Instance["prompts.action.revert"]
                        : Loc.Instance["workbench.minimizePanel"];
                    ForgeTitleBarIconButton(
                        ui,
                        p,
                        mainMinimized ? ForgeIcons.ArrowMaximizeVertical : ForgeIcons.Minimize,
                        mainMinimizeTip,
                        ToggleMainGroupMinimizeCommand,
                        tooltip: mainMinimizeTip,
                        id: "panel-main-minimize");
                }

                if (GetActiveMainTab() is not null)
                {
                    ForgeTitleBarIconButton(
                        ui,
                        p,
                        ForgeIcons.WindowExternal,
                        Loc.Instance["workbench.float"],
                        FloatActiveMainTabCommand,
                        tooltip: Loc.Instance["workbench.float"],
                        id: "panel-main-float");
                }

                if (_contextMenuTabIndex >= 0 && _contextMenuTabIndex < _tabs.Count)
                {
                    using (ui.ForgeContextMenu(
                        DismissTabContextMenuCommand,
                        minWidth: 180f,
                        maxWidth: 260f,
                        id: "workbench_tab_ctx_menu"))
                    {
                        ui.ForgeMenuRow(
                            Loc.Instance["workbench.float"],
                            FloatMainTabFromMenuCommand(_contextMenuTabIndex));
                        ui.ForgeMenuRow(
                            Loc.Instance["workbench.tabs.closeCurrent"],
                            CloseTabFromMenuCommand(_contextMenuTabIndex));
                        ui.ForgeMenuRow(
                            Loc.Instance["workbench.closeOtherTabs"],
                            CloseOtherTabsCommand(_contextMenuTabIndex));
                    }
                }
            }

            if (minimized)
            {
                SyncHomeVisibility(false);
                if (_floatingBottomTabApps.Count > 0)
                {
                    InvalidateFloatingBottomTabWindows();
                }

                if (_floatingItemApps.Count > 0)
                {
                    InvalidateFloatingPanelWindows();
                }

                return;
            }

            var activeTab = GetActiveMainTab();
            SyncHomeVisibility(activeTab is null);
            if (activeTab is null)
            {
                RenderHomePage(ui, p);
            }
            else if (activeTab.Kind == WorkbenchTabKind.Conversation)
            {
                RenderConversationSurface(ui, p, includeComposer: true);
            }
            else if (activeTab.CodeState is { } codeState)
            {
                if (codeState.IsImageFile)
                {
                    RenderCodeImagePreview(ui, p, codeState);
                }
                else
                {
                    EnsureCodeLspForState(codeState);
                    if (codeState.IsMarkdownFile && codeState.IsMarkdownPreview && codeState.MarkdownDoc is not null)
                    {
                        codeState.EditorMetrics.Shaper = null;
                    }
                    else
                    {
                        codeState.EditorMetrics.Shaper = Context.Shaper;
                    }
                    var editorBounds = BoundsOf(ForgeCodeDiffView.CodeEditorFieldId);
                    using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
                    {
                        ui.RenderForgeCodeEditor(
                            activeTab.Id,
                            codeState.RelativePath,
                            codeState.Language,
                            codeState.Editor,
                            codeState.UseDisplayRuns ? codeState.DisplayRuns : codeState.SyntaxRuns,
                            codeState.FindEditor,
                            codeState.FindMatches,
                            codeState.FindTruncated,
                            codeState.CurrentMatchIndex,
                            codeState.WordWrap,
                            codeState.IsReadOnly,
                            codeState.IsDirty,
                            codeState.IsMarkdownFile,
                            codeState.IsMarkdownPreview,
                            codeState.MarkdownDoc,
                            codeState.ShowLineNumbers,
                            _editorAutoFolding,
                            _editorShowInlayHints,
                            InlayHintsForCodeState(codeState),
                            MarksForCodeState(codeState),
                            LspUiStateFor(codeState),
                            showReviewTools: false,
                            draftCount: 0,
                            reviewComments: null,
                            lostReviewComments: null,
                            codeState.ReviewComposer,
                            codeState.LinePointer,
                            codeState.InlayPointer,
                            codeState.ContextMenuMode,
                            codeState.ContextSubmenu,
                            codeState.ContextSubmenuPointers,
                            IsLspCompletionOpenFor(codeState),
                            HasCodeActionsForState(codeState),
                            codeState.EditorControl,
                            codeState.EditorMetrics,
                            codeState.ReplaceEditor,
                            codeState.ReplaceOpen,
                            codeState.FindOpen,
                            editorBounds.Width,
                            editorBounds.Height,
                            EditorDisplayOptions,
                            _keymap,
                            in _codeEditorCallbacks);
                        RenderCodeLspPanels(ui, p, codeState);
                    }
                }
            }
            else
            {
                RenderCodeTabPreview(ui, p, activeTab.Title, activeTab.CodePreview ?? DefaultCodePreview);
            }
        }

        if (_floatingBottomTabApps.Count > 0)
        {
            InvalidateFloatingBottomTabWindows();
        }

        if (_floatingItemApps.Count > 0)
        {
            InvalidateFloatingPanelWindows();
        }
    }

    private static void RenderCodeTabPreview(Ui<Command> ui, ForgePalette p, string fileName, string codePreview)
    {
        using (ui.Column().Grow().MinHeight(0f).Pad(14f).Gap(10f).Fill(p.CardBg))
        {
            using (ui.Row().Gap(8f).ItemsCenter())
            {
                ui.Icon(ForgeIcons.Code).Size(15f).TextColor(p.BrandAction).Decorative();
                ui.Text(fileName).Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeMd).TextColor(p.TextPrimary);
                ui.ForgeStatusPill(Loc.Instance["workbench.codePreview.readOnly"], ForgeTone.Brand);
            }

            using (ui.Column(id: "code_tab_preview_text")
                .Grow()
                .MinHeight(0f)
                .Pad(12f)
                .Radius(ForgeMetrics.RadiusSm)
                .Fill(p.SurfaceInput)
                .Border(1f, p.Border)
                .Scroll()
                .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                .Selectable(true)
                .OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand("code_tab_preview_text")))
            {
                ui.Text(codePreview)
                    .Font(ForgeFonts.Code)
                    .FontSize(ForgeMetrics.FontSizeCode)
                    .TextColor(p.TextPrimary);
            }
        }
    }

    // Internal test helpers for HeadlessHost verification
    internal int TranscriptCount => _transcriptItems.Count;
    internal bool IsTranscriptAtEnd => _transcriptRows.AtEnd;
    internal bool IsComposerEditorFocused => FocusIsIn(ComposerEditorId);

    internal void ClearTranscriptForTest()
    {
        ForgeMarkdownCache.Clear();
        ClearTranscriptImageCache();
        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        RefreshTelemetryText();
        Invalidate();
    }

    internal void TriggerSlashPopupForTest()
    {
        SetComposerEditorTextNoTrack("/", 1, 1);
        UpdateComposerSuggestionsCore();
        if (_composerPopup != ForgeComposerPopupKind.SlashCommand)
        {
            _composerPopup = ForgeComposerPopupKind.SlashCommand;
        }

        Invalidate();
    }

    internal void TriggerMentionPopupForTest()
    {
        SetComposerEditorTextNoTrack("@", 1, 1);
        UpdateComposerSuggestionsCore();
        if (_composerPopup != ForgeComposerPopupKind.AtMention)
        {
            _composerPopup = ForgeComposerPopupKind.AtMention;
        }

        Invalidate();
    }

    internal void DismissComposerPopupForTest()
    {
        CloseComposerSuggestionPopup(clearEntries: true);
        Invalidate();
    }

    internal void ScrollToTopForTest()
    {
        if (_transcriptItems.Count > 0)
        {
            _transcriptRows.ShowAtTop(0, 0f);
            ScrollToRow(TranscriptListId, 0);
            RefreshTelemetryText();
            Invalidate();
        }
    }

    internal void JumpToLatestForTest()
    {
        if (_transcriptItems.Count > 0)
        {
            ScrollTranscriptToEnd();
            RefreshTelemetryText();
            Invalidate();
        }
    }

    internal void OpenRowContextMenuForTest(int rowIndex)
    {
        _contextMenuRowIndex = rowIndex;
        Invalidate();
    }

    internal void SwapRegionsForTest(int a, int b)
    {
        if (a >= 0 && a < _regionOrder.Length && b >= 0 && b < _regionOrder.Length)
        {
            (_regionOrder[a], _regionOrder[b]) = (_regionOrder[b], _regionOrder[a]);
            Invalidate();
        }
    }

    internal int RegionOrderSlotForTest(int slot) =>
        slot >= 0 && slot < _regionOrder.Length ? (int)_regionOrder[slot] : -1;

    internal int TranscriptTopRowForTest => _transcriptRows.TopRow;
    internal float TranscriptScrollYForTest => ScrollOffsetOf(TranscriptListId).Y;
    internal float TranscriptScrollRangeYForTest => ScrollRangeOf(TranscriptListId).Y;

    /// <summary>Zero-allocation flyweight-backed virtual list so 100k+ stress rows add ~0 MB of managed objects.</summary>
    private sealed class ForgeVirtualTranscriptList : IReadOnlyList<ForgeTranscriptItem>
    {
        private static readonly Lazy<ForgeTranscriptItem[]> StressTemplates = new(CreateStressTemplates);
        private readonly List<ForgeTranscriptItem> _headItems = [];
        private readonly List<ForgeTranscriptItem> _tailItems = [];
        private int _stressCount;

        public int Count => _headItems.Count + _stressCount + _tailItems.Count;

        public bool IsRealRow(int index) =>
            index >= 0 && (index < _headItems.Count || (index >= _headItems.Count + _stressCount && index < Count));

        public void Add(ForgeTranscriptItem item)
        {
            if (_stressCount == 0)
            {
                _headItems.Add(item);
            }
            else
            {
                _tailItems.Add(item);
            }
        }

        public void ReplaceAt(int index, ForgeTranscriptItem item)
        {
            if (index >= 0 && index < _headItems.Count)
            {
                _headItems[index] = item;
            }
            else if (index >= _headItems.Count + _stressCount)
            {
                var tailIndex = index - _headItems.Count - _stressCount;
                if (tailIndex >= 0 && tailIndex < _tailItems.Count)
                {
                    _tailItems[tailIndex] = item;
                }
            }
        }

        public void InsertRange(int index, IReadOnlyList<ForgeTranscriptItem> items)
        {
            if (items.Count == 0)
            {
                return;
            }

            if (_stressCount > 0)
            {
                if (index <= _headItems.Count)
                {
                    _headItems.InsertRange(index, items);
                }
                else
                {
                    var tailIndex = Math.Clamp(index - _headItems.Count - _stressCount, 0, _tailItems.Count);
                    _tailItems.InsertRange(tailIndex, items);
                }

                return;
            }

            var clamped = Math.Clamp(index, 0, _headItems.Count);
            _headItems.InsertRange(clamped, items);
        }

        public void RefreshLocalizedText()
        {
            for (var i = 0; i < _headItems.Count; i++)
            {
                _headItems[i].RefreshLocalizedText();
            }

            for (var i = 0; i < _tailItems.Count; i++)
            {
                _tailItems[i].RefreshLocalizedText();
            }
        }

        public void RemoveAt(int index)
        {
            if (index < 0 || index >= Count)
            {
                return;
            }

            if (index < _headItems.Count)
            {
                _headItems.RemoveAt(index);
            }
            else if (index >= _headItems.Count + _stressCount)
            {
                _tailItems.RemoveAt(index - _headItems.Count - _stressCount);
            }
            else
            {
                _stressCount = Math.Max(0, _stressCount - 1);
            }
        }

        public void AddVirtualStressRows(int count)
        {
            if (count > 0)
            {
                _stressCount += count;
            }
        }

        public void Clear()
        {
            _headItems.Clear();
            _tailItems.Clear();
            _stressCount = 0;
        }

        public ForgeTranscriptItem this[int index]
        {
            get
            {
                if (index < _headItems.Count)
                {
                    return _headItems[index];
                }

                var afterHead = index - _headItems.Count;
                if (afterHead < _stressCount)
                {
                    var pool = StressTemplates.Value;
                    return pool[afterHead % pool.Length];
                }

                return _tailItems[afterHead - _stressCount];
            }
        }

        public IEnumerator<ForgeTranscriptItem> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private static ForgeTranscriptItem[] CreateStressTemplates()
        {
            var families = AllStepFamilies;
            var pool = new ForgeTranscriptItem[families.Length * 3];
            for (var f = 0; f < families.Length; f++)
            {
                var famA = families[f];
                var famB = families[(f + 5) % families.Length];
                var idx = f * 3;
                pool[idx] = new ForgeTranscriptItem
                {
                    Id = "stress_u",
                    Kind = ForgeTranscriptRowKind.UserMessage,
                    AuthorLabel = "你",
                    Timestamp = "压测",
                    HasRailBelow = true,
                    Text = "十万级虚拟化压测消息：检验 ListRows + 享元数据源在 100,000+ 行下的平滑滚动与近零内存增量。",
                };
                pool[idx + 1] = new ForgeTranscriptItem
                {
                    Id = "stress_t",
                    Kind = ForgeTranscriptRowKind.TurnProcess,
                    TurnStatus = ForgeTurnStatus.Completed,
                    HasRailAbove = true,
                    HasRailBelow = true,
                    StepSummaryText = "压测阶段 · 2 个工具调用",
                    ElapsedText = "0.4s",
                    IsStepsExpanded = false,
                    Segments =
                    [
                        new ForgeDurationSegment(famA, famA.ToString(), 1.2f, "0.2s", StepIndex: 0),
                        new ForgeDurationSegment(famB, famB.ToString(), 1.0f, "0.2s", StepIndex: 1),
                    ],
                };
                pool[idx + 2] = new ForgeTranscriptItem
                {
                    Id = "stress_a",
                    Kind = ForgeTranscriptRowKind.AssistantResponse,
                    AuthorLabel = Loc.Instance["lifecycle.alreadyRunning.title"],
                    ModelBadge = "压测",
                    Timestamp = "压测",
                    HasRailAbove = true,
                    Text = "虚拟化响应：仅视口可见行进入排版与渲染，离屏行零堆分配与零渲染开销。",
                };
            }

            return pool;
        }
    }
}
