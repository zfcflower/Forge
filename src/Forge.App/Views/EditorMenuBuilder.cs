using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Forge.App.Editing;
using Forge.App.Input;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// Builds the editor menu. One builder feeds two hosts — the editor's <see cref="ContextMenu"/> for right-click and the
/// toolbar button's <see cref="MenuFlyout"/> — because an Avalonia <see cref="ContextMenu"/> can only be opened on the
/// control it is attached to (<c>ContextMenu.Open</c> throws otherwise), so the toolbar cannot reuse the editor's menu.
/// <para>
/// Items carry no bindings on purpose: every host gets its own instances, and the state is read when the menu is built and
/// re-read by <see cref="Menu.Refresh"/> right before it opens. That is Native AOT safe — a string-path binding would need
/// reflection — and it keeps the rows alive across openings, which is what a submenu needs: a fresh "显示" tree re-applied
/// eleven row templates and opened in 30–40 ms, where refreshing the built one opens in ≈10 ms.
/// </para>
/// </summary>
internal sealed class EditorMenuBuilder(FileDocumentView view)
{
    /// <summary>One host's menu: its items, and the steps that bring them up to date before it opens.</summary>
    internal sealed class Menu(IReadOnlyList<object> items, IReadOnlyList<Action> refresh)
    {
        public IReadOnlyList<object> Items => items;

        public void Refresh()
        {
            foreach (var step in refresh)
            {
                step();
            }
        }
    }

    /// <summary>A fresh item tree for one host.</summary>
    public Menu Build()
    {
        var items = new List<object>(24);
        var refresh = new List<Action>(24);

        MenuItem Command(string automationId, string headerKey, string gestureId, Action action)
        {
            var item = new MenuItem();
            AutomationProperties.SetAutomationId(item, automationId);
            item.Click += (_, _) => action();
            refresh.Add(() =>
            {
                item.Header = Text(headerKey);
                item.InputGesture = KeymapApplier.Gesture(gestureId);
            });
            return item;
        }

        MenuItem Item(string automationId, string headerKey, Action? action)
        {
            var item = new MenuItem();
            AutomationProperties.SetAutomationId(item, automationId);
            if (action is not null)
            {
                item.Click += (_, _) => action();
            }

            refresh.Add(() => item.Header = Text(headerKey));
            return item;
        }

        MenuItem Submenu(string automationId, string headerKey)
        {
            var item = new MenuItem();
            AutomationProperties.SetAutomationId(item, automationId);
            MenuGlyphs.FitSubmenuChevron(item);
            refresh.Add(() => item.Header = Text(headerKey));
            return item;
        }

        // The item's own IsChecked flips before the handler runs, so the new value is derived from the settings instead of
        // from the control, and the control is then re-read from the settings to stay authoritative.
        MenuItem Toggle(string automationId, string headerKey, Func<bool> read, Action<bool> write)
        {
            var item = new MenuItem { ToggleType = MenuItemToggleType.CheckBox };
            AutomationProperties.SetAutomationId(item, automationId);
            item.Click += (_, _) =>
            {
                write(!read());
                item.IsChecked = read();
            };
            refresh.Add(() =>
            {
                item.Header = Text(headerKey);
                item.IsChecked = read();
            });
            return item;
        }

        items.Add(Command("editor-undo", EditorStrings.Keys.EditorMenuUndo, KeymapActionIds.EditorUndo, view.UndoFromMenu));
        items.Add(Command("editor-redo", EditorStrings.Keys.EditorMenuRedo, KeymapActionIds.EditorRedo, view.RedoFromMenu));
        items.Add(new Separator());
        items.Add(Command("editor-cut", EditorStrings.Keys.EditorMenuCut, KeymapActionIds.EditorCut, view.CutFromMenu));
        items.Add(Command("editor-copy", EditorStrings.Keys.EditorMenuCopy, KeymapActionIds.EditorCopy, view.CopyFromMenu));
        items.Add(Command("editor-paste", EditorStrings.Keys.EditorMenuPaste, KeymapActionIds.EditorPaste, view.PasteFromMenu));
        items.Add(Command("editor-select-all", EditorStrings.Keys.EditorMenuSelectAll, KeymapActionIds.EditorSelectAll, view.SelectAllFromMenu));
        items.Add(new Separator());

        var display = Submenu("editor-menu-display", EditorStrings.Keys.EditorMenuDisplay);
        display.Items.Add(Toggle("editor-toggle-line-numbers", EditorStrings.Keys.EditorSettingsLineNumbers,
            () => EditorSettings.Current.ShowLineNumbers, value => EditorSettings.Current.ShowLineNumbers = value));
        display.Items.Add(Toggle("editor-toggle-wrap", EditorStrings.Keys.EditorSettingsWordWrap,
            () => view.WrapLines, value => view.WrapLines = value));
        display.Items.Add(Toggle("editor-toggle-spaces", EditorStrings.Keys.EditorSettingsSpaces,
            () => EditorSettings.Current.ShowSpaces, value => EditorSettings.Current.ShowSpaces = value));
        display.Items.Add(Toggle("editor-toggle-tabs", EditorStrings.Keys.EditorSettingsTabs,
            () => EditorSettings.Current.ShowTabs, value => EditorSettings.Current.ShowTabs = value));
        display.Items.Add(Toggle("editor-toggle-eol", EditorStrings.Keys.EditorSettingsEndOfLine,
            () => EditorSettings.Current.ShowEndOfLine, value => EditorSettings.Current.ShowEndOfLine = value));
        display.Items.Add(Toggle("editor-toggle-control", EditorStrings.Keys.EditorSettingsControlCharacters,
            () => EditorSettings.Current.ShowControlCharacters, value => EditorSettings.Current.ShowControlCharacters = value));
        display.Items.Add(Toggle("editor-toggle-current-line", EditorStrings.Keys.EditorSettingsCurrentLine,
            () => EditorSettings.Current.HighlightCurrentLine, value => EditorSettings.Current.HighlightCurrentLine = value));
        display.Items.Add(Toggle("editor-toggle-scroll-below", EditorStrings.Keys.EditorSettingsScrollBelow,
            () => EditorSettings.Current.ScrollBelowDocument, value => EditorSettings.Current.ScrollBelowDocument = value));
        display.Items.Add(Toggle("editor-toggle-hyperlinks", EditorStrings.Keys.EditorSettingsHyperlinks,
            () => EditorSettings.Current.Hyperlinks, value => EditorSettings.Current.Hyperlinks = value));
        display.Items.Add(Toggle("editor-toggle-folding", EditorStrings.Keys.EditorSettingsFolding,
            () => EditorSettings.Current.AutoFolding, value => EditorSettings.Current.AutoFolding = value));
        var inlayHints = Toggle("editor-toggle-inlay-hints", EditorStrings.Keys.EditorSettingsInlayHints,
            () => EditorSettings.Current.ShowInlayHints, value => EditorSettings.Current.ShowInlayHints = value);
        display.Items.Add(inlayHints);
        refresh.Add(() => ToolTip.SetTip(inlayHints, Text(EditorStrings.Keys.EditorSettingsInlayHintsHint)));
        items.Add(display);

        // Language server commands: one "Code" submenu so the right-click and the toolbar ellipsis both lead with them.
        var code = Submenu("editor-menu-code", EditorStrings.Keys.EditorMenuCode);
        code.Items.Add(Command("editor-definition", KeymapStrings.Keys.KeymapActionEditorDefinition, KeymapActionIds.EditorDefinition, view.GoToDefinitionFromMenu));
        code.Items.Add(Command("editor-references", KeymapStrings.Keys.KeymapActionViewLspReferences, KeymapActionIds.LspReferences, view.ShowReferencesFromMenu));
        code.Items.Add(Command("editor-rename", KeymapStrings.Keys.KeymapActionEditorRename, KeymapActionIds.EditorRename, view.RenameFromMenu));
        code.Items.Add(new Separator());
        code.Items.Add(Command("editor-code-action", KeymapStrings.Keys.KeymapActionEditorCodeAction, KeymapActionIds.EditorCodeAction, view.ShowCodeActionsFromMenu));
        code.Items.Add(Command("editor-signature-help", KeymapStrings.Keys.KeymapActionEditorSignatureHelp, KeymapActionIds.EditorSignatureHelp, view.ShowSignatureFromMenu));
        code.Items.Add(Command("editor-completion", KeymapStrings.Keys.KeymapActionViewLspCompletion, KeymapActionIds.LspCompletion, view.ShowCompletionFromMenu));
        code.Items.Add(Command("editor-workspace-symbol", KeymapStrings.Keys.KeymapActionViewLspWorkspaceSymbol, KeymapActionIds.LspWorkspaceSymbol, view.OpenSymbolSearchFromMenu));
        items.Add(code);

        var folding = Submenu("editor-menu-folding", EditorStrings.Keys.EditorMenuFolding);
        folding.Items.Add(Command("editor-fold-toggle", EditorStrings.Keys.EditorMenuToggleFold, KeymapActionIds.EditorToggleFold, view.ToggleFoldFromMenu));
        folding.Items.Add(Command("editor-fold-all", EditorStrings.Keys.EditorMenuFoldAll, KeymapActionIds.EditorFoldAll, view.FoldAllFromMenu));
        folding.Items.Add(Command("editor-fold-none", EditorStrings.Keys.EditorMenuUnfoldAll, KeymapActionIds.EditorUnfoldAll, view.UnfoldAllFromMenu));
        items.Add(folding);

        var transform = Submenu("editor-menu-transform", EditorStrings.Keys.EditorMenuCommands);
        transform.Items.Add(Item("editor-transform-upper", EditorStrings.Keys.EditorMenuUpper, view.ToUpperFromMenu));
        transform.Items.Add(Item("editor-transform-lower", EditorStrings.Keys.EditorMenuLower, view.ToLowerFromMenu));
        transform.Items.Add(Item("editor-transform-title", EditorStrings.Keys.EditorMenuTitleCase, view.ToTitleFromMenu));
        transform.Items.Add(Item("editor-transform-invert", EditorStrings.Keys.EditorMenuInvertCase, view.InvertCaseFromMenu));
        transform.Items.Add(new Separator());
        transform.Items.Add(Item("editor-transform-tabs-to-spaces", EditorStrings.Keys.EditorMenuTabsToSpaces, view.LeadingTabsToSpacesFromMenu));
        transform.Items.Add(Item("editor-transform-spaces-to-tabs", EditorStrings.Keys.EditorMenuSpacesToTabs, view.LeadingSpacesToTabsFromMenu));
        transform.Items.Add(Item("editor-transform-indent", EditorStrings.Keys.EditorMenuIndent, view.IndentSelectionFromMenu));
        transform.Items.Add(Item("editor-transform-delete-line", EditorStrings.Keys.EditorMenuDeleteLine, view.DeleteLineFromMenu));
        items.Add(transform);

        // Formatting exists only while the language server says it can: the pair stays in the tree, and the refresh is what
        // shows or hides it, so the menu keeps its rows across openings.
        var format = Command("editor-format", EditorStrings.Keys.EditorMenuFormat, KeymapActionIds.EditorFormat, view.FormatFromMenu);
        var formatSeparator = new Separator();
        items.Add(formatSeparator);
        items.Add(format);
        refresh.Add(() =>
        {
            format.IsVisible = formatSeparator.IsVisible = view.CanFormatFromMenu;
        });

        items.Add(new Separator());
        items.Add(Command("editor-menu-find", EditorStrings.Keys.EditorMenuFind, KeymapActionIds.EditorFind, view.FindFromMenu));
        items.Add(Command("editor-menu-replace", EditorStrings.Keys.EditorMenuReplace, KeymapActionIds.EditorReplace, view.ReplaceFromMenu));
        items.Add(new Separator());
        var columnSelection = Item("editor-menu-column-selection", EditorStrings.Keys.EditorMenuColumnSelection, null);
        columnSelection.IsEnabled = false;
        items.Add(columnSelection);

        // The same steps that produced the initial labels and checks are the ones run before every opening.
        var menu = new Menu(items, refresh);
        menu.Refresh();
        return menu;
    }

    private static string Text(string key) => Loc.Instance[key];
}
