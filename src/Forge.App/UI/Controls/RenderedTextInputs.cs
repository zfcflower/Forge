using CushtyUI;
using CushtyUI.Text;

namespace Forge.App.UI.Controls;

/// <summary>
/// Receives the editable text inputs a render lays out while installed, so a feature that fills text after the render
/// (speech input) can find the input under the pointer and run its change command.
/// </summary>
public interface IRenderedTextInputObserver<TMessage>
    where TMessage : struct
{
    void TextEditorRendered(ElementId id, TextEditor editor, bool editable, TMessage? onChange);

    void TextDocumentRendered(ElementId id, DocumentState document, bool editable, TMessage? onChange);
}

/// <summary>The observer installed for the render in progress on this thread.</summary>
public static class RenderedTextInputs
{
    [ThreadStatic]
    private static object? observer;

    public static object? Observer
    {
        get => observer;
        set => observer = value;
    }

    public static void Editor<TMessage>(ElementId? id, TextEditor editor, bool editable = true, TMessage? onChange = default)
        where TMessage : struct
    {
        if (id is { } value && observer is IRenderedTextInputObserver<TMessage> sink)
        {
            sink.TextEditorRendered(value, editor, editable, onChange);
        }
    }

    public static void Document<TMessage>(ElementId? id, DocumentState document, bool editable = true, TMessage? onChange = default)
        where TMessage : struct
    {
        if (id is { } value && observer is IRenderedTextInputObserver<TMessage> sink)
        {
            sink.TextDocumentRendered(value, document, editable, onChange);
        }
    }
}
