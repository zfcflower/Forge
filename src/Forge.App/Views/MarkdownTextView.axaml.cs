using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Forge.App.Changes.Markdown;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Views;

/// <summary>
/// A fixed stretch of Markdown, rendered with the transcript's own parser, blocks and style dictionary, so a card built here
/// looks like a reply card and behaves the same on a language or theme switch. Unlike <see cref="ChatMarkdownView"/> there is
/// no streaming model behind it: the text arrives whole, so it is parsed once per value, and a value that did not change
/// re-renders nothing — a recycled list container that shows another turn therefore pays one render.
/// </summary>
public partial class MarkdownTextView : UserControl
{
    private (string Text, bool WrapCode)? rendered;
    private bool wrapCode;

    public MarkdownTextView() => InitializeComponent();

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

    private void Render()
    {
        var text = Text ?? string.Empty;
        if (rendered is { } done &&
            done.WrapCode == wrapCode &&
            string.Equals(done.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        rendered = (text, wrapCode);
        Body.Children.Clear();
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            var body = MarkdownRenderer.RenderBlocks(MarkdownBlockParser.Parse(SplitLines(text)));
            if (wrapCode)
            {
                foreach (var block in body.GetLogicalDescendants().OfType<MarkdownCodeBlock>())
                {
                    block.WrapCode();
                }
            }

            Body.Children.Add(body);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The text is agent-written: a parse failure shows it as plain text instead of an empty card.
            AppLogs.Markdown.ZLogWarning($"could not render markdown: {exception.Message}");
            Body.Children.Add(new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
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
