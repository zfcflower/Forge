using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using Forge.App.Editing;
using Forge.App.Localization;

namespace Forge.App.Views;

/// <summary>
/// The hover card: what the language server said about the symbol under the pointer, with the diagnostics on that offset
/// above it and the two things a reader wants next — go to definition and find references — along the bottom.
/// <para>The Markdown body is the transcript's own renderer (<see cref="MarkdownTextView"/>): one parser, one code block, one
/// style dictionary, so a hover that shows a signature shows it exactly as a reply card would. The card is built once and
/// its content replaced in place, so moving from symbol to symbol costs no new visual tree; brushes are re-read on every
/// <see cref="Show"/> because a theme switch can happen between two hovers.</para>
/// </summary>
internal sealed class EditorHoverCard : Border
{
    private const double CardMaxWidth = 560;
    private const double BodyMaxHeight = 260;

    private readonly TextEditor editor;
    private readonly StackPanel diagnostics = new() { Spacing = 2 };
    private readonly MarkdownTextView markdown = new();
    private readonly SelectableTextBlock plain = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock pinLabel = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button pin;
    private bool pinned;

    public EditorHoverCard(TextEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        this.editor = editor;

        // Bottom margin, not padding: a fenced block scrolls sideways inside its own surface, and its scrollbar is drawn in
        // that surface's bottom edge — flush against the footer it is clipped to a few pixels of thumb.
        var body = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 12) };
        body.Children.Add(diagnostics);
        body.Children.Add(markdown);
        body.Children.Add(plain);

        // The app's own button styles: the card is an overlay inside the editor view, so the shared ghost/tinted themes
        // reach it and the footer needs no hand-written height, padding or ink of its own.
        var definition = Action(Loc.Instance[InspectorStrings.Keys.InspectorEditorLspHoverDefinition]);
        definition.Click += (_, _) => DefinitionRequested?.Invoke(this, EventArgs.Empty);
        var references = Action(Loc.Instance[InspectorStrings.Keys.InspectorEditorLspHoverReferences]);
        references.Click += (_, _) => ReferencesRequested?.Invoke(this, EventArgs.Empty);
        pin = Action(pinLabel);
        pin.Click += (_, _) => SetPinned(!pinned, raise: true);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
        Grid.SetColumn(definition, 0);
        Grid.SetColumn(references, 1);
        Grid.SetColumn(pin, 3);
        footer.Children.Add(definition);
        footer.Children.Add(references);
        footer.Children.Add(pin);

        var sections = new StackPanel { Spacing = 8 };
        sections.Children.Add(new ScrollViewer
        {
            Content = body,
            MaxHeight = BodyMaxHeight,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        sections.Children.Add(footer);

        Child = sections;
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        MaxWidth = CardMaxWidth;
        MinWidth = 220;
        ApplyBrushes();
        SetPinned(false);
    }

    /// <summary>The reader asked to jump to the definition of the symbol this card answers about.</summary>
    public event EventHandler? DefinitionRequested;

    /// <summary>The reader asked for that symbol's references.</summary>
    public event EventHandler? ReferencesRequested;

    /// <summary>Raised when the reader pins or unpins the card.</summary>
    public event EventHandler? PinToggled;

    public bool Pinned => pinned;

    /// <summary>Replaces the card's content; where the card sits is the popup's business.</summary>
    public void Show(EditorLspHoverContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        ApplyBrushes();

        diagnostics.Children.Clear();
        foreach (var line in content.Diagnostics)
        {
            diagnostics.Children.Add(new TextBlock
            {
                Text = line,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = Brush("StatusErrorBrush") ?? Brushes.OrangeRed,
            });
        }

        diagnostics.IsVisible = content.Diagnostics.Count > 0;
        markdown.IsVisible = content.IsMarkdown;
        markdown.Text = content.IsMarkdown ? content.Markup : null;
        plain.IsVisible = !content.IsMarkdown;
        plain.Text = content.IsMarkdown ? null : content.Markup;
        SetPinned(pinned);
    }

    /// <summary>Sets the pinned state; <paramref name="raise"/> is true only when the reader toggled it.</summary>
    public void SetPinned(bool value, bool raise = false)
    {
        pinned = value;
        pinLabel.Text = value
            ? Loc.Instance[InspectorStrings.Keys.InspectorEditorLspHoverPinned]
            : Loc.Instance[InspectorStrings.Keys.InspectorEditorLspHoverPin];
        // The pinned state swaps the outlined tier for the tinted one, exactly as an active toggle reads elsewhere.
        pin.Classes.Set("outline", !value);
        pin.Classes.Set("tinted", value);
        if (raise)
        {
            PinToggled?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>One footer action, wearing the app's small outlined button — a card action is a bordered button.</summary>
    private Button Action(object content)
    {
        var button = new Button
        {
            Content = content,
            Classes = { "outline" },
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        return button;
    }

    private void ApplyBrushes()
    {
        Background = Brush("CardBackgroundBrush") ?? Brushes.Black;
        BorderBrush = Brush("BorderStrongBrush") ?? Brushes.DimGray;
    }

    private IBrush? Brush(string key) => EditorOptionsApplier.Brush(editor, editor.ActualThemeVariant, key);
}
