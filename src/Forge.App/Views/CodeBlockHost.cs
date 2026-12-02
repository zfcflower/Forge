using Avalonia;
using Avalonia.Controls;
using Forge.App.Changes.Markdown;

namespace Forge.App.Views;

/// <summary>
/// Shows a piece of code as a chat code block (<see cref="MarkdownCodeBlock"/>: language label, copy button, the TextMate
/// colours the editor uses) from bindable properties, so a template can place one. The block is built when the code first
/// arrives and updated in place afterwards.
/// </summary>
internal sealed class CodeBlockHost : Decorator
{
    public static readonly StyledProperty<string?> CodeProperty = AvaloniaProperty.Register<CodeBlockHost, string?>(nameof(Code));

    public static readonly StyledProperty<string> LanguageProperty =
        AvaloniaProperty.Register<CodeBlockHost, string>(nameof(Language), string.Empty);

    public string? Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != CodeProperty && change.Property != LanguageProperty)
        {
            return;
        }

        var code = Code ?? string.Empty;
        if (Child is MarkdownCodeBlock block)
        {
            block.Update(code, Language);
        }
        else if (code.Length > 0)
        {
            Child = new MarkdownCodeBlock(code, Language);
        }
    }
}
