using CushtyUI.Platform;
using Forge.UI.Cushty;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private readonly ForgeKeymap _keymap = new();

    private bool ApplyKeymapPreferences(string[]? overrides) => _keymap.ApplyOverrides(overrides);

    private void RegisterWorkbenchShortcut(string actionId, Command command)
    {
        if (_keymap.TryGet(actionId, out var key, out var modifiers))
        {
            Shortcut(key, modifiers, command);
        }
    }

    private bool TryHandleCodeDocumentKeymap(int key, KeyModifiers modifiers)
    {
        if (_keymap.TryMatchEditorKey(key, modifiers, out var actionId))
        {
            if ((actionId is "editor.cut" or "editor.copy" or "editor.paste" or "editor.selectAll")
                && _keymap.IsDefaultBinding(actionId))
            {
                return false;
            }

            return ExecuteEditorKeymapAction(actionId);
        }

        return _keymap.IsReboundBuiltinDefault(key, modifiers);
    }

    private bool ExecuteEditorKeymapAction(string actionId)
    {
        switch (actionId)
        {
            case "editor.undo":
                CodeEditorUndo();
                return true;
            case "editor.redo":
                CodeEditorRedo();
                return true;
            case "editor.cut":
                CodeEditorCut();
                return true;
            case "editor.copy":
                CodeEditorKeymapCopy();
                return true;
            case "editor.paste":
                CodeEditorPaste();
                return true;
            case "editor.selectAll":
                CodeEditorSelectAll();
                return true;
            case "editor.toggleFold":
                CodeEditorToggleFold();
                return true;
            case "editor.foldAll":
                CodeEditorFoldAll();
                return true;
            case "editor.unfoldAll":
                CodeEditorUnfoldAll();
                return true;
            case "editor.find":
                CodeEditorFind();
                return true;
            case "editor.replace":
                CodeEditorReplace();
                return true;
            case "editor.codeAction":
                CodeLspCodeActions();
                return true;
            case "editor.rename":
                CodeLspRename();
                return true;
            case "editor.format":
                CodeLspFormat();
                return true;
            case "editor.definition":
                CodeLspDefinition();
                return true;
            case "editor.implementation":
                CodeLspImplementation();
                return true;
            case "editor.signatureHelp":
                CodeLspSignatureHelp();
                return true;
            case "editor.toggleInlayHints":
                CodeEditorToggleInlayHints();
                return true;
            case "view.saveDocument":
                CodeEditorSave();
                return true;
            case "view.lspCompletion":
                CodeLspCompletion();
                return true;
            case "view.lspReferences":
                CodeLspReferences();
                return true;
            case "view.lspWorkspaceSymbol":
                CodeLspWorkspaceSymbol();
                return true;
            default:
                return false;
        }
    }

    private void CodeEditorKeymapCopy()
    {
        if (ActiveCodeState is not { } state || !state.Editor.HasSelection)
        {
            return;
        }

        SetClipboard(state.Editor.SelectedText());
        CloseCodeEditorMenu(state);
    }
}
