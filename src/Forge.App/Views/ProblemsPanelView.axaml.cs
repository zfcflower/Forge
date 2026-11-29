using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The Problems tab: the active workspace's diagnostics as one severity-banded list. A plain click (or Enter) opens the file
/// with the caret on the diagnostic and makes that row the pick; Shift+click extends the pick to the anchor, the platform's
/// command key toggles one row (the same gestures the changed-files tree uses). The footer hands the pick to a Worker session.
/// </summary>
public partial class ProblemsPanelView : UserControl
{
    public ProblemsPanelView()
    {
        InitializeComponent();
        // The row's button opens the file; the modified clicks are decided before it sees the press, so a pick never also
        // opens a file the user only wanted to add to the batch.
        ProblemList.AddHandler(InputElement.PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);
        ProblemList.AddHandler(InputElement.KeyDownEvent, OnRowKeyDown, RoutingStrategies.Tunnel);
        // A narrow panel cannot show all five bands side by side: the wheel walks the band horizontally, so the last ones
        // stay reachable without a scrollbar eating the 28 px line.
        BandScroll.PointerWheelChanged += OnBandWheel;
    }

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

    private static ProblemRowViewModel? RowOf(object? source)
    {
        for (var node = source as Visual; node is not null; node = node.GetVisualParent())
        {
            if (node is ListBoxItem { DataContext: ProblemRowViewModel row })
            {
                return row;
            }
        }

        return null;
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not ProblemsPanelViewModel model
            || RowOf(e.Source) is not { } row
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            model.Extend(row);
        }
        else if (e.KeyModifiers.HasFlag(command))
        {
            model.Toggle(row);
        }
        else
        {
            model.Click(row);
        }

        e.Handled = true;
    }

    /// <summary>The keyboard's way to pick: Enter opens the focused row, Ctrl/Cmd+Space toggles it, Shift+Space extends.</summary>
    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ProblemsPanelViewModel model || RowOf(e.Source) is not { } row)
        {
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            model.Click(row);
            e.Handled = true;
            return;
        }

        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.Key != Key.Space)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            model.Extend(row);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(command))
        {
            model.Toggle(row);
            e.Handled = true;
        }
    }
}
