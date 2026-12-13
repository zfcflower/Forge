using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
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
    private const double Radius = 4;
    private const double LabelMinWidth = 46;
    private const double ClusterLabelMinWidth = 38;

    private double[] durations = new double[16];
    private byte[] flags = new byte[16];
    private TurnBarSlot[] slots = new TurnBarSlot[16];
    private FormattedText?[] labels = new FormattedText?[16];
    private int slotCount;
    private int labelCount;
    private TurnBarViewModel? measuredFor;
    private DispatcherTimer? pulse;
    private IBrush? surface;
    private IBrush? border;
    private IBrush? success;
    private IBrush? danger;
    private IBrush? accent;
    private IBrush? band;
    private IBrush? ink;
    private IBrush? inkMuted;
    private IBrush? okFill;
    private IBrush? okEdge;
    private IBrush? errorFill;
    private IBrush? errorEdge;
    private IBrush? activeFill;
    private IBrush? activeEdge;
    private Pen? hairline;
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
        surface = border = success = danger = accent = band = ink = inkMuted = null;
        okFill = okEdge = errorFill = errorEdge = activeFill = activeEdge = null;
        hairline = null;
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

        slotCount = TurnBarLayout.Compute(
            durations.AsSpan(0, steps.Count),
            flags.AsSpan(0, steps.Count),
            Bounds.Width,
            slots);

        surface ??= Brush("SurfaceSubtleBrush");
        border ??= Brush("BorderBrush");
        success ??= Brush("StatusSuccessBrush");
        danger ??= Brush("StatusErrorBrush");
        accent ??= Brush("BrandActionBrush");
        band ??= Brush("PanelBandBrush");
        ink ??= Brush("TextOnBrandBrush");
        inkMuted ??= Brush("TextSecondaryBrush");
        hairline ??= new Pen(border, 1);
        okFill ??= Tint(success!, 0.13);
        okEdge ??= Tint(success!, 0.45);
        errorFill ??= Tint(danger!, 0.15);
        errorEdge ??= Tint(danger!, 0.5);
        activeFill ??= Tint(accent!, 0.16);
        activeEdge ??= Tint(accent!, 0.5);

        var x = 0.0;
        for (var slot = 0; slot < slotCount; slot++)
        {
            var geometry = slots[slot];
            var rect = new Rect(x, 0, Math.Max(0, geometry.Width), BarHeight);
            DrawSlot(context, bar, slot, rect);
            x += geometry.Width + TurnBarLayout.Gap;
        }

        if (hotSlot >= 0 && hotSlot < slotCount)
        {
            var hotslot = slots[hotSlot];
            var left = 0.0;
            for (var slot = 0; slot < hotSlot; slot++)
            {
                left += slots[slot].Width + TurnBarLayout.Gap;
            }

            context.DrawRectangle(null, new Pen(inkMuted, 1), new Rect(left, 0, hotslot.Width, BarHeight), Radius, Radius);
        }
    }

    private void DrawSlot(DrawingContext context, TurnBarViewModel bar, int slot, Rect rect)
    {
        var geometry = slots[slot];
        var step = bar.Steps[geometry.First];

        if (geometry.IsCluster)
        {
            context.DrawRectangle(band, hairline, rect, Radius, Radius);
            if (rect.Width >= ClusterLabelMinWidth)
            {
                var count = Label(slot, geometry, step, inkMuted!);
                if (count is not null)
                {
                    context.DrawText(count, new Point(rect.X + Math.Max(4, (rect.Width - count.Width) / 2), (BarHeight - count.Height) / 2));
                }
            }

            // The hatch that marks a merged run: short diagonals, clipped to the slot, drawn only while they are visible.
            var hatch = new Pen(border, 1);
            for (var offset = -BarHeight; offset < rect.Width + BarHeight; offset += 5)
            {
                var start = new Point(rect.X + offset, rect.Bottom);
                var end = new Point(rect.X + offset + BarHeight, rect.Y);
                context.DrawLine(hatch, start, end);
            }
        }
        else
        {
            var (fill, stroke, textInk) = Face(step);
            context.DrawRectangle(fill, stroke is null ? null : new Pen(stroke, 1), rect, Radius, Radius);

            if (step.IsRunning)
            {
                // The pulse: a soft wash that breathes, plus the bright growing edge the width itself already draws.
                var phase = (DateTimeOffset.Now.Millisecond % 1400) / 1400.0;
                var strength = 0.06 + 0.10 * Math.Sin(phase * Math.PI * 2);
                context.DrawRectangle(
                    accent is ISolidColorBrush solidAccent
                        ? new ImmutableSolidColorBrush(solidAccent.Color, Math.Max(0, strength))
                        : null,
                    null,
                    rect,
                    Radius,
                    Radius);
                context.DrawRectangle(ink, null, new Rect(rect.Right - 2, rect.Y, 2, rect.Height), 1, 1);
            }

            if (rect.Width >= (geometry.IsCluster ? ClusterLabelMinWidth : LabelMinWidth))
            {
                var label = Label(slot, geometry, step, textInk);
                if (label is not null)
                {
                    var textX = rect.X + Math.Max(4, (rect.Width - label.Width) / 2);
                    context.DrawText(label, new Point(textX, (BarHeight - label.Height) / 2));
                }
            }
        }

        if (bar.Selected is { } selected && IsSelected(bar, geometry, selected))
        {
            context.DrawRectangle(null, new Pen(accent, 2), rect.Inflate(-1), Radius, Radius);
        }
    }

    private static bool IsSelected(TurnBarViewModel bar, TurnBarSlot geometry, TurnStepViewModel selected)
    {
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

        // `bash 2.40s` on a single segment, `+9` on a merged run: the label says which step it was and how long it took.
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

    /// <summary>
    /// A segment's face: the family's light tint as the fill, a 1px edge of the same family one step lighter, and the family's
    /// readable colour as the ink - the prototype's "bright fill, light border, one hue" instead of a solid dark block. The
    /// tints are alphas of the theme's own status brand colours, so both themes keep one palette.
    /// </summary>
    private (IBrush Fill, IBrush? Stroke, IBrush Ink) Face(TurnStepViewModel step)
    {
        if (step.IsError)
        {
            return (errorFill!, errorEdge, danger!);
        }

        if (step.IsRunning)
        {
            return (activeFill!, activeEdge, accent!);
        }

        return step.Kind == TurnStepKind.Tool
            ? (okFill!, okEdge, success!)
            : (surface!, border, inkMuted!);
    }

    /// <summary>The same colour at a lower opacity, for a fill or an edge that must stay in its family.</summary>
    private static IBrush Tint(IBrush brush, double opacity) =>
        brush is ISolidColorBrush solid
            ? new ImmutableSolidColorBrush(solid.Color, opacity)
            : brush;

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
