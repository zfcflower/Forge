using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// The <c>provider_sessions</c> half of the store (forge-core-storage R5): one root session's ACP agent session state - which
/// provider served it, the agent's own session id, and the directory, branch and agent identity it was created under. A row
/// that no longer matches the session is invalidated by deleting it (archive or restore, a branch rename, a purge); the
/// provider's own continuation check (forge-acp R4) reads the rest.
/// <para>The write rides the store's writer queue like every other write, so it is serialized with appends and drained by
/// <see cref="DisposeAsync"/>.</para>
/// </summary>
public sealed partial class SqliteSessionStore
{
    /// <inheritdoc />
    public async Task<ProviderSession?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT session_id, provider_id, agent_session_id, cwd, branch, agent_id, agent_version, updated_at " +
            "FROM provider_sessions WHERE session_id = $session";
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = $"provider session {sessionId}";
        return new ProviderSession(
            StorageDb.ReadText(reader, 0, "session_id", _databasePath, row),
            StorageDb.ReadText(reader, 1, "provider_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "agent_session_id", _databasePath, row),
            StorageDb.ReadText(reader, 3, "cwd", _databasePath, row),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 7, "updated_at", _databasePath, row),
                "updated_at",
                _databasePath,
                row));
    }

    /// <inheritdoc />
    public async Task SaveAsync(ProviderSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        StoragePaths.SafeSegment(session.SessionId, nameof(session));
        await EnqueueAsync(new SaveProviderSessionOp(session, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnqueueAsync(new DeleteProviderSessionOp(sessionId, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Invalidates one session's continuation inside an op that has opened a connection (status change, purge).</summary>
    private static Task InvalidateProviderSessionAsync(SqliteConnection connection, SqliteTransaction transaction, string sessionId) =>
        InvalidateProviderSessionsAsync(connection, transaction, "DELETE FROM provider_sessions WHERE session_id = $session", command => command.Parameters.AddWithValue("$session", sessionId));

    /// <summary>Invalidates every continuation of one worktree's branch inside the branch-rename transaction.</summary>
    private static Task InvalidateBranchProviderSessionsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string projectId,
        string key,
        string branch) =>
        InvalidateProviderSessionsAsync(
            connection,
            transaction,
            "DELETE FROM provider_sessions WHERE session_id IN (SELECT id FROM sessions WHERE project_id = $project AND occupancy_key = $key AND branch = $branch)",
            command =>
            {
                command.Parameters.AddWithValue("$project", projectId);
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$branch", branch);
            });

    private static async Task InvalidateProviderSessionsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        Action<SqliteCommand> bind)
    {
        // A database from before v24 has no table yet: the rows cannot exist and the invalidation is a no-op.
        if (!await TableExistsAsync(connection, transaction, "provider_sessions").ConfigureAwait(false))
        {
            return;
        }

        await using var command = Command(connection, transaction, sql);
        bind(command);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Upserts one session's ACP continuation state.</summary>
    private sealed class SaveProviderSessionOp(ProviderSession session, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO provider_sessions
                    (session_id, provider_id, agent_session_id, cwd, branch, agent_id, agent_version, updated_at)
                VALUES ($session, $provider, $agentSession, $cwd, $branch, $agentId, $agentVersion, $updatedAt)
                ON CONFLICT(session_id) DO UPDATE SET
                    provider_id      = excluded.provider_id,
                    agent_session_id = excluded.agent_session_id,
                    cwd              = excluded.cwd,
                    branch           = excluded.branch,
                    agent_id         = excluded.agent_id,
                    agent_version    = excluded.agent_version,
                    updated_at       = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$session", session.SessionId);
            command.Parameters.AddWithValue("$provider", session.ProviderId);
            command.Parameters.AddWithValue("$agentSession", session.AgentSessionId);
            // The directory is stored the way the occupancy key spells it (forge-core-storage R5): full, no trailing
            // separator, upper-cased on Windows, so a directory named two ways is one directory on every comparison.
            command.Parameters.AddWithValue("$cwd", OccupancyKey.Compute(session.Cwd, session.Cwd));
            command.Parameters.AddWithValue("$branch", (object?)session.Branch ?? DBNull.Value);
            command.Parameters.AddWithValue("$agentId", (object?)session.AgentId ?? DBNull.Value);
            command.Parameters.AddWithValue("$agentVersion", (object?)session.AgentVersion ?? DBNull.Value);
            command.Parameters.AddWithValue("$updatedAt", StorageDb.FormatTimestamp(session.UpdatedAt));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class DeleteProviderSessionOp(string sessionId, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            if (!await TableExistsAsync(connection, transaction, "provider_sessions").ConfigureAwait(false))
            {
                return false;
            }

            await using var command = Command(connection, transaction, "DELETE FROM provider_sessions WHERE session_id = $session");
            command.Parameters.AddWithValue("$session", sessionId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }
}
