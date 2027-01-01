using CushtyUI;
using CushtyUI.Platform;
using Forge.App.Models;

using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private bool AnyDockedRightTopPage
    {
        get
        {
            for (var i = 0; i < _floatedRightTopPages.Length; i++)
            {
                if (!_floatedRightTopPages[i])
                {
                    return true;
                }
            }

            return false;
        }
    }

    private bool AnyDockedRightBottomPage
    {
        get
        {
            for (var i = 0; i < _floatedRightBottomPages.Length; i++)
            {
                if (!_floatedRightBottomPages[i])
                {
                    return true;
                }
            }

            return false;
        }
    }

    private bool IsRightTopPageFloating(int page) =>
        page >= 0 && page < _floatedRightTopPages.Length && _floatedRightTopPages[page];

    private bool IsRightBottomPageFloating(int page) =>
        page >= 0 && page < _floatedRightBottomPages.Length && _floatedRightBottomPages[page];

    private void NormalizeRightTopActiveTab()
    {
        if (!IsRightTopPageFloating(_rightTopTabIndex))
        {
            return;
        }

        _rightTopTabIndex = -1;
        for (var i = 0; i < _rightTopTabOrder.Count; i++)
        {
            var page = _rightTopTabOrder[i];
            if (!_floatedRightTopPages[page])
            {
                _rightTopTabIndex = page;
                break;
            }
        }
    }

    private void NormalizeRightBottomActiveTab()
    {
        if (!IsRightBottomPageFloating(_rightBottomTabIndex))
        {
            return;
        }

        _rightBottomTabIndex = -1;
        for (var i = 0; i < _rightBottomTabOrder.Count; i++)
        {
            var page = _rightBottomTabOrder[i];
            if (!_floatedRightBottomPages[page])
            {
                _rightBottomTabIndex = page;
                break;
            }
        }
    }

    [Command]
    private void FloatRightTopActivePage()
    {
        NormalizeRightTopActiveTab();
        if (_rightTopTabIndex < 0 || IsRightTopPageFloating(_rightTopTabIndex))
        {
            return;
        }

        FloatRightTopPage(_rightTopTabIndex);
    }

    [Command]
    private void FloatRightBottomActivePage()
    {
        NormalizeRightBottomActiveTab();
        if (_rightBottomTabIndex < 0 || IsRightBottomPageFloating(_rightBottomTabIndex))
        {
            return;
        }

        FloatRightBottomPage(_rightBottomTabIndex);
    }

    private void FloatRightTopPage(int page)
    {
        if (page < 0 || page >= _floatedRightTopPages.Length || _floatedRightTopPages[page])
        {
            return;
        }

        if (_rightTopContextTabPage == page)
        {
            _rightTopContextTabPage = -1;
        }

        var ridesPreview = !_previewFloatingWithFiles;
        _floatedRightTopPages[page] = true;
        if (ridesPreview)
        {
            _previewFloatingWithFiles = true;
        }

        NormalizeRightTopActiveTab();
        var item = new ForgeFloatingItem(ForgeFloatingItemKind.RightTopPage, page, string.Empty, ridesPreview);
        var width = ridesPreview ? 757f : 900f;
        var height = ridesPreview ? 420f : 640f;
        if (!OpenFloatingItemWindow(item, width, height))
        {
            Invalidate();
            return;
        }

        _rightTopMinimized = false;
        _statusMessage = "已将面板浮动到独立窗口";
        Invalidate();
    }

    private void FloatRightBottomPage(int page)
    {
        if (page < 0 || page >= _floatedRightBottomPages.Length || _floatedRightBottomPages[page])
        {
            return;
        }

        if (_rightBottomContextTabPage == page)
        {
            _rightBottomContextTabPage = -1;
        }

        _floatedRightBottomPages[page] = true;
        NormalizeRightBottomActiveTab();
        var item = new ForgeFloatingItem(ForgeFloatingItemKind.RightBottomPage, page);
        if (!OpenFloatingItemWindow(item, 900f, 640f))
        {
            Invalidate();
            return;
        }

        _rightBottomMinimized = false;
        _statusMessage = "已将面板浮动到独立窗口";
        Invalidate();
    }

    [Command]
    private void FloatActivePreviewTab()
    {
        if (ActivePreviewTab is not { } active)
        {
            return;
        }

        var index = _previewTabs.IndexOf(active);
        if (index >= 0)
        {
            FloatPreviewTabAt(index);
        }
    }

    private void FloatPreviewTabAt(int index)
    {
        if (index < 0 || index >= _previewTabs.Count)
        {
            return;
        }

        var tab = _previewTabs[index];
        if (tab.IsFloating)
        {
            RaiseFloatingPreviewWindow(tab);
            return;
        }

        if (_previewContextTabIndex == index)
        {
            _previewContextTabIndex = -1;
        }

        tab.IsFloating = true;
        EnsurePreviewTabLoaded(tab);
        var item = new ForgeFloatingItem(ForgeFloatingItemKind.PreviewTab, -1, tab.Id);
        NormalizeActivePreviewTab();
        if (!OpenFloatingItemWindow(item, 900f, 640f))
        {
            Invalidate();
            return;
        }

        _statusMessage = Loc.Instance.Format("workbench.bottom.tabFloated", tab.Title);
        Invalidate();
    }

    private bool OpenFloatingItemWindow(ForgeFloatingItem item, float width, float height)
    {
        if (_floatingItemWindows.TryGetValue(item, out var open))
        {
            open.Raise();
            return true;
        }

        var app = new ForgeFloatingPanelWindowApp(this, item);
        try
        {
            var win = OpenWindow(app, new WindowOptions
            {
                Title = ((IForgeFloatingPanelHost)this).GetFloatingItemTitle(item),
                Width = (int)MathF.Round(width),
                Height = (int)MathF.Round(height),
                MinWidth = 240,
                MinHeight = 160,
                Frame = WindowFrame.Custom,
                MinimizeButton = false,
                MaximizeButton = true,
            });
            _floatingItemApps[item] = app;
            _floatingItemWindows[item] = win;
            ((IForgeFloatingPanelHost)this).OnFloatingItemActivated(item, true);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("workbench", $"could not open a floating window for '{item.Kind}': {ex.Message}", ex);
            app.Dispose();
            DockFloatingItem(item, closeWindow: false);
            _statusMessage = "已标记面板浮动状态（无头回退）";
            return false;
        }
    }

    public override void OnWindowChanged(CushtyUI.UiContext ui, WindowChanges changes)
    {
        base.OnWindowChanged(ui, changes);
        Forge.App.Backend.ForgeNotificationWindowTracker.Update(Window);
        if ((changes & WindowChanges.Active) != 0 && Window.IsActive)
        {
            _activeFloatingUiApp = null;
            if (!IsFloatingPreviewOverrideActive())
            {
                _commandPreviewTabOverride = null;
            }
        }
    }

    private bool IsFloatingPreviewOverrideActive()
    {
        if (_commandPreviewTabOverride is not { } tab)
        {
            return false;
        }

        var item = new ForgeFloatingItem(ForgeFloatingItemKind.PreviewTab, -1, tab.Id);
        return _floatingItemWindows.TryGetValue(item, out var window) && window.IsActive;
    }

    private void RaiseFloatingPreviewWindow(PreviewTabState tab)
    {
        var item = new ForgeFloatingItem(ForgeFloatingItemKind.PreviewTab, -1, tab.Id);
        if (_floatingItemWindows.TryGetValue(item, out var window))
        {
            window.Raise();
        }
    }

    private void CloseFloatingPreviewTabWindow(PreviewTabState tab)
    {
        var item = new ForgeFloatingItem(ForgeFloatingItemKind.PreviewTab, -1, tab.Id);
        if (_floatingItemWindows.Remove(item, out var window))
        {
            try
            {
                window.Close();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("workbench", $"closing a floating preview window failed: {ex.Message}", ex);
            }
        }

        if (_floatingItemApps.Remove(item, out var app))
        {
            if (ReferenceEquals(_activeFloatingUiApp, app))
            {
                _activeFloatingUiApp = null;
            }

            app.Dispose();
        }

        RemoveFloatingItemCaches(item);
        tab.IsFloating = false;
    }

    private void DockFloatingItem(ForgeFloatingItem item, bool closeWindow)
    {
        var wasOpen = _floatingItemWindows.Remove(item, out var window);
        if (_floatingItemApps.Remove(item, out var app))
        {
            if (ReferenceEquals(_activeFloatingUiApp, app))
            {
                _activeFloatingUiApp = null;
            }

            app.Dispose();
        }

        if (closeWindow && wasOpen && window is not null)
        {
            try
            {
                window.Close();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("workbench", $"closing a floating window failed: {ex.Message}", ex);
            }
        }

        switch (item.Kind)
        {
            case ForgeFloatingItemKind.RightTopPage:
                if (item.Index >= 0 && item.Index < _floatedRightTopPages.Length)
                {
                    _floatedRightTopPages[item.Index] = false;
                    _rightTopTabIndex = item.Index;
                }

                if (item.RidesPreview)
                {
                    _previewFloatingWithFiles = false;
                }

                break;
            case ForgeFloatingItemKind.RightBottomPage:
                if (item.Index >= 0 && item.Index < _floatedRightBottomPages.Length)
                {
                    _floatedRightBottomPages[item.Index] = false;
                    _rightBottomTabIndex = item.Index;
                }

                break;
            case ForgeFloatingItemKind.PreviewTab:
                var idx = FindPreviewTabIndexById(item.TabId);
                if (ReferenceEquals(_commandPreviewTabOverride, idx >= 0 ? _previewTabs[idx] : null))
                {
                    _commandPreviewTabOverride = null;
                }

                if (idx >= 0)
                {
                    _previewTabs[idx].IsFloating = false;
                    SelectPreviewTabIndex(idx);
                }

                break;
            case ForgeFloatingItemKind.MainTab:
                DockFloatingMainTab(item.TabId);
                return;
        }

        if (item.Kind == ForgeFloatingItemKind.RightTopPage && item.RidesPreview)
        {
            _commandPreviewTabOverride = null;
        }

        RemoveFloatingItemCaches(item);
        _statusMessage = "面板已停靠回主窗口";
        Invalidate();
    }

    private void CloseAllFloatingItemWindows()
    {
        foreach (var win in _floatingItemWindows.Values)
        {
            try
            {
                win.Close();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("workbench", $"closing a floating window failed: {ex.Message}", ex);
            }
        }

        foreach (var app in _floatingItemApps.Values)
        {
            app.Dispose();
        }

        _floatingItemWindows.Clear();
        _floatingItemApps.Clear();
        ClearFloatingItemCaches();
        Array.Clear(_floatedRightTopPages);
        Array.Clear(_floatedRightBottomPages);
        _previewFloatingWithFiles = false;
        _previewMinimized = false;
        _commandPreviewTabOverride = null;
        ClearFloatingMainTabs();
        for (var i = 0; i < _previewTabs.Count; i++)
        {
            _previewTabs[i].IsFloating = false;
        }
    }

    bool IForgeFloatingPanelHost.IsDarkTheme => _isDark;

    string IForgeFloatingPanelHost.GetFloatingItemTitle(ForgeFloatingItem item)
    {
        switch (item.Kind)
        {
            case ForgeFloatingItemKind.RightTopPage:
                return item.Index == 0 ? Loc.Instance["files.name"] : Loc.Instance["artifacts.title"];
            case ForgeFloatingItemKind.RightBottomPage:
                return item.Index switch
                {
                    0 => Loc.Instance["workbench.todo"],
                    1 => Loc.Instance["agents.groupReview"],
                    _ => Loc.Instance["spec.tree.name"],
                };
            case ForgeFloatingItemKind.PreviewTab:
                var idx = FindPreviewTabIndexById(item.TabId);
                return idx >= 0 ? _previewTabs[idx].Title : Loc.Instance["workbench.preview"];
            case ForgeFloatingItemKind.MainTab:
                var mainIdx = FindMainTabIndexById(item.TabId);
                return mainIdx >= 0 ? _tabs[mainIdx].Title : "Forge";
            default:
                return "Forge";
        }
    }

    void IForgeFloatingPanelHost.RenderFloatingItemHeaderTools(Ui<Command> ui, ForgePalette p, ForgeFloatingItem item)
    {
        if (item.Kind == ForgeFloatingItemKind.RightTopPage)
        {
            ui.ForgeIconButton(
                ForgeIcons.ChangesDocument,
                Loc.Instance["shell.openChangesTooltip"],
                OpenSelectedOrFirstChangeCommand,
                size: ForgeIconButtonSize.Large,
                tooltip: Loc.Instance["shell.openChangesTooltip"]);
        }
    }

    void IForgeFloatingPanelHost.OnFloatingItemActivated(ForgeFloatingItem item, bool active)
    {
        var isPreviewPane = item.Kind == ForgeFloatingItemKind.PreviewTab
            || (item.Kind == ForgeFloatingItemKind.RightTopPage && item.RidesPreview);
        if (isPreviewPane)
        {
            _floatingItemApps.TryGetValue(item, out var app);
            if (active)
            {
                _activeFloatingUiApp = app;
            }
            else if (ReferenceEquals(_activeFloatingUiApp, app))
            {
                _activeFloatingUiApp = null;
            }
        }

        if (!active)
        {
            return;
        }

        if (item.Kind == ForgeFloatingItemKind.PreviewTab)
        {
            var idx = FindPreviewTabIndexById(item.TabId);
            _commandPreviewTabOverride = idx >= 0 ? _previewTabs[idx] : null;
            _previewPaneActive = _commandPreviewTabOverride is not null;
        }
        else if (item.Kind == ForgeFloatingItemKind.RightTopPage && item.RidesPreview)
        {
            _commandPreviewTabOverride = ActivePreviewTab;
            _previewPaneActive = _commandPreviewTabOverride is not null;
        }
        else
        {
            _commandPreviewTabOverride = null;
        }
    }

    void IForgeFloatingPanelHost.OnFloatingItemClosed(ForgeFloatingItem item)
    {
        if (_isDisposing || (!_floatingItemWindows.ContainsKey(item) && !_floatingItemApps.ContainsKey(item)))
        {
            return;
        }

        DockFloatingItem(item, closeWindow: false);
    }

    void IForgeFloatingPanelHost.RenderFloatingItemContent(
        Ui<Command> ui,
        ForgePalette p,
        ForgeFloatingItem item,
        float width,
        float height,
        IForgeFloatingWindowMetrics metrics)
    {
        var previousRenderUi = _floatingRenderUi;
        _floatingRenderUi = ui;
        try
        {
            switch (item.Kind)
            {
                case ForgeFloatingItemKind.RightTopPage:
                    RenderFloatingRightTopPage(ui, p, item, width, metrics);
                    break;
                case ForgeFloatingItemKind.RightBottomPage:
                    RenderFloatingRightBottomPage(ui, p, item.Index);
                    break;
                case ForgeFloatingItemKind.MainTab:
                    RenderFloatingMainTab(ui, p, item);
                    break;
                default:
                    RenderFloatingPreviewTab(ui, p, item, metrics);
                    break;
            }
        }
        finally
        {
            _floatingRenderUi = previousRenderUi;
        }
    }

    private void RenderFloatingRightTopPage(Ui<Command> ui, ForgePalette p, ForgeFloatingItem item, float width, IForgeFloatingWindowMetrics metrics)
    {
        if (!item.RidesPreview)
        {
            using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
            {
                RenderRightTopPageContent(ui, p, item.Index);
                RenderRightContextMenu(ui, item.Index);
            }

            return;
        }

        _floatingWindowWidth = width;
        var hasPreview = HasPreviewTabs;
        var previewWidth = hasPreview ? FloatingPreviewColumnWidthForCurrent() : 0f;
        using (ui.Row().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg).Gap(0f))
        {
            if (hasPreview)
            {
                RenderPreviewColumn(ui, p, previewWidth, dragRegionKey: null, floatingHost: true, windowMetrics: metrics);
                ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
                {
                    RenderRightTopPageContent(ui, p, item.Index);
                }

                ui.ForgeVerticalSplitterOverlay(
                    _splitterFloatingPreviewDrag,
                    DragFloatingPreviewSplitterCommand,
                    "floating_preview_splitter",
                    Align.Start,
                    previewWidth,
                    Loc.Instance["workbench.preview"]);
            }
            else
            {
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
                {
                    RenderRightTopPageContent(ui, p, item.Index);
                }
            }

            RenderRightContextMenu(ui, item.Index);
        }
    }

    private float FloatingPreviewColumnWidthForCurrent() =>
        MathF.Min(MathF.Max(PreviewMinWidth, _previewWidth), MathF.Max(PreviewMinWidth, _floatingWindowWidth - 201f));

    [Command]
    private void DragFloatingPreviewSplitter()
    {
        if (_splitterFloatingPreviewDrag.Phase == DragPhase.Down)
        {
            _dragStartFloatingPreviewWidth = FloatingPreviewColumnWidthForCurrent();
            return;
        }

        if (_splitterFloatingPreviewDrag.Phase != DragPhase.Move)
        {
            return;
        }

        var deltaX = _splitterFloatingPreviewDrag.WindowPoint.X - _splitterFloatingPreviewDrag.StartWindowPoint.X;
        var max = MathF.Max(PreviewMinWidth, _floatingWindowWidth - 201f);
        _previewWidth = Math.Clamp(_dragStartFloatingPreviewWidth + deltaX, PreviewMinWidth, max);
        InvalidateFloatingPanelWindows();
    }

    private void RenderRightTopPageContent(Ui<Command> ui, ForgePalette p, int page)
    {
        if (page == 0)
        {
            RenderFilesPanelContent(ui, p);
        }
        else
        {
            RenderArtifactsPanelContent(ui, p);
        }
    }

    private void RenderFloatingRightBottomPage(Ui<Command> ui, ForgePalette p, int page)
    {
        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            if (page == 0)
            {
                RenderTodoPanelContent(ui, p);
            }
            else if (page == 1)
            {
                RenderReviewPanelContent(ui, p);
            }
            else
            {
                RenderSpecsPanelContent(ui, p);
            }
        }
    }

    private void RenderFloatingPreviewTab(Ui<Command> ui, ForgePalette p, ForgeFloatingItem item, IForgeFloatingWindowMetrics metrics)
    {
        var idx = FindPreviewTabIndexById(item.TabId);
        if (idx < 0)
        {
            ui.Spacer();
            return;
        }

        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
        {
            RenderPreviewTabBody(ui, p, _previewTabs[idx], metrics);
        }
    }

    internal void InvalidateFloatingPanelWindows()
    {
        foreach (var app in _floatingItemApps.Values)
        {
            app.Invalidate();
        }
    }
}
