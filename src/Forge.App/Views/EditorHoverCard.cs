using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using Forge.App.Editing;
using Forge.App.Localization;

namespace Forge.App.Views;

/// <summary>
/// The hover card: what the language server said about the symbol under the pointer, with the diagnostics on that offset
/// above it and the two things a reader wants next — go to definition and find references — along the bottom.
/// <para>The body is <see cref="EditorHoverBody"/>: diagnostics and Markdown drawn by one control from cached text layouts,
/// so a hover costs a parse and one shaping pass rather than building and measuring a control tree. The card is built once
/// and its content replaced in place, so moving from symbol to symbol costs no new visual tree; brushes are re-read on every
/// <see cref="Show"/> because a theme switch can happen between two hovers.</para>
/// </summary>
internal sealed class EditorHoverCard : Border
{
    private const double CardMaxWidth = 560;

    private readonly TextEditor editor;
    private readonly EditorHoverBody body;
    private readonly Button definition;
    private readonly Button references;
    private readonly StackPanel footer;
    private readonly StackPanel sections;

    public EditorHoverCard(TextEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        this.editor = editor;
        body = new EditorHoverBody(editor);

        // The app's own button styles: the card is an overlay inside the editor view, so the shared ghost/tinted themes
        // reach it and the footer needs no hand-written height, padding or ink of its own.
        definition = Action(Loc.Instance[InspectorStrings.Keys.InspectorEditorLspHoverDefinition]);
        definition.Click += (_, _) => DefinitionRequested?.Invoke(this, EventArgs.Empty);
        references = Action(Loc.Instance[InspectorStrings.Keys.InspectorEditorLspHoverReferences]);
        references.Click += (_, _) => ReferencesRequested?.Invoke(this, EventArgs.Empty);

        // The actions sit at the card's trailing edge: the body above them is prose, so a left-aligned pair read as the
        // card's first lines instead of its controls.
        footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 6,
        };
        footer.Children.Add(definition);
        footer.Children.Add(references);

        sections = new StackPanel { Spacing = 8 };
        sections.Children.Add(body);
        sections.Children.Add(footer);

        Child = sections;
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        MaxWidth = CardMaxWidth;
        MinWidth = 220;
        Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(100) },
        };
        ApplyBrushes();
    }

    /// <summary>The rendered body, read by the headless tests for code blocks, copy hit areas and plaintext.</summary>
    internal EditorHoverBody Body => body;

    /// <summary>The reader asked to jump to the definition of the symbol this card answers about.</summary>
    public event EventHandler? DefinitionRequested;

    /// <summary>The reader asked for that symbol's references.</summary>
    public event EventHandler? ReferencesRequested;

    /// <summary>Replaces the card's content; where the card sits is the host layer's business.</summary>
    public void Show(EditorLspHoverContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        ApplyBrushes();
        definition.IsVisible = content.ShowDefinition;
        references.IsVisible = content.ShowReferences;
        footer.IsVisible = content.ShowDefinition || content.ShowReferences;
        body.SetContent(content);
        // A fresh content needs the body measured again: invalidating the card alone leaves a valid StackPanel skippable.
        sections.InvalidateMeasure();
        InvalidateMeasure();
    }

    /// <summary>One footer action, wearing the app's small outlined button — a card action is a bordered button.</summary>
    private static Button Action(object content) =>
        new()
        {
            Content = content,
            Classes = { "outline" },
            VerticalAlignment = VerticalAlignment.Center,
        };

    private void ApplyBrushes()
    {
        Background = Brush("CardBackgroundBrush") ?? Brushes.Black;
        BorderBrush = Brush("BorderStrongBrush") ?? Brushes.DimGray;
    }

    private IBrush? Brush(string key) => EditorOptionsApplier.Brush(editor, editor.ActualThemeVariant, key);
}
