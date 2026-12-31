using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// Durable outbox for synthetic session deliveries: rows survive a failed delivery or a process crash and are removed only
/// once the delivery seam accepted the message.
/// </summary>
public sealed partial class SqliteSessionStore
{
    public async Task<PendingSessionMessage> EnqueueAsync(
        string sessionId,
        ChatMessage message,
        string? fromSessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(message);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        var pending = new PendingSessionMessage(
            Guid.NewGuid().ToString("n"),
            sessionId,
            message,
            string.IsNullOrWhiteSpace(fromSessionId) ? null : fromSessionId,
            DateTimeOffset.UtcNow);
        await EnqueueAsync(new EnqueueOutboxOp(pending, ct), ct).ConfigureAwait(false);
        return pending;
    }

    public async Task<IReadOnlyList<PendingSessionMessage>> ListPendingAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            null,
            """
            SELECT id, session_id, from_session_id, message_json, created_at
            FROM session_message_outbox
            WHERE session_id = $session
            ORDER BY created_at, id
            """);
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadOutboxAsync(reader, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PendingSessionMessage>> ListAllPendingAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            null,
            """
            SELECT id, session_id, from_session_id, message_json, created_at
            FROM session_message_outbox
            ORDER BY created_at, id
            """);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadOutboxAsync(reader, ct).ConfigureAwait(false);
    }

    public Task<bool> RemovePendingAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return EnqueueAsync(new RemoveOutboxOp(id, ct), ct);
    }

    private async Task<List<PendingSessionMessage>> ReadOutboxAsync(SqliteDataReader reader, CancellationToken ct)
    {
        var rows = new List<PendingSessionMessage>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            var sessionId = reader.GetString(1);
            var row = $"outbox message {id} of session {sessionId}";
            rows.Add(new PendingSessionMessage(
                id,
                sessionId,
                MessageJson.Deserialize(StorageDb.ReadText(reader, 3, "message_json", _databasePath, row)),
                StorageDb.ReadOptionalText(reader, 2, "from_session_id", _databasePath, row),
                StorageDb.ParseCanonicalTimestamp(
                    StorageDb.ReadText(reader, 4, "created_at", _databasePath, row),
                    "created_at",
                    _databasePath,
                    row)));
        }

        return rows;
    }

    private sealed class EnqueueOutboxOp(PendingSessionMessage pending, CancellationToken ct)
        : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            if (!await SessionRowExistsAsync(connection, transaction, pending.SessionId).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Session {pending.SessionId} does not exist.");
            }

            await using var insert = Command(
                connection,
                transaction,
                """
                INSERT INTO session_message_outbox (id, session_id, from_session_id, message_json, created_at)
                VALUES ($id, $session, $from, $message, $at)
                """);
            insert.Parameters.AddWithValue("$id", pending.Id);
            insert.Parameters.AddWithValue("$session", pending.SessionId);
            insert.Parameters.AddWithValue("$from", (object?)pending.FromSessionId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$message", MessageJson.Serialize(pending.Message));
            insert.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(pending.CreatedAt));
            await insert.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class RemoveOutboxOp(string id, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            await using var delete = Command(
                connection,
                transaction,
                "DELETE FROM session_message_outbox WHERE id = $id");
            delete.Parameters.AddWithValue("$id", id);
            return await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }
}
