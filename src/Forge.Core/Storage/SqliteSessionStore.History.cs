using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

public sealed partial class SqliteSessionStore
{
    /// <inheritdoc />
    public Task<bool> CopyHistoryBeforeAsync(
        string sourceSessionId,
        string targetSessionId,
        long beforeSeq,
        CancellationToken ct)
    {
        StoragePaths.SafeSegment(sourceSessionId, nameof(sourceSessionId));
        StoragePaths.SafeSegment(targetSessionId, nameof(targetSessionId));
        ArgumentOutOfRangeException.ThrowIfLessThan(beforeSeq, 1);
        if (string.Equals(sourceSessionId, targetSessionId, StringComparison.Ordinal))
        {
            throw new ArgumentException("A session cannot be copied into itself.", nameof(targetSessionId));
        }

        return EnqueueAsync(new CopyHistoryOp(this, sourceSessionId, targetSessionId, beforeSeq, ct), ct);
    }

    /// <inheritdoc />
    public Task<bool> DeleteFromAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSeq, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(fromTurn);
        return EnqueueAsync(new DeleteFromOp(this, sessionId, fromSeq, fromTurn, clearSessionState: true, ct), ct);
    }

    public Task<bool> DeleteTurnAsync(string sessionId, long fromSeq, int fromTurn, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSeq, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(fromTurn);
        return EnqueueAsync(new DeleteFromOp(this, sessionId, fromSeq, fromTurn, clearSessionState: false, ct), ct);
    }

    private static async Task<bool> SessionExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId)
    {
        await using var command = Command(connection, transaction, "SELECT 1 FROM sessions WHERE id = $id");
        command.Parameters.AddWithValue("$id", sessionId);
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// The first recorded turn whose persisted tail reaches <paramref name="beforeSeq"/>: exact when the turn_metrics table
    /// carries the span, because every message row is written by the turn it belongs to. Null when no row covers the bound.
    /// </summary>
    private static async Task<int?> MetricBoundaryTurnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceSessionId,
        long beforeSeq)
    {
        if (!await TableExistsAsync(connection, transaction, "turn_metrics").ConfigureAwait(false))
        {
            return null;
        }

        await using var next = Command(
            connection,
            transaction,
            """
            SELECT MIN(turn) FROM turn_metrics
            WHERE session_id = $source AND last_seq IS NOT NULL AND last_seq >= $before
            """);
        next.Parameters.AddWithValue("$source", sourceSessionId);
        next.Parameters.AddWithValue("$before", beforeSeq);
        var value = await next.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        return value is null or DBNull
            ? null
            : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The turn number of the message at <paramref name="beforeSeq"/>: the first turn whose persisted tail reaches it, which
    /// is exact because every message row is written by the turn it belongs to. Older databases without per-turn positions
    /// or with an unrecorded boundary turn fall back to the turn the messages above it imply.
    /// </summary>
    private static async Task<int> BoundaryTurnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourceSessionId,
        long beforeSeq)
    {
        if (await MetricBoundaryTurnAsync(connection, transaction, sourceSessionId, beforeSeq).ConfigureAwait(false) is { } exact)
        {
            return exact;
        }

        var maxMetricTurn = 0;
        if (await TableExistsAsync(connection, transaction, "turn_metrics").ConfigureAwait(false))
        {
            await using var metrics = Command(
                connection,
                transaction,
                "SELECT COALESCE(MAX(turn), 0) FROM turn_metrics WHERE session_id = $source AND last_seq IS NOT NULL");
            metrics.Parameters.AddWithValue("$source", sourceSessionId);
            maxMetricTurn = Convert.ToInt32(
                await metrics.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
        }

        var maxCheckpointTurn = 0;
        if (await TableExistsAsync(connection, transaction, "turn_checkpoints").ConfigureAwait(false))
        {
            await using var checkpoints = Command(
                connection,
                transaction,
                "SELECT COALESCE(MAX(turn), 0) FROM turn_checkpoints WHERE session_id = $source");
            checkpoints.Parameters.AddWithValue("$source", sourceSessionId);
            maxCheckpointTurn = Convert.ToInt32(
                await checkpoints.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false),
                System.Globalization.CultureInfo.InvariantCulture);
        }

        // No recorded turn ends at or beyond the boundary. If no later prompt exists either, the boundary opens the newest
        // turn: a checkpoint for it may already be written before its metrics row, so the higher of the two names it.
        await using (var later = Command(
                         connection,
                         transaction,
                         """
                         SELECT EXISTS(
                             SELECT 1 FROM messages
                             WHERE session_id = $source AND seq > $before AND role = 'user'
                               AND COALESCE(json_extract(content_json, '$.kind'), '') NOT IN ('shell', 'location-switched'))
                         """))
        {
            later.Parameters.AddWithValue("$source", sourceSessionId);
            later.Parameters.AddWithValue("$before", beforeSeq);
            if (Convert.ToInt64(
                    await later.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture) == 0)
            {
                return maxCheckpointTurn > maxMetricTurn ? maxCheckpointTurn : maxMetricTurn + 1;
            }
        }

        // An older history with no usable turn positions: the turn-opening user messages through the boundary are the best
        // count available, matching how the store numbers a page (shell and location-switched rows never open a turn).
        await using var count = Command(
            connection,
            transaction,
            """
            SELECT COUNT(*) FROM messages
            WHERE session_id = $source AND seq <= $before AND role = 'user'
              AND COALESCE(json_extract(content_json, '$.kind'), '') NOT IN ('shell', 'location-switched')
            """);
        count.Parameters.AddWithValue("$source", sourceSessionId);
        count.Parameters.AddWithValue("$before", beforeSeq);
        return Convert.ToInt32(
            await count.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class CopyHistoryOp(
        SqliteSessionStore owner,
        string sourceSessionId,
        string targetSessionId,
        long beforeSeq,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            if (!await SessionExistsAsync(connection, transaction, sourceSessionId).ConfigureAwait(false)
                || !await SessionExistsAsync(connection, transaction, targetSessionId).ConfigureAwait(false))
            {
                return false;
            }

            // A fork target must be empty (feature #7): copying into a session that already has history would merge two
            // conversations and can collide on primary keys, leaving a half-copied target behind.
            await using (var probe = Command(
                             connection,
                             transaction,
                             """
                             SELECT EXISTS(SELECT 1 FROM messages WHERE session_id = $target)
                                 OR EXISTS(SELECT 1 FROM session_compactions WHERE session_id = $target)
                             """))
            {
                probe.Parameters.AddWithValue("$target", targetSessionId);
                if (Convert.ToInt64(await probe.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) != 0)
                {
                    return false;
                }
            }

            var boundaryTurn = int.MaxValue;
            if (beforeSeq != long.MaxValue)
            {
                boundaryTurn = await BoundaryTurnAsync(connection, transaction, sourceSessionId, beforeSeq).ConfigureAwait(false);
            }

            await using (var messages = Command(
                             connection,
                             transaction,
                             """
                             INSERT INTO messages (session_id, seq, role, content_json, usage_json, model_key, injected_tokens, at, message_id)
                             SELECT $target, seq, role, content_json, usage_json, model_key, injected_tokens, at, message_id
                             FROM messages WHERE session_id = $source AND seq < $before
                             """))
            {
                messages.Parameters.AddWithValue("$target", targetSessionId);
                messages.Parameters.AddWithValue("$source", sourceSessionId);
                messages.Parameters.AddWithValue("$before", beforeSeq);
                await messages.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await using (var refs = Command(
                             connection,
                             transaction,
                             """
                             INSERT OR IGNORE INTO message_media_refs (session_id, seq, media_id)
                             SELECT $target, seq, media_id FROM message_media_refs
                             WHERE session_id = $source AND seq < $before
                             """))
            {
                refs.Parameters.AddWithValue("$target", targetSessionId);
                refs.Parameters.AddWithValue("$source", sourceSessionId);
                refs.Parameters.AddWithValue("$before", beforeSeq);
                await refs.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await using (var compactions = Command(
                             connection,
                             transaction,
                             """
                             INSERT INTO session_compactions
                                 (session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                                  metadata_json, native_json, input_id, error_type, input_delivery, credential_id, at)
                             SELECT $target, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                                    CASE
                                        WHEN metadata_json IS NULL THEN NULL
                                        WHEN json_valid(metadata_json) THEN json_remove(metadata_json, '$.subagents', '$.background')
                                        ELSE NULL
                                    END,
                                    native_json, NULL, error_type, input_delivery, credential_id, at
                             FROM session_compactions
                             WHERE session_id = $source AND seq < $before AND status <> 'running'
                             """))
            {
                compactions.Parameters.AddWithValue("$target", targetSessionId);
                compactions.Parameters.AddWithValue("$source", sourceSessionId);
                compactions.Parameters.AddWithValue("$before", beforeSeq);
                await compactions.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (await TableExistsAsync(connection, transaction, "turn_metrics").ConfigureAwait(false))
            {
                await using var metrics = Command(
                    connection,
                    transaction,
                    """
                    INSERT INTO turn_metrics
                        (session_id, turn, started_at, ended_at, provider, model, status, error,
                         input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cache_write_1h_tokens,
                         tool_calls, stream_ms, effort, last_seq, steps_json, spill_count, spill_bytes)
                    SELECT $target, turn, started_at, ended_at, provider, model, status, error,
                           input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cache_write_1h_tokens,
                           tool_calls, stream_ms, effort, last_seq, steps_json, spill_count, spill_bytes
                    FROM turn_metrics WHERE session_id = $source AND turn < $boundary
                    """);
                metrics.Parameters.AddWithValue("$target", targetSessionId);
                metrics.Parameters.AddWithValue("$source", sourceSessionId);
                metrics.Parameters.AddWithValue("$boundary", boundaryTurn);
                await metrics.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (await TableExistsAsync(connection, transaction, "turn_checkpoints").ConfigureAwait(false))
            {
                await using var checkpoints = Command(
                    connection,
                    transaction,
                    """
                    INSERT INTO turn_checkpoints
                        (session_id, turn, worktree_path, tree_before, tree_after, started_at, ended_at)
                    SELECT $target, turn, worktree_path, tree_before, tree_after, started_at, ended_at
                    FROM turn_checkpoints WHERE session_id = $source AND turn < $boundary
                    """);
                checkpoints.Parameters.AddWithValue("$target", targetSessionId);
                checkpoints.Parameters.AddWithValue("$source", sourceSessionId);
                checkpoints.Parameters.AddWithValue("$boundary", boundaryTurn);
                await checkpoints.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return true;
        }

        protected override void OnCommitted() => owner._lastSeq.TryRemove(targetSessionId, out _);
    }

    private sealed class DeleteFromOp(
        SqliteSessionStore owner,
        string sessionId,
        long fromSeq,
        int fromTurn,
        bool clearSessionState,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        private readonly List<string> _mediaFiles = [];

        public override bool UsesSavepoint => true;

        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            _mediaFiles.Clear();
            if (!await SessionExistsAsync(connection, transaction, sessionId).ConfigureAwait(false))
            {
                return false;
            }

            var mediaCandidates = new HashSet<string>(StringComparer.Ordinal);
            await using (var selectMedia = Command(
                             connection,
                             transaction,
                             "SELECT media_id FROM message_media_refs WHERE session_id = $id AND seq >= $from"))
            {
                selectMedia.Parameters.AddWithValue("$id", sessionId);
                selectMedia.Parameters.AddWithValue("$from", fromSeq);
                await using var reader = await selectMedia.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    mediaCandidates.Add(reader.GetString(0));
                }
            }

            var exactTurn = await MetricBoundaryTurnAsync(connection, transaction, sessionId, fromSeq).ConfigureAwait(false);
            var boundaryTurn = exactTurn is { } exact
                ? (fromTurn > 0 ? Math.Min(exact, fromTurn) : exact)
                : fromTurn;
            if (boundaryTurn <= 0)
            {
                boundaryTurn = await BoundaryTurnAsync(connection, transaction, sessionId, fromSeq).ConfigureAwait(false);
            }

            await using (var messages = Command(
                             connection,
                             transaction,
                             "DELETE FROM messages WHERE session_id = $id AND seq >= $from"))
            {
                messages.Parameters.AddWithValue("$id", sessionId);
                messages.Parameters.AddWithValue("$from", fromSeq);
                await messages.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await using (var refs = Command(
                             connection,
                             transaction,
                             "DELETE FROM message_media_refs WHERE session_id = $id AND seq >= $from"))
            {
                refs.Parameters.AddWithValue("$id", sessionId);
                refs.Parameters.AddWithValue("$from", fromSeq);
                await refs.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (mediaCandidates.Count > 0)
            {
                _mediaFiles.AddRange(await RemoveUnreferencedMediaRefsAsync(connection, transaction, mediaCandidates).ConfigureAwait(false));
            }

            await using (var compactions = Command(
                             connection,
                             transaction,
                             "DELETE FROM session_compactions WHERE session_id = $id AND seq >= $from"))
            {
                compactions.Parameters.AddWithValue("$id", sessionId);
                compactions.Parameters.AddWithValue("$from", fromSeq);
                await compactions.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (await TableExistsAsync(connection, transaction, "turn_metrics").ConfigureAwait(false))
            {
                await using var metrics = Command(
                    connection,
                    transaction,
                    boundaryTurn > 0
                        ? """
                          DELETE FROM turn_metrics
                          WHERE session_id = $id
                            AND (turn >= $turn OR (last_seq IS NOT NULL AND last_seq >= $from))
                          """
                        : """
                          DELETE FROM turn_metrics
                          WHERE session_id = $id AND last_seq IS NOT NULL AND last_seq >= $from
                          """);
                metrics.Parameters.AddWithValue("$id", sessionId);
                metrics.Parameters.AddWithValue("$from", fromSeq);
                if (boundaryTurn > 0)
                {
                    metrics.Parameters.AddWithValue("$turn", boundaryTurn);
                }

                await metrics.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (boundaryTurn > 0 && await TableExistsAsync(connection, transaction, "turn_checkpoints").ConfigureAwait(false))
            {
                await using var checkpoints = Command(
                    connection,
                    transaction,
                    "DELETE FROM turn_checkpoints WHERE session_id = $id AND turn >= $turn");
                checkpoints.Parameters.AddWithValue("$id", sessionId);
                checkpoints.Parameters.AddWithValue("$turn", boundaryTurn);
                await checkpoints.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (clearSessionState)
            {
                // Feature #3: a rewound session must not continue an ACP conversation from the removed tail, nor resurrect a
                // delivered background-job receipt for a reverted turn. The whole session's jobs are cleared (the UI stops the
                // running family before staging a rewind); todos/plans/usage/written paths/sub-agent children stay.
                if (await TableExistsAsync(connection, transaction, "provider_sessions").ConfigureAwait(false))
                {
                    await using var providers = Command(connection, transaction, "DELETE FROM provider_sessions WHERE session_id = $id");
                    providers.Parameters.AddWithValue("$id", sessionId);
                    await providers.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await using (var jobs = Command(
                                 connection,
                                 transaction,
                                 "DELETE FROM background_jobs WHERE owner_session_id = $id OR session_id = $id"))
                {
                    jobs.Parameters.AddWithValue("$id", sessionId);
                    await jobs.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }

                // Pending queued inputs and the staged revert row belong to the removed suffix; the commit transaction clears
                // the revert marker atomically with the tail so a crash cannot undo files after history was already cut (#2).
                // A rewind resets the whole session's delivery state too: clearing session_message_outbox drops synthetic
                // deliveries queued for the discarded work instead of waking the rewound conversation with stale reports.
                foreach (var table in new[] { "session_inbox", "session_message_outbox", "session_reverts" })
                {
                    await using var clear = Command(connection, transaction, $"DELETE FROM {table} WHERE session_id = $id");
                    clear.Parameters.AddWithValue("$id", sessionId);
                    await clear.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }

            return true;
        }

        protected override void OnCommitted()
        {
            owner._lastSeq.TryRemove(sessionId, out _);
            foreach (var mediaId in _mediaFiles)
            {
                owner.DeleteMediaFileIfUnprotected(mediaId);
            }
        }
    }
}
