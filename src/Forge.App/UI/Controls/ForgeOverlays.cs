using System.Numerics;
using System.Runtime.CompilerServices;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// Semantic status tone for Forge status pills and badges.
/// </summary>
public enum ForgeTone
{
    Neutral,
    Brand,
    Info,
    Success,
    Warning,
    Error,
    Unread,
    Warm,
}

/// <summary>
/// Unified Forge badges, status pills, symmetric flyout menus, context menu rows, and 1px-framed modal dialog scopes
/// matching the Forge design tokens.
/// </summary>
public static class ForgeOverlays
{
    private static readonly string[] SmallCounts = BuildSmallCounts();

    private static string[] BuildSmallCounts()
    {
        var values = new string[100];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return values;
    }

    /// <summary>
    /// Neutral count pill that flips to brand tint inside a selected band tab (1:1 <c>Border.count-badge</c>).
    /// Zero per-frame heap allocation for all counts.
    /// </summary>
    public static void ForgeCountBadge<TMessage>(
        this Ui<TMessage> ui,
        int count,
        bool insideSelected = false)
        where TMessage : struct
    {
        var p = ui.Palette();
        var bg = insideSelected ? p.BrandTint : p.CountBadge;
        var edge = insideSelected ? p.BrandTintBorder : ColorF.Transparent;
        var fg = insideSelected ? p.BrandAction : p.TextSecondary;

        using (ui.Row()
            .MinWidth(18f)
            .MinHeight(18f)
            .PadX(5f)
            .Radius(9f)
            .Fill(bg)
            .Border(1f, edge)
            .ItemsCenter()
            .Justify(Justify.Center))
        {
            if (count is >= 0 and < 100)
            {
                ui.Text(SmallCounts[count]).FontSize(10f).TextColor(fg);
            }
            else
            {
                ui.Text(ui.Format($"{count}")).FontSize(10f).TextColor(fg);
            }
        }
    }

    /// <summary>
    /// Tinted pill with matching semantic border and readable foreground (e.g. 运行中 / 已完成 / 失败 / 已停止).
    /// </summary>
    public static void ForgeStatusPill<TMessage>(
        this Ui<TMessage> ui,
        string text,
        ForgeTone tone = ForgeTone.Neutral,
        VectorPath? leadingIcon = null,
        bool showDot = false,
        bool bold = true)
        where TMessage : struct
    {
        var p = ui.Palette();
        var (bg, edge, fg) = ResolveToneColors(p, tone);

        using (ui.Row(id: text)
            .MinHeight(20f)
            .PadX(7f)
            .Gap(4f)
            .Radius(ForgeMetrics.RadiusPill)
            .Fill(bg)
            .Border(1f, edge)
            .ItemsCenter()
            .Justify(Justify.Center))
        {
            if (showDot)
            {
                ui.Box().Size(6f).Radius(3f).Fill(fg);
            }
            else if (leadingIcon is not null)
            {
                ui.Icon(leadingIcon).Size(11f).TextColor(fg).Decorative();
            }

            ui.Text(text).FontSize(10f).UiBold(bold).TextColor(fg);
        }
    }

    /// <summary>
    /// Quiet rounded badge matching the old <c>Border.group-badge</c> settings vocabulary: 4px corners,
    /// 6/1 padding and 10px secondary ink, with semantic tinted variants.
    /// </summary>
    public static void ForgeGroupBadge<TMessage>(
        this Ui<TMessage> ui,
        string text,
        ForgeTone tone = ForgeTone.Neutral,
        VectorPath? leadingIcon = null,
        bool showDot = false)
        where TMessage : struct
    {
        var p = ui.Palette();
        var (bg, edge, fg, bordered) = ResolveGroupBadgeColors(p, tone);

        var row = ui.Row(id: text)
            .Pad(new Edges(6f, 1f, 6f, 1f))
            .Gap(4f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(bg)
            .ItemsCenter()
            .Justify(Justify.Center);
        if (bordered)
        {
            row.Border(1f, edge);
        }

        using (row)
        {
            if (showDot)
            {
                ui.Box().Size(6f).Radius(3f).Fill(fg);
            }
            else if (leadingIcon is not null)
            {
                ui.Icon(leadingIcon).Size(10f).TextColor(fg).Decorative();
            }

            ui.Text(text).FontSize(10f).TextColor(fg);
        }
    }

    public readonly ref struct FlyoutScope<TMessage> where TMessage : struct
    {
        private readonly Container<TMessage> _popup;
        private readonly Container<TMessage> _scrollItems;
        private readonly bool _hasScrollItems;

        internal FlyoutScope(Container<TMessage> popup, Container<TMessage> scrollItems, bool hasScrollItems)
        {
            _popup = popup;
            _scrollItems = scrollItems;
            _hasScrollItems = hasScrollItems;
        }

        public void Dispose()
        {
            if (_hasScrollItems)
            {
                _scrollItems.Dispose();
            }

            _popup.Dispose();
        }
    }

    /// <summary>
    /// Opens a unified Forge flyout surface with strictly symmetric 4-side padding (<c>MenuPadding = 4px</c>)
    /// on the outer popup, while placing scrolling exclusively on the inner items content region with
    /// overlay scrollbars so the right margin always matches the left margin.
    /// </summary>
    public static FlyoutScope<TMessage> ForgeFlyout<TMessage>(
        this Ui<TMessage> ui,
        TMessage onDismiss,
        PopupPlacement placement = PopupPlacement.Below,
        float minWidth = 200f,
        float maxWidth = 360f,
        float maxHeight = ForgeMetrics.MenuMaxHeight,
        bool scrollableItems = true,
        ElementId? id = null,
        float itemGap = 2f,
        bool passThrough = false,
        RectF anchorBounds = default,
        Role? role = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var effectivePlacement = placement;
        if ((anchorBounds.Width > 0 || anchorBounds.Height > 0)
            && effectivePlacement is PopupPlacement.Below or PopupPlacement.BelowEnd
            && anchorBounds.Y + (anchorBounds.Height * 0.5f) > ui.Height * 0.6f)
        {
            // The composer sits against the bottom edge: its bottom-anchored flyout flips above the chip like the old
            // edge-aligned flyout. Choosing the side here keeps the point's gap exact in the flipped placement.
            effectivePlacement = effectivePlacement == PopupPlacement.BelowEnd ? PopupPlacement.AboveEnd : PopupPlacement.Above;
        }

        var popupSpec = ui.Popup(effectivePlacement, id: id)
            .MinWidth(minWidth)
            .MaxWidth(maxWidth)
            .Pad(ForgeMetrics.MenuPadding)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(ForgeMetrics.RadiusMd)
            .Shadow(p.ShadowPopover);
        if (anchorBounds.Width > 0 || anchorBounds.Height > 0)
        {
            // A point-placed popup lets an outside press go on to the element under it after OnDismiss runs, matching
            // the old overlay picker's click-through. A point has no built-in gap: Above places the popup's bottom at the
            // point, Below its top, so each point sits 4 px past the chip edge on the side it opens to.
            const float gap = 4f;
            var (x, y) = effectivePlacement switch
            {
                PopupPlacement.Above or PopupPlacement.AboveEnd =>
                    (effectivePlacement == PopupPlacement.AboveEnd ? anchorBounds.Right : anchorBounds.X, anchorBounds.Y - gap),
                PopupPlacement.Start => (anchorBounds.X - gap, anchorBounds.Y),
                PopupPlacement.End => (anchorBounds.Right + gap, anchorBounds.Y),
                _ => (effectivePlacement == PopupPlacement.BelowEnd ? anchorBounds.Right : anchorBounds.X, anchorBounds.Bottom + gap),
            };
            popupSpec.At(x, y);
        }

        popupSpec.OnDismiss(passThrough ? null : onDismiss);
        if (role is { } popupRole)
        {
            popupSpec.Role(popupRole);
        }

        if (!scrollableItems)
        {
            popupSpec.Gap(itemGap);
        }

        var popup = ui.Open(popupSpec);

        if (!scrollableItems)
        {
            return new FlyoutScope<TMessage>(popup, default, false);
        }

        // Scroll belongs strictly to the items content region; reserve=false keeps left/right margins strictly symmetric.
        var scrollItems = ui.Open(ui.Column()
            .FillWidth()
            .MaxHeight(maxHeight)
            .Gap(itemGap)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false));

        return new FlyoutScope<TMessage>(popup, scrollItems, true);
    }

    /// <summary>
    /// Opens a unified Forge right-click context menu positioned at <see cref="Ui{TMessage}.ContextPoint"/>,
    /// preserving CushtyUI's <c>MenuState</c> keyboard navigation, click-through outside dismissal, and
    /// <c>Role.Menu</c> semantics while applying Forge's surface tokens and symmetric inner scroll region.
    /// </summary>
    public static FlyoutScope<TMessage> ForgeContextMenu<TMessage>(
        this Ui<TMessage> ui,
        TMessage onDismiss,
        float minWidth = 188f,
        float maxWidth = 320f,
        float maxHeight = ForgeMetrics.MenuMaxHeight,
        bool scrollableItems = true,
        ElementId? id = null,
        float itemGap = 2f,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerMemberName] string callerMember = "")
        where TMessage : struct
    {
        var p = ui.Palette();
        var popup = ui.ContextMenu(id: id, callerFile: callerFile, callerLine: callerLine, callerMember: callerMember)
            .MinWidth(minWidth)
            .MaxWidth(maxWidth)
            .Pad(ForgeMetrics.MenuPadding)
            .Fill(p.CardBg)
            .Border(1f, p.Border)
            .Radius(ForgeMetrics.RadiusOverlay)
            .Shadow(p.ShadowPopover)
            .OnDismiss(onDismiss);

        if (!scrollableItems)
        {
            popup.Gap(itemGap);
            return new FlyoutScope<TMessage>(popup, default, false);
        }

        // Scroll belongs strictly to the items content region; reserve=false keeps left/right margins strictly symmetric.
        var scrollItems = ui.Open(ui.Column()
            .FillWidth()
            .MaxHeight(maxHeight)
            .Gap(itemGap)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false));

        return new FlyoutScope<TMessage>(popup, scrollItems, true);
    }

    /// <summary>
    /// Opens the scrollable items content region inside a flyout created with <c>scrollableItems: false</c>
    /// (e.g., when a fixed search box or header sits above the scrollable items).
    /// </summary>
    public static Container<TMessage> BeginForgeFlyoutScrollArea<TMessage>(
        this Ui<TMessage> ui,
        float maxHeight = ForgeMetrics.MenuMaxHeight)
        where TMessage : struct
    {
        return ui.Open(ui.Column()
            .FillWidth()
            .MaxHeight(maxHeight)
            .Gap(2f)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false));
    }

    public static void ForgeMenuGroupHeader<TMessage>(
        this Ui<TMessage> ui,
        string title,
        ElementId? id = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerMemberName] string callerMember = "")
        where TMessage : struct
    {
        var p = ui.Palette();
        using (ui.Row(id: id, callerFile: callerFile, callerLine: callerLine, callerMember: callerMember).FillWidth().Pad(new Edges(8f, 6f, 8f, 2f)).ItemsCenter())
        {
            ui.Text(title).FontSize(ForgeMetrics.FontSizeBase).UiBold().Bold().TextColor(p.TextPrimary).Ellipsis().Grow();
        }
    }

    public static void ForgeMenuDivider<TMessage>(
        this Ui<TMessage> ui,
        ElementId? id = null,
        [CallerFilePath] string callerFile = "",
        [CallerLineNumber] int callerLine = 0,
        [CallerMemberName] string callerMember = "")
        where TMessage : struct
    {
        var p = ui.Palette();
        using (ui.Row(id: id, callerFile: callerFile, callerLine: callerLine, callerMember: callerMember).FillWidth().Pad(new Edges(8f, 4f, 8f, 4f)))
        {
            ui.Box().FillWidth().Height(1f).Fill(p.DividerSubtle);
        }
    }

    /// <summary>
    /// Unified menu row (<c>MenuRowMinHeight = 28</c>, <c>MenuRowPadding = 8,3</c>).
    /// </summary>
    public static void ForgeMenuRow<TMessage>(
        this Ui<TMessage> ui,
        string label,
        TMessage onClick,
        VectorPath? icon = null,
        string? shortcut = null,
        bool isSelected = false,
        bool isDanger = false,
        bool disabled = false,
        VectorPath? checkIcon = null,
        string? subtitle = null,
        ElementId? id = null,
        bool isWarning = false,
        string? tooltip = null,
        bool? usable = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var fg = disabled
            ? p.TextDisabled
            : isDanger
                ? p.StatusError
                : isWarning
                    ? p.StatusWarning
                    : p.TextPrimary;

        var iconColor = disabled
            ? p.TextDisabled
            : isDanger
                ? p.StatusError
                : isWarning
                    ? p.StatusWarning
                    : isSelected
                        ? p.BrandAction
                        : p.TextSecondary;

        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(label) ? (ElementId?)null : label);
        var row = ui.Row(id: resolvedId, role: Role.MenuItem, label: label)
            .FillWidth()
            .MinHeight(ForgeMetrics.MenuRowMinHeight)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
            .ItemsCenter()
            .Focusable(!disabled)
            .FocusRing(!disabled);

        if (disabled)
        {
            row.Cursor(PointerCursor.Default);
            var disabledTooltip = !string.IsNullOrEmpty(tooltip) ? tooltip : subtitle;
            if (!string.IsNullOrEmpty(disabledTooltip))
            {
                row.Tooltip(disabledTooltip);
            }
            else
            {
                row.Disabled(true);
            }
        }
        else
        {
            row.HoverFill(isSelected ? p.SurfaceSelectedStrong : p.SurfaceHover)
                .PressedFill(p.IconButtonHover)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
            if (!string.IsNullOrEmpty(tooltip))
            {
                row.Tooltip(tooltip);
            }
        }

        using (row)
        {
            if (usable.HasValue)
            {
                using (ui.Row().Width(10f).ItemsCenter())
                {
                    if (usable.Value)
                    {
                        ui.Box().Size(7f).Radius(3.5f).Fill(p.StatusSuccess);
                    }
                }
            }

            if (icon is not null)
            {
                ui.Icon(icon).Size(ForgeMetrics.IconGlyphSize).TextColor(iconColor).Decorative();
            }
            else if (checkIcon is not null && isSelected)
            {
                ui.Icon(checkIcon).Size(ForgeMetrics.IconGlyphSize).TextColor(p.BrandAction).Decorative();
            }

            if (string.IsNullOrEmpty(subtitle))
            {
                ui.Text(label).FontSize(ForgeMetrics.FontSizeBase).TextColor(fg).Ellipsis().Grow();
            }
            else
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                {
                    ui.Text(label).FontSize(ForgeMetrics.FontSizeBase).TextColor(fg).Ellipsis();
                    ui.Text(subtitle).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted).Wrap();
                }
            }

            if (!string.IsNullOrEmpty(shortcut))
            {
                ui.Text(shortcut).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            }
        }
    }

    public readonly ref struct SubmenuRowScope<TMessage> where TMessage : struct
    {
        private readonly Container<TMessage> _row;

        internal SubmenuRowScope(Container<TMessage> row)
        {
            _row = row;
        }

        public void Dispose() => _row.Dispose();
    }

    /// <summary>
    /// A menu row that opens a submenu beside itself. Render the submenu's flyout inside the returned scope with
    /// <see cref="ForgeFlyout{TMessage}"/> and <see cref="PopupPlacement.End"/>.
    /// </summary>
    public static SubmenuRowScope<TMessage> ForgeMenuSubmenuRow<TMessage>(
        this Ui<TMessage> ui,
        string label,
        bool isOpen,
        TMessage onClick,
        VectorPath? icon = null,
        ElementId? id = null,
        bool disabled = false,
        PointerState? hoverState = null,
        TMessage hoverMessage = default)
        where TMessage : struct
    {
        var p = ui.Palette();
        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(label) ? (ElementId?)null : label);
        var row = ui.Row(id: resolvedId, role: Role.MenuItem, label: label)
            .FillWidth()
            .MinHeight(ForgeMetrics.MenuRowMinHeight)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Gap(8f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isOpen ? p.SurfaceSelected : ColorF.Transparent)
            .ItemsCenter()
            .Focusable(!disabled)
            .FocusRing(!disabled)
            .Expanded(isOpen);
        if (hoverState is not null)
        {
            row.OnPointerMove(hoverState, hoverMessage);
        }

        if (disabled)
        {
            row.Disabled(true).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(isOpen ? p.SurfaceSelectedStrong : p.SurfaceHover)
                .PressedFill(p.IconButtonHover)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
        }

        if (icon is not null)
        {
            ui.Icon(icon).Size(ForgeMetrics.IconGlyphSize).TextColor(isOpen ? p.BrandAction : p.TextSecondary).Decorative();
        }

        ui.Text(label)
            .FontSize(ForgeMetrics.FontSizeBase)
            .TextColor(disabled ? p.TextDisabled : p.TextPrimary)
            .Ellipsis()
            .Grow()
            .MinWidth(0f);
        ui.Icon(ForgeIcons.ChevronRight).Size(10f).TextColor(p.TextMuted).Decorative();
        return new SubmenuRowScope<TMessage>(row);
    }

    public readonly ref struct DialogScope<TMessage> where TMessage : struct
    {
        private readonly Ui<TMessage> _ui;
        private readonly Container<TMessage> _dialog;
        private readonly Container<TMessage> _column;

        internal DialogScope(Ui<TMessage> ui, Container<TMessage> dialog, Container<TMessage> column)
        {
            _ui = ui;
            _dialog = dialog;
            _column = column;
        }

        public void Dispose()
        {
            _column.Dispose();
            ForgeTextContextMenu.RenderInsideCurrentModal(_ui);
            _dialog.Dispose();
        }
    }

    private sealed class ForgeDialogDragHandle : PointerDrag
    {
        public Vector2 Offset;
        public Vector2 WindowSize = new(1024f, 768f);
        private Vector2 _startOffset;

        protected override bool OnDrag()
        {
            if (Phase == DragPhase.Down)
            {
                _startOffset = Offset;
                return false;
            }

            if (Phase != DragPhase.Move)
            {
                return false;
            }

            var maxX = MathF.Max(8f, WindowSize.X - Bounds.Width - 8f);
            var maxY = MathF.Max(8f, WindowSize.Y - Bounds.Height - 8f);
            var x = Math.Clamp(Bounds.X + _startOffset.X + Travel.X, 8f, maxX);
            var y = Math.Clamp(Bounds.Y + _startOffset.Y + Travel.Y, 8f, maxY);
            Offset = new Vector2(x - Bounds.X, y - Bounds.Y);
            Redraw();
            return false;
        }
    }

    private sealed class ForgeDialogState
    {
        public string Key = string.Empty;
        public readonly ForgeDialogDragHandle Drag = new();
    }

    private static readonly ConditionalWeakTable<object, ForgeDialogState> DialogStates = new();

    internal static void SetOverlayDragOffset(PointerDrag drag, Vector2 offset)
    {
        if (drag is ForgeDialogDragHandle handle)
        {
            handle.Offset = offset;
        }
    }

    internal static PointerDrag PrepareOverlayDrag(
        object owner,
        string key,
        float windowWidth,
        float windowHeight,
        out Vector2 offset)
    {
        var state = DialogStates.GetValue(owner, static _ => new ForgeDialogState());
        if (!string.Equals(state.Key, key, StringComparison.Ordinal))
        {
            state.Key = key;
            state.Drag.Offset = Vector2.Zero;
        }

        state.Drag.WindowSize = new Vector2(
            MathF.Max(1f, windowWidth),
            MathF.Max(1f, windowHeight));
        offset = state.Drag.Offset;
        return state.Drag;
    }

    /// <summary>
    /// Opens a unified Forge modal dialog frame with a visible 1px outer border: the 1px inset keeps the
    /// edge-to-edge header, body, and footer regions from painting over the shell border.
    /// </summary>
    public static DialogScope<TMessage> BeginForgeDialog<TMessage>(
        this Ui<TMessage> ui,
        string title,
        TMessage onDismiss,
        VectorPath closeIcon,
        string? subtitle = null,
        float width = 520f,
        ElementId? id = null,
        Action<Ui<TMessage>, ForgePalette>? headerActions = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var drag = PrepareOverlayDrag(ui, title, ui.Width, ui.Height, out var offset);
        var dialog = ui.Open(ui.Dialog(id: id, label: title)
            .Width(width)
            .Pad(1f)
            .Gap(0f)
            .Fill(p.CardBg)
            .Border(1f, p.BorderStrong)
            .Radius(ForgeMetrics.RadiusMd)
            .Shadow(p.ShadowMd)
            .Scrim(ColorF.Transparent)
            .Clip()
            .Translate(offset.X, offset.Y)
            .OnDismiss(onDismiss));

        var column = ui.Open(ui.Column().FillWidth().Gap(0f).Radius(ForgeMetrics.RadiusMd - 1f).Clip());

        // Dedicated edge-to-edge Header region, same height as the main window title bar, draggable inside the window.
        var barHeight = MathF.Max(ForgeMetrics.TitleBarHeight, ui.TitleBarHeight);
        using (ui.Row()
            .FillWidth()
            .Height(barHeight)
            .Fill(p.PanelTitleBar)
            .BorderBottom(1f, p.Border)
            .Pad(new Edges(14f, 0f, 14f, 0f))
            .Gap(ForgeMetrics.IconButtonGapMedium)
            .ItemsCenter()
            .OnDrag(drag, default))
        {
            using (ui.Column().Grow().MinWidth(0f).Gap(2f))
            {
                ui.Text(title).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                if (!string.IsNullOrEmpty(subtitle))
                {
                    ui.Text(subtitle).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }

            headerActions?.Invoke(ui, p);
            ui.ForgeIconButton(
                closeIcon,
                Loc.Instance["window.closeWindow"],
                onDismiss,
                size: ForgeIconButtonSize.Medium,
                tooltip: Loc.Instance["window.close"]);
        }

        return new DialogScope<TMessage>(ui, dialog, column);
    }

    public static Container<TMessage> BeginForgeDialogBody<TMessage>(
        this Ui<TMessage> ui,
        float maxBodyHeight = 460f)
        where TMessage : struct
    {
        var p = ui.Palette();
        return ui.Open(ui.Column()
            .FillWidth()
            .Fill(p.CardBg)
            .Pad(new Edges(18f, 16f, 18f, 16f))
            .Gap(12f)
            .MaxHeight(maxBodyHeight)
            .ScrollY()
            .Scrollbars(ForgeMetrics.ScrollBarSize, false));
    }

    public static Container<TMessage> BeginForgeDialogFooter<TMessage>(this Ui<TMessage> ui)
        where TMessage : struct
    {
        var p = ui.Palette();
        ui.Box().FillWidth().Height(1f).Fill(p.Border);
        return ui.Open(ui.Row()
            .FillWidth()
            .Fill(p.CardBg)
            .Pad(new Edges(16f, 12f, 16f, 12f))
            .Gap(8f)
            .ItemsCenter());
    }

    private static (ColorF Bg, ColorF Edge, ColorF Fg) ResolveToneColors(ForgePalette p, ForgeTone tone) => tone switch
    {
        ForgeTone.Brand => (p.BrandTint, p.BrandTintBorder, p.BrandAction),
        ForgeTone.Info => (p.BrandTint, p.BrandTintBorder, p.StatusInfo),
        ForgeTone.Success => (p.StatusSuccessTint, p.StatusSuccessEdge, p.StatusSuccess),
        ForgeTone.Warning => (p.StatusWarningTint, p.StatusWarningEdge, p.StatusWarning),
        ForgeTone.Error => (p.StatusErrorTint, p.StatusErrorEdge, p.StatusError),
        ForgeTone.Unread => (p.SurfaceSelected, p.StatusUnread, p.StatusUnread),
        ForgeTone.Warm => (p.StatusWarningTint, p.StatusWarningEdge, p.AccentWarm),
        _ => (p.CountBadge, p.Border, p.TextSecondary),
    };

    private static (ColorF Bg, ColorF Edge, ColorF Fg, bool Bordered) ResolveGroupBadgeColors(ForgePalette p, ForgeTone tone) => tone switch
    {
        ForgeTone.Brand => (p.BrandTint, ColorF.Transparent, p.BrandAction, false),
        ForgeTone.Info => (p.BrandTint, p.BrandTintBorder, p.StatusInfo, true),
        ForgeTone.Success => (p.StatusSuccessTint, p.StatusSuccessEdge, p.StatusSuccess, true),
        ForgeTone.Warning => (p.StatusWarningTint, p.StatusWarningEdge, p.StatusWarning, true),
        ForgeTone.Error => (p.StatusErrorTint, p.StatusErrorEdge, p.StatusError, true),
        ForgeTone.Unread => (p.SurfaceSelected, p.StatusUnread, p.StatusUnread, true),
        ForgeTone.Warm => (p.StatusWarningTint, p.StatusWarningEdge, p.AccentWarm, true),
        _ => (p.SurfaceSubtle, ColorF.Transparent, p.TextSecondary, false),
    };
}
