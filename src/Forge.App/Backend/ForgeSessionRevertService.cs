using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;

namespace Forge.App.Backend;

/// <summary>
/// Crash-safe staged rewind: the plan is persisted as a write-ahead row in <c>session_reverts</c> before any file is
/// restored, so a crash mid-restore is healed on the next start by restoring the pre-rewind files and clearing the row.
/// Committing deletes the history tail and the row in one store transaction; explicit Undo restores the original files and
/// removes the row. The store row is the source of truth across restarts.
/// </summary>
internal sealed class ForgeSessionRevertService : IDisposable
{
    private const string LogArea = "revert";
    private readonly ISessionRevertStore _reverts;
    private readonly ISessionHistoryStore _history;
    private readonly ForgeTurnCheckpointService? _checkpoints;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ForgeSessionRevertService(
        ISessionRevertStore reverts,
        ISessionHistoryStore history,
        ForgeTurnCheckpointService? checkpoints)
    {
        _reverts = reverts ?? throw new ArgumentNullException(nameof(reverts));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _checkpoints = checkpoints;
    }

    /// <summary>
    /// Plans, writes the write-ahead row and applies the file restore. Throws on divergence guard failure. Staging again
    /// while a rewind is pending first restores the pending plan's original files, so the new plan's Undo target is still
    /// the state before the first rewind; if the new stage fails, the previous staged files and row are put back.
    /// </summary>
    public async Task<SessionRevertRecord> StageAsync(
        string sessionId,
        long fromSeq,
        int fromTurn,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSeq, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(fromTurn);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await StageCoreAsync(sessionId, fromSeq, fromTurn, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SessionRevertRecord> StageCoreAsync(
        string sessionId,
        long fromSeq,
        int fromTurn,
        CancellationToken ct)
    {
        var previous = await _reverts.GetStagedAsync(sessionId, ct).ConfigureAwait(false);
        TurnRewindPlan? previousPlan = null;
        if (previous is not null)
        {
            previousPlan = ParsePlan(previous.RestoreJson);
            if (previousPlan is not null && _checkpoints is not null)
            {
                var diverged = await _checkpoints.FindDivergedFromBaselineAsync(previousPlan, ct).ConfigureAwait(false);
                if (diverged.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Cannot rewind because these files changed after the reverted turns: " + string.Join(", ", diverged));
                }
            }
        }

        TurnRewindPlan? plan;
        SessionRevertRecord record;
        try
        {
            if (previousPlan is not null && _checkpoints is not null)
            {
                // Return to the true pre-rewind state before planning the new boundary: the new plan snapshots that
                // state as its OriginalTree, so a later Undo restores the files from before the first rewind.
                await _checkpoints.RestoreRewindOriginalAsync(previousPlan, ct).ConfigureAwait(false);
            }

            // The caller already resolved fromTurn to the boundary turn for fromSeq; do not rescan the metrics table.
            plan = _checkpoints is null ? null : await _checkpoints.PlanRewindFilesAsync(sessionId, fromTurn, boundarySeq: 0, ct).ConfigureAwait(false);
            record = new SessionRevertRecord(sessionId, fromSeq, fromTurn, SerializePlan(plan), DateTimeOffset.UtcNow);
            await _reverts.StageAsync(record, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (previous is not null)
            {
                await RestorePreviousStageAsync(sessionId, previous, previousPlan).ConfigureAwait(false);
            }

            throw;
        }

        if (plan is null)
        {
            return record;
        }

        try
        {
            await _checkpoints!.ApplyRewindPlanAsync(plan, ct).ConfigureAwait(false);
            return record;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (previous is not null)
            {
                // ApplyRewindPlanAsync rolled the new plan back to its OriginalTree; put the previous staged state back
                // so a failed repeated rewind leaves the pending rewind intact.
                await RestorePreviousStageAsync(sessionId, previous, previousPlan).ConfigureAwait(false);
                throw;
            }

            // ApplyRewindPlanAsync already rolled back the applied parts; the write-ahead row must not outlive the failed
            // stage or the next start would redo an undo of an unchanged worktree.
            try
            {
                await _reverts.DeleteStagedAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
            {
                ForgeLog.Warn(LogArea, $"failed rewind of '{sessionId}' could not clear its staged row: {cleanup.Message}");
            }

            throw;
        }
    }

    private async Task RestorePreviousStageAsync(
        string sessionId,
        SessionRevertRecord previous,
        TurnRewindPlan? previousPlan)
    {
        if (previousPlan is not null && _checkpoints is not null)
        {
            try
            {
                await _checkpoints.ApplyRewindPlanAsync(previousPlan, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception restore) when (restore is not OutOfMemoryException)
            {
                ForgeLog.Warn(
                    LogArea,
                    $"failed rewind of '{sessionId}' could not restore its previous staged files: {restore.Message}");
            }
        }

        try
        {
            await _reverts.StageAsync(previous, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception restore) when (restore is not OutOfMemoryException)
        {
            ForgeLog.Warn(
                LogArea,
                $"failed rewind of '{sessionId}' could not restore its previous staged row: {restore.Message}");
        }
    }

    /// <summary>Restores the pre-rewind files and removes the staged row (explicit Undo / closing a tab).</summary>
    public async Task<bool> UndoAsync(string sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = await _reverts.GetStagedAsync(sessionId, ct).ConfigureAwait(false);
            if (record is null)
            {
                return false;
            }

            var plan = ParsePlan(record.RestoreJson);
            if (plan is not null)
            {
                await _checkpoints!.RestoreRewindOriginalAsync(plan, ct).ConfigureAwait(false);
            }

            await _reverts.DeleteStagedAsync(sessionId, ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Commits a staged rewind: deletes the history tail and the staged row in one store transaction.</summary>
    public async Task<bool> CommitAsync(string sessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var record = await _reverts.GetStagedAsync(sessionId, ct).ConfigureAwait(false);
            if (record is null)
            {
                return false;
            }

            return await _history.DeleteFromAsync(sessionId, record.FromSeq, record.FromTurn, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads the staged row of a session (remote API status / reload).</summary>
    public Task<SessionRevertRecord?> GetStagedAsync(string sessionId, CancellationToken ct) =>
        _reverts.GetStagedAsync(sessionId, ct);

    public void Dispose() => _gate.Dispose();

    /// <summary>
    /// Startup scan: every staged row is recovered with a divergence pre-check and cleared. Paths whose bytes match neither
    /// the baseline nor the pre-rewind snapshot were edited after the crash and are reported, not clobbered; every failure
    /// is logged and processing continues so one broken worktree cannot block startup.
    /// </summary>
    public async Task RecoverStagedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyList<SessionRevertRecord> staged;
            try
            {
                staged = await _reverts.ListStagedAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
            {
                ForgeLog.Warn(LogArea, $"staged rewinds could not be listed on startup: {exception.Message}");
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
                        ForgeLog.Warn(LogArea, $"staged rewind of '{record.SessionId}' has an unreadable file plan: {exception.Message}");
                    }

                    if (plan is not null)
                    {
                        foreach (var part in plan.Parts)
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                if (_checkpoints is not null && await _checkpoints.RecoverRewindPartAsync(part, ct).ConfigureAwait(false) is { } warning)
                                {
                                    ForgeLog.Warn(LogArea, $"recovered rewind of '{record.SessionId}': {warning}");
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception exception) when (exception is not OutOfMemoryException)
                            {
                                ForgeLog.Warn(LogArea, $"could not recover rewind files of '{record.SessionId}' in '{part.RepositoryRoot}': {exception.Message}");
                            }
                        }
                    }

                    await _reverts.DeleteStagedAsync(record.SessionId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    ForgeLog.Warn(LogArea, $"staged rewind row of '{record.SessionId}' could not be cleared: {exception.Message}");
                }
            }
        }
        finally
        {
            _gate.Release();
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
