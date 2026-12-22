using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.App.Views;

namespace Forge.App.Changes.Markdown;

/// <summary>One Markdown block in a <see cref="MarkdownBlockPanel"/>: either a realized control or, off screen, its cached
/// measured size, AST block and flattened selectable text segments.</summary>
internal sealed class MarkdownBlockEntry
{
    public required MdBlock Block { get; set; }

    public Control? Control { get; set; }

    public int CompleteLines { get; set; }

    public bool IsStable { get; set; }

    public bool CanVirtualize { get; set; } = true;

    public List<VirtualSelectableSegment>? VirtualSegments { get; set; }

    public Size DesiredSize { get; set; }

    public bool HasMeasuredSize { get; set; }

    public Thickness Margin { get; set; }
}

/// <summary>
/// Lays Markdown blocks out like a vertical <see cref="StackPanel"/>, but only keeps the blocks near the viewport attached:
/// a block scrolled out of the viewport gives up its control, text layout, shaped glyphs and composition draw list, keeping
/// only its measured height and flattened selectable text. The panel presents the whole ordered block list to
/// <see cref="SelectableCard"/> as one <see cref="ISelectableBlockSource"/>, so selection and copy stay exact even while
/// off-screen blocks have no controls.
/// </summary>
public sealed class MarkdownBlockPanel : StackPanel, ISelectableBlockSource
{
    private const double Overscan = 120;

    private readonly List<MarkdownBlockEntry> entries = [];
    private Rect viewport;
    private bool hasViewport;
    private bool checkQueued;
    private bool selectionRefreshQueued;
    private double measuredWidth = double.NaN;

    public MarkdownBlockPanel()
    {
        Orientation = Avalonia.Layout.Orientation.Vertical;
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        LayoutUpdated += (_, _) => RunRealizationCheck();
        ResourcesChanged += (_, _) => InvalidateVirtualHeights();
        ActualThemeVariantChanged += (_, _) => InvalidateVirtualHeights();
    }

    internal Func<MarkdownBlockEntry, Control>? ControlFactory { get; set; }

    internal Action<MarkdownBlockEntry, Control>? ControlReclaimer { get; set; }

    internal int Count => entries.Count;

    internal MarkdownBlockEntry this[int index] => entries[index];

    internal IReadOnlyList<MarkdownBlockEntry> Entries => entries;

    internal bool HasVirtualized
    {
        get
        {
            for (var index = 0; index < entries.Count; index++)
            {
                if (entries[index].Control is null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal void Add(MarkdownBlockEntry entry, Control control, bool canVirtualize = true)
    {
        entry.Control = control;
        entry.Margin = control.Margin;
        entry.DesiredSize = control.DesiredSize;
        entry.HasMeasuredSize = false;
        entry.CanVirtualize = canVirtualize && IsVirtualizable(control);
        entries.Add(entry);
        Children.Add(control);
        InvalidateMeasure();
        QueueRealizationCheck();
    }

    internal void AddVirtual(MarkdownBlockEntry entry)
    {
        entry.Control = null;
        entry.CanVirtualize = true;
        entry.IsStable = true;
        entry.HasMeasuredSize = false;
        entry.VirtualSegments = null;
        entries.Add(entry);
        InvalidateMeasure();
        QueueRealizationCheck();
    }

    internal void Truncate(int count)
    {
        if (entries.Count <= count)
        {
            return;
        }

        for (var index = entries.Count - 1; index >= count; index--)
        {
            var entry = entries[index];
            if (entry.Control is { } control)
            {
                Children.Remove(control);
                ControlReclaimer?.Invoke(entry, control);
            }

            entries.RemoveAt(index);
        }

        InvalidateMeasure();
        QueueSelectionRefresh();
        QueueRealizationCheck();
    }

    internal void MarkStable(int committed)
    {
        var changed = false;
        for (var index = 0; index < entries.Count; index++)
        {
            var stable = index < committed;
            if (entries[index].IsStable != stable)
            {
                entries[index].IsStable = stable;
                changed = true;
            }
        }

        if (changed)
        {
            QueueRealizationCheck();
        }
    }

    internal void NotifyContentChanged() => InvalidateMeasure();

    internal void RealizeAll()
    {
        if (!HasVirtualized || ControlFactory is null)
        {
            return;
        }

        var changed = false;
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Control is null)
            {
                RealizeEntry(index);
                changed = true;
            }
        }

        if (changed)
        {
            InvalidateMeasure();
            QueueSelectionRefresh();
        }
    }

    void ISelectableBlockSource.CollectSelectableBlocks(List<ISelectableBlock> target)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.Control is { } control)
            {
                SelectableBlockWalk.Collect(control, target);
            }
            else if (entry.VirtualSegments is { Count: > 0 } segments)
            {
                target.AddRange(segments);
            }
            else if (entry.VirtualSegments is null && MarkdownRenderer.CanStartVirtual(entry.Block))
            {
                var built = new List<VirtualSelectableSegment>();
                MarkdownRenderer.CollectVirtualSegments(entry.Block, built);
                entry.VirtualSegments = built;
                if (built.Count > 0)
                {
                    target.AddRange(built);
                }
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var widthChanged = double.IsFinite(availableSize.Width)
            && !double.IsNaN(measuredWidth)
            && Math.Abs(measuredWidth - availableSize.Width) > 0.5;
        if (widthChanged)
        {
            for (var index = 0; index < entries.Count; index++)
            {
                if (entries[index].Control is null)
                {
                    entries[index].HasMeasuredSize = false;
                }
            }
        }

        var width = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : double.IsFinite(measuredWidth)
                ? measuredWidth
                : 720.0;
        var fontSize = this.TryFindResource("FontSizeBase", ActualThemeVariant, out var fontValue) && fontValue is double d && d > 0
            ? d
            : 14.0;

        var scroller = FindScrollViewer();
        if (!hasViewport && scroller is not null)
        {
            TryMeasureViewport();
        }

        bool constrainWindow;
        double windowTop = 0;
        double windowBottom = 0;
        if (hasViewport && viewport.Width > 0 && viewport.Height > 0 && double.IsFinite(viewport.Top) && double.IsFinite(viewport.Bottom))
        {
            constrainWindow = true;
            windowTop = viewport.Top - Overscan;
            windowBottom = viewport.Bottom + Overscan;
        }
        else if (scroller is not null)
        {
            var fallbackHeight = scroller.Viewport.Height > 0
                ? scroller.Viewport.Height
                : scroller.Bounds.Height > 0
                    ? scroller.Bounds.Height
                    : TopLevel.GetTopLevel(this) is { } top
                        ? (top.ClientSize.Height > 0 ? top.ClientSize.Height : (double.IsFinite(top.Height) ? top.Height : 900.0))
                        : 900.0;
            constrainWindow = true;
            windowTop = -Overscan;
            windowBottom = fallbackHeight + Overscan;
        }
        else
        {
            constrainWindow = false;
        }

        var stackDesiredSize = default(Size);
        var layoutSlotSize = availableSize.WithHeight(double.PositiveInfinity);
        var spacing = Spacing;
        var hasVisibleChild = false;
        var realizedAny = false;
        var cursor = 0.0;

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.Control is null)
            {
                if (!entry.HasMeasuredSize)
                {
                    entry.DesiredSize = new Size(0, MarkdownRenderer.EstimateHeight(entry.Block, width, fontSize));
                }

                if (ControlFactory is not null)
                {
                    var intersects = !constrainWindow || (cursor + entry.DesiredSize.Height >= windowTop && cursor <= windowBottom);
                    if (!entry.CanVirtualize || !entry.IsStable || intersects)
                    {
                        RealizeEntry(index);
                        realizedAny = true;
                    }
                }
            }

            if (entry.Control is { } child)
            {
                child.Measure(layoutSlotSize);
                entry.Margin = child.Margin;
                entry.DesiredSize = child.DesiredSize;
                entry.HasMeasuredSize = true;
                entry.CanVirtualize = IsVirtualizable(child);
                if (child.IsVisible && !hasVisibleChild)
                {
                    hasVisibleChild = true;
                }

                stackDesiredSize = stackDesiredSize.WithWidth(Math.Max(stackDesiredSize.Width, entry.DesiredSize.Width));
                stackDesiredSize = stackDesiredSize.WithHeight(
                    stackDesiredSize.Height + (child.IsVisible ? spacing : 0) + entry.DesiredSize.Height);
                if (child.IsVisible)
                {
                    cursor += entry.DesiredSize.Height + spacing;
                }
            }
            else
            {
                hasVisibleChild = true;
                stackDesiredSize = stackDesiredSize.WithWidth(Math.Max(stackDesiredSize.Width, entry.DesiredSize.Width));
                stackDesiredSize = stackDesiredSize.WithHeight(stackDesiredSize.Height + spacing + entry.DesiredSize.Height);
                cursor += entry.DesiredSize.Height + spacing;
            }
        }

        if (hasVisibleChild)
        {
            stackDesiredSize = stackDesiredSize.WithHeight(stackDesiredSize.Height - spacing);
        }

        if (double.IsFinite(availableSize.Width))
        {
            measuredWidth = availableSize.Width;
        }

        if (widthChanged)
        {
            checkQueued = true;
        }

        if (selectionRefreshQueued || realizedAny)
        {
            selectionRefreshQueued = false;
            RefreshCardSelection();
        }

        return stackDesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rcChild = new Rect(finalSize);
        double previousChildSize = 0.0;
        var spacing = Spacing;

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.Control is { } child)
            {
                if (!child.IsVisible)
                {
                    continue;
                }

                rcChild = rcChild.WithY(rcChild.Y + previousChildSize);
                previousChildSize = child.DesiredSize.Height;
                rcChild = rcChild.WithHeight(previousChildSize);
                rcChild = rcChild.WithWidth(Math.Max(finalSize.Width, child.DesiredSize.Width));
                child.Arrange(rcChild);
                previousChildSize += spacing;
            }
            else
            {
                rcChild = rcChild.WithY(rcChild.Y + previousChildSize);
                previousChildSize = entry.DesiredSize.Height + spacing;
                rcChild = rcChild.WithHeight(entry.DesiredSize.Height);
                rcChild = rcChild.WithWidth(Math.Max(finalSize.Width, entry.DesiredSize.Width));
            }
        }

        return finalSize;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        QueueRealizationCheck();
    }

    private void OnEffectiveViewportChanged(object? sender, Avalonia.Layout.EffectiveViewportChangedEventArgs e)
    {
        viewport = e.EffectiveViewport;
        hasViewport = true;
        UpdateRealization();
    }

    private ScrollViewer? FindScrollViewer()
    {
        for (var visual = this.GetVisualParent(); visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ScrollViewer scroller)
            {
                return scroller;
            }
        }

        return null;
    }

    private bool TryMeasureViewport()
    {
        if (FindScrollViewer() is not { } scroller)
        {
            return false;
        }

        var size = scroller.Viewport;
        if (size.Width <= 0 || size.Height <= 0 || scroller.TranslatePoint(default, this) is not { } origin)
        {
            return false;
        }

        viewport = new Rect(origin, size);
        hasViewport = true;
        return true;
    }

    private void InvalidateVirtualHeights()
    {
        if (!this.IsAttachedToVisualTree() || !HasVirtualized)
        {
            return;
        }

        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Control is null)
            {
                entries[index].HasMeasuredSize = false;
            }
        }

        InvalidateMeasure();
        QueueRealizationCheck();
    }

    private void QueueRealizationCheck()
    {
        if (!this.IsAttachedToVisualTree())
        {
            return;
        }

        checkQueued = true;
        InvalidateMeasure();
    }

    private void RunRealizationCheck()
    {
        if (!checkQueued)
        {
            return;
        }

        checkQueued = false;
        if (this.IsAttachedToVisualTree())
        {
            TryMeasureViewport();
            UpdateRealization();
        }
    }

    private void UpdateRealization()
    {
        if (!hasViewport || !this.IsAttachedToVisualTree() || entries.Count == 0)
        {
            return;
        }

        var hasArea = viewport.Width > 0 && viewport.Height > 0 && double.IsFinite(viewport.Top) && double.IsFinite(viewport.Bottom);
        var top = viewport.Top - Overscan;
        var bottom = viewport.Bottom + Overscan;
        var cursor = 0.0;
        var changed = false;

        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var height = entry.DesiredSize.Height;
            var intersects = hasArea && cursor + height >= top && cursor <= bottom;
            var shouldRealize = !entry.CanVirtualize || !entry.IsStable || intersects;

            if (shouldRealize && entry.Control is null)
            {
                RealizeEntry(index);
                changed = true;
            }
            else if (!shouldRealize && entry.Control is not null)
            {
                VirtualizeEntry(index);
                changed = true;
            }

            cursor += height + Spacing;
        }

        if (changed)
        {
            InvalidateMeasure();
            QueueSelectionRefresh();
        }
    }

    private void RealizeEntry(int index)
    {
        var entry = entries[index];
        var control = ControlFactory!(entry);
        control.Margin = entry.Margin;
        entry.Control = control;
        entry.VirtualSegments = null;
        entry.CanVirtualize = IsVirtualizable(control);

        var childIndex = 0;
        for (var prior = 0; prior < index; prior++)
        {
            if (entries[prior].Control is not null)
            {
                childIndex++;
            }
        }

        Children.Insert(childIndex, control);
    }

    private void VirtualizeEntry(int index)
    {
        var entry = entries[index];
        var control = entry.Control!;
        entry.DesiredSize = control.DesiredSize;
        entry.HasMeasuredSize = true;
        entry.Margin = control.Margin;

        if (MarkdownRenderer.CanStartVirtual(entry.Block))
        {
            entry.VirtualSegments = null;
        }
        else
        {
            var leaves = new List<ISelectableBlock>();
            SelectableBlockWalk.Collect(control, leaves);
            var segments = new List<VirtualSelectableSegment>(leaves.Count);
            for (var leaf = 0; leaf < leaves.Count; leaf++)
            {
                var block = leaves[leaf];
                var isCode = block is MarkdownCodeTextBlock or VirtualSelectableSegment { IsCode: true };
                segments.Add(new VirtualSelectableSegment(block.Text ?? string.Empty, isCode));
            }

            entry.VirtualSegments = segments;
        }

        entry.Control = null;
        Children.Remove(control);
        ControlReclaimer?.Invoke(entry, control);
    }

    private void QueueSelectionRefresh()
    {
        selectionRefreshQueued = true;
        InvalidateMeasure();
    }

    private void RefreshCardSelection()
    {
        for (var visual = this.GetVisualParent(); visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ISelectableRegionHost host)
            {
                host.SelectionRegion.RefreshBlocks();
                return;
            }
        }
    }

    private static bool IsVirtualizable(Control control) =>
        control is not (MermaidBlockView or MarkdownImageView or MathView);
}
