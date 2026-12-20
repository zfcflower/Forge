using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

public sealed partial class SqliteSessionStore
{
    /// <inheritdoc />
    public async Task RecordAsync(SessionUsageRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        StoragePaths.SafeSegment(record.SessionId, nameof(record));
        ArgumentException.ThrowIfNullOrWhiteSpace(record.Source);
        await EnqueueAsync(new RecordSessionUsageOp(record, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SessionUsageRecord>> ListAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT session_id, source, provider, model, input_tokens, output_tokens,
                   cache_read_tokens, cache_write_tokens, cache_write_1h_tokens, at
            FROM session_usage WHERE session_id = $id ORDER BY id
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        var rows = new List<SessionUsageRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = StorageDb.ReadText(reader, 0, "session_id", _databasePath, "session usage row");
            var row = $"session usage row of {id}";
            rows.Add(new SessionUsageRecord(
                id,
                StorageDb.ReadText(reader, 1, "source", _databasePath, row),
                new TokenUsage(
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetInt32(7),
                    reader.GetInt32(8)),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                StorageDb.ParseCanonicalTimestamp(
                    StorageDb.ReadText(reader, 9, "at", _databasePath, row),
                    "at",
                    _databasePath,
                    row)));
        }

        return rows;
    }

    private sealed class RecordSessionUsageOp(SessionUsageRecord record, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            await using var command = Command(
                connection,
                transaction,
                """
                INSERT INTO session_usage
                    (session_id, source, provider, model, input_tokens, output_tokens,
                     cache_read_tokens, cache_write_tokens, cache_write_1h_tokens, at)
                VALUES ($session, $source, $provider, $model, $input, $output, $cacheRead, $cacheWrite, $cacheWrite1h, $at)
                """);
            command.Parameters.AddWithValue("$session", record.SessionId);
            command.Parameters.AddWithValue("$source", record.Source);
            command.Parameters.AddWithValue("$provider", (object?)record.ProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", (object?)record.Model ?? DBNull.Value);
            command.Parameters.AddWithValue("$input", record.Usage.InputTokens);
            command.Parameters.AddWithValue("$output", record.Usage.OutputTokens);
            command.Parameters.AddWithValue("$cacheRead", record.Usage.CacheReadTokens);
            command.Parameters.AddWithValue("$cacheWrite", record.Usage.CacheWriteTokens);
            command.Parameters.AddWithValue("$cacheWrite1h", record.Usage.CacheWrite1hTokens);
            var at = record.At == default ? DateTimeOffset.UtcNow : record.At.ToUniversalTime();
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
    }
}
