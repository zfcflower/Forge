using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;

namespace Forge.UI.Cushty;

/// <summary>
/// Four standard Forge button tiers (Flat, Outlined, Tinted, Primary) plus Danger,
/// mirrored from <c>Resources/Buttons.axaml</c>.
/// </summary>
public enum ForgeButtonTier
{
    Flat,
    Outlined,
    Tinted,
    Primary,
    Danger,
}

/// <summary>
/// Standard Forge button heights: Large (32px), Small (28px), and Compact (24px).
/// </summary>
public enum ForgeButtonSize
{
    Large,
    Small,
    Compact,
}

/// <summary>
/// Standard icon button square presets: Large (28/16), Medium (24/14), and Small (24/12).
/// </summary>
public enum ForgeIconButtonSize
{
    Large,
    Medium,
    Small,
}

/// <summary>
/// Reusable Forge button, icon button, and band-tab primitives enforcing zero style drift.
/// </summary>
public static class ForgeButtons
{
    public static Container<TMessage> ForgeButton<TMessage>(
        this Ui<TMessage> ui,
        string label,
        TMessage onClick,
        ForgeButtonTier tier = ForgeButtonTier.Outlined,
        ForgeButtonSize size = ForgeButtonSize.Small,
        VectorPath? leadingIcon = null,
        VectorPath? trailingIcon = null,
        bool disabled = false,
        bool fillWidth = false,
        string? tooltip = null,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var (height, padX, fontSize, iconSize) = ResolveSize(size);

        var (bg, hoverBg, pressedBg, border, hoverBorder, fg) = ResolveTierColors(p, tier);

        // Always reserve a 1px border (transparent for Flat) so hover/state transitions never shift layout.
        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(label) ? (ElementId?)null : label);
        var row = ui.Row(id: resolvedId, role: Role.Button, label: label)
            .MinWidth(ForgeMetrics.ButtonHeightCompact)
            .MinHeight(height)
            .PadX(padX)
            .Gap(6f)
            .Radius(ForgeMetrics.RadiusButton)
            .ItemsCenter()
            .Justify(Justify.Center)
            .Fill(bg)
            .Border(1f, border)
            .TextColor(fg)
            .Focusable(!disabled)
            .FocusRing(!disabled);

        if (fillWidth)
        {
            row.FillWidth();
        }

        if (disabled)
        {
            row.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(hoverBg)
                .PressedFill(pressedBg)
                .HoverBorder(1f, hoverBorder)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            row.Tooltip(tooltip);
        }

        // Explicitly bind fg on both Icons and Text so Dark/Light icon ink is always 100% identical to label ink.
        using (row)
        {
            if (leadingIcon is not null)
            {
                ui.Icon(leadingIcon).Size(iconSize).TextColor(fg).Decorative();
            }

            if (!string.IsNullOrEmpty(label))
            {
                ui.Text(label).FontSize(fontSize).TextColor(fg);
            }

            if (trailingIcon is not null)
            {
                ui.Icon(trailingIcon).Size(iconSize).TextColor(fg).Decorative();
            }
        }

        return row;
    }

    /// <summary>
    /// Borderless brand-ink text action matching the old <c>Button.link</c> style (medium-weight 12px label,
    /// 24px hit target so it stays accessible inside dense rows).
    /// </summary>
    public static void ForgeLinkButton<TMessage>(
        this Ui<TMessage> ui,
        string label,
        TMessage onClick,
        bool disabled = false,
        string? tooltip = null,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var fg = disabled
            ? p.IsDark ? p.BrandAction : p.TextDisabled
            : p.BrandAction;
        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(label) ? (ElementId?)null : label);
        var row = ui.Row(id: resolvedId, role: Role.Button, label: label)
            .MinWidth(ForgeMetrics.ButtonHeightCompact)
            .MinHeight(ForgeMetrics.ButtonHeightCompact)
            .PadX(ForgeMetrics.Space1)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .TextColor(fg)
            .ItemsCenter()
            .Focusable(!disabled)
            .FocusRing(!disabled);

        if (disabled)
        {
            row.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(p.IsDark ? ColorF.Transparent : p.SurfaceHover)
                .PressedFill(p.IsDark ? p.IconButtonHover : p.IconButtonPressed)
                .HoverTextColor(p.IsDark ? p.BrandAction : p.BrandHover)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            row.Tooltip(tooltip);
        }

        using (row)
        {
            ui.Text(label).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(fg);
        }
    }

    /// <summary>
    /// Borderless destructive text action sharing the link geometry (24px hit target, 4px horizontal padding).
    /// </summary>
    public static void ForgeDangerLinkButton<TMessage>(
        this Ui<TMessage> ui,
        string label,
        TMessage onClick,
        bool disabled = false,
        string? tooltip = null,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        var fg = disabled ? p.TextDisabled : p.StatusError;
        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(label) ? (ElementId?)null : label);
        var row = ui.Row(id: resolvedId, role: Role.Button, label: label)
            .MinWidth(ForgeMetrics.ButtonHeightCompact)
            .MinHeight(ForgeMetrics.ButtonHeightCompact)
            .PadX(ForgeMetrics.Space1)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .TextColor(fg)
            .ItemsCenter()
            .Focusable(!disabled)
            .FocusRing(!disabled);

        if (disabled)
        {
            row.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            row.HoverFill(p.SurfaceHover)
                .PressedFill(p.IsDark ? p.IconButtonHover : p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            row.Tooltip(tooltip);
        }

        using (row)
        {
            ui.Text(label).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(fg);
        }
    }

    public static Container<TMessage> ForgeIconButton<TMessage>(
        this Ui<TMessage> ui,
        VectorPath icon,
        string ariaLabel,
        TMessage onClick,
        ForgeIconButtonSize size = ForgeIconButtonSize.Medium,
        bool isAccent = false,
        bool isActive = false,
        bool isDanger = false,
        bool disabled = false,
        string? tooltip = null,
        ElementId? id = null,
        bool usePrimaryInk = false,
        bool keepsFocus = false)
        where TMessage : struct
    {
        var p = ui.Palette();
        var (boxSize, iconSize) = ResolveIconButtonSize(size);
        var fg = isDanger
            ? p.StatusError
            : isAccent
                ? p.BrandAction
                : isActive
                    ? p.BrandAction
                    : usePrimaryInk || p.IsDark
                        ? p.TextPrimary
                        : p.TextSecondary;

        var hoverFg = isDanger
            ? p.StatusError
            : isAccent || isActive
                ? p.BrandHover
                : p.TextPrimary;

        var bg = isActive ? p.BrandTint : ColorF.Transparent;

        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(ariaLabel) ? (ElementId?)null : ariaLabel);
        var box = ui.Row(id: resolvedId, role: Role.Button, label: ariaLabel)
            .Width(boxSize)
            .Height(boxSize)
            .Radius(ForgeMetrics.RadiusSm)
            .ItemsCenter()
            .Justify(Justify.Center)
            .Fill(bg)
            .TextColor(fg)
            .Focusable(!disabled)
            .FocusRing(!disabled);
        if (keepsFocus)
        {
            box.KeepsFocus();
        }

        if (disabled)
        {
            box.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
        }
        else
        {
            var hoverFill = isActive
                ? p.BrandTintHover
                : p.IconButtonHover;
            var pressedFill = isActive
                ? p.BrandTintStrong
                : p.IconButtonPressed;

            box.HoverFill(hoverFill)
                .PressedFill(pressedFill)
                .HoverTextColor(hoverFg)
                .Cursor(PointerCursor.Pointer)
                .OnClick(onClick);
        }

        var tip = string.IsNullOrEmpty(tooltip) ? ariaLabel : tooltip;
        if (!string.IsNullOrEmpty(tip))
        {
            box.Tooltip(tip);
        }

        using (box)
        {
            var iconView = ui.Icon(icon).Size(iconSize).TextColor(fg);
            if (!disabled)
            {
                iconView.HoverTextColor(hoverFg);
            }

            iconView.Decorative();
        }

        return box;
    }

    /// <summary>
    /// Band tab chip matching <c>ChromeStyles.axaml</c> (<c>Button.tab</c>): 24px chip inside a 28px band,
    /// reserving its 1px border at rest so hover/select causes zero layout shift.
    /// </summary>
    public static void ForgeBandTab<TMessage>(
        this Ui<TMessage> ui,
        string label,
        bool selected,
        TMessage onClick,
        int? count = null,
        string? tooltip = null,
        ElementId? id = null)
        where TMessage : struct
    {
        var p = ui.Palette();
        ElementId? resolvedId = id ?? (string.IsNullOrEmpty(label) ? (ElementId?)null : label);
        var row = ui.Row(id: resolvedId, role: Role.Tab, label: label)
            .MinWidth(ForgeMetrics.ButtonHeightCompact)
            .Height(ForgeMetrics.ButtonHeightCompact)
            .PadX(ForgeMetrics.Space2)
            .Gap(5f)
            .Radius(ForgeMetrics.RadiusButton)
            .ItemsCenter()
            .Justify(Justify.Center)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .OnClick(onClick);

        var selectedBorder = p.Border;
        if (selected)
        {
            row.Fill(p.CardBg)
                .Border(1f, selectedBorder)
                .Shadow(p.ShadowSm)
                .TextColor(p.BrandAction);
        }
        else
        {
            row.Fill(ColorF.Transparent)
                .Border(1f, ColorF.Transparent)
                .TextColor(p.TextMuted)
                .HoverFill(p.SurfaceHover)
                .HoverBorder(1f, selectedBorder)
                .HoverTextColor(p.TextPrimary)
                .PressedFill(p.IsDark ? p.IconButtonHover : p.IconButtonPressed);
        }

        if (!string.IsNullOrEmpty(tooltip))
        {
            row.Tooltip(tooltip);
        }

        using (row)
        {
            ui.Text(label).FontSize(ForgeMetrics.FontSizeSm);

            if (count.HasValue)
            {
                ui.ForgeCountBadge(count.Value, selected);
            }
        }
    }

    private static (float Height, float PadX, float FontSize, float IconSize) ResolveSize(ForgeButtonSize size) =>
        size switch
        {
            ForgeButtonSize.Large => (ForgeMetrics.ButtonHeightLarge, ForgeMetrics.Space3, ForgeMetrics.FontSizeMd, ForgeMetrics.IconGlyphSize),
            ForgeButtonSize.Compact => (ForgeMetrics.ButtonHeightCompact, ForgeMetrics.Space2, ForgeMetrics.FontSizeBase, ForgeMetrics.IconGlyphSize),
            _ => (ForgeMetrics.ButtonHeightSmall, ForgeMetrics.Space2, ForgeMetrics.FontSizeBase, ForgeMetrics.IconGlyphSize),
        };

    private static (float BoxSize, float IconSize) ResolveIconButtonSize(ForgeIconButtonSize size) =>
        size switch
        {
            ForgeIconButtonSize.Large => (ForgeMetrics.IconButtonBoxLarge, ForgeMetrics.IconButtonGlyphLarge),
            ForgeIconButtonSize.Small => (ForgeMetrics.IconButtonBoxSmall, ForgeMetrics.IconButtonGlyphSmall),
            _ => (ForgeMetrics.IconButtonBoxMedium, ForgeMetrics.IconButtonGlyphMedium),
        };

    private static (ColorF Bg, ColorF HoverBg, ColorF PressedBg, ColorF Border, ColorF HoverBorder, ColorF Fg)
        ResolveTierColors(ForgePalette p, ForgeButtonTier tier)
    {
        if (p.IsDark)
        {
            return tier switch
            {
                ForgeButtonTier.Flat => (
                    ColorF.Transparent,
                    p.SurfaceHover,
                    p.IconButtonHover,
                    ColorF.Transparent,
                    ColorF.Transparent,
                    p.TextSecondary),
                ForgeButtonTier.Tinted => (
                    p.BrandTint,
                    p.BrandTintHover,
                    p.BrandTintHover,
                    p.BrandInteractive,
                    p.BrandInteractive,
                    p.BrandAction),
                ForgeButtonTier.Primary => (
                    p.BrandFill,
                    p.BrandFillHover,
                    p.BrandFillPressed,
                    p.BrandFillEdge,
                    p.BrandFillEdge,
                    p.TextOnBrandFill),
                ForgeButtonTier.Danger => (
                    p.StatusErrorTint,
                    BlendColor(p.StatusErrorTint, p.StatusErrorEdge, 0.45f),
                    p.StatusErrorEdge,
                    p.StatusErrorEdge,
                    p.StatusError,
                    p.StatusError),
                _ => (
                    p.CardBg,
                    p.SurfaceHover,
                    p.IconButtonHover,
                    p.Border,
                    p.Border,
                    p.TextPrimary),
            };
        }

        return tier switch
        {
            ForgeButtonTier.Flat => (
                ColorF.Transparent,
                p.SurfaceHover,
                p.IconButtonPressed,
                ColorF.Transparent,
                ColorF.Transparent,
                p.TextSecondary),
            ForgeButtonTier.Tinted => (
                p.BrandTint,
                p.BrandTintHover,
                p.BrandTintStrong,
                p.BrandInteractive,
                p.BrandHover,
                p.BrandAction),
            ForgeButtonTier.Primary => (
                p.BrandFill,
                p.BrandFillHover,
                p.BrandFillPressed,
                p.BrandFillEdge,
                p.BrandFillEdge,
                p.TextOnBrandFill),
            ForgeButtonTier.Danger => (
                p.StatusErrorTint,
                BlendColor(p.StatusErrorTint, p.StatusErrorEdge, 0.45f),
                p.StatusErrorEdge,
                p.StatusErrorEdge,
                p.StatusError,
                p.StatusError),
            _ => (
                p.CardBg,
                p.SurfaceHover,
                p.IconButtonPressed,
                p.Border,
                p.BorderPressed,
                p.TextPrimary),
        };
    }

    private static ColorF BlendColor(ColorF a, ColorF b, float t) => new(
        a.R + ((b.R - a.R) * t),
        a.G + ((b.G - a.G) * t),
        a.B + ((b.B - a.B) * t),
        a.A + ((b.A - a.A) * t));
}
