using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The TODO panel's view. The row template is shared by loose items and by steps, and everything the panel does is a command
/// on its view model.
/// </summary>
public partial class TodoToolView : UserControl
{
    public TodoToolView()
    {
        InitializeComponent();
    }

    private void OnNewTaskKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        if (DataContext is TodoListViewModel viewModel && viewModel.AddCommand.CanExecute(null))
        {
            viewModel.AddCommand.Execute(null);
        }
    }

    /// <summary>
    /// The add button's command is the same one Enter runs; the click itself only hands the caret back to the field, so adding
    /// several items in a row never needs a click back into the box between them.
    /// </summary>
    private void OnAddClick(object? sender, RoutedEventArgs e) => NewTaskBox.Focus();
}
