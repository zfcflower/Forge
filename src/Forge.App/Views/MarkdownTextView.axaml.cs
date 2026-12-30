using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Changes.Markdown;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// A fixed stretch of Markdown, rendered with the transcript's own parser, blocks and style dictionary, so a card built here
/// looks like a reply card and behaves the same on a language or theme switch. Unlike <see cref="ChatMarkdownView"/> there is
/// no streaming model behind it: the text arrives whole, so it is parsed once per value, and a value that did not change
/// re-renders nothing — and when a new text arrives (hover cards, recycled panels) existing text and code block controls
/// are reused in place instead of tearing down and rebuilding the visual tree. Like the chat view, blocks outside the
/// viewport are virtualized by the panel.
/// </summary>
public partial class MarkdownTextView : UserControl, ISelectableRegionHost
{
    private const int MaxPoolPerKind = 8;

    private readonly Stack<MarkdownTextBlock> textPool = new();
    private readonly Stack<MarkdownCodeBlock> codePool = new();
    private readonly SelectableRegion selection;
    private (string Text, bool WrapCode, string? ImageDirectory)? rendered;
    private bool wrapCode;
    private bool attached;

    public MarkdownTextView()
    {
        InitializeComponent();
        selection = new SelectableRegion(this);
        Body.ControlFactory = BuildControl;
        Body.ControlReclaimer = ReclaimControl;
    }

    SelectableRegion ISelectableRegionHost.SelectionRegion => selection;

    /// <summary>The selection gestures of this view, shared with the cards: drag across blocks, Ctrl+A, Ctrl+C and the menu.</summary>
    internal SelectableRegion Selection => selection;

    /// <summary>The Markdown to show; empty or null leaves the view blank.</summary>
    [GeneratedStyledProperty]
    public partial string? Text { get; set; }

    /// <summary>Directory of the Markdown source file, tried first for relative image paths; the workspace remains the fallback.</summary>
    [GeneratedStyledProperty]
    public partial string? ImageDirectory { get; set; }

    /// <summary>Lays fenced code out wrapped to the view's width instead of scrolling it sideways.</summary>
    public bool WrapCode
    {
        get => wrapCode;
        set
        {
            if (wrapCode == value)
            {
                return;
            }

            wrapCode = value;
            codePool.Clear();
            Render();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == ImageDirectoryProperty)
        {
            Render();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        selection.Attached();
        attached = true;
        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        selection.Detached();
        attached = false;
        ReleaseRendered();
        base.OnDetachedFromVisualTree(e);
    }

    private void Render()
    {
        if (!attached)
        {
            ReleaseRendered();
            return;
        }

        var text = Text ?? string.Empty;
        var imageDirectory = ImageDirectory;
        if (rendered is { } done &&
            done.WrapCode == wrapCode &&
            string.Equals(done.Text, text, StringComparison.Ordinal) &&
            string.Equals(done.ImageDirectory, imageDirectory, StringComparison.Ordinal))
        {
            return;
        }

        selection.Clear();
        rendered = (text, wrapCode, imageDirectory);
        Body.Truncate(0);
        if (text.Length == 0)
        {
            textPool.Clear();
            codePool.Clear();
            return;
        }

        try
        {
            var parsed = MarkdownBlockParser.Parse(SplitLines(text), final: true);
            for (var i = 0; i < parsed.Count; i++)
            {
                var block = parsed[i];
                var entry = new MarkdownBlockEntry { Block = block, IsStable = true };
                if (MarkdownRenderer.CanStartVirtual(block))
                {
                    Body.AddVirtual(entry);
                }
                else
                {
                    var control = BuildControl(entry);
                    entry.Margin = control.Margin;
                    Body.Add(entry, control);
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The text is agent-written: a parse failure shows it as plain text instead of an empty card.
            AppLogs.Markdown.ZLogWarning($"could not render markdown: {exception.Message}");
            Body.Truncate(0);
            var entry = new MarkdownBlockEntry { Block = new MdBlock(MdBlockKind.Rule, 1, 1), IsStable = true };
            Body.Add(entry, new SelectableBlock { Text = text, TextWrapping = TextWrapping.Wrap }, canVirtualize: false);
        }
    }

    private Control BuildControl(MarkdownBlockEntry entry)
    {
        var block = entry.Block;
        if (block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading && textPool.TryPop(out var reusedText))
        {
            if (MarkdownRenderer.TryPopulateTextBlock(reusedText, block))
            {
                return reusedText;
            }

            textPool.Push(reusedText);
        }

        if (MarkdownRenderer.IsPlainCode(block) && codePool.TryPop(out var reusedCode))
        {
            reusedCode.Update(block.Text, MarkdownRenderer.CodeInfo(block));
            if (wrapCode)
            {
                reusedCode.WrapCode();
            }

            return reusedCode;
        }

        return MarkdownRenderer.Render(block, wrapCode);
    }

    /// <summary>Drops the rendered controls and both reuse pools: a detached or emptied preview must not hold a style tree nobody sees.</summary>
    private void ReleaseRendered()
    {
        Body.Truncate(0);
        textPool.Clear();
        codePool.Clear();
        rendered = null;
    }

    private void ReclaimControl(MarkdownBlockEntry entry, Control control)
    {
        if (control is MarkdownTextBlock tb && textPool.Count < MaxPoolPerKind)
        {
            tb.ResetForReuse();
            textPool.Push(tb);
        }
        else if (control is MarkdownCodeBlock cb && codePool.Count < MaxPoolPerKind)
        {
            cb.Update(string.Empty, string.Empty);
            codePool.Push(cb);
        }
    }

    private static string[] SplitLines(string text)
    {
        if (!text.Contains('\r'))
        {
            return text.Split('\n');
        }

        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\n' or '\r')
            {
                lines.Add(text[start..i]);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                start = i + 1;
            }
        }

        lines.Add(text[start..]);
        return [.. lines];
    }
}
