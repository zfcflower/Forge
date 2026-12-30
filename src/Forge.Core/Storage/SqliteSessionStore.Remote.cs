using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// Remote/mobile session-management storage: persistent inbox, staged reverts, unread/read marks, paired devices,
/// media metadata, notification feed and typed forms. All writes ride the store's single writer loop so inbox enqueue
/// idempotency, revert rows and session rows commit in one serialized transaction.
/// </summary>
public sealed partial class SqliteSessionStore
{
    // ---- ISessionInboxStore ----

    public async Task<SessionInboxEnqueueResult> EnqueueAsync(SessionInboxItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        StoragePaths.SafeSegment(item.SessionId, nameof(item));
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Id);
        var stamped = item.EnqueuedAt == default ? item with { EnqueuedAt = DateTimeOffset.UtcNow } : item;
        return await EnqueueAsync(new EnqueueInboxOp(stamped, _databasePath, ct), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SessionInboxItem>> ListInboxAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, session_id, kind, delivery, payload_json, receipt, input_id, enqueued_at, from_session_id FROM session_inbox WHERE session_id = $id ORDER BY seq";
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadInboxAsync(reader, sessionId, ct).ConfigureAwait(false);
    }

    public Task<bool> CancelAsync(string sessionId, string itemId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return EnqueueAsync(new InboxMutationOp("DELETE FROM session_inbox WHERE session_id = $session AND id = $id", sessionId, itemId, null, ct), ct);
    }

    public Task<bool> ChangeDeliveryAsync(string sessionId, string itemId, SessionInboxDelivery delivery, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return EnqueueAsync(new InboxMutationOp("UPDATE session_inbox SET delivery = $value WHERE session_id = $session AND id = $id", sessionId, itemId, InboxDeliveryName(delivery), ct), ct);
    }

    public Task<bool> RemoveAsync(string itemId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return EnqueueAsync(new InboxRemoveOp(itemId, ct), ct);
    }

    private async Task<List<SessionInboxItem>> ReadInboxAsync(SqliteDataReader reader, string sessionId, CancellationToken ct)
    {
        var items = new List<SessionInboxItem>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(ReadInboxRow(reader, sessionId));
        }

        return items;
    }

    private SessionInboxItem ReadInboxRow(SqliteDataReader reader, string sessionId)
    {
        var id = reader.GetString(0);
        var row = $"inbox item {id} of session {sessionId}";
        var kind = ParseInboxKind(StorageDb.ReadText(reader, 2, "kind", _databasePath, row));
        var delivery = ParseInboxDelivery(StorageDb.ReadText(reader, 3, "delivery", _databasePath, row));
        var payload = StorageDb.ReadText(reader, 4, "payload_json", _databasePath, row);
        var message = MessageJson.Deserialize(payload);
        var (text, attachments, mentions) = SplitMessageContent(message);
        var receipt = !reader.IsDBNull(5) && reader.GetInt64(5) != 0;
        var inputId = StorageDb.ReadOptionalText(reader, 6, "input_id", _databasePath, row);
        var enqueuedAt = StorageDb.ParseCanonicalTimestamp(
            StorageDb.ReadText(reader, 7, "enqueued_at", _databasePath, row), "enqueued_at", _databasePath, row);
        return new SessionInboxItem(
            id,
            sessionId,
            kind,
            delivery,
            text,
            attachments,
            message.Source,
            message.Description,
            receipt,
            inputId,
            enqueuedAt)
        {
            FromSessionId = StorageDb.ReadOptionalText(reader, 8, "from_session_id", _databasePath, row),
            Mentions = mentions,
        };
    }

    private static (string Text, IReadOnlyList<ContentBlock>? Attachments, IReadOnlyList<ContentBlock>? Mentions) SplitMessageContent(ChatMessage message)
    {
        var builder = new StringBuilder();
        List<ContentBlock>? attachments = null;
        List<ContentBlock>? mentions = null;
        foreach (var block in message.Content)
        {
            if (block is TextBlock text && !TextAttachment.IsAttachment(text))
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(text.Text);
            }
            else if (block is FileMentionBlock or AgentMentionBlock or SkillMentionBlock or SessionMentionBlock)
            {
                (mentions ??= []).Add(block);
            }
            else
            {
                (attachments ??= []).Add(block);
            }
        }

        return (builder.ToString(), attachments, mentions);
    }

    private static string InboxKindName(SessionInboxKind kind) => kind switch
    {
        SessionInboxKind.User => "user",
        SessionInboxKind.Synthetic => "synthetic",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown inbox kind."),
    };

    private static SessionInboxKind ParseInboxKind(string value) => value switch
    {
        "user" => SessionInboxKind.User,
        "synthetic" => SessionInboxKind.Synthetic,
        _ => throw new InvalidDataException($"Unknown session_inbox kind '{value}'."),
    };

    private static string InboxDeliveryName(SessionInboxDelivery delivery) => delivery switch
    {
        SessionInboxDelivery.Steer => "steer",
        SessionInboxDelivery.Queue => "queue",
        _ => throw new ArgumentOutOfRangeException(nameof(delivery), delivery, "Unknown inbox delivery."),
    };

    private static SessionInboxDelivery ParseInboxDelivery(string value) => value switch
    {
        "steer" => SessionInboxDelivery.Steer,
        "queue" => SessionInboxDelivery.Queue,
        _ => throw new InvalidDataException($"Unknown session_inbox delivery '{value}'."),
    };

    /// <summary>Serializes the inbox result stored beside an <c>api_inputs</c> idempotency row.</summary>
    private static string SerializeInboxResult(SessionInboxItem item)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", item.Id);
            writer.WriteString("sessionId", item.SessionId);
            writer.WriteString("kind", InboxKindName(item.Kind));
            writer.WriteString("delivery", InboxDeliveryName(item.Delivery));
            writer.WriteString("payloadJson", MessageJson.Serialize(item.ToMessage()));
            writer.WriteBoolean("receipt", item.Receipt);
            if (item.InputId is not null)
            {
                writer.WriteString("inputId", item.InputId);
            }

            if (item.FromSessionId is not null)
            {
                writer.WriteString("fromSessionId", item.FromSessionId);
            }

            writer.WriteString("enqueuedAt", StorageDb.FormatTimestamp(item.EnqueuedAt));
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static SessionInboxItem ParseInboxResult(string json, string sessionId, string databasePath)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var row = "api_inputs result";
        var payload = root.GetProperty("payloadJson").GetString() ?? throw new InvalidDataException("Inbox result payload is missing.");
        var message = MessageJson.Deserialize(payload);
        var (text, attachments, mentions) = SplitMessageContent(message);
        var inputId = root.TryGetProperty("inputId", out var input) && input.ValueKind == JsonValueKind.String ? input.GetString() : null;
        var at = StorageDb.ParseCanonicalTimestamp(root.GetProperty("enqueuedAt").GetString() ?? string.Empty, "enqueuedAt", databasePath, row);
        return new SessionInboxItem(
            root.GetProperty("id").GetString() ?? string.Empty,
            sessionId,
            ParseInboxKind(root.GetProperty("kind").GetString() ?? "user"),
            ParseInboxDelivery(root.GetProperty("delivery").GetString() ?? "queue"),
            text,
            attachments,
            message.Source,
            message.Description,
            root.TryGetProperty("receipt", out var receipt) && receipt.ValueKind == JsonValueKind.True,
            inputId,
            at)
        {
            FromSessionId = root.TryGetProperty("fromSessionId", out var from) && from.ValueKind == JsonValueKind.String ? from.GetString() : null,
            Mentions = mentions,
        };
    }

    private sealed class EnqueueInboxOp(SessionInboxItem item, string databasePath, CancellationToken ct) : WriteOp<SessionInboxEnqueueResult>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<SessionInboxEnqueueResult> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            var payload = MessageJson.Serialize(item.ToMessage());
            if (await SqliteSessionStore.SessionRowExistsAsync(connection, transaction, item.SessionId).ConfigureAwait(false) is false)
            {
                throw new InvalidOperationException($"Session {item.SessionId} does not exist.");
            }

            if (item.InputId is { Length: > 0 } inputId)
            {
                if (await ReadApiInputAsync(connection, transaction, inputId).ConfigureAwait(false) is { } existing)
                {
                    if (!string.Equals(existing.Kind, "inbox", StringComparison.Ordinal)
                        || !string.Equals(existing.SessionId, item.SessionId, StringComparison.Ordinal))
                    {
                        throw new SessionInputConflictException(inputId, $"Input id '{inputId}' is already used by another request.");
                    }

                    return new SessionInboxEnqueueResult(ParseInboxResult(existing.ResultJson, item.SessionId, databasePath), Created: false);
                }

                await using (var compaction = Command(
                                 connection,
                                 transaction,
                                 "SELECT session_id FROM session_compactions WHERE input_id = $input LIMIT 1"))
                {
                    compaction.Parameters.AddWithValue("$input", inputId);
                    if (await compaction.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not null)
                    {
                        throw new SessionInputConflictException(inputId, $"Input id '{inputId}' is already used by another request.");
                    }
                }
            }

            if (await SqliteSessionStore.InboxIdExistsAsync(connection, transaction, item.Id).ConfigureAwait(false))
            {
                throw new SessionInputConflictException(item.Id, $"Inbox item id '{item.Id}' is already in use.");
            }

            await using (var insert = Command(
                             connection,
                             transaction,
                             """
                             INSERT INTO session_inbox (id, session_id, kind, delivery, payload_json, receipt, input_id, from_session_id, enqueued_at)
                             VALUES ($id, $session, $kind, $delivery, $payload, $receipt, $input, $fromSession, $at)
                             """))
            {
                insert.Parameters.AddWithValue("$id", item.Id);
                insert.Parameters.AddWithValue("$session", item.SessionId);
                insert.Parameters.AddWithValue("$kind", InboxKindName(item.Kind));
                insert.Parameters.AddWithValue("$delivery", InboxDeliveryName(item.Delivery));
                insert.Parameters.AddWithValue("$payload", payload);
                insert.Parameters.AddWithValue("$receipt", item.Receipt ? 1 : 0);
                insert.Parameters.AddWithValue("$input", (object?)item.InputId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$fromSession", (object?)item.FromSessionId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(item.EnqueuedAt));
                await insert.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (item.InputId is { Length: > 0 } id)
            {
                await using var record = Command(
                    connection,
                    transaction,
                    """
                    INSERT INTO api_inputs (input_id, kind, session_id, result_json, created_at)
                    VALUES ($input, 'inbox', $session, $result, $at)
                    """);
                record.Parameters.AddWithValue("$input", id);
                record.Parameters.AddWithValue("$session", item.SessionId);
                record.Parameters.AddWithValue("$result", SerializeInboxResult(item));
                record.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(item.EnqueuedAt));
                await record.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return new SessionInboxEnqueueResult(item, Created: true);
        }
    }

    private sealed class InboxMutationOp(string sql, string sessionId, string itemId, string? value, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$id", itemId);
            if (value is not null)
            {
                command.Parameters.AddWithValue("$value", value);
            }

            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class InboxRemoveOp(string itemId, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, "DELETE FROM session_inbox WHERE id = $id");
            command.Parameters.AddWithValue("$id", itemId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private static async Task<bool> SessionRowExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string sessionId)
    {
        await using var command = Command(connection, transaction, "SELECT 1 FROM sessions WHERE id = $id");
        command.Parameters.AddWithValue("$id", sessionId);
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not null;
    }

    private static async Task<bool> InboxIdExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string id)
    {
        await using var command = Command(connection, transaction, "SELECT 1 FROM session_inbox WHERE id = $id");
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not null;
    }

    private sealed record ApiInputRow(string Kind, string? SessionId, string ResultJson);

    private static async Task<ApiInputRow?> ReadApiInputAsync(SqliteConnection connection, SqliteTransaction transaction, string inputId)
    {
        await using var command = Command(connection, transaction, "SELECT kind, session_id, result_json FROM api_inputs WHERE input_id = $input");
        command.Parameters.AddWithValue("$input", inputId);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        return await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false)
            ? new ApiInputRow(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2))
            : null;
    }

    /// <summary>Records an idempotent API request result under <paramref name="inputId"/> if unused (used for session creation #15).</summary>
    public async Task<long?> FindMessageSeqByExternalIdAsync(string sessionId, string messageId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT seq FROM messages WHERE session_id = $session AND message_id = $mid LIMIT 1";
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$mid", messageId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    // ---- ISessionRevertStore ----

    public Task StageAsync(SessionRevertRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        StoragePaths.SafeSegment(record.SessionId, nameof(record));
        return EnqueueAsync(new StageRevertOp(record, ct), ct);
    }

    public async Task<SessionRevertRecord?> GetStagedAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, from_seq, from_turn, restore_json, staged_at FROM session_reverts WHERE session_id = $id";
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRevert(reader) : null;
    }

    public async Task<IReadOnlyList<SessionRevertRecord>> ListStagedAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, from_seq, from_turn, restore_json, staged_at FROM session_reverts ORDER BY staged_at, session_id";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SessionRevertRecord>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadRevert(reader));
        }

        return rows;
    }

    public Task<bool> DeleteStagedAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new DeleteRevertOp(sessionId, ct), ct);
    }

    private SessionRevertRecord ReadRevert(SqliteDataReader reader)
    {
        var sessionId = reader.GetString(0);
        var row = $"session_reverts {sessionId}";
        return new SessionRevertRecord(
            sessionId,
            reader.GetInt64(1),
            reader.GetInt32(2),
            StorageDb.ReadText(reader, 3, "restore_json", _databasePath, row),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 4, "staged_at", _databasePath, row), "staged_at", _databasePath, row));
    }

    private sealed class StageRevertOp(SessionRevertRecord record, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT INTO session_reverts (session_id, from_seq, from_turn, restore_json, staged_at)
                VALUES ($id, $seq, $turn, $json, $at)
                ON CONFLICT (session_id) DO UPDATE SET
                    from_seq = excluded.from_seq,
                    from_turn = excluded.from_turn,
                    restore_json = excluded.restore_json,
                    staged_at = excluded.staged_at
                """);
            command.Parameters.AddWithValue("$id", record.SessionId);
            command.Parameters.AddWithValue("$seq", record.FromSeq);
            command.Parameters.AddWithValue("$turn", record.FromTurn);
            command.Parameters.AddWithValue("$json", record.RestoreJson);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(record.StagedAt));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class DeleteRevertOp(string sessionId, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, "DELETE FROM session_reverts WHERE session_id = $id");
            command.Parameters.AddWithValue("$id", sessionId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    // ---- unread / read marks (#4, #25) ----

    public Task<bool> SetUnreadAsync(string sessionId, bool unread, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new UpdateSessionOp("UPDATE sessions SET unread = $value WHERE id = $id", unread ? "1" : "0", sessionId, ct), ct);
    }

    public Task<bool> MarkReadAsync(string sessionId, string deviceId, DateTimeOffset at, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return EnqueueAsync(new MarkReadOp(sessionId, deviceId, at, ct), ct);
    }

    public async Task<IReadOnlyList<SessionReadMark>> ListReadsAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, device_id, read_at FROM session_reads WHERE session_id = $id ORDER BY read_at DESC, device_id";
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<SessionReadMark>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = $"session_reads {reader.GetString(0)}/{reader.GetString(1)}";
            rows.Add(new SessionReadMark(
                reader.GetString(0),
                reader.GetString(1),
                StorageDb.ParseCanonicalTimestamp(
                    StorageDb.ReadText(reader, 2, "read_at", _databasePath, row), "read_at", _databasePath, row)));
        }

        return rows;
    }

    private sealed class MarkReadOp(string sessionId, string deviceId, DateTimeOffset at, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using (var update = Command(connection, transaction, "UPDATE sessions SET unread = 0 WHERE id = $id"))
            {
                update.Parameters.AddWithValue("$id", sessionId);
                if (await update.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) == 0)
                {
                    return false;
                }
            }

            await using var mark = Command(
                connection,
                transaction,
                """
                INSERT INTO session_reads (session_id, device_id, read_at) VALUES ($session, $device, $at)
                ON CONFLICT (session_id, device_id) DO UPDATE SET read_at = excluded.read_at
                """);
            mark.Parameters.AddWithValue("$session", sessionId);
            mark.Parameters.AddWithValue("$device", deviceId);
            mark.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            await mark.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
    }

    // ---- IRemoteDeviceStore ----

    public Task<RemoteDevice> CreateAsync(RemoteDevice device, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        return EnqueueAsync(new CreateRemoteDeviceOp(device, ct), ct);
    }

    public async Task<RemoteDevice?> FindByTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {DeviceColumns} FROM remote_devices WHERE token_hash = $hash LIMIT 1";
        command.Parameters.AddWithValue("$hash", tokenHash);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadDevice(reader) : null;
    }

    public async Task<RemoteDevice?> GetDeviceAsync(string deviceId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {DeviceColumns} FROM remote_devices WHERE id = $id";
        command.Parameters.AddWithValue("$id", deviceId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadDevice(reader) : null;
    }

    public async Task<IReadOnlyList<RemoteDevice>> ListDevicesAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {DeviceColumns} FROM remote_devices ORDER BY created_at DESC, id";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var devices = new List<RemoteDevice>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            devices.Add(ReadDevice(reader));
        }

        return devices;
    }

    public Task<bool> RevokeAsync(string deviceId, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return EnqueueAsync(new DeviceUpdateOp("UPDATE remote_devices SET revoked_at = $at WHERE id = $id", deviceId, at, null, null, null, ct), ct);
    }

    public Task<bool> SetScopesAsync(string deviceId, RemoteDeviceScopes scopes, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return EnqueueAsync(new DeviceUpdateOp("UPDATE remote_devices SET scopes = $value WHERE id = $id", deviceId, null, ((int)scopes).ToString(CultureInfo.InvariantCulture), null, null, ct), ct);
    }

    public Task<bool> SetPushAsync(
        string deviceId,
        string? pushToken,
        string? platform,
        DateTimeOffset? mutedUntil,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return EnqueueAsync(new SetDevicePushOp(deviceId, pushToken, platform, mutedUntil, ct), ct);
    }

    public Task TouchDeviceAsync(string deviceId, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return EnqueueAsync(
            new DeviceUpdateOp("UPDATE remote_devices SET last_seen_at = $at WHERE id = $id", deviceId, at, null, null, null, ct),
            ct);
    }

    private const string DeviceColumns =
        "id, name, token_hash, scopes, created_at, last_seen_at, revoked_at, push_token, push_platform, muted_until";

    private RemoteDevice ReadDevice(SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var row = $"remote device {id}";
        DateTimeOffset? Optional(int ordinal, string column) =>
            StorageDb.ReadOptionalText(reader, ordinal, column, _databasePath, row) is { } value
                ? StorageDb.ParseCanonicalTimestamp(value, column, _databasePath, row)
                : null;

        return new RemoteDevice(
            id,
            StorageDb.ReadText(reader, 1, "name", _databasePath, row),
            StorageDb.ReadText(reader, 2, "token_hash", _databasePath, row),
            (RemoteDeviceScopes)int.Parse(
                StorageDb.ReadText(reader, 3, "scopes", _databasePath, row), NumberStyles.None, CultureInfo.InvariantCulture),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 4, "created_at", _databasePath, row), "created_at", _databasePath, row),
            Optional(5, "last_seen_at"),
            Optional(6, "revoked_at"),
            StorageDb.ReadOptionalText(reader, 7, "push_token", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 8, "push_platform", _databasePath, row),
            Optional(9, "muted_until"));
    }

    private sealed class CreateRemoteDeviceOp(RemoteDevice device, CancellationToken ct) : WriteOp<RemoteDevice>(ct)
    {
        protected override async ValueTask<RemoteDevice> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT INTO remote_devices (id, name, token_hash, scopes, created_at, last_seen_at, revoked_at, push_token, push_platform, muted_until)
                VALUES ($id, $name, $hash, $scopes, $created, $seen, $revoked, $push, $platform, $muted)
                """);
            command.Parameters.AddWithValue("$id", device.Id);
            command.Parameters.AddWithValue("$name", device.Name);
            command.Parameters.AddWithValue("$hash", device.TokenHash);
            command.Parameters.AddWithValue("$scopes", ((int)device.Scopes).ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$created", StorageDb.FormatTimestamp(device.CreatedAt));
            command.Parameters.AddWithValue("$seen", OptionalTimestamp(device.LastSeenAt));
            command.Parameters.AddWithValue("$revoked", OptionalTimestamp(device.RevokedAt));
            command.Parameters.AddWithValue("$push", (object?)device.PushToken ?? DBNull.Value);
            command.Parameters.AddWithValue("$platform", (object?)device.PushPlatform ?? DBNull.Value);
            command.Parameters.AddWithValue("$muted", OptionalTimestamp(device.MutedUntil));
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return device;
        }
    }

    private sealed class DeviceUpdateOp(string sql, string deviceId, DateTimeOffset? at, string? value, string? push, string? platform, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$id", deviceId);
            if (at is { } timestamp)
            {
                command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(timestamp));
            }

            if (value is not null)
            {
                command.Parameters.AddWithValue("$value", value);
            }

            _ = push;
            _ = platform;
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class SetDevicePushOp(
        string deviceId,
        string? pushToken,
        string? platform,
        DateTimeOffset? mutedUntil,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                "UPDATE remote_devices SET push_token = $token, push_platform = $platform, muted_until = $muted WHERE id = $id");
            command.Parameters.AddWithValue("$id", deviceId);
            command.Parameters.AddWithValue("$token", (object?)pushToken ?? DBNull.Value);
            command.Parameters.AddWithValue("$platform", (object?)platform ?? DBNull.Value);
            command.Parameters.AddWithValue("$muted", OptionalTimestamp(mutedUntil));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private static object OptionalTimestamp(DateTimeOffset? value) =>
        value is { } timestamp ? StorageDb.FormatTimestamp(timestamp) : DBNull.Value;

    // ---- IMediaBlobStore ----

    public Task AddAsync(MediaBlob blob, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        return EnqueueAsync(new AddMediaOp(blob, ct), ct);
    }

    public async Task<MediaBlob?> GetMediaAsync(string id, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, session_id, file_name, content_type, size_bytes, sha256, created_at FROM media_blobs WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMedia(reader) : null;
    }

    public Task<bool> DeleteMediaAsync(string id, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return EnqueueAsync(new DeleteMediaOp(id, ct), ct);
    }

    private MediaBlob ReadMedia(SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var row = $"media blob {id}";
        return new MediaBlob(
            id,
            StorageDb.ReadOptionalText(reader, 1, "session_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "file_name", _databasePath, row),
            StorageDb.ReadText(reader, 3, "content_type", _databasePath, row),
            reader.GetInt64(4),
            StorageDb.ReadText(reader, 5, "sha256", _databasePath, row),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 6, "created_at", _databasePath, row), "created_at", _databasePath, row));
    }

    private sealed class AddMediaOp(MediaBlob blob, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT INTO media_blobs (id, session_id, file_name, content_type, size_bytes, sha256, created_at)
                VALUES ($id, $session, $name, $type, $size, $sha, $at)
                """);
            command.Parameters.AddWithValue("$id", blob.Id);
            command.Parameters.AddWithValue("$session", (object?)blob.SessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$name", blob.FileName);
            command.Parameters.AddWithValue("$type", blob.ContentType);
            command.Parameters.AddWithValue("$size", blob.SizeBytes);
            command.Parameters.AddWithValue("$sha", blob.Sha256);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(blob.CreatedAt));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class DeleteMediaOp(string id, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, "DELETE FROM media_blobs WHERE id = $id");
            command.Parameters.AddWithValue("$id", id);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    // ---- INotificationFeedStore ----

    public Task<RemoteNotification> AddAsync(
        string? sessionId,
        string kind,
        string title,
        string body,
        string? dedupeKey,
        DateTimeOffset createdAt,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return EnqueueAsync(new AddNotificationOp(sessionId, kind, title ?? string.Empty, body ?? string.Empty, dedupeKey, createdAt, ct), ct);
    }

    public async Task<IReadOnlyList<RemoteNotification>> ListNotificationsAsync(int limit, bool unreadOnly, CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, session_id, kind, title, body, dedupe_key, created_at, read_at FROM remote_notifications" +
            (unreadOnly ? " WHERE read_at IS NULL" : string.Empty) +
            " ORDER BY id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RemoteNotification>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadNotification(reader));
        }

        return rows;
    }

    public Task<bool> MarkReadAsync(long id, DateTimeOffset at, CancellationToken ct) =>
        EnqueueAsync(new MarkNotificationOp(id, at, ct), ct);

    public Task<int> MarkAllReadAsync(DateTimeOffset at, CancellationToken ct) =>
        EnqueueAsync(new MarkAllNotificationsOp(at, ct), ct);

    private RemoteNotification ReadNotification(SqliteDataReader reader)
    {
        var id = reader.GetInt64(0);
        var row = $"remote_notifications {id}";
        return new RemoteNotification(
            id,
            StorageDb.ReadOptionalText(reader, 1, "session_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "kind", _databasePath, row),
            StorageDb.ReadText(reader, 3, "title", _databasePath, row),
            StorageDb.ReadText(reader, 4, "body", _databasePath, row),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 6, "created_at", _databasePath, row), "created_at", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 7, "read_at", _databasePath, row) is { } readAt
                ? StorageDb.ParseCanonicalTimestamp(readAt, "read_at", _databasePath, row)
                : null,
            StorageDb.ReadOptionalText(reader, 5, "dedupe_key", _databasePath, row));
    }

    private sealed class AddNotificationOp(
        string? sessionId,
        string kind,
        string title,
        string body,
        string? dedupeKey,
        DateTimeOffset createdAt,
        CancellationToken ct) : WriteOp<RemoteNotification>(ct)
    {
        protected override async ValueTask<RemoteNotification> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT INTO remote_notifications (session_id, kind, title, body, dedupe_key, created_at)
                VALUES ($session, $kind, $title, $body, $dedupe, $at);
                SELECT last_insert_rowid();
                """);
            command.Parameters.AddWithValue("$session", (object?)sessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$body", body);
            command.Parameters.AddWithValue("$dedupe", (object?)dedupeKey ?? DBNull.Value);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(createdAt));
            var id = Convert.ToInt64(await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false), CultureInfo.InvariantCulture);
            return new RemoteNotification(id, sessionId, kind, title, body, createdAt, null, dedupeKey);
        }
    }

    private sealed class MarkNotificationOp(long id, DateTimeOffset at, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, "UPDATE remote_notifications SET read_at = COALESCE(read_at, $at) WHERE id = $id");
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class MarkAllNotificationsOp(DateTimeOffset at, CancellationToken ct) : WriteOp<int>(ct)
    {
        protected override async ValueTask<int> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(connection, transaction, "UPDATE remote_notifications SET read_at = $at WHERE read_at IS NULL");
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ---- ITypedFormStore ----

    public Task<TypedFormRecord> AddAsync(TypedFormRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        return EnqueueAsync(new AddTypedFormOp(record, ct), ct);
    }

    public async Task<TypedFormRecord?> GetFormAsync(string id, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, session_id, title, schema_json, response_json, status, created_at, updated_at, cancelled_at FROM typed_forms WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadTypedForm(reader) : null;
    }

    public async Task<IReadOnlyList<TypedFormRecord>> ListFormsAsync(string? sessionId, string? status, CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var conditions = new List<string>();
        if (sessionId is not null)
        {
            conditions.Add("session_id = $session");
            command.Parameters.AddWithValue("$session", sessionId);
        }

        if (status is not null)
        {
            conditions.Add("status = $status");
            command.Parameters.AddWithValue("$status", status);
        }

        command.CommandText =
            "SELECT id, session_id, title, schema_json, response_json, status, created_at, updated_at, cancelled_at FROM typed_forms" +
            (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : string.Empty) +
            " ORDER BY created_at DESC, id";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<TypedFormRecord>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadTypedForm(reader));
        }

        return rows;
    }

    public Task<bool> CompleteFormAsync(
        string id,
        string status,
        string? responseJson,
        DateTimeOffset updatedAt,
        DateTimeOffset? cancelledAt,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return EnqueueAsync(new CompleteTypedFormOp(id, status, responseJson, updatedAt, cancelledAt, ct), ct);
    }

    private TypedFormRecord ReadTypedForm(SqliteDataReader reader)
    {
        var id = reader.GetString(0);
        var row = $"typed_forms {id}";
        DateTimeOffset At(int ordinal, string column) =>
            StorageDb.ParseCanonicalTimestamp(StorageDb.ReadText(reader, ordinal, column, _databasePath, row), column, _databasePath, row);

        return new TypedFormRecord(
            id,
            StorageDb.ReadOptionalText(reader, 1, "session_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "title", _databasePath, row),
            StorageDb.ReadText(reader, 3, "schema_json", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 4, "response_json", _databasePath, row),
            StorageDb.ReadText(reader, 5, "status", _databasePath, row),
            At(6, "created_at"),
            At(7, "updated_at"),
            StorageDb.ReadOptionalText(reader, 8, "cancelled_at", _databasePath, row) is { } cancelled
                ? StorageDb.ParseCanonicalTimestamp(cancelled, "cancelled_at", _databasePath, row)
                : null);
    }

    private sealed class AddTypedFormOp(TypedFormRecord record, CancellationToken ct) : WriteOp<TypedFormRecord>(ct)
    {
        protected override async ValueTask<TypedFormRecord> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT INTO typed_forms (id, session_id, title, schema_json, response_json, status, created_at, updated_at, cancelled_at)
                VALUES ($id, $session, $title, $schema, $response, $status, $created, $updated, $cancelled)
                """);
            command.Parameters.AddWithValue("$id", record.Id);
            command.Parameters.AddWithValue("$session", (object?)record.SessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$title", record.Title);
            command.Parameters.AddWithValue("$schema", record.SchemaJson);
            command.Parameters.AddWithValue("$response", (object?)record.ResponseJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$status", record.Status);
            command.Parameters.AddWithValue("$created", StorageDb.FormatTimestamp(record.CreatedAt));
            command.Parameters.AddWithValue("$updated", StorageDb.FormatTimestamp(record.UpdatedAt));
            command.Parameters.AddWithValue("$cancelled", OptionalTimestamp(record.CancelledAt));
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return record;
        }
    }

    private sealed class CompleteTypedFormOp(
        string id,
        string status,
        string? responseJson,
        DateTimeOffset updatedAt,
        DateTimeOffset? cancelledAt,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                UPDATE typed_forms
                SET status = $status, response_json = $response, updated_at = $updated, cancelled_at = $cancelled
                WHERE id = $id AND status = 'pending'
                """);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$response", (object?)responseJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$updated", StorageDb.FormatTimestamp(updatedAt));
            command.Parameters.AddWithValue("$cancelled", OptionalTimestamp(cancelledAt));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    // ---- generic API input idempotency and session usage totals ----

    /// <summary>Reads one API input record; used by session-create idempotency (#15).</summary>
    public async Task<ApiInputRecord?> GetApiInputAsync(string inputId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputId);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT input_id, kind, session_id, result_json, created_at FROM api_inputs WHERE input_id = $input";
        command.Parameters.AddWithValue("$input", inputId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = $"api_inputs {inputId}";
        return new ApiInputRecord(
            reader.GetString(0),
            reader.GetString(1),
            StorageDb.ReadOptionalText(reader, 2, "session_id", _databasePath, row),
            reader.GetString(3),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 4, "created_at", _databasePath, row), "created_at", _databasePath, row));
    }

    /// <summary>Inserts an API input record if unused; false when the input id already exists.</summary>
    public Task<bool> AddApiInputAsync(string inputId, string kind, string? sessionId, string resultJson, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return EnqueueAsync(new AddApiInputOp(inputId, kind, sessionId, resultJson, DateTimeOffset.UtcNow, ct), ct);
    }

    private sealed class AddApiInputOp(
        string inputId,
        string kind,
        string? sessionId,
        string resultJson,
        DateTimeOffset createdAt,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT OR IGNORE INTO api_inputs (input_id, kind, session_id, result_json, created_at)
                VALUES ($input, $kind, $session, $result, $at)
                """);
            command.Parameters.AddWithValue("$input", inputId);
            command.Parameters.AddWithValue("$kind", kind);
            command.Parameters.AddWithValue("$session", (object?)sessionId ?? DBNull.Value);
            command.Parameters.AddWithValue("$result", resultJson);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(createdAt));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    /// <summary>
    /// Aggregates the recorded token usage of a session: messages and compactions with sequence below
    /// <paramref name="beforeSeq"/>, plus auxiliary requests (title and similar, which carry no sequence).
    /// </summary>
    public async Task<TokenUsage> GetTokenUsageAsync(string sessionId, long beforeSeq, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        var total = TokenUsage.Empty;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT usage_json FROM messages
                WHERE session_id = $id AND seq < $before AND usage_json IS NOT NULL
                UNION ALL
                SELECT usage_json FROM session_compactions
                WHERE session_id = $id AND seq < $before AND usage_json IS NOT NULL
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$before", beforeSeq);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0) && MessageJson.ParseUsage(reader.GetFieldValue<byte[]>(0)) is { } usage)
                {
                    total += usage;
                }
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                SELECT input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cache_write_1h_tokens
                FROM session_usage WHERE session_id = $id
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                total += new TokenUsage(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4));
            }
        }

        return total;
    }
}
