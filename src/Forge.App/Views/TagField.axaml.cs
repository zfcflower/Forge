using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Forge.App.Views;

/// <summary>
/// Body of a settings field that holds a set of chosen values: a tag per value plus the picker that adds or drops one.
/// <para>Editing is click work only — picking a row hands the name to <see cref="ITagField.Pick"/>, ✕ hands the tag back to
/// <see cref="ITagField.Remove"/>, and neither is a key the control binds. The handlers are code-behind forwards on purpose: no
/// reflection binding, so the view stays Native AOT safe.</para>
/// </summary>
public partial class TagField : UserControl
{
    public TagField()
    {
        InitializeComponent();

        // Typed rather than an ElementName binding: the popup wants a Control, and the field is right here.
        Picker.PlacementTarget = Field;

        // Built here rather than in XAML because the template must be a recycling one: the picker's list is a catalogue that
        // scrolls, and a row the generator can hand back is the difference between a bounded list and one that keeps every row
        // it has ever shown.
        OptionsList.ItemTemplate = new TagOptionTemplate(OnPick);
    }

    /// <summary>The state this field edits; the parent view sets it as the data context.</summary>
    private ITagField? Source => DataContext as ITagField;

    private void OnFieldPressed(object? sender, PointerPressedEventArgs e) => Open();

    /// <summary>Enter, Space and Down open the picker from the field itself, so the tags stay reachable by keyboard.</summary>
    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space or Key.Down))
        {
            return;
        }

        Open();
        e.Handled = true;
    }

    private void Open()
    {
        if (Source is not null && !Picker.IsOpen)
        {
            Picker.IsOpen = true;
        }
    }

    private void OnPickerOpened(object? sender, EventArgs e)
    {
        // The frame's focused state and the bottom edge stand aside while the picker is the thing being used.
        Field.Classes.Add("open");
        Edge.IsVisible = false;

        // The popup's child is only laid out once it is on screen, so the caret is placed after this pass.
        Dispatcher.UIThread.Post(() => Search.Focus());
    }

    private void OnPickerClosed(object? sender, EventArgs e)
    {
        Field.Classes.Remove("open");
        Edge.IsVisible = true;

        // The search is a filter for one visit, never part of the value: the next open starts from the whole list.
        Search.Text = string.Empty;
        Field.Focus();
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Picker.IsOpen = false;
                e.Handled = true;
                break;

            // Enter takes the first match, so "type, Enter" is one gesture; the picker stays open for the next value.
            case Key.Enter when Source is { Options.Count: > 0 } field:
                field.Pick(field.Options[0].Name);
                Search.Text = string.Empty;
                e.Handled = true;
                break;
        }
    }

    private void OnPick(object? sender, RoutedEventArgs e)
    {
        if (Source is { } field && sender is Control { DataContext: ITagItem item })
        {
            // One rule for every tag field: a row that is already a tag is the way to take it back, so the same gesture adds and
            // removes. What "add" then means (append, cap, order) stays the field's own business.
            if (item.IsSelected)
            {
                field.Remove(item);
            }
            else
            {
                field.Pick(item.Name);
            }
        }
    }

    private void OnRemoveTag(object? sender, RoutedEventArgs e)
    {
        if (Source is { } field && sender is Control { DataContext: ITagItem item })
        {
            field.Remove(item);
        }
    }
}
