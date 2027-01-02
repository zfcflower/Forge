using System.Runtime.CompilerServices;
using System.Text;
using CushtyUI;
using CushtyUI.Text;
using Forge.App.Localization;
using Forge.App.Models;

namespace Forge.App.UI.Controls;

/// <summary>
/// Right-click Copy plus Select all (read-only selectable text) or Paste (editable text fields) menus shared by every
/// window app. Commands are bound with a null target so CushtyUI dispatches them to the window that rendered the
/// control; the menu state therefore lives with that window's element tree.
/// </summary>
public static class ForgeTextContextMenu
{
    private sealed class EditableTarget
    {
        public TextEditor? Editor;
        public DocumentState? Document;
        public ElementId? Id;
        public Command? OnChange;
        public bool Editable;
    }

    private sealed class MenuState
    {
        public bool IsOpen;
        public bool RenderedInModal;
        public bool IsInput;
        public bool Editable;
        public bool CanCopy;
        public bool CanPaste;
        public TextEditor? Editor;
        public DocumentState? Document;
        public Command? OnChange;
        public ElementId? FocusId;
        public ElementId SelectableId;
        public char[] SelectionBuffer = new char[256];
    }

    [ThreadStatic]
    private static CushtyUI.App? _currentRenderApp;

    private static readonly ConditionalWeakTable<CushtyUI.App, MenuState> States = new();
    private static readonly ConditionalWeakTable<TextEditor, EditableTarget> TextTargets = new();
    private static readonly ConditionalWeakTable<DocumentState, EditableTarget> DocumentTargets = new();

    private static readonly Action<CushtyUI.App, UiContext, EditableTarget> OpenEditableHandler =
        static (app, ui, target) => OpenEditable(app, ui, target);

    private static readonly Action<CushtyUI.App, UiContext, string> OpenSelectableStringHandler =
        static (app, ui, id) => OpenSelectable(app, id);

    private static readonly Action<CushtyUI.App, UiContext, int> OpenSelectableIntHandler =
        static (app, ui, id) => OpenSelectable(app, id);

    private static readonly Action<CushtyUI.App, UiContext, long> OpenSelectableLongHandler =
        static (app, ui, id) => OpenSelectable(app, id);

    private static readonly Action<CushtyUI.App, UiContext> DismissHandler =
        static (app, ui) => StateFor(app).IsOpen = false;

    private static readonly Action<CushtyUI.App, UiContext> CutHandler =
        static (app, ui) => Cut(app, ui);

    private static readonly Action<CushtyUI.App, UiContext> CopyHandler =
        static (app, ui) => Copy(app, ui);

    private static readonly Action<CushtyUI.App, UiContext> PasteHandler =
        static (app, ui) => Paste(app, ui);

    private static readonly Action<CushtyUI.App, UiContext> SelectAllHandler =
        static (app, ui) => SelectAll(app);

    private static readonly Command DismissCommand = Command.Of<CushtyUI.App>(null!, DismissHandler);
    private static readonly Command CutCommand = Command.Of<CushtyUI.App>(null!, CutHandler);
    private static readonly Command CopyCommand = Command.Of<CushtyUI.App>(null!, CopyHandler);
    private static readonly Command PasteCommand = Command.Of<CushtyUI.App>(null!, PasteHandler);
    private static readonly Command SelectAllCommand = Command.Of<CushtyUI.App>(null!, SelectAllHandler);

    public static Command EditableCommand(
        TextEditor editor,
        ElementId? id,
        bool editable,
        Command? onChange = null)
    {
        if (!TextTargets.TryGetValue(editor, out var target))
        {
            target = new EditableTarget { Editor = editor };
            TextTargets.Add(editor, target);
        }

        target.Id = id;
        target.Editable = editable;
        target.OnChange = onChange;
        return Command.Of<CushtyUI.App, EditableTarget>(null!, OpenEditableHandler, target);
    }

    public static Command EditableCommand(
        DocumentState document,
        ElementId? id,
        bool editable,
        Command? onChange = null)
    {
        if (!DocumentTargets.TryGetValue(document, out var target))
        {
            target = new EditableTarget { Document = document };
            DocumentTargets.Add(document, target);
        }

        target.Id = id;
        target.Editable = editable;
        target.OnChange = onChange;
        return Command.Of<CushtyUI.App, EditableTarget>(null!, OpenEditableHandler, target);
    }

    public static Command SelectableCommand(string id) =>
        Command.Of<CushtyUI.App, string>(null!, OpenSelectableStringHandler, id);

    public static Command SelectableCommand(int id) =>
        Command.Of<CushtyUI.App, int>(null!, OpenSelectableIntHandler, id);

    public static Command SelectableCommand(long id) =>
        Command.Of<CushtyUI.App, long>(null!, OpenSelectableLongHandler, id);

    public static Command? AsCommand<TMessage>(TMessage? message) where TMessage : struct
    {
        if (!message.HasValue || typeof(TMessage) != typeof(Command))
        {
            return null;
        }

        var value = message.Value;
        return Unsafe.As<TMessage, Command>(ref value);
    }

    public static Element<TMessage> OnContextMenuCommand<TMessage>(
        this Element<TMessage> element,
        Command command)
        where TMessage : struct
    {
        if (typeof(TMessage) != typeof(Command))
        {
            return element;
        }

        element.OnContextMenu(Unsafe.As<Command, TMessage>(ref command));
        return element;
    }

    public static Container<TMessage> OnContextMenuCommand<TMessage>(
        this Container<TMessage> container,
        Command command)
        where TMessage : struct
    {
        if (typeof(TMessage) != typeof(Command))
        {
            return container;
        }

        container.OnContextMenu(Unsafe.As<Command, TMessage>(ref command));
        return container;
    }

    public static void Dismiss(CushtyUI.App app) => StateFor(app).IsOpen = false;

    public static void BeginRender(CushtyUI.App app) => _currentRenderApp = app;

    public static void Render<TMessage>(
        Ui<TMessage> ui,
        CushtyUI.App app,
        bool insideModal = false)
        where TMessage : struct
    {
        if (typeof(TMessage) != typeof(Command))
        {
            return;
        }

        var state = StateFor(app);
        if (!state.IsOpen)
        {
            if (!insideModal)
            {
                state.RenderedInModal = false;
                _currentRenderApp = null;
            }

            return;
        }

        if (insideModal)
        {
            if (state.RenderedInModal)
            {
                return;
            }

            state.RenderedInModal = true;
        }
        else if (state.RenderedInModal)
        {
            state.RenderedInModal = false;
            _currentRenderApp = null;
            return;
        }

        var dismiss = AsMessage<TMessage>(DismissCommand);
        var cut = AsMessage<TMessage>(CutCommand);
        var copy = AsMessage<TMessage>(CopyCommand);
        var paste = AsMessage<TMessage>(PasteCommand);
        var selectAll = AsMessage<TMessage>(SelectAllCommand);
        using (ui.ForgeContextMenu(dismiss, minWidth: 168f, maxWidth: 240f, id: "text_ctx_menu"))
        {
            var canEdit = state.IsInput && state.Editable;
            if (canEdit)
            {
                ui.ForgeMenuRow(
                    Loc.Instance["editor.menu.cut"],
                    cut,
                    shortcut: "Ctrl+X",
                    disabled: !state.CanCopy);
            }

            ui.ForgeMenuRow(
                Loc.Instance["chat.selection.copy"],
                copy,
                shortcut: "Ctrl+C",
                disabled: !state.CanCopy);
            if (canEdit)
            {
                ui.ForgeMenuRow(
                    Loc.Instance["editor.menu.paste"],
                    paste,
                    shortcut: "Ctrl+V",
                    disabled: !state.CanPaste);
            }
            else
            {
                ui.ForgeMenuRow(
                    Loc.Instance["chat.selection.selectAll"],
                    selectAll,
                    icon: ForgeIcons.Text,
                    shortcut: "Ctrl+A");
            }
        }

        if (!insideModal)
        {
            state.RenderedInModal = false;
            _currentRenderApp = null;
        }
    }

    public static void RenderInsideCurrentModal<TMessage>(Ui<TMessage> ui)
        where TMessage : struct
    {
        if (_currentRenderApp is { } app)
        {
            Render(ui, app, insideModal: true);
        }
    }

    private static TMessage AsMessage<TMessage>(Command command)
        where TMessage : struct
    {
        return Unsafe.As<Command, TMessage>(ref command);
    }

    private static MenuState StateFor(CushtyUI.App app)
    {
        if (States.TryGetValue(app, out var state))
        {
            return state;
        }

        state = new MenuState();
        States.Add(app, state);
        return state;
    }

    private static void OpenEditable(CushtyUI.App app, UiContext ui, EditableTarget target)
    {
        var state = StateFor(app);
        state.IsOpen = true;
        state.IsInput = true;
        state.Editable = target.Editable;
        state.Editor = target.Editor;
        state.Document = target.Document;
        state.OnChange = target.OnChange;
        state.FocusId = target.Id;
        state.SelectableId = default;
        state.CanCopy = target.Editor is { HasSelection: true } || target.Document is { HasSelection: true };
        state.CanPaste = target.Editable && ui.ClipboardText().Length > 0;
    }

    private static void OpenSelectable(CushtyUI.App app, ElementId id)
    {
        var state = StateFor(app);
        state.IsOpen = true;
        state.IsInput = false;
        state.Editable = false;
        state.Editor = null;
        state.Document = null;
        state.OnChange = null;
        state.FocusId = null;
        state.SelectableId = id;
        state.CanCopy = app.HasTextSelection;
        state.CanPaste = false;
    }

    private static void Cut(CushtyUI.App app, UiContext ui)
    {
        var state = StateFor(app);
        if (!state.IsOpen)
        {
            return;
        }

        state.IsOpen = false;
        if (!state.IsInput || !state.Editable)
        {
            return;
        }

        if (state.Editor is { HasSelection: true } editor)
        {
            ui.SetClipboardText(editor.SelectedText);
            editor.DeleteBackward();
        }
        else if (state.Document is { HasSelection: true } document)
        {
            ui.SetClipboardText(document.SelectedText());
            document.DeleteBackward();
        }
        else
        {
            return;
        }

        if (state.OnChange is { } onChange)
        {
            app.Post(onChange);
        }

        if (state.FocusId is { } id)
        {
            app.Focus(id);
        }
    }

    private static void Copy(CushtyUI.App app, UiContext ui)
    {
        var state = StateFor(app);
        if (!state.IsOpen)
        {
            return;
        }

        state.IsOpen = false;
        if (state.IsInput)
        {
            if (state.Editor is { HasSelection: true } editor)
            {
                ui.SetClipboardText(editor.SelectedText);
            }
            else if (state.Document is { HasSelection: true } document)
            {
                ui.SetClipboardText(document.SelectedText());
            }
        }
        else
        {
            var length = app.SelectedText(ref state.SelectionBuffer);
            if (length > 0)
            {
                ui.SetClipboardText(state.SelectionBuffer.AsSpan(0, length));
            }
        }

        if (state.FocusId is { } id)
        {
            app.Focus(id);
        }
    }

    private static void Paste(CushtyUI.App app, UiContext ui)
    {
        var state = StateFor(app);
        if (!state.IsOpen)
        {
            return;
        }

        state.IsOpen = false;
        if (!state.Editable)
        {
            return;
        }

        var text = ui.ClipboardText();
        if (text.Length == 0)
        {
            return;
        }

        if (state.Document is { } document)
        {
            document.Paste(NormalizePastedText(text, multiline: true));
        }
        else if (state.Editor is { } editor)
        {
            editor.Insert(NormalizePastedText(text, multiline: editor.Multiline));
        }
        else
        {
            return;
        }

        if (state.OnChange is { } onChange)
        {
            app.Post(onChange);
        }

        if (state.FocusId is { } id)
        {
            app.Focus(id);
        }
    }

    private static void SelectAll(CushtyUI.App app)
    {
        var state = StateFor(app);
        if (!state.IsOpen)
        {
            return;
        }

        state.IsOpen = false;
        if (!state.IsInput)
        {
            app.SelectAllText(state.SelectableId);
            return;
        }

        if (state.FocusId is { } id)
        {
            app.SelectAllText(id);
            app.Focus(id);
            return;
        }

        if (state.Editor is { } editor)
        {
            editor.SelectAll();
        }
        else if (state.Document is { } document)
        {
            document.SelectAll();
        }

        app.Invalidate();
    }

    private static string NormalizePastedText(string text, bool multiline)
    {
        if (text.IndexOf('\r') < 0 && (multiline || text.IndexOf('\n') < 0))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append(multiline ? '\n' : ' ');
            }
            else if (c == '\n')
            {
                builder.Append(multiline ? '\n' : ' ');
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
