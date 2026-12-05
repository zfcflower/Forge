using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The remove-workspace dialog: it turns the two buttons into the answer (<see cref="WorkspaceRemovalChoice"/>, or null for
/// cancel/Esc/close) and keeps no state of its own. Nothing is removed here - the shell runs the removal afterwards.
/// </summary>
internal partial class WorkspaceRemovalDialog : Window
{
    public WorkspaceRemovalDialog()
    {
        InitializeComponent();
    }

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (DataContext is WorkspaceRemovalDialogViewModel model)
        {
            Close(model.ToChoice());
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);
}
