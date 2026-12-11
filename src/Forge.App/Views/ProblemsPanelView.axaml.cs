using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The workspace-wide diagnostic list. Opening a row opens its file at the diagnostic; the checkbox at the row's head is the
/// hand-off pick, and the footer hands that pick to a Worker session. There is no other selection: the list used to make a
/// click both open and pick, and to extend the pick with Shift/Ctrl — one gesture answering two questions.
/// </summary>
public partial class ProblemsPanelView : UserControl
{
    public ProblemsPanelView()
    {
        InitializeComponent();
        // A narrow panel cannot show all five bands side by side: the wheel walks the band horizontally, so the last ones
        // stay reachable without a scrollbar eating the 28 px line.
        BandScroll.PointerWheelChanged += OnBandWheel;
    }

    /// <summary>Raised by the close box on the counts row; the host that raised the panel decides what closing means.</summary>
    public event EventHandler? CloseRequested;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Opening the panel is the moment the list is worth building: until now nothing could see it.
        (DataContext as ProblemsPanelViewModel)?.StartRefresh();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is ProblemsPanelViewModel model && this.IsAttachedToVisualTree())
        {
            model.StartRefresh();
        }
    }

    private void OnBandWheel(object? sender, PointerWheelEventArgs e)
    {
        BandScroll.Offset = BandScroll.Offset.WithX(BandScroll.Offset.X - (e.Delta.Y * 48));
        e.Handled = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>A click or Enter/Space on a row opens its file at the diagnostic; picking is the row's checkbox.</summary>
    private void OnRowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProblemsPanelViewModel model && sender is Control { DataContext: ProblemRowViewModel row })
        {
            model.Click(row);
        }
    }

    /// <summary>The row's checkbox: the only way in or out of the hand-off pick. Opening a row does not pick it.</summary>
    private void OnRowPicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProblemsPanelViewModel model && sender is CheckBox { DataContext: ProblemRowViewModel row } box)
        {
            model.SetPicked(row, box.IsChecked == true);
        }
    }
}
