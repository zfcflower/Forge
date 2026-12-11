using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using Forge.App.Editing;
using Forge.App.Localization;

namespace Forge.App.Views;

/// <summary>
/// Every overload of the call under the caret, one row each, with the one the arguments match on the selected background and
/// its documentation open. The list belongs to the reader: clicking a row or moving with ↑/↓ changes the highlight only, and
/// nothing here writes to the document.
/// <para>Built once and refilled in place, so a call being typed re-renders rows instead of rebuilding a popup; the 2 px
/// accent strip is present on every row (transparent when idle) so highlighting never shifts a signature sideways.</para>
/// </summary>
internal sealed class EditorSignatureList : Border
{
    private readonly TextEditor editor;
    private readonly StackPanel rows = new();
    private readonly TextBlock count;
    private readonly List<(Border Row, TextBlock Documentation)> rowViews = [];
    private int activeIndex;

    public EditorSignatureList(TextEditor editor)
    {
        ArgumentNullException.ThrowIfNull(editor);
        this.editor = editor;

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
        var label = new TextBlock
        {
            Text = Loc.Instance[InspectorStrings.Keys.InspectorEditorSignatureOverloads],
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Muted(),
        };
        count = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = editor.FontFamily,
            Foreground = Brush("TextSecondaryBrush"),
        };
        var hint = new TextBlock
        {
            Text = Loc.Instance[InspectorStrings.Keys.InspectorEditorSignatureHint],
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Muted(),
        };
        Grid.SetColumn(label, 0);
        Grid.SetColumn(count, 1);
        Grid.SetColumn(hint, 3);
        header.Children.Add(label);
        header.Children.Add(count);
        header.Children.Add(hint);

        var sections = new StackPanel();
        sections.Children.Add(new Border { Padding = new Thickness(10, 2, 10, 4), Child = header });
        sections.Children.Add(new ScrollViewer
        {
            Content = rows,
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });

        Child = sections;
        Padding = new Thickness(0, 4, 0, 4);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        ApplyBrushes();
    }

    /// <summary>How many overloads the current answer holds.</summary>
    public int Count => rowViews.Count;

    /// <summary>Which overload is highlighted; -1 while the list is empty.</summary>
    public int ActiveIndex => rowViews.Count == 0 ? -1 : activeIndex;

    /// <summary>Replaces the list with one answer's overloads and selects the matched one; returns whether there are any.</summary>
    public bool Show(EditorSignatureHelp help)
    {
        ArgumentNullException.ThrowIfNull(help);
        ApplyBrushes();
        rows.Children.Clear();
        rowViews.Clear();

        for (var i = 0; i < help.Signatures.Count; i++)
        {
            AddRow(i, help.Signatures[i]);
        }

        if (rowViews.Count == 0)
        {
            return false;
        }

        SetActive(help.ActiveIndex);
        return true;
    }

    /// <summary>Moves the highlight by <paramref name="delta"/>, clamped to the list.</summary>
    public void Move(int delta) => SetActive(activeIndex + delta);

    private void AddRow(int index, EditorSignature signature)
    {
        var label = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = editor.FontFamily,
            FontSize = editor.FontSize,
        };
        label.Inlines ??= [];
        label.Inlines.Add(new Run(signature.Label[..signature.ActiveStart]));
        label.Inlines.Add(new Run(signature.Label[signature.ActiveStart..signature.ActiveEnd])
        {
            FontWeight = FontWeight.Bold,
            TextDecorations = TextDecorations.Underline,
        });
        label.Inlines.Add(new Run(signature.Label[signature.ActiveEnd..]));

        var documentation = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = Muted(),
            IsVisible = false,
        };
        if (EditorLspMarkup.ToPlain(signature.Documentation, 400, 6) is { Length: > 0 } text)
        {
            documentation.Text = text;
        }

        var content = new StackPanel();
        content.Children.Add(label);
        content.Children.Add(documentation);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*") };
        var ordinal = new TextBlock
        {
            Text = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            FontFamily = editor.FontFamily,
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = Muted(),
        };
        Grid.SetColumn(ordinal, 0);
        Grid.SetColumn(content, 1);
        grid.Children.Add(ordinal);
        grid.Children.Add(content);

        var row = new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = Brushes.Transparent,
            Padding = new Thickness(8, 4, 10, 4),
            Child = grid,
        };
        var captured = index;
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            SetActive(captured);
        };
        rows.Children.Add(row);
        rowViews.Add((row, documentation));
    }

    private void SetActive(int index)
    {
        if (rowViews.Count == 0)
        {
            return;
        }

        activeIndex = Math.Clamp(index, 0, rowViews.Count - 1);
        count.Text = (activeIndex + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) +
            " / " + rowViews.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

        for (var i = 0; i < rowViews.Count; i++)
        {
            var (row, documentation) = rowViews[i];
            var active = i == activeIndex;
            row.Background = active ? Brush("SurfaceSelectedBrush") : null;
            row.BorderBrush = active ? Brush("BrandActionBrush") ?? Brushes.DodgerBlue : Brushes.Transparent;
            documentation.IsVisible = active && documentation.Text is { Length: > 0 };
        }
    }

    private void ApplyBrushes()
    {
        Background = Brush("CardBackgroundBrush");
        BorderBrush = Brush("BorderStrongBrush") ?? Brushes.DimGray;
    }

    private IBrush? Muted() => Brush("TextMutedBrush");

    private IBrush? Brush(string key) => EditorOptionsApplier.Brush(editor, editor.ActualThemeVariant, key);
}
