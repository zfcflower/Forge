using System.Buffers;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Storage;

namespace Forge.App.Views;

/// <summary>
/// One duration bar, drawn in a single pass: every segment, its fill, its label, the clustered runs' hatching come out of one
/// <see cref="Render"/>, so a turn with a hundred steps adds no controls to the tree and no event handlers to the hit test. The
/// geometry comes from <see cref="TurnBarLayout"/> (pure, allocation-free), the widths are re-read every frame while the turn
/// runs - the active step grows and the rest shrink by the same total, so the bar's size never changes and the transcript above
/// it never re-measures - and a pointer is resolved to a segment by walking the slots the last pass produced.
/// </summary>
internal sealed class TurnDurationBar : Control
{
    public static readonly StyledProperty<TurnBarViewModel?> BarProperty =
        AvaloniaProperty.Register<TurnDurationBar, TurnBarViewModel?>(nameof(Bar));

    private const double BarHeight = 24;

    /// <summary>Space beneath the bar reserved for the active-drawer triangle pointer.</summary>
    private const double IndicatorHeight = 8;

    private const double TotalHeight = BarHeight + IndicatorHeight;

    /// <summary>Two corners' worth of width: a segment narrower than this could not show both rounds, so it merges instead.</summary>
    private const double Radius = 3;

    /// <summary>
    /// The bar draws inside its own box by this much. A 1px stroke is centred on the rect's edge, so a rect ending exactly on
    /// the control's right edge shows half a border: the running step, always the last segment, read as if its shape were cut
    /// off. Half a pixel on each side keeps every stroke whole; the geometry is then snapped to device pixels so no edge lands
    /// on a fractional scanline and reads as a jagged corner.
    /// </summary>
    private const double Inset = 1;

    /// <summary>
    /// Half of <see cref="Inset"/>: where the first segment's box starts and where the last one keeps to the control's right
    /// edge. The vertical inset is applied the same way, and leaving it off the left made the leftmost segment's box sit
    /// flush on the clip boundary, which cut its stroke's outer half and the round corners on its left side.
    /// </summary>
    private const double HalfInset = Inset / 2;

    /// <summary>What a label keeps on either side of itself; a segment narrower than its text plus this draws no text.</summary>
    private const double LabelPadding = 3;

    /// <summary>A closed segment sits back; a running or hovered one comes forward.</summary>
    private const double DoneOpacity = 0.85;

    private const double MinMeasurableLabelWidth = (LabelPadding * 2) + 4;

    private TurnBarSlot[] slots = [];
    private LabelCache[] labels = [];
    private int slotCount;
    private int usedLabels;
    private TurnBarViewModel? measuredFor;
    private int measuredVersion = -1;
    private double measuredWidth = -1;
    private TopLevel? topLevel;
    private DispatcherTimer? pulse;
    private Palette? palette;
    private int hotSlot = -1;
    private double hotPointerX = double.NaN;
    private int tipLayoutVersion = -1;
    private bool tipRefreshQueued;
    private bool tipHideQueued;
    private readonly Action hideTipAction;
    private readonly Action refreshTipAction;
    private Border? tip;
    private TextBlock? tipText;
    private OverlayLayer? tipLayer;
    private Rect tipAnchor;

    /// <summary>
    /// How strongly the merged run's hatching stands out of its own fill. The band pair this block used to wear (a panel band
    /// grey under a separator grey) measured 1.02:1 - the stripes were drawn and could not be seen, which read as "the hatch is
    /// missing on the older aggregates".
    /// </summary>
    private const double HatchStrength = 0.45;

    /// <summary>The gap between a segment's top edge and the bottom of its tip.</summary>
    private const double TipGap = 6;

    /// <summary>Stack buffer cutoff in <see cref="Render"/>; anything larger rents pooled buffers instead of stack-overflowing.</summary>
    private const int StackLimit = 64;

    /// <summary>How many <see cref="StepFamily"/> values there are: one face per value, indexed by the enum.</summary>
    private static readonly int Families = Enum.GetValues<StepFamily>().Length;

    private static Cursor? handCursor;
    private static Cursor HandCursor => handCursor ??= new Cursor(StandardCursorType.Hand);
    private static StreamGeometry? activePointerGeometry;
    private static StreamGeometry ActivePointerGeometry => activePointerGeometry ??= CreateActivePointerGeometry();
    private static readonly Typeface DefaultTypeface = new(FontFamily.Default);
    private static readonly object PaletteGate = new();
    private static readonly Dictionary<ThemeVariant, Palette> SharedPalettes = [];

    static TurnDurationBar() =>
        AffectsRender<TurnDurationBar>(BarProperty);

    /// <summary>
    /// Redraws when the bar itself changes - a step added, one closed, the selection moved. The pulse clock only runs while a
    /// step is active, so without this a finished call that lands while the model is quiet would stay undrawn until the row
    /// was rebuilt (the "segments only appear when the turn ends" bug).
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BarProperty)
        {
            return;
        }

        if (change.GetOldValue<TurnBarViewModel?>() is { } previous)
        {
            previous.VisualInvalidated -= OnBarVisualInvalidated;
        }

        if (change.GetNewValue<TurnBarViewModel?>() is { } current)
        {
            current.VisualInvalidated += OnBarVisualInvalidated;
        }

        InvalidateVisual();
    }

    private void OnBarVisualInvalidated() => InvalidateVisual();

    private void OnThemeVariantChanged(object? sender, EventArgs e) => InvalidateBrushes();

    public TurnDurationBar()
    {
        ClipToBounds = true;
        Cursor = HandCursor;
        hideTipAction = HideTipIfStillUnhovered;
        refreshTipAction = RefreshTipIfStillHovered;
        ActualThemeVariantChanged += OnThemeVariantChanged;
    }

    /// <summary>Horizontal centre of the active-drawer triangle pointer when painted, or null when no drawer indicator is shown.</summary>
    internal double? ActiveIndicatorX { get; private set; }

    public TurnBarViewModel? Bar
    {
        get => GetValue(BarProperty);
        set => SetValue(BarProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, TotalHeight);

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    /// <summary>
    /// The frame clock of the running bar: only this control subscribes, only while a step whose duration ticks is still
    /// running, and it asks for one repaint of its own rectangle - no layout pass, no other row.
    /// </summary>
    private void EnsurePulse()
    {
        var running = Bar is { HasTickingStep: true };
        if (!running)
        {
            pulse?.Stop();
            return;
        }

        if (pulse is null)
        {
            pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
            {
                if (Bar is { HasTickingStep: true })
                {
                    InvalidateVisual();
                }
                else
                {
                    pulse?.Stop();
                }
            });
        }

        if (!pulse.IsEnabled)
        {
            pulse.Start();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        topLevel = TopLevel.GetTopLevel(this);
        InvalidateBrushes();
        if (Bar is { } bar)
        {
            // A tab switch detaches and re-attaches the same controls: without this the bar stops noticing new steps.
            bar.VisualInvalidated -= OnBarVisualInvalidated;
            bar.VisualInvalidated += OnBarVisualInvalidated;
        }

        EnsurePulse();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        HideTip();
        if (tip is { } card)
        {
            (card.Parent as Panel)?.Children.Remove(card);
            tipLayer = null;
        }

        topLevel = null;
        pulse?.Stop();
        hotPointerX = double.NaN;
        hotSlot = -1;
        tipRefreshQueued = false;
        tipHideQueued = false;
        if (Bar is { } bar)
        {
            bar.VisualInvalidated -= OnBarVisualInvalidated;
        }
    }

    private void InvalidateBrushes()
    {
        palette = null;
        InvalidateVisual();
    }

    /// <summary>
    /// A theme brush. A missing token is a bug in the sheet, not a colour to invent: the control fails loudly instead of
    /// painting a grey that would look deliberate.
    /// </summary>
    private IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush
        ? brush
        : throw new InvalidOperationException($"The transcript's duration bar needs the '{key}' token.");

    public override void Render(DrawingContext context)
    {
        ActiveIndicatorX = null;
        var bar = Bar;
        if (bar is null)
        {
            return;
        }

        EnsurePulse();
        var steps = bar.Steps;
        if (steps.Count == 0)
        {
            slotCount = 0;
            hotPointerX = double.NaN;
            hotSlot = -1;
            SyncHoverAfterLayout(bar, recomputed: true);
            return;
        }

        var activePalette = EnsureBrushes();

        if (!ReferenceEquals(measuredFor, bar))
        {
            ResetStepLabels();
            measuredFor = bar;
            measuredVersion = -1;
            measuredWidth = -1;
            hotPointerX = double.NaN;
            hotSlot = -1;
        }

        var usableWidth = Math.Max(0, Bounds.Width - Inset);
        var scale = (topLevel ??= TopLevel.GetTopLevel(this))?.RenderScaling ?? 1.0;
        var barVersion = bar.LayoutVersion;
        var recomputed = false;
        if (measuredVersion != barVersion || measuredWidth != usableWidth || bar.HasTickingStep)
        {
            EnsureSlotCapacity(steps.Count);
            slotCount = ComputeSlots(steps, usableWidth);
            measuredVersion = barVersion;
            measuredWidth = usableWidth;
            recomputed = true;
        }

        // Re-resolve a stationary pointer after the bar re-cuts, or drop a hover whose slot is gone.
        SyncHoverAfterLayout(bar, recomputed);

        var pulseBucket = bar.HasTickingStep
            ? (int)((Environment.TickCount64 % 1400) * Palette.PulseSteps / 1400)
            : 0;
        var x = 0.0;
        var visible = 0;
        for (var slot = 0; slot < slotCount; slot++)
        {
            var geometry = slots[slot];
            // A segment the layout had to zero - a bar too narrow for the minimums it protects - has no box to paint, and
            // its gap is not a segment either: skipping it without advancing x keeps a starved bar free of double gaps.
            if (geometry.Width <= 0)
            {
                continue;
            }

            if (visible++ > 0)
            {
                x += TurnBarLayout.Gap;
            }

            var left = HalfInset + Snap(x, scale);
            var right = HalfInset + Snap(x + geometry.Width, scale);
            DrawSlot(context, bar, activePalette, pulseBucket, scale, slot, geometry, new Rect(left, 0.5, Math.Max(0, right - left), BarHeight - Inset));
            x += geometry.Width;
        }
    }

    private void ResetStepLabels()
    {
        if (usedLabels > 0)
        {
            Array.Clear(labels, 0, Math.Min(usedLabels, labels.Length));
            usedLabels = 0;
        }
    }

    private void EnsureSlotCapacity(int stepCount)
    {
        if (slots.Length >= stepCount)
        {
            return;
        }

        var size = Math.Max(8, slots.Length == 0 ? 8 : slots.Length * 2);
        while (size < stepCount)
        {
            size *= 2;
        }

        slots = new TurnBarSlot[size];
    }

    private int ComputeSlots(IReadOnlyList<TurnStepViewModel> steps, double usableWidth)
    {
        var count = steps.Count;
        if (count <= StackLimit)
        {
            Span<double> durations = stackalloc double[count];
            Span<byte> flags = stackalloc byte[count];
            FillLayoutInputs(steps, durations, flags);
            return TurnBarLayout.Compute(durations, flags, usableWidth, slots);
        }

        var pooledDurations = ArrayPool<double>.Shared.Rent(count);
        var pooledFlags = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            var durations = pooledDurations.AsSpan(0, count);
            var flags = pooledFlags.AsSpan(0, count);
            FillLayoutInputs(steps, durations, flags);
            return TurnBarLayout.Compute(durations, flags, usableWidth, slots);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(pooledDurations);
            ArrayPool<byte>.Shared.Return(pooledFlags);
        }
    }

    private static void FillLayoutInputs(IReadOnlyList<TurnStepViewModel> steps, Span<double> durations, Span<byte> flags)
    {
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            durations[index] = step.Duration.TotalMilliseconds;
            flags[index] = (byte)((step.SegmentIsError ? TurnBarLayout.FlagError : 0)
                                  | (step.SegmentIsLive ? TurnBarLayout.FlagActive : 0)
                                  | (step.IsBackgroundJob ? TurnBarLayout.FlagFixed : 0));
        }
    }

    private Palette EnsureBrushes()
    {
        var theme = ActualThemeVariant;
        var culture = CultureInfo.CurrentUICulture;
        if (palette is { } active && ReferenceEquals(active.Theme, theme) && ReferenceEquals(active.Culture, culture))
        {
            return active;
        }

        var anchor = Brush(SegmentFamilies.Fill(StepFamily.Thinking));
        lock (PaletteGate)
        {
            if (SharedPalettes.TryGetValue(theme, out var shared)
                && ReferenceEquals(shared.AnchorBrush, anchor)
                && ReferenceEquals(shared.Culture, culture))
            {
                return palette = shared;
            }
        }

        var faces = new Face[Families];
        foreach (var family in Enum.GetValues<StepFamily>())
        {
            faces[(int)family] = Face.Of(
                Brush(SegmentFamilies.Fill(family)),
                Brush(SegmentFamilies.Edge(family)),
                Brush(SegmentFamilies.Ink(family)));
        }

        // A merged run is not one kind of step, so it wears the brand's pale pair instead of any family's saturated fill: the
        // reader sees "several steps together", and the hatching has an ink dark enough to survive a 16px block.
        var clusterFill = Brush("BrandTintBrush");
        var clusterEdge = Brush("BrandTintBorderBrush");
        var clusterInk = Brush("BrandActionBrush");
        var built = new Palette(
            theme,
            culture,
            anchor,
            faces,
            clusterFill,
            PenOf(clusterEdge),
            clusterInk,
            PenOf(Tint(clusterInk, HatchStrength)),
            PenOf(Brush("SegmentErrorEdgeBrush")));

        lock (PaletteGate)
        {
            if (!SharedPalettes.TryGetValue(theme, out var existing) || ReferenceEquals(existing.AnchorBrush, anchor))
            {
                SharedPalettes[theme] = built;
            }
        }

        return palette = built;
    }

    /// <summary>Snaps a horizontal position onto the device pixel grid, so no edge lands on a half-scanline.</summary>
    private static double Snap(double value, double scale) => scale > 0 ? Math.Round(value * scale) / scale : value;

    private static StreamGeometry CreateActivePointerGeometry()
    {
        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        context.BeginFigure(new Point(0, 0), isFilled: true);
        context.LineTo(new Point(-4.5, 6.5));
        context.LineTo(new Point(4.5, 6.5));
        context.EndFigure(isClosed: true);
        return geometry;
    }

    private void DrawSlot(
        DrawingContext context,
        TurnBarViewModel bar,
        Palette activePalette,
        int pulseBucket,
        double scale,
        int slot,
        TurnBarSlot geometry,
        Rect rect)
    {
        var step = bar.Steps[geometry.First];

        // The slot the open drawer belongs to stays at full strength while every other closed segment sits back: the panel below
        // names it, and a segment that dims as the reader opens it is the one thing they cannot find again. It is the slot
        // holding the selected step, not the shape the slot had when the drawer opened - a step landing or a running one
        // growing re-cuts the bar under it.
        var current = bar.SelectionCovers(geometry.First, geometry.Count);
        IBrush pointerBrush;

        if (geometry.IsCluster)
        {
            context.DrawRectangle(activePalette.ClusterFill, activePalette.ClusterPen, rect, Radius, Radius);
            DrawHatch(context, activePalette.HatchPen, rect);
            DrawClusterLabel(context, activePalette, geometry.Count, rect);
            pointerBrush = activePalette.ClusterInk;
        }
        else
        {
            var face = activePalette.Faces[(int)step.Family];

            // Hover and the open selection lift a closed segment to full opacity; the running one is already there. Failure keeps
            // the family's fill and only turns its edge red - there is no success colour to lose.
            var full = current || slot == hotSlot || step.SegmentIsLive;
            var fill = full ? face.Fill : face.DoneFill;
            var edge = step.SegmentIsError ? activePalette.ErrorPen : full ? face.EdgePen : face.DoneEdgePen;
            context.DrawRectangle(fill, edge, rect, Radius, Radius);

            if (step.SegmentIsLive && !step.ExcludesWait && face.PulseBrushes[pulseBucket] is { } wash)
            {
                // The pulse: a wash of the family's own ink breathing over the fill, with the growing width as the real hint.
                context.DrawRectangle(wash, null, rect, Radius, Radius);
            }

            DrawStepLabel(context, activePalette, face, geometry.First, step, rect);
            pointerBrush = face.Fill;
        }

        if (current && bar.HasDrawer)
        {
            var cx = Snap(rect.X + (rect.Width / 2), scale);
            using (context.PushTransform(Matrix.CreateTranslation(cx, BarHeight + 1.5)))
            {
                context.DrawGeometry(pointerBrush, null, ActivePointerGeometry);
            }

            ActiveIndicatorX = cx;
        }
    }

    /// <summary>
    /// A segment's own text, in the two widths it can be drawn at: `bash 2.4s` when the segment is wide enough, the bare name
    /// when only that fits, and nothing at all below that. Text never leaves its segment, so a narrow neighbour is never read
    /// through - the tooltip carries the rest.
    /// </summary>
    private static void DrawClusterLabel(DrawingContext context, Palette activePalette, int count, Rect rect)
    {
        if (rect.Width < MinMeasurableLabelWidth)
        {
            return;
        }

        var text = activePalette.ClusterText(count);
        if (!Fits(rect, text))
        {
            return;
        }

        context.DrawText(text, new Point(rect.X + ((rect.Width - text.Width) / 2), (BarHeight - text.Height) / 2));
    }

    private void DrawStepLabel(
        DrawingContext context,
        Palette activePalette,
        Face face,
        int stepIndex,
        TurnStepViewModel step,
        Rect rect)
    {
        if (rect.Width < MinMeasurableLabelWidth)
        {
            return;
        }

        var fullText = GetOrBuildFullLabel(activePalette, face, stepIndex, step);
        if (Fits(rect, fullText))
        {
            DrawCenteredText(context, fullText, rect);
            return;
        }

        // When the full "name duration" overflows (common for verbose ACP tool titles like "Read D:\...\File.cs"),
        // fit a compact "name duration" / "prefix… duration" cached per width bucket so both tool name and elapsed time
        // stay visible on the bar without per-frame allocations.
        var fitted = GetOrBuildFittedLabel(activePalette, face, stepIndex, step, rect);
        if (fitted is not null)
        {
            DrawCenteredText(context, fitted, rect);
        }
    }

    private static void DrawCenteredText(DrawingContext context, FormattedText text, Rect rect) =>
        context.DrawText(text, new Point(rect.X + ((rect.Width - text.Width) / 2), (BarHeight - text.Height) / 2));

    private FormattedText? GetOrBuildFittedLabel(
        Palette activePalette,
        Face face,
        int stepIndex,
        TurnStepViewModel step,
        Rect rect)
    {
        var widthBucket = (int)Math.Floor(rect.Width);
        ref var cache = ref labels[stepIndex];
        var frozen = !step.SegmentIsLive;
        var stamp = frozen ? default : step.SegmentDurationStamp;
        if (cache.FittedWidthBucket == widthBucket
            && ReferenceEquals(cache.Step, step)
            && ReferenceEquals(cache.Palette, activePalette)
            && cache.Closed == frozen
            && (frozen || cache.Stamp == stamp))
        {
            return cache.Fitted;
        }

        var built = FitNarrowLabel(activePalette, face, step, rect);
        cache.FittedWidthBucket = widthBucket;
        cache.Fitted = built;
        return built;
    }

    private static FormattedText? FitNarrowLabel(
        Palette activePalette,
        Face face,
        TurnStepViewModel step,
        Rect rect)
    {
        var label = step.Label;
        var duration = step.SegmentDurationText;
        var compact = CompactSegmentLabel(label);

        if (!string.Equals(compact, label, StringComparison.Ordinal))
        {
            var compactWithDuration = Text(string.Concat(compact, " ", duration), face.Ink, activePalette.Culture);
            if (Fits(rect, compactWithDuration))
            {
                return compactWithDuration;
            }
        }

        // Binary-search the longest trimmed prefix that still keeps the elapsed duration visible beside it.
        var source = compact.Length > 0 ? compact : label;
        if (source.Length > 2)
        {
            var durationOnly = Text(string.Concat("… ", duration), face.Ink, activePalette.Culture);
            if (Fits(rect, durationOnly))
            {
                var low = 1;
                var high = source.Length - 1;
                FormattedText? best = null;
                while (low <= high)
                {
                    var mid = low + ((high - low) / 2);
                    var sliceEnd = mid > 1 && char.IsHighSurrogate(source[mid - 1]) ? mid - 1 : mid;
                    var candidate = Text(string.Concat(source.AsSpan(0, sliceEnd).TrimEnd(), "… ", duration), face.Ink, activePalette.Culture);
                    if (Fits(rect, candidate))
                    {
                        best = candidate;
                        low = mid + 1;
                    }
                    else
                    {
                        high = mid - 1;
                    }
                }

                if (best is not null)
                {
                    return best;
                }
            }
        }

        var shortText = activePalette.ShortText(step.Family, label, face.Ink);
        if (Fits(rect, shortText))
        {
            return shortText;
        }

        if (!string.Equals(compact, label, StringComparison.Ordinal))
        {
            var compactText = Text(compact, face.Ink, activePalette.Culture);
            if (Fits(rect, compactText))
            {
                return compactText;
            }
        }

        var firstToken = FirstTokenOf(source);
        if (firstToken.Length > 0 && !string.Equals(firstToken, source, StringComparison.Ordinal))
        {
            var tokenWithDuration = Text(string.Concat(firstToken, " ", duration), face.Ink, activePalette.Culture);
            if (Fits(rect, tokenWithDuration))
            {
                return tokenWithDuration;
            }

            var tokenText = activePalette.ShortText(step.Family, firstToken, face.Ink);
            if (Fits(rect, tokenText))
            {
                return tokenText;
            }
        }

        var elapsedOnly = Text(duration, face.Ink, activePalette.Culture);
        return Fits(rect, elapsedOnly) ? elapsedOnly : null;
    }

    /// <summary>
    /// Shortens verbose tool titles (such as ACP <c>tool_call.title</c> carrying a full file path like
    /// <c>Read D:\repo\src\File.cs</c>) to <c>Read File.cs</c> while leaving short built-in names untouched.
    /// </summary>
    internal static string CompactSegmentLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return string.Empty;
        }

        var trimmed = label.Trim();
        var sep = trimmed.IndexOfAny([' ', '\t']);
        if (sep <= 0)
        {
            var lastSlash = trimmed.LastIndexOfAny(['/', '\\']);
            return lastSlash >= 0 && lastSlash + 1 < trimmed.Length ? trimmed[(lastSlash + 1)..] : trimmed;
        }

        var verb = trimmed[..sep];
        var rest = trimmed[(sep + 1)..].Trim();
        if (rest.Length == 0)
        {
            return verb;
        }

        // Collapse a single path argument ("Read D:\a\b\File.cs" -> "Read File.cs") for compact bar display.
        if (rest.IndexOfAny([' ', '\t']) < 0)
        {
            var clean = rest.TrimEnd('/', '\\');
            var slash = clean.LastIndexOfAny(['/', '\\']);
            if (slash >= 0 && slash + 1 < clean.Length)
            {
                return string.Concat(verb, " ", clean[(slash + 1)..]);
            }
        }

        return trimmed;
    }

    private static string FirstTokenOf(string text)
    {
        var sep = text.IndexOfAny([' ', '\t', ':']);
        return sep > 0 ? text[..sep] : text;
    }

    private static bool Fits(Rect rect, FormattedText? text) =>
        text is not null && rect.Width >= text.Width + (LabelPadding * 2);

    /// <summary>
    /// The mark a merged run wears: short diagonals of the block's own hairline colour, clipped to its own rounded rect.
    /// The clip is pushed as a value: a geometry handed to <see cref="DrawingContext.PushGeometryClip"/> is kept by reference
    /// as one compositor render resource, so a shared mutable geometry moved from block to block collapses every block's clip
    /// onto the last one - the earlier aggregates drew their hatch into a clip that no longer covered them.
    /// </summary>
    private static void DrawHatch(DrawingContext context, IPen hatchPen, Rect rect)
    {
        using (context.PushClip(new RoundedRect(rect, Radius, Radius)))
        {
            for (var offset = -BarHeight; offset < rect.Width; offset += 5)
            {
                context.DrawLine(hatchPen, new Point(rect.X + offset, rect.Bottom), new Point(rect.X + offset + BarHeight, rect.Y));
            }
        }
    }

    private FormattedText GetOrBuildFullLabel(Palette activePalette, Face face, int stepIndex, TurnStepViewModel step)
    {
        if (labels.Length <= stepIndex)
        {
            var size = Math.Max(8, labels.Length == 0 ? 8 : labels.Length * 2);
            while (size <= stepIndex)
            {
                size *= 2;
            }

            Array.Resize(ref labels, size);
        }

        if (stepIndex >= usedLabels)
        {
            usedLabels = stepIndex + 1;
        }

        ref var cache = ref labels[stepIndex];
        var frozen = !step.SegmentIsLive;
        var stamp = frozen ? default : step.SegmentDurationStamp;
        if (cache.Full is { } existing
            && ReferenceEquals(cache.Step, step)
            && ReferenceEquals(cache.Palette, activePalette)
            && cache.Closed == frozen
            && (frozen || cache.Stamp == stamp))
        {
            return existing;
        }

        // `bash 2.4s` on a single segment: the label says which step it was and how long it took (a background job uses its
        // own elapsed time).
        var full = Text(string.Concat(step.Label, " ", step.SegmentDurationText), face.Ink, activePalette.Culture);
        cache.Step = step;
        cache.Palette = activePalette;
        cache.Closed = frozen;
        cache.Stamp = stamp;
        cache.Full = full;
        cache.FittedWidthBucket = -1;
        cache.Fitted = null;
        return full;
    }

    private static FormattedText Text(string text, IBrush ink, CultureInfo culture) => new(
        text,
        culture,
        FlowDirection.LeftToRight,
        DefaultTypeface,
        10,
        ink);

    /// <summary>The same colour at a lower opacity, for a fill or an edge that must stay in its family.</summary>
    private static IBrush Tint(IBrush brush, double opacity) =>
        brush is ISolidColorBrush solid
            ? new ImmutableSolidColorBrush(solid.Color, opacity)
            : brush;

    private static IPen PenOf(IBrush brush) => brush switch
    {
        IImmutableBrush immutable => new ImmutablePen(immutable, 1),
        ISolidColorBrush solid => new ImmutablePen(new ImmutableSolidColorBrush(solid.Color, solid.Opacity), 1),
        _ => new Pen(brush, 1),
    };

    private struct LabelCache
    {
        public TurnStepViewModel? Step;
        public Palette? Palette;
        public bool Closed;
        public TextFormat.DurationStamp Stamp;
        public FormattedText? Full;
        public int FittedWidthBucket;
        public FormattedText? Fitted;
    }

    /// <summary>Shared theme palette, pens, pulse brushes, and invariant label text for one theme and UI culture.</summary>
    private sealed class Palette
    {
        internal const int PulseSteps = 32;
        private const int PrewarmedClusterLimit = 64;
        private const int MaxShortLabelsPerFamily = 128;

        private readonly Lock cacheGate = new();
        private readonly FormattedText?[] clusterTexts = new FormattedText?[PrewarmedClusterLimit + 1];
        private Dictionary<int, FormattedText>? overflowClusterTexts;
        private readonly Dictionary<string, FormattedText>[] shortTexts;

        internal Palette(
            ThemeVariant theme,
            CultureInfo culture,
            IBrush anchorBrush,
            Face[] faces,
            IBrush clusterFill,
            IPen clusterPen,
            IBrush clusterInk,
            IPen hatchPen,
            IPen errorPen)
        {
            Theme = theme;
            Culture = culture;
            AnchorBrush = anchorBrush;
            Faces = faces;
            ClusterFill = clusterFill;
            ClusterPen = clusterPen;
            ClusterInk = clusterInk;
            HatchPen = hatchPen;
            ErrorPen = errorPen;
            shortTexts = new Dictionary<string, FormattedText>[Families];
            for (var index = 0; index < Families; index++)
            {
                shortTexts[index] = new Dictionary<string, FormattedText>(StringComparer.Ordinal);
            }
        }

        internal ThemeVariant Theme { get; }

        internal CultureInfo Culture { get; }

        internal IBrush AnchorBrush { get; }

        internal Face[] Faces { get; }

        internal IBrush ClusterFill { get; }

        internal IPen ClusterPen { get; }

        internal IBrush ClusterInk { get; }

        internal IPen HatchPen { get; }

        internal IPen ErrorPen { get; }

        internal FormattedText ClusterText(int count)
        {
            if (count > 0 && count <= PrewarmedClusterLimit)
            {
                if (clusterTexts[count] is { } existing)
                {
                    return existing;
                }

                lock (cacheGate)
                {
                    return clusterTexts[count] ??= Text("+" + count.ToString(CultureInfo.InvariantCulture), ClusterInk, Culture);
                }
            }

            lock (cacheGate)
            {
                overflowClusterTexts ??= [];
                if (overflowClusterTexts.TryGetValue(count, out var cached))
                {
                    return cached;
                }

                var built = Text("+" + count.ToString(CultureInfo.InvariantCulture), ClusterInk, Culture);
                if (overflowClusterTexts.Count < 128)
                {
                    overflowClusterTexts[count] = built;
                }

                return built;
            }
        }

        internal FormattedText ShortText(StepFamily family, string label, IBrush ink)
        {
            var map = shortTexts[(int)family];
            lock (cacheGate)
            {
                if (map.TryGetValue(label, out var cached))
                {
                    return cached;
                }

                var built = Text(label, ink, Culture);
                if (map.Count < MaxShortLabelsPerFamily)
                {
                    map[label] = built;
                }

                return built;
            }
        }
    }

    /// <summary>One segment family, read from the token sheet once per theme: fill, edge and ink of one kind of step.</summary>
    private sealed class Face
    {
        private Face(IBrush fill, IBrush edge, IBrush ink)
        {
            Fill = fill;
            EdgePen = PenOf(edge);
            Ink = ink;
            DoneFill = Tint(fill, DoneOpacity);
            DoneEdgePen = PenOf(Tint(edge, DoneOpacity));
            PulseBrushes = new ImmutableSolidColorBrush?[Palette.PulseSteps];
            if (ink is ISolidColorBrush solid)
            {
                for (var step = 0; step < Palette.PulseSteps; step++)
                {
                    var phase = (double)step / Palette.PulseSteps;
                    var strength = 0.06 + 0.10 * Math.Sin(phase * Math.PI * 2);
                    if (strength > 0)
                    {
                        PulseBrushes[step] = new ImmutableSolidColorBrush(solid.Color, strength);
                    }
                }
            }
        }

        internal IBrush Fill { get; }

        internal IPen EdgePen { get; }

        internal IBrush Ink { get; }

        internal IBrush DoneFill { get; }

        internal IPen DoneEdgePen { get; }

        internal ImmutableSolidColorBrush?[] PulseBrushes { get; }

        internal static Face Of(IBrush fill, IBrush edge, IBrush ink) => new(fill, edge, ink);
    }

    // ------------------------------------------------------------------ pointer

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        if (pos.Y > BarHeight)
        {
            hotPointerX = double.NaN;
            if (hotSlot >= 0)
            {
                hotSlot = -1;
                HideTip();
                InvalidateVisual();
            }

            return;
        }

        hotPointerX = pos.X;
        var slot = SlotAt(pos.X);
        if (slot == hotSlot)
        {
            return;
        }

        hotSlot = slot;
        if (slot < 0)
        {
            HideTip();
        }
        else
        {
            ShowTip(slot);
        }

        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        hotPointerX = double.NaN;
        hotSlot = -1;
        tipRefreshQueued = false;
        tipHideQueued = false;
        HideTip();
        InvalidateVisual();
    }

    /// <summary>
    /// The tip of one segment, opened above it: the bar is one control, so the tip is a card of its own placed on the window's
    /// overlay layer above the hovered slot - anchored to the control instead it would drift to the bar's centre and hang
    /// wherever the reader happened to enter. It lives on the overlay layer rather than in a popup element because that is the
    /// one route the window already proves (a chip's picker uses it too); a platform popup of its own was left invisible here.
    /// </summary>
    private void ShowTip(int slot)
    {
        tipAnchor = SlotRect(slot);
        tipLayoutVersion = Bar?.LayoutVersion ?? -1;
        if (OverlayLayer.GetOverlayLayer(this) is not { } layer)
        {
            return;
        }

        if (tip is null)
        {
            tipText = ToolTipText.Wrap(string.Empty);
            tip = new Border
            {
                // The card is the tooltip's own look (Border.tip-card, defined beside the ToolTip rule).
                Classes = { "tip-card" },
                Child = tipText,
                IsHitTestVisible = false,
                IsVisible = false,
            };
        }

        if (!ReferenceEquals(tipLayer, layer))
        {
            (tip.Parent as Panel)?.Children.Remove(tip);
            layer.Children.Add(tip);
            tipLayer = layer;
        }

        tipText!.Text = Tooltip(slot);
        tip.IsVisible = true;
        tip.Measure(Size.Infinity);
        Place(layer);
    }

    /// <summary>Puts the card above the hovered slot, centred on it: inside the window, and below the bar when above has no room.</summary>
    private void Place(OverlayLayer layer)
    {
        if (tip is not { } card
            || this.TranslatePoint(new Point(tipAnchor.X + (tipAnchor.Width / 2), 0), layer) is not { } anchor)
        {
            return;
        }

        var size = card.DesiredSize;
        var x = Math.Clamp(anchor.X - (size.Width / 2), 0, Math.Max(0, layer.Bounds.Width - size.Width));
        var y = anchor.Y - size.Height - TipGap;
        if (y < 0)
        {
            y = Math.Min(anchor.Y + BarHeight + TipGap, Math.Max(0, layer.Bounds.Height - size.Height));
        }

        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
    }

    /// <summary>
    /// The rectangle the open tip is anchored to, or null while no tip is open: the hovered segment's own slot, which is what
    /// "the tip belongs to that segment" means in geometry. Read by the test that holds it in place.
    /// </summary>
    internal Rect? TipAnchor => tip is { IsVisible: true } ? tipAnchor : null;

    private void HideTip()
    {
        if (tip is not null)
        {
            tip.IsVisible = false;
        }
    }

    /// <summary>
    /// Keeps a stationary pointer's hover synced with the latest layout without mutating tip layout inside the render pass:
    /// re-resolves <see cref="hotSlot"/> by pointer X when available, and posts any tip hide or refresh onto the UI thread.
    /// </summary>
    private void SyncHoverAfterLayout(TurnBarViewModel bar, bool recomputed)
    {
        if (!double.IsNaN(hotPointerX))
        {
            var resolved = SlotAt(hotPointerX);
            var slotChanged = resolved != hotSlot;
            hotSlot = resolved;
            if (hotSlot < 0)
            {
                if (tip is { IsVisible: true } && !tipHideQueued)
                {
                    tipHideQueued = true;
                    Dispatcher.UIThread.Post(hideTipAction, DispatcherPriority.Background);
                }
            }
            else if (slotChanged || (recomputed && (SlotRect(hotSlot) != tipAnchor || bar.HasTickingStep || bar.LayoutVersion != tipLayoutVersion)))
            {
                if (!tipRefreshQueued)
                {
                    tipRefreshQueued = true;
                    Dispatcher.UIThread.Post(refreshTipAction, DispatcherPriority.Background);
                }
            }

            return;
        }

        if (hotSlot >= 0 && (hotSlot >= slotCount || slots[hotSlot].Width <= 0))
        {
            hotSlot = -1;
        }

        if (hotSlot < 0 && tip is { IsVisible: true } && !tipHideQueued)
        {
            tipHideQueued = true;
            Dispatcher.UIThread.Post(hideTipAction, DispatcherPriority.Background);
        }
    }

    private void RefreshTipIfStillHovered()
    {
        tipRefreshQueued = false;
        if (hotSlot >= 0 && hotSlot < slotCount && slots[hotSlot].Width > 0 && Bar is not null && !double.IsNaN(hotPointerX))
        {
            ShowTip(hotSlot);
        }
        else
        {
            HideTip();
        }
    }

    private void HideTipIfStillUnhovered()
    {
        tipHideQueued = false;
        if (hotSlot < 0)
        {
            HideTip();
        }
    }

    /// <summary>One slot's drawn rectangle, in this control's coordinates: the tip's anchor.</summary>
    private Rect SlotRect(int slot)
    {
        var left = HalfInset;
        var visible = 0;
        for (var index = 0; index < slot; index++)
        {
            var width = slots[index].Width;
            if (width <= 0)
            {
                continue;
            }

            if (visible++ > 0)
            {
                left += TurnBarLayout.Gap;
            }

            left += width;
        }

        var targetWidth = slots[slot].Width;
        if (targetWidth > 0 && visible > 0)
        {
            left += TurnBarLayout.Gap;
        }

        return new Rect(left, 0, Math.Max(0, targetWidth), BarHeight);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pos = e.GetPosition(this);
        if (pos.Y > BarHeight)
        {
            return;
        }

        var slot = SlotAt(pos.X);
        if (slot < 0 || Bar is not { } bar)
        {
            return;
        }

        var geometry = slots[slot];
        bar.Select(geometry.First, geometry.Count);
        e.Handled = true;
    }

    private int SlotAt(double x)
    {
        var left = HalfInset;
        var visible = 0;
        for (var slot = 0; slot < slotCount; slot++)
        {
            var width = slots[slot].Width;
            if (width <= 0)
            {
                continue;
            }

            if (visible++ > 0)
            {
                left += TurnBarLayout.Gap;
            }

            var right = left + width;
            if (x >= left && x <= right)
            {
                return slot;
            }

            left = right;
        }

        return -1;
    }

    private string Tooltip(int slot)
    {
        var bar = Bar;
        if (bar is null)
        {
            return string.Empty;
        }

        var geometry = slots[slot];
        if (!geometry.IsCluster)
        {
            var step = bar.Steps[geometry.First];
            return step.Detail.Length == 0 ? step.Title : step.Title + "\n" + step.Detail;
        }

        var total = TimeSpan.Zero;
        var count = geometry.Count;
        var names = ArrayPool<string>.Shared.Rent(count);
        var tallies = ArrayPool<int>.Shared.Rent(count);
        var unique = 0;
        try
        {
            for (var offset = 0; offset < count; offset++)
            {
                var step = bar.Steps[geometry.First + offset];
                total += step.Duration;
                var label = step.Label;
                var found = false;
                for (var index = 0; index < unique; index++)
                {
                    if (string.Equals(names[index], label, StringComparison.Ordinal))
                    {
                        tallies[index]++;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    names[unique] = label;
                    tallies[unique] = 1;
                    unique++;
                }
            }

            var header = TurnBarText.Cluster + " · " + TurnBarText.Steps(count) + " · " + TextFormat.Elapsed(total);
            var builder = new System.Text.StringBuilder(header.Length + 1 + (unique * 16));
            builder.Append(header).Append('\n');
            Span<char> number = stackalloc char[16];
            for (var index = 0; index < unique; index++)
            {
                if (index > 0)
                {
                    builder.Append(" · ");
                }

                builder.Append(names[index]).Append('×');
                tallies[index].TryFormat(number, out var written, provider: CultureInfo.InvariantCulture);
                builder.Append(number[..written]);
            }

            return builder.ToString();
        }
        finally
        {
            Array.Clear(names, 0, unique);
            ArrayPool<string>.Shared.Return(names);
            ArrayPool<int>.Shared.Return(tallies);
        }
    }
}
