using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The review panel's body: the three sections (drafts, unresolved, closed) are drawn by the view's own templates, and every
/// gesture is a command on a row or on its section's head - the body holds no selection of its own. The one thing it does here
/// is open a row's menu, because the items depend on the row's state and the current language and are therefore built when the
/// ellipsis is pressed (<see cref="ReviewRowMenu"/>).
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
}
