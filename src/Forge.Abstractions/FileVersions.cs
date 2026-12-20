namespace Forge.Abstractions;

/// <summary>
/// One file's identity, as cheaply as the filesystem can tell it. <paramref name="LastWriteTicks"/> is
/// <c>FileInfo.LastWriteTimeUtc.Ticks</c> (UTC) — mixing local time in makes every read/write comparison mismatch and the
/// overwrite check refuse or miss files wholesale (same convention as the spec-graph's spec cache).
/// </summary>
public readonly record struct FileVersion(long Length, long LastWriteTicks)
{
    /// <summary>
    /// Whether the agent has read this file's lines from the first to the last one. A whole-file overwrite needs this: a page
    /// read out of a 9,000-line file says what lines 100–200 hold and nothing about the other 8,800, so replacing all of it
    /// with the page's text is a loss nobody asked for.
    /// </summary>
    public bool Complete { get; init; }

    /// <summary>
    /// XxHash64 of the file's raw bytes as the read that produced this record delivered them (the whole file whenever the read
    /// ran to its end), or 0 when this record's hash is unknown: a record made by <c>edit</c>, <c>copy</c>, <c>move</c> or by
    /// the successful write itself never read the bytes back, so only the identity above can speak for it.
    /// <para>It is consulted only when the identity above already differs, to tell "somebody touched the file" from
    /// "somebody changed it": <c>git checkout</c> of the same bytes, <c>cp -p</c>, an editor re-saving, a rebuild writing an
    /// identical file all move the timestamp and change nothing. Not a security boundary - whoever can change the bytes can
    /// change the timestamp - so a non-cryptographic hash is the right cost.</para>
    /// </summary>
    public ulong ContentHash { get; init; }

    /// <summary>
    /// The line an answer was cut inside, and the column that continues it; 0/0 when the last read of this file was not cut.
    /// It lives in the record because the tool has to know whether a read that starts inside a line is the continuation it
    /// itself handed out: a whole-file overwrite may count that line only when the prefix was delivered by the answer that
    /// named this column. The next read replaces the record, so the marker survives exactly one call.
    /// </summary>
    public int CutLine { get; init; }

    /// <summary>See <see cref="CutLine"/>: the column the answer said to continue at, 0 when nothing was cut.</summary>
    public int CutColumn { get; init; }

    /// <summary>The same file's identity regardless of how much of it was read.</summary>
    public bool SameFileAs(FileVersion other) =>
        Length == other.Length && LastWriteTicks == other.LastWriteTicks;
}

/// <summary>
/// The file versions one agent has seen: <c>read</c> records, <c>write</c> compares before overwriting and records after a
/// successful write, <c>edit</c>/<c>append</c> record only when the pre-edit state still matched. Implemented per agent
/// instance, not per session id - a rebuilt agent has not seen what its predecessor read. Thread-safe; callers pass a path
/// already normalized by <c>WorkspacePath.Normalize</c>. Null in <see cref="ToolContext.FileVersions"/> means "do not check".
/// </summary>
public interface IFileVersionLedger
{
    /// <summary>Whether this agent has a record for <paramref name="path"/>; false when it never read the file.</summary>
    bool TryGet(string path, out FileVersion version);

    /// <summary>
    /// Records the file's identity while keeping the coverage already accumulated (an <c>edit</c>, which changes a span and
    /// leaves the rest of the file exactly as the agent last saw it, whole or not).
    /// </summary>
    void Record(string path, FileVersion version);

    /// <summary>Records a file this agent itself wrote whole: its lines are all known because it supplied them.</summary>
    void RecordWrite(string path, FileVersion version);

    /// <summary>
    /// Records a read of lines <paramref name="first"/>–<paramref name="last"/> (1-based) and, when the window reached the end
    /// of the file, closes the coverage behind it. Called before the text is handed back.
    /// </summary>
    void RecordRead(string path, FileVersion version, int first, int last, bool reachedEnd);

    /// <summary>
    /// The 1-based line ranges of <paramref name="path"/> this agent has not read, in order; empty when it has read the whole
    /// file (or has no record at all). An open-ended range has <see cref="int.MaxValue"/> as its last line.
    /// </summary>
    IReadOnlyList<(int First, int Last)> UnreadLines(string path);

    /// <summary>Drops the record (the file is gone: deleted, or moved away).</summary>
    void Forget(string path);
}
