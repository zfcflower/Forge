using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.App.Backend;
using Forge.Core.Prompts.Templates;

namespace Forge.App.UI.Controls;

/// <summary>
/// Plain-text composer document edited through <see cref="Element{TMsg}.Edits"/> and drawn by
/// <see cref="ForgeComposer"/> with live Markdown and template-slot styling. Edits, undo/redo, IME preedit and caret
/// movement stay in the platform document pipeline, so the composer keeps native selection, IME and accessibility.
/// </summary>
public sealed class ForgeComposerDocument : DocumentState
{
    private const int MaxUndo = 500;
    private const long MaxUndoBytes = 16L * 1024 * 1024;

    private char[] _text;
    private int _length;
    private string? _value;
    private int _valueVersion = -1;

    private int[] _blockEnds = new int[8];
    private int _blockCount;

    private readonly List<UndoSnapshot> _undo = new();
    private readonly List<UndoSnapshot> _redo = new();
    private long _undoBytes;
    private EditCoalesce _coalesce;
    private bool _undoing;

    private int _highlightVersion = -1;
    private IReadOnlyList<TemplateSlotSegment>? _slotSegments;
    private byte[] _styles = new byte[64];

    private enum EditCoalesce : byte
    {
        None,
        Typing,
        Backward,
        Forward,
    }

    private readonly record struct UndoSnapshot(
        string Removed,
        string Inserted,
        int CaretBefore,
        int AnchorBefore,
        int CaretAfter,
        int AnchorAfter,
        EditCoalesce Kind,
        int Pos)
    {
        public long Bytes => ((long)Removed.Length + Inserted.Length) * sizeof(char) + 64;
    }

    public ForgeComposerDocument(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _text = new char[Math.Max(16, capacity)];
        RebuildBlocks();
    }

    /// <summary>Called before typed text replaces the selection; the old slot picker marks a slot edited this way.</summary>
    public Action<int, int, string>? TypedOverSelection { get; set; }

    public override ReadOnlySpan<char> Text => _text.AsSpan(0, _length);

    /// <summary>The text as a cached string, rebuilt once per text version (reading it on a steady render allocates nothing).</summary>
    public string Value
    {
        get
        {
            if (_value is null || _valueVersion != TextVersion)
            {
                _value = _length == 0 ? string.Empty : new string(Text);
                _valueVersion = TextVersion;
            }

            return _value;
        }
    }

    public override int Length => _length;

    public override int BlockCount => _blockCount;

    public override int BlockStart(int block) => block <= 0 ? 0 : _blockEnds[block - 1] + 1;

    public override int BlockEnd(int block) => _blockEnds[block];

    /// <summary>Replaces everything, puts the caret at the end and clears undo history, matching TextEditor.SetText.</summary>
    public void SetText(ReadOnlySpan<char> text)
    {
        Span<char> normalized = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        text.CopyTo(normalized);
        int length = TextEditor.NormalizeNewlines(normalized);
        EnsureCapacity(length);
        normalized[..length].CopyTo(_text);
        _length = length;
        RebuildBlocks();
        _undo.Clear();
        _redo.Clear();
        _undoBytes = 0;
        _coalesce = EditCoalesce.None;
        Caret = Anchor = _length;
        if (!Preedit.IsEmpty)
        {
            SetPreedit(default, 0);
        }

        _value = null;
        OnMoved();
        TextChanged();
    }

    /// <summary>
    /// Removes the selected text as soon as an IME composition starts over it, so the preedit takes its place
    /// immediately instead of waiting for the commit. CushtyUI's <see cref="DocumentState.SetPreedit"/> leaves the
    /// selection in the text until the committed input replaces it.
    /// </summary>
    public void DeleteSelectionForPreedit()
    {
        if (!Preedit.IsEmpty && HasSelection)
        {
            DeleteBackward();
        }
    }

    /// <summary>
    /// Puts <paramref name="insert"/> in place of <paramref name="removeLength"/> characters from
    /// <paramref name="start"/> and selects from <paramref name="selectionStart"/> to <paramref name="selectionEnd"/>.
    /// </summary>
    public bool Replace(int start, int removeLength, ReadOnlySpan<char> insert, int selectionStart, int selectionEnd)
    {
        start = Math.Clamp(start, 0, _length);
        removeLength = Math.Clamp(removeLength, 0, _length - start);
        Span<char> normalized = insert.Length <= 256 ? stackalloc char[insert.Length] : new char[insert.Length];
        insert.CopyTo(normalized);
        int insertedLength = TextEditor.NormalizeNewlines(normalized);
        var normalizedSpan = normalized[..insertedLength];
        if (removeLength == 0 && insertedLength == 0)
        {
            var nextAnchor = Math.Clamp(selectionStart, 0, _length);
            var nextCaret = Math.Clamp(selectionEnd, 0, _length);
            if (Anchor == nextAnchor && Caret == nextCaret)
            {
                return false;
            }

            Anchor = nextAnchor;
            Caret = nextCaret;
            OnMoved();
            Changed();
            return false;
        }

        var caretBefore = Caret;
        var anchorBefore = Anchor;
        var removed = removeLength > 0 ? new string(_text.AsSpan(start, removeLength)) : string.Empty;
        var inserted = insertedLength > 0 ? new string(normalizedSpan) : string.Empty;
        ApplySplice(start, removeLength, normalizedSpan, selectionStart, selectionEnd);
        RecordUndo(removed, inserted, caretBefore, anchorBefore, EditCoalesce.None, start);
        return true;
    }

    public override void Insert(ReadOnlySpan<char> text)
    {
        Span<char> normalized = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        text.CopyTo(normalized);
        int insertedLength = TextEditor.NormalizeNewlines(normalized);
        var normalizedSpan = normalized[..insertedLength];
        int start = SelectionStart;
        int end = SelectionEnd;
        if (TypedOverSelection is { } observer && end > start)
        {
            observer(start, end, new string(normalizedSpan));
        }

        int removed = end - start;
        if (normalizedSpan.IsEmpty && removed == 0)
        {
            return;
        }

        var caretBefore = Caret;
        var anchorBefore = Anchor;
        bool startsWord = normalizedSpan.Length > 0
            && !char.IsWhiteSpace(normalizedSpan[0])
            && start > 0
            && start <= _length
            && char.IsWhiteSpace(_text[start - 1]);
        var removedText = removed > 0 ? new string(_text.AsSpan(start, removed)) : string.Empty;
        var insertedText = insertedLength > 0 ? new string(normalizedSpan) : string.Empty;
        ApplySplice(start, removed, normalizedSpan, start + insertedLength, start + insertedLength);
        RecordUndo(
            removedText,
            insertedText,
            caretBefore,
            anchorBefore,
            startsWord ? EditCoalesce.None : EditCoalesce.Typing,
            start);
    }

    public override void Paste(ReadOnlySpan<char> text)
    {
        Span<char> normalized = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        text.CopyTo(normalized);
        int insertedLength = TextEditor.NormalizeNewlines(normalized);
        var normalizedSpan = normalized[..insertedLength];
        int start = SelectionStart;
        int removed = SelectionEnd - start;
        if (normalizedSpan.IsEmpty && removed == 0)
        {
            return;
        }

        var caretBefore = Caret;
        var anchorBefore = Anchor;
        var removedText = removed > 0 ? new string(_text.AsSpan(start, removed)) : string.Empty;
        var insertedText = insertedLength > 0 ? new string(normalizedSpan) : string.Empty;
        ApplySplice(start, removed, normalizedSpan, start + insertedLength, start + insertedLength);
        RecordUndo(removedText, insertedText, caretBefore, anchorBefore, EditCoalesce.None, start);
    }

    public override void DeleteBackward(bool word = false)
    {
        if (HasSelection)
        {
            DeleteRange(SelectionStart, SelectionEnd - SelectionStart, EditCoalesce.None);
            return;
        }

        int from = word ? TextEditor.WordStart(Text, Caret) : TextEditor.PreviousStop(Text, Caret);
        if (from == Caret)
        {
            return;
        }

        DeleteRange(from, Caret - from, word ? EditCoalesce.None : EditCoalesce.Backward);
    }

    public override void DeleteForward(bool word = false)
    {
        if (HasSelection)
        {
            DeleteRange(SelectionStart, SelectionEnd - SelectionStart, EditCoalesce.None);
            return;
        }

        int to = word ? TextEditor.WordRight(Text, Caret) : TextEditor.NextStop(Text, Caret);
        if (to == Caret)
        {
            return;
        }

        DeleteRange(Caret, to - Caret, word ? EditCoalesce.None : EditCoalesce.Forward);
    }

    private void DeleteRange(int start, int removeLength, EditCoalesce kind)
    {
        if (removeLength <= 0)
        {
            return;
        }

        var caretBefore = Caret;
        var anchorBefore = Anchor;
        var removedText = new string(_text.AsSpan(start, removeLength));
        ApplySplice(start, removeLength, default, start, start);
        RecordUndo(removedText, string.Empty, caretBefore, anchorBefore, kind, start);
    }

    private void ApplySplice(int start, int removeLength, ReadOnlySpan<char> insert, int selectionStart, int selectionEnd)
    {
        Splice(start, removeLength, insert);
        Anchor = Math.Clamp(selectionStart, 0, _length);
        Caret = Math.Clamp(selectionEnd, 0, _length);
        _coalesce = EditCoalesce.None;
        _value = null;
        TextChanged();
    }

    private void RecordUndo(
        string removed,
        string inserted,
        int caretBefore,
        int anchorBefore,
        EditCoalesce kind,
        int pos)
    {
        if (_undoing)
        {
            return;
        }

        _redo.Clear();
        if (kind != EditCoalesce.None && _coalesce == kind && _undo.Count > 0)
        {
            var top = _undo[^1];
            if (top.Kind == kind
                && top.Kind switch
                {
                    EditCoalesce.Typing => removed.Length == 0
                        && top.Pos + top.Inserted.Length == pos
                        && inserted.Length > 0,
                    EditCoalesce.Backward => inserted.Length == 0
                        && removed.Length > 0
                        && pos + removed.Length == top.Pos,
                    EditCoalesce.Forward => inserted.Length == 0
                        && removed.Length > 0
                        && pos == top.Pos,
                    _ => false,
                })
            {
                var mergedRemoved = kind switch
                {
                    EditCoalesce.Backward => string.Concat(removed, top.Removed),
                    EditCoalesce.Forward => string.Concat(top.Removed, removed),
                    _ => top.Removed,
                };
                var mergedInserted = kind == EditCoalesce.Typing ? string.Concat(top.Inserted, inserted) : top.Inserted;
                var merged = top with
                {
                    Removed = mergedRemoved,
                    Inserted = mergedInserted,
                    CaretAfter = Caret,
                    AnchorAfter = Anchor,
                    Pos = kind == EditCoalesce.Backward ? pos : top.Pos,
                };
                _undo[^1] = merged;
                _undoBytes += merged.Bytes - top.Bytes;
                TrimUndoBudget();
                _coalesce = kind;
                return;
            }
        }

        var entry = new UndoSnapshot(
            removed,
            inserted,
            caretBefore,
            anchorBefore,
            Caret,
            Anchor,
            kind,
            pos);
        _undo.Add(entry);
        _undoBytes += entry.Bytes;
        TrimUndoBudget();
        _coalesce = kind;
    }

    private void TrimUndoBudget()
    {
        while (_undo.Count > 1 && (_undo.Count > MaxUndo || _undoBytes > MaxUndoBytes))
        {
            _undoBytes -= _undo[0].Bytes;
            _undo.RemoveAt(0);
        }

        if (_undo.Count == 1 && (_undo.Count > MaxUndo || _undoBytes > MaxUndoBytes))
        {
            _undoBytes -= _undo[0].Bytes;
            _undo.Clear();
        }
    }

    private void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        var index = _undo.Count - 1;
        var entry = _undo[index];
        _undo.RemoveAt(index);
        _undoBytes -= entry.Bytes;
        RestoreDelta(entry.Pos, entry.Inserted.Length, entry.Removed.AsSpan(), entry.CaretBefore, entry.AnchorBefore);
        _redo.Add(entry);
    }

    private void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        var index = _redo.Count - 1;
        var entry = _redo[index];
        _redo.RemoveAt(index);
        RestoreDelta(entry.Pos, entry.Removed.Length, entry.Inserted.AsSpan(), entry.CaretAfter, entry.AnchorAfter);
        _undo.Add(entry);
        _undoBytes += entry.Bytes;
    }

    private void RestoreDelta(int pos, int removeLength, ReadOnlySpan<char> insert, int caret, int anchor)
    {
        _undoing = true;
        try
        {
            Splice(pos, removeLength, insert);
            RebuildBlocks();
            _value = null;
            _coalesce = EditCoalesce.None;
            Caret = Math.Clamp(caret, 0, _length);
            Anchor = Math.Clamp(anchor, 0, _length);
            OnMoved();
            TextChanged();
        }
        finally
        {
            _undoing = false;
        }
    }

    private void Splice(int start, int removeLength, ReadOnlySpan<char> insert)
    {
        bool structural = _text.AsSpan(start, removeLength).Contains('\n') || insert.Contains('\n');
        EnsureCapacity(_length - removeLength + insert.Length);
        int tail = _length - (start + removeLength);
        if (tail > 0)
        {
            Array.Copy(_text, start + removeLength, _text, start + insert.Length, tail);
        }

        if (insert.Length > 0)
        {
            insert.CopyTo(_text.AsSpan(start));
        }

        int delta = insert.Length - removeLength;
        _length += delta;
        if (structural)
        {
            RebuildBlocks();
        }
        else if (delta != 0)
        {
            for (var block = 0; block < _blockCount; block++)
            {
                if (_blockEnds[block] >= start + removeLength)
                {
                    _blockEnds[block] += delta;
                }
            }
        }
    }

    private void RebuildBlocks()
    {
        _blockCount = 0;
        for (var i = 0; i < _length; i++)
        {
            if (_text[i] != BlockSeparator)
            {
                continue;
            }

            if (_blockCount == _blockEnds.Length)
            {
                Array.Resize(ref _blockEnds, _blockCount * 2);
            }

            _blockEnds[_blockCount++] = i;
        }

        if (_blockCount == _blockEnds.Length)
        {
            Array.Resize(ref _blockEnds, _blockCount * 2);
        }

        _blockEnds[_blockCount++] = _length;
    }

    private void EnsureCapacity(int required)
    {
        if (_text.Length >= required)
        {
            return;
        }

        Array.Resize(ref _text, Math.Max(required, _text.Length * 2));
    }

    protected override void OnMoved()
    {
        _coalesce = EditCoalesce.None;
    }

    protected override bool OnKey(int key, KeyModifiers modifiers)
    {
        bool ctrl = (modifiers & (KeyModifiers.Ctrl | KeyModifiers.Meta)) != 0;
        bool alt = (modifiers & KeyModifiers.Alt) != 0;
        if (!ctrl || alt)
        {
            return false;
        }

        bool shift = (modifiers & KeyModifiers.Shift) != 0;
        if (key == 'z' && !shift)
        {
            Undo();
            return true;
        }

        if (key == 'y' || key == 'z')
        {
            Redo();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Rebuilds the per-character visual style cache (live Markdown ranges over template slot backgrounds) when the text
    /// version or slot segment list changed. A steady render only compares two references and allocates nothing.
    /// </summary>
    public void PrepareHighlight(IReadOnlyList<TemplateSlotSegment>? segments)
    {
        if (_highlightVersion == TextVersion && ReferenceEquals(_slotSegments, segments))
        {
            return;
        }

        _highlightVersion = TextVersion;
        _slotSegments = segments;
        if (_styles.Length < Math.Max(1, _length))
        {
            _styles = new byte[Math.Max(Math.Max(1, _length), _styles.Length * 2)];
        }

        Array.Clear(_styles, 0, _length);
        if (_length == 0)
        {
            return;
        }

        var text = Value;
        var spans = ForgeComposerMarkdownLive.Analyze(text);
        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            var kind = span.Kind switch
            {
                ForgeComposerMarkdownKind.Bullet => (byte)1,
                ForgeComposerMarkdownKind.BoldMarker => (byte)2,
                ForgeComposerMarkdownKind.BoldText => (byte)3,
                ForgeComposerMarkdownKind.Ordered => (byte)4,
                _ => (byte)0,
            };
            var end = Math.Min(_length, span.Start + span.Length);
            for (var at = Math.Max(0, span.Start); at < end; at++)
            {
                _styles[at] = (byte)((_styles[at] & ~0x07) | kind);
            }
        }

        if (segments is not { Count: > 0 })
        {
            return;
        }

        var offset = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var length = segment.Text.Length;
            var state = segment.State switch
            {
                TemplateSlotVisualState.Active => (byte)3,
                TemplateSlotVisualState.Filled => (byte)2,
                TemplateSlotVisualState.Unfilled => (byte)1,
                _ => (byte)0,
            };
            if (state != 0)
            {
                var start = Math.Clamp(offset, 0, _length);
                var end = Math.Clamp(offset + length, 0, _length);
                for (var at = start; at < end; at++)
                {
                    _styles[at] = (byte)((_styles[at] & 0x07) | (state << 3));
                }
            }

            offset += length;
        }
    }

    internal byte StyleAt(int index) => _styles[index];

    internal int SlotVisualStateAt(int position)
    {
        if (_slotSegments is not { Count: > 0 } segments)
        {
            return 0;
        }

        var offset = 0;
        var found = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var start = offset;
            var end = offset + segment.Text.Length;
            offset = end;
            if (segment.State == TemplateSlotVisualState.Plain || position < start || position > end)
            {
                continue;
            }

            var state = segment.State switch
            {
                TemplateSlotVisualState.Active => 3,
                TemplateSlotVisualState.Filled => 2,
                TemplateSlotVisualState.Unfilled => 1,
                _ => 0,
            };
            if (state == 3)
            {
                return 3;
            }

            if (found == 0)
            {
                found = state;
            }
        }

        return found;
    }
}
