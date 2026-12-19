using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Localization;

namespace Forge.App.Views;

/// <summary>A visual that presents its selectable blocks itself, in reading order, instead of exposing them as descendant
/// visuals - a virtualized Markdown panel whose off-screen blocks have no controls.</summary>
internal interface ISelectableBlockSource
{
    void CollectSelectableBlocks(List<ISelectableBlock> target);
}

/// <summary>One run of selectable text inside a card: a <see cref="SelectableTextBlock"/> is the only implementation today.</summary>
internal interface ISelectableBlock
{
    string? Text { get; }

    /// <summary>
    /// The length of <see cref="Text"/> without materialising it: a block whose content lives in inlines answers from a
    /// cached length instead of rebuilding the whole string for every block the card paints on every drag move.
    /// </summary>
    int TextLength { get; }

    string SelectedText { get; }

    int SelectionStart { get; set; }

    int SelectionEnd { get; set; }

    void SelectAll();

    void ClearSelection();

    /// <summary>The character index nearest to <paramref name="point"/>, in the block's own coordinates.</summary>
    int IndexAt(Point point);
}

/// <summary>
/// Point-to-character for a selectable block, in the block's own coordinates. The framework's own hit test over the
/// block's <see cref="TextLayout"/> does the line lookup (no allocation) - the same call <c>SelectableTextBlock</c>'s pointer
/// handling makes - so the card's drag and a block's own click agree on the character. The layout sits inside the
/// control's padding, so the padding is removed first.
/// </summary>
internal static class SelectableTextHit
{
    public static int IndexAt(SelectableTextBlock block, int length, Point point)
    {
        if (block.TextLayout is not { } layout)
        {
            return 0;
        }

        var padding = block.Padding;
        var position = layout.HitTestPoint(new Point(point.X - padding.Left, point.Y - padding.Top)).TextPosition;
        return Math.Clamp(position, 0, length);
    }

    /// <summary>
    /// The length of the text the inlines spell, without building it: the same concatenation
    /// <see cref="InlineCollection.Text"/> performs (a run's text, a span's children, a line break, a one-character
    /// placeholder for an embedded control). -1 when the collection holds an inline kind this walk does not know, so the
    /// caller can fall back to the string.
    /// </summary>
    public static int Length(InlineCollection? inlines)
    {
        if (inlines is null || inlines.Count == 0)
        {
            return 0;
        }

        var length = 0;
        foreach (var inline in inlines)
        {
            var part = Length(inline);
            if (part < 0)
            {
                return -1;
            }

            length += part;
        }

        return length;
    }

    private static int Length(Inline inline) => inline switch
    {
        Run run => run.Text?.Length ?? 0,
        Span span => Length(span.Inlines),
        LineBreak => Environment.NewLine.Length,
        InlineUIContainer => 1,
        _ => -1,
    };
}

/// <summary>
/// The block range one card selection covers: the block the press anchored in and the one the pointer is over, each with a
/// character offset. The arithmetic (which block is fully inside, which two are half inside) lives here so it can be checked
/// without a pointer, and so a move repaints only the blocks whose share actually changed.
/// </summary>
internal readonly record struct CardSelection(int AnchorBlock, int AnchorChar, int HeadBlock, int HeadChar)
{
    /// <summary>The range in reading order: first block and its start offset, last block and its end offset.</summary>
    public (int First, int FirstChar, int Last, int LastChar) Ordered()
    {
        if (AnchorBlock < HeadBlock)
        {
            return (AnchorBlock, AnchorChar, HeadBlock, HeadChar);
        }

        if (AnchorBlock > HeadBlock)
        {
            return (HeadBlock, HeadChar, AnchorBlock, AnchorChar);
        }

        return (AnchorBlock, Math.Min(AnchorChar, HeadChar), AnchorBlock, Math.Max(AnchorChar, HeadChar));
    }

    /// <summary>What one block contributes: a start and an end, or (-1, -1) when it is outside the range.</summary>
    public (int Start, int End) For(int index, int length)
    {
        var (first, firstChar, last, lastChar) = Ordered();
        if (index < first || index > last)
        {
            return (-1, -1);
        }

        var start = index == first ? Math.Clamp(firstChar, 0, length) : 0;
        var end = index == last ? Math.Clamp(lastChar, 0, length) : length;
        return end <= start ? (start, start) : (start, end);
    }
}

/// <summary>
/// A message card that selects as one run of text: a drag started in any paragraph keeps going through lists, quotes and code
/// blocks, and Ctrl+C copies the card's part of it. Cross-card selection is deliberately not supported — a press in another
/// card clears this one — because the transcript is a list of cards and a selection that silently spans them is not what a
/// reader wants when they drag to scroll.
/// <para>
/// The press itself is left alone so a plain click still reaches the block (word select) and a link still opens; the card takes
/// the pointer over on the first move past <see cref="DragThreshold"/>, clears the block's own selection and drives every block
/// in the range from then on. The range lives on the card as (block, character) pairs, so a block re-created after the row was
/// recycled is painted again when the card is re-attached.
/// </para>
/// <para>
/// It keeps its own style key: its looks (<c>user-bubble</c>, <c>thinking-block</c>, <c>assistant-card</c>) are written for
/// <c>views|SelectableCard</c>, so only the few cards on screen are tested against them rather than every Border.
/// </para>
/// </summary>
internal sealed class SelectableCard : Border
{
    private const double DragThreshold = 3;
    private const double EdgeStep = 16;

    /// <summary>The one card holding a selection; a press anywhere else clears it.</summary>
    private static SelectableCard? owner;
    private static readonly ConditionalWeakTable<TopLevel, TopLevelHook> TopHooks = [];

    [ThreadStatic]
    private static Stack<Visual>? sharedWalk;

    private sealed class TopLevelHook
    {
        public int Count;
    }

    private readonly List<ISelectableBlock> range = [];

    /// <summary>
    /// The window this card registered a ref-counted hook on so a single listener serves every card in the window.
    /// </summary>
    private TopLevel? hookedTop;

    /// <summary>Per-block applied selection, so a move inside one block does not repaint its neighbours.</summary>
    private readonly List<int> appliedStart = [];
    private readonly List<int> appliedEnd = [];

    private ISelectableBlock? pressed;
    private ISelectableBlock? contextBlock;
    private MenuFlyout? selectionMenu;
    private MenuItem? copyItem;
    private MenuItem? selectAllItem;
    private IPointer? pointer;
    private Point pressedAt;
    private bool dragging;
    private bool hasSelection;
    private CardSelection selection;
    private ScrollViewer? scroller;
    private DispatcherTimer? edgeTimer;
    private int edgeDirection;
    private double pointerX;

    public SelectableCard()
    {
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
    }

    /// <summary>
    /// Whether this card takes the whole width it is offered once the text it holds wraps onto a second line. A message reads as
    /// a paragraph rather than as a ragged column: one line still hugs its words, two or more fill the text column so the right
    /// edge lands where the reply card's does.
    /// <para>Decided against the width the card was offered, never against the width it then takes: that constraint does not change
    /// between layout passes, so the same measurement keeps answering the same way and the two layouts cannot flip back and
    /// forth. Usage: <c>views:SelectableCard.FillsWrappedWidth="True"</c>.</para>
    /// </summary>
    public static readonly AttachedProperty<bool> FillsWrappedWidthProperty =
        AvaloniaProperty.RegisterAttached<SelectableCard, bool>("FillsWrappedWidth", typeof(SelectableCard));

    /// <summary>Whether this card currently holds a selection; the copy command and the clearance rule both read it.</summary>
    internal bool HasSelection => hasSelection;

    public static bool GetFillsWrappedWidth(SelectableCard card) => card.GetValue(FillsWrappedWidthProperty);

    public static void SetFillsWrappedWidth(SelectableCard card, bool value) => card.SetValue(FillsWrappedWidthProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var desired = base.MeasureOverride(availableSize);

        // Only a card the template asked for, only under a bounded width, and only when the text really wrapped: the measurement
        // the base pass just made is the one at the offered width, which is exactly the question being asked.
        if (GetValue(FillsWrappedWidthProperty)
            && double.IsFinite(availableSize.Width)
            && desired.Width < availableSize.Width
            && WrapsOntoASecondLine())
        {
            return new Size(availableSize.Width, desired.Height);
        }

        return desired;
    }

    /// <summary>Whether the text under this card was laid out on more than one line. A user bubble holds one block, so this walk
    /// stops after a handful of visuals; it allocates one stack rather than an enumerator chain, and only runs while the card is
    /// narrower than what it was offered.</summary>
    private bool WrapsOntoASecondLine()
    {
        var walk = sharedWalk ??= new Stack<Visual>();
        walk.Clear();
        walk.Push(this);
        try
        {
            while (walk.Count > 0)
            {
                var visual = walk.Pop();
                if (visual is TextBlock { TextLayout.TextLines.Count: > 1 })
                {
                    return true;
                }

                if (visual.GetVisualChildren() is IReadOnlyList<Visual> list)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        walk.Push(list[i]);
                    }
                }
                else
                {
                    foreach (var child in visual.GetVisualChildren())
                    {
                        walk.Push(child);
                    }
                }
            }

            return false;
        }
        finally
        {
            walk.Clear();
        }
    }

    /// <summary>
    /// Takes over as the one card with a selection: the previous holder is cleared, and the press that started it is recorded
    /// so a drag can begin from the character under the pointer.
    /// </summary>
    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var properties = e.GetCurrentPoint(this).Properties;

        // A right press is the menu's: the selection it was opened on has to survive, and every part of the card answers
        // with the card's menu - a block (a block that appeared after attach, an expanded tool output, still carries the
        // framework's own single-block menu at this point) and the card itself, so a press on the border's padding or in
        // the gap between two blocks opens the same menu instead of nothing. A left press is a new gesture, handled below.
        if (properties.IsRightButtonPressed)
        {
            // Collect first: the menu decides "select all" from the blocks this card holds, and a card that was never
            // pressed has not collected them yet.
            Collect();
            contextBlock = BlockOf(e.Source as Visual);
            return;
        }

        if (!properties.IsLeftButtonPressed)
        {
            return;
        }

        // A press on a scroll bar (thumb, track or arrow) is the scroll bar's drag: taking the pointer over past the threshold
        // would turn it into a text selection and the bar would not move.
        if (e.Source is Visual source && source.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null)
        {
            return;
        }

        // A left press drops the selection, this card's or another's: a plain click deselects, and a drag paints a new range
        // from where it lands. Clearing on the press, not on release, also keeps a click inside the selection predictable.
        if (owner is { } holder)
        {
            holder.Clear();
        }

        pressedAt = e.GetPosition(this);
        Collect();
        pressed = BlockAt(pressedAt);
        pointer = e.Pointer;
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (pressed is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (!dragging)
        {
            if (Math.Abs(point.X - pressedAt.X) < DragThreshold && Math.Abs(point.Y - pressedAt.Y) < DragThreshold)
            {
                return;
            }

            BeginDrag();
        }

        // From here the card owns the gesture: a block that also extended its own selection would paint a second range.
        e.Handled = true;
        pointerX = point.X;
        Extend(point);
        TrackEdgeScroll(e);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!dragging)
        {
            pressed = null;
            return;
        }

        dragging = false;
        pressed = null;
        StopEdgeScroll();
        pointer?.Capture(null);
        pointer = null;
        e.Handled = true;
    }

    private void BeginDrag()
    {
        Collect();
        if (range.Count == 0 || pressed is not { } block)
        {
            return;
        }

        owner = this;
        hasSelection = true;
        dragging = true;
        pointer?.Capture(this);

        var index = IndexOf(block);
        var character = block.IndexAt(Translate(pressedAt, block));
        selection = new CardSelection(index, character, index, character);
        Apply();
    }

    private void Extend(Point point)
    {
        if (range.Count == 0)
        {
            return;
        }

        var block = BlockAt(point);
        if (block is null)
        {
            // The pointer left the text (padding, or beyond the card): hold the nearest block and let the edge scroll carry it.
            if (point.Y < 0)
            {
                selection = selection with { HeadBlock = 0, HeadChar = 0 };
            }
            else if (point.Y > Bounds.Height)
            {
                selection = selection with { HeadBlock = range.Count - 1, HeadChar = range[^1].TextLength };
            }

            Apply();
            return;
        }

        selection = selection with { HeadBlock = IndexOf(block), HeadChar = block.IndexAt(Translate(point, block)) };
        Apply();
    }

    private void Apply()
    {
        for (var index = 0; index < range.Count; index++)
        {
            var block = range[index];
            var (start, end) = selection.For(index, block.TextLength);
            if (appliedStart[index] == start && appliedEnd[index] == end)
            {
                continue;
            }

            // An empty range is not a selection: ClearSelection keeps the state the copy command reads consistent. Nothing
            // was written into the block, so the remembered state stays "holds no range": the first non-empty range after
            // this writes both halves, including a start of 0.
            if (start < 0 || end <= start)
            {
                if (appliedStart[index] >= 0)
                {
                    block.ClearSelection();
                }

                appliedStart[index] = -1;
                appliedEnd[index] = -1;
                continue;
            }

            // Setting either property - even to the value it already holds - makes the framework drop the block's text
            // layout and re-measure it, so only the half whose share actually moved is written.
            if (appliedStart[index] != start)
            {
                block.SelectionStart = start;
            }

            if (appliedEnd[index] != end)
            {
                block.SelectionEnd = end;
            }

            appliedStart[index] = start;
            appliedEnd[index] = end;
        }
    }

    /// <summary>
    /// Selects everything the card holds. Driven by Ctrl+A when this card is the one with a selection or holds the focus, so a
    /// reply, a tool's expanded output or a thinking block can be taken as a whole without dragging through it.
    /// </summary>
    internal void SelectAll()
    {
        Collect();
        if (range.Count == 0)
        {
            return;
        }

        if (owner is { } other && !ReferenceEquals(other, this))
        {
            other.Clear();
        }

        owner = this;
        hasSelection = true;
        selection = new CardSelection(0, 0, range.Count - 1, range[^1].TextLength);
        Apply();
    }

    /// <summary>Re-collects the blocks after a virtualized host realized or virtualized a block, keeping the card's selection
    /// range applied to whatever now represents those characters.</summary>
    internal void RefreshBlocks()
    {
        if (!hasSelection)
        {
            return;
        }

        Collect();
        Apply();
        if (contextBlock is not null && !range.Contains(contextBlock))
        {
            contextBlock = null;
        }
    }

    /// <summary>Clears transient selection and pointer state before this card is recycled for another row.</summary>
    internal void ResetForReuse()
    {
        Clear();
        pressed = null;
        contextBlock = null;
        pointer = null;
    }

    /// <summary>Drops this card's selection and forgets it as the holder.</summary>
    internal void Clear()
    {
        if (!hasSelection && owner is null)
        {
            return;
        }

        hasSelection = false;
        dragging = false;
        StopEdgeScroll();
        for (var index = 0; index < range.Count; index++)
        {
            if (appliedStart[index] >= 0)
            {
                range[index].ClearSelection();
                appliedStart[index] = -1;
                appliedEnd[index] = -1;
            }
        }

        if (ReferenceEquals(owner, this))
        {
            owner = null;
        }
    }

    /// <summary>The selected text, blocks joined in reading order; code blocks are fenced so a copied snippet stays code.</summary>
    internal string? SelectedText()
    {
        if (!hasSelection || range.Count == 0)
        {
            return null;
        }

        var (first, _, last, _) = selection.Ordered();
        var builder = new System.Text.StringBuilder();
        for (var index = first; index <= last; index++)
        {
            var block = range[index];
            var part = index > first && index < last ? block.Text ?? string.Empty : block.SelectedText;
            if (part.Length == 0)
            {
                continue;
            }

            Append(builder, block, part);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>
    /// The whole card as plain text, what the menu's Copy puts on the clipboard when the card holds no selection: one
    /// paragraph per block, code blocks fenced, so a right-click and Copy is the message rather than nothing.
    /// </summary>
    internal string? WholeText()
    {
        if (range.Count == 0)
        {
            Collect();
        }

        var builder = new System.Text.StringBuilder();
        foreach (var block in range)
        {
            if (block.Text is { Length: > 0 } part)
            {
                Append(builder, block, part);
            }
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>One block's contribution: a blank line between blocks, a fence around code - the shape Ctrl+C writes too.</summary>
    private static void Append(System.Text.StringBuilder builder, ISelectableBlock block, string part)
    {
        if (builder.Length > 0)
        {
            builder.Append("\n\n");
        }

        if (block is MarkdownCodeTextBlock or VirtualSelectableSegment { IsCode: true })
        {
            builder.Append("```\n").Append(part).Append("\n```");
        }
        else
        {
            builder.Append(part);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            hookedTop = top;
            var hook = TopHooks.GetOrCreateValue(top);
            if (hook.Count++ == 0)
            {
                top.AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Tunnel);
                // One selection in the window: a press that is not inside the holder drops it, whatever it lands on.
                top.AddHandler(PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Tunnel);
            }
        }

        // A recycled row rebuilds the blocks: paint the selection the card still holds onto the new ones.
        if (hasSelection && ReferenceEquals(owner, this))
        {
            Collect();
            Apply();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (hookedTop is { } top)
        {
            hookedTop = null;
            if (TopHooks.TryGetValue(top, out var hook) && --hook.Count == 0)
            {
                top.RemoveHandler(KeyDownEvent, OnRootKeyDown);
                top.RemoveHandler(PointerPressedEvent, OnRootPointerPressed);
                TopHooks.Remove(top);
            }
        }

        StopEdgeScroll();

        // A detached card is not the window's selection holder any more. The static field would otherwise keep the card, the
        // block controls it collected and (through their data context) the whole closed transcript alive until the user happens
        // to press another card. Clear() first: it is what tells each block to drop its painted range.
        if (ReferenceEquals(owner, this))
        {
            Clear();
        }

        range.Clear();
        appliedStart.Clear();
        appliedEnd.Clear();
        pressed = null;
        contextBlock = null;
        ContextFlyout = null;
        selectionMenu = null;
        scroller = null;
        pointer = null;
        base.OnDetachedFromVisualTree(e);
    }

    private static void OnRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control)
        {
            return;
        }

        var target = owner;
        if (target is null && sender is TopLevel top && top.FocusManager?.GetFocusedElement() is Visual focused)
        {
            for (var current = focused; current is not null; current = current.GetVisualParent())
            {
                if (current is SelectableCard card)
                {
                    target = card;
                    break;
                }
            }
        }

        target?.HandleKeyDown(e);
    }

    private void HandleKeyDown(KeyEventArgs e)
    {
        if (!(ReferenceEquals(owner, this) || ContainsFocus()))
        {
            return;
        }

        if (e.Key is Key.A)
        {
            // The card holding the focus (a reply, a tool output, a thinking block) or the one already selected. A text box
            // keeps its own Ctrl+A: no ancestor of it is a card.
            SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.C or Key.Insert)
        {
            if (SelectedText() is not { Length: > 0 } text)
            {
                return;
            }

            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                _ = clipboard.SetTextAsync(text);
            }

            e.Handled = true;
        }
        else if (e.Key is Key.Escape)
        {
            Clear();
            e.Handled = true;
        }
    }

    private static void OnRootPointerPressed(object? sender, PointerPressedEventArgs e) =>
        owner?.ClearWhenPressOutside(e.Source as Visual);

    /// <summary>
    /// A press that lands outside this card drops its selection — the transcript background, another row's padding, a panel,
    /// the composer. A press inside stays the card's own business: it starts a new drag or a word select.
    /// </summary>
    internal void ClearWhenPressOutside(Visual? source)
    {
        if (!hasSelection)
        {
            return;
        }

        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, this))
            {
                return;
            }

            // A press inside a menu or a flyout is not a press in the transcript: dropping the selection there would empty it
            // before the menu's Copy reads it.
            if (visual is PopupRoot or OverlayPopupHost)
            {
                return;
            }
        }

        Clear();
    }

    /// <summary>
    /// Whether this card (or one of its ancestors) is the copy domain for the control passed in. A code block inside a card
    /// suppresses its own copy badge: the card's right-click already copies the block, and two affordances for one clipboard
    /// would make the narrower one look like the only one.
    /// </summary>
    internal static bool Within(Visual? visual)
    {
        for (var parent = visual; parent is not null; parent = parent.GetVisualParent())
        {
            if (parent is SelectableCard)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The card's context menu. The framework's own menu copies the block it was opened on, which is only a slice of a card
    /// selection; this one copies the selection the card holds - the whole card when it holds none - and offers the card's
    /// Ctrl+A as "select all".
    /// </summary>
    private MenuFlyout Menu()
    {
        if (selectionMenu is not null)
        {
            return selectionMenu;
        }

        copyItem = new MenuItem
        {
            Header = ChatStrings.ChatSelectionCopy,
            InputGesture = new KeyGesture(Key.C, KeyModifiers.Control),
        };
        copyItem.Click += (_, _) => CopyFromMenu();
        selectAllItem = new MenuItem
        {
            Header = ChatStrings.ChatSelectionSelectAll,
            InputGesture = new KeyGesture(Key.A, KeyModifiers.Control),
        };
        selectAllItem.Click += (_, _) => SelectAll();

        // A click outside the menu must both close it and reach the card, otherwise a right click on the card while its own
        // menu is open only dismisses it and the reader has to click a third time to get it back.
        var menu = new MenuFlyout { OverlayDismissEventPassThrough = true };
        menu.Items.Add(copyItem);
        menu.Items.Add(selectAllItem);
        menu.Opening += (_, _) =>
        {
            // Re-read the labels: a card lives long, and the language may change while its menu instance does not.
            copyItem.Header = ChatStrings.ChatSelectionCopy;
            selectAllItem.Header = ChatStrings.ChatSelectionSelectAll;
            // Copy is always available: with no selection it means the whole card, which is what the copy badge used to do.
            copyItem.IsEnabled = hasSelection || range.Count > 0 || contextBlock?.SelectedText is { Length: > 0 };
            selectAllItem.IsEnabled = range.Count > 0;
        };

        return selectionMenu = menu;
    }

    private void CopyFromMenu()
    {
        // The card's selection wins; without one the whole card is copied - a right-click plus Copy is the message, not just
        // the word it landed on. The hit block's own selection is the last resort (a double-clicked word).
        var text = SelectedText() ?? (contextBlock?.SelectedText is { Length: > 0 } own ? own : WholeText());
        if (text is { Length: > 0 } && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            _ = clipboard.SetTextAsync(text);
        }
    }

    /// <summary>The selectable block a press landed on, by walking up from its source.</summary>
    private static ISelectableBlock? BlockOf(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is ISelectableBlock block)
            {
                return block;
            }
        }

        return null;
    }

    /// <summary>Whether the keyboard focus sits inside this card, which is what makes it the target of Ctrl+A.</summary>
    private bool ContainsFocus()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        for (var visual = focused as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, this))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Keeps the gesture alive past the viewport edge: drag out of the list and the transcript scrolls under the pointer.</summary>
    private void TrackEdgeScroll(PointerEventArgs e)
    {
        scroller ??= this.FindAncestorOfType<ScrollViewer>();
        if (scroller is null)
        {
            return;
        }

        var point = e.GetPosition(scroller);
        var direction = point.Y < 0 ? -1 : point.Y > scroller.Viewport.Height ? 1 : 0;
        if (direction == 0)
        {
            StopEdgeScroll();
            return;
        }

        edgeDirection = direction;
        if (edgeTimer is not null)
        {
            return;
        }

        edgeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, OnEdgeTick);
        edgeTimer.Start();
    }

    private void OnEdgeTick(object? sender, EventArgs e)
    {
        if (!dragging || scroller is null)
        {
            StopEdgeScroll();
            return;
        }

        var offset = scroller.Offset;
        var next = offset.WithY(Math.Max(0, offset.Y + (edgeDirection * EdgeStep)));
        if (Math.Abs(next.Y - offset.Y) < 0.5)
        {
            StopEdgeScroll();
            return;
        }

        scroller.Offset = next;
        var edgeY = edgeDirection < 0 ? 0.5 : scroller.Viewport.Height - 0.5;
        var inCard = scroller.TranslatePoint(new Point(0, edgeY), this);
        Extend(inCard is { } point ? new Point(pointerX, point.Y) : new Point(pointerX, edgeDirection < 0 ? 0 : Bounds.Height));
    }

    private void StopEdgeScroll()
    {
        if (edgeTimer is null)
        {
            return;
        }

        edgeTimer.Stop();
        edgeTimer = null;
    }

    /// <summary>Every selectable block of the card, in reading order, into the reused list.</summary>
    private void Collect()
    {
        range.Clear();
        appliedStart.Clear();
        appliedEnd.Clear();
        var walk = sharedWalk ??= new Stack<Visual>();
        walk.Clear();

        // The card carries the menu too: a press on its padding, or in the gap between two blocks, belongs to no block and
        // would otherwise show nothing. A block's own flyout still wins where a block is under the pointer, because that
        // control is nearer.
        ContextFlyout = Menu();
        for (var index = VisualChildren.Count - 1; index >= 0; index--)
        {
            walk.Push(VisualChildren[index]);
        }

        while (walk.Count > 0)
        {
            var visual = walk.Pop();
            if (visual is ISelectableBlockSource source)
            {
                if (visual is Control host)
                {
                    host.ContextFlyout = Menu();
                }

                var before = range.Count;
                source.CollectSelectableBlocks(range);
                for (var index = before; index < range.Count; index++)
                {
                    appliedStart.Add(-1);
                    appliedEnd.Add(-1);
                    if (range[index] is Control control)
                    {
                        control.ContextFlyout = Menu();
                    }
                }
            }
            else if (visual is ISelectableBlock block)
            {
                range.Add(block);
                appliedStart.Add(-1);
                appliedEnd.Add(-1);
                if (block is Control control)
                {
                    // The card's menu replaces the framework's single-block one: Copy takes the card's selection (the block's
                    // own when there is none) and Select all is the Ctrl+A of this card.
                    control.ContextFlyout = Menu();
                }
            }
            else
            {
                // Children are pushed so that the pop order is reading order, and a nested container's children keep theirs.
                if (visual.GetVisualChildren() is IReadOnlyList<Visual> children)
                {
                    for (var index = children.Count - 1; index >= 0; index--)
                    {
                        walk.Push(children[index]);
                    }
                }
                else
                {
                    var materialised = visual.GetVisualChildren().ToList();
                    for (var index = materialised.Count - 1; index >= 0; index--)
                    {
                        walk.Push(materialised[index]);
                    }
                }
            }
        }
    }

    /// <summary>
    /// The selectable block at a point, by geometry rather than by hit test: the card paints its own background, so the hit test
    /// answers with the border and a drag started in a paragraph never found the paragraph. A point in the gap between two
    /// blocks goes to the closer one, within a small tolerance, so dragging through padding does not drop the gesture.
    /// </summary>
    private ISelectableBlock? BlockAt(Point point)
    {
        ISelectableBlock? nearest = null;
        var nearestDistance = double.MaxValue;
        foreach (var block in range)
        {
            if (block is not Visual visual || visual.TranslatePoint(default, this) is not { } origin)
            {
                continue;
            }

            var bounds = new Rect(origin, visual.Bounds.Size);
            if (bounds.Contains(point))
            {
                return block;
            }

            var distance = point.Y < bounds.Top ? bounds.Top - point.Y : point.Y - bounds.Bottom;
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = block;
            }
        }

        return nearestDistance <= 48 ? nearest : null;
    }

    private int IndexOf(ISelectableBlock block)
    {
        for (var index = 0; index < range.Count; index++)
        {
            if (ReferenceEquals(range[index], block))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>A point of this card's coordinates in the block's own coordinates.</summary>
    private Point Translate(Point point, ISelectableBlock block) =>
        block is Visual visual && this.TranslatePoint(point, visual) is { } translated ? translated : point;
}

/// <summary>A code block's text: the same card selection, with the hit test its own <see cref="SelectableTextBlock"/> needs.</summary>
internal class SelectableBlock : SelectableTextBlock, ISelectableBlock
{
    private int textLength = -1;

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    /// <summary>The text this block's offsets count into; a block built from inlines has it in <see cref="TextBlock.Inlines"/>.</summary>
    protected virtual string EffectiveText => Text ?? Inlines?.Text ?? string.Empty;

    string? ISelectableBlock.Text => EffectiveText;

    /// <summary>
    /// The length of the text this block's offsets count into, without building it: a block whose content lives in
    /// <see cref="TextBlock.Inlines"/> walks the inlines once and keeps the number until the content changes, instead of
    /// spelling the whole paragraph into a string for every block the card paints on every drag move.
    /// <para>The cached number follows <see cref="TextBlock.Text"/>, replacement of <see cref="TextBlock.Inlines"/> and
    /// collection-level edits of the inlines (the <see cref="InlineCollection.Invalidated"/> event, which covers a
    /// streaming <c>SetInlines</c> clear-and-refill). It assumes inlines are filled before they are attached to the
    /// collection, as every producer does: assigning <c>Run.Text</c> or editing a nested span's collection after it was
    /// added raises no event and would leave the cache stale.</para>
    /// </summary>
    int ISelectableBlock.TextLength
    {
        get
        {
            if (Text is { } text)
            {
                return text.Length;
            }

            if (textLength >= 0)
            {
                return textLength;
            }

            var length = SelectableTextHit.Length(Inlines);
            return length >= 0 ? textLength = length : Inlines?.Text?.Length ?? 0;
        }
    }

    public int IndexAt(Point point) => SelectableTextHit.IndexAt(this, ((ISelectableBlock)this).TextLength, point);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == TextProperty)
        {
            textLength = -1;
        }
        else if (change.Property == InlinesProperty)
        {
            if (change.OldValue is InlineCollection old)
            {
                old.Invalidated -= OnInlinesInvalidated;
            }

            if (change.NewValue is InlineCollection added)
            {
                added.Invalidated += OnInlinesInvalidated;
            }

            textLength = -1;
        }

        base.OnPropertyChanged(change);
    }

    private void OnInlinesInvalidated(object? sender, EventArgs e) => textLength = -1;
}

/// <summary>A code block's text: the same card selection, and the copy command fences it because it is code.</summary>
internal sealed class MarkdownCodeTextBlock : SelectableBlock;

/// <summary>The text of one selectable block while its control is virtualized away: it holds the exact text, its code-block
/// status and the selection range so the card can still select, copy and re-apply a range across it.</summary>
internal sealed class VirtualSelectableSegment(string text, bool isCode) : ISelectableBlock
{
    private int selectionStart;
    private int selectionEnd;

    public bool IsCode { get; } = isCode;

    public string Text { get; } = text;

    public int TextLength => Text.Length;

    public string SelectedText
    {
        get
        {
            var start = Math.Min(selectionStart, selectionEnd);
            var end = Math.Max(selectionStart, selectionEnd);
            return start == end || end > Text.Length ? string.Empty : Text[start..end];
        }
    }

    public int SelectionStart
    {
        get => selectionStart;
        set => selectionStart = Math.Clamp(value, 0, Text.Length);
    }

    public int SelectionEnd
    {
        get => selectionEnd;
        set => selectionEnd = Math.Clamp(value, 0, Text.Length);
    }

    public void SelectAll()
    {
        selectionStart = 0;
        selectionEnd = Text.Length;
    }

    public void ClearSelection() => selectionEnd = selectionStart;

    public int IndexAt(Point point) => 0;
}

/// <summary>Collects the selectable blocks of a visual subtree in reading order, the same walk the card performs.</summary>
internal static class SelectableBlockWalk
{
    public static void Collect(Visual root, List<ISelectableBlock> target)
    {
        var stack = new Stack<Visual>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var visual = stack.Pop();
            if (visual is ISelectableBlockSource source)
            {
                source.CollectSelectableBlocks(target);
                continue;
            }

            if (visual is ISelectableBlock block)
            {
                target.Add(block);
                continue;
            }

            if (visual.GetVisualChildren() is IReadOnlyList<Visual> children)
            {
                for (var index = children.Count - 1; index >= 0; index--)
                {
                    stack.Push(children[index]);
                }
            }
            else
            {
                var materialised = visual.GetVisualChildren().ToList();
                for (var index = materialised.Count - 1; index >= 0; index--)
                {
                    stack.Push(materialised[index]);
                }
            }
        }
    }
}

