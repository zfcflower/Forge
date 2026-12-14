using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Forge.App.ViewModels;
using Forge.App.Views;

namespace Forge.App.Changes.Markdown;

/// <summary>
/// One rendered fenced code block: a language label, a copy button and the horizontally scrolling code text. The chat
/// transcript, the diff preview and the plan panel all render through <see cref="MarkdownRenderer"/>, so they get the
/// header together. The Chrome (header and text view) lives in <see cref="MarkdownCodeHeader"/> and
/// <see cref="MarkdownCodeTextView"/>, shared with the Mermaid block, which shows the same source view as its fallback.
/// </summary>
internal sealed class MarkdownCodeBlock : Border, ICopyableText
{
    private readonly MarkdownCodeHeader header;
    private readonly MarkdownCodeTextView body;
    private string code;

    /// <summary>
    /// Styled as the <c>Border.md-code</c> it replaces: Avalonia matches a type selector against the style key, so without this
    /// the shared code-block surface (background, padding, corner radius) would not apply to the subclass.
    /// </summary>
    protected override Type StyleKeyOverride => typeof(Border);

    public MarkdownCodeBlock(string code, string info)
    {
        Classes.Add("md-code");
        this.code = code;

        header = new MarkdownCodeHeader(this);
        header.SetLabel(info);
        body = new MarkdownCodeTextView(code);
        body.SetLanguage(info);

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(header);
        stack.Children.Add(body);

        // The copy badge is the block's last row: the negative margin cancels the block's 10,8 padding plus its 1px border,
        // so the badge's right and bottom outline lands on the block's own. It joins the tree on attach - and only where the
        // block is not inside a card, whose right-click already copies it (see OnAttachedToVisualTree).
        Grid.SetRow(header.Copy, 1);
        var copy = header.Copy;
        copy.Margin = new Thickness(0, 4, -11, -9);
        copy.Bind(BackgroundProperty, copy.GetResourceObservable("SurfaceSubtleBrush"));

        root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto") };
        root.Children.Add(stack);
        Child = root;

        ApplyName(info);
    }

    private readonly Grid root;

    /// <summary>
    /// A code block in a reply needs no badge of its own: the card around it copies the selection, or the whole reply when
    /// there is none, from one right-click. Everywhere else (a hover card, a file preview, the plan panel) the badge is still
    /// the only way to the block's text, so it joins the tree there.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!SelectableCard.Within(this) && !root.Children.Contains(header.Copy))
        {
            root.Children.Add(header.Copy);
        }
    }

    /// <summary>The block's current text, read by the header's copy button when it is pressed.</summary>
    public string CopyText => code;

    /// <summary>Lays the code out wrapped to the block's width instead of a sideways scrolling strip.</summary>
    internal void WrapCode() => body.WrapCode();

    /// <summary>Replaces the code and language label in place - a streaming block grows without being rebuilt.</summary>
    public void Update(string code, string info)
    {
        this.code = code;
        body.Text = code;
        body.SetLanguage(info);
        header.SetLabel(info);
        ApplyName(info);
    }

    /// <summary>The block's accessible name is its fence info string; without one the label and the text speak for themselves.</summary>
    private void ApplyName(string info) => AutomationProperties.SetName(this, info.Length > 0 ? info : null);
}
