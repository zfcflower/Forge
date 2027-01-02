using System.Runtime.CompilerServices;
using CushtyUI;

namespace Forge.App.UI.Theme;

/// <summary>
/// Step family categories for the 13 duration bar families.
/// </summary>
public enum ForgeStepFamily
{
    Thinking,
    Script,
    Files,
    Retrieval,
    Edit,
    Delete,
    Execute,
    Web,
    Git,
    Session,
    Agents,
    Extensions,
    Other,
}

/// <summary>
/// Single source of truth for all Forge geometry, typography, spacing, radius, and timeline constants
/// used by the Forge UI.
/// </summary>
public static class ForgeMetrics
{
    // Typography scale — unified 4-step ladder: 15px / 14px / 13px / 12px.
    // Badges, chips and other small annotations render at 10px as literals (below this ladder).
    public const float FontSize2xs = 12f;
    public const float FontSizeXs = 12f;
    public const float FontSizeSm = 12f;
    public const float FontSizeBase = 13f;
    public const float FontSizeMd = 14f;
    public const float FontSizeLg = 15f;
    public const float FontSizeXl = 15f;
    public const float DefaultCodeFontSizePx = 13f;
    public static float FontSizeCode { get; private set; } = DefaultCodeFontSizePx;
    public const float FontSizeWordmark = 15f;

    internal static bool SetCodeFontSize(double size)
    {
        var clamped = (float)Math.Clamp(size, 9d, 28d);
        if (MathF.Abs(FontSizeCode - clamped) < 0.001f)
        {
            return false;
        }

        FontSizeCode = clamped;
        return true;
    }

    // Spacing ramp
    public const float Space1 = 4f;
    public const float Space2 = 8f;
    public const float Space3 = 12f;
    public const float Space4 = 16f;
    public const float Space5 = 20f;
    public const float Space6 = 24f;

    // Corner radii
    public const float RadiusControl = 3f;
    public const float RadiusOverlay = 3f;
    public const float RadiusSm = 4f;
    public const float RadiusButton = 5f;
    public const float RadiusMd = 8f;
    public const float RadiusLg = 12f;
    public const float RadiusPill = 999f;

    // Control heights
    public const float ButtonHeightLarge = 32f;
    public const float ButtonHeightSmall = 28f;
    public const float ButtonHeightCompact = 24f;
    public const float FieldMinHeight = 28f;
    public const float SegmentHeight = 28f;
    public const float BandHeight = 28f;
    public const float TitleBarHeight = 40f;
    public const float PanelHeaderHeight = 28f;
    // Icon button system: only three square combinations.
    // Large: 28px box / 16px glyph / 4px gap, Medium: 24px box / 14px glyph / 3px gap,
    // Small: 24px box / 12px glyph / 2px gap.
    public const float IconButtonBoxLarge = 28f;
    public const float IconButtonGlyphLarge = 16f;
    public const float IconButtonGapLarge = 4f;
    public const float IconButtonBoxMedium = 24f;
    public const float IconButtonGlyphMedium = 14f;
    public const float IconButtonGapMedium = 3f;
    public const float IconButtonBoxSmall = 24f;
    public const float IconButtonGlyphSmall = 12f;
    public const float IconButtonGapSmall = 2f;
    public const float IconGlyphSize = IconButtonGlyphMedium;

    // Flyout & context menu geometry
    public const float MenuPadding = 4f;
    public const float MenuRowMinHeight = 28f;
    public const float MenuMaxHeight = 360f;
    public const float MenuMaxHeightCompact = 220f;
    public const float ScrollBarSize = 6f;

    // Chrome / VS-style tab geometry
    public const float TabHeight = 25f;
    public const float TabMinWidth = 64f;
    public const float TabMaxLabelWidth = 180f;
    public const float TabTopRadius = 5f;
    public const float TabFootRadius = 5f;

    // Transcript timeline geometry (W13 single source)
    public const float TimelineGutterWidth = 26f;
    public const float TimelineNodeSize = 14f;
    public const float TimelineNodeTopGap = 6f;
    public const float TimelineAxisWidth = 1f;
    public const float TranscriptRailMargin = 8f;
    public const float ChatTranscriptPadding = 12f;
    public const float ChatComposerMargin = 12f;
}

/// <summary>
/// Shadow elevation presets (<c>ShadowSm</c>.. <c>ShadowPopover</c>).
/// </summary>
public static class ForgeShadows
{
    public static readonly BoxShadow SmLight = new(0f, 1f, 2f, new ColorF(0f, 0f, 0f, 0.125f));
    public static readonly BoxShadow StickyLight = new(0f, 8f, 18f, new ColorF(0f, 0f, 0f, 0.18f));
    public static readonly BoxShadow MdLight = new(0f, 8f, 24f, new ColorF(0f, 0f, 0f, 0.20f));
    public static readonly BoxShadow CardLight = new(0f, 4f, 16f, new ColorF(0f, 0f, 0f, 0.14f));
    public static readonly BoxShadow PopoverLight = new(0f, 10f, 30f, new ColorF(0f, 0f, 0f, 0.22f));

    public static readonly BoxShadow SmDark = new(0f, 1f, 2f, new ColorF(0f, 0f, 0f, 0x20 / 255f), 0f);
    public static readonly BoxShadow StickyDark = new(0f, 8f, 18f, new ColorF(0f, 0f, 0f, 0x2E / 255f), -4f);
    public static readonly BoxShadow MdDark = new(0f, 8f, 24f, new ColorF(0f, 0f, 0f, 0x33 / 255f), -8f);
    public static readonly BoxShadow CardDark = new(0f, 4f, 16f, new ColorF(0f, 0f, 0f, 0x40 / 255f), 0f);
    public static readonly BoxShadow PopoverDark = new(0f, 10f, 30f, new ColorF(0f, 0f, 0f, 0x3A / 255f), 0f);
}

/// <summary>
/// Complete Forge semantic color palette.
/// for both Light and Dark themes, stored on <see cref="global::CushtyUI.Theme.AppColors"/>.
/// </summary>
public record ForgePalette
{
    public required bool IsDark { get; init; }

    // Brand
    public required ColorF BrandPrimary { get; init; }
    public required ColorF BrandInteractive { get; init; }
    public required ColorF BrandAction { get; init; }
    public required ColorF BrandHover { get; init; }
    public required ColorF BrandPressed { get; init; }
    public required ColorF BrandFill { get; init; }
    public required ColorF BrandFillEdge { get; init; }
    public required ColorF BrandFillHover { get; init; }
    public required ColorF BrandFillPressed { get; init; }
    public required ColorF TextOnBrandFill { get; init; }
    public required ColorF BrandSoft { get; init; }
    public required ColorF OnBrandSoft { get; init; }
    public required ColorF BrandTint { get; init; }
    public required ColorF BrandTintStrong { get; init; }
    public required ColorF BrandTintHover { get; init; }
    public required ColorF BrandTintBorder { get; init; }
    public required ColorF BrandDisplay { get; init; }
    public required ColorF CardMuted { get; init; }
    public required ColorF TextOnBrand { get; init; }

    // Surfaces
    public required ColorF WindowBg { get; init; }
    public required ColorF SidebarBg { get; init; }
    public required ColorF PanelTitleBar { get; init; }
    public required ColorF CardBg { get; init; }
    public required ColorF AssistantCard { get; init; }
    public required ColorF SurfaceSubtle { get; init; }
    public required ColorF PanelBand { get; init; }
    public required ColorF SurfaceHover { get; init; }
    public required ColorF SurfaceSelected { get; init; }
    public required ColorF SurfaceSelectedStrong { get; init; }
    public required ColorF SurfaceInput { get; init; }
    public required ColorF SurfaceInputDisabled { get; init; }
    public required ColorF CountBadge { get; init; }

    // Borders & Interactive Chrome
    public required ColorF Border { get; init; }
    public required ColorF BorderStrong { get; init; }
    public required ColorF BorderPressed { get; init; }
    public required ColorF DividerSubtle { get; init; }
    public required ColorF FieldEdge { get; init; }
    public required ColorF FocusRing { get; init; }
    public required ColorF SelectionBackground { get; init; }
    public required ColorF RegionSelectionFill { get; init; }
    public required ColorF RegionSelectionBorder { get; init; }
    public required ColorF DockIndicatorIdle { get; init; }
    public required ColorF IconButtonHover { get; init; }
    public required ColorF IconButtonPressed { get; init; }
    public required ColorF BackdropScrim { get; init; }

    // Scrollbar
    public required ColorF ScrollBarThumb { get; init; }
    public required ColorF ScrollBarThumbHover { get; init; }
    public required ColorF ScrollBarThumbPressed { get; init; }

    // Text
    public required ColorF TextPrimary { get; init; }
    public required ColorF TextSecondary { get; init; }
    public required ColorF TextMuted { get; init; }
    public required ColorF TextDisabled { get; init; }

    // Status & Semantic
    public required ColorF StatusSuccess { get; init; }
    public required ColorF StatusSuccessTint { get; init; }
    public required ColorF StatusSuccessEdge { get; init; }
    public required ColorF StatusWarning { get; init; }
    public required ColorF StatusWarningTint { get; init; }
    public required ColorF StatusWarningEdge { get; init; }
    public required ColorF StatusError { get; init; }
    public required ColorF StatusErrorTint { get; init; }
    public required ColorF StatusErrorEdge { get; init; }
    public required ColorF StatusInfo { get; init; }
    public required ColorF StatusUnread { get; init; }
    public required ColorF AccentWarm { get; init; }

    // Diff & Editor
    public required ColorF DiffAdd { get; init; }
    public required ColorF DiffRemove { get; init; }
    public required ColorF DiffHunk { get; init; }
    public required ColorF ErrorBubble { get; init; }
    public required ColorF EditorSearchResult { get; init; }
    public required ColorF SegmentErrorEdge { get; init; }

    // Syntax Highlighting
    public required ColorF SyntaxKeyword { get; init; }
    public required ColorF SyntaxString { get; init; }
    public required ColorF SyntaxComment { get; init; }
    public required ColorF SyntaxNumber { get; init; }
    public required ColorF SyntaxType { get; init; }
    public required ColorF SyntaxFunction { get; init; }
    public required ColorF SyntaxVariable { get; init; }
    public required ColorF SyntaxPreprocessor { get; init; }

    // Theme-matched shadows
    public BoxShadow ShadowSm => IsDark ? ForgeShadows.SmDark : ForgeShadows.SmLight;
    public BoxShadow ShadowSticky => IsDark ? ForgeShadows.StickyDark : ForgeShadows.StickyLight;
    public BoxShadow ShadowMd => IsDark ? ForgeShadows.MdDark : ForgeShadows.MdLight;
    public BoxShadow ShadowCard => IsDark ? ForgeShadows.CardDark : ForgeShadows.CardLight;
    public BoxShadow ShadowPopover => IsDark ? ForgeShadows.PopoverDark : ForgeShadows.PopoverLight;

    public (ColorF Fill, ColorF Edge, ColorF Ink) GetSegmentColorsForTheme(ForgeStepFamily family) =>
        GetSegmentColors(family, IsDark);

    public static (ColorF Fill, ColorF Edge, ColorF Ink) GetSegmentColors(ForgeStepFamily family, bool isDark = false)
    {
        if (isDark)
        {
            return family switch
            {
                ForgeStepFamily.Thinking => (ColorF.FromRgb(0x8957E5), ColorF.FromRgb(0xB594F5), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Script => (ColorF.FromRgb(0x2F3B47), ColorF.FromRgb(0x70879E), ColorF.FromRgb(0xE6EDF3)),
                ForgeStepFamily.Files => (ColorF.FromRgb(0x2175D5), ColorF.FromRgb(0x66A8F5), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Retrieval => (ColorF.FromRgb(0x15864D), ColorF.FromRgb(0x4EC987), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Edit => (ColorF.FromRgb(0xB53068), ColorF.FromRgb(0xE874A3), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Delete => (ColorF.FromRgb(0xA63232), ColorF.FromRgb(0xE07070), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Execute => (ColorF.FromRgb(0x4B52C8), ColorF.FromRgb(0x8890ED), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Web => (ColorF.FromRgb(0x16818D), ColorF.FromRgb(0x52C7D4), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Git => (ColorF.FromRgb(0xC5510F), ColorF.FromRgb(0xF09056), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Session => (ColorF.FromRgb(0x9C6C18), ColorF.FromRgb(0xDBA94F), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Agents => (ColorF.FromRgb(0xCA1FCA), ColorF.FromRgb(0xF075F0), ColorF.FromRgb(0xFFFFFF)),
                ForgeStepFamily.Extensions => (ColorF.FromRgb(0x4F8214), ColorF.FromRgb(0x8CC44B), ColorF.FromRgb(0xFFFFFF)),
                _ => (ColorF.FromRgb(0x5B6672), ColorF.FromRgb(0x99A7B5), ColorF.FromRgb(0xFFFFFF)),
            };
        }

        return family switch
        {
            ForgeStepFamily.Thinking => (ColorF.FromRgb(0x8957E5), ColorF.FromRgb(0x6E40C9), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Script => (ColorF.FromRgb(0x2F3B47), ColorF.FromRgb(0x1D262E), ColorF.FromRgb(0xE6EDF3)),
            ForgeStepFamily.Files => (ColorF.FromRgb(0x2175D5), ColorF.FromRgb(0x2C609B), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Retrieval => (ColorF.FromRgb(0x15864D), ColorF.FromRgb(0x1E6B45), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Edit => (ColorF.FromRgb(0xB53068), ColorF.FromRgb(0x8E2250), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Delete => (ColorF.FromRgb(0xA63232), ColorF.FromRgb(0x7E2222), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Execute => (ColorF.FromRgb(0x4B52C8), ColorF.FromRgb(0x393FA0), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Web => (ColorF.FromRgb(0x16818D), ColorF.FromRgb(0x1F676F), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Git => (ColorF.FromRgb(0xC5510F), ColorF.FromRgb(0x9E420F), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Session => (ColorF.FromRgb(0x9C6C18), ColorF.FromRgb(0x785922), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Agents => (ColorF.FromRgb(0xCA1FCA), ColorF.FromRgb(0x9B2C9B), ColorF.FromRgb(0xFFFFFF)),
            ForgeStepFamily.Extensions => (ColorF.FromRgb(0x4F8214), ColorF.FromRgb(0x45681D), ColorF.FromRgb(0xFFFFFF)),
            _ => (ColorF.FromRgb(0x5B6672), ColorF.FromRgb(0x434C56), ColorF.FromRgb(0xFFFFFF)),
        };
    }

    public static ForgePalette Light { get; } = new()
    {
        IsDark = false,
        BrandPrimary = ColorF.FromRgb(0x0069CC),
        BrandInteractive = ColorF.FromRgb(0x0069CC),
        BrandAction = ColorF.FromRgb(0x0063C1),
        BrandHover = ColorF.FromRgb(0x00549E),
        BrandPressed = ColorF.FromRgb(0x003A75),
        BrandFill = ColorF.FromRgb(0x0069CC),
        BrandFillEdge = ColorF.FromRgb(0x002448),
        BrandFillHover = ColorF.FromRgb(0x0063C1),
        BrandFillPressed = ColorF.FromRgb(0x00549E),
        TextOnBrandFill = ColorF.FromRgb(0xFFFFFF),
        BrandSoft = ColorF.FromRgb(0xA8CBF0),
        OnBrandSoft = ColorF.FromRgb(0x0A2540),
        BrandTint = ColorF.FromRgb(0xEDF4FB),
        BrandTintStrong = ColorF.FromRgb(0xE3EFFA),
        BrandTintHover = ColorF.FromRgb(0xE6F1FA),
        BrandTintBorder = ColorF.FromRgb(0xBBD7F2),
        BrandDisplay = ColorF.FromRgb(0x00549E),
        CardMuted = ColorF.FromRgb(0xF0F0F3),
        TextOnBrand = ColorF.FromRgb(0xFFFFFF),

        WindowBg = ColorF.FromRgb(0xFAFAFD),
        SidebarBg = ColorF.FromRgb(0xFAFAFD),
        PanelTitleBar = ColorF.FromRgb(0xFAFAFD),
        CardBg = ColorF.FromRgb(0xFFFFFF),
        AssistantCard = ColorF.FromRgb(0xFAFAFD),
        SurfaceSubtle = ColorF.FromRgb(0xF0F0F3),
        PanelBand = ColorF.FromRgb(0xECECEC),
        SurfaceHover = ColorF.FromRgb(0xEBEBEB),
        SurfaceSelected = ColorF.FromRgb(0xE5F0FA),
        SurfaceSelectedStrong = ColorF.FromRgb(0xD9E8FA),
        SurfaceInput = ColorF.FromRgb(0xFFFFFF),
        SurfaceInputDisabled = ColorF.FromRgb(0xF0F0F3),
        CountBadge = ColorF.FromRgb(0xE9E9EC),

        Border = ColorF.FromRgb(0xE4E5E6),
        BorderStrong = ColorF.FromRgb(0xD8D8D8),
        BorderPressed = ColorF.FromRgb(0xC4C5C7),
        DividerSubtle = ColorF.FromRgb(0xEEEEF1),
        FieldEdge = ColorF.FromRgb(0x606060),
        FocusRing = ColorF.FromRgb(0x0069CC),
        SelectionBackground = new ColorF(0x00 / 255f, 0x69 / 255f, 0xCC / 255f, 0x4C / 255f),
        RegionSelectionFill = new ColorF(0x2B / 255f, 0x7C / 255f, 0xF6 / 255f, 0x3B / 255f),
        RegionSelectionBorder = new ColorF(0x2B / 255f, 0x7C / 255f, 0xF6 / 255f, 0xCC / 255f),
        DockIndicatorIdle = ColorF.FromRgb(0x4A8FD8),
        IconButtonHover = ColorF.FromRgb(0xE3E3E5),
        IconButtonPressed = ColorF.FromRgb(0xD6D6D6),
        BackdropScrim = new ColorF(0f, 0f, 0f, 0x5A / 255f),

        ScrollBarThumb = ColorF.FromRgb(0xC4C5C7),
        ScrollBarThumbHover = ColorF.FromRgb(0x8A8B91),
        ScrollBarThumbPressed = ColorF.FromRgb(0x63646B),

        TextPrimary = ColorF.FromRgb(0x202020),
        TextSecondary = ColorF.FromRgb(0x606060),
        TextMuted = ColorF.FromRgb(0x63646B),
        TextDisabled = ColorF.FromRgb(0xBBBBBB),

        StatusSuccess = ColorF.FromRgb(0x2A7028),
        StatusSuccessTint = ColorF.FromRgb(0xE8F2E7),
        StatusSuccessEdge = ColorF.FromRgb(0xB9D5B5),
        StatusWarning = ColorF.FromRgb(0x895503),
        StatusWarningTint = ColorF.FromRgb(0xFBF1E2),
        StatusWarningEdge = ColorF.FromRgb(0xE5CBA0),
        StatusError = ColorF.FromRgb(0xAD0707),
        StatusErrorTint = ColorF.FromRgb(0xFBEAEA),
        StatusErrorEdge = ColorF.FromRgb(0xE4B4B4),
        StatusInfo = ColorF.FromRgb(0x0F5FA8),
        StatusUnread = ColorF.FromRgb(0x7A3FD4),
        AccentWarm = ColorF.FromRgb(0x9E6208),

        DiffAdd = ColorF.FromRgb(0xE6EBDB),
        DiffRemove = ColorF.FromRgb(0xF6E4E6),
        DiffHunk = ColorF.FromRgb(0xF2F2F4),
        ErrorBubble = ColorF.FromRgb(0xF6E4E6),
        EditorSearchResult = new ColorF(0xE0 / 255f, 0xA0 / 255f, 0x10 / 255f, 0x80 / 255f),
        SegmentErrorEdge = ColorF.FromRgb(0xE5484D),

        SyntaxKeyword = ColorF.FromRgb(0x0B4EA2),
        SyntaxString = ColorF.FromRgb(0x0A3069),
        SyntaxComment = ColorF.FromRgb(0x5C6570),
        SyntaxNumber = ColorF.FromRgb(0x0B6B6B),
        SyntaxType = ColorF.FromRgb(0x0F5A22),
        SyntaxFunction = ColorF.FromRgb(0x6A3BC0),
        SyntaxVariable = ColorF.FromRgb(0x7A3A00),
        SyntaxPreprocessor = ColorF.FromRgb(0xB01A26),
    };

    public static ForgePalette Dark { get; } = new()
    {
        IsDark = true,
        BrandPrimary = ColorF.FromRgb(0x3994BC),
        BrandInteractive = ColorF.FromRgb(0x3994BC),
        BrandAction = ColorF.FromRgb(0x6FBCDF),
        BrandHover = ColorF.FromRgb(0x8ACBE8),
        BrandPressed = ColorF.FromRgb(0x57AAD0),
        BrandFill = ColorF.FromRgb(0x297AA0),
        BrandFillEdge = ColorF.FromRgb(0x16445C),
        BrandFillHover = ColorF.FromRgb(0x2B7DA3),
        BrandFillPressed = ColorF.FromRgb(0x21678A),
        TextOnBrandFill = ColorF.FromRgb(0xFFFFFF),
        BrandSoft = ColorF.FromRgb(0x1E3A4C),
        OnBrandSoft = ColorF.FromRgb(0x9FC0D6),
        BrandTint = ColorF.FromRgb(0x16262E),
        BrandTintStrong = ColorF.FromRgb(0x1B3340),
        BrandTintHover = ColorF.FromRgb(0x1A2F3B),
        BrandTintBorder = ColorF.FromRgb(0x25414E),
        BrandDisplay = ColorF.FromRgb(0x6FBCDF),
        CardMuted = ColorF.FromRgb(0x202122),
        TextOnBrand = ColorF.FromRgb(0x0A2540),

        WindowBg = ColorF.FromRgb(0x191A1B),
        SidebarBg = ColorF.FromRgb(0x1B1C1E),
        PanelTitleBar = ColorF.FromRgb(0x212225),
        CardBg = ColorF.FromRgb(0x121314),
        AssistantCard = ColorF.FromRgb(0x1B1C1E),
        SurfaceSubtle = ColorF.FromRgb(0x202122),
        PanelBand = ColorF.FromRgb(0x242526),
        SurfaceHover = ColorF.FromRgb(0x323233),
        SurfaceSelected = ColorF.FromRgb(0x1E2C33),
        SurfaceSelectedStrong = ColorF.FromRgb(0x24363F),
        SurfaceInput = ColorF.FromRgb(0x191A1B),
        SurfaceInputDisabled = ColorF.FromRgb(0x15161A),
        CountBadge = ColorF.FromRgb(0x2C2D30),

        Border = ColorF.FromRgb(0x2A2B2C),
        BorderStrong = ColorF.FromRgb(0x3D3E42),
        BorderPressed = ColorF.FromRgb(0x4A4B50),
        DividerSubtle = ColorF.FromRgb(0x26272A),
        FieldEdge = ColorF.FromRgb(0xA6A8AB),
        FocusRing = ColorF.FromRgb(0x6FBCDF),
        SelectionBackground = new ColorF(0x39 / 255f, 0x94 / 255f, 0xBC / 255f, 0x66 / 255f),
        RegionSelectionFill = new ColorF(0x6F / 255f, 0xA8 / 255f, 0xFF / 255f, 0x4C / 255f),
        RegionSelectionBorder = new ColorF(0x6F / 255f, 0xA8 / 255f, 0xFF / 255f, 0xCC / 255f),
        DockIndicatorIdle = ColorF.FromRgb(0x93CFE8),
        IconButtonHover = ColorF.FromRgb(0x323233),
        IconButtonPressed = ColorF.FromRgb(0x3D3E42),
        BackdropScrim = new ColorF(0f, 0f, 0f, 0x5A / 255f),

        ScrollBarThumb = ColorF.FromRgb(0x4A4B50),
        ScrollBarThumbHover = ColorF.FromRgb(0x7B7C82),
        ScrollBarThumbPressed = ColorF.FromRgb(0xA6A8AB),

        TextPrimary = ColorF.FromRgb(0xE2E2E2),
        TextSecondary = ColorF.FromRgb(0xBABBBE),
        TextMuted = ColorF.FromRgb(0xA6A8AB),
        TextDisabled = ColorF.FromRgb(0x6E6F73),

        StatusSuccess = ColorF.FromRgb(0x73C991),
        StatusSuccessTint = ColorF.FromRgb(0x17281A),
        StatusSuccessEdge = ColorF.FromRgb(0x2E4A30),
        StatusWarning = ColorF.FromRgb(0xE5BA7D),
        StatusWarningTint = ColorF.FromRgb(0x2C2419),
        StatusWarningEdge = ColorF.FromRgb(0x5A4530),
        StatusError = ColorF.FromRgb(0xF48771),
        StatusErrorTint = ColorF.FromRgb(0x2C1D1D),
        StatusErrorEdge = ColorF.FromRgb(0x5A2E2E),
        StatusInfo = ColorF.FromRgb(0x5FB3D9),
        StatusUnread = ColorF.FromRgb(0xC4A0FF),
        AccentWarm = ColorF.FromRgb(0xD9A65A),

        DiffAdd = ColorF.FromRgb(0x1B2A1C),
        DiffRemove = ColorF.FromRgb(0x33201F),
        DiffHunk = ColorF.FromRgb(0x232326),
        ErrorBubble = ColorF.FromRgb(0x33201F),
        EditorSearchResult = new ColorF(0xC0 / 255f, 0x93 / 255f, 0x00 / 255f, 0x80 / 255f),
        SegmentErrorEdge = ColorF.FromRgb(0xFF6B6B),

        SyntaxKeyword = ColorF.FromRgb(0x569CD6),
        SyntaxString = ColorF.FromRgb(0xA5D6FF),
        SyntaxComment = ColorF.FromRgb(0x9BA6B2),
        SyntaxNumber = ColorF.FromRgb(0x79C0FF),
        SyntaxType = ColorF.FromRgb(0x7EE787),
        SyntaxFunction = ColorF.FromRgb(0xD2A8FF),
        SyntaxVariable = ColorF.FromRgb(0xFFA657),
        SyntaxPreprocessor = ColorF.FromRgb(0xFF7B72),
    };
}

/// <summary>
/// Builds CushtyUI <see cref="global::CushtyUI.Theme"/> instances strictly bound to <see cref="ForgePalette"/>
/// and <see cref="ForgeMetrics"/>.
/// </summary>
public static class ForgeThemeFactory
{
    public static global::CushtyUI.Theme CreateLight(ForgePalette? appColors = null)
    {
        var p = appColors ?? ForgePalette.Light;
        return global::CushtyUI.Theme.Light.WithAccent(p.BrandAction) with
        {
            Background = p.WindowBg,
            Surface = p.CardBg,
            RaisedSurface = p.CardBg,
            Border = p.Border,
            Text = p.TextPrimary,
            MutedText = p.TextMuted,
            Accent = p.BrandAction,
            OnAccent = p.TextOnBrand,
            Hover = p.SurfaceHover,
            Pressed = p.IconButtonPressed,
            Selection = p.SelectionBackground,
            Well = p.SurfaceSubtle,
            Field = p.SurfaceInput,
            FieldBorder = p.BorderStrong,
            Track = p.SurfaceSubtle,
            Knob = p.TextSecondary,
            KnobShadow = ColorF.Transparent,
            FocusRing = p.FocusRing,
            Tooltip = ColorF.FromRgb(0x26272B),
            TooltipText = ColorF.FromRgb(0xFFFFFF),
            Match = p.EditorSearchResult,
            Success = p.StatusSuccess,
            Warning = p.StatusWarning,
            Error = p.StatusError,
            FontSize = ForgeMetrics.FontSizeBase,
            SmallSize = ForgeMetrics.FontSizeSm,
            CaptionSize = ForgeMetrics.FontSizeXs,
            HeadingSize = ForgeMetrics.FontSizeMd,
            TitleSize = ForgeMetrics.FontSizeLg,
            Radius = ForgeMetrics.RadiusSm,
            CardRadius = ForgeMetrics.RadiusMd,
            CardShadow = ForgeShadows.CardLight,
            PopupShadow = ForgeShadows.PopoverLight,
            AppColors = p,
        };
    }

    public static global::CushtyUI.Theme CreateDark(ForgePalette? appColors = null)
    {
        var p = appColors ?? ForgePalette.Dark;
        return global::CushtyUI.Theme.Dark.WithAccent(p.BrandAction) with
        {
            Background = p.WindowBg,
            Surface = p.CardBg,
            RaisedSurface = p.CardBg,
            Border = p.Border,
            Text = p.TextPrimary,
            MutedText = p.TextMuted,
            Accent = p.BrandAction,
            OnAccent = p.TextOnBrand,
            Hover = p.SurfaceHover,
            Pressed = p.IconButtonHover,
            Selection = p.SelectionBackground,
            Well = p.SurfaceSubtle,
            Field = p.SurfaceInput,
            FieldBorder = p.BorderStrong,
            Track = p.SurfaceSubtle,
            Knob = p.TextSecondary,
            KnobShadow = ColorF.Transparent,
            FocusRing = p.FocusRing,
            Tooltip = p.CardBg,
            TooltipText = p.TextPrimary,
            Scrollbar = p.ScrollBarThumb,
            ScrollbarActive = p.ScrollBarThumbPressed,
            ScrollbarHover = p.ScrollBarThumbHover,
            Scrim = p.BackdropScrim,
            Match = p.EditorSearchResult,
            Success = p.StatusSuccess,
            Warning = p.StatusWarning,
            Error = p.StatusError,
            FontSize = ForgeMetrics.FontSizeBase,
            SmallSize = ForgeMetrics.FontSizeSm,
            CaptionSize = ForgeMetrics.FontSizeXs,
            HeadingSize = ForgeMetrics.FontSizeMd,
            TitleSize = ForgeMetrics.FontSizeLg,
            Radius = ForgeMetrics.RadiusSm,
            CardRadius = ForgeMetrics.RadiusMd,
            CardShadow = ForgeShadows.CardDark,
            PopupShadow = ForgeShadows.PopoverDark,
            AppColors = p,
        };
    }

    public static global::CushtyUI.Theme Light { get; } = CreateLight();
    public static global::CushtyUI.Theme Dark { get; } = CreateDark();
    public static global::CushtyUI.Theme System { get; } = global::CushtyUI.Theme.Follow(Light, Dark);

    private static readonly ConditionalWeakTable<ForgePalette, SwitchStyle> SwitchStyles = new();

    public static SwitchStyle SwitchStyleFor(ForgePalette p) =>
        SwitchStyles.GetValue(
            p,
            static palette => new SwitchStyle
            {
                On = palette.BrandAction,
                Off = palette.SurfaceSubtle,
                KnobOn = palette.TextOnBrand,
                KnobOff = palette.TextSecondary,
                HoverFill = palette.SurfaceHover,
            });

    public static ColorF SegmentHoverFill(ForgePalette p, bool selected) =>
        selected
            ? (p.IsDark ? p.BrandPressed : p.BrandHover)
            : p.BrandTintBorder.WithAlpha(0.45f);

    public static ForgePalette Palette<TMessage>(this Ui<TMessage> ui) where TMessage : struct => ui.Theme.App<ForgePalette>();
}
