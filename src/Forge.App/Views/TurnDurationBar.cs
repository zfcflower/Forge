using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Storage;

namespace Forge.App.Views;

/// <summary>
/// One duration bar, drawn in a single pass: every segment, its fill, its label, the clustered runs' hatching and the
/// selection ring come out of one <see cref="Render"/>, so a turn with a hundred steps adds no controls to the tree and no
/// event handlers to the hit test. The geometry comes from <see cref="TurnBarLayout"/> (pure, allocation-free), the widths are
/// re-read every frame while the turn runs - the active step grows and the rest shrink by the same total, so the bar's size
/// never changes and the transcript above it never re-measures - and a pointer is resolved to a segment by walking the slots
/// the last pass produced.
/// </summary>
internal sealed class TurnDurationBar : Control
{
    public static readonly StyledProperty<TurnBarViewModel?> BarProperty =
        AvaloniaProperty.Register<TurnDurationBar, TurnBarViewModel?>(nameof(Bar));

    private const double BarHeight = 24;

    /// <summary>Soft enough to read as a segment rather than a slab, small enough that two neighbouring corners still keep a
    /// straight edge between them.</summary>
    private const double Radius = 6;

    private const double LabelMinWidth = 46;
    private const double ClusterLabelMinWidth = 38;

    /// <summary>
    /// The bar draws inside its own box by this much. A 1px stroke is centred on the rect's edge, so a rect ending exactly on
    /// the control's right edge shows half a border: the running step, always the last segment, read as if its shape were cut
    /// off. Half a pixel on each side keeps every stroke whole; the geometry is then snapped to device pixels so no edge lands
    /// on a fractional scanline and reads as a jagged corner.
    /// </summary>
    private const double Inset = 1;

    /// <summary>A closed segment sits back; a running, hovered or selected one comes forward.</summary>
    private const double DoneOpacity = 0.85;

    private double[] durations = new double[16];
    private byte[] flags = new byte[16];
    private TurnBarSlot[] slots = new TurnBarSlot[16];
    private FormattedText?[] labels = new FormattedText?[16];
    private int slotCount;
    private int labelCount;
    private TurnBarViewModel? measuredFor;
    private DispatcherTimer? pulse;
    private Face? thinkingFace;
    private Face? scriptFace;
    private Face? toolFace;
    private IBrush? band;
    private IBrush? clusterEdge;
    private IBrush? clusterInk;
    private IBrush? accent;
    private Pen? hairline;
    private Pen? hatchPen;
    private Pen? errorPen;
    private RectangleGeometry? clip;
    private int hotSlot = -1;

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
            previous.PropertyChanged -= OnBarChanged;
        }

        if (change.GetNewValue<TurnBarViewModel?>() is { } current)
        {
            current.PropertyChanged += OnBarChanged;
        }

        InvalidateVisual();
    }

    private void OnBarChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => InvalidateVisual();

    public TurnDurationBar()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => InvalidateBrushes();
    }

    public TurnBarViewModel? Bar
    {
        get => GetValue(BarProperty);
        set => SetValue(BarProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, BarHeight);

    protected override Size ArrangeOverride(Size finalSize) => finalSize;

    /// <summary>
    /// The frame clock of the running bar: only this control subscribes, only while one of its steps is still running, and
    /// it asks for one repaint of its own rectangle - no layout pass, no other row.
    /// </summary>
    private void EnsurePulse()
    {
        var running = Bar is { } bar && bar.Active is not null;
        if (!running)
        {
            pulse?.Stop();
            return;
        }

        if (pulse is null)
        {
            pulse = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
            {
                if (Bar is { } current && current.Active is not null)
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
        InvalidateBrushes();
        if (Bar is { } bar)
        {
            // A tab switch detaches and re-attaches the same controls: without this the bar stops noticing new steps.
            bar.PropertyChanged -= OnBarChanged;
            bar.PropertyChanged += OnBarChanged;
        }

        EnsurePulse();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        pulse?.Stop();
        if (Bar is { } bar)
        {
            bar.PropertyChanged -= OnBarChanged;
        }
    }

    private void InvalidateBrushes()
    {
        thinkingFace = scriptFace = toolFace = null;
        band = clusterEdge = clusterInk = accent = null;
        hairline = hatchPen = errorPen = null;
        labelCount = 0;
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
        var bar = Bar;
        if (bar is null)
        {
            return;
        }

        EnsurePulse();
        var steps = bar.Steps;
        if (steps.Count == 0)
        {
            return;
        }

        if (!ReferenceEquals(measuredFor, bar) || labelCount != steps.Count)
        {
            measuredFor = bar;
            labelCount = steps.Count;
            labels = new FormattedText?[steps.Count];
        }

        if (durations.Length < steps.Count)
        {
            durations = new double[steps.Count];
            flags = new byte[steps.Count];
            slots = new TurnBarSlot[steps.Count];
        }

        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            durations[index] = step.Duration.TotalMilliseconds;
            flags[index] = (byte)((step.IsError ? TurnBarLayout.FlagError : 0) | (step.IsRunning ? TurnBarLayout.FlagActive : 0));
        }

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        slotCount = TurnBarLayout.Compute(
            durations.AsSpan(0, steps.Count),
            flags.AsSpan(0, steps.Count),
            Math.Max(0, Bounds.Width - Inset),
            slots);

        EnsureBrushes();

        var x = 0.0;
        for (var slot = 0; slot < slotCount; slot++)
        {
            var geometry = slots[slot];
            var left = Snap(x, scale);
            var right = Snap(x + Math.Max(0, geometry.Width), scale);
            DrawSlot(context, bar, slot, new Rect(left, 0.5, Math.Max(0, right - left), BarHeight - Inset));
            x += geometry.Width + TurnBarLayout.Gap;
        }
    }

    private void EnsureBrushes()
    {
        if (thinkingFace is not null)
        {
            return;
        }

        thinkingFace = Face.Of(Brush("SegmentThinkingBrush"), Brush("SegmentThinkingEdgeBrush"), Brush("SegmentThinkingInkBrush"));
        scriptFace = Face.Of(Brush("SegmentScriptBrush"), Brush("SegmentScriptEdgeBrush"), Brush("SegmentScriptInkBrush"));
        toolFace = Face.Of(Brush("SegmentToolBrush"), Brush("SegmentToolEdgeBrush"), Brush("SegmentToolInkBrush"));
        band = Brush("PanelBandBrush");
        clusterEdge = Brush("BorderBrush");
        clusterInk = Brush("TextSecondaryBrush");
        accent = Brush("BrandActionBrush");
        hairline = new Pen(clusterEdge, 1);
        hatchPen = new Pen(clusterEdge, 1);
        errorPen = new Pen(Brush("SegmentErrorEdgeBrush"), 1);
    }

    /// <summary>Snaps a horizontal position onto the device pixel grid, so no edge lands on a half-scanline.</summary>
    private static double Snap(double value, double scale) => scale > 0 ? Math.Round(value * scale) / scale : value;

    private void DrawSlot(DrawingContext context, TurnBarViewModel bar, int slot, Rect rect)
    {
        var geometry = slots[slot];
        var step = bar.Steps[geometry.First];
        var selected = IsSelected(bar, geometry);

        if (geometry.IsCluster)
        {
            context.DrawRectangle(band, hairline, rect, Radius, Radius);
            DrawHatch(context, rect);
            if (rect.Width >= ClusterLabelMinWidth)
            {
                var count = Label(slot, geometry, step, clusterInk!);
                if (count is not null)
                {
                    context.DrawText(count, new Point(rect.X + Math.Max(4, (rect.Width - count.Width) / 2), (BarHeight - count.Height) / 2));
                }
            }
        }
        else
        {
            var face = FaceOf(step);

            // Hover and selection lift a closed segment to full opacity; the running one is already there. Failure keeps the
            // family's fill and only turns its edge red - there is no success colour to lose.
            var full = selected || slot == hotSlot || step.IsRunning;
            var fill = full ? face.Fill : face.DoneFill;
            var edge = step.IsError ? errorPen! : full ? face.EdgePen : face.DoneEdgePen;
            context.DrawRectangle(fill, edge, rect, Radius, Radius);

            if (step.IsRunning)
            {
                // The pulse: a wash of the family's own ink breathing over the fill, with the growing width as the real hint.
                var phase = (DateTimeOffset.Now.Millisecond % 1400) / 1400.0;
                var strength = 0.06 + 0.10 * Math.Sin(phase * Math.PI * 2);
                context.DrawRectangle(
                    face.Ink is ISolidColorBrush ink ? new ImmutableSolidColorBrush(ink.Color, Math.Max(0, strength)) : null,
                    null,
                    rect,
                    Radius,
                    Radius);
            }

            if (rect.Width >= LabelMinWidth)
            {
                var label = Label(slot, geometry, step, face.Ink);
                if (label is not null)
                {
                    context.DrawText(label, new Point(rect.X + Math.Max(4, (rect.Width - label.Width) / 2), (BarHeight - label.Height) / 2));
                }
            }
        }

        if (selected)
        {
            context.DrawRectangle(null, new Pen(accent, 2), rect.Inflate(-1), Radius - 1, Radius - 1);
        }
    }

    /// <summary>
    /// The mark a merged run wears: short diagonals of the block's own hairline colour, clipped to its rounded rect. The clip
    /// is the fix for the stripes that used to run across the neighbouring segments.
    /// </summary>
    private void DrawHatch(DrawingContext context, Rect rect)
    {
        clip ??= new RectangleGeometry();
        clip.Rect = rect;
        clip.RadiusX = Radius;
        clip.RadiusY = Radius;

        using (context.PushGeometryClip(clip))
        {
            for (var offset = -BarHeight; offset < rect.Width + BarHeight; offset += 5)
            {
                context.DrawLine(hatchPen!, new Point(rect.X + offset, rect.Bottom), new Point(rect.X + offset + BarHeight, rect.Y));
            }
        }
    }

    private bool IsSelected(TurnBarViewModel bar, TurnBarSlot geometry)
    {
        if (bar.Selected is not { } selected)
        {
            return false;
        }

        for (var offset = 0; offset < geometry.Count; offset++)
        {
            if (ReferenceEquals(bar.Steps[geometry.First + offset], selected))
            {
                return true;
            }
        }

        return false;
    }

    private FormattedText? Label(int slot, TurnBarSlot geometry, TurnStepViewModel step, IBrush textInk)
    {
        if (labels.Length <= geometry.First)
        {
            return null;
        }

        if (!step.IsRunning && labels[geometry.First] is { } cached)
        {
            return cached;
        }

        // `bash 2.4s` on a single segment, `+9` on a merged run: the label says which step it was and how long it took.
        var text = geometry.IsCluster
            ? "+" + geometry.Count.ToString(CultureInfo.InvariantCulture)
            : step.Label + " " + step.DurationText;
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default),
            10,
            textInk);
        if (!step.IsRunning)
        {
            labels[geometry.First] = formatted;
        }

        return formatted;
    }

    /// <summary>The family's colours: what the step is, not how it went.</summary>
    private Face FaceOf(TurnStepViewModel step) => step.Tool is { IsScript: true }
        ? scriptFace!
        : step.Kind == TurnStepKind.Thinking ? thinkingFace! : toolFace!;

    /// <summary>The same colour at a lower opacity, for a fill or an edge that must stay in its family.</summary>
    private static IBrush Tint(IBrush brush, double opacity) =>
        brush is ISolidColorBrush solid
            ? new ImmutableSolidColorBrush(solid.Color, opacity)
            : brush;

    /// <summary>One segment family, read from the token sheet once per theme: fill, edge and ink of one kind of step.</summary>
    private sealed class Face
    {
        private Face(IBrush fill, IBrush edge, IBrush ink)
        {
            Fill = fill;
            EdgePen = new Pen(edge, 1);
            Ink = ink;
            DoneFill = Tint(fill, DoneOpacity);
            DoneEdgePen = new Pen(Tint(edge, DoneOpacity), 1);
        }

        internal IBrush Fill { get; }

        internal IPen EdgePen { get; }

        internal IBrush Ink { get; }

        internal IBrush DoneFill { get; }

        internal IPen DoneEdgePen { get; }

        internal static Face Of(IBrush fill, IBrush edge, IBrush ink) => new(fill, edge, ink);
    }

    // ------------------------------------------------------------------ pointer

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var slot = SlotAt(e.GetPosition(this).X);
        if (slot != hotSlot)
        {
            hotSlot = slot;
            ToolTip.SetTip(this, slot < 0 ? null : Tooltip(slot));
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        hotSlot = -1;
        ToolTip.SetTip(this, null);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var slot = SlotAt(e.GetPosition(this).X);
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
        var left = 0.0;
        for (var slot = 0; slot < slotCount; slot++)
        {
            var right = left + slots[slot].Width;
            if (x >= left && x <= right)
            {
                return slot;
            }

            left = right + TurnBarLayout.Gap;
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
            return step.Title + "\n" + step.Detail;
        }

        var total = TimeSpan.Zero;
        for (var offset = 0; offset < geometry.Count; offset++)
        {
            total += bar.Steps[geometry.First + offset].Duration;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var offset = 0; offset < geometry.Count; offset++)
        {
            var label = bar.Steps[geometry.First + offset].Label;
            counts[label] = counts.TryGetValue(label, out var seen) ? seen + 1 : 1;
        }

        var parts = new System.Text.StringBuilder();
        foreach (var (name, count) in counts)
        {
            if (parts.Length > 0)
            {
                parts.Append(" · ");
            }

            parts.Append(name).Append('×').Append(count.ToString(CultureInfo.InvariantCulture));
        }

        return TurnBarText.Cluster + " · " + TurnBarText.Steps(geometry.Count) + " · " + TextFormat.Elapsed(total)
            + "\n" + parts;
    }
}
