using Avalonia;
using Avalonia.Controls;
using Forge.App.Changes.Markdown;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// Renders a streaming reply as Markdown. The view model hands over a <see cref="StreamingMarkdown"/> document: a committed
/// block prefix that is published once, and a live tail that is re-parsed on every append. This view keeps one panel entry
/// per block, appends an entry when a block is committed, and refreshes only the last live block - in place for the two
/// kinds it can be (a paragraph or heading gets new inlines, a code block gets new text, a list or table keeps the rows that
/// came from ended lines and rebuilds only the last one), rebuilt only when the block's kind changed. A whole reply is
/// therefore never re-laid out: the cost of a flush is the size of the tail.
/// <para>Committed blocks outside the viewport are virtualized by <see cref="MarkdownBlockPanel"/>: they give up their
/// controls, text layout and shaped glyphs, keeping only their measured height and selectable text. Scrolling back into
/// them rebuilds the control from the block (reusing the text/code pools).</para>
/// <para>The rendered tree is kept while the view is detached (a session in a background tab keeps streaming): the
/// subscription pauses, and the next attach catches up through <see cref="Sync"/>. That also keeps the view out of the view
/// model's lifetime once the tab is gone.</para>
/// </summary>
public partial class ChatMarkdownView : UserControl
{
    private const int MaxTextPool = 16;
    private const int MaxCodePool = 8;

    private Stack<MarkdownTextBlock>? textPool;
    private Stack<MarkdownCodeBlock>? codePool;
    private TurnTextViewModel? model;
    private int committed;
    private int revision;
    private bool listening;

    public ChatMarkdownView()
    {
        InitializeComponent();
        Body.ControlFactory = BuildControl;
        Body.ControlReclaimer = ReclaimControl;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Listen();
        Sync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Silence();
        if (model is null)
        {
            textPool?.Clear();
            codePool?.Clear();
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>() && model is not null)
        {
            Sync();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var wasListening = listening;
        Silence();
        Bind(DataContext as TurnTextViewModel);
        if (wasListening && model is not null)
        {
            Listen();
        }
    }

    internal void ResetForReuse()
    {
        Silence();
        model = null;
        committed = 0;
        revision = 0;
        Truncate(0);
        InvalidateMeasure();
    }

    private void Bind(TurnTextViewModel? next)
    {
        if (ReferenceEquals(model, next))
        {
            return;
        }

        model = next;
        Rebuild();
    }

    private void Listen()
    {
        if (model is null)
        {
            return;
        }

        model.ContentChanged -= OnContentChanged;
        model.ContentChanged += OnContentChanged;
        listening = true;
    }

    private void Silence()
    {
        if (!listening)
        {
            return;
        }

        model?.ContentChanged -= OnContentChanged;
        listening = false;
    }

    private void OnContentChanged(object? sender, EventArgs e) => Sync();

    private void Rebuild()
    {
        Truncate(0);
        committed = 0;
        revision = model?.Document.Revision ?? 0;
        Sync();
        InvalidateMeasure();
    }

    private void Sync()
    {
        if (model is null || !IsVisible)
        {
            return;
        }

        // The committed prefix only ever grows, except when completion replaced it; the revision says which, without walking it.
        var stable = model.Document.Stable;
        if (model.Document.Revision != revision || stable.Count < committed)
        {
            Rebuild();
            return;
        }

        if (stable.Count > committed)
        {
            // Promote any matching live prefix controls already rendered in place before truncating & adding the rest.
            while (committed < stable.Count
                   && committed < Body.Count
                   && Promotable(Body[committed], stable[committed]))
            {
                Body[committed].Block = stable[committed];
                committed++;
            }

            if (committed < stable.Count)
            {
                Truncate(committed);
                for (var index = committed; index < stable.Count; index++)
                {
                    var block = stable[index];
                    if (MarkdownRenderer.CanStartVirtual(block))
                    {
                        AddVirtual(block);
                    }
                    else
                    {
                        Add(block);
                    }
                }

                committed = stable.Count;
            }
        }

        SyncLive(model.Document.Live);
        Body.MarkStable(committed);
        InvalidateMeasure();
    }

    /// <summary>Refreshes the tail, rebuilding only from the first live block that is no longer the block it was.</summary>
    private void SyncLive(IReadOnlyList<MdBlock> live)
    {
        var last = live.Count - 1;
        for (var index = 0; index < live.Count; index++)
        {
            var position = committed + index;
            if (position >= Body.Count || !Reusable(Body[position].Block, live[index], index == last))
            {
                Truncate(position);
                for (var tail = index; tail < live.Count; tail++)
                {
                    Add(live[tail]);
                }

                return;
            }

            if (index == last)
            {
                Refresh(position, live[index]);
            }
        }

        Truncate(committed + live.Count);
    }

    /// <summary>
    /// Whether the control rendered for a live block can stand for the committed block that replaces it: the same block,
    /// and every line of it had ended when that control was rendered. A block still fed by the unfinished line shows only
    /// the text up to where that line stood, so a flush carrying the rest of the line together with the blank line that
    /// commits the paragraph would otherwise promote that shorter prefix and keep it rendered for the rest of the reply.
    /// </summary>
    private static bool Promotable(MarkdownBlockEntry entry, MdBlock committed) =>
        entry.Block.EndLine <= entry.CompleteLines && StreamingMarkdown.SameBlock(entry.Block, committed);

    /// <summary>
    /// Whether a rendered block can serve the next parse of the same block. Everything but the tail must be the identical
    /// block; the tail may still grow (a code block gaining a line, a paragraph gaining text), so for it only the kind and the
    /// first line matter - <see cref="Refresh"/> replaces its whole content anyway.
    /// </summary>
    private static bool Reusable(MdBlock rendered, MdBlock next, bool isLast) =>
        isLast
            ? rendered.Kind == next.Kind && rendered.StartLine == next.StartLine
            : StreamingMarkdown.SameBlock(rendered, next);

    /// <summary>
    /// Re-renders the last live block: a growing paragraph or heading only needs new inlines, a code block only new text, and
    /// a list or table keeps the rows that came from ended lines and rebuilds only the rest, so the control survives the flush;
    /// anything else is replaced.
    /// </summary>
    private void Refresh(int position, MdBlock block)
    {
        var entry = Body[position];
        var rendered = entry.Block;
        var control = entry.Control;
        var now = model?.Document.CompleteLines ?? 0;
        if (control is null)
        {
            Truncate(position);
            Add(block);
            return;
        }

        if (block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading && control is MarkdownTextBlock text)
        {
            text.SetInlines(block.Inlines);
            entry.Block = block;
            entry.CompleteLines = now;
            Body.NotifyContentChanged();
            return;
        }

        if (block.Kind is MdBlockKind.Code or MdBlockKind.Html && control is MarkdownCodeBlock code)
        {
            // The fence's info string can arrive in pieces ("```" then "mermaid"): the block that started as plain code
            // becomes a Mermaid block as soon as the info says so, instead of waiting for the reply to be rebuilt.
            if (MarkdownRenderer.IsMermaid(MarkdownRenderer.CodeInfo(block)))
            {
                Truncate(position);
                Add(block);
                return;
            }

            code.Update(block.Text, MarkdownRenderer.CodeInfo(block));
            entry.Block = block;
            entry.CompleteLines = now;
            Body.NotifyContentChanged();
            return;
        }

        if (block.Kind is MdBlockKind.Code && control is MermaidBlockView mermaid)
        {
            // The block decides what to do with an open fence (show the source) and with a closed one (render); the view only
            // hands it the current text and whether the fence just closed.
            mermaid.Update(block.Text, MarkdownRenderer.CodeInfo(block), block.FenceClosed);
            entry.Block = block;
            entry.CompleteLines = now;
            Body.NotifyContentChanged();
            return;
        }

        if (MarkdownRenderer.TryGrow(control, rendered, block, now))
        {
            entry.Block = block;
            entry.CompleteLines = now;
            Body.NotifyContentChanged();
            return;
        }

        Truncate(position);
        Add(block);
    }

    private void Add(MdBlock block)
    {
        var entry = new MarkdownBlockEntry
        {
            Block = block,
            CompleteLines = model?.Document.CompleteLines ?? 0,
        };
        var control = BuildControl(entry);
        if (Body.Count > 0 && IsFragment(Body[Body.Count - 1].Block, block))
        {
            // A paragraph committed in fragments (an over-long one, see StreamingMarkdown) reads as one paragraph while it
            // streams: the panel's block spacing would otherwise open a gap at every fragment line.
            control.Margin = new Thickness(0, -Body.Spacing, 0, 0);
        }

        entry.Margin = control.Margin;
        Body.Add(entry, control);
    }

    private void AddVirtual(MdBlock block)
    {
        var entry = new MarkdownBlockEntry
        {
            Block = block,
            CompleteLines = model?.Document.CompleteLines ?? 0,
            IsStable = true,
        };
        if (Body.Count > 0 && IsFragment(Body[Body.Count - 1].Block, block))
        {
            entry.Margin = new Thickness(0, -Body.Spacing, 0, 0);
        }

        Body.AddVirtual(entry);
    }

    private Control BuildControl(MarkdownBlockEntry entry)
    {
        var block = entry.Block;
        Control? control = null;
        if (block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading && textPool is { Count: > 0 } && textPool.TryPop(out var reused))
        {
            if (MarkdownRenderer.TryPopulateTextBlock(reused, block))
            {
                control = reused;
            }
            else
            {
                textPool.Push(reused);
            }
        }

        if (control is null && MarkdownRenderer.IsPlainCode(block) && codePool is { Count: > 0 } && codePool.TryPop(out var reusedCode))
        {
            reusedCode.Update(block.Text, MarkdownRenderer.CodeInfo(block));
            control = reusedCode;
        }

        return control ?? MarkdownRenderer.Render(block);
    }

    private void ReclaimControl(MarkdownBlockEntry entry, Control control)
    {
        if (control is MarkdownTextBlock tb && tb.GetType() == typeof(MarkdownTextBlock) && (textPool?.Count ?? 0) < MaxTextPool)
        {
            tb.ResetForReuse();
            (textPool ??= new Stack<MarkdownTextBlock>()).Push(tb);
        }
        else if (control is MarkdownCodeBlock code && (codePool?.Count ?? 0) < MaxCodePool)
        {
            code.Update(string.Empty, string.Empty);
            (codePool ??= new Stack<MarkdownCodeBlock>()).Push(code);
        }
    }

    /// <summary>Two paragraphs on adjacent lines are fragments of one: a single parse never produces them.</summary>
    private static bool IsFragment(MdBlock previous, MdBlock block) =>
        previous.Kind == MdBlockKind.Paragraph && block.Kind == MdBlockKind.Paragraph && block.StartLine == previous.EndLine + 1;

    private void Truncate(int count) => Body.Truncate(count);
}
