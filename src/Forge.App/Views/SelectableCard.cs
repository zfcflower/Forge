using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Forge.App.Views;

/// <summary>
/// A message card that selects as one run of text: a drag started in any paragraph keeps going through lists, quotes and code
/// blocks, and Ctrl+C copies the card's part of it. Cross-card selection is deliberately not supported — a press in another
/// card clears this one — because the transcript is a list of cards and a selection that silently spans them is not what a
/// reader wants when they drag to scroll. The selection gestures themselves live in <see cref="SelectableRegion"/>, shared
/// with the other selectable areas (the Markdown preview).
/// <para>
/// It keeps its own style key: its looks (<c>user-bubble</c>, <c>thinking-block</c>, <c>assistant-card</c>) are written for
/// <c>views|SelectableCard</c>, so only the few cards on screen are tested against them rather than every Border.
/// </para>
/// </summary>
internal sealed class SelectableCard : Border, ISelectableRegionHost
{
    private readonly SelectableRegion selection;

    [ThreadStatic]
    private static Stack<Visual>? sharedWalk;

    public SelectableCard()
    {
        selection = new SelectableRegion(this);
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
    internal bool HasSelection => selection.HasSelection;

    SelectableRegion ISelectableRegionHost.SelectionRegion => selection;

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

    /// <summary>Selects everything the card holds. Driven by Ctrl+A when this card is the one with a selection or holds the focus.</summary>
    internal void SelectAll() => selection.SelectAll();

    /// <summary>Re-collects the blocks after a virtualized host realized or virtualized a block.</summary>
    internal void RefreshBlocks() => selection.RefreshBlocks();

    /// <summary>Clears transient selection and pointer state before this card is recycled for another row.</summary>
    internal void ResetForReuse() => selection.ResetForReuse();

    /// <summary>Drops this card's selection and forgets it as the holder.</summary>
    internal void Clear() => selection.Clear();

    /// <summary>The selected text, blocks joined in reading order; code blocks are fenced so a copied snippet stays code.</summary>
    internal string? SelectedText() => selection.SelectedText();

    /// <summary>The whole card as plain text, what the menu's Copy puts on the clipboard when the card holds no selection.</summary>
    internal string? WholeText() => selection.WholeText();

    /// <summary>A press that lands outside this card drops its selection.</summary>
    internal void ClearWhenPressOutside(Visual? source) => selection.ClearWhenPressOutside(source);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        selection.Attached();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        selection.Detached();
        base.OnDetachedFromVisualTree(e);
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
}
