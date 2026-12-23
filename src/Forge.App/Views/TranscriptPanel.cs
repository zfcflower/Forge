using System.Buffers;
using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// Custom virtualizing transcript viewport implementing <see cref="ILogicalScrollable"/> over a flat list of rows.
/// <para>
/// Replaces <c>VirtualizingStackPanel</c>, <c>UnsafeAccessor</c> steering, <c>TranscriptScrollAnchor</c>,
/// <c>ScrollThumbDrag</c>, and <c>RowControlPool</c> with one coherent layout engine:
/// <list type="bullet">
/// <item>O(log N) Fenwick-tree <see cref="HeightIndex"/> with deterministic content-based initial estimates.</item>
/// <item>Single-pass layout-internal anchoring in <see cref="MeasureOverride"/> (interaction row or CSS
/// <c>overflow-anchor</c> top row), plus synchronous index+offset shifting on batch prepends.</item>
/// <item>Frozen apparent extent during scrollbar thumb drag with monotonic proportional mapping to real extent.</item>
/// <item>Per-panel hidden-attached control reuse pool (<see cref="IRecyclableRowView"/>) detached cleanly on unload.</item>
/// </list>
/// </para>
/// </summary>
internal sealed class TranscriptPanel : Panel, ILogicalScrollable
{
    private const double Overscan = 200;
    private const double DefaultFallbackHeight = 48;
    private const double WheelScrollStep = 48;
    private const long InteractionWindowMs = 1000;
    private const long KeyWindowMs = 1000;
    private const int MaxPoolPerType = 12;
    private const int MaxPoolTotal = 48;

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<TranscriptPanel, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<IDataTemplate?> ItemTemplateProperty =
        AvaloniaProperty.Register<TranscriptPanel, IDataTemplate?>(nameof(ItemTemplate));

    public static readonly StyledProperty<Thickness> PaddingProperty =
        AvaloniaProperty.Register<TranscriptPanel, Thickness>(nameof(Padding));

    private sealed class Slot
    {
        public int Index;
        public object Item = null!;
        public Control Control = null!;
        public double Height;
    }

    private sealed class GenericTypeStats
    {
        public double Sum;
        public int Count;
    }

    private readonly HeightIndex heightIndex = new();
    private readonly List<Slot> realized = [];
    private readonly Dictionary<Type, Stack<Control>> pool = [];
    private readonly Dictionary<Type, GenericTypeStats> genericStats = [];
    private readonly Stack<Visual> resetWalk = new();

    private IList? itemsList;
    private INotifyCollectionChanged? notifier;
    private bool attached;
    private bool followTail;
    private bool scrollToEndPending;

    private Vector offset;
    private Size viewport;
    private Size reportedExtent;
    private Size reportedViewport;
    private Vector reportedOffset;
    private double lastContentWidth = double.NaN;
    private double realizedMinDocY = double.PositiveInfinity;
    private double realizedMaxDocY = double.NegativeInfinity;
    private int poolCount;
    private bool hasGenericItems;

    // Thumb drag freeze state
    private bool isThumbDragging;
    private double dragExtentHeight;
    private double dragOffsetY;

    // Interaction / keyboard tracking
    private object? interactionItem;
    private long interactionTick = -InteractionWindowMs;
    private long keyDownTick = -KeyWindowMs;
    private int allowNextBringIntoView;
    private int pendingAlignIndex = -1;
    private double pendingAlignViewportY;
    private bool notifyingScroll;

    public TranscriptPanel()
    {
        ClipToBounds = true;
        AddHandler(PointerPressedEvent, OnTunnelPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>Bench/test switch to disable control pooling and measure unpooled builds.</summary>
    internal static bool PoolEnabled { get; set; } = true;

    /// <summary>Diagnostics: number of controls rented from this panel's reuse pool.</summary>
    internal int RentedCount { get; private set; }

    /// <summary>
    /// Diagnostics: number of controls waiting in this panel's pool that still hold a non-null DataContext. A correctly
    /// pooled control carries a local null, so it neither keeps its last row's view model nor inherits the panel's.
    /// </summary>
    internal int WaitingWithData
    {
        get
        {
            var count = 0;
            foreach (var stack in pool.Values)
            {
                foreach (var control in stack)
                {
                    if (control.DataContext is not null)
                    {
                        count++;
                    }
                }
            }

            return count;
        }
    }

    /// <summary>Diagnostics/bench event raised when an index is realized (newly built or rented from pool).</summary>
    internal event EventHandler<int>? RowPrepared;

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public IDataTemplate? ItemTemplate
    {
        get => GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public Thickness Padding
    {
        get => GetValue(PaddingProperty);
        set => SetValue(PaddingProperty, value);
    }

    /// <summary>When true, <see cref="MeasureOverride"/> synchronously pins the scroll offset to the bottom.</summary>
    internal bool FollowTail
    {
        get => followTail;
        set
        {
            if (followTail == value)
            {
                return;
            }

            followTail = value;
            if (followTail)
            {
                if (viewport.Height > 0)
                {
                    offset = new Vector(0, MaxRealOffset);
                    InvalidateMeasure();
                }
                else
                {
                    scrollToEndPending = true;
                }
            }
        }
    }

    internal int ItemCount => itemsList?.Count ?? 0;

    /// <summary>Index of the first row intersecting the viewport, or -1 if empty/unmeasured.</summary>
    internal int FirstVisibleIndex
    {
        get
        {
            if (heightIndex.Count == 0 || viewport.Height <= 0)
            {
                return -1;
            }

            var viewTop = offset.Y;
            var viewBottom = offset.Y + viewport.Height;
            for (var i = 0; i < realized.Count; i++)
            {
                var slot = realized[i];
                var top = DocY(slot.Index);
                if (top + slot.Height > viewTop + 0.5 && top < viewBottom)
                {
                    return slot.Index;
                }
            }

            return heightIndex.FindIndexAtY(Math.Max(0, viewTop - Padding.Top));
        }
    }

    internal double? GetItemViewportTop(int index)
    {
        if (index < 0 || index >= heightIndex.Count)
        {
            return null;
        }

        return DocY(index) - offset.Y;
    }

    internal void AllowNextBringIntoView() => Interlocked.Exchange(ref allowNextBringIntoView, 1);

    internal void ClearInteractionAnchor()
    {
        interactionItem = null;
        interactionTick = -InteractionWindowMs;
        pendingAlignIndex = -1;
    }

    internal Control? ContainerFromIndex(int index)
    {
        for (var i = 0; i < realized.Count; i++)
        {
            if (realized[i].Index == index)
            {
                return realized[i].Control;
            }
        }

        return null;
    }

    internal Control? ContainerFromItem(object? item)
    {
        if (item is null)
        {
            return null;
        }

        for (var i = 0; i < realized.Count; i++)
        {
            if (ReferenceEquals(realized[i].Item, item))
            {
                return realized[i].Control;
            }
        }

        return null;
    }

    internal int IndexFromContainer(Control? container)
    {
        if (container is null)
        {
            return -1;
        }

        for (var i = 0; i < realized.Count; i++)
        {
            if (ReferenceEquals(realized[i].Control, container))
            {
                return realized[i].Index;
            }
        }

        return -1;
    }

    internal object? ItemFromContainer(Control? container)
    {
        if (container is null)
        {
            return null;
        }

        for (var i = 0; i < realized.Count; i++)
        {
            if (ReferenceEquals(realized[i].Control, container))
            {
                return realized[i].Item;
            }
        }

        return null;
    }

    internal IReadOnlyList<Control> GetRealizedContainers()
    {
        if (realized.Count == 0)
        {
            return [];
        }

        var list = new List<Control>(realized.Count);
        for (var i = 0; i < realized.Count; i++)
        {
            list.Add(realized[i].Control);
        }

        return list;
    }

    internal void ScrollIntoView(int index)
    {
        if (itemsList is null || index < 0 || index >= itemsList.Count)
        {
            return;
        }

        ClearInteractionAnchor();
        if (viewport.Height <= 0)
        {
            // Will position after initial measure
            var estTop = DocY(index);
            offset = new Vector(0, estTop);
            InvalidateMeasure();
            return;
        }

        var top = DocY(index);
        var h = heightIndex.GetHeight(index);
        var viewTop = offset.Y;
        var viewBottom = viewTop + viewport.Height;
        double viewportY;
        if (top < viewTop)
        {
            viewportY = Padding.Top;
        }
        else if (top + h > viewBottom)
        {
            viewportY = Math.Max(Padding.Top, viewport.Height - h - Padding.Bottom);
        }
        else
        {
            return;
        }

        ScrollIndexToViewportY(index, viewportY);
    }

    internal void ScrollIntoView(object? item)
    {
        if (item is null || itemsList is null)
        {
            return;
        }

        var index = itemsList.IndexOf(item);
        if (index >= 0)
        {
            ScrollIntoView(index);
        }
    }

    internal void ScrollIndexToViewportY(int index, double viewportY)
    {
        if (itemsList is null || index < 0 || index >= itemsList.Count)
        {
            return;
        }

        ClearInteractionAnchor();
        pendingAlignIndex = index;
        pendingAlignViewportY = viewportY;
        var top = DocY(index);
        offset = new Vector(0, Math.Clamp(top - viewportY, 0, MaxRealOffset));
        InvalidateMeasure();
        NotifyScrollChangedIfNeeded();
    }

    internal void ScrollToEnd()
    {
        ClearInteractionAnchor();
        if (viewport.Height <= 0)
        {
            scrollToEndPending = true;
            InvalidateMeasure();
            return;
        }

        offset = new Vector(0, MaxRealOffset);
        InvalidateMeasure();
        NotifyScrollChangedIfNeeded();
    }

    internal void BeginThumbDrag()
    {
        ClearInteractionAnchor();
        isThumbDragging = true;
        dragExtentHeight = RealExtentHeight;
        dragOffsetY = Math.Clamp(offset.Y, 0, Math.Max(0, dragExtentHeight - viewport.Height));
    }

    internal void EndThumbDrag()
    {
        if (!isThumbDragging)
        {
            return;
        }

        isThumbDragging = false;
        offset = new Vector(0, Math.Clamp(offset.Y, 0, MaxRealOffset));
        InvalidateMeasure();
        NotifyScrollChangedIfNeeded();
    }

    private double RealExtentHeight => Padding.Top + heightIndex.TotalHeight + Padding.Bottom;

    private double MaxRealOffset => Math.Max(0, RealExtentHeight - viewport.Height);

    private double DocY(int index) => Padding.Top + heightIndex.PrefixSum(index);

    private double ContentWidth => Math.Max(0, viewport.Width - Padding.Left - Padding.Right);

    #region ILogicalScrollable

    public bool CanHorizontallyScroll { get; set; }

    public bool CanVerticallyScroll { get; set; } = true;

    public bool IsLogicalScrollEnabled => true;

    public Size Extent => isThumbDragging
        ? new Size(viewport.Width, dragExtentHeight)
        : new Size(viewport.Width, RealExtentHeight);

    public Size Viewport => viewport;

    public Size ScrollSize => new(16, WheelScrollStep);

    public Size PageScrollSize => new(viewport.Width, Math.Max(WheelScrollStep, viewport.Height));

    public Vector Offset
    {
        get => isThumbDragging ? new Vector(0, dragOffsetY) : offset;
        set
        {
            if (notifyingScroll)
            {
                return;
            }

            if (isThumbDragging)
            {
                var dragMax = Math.Max(0, dragExtentHeight - viewport.Height);
                var nextDragY = Math.Clamp(value.Y, 0, dragMax);
                dragOffsetY = nextDragY;
                var ratio = dragMax > 0 ? nextDragY / dragMax : 0;
                var nextRealY = ratio * MaxRealOffset;
                if (Math.Abs(nextRealY - offset.Y) > 0.01)
                {
                    offset = new Vector(0, nextRealY);
                    InvalidateForOffsetChange(nextRealY);
                }

                NotifyScrollChangedIfNeeded();
                return;
            }

            var max = MaxRealOffset;
            var clampedY = Math.Clamp(value.Y, 0, max);
            if (Math.Abs(clampedY - offset.Y) > 0.01)
            {
                ClearInteractionAnchor();
                offset = new Vector(0, clampedY);
                InvalidateForOffsetChange(clampedY);
                NotifyScrollChangedIfNeeded();
            }
            else if (Math.Abs(value.Y - offset.Y) > 0.01)
            {
                NotifyScrollChangedIfNeeded();
            }
        }
    }

    public event EventHandler? ScrollInvalidated;

    public void RaiseScrollInvalidated(EventArgs e) => ScrollInvalidated?.Invoke(this, e);

    public bool BringIntoView(Control target, Rect targetRect)
    {
        var explicitAllow = Interlocked.Exchange(ref allowNextBringIntoView, 0) == 1;
        if (!explicitAllow && Environment.TickCount64 - keyDownTick >= KeyWindowMs)
        {
            return false;
        }

        if (viewport.Height <= 0)
        {
            return false;
        }

        var pt = target.TranslatePoint(targetRect.Position, this);
        if (pt is not { } local)
        {
            return false;
        }

        var top = local.Y;
        var bottom = top + targetRect.Height;
        var delta = 0d;
        if (top < 0)
        {
            delta = top;
        }
        else if (bottom > viewport.Height)
        {
            delta = Math.Min(top, bottom - viewport.Height);
        }

        if (Math.Abs(delta) <= 0.5)
        {
            return true;
        }

        offset = new Vector(0, Math.Clamp(offset.Y + delta, 0, MaxRealOffset));
        InvalidateMeasure();
        NotifyScrollChangedIfNeeded();
        return true;
    }

    public Control? GetControlInDirection(NavigationDirection direction, Control? from) => null;

    #endregion

    private void InvalidateForOffsetChange(double nextY)
    {
        var coversTop = nextY >= realizedMinDocY || (realized.Count > 0 && realized[0].Index == 0);
        var coversBottom = nextY + viewport.Height <= realizedMaxDocY || (realized.Count > 0 && realized[^1].Index == ItemCount - 1);
        if (realized.Count > 0 && coversTop && coversBottom && IsMeasureValid)
        {
            InvalidateArrange();
            return;
        }

        InvalidateMeasure();
    }

    private void NotifyScrollChangedIfNeeded()
    {
        var curExtent = Extent;
        var curOffset = Offset;
        if (Math.Abs(curExtent.Width - reportedExtent.Width) > 0.01
            || Math.Abs(curExtent.Height - reportedExtent.Height) > 0.01
            || Math.Abs(viewport.Width - reportedViewport.Width) > 0.01
            || Math.Abs(viewport.Height - reportedViewport.Height) > 0.01
            || Math.Abs(curOffset.X - reportedOffset.X) > 0.01
            || Math.Abs(curOffset.Y - reportedOffset.Y) > 0.01)
        {
            reportedExtent = curExtent;
            reportedViewport = viewport;
            reportedOffset = curOffset;
            notifyingScroll = true;
            try
            {
                RaiseScrollInvalidated(EventArgs.Empty);
            }
            finally
            {
                notifyingScroll = false;
            }
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            if (attached)
            {
                UnhookItems();
                HookItems();
                ResetAllItems();
            }
        }
        else if (change.Property == ItemTemplateProperty)
        {
            if (attached)
            {
                RecycleAll();
                ClearPool();
                InvalidateMeasure();
            }
        }
        else if (change.Property == PaddingProperty)
        {
            InvalidateMeasure();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        HookItems();
        ResetAllItems();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        UnhookItems();
        ClearInteractionAnchor();
        realized.Clear();
        ClearPool();
        Children.Clear();
        heightIndex.Reset([]);
        genericStats.Clear();
        hasGenericItems = false;
        lastContentWidth = double.NaN;
        realizedMinDocY = double.PositiveInfinity;
        realizedMaxDocY = double.NegativeInfinity;
        base.OnDetachedFromVisualTree(e);
    }

    private void HookItems()
    {
        var source = ItemsSource;
        if (source is null)
        {
            itemsList = null;
            notifier = null;
            return;
        }

        if (source is IList list)
        {
            itemsList = list;
        }
        else
        {
            var materialized = new List<object>();
            foreach (var item in source)
            {
                if (item is not null)
                {
                    materialized.Add(item);
                }
            }

            itemsList = materialized;
        }

        if (source is INotifyCollectionChanged notify)
        {
            notifier = notify;
            notifier.CollectionChanged += OnCollectionChanged;
        }
    }

    private void UnhookItems()
    {
        if (notifier is not null)
        {
            notifier.CollectionChanged -= OnCollectionChanged;
            notifier = null;
        }

        itemsList = null;
    }

    private void ResetAllItems()
    {
        ClearInteractionAnchor();
        RecycleAll();
        genericStats.Clear();
        hasGenericItems = false;
        offset = default;
        dragOffsetY = 0;

        var list = itemsList;
        if (list is null || list.Count == 0)
        {
            heightIndex.Reset([]);
            InvalidateMeasure();
            NotifyScrollChangedIfNeeded();
            return;
        }

        var count = list.Count;
        var width = viewport.Width > 0 ? ContentWidth : 700;
        var rented = count <= 128 ? null : ArrayPool<double>.Shared.Rent(count);
        var span = rented is not null ? rented.AsSpan(0, count) : stackalloc double[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                span[i] = EstimateRowHeight(list[i], width);
            }

            heightIndex.Reset(span);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<double>.Shared.Return(rented);
            }
        }

        if (followTail)
        {
            scrollToEndPending = true;
        }

        InvalidateMeasure();
        NotifyScrollChangedIfNeeded();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!attached || itemsList is null)
        {
            return;
        }

        var isPrepend = itemsList is TranscriptRowCollection rows && rows.Owner.IsPrepending;
        pendingAlignIndex = -1;
        var keepAnchor = (!followTail || isPrepend) && !isThumbDragging && realized.Count > 0;

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: > 0 } added:
            {
                var startIndex = e.NewStartingIndex >= 0 ? e.NewStartingIndex : heightIndex.Count;
                var addCount = added.Count;

                Slot? anchorSlot = null;
                var anchorIndex = -1;
                if (keepAnchor)
                {
                    anchorSlot = PickAnchorSlot(offset.Y);
                    anchorIndex = anchorSlot?.Index ?? -1;
                }

                var width = viewport.Width > 0 ? ContentWidth : 700;
                var rented = addCount <= 128 ? null : ArrayPool<double>.Shared.Rent(addCount);
                var span = rented is not null ? rented.AsSpan(0, addCount) : stackalloc double[addCount];
                var addedTotal = 0d;
                try
                {
                    for (var i = 0; i < addCount; i++)
                    {
                        var h = EstimateRowHeight(added[i], width);
                        span[i] = h;
                        addedTotal += h;
                    }

                    heightIndex.InsertRange(startIndex, span);
                }
                finally
                {
                    if (rented is not null)
                    {
                        ArrayPool<double>.Shared.Return(rented);
                    }
                }

                for (var i = 0; i < realized.Count; i++)
                {
                    if (realized[i].Index >= startIndex)
                    {
                        realized[i].Index += addCount;
                    }
                }

                if (anchorSlot is not null && startIndex <= anchorIndex)
                {
                    offset = new Vector(0, offset.Y + addedTotal);
                }

                InvalidateMeasure();
                NotifyScrollChangedIfNeeded();
                break;
            }

            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: > 0 } removed:
            {
                var startIndex = e.OldStartingIndex;
                if (startIndex < 0)
                {
                    ResetAllItems();
                    return;
                }

                var removeCount = removed.Count;
                var removeEnd = startIndex + removeCount;

                Slot? anchorSlot = null;
                var anchorViewportY = 0d;
                object? fallbackItem = null;
                var fallbackTargetY = 0d;

                if (keepAnchor)
                {
                    anchorSlot = PickAnchorSlot(offset.Y);
                    if (anchorSlot is not null)
                    {
                        anchorViewportY = DocY(anchorSlot.Index) - offset.Y;
                        if (anchorSlot.Index >= startIndex && anchorSlot.Index < removeEnd)
                        {
                            fallbackItem = FindFallbackAnchor(anchorSlot.Item);
                            if (fallbackItem is not null)
                            {
                                var fbIndex = itemsList.IndexOf(fallbackItem);
                                if (fbIndex >= 0)
                                {
                                    // Note: itemsList already has the removed items gone! Map old position or place at top.
                                    var fbSlot = FindRealizedSlotByItem(fallbackItem);
                                    fallbackTargetY = fbSlot is not null
                                        ? Math.Max(0, DocY(fbSlot.Index) - offset.Y)
                                        : 0;
                                }
                            }
                        }
                    }
                }

                // Subtract generic stats of removed measured rows
                if (hasGenericItems)
                {
                    for (var i = 0; i < removeCount; i++)
                    {
                        var idx = startIndex + i;
                        if (idx < heightIndex.Count && heightIndex.IsMeasured(idx) && removed[i] is { } remItem && !IsKnownTranscriptItem(remItem))
                        {
                            ForgetGenericSample(remItem.GetType(), heightIndex.GetHeight(idx));
                        }
                    }
                }

                // Recycle realized slots in removed range and shift downstream indices
                for (var i = realized.Count - 1; i >= 0; i--)
                {
                    var slot = realized[i];
                    if (slot.Index >= startIndex && slot.Index < removeEnd)
                    {
                        realized.RemoveAt(i);
                        RecycleControl(slot.Item.GetType(), slot.Control);
                    }
                    else if (slot.Index >= removeEnd)
                    {
                        slot.Index -= removeCount;
                    }
                }

                heightIndex.RemoveRange(startIndex, removeCount);

                if (keepAnchor)
                {
                    if (anchorSlot is not null && !(anchorSlot.Index >= startIndex && anchorSlot.Index < removeEnd))
                    {
                        offset = new Vector(0, Math.Clamp(DocY(anchorSlot.Index) - anchorViewportY, 0, MaxRealOffset));
                    }
                    else if (fallbackItem is not null)
                    {
                        var fbIndex = itemsList.IndexOf(fallbackItem);
                        if (fbIndex >= 0)
                        {
                            offset = new Vector(0, Math.Clamp(DocY(fbIndex) - fallbackTargetY, 0, MaxRealOffset));
                        }
                    }
                }

                InvalidateMeasure();
                NotifyScrollChangedIfNeeded();
                break;
            }

            case NotifyCollectionChangedAction.Replace when e.NewItems is { Count: > 0 } replaced:
            {
                var startIndex = e.NewStartingIndex;
                var width = viewport.Width > 0 ? ContentWidth : 700;
                for (var i = 0; i < replaced.Count; i++)
                {
                    var idx = startIndex + i;
                    for (var r = realized.Count - 1; r >= 0; r--)
                    {
                        if (realized[r].Index == idx)
                        {
                            var old = realized[r];
                            realized.RemoveAt(r);
                            RecycleControl(old.Item.GetType(), old.Control);
                            break;
                        }
                    }

                    if (idx >= 0 && idx < heightIndex.Count)
                    {
                        heightIndex.SetHeight(idx, EstimateRowHeight(replaced[i], width), isMeasured: false);
                    }
                }

                InvalidateMeasure();
                NotifyScrollChangedIfNeeded();
                break;
            }

            default:
                ResetAllItems();
                break;
        }
    }

    private Slot? PickAnchorSlot(double viewTop)
    {
        if (realized.Count == 0)
        {
            return null;
        }

        var viewBottom = viewTop + (viewport.Height > 0 ? viewport.Height : double.PositiveInfinity);

        if (interactionItem is not null && Environment.TickCount64 - interactionTick < InteractionWindowMs)
        {
            var interactive = FindRealizedSlotByItem(interactionItem);
            if (interactive is not null)
            {
                return interactive;
            }
        }

        // CSS overflow-anchor: first realized row intersecting the viewport whose top is at or below viewTop,
        // else the row crossing viewTop. Never anchor to rows completely outside the viewport.
        for (var i = 0; i < realized.Count; i++)
        {
            var slot = realized[i];
            var top = DocY(slot.Index);
            if (top >= viewTop - 0.5 && top < viewBottom)
            {
                return slot;
            }
        }

        for (var i = 0; i < realized.Count; i++)
        {
            var slot = realized[i];
            var top = DocY(slot.Index);
            if (top < viewBottom && top + slot.Height > viewTop)
            {
                return slot;
            }
        }

        return null;
    }

    private Slot? FindRealizedSlotByItem(object item)
    {
        for (var i = 0; i < realized.Count; i++)
        {
            if (ReferenceEquals(realized[i].Item, item))
            {
                return realized[i];
            }
        }

        return null;
    }

    private static object? FindFallbackAnchor(object removedItem) =>
        removedItem switch
        {
            TurnBlockViewModel { Turn: { } card } => (object?)card.UserMessage ?? card.DividerRow,
            TurnFootnoteViewModel footnote => (object?)footnote.Card.UserMessage ?? footnote.Card.DividerRow,
            _ => null,
        };

    protected override Size MeasureOverride(Size availableSize)
    {
        var viewW = double.IsFinite(availableSize.Width) ? availableSize.Width : 800;
        var viewH = double.IsFinite(availableSize.Height) ? availableSize.Height : Math.Max(0, RealExtentHeight);
        viewport = new Size(viewW, viewH);

        var contentW = ContentWidth;
        var list = itemsList;
        var count = list?.Count ?? 0;

        if (count == 0)
        {
            RecycleAll();
            offset = default;
            realizedMinDocY = double.PositiveInfinity;
            realizedMaxDocY = double.NegativeInfinity;
            NotifyScrollChangedIfNeeded();
            return viewport;
        }

        // Sync heightIndex length defensively if underlying collection mutated before hook
        if (heightIndex.Count != count)
        {
            ResetAllItems();
            list = itemsList;
            count = list?.Count ?? 0;
        }

        var widthChanged = !double.IsNaN(lastContentWidth) && Math.Abs(lastContentWidth - contentW) > 0.5;
        var effectiveOffsetY = Math.Clamp(offset.Y, 0, MaxRealOffset);

        // Capture anchor BEFORE mutating estimates/measuring realized rows
        var preservePosition = !followTail && !isThumbDragging && !scrollToEndPending && pendingAlignIndex < 0;
        var anchorSlot = preservePosition
            ? PickAnchorSlot(effectiveOffsetY)
            : null;
        var anchorIndex = anchorSlot?.Index ?? -1;
        var anchorViewportY = anchorIndex >= 0 ? DocY(anchorIndex) - effectiveOffsetY : 0d;

        if (widthChanged)
        {
            lastContentWidth = contentW;
            genericStats.Clear();
            heightIndex.ClearMeasured();
            for (var i = 0; i < count; i++)
            {
                heightIndex.SetHeight(i, EstimateRowHeight(list![i], contentW), isMeasured: false);
            }

            if (anchorIndex >= 0)
            {
                effectiveOffsetY = Math.Clamp(DocY(anchorIndex) - anchorViewportY, 0, MaxRealOffset);
            }
        }
        else if (double.IsNaN(lastContentWidth))
        {
            lastContentWidth = contentW;
        }

        if (scrollToEndPending || followTail)
        {
            scrollToEndPending = false;
            effectiveOffsetY = MaxRealOffset;
        }

        var rowConstraint = new Size(contentW, double.PositiveInfinity);
        var genericUpdated = false;

        // 1. Re-measure currently realized rows
        for (var i = 0; i < realized.Count; i++)
        {
            var slot = realized[i];
            slot.Control.Measure(rowConstraint);
            var h = slot.Control.DesiredSize.Height;
            var wasMeasured = heightIndex.IsMeasured(slot.Index);
            var prevH = heightIndex.GetHeight(slot.Index);
            var delta = heightIndex.SetHeight(slot.Index, h, isMeasured: true);
            slot.Height = h;

            if (hasGenericItems && !IsKnownTranscriptItem(slot.Item) && (!wasMeasured || Math.Abs(delta) > 0.01))
            {
                RecordGenericSample(slot.Item.GetType(), wasMeasured ? prevH : null, h);
                genericUpdated = true;
            }
        }

        if (genericUpdated)
        {
            RefreshUnmeasuredGenericHeights(list!);
        }

        // 2. Apply anchor compensation synchronously before choosing realized window
        if (anchorIndex >= 0)
        {
            effectiveOffsetY = Math.Clamp(DocY(anchorIndex) - anchorViewportY, 0, MaxRealOffset);
        }
        else if (followTail)
        {
            effectiveOffsetY = MaxRealOffset;
        }

        // 3. Realize visible + overscan range (up to 3 passes for FollowTail / 2 passes for alignment or thumb drag)
        var maxPasses = followTail ? 3 : (isThumbDragging || pendingAlignIndex >= 0) ? 2 : 1;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            var minTargetY = Math.Max(0, effectiveOffsetY - Overscan - Padding.Top);
            var maxTargetY = Math.Max(0, effectiveOffsetY + viewH + Overscan - Padding.Top);
            var firstNeeded = heightIndex.FindIndexAtY(minTargetY);
            var lastNeeded = followTail ? count - 1 : heightIndex.FindIndexAtY(maxTargetY);
            if (firstNeeded < 0)
            {
                firstNeeded = 0;
            }

            if (lastNeeded < firstNeeded)
            {
                lastNeeded = firstNeeded;
            }

            // Recycle slots outside [firstNeeded, lastNeeded]
            for (var i = realized.Count - 1; i >= 0; i--)
            {
                var slot = realized[i];
                if (slot.Index < firstNeeded || slot.Index > lastNeeded)
                {
                    realized.RemoveAt(i);
                    RecycleControl(slot.Item.GetType(), slot.Control);
                }
            }

            // Realize missing slots in [firstNeeded, lastNeeded]
            var cursor = 0;
            var newlyGenericUpdated = false;
            for (var idx = firstNeeded; idx <= lastNeeded; idx++)
            {
                while (cursor < realized.Count && realized[cursor].Index < idx)
                {
                    cursor++;
                }

                if (cursor < realized.Count && realized[cursor].Index == idx)
                {
                    cursor++;
                    continue;
                }

                var item = list![idx]!;
                var control = AcquireControl(item);
                var slot = new Slot { Index = idx, Item = item, Control = control };
                realized.Insert(cursor, slot);
                cursor++;
                control.DataContext = item;
                control.IsVisible = true;
                control.Measure(rowConstraint);
                var h = control.DesiredSize.Height;
                slot.Height = h;
                var wasMeasured = heightIndex.IsMeasured(idx);
                var prevH = heightIndex.GetHeight(idx);
                var delta = heightIndex.SetHeight(idx, h, isMeasured: true);

                if (hasGenericItems && !IsKnownTranscriptItem(item) && (!wasMeasured || Math.Abs(delta) > 0.01))
                {
                    RecordGenericSample(item.GetType(), wasMeasured ? prevH : null, h);
                    newlyGenericUpdated = true;
                }

                RowPrepared?.Invoke(this, idx);

                if (anchorIndex >= 0 && idx < anchorIndex && Math.Abs(delta) > 1e-6)
                {
                    effectiveOffsetY = Math.Clamp(effectiveOffsetY + delta, 0, MaxRealOffset);
                }
            }

            if (newlyGenericUpdated)
            {
                RefreshUnmeasuredGenericHeights(list!);
                if (anchorIndex >= 0)
                {
                    effectiveOffsetY = Math.Clamp(DocY(anchorIndex) - anchorViewportY, 0, MaxRealOffset);
                }
            }

            if (followTail)
            {
                var nextMax = MaxRealOffset;
                if (Math.Abs(nextMax - effectiveOffsetY) <= 0.5)
                {
                    effectiveOffsetY = nextMax;
                    break;
                }

                effectiveOffsetY = nextMax;
            }
            else if (pendingAlignIndex >= 0 && pendingAlignIndex < count)
            {
                var nextY = Math.Clamp(DocY(pendingAlignIndex) - pendingAlignViewportY, 0, MaxRealOffset);
                if (Math.Abs(nextY - effectiveOffsetY) <= 0.5)
                {
                    effectiveOffsetY = nextY;
                    break;
                }

                effectiveOffsetY = nextY;
            }
            else if (isThumbDragging)
            {
                var dragMax = Math.Max(0, dragExtentHeight - viewport.Height);
                var ratio = dragMax > 0 ? Math.Clamp(dragOffsetY / dragMax, 0, 1) : 0;
                var mappedY = ratio * MaxRealOffset;
                if (Math.Abs(mappedY - effectiveOffsetY) <= 0.5)
                {
                    effectiveOffsetY = mappedY;
                    break;
                }

                effectiveOffsetY = mappedY;
            }
        }

        pendingAlignIndex = -1;

        offset = new Vector(0, Math.Clamp(effectiveOffsetY, 0, MaxRealOffset));

        if (realized.Count > 0)
        {
            realizedMinDocY = DocY(realized[0].Index);
            realizedMaxDocY = DocY(realized[^1].Index) + realized[^1].Height;
        }
        else
        {
            realizedMinDocY = double.PositiveInfinity;
            realizedMaxDocY = double.NegativeInfinity;
        }

        NotifyScrollChangedIfNeeded();
        return viewport;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (realized.Count == 0)
        {
            return finalSize;
        }

        var contentW = Math.Max(0, finalSize.Width - Padding.Left - Padding.Right);
        var currentOffsetY = offset.Y;
        var cursorY = double.NaN;
        var prevIndex = -2;

        for (var i = 0; i < realized.Count; i++)
        {
            var slot = realized[i];
            if (slot.Index != prevIndex + 1 || double.IsNaN(cursorY))
            {
                cursorY = Padding.Top + heightIndex.PrefixSum(slot.Index);
            }

            slot.Control.Arrange(new Rect(Padding.Left, cursorY - currentOffsetY, contentW, slot.Height));
            cursorY += slot.Height;
            prevIndex = slot.Index;
        }

        return finalSize;
    }

    private Control AcquireControl(object item)
    {
        var type = item.GetType();
        if (PoolEnabled && pool.TryGetValue(type, out var stack) && stack.TryPop(out var pooled))
        {
            poolCount--;
            RentedCount++;
            return pooled;
        }

        var built = BuildControl(item);
        Children.Add(built);
        return built;
    }

    private Control BuildControl(object item)
    {
        if (ItemTemplate is { } explicitTemplate && explicitTemplate.Match(item))
        {
            return explicitTemplate.Build(item) ?? new TextBlock { Text = item.ToString() };
        }

        return this.FindDataTemplate(item)?.Build(item) ?? new TextBlock { Text = item.ToString() };
    }

    private void RecycleControl(Type itemType, Control control)
    {
        if (PoolEnabled && poolCount < MaxPoolTotal)
        {
            if (!pool.TryGetValue(itemType, out var stack))
            {
                pool[itemType] = stack = new Stack<Control>();
            }

            if (stack.Count < MaxPoolPerType)
            {
                ResetControlForReuse(control);
                control.IsVisible = false;
                // A local null, not ClearValue: the pooled control stays a child of this panel, so clearing the value would
                // let it inherit the panel's DataContext (the SessionWorkspaceViewModel in a live session) and re-bind every
                // pooled row's template against it - the wrong view model type for each binding, re-evaluating the drawer
                // and transcript rows the pool is supposed to leave dormant.
                control.DataContext = null;
                stack.Push(control);
                poolCount++;
                return;
            }
        }

        ResetControlForReuse(control);
        // Detach before clearing: while the control is still a child, clearing would inherit the panel's DataContext.
        Children.Remove(control);
        control.ClearValue(StyledElement.DataContextProperty);
    }

    private void RecycleAll()
    {
        for (var i = realized.Count - 1; i >= 0; i--)
        {
            var slot = realized[i];
            RecycleControl(slot.Item.GetType(), slot.Control);
        }

        realized.Clear();
    }

    private void ClearPool()
    {
        foreach (var stack in pool.Values)
        {
            while (stack.TryPop(out var control))
            {
                // Detach before clearing: while the control is still a child, clearing would inherit the panel's DataContext.
                Children.Remove(control);
                control.ClearValue(StyledElement.DataContextProperty);
            }
        }

        pool.Clear();
        poolCount = 0;
    }

    private void ResetControlForReuse(Control control)
    {
        if (control is IRecyclableRowView fast)
        {
            fast.ResetForReuse();
            return;
        }

        // Fast-path for known stateless rows (meta, divider, footnote, working, notice)
        var dc = control.DataContext;
        if (dc is TurnMetaViewModel or TurnDividerViewModel or TurnFootnoteViewModel or TurnWorkingViewModel
            or TurnNoticeViewModel or NoticeViewModel or SyntheticNoticeViewModel or TurnSyntheticNoticeViewModel
            or CompactionItemViewModel or TurnCompactionViewModel or KeepBoundaryItemViewModel or TurnKeepBoundaryViewModel)
        {
            return;
        }

        // Zero-allocation walk for UserMessage template or test controls with inner ScrollViewer / SelectableTextBlock
        resetWalk.Clear();
        resetWalk.Push(control);
        try
        {
            while (resetWalk.Count > 0)
            {
                var visual = resetWalk.Pop();
                switch (visual)
                {
                    case IRecyclableRowView recyclable:
                        recyclable.ResetForReuse();
                        continue;
                    case SelectableCard card:
                        card.ResetForReuse();
                        break;
                    case ScrollViewer viewer:
                        viewer.ClearValue(ScrollViewer.OffsetProperty);
                        break;
                    case SelectableTextBlock text:
                        text.ClearValue(SelectableTextBlock.SelectionStartProperty);
                        text.ClearValue(SelectableTextBlock.SelectionEndProperty);
                        break;
                }

                if (visual.GetVisualChildren() is IReadOnlyList<Visual> list)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        resetWalk.Push(list[i]);
                    }
                }
                else
                {
                    foreach (var child in visual.GetVisualChildren())
                    {
                        resetWalk.Push(child);
                    }
                }
            }
        }
        finally
        {
            resetWalk.Clear();
        }
    }

    private void OnTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        for (var v = source; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (ReferenceEquals(v.GetVisualParent(), this) && v is Control rowControl)
            {
                var item = ItemFromContainer(rowControl);
                if (item is not null)
                {
                    interactionItem = item;
                    interactionTick = Environment.TickCount64;
                }

                return;
            }
        }
    }

    private void OnTunnelKeyDown(object? sender, KeyEventArgs e) =>
        keyDownTick = Environment.TickCount64;

    private double EstimateRowHeight(object? item, double contentWidth)
    {
        if (item is null)
        {
            return DefaultFallbackHeight;
        }

        switch (item)
        {
            case UserMessageViewModel message:
            {
                var textHeight = message.HasText ? Math.Min(240, EstimateTextHeight(message.Text, Math.Max(120, contentWidth - 22), 20)) : 0;
                var images = message.HasImages ? 80 : 0;
                var files = message.HasFiles ? 44 : 0;
                var actions = message.HasActions ? 22 : 0;
                return Math.Max(34, textHeight + 30 + images + files + actions);
            }

            case TurnMetaViewModel:
                return 26;

            case TurnBarViewModel bar:
                return 68 + (bar.HasDrawer ? Math.Max(120, Math.Min(400, (viewport.Height > 0 ? viewport.Height : 600) * 0.4)) : 0);

            case TurnTextViewModel text:
                if (text.IsIntermediate && text.IsClamped)
                {
                    return 112;
                }

                var charsPerLine = Math.Max(12, (int)(Math.Max(160, contentWidth - 22) / 7.5));
                return Math.Clamp(text.Document.EstimateLineCount(charsPerLine) * 20 + 24, 44, 4000);

            case TurnDividerViewModel:
                return 28;

            case TurnFootnoteViewModel:
            case TurnWorkingViewModel:
                return 26;

            case TurnNoticeViewModel:
                return 34;

            case NoticeViewModel:
                return 34;

            case SyntheticNoticeViewModel:
            case TurnSyntheticNoticeViewModel:
                return 32;

            case CompactionItemViewModel standalone:
                return EstimateCompactionHeight(standalone.Content, contentWidth);

            case TurnCompactionViewModel block:
                return EstimateCompactionHeight(block.Content, contentWidth);

            case KeepBoundaryItemViewModel:
            case TurnKeepBoundaryViewModel:
                return 32;

            default:
                hasGenericItems = true;
                return genericStats.TryGetValue(item.GetType(), out var stats) && stats.Count > 0
                    ? stats.Sum / stats.Count
                    : DefaultFallbackHeight;
        }
    }

    private static bool IsKnownTranscriptItem(object item) =>
        item is UserMessageViewModel or TurnMetaViewModel or TurnBarViewModel or TurnTextViewModel
            or TurnDividerViewModel or TurnFootnoteViewModel or TurnWorkingViewModel
            or TurnNoticeViewModel or NoticeViewModel or SyntheticNoticeViewModel or TurnSyntheticNoticeViewModel
            or CompactionItemViewModel or TurnCompactionViewModel or KeepBoundaryItemViewModel or TurnKeepBoundaryViewModel;

    /// <summary>
    /// The row's height for the list's layout estimate. The divider is the wavy rule with its pad in the middle and the
    /// summary panel only once it opens; the superseded row is one 24 px line (plus that panel); the notice box prints the
    /// summary inline, so it grows with whatever it holds.
    /// </summary>
    private static double EstimateCompactionHeight(CompactionViewModel content, double contentWidth)
    {
        var body = content.ShowSummaryPanel || content.ShowInlineSummary
            ? Math.Min(4000, EstimateTextHeight(content.Summary, Math.Max(160, contentWidth - 44), 18))
            : 0;
        return content.Kind switch
        {
            CompactionRowKind.Divider => content.ShowSummaryPanel ? body + 42 + 31 : 31,
            CompactionRowKind.Superseded => content.ShowSummaryPanel ? body + 28 + 30 : 30,
            _ => Math.Max(34, body + 36),
        };
    }

    private static double EstimateTextHeight(string text, double width, double lineHeight)
    {
        if (string.IsNullOrEmpty(text))
        {
            return lineHeight;
        }

        var charsPerLine = Math.Max(12, (int)(width / 7.2));
        var lines = 1;
        var col = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines++;
                col = 0;
            }
            else if (++col >= charsPerLine)
            {
                lines++;
                col = 0;
            }
        }

        return lines * lineHeight;
    }

    private void RecordGenericSample(Type type, double? previousHeight, double newHeight)
    {
        if (!genericStats.TryGetValue(type, out var stats))
        {
            genericStats[type] = stats = new GenericTypeStats();
        }

        if (previousHeight is { } prev)
        {
            stats.Sum += newHeight - prev;
        }
        else
        {
            stats.Sum += newHeight;
            stats.Count++;
        }
    }

    private void ForgetGenericSample(Type type, double oldHeight)
    {
        if (genericStats.TryGetValue(type, out var stats) && stats.Count > 0)
        {
            stats.Sum = Math.Max(0, stats.Sum - oldHeight);
            stats.Count--;
        }
    }

    private void RefreshUnmeasuredGenericHeights(IList list)
    {
        var count = Math.Min(list.Count, heightIndex.Count);
        for (var i = 0; i < count; i++)
        {
            if (heightIndex.IsMeasured(i))
            {
                continue;
            }

            if (list[i] is { } item && !IsKnownTranscriptItem(item) && genericStats.TryGetValue(item.GetType(), out var stats) && stats.Count > 0)
            {
                heightIndex.SetHeight(i, stats.Sum / stats.Count, isMeasured: false);
            }
        }
    }
}
