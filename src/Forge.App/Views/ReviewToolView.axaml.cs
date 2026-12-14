using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The review panel's body: the file-grouped list is drawn by the view's own templates, and every action is a command on a row,
/// a file head or the bottom strip - the body holds no state of its own. Two gestures are wired here: the row's ellipsis menu,
/// whose items depend on the row's state and the current language and are therefore built when it is pressed
/// (<see cref="ReviewRowMenu"/>), and a click on a row body, which opens the code the comment is about (a click on the row's
/// tick or its ellipsis is that control's, not the row's).
/// </summary>
public partial class ReviewToolView : UserControl
{
    public ReviewToolView()
    {
        InitializeComponent();
    }

    private void OnRowMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ReviewEntryViewModel row } button)
        {
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var item in ReviewRowMenu.Build(row))
        {
            flyout.Items.Add(item);
        }

        flyout.ShowAt(button);
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ReviewEntryViewModel row } rowControl || !row.CanOpen)
        {
            return;
        }

        if (!e.GetCurrentPoint(rowControl).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // The tick and the ellipsis are buttons of their own: a press on either belongs to that control, never to the row.
        for (var source = e.Source as Visual; source is not null && !ReferenceEquals(source, rowControl); source = source.GetVisualParent())
        {
            if (source is Button)
            {
                return;
            }
        }

        row.OpenCommand.Execute(null);
    }
}
