using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private sealed class FloatingCommandBinding(Command inner, ForgeFloatingItem item, string sessionId)
    {
        public Command Inner { get; } = inner;
        public ForgeFloatingItem Item { get; } = item;
        public string SessionId { get; } = sessionId;
    }

    private sealed class FloatingCommandContext
    {
        private readonly ForgeWorkbenchPrototypeApp _app;
        private readonly ForgeFloatingItem _item;

        public FloatingCommandContext(ForgeWorkbenchPrototypeApp app, ForgeFloatingItem item, string sessionId)
        {
            _app = app;
            _item = item;
            SessionId = sessionId;
        }

        public string SessionId { get; }

        public ForgeTranscriptCallbacks<Command>? TranscriptCallbacks { get; set; }

        public ForgeComposerCallbacks<Command>? ComposerCallbacks { get; set; }

        public Command Wrap(Command command) => _app.WrapFloatingCommand(command, _item, SessionId);
    }

    private readonly Dictionary<ForgeFloatingItem, FloatingCommandContext> _floatingCommandContexts = new();
    private readonly Dictionary<ForgeFloatingItem, ForgeComposerControl<Command>> _floatingComposerControls = new();
    private readonly Dictionary<ForgeFloatingItem, string> _floatingComposerControlSessions = new();
    private ForgeFloatingPanelWindowApp? _activeFloatingUiApp;
    private ForgeFloatingBottomTabWindowApp? _activeFloatingBottomTabUiApp;
    private Ui<Command>? _floatingRenderUi;
    private ForgeSessionUiState? _floatingSwapSavedResident;
    private ForgeSessionUiState? _floatingSwapSavedResidentBuffer;
    private CachedComposerState? _floatingSwapSavedResidentComposer;
    private SessionInfo? _floatingSwapResidentSession;
    private bool _floatingSwapResidentReadOnly;
    private string _floatingSwapResidentSessionId = string.Empty;
    private string _floatingSwapTargetSessionId = string.Empty;
    private float _floatingSwapSavedCenterPaneHeight;
    private float _floatingSwapSavedBottomDockHeight;
    private bool _floatingSwapExitDeferred;

    private new bool HasTextSelection =>
        _activeFloatingBottomTabUiApp?.HasTextSelection ?? _activeFloatingUiApp?.HasTextSelection ?? base.HasTextSelection;

    private new void Focus(ElementId id)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.Focus(id);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.Focus(id);
            return;
        }

        base.Focus(id);
    }

    private new void Focus(ElementId id, int row)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.Focus(id, row);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.Focus(id, row);
            return;
        }

        base.Focus(id, row);
    }

    private new void ScrollIntoView(ElementId id)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.ScrollIntoView(id);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.ScrollIntoView(id);
            return;
        }

        base.ScrollIntoView(id);
    }

    private new void ScrollToRow(ElementId id, int row)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.ScrollToRow(id, row);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.ScrollToRow(id, row);
            return;
        }

        base.ScrollToRow(id, row);
    }

    private new void ScrollToRow(ElementId id, int row, bool center)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.ScrollToRow(id, row, center);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.ScrollToRow(id, row, center);
            return;
        }

        base.ScrollToRow(id, row, center);
    }

    // As UiApp.ScrollTo, with its vertical, horizontal order and its optional horizontal amount, so a scroll of a
    // floating surface is forwarded whoever asks for it.
    private new void ScrollTo(ElementId id, float y, float x = float.NaN)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.ScrollTo(id, y, x);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.ScrollTo(id, y, x);
            return;
        }

        base.ScrollTo(id, y, x);
    }

    private new System.Numerics.Vector2 ScrollOffsetOf(ElementId id)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            return tabApp.ScrollOffsetOf(id);
        }

        if (_activeFloatingUiApp is { } app)
        {
            return app.ScrollOffsetOf(id);
        }

        return base.ScrollOffsetOf(id);
    }

    private new RectF BoundsOf(ElementId id) =>
        _activeFloatingBottomTabUiApp is { } tabApp
            ? tabApp.BoundsOf(id)
            : _activeFloatingUiApp is { } app ? app.BoundsOf(id) : base.BoundsOf(id);

    private new RectF LaidOutBoundsOf(ElementId id) =>
        _activeFloatingBottomTabUiApp is { } tabApp
            ? tabApp.LaidOutBoundsOf(id)
            : _activeFloatingUiApp is { } app ? app.LaidOutBoundsOf(id) : base.LaidOutBoundsOf(id);

    private new bool FocusIsIn(ElementId id) =>
        _activeFloatingBottomTabUiApp is { } tabApp
            ? tabApp.FocusIsIn(id)
            : _activeFloatingUiApp is { } app ? app.FocusIsIn(id) : base.FocusIsIn(id);

    private new int SelectedText(ref char[] buffer) =>
        _activeFloatingBottomTabUiApp is { } tabApp
            ? tabApp.SelectedText(ref buffer)
            : _activeFloatingUiApp is { } app ? app.SelectedText(ref buffer) : base.SelectedText(ref buffer);

    private new void SelectAllText(ElementId id)
    {
        if (_activeFloatingBottomTabUiApp is { } tabApp)
        {
            tabApp.SelectAllText(id);
            return;
        }

        if (_activeFloatingUiApp is { } app)
        {
            app.SelectAllText(id);
            return;
        }

        base.SelectAllText(id);
    }

    private new void Invalidate()
    {
        base.Invalidate();
        _activeFloatingUiApp?.Invalidate();
        _activeFloatingBottomTabUiApp?.Invalidate();
        foreach (var app in _floatingItemApps.Values)
        {
            app.Invalidate();
        }
    }

    private new void At(double time, Command command)
    {
        if (_floatingRenderUi is { } ui)
        {
            ui.At(time, command);
            return;
        }

        base.At(time, command);
    }

    private bool IsFloatingConversationTab(string sessionId)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.Kind == WorkbenchTabKind.Conversation &&
                string.Equals(tab.SessionId, sessionId, StringComparison.Ordinal) &&
                _floatingMainTabIds.Contains(tab.Id))
            {
                return true;
            }
        }

        return false;
    }

    private void InvalidateFloatingConversationWindow(string sessionId)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            if (tab.Kind == WorkbenchTabKind.Conversation &&
                string.Equals(tab.SessionId, sessionId, StringComparison.Ordinal) &&
                _floatingMainTabIds.Contains(tab.Id))
            {
                var item = new ForgeFloatingItem(ForgeFloatingItemKind.MainTab, -1, tab.Id);
                if (_floatingItemApps.TryGetValue(item, out var app))
                {
                    app.Invalidate();
                }

                return;
            }
        }
    }

    private bool EnterFloatingTranscriptSession(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) ||
            string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (IsRevertNavigationBlocked)
        {
            _statusMessage = Loc.Instance["session.message.revertInProgress"];
            return false;
        }

        if (_floatingSwapSavedResident is not null ||
            !_sessionUiStates.TryGetValue(sessionId, out var state))
        {
            return false;
        }

        _floatingSwapResidentSession = _activeLiveSession;
        _floatingSwapResidentReadOnly = _activeLiveSessionReadOnly;
        _floatingSwapResidentSessionId = _activeLiveSession?.Id ?? string.Empty;
        var swapBuffer = _floatingSwapSavedResidentBuffer ??= CreateEmptySessionSnapshot(_floatingSwapResidentSessionId);
        swapBuffer.SessionId = _floatingSwapResidentSessionId;
        CaptureSessionSnapshotInto(swapBuffer);
        _floatingSwapSavedResident = swapBuffer;
        _floatingSwapSavedResidentComposer = CaptureComposerState();
        _floatingSwapSavedCenterPaneHeight = _centerPaneHeight;
        _floatingSwapSavedBottomDockHeight = _bottomDockHeight;
        _floatingSwapTargetSessionId = sessionId;
        _floatingSwapExitDeferred = false;

        var targetSession = FindLiveSessionInfoById(sessionId) ?? state.Session;
        _activeLiveSession = targetSession ?? _floatingSwapResidentSession;
        _activeLiveSessionReadOnly = targetSession is null || targetSession.Status != SessionStatus.Active;
        ResetComposerVolatileFlagsForSwap();
        var targetComposer = TakeComposerSessionStateForSwap(sessionId) ?? new CachedComposerState();
        InstallComposerState(targetComposer, sessionId);
        ApplySessionSnapshot(state);
        FlushDeferredLiveResponse();
        AdoptLiveBackgroundJobsForSession(sessionId, notifyUi: false);
        RefreshAutomationBannerState();
        RefreshTelemetryText();
        return true;
    }

    private void ExitFloatingTranscriptSession()
    {
        if (_floatingSwapSavedResident is not { } savedResident)
        {
            return;
        }

        var targetId = _floatingSwapTargetSessionId;
        if (!string.IsNullOrEmpty(targetId) &&
            _sessionUiStates.TryGetValue(targetId, out var targetState))
        {
            CaptureSessionSnapshotInto(targetState);
        }

        if (!string.IsNullOrEmpty(targetId))
        {
            StoreComposerSessionState(targetId, CaptureComposerState());
        }

        _activeLiveSession = _floatingSwapResidentSession;
        _activeLiveSessionReadOnly = _floatingSwapResidentReadOnly;
        ApplySessionSnapshot(savedResident);
        FlushDeferredLiveResponse();
        var residentId = _floatingSwapResidentSessionId;
        AdoptLiveBackgroundJobsForSession(residentId, notifyUi: false);
        InstallComposerState(_floatingSwapSavedResidentComposer ?? new CachedComposerState(), residentId);
        _composerControl.Document = _composerEditor;
        _centerPaneHeight = _floatingSwapSavedCenterPaneHeight;
        _bottomDockHeight = _floatingSwapSavedBottomDockHeight;
        _floatingSwapSavedResident = null;
        ReleaseSessionSnapshotReferences(savedResident);
        _floatingSwapSavedResidentComposer = null;
        _floatingSwapResidentSession = null;
        _floatingSwapResidentReadOnly = false;
        _floatingSwapResidentSessionId = string.Empty;
        _floatingSwapTargetSessionId = string.Empty;
        _floatingSwapExitDeferred = false;
        RefreshAutomationBannerState();
        RefreshTelemetryText();
    }

    private void RemoveFloatingItemCaches(ForgeFloatingItem item)
    {
        _floatingCommandContexts.Remove(item);
        _floatingComposerControls.Remove(item);
        _floatingComposerControlSessions.Remove(item);
    }

    private void ClearFloatingItemCaches()
    {
        _floatingCommandContexts.Clear();
        _floatingComposerControls.Clear();
        _floatingComposerControlSessions.Clear();
    }

    private void ResetComposerVolatileFlagsForSwap()
    {
        _composerQueuedChipModels.Clear();
        _composerQueuedAttachmentModels.Clear();
        _composerHasQueuedNonInterjection = false;
        _composerSlotHintIndex = -1;
        _composerSlotHintCount = -1;
        _composerSlotHintText = string.Empty;
        _composerPickedMentionsHintCount = -1;
        _composerPickedMentionsHint = string.Empty;
        _acceptsComposerImages = true;
        _blockedAttachmentKinds = ModelInputs.None;
        _blockedAttachmentHint = null;
        _isResourceInspectorOpen = false;
        _resourceSnapshot = null;
    }

    private void TryExitDeferredFloatingSwap()
    {
        if (!_floatingSwapExitDeferred || IsRevertNavigationBlocked || _forkOperationRunning)
        {
            return;
        }

        _floatingSwapExitDeferred = false;
        if (_floatingSwapSavedResident is null)
        {
            return;
        }

        ExitFloatingTranscriptSession();
        _activeFloatingUiApp?.Invalidate();
        base.Invalidate();
    }

    private Command WrapFloatingCommand(Command inner, ForgeFloatingItem item, string sessionId)
    {
        if (!inner.IsSet)
        {
            return inner;
        }

        return Command.Of<ForgeWorkbenchPrototypeApp, FloatingCommandBinding>(
            this,
            static (app, ui, binding) => app.InvokeFloatingCommand(ui, binding),
            new FloatingCommandBinding(inner, item, sessionId));
    }

    private void InvokeFloatingCommand(UiContext ui, FloatingCommandBinding binding)
    {
        var previousApp = _activeFloatingUiApp;
        _floatingItemApps.TryGetValue(binding.Item, out var app);
        if (app is not null)
        {
            _activeFloatingUiApp = app;
        }

        var swapped = EnterFloatingTranscriptSession(binding.SessionId);
        var deferredExit = false;
        try
        {
            binding.Inner.Invoke(ui, this);
            deferredExit = swapped &&
                (IsRevertNavigationBlocked || _forkOperationRunning) &&
                _floatingSwapSavedResident is not null;
        }
        finally
        {
            if (swapped)
            {
                if (deferredExit)
                {
                    _floatingSwapExitDeferred = true;
                }
                else
                {
                    ExitFloatingTranscriptSession();
                }
            }

            _activeFloatingUiApp = previousApp;
            if (app is not null)
            {
                app.Invalidate();
            }

            base.Invalidate();
        }
    }

    private Func<int, Command> WrapFloatingIndexCommand(
        Func<int, Command> factory,
        ForgeFloatingItem item,
        string sessionId) =>
        index => WrapFloatingCommand(factory(index), item, sessionId);

    private ForgeTranscriptCallbacks<Command> WrapTranscriptCallbacks(
        in ForgeTranscriptCallbacks<Command> source,
        ForgeFloatingItem item,
        string sessionId) =>
        WrapTranscriptCallbacks(source, command => WrapFloatingCommand(command, item, sessionId));

    private static ForgeTranscriptCallbacks<Command> WrapTranscriptCallbacks(
        in ForgeTranscriptCallbacks<Command> source,
        Func<Command, Command> wrap)
    {
        Command W(Command command) => wrap(command);
        Func<int, Command> W1(Func<int, Command> factory) => index => W(factory(index));
        Func<int, int, Command> W2(Func<int, int, Command> factory) => (first, second) => W(factory(first, second));
        Func<int, int, int, Command> W3(Func<int, int, int, Command> factory) => (first, second, third) => W(factory(first, second, third));
        Func<long, Command> WL(Func<long, Command> factory) => value => W(factory(value));
        Func<string, Command> WS(Func<string, Command> factory) => value => W(factory(value));

        return new ForgeTranscriptCallbacks<Command>(
            OnEdgesChanged: W(source.OnEdgesChanged),
            OnJumpToLatest: W(source.OnJumpToLatest),
            OnOpenLink: W1(source.OnOpenLink),
            OnOpenImageLink: source.OnOpenImageLink is { } openImageLink ? url => W(openImageLink(url)) : null,
            OnDismissRowContextMenu: W(source.OnDismissRowContextMenu),
            OnCopySelection: W(source.OnCopySelection),
            OnOpenRowContextMenu: W1(source.OnOpenRowContextMenu),
            OnToggleTurnSteps: W2(source.OnToggleTurnSteps),
            OnToggleStepDetail: W2(source.OnToggleStepDetail),
            OnCopyRow: W1(source.OnCopyRow),
            OnEditUserRow: W1(source.OnEditUserRow),
            OnForkUserRow: W1(source.OnForkUserRow),
            OnApproveRow: W1(source.OnApproveRow),
            OnRejectRow: W1(source.OnRejectRow),
            OnApproveGrantDirectoryRow: source.OnApproveGrantDirectoryRow is { } approveDir ? W1(approveDir) : null,
            OnToggleApprovalArguments: source.OnToggleApprovalArguments is { } toggleApprovalArgs ? W1(toggleApprovalArgs) : null,
            OnSelectQuestionOption: source.OnSelectQuestionOption is { } selectOption ? W2(selectOption) : null,
            OnSubmitQuestion: source.OnSubmitQuestion is { } submitQuestion ? W1(submitQuestion) : null,
            OnToggleQuestionReceipt: source.OnToggleQuestionReceipt is { } toggleReceipt ? W1(toggleReceipt) : null,
            OnToggleQuestionOptions: source.OnToggleQuestionOptions is { } toggleOptions ? W2(toggleOptions) : null,
            OnToggleCompaction: source.OnToggleCompaction is { } toggleCompaction ? W1(toggleCompaction) : null,
            OnOpenTurnCluster: source.OnOpenTurnCluster is { } openCluster ? W3(openCluster) : null,
            OnDrillClusterStep: source.OnDrillClusterStep is { } drillCluster ? W2(drillCluster) : null,
            OnBackToCluster: source.OnBackToCluster is { } backCluster ? W1(backCluster) : null,
            OnRevertUserRow: source.OnRevertUserRow is { } revert ? W1(revert) : null,
            OnRetryTurn: source.OnRetryTurn is { } retry ? W1(retry) : null,
            OnResumeTurn: source.OnResumeTurn is { } resume ? W1(resume) : null,
            OnQuestionSelectSingle: source.OnQuestionSelectSingle is { } selectSingle ? W2(selectSingle) : null,
            OnQuestionToggleMulti: source.OnQuestionToggleMulti is { } toggleMulti ? W2(toggleMulti) : null,
            OnQuestionPrev: source.OnQuestionPrev is { } questionPrev ? W1(questionPrev) : null,
            OnQuestionNext: source.OnQuestionNext is { } questionNext ? W1(questionNext) : null,
            OnQuestionDecline: source.OnQuestionDecline is { } decline ? W1(decline) : null,
            OnQuestionToggleDock: source.OnQuestionToggleDock is { } toggleDock ? W(toggleDock) : null,
            OnOpenAttachment: source.OnOpenAttachment is { } openAttachment ? W2(openAttachment) : null,
            OnToggleDiagramSource: source.OnToggleDiagramSource is { } toggleDiagram ? WL(toggleDiagram) : null,
            OnToggleTurnCollapse: source.OnToggleTurnCollapse is { } toggleCollapse ? W1(toggleCollapse) : null,
            OnCancelBackgroundJob: source.OnCancelBackgroundJob is { } cancelJob ? WS(cancelJob) : null,
            OnOpenNoticeTarget: source.OnOpenNoticeTarget is { } noticeTarget ? W1(noticeTarget) : null,
            OnSelectQuestionQuestion: source.OnSelectQuestionQuestion is { } selectQuestion ? W2(selectQuestion) : null,
            OnToggleNarration: source.OnToggleNarration is { } toggleNarration ? W1(toggleNarration) : null,
            OnCloseTurnDrawer: source.OnCloseTurnDrawer is { } closeDrawer ? W1(closeDrawer) : null,
            OnLoadImage: source.OnLoadImage,
            OnOpenPath: source.OnOpenPath is { } openPath ? WS(openPath) : null,
            OnSelectAllRow: source.OnSelectAllRow is { } selectAll ? W1(selectAll) : null,
            OnDrawerGripDrag: source.OnDrawerGripDrag is { } drawerDrag ? W1(drawerDrag) : null,
            OnFixMermaid: source.OnFixMermaid is { } fixMermaid ? WL(fixMermaid) : null,
            OnOpenMermaidViewer: source.OnOpenMermaidViewer is { } openMermaid ? WL(openMermaid) : null,
            OnRequestAttachmentImage: source.OnRequestAttachmentImage);
    }

    private ForgeComposerCallbacks<Command> WrapComposerCallbacks(
        in ForgeComposerCallbacks<Command> source,
        ForgeFloatingItem item,
        string sessionId)
    {
        Command W(Command command) => WrapFloatingCommand(command, item, sessionId);
        Command? WOpt(Command? command) => command is { } value ? W(value) : null;
        Func<int, Command> W1(Func<int, Command> factory) => WrapFloatingIndexCommand(factory, item, sessionId);
        Func<string, Command> WS(Func<string, Command> factory) => value => W(factory(value));

        return new ForgeComposerCallbacks<Command>(
            OnFocusChange: W(source.OnFocusChange),
            OnTextChanged: W(source.OnTextChanged),
            OnSend: W(source.OnSend),
            OnStop: W(source.OnStop),
            OnAttachClick: W(source.OnAttachClick),
            OnHistoryClick: W(source.OnHistoryClick),
            OnResourcesClick: W(source.OnResourcesClick),
            OnToggleSubAgents: W(source.OnToggleSubAgents),
            OnToggleModelPicker: W(source.OnToggleModelPicker),
            OnToggleModePicker: W(source.OnToggleModePicker),
            OnDismissPopup: W(source.OnDismissPopup),
            OnRemoveAttachment: W1(source.OnRemoveAttachment),
            OnSelectModel: W1(source.OnSelectModel),
            OnSelectEffort: W1(source.OnSelectEffort),
            OnSelectMode: W1(source.OnSelectMode),
            OnSelectSuggestion: W1(source.OnSelectSuggestion),
            OnToggleUsageSummary: WOpt(source.OnToggleUsageSummary),
            OnCompactContext: WOpt(source.OnCompactContext),
            OnRefreshModels: WOpt(source.OnRefreshModels),
            OnCopyModelId: source.OnCopyModelId is { } copyModelId ? W1(copyModelId) : null,
            OnSelectPromptHistory: source.OnSelectPromptHistory is { } selectHistory ? W1(selectHistory) : null,
            OnQueueSend: WOpt(source.OnQueueSend),
            OnSteerSend: WOpt(source.OnSteerSend),
            OnTogglePinModel: source.OnTogglePinModel is { } pinModel ? W1(pinModel) : null,
            OnToggleProviderGroup: source.OnToggleProviderGroup is { } toggleProvider ? WS(toggleProvider) : null,
            OnSaveHistoryAsInstruction: source.OnSaveHistoryAsInstruction is { } saveInstruction ? W1(saveInstruction) : null,
            OnLocateHistoryMessage: source.OnLocateHistoryMessage is { } locateHistory ? W1(locateHistory) : null,
            OnOpenAttachment: source.OnOpenAttachment is { } openAttachment ? W1(openAttachment) : null,
            OnWithdrawQueued: source.OnWithdrawQueued is { } withdrawQueued ? W1(withdrawQueued) : null,
            OnDismissAttachmentError: WOpt(source.OnDismissAttachmentError),
            OnStepSlot: WOpt(source.OnStepSlot),
            OnOpenQueuedAttachment: source.OnOpenQueuedAttachment is { } openQueuedAttachment ? W1(openQueuedAttachment) : null,
            OnEditorEscape: WOpt(source.OnEditorEscape),
            OnSuggestionMoveDown: WOpt(source.OnSuggestionMoveDown),
            OnSuggestionMoveUp: WOpt(source.OnSuggestionMoveUp),
            OnSuggestionAccept: WOpt(source.OnSuggestionAccept),
            OnSlotNext: WOpt(source.OnSlotNext),
            OnSlotPrev: WOpt(source.OnSlotPrev),
            OnListContinue: WOpt(source.OnListContinue),
            OnPaste: WOpt(source.OnPaste),
            OnFileDrop: WOpt(source.OnFileDrop),
            OnModelSearchChanged: WOpt(source.OnModelSearchChanged),
            OnHistorySearchChanged: WOpt(source.OnHistorySearchChanged),
            OnOpenContextMenu: WOpt(source.OnOpenContextMenu),
            OnDismissContextMenu: WOpt(source.OnDismissContextMenu),
            OnCut: WOpt(source.OnCut),
            OnCopy: WOpt(source.OnCopy));
    }

    private FloatingCommandContext GetFloatingCommandContext(ForgeFloatingItem item, string sessionId)
    {
        if (_floatingCommandContexts.TryGetValue(item, out var context) &&
            string.Equals(context.SessionId, sessionId, StringComparison.Ordinal))
        {
            return context;
        }

        context = new FloatingCommandContext(this, item, sessionId);
        _floatingCommandContexts[item] = context;
        return context;
    }

    private ForgeComposerControl<Command> GetFloatingComposerControl(
        ForgeFloatingItem item,
        string sessionId,
        in ForgeComposerCallbacks<Command> callbacks)
    {
        if (_floatingComposerControls.TryGetValue(item, out var control) &&
            _floatingComposerControlSessions.TryGetValue(item, out var existingSessionId) &&
            string.Equals(existingSessionId, sessionId, StringComparison.Ordinal))
        {
            return control;
        }

        control = new ForgeComposerControl<Command>
        {
            Document = _composerEditor,
            SendCommand = callbacks.OnSend,
            AcceptSuggestionCommand = callbacks.OnSuggestionAccept,
            MoveUpCommand = callbacks.OnSuggestionMoveUp,
            MoveDownCommand = callbacks.OnSuggestionMoveDown,
            ContinueListCommand = callbacks.OnListContinue,
            PasteCommand = callbacks.OnPaste,
            SelectAllCommand = WrapFloatingCommand(ComposerSelectAllCommand, item, sessionId),
        };
        _floatingComposerControls[item] = control;
        _floatingComposerControlSessions[item] = sessionId;
        return control;
    }

    private void RenderFloatingConversationTab(
        Ui<Command> ui,
        ForgePalette p,
        ForgeFloatingItem item,
        WorkbenchTab tab)
    {
        var sessionId = tab.SessionId;
        _floatingItemApps.TryGetValue(item, out var app);
        var previousApp = _activeFloatingUiApp;
        _activeFloatingUiApp = app;
        var savedCenterPaneHeight = _centerPaneHeight;
        var savedBottomDockHeight = _bottomDockHeight;
        try
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                var emptyContext = GetFloatingCommandContext(item, string.Empty);
                var emptyTranscriptCallbacks = emptyContext.TranscriptCallbacks ??= WrapTranscriptCallbacks(_transcriptCallbacks, item, string.Empty);
                var emptyComposerCallbacks = emptyContext.ComposerCallbacks ??= WrapComposerCallbacks(_composerCallbacks, item, string.Empty);
                var emptyComposerControl = GetFloatingComposerControl(item, string.Empty, in emptyComposerCallbacks);
                emptyComposerControl.Document = _composerEditor;
                RenderFloatingCenterArea(
                    ui,
                    p,
                    emptyTranscriptCallbacks,
                    emptyComposerCallbacks,
                    emptyComposerControl,
                    emptyContext.Wrap);
                return;
            }

            var swapped = EnterFloatingTranscriptSession(sessionId);
            try
            {
                if (!swapped && !string.Equals(_activeLiveSession?.Id, sessionId, StringComparison.Ordinal))
                {
                    using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
                    {
                        ui.Text(Loc.Instance["workbench.bottom.emptyTab"])
                            .FontSize(ForgeMetrics.FontSizeSm)
                            .TextColor(p.TextMuted);
                    }

                    return;
                }

                var commandContext = GetFloatingCommandContext(item, sessionId);
                var transcriptCallbacks = commandContext.TranscriptCallbacks ??= WrapTranscriptCallbacks(_transcriptCallbacks, item, sessionId);
                var composerCallbacks = commandContext.ComposerCallbacks ??= WrapComposerCallbacks(_composerCallbacks, item, sessionId);
                var composerControl = GetFloatingComposerControl(item, sessionId, in composerCallbacks);
                composerControl.Document = _composerEditor;
                RenderFloatingCenterArea(
                    ui,
                    p,
                    transcriptCallbacks,
                    composerCallbacks,
                    composerControl,
                    commandContext.Wrap);
            }
            finally
            {
                if (swapped)
                {
                    ExitFloatingTranscriptSession();
                }
            }
        }
        finally
        {
            _centerPaneHeight = savedCenterPaneHeight;
            _bottomDockHeight = savedBottomDockHeight;
            _activeFloatingUiApp = previousApp;
        }
    }

    private void RenderFloatingCenterArea(
        Ui<Command> ui,
        ForgePalette p,
        in ForgeTranscriptCallbacks<Command> transcriptCallbacks,
        in ForgeComposerCallbacks<Command> composerCallbacks,
        ForgeComposerControl<Command> composerControl,
        Func<Command, Command> wrapper)
    {
        using (ui.Column(id: "workbench_center_pane").Grow().MinWidth(0f).MinHeight(0f).Gap(0f))
        {
            var measuredHeight = BoundsOf("workbench_center_pane").Height;
            if (measuredHeight > 0 && MathF.Abs(measuredHeight - _centerPaneHeight) >= 0.5f)
            {
                _centerPaneHeight = measuredHeight;
            }

            NormalizeBottomGroupState();
            if (!IsBottomGroupVisibleForLayout())
            {
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
                {
                    RenderConversationSurface(
                        ui,
                        p,
                        includeComposer: true,
                        transcriptCallbacks,
                        composerCallbacks,
                        composerControl,
                        wrapper);
                }

                return;
            }

            using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
            {
                RenderConversationSurface(
                    ui,
                    p,
                    includeComposer: true,
                    transcriptCallbacks,
                    composerCallbacks,
                    composerControl,
                    wrapper);
            }

            var maxHeight = Math.Max(BottomMinHeight, _centerPaneHeight - BottomMinHeight - BottomSplitterHeight);
            var clampedHeight = Math.Clamp(_bottomDockHeight, BottomMinHeight, maxHeight);
            var bottomMinimized = IsBottomGroupMinimizedNow();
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
                    RenderBottomGroupPanel(ui, p, wrapper);
                }

                if (!bottomMinimized)
                {
                    ui.ForgeHorizontalSplitterOverlay(
                        _splitterBottomDrag,
                        WrapCommand(wrapper, DragBottomSplitterCommand),
                        SplitterBottomId,
                        Align.Start,
                        0f,
                        Loc.Instance["workbench.splitter.bottom"]);
                }
            }
        }
    }

    private void RenderConversationSurface(
        Ui<Command> ui,
        ForgePalette p,
        bool includeComposer,
        ForgeTranscriptCallbacks<Command>? transcriptCallbacksOverride = null,
        ForgeComposerCallbacks<Command>? composerCallbacksOverride = null,
        ForgeComposerControl<Command>? composerControlOverride = null,
        Func<Command, Command>? commandWrapper = null)
    {
        var transcriptCallbacks = transcriptCallbacksOverride ?? _transcriptCallbacks;
        var composerCallbacks = composerCallbacksOverride ?? _composerCallbacks;
        var composerControl = composerControlOverride ?? _composerControl;

        var loadOlderCommand = LoadOlderMessagesCommand;
        if (commandWrapper is not null)
        {
            loadOlderCommand = commandWrapper(loadOlderCommand);
        }

        ui.RenderForgeTranscript(
            TranscriptListId,
            _transcriptRows,
            _transcriptItems,
            in transcriptCallbacks,
            TranscriptWorkspaceRoot,
            contextMenuRowIndex: _contextMenuRowIndex,
            hasTextSelection: HasTextSelection,
            viewportWidth: BoundsOf(TranscriptListId).Width,
            hasOlderMessages: _liveHasOlderMessages,
            isLoadingOlder: _liveLoadingOlderMessages,
            olderLoadFailed: _liveOlderLoadFailed,
            onLoadOlder: loadOlderCommand,
            viewportHeight: BoundsOf(TranscriptListId).Height,
            drawerGripDrag: _transcriptDrawerDrag,
            isLoading: _liveSessionLoading);

        if (!_activeLiveSessionReadOnly)
        {
            RenderDockedQuestionPanel(ui, p, commandWrapper);
        }

        if (_pendingRevert is not null && _activeLiveSession?.Id == _pendingRevert.SessionId)
        {
            RenderPendingRevertBanner(ui, p, commandWrapper);
        }

        if (!includeComposer || _activeLiveSessionReadOnly)
        {
            return;
        }

        RenderAutomationBanner(ui, p, commandWrapper);

        var runningSubAgents = CountRunningSubAgents();
        var runningAutomation = LiveAutomationAgentCount();
        var subAgentLabels = GetComposerSubAgentLabels(runningSubAgents);
        var bottomDockOpen = IsBottomBodyOpenNow();
        var showSubAgentToggle = HasBottomSubAgentActivity();
        var safeEffortIdx = _activeEffortOptions.Length > 0 ? Math.Clamp(_selectedEffortIndex, 0, _activeEffortOptions.Length - 1) : 0;
        var safeModeIdx = _orchestrationOptions.Length > 0 ? Math.Clamp(_selectedModeIndex, 0, _orchestrationOptions.Length - 1) : 0;
        var composerPopupAnchor = _composerPopup switch
        {
            ForgeComposerPopupKind.ModelPicker => BoundsOf("composer_model_anchor"),
            ForgeComposerPopupKind.ModePicker => BoundsOf("composer_mode_anchor"),
            ForgeComposerPopupKind.PromptHistory => BoundsOf("composer_history_anchor"),
            ForgeComposerPopupKind.UsageSummary => BoundsOf("composer_usage_anchor"),
            _ => default,
        };
        composerControl.SuggestionsOpen = _composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand;
        var composerModel = new ForgeComposerModel(
            ShellId: ComposerShellId,
            EditorId: ComposerEditorId,
            Editor: _composerEditor,
            Placeholder: DefaultComposerPlaceholder,
            IsFocused: FocusIsIn(ComposerEditorId),
            IsRunning: _isRunning,
            CanStop: _isRunning || _composerCompacting || _composerLocalCommandRunning,
            ResourcesLabel: Loc.Instance["session.strip.resources"],
            SubAgentLabel: Loc.Instance["subagent.toggle"],
            SubAgentCountText: subAgentLabels.CountText,
            SubAgentAccessibleName: subAgentLabels.AccessibleName,
            RunningSubAgentCount: runningSubAgents,
            IsSubAgentsOpen: bottomDockOpen,
            ShowsSubAgentToggle: showSubAgentToggle,
            SelectedModelLabel: GetComposerSelectedModelLabel(),
            SelectedModelIndex: _selectedModelIndex,
            SelectedEffortLabel: _activeEffortOptions.Length > 0 ? _activeEffortOptions[safeEffortIdx].Label : string.Empty,
            SelectedEffortIndex: safeEffortIdx,
            SelectedModeLabel: _orchestrationOptions.Length > 0 ? _orchestrationOptions[safeModeIdx].Label : Loc.Instance["session.composer.orchestrationAuto"],
            SelectedModeIndex: safeModeIdx,
            ContextUsageLabel: _composerContextLabel,
            ContextUsageRatio: _contextUsageRatio,
            ActivePopup: _composerPopup,
            Attachments: _attachments,
            Models: _activeModelOptions,
            Efforts: _activeEffortOptions,
            Modes: _orchestrationOptions,
            Suggestions: _composerSuggestionModels,
            CacheTtlLabel: _composerCacheTtlLabel,
            SessionUsageLabel: _sessionUsageLabel,
            UsageDetailRows: _liveUsageDetailRows,
            ModelSearchEditor: _modelSearchEditor,
            PromptHistoryItems: _promptHistoryLabels,
            IsResourcesOpen: _isResourceInspectorOpen,
            HasMcpFailure: _resourceSnapshot?.HasMcpFailure ?? false,
            RunningAutomationCount: runningAutomation,
            HasStalePrompts: ComposerPromptsAreStale,
            HasSessionUsage: HasAnySessionUsage,
            HistorySearchEditor: _historySearchEditor,
            HistoryEntries: _sessionHistoryEntries,
            ModelRows: _composerModelRows,
            QueuedChips: _composerQueuedChipModels,
            QueuePaused: _composerQueuePaused != 0,
            ResourcesTooltip: GetComposerResourcesTooltip(runningAutomation),
            CacheTtlTooltip: _composerCacheTtlTooltip,
            HasQuota: IsComposerQuotaVisible() && _composerQuotaLabel.Length > 0,
            QuotaLabel: _composerQuotaLabel,
            IsQuotaWarning: IsComposerQuotaWarning(),
            IsQuotaRejected: IsComposerQuotaRejected(),
            QuotaTooltip: _composerQuotaTooltip,
            ContextLevel: _composerContextLevel,
            ContextTooltip: _composerContextTooltip,
            UsageTooltip: _composerUsageTooltip,
            IsUsageSummaryEmpty: !ComposerHasUsageSummary,
            SelectedSuggestionIndex: _selectedSuggestionIndex,
            SlotHintText: ComposerSlotHintText,
            HasSlotSession: HasComposerSlotSession,
            PickedMentionHint: ComposerPickedMentionHint,
            HasPickedMentions: _composerPickedMentions.Count > 0,
            AttachmentsBlocked: _blockedAttachmentKinds != ModelInputs.None,
            AttachmentsBlockedHint: ComposerBlockedHint() ?? string.Empty,
            AttachmentError: _attachmentError,
            AcceptsImages: _acceptsComposerImages,
            ImageGateHint: ComposerImageGateHint() ?? string.Empty,
            HasModel: ComposerHasModel(),
            ModelStatus: _composerModelStatus,
            PopupAnchor: composerPopupAnchor,
            EditorControl: composerControl,
            SlotSegments: _composerSlotSegments,
            IsContextMenuOpen: _composerContextMenuOpen,
            CanPaste: _composerContextCanPaste);

        ui.RenderForgeComposer(in composerModel, in composerCallbacks);
    }
}
