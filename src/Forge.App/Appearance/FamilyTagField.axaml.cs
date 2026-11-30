using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Forge.App.Appearance;

/// <summary>
/// Body of the appearance section's font field: a tag per chosen family plus the picker that adds one.
/// <para>Editing is click work only - picking a row appends the family, ✕ drops it, and neither is a key the control binds.
/// The handlers are code-behind forwards on purpose: no reflection binding, so the view stays Native AOT safe.</para>
/// </summary>
public partial class FamilyTagField : UserControl
{
    public FamilyTagField()
    {
        InitializeComponent();

        // Typed rather than an ElementName binding: the popup wants a Control, and the field is right here.
        Picker.PlacementTarget = Field;
    }

    /// <summary>The group this field edits; the parent view sets it as the data context.</summary>
    private FontGroupViewModel? Group => DataContext as FontGroupViewModel;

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
        if (Group is not null && !Picker.IsOpen)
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

            // Enter takes the first match, so "type, Enter" is one gesture; the picker stays open for the next family.
            case Key.Enter when Group is { Options.Count: > 0 } group:
                group.Add(group.Options[0].Name);
                Search.Text = string.Empty;
                e.Handled = true;
                break;
        }
    }

    private void OnPickFamily(object? sender, RoutedEventArgs e)
    {
        if (Group is { } group && sender is Control { DataContext: FontFamilyItem item })
        {
            group.Add(item.Name);
        }
    }

    private void OnRemoveTag(object? sender, RoutedEventArgs e)
    {
        if (Group is { } group && sender is Control { DataContext: FontFamilyItem item })
        {
            group.Remove(item);
        }
    }
}
