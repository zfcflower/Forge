using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.ViewModels.Preview;

namespace Forge.App.Views.Preview;

/// <summary>
/// The notebook preview: virtualized cells with code sources, outputs and lazily decoded PNGs. A cell is also the unit a region
/// comment points at - a notebook has no lines to comment on that a person can see - so each cell carries the one button that
/// opens the comment composer for it.
/// </summary>
public partial class NotebookPreviewView : UserControl
{
    public NotebookPreviewView()
    {
        InitializeComponent();
    }

    private void OnCommentCell(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not NotebookFilePreviewViewModel model
            || (sender as Control)?.DataContext is not NotebookCellViewModel cell)
        {
            return;
        }

        model.RegionReview.SelectNotebookCell(cell.Index);
        RegionComposer.DataContext = model.RegionReview;
    }
}
