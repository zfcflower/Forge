using CushtyUI;
using CushtyUI.Platform;

namespace Forge.App.UI.Controls;

/// <summary>
/// Composer key routing before the platform document sees the key, as element OnKey bindings run after it: plain Enter
/// sends or accepts the suggestion before the document turns it into a newline, Shift/Alt+Enter continue Markdown lists
/// before the newline edit, Ctrl+V runs the composer's file/image/text paste path, Up/Down drive the suggestion list, and
/// the third pointer click selects the whole draft like the old composer TextBox did.
/// </summary>
public sealed class ForgeComposerControl<TMessage> : ControlState
    where TMessage : struct
{
    public ForgeComposerDocument? Document { get; set; }

    public TMessage? SendCommand { get; init; }

    public TMessage? AcceptSuggestionCommand { get; init; }

    public TMessage? ContinueListCommand { get; init; }

    public TMessage? PasteCommand { get; init; }

    public TMessage? MoveUpCommand { get; init; }

    public TMessage? MoveDownCommand { get; init; }

    public TMessage? SelectAllCommand { get; init; }

    public bool SuggestionsOpen { get; set; }

    protected override bool OnKey(int key, KeyModifiers modifiers)
    {
        if (key == 'v'
            && (modifiers & (KeyModifiers.Ctrl | KeyModifiers.Meta)) != 0
            && (modifiers & KeyModifiers.Alt) == 0
            && PasteCommand is { } paste)
        {
            Send(paste);
            return true;
        }

        if (SuggestionsOpen && key is Keys.Up or Keys.Down)
        {
            var move = key == Keys.Up ? MoveUpCommand : MoveDownCommand;
            if (move.HasValue)
            {
                Send(move.Value);
                return true;
            }

            return false;
        }

        if (key is Keys.Enter or Keys.KeypadEnter)
        {
            if (modifiers == KeyModifiers.None)
            {
                var command = SuggestionsOpen ? AcceptSuggestionCommand : SendCommand;
                if (command.HasValue)
                {
                    Send(command.Value);
                    return true;
                }
            }
            else if (modifiers is KeyModifiers.Shift or KeyModifiers.Alt && ContinueListCommand is { } continueList)
            {
                Send(continueList);
                return true;
            }
        }

        return false;
    }

    protected override bool OnPress(int part)
    {
        if (Clicks < 3 || Document is null || SelectAllCommand is not { } command)
        {
            return false;
        }

        FocusMainPart();
        Send(command);
        return true;
    }
}
