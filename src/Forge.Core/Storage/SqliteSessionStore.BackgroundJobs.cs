using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// The <c>background_jobs</c> half of the store: a job's row exists from the moment the tool starts it until its result is
/// settled, so the next process can report a restart-cancelled background result to the owning session instead of silently
/// forgetting the promise the model read.
/// </summary>
public sealed partial class SqliteSessionStore
{
    /// <inheritdoc />
    public async Task AddBackgroundJobAsync(BackgroundJobRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        StoragePaths.SafeSegment(record.SessionId, nameof(record));
        StoragePaths.SafeSegment(record.OwnerSessionId, nameof(record));
        await EnqueueAsync(new AddBackgroundJobOp(record, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RemoveBackgroundJobAsync(BackgroundJobRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        StoragePaths.SafeSegment(record.OwnerSessionId, nameof(record));
        StoragePaths.SafeSegment(record.Id, nameof(record));
        await EnqueueAsync(new RemoveBackgroundJobOp(record, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long?> RecoverBackgroundJobAsync(BackgroundJobRecord record, ChatMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(message);
        StoragePaths.SafeSegment(record.SessionId, nameof(record));
        StoragePaths.SafeSegment(record.OwnerSessionId, nameof(record));
        StoragePaths.SafeSegment(record.Id, nameof(record));
        return await EnqueueAsync(new RecoverBackgroundJobOp(record, message, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BackgroundJobRecord>> ListBackgroundJobsAsync(string ownerSessionId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerSessionId);
        StoragePaths.SafeSegment(ownerSessionId, nameof(ownerSessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, session_id, owner_session_id, agent_id, kind, description, started_at,
                   call_id, working_directory, arguments_json
            FROM background_jobs
            WHERE owner_session_id = $owner
            ORDER BY started_at, id
            """;
        command.Parameters.AddWithValue("$owner", ownerSessionId);
        var rows = new List<BackgroundJobRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = StorageDb.ReadText(reader, 0, "id", _databasePath, "a background job row");
            var row = $"background job {id}";
            rows.Add(new BackgroundJobRecord(
                id,
                StorageDb.ReadText(reader, 1, "session_id", _databasePath, row),
                StorageDb.ReadText(reader, 2, "owner_session_id", _databasePath, row),
                reader.IsDBNull(3) ? null : StorageDb.ReadText(reader, 3, "agent_id", _databasePath, row),
                StorageDb.ReadText(reader, 4, "kind", _databasePath, row),
                StorageDb.ReadText(reader, 5, "description", _databasePath, row),
                StorageDb.ParseCanonicalTimestamp(
                    StorageDb.ReadText(reader, 6, "started_at", _databasePath, row),
                    "started_at",
                    _databasePath,
                    row))
            {
                CallId = reader.IsDBNull(7) ? null : StorageDb.ReadText(reader, 7, "call_id", _databasePath, row),
                WorkingDirectory = reader.IsDBNull(8) ? string.Empty : StorageDb.ReadText(reader, 8, "working_directory", _databasePath, row),
                ArgumentsJson = reader.IsDBNull(9) ? null : StorageDb.ReadText(reader, 9, "arguments_json", _databasePath, row),
            });
        }

        return rows;
    }

    private sealed class AddBackgroundJobOp(BackgroundJobRecord record, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO background_jobs
                    (id, session_id, owner_session_id, agent_id, kind, description, started_at,
                     call_id, working_directory, arguments_json)
                VALUES ($id, $session, $owner, $agent, $kind, $description, $started,
                        $callId, $workingDirectory, $argumentsJson)
                """;
            command.Parameters.AddWithValue("$id", record.Id);
            command.Parameters.AddWithValue("$session", record.SessionId);
            command.Parameters.AddWithValue("$owner", record.OwnerSessionId);
            command.Parameters.AddWithValue("$agent", (object?)record.AgentId ?? DBNull.Value);
            command.Parameters.AddWithValue("$kind", record.Kind);
            command.Parameters.AddWithValue("$description", record.Description);
            command.Parameters.AddWithValue("$started", StorageDb.FormatTimestamp(record.StartedAt));
            command.Parameters.AddWithValue("$callId", (object?)record.CallId ?? DBNull.Value);
            command.Parameters.AddWithValue("$workingDirectory", record.WorkingDirectory);
            command.Parameters.AddWithValue("$argumentsJson", (object?)record.ArgumentsJson ?? DBNull.Value);
            var applied = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
            // The claim rides the same transaction as the row: the job is running until its row leaves the store. A job
            // started with no relaunch inputs (nothing a restart could run again) holds no claim, so the startup sweep
            // never picks up work it cannot resume.
            if (!string.IsNullOrWhiteSpace(record.ArgumentsJson))
            {
                await WriteClaimAsync(
                    connection,
                    transaction,
                    RunClaimKind.Job,
                    record.OwnerSessionId,
                    record.Id,
                    DateTimeOffset.UtcNow).ConfigureAwait(false);
            }

            return applied;
        }
    }

    private sealed class RemoveBackgroundJobOp(BackgroundJobRecord record, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM background_jobs
                WHERE owner_session_id = $owner AND id = $id AND started_at = $started
                """;
            command.Parameters.AddWithValue("$owner", record.OwnerSessionId);
            command.Parameters.AddWithValue("$id", record.Id);
            command.Parameters.AddWithValue("$started", StorageDb.FormatTimestamp(record.StartedAt));
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            await DeleteClaimAsync(connection, transaction, RunClaimKind.Job, record.OwnerSessionId, record.Id)
                .ConfigureAwait(false);
            return true;
        }
    }

    private sealed class RecoverBackgroundJobOp(
        BackgroundJobRecord record,
        ChatMessage message,
        CancellationToken ct) : WriteOp<long?>(ct)
    {
        protected override async ValueTask<long?> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            await using (var remove = connection.CreateCommand())
            {
                remove.Transaction = transaction;
                remove.CommandText = """
                    DELETE FROM background_jobs
                    WHERE owner_session_id = $owner AND id = $id AND started_at = $started
                    """;
                remove.Parameters.AddWithValue("$owner", record.OwnerSessionId);
                remove.Parameters.AddWithValue("$id", record.Id);
                remove.Parameters.AddWithValue("$started", StorageDb.FormatTimestamp(record.StartedAt));
                var removed = await remove.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) != 0;
                await DeleteClaimAsync(connection, transaction, RunClaimKind.Job, record.OwnerSessionId, record.Id)
                    .ConfigureAwait(false);
                if (!removed)
                {
                    return null;
                }
            }

            // The receipt belongs to the session that started the job, never the owning root: a child's background
            // result wakes that child, not the conversation at the top of its tree.
            var sessionId = record.SessionId;
            var at = DateTimeOffset.UtcNow;
            var seq = await sequences.NextAsync(connection, transaction, sessionId).ConfigureAwait(false);
            await InsertMessageAsync(connection, transaction, sessionId, seq, message, null, null, at)
                .ConfigureAwait(false);
            await using var touch = connection.CreateCommand();
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE sessions SET last_active_at = $at, last_active_ticks = $ticks WHERE id = $id";
            touch.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            touch.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(at));
            touch.Parameters.AddWithValue("$id", sessionId);
            await touch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return seq;
        }
    }
}
