using Forge.Core.Prompts.Templates;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private static readonly IReadOnlyList<TemplateSlotSegment> EmptyComposerSlotSegments = [];

    private IReadOnlyList<TemplateSlotSegment> _composerSlotSegments = EmptyComposerSlotSegments;
    private int _lastNotifiedComposerTextVersion;
    private bool _composerContextMenuOpen;
    private bool _composerContextCanPaste;

    [Command]
    private void ComposerOpenContextMenu()
    {
        DismissAllContextMenus();
        _composerContextMenuOpen = true;
        _composerContextCanPaste = ClipboardFiles().Count > 0
            || ClipboardText().Length > 0
            || ClipboardImage() is { Length: > 0 };
    }

    [Command]
    private void ComposerDismissContextMenu() => _composerContextMenuOpen = false;

    [Command]
    private void ComposerCut()
    {
        _composerContextMenuOpen = false;
        if (!_composerEditor.HasSelection)
        {
            return;
        }

        SetClipboard(_composerEditor.SelectedText());
        _composerEditor.DeleteBackward();
        ComposerTextChanged();
    }

    [Command]
    private void ComposerCopy()
    {
        _composerContextMenuOpen = false;
        if (_composerEditor.HasSelection)
        {
            SetClipboard(_composerEditor.SelectedText());
        }
    }

    private void RefreshComposerSlotSegments()
    {
        if (_composerSlotSession is null)
        {
            _composerSlotSegments = EmptyComposerSlotSegments;
            return;
        }

        _composerSlotSegments = TemplateSlots.Highlight(
            _lastComposerText,
            _composerSlotSession.Slots,
            _composerSlotSession.ActiveIndex);
    }

    /// <summary>
    /// Marks the active slot edited when text input replaces its selection with the same text: plain markers have no
    /// delimiters, so typing the keyword verbatim leaves the draft text unchanged while still filling the slot.
    /// </summary>
    private void MarkComposerSlotTyped(int selectionStart, int selectionEnd, string? inputText)
    {
        if (_composerSlotSession is null || string.IsNullOrEmpty(inputText)
            || _composerSlotSession.ActiveIndex < 0
            || _composerSlotSession.ActiveIndex >= _composerSlotSession.Slots.Count)
        {
            return;
        }

        var start = Math.Min(selectionStart, selectionEnd);
        var end = Math.Max(selectionStart, selectionEnd);
        var slot = _composerSlotSession.Slots[_composerSlotSession.ActiveIndex];
        if (slot.Start != start || slot.End != end || end > _lastComposerText.Length
            || !string.Equals(_lastComposerText[slot.Start..slot.End], inputText, StringComparison.Ordinal))
        {
            return;
        }

        var slots = _composerSlotSession.Slots.ToArray();
        slots[_composerSlotSession.ActiveIndex] = slots[_composerSlotSession.ActiveIndex] with { Filled = true, Edited = true };
        _composerSlotSession = _composerSlotSession with { Slots = slots };
        RefreshComposerSlotSegments();
    }

    [Command]
    private void ComposerSelectAll()
    {
        _composerEditor.SelectAll();
        _lastComposerCaret = _composerEditor.Caret;
        UpdateComposerSuggestionsCore();
    }
}
