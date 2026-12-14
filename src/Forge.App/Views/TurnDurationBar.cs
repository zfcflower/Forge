using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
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

    /// <summary>Two corners' worth of width: a segment narrower than this could not show both rounds, so it merges instead.</summary>
    private const double Radius = 3;

    /// <summary>
    /// The bar draws inside its own box by this much. A 1px stroke is centred on the rect's edge, so a rect ending exactly on
    /// the control's right edge shows half a border: the running step, always the last segment, read as if its shape were cut
    /// off. Half a pixel on each side keeps every stroke whole; the geometry is then snapped to device pixels so no edge lands
    /// on a fractional scanline and reads as a jagged corner.
    /// </summary>
    private const double Inset = 1;

    /// <summary>What a label keeps on either side of itself; a segment narrower than its text plus this draws no text.</summary>
    private const double LabelPadding = 3;

    /// <summary>A closed segment sits back; a running or hovered one comes forward.</summary>
    private const double DoneOpacity = 0.85;

    private double[] durations = new double[16];
    private byte[] flags = new byte[16];
    private TurnBarSlot[] slots = new TurnBarSlot[16];
    private LabelCache[] labels = new LabelCache[16];
    private int slotCount;
    private int labelCount;
    private TurnBarViewModel? measuredFor;
    private DispatcherTimer? pulse;
    private Face?[] faces = new Face?[Families];
    private IBrush? clusterFill;
    private IBrush? clusterEdge;
    private IBrush? clusterInk;
    private Pen? clusterPen;
    private Pen? hatchPen;
    private Pen? errorPen;
    private int hotSlot = -1;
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

    /// <summary>How many <see cref="StepFamily"/> values there are: one face per value, indexed by the enum.</summary>
    private static readonly int Families = Enum.GetValues<StepFamily>().Length;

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
        HideTip();
        if (tip is { } card)
        {
            (card.Parent as Panel)?.Children.Remove(card);
            tipLayer = null;
        }

        pulse?.Stop();
        if (Bar is { } bar)
        {
            bar.PropertyChanged -= OnBarChanged;
        }
    }

    private void InvalidateBrushes()
    {
        faces = new Face?[Families];
        clusterFill = clusterEdge = clusterInk = null;
        clusterPen = hatchPen = errorPen = null;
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
            labels = new LabelCache[steps.Count];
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

        // A bar that lost the hovered slot (a rebuild, a collapse) must drop the tip with it.
        if (hotSlot >= slotCount)
        {
            hotSlot = -1;
            HideTip();
        }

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
        if (faces[(int)StepFamily.Thinking] is not null)
        {
            return;
        }

        foreach (var family in Enum.GetValues<StepFamily>())
        {
            faces[(int)family] = Face.Of(
                Brush(SegmentFamilies.Fill(family)),
                Brush(SegmentFamilies.Edge(family)),
                Brush(SegmentFamilies.Ink(family)));
        }

        // A merged run is not one kind of step, so it wears the brand's pale pair instead of any family's saturated fill: the
        // reader sees "several steps together", and the hatching has an ink dark enough to survive a 16px block.
        clusterFill = Brush("BrandTintBrush");
        clusterEdge = Brush("BrandTintBorderBrush");
        clusterInk = Brush("BrandActionBrush");
        clusterPen = new Pen(clusterEdge, 1);
        hatchPen = new Pen(Tint(clusterInk, HatchStrength), 1);
        errorPen = new Pen(Brush("SegmentErrorEdgeBrush"), 1);
    }

    /// <summary>Snaps a horizontal position onto the device pixel grid, so no edge lands on a half-scanline.</summary>
    private static double Snap(double value, double scale) => scale > 0 ? Math.Round(value * scale) / scale : value;

    private void DrawSlot(DrawingContext context, TurnBarViewModel bar, int slot, Rect rect)
    {
        var geometry = slots[slot];
        var step = bar.Steps[geometry.First];

        // The slot the open drawer belongs to stays at full strength while every other closed segment sits back: the panel below
        // names it, and a segment that dims as the reader opens it is the one thing they cannot find again.
        var current = bar.SelectionCount > 0 && geometry.First == bar.SelectionFirst && geometry.Count == bar.SelectionCount;

        if (geometry.IsCluster)
        {
            context.DrawRectangle(clusterFill, clusterPen, rect, Radius, Radius);
            DrawHatch(context, rect);
            DrawLabel(context, rect, Label(slot, geometry, step, clusterInk!), clusterInk!);
        }
        else
        {
            var face = faces[(int)step.Family]!;

            // Hover and the open selection lift a closed segment to full opacity; the running one is already there. Failure keeps
            // the family's fill and only turns its edge red - there is no success colour to lose.
            var full = current || slot == hotSlot || step.IsRunning;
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

            DrawLabel(context, rect, Label(slot, geometry, step, face.Ink), face.Ink);
        }
    }

    /// <summary>
    /// A segment's own text, in the two widths it can be drawn at: `bash 2.4s` when the segment is wide enough, the bare name
    /// when only that fits, and nothing at all below that. Text never leaves its segment, so a narrow neighbour is never read
    /// through - the tooltip carries the rest.
    /// </summary>
    private void DrawLabel(DrawingContext context, Rect rect, LabelPair pair, IBrush ink)
    {
        var text = Fits(rect, pair.Full) ? pair.Full : Fits(rect, pair.Short) ? pair.Short : null;
        if (text is null)
        {
            return;
        }

        context.DrawText(text, new Point(rect.X + ((rect.Width - text.Width) / 2), (BarHeight - text.Height) / 2));
    }

    private static bool Fits(Rect rect, FormattedText? text) =>
        text is not null && rect.Width >= text.Width + (LabelPadding * 2);

    /// <summary>
    /// The mark a merged run wears: short diagonals of the block's own hairline colour, clipped to its own rounded rect.
    /// The clip is pushed as a value: a geometry handed to <see cref="DrawingContext.PushGeometryClip"/> is kept by reference
    /// as one compositor render resource, so a shared mutable geometry moved from block to block collapses every block's clip
    /// onto the last one - the earlier aggregates drew their hatch into a clip that no longer covered them.
    /// </summary>
    private void DrawHatch(DrawingContext context, Rect rect)
    {
        using (context.PushClip(new RoundedRect(rect, Radius, Radius)))
        {
            for (var offset = -BarHeight; offset < rect.Width + BarHeight; offset += 5)
            {
                context.DrawLine(hatchPen!, new Point(rect.X + offset, rect.Bottom), new Point(rect.X + offset + BarHeight, rect.Y));
            }
        }
    }

    private LabelPair Label(int slot, TurnBarSlot geometry, TurnStepViewModel step, IBrush ink)
    {
        if (labels.Length <= slot)
        {
            Array.Resize(ref labels, Math.Max(slot + 1, labels.Length * 2));
        }

        var cache = labels[slot];
        var frozen = !step.IsRunning;
        if (frozen && cache.Cached && cache.Cluster == geometry.IsCluster
            && cache.First == geometry.First && cache.Count == geometry.Count)
        {
            return cache.Pair;
        }

        // `bash 2.4s` on a single segment, `+9` on a merged run: the label says which step it was and how long it took.
        var pair = geometry.IsCluster
            ? new LabelPair(Text("+" + geometry.Count.ToString(CultureInfo.InvariantCulture), ink), null)
            : new LabelPair(Text(step.Label + " " + step.DurationText, ink), Text(step.Label, ink));
        if (frozen)
        {
            labels[slot] = new LabelCache
            {
                Cached = true,
                Cluster = geometry.IsCluster,
                First = geometry.First,
                Count = geometry.Count,
                Pair = pair,
            };
        }

        return pair;
    }

    private static FormattedText Text(string text, IBrush ink) => new(
        text,
        CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight,
        new Typeface(FontFamily.Default),
        10,
        ink);

    /// <summary>The same colour at a lower opacity, for a fill or an edge that must stay in its family.</summary>
    private static IBrush Tint(IBrush brush, double opacity) =>
        brush is ISolidColorBrush solid
            ? new ImmutableSolidColorBrush(solid.Color, opacity)
            : brush;

    /// <summary>A segment's two label widths; either may be null when that width is never drawn.</summary>
    private readonly record struct LabelPair(FormattedText? Full, FormattedText? Short);

    private struct LabelCache
    {
        public bool Cached;
        public bool Cluster;
        public int First;
        public int Count;
        public LabelPair Pair;
    }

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
        hotSlot = -1;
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

    /// <summary>One slot's drawn rectangle, in this control's coordinates: the tip's anchor.</summary>
    private Rect SlotRect(int slot)
    {
        var left = 0.0;
        for (var index = 0; index < slot; index++)
        {
            left += slots[index].Width + TurnBarLayout.Gap;
        }

        return new Rect(left, 0, Math.Max(0, slots[slot].Width), BarHeight);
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
            return step.Detail.Length == 0 ? step.Title : step.Title + "\n" + step.Detail;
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
