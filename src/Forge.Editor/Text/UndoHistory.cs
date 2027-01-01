namespace Forge.Editor.Text;

internal sealed record UndoEntry(TextChange Forward, TextChange Inverse, string? GroupName);

/// <summary>Bounded undo/redo stacks. Every entry is a single replacement, so replaying one is a constant number of rope joins.</summary>
internal sealed class UndoHistory
{
    private const long DefaultMaxBytes = 16L * 1024 * 1024;

    private readonly int _maxEntries;
    private readonly long _maxBytes;
    private readonly List<UndoEntry> _undo = [];
    private readonly List<UndoEntry> _redo = [];
    private long _undoBytes;
    private long _redoBytes;

    public UndoHistory(int maxEntries, long maxBytes = DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
    }

    public int UndoCount => _undo.Count;

    public int RedoCount => _redo.Count;

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public string? PeekUndoGroupName => _undo.Count > 0 ? _undo[^1].GroupName : null;

    public string? PeekRedoGroupName => _redo.Count > 0 ? _redo[^1].GroupName : null;

    private static long EntryBytes(UndoEntry entry) =>
        ((long)entry.Forward.Text.Length + entry.Inverse.Text.Length) * sizeof(char) + 64;

    public void Push(UndoEntry entry)
    {
        _undo.Add(entry);
        _undoBytes += EntryBytes(entry);
        Trim(_undo, ref _undoBytes);
        _redo.Clear();
        _redoBytes = 0;
    }

    public UndoEntry? TakeUndo()
    {
        if (_undo.Count == 0)
        {
            return null;
        }

        var entry = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _undoBytes -= EntryBytes(entry);
        _redo.Add(entry);
        _redoBytes += EntryBytes(entry);
        Trim(_redo, ref _redoBytes);
        return entry;
    }

    public UndoEntry? TakeRedo()
    {
        if (_redo.Count == 0)
        {
            return null;
        }

        var entry = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _redoBytes -= EntryBytes(entry);
        _undo.Add(entry);
        _undoBytes += EntryBytes(entry);
        Trim(_undo, ref _undoBytes);
        return entry;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        _undoBytes = 0;
        _redoBytes = 0;
    }

    private void Trim(List<UndoEntry> stack, ref long bytes)
    {
        while (stack.Count > 1 && (stack.Count > _maxEntries || bytes > _maxBytes))
        {
            bytes -= EntryBytes(stack[0]);
            stack.RemoveAt(0);
        }
    }
}
