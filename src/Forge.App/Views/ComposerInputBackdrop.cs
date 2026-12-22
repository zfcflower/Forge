using System.Globalization;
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

    private TextLayout? layout;
    private TextLayout? boldLayout;
    private TextLayout? bulletLayout;
    private List<int>? bullets;
    private double cachedWidth = -1;
    private string? cachedText;
    private IReadOnlyList<TemplateSlotSegment>? cachedSegments;

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner<ComposerInputBackdrop>();

    public static readonly StyledProperty<double> FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner<ComposerInputBackdrop>();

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

    static ComposerInputBackdrop()
    {
        AffectsMeasure<ComposerInputBackdrop>(TextProperty, SegmentsProperty, FontFamilyProperty, FontSizeProperty, TextAlignmentProperty);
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
            || change.Property == TextAlignmentProperty)
        {
            ClearLayouts();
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
        var text = Text ?? string.Empty;
        var segments = Segments;
        if (layout is not null && cachedWidth == width && string.Equals(cachedText, text, StringComparison.Ordinal)
            && ReferenceEquals(cachedSegments, segments))
        {
            return;
        }

        cachedWidth = width;
        cachedText = text;
        cachedSegments = segments;
        ClearLayouts();
        if (text.Length == 0)
        {
            return;
        }

        var markdown = ComposerMarkdown.Analyze(text);
        var slotRanges = SlotRanges(segments, text.Length);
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

        var points = boundaries.ToArray();
        var typeface = new Typeface(FontFamily, FontStyle.Normal, FontWeight.Normal);
        var foreground = Foreground ?? Brushes.Black;
        var marker = MarkerForeground ?? foreground;
        var transparent = Brushes.Transparent;
        var cache = new Dictionary<(IBrush? Foreground, IBrush? Background), GenericTextRunProperties>();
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
            var kind = MarkdownKind(markdown, start);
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
            if (!ReferenceEquals(runForeground, foreground) || background is not null)
            {
                overrides.Add(new ValueSpan<TextRunProperties>(
                    start,
                    end - start,
                    RunProperties(cache, typeface, runForeground, background)));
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
                    RunProperties(cache, typeface, foreground, background: null)));
            }
        }

        layout = new TextLayout(
            text: text,
            typeface: typeface,
            fontSize: FontSize,
            foreground: foreground,
            textAlignment: TextAlignment,
            textWrapping: TextWrapping.Wrap,
            maxWidth: Math.Max(1, width),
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
                maxWidth: Math.Max(1, width),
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
                maxWidth: Math.Max(FontSize * 2, 16));
        }
    }

    private GenericTextRunProperties RunProperties(
        Dictionary<(IBrush? Foreground, IBrush? Background), GenericTextRunProperties> cache,
        Typeface typeface,
        IBrush foreground,
        IBrush? background)
    {
        if (!cache.TryGetValue((foreground, background), out var properties))
        {
            properties = new GenericTextRunProperties(
                typeface,
                FontSize,
                textDecorations: null,
                foregroundBrush: foreground,
                backgroundBrush: background,
                baselineAlignment: BaselineAlignment.Baseline);
            cache[(foreground, background)] = properties;
        }

        return properties;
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
