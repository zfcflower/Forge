using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Forge.App.Services;
using Forge.Core.Prompts.Templates;

namespace Forge.App.Views;

/// <summary>
/// Draws the composer's visible text behind the transparent <c>TextBox</c> that owns editing and caret movement. Keeps the
/// same normal-weight shaping as the text box so selection and caret stay aligned, while adding slot backgrounds, bold
/// Markdown runs (synthetically thickened without changing advances) and bullet list markers.
/// </summary>
internal sealed partial class ComposerInputBackdrop : Control, IDisposable
{
    private const double BoldSpread = 0.45;

    [ThreadStatic] private static TextDecorationCollection? underlineDecorations;

    private TextLayout? layout;
    private TextLayout? boldLayout;
    private TextLayout? bulletLayout;
    private List<int>? bullets;
    private double cachedWidth = -1;
    private string? cachedText;
    private string cachedPreedit = string.Empty;
    private int cachedCaret;
    private IReadOnlyList<TemplateSlotSegment>? cachedSegments;

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<double> FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<FontStyle> FontStyleProperty =
        TextElement.FontStyleProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<FontWeight> FontWeightProperty =
        TextElement.FontWeightProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<FontStretch> FontStretchProperty =
        TextElement.FontStretchProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<FontVariationSettings?> FontVariationsProperty =
        TextElement.FontVariationsProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<FontFeatureCollection?> FontFeaturesProperty =
        TextElement.FontFeaturesProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<double> LineHeightProperty =
        TextBlock.LineHeightProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<double> LetterSpacingProperty =
        TextElement.LetterSpacingProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<TextAlignment> TextAlignmentProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, TextAlignment>(nameof(TextAlignment));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<IBrush?> MarkerForegroundProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, IBrush?>(nameof(MarkerForeground));

    public static readonly StyledProperty<IBrush?> SlotActiveBackgroundProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, IBrush?>(nameof(SlotActiveBackground));

    public static readonly StyledProperty<IBrush?> SlotFilledBackgroundProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, IBrush?>(nameof(SlotFilledBackground));

    public static readonly StyledProperty<IBrush?> SlotUnfilledBackgroundProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, IBrush?>(nameof(SlotUnfilledBackground));

    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, string?>(nameof(Text));

    public static readonly StyledProperty<IReadOnlyList<TemplateSlotSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, IReadOnlyList<TemplateSlotSegment>?>(nameof(Segments));

    public static readonly StyledProperty<string?> PreeditTextProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, string?>(nameof(PreeditText));

    public static readonly StyledProperty<int> CaretIndexProperty =
        AvaloniaProperty.Register<ComposerInputBackdrop, int>(nameof(CaretIndex));

    static ComposerInputBackdrop()
    {
        AffectsMeasure<ComposerInputBackdrop>(
            TextProperty,
            SegmentsProperty,
            PreeditTextProperty,
            FontFamilyProperty,
            FontSizeProperty,
            FontStyleProperty,
            FontWeightProperty,
            FontStretchProperty,
            FontVariationsProperty,
            FontFeaturesProperty,
            LineHeightProperty,
            LetterSpacingProperty,
            FlowDirectionProperty,
            TextAlignmentProperty);
        AffectsRender<ComposerInputBackdrop>(
            ForegroundProperty,
            MarkerForegroundProperty,
            SlotActiveBackgroundProperty,
            SlotFilledBackgroundProperty,
            SlotUnfilledBackgroundProperty);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontStyle FontStyle
    {
        get => GetValue(FontStyleProperty);
        set => SetValue(FontStyleProperty, value);
    }

    public FontWeight FontWeight
    {
        get => GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public FontStretch FontStretch
    {
        get => GetValue(FontStretchProperty);
        set => SetValue(FontStretchProperty, value);
    }

    public FontVariationSettings? FontVariations
    {
        get => GetValue(FontVariationsProperty);
        set => SetValue(FontVariationsProperty, value);
    }

    public FontFeatureCollection? FontFeatures
    {
        get => GetValue(FontFeaturesProperty);
        set => SetValue(FontFeaturesProperty, value);
    }

    public double LineHeight
    {
        get => GetValue(LineHeightProperty);
        set => SetValue(LineHeightProperty, value);
    }

    public double LetterSpacing
    {
        get => GetValue(LetterSpacingProperty);
        set => SetValue(LetterSpacingProperty, value);
    }

    public TextAlignment TextAlignment
    {
        get => GetValue(TextAlignmentProperty);
        set => SetValue(TextAlignmentProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public IBrush? MarkerForeground
    {
        get => GetValue(MarkerForegroundProperty);
        set => SetValue(MarkerForegroundProperty, value);
    }

    public IBrush? SlotActiveBackground
    {
        get => GetValue(SlotActiveBackgroundProperty);
        set => SetValue(SlotActiveBackgroundProperty, value);
    }

    public IBrush? SlotFilledBackground
    {
        get => GetValue(SlotFilledBackgroundProperty);
        set => SetValue(SlotFilledBackgroundProperty, value);
    }

    public IBrush? SlotUnfilledBackground
    {
        get => GetValue(SlotUnfilledBackgroundProperty);
        set => SetValue(SlotUnfilledBackgroundProperty, value);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public IReadOnlyList<TemplateSlotSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public string? PreeditText
    {
        get => GetValue(PreeditTextProperty);
        set => SetValue(PreeditTextProperty, value);
    }

    public int CaretIndex
    {
        get => GetValue(CaretIndexProperty);
        set => SetValue(CaretIndexProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(1, availableSize.Width) : 4096;
        EnsureLayout(width);
        return layout is null ? default : new Size(width, layout.Height);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        EnsureLayout(Bounds.Width);
        if (layout is null)
        {
            return;
        }

        using var clip = context.PushClip(new Rect(Bounds.Size));
        layout.Draw(context, default);
        if (boldLayout is not null)
        {
            boldLayout.Draw(context, new Point(BoldSpread, 0));
            boldLayout.Draw(context, new Point(-BoldSpread, 0));
        }

        if (bullets is not null && bulletLayout is not null)
        {
            foreach (var start in bullets)
            {
                var rect = layout.HitTestTextPosition(start);
                var x = rect.X + Math.Max(0, (rect.Width - bulletLayout.Width) / 2);
                bulletLayout.Draw(context, new Point(x, rect.Y));
            }
        }
    }

    public void Dispose()
    {
        ClearLayouts();
        cachedText = null;
        cachedSegments = null;
        cachedPreedit = string.Empty;
        cachedCaret = 0;
        cachedWidth = -1;
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForegroundProperty
            || change.Property == MarkerForegroundProperty
            || change.Property == SlotActiveBackgroundProperty
            || change.Property == SlotFilledBackgroundProperty
            || change.Property == SlotUnfilledBackgroundProperty
            || change.Property == FontFamilyProperty
            || change.Property == FontSizeProperty
            || change.Property == FontStyleProperty
            || change.Property == FontWeightProperty
            || change.Property == FontStretchProperty
            || change.Property == FontVariationsProperty
            || change.Property == FontFeaturesProperty
            || change.Property == LineHeightProperty
            || change.Property == LetterSpacingProperty
            || change.Property == TextAlignmentProperty
            || change.Property == FlowDirectionProperty)
        {
            ClearLayouts();
        }
        else if (change.Property == CaretIndexProperty && !string.IsNullOrEmpty(PreeditText))
        {
            ClearLayouts();
            InvalidateMeasure();
        }
    }

    private void ClearLayouts()
    {
        layout?.Dispose();
        layout = null;
        boldLayout?.Dispose();
        boldLayout = null;
        bulletLayout?.Dispose();
        bulletLayout = null;
        bullets = null;
    }

    private void EnsureLayout(double width)
    {
        var baseText = Text ?? string.Empty;
        var preedit = PreeditText ?? string.Empty;
        var caret = preedit.Length == 0 ? 0 : Math.Clamp(CaretIndex, 0, baseText.Length);
        var text = preedit.Length == 0
            ? baseText
            : string.Concat(baseText.AsSpan(0, caret), preedit, baseText.AsSpan(caret));
        var segments = Segments;
        if (layout is not null
            && cachedWidth == width
            && cachedCaret == caret
            && string.Equals(cachedPreedit, preedit, StringComparison.Ordinal)
            && string.Equals(cachedText, baseText, StringComparison.Ordinal)
            && ReferenceEquals(cachedSegments, segments))
        {
            return;
        }

        cachedWidth = width;
        cachedText = baseText;
        cachedPreedit = preedit;
        cachedCaret = caret;
        cachedSegments = segments;
        ClearLayouts();
        if (text.Length == 0)
        {
            return;
        }

        var markdown = MapMarkdown(ComposerMarkdown.Analyze(baseText), caret, preedit.Length);
        var slotRanges = MapSlotRanges(SlotRanges(segments, baseText.Length), caret, preedit.Length);
        var boundaries = new SortedSet<int> { 0, text.Length };
        foreach (var (start, end, _) in slotRanges)
        {
            boundaries.Add(start);
            boundaries.Add(end);
        }

        foreach (var span in markdown)
        {
            boundaries.Add(span.Start);
            boundaries.Add(span.End);
        }

        if (preedit.Length > 0)
        {
            boundaries.Add(caret);
            boundaries.Add(caret + preedit.Length);
        }

        var points = boundaries.ToArray();
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        var foreground = Foreground ?? Brushes.Black;
        var marker = MarkerForeground ?? foreground;
        var transparent = Brushes.Transparent;
        var cache = new Dictionary<(IBrush? Foreground, IBrush? Background, bool Underline), GenericTextRunProperties>();
        var overrides = new List<ValueSpan<TextRunProperties>>();
        List<ValueSpan<TextRunProperties>>? boldOverrides = null;
        var bulletStarts = new List<int>();
        for (var index = 0; index < points.Length - 1; index++)
        {
            var start = points[index];
            var end = points[index + 1];
            if (end <= start)
            {
                continue;
            }

            var slot = SlotState(slotRanges, start);
            var preeditRange = preedit.Length > 0 && start >= caret && start < caret + preedit.Length;
            var kind = preeditRange ? null : MarkdownKind(markdown, start);
            var runForeground = kind switch
            {
                ComposerMarkdownKind.Bullet => transparent,
                ComposerMarkdownKind.BoldMarker or ComposerMarkdownKind.Ordered => marker,
                ComposerMarkdownKind.BoldText => foreground,
                _ => foreground,
            };
            var background = slot switch
            {
                TemplateSlotVisualState.Active => SlotActiveBackground,
                TemplateSlotVisualState.Filled => SlotFilledBackground,
                TemplateSlotVisualState.Unfilled => SlotUnfilledBackground,
                _ => null,
            };
            if (!ReferenceEquals(runForeground, foreground) || background is not null || preeditRange)
            {
                overrides.Add(new ValueSpan<TextRunProperties>(
                    start,
                    end - start,
                    RunProperties(cache, typeface, runForeground, background, preeditRange)));
            }

            if (kind == ComposerMarkdownKind.Bullet && start + 1 == end)
            {
                bulletStarts.Add(start);
            }
            else if (kind == ComposerMarkdownKind.BoldText)
            {
                (boldOverrides ??= []).Add(new ValueSpan<TextRunProperties>(
                    start,
                    end - start,
                    RunProperties(cache, typeface, foreground, background: null, underline: false)));
            }
        }

        layout = new TextLayout(
            text: text,
            typeface: typeface,
            fontSize: FontSize,
            foreground: foreground,
            textAlignment: TextAlignment,
            textWrapping: TextWrapping.Wrap,
            flowDirection: FlowDirection,
            maxWidth: Math.Max(1, width),
            lineHeight: LineHeight,
            letterSpacing: LetterSpacing,
            fontFeatures: FontFeatures,
            textStyleOverrides: overrides.Count > 0 ? overrides : null);
        if (boldOverrides is not null)
        {
            boldLayout = new TextLayout(
                text: text,
                typeface: typeface,
                fontSize: FontSize,
                foreground: transparent,
                textAlignment: TextAlignment,
                textWrapping: TextWrapping.Wrap,
                flowDirection: FlowDirection,
                maxWidth: Math.Max(1, width),
                lineHeight: LineHeight,
                letterSpacing: LetterSpacing,
                fontFeatures: FontFeatures,
                textStyleOverrides: boldOverrides);
        }

        if (bulletStarts.Count > 0)
        {
            bullets = bulletStarts;
            bulletLayout = new TextLayout(
                text: "\u2022",
                typeface: typeface,
                fontSize: FontSize,
                foreground: marker,
                textAlignment: TextAlignment.Left,
                textWrapping: TextWrapping.NoWrap,
                flowDirection: FlowDirection,
                maxWidth: Math.Max(FontSize * 2, 16),
                lineHeight: LineHeight,
                fontFeatures: FontFeatures);
        }
    }

    private GenericTextRunProperties RunProperties(
        Dictionary<(IBrush? Foreground, IBrush? Background, bool Underline), GenericTextRunProperties> cache,
        Typeface typeface,
        IBrush foreground,
        IBrush? background,
        bool underline)
    {
        if (!cache.TryGetValue((foreground, background, underline), out var properties))
        {
            properties = new GenericTextRunProperties(
                typeface,
                FontSize,
                textDecorations: underline
                    ? underlineDecorations ??= [new TextDecoration { Location = TextDecorationLocation.Underline }]
                    : null,
                foregroundBrush: foreground,
                backgroundBrush: background,
                baselineAlignment: BaselineAlignment.Baseline,
                fontFeatures: FontFeatures);
            cache[(foreground, background, underline)] = properties;
        }

        return properties;
    }

    private static IReadOnlyList<ComposerMarkdownSpan> MapMarkdown(
        IReadOnlyList<ComposerMarkdownSpan> spans,
        int caret,
        int preeditLength)
    {
        if (preeditLength == 0 || spans.Count == 0)
        {
            return spans;
        }

        var mapped = new List<ComposerMarkdownSpan>(spans.Count + 1);
        foreach (var span in spans)
        {
            var start = span.Start;
            var end = span.End;
            if (end <= caret)
            {
                mapped.Add(span);
            }
            else if (start >= caret)
            {
                mapped.Add(new ComposerMarkdownSpan(start + preeditLength, end - start, span.Kind));
            }
            else
            {
                if (caret > start)
                {
                    mapped.Add(new ComposerMarkdownSpan(start, caret - start, span.Kind));
                }

                var afterStart = caret + preeditLength;
                var afterEnd = end + preeditLength;
                if (afterEnd > afterStart)
                {
                    mapped.Add(new ComposerMarkdownSpan(afterStart, afterEnd - afterStart, span.Kind));
                }
            }
        }

        return mapped;
    }

    private static IReadOnlyList<(int Start, int End, TemplateSlotVisualState State)> MapSlotRanges(
        IReadOnlyList<(int Start, int End, TemplateSlotVisualState State)> ranges,
        int caret,
        int preeditLength)
    {
        if (preeditLength == 0 || ranges.Count == 0)
        {
            return ranges;
        }

        var mapped = new List<(int Start, int End, TemplateSlotVisualState State)>(ranges.Count + 1);
        TemplateSlotVisualState? atCaret = null;
        foreach (var (start, end, state) in ranges)
        {
            if (start <= caret && caret <= end && (atCaret is null || state == TemplateSlotVisualState.Active))
            {
                atCaret = state;
            }

            if (end <= caret)
            {
                mapped.Add((start, end, state));
            }
            else if (start >= caret)
            {
                mapped.Add((start + preeditLength, end + preeditLength, state));
            }
            else
            {
                if (caret > start)
                {
                    mapped.Add((start, caret, state));
                }

                var afterStart = caret + preeditLength;
                var afterEnd = end + preeditLength;
                if (afterEnd > afterStart)
                {
                    mapped.Add((afterStart, afterEnd, state));
                }
            }
        }

        if (atCaret is { } stateAtCaret)
        {
            mapped.Add((caret, caret + preeditLength, stateAtCaret));
        }

        return mapped;
    }

    private static IReadOnlyList<(int Start, int End, TemplateSlotVisualState State)> SlotRanges(
        IReadOnlyList<TemplateSlotSegment>? segments,
        int textLength)
    {
        if (segments is not { Count: > 0 })
        {
            return [];
        }

        List<(int, int, TemplateSlotVisualState)>? ranges = null;
        var offset = 0;
        foreach (var segment in segments)
        {
            var start = Math.Clamp(offset, 0, textLength);
            var end = Math.Clamp(offset + segment.Text.Length, 0, textLength);
            if (end > start && segment.State != TemplateSlotVisualState.Plain)
            {
                (ranges ??= []).Add((start, end, segment.State));
            }

            offset += segment.Text.Length;
        }

        return ranges ?? [];
    }

    private static TemplateSlotVisualState SlotState(
        IReadOnlyList<(int Start, int End, TemplateSlotVisualState State)> ranges,
        int position)
    {
        foreach (var (start, end, state) in ranges)
        {
            if (position >= start && position < end)
            {
                return state;
            }
        }

        return TemplateSlotVisualState.Plain;
    }

    private static ComposerMarkdownKind? MarkdownKind(IReadOnlyList<ComposerMarkdownSpan> spans, int position)
    {
        foreach (var span in spans)
        {
            if (position >= span.Start && position < span.End)
            {
                return span.Kind;
            }
        }

        return null;
    }
}
