using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// The <c>sub_agent_state</c> half of the store: a spawned child's agent id, kind, model and last run end, which is what
/// lets the next process continue it instead of forgetting it (forge-core "子 Agent 复用"). A child the user drives has no
/// row here: its own session row already restores it.
/// <para>The write rides the store's writer queue like every other write, so it is serialized with appends and drained by
/// <see cref="DisposeAsync"/> - a graceful close never loses the row a finished child was given.</para>
/// </summary>
public sealed partial class SqliteSessionStore
{
    /// <inheritdoc />
    public Task SaveSubAgentStateAsync(SubAgentState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        return EnqueueAsync(new SubAgentStateOp(state, ct), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RestorableSubAgent>> LoadSubAgentStatesAsync(
        string rootSessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootSessionId);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The whole tree below the root: a child of a child is as continuable as a direct child, and the walk gives its depth
        // (the one a resumed instance needs for its own spawning), the directory it ran in, and the session whose tree it
        // belongs to - a user-driven session owns itself and everything below it, everything else stays with the root.
        command.CommandText = """
            WITH RECURSIVE tree(id, depth) AS (
                SELECT $root, 0
                UNION
                SELECT sessions.id, tree.depth + 1
                FROM sessions JOIN tree ON sessions.parent_session_id = tree.id
                WHERE tree.depth < 1024)
            SELECT state.session_id, state.agent_id, state.kind, state.model, state.provider, state.thinking,
                   state.finished_at, state.reusable, state.max_output, state.task,
                   sessions.workspace_path, tree.depth, $root
            FROM sub_agent_state state
            JOIN tree ON tree.id = state.session_id
            JOIN sessions ON sessions.id = state.session_id
            WHERE tree.depth > 0 AND sessions.status <> 'Deleted'
            ORDER BY tree.depth, state.session_id
            """;
        command.Parameters.AddWithValue("$root", rootSessionId);
        var states = new List<RestorableSubAgent>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            states.Add(ReadRestorable(reader));
        }

        return states;
    }

    /// <inheritdoc />
    public async Task<RestorableSubAgent?> FindSubAgentStateAsync(
        string rootSessionId,
        string id,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The whole-tree read cut to the one child an explicit resumeId names, by its agent id or its child session id the
        // way the model typed it: the tree walk and the columns stay the same, so both reads build the same instance.
        command.CommandText = """
            WITH RECURSIVE tree(id, depth) AS (
                SELECT $root, 0
                UNION
                SELECT sessions.id, tree.depth + 1
                FROM sessions JOIN tree ON sessions.parent_session_id = tree.id
                WHERE tree.depth < 1024)
            SELECT state.session_id, state.agent_id, state.kind, state.model, state.provider, state.thinking,
                   state.finished_at, state.reusable, state.max_output, state.task,
                   sessions.workspace_path, tree.depth, $root
            FROM sub_agent_state state
            JOIN tree ON tree.id = state.session_id
            JOIN sessions ON sessions.id = state.session_id
            WHERE tree.depth > 0
              AND sessions.status <> 'Deleted'
              AND (state.agent_id = $id COLLATE NOCASE OR state.session_id = $id COLLATE NOCASE)
            ORDER BY tree.depth, state.session_id
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$root", rootSessionId);
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRestorable(reader) : null;
    }

    /// <summary>
    /// One row of the state read; the whole-tree and the single-child queries select the same columns in the same order.
    /// </summary>
    private RestorableSubAgent ReadRestorable(SqliteDataReader reader)
    {
        var sessionId = StorageDb.ReadText(reader, 0, "session_id", _databasePath, "a sub-agent state row");
        var row = $"sub-agent state {sessionId}";
        var thinking = reader.IsDBNull(5)
            ? ThinkingEffort.Off
            : Enum.TryParse<ThinkingEffort>(reader.GetString(5), ignoreCase: true, out var parsed)
                ? parsed
                : ThinkingEffort.Off;
        var model = new ModelSettings(
            StorageDb.ReadText(reader, 3, "model", _databasePath, row),
            thinking,
            reader.IsDBNull(8) ? null : (int)reader.GetInt64(8),
            reader.IsDBNull(4) ? null : reader.GetString(4));
        var state = new SubAgentState(
            sessionId,
            StorageDb.ReadText(reader, 1, "agent_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "kind", _databasePath, row),
            model,
            reader.IsDBNull(6)
                ? null
                : StorageDb.ParseCanonicalTimestamp(reader.GetString(6), "finished_at", _databasePath, row))
        {
            Reusable = reader.GetInt64(7) != 0,
            Task = reader.IsDBNull(9) ? null : reader.GetString(9),
        };
        return new RestorableSubAgent(
            state,
            StorageDb.ReadText(reader, 10, "workspace_path", _databasePath, row),
            (int)reader.GetInt64(11),
            StorageDb.ReadText(reader, 12, "owning_session", _databasePath, row));
    }

    /// <summary>One child's state, upserted by session id: the spawn writes a row without an end, each run end rewrites it.</summary>
    private sealed class SubAgentStateOp(SubAgentState state, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO sub_agent_state
                    (session_id, agent_id, kind, model, provider, thinking, max_output, task, finished_at, reusable)
                VALUES ($session, $agent, $kind, $model, $provider, $thinking, $maxOutput, $task, $finished, $reusable)
                ON CONFLICT(session_id) DO UPDATE SET
                    agent_id    = excluded.agent_id,
                    kind        = excluded.kind,
                    model       = excluded.model,
                    provider    = excluded.provider,
                    thinking    = excluded.thinking,
                    max_output  = excluded.max_output,
                    task        = excluded.task,
                    finished_at = excluded.finished_at,
                    reusable    = excluded.reusable
                """;
            command.Parameters.AddWithValue("$session", state.SessionId);
            command.Parameters.AddWithValue("$agent", state.AgentId);
            command.Parameters.AddWithValue("$kind", state.Kind);
            command.Parameters.AddWithValue("$model", state.Model.Model);
            command.Parameters.AddWithValue("$provider", (object?)state.Model.ProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$thinking", state.Model.Thinking.ToString());
            command.Parameters.AddWithValue("$maxOutput", (object?)state.Model.MaxOutputTokens ?? DBNull.Value);
            command.Parameters.AddWithValue("$task", (object?)state.Task ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$finished",
                state.FinishedAt is { } finishedAt ? StorageDb.FormatTimestamp(finishedAt) : DBNull.Value);
            command.Parameters.AddWithValue("$reusable", state.Reusable ? 1 : 0);
            var applied = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
            // The claim rides the same transaction as the row: a run with no end recorded is work this process is
            // holding right now, and one that ended releases the claim for good.
            if (state.FinishedAt is null)
            {
                await WriteClaimAsync(
                    connection,
                    transaction,
                    RunClaimKind.SubAgent,
                    state.SessionId,
                    string.Empty,
                    DateTimeOffset.UtcNow).ConfigureAwait(false);
            }
            else
            {
                await DeleteClaimAsync(connection, transaction, RunClaimKind.SubAgent, state.SessionId, string.Empty)
                    .ConfigureAwait(false);
            }

            return applied;
        }
    }
}
