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

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private const float SidebarHeaderHeight = 28f;
    private const float SidebarRowHeight = 26f;
    private const float SidebarRowSurfaceHeight = 24f;
    private const float SidebarPanelMinHeight = 80f;
    private const float SidebarIndentStep = 16f;
    private const float SidebarCaptionFontSize = 11f;
    private const float SidebarStatusMargin = 4f;

    private static readonly ElementId SidebarProjectsListId = "sidebar_projects_tree";
    private static readonly ElementId SidebarGeneralListId = "sidebar_general_tree";
    private static readonly string[] SidebarStripTabIds = ["sidebar_strip_tab_0", "sidebar_strip_tab_1"];
    private static readonly string[] SidebarActionMenuIds = BuildSidebarActionMenuIds();

    private string? _sidebarContextRowKey;
    private string? _sidebarContextBusyReason;
    private string _sidebarProjectStatus = string.Empty;
    private string _sidebarGeneralStatus = string.Empty;
    private readonly HashSet<string> _sidebarOperatingDirectories = new(PathComparer);
    private readonly HashSet<string> _sidebarHandingOverSessionIds = new(StringComparer.Ordinal);

    private SidebarNode? FindSidebarNode(string key) =>
        _sidebarNodesByKey.TryGetValue(key, out var node) ? node : null;

    private static string SidebarRowElementId(string key) => "sidebar_row:" + key;

    private void RenderSidebarPanelHeader(Ui<Command> ui, ForgePalette p, bool projects, long? dragRegionKey, bool inDrawer)
    {
        var title = projects ? Loc.Instance["automations.settings.editor.project"] : Loc.Instance["project.generalSection"];
        var header = ui.Row()
            .FillWidth()
            .Height(SidebarHeaderHeight)
            .KeepSize()
            .Fill(p.PanelTitleBar)
            .BorderBottom(1f, p.Border)
            .Pad(new Edges(8f, 0f, 4f, 0f))
            .Gap(ForgeMetrics.IconButtonGapMedium)
            .ItemsCenter();
        if (dragRegionKey.HasValue && !inDrawer)
        {
            header.Draggable(dragRegionKey.Value).Cursor(PointerCursor.Grab);
        }

        using (header)
        {
            ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextSecondary).Ellipsis().Grow().MinWidth(0f);

            if (projects)
            {
                ui.ForgeIconButton(
                    ForgeIcons.Refresh,
                    Loc.Instance["project.refreshProjectsName"],
                    RefreshProjectsTreeCommand,
                    size: ForgeIconButtonSize.Medium,
                    tooltip: Loc.Instance["project.refreshProjectsName"],
                    id: "sidebar_projects_refresh");
            }

            var minimized = projects ? _leftProjectMinimized : _leftGeneralMinimized;
            var canMinimize = projects ? _leftProjectCanMinimize : _leftGeneralCanMinimize;
            ui.ForgeIconButton(
                _leftPinned ? ForgeIcons.PinSolid : ForgeIcons.Pin,
                Loc.Instance["workbench.autoHide"],
                ToggleLeftPinCommand,
                size: ForgeIconButtonSize.Medium,
                tooltip: Loc.Instance["workbench.autoHide"],
                id: projects ? "sidebar_projects_pin" : "sidebar_general_pin");
            if (!inDrawer && canMinimize)
            {
                ui.ForgeIconButton(
                    minimized ? ForgeIcons.ArrowMaximizeVertical : ForgeIcons.Minimize,
                    minimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"],
                    projects ? ToggleLeftProjectMinimizeCommand : ToggleLeftGeneralMinimizeCommand,
                    size: ForgeIconButtonSize.Medium,
                    tooltip: minimized ? Loc.Instance["prompts.action.revert"] : Loc.Instance["workbench.minimizePanel"],
                    id: projects ? "sidebar_projects_minimize" : "sidebar_general_minimize");
            }

            if (projects)
            {
                ui.ForgeIconButton(
                    ForgeIcons.ProjectNew,
                    Loc.Instance["project.addProjectTooltip"],
                    OpenAddProjectModalCommand,
                    size: ForgeIconButtonSize.Medium,
                    isAccent: true,
                    tooltip: Loc.Instance["project.addProjectTooltip"],
                    id: "sidebar_projects_add");
            }
            else
            {
                ui.ForgeIconButton(
                    ForgeIcons.Plus,
                    Loc.Instance["project.newGeneralSession"],
                    NewRegularChatCommand,
                    size: ForgeIconButtonSize.Medium,
                    isAccent: true,
                    tooltip: Loc.Instance["project.newGeneralSession"],
                    id: "sidebar_general_new");
            }
        }
    }

    private void RenderSidebarPanelBody(Ui<Command> ui, ForgePalette p, bool projects)
    {
        var status = projects
            ? _sidebarProjectRoots.Count == 0 && _sidebarProjectStatus.Length == 0
                ? ForgeSidebarText.ProjectEmpty()
                : _sidebarProjectStatus
            : _sidebarGeneralStatus;
        if (status.Length > 0)
        {
            ui.Text(status)
                .FontSize(SidebarCaptionFontSize)
                .TextColor(p.TextMuted)
                .Wrap()
                .Margin(new Edges(6f, SidebarStatusMargin, 6f, SidebarStatusMargin));
        }

        var rows = projects ? _sidebarProjectRows : _sidebarGeneralRows;
        if (rows.Count == 0)
        {
            ui.Spacer();
            return;
        }

        using (Container<Command> list = ui.Column(id: projects ? SidebarProjectsListId : SidebarGeneralListId)
            .Grow()
            .MinWidth(0f)
            .MinHeight(0f)
            .Pad(new Edges(8f, 8f, 14f, 8f))
            .Gap(0f)
            .Scrollbars(ForgeMetrics.ScrollBarSize, false)
            .Virtualize(rows.Count, SidebarRowHeight)
            .OnClick(ClearSidebarSelectionCommand(projects ? 0 : 1)))
        {
            var window = list.RowsOnScreen;
            var pageRows = window.ViewportSize > 0f
                ? Math.Max(1, (int)(window.ViewportSize / SidebarRowHeight))
                : 1;
            if (projects)
            {
                _sidebarProjectPageRows = pageRows;
            }
            else
            {
                _sidebarGeneralPageRows = pageRows;
            }

            foreach (int index in window)
            {
                if ((uint)index < (uint)rows.Count)
                {
                    RenderSidebarRow(ui, p, rows[index], projects ? 0 : 1, index);
                }
            }
        }
    }

    private void RenderSidebarPanel(Ui<Command> ui, ForgePalette p, bool projects, float height, long dragRegionKey, bool inDrawer)
    {
        var minimized = projects ? _leftProjectMinimized : _leftGeneralMinimized;
        using (ui.Column().FillWidth().Height(height).MinHeight(0f).MinWidth(0f).Fill(p.SidebarBg))
        {
            RenderSidebarPanelHeader(ui, p, projects, dragRegionKey, inDrawer);
            if (inDrawer || !minimized)
            {
                using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.SidebarBg))
                {
                    RenderSidebarPanelBody(ui, p, projects);
                }
            }
        }
    }

    private void RenderParityLeftSidebar(Ui<Command> ui, ForgePalette p, long dragRegionKey)
    {
        if (!_leftPinned)
        {
            RenderLeftAutoHideStrip(ui, p);
            return;
        }

        var regionHeight = CurrentLeftRegionHeight(ui);
        _lastLeftRegionHeight = regionHeight;
        var projectMinimized = _leftProjectMinimized;
        var generalMinimized = _leftGeneralMinimized;
        float projectHeight;
        float generalHeight;
        var draggable = !projectMinimized && !generalMinimized;
        if (draggable)
        {
            var available = MathF.Max(0f, regionHeight - 1f);
            var minRatio = regionHeight > 0f ? SidebarPanelMinHeight / regionHeight : 0.5f;
            var first = MathF.Floor(Math.Clamp(
                (float)_leftSplitRatio * available,
                SidebarPanelMinHeight,
                MathF.Max(SidebarPanelMinHeight, available - SidebarPanelMinHeight)));
            if (!float.IsFinite(first) || first < 0f)
            {
                first = MathF.Floor(available * 0.5f);
            }

            projectHeight = first;
            generalHeight = MathF.Max(0f, available - first);
        }
        else if (projectMinimized && generalMinimized)
        {
            projectHeight = SidebarHeaderHeight;
            generalHeight = SidebarHeaderHeight;
        }
        else
        {
            var available = MathF.Max(0f, regionHeight - 1f - SidebarHeaderHeight);
            projectHeight = projectMinimized ? SidebarHeaderHeight : available;
            generalHeight = generalMinimized ? SidebarHeaderHeight : available;
        }

        using (ui.Column().Grow().MinWidth(0f).MinHeight(0f).Fill(p.SidebarBg))
        {
            RenderSidebarPanel(ui, p, projects: true, projectHeight, dragRegionKey, inDrawer: false);
            if (draggable)
            {
                ui.ForgeHorizontalSplitterGap();
            }
            else
            {
                ui.Box().FillWidth().Height(1f).KeepSize().Fill(p.Border);
            }

            RenderSidebarPanel(ui, p, projects: false, generalHeight, dragRegionKey, inDrawer: false);

            if (projectMinimized && generalMinimized)
            {
                ui.Box().Grow().FillWidth().Fill(p.WindowBg);
            }

            if (draggable)
            {
                ui.ForgeHorizontalSplitterOverlay(
                    _splitterLeftSplitDrag,
                    DragLeftSplitSplitterCommand,
                    SplitterLeftSplitId,
                    Align.Start,
                    projectHeight,
                    "调整项目与常规对话高度");
            }
        }
    }

    private float CurrentLeftRegionHeight(Ui<Command> ui)
    {
        var titleBarHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var total = Window.Bounds.Height;
        if (total <= 0)
        {
            total = 900;
        }

        return MathF.Max(0f, total - titleBarHeight);
    }

    private void RenderLeftAutoHideStrip(Ui<Command> ui, ForgePalette p)
    {
        var rightEdge = LeftRegionOnRightEdge();
        using (ui.Row(id: "sidebar_autohide_strip")
            .Width(DockAutoHideWidth)
            .FillHeight()
            .KeepSize()
            .Fill(p.PanelTitleBar))
        {
            if (rightEdge)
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
                RenderLeftStripTab(ui, p, Loc.Instance["automations.settings.editor.project"], 0, rightEdge);
                RenderLeftStripTab(ui, p, Loc.Instance["project.generalSection"], 1, rightEdge);
            }

            if (!rightEdge)
            {
                ui.Box().Width(1f).FillHeight().Fill(p.Border).KeepSize();
            }
        }
    }

    private void RenderLeftStripTab(Ui<Command> ui, ForgePalette p, string title, int panelIndex, bool rightEdge)
    {
        var active = _leftDrawerPanel == panelIndex;
        var labelWidth = DockStripLabelWidth(title);
        var height = labelWidth + (2f * DockLabelInset);
        using (ui.Row()
            .Width(DockAutoHideWidth - 1f)
            .Height(height)
            .KeepSize()
            .ItemsCenter())
        {
            if (!rightEdge)
            {
                ui.Box()
                    .Width(DockIndicatorWidth)
                    .Height(MathF.Max(1f, labelWidth))
                    .Radius(1.5f)
                    .Fill(active ? p.BrandAction : p.DockIndicatorIdle)
                    .Margin(new Edges(DockIndicatorInset, 0f, DockIndicatorInset, 0f))
                    .KeepSize();
            }

            using (ui.Row(id: SidebarStripTabIds[panelIndex], role: Role.Button, label: title)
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
                .OnClick(ToggleLeftDrawerCommand(panelIndex))
                .Tooltip(title))
            {
                ui.Text(title)
                    .Width(labelWidth)
                    .FontSize(DockLabelFontSize)
                    .UiBold()
                    .TextColor(p.TextSecondary)
                    .Ellipsis()
                    .Pin(Align.Center, Align.Center)
                    .Rotate(90f);
            }

            if (rightEdge)
            {
                ui.Box()
                    .Width(DockIndicatorWidth)
                    .Height(MathF.Max(1f, labelWidth))
                    .Radius(1.5f)
                    .Fill(active ? p.BrandAction : p.DockIndicatorIdle)
                    .Margin(new Edges(DockIndicatorInset, 0f, DockIndicatorInset, 0f))
                    .KeepSize();
            }
        }
    }

    private void RenderLeftDrawerOverlay(Ui<Command> ui, ForgePalette p)
    {
        if (_leftPinned || _leftDrawerPanel < 0)
        {
            return;
        }

        var titleBarHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        var height = CurrentLeftRegionHeight(ui);
        if (height <= 0f)
        {
            return;
        }

        _lastLeftRegionHeight = height;
        var windowWidth = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1440;
        var (rightEdge, anchor, available) = LeftDrawerAnchor(windowWidth);
        var drawerWidth = MathF.Min(_sidebarWidth, available);
        if (drawerWidth <= 0f)
        {
            return;
        }

        var x = rightEdge ? anchor - drawerWidth : anchor;
        using (ui.Row(id: "sidebar_drawer", role: Role.Navigation, label: _leftDrawerPanel == 0 ? Loc.Instance["automations.settings.editor.project"] : Loc.Instance["project.generalSection"])
            .Pin(Align.Start, Align.Start, x, titleBarHeight)
            .Width(drawerWidth)
            .Height(height)
            .KeepSize()
            .Fill(p.WindowBg)
            .PressedFill(ColorF.Transparent)
            .TabIndex(-1)
            .FocusRing(false)
            .Control(_leftDrawerControl, DismissLeftDrawerCommand))
        {
            using (ui.Column().Grow().FillHeight().MinWidth(0f).MinHeight(0f))
            {
                RenderSidebarPanel(ui, p, projects: _leftDrawerPanel == 0, height, dragRegionKey: 0, inDrawer: true);
            }

            RenderLeftDrawerSplitter(ui, p, rightEdge);
        }
    }

    private (bool RightEdge, float Anchor, float Available) LeftDrawerAnchor(float windowWidth)
    {
        var slot = RegionSlotBounds(WorkbenchRegion.Sidebar, windowWidth);
        if (LeftRegionOnRightEdge())
        {
            return (true, slot.X, MathF.Max(0f, slot.X));
        }

        var anchor = slot.X + slot.Width;
        return (false, anchor, MathF.Max(0f, windowWidth - anchor));
    }

    private void RenderLeftDrawerSplitter(Ui<Command> ui, ForgePalette p, bool rightEdge)
    {
        using (ui.Row(id: "workbench_splitter_left_drawer", role: Role.Separator, label: Loc.Instance["workbench.splitter.left"])
            .Pin(rightEdge ? Align.Start : Align.End, Align.Start, 0f, 0f)
            .Width(6f)
            .FillHeight()
            .Justify(rightEdge ? Justify.Start : Justify.End)
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeHorizontal)
            .OnDrag(_splitterLeftDrawerDrag, DragLeftDrawerSplitterCommand))
        {
            ui.Box()
                .Width(1f)
                .FillHeight()
                .Fill(_splitterLeftDrawerDrag.Held ? p.BrandAction : p.Border)
                .HoverFill(p.BrandAction)
                .PressedFill(p.BrandAction)
                .SharesHover();
        }
    }


    private static readonly VectorPath?[,] SidebarConnectorPaths = new VectorPath?[33, 4];

    private static string SidebarConnectorNumber(float value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    private static VectorPath? SidebarConnectorPath(SidebarConnector connector, int depth)
    {
        if (connector == SidebarConnector.None)
        {
            return null;
        }

        var clampedDepth = Math.Clamp(depth, 0, SidebarConnectorPaths.GetLength(0) - 1);
        var kind = (int)connector;
        if (SidebarConnectorPaths[clampedDepth, kind] is { } cached)
        {
            return cached;
        }

        const float rowHeight = SidebarRowHeight;
        const float iconIndent = 22f;
        const float iconHalf = 6.5f;
        const float stemGap = 2f;
        const float arrowGap = 4f;
        const float cornerRadius = 1.5f;
        const float headLength = 3f;
        const float headHalf = 2.2f;
        var indent = clampedDepth * SidebarIndentStep;
        var elbow = MathF.Floor(rowHeight * 0.5f) + 0.5f;
        string svg;
        float width;
        if (connector == SidebarConnector.ParentStem)
        {
            var stem = indent + iconIndent + iconHalf;
            var startY = rowHeight * 0.5f + iconHalf + stemGap;
            svg = "M" + SidebarConnectorNumber(stem) + " " + SidebarConnectorNumber(startY) +
                  "L" + SidebarConnectorNumber(stem) + " " + SidebarConnectorNumber(rowHeight);
            width = stem + 1f;
        }
        else
        {
            var last = connector == SidebarConnector.ChildLast;
            var stem = indent - SidebarIndentStep + iconIndent + iconHalf;
            var tip = indent + iconIndent - arrowGap;
            var stemEnd = last ? elbow - cornerRadius : rowHeight;
            svg =
                "M" + SidebarConnectorNumber(stem) + " 0L" + SidebarConnectorNumber(stem) + " " + SidebarConnectorNumber(stemEnd) +
                "M" + SidebarConnectorNumber(stem) + " " + SidebarConnectorNumber(elbow - cornerRadius) +
                "Q" + SidebarConnectorNumber(stem) + " " + SidebarConnectorNumber(elbow) + " " + SidebarConnectorNumber(stem + cornerRadius) + " " + SidebarConnectorNumber(elbow) +
                "L" + SidebarConnectorNumber(tip - headLength) + " " + SidebarConnectorNumber(elbow) +
                "M" + SidebarConnectorNumber(tip - headLength) + " " + SidebarConnectorNumber(elbow - headHalf) +
                "L" + SidebarConnectorNumber(tip) + " " + SidebarConnectorNumber(elbow) +
                "L" + SidebarConnectorNumber(tip - headLength) + " " + SidebarConnectorNumber(elbow + headHalf);
            width = tip + 1f;
        }

        var path = VectorPath.Parse(svg, new RectF(0f, 0f, width, rowHeight))
            .WithStroke(1f, LineCap.Round, LineJoin.Round, 4f);
        SidebarConnectorPaths[clampedDepth, kind] = path;
        return path;
    }

    private static void RenderSidebarConnector(Ui<Command> ui, ForgePalette p, SidebarConnector connector, int depth, float rowHeight)
    {
        if (connector == SidebarConnector.None || rowHeight != SidebarRowHeight)
        {
            return;
        }

        if (SidebarConnectorPath(connector, depth) is not { } path)
        {
            return;
        }

        var width = connector == SidebarConnector.ParentStem
            ? depth * SidebarIndentStep + 22f + 6.5f + 1f
            : depth * SidebarIndentStep + 22f - 4f + 1f;
        ui.Icon(path)
            .Width(width)
            .Height(rowHeight)
            .TextColor(p.TextMuted)
            .Opacity(0.55f)
            .Pin(Align.Start, Align.Start, 0f, 0f)
            .Decorative()
            .HitTest(false);
    }

    private bool SidebarNodeCanRename(SidebarNode node) =>
        node.Kind == SidebarNodeKind.Session
        && node.SessionStatus != SessionStatus.Deleted
        && node.LiveSession is not null
        && SidebarSessionWorkspaceBlock(node) is null;

    private void RenderSidebarRow(Ui<Command> ui, ForgePalette p, SidebarNode node, int panelIndex, int rowIndex)
    {
        var contentLeft = node.Depth * SidebarIndentStep;
        var row = ui.Row()
            .FillWidth()
            .Height(SidebarRowHeight)
            .MinWidth(0f)
            .Fill(ColorF.Transparent)
            .Label(node.Title)
            .OnClick(ActivateSidebarRowCommand(node.Key))
            .OnKey(Keys.Up, SidebarRowKeyCommand((panelIndex << 4) | 0, rowIndex))
            .OnKey(Keys.Down, SidebarRowKeyCommand((panelIndex << 4) | 1, rowIndex))
            .OnKey(Keys.Home, SidebarRowKeyCommand((panelIndex << 4) | 2, rowIndex))
            .OnKey(Keys.End, SidebarRowKeyCommand((panelIndex << 4) | 3, rowIndex))
            .OnKey(Keys.Enter, SidebarRowKeyCommand((panelIndex << 4) | 4, rowIndex))
            .OnKey(Keys.Space, SidebarRowKeyCommand((panelIndex << 4) | 4, rowIndex))
            .OnKey(Keys.Escape, SidebarRowKeyCommand((panelIndex << 4) | 5, rowIndex))
            .OnKey(Keys.PageUp, SidebarRowKeyCommand((panelIndex << 4) | 6, rowIndex))
            .OnKey(Keys.PageDown, SidebarRowKeyCommand((panelIndex << 4) | 7, rowIndex));
        if (SidebarNodeCanRename(node))
        {
            row.OnDoubleClick(OpenRenameSidebarNodeModalCommand(node.Key));
        }

        if (SidebarNodeHasContextMenu(node))
        {
            row.OnContextMenu(OpenSidebarRowContextMenuCommand(node.Key));
        }

        using (row)
        {
            if (contentLeft > 0f)
            {
                ui.Box().Width(contentLeft).Height(SidebarRowHeight).KeepSize();
            }

            if (node.Kind == SidebarNodeKind.SubAgent)
            {
                RenderSidebarAgentSurface(ui, p, node);
            }
            else
            {
                RenderSidebarContentSurface(ui, p, node);
            }

            RenderSidebarConnector(ui, p, node.Connector, node.Depth, SidebarRowHeight);
        }
    }

    private void RenderSidebarNodeToggle(Ui<Command> ui, ForgePalette p, SidebarNode node, float width, Edges margin, ColorF hoverFill)
    {
        var expanded = IsSidebarNodeExpanded(node);
        var label = expanded ? Loc.Instance["todo.collapse"] : Loc.Instance["todo.expand"];
        using (ui.Row(id: node.ToggleId, role: Role.Button, label: label)
            .Width(width)
            .Height(SidebarRowSurfaceHeight)
            .Margin(margin)
            .KeepSize()
            .Fill(ColorF.Transparent)
            .HoverFill(hoverFill)
            .Cursor(PointerCursor.Pointer)
            .ItemsCenter()
            .Justify(Justify.Center)
            .OnClick(ToggleSidebarNodeDisclosureCommand(node.Key)))
        {
            ui.Icon(ForgeIcons.TreeChevronGeometry)
                .Size(12f)
                .TextColor(p.TextMuted)
                .Rotate(expanded ? 90f : 0f)
                .Decorative();
        }
    }

    private void RenderSidebarContentSurface(Ui<Command> ui, ForgePalette p, SidebarNode node)
    {
        var isActive = IsSidebarSessionActive(node);
        var isSelected = string.Equals(SidebarSelectedKey(node.PanelIndex), node.Key, StringComparison.Ordinal);
        var isHeading = node.Kind is SidebarNodeKind.Project or SidebarNodeKind.Worktree;
        var selectedFill = isActive || (isSelected && !isHeading);
        var surfaceFill = selectedFill ? p.SurfaceSelected : ColorF.Transparent;
        var hoverFill = selectedFill
            ? p.SurfaceSelected
            : isSelected && isHeading
                ? ColorF.Transparent
                : p.SurfaceHover;
        var opacity = node.RowMark == ForgeTreeRowMark.Recycled ? 0.55f : 1f;

        var surface = ui.Row(id: node.RowElementId, role: Role.Button, label: node.Title)
            .Grow()
            .MinWidth(0f)
            .Height(SidebarRowSurfaceHeight)
            .Margin(new Edges(0f, 1f, 0f, 1f))
            .Radius(6f)
            .Fill(surfaceFill)
            .HoverFill(hoverFill)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter();

        if (opacity < 1f)
        {
            surface.Opacity(opacity);
        }

        using (surface)
        {
            if (node.HasToggle)
            {
                RenderSidebarNodeToggle(ui, p, node, 10f, new Edges(6f, 0f, 0f, 0f), hoverFill);
            }
            else
            {
                ui.Box().Width(10f).Height(SidebarRowSurfaceHeight).Margin(new Edges(6f, 0f, 0f, 0f)).KeepSize();
            }

            var icon = SidebarRowIcon(node, isActive);
            var iconSize = node.Kind == SidebarNodeKind.Project ? 14f : 13f;
            var iconColor = node.Kind == SidebarNodeKind.Project
                ? p.BrandAction
                : isActive
                    ? p.TextPrimary
                    : p.TextMuted;
            ui.Icon(icon)
                .Size(iconSize)
                .TextColor(iconColor)
                .Decorative()
                .Margin(new Edges(6f, 0f, 4f, 0f));

            using (ui.Row().Grow().MinWidth(0f).Gap(0f).ItemsCenter())
            {
                if (node.Kind == SidebarNodeKind.Session && SidebarNodeHasQuestion(node))
                {
                    ui.Icon(ForgeIcons.QuestionCircle)
                        .Size(12f)
                        .TextColor(p.BrandAction)
                        .Decorative()
                        .Margin(new Edges(0f, 0f, 4f, 0f))
                        .Tooltip(ForgeSidebarText.QuestionNotifyTitle());
                }

                if (node.Kind == SidebarNodeKind.Session && IsSidebarNodeUnread(node))
                {
                    ui.Box()
                        .Size(7f)
                        .Radius(3.5f)
                        .Fill(p.StatusUnread)
                        .Margin(new Edges(0f, 0f, 5f, 0f))
                        .KeepSize();
                }

                var title = ui.Text(node.Title)
                    .FontSize(node.Kind == SidebarNodeKind.Project ? ForgeMetrics.FontSizeMd : ForgeMetrics.FontSizeBase)
                    .UiBold(isHeading)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f)
                    .Margin(new Edges(0f, 0f, 6f, 0f));
                if (node.Tooltip is { Length: > 0 })
                {
                    title.Tooltip(node.Tooltip);
                }

                if (node.ForkLabel.Length > 0)
                {
                    ui.Text(node.ForkLabel)
                        .FontSize(SidebarCaptionFontSize)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .Margin(new Edges(0f, 0f, 6f, 0f));
                }

                var markText = SidebarNodeMarkText(node.RowMark);
                if (markText.Length > 0)
                {
                    ui.Text(markText)
                        .FontSize(SidebarCaptionFontSize)
                        .TextColor(p.TextMuted)
                        .Ellipsis()
                        .Margin(new Edges(0f, 0f, 6f, 0f));
                }

                if (node.IsSparse)
                {
                    ui.Text(ForgeSidebarText.MarkSparse())
                        .FontSize(SidebarCaptionFontSize)
                        .TextColor(p.TextMuted)
                        .Margin(new Edges(0f, 0f, 6f, 0f));
                }

                if (node.IsAutomationSession)
                {
                    ui.Icon(ForgeIcons.Bolt)
                        .Size(11f)
                        .TextColor(p.TextMuted)
                        .Decorative()
                        .Margin(new Edges(0f, 0f, 6f, 0f))
                        .Tooltip(Loc.Instance["automations.session.createdBy"]);
                }

                if (node.Kind == SidebarNodeKind.Session && ShowsSidebarRunningDot(node))
                {
                    using (ui.Row().Width(22f).FillHeight().MinHeight(0f).KeepSize().ItemsCenter().Justify(Justify.Center))
                    {
                        ui.Spinner()
                            .Size(12f)
                            .TextColor(p.BrandAction);
                    }
                }

                if (node.NeedsRemote)
                {
                    using (ui.Row().Margin(new Edges(4f, 0f, 0f, 0f)).KeepSize())
                    {
                        ui.ForgeIconButton(
                            ForgeIcons.Plug,
                            ForgeSidebarText.PairRemoteTip(),
                            RunSidebarActionCommand(node.Key, (int)SidebarAction.PairRemote),
                            size: ForgeIconButtonSize.Medium,
                            usePrimaryInk: true,
                            tooltip: ForgeSidebarText.PairRemoteTip(),
                            id: node.PairRemoteId);
                    }
                }
            }

            if (SidebarNodeHasNewSession(node))
            {
                RenderSidebarPlusButton(ui, node);
            }
        }
    }

    private void RenderSidebarAgentSurface(Ui<Command> ui, ForgePalette p, SidebarNode node)
    {
        var opacity = node.RowMark == ForgeTreeRowMark.Recycled ? 0.55f : 1f;
        var isActiveAgent = IsSidebarAgentActive(node);
        var isSelected = string.Equals(SidebarSelectedKey(node.PanelIndex), node.Key, StringComparison.Ordinal);
        var surface = ui.Row(id: node.RowElementId, role: Role.Button, label: node.Title)
            .Grow()
            .MinWidth(0f)
            .Height(SidebarRowSurfaceHeight)
            .Margin(new Edges(0f, 1f, 0f, 1f))
            .Radius(6f)
            .Fill(ColorF.Transparent)
            .HoverFill(isSelected ? ColorF.Transparent : p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter();
        if (opacity < 1f)
        {
            surface.Opacity(opacity);
        }

        using (surface)
        {
            var agentIconColor = node.AgentState switch
            {
                SidebarAgentState.Running => p.BrandAction,
                SidebarAgentState.Completed => p.StatusSuccess,
                SidebarAgentState.Failed => p.StatusError,
                SidebarAgentState.Stopped => p.StatusWarning,
                _ => p.TextMuted,
            };
            var agentIcon = ui.Icon(isActiveAgent ? ForgeIcons.ChatLockFilled : ForgeIcons.ChatLock)
                .Size(13f)
                .TextColor(agentIconColor)
                .Decorative()
                .Margin(new Edges(22f, 0f, 4f, 0f));
            if (node.AgentState == SidebarAgentState.Running)
            {
                agentIcon.Opacity(SidebarRunningAgentPulseOpacity());
            }

            using (ui.Row().Grow().MinWidth(0f).ItemsCenter())
            {
                ui.Text(node.Title)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextPrimary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f)
                    .Margin(new Edges(0f, 0f, 8f, 0f));

                if (node.HasToggle)
                {
                    RenderSidebarNodeToggle(ui, p, node, 12f, new Edges(0f, 0f, 0f, 0f), isSelected ? ColorF.Transparent : p.SurfaceHover);
                }

                if (node.AgentStatusText is { Length: > 0 })
                {
                    var showsRunning = ShowsSidebarRunningDot(node);
                    var showsCheck = node.AgentState == SidebarAgentState.Completed && !showsRunning;
                    using (ui.Row().Width(22f).FillHeight().MinHeight(0f).KeepSize().ItemsCenter().Justify(Justify.Center).Tooltip(node.AgentStatusText))
                    {
                        if (showsCheck)
                        {
                            ui.Icon(ForgeIcons.Check).Size(11f).TextColor(p.StatusSuccess).Decorative();
                        }
                        else if (ShowsSidebarAgentSpinner(node))
                        {
                            // The parent session row's running indicator: a spinner only for a child that is running now.
                            ui.Spinner().Size(12f).TextColor(p.BrandAction);
                        }
                        else
                        {
                            var dotColor = node.AgentState == SidebarAgentState.Queued
                                ? p.TextMuted
                                : showsRunning
                                    ? p.BrandAction
                                    : node.AgentState switch
                                    {
                                        SidebarAgentState.Failed => p.StatusError,
                                        SidebarAgentState.Stopped => p.StatusWarning,
                                        SidebarAgentState.Completed => p.StatusSuccess,
                                        _ => p.TextMuted,
                                    };
                            ui.Box().Size(7f).Radius(3.5f).Fill(dotColor).KeepSize();
                        }
                    }
                }
            }
        }
    }

    private static VectorPath SidebarRowIcon(SidebarNode node, bool isActive)
    {
        return node.Kind switch
        {
            SidebarNodeKind.Project => ForgeIcons.ProjectCube,
            SidebarNodeKind.Worktree => node.IsMainCheckout ? ForgeIcons.HomeGarage : ForgeIcons.Worktree,
            SidebarNodeKind.History => ForgeIcons.History,
            SidebarNodeKind.Session => isActive ? ForgeIcons.ChatFilled : ForgeIcons.Chat,
            _ => ForgeIcons.ChatLock,
        };
    }

    private static bool SidebarNodeHasNewSession(SidebarNode node) =>
        node.Kind == SidebarNodeKind.Project && node.IsRepository
        || node.Kind == SidebarNodeKind.Worktree && node.RowMark != ForgeTreeRowMark.Recycled;

    private static string SidebarNodeNewSessionLabel(SidebarNode node) =>
        node.Kind == SidebarNodeKind.Project ? ForgeSidebarText.NewWorkspace() : ForgeSidebarText.NewSessionTooltip();

    private static string SidebarNodeMarkText(ForgeTreeRowMark mark) => mark switch
    {
        ForgeTreeRowMark.Recycled => ForgeSidebarText.RowRecycled(),
        ForgeTreeRowMark.Missing => ForgeSidebarText.RowMissing(),
        ForgeTreeRowMark.DirectoryRecycled => ForgeSidebarText.RowDirectoryRecycled(),
        ForgeTreeRowMark.Removed => ForgeSidebarText.RowRemoved(),
        ForgeTreeRowMark.Prunable => ForgeSidebarText.RowPrunable(),
        ForgeTreeRowMark.Unregistered => ForgeSidebarText.RowUnregistered(),
        ForgeTreeRowMark.Unverified => ForgeSidebarText.RowUnverified(),
        _ => string.Empty,
    };

    private static bool SidebarNodeHasContextMenu(SidebarNode node) =>
        node.Kind is SidebarNodeKind.Project or SidebarNodeKind.Worktree or SidebarNodeKind.Session;


    private bool IsSidebarAgentActive(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.SubAgent)
        {
            return false;
        }

        if (node.LiveSubAgent is { } sub)
        {
            return _activeBottomTabIndex >= 0
                   && _activeBottomTabIndex < _bottomTabs.Count
                   && string.Equals(_bottomTabs[_activeBottomTabIndex].Id, sub.BottomTabId, StringComparison.Ordinal);
        }

        return false;
    }

    private void RenderSidebarPlusButton(Ui<Command> ui, SidebarNode node)
    {
        if (node.Kind == SidebarNodeKind.Worktree)
        {
            RenderSidebarBranchActions(ui, node);
            return;
        }

        var label = SidebarNodeNewSessionLabel(node);
        using (ui.Row().ItemsCenter().KeepSize().Margin(new Edges(node.NeedsRemote ? ForgeMetrics.IconButtonGapMedium : 0f, 0f, 0f, 0f)))
        {
            ui.ForgeIconButton(
                ForgeIcons.OrganizationAdd,
                label,
                SidebarPlusClickedCommand(node.Key),
                size: ForgeIconButtonSize.Medium,
                usePrimaryInk: true,
                tooltip: label,
                id: node.PlusId);
        }
    }

    /// <summary>
    /// A branch (worktree) row's two direct actions, left to right: parallel fork (repository worktrees only) and new
    /// session. Neither opens a menu: the button does the action, and an action the row cannot take right now is greyed
    /// with the reason the old menu row carried as its tooltip.
    /// </summary>
    private void RenderSidebarBranchActions(Ui<Command> ui, SidebarNode node)
    {
        var actions = SidebarBranchActionState(node);
        using (ui.Row().ItemsCenter().KeepSize().Gap(ForgeMetrics.IconButtonGapSmall))
        {
            if (actions.ForkShown)
            {
                ui.ForgeIconButton(
                    ForgeIcons.BranchCompare,
                    ForgeSidebarText.ForkTitle(),
                    RunSidebarActionCommand(node.Key, (int)SidebarAction.ForkWorkspace),
                    size: ForgeIconButtonSize.Medium,
                    disabled: actions.ForkDisabled,
                    usePrimaryInk: true,
                    tooltip: actions.ForkTooltip,
                    id: node.ForkId);
            }

            ui.ForgeIconButton(
                ForgeIcons.ChatAdd,
                SidebarNodeNewSessionLabel(node),
                SidebarPlusClickedCommand(node.Key),
                size: ForgeIconButtonSize.Medium,
                disabled: actions.NewSessionDisabled,
                usePrimaryInk: true,
                tooltip: actions.NewSessionTooltip,
                id: node.PlusId);
        }
    }

    internal readonly record struct SidebarBranchActions(
        bool ForkShown,
        bool ForkDisabled,
        string ForkTooltip,
        bool NewSessionDisabled,
        string NewSessionTooltip);

    private SidebarBranchActions SidebarBranchActionState(SidebarNode node)
    {
        var block = SidebarFirstGroupBlock(node);
        var headOffBranch = SidebarHeadOffBranch(node);
        var forkReason = block ?? (headOffBranch ? ForgeSidebarText.MenuReasonHeadNotOnBranch() : null);
        return new SidebarBranchActions(
            ForkShown: node.IsRepository,
            ForkDisabled: forkReason is not null,
            ForkTooltip: forkReason is not null
                ? string.IsNullOrEmpty(forkReason) ? ForgeSidebarText.MenuReasonUnavailable() : forkReason
                : ForgeSidebarText.ForkTitle(),
            NewSessionDisabled: block is not null,
            NewSessionTooltip: block is not null
                ? string.IsNullOrEmpty(block) ? ForgeSidebarText.MenuReasonUnavailable() : block
                : headOffBranch ? ForgeSidebarText.MenuWarningHeadNotOnBranch() : SidebarNodeNewSessionLabel(node));
    }

    private bool IsSidebarSessionActive(SidebarNode node)
    {
        if (node.Kind != SidebarNodeKind.Session)
        {
            return false;
        }

        var activeId = CurrentActiveSidebarSessionId();
        return activeId.Length > 0 && string.Equals(activeId, node.SessionId, StringComparison.Ordinal);
    }

    private string CurrentActiveSidebarSessionId() => _activeLiveSession?.Id ?? string.Empty;

    private static bool IsSidebarNodeUnread(SidebarNode node) =>
        node.Kind == SidebarNodeKind.Session && node.IsUnread;

    private bool SidebarNodeHasQuestion(SidebarNode node) =>
        node.Kind == SidebarNodeKind.Session
        && _pendingQuestionSessionIds.Contains(node.SessionId);

    private bool HasRunningSidebarAgentPulse()
    {
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (!sub.OutcomeUnknown && sub.Status == SubAgentStatus.Running)
            {
                return true;
            }
        }

        // A parked session's row counts only while the backend still backs that child: a child whose end never reached the
        // window must not hold the render loop at 10 Hz for the rest of the process.
        foreach (var pair in _sidebarAgentStates)
        {
            foreach (var agent in pair.Value)
            {
                if (_backend is { } backend)
                {
                    if (backend.LiveSubAgentStatus(pair.Key, agent.Value.ChildSessionId, agent.Key) == SubAgentStatus.Running)
                    {
                        return true;
                    }
                }
                else if (agent.Value.Status == SubAgentStatus.Running)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private float SidebarRunningAgentPulseOpacity()
    {
        var phase = (Now % 1.2) / 1.2;
        return 0.65f + 0.35f * MathF.Cos((float)(phase * MathF.Tau));
    }

    /// <summary>
    /// Whether an agent row shows the running spinner: the agent itself holds a run slot, or a nested child of it does.
    /// A queued agent is not running yet and keeps its dot.
    /// </summary>
    private static bool ShowsSidebarAgentSpinner(SidebarNode node)
    {
        if (node.AgentState == SidebarAgentState.Running)
        {
            return true;
        }

        for (var i = 0; i < node.Children.Count; i++)
        {
            if (ShowsSidebarAgentSpinner(node.Children[i]))
            {
                return true;
            }
        }

        return false;
    }

    private bool ShowsSidebarRunningDot(SidebarNode node) =>
        node.Kind is SidebarNodeKind.Session or SidebarNodeKind.SubAgent && SidebarNodeRuns(node);

    private bool SidebarNodeRuns(SidebarNode node)
    {
        var own = node.Kind switch
        {
            SidebarNodeKind.Session => SidebarSessionIsRunning(node),
            SidebarNodeKind.SubAgent => node.IsRunning
                                        || (_backend?.LiveSubAgentStatus(node.AgentSessionId, node.ChildSessionId, node.AgentId)
                                            is SubAgentStatus.Queued or SubAgentStatus.Running)
                                        || (node.ChildSessionId.Length > 0
                                            && IsSidebarLiveSessionRunning(node.ChildSessionId)),
            _ => false,
        };
        if (own)
        {
            return true;
        }

        for (var i = 0; i < node.Children.Count; i++)
        {
            if (SidebarNodeRuns(node.Children[i]))
            {
                return true;
            }
        }

        return false;
    }

    private bool SidebarSessionIsRunning(SidebarNode node) =>
        IsSidebarLiveSessionRunning(node.SessionId);

    private void RenderSidebarContextMenu(Ui<Command> ui)
    {
        if (_sidebarContextRowKey is not { } key || FindSidebarNode(key) is not { } node)
        {
            return;
        }

        if (!SidebarNodeHasContextMenu(node))
        {
            _sidebarContextRowKey = null;
            return;
        }

        using (ui.ForgeContextMenu(DismissSidebarRowContextMenuCommand, minWidth: 196f, maxWidth: 320f, id: "sidebar_row_context_menu"))
        {
            RenderSidebarNodeContextMenu(ui, node);
        }
    }

    private void RenderSidebarNodeContextMenu(Ui<Command> ui, SidebarNode node)
    {
        if (node.Kind == SidebarNodeKind.Session)
        {
            RenderSidebarSessionContextMenu(ui, node);
            return;
        }

        if (node.Kind == SidebarNodeKind.Project)
        {
            RenderSidebarProjectContextMenu(ui, node);
            return;
        }

        RenderSidebarWorktreeContextMenu(ui, node);
    }

    private void RenderSidebarProjectContextMenu(Ui<Command> ui, SidebarNode node)
    {
        if (node.IsRepository)
        {
            SidebarMenuRow(ui, ForgeSidebarText.NewWorkspace(), node.Key, SidebarAction.NewSession);
            SidebarMenuRow(ui, ForgeSidebarText.MenuLinkWorkspace(), node.Key, SidebarAction.LinkWorkspace);
            ui.ForgeMenuDivider();
        }

        SidebarMenuRow(ui, ForgeSidebarText.MenuRenameProject(), node.Key, SidebarAction.RenameProject);
        SidebarMenuRow(ui, ForgeSidebarText.Reveal(), node.Key, SidebarAction.Reveal);
        if (node.HasVsCode)
        {
            SidebarMenuRow(ui, ForgeSidebarText.OpenInVsCode(), node.Key, SidebarAction.OpenInVsCode);
        }

        ui.ForgeMenuDivider();
        SidebarMenuRow(ui, ForgeSidebarText.CloseMenu(), node.Key, SidebarAction.CloseProject);
    }

    private void RenderSidebarWorktreeContextMenu(Ui<Command> ui, SidebarNode node)
    {
        if (node.RowMark == ForgeTreeRowMark.Recycled)
        {
            var reason = SidebarOperatingKey(node.DirectoryKey) ? ForgeSidebarText.BusyWorkspaceOperating() : null;
            SidebarMenuRow(ui, ForgeSidebarText.RestoreMenuWorkspace(), node.Key, SidebarAction.RestoreWorkspace, reason is null, reason);
            return;
        }

        var block = SidebarWorktreeBlock(node);
        var missing = node.RowMark == ForgeTreeRowMark.Missing;
        var stale = node.StaleReasonText;
        var firstBlock = missing ? ForgeSidebarText.RowMissing() : stale ?? block;
        var linked = node.IsLinkedWorkspace;

        if (!linked)
        {
            RenderSidebarFirstGroupMenu(ui, node, firstBlock);
            ui.ForgeMenuDivider();
            if (SidebarNodeIsConflicted(node))
            {
                var abortReason = SidebarOperatingKey(node.DirectoryKey) ? ForgeSidebarText.BusyWorkspaceOperating() : null;
                SidebarMenuRow(ui, ForgeSidebarText.MergeMenuAbort(), node.Key, SidebarAction.AbortMerge, abortReason is null, abortReason);
            }

            SidebarMenuRow(ui, ForgeSidebarText.Reveal(), node.Key, SidebarAction.Reveal, !missing, missing ? ForgeSidebarText.RowMissing() : null);
            if (node.HasVsCode && !missing)
            {
                SidebarMenuRow(ui, ForgeSidebarText.OpenInVsCode(), node.Key, SidebarAction.OpenInVsCode);
            }

            return;
        }

        if (missing)
        {
            RenderSidebarFirstGroupMenu(ui, node, firstBlock);
            ui.ForgeMenuDivider();
            SidebarMenuRow(ui, ForgeSidebarText.Reveal(), node.Key, SidebarAction.Reveal, false, ForgeSidebarText.RowMissing());
            ui.ForgeMenuDivider();
            var removeReason = SidebarOperationBlock(node);
            SidebarMenuRow(ui, ForgeSidebarText.RemoveMenuWorkspace(), node.Key, SidebarAction.RemoveWorkspace, removeReason is null, removeReason);
            return;
        }

        if (stale is not null)
        {
            RenderSidebarFirstGroupMenu(ui, node, firstBlock);
            ui.ForgeMenuDivider();
            SidebarMenuRow(ui, ForgeSidebarText.Reveal(), node.Key, SidebarAction.Reveal);
            if (node.HasVsCode)
            {
                SidebarMenuRow(ui, ForgeSidebarText.OpenInVsCode(), node.Key, SidebarAction.OpenInVsCode);
            }

            ui.ForgeMenuDivider();
            var opBlock = SidebarOperationBlock(node);
            SidebarMenuRow(ui, ForgeSidebarText.RemoveMenuWorkspace(), node.Key, SidebarAction.RemoveWorkspace, opBlock is null, opBlock);
            return;
        }

        RenderSidebarFirstGroupMenu(ui, node, firstBlock);
        ui.ForgeMenuDivider();
        var waits = block ?? _sidebarContextBusyReason;
        if (SidebarNodeIsConflicted(node))
        {
            var abortReason = SidebarOperatingKey(node.DirectoryKey) ? ForgeSidebarText.BusyWorkspaceOperating() : null;
            SidebarMenuRow(ui, ForgeSidebarText.MergeMenuAbort(), node.Key, SidebarAction.AbortMerge, abortReason is null, abortReason);
        }

        if (!string.IsNullOrEmpty(node.ForkOfBranch))
        {
            SidebarMenuRow(ui, node.MergeBackMenuLabel, node.Key, SidebarAction.MergeBack, waits is null, waits);
            SidebarMenuRow(ui, node.SyncMenuLabel, node.Key, SidebarAction.Sync, waits is null, waits);
            ui.ForgeMenuDivider();
        }

        if (!string.IsNullOrEmpty(node.Branch)
            && !SidebarIsDefaultBranch(node)
            && !SidebarHeadOffBranch(node))
        {
            var renameReason = waits ?? (node.MergeOrRebase ? ForgeSidebarText.MenuReasonMergeOrRebase() : null);
            SidebarMenuRow(ui, ForgeSidebarText.MenuRenameBranch(), node.Key, SidebarAction.RenameBranch, renameReason is null, renameReason);
        }

        SidebarMenuRow(ui, ForgeSidebarText.Reveal(), node.Key, SidebarAction.Reveal);
        if (node.HasVsCode)
        {
            SidebarMenuRow(ui, ForgeSidebarText.OpenInVsCode(), node.Key, SidebarAction.OpenInVsCode);
        }

        ui.ForgeMenuDivider();
        SidebarMenuRow(ui, ForgeSidebarText.RemoveMenuWorkspace(), node.Key, SidebarAction.RemoveWorkspace, waits is null, waits);
    }

    private void RenderSidebarSessionContextMenu(Ui<Command> ui, SidebarNode node)
    {
        var workspaceBlock = SidebarSessionWorkspaceBlock(node);
        if (node.SessionStatus == SessionStatus.Active)
        {
            var busy = workspaceBlock ?? _sidebarContextBusyReason;
            SidebarMenuRow(ui, ForgeSidebarText.Rename(), node.Key, SidebarAction.RenameSession, workspaceBlock is null, workspaceBlock);
            SidebarMenuRow(ui, ForgeSidebarText.ForkSessionMenu(), node.Key, SidebarAction.ForkSession, busy is null, busy);
            SidebarMenuRow(ui, ForgeSidebarText.Archive(), node.Key, SidebarAction.ArchiveSession, busy is null, busy);
            return;
        }

        if (node.SessionStatus == SessionStatus.Deleted)
        {
            var restoreReason = node.StaleReasonText ?? workspaceBlock;
            SidebarMenuRow(ui, ForgeSidebarText.RestoreMenuSession(), node.Key, SidebarAction.RestoreSession, restoreReason is null, restoreReason);
            ui.ForgeMenuDivider();
            SidebarMenuRow(ui, ForgeSidebarText.RemoveMenuSession(), node.Key, SidebarAction.RemoveSession, workspaceBlock is null, workspaceBlock);
            return;
        }

        var restoreReasonArchived = node.StaleReasonText ?? workspaceBlock;
        SidebarMenuRow(ui, ForgeSidebarText.RestoreMenuSession(), node.Key, SidebarAction.RestoreSession, restoreReasonArchived is null, restoreReasonArchived);
        SidebarMenuRow(ui, ForgeSidebarText.Rename(), node.Key, SidebarAction.RenameSession, workspaceBlock is null, workspaceBlock);
        ui.ForgeMenuDivider();
        SidebarMenuRow(ui, ForgeSidebarText.RemoveMenuSession(), node.Key, SidebarAction.RemoveSession, workspaceBlock is null, workspaceBlock);
    }

    private void SidebarMenuRow(
        Ui<Command> ui,
        string label,
        string rowKey,
        SidebarAction action,
        bool enabled = true,
        string? reason = null,
        string? warning = null)
    {
        var tip = enabled
            ? warning
            : (string.IsNullOrEmpty(reason) ? ForgeSidebarText.MenuReasonUnavailable() : reason);
        ui.ForgeMenuRow(
            label,
            RunSidebarActionCommand(rowKey, (int)action),
            disabled: !enabled,
            id: SidebarActionMenuIds[(int)action],
            tooltip: tip);
    }

    private string? SidebarFirstGroupBlock(SidebarNode node) =>
        node.RowMark == ForgeTreeRowMark.Missing
            ? ForgeSidebarText.RowMissing()
            : node.StaleReasonText ?? SidebarWorktreeBlock(node);

    private void RenderSidebarFirstGroupMenu(Ui<Command> ui, SidebarNode node, string? block)
    {
        var warning = SidebarHeadOffBranch(node) ? ForgeSidebarText.MenuWarningHeadNotOnBranch() : null;
        SidebarMenuRow(ui, ForgeSidebarText.NewSessionMenu(), node.Key, SidebarAction.NewSession, block is null, block, warning);
        if (node.IsRepository)
        {
            var forkReason = block ?? (SidebarHeadOffBranch(node) ? ForgeSidebarText.MenuReasonHeadNotOnBranch() : null);
            SidebarMenuRow(ui, ForgeSidebarText.ForkMenu(), node.Key, SidebarAction.ForkWorkspace, forkReason is null, forkReason);
        }
    }

    private bool SidebarOperating(string directory) =>
        _sidebarOperatingDirectories.Contains(SidebarPathKey(directory));

    private bool SidebarOperatingKey(string directoryKey) =>
        directoryKey.Length > 0 && _sidebarOperatingDirectories.Contains(directoryKey);

    private string? SidebarWorktreeBlock(SidebarNode node) =>
        SidebarNodeHandingOver(node)
            ? ForgeSidebarText.BusyHandingOver()
            : SidebarOperatingKey(node.DirectoryKey)
                ? ForgeSidebarText.BusyWorkspaceOperating()
                : node.IsConflicted || _sidebarConflictedDirectories.Contains(node.DirectoryKey)
                    ? ForgeSidebarText.BusyMergeConflict()
                    : null;

    private string? SidebarOperationBlock(SidebarNode node) =>
        SidebarNodeHandingOver(node)
            ? ForgeSidebarText.BusyHandingOver()
            : SidebarOperatingKey(node.DirectoryKey) ? ForgeSidebarText.BusyWorkspaceOperating() : null;

    private bool SidebarDirectoryConflicted(string directory) =>
        _sidebarConflictedDirectories.Contains(SidebarPathKey(directory));

    private bool SidebarComposerWorkspaceBlock(out string message)
    {
        if (_activeLiveSession is { } session)
        {
            if (_sidebarHandingOverSessionIds.Contains(session.Id))
            {
                message = ForgeSidebarText.BusyHandingOver();
                return true;
            }

            var directory = session.WorktreePath is { Length: > 0 } worktree ? worktree : session.WorkspacePath;
            if (SidebarDirectoryConflicted(directory))
            {
                message = "合并冲突待处理，解决后再继续。";
                return true;
            }

            if (SidebarOperating(directory))
            {
                message = "此工作区正在执行合并等操作，完成后再继续。";
                return true;
            }
        }

        message = string.Empty;
        return false;
    }

    private static string? SidebarStaleReasonForMark(ForgeTreeRowMark mark, string? prunableReason) => mark switch
    {
        ForgeTreeRowMark.Prunable => "git 已将此工作区标记为可清理:" + (string.IsNullOrWhiteSpace(prunableReason) ? "-" : prunableReason),
        ForgeTreeRowMark.Unregistered => Loc.Instance["lifecycle.worktreeUnregistered"],
        _ => null,
    };

    private static bool SidebarHeadOffBranch(SidebarNode node) =>
        node.HeadKind is GitHeadKind.Detached or GitHeadKind.UnbornBranch;

    private static bool SidebarIsDefaultBranch(SidebarNode node) =>
        !string.IsNullOrWhiteSpace(node.Branch)
        && GitBranchNames.IsDefault(node.Branch, node.DefaultBranch);

    private static SidebarNode? SidebarActiveRootSessionNode(SidebarNode worktree)
    {
        SidebarNode? holder = null;
        var best = DateTimeOffset.MinValue;
        for (var i = 0; i < worktree.Children.Count; i++)
        {
            var child = worktree.Children[i];
            if (child.Kind != SidebarNodeKind.Session || child.SessionStatus != SessionStatus.Active || child.SessionId.Length == 0)
            {
                continue;
            }

            var stamp = child.LiveSession?.LastActiveAt ?? child.LastActiveAt;
            if (holder is null || stamp > best)
            {
                best = stamp;
                holder = child;
            }
        }

        return holder;
    }

    private string? SidebarBusyReason(SidebarNode worktree)
    {
        var holder = SidebarActiveRootSessionNode(worktree);
        return holder is null ? null : SidebarSessionBusyReason(holder);
    }

    private string? SidebarSessionBusyReason(SidebarNode session)
    {
        var title = session.LiveSession?.Title ?? session.FullTitle;
        var reasons = SidebarSessionBusyReasons(session.SessionId);
        return reasons.Count == 0
            ? null
            : ForgeSidebarText.MenuReasonBusy(title, string.Join(ForgeSidebarText.MenuReasonSeparator(), reasons));
    }

    private List<string> SidebarSessionBusyReasons(string sessionId)
    {
        var reasons = new List<string>(7);
        var running = false;
        var rewinding = false;
        var compacting = false;
        var localCommand = false;
        var subAgentsRunning = false;
        var backgroundJobs = false;
        var queued = false;
        var interjections = false;
        if (_activeLiveSession is { } active
            && string.Equals(active.Id, sessionId, StringComparison.Ordinal))
        {
            running = _isRunning
                      || string.Equals(_runningLiveSessionId, sessionId, StringComparison.Ordinal)
                      || _backgroundTurnsRunning.ContainsKey(sessionId);
            rewinding = _pendingRevert is { } pending && string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal);
            compacting = _composerCompacting;
            localCommand = _composerLocalCommandRunning;
            queued = _composerRedirectPrompt is not null;
            for (var i = 0; i < _liveSubAgentList.Count; i++)
            {
                var sub = _liveSubAgentList[i];
                if (string.Equals(sub.ParentSessionId, sessionId, StringComparison.Ordinal)
                    && sub.IsInFlight)
                {
                    subAgentsRunning = true;
                    break;
                }
            }

            for (var i = 0; i < _composerQueue.Count; i++)
            {
                if (_composerQueue[i].IsInterjection)
                {
                    interjections = true;
                }
                else
                {
                    queued = true;
                }
            }
        }
        else
        {
            running = string.Equals(_runningLiveSessionId, sessionId, StringComparison.Ordinal)
                      || _backgroundTurnsRunning.ContainsKey(sessionId);
            if (_sessionUiStates.TryGetValue(sessionId, out var view))
            {
                running |= view.IsRunning || view.LiveTurn is { Finalized: false };
                rewinding |= view.PendingRevert is not null;
            }

            if (_composerSessionStates.TryGetValue(sessionId, out var cached))
            {
                compacting |= cached.Compacting;
                localCommand |= cached.LocalCommandRunning;
                queued |= cached.RedirectPrompt is not null;
                if (cached.Queue is { } queue)
                {
                    for (var i = 0; i < queue.Entries.Count; i++)
                    {
                        if (queue.Entries[i].IsInterjection)
                        {
                            interjections = true;
                        }
                        else
                        {
                            queued = true;
                        }
                    }
                }
            }
        }

        if (_backend is { } backend)
        {
            running |= backend.HasActiveTurn(sessionId);
            compacting |= backend.IsCompacting(sessionId);
            subAgentsRunning |= backend.HasLiveSubAgents(sessionId);
            backgroundJobs = backend.HasOutstandingBackgroundJobs(sessionId);
        }

        if (!subAgentsRunning && _sidebarAgentStates.TryGetValue(sessionId, out var agents))
        {
            foreach (var agent in agents)
            {
                if (agent.Value.Status is not (SubAgentStatus.Queued or SubAgentStatus.Running))
                {
                    continue;
                }

                if (_backend is null
                    || _backend.LiveSubAgentStatus(sessionId, agent.Value.ChildSessionId, agent.Key) is not null)
                {
                    subAgentsRunning = true;
                    break;
                }
            }
        }

        if (running)
        {
            reasons.Add(ForgeSidebarText.BusyTurn());
        }
        else if (rewinding)
        {
            reasons.Add(ForgeSidebarText.BusyRewind());
        }
        else if (compacting)
        {
            reasons.Add(ForgeSidebarText.BusyCompacting());
        }

        if (localCommand)
        {
            reasons.Add(ForgeSidebarText.SessionLocalCommandBusy());
        }

        if (subAgentsRunning)
        {
            reasons.Add(ForgeSidebarText.BusySubAgents());
        }

        if (backgroundJobs)
        {
            reasons.Add(ForgeSidebarText.BusyBackgroundJobs());
        }

        if (queued)
        {
            reasons.Add(ForgeSidebarText.BusyQueued());
        }

        if (interjections)
        {
            reasons.Add(ForgeSidebarText.BusyInterjections());
        }

        if (_sidebarHandingOverSessionIds.Contains(sessionId))
        {
            reasons.Add(ForgeSidebarText.BusyHandingOver());
        }

        return reasons;
    }

    private string? BeginSidebarHandover(string directory)
    {
        if (_activeLiveSession is { Status: SessionStatus.Active } active
            && SidebarSameDirectory(active.WorktreePath ?? active.WorkspacePath, directory)
            && _sidebarHandingOverSessionIds.Add(active.Id))
        {
            return active.Id;
        }

        return null;
    }

    private void EndSidebarHandover(string? sessionId)
    {
        if (sessionId is not null)
        {
            _sidebarHandingOverSessionIds.Remove(sessionId);
            WakeSidebarBlockedSessions();
        }
    }

    /// <summary>Wakes automation waiters after a sidebar handover, workspace operation or merge conflict clears.</summary>
    private void WakeSidebarBlockedSessions() => EnqueueUiUpdate(SignalAllSessionsIdle);

    private bool SidebarNodeHandingOver(SidebarNode node)
    {
        if (node.Kind == SidebarNodeKind.Session)
        {
            return node.SessionStatus == SessionStatus.Active
                   && _sidebarHandingOverSessionIds.Contains(node.SessionId);
        }

        if (node.Kind == SidebarNodeKind.Worktree)
        {
            return SidebarActiveRootSessionNode(node) is { } holder
                   && _sidebarHandingOverSessionIds.Contains(holder.SessionId);
        }

        return false;
    }

    private string? SidebarWorkspaceBusyReason(string directory, IReadOnlyList<SessionInfo> roots)
    {
        var operating = SidebarOperating(directory);
        var conflicted = SidebarDirectoryConflicted(directory);
        var lines = new List<string>();
        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            var reasons = SidebarSessionBusyReasons(root.Id);
            if (operating && !reasons.Contains(ForgeSidebarText.BusyWorkspaceOperating()))
            {
                reasons.Add(ForgeSidebarText.BusyWorkspaceOperating());
            }

            if (conflicted && !reasons.Contains(ForgeSidebarText.BusyMergeConflict()))
            {
                reasons.Add(ForgeSidebarText.BusyMergeConflict());
            }

            if (reasons.Count > 0)
            {
                lines.Add(root.Title + ": " + string.Join(", ", reasons));
            }
        }

        if (lines.Count > 0)
        {
            return string.Join("; ", lines);
        }

        return operating
            ? ForgeSidebarText.BusyWorkspaceOperating()
            : conflicted ? ForgeSidebarText.BusyMergeConflict() : null;
    }

    private string? SidebarSessionWorkspaceBlock(SidebarNode session) =>
        SidebarNodeHandingOver(session)
            ? ForgeSidebarText.BusyHandingOver()
            : SidebarOperatingKey(session.DirectoryKey)
                ? ForgeSidebarText.BusyWorkspaceOperating()
                : _sidebarConflictedDirectories.Contains(session.DirectoryKey)
                    ? ForgeSidebarText.BusyMergeConflict()
                    : null;



    private void RenderSidebarDialogs(Ui<Command> ui, ForgePalette p)
    {
        if (_sidebarDialog == SidebarDialogKind.None)
        {
            return;
        }

        if (_sidebarDialog == SidebarDialogKind.LinkWorkspace)
        {
            RenderSidebarLinkWorkspaceDialog(ui, p);
            return;
        }

        var title = _sidebarDialog switch
        {
            SidebarDialogKind.Message => _sidebarDialogTitle,
            SidebarDialogKind.ConfirmCloseProject => ForgeSidebarText.CloseConfirm(),
            SidebarDialogKind.ConfirmRemoveSession => ForgeSidebarText.RemoveSessionTitle(),
            SidebarDialogKind.ConfirmRemoveWorkspace => ForgeSidebarText.RemoveWorkspaceTitle(),
            SidebarDialogKind.ConfirmMerge or SidebarDialogKind.ConfirmRenameBranchUpstream or SidebarDialogKind.ConfirmLinkDetached
                or SidebarDialogKind.ConfirmPushFork or SidebarDialogKind.MergeConflictChoice or SidebarDialogKind.MergeOfferRemove => _sidebarDialogTitle,
            SidebarDialogKind.NewWorkspace => ForgeSidebarText.NewBranchTitle(),
            SidebarDialogKind.ForkWorkspace => ForgeSidebarText.ForkTitle(),
            SidebarDialogKind.RenameBranch => ForgeSidebarText.RenameBranchTitle(),
            SidebarDialogKind.RenameProject => ForgeSidebarText.RenameProjectTitle(),
            SidebarDialogKind.RenameSession => ForgeSidebarText.RenameSessionTitle(),
            SidebarDialogKind.PairProjectRemoteChoice => ForgeSidebarText.PairRemoteTitle(),
            SidebarDialogKind.PairProjectRemote or SidebarDialogKind.PairProjectRemoteName => _sidebarDialogTitle,
            SidebarDialogKind.PairProjectRemoteVisibility => ForgeSidebarText.PairRemoteVisibilityTitle(),
            _ => Loc.Instance["lifecycle.alreadyRunning.title"],
        };

        using (ui.BeginForgeDialog(
            title,
            CloseSidebarDialogCommand,
            ForgeIcons.Close,
            width: _sidebarDialog switch
            {
                SidebarDialogKind.NewWorkspace => 520f,
                SidebarDialogKind.ForkWorkspace or SidebarDialogKind.LinkWorkspace => 560f,
                _ => 460f,
            },
            id: "sidebar_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                if (_sidebarDialogMessage.Length > 0)
                {
                    ui.Text(_sidebarDialogMessage).FontSize(13f).TextColor(p.TextPrimary).Wrap();
                }

                if (_sidebarDialog == SidebarDialogKind.NewWorkspace)
                {
                    using (ui.Column().FillWidth().Gap(12f))
                    {
                        using (ui.Row().FillWidth().Gap(12f).ItemsCenter())
                        {
                            ui.Text(ForgeSidebarText.NewBranchBaseLabel()).FontSize(13f).TextColor(p.TextSecondary);
                            RenderSidebarWorkspaceBasePicker(ui, p);
                        }

                        using (ui.Column().FillWidth().Gap(4f))
                        {
                            ui.Text(ForgeSidebarText.NewBranchNameLabel()).FontSize(13f).TextColor(p.TextSecondary);
                            ui.ForgeTextField(
                                _sidebarDialogInput,
                                ForgeSidebarText.NewBranchNamePlaceholder(),
                                onChange: SidebarWorkspaceNameChangedCommand,
                                onSubmit: SubmitSidebarDialogCommand,
                                id: "sidebar_dialog_input");
                            if (_sidebarWorkspaceHint.Length > 0)
                            {
                                ui.Text(_sidebarWorkspaceHint).FontSize(10f).TextColor(p.StatusError).Wrap();
                            }
                        }

                        using (ui.Column().FillWidth().Gap(6f))
                        {
                            RenderSidebarDialogToggle(
                                ui,
                                p,
                                ForgeSidebarText.SparseOption(),
                                _sidebarSparseEnabled,
                                ToggleSidebarWorkspaceSparseCommand,
                                "sidebar_workspace_sparse");
                            if (_sidebarSparseEnabled)
                            {
                                using (ui.Column()
                                    .FillWidth()
                                    .MaxHeight(180f)
                                    .ScrollY()
                                    .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                                    .Pad(new Edges(20f, 0f, 0f, 0f))
                                    .Gap(2f))
                                {
                                    for (var i = 0; i < _sidebarSparseDirectories.Count; i++)
                                    {
                                        ui.ForgeCheckbox(
                                            _sidebarSparseDirectories[i],
                                            _sidebarSparseSelected[i],
                                            ToggleSidebarWorkspaceSparseDirectoryCommand(i),
                                            ForgeIcons.Check,
                                            id: _sidebarSparseIds[i]);
                                    }
                                }
                            }
                        }

                        RenderSidebarDialogToggle(
                            ui,
                            p,
                            ForgeSidebarText.NewBranchRootSession(),
                            _sidebarDialogCheck,
                            ToggleSidebarWorkspaceRootSessionCommand,
                            "sidebar_workspace_root_session");
                    }
                }
                else if (_sidebarDialog == SidebarDialogKind.ForkWorkspace)
                {
                    using (ui.Column().FillWidth().Gap(10f))
                    {
                        ui.Text(ForgeSidebarText.ForkBranchLabel()).FontSize(13f).TextColor(p.TextPrimary);
                        ui.ForgeTextField(
                            _sidebarDialogInput,
                            string.Empty,
                            disabled: _sidebarDialogBusy,
                            onSubmit: SubmitSidebarDialogCommand,
                            id: "sidebar_dialog_input");
                        if (_sidebarForkUncommitted > 0)
                        {
                            var count = _sidebarForkUncommitted.ToString(CultureInfo.InvariantCulture);
                            ui.Text(ForgeSidebarText.ForkUncommitted(count))
                                .FontSize(13f)
                                .TextColor(ColorF.FromRgb(0xFF8C00))
                                .Wrap();
                            ui.Text(ForgeSidebarText.ForkNotCarried(count))
                                .FontSize(13f)
                                .TextColor(p.TextPrimary)
                                .Opacity(0.8f)
                                .Wrap();
                        }

                        if (_sidebarForkSparse)
                        {
                            ui.Text(ForgeSidebarText.ForkSparse())
                                .FontSize(13f)
                                .TextColor(p.TextPrimary)
                                .Opacity(0.8f)
                                .Wrap();
                        }

                        ui.Text(ForgeSidebarText.ForkColdBuild())
                            .FontSize(13f)
                            .TextColor(p.TextPrimary)
                            .Opacity(0.8f)
                            .Wrap();
                        if (_sidebarDialogError.Length > 0)
                        {
                            ui.Text(_sidebarDialogError)
                                .FontSize(13f)
                                .TextColor(ColorF.FromRgb(0xCD5C5C))
                                .Wrap();
                        }

                        if (_sidebarDialogBusy)
                        {
                            ui.Text(ForgeSidebarText.ForkRunning()).FontSize(13f).TextColor(p.TextPrimary);
                        }
                    }
                }
                else
                {
                    if (_sidebarDialog is SidebarDialogKind.RenameBranch
                        or SidebarDialogKind.RenameProject
                        or SidebarDialogKind.RenameSession
                        or SidebarDialogKind.PairProjectRemote
                        or SidebarDialogKind.PairProjectRemoteName)
                    {
                        var placeholder = _sidebarDialog switch
                        {
                            _ => string.Empty,
                        };
                        ui.ForgeTextField(
                            _sidebarDialogInput,
                            placeholder,
                            onSubmit: SubmitSidebarDialogCommand,
                            id: "sidebar_dialog_input");
                    }

                    if (_sidebarDialog == SidebarDialogKind.ConfirmRemoveWorkspace
                        && _sidebarDialogBranchText.Length > 0)
                    {
                        RenderSidebarDialogToggle(
                            ui,
                            p,
                            _sidebarDialogCheckLabel,
                            _sidebarDialogCheck,
                            ToggleSidebarDialogCheckCommand,
                            "sidebar_remove_workspace_branch",
                            _sidebarDialogCheckDisabled);
                        if (_sidebarDialogCheckReason.Length > 0)
                        {
                            ui.Text(_sidebarDialogCheckReason)
                                .FontSize(10f)
                                .TextColor(p.StatusError)
                                .Wrap();
                        }
                    }

                    if (_sidebarDialogError.Length > 0)
                    {
                        ui.Text(_sidebarDialogError).FontSize(12f).TextColor(p.StatusError).Wrap();
                    }
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                if (_sidebarDialog == SidebarDialogKind.PairProjectRemoteChoice)
                {
                    ui.ForgeButton(ForgeSidebarText.PairRemoteCancel(), CloseSidebarDialogCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                    ui.ForgeButton(ForgeSidebarText.PairRemoteByGitHub(), PairRemoteChooseGitHubCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                    ui.ForgeButton(ForgeSidebarText.PairRemoteByUrl(), PairRemoteChooseUrlCommand, ForgeButtonTier.Primary, ForgeButtonSize.Compact);
                }
                else if (_sidebarDialog == SidebarDialogKind.PairProjectRemoteVisibility)
                {
                    ui.ForgeButton(ForgeSidebarText.PairRemoteCancel(), CloseSidebarDialogCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                    ui.ForgeButton(ForgeSidebarText.PairRemotePublic(), PairRemoteCreatePublicCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact);
                    ui.ForgeButton(ForgeSidebarText.PairRemotePrivate(), PairRemoteCreatePrivateCommand, ForgeButtonTier.Primary, ForgeButtonSize.Compact);
                }
                else
                {
                    if (_sidebarDialog != SidebarDialogKind.Message)
                    {
                        var cancelLabel = _sidebarDialogCancelLabel.Length > 0
                            ? _sidebarDialogCancelLabel
                            : ForgeSidebarText.DialogCancel();
                        var cancelCommand = _sidebarDialog == SidebarDialogKind.ForkWorkspace && _sidebarDialogBusy
                            ? CancelSidebarForkCommand
                            : CloseSidebarDialogCommand;
                        ui.ForgeButton(cancelLabel, cancelCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact, disabled: _sidebarDialogBusy && _sidebarDialog != SidebarDialogKind.ForkWorkspace);
                    }

                    var primary = _sidebarDialog switch
                    {
                        SidebarDialogKind.Message => ForgeSidebarText.DialogOk(),
                        SidebarDialogKind.ConfirmCloseProject => ForgeSidebarText.CloseConfirm(),
                        SidebarDialogKind.ConfirmRemoveSession => ForgeSidebarText.RemoveRemove(),
                        SidebarDialogKind.ConfirmRemoveWorkspace => _sidebarDialogPrimaryLabel.Length > 0
                            ? _sidebarDialogPrimaryLabel
                            : ForgeSidebarText.RemoveRemove(),
                        SidebarDialogKind.ConfirmLinkDetached => ForgeSidebarText.MenuLinkWorkspace(),
                        SidebarDialogKind.ConfirmMerge or SidebarDialogKind.ConfirmRenameBranchUpstream => _sidebarDialogTitle == ForgeSidebarText.RenameBranchTitle()
                            ? ForgeSidebarText.RenameBranchContinue()
                            : _sidebarDialogTitle,
                        SidebarDialogKind.ConfirmPushFork or SidebarDialogKind.MergeConflictChoice or SidebarDialogKind.MergeOfferRemove =>
                            _sidebarDialogPrimaryLabel.Length > 0 ? _sidebarDialogPrimaryLabel : ForgeSidebarText.DialogOk(),
                        SidebarDialogKind.NewWorkspace => ForgeSidebarText.NewBranchCreate(),
                        SidebarDialogKind.ForkWorkspace => ForgeSidebarText.ForkConfirm(),
                        SidebarDialogKind.RenameBranch or SidebarDialogKind.RenameProject or SidebarDialogKind.RenameSession => ForgeSidebarText.DialogOk(),
                        SidebarDialogKind.PairProjectRemote or SidebarDialogKind.PairProjectRemoteName => ForgeSidebarText.DialogOk(),
                        _ => ForgeSidebarText.DialogOk(),
                    };
                    var tier = _sidebarDialog is SidebarDialogKind.ConfirmCloseProject or SidebarDialogKind.ConfirmRemoveSession or SidebarDialogKind.ConfirmRemoveWorkspace
                        ? ForgeButtonTier.Danger
                        : ForgeButtonTier.Primary;
                    var primaryDisabled = _sidebarDialogBusy
                        || (_sidebarDialog == SidebarDialogKind.NewWorkspace && !SidebarWorkspaceCanConfirm());
                    ui.ForgeButton(primary, SidebarDialogPrimaryCommand, tier, ForgeButtonSize.Compact, disabled: primaryDisabled);
                }
            }
        }
    }

    private void RenderSidebarWorkspaceBasePicker(Ui<Command> ui, ForgePalette p)
    {
        var selectedName = _sidebarWorkspaceBranchIndex >= 0 && _sidebarWorkspaceBranchIndex < _sidebarWorkspaceBranches.Count
            ? _sidebarWorkspaceBranches[_sidebarWorkspaceBranchIndex].Name
            : ForgeSidebarText.NewBranchBasePlaceholder();
        using (ui.Row().ItemsCenter())
        {
            var trigger = ui.Row(id: "sidebar_workspace_base", role: Role.Button, label: selectedName)
                .MinHeight(26f)
                .Pad(new Edges(6f, 2f, 6f, 2f))
                .Radius(5f)
                .Fill(ColorF.Transparent)
                .Gap(5f)
                .ItemsCenter();
            trigger.HoverFill(p.IconButtonHover)
                .PressedFill(p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .Tooltip(selectedName)
                .OnClick(ToggleSidebarWorkspaceBranchMenuCommand);

            using (trigger)
            {
                ui.Icon(ForgeIcons.Branch).Size(14f).TextColor(p.TextPrimary).Decorative();
                ui.Text(selectedName).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextPrimary).Ellipsis();
                ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(p.TextPrimary).Decorative();
            }

            if (_sidebarBranchMenuOpen)
            {
                using (ui.ForgeFlyout(
                    DismissSidebarWorkspaceBranchMenuCommand,
                    PopupPlacement.Below,
                    minWidth: 260f,
                    maxWidth: 340f,
                    maxHeight: 420f,
                    scrollableItems: false,
                    id: "sidebar_workspace_branch_menu"))
                {
                    using (ui.Row().FillWidth().Pad(new Edges(8f, 6f, 8f, 2f)).ItemsCenter())
                    {
                        ui.Text(ForgeSidebarText.PickerPlaceholder())
                            .FontSize(ForgeMetrics.FontSizeBase)
                            .UiBold()
                            .TextColor(p.TextPrimary)
                            .Ellipsis()
                            .Grow();
                        ui.ForgeIconButton(
                            ForgeIcons.Refresh,
                            ForgeSidebarText.PickerReload(),
                            ReloadSidebarWorkspaceBranchesCommand,
                            size: ForgeIconButtonSize.Large,
                            usePrimaryInk: true,
                            tooltip: ForgeSidebarText.PickerReload(),
                            id: "sidebar_workspace_branch_reload");
                    }

                    using (ui.Column().FillWidth().Margin(new Edges(0f, 0f, 0f, 4f)))
                    {
                        ui.ForgeTextField(
                            _sidebarWorkspaceBranchSearch,
                            ForgeSidebarText.PickerSearch(),
                            leadingIcon: ForgeIcons.Search,
                            onChange: SidebarWorkspaceBranchSearchChangedCommand,
                            id: "sidebar_workspace_branch_search");
                    }

                    using (ui.BeginForgeFlyoutScrollArea(ForgeMetrics.MenuMaxHeight))
                    {
                        RenderSidebarBranchRows(ui, p);
                    }
                }
            }
        }
    }

    private void RenderSidebarBranchRows(Ui<Command> ui, ForgePalette p)
    {
        var filter = _sidebarWorkspaceBranchSearchText;
        var anyRemote = false;
        var anyLocal = false;
        var matches = 0;
        for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
        {
            var branch = _sidebarWorkspaceBranches[i];
            if (!BranchMatchesFilter(branch.Name, filter))
            {
                continue;
            }

            matches++;
            if (branch.IsRemote)
            {
                anyRemote = true;
            }
            else
            {
                anyLocal = true;
            }
        }

        if (_sidebarWorkspaceBranches.Count == 0)
        {
            ui.Text(ForgeSidebarText.PickerNone())
                .FontSize(10f)
                .TextColor(p.TextMuted)
                .Pad(new Edges(8f, 4f, 8f, 4f))
                .Wrap();
            return;
        }

        if (matches == 0)
        {
            ui.Text(ForgeSidebarText.PickerNoMatch())
                .FontSize(10f)
                .TextColor(p.TextMuted)
                .Pad(new Edges(8f, 4f, 8f, 4f))
                .Wrap();
            return;
        }

        if (anyRemote)
        {
            ui.ForgeMenuGroupHeader(ForgeSidebarText.PickerRemote());
            string? renderedRemote = null;
            for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
            {
                var branch = _sidebarWorkspaceBranches[i];
                if (!branch.IsRemote || !BranchMatchesFilter(branch.Name, filter))
                {
                    continue;
                }

                var remote = _sidebarWorkspaceBranchRemoteNames[i];
                if (renderedRemote is not null)
                {
                    // check whether this remote group was already emitted earlier
                    var seen = false;
                    for (var j = 0; j < i; j++)
                    {
                        if (_sidebarWorkspaceBranches[j].IsRemote
                            && string.Equals(_sidebarWorkspaceBranchRemoteNames[j], remote, StringComparison.Ordinal))
                        {
                            seen = true;
                            break;
                        }
                    }

                    if (seen)
                    {
                        continue;
                    }
                }

                renderedRemote = remote;
                ui.Text(remote, id: _sidebarWorkspaceRemoteHeaderIds[i])
                    .FontSize(10f)
                    .TextColor(p.TextSecondary)
                    .Ellipsis()
                    .Pad(new Edges(8f, 4f, 8f, 0f));
                for (var j = i; j < _sidebarWorkspaceBranches.Count; j++)
                {
                    if (!_sidebarWorkspaceBranches[j].IsRemote
                        || !string.Equals(_sidebarWorkspaceBranchRemoteNames[j], remote, StringComparison.Ordinal)
                        || !BranchMatchesFilter(_sidebarWorkspaceBranches[j].Name, filter))
                    {
                        continue;
                    }

                    RenderSidebarBranchRow(ui, p, j);
                }
            }
        }

        if (anyRemote)
        {
            using (ui.Row().FillWidth().Pad(new Edges(8f, 4f, 8f, 4f)))
            {
                ui.Box().FillWidth().Height(1f).Fill(p.Border);
            }
        }

        if (anyLocal)
        {
            ui.ForgeMenuGroupHeader(ForgeSidebarText.PickerLocal());
            for (var i = 0; i < _sidebarWorkspaceBranches.Count; i++)
            {
                var branch = _sidebarWorkspaceBranches[i];
                if (!branch.IsRemote && BranchMatchesFilter(branch.Name, filter))
                {
                    RenderSidebarBranchRow(ui, p, i);
                }
            }
        }
    }

    private static bool BranchMatchesFilter(string name, string filter) =>
        filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private void RenderSidebarBranchRow(Ui<Command> ui, ForgePalette p, int index)
    {
        var branch = _sidebarWorkspaceBranches[index];
        var selected = index == _sidebarWorkspaceBranchIndex;
        using (var row = ui.Row(id: _sidebarWorkspaceBranchRowIds[index], role: Role.MenuItem, label: branch.Name)
            .FillWidth()
            .MinHeight(ForgeMetrics.MenuRowMinHeight)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(selected ? p.SurfaceSelected : ColorF.Transparent)
            .HoverFill(selected ? p.SurfaceSelected : p.SurfaceHover)
            .PressedFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .OnClick(SelectSidebarWorkspaceBranchCommand(index)))
        {
            using (ui.Row().Width(18f).ItemsCenter().KeepSize())
            {
                if (selected)
                {
                    ui.Icon(ForgeIcons.Check).Size(12f).TextColor(p.BrandAction).Decorative();
                }
            }

            using (ui.Row().Width(18f).ItemsCenter().KeepSize())
            {
                ui.Icon(ForgeIcons.Branch).Size(13f).TextColor(p.TextMuted).Decorative();
            }

            ui.Text(_sidebarWorkspaceBranchShortNames[index])
                .FontSize(ForgeMetrics.FontSizeBase)
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f);
            if (branch.IsDefault)
            {
                ui.Text(ForgeSidebarText.PickerDefault())
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(p.TextMuted)
                    .Margin(new Edges(10f, 0f, 0f, 0f))
                    .KeepSize();
            }
        }
    }

    private static void RenderSidebarDialogToggle(
        Ui<Command> ui,
        ForgePalette p,
        string label,
        bool value,
        Command onClick,
        ElementId id,
        bool disabled = false)
    {
        var trackFill = disabled ? p.SurfaceSubtle : value ? p.BrandAction : p.SurfaceSubtle;
        var trackBorder = disabled ? p.Border : value ? p.BrandAction : p.BorderStrong;
        var thumbFill = disabled ? p.TextDisabled : value ? p.TextOnBrand : p.TextSecondary;
        var row = ui.Row(id: id, role: Role.Checkbox, label: label)
            .FillWidth()
            .MinHeight(24f)
            .Gap(10f)
            .ItemsCenter();
        if (disabled)
        {
            row.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            row.Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .OnClick(onClick);
        }

        using (row)
        {
            ui.Text(label).FontSize(13f).TextColor(disabled ? p.TextDisabled : p.TextPrimary).Grow();
            ui.Text(value ? ForgeSidebarText.NewBranchYes() : ForgeSidebarText.NewBranchNo())
                .FontSize(13f)
                .TextColor(disabled ? p.TextDisabled : p.TextSecondary)
                .KeepSize();
            using (ui.Row()
                .Width(38f)
                .Height(22f)
                .PadX(3f)
                .Radius(11f)
                .Fill(trackFill)
                .Border(1f, trackBorder)
                .ItemsCenter()
                .Justify(value ? Justify.End : Justify.Start))
            {
                ui.Box().Size(14f).Radius(7f).Fill(thumbFill).KeepSize();
            }
        }
    }

    private void RenderSidebarLinkWorkspaceDialog(Ui<Command> ui, ForgePalette p)
    {
        using (ui.BeginForgeDialog(
            ForgeSidebarText.LinkTitle(),
            CloseSidebarDialogCommand,
            ForgeIcons.Close,
            width: 560f,
            id: "sidebar_link_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(ForgeSidebarText.LinkMessage())
                    .FontSize(13f)
                    .TextColor(p.TextPrimary)
                    .Wrap();
                if (_sidebarLinkCandidates.Count == 0)
                {
                    ui.Text(ForgeSidebarText.LinkNone())
                        .FontSize(13f)
                        .TextColor(p.TextSecondary)
                        .Wrap();
                }
                else
                {
                    using (ui.Column()
                        .FillWidth()
                        .MaxHeight(360f)
                        .ScrollY()
                        .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                        .Gap(6f))
                    {
                        for (var i = 0; i < _sidebarLinkCandidates.Count; i++)
                        {
                            var candidate = _sidebarLinkCandidates[i];
                            ui.ForgeRadioOption(
                                _sidebarLinkCandidateLabels[i],
                                candidate.DisabledReason,
                                i == _sidebarLinkSelectedIndex,
                                SelectSidebarLinkCandidateCommand(i),
                                disabled: candidate.DisabledReason is not null,
                                id: _sidebarLinkCandidateIds[i]);
                        }
                    }
                }

                if (_sidebarDialogError.Length > 0)
                {
                    ui.Text(_sidebarDialogError).FontSize(12f).TextColor(p.StatusError).Wrap();
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(ForgeSidebarText.DialogCancel(), CloseSidebarDialogCommand, ForgeButtonTier.Flat, ForgeButtonSize.Compact, disabled: _sidebarDialogBusy);
                var canConfirm = _sidebarLinkSelectedIndex >= 0
                                 && _sidebarLinkSelectedIndex < _sidebarLinkCandidates.Count
                                 && _sidebarLinkCandidates[_sidebarLinkSelectedIndex].DisabledReason is null;
                ui.ForgeButton(ForgeSidebarText.DialogOk(), SidebarDialogPrimaryCommand, ForgeButtonTier.Primary, ForgeButtonSize.Compact, disabled: _sidebarDialogBusy || !canConfirm);
            }
        }
    }

    private static string[] BuildSidebarActionMenuIds()
    {
        var names = Enum.GetNames<SidebarAction>();
        var ids = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            ids[i] = "sidebar_menu_" + names[i];
        }

        return ids;
    }
}
