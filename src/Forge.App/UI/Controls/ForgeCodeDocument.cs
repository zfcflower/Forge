using System.Text;
using CushtyUI;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Editor.Folding;

namespace Forge.App.UI.Controls;

/// <summary>
/// Editable code document for <see cref="ForgeCodeDiffView"/>: one block per line, allocation-free typing and undo
/// through a character arena, search/document-highlight ranges, and fold state (ranges plus collapsed lines) that the
/// custom line renderer and caret navigation share.
/// </summary>
public sealed class ForgeCodeDocument : DocumentState
{
    public const int MaxUndo = 500;

    private struct Edit
    {
        public int Pos;
        public int RemovedStart, RemovedLength;
        public int InsertedStart, InsertedLength;
        public int CaretBefore, AnchorBefore;
        public int CaretAfter, AnchorAfter;
        public bool Typing;
        public bool Deleting;
    }

    private const int FirstEdits = 32;
    private const int FirstUndoChars = 256;

    private char[] _text;
    private int _length;
    private string? _value;
    private int _valueVersion = -1;

    private int[] _blockEnds = new int[8];
    private int _blockCount;
    private long[] _blockKeys = new long[8];

    private Edit[] _edits = [];
    private int _editCount, _undone;
    private char[] _undoChars = [];
    private int _undoTop;
    private bool _coalesce;

    private IReadOnlyList<TextMatch>? _highlights;
    private int _highlightCurrent = -1;
    private int _highlightVersion;

    private int[] _foldStarts = [];
    private int[] _foldEnds = [];
    private bool[] _foldCollapsed = [];
    private int _foldCount;
    private bool _foldingEnabled;
    private bool[] _hiddenLines = [];
    private int[] _foldAtLine = [];
    private bool _anyCollapsed;

    private List<TextMatch>? _linkRanges;
    private int _linkRangesVersion = -1;
    private int _bracketPairVersion = -1;
    private ForgeCodeLanguage _bracketPairLanguage;
    private int _bracketPairCount;
    private int[] _bracketPairOpens = [];
    private int[] _bracketPairCloses = [];
    private int[] _bracketPairParents = [];
    private int _bracketScanCount;
    private int[] _bracketScanOpens = new int[16];
    private int[] _bracketScanCloses = new int[16];
    private int[] _bracketScanParents = new int[16];
    private int[] _bracketScanStack = new int[16];
    private int[] _bracketScanMap = [];

    public ForgeCodeDocument(int capacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _text = new char[Math.Max(16, capacity)];
        for (var i = 0; i < _blockKeys.Length; i++)
        {
            _blockKeys[i] = i + 1;
        }

        RebuildBlocks();
    }

    /// <summary>The syntax used to skip strings and comments while pairing brackets.</summary>
    public ForgeCodeLanguage Language { get; set; }

    /// <summary>Routes a key chord through the effective keyboard map before the editor's built-in handling; true consumes it.</summary>
    public Func<int, KeyModifiers, bool>? KeymapHandler { get; set; }

    /// <summary>Typing, pasting, deleting and undo/redo are ignored while set; moving, selecting and copying still work.</summary>
    public bool IsReadOnly { get; set; }

    /// <summary>A completion list is open for the text at the caret; completion navigation keys are routed to the app.</summary>
    public bool Suggesting { get; set; }

    /// <summary>Width of one indentation level, matching the editor preference.</summary>
    public int IndentationSize { get; set; } = 4;

    /// <summary>Whether Tab and smart indentation insert spaces rather than tabs.</summary>
    public bool TabsToSpaces { get; set; } = true;

    /// <summary>Whether Enter uses C# brace-aware indentation instead of copying the previous line's indentation.</summary>
    public bool UseCSharpIndentation { get; set; }

    /// <summary>Whether links in the text are marked and Ctrl/Cmd+click follows them.</summary>
    public bool HyperlinksEnabled { get; set; } = true;

    /// <summary>Opens a followed link; returns true when the host accepted it.</summary>
    public Func<string, bool>? OpenHyperlink { get; set; }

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

    public int LineCount => _blockCount;

    internal ReadOnlySpan<long> BlockKeys
    {
        get
        {
            if (_blockKeys.Length < _blockCount)
            {
                var old = _blockKeys.Length;
                _blockKeys = new long[Math.Max(_blockCount, Math.Max(8, old * 2))];
                for (var i = old; i < _blockKeys.Length; i++)
                {
                    _blockKeys[i] = i + 1;
                }
            }

            return _blockKeys.AsSpan(0, _blockCount);
        }
    }

    /// <summary>Replaces everything, puts the caret at the end and clears undo history, matching TextEditor.SetText.</summary>
    public void SetText(ReadOnlySpan<char> text)
    {
        if (IsReadOnly)
        {
            return;
        }

        EnsureCapacity(text.Length);
        text.CopyTo(_text);
        _length = text.Length;
        RebuildBlocks();
        _editCount = _undone = _undoTop = 0;
        _coalesce = false;
        Caret = Anchor = _length;
        if (!Preedit.IsEmpty)
        {
            SetPreedit(default, 0);
        }

        _value = null;
        OnMoved();
        ClampFoldRanges();
        TextChanged();
    }

    /// <summary>Drops the text buffer, undo arena and per-file scan caches while a read-only tab is off screen.</summary>
    public void UnloadText()
    {
        _text = new char[16];
        _length = 0;
        _value = null;
        _valueVersion = -1;
        _edits = [];
        _editCount = _undone = _undoTop = 0;
        _undoChars = [];
        _coalesce = false;
        _highlights = null;
        _highlightCurrent = -1;
        _highlightVersion = 0;
        _linkRanges = null;
        _linkRangesVersion = -1;
        _bracketPairVersion = -1;
        _bracketPairCount = 0;
        _bracketPairOpens = [];
        _bracketPairCloses = [];
        _bracketPairParents = [];
        _bracketScanCount = 0;
        _bracketScanOpens = new int[16];
        _bracketScanCloses = new int[16];
        _bracketScanParents = new int[16];
        _bracketScanStack = new int[16];
        _bracketScanMap = [];
        _foldStarts = [];
        _foldEnds = [];
        _foldCollapsed = [];
        _foldCount = 0;
        _foldingEnabled = false;
        _hiddenLines = [];
        _foldAtLine = [];
        _anyCollapsed = false;
        RebuildBlocks();
        Caret = Anchor = 0;
        if (!Preedit.IsEmpty)
        {
            SetPreedit(default, 0);
        }

        OnMoved();
        TextChanged();
    }

    /// <summary>
    /// Puts <paramref name="insert"/> in place of <paramref name="removeLength"/> characters from
    /// <paramref name="start"/> and selects from <paramref name="selectionStart"/> to <paramref name="selectionEnd"/>.
    /// </summary>
    public bool Replace(int start, int removeLength, ReadOnlySpan<char> insert, int selectionStart, int selectionEnd)
    {
        if (IsReadOnly)
        {
            return false;
        }

        start = Math.Clamp(start, 0, _length);
        removeLength = Math.Clamp(removeLength, 0, _length - start);
        Span<char> normalizedBuffer = insert.Length <= 256 ? stackalloc char[insert.Length] : new char[insert.Length];
        insert.CopyTo(normalizedBuffer);
        int insertedLength = TextEditor.NormalizeNewlines(normalizedBuffer);
        var normalized = normalizedBuffer[..insertedLength];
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

        Record(start, removeLength, normalized, typing: false, deleting: false);
        Splice(start, removeLength, normalized);
        Caret = Math.Clamp(selectionEnd, 0, _length);
        Anchor = Math.Clamp(selectionStart, 0, _length);
        if (_editCount > 0)
        {
            ref Edit edit = ref _edits[_editCount - 1];
            edit.CaretAfter = Caret;
            edit.AnchorAfter = Anchor;
        }

        _coalesce = false;
        TextChanged();
        return true;
    }

    /// <summary>
    /// Replaces a range with <paramref name="insert"/> as written, without normalizing line endings, and clears any IME
    /// composition. Used by programmatic LSP edits so a CRLF document keeps its line endings.
    /// </summary>
    public bool ReplacePreservingNewlines(int start, int removeLength, ReadOnlySpan<char> insert, int selectionStart, int selectionEnd)
    {
        if (IsReadOnly)
        {
            return false;
        }

        if (!Preedit.IsEmpty)
        {
            SetPreedit(default, 0);
        }

        return ReplaceRaw(start, removeLength, insert, selectionStart, selectionEnd);
    }

    private bool ReplaceRaw(int start, int removeLength, ReadOnlySpan<char> insert, int selectionStart, int selectionEnd)
    {
        if (IsReadOnly)
        {
            return false;
        }

        start = Math.Clamp(start, 0, _length);
        removeLength = Math.Clamp(removeLength, 0, _length - start);
        if (removeLength == 0 && insert.IsEmpty)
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

        Record(start, removeLength, insert, typing: false, deleting: false);
        Splice(start, removeLength, insert);
        Caret = Math.Clamp(selectionEnd, 0, _length);
        Anchor = Math.Clamp(selectionStart, 0, _length);
        if (_editCount > 0)
        {
            ref Edit edit = ref _edits[_editCount - 1];
            edit.CaretAfter = Caret;
            edit.AnchorAfter = Anchor;
        }

        _coalesce = false;
        TextChanged();
        return true;
    }

    public override void Insert(ReadOnlySpan<char> text)
    {
        if (IsReadOnly)
        {
            return;
        }

        Span<char> normalizedBuffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        text.CopyTo(normalizedBuffer);
        int insertedLength = TextEditor.NormalizeNewlines(normalizedBuffer);
        var normalized = normalizedBuffer[..insertedLength];
        int start = SelectionStart;
        int end = SelectionEnd;
        int removed = end - start;
        if (normalized.IsEmpty && removed == 0)
        {
            return;
        }

        Record(start, removed, normalized, typing: removed == 0, deleting: false);
        Splice(start, removed, normalized);
        Caret = Anchor = start + insertedLength;
        TextChanged();
    }

    public override void Paste(ReadOnlySpan<char> text)
    {
        if (IsReadOnly)
        {
            return;
        }

        Span<char> normalizedBuffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        text.CopyTo(normalizedBuffer);
        int insertedLength = TextEditor.NormalizeNewlines(normalizedBuffer);
        var normalized = normalizedBuffer[..insertedLength];
        int start = SelectionStart;
        int removed = SelectionEnd - start;
        if (normalized.IsEmpty && removed == 0)
        {
            return;
        }

        Record(start, removed, normalized, typing: false, deleting: false);
        Splice(start, removed, normalized);
        Caret = Anchor = start + insertedLength;
        TextChanged();
    }

    public override void DeleteBackward(bool word = false)
    {
        if (IsReadOnly)
        {
            return;
        }

        if (HasSelection)
        {
            DeleteRange(SelectionStart, SelectionEnd - SelectionStart, typing: false, deleting: false, word);
            return;
        }

        int from = word ? TextEditor.WordStart(Text, Caret) : TextEditor.PreviousStop(Text, Caret);
        if (from == Caret)
        {
            return;
        }

        DeleteRange(from, Caret - from, typing: false, deleting: !word, word);
    }

    public override void DeleteForward(bool word = false)
    {
        if (IsReadOnly)
        {
            return;
        }

        if (HasSelection)
        {
            DeleteRange(SelectionStart, SelectionEnd - SelectionStart, typing: false, deleting: false, word);
            return;
        }

        int to = word ? TextEditor.WordRight(Text, Caret) : TextEditor.NextStop(Text, Caret);
        if (to == Caret)
        {
            return;
        }

        DeleteRange(Caret, to - Caret, typing: false, deleting: !word, word);
    }

    private void DeleteRange(int start, int removeLength, bool typing, bool deleting, bool word)
    {
        if (removeLength <= 0)
        {
            return;
        }

        Record(start, removeLength, default, typing, deleting);
        Splice(start, removeLength, default);
        Caret = Anchor = start;
        TextChanged();
    }

    /// <summary>
    /// Rebuilds the per-character search/document-highlight ranges shown behind the text. A steady render reads the
    /// same list and version and allocates nothing.
    /// </summary>
    public void SetHighlights(IReadOnlyList<TextMatch>? matches, int current, int version)
    {
        _highlights = matches;
        _highlightCurrent = current;
        _highlightVersion = version;
    }

    protected override int HighlightCount => _highlights?.Count ?? 0;

    protected override (int Start, int End) HighlightAt(int highlight)
    {
        var match = _highlights![highlight];
        return (match.Start, match.Start + match.Length);
    }

    protected override int StrongHighlight => _highlightCurrent;

    protected override int HighlightsVersion => _highlightVersion;

    // Folding ------------------------------------------------------------------------------------

    public bool FoldingEnabled => _foldingEnabled;

    public int FoldCount => _foldCount;

    public bool AnyCollapsed => _anyCollapsed;

    public FoldingRange FoldAt(int index) => new(_foldStarts[index], _foldEnds[index]);

    public bool IsFoldCollapsedAt(int index) => _foldCollapsed[index];

    public int FoldIndexStartingAt(int line)
    {
        if ((uint)line < (uint)_foldAtLine.Length)
        {
            var index = _foldAtLine[line];
            if (index >= 0 && index < _foldCount && _foldStarts[index] == line)
            {
                return index;
            }
        }

        return -1;
    }

    public bool IsLineHidden(int line) =>
        _anyCollapsed && (uint)line < (uint)_blockCount && (uint)line < (uint)_hiddenLines.Length && _hiddenLines[line];

    /// <summary>Number of visible lines before <paramref name="line"/> (collapsed sections count as hidden).</summary>
    public int VisibleLinesBefore(int line)
    {
        var end = Math.Clamp(line, 0, _blockCount);
        if (!_anyCollapsed || _hiddenLines.Length < _blockCount)
        {
            return end;
        }

        var visible = 0;
        for (var i = 0; i < end; i++)
        {
            if (!_hiddenLines[i])
            {
                visible++;
            }
        }

        return visible;
    }

    public void SetFoldingRanges(IReadOnlyList<FoldingRange>? ranges, bool enabled)
    {
        if (!enabled)
        {
            _foldingEnabled = false;
            _foldCount = 0;
            _anyCollapsed = false;
            RebuildFoldMap();
            return;
        }

        var previousStarts = _foldStarts.AsSpan(0, _foldCount).ToArray();
        var previousEnds = _foldEnds.AsSpan(0, _foldCount).ToArray();
        var previousCollapsed = _foldCollapsed.AsSpan(0, _foldCount).ToArray();

        var valid = new List<FoldingRange>(ranges?.Count ?? 0);
        if (ranges is not null)
        {
            for (var i = 0; i < ranges.Count; i++)
            {
                var range = ranges[i];
                if (range.IsValid && range.StartLine >= 0 && range.EndLine < _blockCount && range.StartLine < _blockCount)
                {
                    valid.Add(range);
                }
            }
        }

        valid.Sort(static (a, b) => a.StartLine != b.StartLine
            ? a.StartLine.CompareTo(b.StartLine)
            : b.EndLine.CompareTo(a.EndLine));

        if (_foldStarts.Length < valid.Count)
        {
            var size = Math.Max(8, Math.Max(valid.Count, _foldStarts.Length * 2));
            _foldStarts = new int[size];
            _foldEnds = new int[size];
            _foldCollapsed = new bool[size];
        }

        _foldCount = 0;
        var lastStart = -1;
        for (var i = 0; i < valid.Count; i++)
        {
            var range = valid[i];
            if (range.StartLine == lastStart)
            {
                continue;
            }

            lastStart = range.StartLine;
            var collapsed = false;
            for (var j = 0; j < previousStarts.Length; j++)
            {
                if (previousStarts[j] == range.StartLine && previousCollapsed[j])
                {
                    collapsed = true;
                    break;
                }
            }

            _foldStarts[_foldCount] = range.StartLine;
            _foldEnds[_foldCount] = range.EndLine;
            _foldCollapsed[_foldCount] = collapsed;
            _foldCount++;
        }

        _foldingEnabled = true;
        RebuildFoldMap();
        NormalizeCaretFromFolds();
    }

    public void ToggleFoldAt(int index)
    {
        if ((uint)index >= (uint)_foldCount)
        {
            return;
        }

        _foldCollapsed[index] = !_foldCollapsed[index];
        if (_foldCollapsed[index])
        {
            var start = _foldStarts[index];
            var end = _foldEnds[index];
            var caretLine = BlockOf(Math.Clamp(Caret, 0, _length));
            if (caretLine > start && caretLine <= end)
            {
                MoveTo(BlockEnd(start));
            }
        }

        RebuildFoldMap();
    }

    public bool ToggleFoldAtCaret()
    {
        var offset = Math.Clamp(Caret, 0, _length);
        var best = -1;
        var bestSpan = int.MaxValue;
        for (var i = 0; i < _foldCount; i++)
        {
            var start = _foldStarts[i];
            var end = _foldEnds[i];
            if (start >= _blockCount || end >= _blockCount)
            {
                continue;
            }

            var startOffset = BlockEnd(start);
            var endOffset = BlockEnd(end);
            if (offset < startOffset || offset > endOffset)
            {
                continue;
            }

            var span = end - start;
            if (span < bestSpan)
            {
                best = i;
                bestSpan = span;
            }
        }

        if (best < 0)
        {
            return false;
        }

        ToggleFoldAt(best);
        return true;
    }

    public void FoldAll()
    {
        for (var i = 0; i < _foldCount; i++)
        {
            _foldCollapsed[i] = true;
        }

        RebuildFoldMap();
        NormalizeCaretFromFolds();
    }

    public void UnfoldAll()
    {
        for (var i = 0; i < _foldCount; i++)
        {
            _foldCollapsed[i] = false;
        }

        RebuildFoldMap();
    }

    public void UnfoldContaining(int line)
    {
        var changed = false;
        for (var i = 0; i < _foldCount; i++)
        {
            if (_foldCollapsed[i] && line > _foldStarts[i] && line <= _foldEnds[i])
            {
                _foldCollapsed[i] = false;
                changed = true;
            }
        }

        if (changed)
        {
            RebuildFoldMap();
        }
    }

    private void NormalizeCaretFromFolds()
    {
        for (var i = 0; i < _foldCount; i++)
        {
            if (!_foldCollapsed[i])
            {
                continue;
            }

            var start = _foldStarts[i];
            var end = _foldEnds[i];
            var caretLine = BlockOf(Math.Clamp(Caret, 0, _length));
            if (caretLine <= start || caretLine > end)
            {
                continue;
            }

            MoveTo(BlockEnd(start));
            return;
        }
    }

    private void RebuildFoldMap()
    {
        if (_foldCount == 0)
        {
            _anyCollapsed = false;
            return;
        }

        if (_hiddenLines.Length < _blockCount)
        {
            _hiddenLines = new bool[_blockCount];
            _foldAtLine = new int[_blockCount];
        }
        else
        {
            Array.Clear(_hiddenLines, 0, _blockCount);
            Array.Fill(_foldAtLine, -1, 0, _blockCount);
        }

        _anyCollapsed = false;
        for (var i = 0; i < _foldCount; i++)
        {
            var start = _foldStarts[i];
            var end = _foldEnds[i];
            if (start >= _blockCount || end >= _blockCount)
            {
                continue;
            }

            _foldAtLine[start] = i;
            if (!_foldCollapsed[i])
            {
                continue;
            }

            _anyCollapsed = true;
            for (var line = start + 1; line <= end; line++)
            {
                _hiddenLines[line] = true;
            }
        }
    }

    private void ClampFoldRanges()
    {
        if (_foldCount == 0)
        {
            _anyCollapsed = false;
            return;
        }

        var kept = 0;
        for (var i = 0; i < _foldCount; i++)
        {
            var start = _foldStarts[i];
            var end = Math.Min(_foldEnds[i], _blockCount - 1);
            if (start >= _blockCount || end <= start)
            {
                continue;
            }

            _foldStarts[kept] = start;
            _foldEnds[kept] = end;
            _foldCollapsed[kept] = _foldCollapsed[i];
            kept++;
        }

        _foldCount = kept;
        RebuildFoldMap();
    }

    // Undo ---------------------------------------------------------------------------------------

    private void Record(int start, int removeLength, ReadOnlySpan<char> insert, bool typing, bool deleting)
    {
        _editCount -= _undone;
        _undone = 0;
        if (_editCount > 0)
        {
            ref Edit last = ref _edits[_editCount - 1];
            bool atTop = last.InsertedStart + last.InsertedLength == _undoTop
                || last.RemovedStart + last.RemovedLength == _undoTop;
            if (_coalesce
                && typing
                && last.Typing
                && removeLength == 0
                && last.InsertedStart + last.InsertedLength == _undoTop
                && start == last.Pos + last.InsertedLength
                && !StartsWord(insert, start))
            {
                AppendUndo(insert);
                last.InsertedLength += insert.Length;
                _coalesce = true;
                return;
            }

            if (_coalesce && deleting && last.Deleting && last.InsertedLength == 0 && atTop)
            {
                if (start + removeLength == last.Pos)
                {
                    EnsureUndo(removeLength);
                    Array.Copy(_undoChars, last.RemovedStart, _undoChars, last.RemovedStart + removeLength, last.RemovedLength);
                    _text.AsSpan(start, removeLength).CopyTo(_undoChars.AsSpan(last.RemovedStart));
                    _undoTop += removeLength;
                    last.RemovedLength += removeLength;
                    last.Pos = start;
                    return;
                }

                if (start == last.Pos)
                {
                    AppendUndo(_text.AsSpan(start, removeLength));
                    last.RemovedLength += removeLength;
                    return;
                }
            }
        }

        if (_editCount == _edits.Length)
        {
            if (_editCount >= MaxUndo)
            {
                DropOldest(_editCount / 2);
            }
            else
            {
                Array.Resize(ref _edits, Math.Max(FirstEdits, _edits.Length * 2));
            }
        }

        EnsureUndo(removeLength + insert.Length);
        ref Edit edit = ref _edits[_editCount++];
        edit.Pos = start;
        edit.CaretBefore = Caret;
        edit.AnchorBefore = Anchor;
        edit.CaretAfter = edit.AnchorAfter = -1;
        edit.Typing = typing;
        edit.Deleting = deleting;
        edit.RemovedStart = _undoTop;
        edit.RemovedLength = removeLength;
        AppendUndo(_text.AsSpan(start, removeLength));
        edit.InsertedStart = _undoTop;
        edit.InsertedLength = insert.Length;
        AppendUndo(insert);
        _coalesce = typing || deleting;
    }

    private bool StartsWord(ReadOnlySpan<char> insert, int at) =>
        insert.Length > 0 && !char.IsWhiteSpace(insert[0]) && at > 0 && char.IsWhiteSpace(_text[at - 1]);

    private void AppendUndo(ReadOnlySpan<char> chars)
    {
        EnsureUndo(chars.Length);
        chars.CopyTo(_undoChars.AsSpan(_undoTop));
        _undoTop += chars.Length;
    }

    private void EnsureUndo(int extra)
    {
        if (_undoTop + extra <= _undoChars.Length)
        {
            return;
        }

        Compact();
        if (_undoTop + extra > _undoChars.Length)
        {
            Array.Resize(ref _undoChars, Math.Max(Math.Max(FirstUndoChars, _undoChars.Length * 2), _undoTop + extra));
        }
    }

    private void Compact()
    {
        var top = 0;
        for (var i = 0; i < _editCount; i++)
        {
            ref Edit edit = ref _edits[i];
            Array.Copy(_undoChars, edit.RemovedStart, _undoChars, top, edit.RemovedLength);
            edit.RemovedStart = top;
            top += edit.RemovedLength;
            Array.Copy(_undoChars, edit.InsertedStart, _undoChars, top, edit.InsertedLength);
            edit.InsertedStart = top;
            top += edit.InsertedLength;
        }

        _undoTop = top;
    }

    public void TrimUndoBuffer()
    {
        if (_editCount == 0 && _undone == 0)
        {
            _edits = [];
            _undoChars = [];
            _undoTop = 0;
        }
        else if (_undoChars.Length > 4096 && _undoTop * 4 < _undoChars.Length)
        {
            Compact();
            Array.Resize(ref _undoChars, Math.Max(FirstUndoChars, _undoTop * 2));
        }
    }

    private void DropOldest(int count)
    {
        Array.Copy(_edits, count, _edits, 0, _editCount - count);
        _editCount -= count;
        Compact();
    }

    public bool Undo()
    {
        if (IsReadOnly || _editCount - _undone <= 0)
        {
            return false;
        }

        ref Edit edit = ref _edits[_editCount - _undone - 1];
        Splice(edit.Pos, edit.InsertedLength, _undoChars.AsSpan(edit.RemovedStart, edit.RemovedLength));
        Caret = Math.Clamp(edit.CaretBefore, 0, _length);
        Anchor = Math.Clamp(edit.AnchorBefore, 0, _length);
        _undone++;
        _coalesce = false;
        OnMoved();
        TextChanged();
        return true;
    }

    public bool Redo()
    {
        if (IsReadOnly || _undone <= 0)
        {
            return false;
        }

        ref Edit edit = ref _edits[_editCount - _undone];
        Splice(edit.Pos, edit.RemovedLength, _undoChars.AsSpan(edit.InsertedStart, edit.InsertedLength));
        var end = edit.Pos + edit.InsertedLength;
        Caret = Math.Clamp(edit.CaretAfter >= 0 ? edit.CaretAfter : end, 0, _length);
        Anchor = Math.Clamp(edit.AnchorAfter >= 0 ? edit.AnchorAfter : end, 0, _length);
        _undone--;
        _coalesce = false;
        OnMoved();
        TextChanged();
        return true;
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

        if (!insert.IsEmpty)
        {
            insert.CopyTo(_text.AsSpan(start));
        }

        _length += insert.Length - removeLength;
        _value = null;
        if (structural)
        {
            RebuildBlocks();
            ClampFoldRanges();
        }
        else if (insert.Length != removeLength)
        {
            var delta = insert.Length - removeLength;
            for (var block = 0; block < _blockCount; block++)
            {
                if (_blockEnds[block] >= start + removeLength)
                {
                    _blockEnds[block] += delta;
                }
            }
        }
    }

    protected override void OnMoved()
    {
        _coalesce = false;
    }

    protected override bool OnFollow(int index)
    {
        if (!HyperlinksEnabled || OpenHyperlink is null || !TryFindLink(index, out var start, out var end))
        {
            return false;
        }

        return OpenHyperlink(LinkAddress(start, end));
    }

    public override RichMark MarksAt(int index) =>
        HyperlinksEnabled && TryFindLink(index, out _, out _, includeEnd: false) ? RichMark.Link : RichMark.None;

    public override string? LinkAt(int index) =>
        HyperlinksEnabled && TryFindLink(index, out var start, out var end)
            ? LinkAddress(start, end)
            : null;

    private string LinkAddress(int start, int end)
    {
        var address = new string(Text.Slice(start, end - start));
        return address.AsSpan().Contains(':') ? address : "mailto:" + address;
    }

    public override (int Start, int End) LinkRange(int index) =>
        HyperlinksEnabled && TryFindLink(index, out var start, out var end) ? (start, end) : (index, index);

    private bool TryFindLink(int index, out int start, out int end, bool includeEnd = true)
    {
        EnsureLinkRanges();
        start = 0;
        end = 0;
        if (_linkRanges is not { Count: > 0 } links)
        {
            return false;
        }

        index = Math.Clamp(index, 0, _length);
        int lo = 0, hi = links.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (links[mid].Start <= index)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var candidate = lo - 1;
        if (candidate < 0)
        {
            return false;
        }

        var match = links[candidate];
        var linkEnd = match.Start + match.Length;
        if (index > linkEnd || (!includeEnd && index == linkEnd))
        {
            return false;
        }

        start = match.Start;
        end = match.Start + match.Length;
        return true;
    }

    private void EnsureLinkRanges()
    {
        if (_linkRangesVersion == TextVersion)
        {
            return;
        }

        _linkRanges ??= new List<TextMatch>();
        ForgeCodeLinks.Collect(Text, _linkRanges);
        _linkRangesVersion = TextVersion;
    }

    /// <summary>
    /// Finds the innermost <c>{ }</c> or <c>( )</c> pair that encloses the caret, ignoring brackets inside strings and
    /// comments. Matching pairs are built once per text version; every caret move is then a binary search over them
    /// instead of a rescan of the document.
    /// </summary>
    internal bool TryGetEnclosingBrackets(out int openOffset, out int closeOffset)
    {
        EnsureBracketPairs();
        var caret = Math.Clamp(Caret, 0, _length);
        int lo = 0, hi = _bracketPairCount;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_bracketPairOpens[mid] < caret)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var index = lo - 1;
        while (index >= 0 && _bracketPairCloses[index] < caret)
        {
            index = _bracketPairParents[index];
        }

        if (index >= 0 && _bracketPairOpens[index] < caret && caret <= _bracketPairCloses[index])
        {
            openOffset = _bracketPairOpens[index];
            closeOffset = _bracketPairCloses[index];
            return true;
        }

        openOffset = -1;
        closeOffset = -1;
        return false;
    }

    private void EnsureBracketPairs()
    {
        if (_bracketPairVersion == TextVersion && _bracketPairLanguage == Language)
        {
            return;
        }

        _bracketPairVersion = TextVersion;
        _bracketPairLanguage = Language;
        _bracketScanCount = 0;
        var stackDepth = 0;
        var text = _text.AsSpan(0, _length);
        var length = text.Length;
        var language = Language;
        var i = 0;
        while (i < length)
        {
            var c = text[i];
            if (language is ForgeCodeLanguage.Python or ForgeCodeLanguage.Shell)
            {
                if (c == '#' && (language == ForgeCodeLanguage.Python || IsShellCommentStart(text, i)))
                {
                    i++;
                    while (i < length && text[i] != '\n')
                    {
                        i++;
                    }

                    continue;
                }

                if (language == ForgeCodeLanguage.Python && (c is '"' or '\'') && i + 2 < length && text[i + 1] == c && text[i + 2] == c)
                {
                    i = SkipTripleQuoted(text, i, c);
                    continue;
                }
            }
            else if (language is not (ForgeCodeLanguage.Json or ForgeCodeLanguage.Xml) && c == '/' && i + 1 < length)
            {
                if (text[i + 1] == '/')
                {
                    i += 2;
                    while (i < length && text[i] != '\n')
                    {
                        i++;
                    }

                    continue;
                }

                if (text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < length && !(text[i] == '*' && text[i + 1] == '/'))
                    {
                        i++;
                    }

                    i = Math.Min(length, i + 2);
                    continue;
                }
            }

            if (language == ForgeCodeLanguage.CSharp)
            {
                if (c == '@' && i + 1 < length && (text[i + 1] == '"' || (text[i + 1] == '$' && i + 2 < length && text[i + 2] == '"')))
                {
                    i += text[i + 1] == '$' ? 2 : 1;
                    i = SkipVerbatimString(text, i);
                    continue;
                }

                if (c == '$' && i + 2 < length && text[i + 1] == '@' && text[i + 2] == '"')
                {
                    i += 2;
                    i = SkipVerbatimString(text, i);
                    continue;
                }
            }

            if (c == '`' && language == ForgeCodeLanguage.TypeScript)
            {
                i = SkipQuoted(text, i, '`', stopAtNewline: false);
                continue;
            }

            if (c is '"' or '\'')
            {
                var singleAllowed = language is ForgeCodeLanguage.CSharp or ForgeCodeLanguage.TypeScript or ForgeCodeLanguage.Python
                    or ForgeCodeLanguage.Shell or ForgeCodeLanguage.Css or ForgeCodeLanguage.Xml;
                if (c == '\'' && !singleAllowed)
                {
                    i++;
                    continue;
                }

                if (language == ForgeCodeLanguage.CSharp && c == '"')
                {
                    var quotes = 0;
                    while (i + quotes < length && text[i + quotes] == '"')
                    {
                        quotes++;
                    }

                    if (quotes >= 3)
                    {
                        i = SkipRawString(text, i, quotes);
                        continue;
                    }
                }

                i = language == ForgeCodeLanguage.Shell && c == '\''
                    ? SkipShellSingleQuoted(text, i)
                    : SkipQuoted(text, i, c, stopAtNewline: true);
                continue;
            }

            if (c is '{' or '(')
            {
                var parent = stackDepth > 0 ? _bracketScanStack[stackDepth - 1] : -1;
                if (_bracketScanCount == _bracketScanOpens.Length)
                {
                    var size = Math.Max(16, _bracketScanCount * 2);
                    Array.Resize(ref _bracketScanOpens, size);
                    Array.Resize(ref _bracketScanCloses, size);
                    Array.Resize(ref _bracketScanParents, size);
                }

                if (stackDepth == _bracketScanStack.Length)
                {
                    Array.Resize(ref _bracketScanStack, Math.Max(16, stackDepth * 2));
                }

                var index = _bracketScanCount++;
                _bracketScanOpens[index] = i;
                _bracketScanCloses[index] = -1;
                _bracketScanParents[index] = parent;
                _bracketScanStack[stackDepth++] = index;
            }
            else if ((c is '}' or ')') && stackDepth > 0)
            {
                var expected = c == '}' ? '{' : '(';
                var top = _bracketScanStack[stackDepth - 1];
                if (text[_bracketScanOpens[top]] == expected)
                {
                    _bracketScanCloses[top] = i;
                    stackDepth--;
                }
                else
                {
                    // Malformed code while editing: close the nearest matching opener and drop the unclosed brackets
                    // above it so one stray bracket cannot break every pair after it.
                    var match = stackDepth - 2;
                    while (match >= 0 && text[_bracketScanOpens[_bracketScanStack[match]]] != expected)
                    {
                        match--;
                    }

                    if (match >= 0)
                    {
                        var matched = _bracketScanStack[match];
                        _bracketScanCloses[matched] = i;
                        stackDepth = match;
                    }
                }
            }

            i++;
        }

        if (_bracketScanMap.Length < _bracketScanCount)
        {
            Array.Resize(ref _bracketScanMap, _bracketScanCount);
        }

        var count = 0;
        for (var p = 0; p < _bracketScanCount; p++)
        {
            if (_bracketScanCloses[p] >= 0)
            {
                _bracketScanMap[p] = count++;
            }
            else
            {
                _bracketScanMap[p] = -1;
            }
        }

        if (_bracketPairOpens.Length < count)
        {
            Array.Resize(ref _bracketPairOpens, count);
            Array.Resize(ref _bracketPairCloses, count);
            Array.Resize(ref _bracketPairParents, count);
        }

        for (var p = 0; p < _bracketScanCount; p++)
        {
            if (_bracketScanCloses[p] < 0)
            {
                continue;
            }

            var parent = _bracketScanParents[p];
            while (parent >= 0 && _bracketScanCloses[parent] < 0)
            {
                parent = _bracketScanParents[parent];
            }

            var dest = _bracketScanMap[p];
            _bracketPairOpens[dest] = _bracketScanOpens[p];
            _bracketPairCloses[dest] = _bracketScanCloses[p];
            _bracketPairParents[dest] = parent >= 0 ? _bracketScanMap[parent] : -1;
        }

        _bracketPairCount = count;
    }

    private static bool IsShellCommentStart(ReadOnlySpan<char> text, int index)
    {
        if (index == 0)
        {
            return true;
        }

        var previous = text[index - 1];
        return char.IsWhiteSpace(previous) || previous is ';' or '&' or '|' or '(' or ')';
    }

    private static int SkipQuoted(ReadOnlySpan<char> text, int index, char quote, bool stopAtNewline)
    {
        var length = text.Length;
        var i = index + 1;
        while (i < length)
        {
            var c = text[i];
            if (c == '\\')
            {
                i += 2;
                continue;
            }

            i++;
            if (c == quote || (stopAtNewline && c == '\n'))
            {
                break;
            }
        }

        return Math.Min(i, length);
    }

    private static int SkipShellSingleQuoted(ReadOnlySpan<char> text, int index)
    {
        var length = text.Length;
        var i = index + 1;
        while (i < length && text[i] != '\'')
        {
            i++;
        }

        return Math.Min(i + 1, length);
    }

    private static int SkipVerbatimString(ReadOnlySpan<char> text, int index)
    {
        var length = text.Length;
        var i = index + 1;
        while (i < length)
        {
            if (text[i] == '"')
            {
                if (i + 1 < length && text[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return length;
    }

    private static int SkipTripleQuoted(ReadOnlySpan<char> text, int index, char quote)
    {
        var length = text.Length;
        var i = index + 3;
        while (i < length)
        {
            if (text[i] == '\\')
            {
                i += 2;
                continue;
            }

            if (text[i] == quote && i + 2 < length && text[i + 1] == quote && text[i + 2] == quote)
            {
                return i + 3;
            }

            i++;
        }

        return length;
    }

    private static int SkipRawString(ReadOnlySpan<char> text, int index, int delimiterLength)
    {
        var length = text.Length;
        var i = index + delimiterLength;
        while (i < length)
        {
            if (text[i] != '"')
            {
                i++;
                continue;
            }

            var run = 0;
            while (i + run < length && text[i + run] == '"')
            {
                run++;
            }

            i += run;
            if (run >= delimiterLength)
            {
                return i;
            }
        }

        return length;
    }

    protected override bool OnKey(int key, KeyModifiers modifiers)
    {
        bool ctrl = (modifiers & (KeyModifiers.Ctrl | KeyModifiers.Meta)) != 0;
        bool alt = (modifiers & KeyModifiers.Alt) != 0;
        if (KeymapHandler is not null)
        {
            if (KeymapHandler(key, modifiers))
            {
                return true;
            }
        }
        else if (ctrl && !alt)
        {
            bool shift = (modifiers & KeyModifiers.Shift) != 0;
            if (key == 'z' && !shift)
            {
                if (!IsReadOnly)
                {
                    Undo();
                }

                return true;
            }

            if (key == 'y' || (key == 'z' && shift))
            {
                if (!IsReadOnly)
                {
                    Redo();
                }

                return true;
            }

            return false;
        }

        if (alt)
        {
            return false;
        }

        if (!IsReadOnly && key == Keys.Tab)
        {
            HandleTab((modifiers & KeyModifiers.Shift) != 0);
            return true;
        }

        if (!IsReadOnly && (key == Keys.Enter || key == Keys.KeypadEnter))
        {
            HandleEnter();
            return true;
        }

        if (!_anyCollapsed)
        {
            return false;
        }

        bool extend = (modifiers & KeyModifiers.Shift) != 0;
        if (key == Keys.Left || key == Keys.Right)
        {
            if (ctrl)
            {
                return false;
            }

            return SkipCollapsedHorizontally(key == Keys.Left, extend);
        }

        if (key == Keys.Up || key == Keys.Down)
        {
            return SkipCollapsedVertically(key == Keys.Up, extend);
        }

        return false;
    }

    private string IndentationUnit()
    {
        var size = Math.Clamp(IndentationSize, 1, 8);
        return TabsToSpaces ? new string(' ', size) : "\t";
    }

    private void HandleTab(bool shift)
    {
        if (IsReadOnly)
        {
            return;
        }

        var size = Math.Clamp(IndentationSize, 1, 8);
        if (shift)
        {
            UnindentLines();
            return;
        }

        var unit = IndentationUnit();
        if (HasSelection)
        {
            var start = SelectionStart;
            var end = SelectionEnd;
            var firstLine = BlockOf(start);
            var lastLine = BlockOf(end);
            if (lastLine > firstLine && end == BlockStart(lastLine))
            {
                lastLine--;
            }

            if (lastLine > firstLine)
            {
                IndentLines(firstLine, lastLine, unit);
                return;
            }

            var column = start - BlockStart(BlockOf(start));
            var indent = TabsToSpaces ? new string(' ', size - (column % size)) : "\t";
            Replace(start, end - start, indent, start + indent.Length, start + indent.Length);
            return;
        }

        var caretColumn = Caret - BlockStart(BlockOf(Caret));
        var caretIndent = TabsToSpaces ? new string(' ', size - (caretColumn % size)) : "\t";
        Replace(Caret, 0, caretIndent, Caret + caretIndent.Length, Caret + caretIndent.Length);
    }

    private void IndentLines(int firstLine, int lastLine, string unit)
    {
        var regionStart = BlockStart(firstLine);
        var regionEnd = BlockEnd(lastLine);
        var oldStart = SelectionStart;
        var oldEnd = SelectionEnd;
        var builder = new StringBuilder((regionEnd - regionStart) + (unit.Length * (lastLine - firstLine + 1)));
        for (var line = firstLine; line <= lastLine; line++)
        {
            var lineStart = BlockStart(line);
            var lineEnd = BlockEnd(line);
            builder.Append(unit);
            builder.Append(_text, lineStart, lineEnd - lineStart);
            if (line < lastLine)
            {
                var nextStart = BlockStart(line + 1);
                builder.Append(_text, lineEnd, nextStart - lineEnd);
            }
        }

        var newStart = oldStart + unit.Length;
        var newEnd = oldEnd;
        for (var line = firstLine; line <= lastLine; line++)
        {
            if (BlockStart(line) <= oldEnd)
            {
                newEnd += unit.Length;
            }
        }

        Replace(regionStart, regionEnd - regionStart, builder.ToString(), newStart, newEnd);
    }

    private void UnindentLines()
    {
        var size = Math.Clamp(IndentationSize, 1, 8);
        int firstLine;
        int lastLine;
        if (HasSelection)
        {
            firstLine = BlockOf(SelectionStart);
            lastLine = BlockOf(SelectionEnd);
            if (lastLine > firstLine && SelectionEnd == BlockStart(lastLine))
            {
                lastLine--;
            }
        }
        else
        {
            firstLine = lastLine = BlockOf(Caret);
        }

        var regionStart = BlockStart(firstLine);
        var regionEnd = BlockEnd(lastLine);
        var builder = new StringBuilder(regionEnd - regionStart);
        var removedBeforeStart = 0;
        var removedBeforeEnd = 0;
        var removedAny = false;
        for (var line = firstLine; line <= lastLine; line++)
        {
            var lineStart = BlockStart(line);
            var lineEnd = BlockEnd(line);
            var remove = 0;
            if (lineStart < lineEnd && _text[lineStart] == '\t')
            {
                remove = 1;
            }
            else
            {
                while (remove < size && lineStart + remove < lineEnd && _text[lineStart + remove] == ' ')
                {
                    remove++;
                }
            }

            if (remove > 0)
            {
                removedAny = true;
                removedBeforeStart += Math.Min(remove, Math.Max(0, SelectionStart - lineStart));
                removedBeforeEnd += Math.Min(remove, Math.Max(0, SelectionEnd - lineStart));
            }

            builder.Append(_text, lineStart + remove, lineEnd - lineStart - remove);
            if (line < lastLine)
            {
                var nextStart = BlockStart(line + 1);
                builder.Append(_text, lineEnd, nextStart - lineEnd);
            }
        }

        if (!removedAny)
        {
            return;
        }

        Replace(
            regionStart,
            regionEnd - regionStart,
            builder.ToString(),
            SelectionStart - removedBeforeStart,
            SelectionEnd - removedBeforeEnd);
    }

    private void HandleEnter()
    {
        if (IsReadOnly)
        {
            return;
        }

        var start = SelectionStart;
        var end = SelectionEnd;
        var startLine = BlockOf(start);
        var endLine = BlockOf(end);
        var lineStart = BlockStart(startLine);
        var lineEnd = BlockEnd(endLine);
        if (start == end && start == lineEnd && endLine == startLine && lineEnd < _length &&
            _text[lineEnd] == '\n' && start > lineStart && _text[start - 1] == '\r')
        {
            // The caret at the end of a CRLF line sits between '\r' and '\n'; keep the line ending together.
            start--;
            end--;
        }

        var newline = NewLineForCaret();
        var prefix = new string(_text, lineStart, start - lineStart);
        var suffix = new string(_text, end, lineEnd - end);
        string newLineText;
        if (UseCSharpIndentation)
        {
            var carriageReturn = suffix.EndsWith('\r') ? "\r" : string.Empty;
            var suffixForReformatter = carriageReturn.Length == 0 ? suffix : suffix[..^1];
            var lines = new List<string>(startLine + 2);
            for (var line = 0; line < startLine; line++)
            {
                var ls = BlockStart(line);
                var le = BlockEnd(line);
                lines.Add(StripCarriageReturn(new string(_text, ls, le - ls)));
            }

            lines.Add(StripCarriageReturn(prefix));
            lines.Add(suffixForReformatter);
            newLineText = ForgeCSharpIndentation.IndentNewLine(lines, startLine + 1, IndentationUnit()) + carriageReturn;
        }
        else
        {
            var leadingEnd = lineStart;
            var limit = Math.Min(start, BlockEnd(startLine));
            while (leadingEnd < limit && (_text[leadingEnd] == ' ' || _text[leadingEnd] == '\t'))
            {
                leadingEnd++;
            }

            var baseIndent = new string(_text, lineStart, leadingEnd - lineStart);
            newLineText = baseIndent + suffix.TrimStart(' ', '\t');
        }

        var caretOffset = UseCSharpIndentation
            ? (string.Equals(newLineText, suffix, StringComparison.Ordinal) ? 0 : LeadingWhitespaceLength(newLineText))
            : LeadingWhitespaceLength(newLineText);
        var insert = newline + newLineText;
        var newLineStart = start + newline.Length;
        ReplaceRaw(start, lineEnd - start, insert, newLineStart + caretOffset, newLineStart + caretOffset);
    }

    private string NewLineForCaret()
    {
        var line = BlockOf(Math.Clamp(Caret, 0, _length));
        var delimiterLine = Math.Min(line, _blockCount - 2);
        if (delimiterLine < 0)
        {
            return "\n";
        }

        var newlineIndex = BlockEnd(delimiterLine);
        return newlineIndex > 0 && _text[newlineIndex - 1] == '\r' ? "\r\n" : "\n";
    }

    private static string StripCarriageReturn(string line) =>
        line.EndsWith('\r') ? line[..^1] : line;

    private static int LeadingWhitespaceLength(string line)
    {
        var length = 0;
        while (length < line.Length && (line[length] == ' ' || line[length] == '\t'))
        {
            length++;
        }

        return length;
    }

    private bool SkipCollapsedVertically(bool up, bool extend)
    {
        var block = BlockOf(Math.Clamp(Caret, 0, _length));
        var step = up ? -1 : 1;
        var next = block + step;
        if (next < 0 || next >= _blockCount)
        {
            return false;
        }

        if (!IsLineHidden(next))
        {
            return false;
        }

        while (next >= 0 && next < _blockCount && IsLineHidden(next))
        {
            next += step;
        }

        if (next < 0)
        {
            MoveTo(0, extend);
            return true;
        }

        if (next >= _blockCount)
        {
            MoveTo(_length, extend);
            return true;
        }

        var column = Math.Clamp(Caret - BlockStart(block), 0, _length);
        var targetStart = BlockStart(next);
        var targetLength = BlockEnd(next) - targetStart;
        MoveTo(targetStart + Math.Min(column, targetLength), extend);
        return true;
    }

    private bool SkipCollapsedHorizontally(bool left, bool extend)
    {
        if (!extend && HasSelection)
        {
            return false;
        }

        var block = BlockOf(Math.Clamp(Caret, 0, _length));
        if (!left)
        {
            if (Caret != BlockEnd(block) || block + 1 >= _blockCount || !IsLineHidden(block + 1))
            {
                return false;
            }

            var next = block + 1;
            while (next < _blockCount && IsLineHidden(next))
            {
                next++;
            }

            MoveTo(next >= _blockCount ? _length : BlockStart(next), extend);
            return true;
        }

        if (Caret != BlockStart(block) || block == 0 || !IsLineHidden(block - 1))
        {
            return false;
        }

        var previous = block - 1;
        while (previous > 0 && IsLineHidden(previous))
        {
            previous--;
        }

        MoveTo(BlockEnd(previous), extend);
        return true;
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
                Array.Resize(ref _blockEnds, Math.Max(4, _blockCount * 2));
            }

            _blockEnds[_blockCount++] = i;
        }

        if (_blockCount == _blockEnds.Length)
        {
            Array.Resize(ref _blockEnds, Math.Max(4, _blockCount * 2));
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
}
