using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Forge.App.Changes.Markdown;

namespace Forge.App.Views;

/// <summary>
/// One block of the drawer's body: the step's arguments, or the output a call produced. When the language is known the text
/// is drawn as code — the same view a fenced block in a reply uses, so it is highlighted, scrolls sideways and is selectable
/// as part of the panel's card — and when it is not, as plain monospaced text that wraps.
/// <para>The language is decided where the text is (a <c>run_code</c> script is C#, a <c>read</c> result is the file it read,
/// arguments are JSON); a name this build cannot tokenize simply leaves the text uncoloured, never half-highlighted.</para>
/// </summary>
internal sealed class DrawerCodeView : ContentControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<DrawerCodeView, string>(nameof(Text), string.Empty);

    public static readonly StyledProperty<string> LanguageProperty =
        AvaloniaProperty.Register<DrawerCodeView, string>(nameof(Language), string.Empty);

    private readonly SelectableBlock plain;
    private readonly MarkdownCodeTextView code;

    static DrawerCodeView() => AffectsMeasure<DrawerCodeView>(TextProperty, LanguageProperty);

    public DrawerCodeView()
    {
        plain = new SelectableBlock
        {
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            FontSize = 11.5,
        };
        plain.Bind(TextBlock.FontFamilyProperty, plain.GetResourceObservable("FontMono"));
        plain.Bind(TextBlock.ForegroundProperty, plain.GetResourceObservable("TextSecondaryBrush"));

        code = new MarkdownCodeTextView();
        Content = plain;
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// The grammar's name (`cs`, `json`, `md`) or empty for prose. The highlighter maps it by extension, which is why an
    /// extension is enough: the drawer knows a path's suffix, not a grammar id.
    /// </summary>
    public string Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            // A binding may carry null before its source resolves; both views take the empty string as "nothing to show".
            plain.Text = Text ?? string.Empty;
            code.Text = Text ?? string.Empty;
        }
        else if (change.Property == LanguageProperty)
        {
            // The reader's step changed (a recycled drawer, another segment): swap the view rather than keep two trees.
            var asCode = !string.IsNullOrEmpty(Language);
            Content = asCode ? code : plain;
            if (asCode)
            {
                code.SetLanguage(Language);
            }
        }
    }
}
