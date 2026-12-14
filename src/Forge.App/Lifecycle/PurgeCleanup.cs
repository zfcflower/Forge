using System.Diagnostics;
using System.Text;
using Forge.App.Localization;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Lifecycle;

/// <summary>
/// What a purged session left in its workspace's <c>.forge/context</c> and how it may be cleaned. <see cref="Whole"/> means no
/// surviving session uses the directory, so the context folder may go as a whole; otherwise only the files the removed
/// session named and no surviving session named may be removed, and <see cref="Files"/> lists them relative to the folder,
/// '/'-separated.
/// </summary>
internal sealed record WorkspaceContextCleanup(string Directory, bool Whole, IReadOnlyList<string> Files)
{
    /// <summary>The whole context folder of <paramref name="directory"/> may be recycled.</summary>
    public static WorkspaceContextCleanup Everything(string directory) => new(directory, true, []);

    /// <summary>Only these files of <paramref name="directory"/>'s context folder may be recycled.</summary>
    public static WorkspaceContextCleanup Named(string directory, IReadOnlyList<string> files) => new(directory, false, files);
}

/// <summary>One purged session's file cleanup: its id, and what to remove from its workspace's context folder, if anything.</summary>
internal sealed record PurgeCleanupRecord(string SessionId, WorkspaceContextCleanup? Context = null);

/// <summary>
/// The purged sessions whose files (artifacts, review marks and comments, the stored composer draft and the session's
/// <c>.forge/context</c> outputs) are not known to be cleaned up yet (7.5): one record per line in
/// <c>&lt;UserData&gt;/purge-pending.txt</c>. The purge has already removed the session rows, so this file is the only place
/// such an id - and the context-cleanup plan that needed the session's replies and directories - survives a restart. A line is
/// either a bare session id (no context cleanup) or <c>id&lt;TAB&gt;base64(dir)&lt;TAB&gt;whole</c> /
/// <c>id&lt;TAB&gt;base64(dir)&lt;TAB&gt;named[&lt;TAB&gt;base64(relative)...]</c>. Every write replaces the file whole (temp
/// file, then a move), so a crash leaves the old or the new list, never half of one. Lines that cannot be read are ignored.
/// </summary>
internal sealed class PurgeCleanupJournal(string path) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int disposed;
    /// <summary>Operations between entry and exit, so <see cref="Dispose"/> never pulls the gate out from under one.</summary>
    private int active;

    public string FilePath => path;

    /// <summary>
    /// The composition root's teardown edge. The gate is closed only when no read or write is inside it (it is waited
    /// on asynchronously only, so a gate left open by an in-flight write releases nothing with the process); a call that
    /// arrives after is told the journal is gone through the <see cref="IOException"/> channel every caller of this
    /// type already degrades on (a warning, an id kept for the next start) instead of an ObjectDisposedException.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref active) == 0)
        {
            gate.Dispose();
        }
    }

    public async Task<IReadOnlyList<PurgeCleanupRecord>> ReadAsync(CancellationToken ct) =>
        await UnderGateAsync<List<PurgeCleanupRecord>>(ReadUnlockedAsync, ct).ConfigureAwait(false);

    public Task AddAsync(PurgeCleanupRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsSessionId(record.SessionId))
        {
            throw new ArgumentException($"'{record.SessionId}' is not a session id.", nameof(record));
        }

        return UpdateAsync(
            records =>
            {
                if (records.Any(existing => string.Equals(existing.SessionId, record.SessionId, StringComparison.Ordinal)))
                {
                    return false;
                }

                records.Add(record);
                return true;
            },
            ct);
    }

    public Task RemoveAsync(string sessionId, CancellationToken ct) =>
        UpdateAsync(records => records.RemoveAll(record => string.Equals(record.SessionId, sessionId, StringComparison.Ordinal)) > 0, ct);

    /// <summary>
    /// The storage rule for a session id (Core's <c>StoragePaths.SafeSegment</c>): ASCII letters, digits, '-', '_' and '.',
    /// not only dots and not ending in a dot. An id the stores would refuse never enters the journal, so no line can fail
    /// every start for good.
    /// </summary>
    internal static bool IsSessionId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value[^1] == '.')
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>One journal line for <paramref name="record"/>; a record without a context plan is its bare session id.</summary>
    internal static string Format(PurgeCleanupRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Context is not { } context)
        {
            return record.SessionId;
        }

        var parts = new List<string>
        {
            record.SessionId,
            Encode(context.Directory),
            context.Whole ? "whole" : "named",
        };
        if (!context.Whole)
        {
            foreach (var file in context.Files)
            {
                parts.Add(Encode(file));
            }
        }

        return string.Join('\t', parts);
    }

    /// <summary>Reads one journal line back; false for anything that is not a record this journal wrote.</summary>
    internal static bool TryParseRecord(string line, out PurgeCleanupRecord? record)
    {
        record = null;
        var parts = line.Split('\t');
        if (!IsSessionId(parts[0]))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            record = new PurgeCleanupRecord(parts[0]);
            return true;
        }

        if (parts.Length < 3 || !TryDecode(parts[1], out var directory) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        if (parts[2] == "whole")
        {
            if (parts.Length != 3)
            {
                return false;
            }

            record = new PurgeCleanupRecord(parts[0], WorkspaceContextCleanup.Everything(directory));
            return true;
        }

        if (parts[2] != "named")
        {
            return false;
        }

        var files = new List<string>(parts.Length - 3);
        for (var index = 3; index < parts.Length; index++)
        {
            if (!TryDecode(parts[index], out var file) || !IsSafeRelative(file))
            {
                return false;
            }

            files.Add(file);
        }

        record = new PurgeCleanupRecord(parts[0], WorkspaceContextCleanup.Named(directory, files));
        return true;
    }

    private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static bool TryDecode(string text, out string value)
    {
        try
        {
            value = Encoding.UTF8.GetString(Convert.FromBase64String(text));
            return true;
        }
        catch (FormatException)
        {
            value = string.Empty;
            return false;
        }
    }

    /// <summary>A context-relative file: '/' segments, none empty, none a dot segment, no backslash or drive prefix.</summary>
    private static bool IsSafeRelative(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || file.StartsWith('/') || file.Contains('\\') || file.Contains(':'))
        {
            return false;
        }

        foreach (var segment in file.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private Task UpdateAsync(Func<List<PurgeCleanupRecord>, bool> change, CancellationToken ct) =>
        UnderGateAsync(
            async token =>
            {
                var records = await ReadUnlockedAsync(token).ConfigureAwait(false);
                if (!change(records))
                {
                    return;
                }

                if (records.Count == 0)
                {
                    File.Delete(path);
                    return;
                }

                if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                }

                var temp = path + ".tmp";
                await File.WriteAllLinesAsync(temp, records.Select(Format), token).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            },
            ct);

    /// <summary>
    /// Runs one serialized operation. The active count is taken before the disposed check and <see cref="Dispose"/> reads it
    /// after setting its own flag, so an operation that passed the check is always inside the count a concurrent Dispose
    /// sees — the gate is only ever closed while nothing can still be waiting on or releasing it.
    /// </summary>
    private async Task UnderGateAsync(Func<CancellationToken, Task> work, CancellationToken ct) =>
        await UnderGateAsync<object?>(async token =>
        {
            await work(token).ConfigureAwait(false);
            return null;
        }, ct).ConfigureAwait(false);

    private async Task<T> UnderGateAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        Interlocked.Increment(ref active);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                throw new IOException($"'{path}' is gone with the app that owned it");
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await work(ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    private async Task<List<PurgeCleanupRecord>> ReadUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false);
        var records = new List<PurgeCleanupRecord>(lines.Length);
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                continue;
            }

            if (TryParseRecord(line, out var record) && record is not null)
            {
                if (!records.Any(existing => string.Equals(existing.SessionId, record.SessionId, StringComparison.Ordinal)))
                {
                    records.Add(record);
                }
            }
            else
            {
                AppLogs.Lifecycle.ZLogWarning($"ignored a line of '{path}' that is not a purge record");
            }
        }

        return records;
    }
}

/// <summary>
/// The file cleanup after a purge (7.5), with a retry that survives a restart: the record (id and context plan) is written to
/// the journal before the files are deleted and taken off it once they are, so a failure (or a crash in between) leaves it
/// for the next start, which tries again. Deleting is by session id only and idempotent, so a retry never touches another
/// session.
/// </summary>
internal sealed class PurgeCleanup(
    PurgeCleanupJournal journal,
    Func<PurgeCleanupRecord, CancellationToken, Task> deleteFiles,
    Func<string, CancellationToken, Task<bool>> sessionExists) : IDisposable
{
    /// <summary>The composition root's teardown edge for the journal this cleanup owns; see
    /// <see cref="PurgeCleanupJournal.Dispose"/> for what it releases and what it deliberately leaves alone.</summary>
    public void Dispose() => journal.Dispose();

    /// <summary>The cleanup <see cref="RemovalFlow"/> runs per purged session; a failure is thrown (and the record kept for the retry).</summary>
    public async Task CleanUpAsync(PurgeCleanupRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        Exception? unjournaled = null;
        try
        {
            await journal.AddAsync(record, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The cleanup still runs; only its retry is lost, which the failure message says if it fails. An id the
            // journal refuses is one the stores refuse too, so that cleanup fails and says it is not retried.
            AppLogs.Lifecycle.ZLogWarning($"could not note '{record.SessionId}' in '{journal.FilePath}': {exception.Message}");
            unjournaled = exception;
        }

        try
        {
            await deleteFiles(record, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (unjournaled is not null && exception is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new IOException(exception.Message + "; " + RemovalStrings.LifecyclePurgeNotRetried(unjournaled.Message), exception);
        }

        await ForgetAsync(record.SessionId).ConfigureAwait(false);
    }

    /// <summary>
    /// Startup: cleans up after every record the journal still holds and returns the failures (those records stay for the next
    /// start). A record whose session row exists again was not purged by this journal's purge, so its files are not touched and
    /// the record is dropped.
    /// </summary>
    public async Task<IReadOnlyList<string>> RetryPendingAsync(CancellationToken ct)
    {
        var failures = new List<string>();
        foreach (var record in await journal.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await sessionExists(record.SessionId, ct).ConfigureAwait(false))
                {
                    AppLogs.Lifecycle.ZLogInformation($"'{record.SessionId}' exists again; its pending purge cleanup is dropped");
                }
                else
                {
                    await deleteFiles(record, ct).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                AppLogs.Lifecycle.ZLogWarning($"the purge cleanup of '{record.SessionId}' failed again: {exception.Message}");
                failures.Add(record.SessionId + ": " + exception.Message);
                continue;
            }

            await ForgetAsync(record.SessionId).ConfigureAwait(false);
        }

        return failures;
    }

    /// <summary>Takes a cleaned-up id off the journal; failing that only repeats a cleanup that is harmless to repeat.</summary>
    private async Task ForgetAsync(string sessionId)
    {
        try
        {
            await journal.RemoveAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLogs.Lifecycle.ZLogWarning($"could not take '{sessionId}' off '{journal.FilePath}': {exception.Message}");
        }
    }
}
