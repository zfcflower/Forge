using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Selection;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.Git;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Views;

public partial class FilesToolView : UserControl
{
    private FilesPanelViewModel? subscribed;
    private bool attached;

    public FilesToolView()
    {
        InitializeComponent();
        // A row is the whole hit target for the two changed lists (the file tree does this for itself).
        ChangedDiffList.AddHandler(InputElement.TappedEvent, OnRowTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        // Ctrl/Shift+click picks files for the dock instead of opening them, so it has to be decided before the row's button
        // sees the press; a plain click is still the button's (it opens the file) and only moves the Shift+click anchor.
        ChangedDiffList.AddHandler(InputElement.PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);
        ChangedDiffList.AddHandler(InputElement.KeyDownEvent, OnRowKeyDown, RoutingStrategies.Tunnel);
        ChangedDiffList.AddHandler(ContextRequestedEvent, OnChangedContext, RoutingStrategies.Bubble, handledEventsToo: true);
        ChangedDiffList.AddHandler(InputElement.DoubleTappedEvent, OnChangedDoubleTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        FileTreeList.PreserveScrollAcrossReset(ChangedDiffList);
    }

    private static ChangedTreeNodeViewModel? NodeOf(object? source)
    {
        for (var node = source as Visual; node is not null; node = node.GetVisualParent())
        {
            if (node is ListBoxItem { DataContext: ChangedTreeNodeViewModel row })
            {
                return row;
            }
        }

        return null;
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not FilesPanelViewModel panel
            || NodeOf(e.Source) is not { } node
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (panel.CanPick && Pick(panel.ChangedTreeForPicking, node, e.KeyModifiers))
        {
            e.Handled = true;
        }
        else
        {
            panel.ChangedTreeForPicking.Click(node);
        }
    }

    /// <summary>
    /// Shift extends the pick, the platform's command key (Ctrl, Cmd on a Mac - Ctrl+click is a right click there) toggles
    /// one row. False when no modifier asked for a pick.
    /// </summary>
    private static bool Pick(ChangedFileTree tree, ChangedTreeNodeViewModel node, KeyModifiers modifiers)
    {
        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            tree.Extend(node);
            return true;
        }

        if (modifiers.HasFlag(command))
        {
            tree.Toggle(node);
            return true;
        }

        return false;
    }

    /// <summary>The keyboard's way to pick: Ctrl/Cmd+Space toggles the focused row, Shift+Space extends to it.</summary>
    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space
            || DataContext is not FilesPanelViewModel { CanPick: true } panel
            || NodeOf(e.Source) is not { } node)
        {
            return;
        }

        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || e.KeyModifiers.HasFlag(command))
        {
            e.Handled = Pick(panel.ChangedTreeForPicking, node, e.KeyModifiers);
        }
    }

    /// <summary>
    /// The right-click menu of a changed row: the row's own verbs, then (where the dock can act) its writes on the picked files.
    /// A row outside the pick becomes the pick first, so the writes always act on what was clicked.
    /// </summary>
    private void OnChangedContext(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not FilesPanelViewModel panel || NodeOf(e.Source) is not { } node)
        {
            return;
        }

        var tree = panel.ChangedTreeForPicking;
        if (panel.CanPick)
        {
            tree.EnsurePicked(node);
        }

        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        foreach (var item in ChangedRowMenu.Build(
                     node,
                     panel.CanPick,
                     panel.CanPickByViewed,
                     panel.Git,
                     tree,
                     key => Loc.Instance[key],
                     Copy,
                     panel.OpenChangedInNewTab))
        {
            menu.Items.Add(item);
        }

        menu.ShowAt(ChangedDiffList, true);
        e.Handled = true;
    }

    /// <summary>
    /// A double click opens the file the row points at in an editor tab of its own. A single click stays what it was - the row in
    /// the changes document - so the two gestures answer two different questions (<c>forge-app-ui/R8</c>).
    /// </summary>
    private void OnChangedDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not FilesPanelViewModel panel || NodeOf(e.Source) is not { File: not null } node)
        {
            return;
        }

        panel.OpenChangedInNewTab(node);
        e.Handled = true;
    }

    private void Copy(string text) => ClipboardText.Copy(this, text);

    /// <summary>
    /// Activates the row that was tapped anywhere outside the row's own buttons (a file opens, a folder folds), and leaves
    /// presses on a button to the button itself.
    /// </summary>
    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || FileTreeList.IsInsideButton(source))
        {
            return;
        }

        // A Ctrl(Cmd)/Shift+click already picked the row; it must not also open it.
        var command = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.KeyModifiers.HasFlag(command) || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        if (source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is ChangedTreeNodeViewModel changed)
        {
            changed.ToggleCommand.Execute(null);
            e.Handled = true;
        }
    }

    // Button raises Click before it runs its Command. Hiding the flyout synchronously detaches the row and clears its bindings
    // (the item's DataContext and so its Command), so the pick was lost; the flyout closes once the command has run.
    private void OnScopePicked(object? sender, RoutedEventArgs e) => HideAfterCommand(ScopePicker);

    /// <summary>Fills in the lazily read parts of the picker (uncommitted count, turn file counts, commits) when it opens.</summary>
    private void OnScopeFlyoutOpening(object? sender, EventArgs e)
    {
        if (DataContext is FilesPanelViewModel { ChangeReview: { } review })
        {
            _ = review.RefreshScopePickerAsync();
        }
    }

    /// <summary>The caret menu opens for the dock's state right now and keeps that content until it closes (see the view model).</summary>
    private void OnDockMenuOpening(object? sender, EventArgs e)
    {
        if (DataContext is FilesPanelViewModel { Git: { } git })
        {
            git.FreezeMenu();
        }
    }

    /// <summary>An item of the dock's caret menu ran: the menu closes once its command has.</summary>
    private void OnDockMenuItemClick(object? sender, RoutedEventArgs e) => HideAfterCommand(DockCaret);

    private void OnBranchPicked(object? sender, EventArgs e) => HideAfterCommand(CompareBranchPicker);

    private static void HideAfterCommand(Button picker) =>
        Dispatcher.UIThread.Post(() => picker.Flyout?.Hide(), DispatcherPriority.Input);

    /// <summary>
    /// The panel asked for one changed row to come into sight: the file the changes document just put in front. The list is
    /// not tied to a selection (a rebuild re-marks the same row many times a minute), so this is an explicit scroll rather
    /// than an "auto scroll to selection" setting.
    /// </summary>
    private void OnRevealRequested(ChangedTreeNodeViewModel row) =>
        Dispatcher.UIThread.Post(() => ChangedDiffList.ScrollIntoView(row), DispatcherPriority.Background);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        Bind(DataContext as FilesPanelViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        attached = false;
        Bind(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Bind(attached ? DataContext as FilesPanelViewModel : null);
    }

    /// <summary>Follows the panel only while this view is on the tree: a replaced view must not stay reachable through the long-lived panel.</summary>
    private void Bind(FilesPanelViewModel? next)
    {
        if (ReferenceEquals(subscribed, next))
        {
            return;
        }

        if (subscribed is not null)
        {
            subscribed.RevealRequested -= OnRevealRequested;
        }

        subscribed = next;
        if (subscribed is not null)
        {
            subscribed.RevealRequested += OnRevealRequested;
        }
    }
}
