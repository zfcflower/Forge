using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Agents;

/// <summary>
/// Crash-safe staged rewind (#2): the plan is persisted as a write-ahead row in <c>session_reverts</c> before any file is
/// restored, so a crash mid-restore is healed on the next start by restoring the pre-rewind files and clearing the row.
/// Committing deletes the history tail and the row in one store transaction; explicit Undo restores the original files and
/// removes the row. The store row is the source of truth across restarts.
/// </summary>
internal sealed class SessionRevertService
{
    private readonly ISessionRevertStore reverts;
    private readonly ISessionHistoryStore history;
    private readonly TurnCheckpointService? checkpoints;

    public SessionRevertService(
        ISessionRevertStore reverts,
        ISessionHistoryStore history,
        TurnCheckpointService? checkpoints)
    {
        this.reverts = reverts ?? throw new ArgumentNullException(nameof(reverts));
        this.history = history ?? throw new ArgumentNullException(nameof(history));
        this.checkpoints = checkpoints;
    }

    /// <summary>Plans, writes the write-ahead row and applies the file restore. Throws on divergence guard failure.</summary>
    public async Task<SessionRevertRecord> StageAsync(
        string sessionId,
        long fromSeq,
        int fromTurn,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSeq, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(fromTurn);
        var plan = checkpoints is null ? null : await checkpoints.PlanRewindFilesAsync(sessionId, fromTurn, fromSeq, ct).ConfigureAwait(false);
        var record = new SessionRevertRecord(sessionId, fromSeq, fromTurn, SerializePlan(plan), DateTimeOffset.UtcNow);
        await reverts.StageAsync(record, ct).ConfigureAwait(false);
        if (plan is null)
        {
            return record;
        }

        try
        {
            await checkpoints!.ApplyRewindPlanAsync(plan, ct).ConfigureAwait(false);
            return record;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // ApplyRewindPlanAsync already rolled back the applied parts; the write-ahead row must not outlive the failed
            // stage or the next start would redo an undo of an unchanged worktree.
            try
            {
                await reverts.DeleteStagedAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"failed rewind of '{sessionId}' could not clear its staged row: {cleanup.Message}");
            }

            throw;
        }
    }

    /// <summary>Restores the pre-rewind files and removes the staged row (explicit Undo / closing a tab).</summary>
    public async Task<bool> UndoAsync(string sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var record = await reverts.GetStagedAsync(sessionId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        var plan = ParsePlan(record.RestoreJson);
        if (plan is not null)
        {
            await checkpoints!.RestoreRewindOriginalAsync(plan, ct).ConfigureAwait(false);
        }

        await reverts.DeleteStagedAsync(sessionId, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Commits a staged rewind: deletes the history tail and the staged row in one store transaction.</summary>
    public async Task<bool> CommitAsync(string sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var record = await reverts.GetStagedAsync(sessionId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        return await history.DeleteFromAsync(sessionId, record.FromSeq, record.FromTurn, ct).ConfigureAwait(false);
    }

    /// <summary>Reads the staged row of a session (remote API status / reload).</summary>
    public Task<SessionRevertRecord?> GetStagedAsync(string sessionId, CancellationToken ct) =>
        reverts.GetStagedAsync(sessionId, ct);

    /// <summary>
    /// Startup scan (feature #2): every staged row is recovered with a divergence pre-check and cleared. Paths whose bytes
    /// match neither the baseline nor the pre-rewind snapshot were edited after the crash and are reported, not clobbered;
    /// every failure is logged and processing continues so one broken worktree cannot block startup.
    /// </summary>
    public async Task RecoverStagedAsync(CancellationToken ct)
    {
        IReadOnlyList<SessionRevertRecord> staged;
        try
        {
            staged = await reverts.ListStagedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            AppLogs.Session.ZLogWarning($"staged rewinds could not be listed on startup: {exception.Message}");
            return;
        }

        foreach (var record in staged)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                TurnRewindPlan? plan = null;
                try
                {
                    plan = ParsePlan(record.RestoreJson);
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    AppLogs.Session.ZLogWarning($"staged rewind of '{record.SessionId}' has an unreadable file plan: {exception.Message}");
                }

                if (plan is not null)
                {
                    foreach (var part in plan.Parts)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if (checkpoints is not null && await checkpoints.RecoverRewindPartAsync(part, ct).ConfigureAwait(false) is { } warning)
                            {
                                AppLogs.Session.ZLogWarning($"recovered rewind of '{record.SessionId}': {warning}");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            AppLogs.Session.ZLogWarning($"could not recover rewind files of '{record.SessionId}' in '{part.RepositoryRoot}': {exception.Message}");
                        }
                    }
                }

                await reverts.DeleteStagedAsync(record.SessionId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"staged rewind row of '{record.SessionId}' could not be cleared: {exception.Message}");
            }
        }
    }

    private static string SerializePlan(TurnRewindPlan? plan)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("parts");
            if (plan is not null)
            {
                foreach (var part in plan.Parts)
                {
                    writer.WriteStartObject();
                    writer.WriteString("root", part.RepositoryRoot);
                    writer.WriteStartArray("paths");
                    foreach (var path in part.Paths)
                    {
                        writer.WriteStringValue(path);
                    }

                    writer.WriteEndArray();
                    writer.WriteString("original", part.OriginalTree);
                    writer.WriteString("baseline", part.BaselineTree);
                    writer.WriteEndObject();
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static TurnRewindPlan? ParsePlan(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<TurnRewindPart>();
        foreach (var part in parts.EnumerateArray())
        {
            var root = part.GetProperty("root").GetString() ?? string.Empty;
            var original = part.GetProperty("original").GetString() ?? string.Empty;
            var baseline = part.GetProperty("baseline").GetString() ?? string.Empty;
            var paths = new List<string>();
            foreach (var path in part.GetProperty("paths").EnumerateArray())
            {
                if (path.GetString() is { Length: > 0 } value)
                {
                    paths.Add(value);
                }
            }

            if (root.Length > 0 && original.Length > 0 && baseline.Length > 0 && paths.Count > 0)
            {
                list.Add(new TurnRewindPart(root, paths, original, baseline));
            }
        }

        return list.Count == 0 ? null : new TurnRewindPlan(list);
    }
}
