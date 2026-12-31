using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;

using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const float DockAutoHideWidth = 32f;
    private const float DockStripThickness = 26f;
    private const float DockIndicatorWidth = 3f;
    private const float DockIndicatorInset = 1f;
    private const float DockLabelInset = 10f;
    private const float DockLabelFontSize = 12f;
    private const float DockLabelMaxWidth = 180f;

    private readonly Dictionary<(string Text, float Size, int Version), float> _dockStripLabelWidths = [];
    private int _dockStripLabelVersion = -1;
    private ShapedGlyph[] _dockStripGlyphs = new ShapedGlyph[32];

    /// <summary>
    /// Width of a rotated dock-strip label at the current UI font, capped at 180 px like the workbench strip label box.
    /// CushtyUI rotation is paint-only, so the tab must reserve the measured text width as its height rather than let the
    /// 26 px strip squeeze the text into a narrow box.
    /// </summary>
    private float DockStripLabelWidth(string title)
    {
        var size = DockLabelFontSize * Context.TextScale;
        var version = ForgeFonts.Version;
        if (_dockStripLabelVersion != version)
        {
            _dockStripLabelWidths.Clear();
            _dockStripLabelVersion = version;
        }

        var key = (title, size, version);
        if (_dockStripLabelWidths.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var width = title.Length * size;
        if (Context.Shaper is { } shaper && title.Length > 0)
        {
            var glyphs = _dockStripGlyphs;
            var count = shaper.Shape(title.AsSpan(), ForgeFonts.UiBold, size, ref glyphs);
            _dockStripGlyphs = glyphs;
            var sum = 0f;
            var limit = Math.Min(count, glyphs.Length);
            for (var i = 0; i < limit; i++)
            {
                sum += glyphs[i].Advance;
            }

            if (sum > 0f)
            {
                width = sum;
            }
        }

        width = MathF.Min(MathF.Ceiling(width), DockLabelMaxWidth);
        _dockStripLabelWidths[key] = width;
        return width;
    }

    private sealed class RightDrawerControlState : ControlState
    {
        protected override void OnPressOutside() => Send();
    }

    private readonly RightDrawerControlState _rightDrawerControl = new();
    private readonly PointerDrag _splitterRightDrawerDrag = new();

    private string _rightStripLanguageTag = string.Empty;
    private string _rightFilesStripLabel = "Files | Artifacts";
    private string _rightToolsStripLabel = "TODO | Review | Specs";

    private void EnsureRightStripLabels()
    {
        var tag = Loc.Instance.Language.Tag;
        if (string.Equals(_rightStripLanguageTag, tag, StringComparison.Ordinal))
        {
            return;
        }

        _rightStripLanguageTag = tag;
        _rightFilesStripLabel = Loc.Instance["files.name"] + " | " + Loc.Instance["artifacts.title"];
        _rightToolsStripLabel =
            Loc.Instance["workbench.todo"] + " | " + Loc.Instance["agents.groupReview"] + " | " + Loc.Instance["spec.tree.name"];
    }

    [Command]
    private void ToggleRightDrawer(int panelIndex)
    {
        if (panelIndex < 0 || panelIndex > 2)
        {
            return;
        }

        if ((panelIndex == 0 && !AnyDockedRightTopPage)
            || (panelIndex == 1 && !AnyDockedRightBottomPage)
            || (panelIndex == 2 && !(HasPreviewTabs && !_previewFloatingWithFiles)))
        {
            return;
        }

        if (_rightDrawerPanel == panelIndex)
        {
            _rightDrawerPanel = -1;
            return;
        }

        _rightDrawerPanel = panelIndex;
        if (panelIndex == 0)
        {
            _rightTopMinimized = false;
        }
        else if (panelIndex == 1)
        {
            _rightBottomMinimized = false;
        }

        Focus("right_drawer");
    }

    [Command]
    private void DismissRightDrawer()
    {
        if (FocusIsIn("right_strip_tab_0") || FocusIsIn("right_strip_tab_1") || FocusIsIn("right_strip_tab_2"))
        {
            return;
        }

        _rightDrawerPanel = -1;
    }

    [Command]
    private void DismissRightDrawerIfOpen()
    {
        if (_rightPinned || _rightDrawerPanel < 0)
        {
            return;
        }

        _rightDrawerPanel = -1;
    }

    [Command]
    private void DragRightDrawerSplitter()
    {
        if (_splitterRightDrawerDrag.Phase == DragPhase.Down)
        {
            _dragStartInspectorWidth = _inspectorWidth;
            if (_rightDrawerPanel is 0 or 2)
            {
                var fallbackWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
                _dragStartPreviewWidth = DrawerPreviewWidth(fallbackWidth, _rightDrawerPanel);
            }

            return;
        }

        if (_splitterRightDrawerDrag.Phase != DragPhase.Move)
        {
            return;
        }

        const float collapseOvershoot = 0.5f;
        var deltaX = _splitterRightDrawerDrag.WindowPoint.X - _splitterRightDrawerDrag.StartWindowPoint.X;
        var deltaWidth = RightRegionOnLeftEdge() ? deltaX : -deltaX;
        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var preview = _rightDrawerPanel is 0 or 2 ? _dragStartPreviewWidth : 0f;
        if (preview > 0f)
        {
            var desiredPreview = preview + deltaWidth;
            if (desiredPreview < PreviewMinWidth - (collapseOvershoot * PreviewMinWidth))
            {
                _rightDrawerPanel = -1;
                return;
            }

            var available = RightDrawerAnchor(windowWidth).Available;
            var max = DrawerMaxPreviewWidth(available, _rightDrawerPanel);
            _previewWidth = Math.Clamp(desiredPreview, PreviewMinWidth, max);
            return;
        }

        var desiredInspector = _dragStartInspectorWidth + deltaWidth;
        if (desiredInspector < InspectorMinWidth - (collapseOvershoot * InspectorMinWidth))
        {
            _rightDrawerPanel = -1;
            return;
        }

        _inspectorWidth = Math.Clamp(desiredInspector, InspectorMinWidth, SidePanelMaxWidth);
    }

    private bool RightRegionOnLeftEdge()
    {
        var inspector = Array.IndexOf(_regionOrder, WorkbenchRegion.Inspector);
        var main = Array.IndexOf(_regionOrder, WorkbenchRegion.Main);
        return inspector >= 0 && main >= 0 && inspector < main;
    }

    private bool LeftRegionOnRightEdge()
    {
        var sidebar = Array.IndexOf(_regionOrder, WorkbenchRegion.Sidebar);
        var main = Array.IndexOf(_regionOrder, WorkbenchRegion.Main);
        return sidebar >= 0 && main >= 0 && sidebar > main;
    }

    private void RenderRightAutoHideStrip(Ui<Command> ui, ForgePalette p)
    {
        EnsureRightStripLabels();
        var leftEdge = RightRegionOnLeftEdge();
        var separatorAtStart = !leftEdge;
        using (ui.Row(id: "right_autohide_strip")
            .Width(DockAutoHideWidth)
            .FillHeight()
            .KeepSize()
            .Fill(p.PanelTitleBar))
        {
            if (separatorAtStart)
            {
                ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
            }

            using (ui.Column()
                .Width(DockAutoHideWidth - 1f)
                .FillHeight()
                .KeepSize()
                .Pad(new Edges(0f, 4f, 0f, 4f))
                .Gap(2f)
                .ScrollY()
                .Scrollbars(0f, false))
            {
                if (HasPreviewTabs && !_previewFloatingWithFiles)
                {
                    RenderRightStripTab(ui, p, Loc.Instance["workbench.preview"], 2, leftEdge);
                }

                if (AnyDockedRightTopPage)
                {
                    RenderRightStripTab(ui, p, _rightFilesStripLabel, 0, leftEdge);
                }

                if (AnyDockedRightBottomPage)
                {
                    RenderRightStripTab(ui, p, _rightToolsStripLabel, 1, leftEdge);
                }
            }

            if (!separatorAtStart)
            {
                ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
            }
        }
    }

    private void RenderRightStripTab(
        Ui<Command> ui,
        ForgePalette p,
        string title,
        int panelIndex,
        bool leftEdge)
    {
        var active = _rightDrawerPanel == panelIndex;
        var labelWidth = DockStripLabelWidth(title);
        var height = labelWidth + (2f * DockLabelInset);
        using (ui.Row(id: 1000 + panelIndex)
            .Width(DockAutoHideWidth - 1f)
            .Height(height)
            .KeepSize()
            .ItemsCenter())
        {
            if (leftEdge)
            {
                ui.Box(id: 1100 + panelIndex)
                    .Width(DockIndicatorWidth)
                    .Height(MathF.Max(1f, labelWidth))
                    .Radius(1.5f)
                    .Fill(active ? p.BrandAction : p.DockIndicatorIdle)
                    .Margin(new Edges(DockIndicatorInset, 0f, DockIndicatorInset, 0f))
                    .KeepSize();
            }

            using (ui.Row(id: panelIndex switch { 0 => "right_strip_tab_0", 1 => "right_strip_tab_1", _ => "right_strip_tab_2" }, role: Role.Button, label: title)
                .Width(DockStripThickness)
                .Height(height)
                .KeepSize()
                .Radius(4f)
                .Fill(ColorF.Transparent)
                .HoverFill(p.IconButtonHover)
                .PressedFill(p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .ItemsCenter()
                .Justify(Justify.Center)
                .OnClick(ToggleRightDrawerCommand(panelIndex))
                .Tooltip(title))
            {
                ui.Text(title, id: 1300 + panelIndex)
                    .Width(labelWidth)
                    .FontSize(DockLabelFontSize)
                    .UiBold()
                    .TextColor(p.TextSecondary)
                    .Ellipsis()
                    .Pin(Align.Center, Align.Center)
                    .Rotate(90f);
            }

            if (!leftEdge)
            {
                ui.Box(id: 1200 + panelIndex)
                    .Width(DockIndicatorWidth)
                    .Height(MathF.Max(1f, labelWidth))
                    .Radius(1.5f)
                    .Fill(active ? p.BrandAction : p.DockIndicatorIdle)
                    .Margin(new Edges(DockIndicatorInset, 0f, DockIndicatorInset, 0f))
                    .KeepSize();
            }
        }
    }

    private (bool LeftEdge, float Anchor, float Available) RightDrawerAnchor(float windowWidth)
    {
        var slot = RegionSlotBounds(WorkbenchRegion.Inspector, windowWidth);
        if (RightRegionOnLeftEdge())
        {
            var anchor = slot.X + slot.Width;
            return (true, anchor, MathF.Max(0f, windowWidth - anchor));
        }

        return (false, slot.X, MathF.Max(0f, slot.X));
    }

    private float DrawerMaxPreviewWidth(float available, int panel) =>
        MathF.Max(PreviewMinWidth, panel == 2 ? available : available - _inspectorWidth - 1f);

    private float DrawerPreviewWidth(float windowWidth, int panel)
    {
        if (!HasPreviewTabs || _previewFloatingWithFiles)
        {
            return 0f;
        }

        var max = DrawerMaxPreviewWidth(RightDrawerAnchor(windowWidth).Available, panel);
        return Math.Clamp(_previewWidth, PreviewMinWidth, max);
    }

    private void RenderRightDrawerOverlay(Ui<Command> ui, ForgePalette p)
    {
        if (_rightPinned || _rightDrawerPanel < 0 || !_showRightInspector)
        {
            return;
        }

        if ((_rightDrawerPanel == 0 && !AnyDockedRightTopPage)
            || (_rightDrawerPanel == 1 && !AnyDockedRightBottomPage)
            || (_rightDrawerPanel == 2 && !(HasPreviewTabs && !_previewFloatingWithFiles)))
        {
            return;
        }

        var titleBarHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440f;
        var windowHeight = Window.Bounds.Height > 0 ? Window.Bounds.Height : 900f;
        var height = MathF.Max(0f, windowHeight - titleBarHeight);
        if (height <= 0f)
        {
            return;
        }

        var (leftEdge, anchor, available) = RightDrawerAnchor(windowWidth);
        var drawerPreviewWidth = DrawerPreviewWidth(windowWidth, _rightDrawerPanel);
        var previewWidth = _rightDrawerPanel == 0 ? drawerPreviewWidth : 0f;
        var drawerWidth = _rightDrawerPanel == 2 && HasPreviewTabs
            ? drawerPreviewWidth
            : _inspectorWidth + (previewWidth > 0f ? previewWidth + 1f : 0f);
        drawerWidth = MathF.Min(drawerWidth, available);
        if (drawerWidth <= 0f)
        {
            return;
        }

        var x = leftEdge ? anchor : MathF.Max(0f, anchor - drawerWidth);
        var covering = _previewCoveringMain
            && ((_rightDrawerPanel == 2 && HasPreviewTabs) || (_rightDrawerPanel == 0 && previewWidth > 0f));
        if (covering)
        {
            var (mainX, mainWidth) = MainRegionBounds(windowWidth);
            var coverLeft = MathF.Min(x, mainX);
            var coverRight = MathF.Max(x + drawerWidth, mainX + mainWidth);
            x = coverLeft;
            drawerWidth = MathF.Max(0f, coverRight - coverLeft);
            if (previewWidth > 0f)
            {
                previewWidth = _rightDrawerPanel == 2
                    ? drawerWidth
                    : MathF.Max(PreviewMinWidth, drawerWidth - _inspectorWidth - 1f);
            }
        }

        var drawer = ui.Row(id: "right_drawer", role: Role.Navigation, label: _rightDrawerPanel switch
        {
            0 => _rightFilesStripLabel,
            1 => _rightToolsStripLabel,
            _ => Loc.Instance["workbench.preview"],
        })
            .Pin(Align.Start, Align.Start, x, titleBarHeight)
            .Width(drawerWidth)
            .Height(height)
            .KeepSize()
            .Fill(p.WindowBg)
            .PressedFill(ColorF.Transparent)
            .TabIndex(-1)
            .FocusRing(false)
            .Control(_rightDrawerControl, DismissRightDrawerCommand);

        using (drawer)
        {
            if (_rightDrawerPanel == 2)
            {
                RenderPreviewColumn(ui, p, drawerWidth, null, inDrawer: true);
            }
            else if (_rightDrawerPanel == 0)
            {
                var filesWidth = MathF.Max(0f, drawerWidth - (previewWidth > 0f ? previewWidth + 1f : 0f));
                if (previewWidth > 0f && IsPreviewLeftOfFiles())
                {
                    using (ui.Row().Grow().MinWidth(0f).MinHeight(0f))
                    {
                        RenderPreviewColumn(ui, p, previewWidth, null, inDrawer: true);
                        ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                        using (ui.Column().Width(filesWidth).FillHeight().KeepSize().MinWidth(0f).Fill(p.CardBg))
                        {
                            RenderParityRightTopPane(ui, p, dragRegionKey: 0, inDrawer: true);
                        }

                        if (!covering)
                        {
                            ui.ForgeVerticalSplitterOverlay(
                                _splitterPreviewDrag,
                                DragPreviewSplitterCommand,
                                "workbench_splitter_preview",
                                Align.Start,
                                previewWidth,
                                Loc.Instance["workbench.preview"]);
                        }
                    }
                }
                else if (previewWidth > 0f)
                {
                    using (ui.Row().Grow().MinWidth(0f).MinHeight(0f))
                    {
                        using (ui.Column().Width(filesWidth).FillHeight().KeepSize().MinWidth(0f).Fill(p.CardBg))
                        {
                            RenderParityRightTopPane(ui, p, dragRegionKey: 0, inDrawer: true);
                        }

                        ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                        RenderPreviewColumn(ui, p, previewWidth, null, inDrawer: true);
                        if (!covering)
                        {
                            ui.ForgeVerticalSplitterOverlay(
                                _splitterPreviewDrag,
                                DragPreviewSplitterCommand,
                                "workbench_splitter_preview",
                                Align.End,
                                previewWidth,
                                Loc.Instance["workbench.preview"]);
                        }
                    }
                }
                else
                {
                    using (ui.Column().Grow().FillHeight().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
                    {
                        RenderParityRightTopPane(ui, p, dragRegionKey: 0, inDrawer: true);
                    }
                }
            }
            else
            {
                using (ui.Column().Grow().FillHeight().MinWidth(0f).MinHeight(0f).Fill(p.CardBg))
                {
                    RenderParityRightBottomPane(ui, p, dragRegionKey: 0, inDrawer: true);
                }
            }

            if (!covering)
            {
                RenderRightDrawerSplitter(ui, p, leftEdge);
            }
        }
    }

    private void RenderRightDrawerSplitter(Ui<Command> ui, ForgePalette p, bool leftEdge)
    {
        using (ui.Row(id: "workbench_splitter_right_drawer", role: Role.Separator, label: Loc.Instance["workbench.splitter.right"])
            .Pin(leftEdge ? Align.End : Align.Start, Align.Start, 0f, 0f)
            .Width(6f)
            .FillHeight()
            .Justify(leftEdge ? Justify.End : Justify.Start)
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeHorizontal)
            .OnDrag(_splitterRightDrawerDrag, DragRightDrawerSplitterCommand))
        {
            ui.Box()
                .Width(1f)
                .FillHeight()
                .Fill(_splitterRightDrawerDrag.Held ? p.BrandAction : p.Border)
                .HoverFill(p.BrandAction)
                .PressedFill(p.BrandAction)
                .SharesHover();
        }
    }

    private void RenderParityRightSidebar(Ui<Command> ui, ForgePalette p, long dragRegionKey)
    {
        if (!_rightPinned)
        {
            RenderRightAutoHideStrip(ui, p);
            return;
        }

        var previewWidth = EffectivePreviewWidth();
        if (previewWidth <= 0f)
        {
            RenderRightFilesColumn(ui, p, dragRegionKey);
            return;
        }

        var previewDragKey = RegionDragKeyBase + (long)WorkbenchRegion.Inspector;
        var hasFilesColumn = AnyDockedRightTopPage || AnyDockedRightBottomPage;
        if (_previewMinimized && hasFilesColumn)
        {
            using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.SidebarBg).Gap(0f))
            {
                RenderPreviewMinimizedStrip(ui, p, previewDragKey);
                ui.Box().FillWidth().Height(1f).KeepSize().Fill(p.Border);
                using (ui.Row().Grow().MinWidth(0f).MinHeight(0f))
                {
                    RenderRightFilesColumn(ui, p, dragRegionKey);
                }
            }

            return;
        }

        if (!hasFilesColumn)
        {
            RenderPreviewColumn(ui, p, previewWidth, previewDragKey);
            return;
        }

        var previewLeft = IsPreviewLeftOfFiles();
        using (ui.Row().Grow().MinWidth(0f).MinHeight(0f).Fill(p.SidebarBg).Gap(0f))
        {
            if (previewLeft)
            {
                RenderPreviewColumn(ui, p, previewWidth, previewDragKey);
                ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
                {
                    RenderRightFilesColumn(ui, p, dragRegionKey);
                }
            }
            else
            {
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f))
                {
                    RenderRightFilesColumn(ui, p, dragRegionKey);
                }

                ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
                RenderPreviewColumn(ui, p, previewWidth, previewDragKey);
            }

            var anchor = previewLeft ? Align.Start : Align.End;
            ui.ForgeVerticalSplitterOverlay(
                _splitterPreviewDrag,
                DragPreviewSplitterCommand,
                "workbench_splitter_preview",
                anchor,
                previewWidth,
                Loc.Instance["workbench.preview"]);
        }
    }

    private void RenderRightFilesColumn(Ui<Command> ui, ForgePalette p, long? dragRegionKey)
    {
        var topFloated = !AnyDockedRightTopPage;
        var bottomFloated = !AnyDockedRightBottomPage;

        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.SidebarBg).Gap(0f))
        {
            if (!topFloated)
            {
                var topCol = ui.Column().FillWidth().MinHeight(0f).Fill(p.CardBg);
                if (_rightTopMinimized)
                {
                    topCol.Height(ForgeChromeTabs.StripHeight);
                }
                else if (bottomFloated || _rightBottomMinimized)
                {
                    topCol.Grow();
                }
                else
                {
                    topCol.Height(_rightTopPaneHeight);
                }

                using (topCol)
                {
                    RenderParityRightTopPane(ui, p, dragRegionKey);
                }
            }

            if (!topFloated && !bottomFloated)
            {
                ui.ForgeHorizontalSplitterGap();
            }

            if (!bottomFloated)
            {
                var bottomCol = ui.Column().FillWidth().MinHeight(0f).Fill(p.CardBg);
                if (_rightBottomMinimized)
                {
                    bottomCol.Height(ForgeChromeTabs.StripHeight);
                }
                else
                {
                    bottomCol.Grow();
                }

                using (bottomCol)
                {
                    RenderParityRightBottomPane(ui, p, topFloated ? dragRegionKey : null);
                }
            }

            var topExpanded = !topFloated && !_rightTopMinimized;
            var bottomExpanded = !bottomFloated && !_rightBottomMinimized;
            if (!topExpanded && !bottomExpanded)
            {
                ui.Spacer();
            }

            if (!topFloated && !bottomFloated && !_rightTopMinimized && !_rightBottomMinimized)
            {
                ui.ForgeHorizontalSplitterOverlay(
                    _splitterRightSplitDrag,
                    DragRightSplitSplitterCommand,
                    SplitterRightSplitId,
                    Align.Start,
                    _rightTopPaneHeight,
                    "调整右侧面板上下分割线");
            }
        }
    }
}
