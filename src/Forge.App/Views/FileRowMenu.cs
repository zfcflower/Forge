using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.App.Workbench.Controls;

namespace Forge.App.Views;

/// <summary>
/// The context menu of a file row, in one place: the files tree and the artifacts tree offer the same verbs on the same row type,
/// so a tree cannot grow a menu item the other one lacks.
/// </summary>
/// <remarks>
/// The items are built on every open rather than declared in XAML, for two reasons that are both about correctness: one
/// <see cref="ContextMenu"/> instance cannot hang off two panels at once, and the menu has to read the row's current state (a
/// folder gets no "open in new tab", a panel without a trash shows the delete item disabled) and the current language.
/// </remarks>
internal static class FileRowMenu
{
    /// <summary>Ids the items carry; they are the automation handles of the menu and the tests' way in.</summary>
    public const string OpenId = "file-menu-open";

    public const string OpenInNewTabId = "file-menu-open-new-tab";
    public const string RevealId = "file-menu-reveal";
    public const string CopyPathId = "file-menu-copy-path";
    public const string CopyRelativePathId = "file-menu-copy-relative-path";
    public const string CopyId = "file-menu-copy";
    public const string PasteId = "file-menu-paste";
    public const string DeleteId = "file-menu-delete";

    public static List<Control> Build(
        FileNodeViewModel row,
        Func<string, string> text,
        Action<string> copyText,
        Geometry? trashIcon)
    {
        ArgumentNullException.ThrowIfNull(row);

        var items = new List<Control>
        {
            CreateItem(OpenId, text(InspectorStrings.Keys.FilesOpen), command: row.ToggleCommand),
        };

        items.Add(CreateItem(OpenInNewTabId, text(InspectorStrings.Keys.FilesOpenInNewTab), command: row.OpenInNewTabCommand, isVisible: !row.IsDirectory));
        if (row.CanReveal)
        {
            items.Add(CreateItem(RevealId, text(InspectorStrings.Keys.FilesReveal), command: row.RevealCommand));
        }

        items.Add(new Separator());
        items.Add(CreateItem(CopyPathId, text(InspectorStrings.Keys.FilesCopyPath), click: () => copyText(row.FullPath)));
        items.Add(CreateItem(CopyRelativePathId, text(InspectorStrings.Keys.FilesCopyRelativePath), click: () => copyText(row.RelativePath)));

        // The file clipboard pair: both trees own it, so a report can be copied here and pasted beside a source file.
        if (row.CopyCommand is { } copy && row.PasteCommand is { } paste)
        {
            items.Add(new Separator());
            items.Add(CreateItem(CopyId, text(InspectorStrings.Keys.FilesCopy), command: copy));
            items.Add(CreateItem(PasteId, text(InspectorStrings.Keys.FilesPaste), command: paste, isEnabled: paste.CanExecute(null)));
        }

        items.Add(new Separator());
        var delete = CreateItem(DeleteId, text(InspectorStrings.Keys.FilesDelete), command: row.DeleteCommand, isEnabled: row.CanDelete);
        // Bound, not read: the delete row takes the warning token from the theme, and a plain header keeps the label on the
        // item's own foreground (an explicitly null brush paints no glyph at all - that is what blanked this row before).
        WorkbenchResources.Link(delete, MenuItem.ForegroundProperty, "StatusWarningBrush");
        if (trashIcon is not null)
        {
            var glyph = new FluentIcon { Data = trashIcon, Width = 14, Height = 14 };
            WorkbenchResources.Link(glyph, FluentIcon.ForegroundProperty, "StatusWarningBrush");
            delete.Icon = glyph;
        }

        items.Add(delete);
        return items;
    }

    internal static MenuItem CreateItem(
        string id,
        string header,
        System.Windows.Input.ICommand? command = null,
        Action? click = null,
        bool isVisible = true,
        bool isEnabled = true)
    {
        var item = new MenuItem { Header = header, Command = command, IsVisible = isVisible, IsEnabled = isEnabled };
        AutomationProperties.SetAutomationId(item, id);
        if (click is not null)
        {
            item.Click += (_, _) => click();
        }

        return item;
    }
}
