using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Motion;
using CushtyUI.Platform;

using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// Leading icon tone for a Chrome-style Forge tab (1:1 <c>TabIconTone</c> in <c>TabHeaderView.cs</c>).
/// </summary>
public enum ForgeTabIconTone
{
    Default,
    Running,
    History,
}

/// <summary>
/// Immutable descriptor for one tab in <see cref="ForgeChromeTabs"/>.
/// </summary>
public readonly record struct ForgeChromeTabSpec<TMessage>(
    string Id,
    string Title,
    bool IsActive,
    TMessage OnSelect,
    VectorPath? Icon = null,
    ForgeTabIconTone IconTone = ForgeTabIconTone.Default,
    bool CanClose = true,
    bool IsDirty = false,
    TMessage? OnClose = default,
    TMessage? OnContextMenu = default,
    long? DragKey = null,
    string? Tooltip = null,
    string? CloseId = null) where TMessage : struct;

/// <summary>
/// True Chrome / Visual Studio style tab strip built natively on CushtyUI GPU primitives,
/// using zero-allocation <c>using</c> scopes so <c>Render()</c> allocates zero closures or per-frame strings.
/// Workbench chrome: 28 px title row, 25 px tabs standing on its bottom hairline,
/// active tabs with top-only rounded corners and 5 px outward bottom fillets, and a close box shown on the
/// selected tab and while the pointer is over an inactive one (its 16 px slot stays reserved so nothing shifts).
/// </summary>
public static class ForgeChromeTabs
{
    // Exact concentric annular quarter-ring (R_outer = 5, R_inner = 5 + 1 = 6, constant 1.0 px stroke thickness):
    // At x = 0 (left) / x = 6 (right), the stroke spans y = 5..6 so it meets the title bar's bottom hairline flush.
    // At y = 0, the stroke spans x = 5..6 (left) / x = 0..1 (right) so it meets the vertical 1 px tab wall flush.
    private const float FootViewBoxSize = ForgeMetrics.TabFootRadius + 1f;
    private const float TabStripTopPad = 3f;
    private const float TitleBarHeight = ForgeMetrics.TabHeight + TabStripTopPad;
    public const float StripHeight = TitleBarHeight;

    private const float TabPaddingX = 12f;
    private const float TabClosePad = 4f;
    private const float TabIconSize = 14f;
    private const float TabCloseGap = 5f;
    private const float TabHoverInsetX = 2f;
    private const float TabHoverInsetY = 2f;
    private const float TabSeparatorHeight = 14f;

    private static readonly VectorPath LeftFootFill = VectorPath.Parse(
        "M 0 6 L 0 5.5 C 3.0376 5.5 5.5 3.0376 5.5 0 L 6 0 L 6 6 Z",
        FootViewBoxSize);

    private static readonly VectorPath LeftFootStroke = VectorPath.Parse(
        "M 0 6 L 0 5 C 2.7614 5 5 2.7614 5 0 L 6 0 C 6 3.3137 3.3137 6 0 6 Z",
        FootViewBoxSize);

    private static readonly VectorPath RightFootFill = VectorPath.Parse(
        "M 6 6 L 6 5.5 C 2.9624 5.5 0.5 3.0376 0.5 0 L 0 0 L 0 6 Z",
        FootViewBoxSize);

    private static readonly VectorPath RightFootStroke = VectorPath.Parse(
        "M 6 6 L 6 5 C 3.2386 5 1 2.7614 1 0 L 0 0 C 0 3.3137 2.6863 6 6 6 Z",
        FootViewBoxSize);

    public readonly ref struct ChromeTabStripScope<TMessage> where TMessage : struct
    {
        private readonly Container<TMessage> _stripRow;
        private readonly Container<TMessage> _trailingRow;

        internal ChromeTabStripScope(
            Container<TMessage> stripRow,
            Container<TMessage> trailingRow)
        {
            _stripRow = stripRow;
            _trailingRow = trailingRow;
        }

        public void Dispose()
        {
            _trailingRow.Dispose();
            _stripRow.Dispose();
        }
    }

    /// <summary>
    /// Renders the Chrome-style tab lane and opens a trailing-actions row on the right edge.
    /// Any trailing icon buttons (and their anchored flyouts) placed inside the <c>using</c> block sit
    /// aligned on the right of the tab strip with a continuous bottom border.
    /// </summary>
    public static ChromeTabStripScope<TMessage> BeginForgeChromeTabStrip<TMessage>(
        this Ui<TMessage> ui,
        IReadOnlyList<ForgeChromeTabSpec<TMessage>> tabs,
        VectorPath closeIcon,
        string? stripLabel = null,
        TMessage? onDropTabLane = default,
        long? draggedTabKey = null,
        long? dragRegionKey = null,
        string? dropGapId = null,
        ElementId? id = null,
        ElementId? laneId = null,
        TMessage? onResize = default)
        where TMessage : struct
    {
        var p = ui.Palette();
        var stripHeight = TitleBarHeight;
        // 28 px panel title row: one bottom hairline spanning the full width; tabs stand on the last pixel of it,
        // and the active tab's CardBg fill covers the hairline under itself so it merges into the body below.
        var stripRowElement = ui.Row(id: id, role: Role.TabList, label: stripLabel ?? Loc.Instance["chrome.tabs.defaultLabel"])
            .MinHeight(stripHeight)
            .Height(stripHeight)
            .Fill(p.PanelTitleBar)
            .BorderBottom(1f, p.Border)
            .Gap(0f)
            .ItemsEnd();
        if (onResize.HasValue)
        {
            stripRowElement.OnResize(onResize.Value);
        }

        if (dragRegionKey.HasValue)
        {
            stripRowElement.Draggable(dragRegionKey.Value);
        }

        var stripRow = ui.Open(stripRowElement);

        var draggedIndex = -1;
        if (draggedTabKey.HasValue)
        {
            for (var i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].DragKey == draggedTabKey.Value)
                {
                    draggedIndex = i;
                    break;
                }
            }
        }

        // The 5 px lead-in gutter lives inside the scrolling lane so the first tab's outward left foot
        // (which extends 5 px past the tab's left edge) is not clipped by the lane's scroll bounds.
        var tabLane = (laneId.HasValue ? ui.Row(id: laneId.Value) : ui.Row())
            .Grow()
            .MinWidth(0f)
            .PadStart(5f)
            .Gap(0f)
            .ItemsEnd()
            .RovingFocus(Roving.Tabs)
            .ScrollX()
            .Scrollbars(0f, false);
        if (onResize.HasValue)
        {
            tabLane.OnScroll(onResize.Value);
        }

        if (dragRegionKey.HasValue)
        {
            tabLane.Draggable(dragRegionKey.Value);
        }

        var dropSlot = -1;
        if (onDropTabLane.HasValue)
        {
            tabLane.OnDrop(onDropTabLane.Value);
            if (draggedIndex >= 0)
            {
                tabLane.Animate(SpringSpec.Snappy);
                dropSlot = ui.DropSlot(onDropTabLane.Value, draggedIndex);
            }
        }

        var gapElementId = dropGapId ?? "chrome_tab_drop_gap";
        using (tabLane)
        {
            var renderedSlot = 0;
            var previousInactive = false;
            for (var i = 0; i < tabs.Count; i++)
            {
                if (i == draggedIndex && dropSlot >= 0)
                {
                    continue;
                }

                if (dropSlot >= 0 && renderedSlot == dropSlot)
                {
                    RenderTabDropPlaceholder(ui, p, gapElementId);
                    previousInactive = false;
                }

                var tab = tabs[i];
                RenderTabItem(
                    ui,
                    p,
                    tab,
                    closeIcon,
                    stripHeight,
                    showLeftSeparator: !tab.IsActive && previousInactive);
                previousInactive = !tab.IsActive;
                renderedSlot++;
            }

            if (dropSlot >= 0 && dropSlot >= renderedSlot)
            {
                RenderTabDropPlaceholder(ui, p, gapElementId);
            }

            // Fill remaining width inside the tab lane; keep Draggable on an inner child so tabLane's DropSlot
            // only counts real tab items.
            using (ui.Row()
                .Grow()
                .MinWidth(5f)
                .Height(stripHeight))
            {
                if (dragRegionKey.HasValue)
                {
                    ui.Box()
                        .FillWidth()
                        .FillHeight()
                        .Draggable(dragRegionKey.Value)
                        .Cursor(PointerCursor.Grab);
                }
            }
        }

        var trailing = ui.Row()
            .Height(stripHeight)
            .Pad(new Edges(0f, 0f, 4f, 0f))
            .Gap(ForgeMetrics.IconButtonGapMedium)
            .ItemsCenter();
        if (dragRegionKey.HasValue)
        {
            trailing.Draggable(dragRegionKey.Value).Cursor(PointerCursor.Grab);
        }

        var trailingRow = ui.Open(trailing);

        return new ChromeTabStripScope<TMessage>(stripRow, trailingRow);
    }

    private static void RenderTabDropPlaceholder<TMessage>(Ui<TMessage> ui, ForgePalette p, string dropGapId)
        where TMessage : struct
    {
        // Swap placeholder: translucent BrandTint + 1px BrandAction border,
        // flush with the Chrome tab baseline and subtle 2px corner radius.
        ui.DropGap(id: dropGapId)
            .Height(ForgeMetrics.TabHeight - 1f)
            .Radius(2f)
            .Fill(p.BrandTint)
            .Border(1f, p.BrandAction);
    }

    private static void RenderTabItem<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeChromeTabSpec<TMessage> tab,
        VectorPath closeIcon,
        float stripHeight,
        bool showLeftSeparator)
        where TMessage : struct
    {
        var iconColor = tab.IconTone switch
        {
            ForgeTabIconTone.Running => p.BrandAction,
            ForgeTabIconTone.History => p.TextMuted,
            _ => tab.IsActive ? p.TextPrimary : p.TextMuted,
        };

        var labelColor = tab.IsActive ? p.TextPrimary : p.TextMuted;

        // Attach Role.Tab, OnClick, and Draggable directly to itemWrap (direct child of tabLane)
        // so CushtyUI's Drag.Slot / ui.DropSlot detects midpoint crossings against every sibling tab
        // immediately while click (<4px) vs horizontal drag (>=4px) remains cleanly disambiguated.
        var itemWrap = ui.Row(id: tab.Id, label: tab.Title)
            .Height(stripHeight)
            .PadTop(TabStripTopPad)
            .ItemsEnd()
            .Gap(0f)
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .Role(Role.Tab, tab.IsActive)
            .OnClick(tab.OnSelect)
            .OnKey(Keys.Enter, tab.OnSelect)
            .OnKey(Keys.Space, tab.OnSelect);

        if (tab.CanClose && tab.OnClose.HasValue)
        {
            itemWrap.OnMiddleClick(tab.OnClose.Value);
            itemWrap.OnKey(Keys.Delete, tab.OnClose.Value);
        }

        if (tab.OnContextMenu.HasValue)
        {
            itemWrap.OnContextMenu(tab.OnContextMenu.Value);
        }

        if (tab.DragKey.HasValue)
        {
            // Both: horizontal travel reorders via Drag.Slot; vertical travel lets the strip owner detect a drag-out
            // float gesture (old PanelTabStrip dragged a tab out past the strip's height).
            itemWrap.Draggable(tab.DragKey.Value, DragAxis.Both);
        }

        if (!string.IsNullOrEmpty(tab.Tooltip))
        {
            itemWrap.Tooltip(tab.Tooltip);
        }

        using (itemWrap)
        {
            var tabShell = ui.Row()
                .Height(ForgeMetrics.TabHeight)
                .MinWidth(ForgeMetrics.TabMinWidth)
                .Justify(Justify.Center)
                .TextColor(labelColor);

            if (!tab.IsActive)
            {
                tabShell
                    .SharesHover()
                    .HoverTextColor(p.TextPrimary);
            }

            using (tabShell)
            {
                if (showLeftSeparator)
                {
                    ui.Box()
                        .Absolute(0f, (ForgeMetrics.TabHeight - TabSeparatorHeight) * 0.5f)
                        .Width(1f)
                        .Height(TabSeparatorHeight)
                        .Fill(p.BorderStrong)
                        .HitTest(false);
                }

                if (!tab.IsActive)
                {
                    using (ui.Row()
                        .Absolute(0f, 0f)
                        .FillWidth()
                        .FillHeight()
                        .Pad(new Edges(TabHoverInsetX, TabHoverInsetY, TabHoverInsetX, TabHoverInsetY)))
                    {
                        ui.Box()
                            .FillWidth()
                            .FillHeight()
                            .Radius(ForgeMetrics.RadiusButton)
                            .SharesHover()
                            .HoverFill(p.SurfaceHover)
                            .HitTest(false);
                    }
                }

                if (tab.IsActive)
                {
                    // Top cap: clip at (TabHeight - FootViewBoxSize) so only top-left/top-right 5px corners round
                    // and left/right 1px borders stop exactly at y = FootViewBoxSize above bottom, meeting LeftFootStroke/RightFootStroke.
                    using (ui.Column()
                        .Absolute(0f, 0f)
                        .FillWidth()
                        .Height(ForgeMetrics.TabHeight - FootViewBoxSize)
                        .Clip())
                    {
                        ui.Box()
                            .FillWidth()
                            .Height(ForgeMetrics.TabHeight)
                            .Fill(p.CardBg)
                            .Radius(ForgeMetrics.TabTopRadius)
                            .Border(new Edges(1f, 1f, 1f, 0f), p.Border);
                    }

                    // Bottom skirt: square CardBg bridge spanning the full 6px foot band between LeftFootFill and RightFootFill.
                    ui.Box()
                        .Absolute(0f, ForgeMetrics.TabHeight - FootViewBoxSize)
                        .FillWidth()
                        .Height(FootViewBoxSize)
                        .Fill(p.CardBg);
                }

                var closable = tab.CanClose && tab.OnClose.HasValue;
                var padRight = closable ? TabClosePad : TabPaddingX;
                using (ui.Row()
                    .Height(ForgeMetrics.TabHeight)
                    .Pad(new Edges(TabPaddingX, 0f, padRight, 0f))
                    .Gap(TabCloseGap)
                    .ItemsCenter())
                {
                    if (tab.Icon is not null)
                    {
                        var icon = ui.Icon(tab.Icon).Size(TabIconSize).TextColor(iconColor).Decorative();
                        if (!tab.IsActive && tab.IconTone == ForgeTabIconTone.Default)
                        {
                            icon.HoverTextColor(p.TextPrimary);
                        }
                    }

                    ui.Text(tab.Title)
                        .FontSize(ForgeMetrics.FontSizeBase)
                        .MaxWidth(ForgeMetrics.TabMaxLabelWidth)
                        .Ellipsis();

                    if (tab.IsDirty)
                    {
                        ui.Box().Size(6f).Radius(3f).Fill(p.BrandAction);
                    }

                    if (closable)
                    {
                        RenderCloseSlot(ui, p, tab, closeIcon);
                    }
                }
            }

            if (tab.IsActive)
            {
                // The two 5 px concave feet flare outward from the frame's bottom corners like the old
                // TabHeaderView silhouette; drawn last so they sit over the exposed title-bar hairline.
                RenderPinnedConcaveFoot(ui, p, LeftFootFill, LeftFootStroke, Align.Start);
                RenderPinnedConcaveFoot(ui, p, RightFootFill, RightFootStroke, Align.End);
            }
        }
    }

    private static void RenderCloseSlot<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        ForgeChromeTabSpec<TMessage> tab,
        VectorPath closeIcon)
        where TMessage : struct
    {
        // Reserved 24px square slot so selecting or hovering never shifts the label.
        using (var button = ui.Row(
                role: Role.Button,
                label: Loc.Instance["providers.acp.close"])
            .Size(ForgeMetrics.IconButtonBoxMedium)
            .Radius(ForgeMetrics.RadiusSm)
            .ItemsCenter()
            .JustifyCenter()
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .TextColor(p.TextSecondary)
            .HoverTextColor(p.TextPrimary)
            .HoverFill(p.IconButtonHover)
            .OnClick(tab.OnClose!.Value)
            .Tooltip(Loc.Instance["providers.acp.close"]))
        {
            if (!tab.IsActive)
            {
                button.ShowOnHover();
            }

            ui.Icon(closeIcon).Size(ForgeMetrics.IconButtonGlyphMedium).Decorative();
        }
    }

    private static void RenderPinnedConcaveFoot<TMessage>(
        Ui<TMessage> ui,
        ForgePalette p,
        VectorPath fillPath,
        VectorPath strokePath,
        Align horizontalAlign)
        where TMessage : struct
    {
        // Left foot extends 5 px past the left edge, right foot 5 px past the right edge, matching the old
        // outward fillet whose foot was painted 5 px outside the tab's rectangular slot.
        var dx = horizontalAlign == Align.Start ? -ForgeMetrics.TabFootRadius : ForgeMetrics.TabFootRadius;
        ui.Icon(fillPath)
            .Pin(horizontalAlign, Align.End, dx, 0f)
            .Size(FootViewBoxSize)
            .TextColor(p.CardBg)
            .Decorative();
        ui.Icon(strokePath)
            .Pin(horizontalAlign, Align.End, dx, 0f)
            .Size(FootViewBoxSize)
            .TextColor(p.Border)
            .Decorative();
    }
}
