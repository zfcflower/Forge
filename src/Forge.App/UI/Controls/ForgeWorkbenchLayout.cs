using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Theme;

namespace Forge.App.UI.Controls;

/// <summary>
/// Reusable workbench layout chrome helpers: 1px hairline draggable splitters (turns theme accent on hover/drag),
/// panel band strips, sidebar session rows, inspector changed-file rows, and the bottom workbench status bar.
/// </summary>
public static class ForgeWorkbenchLayout
{
    /// <summary>
    /// Reserves the exact 1px layout gap between horizontally adjacent workbench regions.
    /// Pair with <see cref="ForgeVerticalSplitterOverlay{TMessage}"/> emitted last in the same parent container
    /// so the full 6px interactive hit band sits above both adjacent panes without widening the 1px seam.
    /// </summary>
    public static void ForgeVerticalSplitterGap<TMessage>(this Ui<TMessage> ui)
        where TMessage : struct
    {
        ui.Box().Width(1f).FillHeight().KeepSize();
    }

    /// <summary>
    /// Renders a true 6px-wide interactive vertical splitter overlay centered across a 1px region seam.
    /// Emit AFTER all sibling regions in the parent <c>Row</c> so neither adjacent pane steals pointer hits.
    /// Hovering anywhere within the 6px band highlights ONLY the exact centered 1px hairline in <c>BrandAction</c>.
    /// </summary>
    public static void ForgeVerticalSplitterOverlay<TMessage>(
        this Ui<TMessage> ui,
        PointerDrag drag,
        TMessage onDrag,
        ElementId id,
        Align horizontalAnchor,
        float seamOffsetFromEdge,
        string? label = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var ariaLabel = label ?? Loc.Instance["layout.resizeWidth"];
        // 1px seam sits at [seamOffset, seamOffset+1] from left (Start) or [W-seamOffset-1, W-seamOffset] from right (End).
        // The 6px hit band spans [seam - 2, seam + 4] with PadLeft(2f) placing the 1px hairline cleanly at [seam, seam + 1].
        var pinOffsetX = horizontalAnchor == Align.Start
            ? seamOffsetFromEdge - 2f
            : -(seamOffsetFromEdge - 3f);

        using (ui.Row(id: id, role: Role.Separator, label: ariaLabel)
            .Pin(horizontalAnchor, Align.Start, pinOffsetX, 0f)
            .Width(6f)
            .FillHeight()
            .Pad(new Edges(2f, 0f, 0f, 0f))
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeHorizontal)
            .OnDrag(drag, onDrag))
        {
            ui.Box()
                .Width(1f)
                .FillHeight()
                .Fill(drag.Held ? p.BrandAction : p.Border)
                .HoverFill(p.BrandAction)
                .PressedFill(p.BrandAction)
                .SharesHover();
        }
    }

    /// <summary>
    /// Reserves the exact 1px layout gap between vertically stacked workbench panes.
    /// Pair with <see cref="ForgeHorizontalSplitterOverlay{TMessage}"/> emitted last in the same parent container.
    /// </summary>
    public static void ForgeHorizontalSplitterGap<TMessage>(this Ui<TMessage> ui)
        where TMessage : struct
    {
        ui.Box().FillWidth().Height(1f).KeepSize();
    }

    /// <summary>
    /// Renders a true 6px-tall interactive horizontal splitter overlay centered across a 1px vertical seam.
    /// Emit AFTER both stacked panes in the parent <c>Column</c> so neither pane steals pointer hits.
    /// Hovering anywhere within the 6px band highlights ONLY the exact centered 1px hairline in <c>BrandAction</c>.
    /// </summary>
    public static void ForgeHorizontalSplitterOverlay<TMessage>(
        this Ui<TMessage> ui,
        PointerDrag drag,
        TMessage onDrag,
        ElementId id,
        Align verticalAnchor,
        float seamOffsetFromEdge,
        string? label = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var ariaLabel = label ?? Loc.Instance["layout.resizeHeight"];
        var pinOffsetY = verticalAnchor == Align.Start
            ? seamOffsetFromEdge - 2f
            : -(seamOffsetFromEdge - 3f);

        using (ui.Column(id: id, role: Role.Separator, label: ariaLabel)
            .Pin(Align.Start, verticalAnchor, 0f, pinOffsetY)
            .FillWidth()
            .Height(6f)
            .PadTop(2f)
            .Fill(ColorF.Transparent)
            .HoverFill(ColorF.Transparent)
            .Cursor(PointerCursor.ResizeVertical)
            .OnDrag(drag, onDrag))
        {
            ui.Box()
                .FillWidth()
                .Height(1f)
                .Fill(drag.Held ? p.BrandAction : p.Border)
                .HoverFill(p.BrandAction)
                .PressedFill(p.BrandAction)
                .SharesHover();
        }
    }

    /// <summary>
    /// Opens a standard 28px Forge panel band (<c>PanelBand</c>) with bottom hairline border,
    /// intended to host <see cref="ForgeButtons.ForgeBandTab{TMessage}"/> items and right-aligned actions.
    /// </summary>
    public static Container<TMessage> BeginForgeBandStrip<TMessage>(
        this Ui<TMessage> ui,
        string? ariaLabel = null,
        long? dragRegionKey = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var row = ui.Row(role: Role.TabList, label: ariaLabel ?? Loc.Instance["layout.panelSwitcher"])
            .MinHeight(ForgeMetrics.BandHeight)
            .Fill(p.PanelBand)
            .Pad(new Edges(6f, 2f, 6f, 2f))
            .Gap(4f)
            .ItemsCenter()
            .BorderBottom(1f, p.Border);

        if (dragRegionKey.HasValue)
        {
            row.Draggable(dragRegionKey.Value).Cursor(PointerCursor.Grab);
        }

        return ui.Open(row);
    }

    /// <summary>
    /// Renders a selectable sidebar session row with active highlight, running/unread dot,
    /// subtitle/time metadata, and zero per-frame string allocation.
    /// </summary>
    public static void ForgeSidebarSessionRow<TMessage>(
        this Ui<TMessage> ui,
        string id,
        string title,
        string subtitle,
        string timeText,
        bool isSelected,
        bool isRunning,
        bool hasUnread,
        TMessage onClick)
        where TMessage : struct
    {
        var p = ui.Palette();
        var bg = isSelected ? p.SurfaceSelected : ColorF.Transparent;
        var hoverBg = isSelected ? p.SurfaceSelectedStrong : p.SurfaceHover;
        var edge = isSelected ? p.BrandTintBorder : ColorF.Transparent;

        using (ui.Column(id: id, role: Role.Button, label: title)
            .FillWidth()
            .Pad(new Edges(8f, 6f, 8f, 6f))
            .Gap(3f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(bg)
            .Border(1f, edge)
            .HoverFill(hoverBg)
            .PressedFill(p.IconButtonHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .OnClick(onClick))
        {
            using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
            {
                if (isRunning)
                {
                    ui.Box().Size(7f).Radius(4f).Fill(p.BrandAction);
                }
                else if (hasUnread)
                {
                    ui.Box().Size(7f).Radius(4f).Fill(p.StatusUnread);
                }
                else
                {
                    ui.Icon(ForgeIcons.Chat).Size(12f).TextColor(isSelected ? p.BrandAction : p.TextMuted).Decorative();
                }

                ui.Text(title)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .UiBold(isSelected)
                    .TextColor(isSelected ? p.TextPrimary : p.TextSecondary)
                    .Ellipsis()
                    .Grow()
                    .MinWidth(0f);

                if (!string.IsNullOrEmpty(timeText))
                {
                    ui.Text(timeText).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
                }
            }

            if (!string.IsNullOrEmpty(subtitle))
            {
                ui.Text(subtitle)
                    .FontSize(ForgeMetrics.FontSizeXs)
                    .TextColor(p.TextMuted)
                    .Ellipsis();
            }
        }
    }

    /// <summary>
    /// Renders a changed-file row inside the Right Inspector with monospace path and diff add/remove badges.
    /// </summary>
    public static void ForgeChangedFileRow<TMessage>(
        this Ui<TMessage> ui,
        string id,
        string filePath,
        string addedText,
        string removedText,
        string statusCode,
        bool isSelected,
        TMessage onClick)
        where TMessage : struct
    {
        var p = ui.Palette();
        var statusColor = statusCode switch
        {
            "A" => p.StatusSuccess,
            "D" => p.StatusError,
            _ => p.StatusWarning,
        };

        using (ui.Row(id: id, role: Role.Button, label: filePath)
            .FillWidth()
            .MinHeight(26f)
            .Pad(new Edges(8f, 3f, 8f, 3f))
            .Gap(6f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(isSelected ? p.SurfaceSelected : ColorF.Transparent)
            .HoverFill(p.SurfaceHover)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .OnClick(onClick))
        {
            ui.Text(statusCode).Font(ForgeFonts.CodeBold).FontSize(ForgeMetrics.FontSizeXs).TextColor(statusColor);
            ui.Text(filePath)
                .Font(ForgeFonts.Code)
                .FontSize(ForgeMetrics.FontSizeXs)
                .TextColor(p.TextPrimary)
                .Ellipsis()
                .Grow()
                .MinWidth(0f);

            if (!string.IsNullOrEmpty(addedText))
            {
                ui.Text(addedText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.StatusSuccess);
            }

            if (!string.IsNullOrEmpty(removedText))
            {
                ui.Text(removedText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.StatusError);
            }
        }
    }

    /// <summary>
    /// Renders the 24px bottom workbench status bar with Git branch, workspace summary, and live telemetry.
    /// </summary>
    public static void ForgeWorkbenchStatusBar<TMessage>(
        this Ui<TMessage> ui,
        string branchName,
        string workspaceSummary,
        string statusMessage,
        string telemetrySummary)
        where TMessage : struct
    {
        var p = ui.Palette();

        using (ui.Row()
            .FillWidth()
            .Height(24f)
            .PadX(10f)
            .Gap(12f)
            .Fill(p.PanelTitleBar)
            .BorderTop(1f, p.Border)
            .ItemsCenter())
        {
            using (ui.Row().Gap(4f).ItemsCenter())
            {
                ui.Icon(ForgeIcons.Branch).Size(12f).TextColor(p.BrandAction).Decorative();
                ui.Text(branchName).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextPrimary);
            }

            ui.Box().Width(1f).Height(12f).Fill(p.DividerSubtle);
            ui.Text(workspaceSummary).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextSecondary);

            if (!string.IsNullOrEmpty(statusMessage))
            {
                ui.Box().Width(1f).Height(12f).Fill(p.DividerSubtle);
                ui.Text(statusMessage).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.BrandAction).Ellipsis().Grow().MinWidth(0f);
            }
            else
            {
                ui.Spacer();
            }

            if (!string.IsNullOrEmpty(telemetrySummary))
            {
                ui.Text(telemetrySummary).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSize2xs).TextColor(p.TextMuted);
            }
        }
    }
}
