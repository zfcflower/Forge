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
/// are reused in place instead of tearing down and rebuilding the visual tree.
/// </summary>
public partial class MarkdownTextView : UserControl
{
    private const int MaxPoolPerKind = 8;

    private readonly StackPanel bodyStack = new() { Spacing = 8 };
    private readonly Stack<MarkdownTextBlock> textPool = new();
    private readonly Stack<MarkdownCodeBlock> codePool = new();
    private (string Text, bool WrapCode)? rendered;
    private bool wrapCode;
    private bool attached;

    public MarkdownTextView()
    {
        InitializeComponent();
        Body.Children.Add(bodyStack);
    }

    /// <summary>The Markdown to show; empty or null leaves the view blank.</summary>
    [GeneratedStyledProperty]
    public partial string? Text { get; set; }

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
        if (change.Property == TextProperty)
        {
            Render();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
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
        if (rendered is { } done &&
            done.WrapCode == wrapCode &&
            string.Equals(done.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        rendered = (text, wrapCode);
        RecycleBody();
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
                bodyStack.Children.Add(RentOrRender(parsed[i], wrapCode));
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The text is agent-written: a parse failure shows it as plain text instead of an empty card.
            AppLogs.Markdown.ZLogWarning($"could not render markdown: {exception.Message}");
            bodyStack.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        }
    }

    private Control RentOrRender(MdBlock block, bool wrap)
    {
        if (block.Kind is MdBlockKind.Paragraph or MdBlockKind.Heading && textPool.TryPop(out var reusedText))
        {
            if (MarkdownRenderer.TryPopulateTextBlock(reusedText, block))
            {
                return reusedText;
            }

            textPool.Push(reusedText);
        }

        if ((block.Kind == MdBlockKind.Html || (block.Kind == MdBlockKind.Code
                && !(block.FenceClosed && MarkdownRenderer.CodeInfo(block).AsSpan().Trim().Equals("math", StringComparison.OrdinalIgnoreCase))
                && !MarkdownRenderer.IsMermaid(MarkdownRenderer.CodeInfo(block))
                && !(block.FenceClosed && MarkdownRenderer.IsSvg(MarkdownRenderer.CodeInfo(block)))))
            && codePool.TryPop(out var reusedCode))
        {
            reusedCode.Update(block.Text, MarkdownRenderer.CodeInfo(block));
            if (wrap)
            {
                reusedCode.WrapCode();
            }

            return reusedCode;
        }

        return MarkdownRenderer.Render(block, wrap);
    }

    /// <summary>Drops the rendered controls and both reuse pools: a detached or emptied preview must not hold a style tree nobody sees.</summary>
    private void ReleaseRendered()
    {
        bodyStack.Children.Clear();
        textPool.Clear();
        codePool.Clear();
        rendered = null;
    }

    private void RecycleBody()
    {
        for (var i = 0; i < bodyStack.Children.Count; i++)
        {
            var child = bodyStack.Children[i];
            if (child is MarkdownTextBlock tb && textPool.Count < MaxPoolPerKind)
            {
                tb.ResetForReuse();
                textPool.Push(tb);
            }
            else if (child is MarkdownCodeBlock cb && codePool.Count < MaxPoolPerKind)
            {
                codePool.Push(cb);
            }
        }

        bodyStack.Children.Clear();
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
