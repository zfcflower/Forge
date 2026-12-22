using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Forge.App.Terminal;

namespace Forge.App.Speech;

/// <summary>
/// Remembers the editable field the shell's window last gave focus to - a <see cref="TextBox"/> or an AvaloniaEdit
/// <see cref="TextEditor"/> - so a finished transcription lands where the user was typing.
/// <para>
/// The tracker listens to the bubbling <see cref="InputElement.GotFocusEvent"/> of the window it is attached to, so it
/// only ever sees controls of that window's visual tree. A <see cref="TextBox"/> inside an overlay popup or a flyout
/// belongs to a different visual root and never reaches this handler, so dictating into one of those inserts nowhere and
/// leaves the text uninserted. Anything inside a terminal (<see cref="TerminalView"/> / <see cref="TerminalControl"/>)
/// is deliberately never remembered: the terminal is not a text field, even where a search box inside it is one.
/// </para>
/// </summary>
internal sealed class SpeechTextTargetTracker
{
    private WeakReference<Control>? target;

    /// <summary>Starts remembering the editable targets that receive focus inside <paramref name="window"/>.</summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        window.AddHandler(InputElement.GotFocusEvent, OnGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// Inserts <paramref name="text"/> into the remembered target, replacing its selection, and puts the caret after the
    /// inserted text. Answers false when nothing is remembered or the remembered control has left its visual tree (a
    /// closed tab's field), in which case nothing is changed.
    /// </summary>
    public bool TryInsert(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (target is null || !target.TryGetTarget(out var control) || TopLevel.GetTopLevel(control) is null)
        {
            target = null;
            return false;
        }

        switch (control)
        {
            case TextBox box:
                return InsertIntoTextBox(box, text);
            case TextEditor editor:
                return InsertIntoEditor(editor, text);
            default:
                target = null;
                return false;
        }
    }

    private void OnGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if ((e.NewFocusedElement as Visual ?? e.Source as Visual) is not { } source)
        {
            return;
        }

        // A terminal keeps its own keyboard handling; a field inside one is not where dictation belongs.
        if (source.FindAncestorOfType<TerminalView>(includeSelf: true) is not null
            || source.FindAncestorOfType<TerminalControl>(includeSelf: true) is not null)
        {
            return;
        }

        // AvaloniaEdit gives the focus to the TextArea inside the editor's template, so the editor is found by walking
        // up from whatever received it.
        Control? candidate = source switch
        {
            TextBox box => box,
            TextEditor editor => editor,
            _ => source.FindAncestorOfType<TextEditor>(includeSelf: true),
        };
        if (candidate is not null)
        {
            target = new WeakReference<Control>(candidate);
        }
    }

    /// <summary>
    /// Replaces the selection (or inserts at the caret when nothing is selected) and leaves the caret right after the
    /// inserted text. Avalonia's <see cref="TextBox"/> exposes no public undo-stack push, so the edit is applied directly
    /// to <see cref="TextBox.Text"/> and the caret and selection are then moved; the control's own undo history is not
    /// extended by it. Focus is never touched here, so the currently focused control stays focused.
    /// </summary>
    private static bool InsertIntoTextBox(TextBox box, string text)
    {
        var current = box.Text ?? string.Empty;
        var start = Math.Clamp(Math.Min(box.SelectionStart, box.SelectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(box.SelectionStart, box.SelectionEnd), 0, current.Length);
        box.Text = current[..start] + text + current[end..];

        var caret = Math.Clamp(start + text.Length, 0, (box.Text ?? string.Empty).Length);
        box.SelectionStart = caret;
        box.SelectionEnd = caret;
        box.CaretIndex = caret;
        return true;
    }

    /// <summary>
    /// Replaces the selection (or inserts at the caret) in the editor's document. The document update is bracketed by
    /// <c>BeginUpdate</c>/<c>EndUpdate</c>, which group the replacement into one undo step, and the caret is moved to the
    /// end of the inserted text with the selection cleared.
    /// </summary>
    private static bool InsertIntoEditor(TextEditor editor, string text)
    {
        if (editor.Document is not { } document)
        {
            return false;
        }

        var start = Math.Clamp(editor.SelectionStart, 0, document.TextLength);
        var length = Math.Clamp(editor.SelectionLength, 0, document.TextLength - start);

        document.BeginUpdate();
        try
        {
            document.Replace(start, length, text);
        }
        finally
        {
            document.EndUpdate();
        }

        editor.Select(Math.Clamp(start + text.Length, 0, document.TextLength), 0);
        return true;
    }
}
