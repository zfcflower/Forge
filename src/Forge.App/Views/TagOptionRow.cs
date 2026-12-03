using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Forge.App.Views;

/// <summary>
/// One option row of a <see cref="TagField"/>'s picker, built in code so the list can recycle it: a row that scrolled out of view
/// comes back and <see cref="Show"/> re-points it at the new item instead of a second control tree.
/// <para>The row carries no bindings — the few values are set directly and follow the item's notifications. That is what makes
/// recycling honest (a binding would have to rebind across items, which is the thing recycling must not do) and it stays Native
/// AOT safe, where a reflection binding would not.</para>
/// </summary>
internal sealed class TagOptionRow : MenuRow
{
    private readonly TextBlock label;
    private readonly Border orderTag;
    private readonly TextBlock order;
    private ITagItem? item;

    internal TagOptionRow()
    {
        // 1 px under every option: the card's own fill reads through as a gap between two rows, so two hover rectangles never
        // share an edge when the list is long.
        Margin = new Thickness(0, 0, 0, 1);
        label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.Classes.Add("menu-label");
        order = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        orderTag = new Border
        {
            Child = order,
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        orderTag.Classes.Add("font-order");
        Grid.SetColumn(orderTag, 1);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(label);
        row.Children.Add(orderTag);
        Child = row;
        AutomationProperties.SetAutomationId(this, "tag-field-option");
    }

    /// <summary>Points the row at <paramref name="value"/>: once when it is built and again on every recycle.</summary>
    internal void Show(ITagItem value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (!ReferenceEquals(item, value))
        {
            if (item is INotifyPropertyChanged previous)
            {
                previous.PropertyChanged -= OnItemChanged;
            }

            item = value;
            DataContext = value;
            AutomationProperties.SetName(this, value.Name);
            label.Text = value.Name;

            if (value is INotifyPropertyChanged next)
            {
                next.PropertyChanged += OnItemChanged;
            }
        }

        Refresh();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    /// <summary>The chosen state and its place in the chain, the two things an item changes after the row is built.</summary>
    private void Refresh()
    {
        if (item is not { } value)
        {
            return;
        }

        orderTag.IsVisible = value.IsSelected;
        order.Text = value.Order.ToString(CultureInfo.InvariantCulture);
        Classes.Set("selected", value.IsSelected);
    }
}
