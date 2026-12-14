using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Workbench.Controls;

namespace Forge.App.Views;

/// <summary>
/// The flat file tree both inspector panels show: a virtualized list of <see cref="FileNodeViewModel"/> rows, one row menu and
/// the tap-to-activate rule. The two panels differ only in what they list and in what their rows can do, so the row anatomy, the
/// menu and the gestures have one owner instead of two copies that drift apart.
/// </summary>
/// <remarks>
/// The menu is a flyout built from the row under the pointer at the moment it opens, not a <see cref="ContextMenu"/> hanging off
/// the list. A context menu is torn down by the rebuild that replaces this list's rows - and the files tree rebuilds whenever
/// anything in the worktree changes, so a menu on the list closed a fraction of a second after it opened. A flyout lives in the
/// window's overlay and outlives the rows it was opened for.
/// </remarks>
internal sealed class FileTreeList : ListBox
{
    public FileTreeList()
    {
        Padding = new Thickness(8);
        ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Bubble, handledEventsToo: true);

        // A row is the whole hit target, not just its name: the blank space right of a short name opens the file or folds
        // the folder instead of doing nothing.
        AddHandler(InputElement.TappedEvent, OnRowTapped, RoutingStrategies.Bubble, handledEventsToo: true);
        PreserveScrollAcrossReset(this);
    }

    /// <summary>The tree is the platform list in everything but its menu and gestures, so it wears the ListBox theme.</summary>
    protected override Type StyleKeyOverride => typeof(ListBox);

    /// <summary>The row the menu is currently about; the keyboard path falls back to the selection.</summary>
    public FileNodeViewModel? ContextRow { get; private set; }

    /// <summary>Opens the row menu at the pointer, for the row under it (or the selected one when opened from the keyboard).</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var row = (e.Source as Visual) is { } source ? RowAt(source) : null;
        row ??= SelectedItem as FileNodeViewModel;
        if (row is null)
        {
            return;
        }

        ContextRow = row;
        // At the pointer for a click, at the selected row for the keyboard: the row that was asked about is the one the menu
        // has to appear under.
        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        foreach (var item in FileRowMenu.Build(
                     row,
                     key => Loc.Instance[key],
                     Copy,
                     WorkbenchIcons.Find(this, "IconTrash")))
        {
            menu.Items.Add(item);
        }

        menu.ShowAt(this, true);
        e.Handled = true;
    }

    /// <summary>Activates the row that was tapped anywhere outside its own buttons, and leaves presses on a button to it.</summary>
    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source || IsInsideButton(source))
        {
            return;
        }

        if (source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is FileNodeViewModel row)
        {
            row.ToggleCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>True when <paramref name="source"/> is inside a row button before reaching the enclosing <see cref="ListBoxItem"/>.</summary>
    internal static bool IsInsideButton(Visual source)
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

    /// <summary>Restores the vertical scroll offset across <c>Reset</c> collection replacements (watcher ticks / tree refreshes).</summary>
    internal static void PreserveScrollAcrossReset(ListBox list)
    {
        Vector? pendingOffset = null;
        if (list.Items is System.Collections.Specialized.INotifyCollectionChanged items)
        {
            items.CollectionChanged += (_, args) =>
            {
                if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
                    && list.Scroll is ScrollViewer sv
                    && sv.Offset.Y > 0)
                {
                    pendingOffset = sv.Offset;
                }
            };
        }

        list.LayoutUpdated += (_, _) =>
        {
            if (pendingOffset is not { } saved)
            {
                return;
            }

            pendingOffset = null;
            if (list.Scroll is ScrollViewer sv && sv.Extent.Height > 0)
            {
                var maxY = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
                var targetY = Math.Clamp(saved.Y, 0, maxY);
                if (Math.Abs(sv.Offset.Y - targetY) > 0.5)
                {
                    sv.Offset = new Vector(sv.Offset.X, targetY);
                }
            }
        };
    }

    private static FileNodeViewModel? RowAt(Visual? source)
    {
        for (var node = source; node is not null; node = node.GetVisualParent())
        {
            if (node is Control { DataContext: FileNodeViewModel row })
            {
                return row;
            }
        }

        return null;
    }

    private void Copy(string text) => ClipboardText.Copy(this, text);
}
