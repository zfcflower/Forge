using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.App.ViewModels;

namespace Forge.App.Views;

public partial class ProjectView : UserControl
{
    /// <summary>Key of the row the user picked; a refresh re-applies it, so the tree never loses the selection by itself.</summary>
    private string? selectedKey;

    /// <summary>True while a restore posted from a row change is in flight, so its own selection events are ignored.</summary>
    private bool restoring;

    /// <summary>True when a single coalesced <see cref="RestoreSelection"/> pass is already queued for this frame.</summary>
    private bool selectionRestoreQueued;

    /// <summary>Current subscribed VM, tracked explicitly because <see cref="Control.DataContext"/> is already replaced inside <see cref="OnDataContextChanged"/>.</summary>
    private ProjectTreeViewModel? subscribed;
    private bool attached;

    /// <summary>
    /// The row whose double click started a rename, so the release that closes that gesture does not run the row's action
    /// (the first click already did) and a later single click is not mistaken for it: every press resets it.
    /// </summary>
    private TreeNodeViewModel? renameTap;

    /// <summary>The rows' context menu, made once and refilled from the row's generated entries on every open.</summary>
    private ContextMenu? rowMenu;

    public ProjectView()
    {
        InitializeComponent();
        // The whole row is the hit target, not just the chevron or the trailing buttons.
        TreeList.AddHandler(TappedEvent, OnRowTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        TreeList.AddHandler(PointerPressedEvent, OnRowPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        TreeList.AddHandler(KeyDownEvent, OnRowKeyDown, RoutingStrategies.Tunnel);
        TreeList.AddHandler(ContextRequestedEvent, OnRowContextRequested, RoutingStrategies.Bubble);
        TreeList.AddHandler(Button.ClickEvent, OnPlusClick, RoutingStrategies.Bubble);
        TreeList.SelectionChanged += OnSelectionChanged;
        if (TreeList.Items is INotifyCollectionChanged items)
        {
            items.CollectionChanged += OnRowsChanged;
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (restoring)
        {
            return;
        }

        selectedKey = (TreeList.SelectedItem as TreeNodeViewModel)?.Key;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        attached = true;
        Bind(DataContext as ProjectTreeViewModel);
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
        var tree = DataContext as ProjectTreeViewModel;
        Bind(attached ? tree : null);
        if (tree is not null)
        {
            SelectActiveRow(tree.ActiveRowKey);
        }
    }

    /// <summary>Follows the tree only while this view is on the tree: a replaced view must not stay reachable through the long-lived tree.</summary>
    private void Bind(ProjectTreeViewModel? next)
    {
        if (ReferenceEquals(subscribed, next))
        {
            return;
        }

        if (subscribed is not null)
        {
            subscribed.ActiveRowChanged -= OnActiveRowChanged;
        }

        subscribed = next;
        if (subscribed is not null)
        {
            subscribed.ActiveRowChanged += OnActiveRowChanged;
        }
    }

    /// <summary>
    /// The main region moved to another session: the list's selection goes with it. The tree's one background is the session
    /// on screen (the row's `active-row` class), so leaving the pick on the row the user clicked last would paint a second
    /// highlight on a session that is no longer shown - the tab switched, the tree did not.
    /// </summary>
    private void OnActiveRowChanged(object? sender, EventArgs e) =>
        SelectActiveRow((sender as ProjectTreeViewModel)?.ActiveRowKey);

    /// <summary>
    /// Puts the row selection on the session on screen, and keeps the restored key on it. A row inside a collapsed subtree
    /// has no container yet: the selection clears (nothing may keep a background) and <see cref="RestoreSelection"/> picks
    /// the row up when the subtree opens.
    /// </summary>
    private void SelectActiveRow(string? key)
    {
        if (key is null)
        {
            ClearSelection();
            return;
        }

        foreach (var item in TreeList.Items)
        {
            if (item is TreeNodeViewModel node && node.Key == key)
            {
                selectedKey = key;
                TreeList.SelectedItem = node;
                return;
            }
        }

        restoring = true;
        try
        {
            TreeList.SelectedItem = null;
            TreeList.SelectedItems?.Clear();
        }
        finally
        {
            restoring = false;
        }

        selectedKey = key;
    }

    /// <summary>
    /// A refresh splices rows in and out, and the ListBox drops the selection when the selected item is one of them. The
    /// selection is the session on screen (<see cref="SelectActiveRow"/> put it there), so it is restored once the list has
    /// settled rather than left off the row it belongs to.
    /// </summary>
    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (selectedKey is null || selectionRestoreQueued)
        {
            return;
        }

        selectionRestoreQueued = true;
        restoring = true;
        Dispatcher.UIThread.Post(() =>
        {
            selectionRestoreQueued = false;
            try
            {
                RestoreSelection();
            }
            finally
            {
                restoring = false;
            }
        });
    }

    private void RestoreSelection()
    {
        if (selectedKey is null || TreeList.SelectedItem is TreeNodeViewModel current && current.Key == selectedKey)
        {
            return;
        }

        foreach (var item in TreeList.Items)
        {
            if (item is TreeNodeViewModel node && node.Key == selectedKey)
            {
                TreeList.SelectedItem = node;
                return;
            }
        }
    }

    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || FileTreeList.IsInsideButton(source))
        {
            return;
        }

        if (source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { DataContext: TreeNodeViewModel node })
        {
            if (ReferenceEquals(node, renameTap))
            {
                // The release of the double click that opened the rename prompt: the row's own action ran on the first
                // click and must not run again here.
                renameTap = null;
                e.Handled = true;
                return;
            }

            if (node.Activate())
            {
                e.Handled = true;
            }

            return;
        }

        // A click on the empty part of the tree — below the last row, or the strip beside a row — takes the pick back: the
        // selection belongs to the user, so it has to be possible to drop it as well as set it. A click on the scroll bar is
        // not that click.
        if (source.FindAncestorOfType<ScrollBar>(includeSelf: true) is null)
        {
            ClearSelection();
        }
    }

    /// <summary>
    /// A double click on an agent session row renames it, through the same command its context menu runs, so the prompt and
    /// the store write have one owner. The second press is the gesture: the first click already opened or brought forward
    /// the row's tab, so this one is consumed here and its release must not run the row action again.
    /// </summary>
    private void OnRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        renameTap = null;
        if (e.ClickCount != 2
            || !e.GetCurrentPoint(TreeList).Properties.IsLeftButtonPressed
            || e.Source is not Visual source
            || FileTreeList.IsInsideButton(source)
            || source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: TreeNodeViewModel node }
            || node.Kind != TreeNodeKind.AgentSession
            || node.RenameCommand is not { } rename
            || !rename.CanExecute(null))
        {
            return;
        }

        renameTap = node;
        e.Handled = true;
        rename.Execute(null);
    }

    /// <summary>Drops the row selection, and with it the key a later refresh would have restored.</summary>
    private void ClearSelection()
    {
        selectedKey = null;
        TreeList.SelectedItem = null;
        TreeList.SelectedItems?.Clear();
    }

    private void OnRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && TreeList.SelectedItem is not null)
        {
            ClearSelection();
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.Enter or Key.Space) || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        if (TreeList.SelectedItem is TreeNodeViewModel node && node.Activate())
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// The row's menu, generated now from its snapshot (lifecycle 5.4 rules 1 and 4: no git or database call here). A row
    /// without a menu (agents, history containers) opens nothing.
    /// </summary>
    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Visual source
            || source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: TreeNodeViewModel node } row)
        {
            return;
        }

        e.Handled = true;
        var items = node.MenuItems();
        if (items.Count == 0)
        {
            return;
        }

        rowMenu ??= new ContextMenu();
        rowMenu.ItemsSource = TreeMenuControls.Build(items, node.BoldsMenuDefault);
        rowMenu.Open(row);
    }

    /// <summary>The trailing "+": one enabled entry runs at once, otherwise the first group opens under the button (5.3).</summary>
    private void OnPlusClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: TreeNodeViewModel node } button || !button.Classes.Contains("tree-plus"))
        {
            return;
        }

        e.Handled = true;
        if (node.TryRunPlus())
        {
            return;
        }

        var items = node.PlusItems();
        if (items.Count > 0)
        {
            new MenuFlyout
            {
                ItemsSource = TreeMenuControls.Build(items, node.BoldsMenuDefault),
                Placement = PlacementMode.BottomEdgeAlignedRight,
            }.ShowAt(button);
        }
    }
}
