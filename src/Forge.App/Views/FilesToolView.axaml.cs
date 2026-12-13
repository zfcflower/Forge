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
    /// The right-click menu of a changed row: the dock's three writes on the picked files. A row outside the pick becomes the
    /// pick first, so the menu always acts on what was clicked.
    /// </summary>
    private void OnChangedContext(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not FilesPanelViewModel { Git: { } git } panel || !panel.CanPick || NodeOf(e.Source) is not { } node)
        {
            return;
        }

        var tree = panel.ChangedTreeForPicking;
        tree.EnsurePicked(node);
        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        var partial = git.IsPartial;
        menu.Items.Add(PickEntry("changed-menu-pick-viewed", GitStrings.GitDockPickViewed, tree, viewed: true, panel.CanPickByViewed));
        menu.Items.Add(PickEntry("changed-menu-pick-unviewed", GitStrings.GitDockPickUnviewed, tree, viewed: false, panel.CanPickByViewed));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry(
            "changed-menu-commit",
            partial ? GitStrings.GitDockCommitSelected(git.ScopeCount) : GitStrings.GitDockCommit,
            git.BeginCommitCommand));
        menu.Items.Add(MenuEntry(
            "changed-menu-stash",
            partial ? GitStrings.GitDockStashSelected(git.ScopeCount) : GitStrings.GitDockStash,
            git.StashCommand));
        menu.Items.Add(MenuEntry(
            "changed-menu-discard",
            partial ? GitStrings.GitDockDiscardSelected(git.ScopeCount) : GitStrings.GitDockDiscard,
            git.BeginDiscardCommand));
        menu.ShowAt(ChangedDiffList, true);
        e.Handled = true;
    }

    private static MenuItem PickEntry(string id, string header, ChangedFileTree tree, bool viewed, bool marksReady)
    {
        var item = new MenuItem { Header = header, IsEnabled = marksReady && tree.CountViewed(viewed) > 0 };
        item.Click += (_, _) => tree.PickViewed(viewed);
        AutomationProperties.SetAutomationId(item, id);
        return item;
    }

    private static MenuItem MenuEntry(string id, string header, System.Windows.Input.ICommand command)
    {
        var item = new MenuItem { Header = header, Command = command };
        AutomationProperties.SetAutomationId(item, id);
        return item;
    }

    /// <summary>
    /// Activates the row that was tapped anywhere outside the row's own buttons (a file opens, a folder folds), and leaves
    /// presses on a button to the button itself.
    /// </summary>
    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || IsInsideButton(source))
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

    private static bool IsInsideButton(Visual source)
    {
        for (Visual? current = source; current is not null and not ListBoxItem; current = current.GetVisualParent())
        {
            if (current is Button)
            {
                return true;
            }
        }

        return false;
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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (subscribed is not null)
        {
            subscribed.RevealRequested -= OnRevealRequested;
        }

        subscribed = DataContext as FilesPanelViewModel;
        if (subscribed is not null)
        {
            subscribed.RevealRequested += OnRevealRequested;
        }
    }

    private void OnChangedSelection(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not FilesPanelViewModel viewModel || sender is not ListBox list)
        {
            return;
        }

        switch (list.SelectedItem)
        {
            case FileDiffViewModel diff:
                viewModel.OpenChanged(diff);
                break;
            case ChangedFileViewModel change:
                viewModel.OpenChanged(change);
                break;
        }
    }
}
