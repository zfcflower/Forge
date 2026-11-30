using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The Problems tab: the active workspace's diagnostics as one severity-banded list. A plain click (or Enter/Space) opens the
/// file with the caret on the diagnostic and makes that row the pick; Shift+click extends the pick to the anchor, the
/// platform's command key toggles one row — the same gestures the changed-files tree uses. The footer hands the pick to a
/// Worker session.
/// </summary>
public partial class ProblemsPanelView : UserControl
{
    public ProblemsPanelView()
    {
        InitializeComponent();
        // The modified clicks are decided before the row's button sees the press, so a pick never also opens a file the user
        // only wanted to add to the batch; a plain press stays the button's, which keeps focus and Enter/Space working.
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

    /// <summary>A plain click or Enter/Space on a row: open the file at the diagnostic and make that row the pick.</summary>
    private void OnRowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProblemsPanelViewModel model && sender is Control { DataContext: ProblemRowViewModel row })
        {
            model.Click(row);
        }
    }

    private static ListBoxItem? ItemOf(object? source)
    {
        for (var node = source as Visual; node is not null; node = node.GetVisualParent())
        {
            if (node is ListBoxItem { DataContext: ProblemRowViewModel } item)
            {
                return item;
            }
        }

        return null;
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not ProblemsPanelViewModel model
            || ItemOf(e.Source) is not { DataContext: ProblemRowViewModel row } item
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            model.Extend(row);
            item.Focus();
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(command))
        {
            model.Toggle(row);
            item.Focus();
            e.Handled = true;
        }
    }

    /// <summary>The keyboard's way to pick: Ctrl/Cmd+Space toggles the focused row, Shift+Space extends to it.</summary>
    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ProblemsPanelViewModel model
            || e.Key != Key.Space
            || ItemOf(e.Source) is not { DataContext: ProblemRowViewModel row })
        {
            return;
        }

        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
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
