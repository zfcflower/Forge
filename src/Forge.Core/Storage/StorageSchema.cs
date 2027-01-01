using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// Ordered migrations for <c>forge.db</c>, recorded in <c>PRAGMA user_version</c>. Step 0 is the schema as it was
/// before versioning existed, so a database written by an earlier build is upgraded in place; each step runs in one
/// <c>BEGIN IMMEDIATE</c> transaction and the version is bumped inside it, so an interrupted upgrade leaves the
/// previous version behind. A file whose version is higher than this build knows is refused instead of downgraded.
/// </summary>
internal static partial class StorageSchema
{
    /// <summary>Schema version this build writes and reads.</summary>
    public const int Version = 36;

    public const string StatusActive = "Active";
    public const string StatusArchived = "Archived";
    public const string StatusDeleted = "Deleted";
    public const string OriginCold = "cold";
    public const string OriginSummary = "summary";
    public const string OriginBlank = "blank";
    public const string OriginResume = "resume";
    public const string KindRepository = "Repository";
    public const string KindGeneral = "General";
    public const string TodoPending = "Pending";
    public const string TodoInProgress = "InProgress";
    public const string TodoPaused = "Paused";
    public const string TodoDone = "Done";
    public const string TodoOriginAgent = "agent";
    public const string TodoOriginUser = "user";

    /// <summary>
    /// Step 0's schema, which the V1 step creates a new file from. The historical <c>sessions.child_driver</c> column
    /// instead of getting a ladder step: <c>CREATE TABLE IF NOT EXISTS</c> leaves an existing table untouched, so a file
    /// written before the column existed keeps failing when it is read (deliberate - the product is unreleased, so an old
    /// database is deleted and rebuilt rather than migrated).
    /// </summary>
    private const string BaseSchemaSql = """
        CREATE TABLE IF NOT EXISTS sessions (
            id TEXT PRIMARY KEY,
            workspace_path TEXT NOT NULL,
            title TEXT NOT NULL,
            created_at TEXT NOT NULL,
            child_driver TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_sessions_workspace ON sessions (workspace_path, created_at DESC);

        CREATE TABLE IF NOT EXISTS messages (
            session_id TEXT NOT NULL,
            seq INTEGER NOT NULL,
            role TEXT NOT NULL,
            content_json TEXT NOT NULL,
            usage_json TEXT,
            model_key TEXT NULL,
            injected_tokens INTEGER NOT NULL DEFAULT 0,
            at TEXT NOT NULL,
            PRIMARY KEY (session_id, seq)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS session_compactions (
            session_id TEXT NOT NULL,
            seq INTEGER NOT NULL,
            status TEXT NOT NULL,
            reason TEXT NOT NULL,
            summary TEXT NOT NULL,
            provider TEXT NULL,
            model TEXT NULL,
            keep_seq INTEGER NULL,
            error TEXT NULL,
            usage_json TEXT NULL,
            metadata_json TEXT NULL,
            native_json TEXT NULL,
            input_id TEXT NULL,
            error_type TEXT NULL,
            input_delivery TEXT NULL,
            credential_id TEXT NULL,
            at TEXT NOT NULL,
            PRIMARY KEY (session_id, seq)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_session_compactions_session ON session_compactions (session_id, status, seq);
        """;

    private const string SessionColumnsSql = """
        ALTER TABLE sessions ADD COLUMN project_id TEXT;
        ALTER TABLE sessions ADD COLUMN worktree_path TEXT;
        ALTER TABLE sessions ADD COLUMN branch TEXT;
        ALTER TABLE sessions ADD COLUMN parent_session_id TEXT;
        ALTER TABLE sessions ADD COLUMN agent_kind TEXT;
        ALTER TABLE sessions ADD COLUMN task TEXT;
        ALTER TABLE sessions ADD COLUMN status TEXT NOT NULL DEFAULT 'Active';
        ALTER TABLE sessions ADD COLUMN last_active_at TEXT NOT NULL DEFAULT '';
        ALTER TABLE sessions ADD COLUMN last_active_ticks INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE sessions ADD COLUMN model TEXT NULL;
        ALTER TABLE sessions ADD COLUMN model_provider TEXT NULL;
        ALTER TABLE sessions ADD COLUMN model_effort INTEGER NULL;
        """;

    private const string V1SchemaSql = """
        CREATE INDEX IF NOT EXISTS ix_sessions_project ON sessions (project_id, last_active_ticks DESC);
        CREATE INDEX IF NOT EXISTS ix_sessions_worktree ON sessions (worktree_path, last_active_ticks DESC);
        CREATE INDEX IF NOT EXISTS ix_sessions_parent ON sessions (parent_session_id, last_active_ticks DESC);
        CREATE INDEX IF NOT EXISTS ix_sessions_status ON sessions (status, last_active_ticks DESC);
        CREATE INDEX IF NOT EXISTS ix_sessions_active ON sessions (last_active_ticks DESC);

        CREATE TABLE IF NOT EXISTS projects (
            id         TEXT PRIMARY KEY,
            name       TEXT NOT NULL,
            root_path  TEXT NOT NULL,
            root_key   TEXT NOT NULL,
            kind       TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            added_at   TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_projects_root_key ON projects (root_key);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_projects_general ON projects (kind) WHERE kind = 'General';
        CREATE INDEX IF NOT EXISTS ix_projects_order ON projects (sort_order, added_at);

        CREATE TABLE IF NOT EXISTS todos (
            id             TEXT PRIMARY KEY,
            session_id     TEXT NOT NULL,
            title          TEXT NOT NULL,
            status         TEXT NOT NULL,
            note           TEXT NULL,
            order_index    INTEGER NOT NULL,
            updated_at     TEXT NOT NULL,
            artifacts_json TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_todos_session ON todos (session_id, order_index);

        CREATE TABLE IF NOT EXISTS ui_state (
            key        TEXT PRIMARY KEY,
            version    INTEGER NOT NULL,
            json       TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS turn_checkpoints (
            session_id    TEXT NOT NULL,
            turn          INTEGER NOT NULL,
            worktree_path TEXT NOT NULL,
            tree_before   TEXT NOT NULL,
            tree_after    TEXT NULL,
            started_at    TEXT NOT NULL,
            ended_at      TEXT NULL,
            PRIMARY KEY (session_id, turn)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS turn_metrics (
            session_id            TEXT NOT NULL,
            turn                  INTEGER NOT NULL,
            started_at            TEXT NOT NULL,
            ended_at              TEXT NOT NULL,
            provider              TEXT NULL,
            model                 TEXT NULL,
            status                TEXT NOT NULL,
            error                 TEXT NULL,
            input_tokens          INTEGER NULL,
            output_tokens         INTEGER NULL,
            cache_read_tokens     INTEGER NULL,
            cache_write_tokens    INTEGER NULL,
            cache_write_1h_tokens INTEGER NULL,
            tool_calls            INTEGER NULL,
            stream_ms             INTEGER NOT NULL,
            effort                TEXT NULL,
            last_seq              INTEGER NULL,
            steps_json            TEXT NULL,
            spill_count           INTEGER NULL,
            spill_bytes           INTEGER NULL,
            PRIMARY KEY (session_id, turn)
        ) WITHOUT ROWID;
        """;

    /// <summary>
    /// The state a spawned sub-agent needs to be continued by the next process (forge-core "子 Agent 复用"). It rides no
    /// schema step: the product is unreleased and a new side table is created with <c>IF NOT EXISTS</c> on every open, so a
    /// file written before the table existed gains it without a ladder step and without touching <c>sessions</c>.
    /// </summary>
    private const string SubAgentStateSql = """
        CREATE TABLE IF NOT EXISTS sub_agent_state (
            session_id     TEXT PRIMARY KEY,
            agent_id       TEXT NOT NULL,
            kind           TEXT NOT NULL,
            model          TEXT NOT NULL,
            provider       TEXT NULL,
            thinking       TEXT NULL,
            max_output     INTEGER NULL,
            task           TEXT NULL,
            finished_at    TEXT NULL,
            reusable       INTEGER NOT NULL DEFAULT 1
        );
        """;

    private const string V2SchemaSql = """
        ALTER TABLE todos ADD COLUMN commit_subject TEXT NULL;
        ALTER TABLE todos ADD COLUMN summary TEXT NULL;
        ALTER TABLE todos ADD COLUMN verification TEXT NULL;
        ALTER TABLE todos ADD COLUMN commit_id TEXT NULL;
        ALTER TABLE todos ADD COLUMN commit_error TEXT NULL;

        CREATE TABLE IF NOT EXISTS plan_summaries (
            session_id TEXT PRIMARY KEY,
            text       TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        """;

    private const string V4SchemaSql = """
        CREATE TABLE IF NOT EXISTS todo_groups (
            id          TEXT PRIMARY KEY,
            session_id  TEXT NOT NULL,
            title       TEXT NOT NULL,
            order_index INTEGER NOT NULL,
            updated_at  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_todo_groups_session ON todo_groups (session_id, order_index);

        ALTER TABLE todos ADD COLUMN group_id TEXT NULL;
        ALTER TABLE todos ADD COLUMN origin TEXT NOT NULL DEFAULT 'agent';
        CREATE INDEX IF NOT EXISTS ix_todos_group ON todos (session_id, group_id, order_index);
        """;

    /// <summary>
    /// Every timestamp column of <c>forge.db</c>, with the columns that identify its row. The v3 step repairs stored
    /// values against this list and builds the write guards from it, so a column added to the schema later has one
    /// place to register. A legacy table the ladder itself never creates - <c>artifacts</c> from older databases - is
    /// registered here all the same and guarded by its owner through <see cref="EnsureOwnedTimestampsAsync"/>.
    /// </summary>
    private static readonly (string Table, string[] Key, string[] Columns)[] TimestampColumns =
    [
        ("sessions", ["id"], ["created_at", "last_active_at", "deleted_at", "archived_at"]),
        ("messages", ["session_id", "seq"], ["at"]),
        ("session_compactions", ["session_id", "seq"], ["at"]),
        ("projects", ["id"], ["added_at", "closed_at"]),
        ("todos", ["id"], ["updated_at"]),
        ("sub_agent_state", ["session_id"], ["finished_at"]),
        ("background_jobs", ["owner_session_id", "id"], ["started_at"]),
        ("session_message_outbox", ["id"], ["created_at"]),
        ("run_claims", ["kind", "scope", "target"], ["started_at"]),
        ("ui_state", ["key"], ["updated_at"]),
        ("turn_checkpoints", ["session_id", "turn"], ["started_at", "ended_at"]),
        ("turn_metrics", ["session_id", "turn"], ["started_at", "ended_at"]),
        ("plan_summaries", ["session_id"], ["updated_at"]),
        ("todo_groups", ["id"], ["updated_at"]),
        ("storage_notices", ["id"], ["created_at", "acknowledged_at"]),
        ("automation_runs", ["id"], ["started_at", "ended_at", "resume_at"]),
        ("artifacts", ["id"], ["at"]),
        ("provider_sessions", ["session_id"], ["updated_at"]),
        ("session_usage", ["id"], ["at"]),
        ("session_inbox", ["seq"], ["enqueued_at"]),
        ("session_reverts", ["session_id"], ["staged_at"]),
        ("remote_devices", ["id"], ["created_at", "last_seen_at", "revoked_at", "muted_until"]),
        ("session_reads", ["session_id", "device_id"], ["read_at"]),
        ("media_blobs", ["id"], ["created_at"]),
        ("remote_notifications", ["id"], ["created_at", "read_at"]),
        ("typed_forms", ["id"], ["created_at", "updated_at", "cancelled_at"]),
        ("api_inputs", ["input_id"], ["created_at"]),
    ];

    /// <summary>
    /// Auxiliary per-request usage of a session (a background title request's tokens and model). The v33 step creates it
    /// for an older database while a fresh one gets it from the V1 build; <c>SqliteSessionStore.Lifecycle.cs</c> deletes
    /// the rows with their session.
    /// </summary>
    private const string SessionUsageSql = """
        CREATE TABLE IF NOT EXISTS session_usage (
            id                    INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id            TEXT NOT NULL,
            source                TEXT NOT NULL,
            provider              TEXT NULL,
            model                 TEXT NULL,
            input_tokens          INTEGER NOT NULL,
            output_tokens         INTEGER NOT NULL,
            cache_read_tokens     INTEGER NOT NULL,
            cache_write_tokens    INTEGER NOT NULL,
            cache_write_1h_tokens INTEGER NOT NULL,
            at                    TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_session_usage_session ON session_usage (session_id, id);
        """;

    /// <summary>
    /// The ACP provider's continuation state of a root session: which provider served it, the agent's
    /// own session id, and the directory, branch and agent identity it was created under. The v24 step creates it and a fresh
    /// database gets it from the V1 build; `SqliteSessionStore.Lifecycle.cs` deletes the row with its session.
    /// </summary>
    public const string ProviderSessionsSql = """
        CREATE TABLE IF NOT EXISTS provider_sessions (
            session_id       TEXT PRIMARY KEY,
            provider_id      TEXT NOT NULL,
            agent_session_id TEXT NOT NULL,
            cwd              TEXT NOT NULL,
            branch           TEXT NULL,
            agent_id         TEXT NULL,
            agent_version    TEXT NULL,
            updated_at       TEXT NOT NULL
        );
        """;

    private const string StorageNoticesSql = """
        CREATE TABLE IF NOT EXISTS storage_notices (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            kind            TEXT NOT NULL,
            payload_json    TEXT NOT NULL,
            created_at      TEXT NOT NULL,
            acknowledged_at TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_storage_notices_pending ON storage_notices (id) WHERE acknowledged_at IS NULL;
        """;

    private const string OccupancyIndexSql =
        "CREATE UNIQUE INDEX IF NOT EXISTS ux_sessions_occupancy ON sessions (occupancy_key) " +
        "WHERE status = 'Active' AND parent_session_id IS NULL";

    private const string DropFallbackTablesSql = "DROP TABLE IF EXISTS messages_text;";

    /// <summary>
    /// The session write journal's side table: which paths each session's own tool calls changed in a worktree, so a
    /// shared worktree's edits by another session can be told apart from this session's own. It is not a ladder step — the
    /// product is unreleased, so like <c>sub_agent_state</c> it is created idempotently on every open.
    /// </summary>
    private const string SessionWrittenPathsSql = """
        CREATE TABLE IF NOT EXISTS session_written_paths (
            session_id    TEXT NOT NULL,
            worktree_path TEXT NOT NULL,
            path          TEXT NOT NULL,
            PRIMARY KEY (session_id, worktree_path, path)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_session_written_paths_worktree ON session_written_paths (worktree_path);
        """;

    /// <summary>
    /// Brings the database to <see cref="Version"/> and makes sure its full-text search tables exist. FTS5 is not probed
    /// for: every build ships the bundled SQLite that has the module, so a file whose index cannot be created fails the
    /// open instead of quietly searching through a plain table.
    /// </summary>
    public static async Task EnsureAsync(SqliteConnection connection, string databasePath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var version = await ReadUserVersionAsync(connection, ct).ConfigureAwait(false);
        ThrowIfNewer(version, databasePath);
        while (version < Version)
        {
            version = await MigrateNextAsync(connection, databasePath, ct).ConfigureAwait(false);
        }

        await DropFallbackTablesAsync(connection, ct).ConfigureAwait(false);
        await EnsureSessionSearchAsync(connection, ct).ConfigureAwait(false);
        await EnsureSessionWrittenPathsAsync(connection, ct).ConfigureAwait(false);
        await EnsureTodoArtifactsColumnAsync(connection, ct).ConfigureAwait(false);
    }

    /// <summary>Creates the session write journal's side table when the file does not have it yet; idempotent on every open.</summary>
    private static async Task EnsureSessionWrittenPathsAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = SessionWrittenPathsSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Adds <c>artifacts_json</c> to <c>todos</c> when opening a database created before step artifacts existed.</summary>
    private static Task EnsureTodoArtifactsColumnAsync(SqliteConnection connection, CancellationToken ct) =>
        EnsureColumnAsync(connection, "todos", "artifacts_json", "TEXT NULL", ct);

    /// <summary>Drops the search tables of the removed no-FTS5 fallback; idempotent, so every later open is two lookups.</summary>
    private static async Task DropFallbackTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = DropFallbackTablesSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the sub-agent state table when the file does not have it yet. It is not a ladder step: the product is
    /// unreleased, so a new side table is added by running its create statement again on every open rather than by teaching
    /// every existing database a version bump.
    /// </summary>
    public static async Task EnsureSubAgentStateAsync(SqliteConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = SubAgentStateSql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        // The create is idempotent, the shape is not: a file whose table was built by an earlier build of this unreleased
        // feature is missing the columns added since, and reading one of them fails the whole row (and the history load that
        // reads it). Same stance as the table itself - repaired here instead of by a ladder step.
        await EnsureColumnAsync(connection, "sub_agent_state", "max_output", "INTEGER NULL", ct).ConfigureAwait(false);
        await EnsureColumnAsync(connection, "sub_agent_state", "task", "TEXT NULL", ct).ConfigureAwait(false);
        // The table is younger than the ladder step that installs timestamp guards, so it installs its own from the same
        // registration - the way `artifacts` does (see EnsureOwnedTimestampsAsync).
        await EnsureOwnedTimestampsAsync(connection, "sub_agent_state", ct).ConfigureAwait(false);
    }

    /// <summary>Creates the background-job table when the file does not have it yet (a new side table, not a ladder step).</summary>
    public static async Task EnsureBackgroundJobsAsync(SqliteConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS background_jobs (
                id                TEXT NOT NULL,
                session_id        TEXT NOT NULL,
                owner_session_id  TEXT NOT NULL,
                agent_id          TEXT NULL,
                kind              TEXT NOT NULL,
                description       TEXT NOT NULL,
                started_at        TEXT NOT NULL,
                call_id           TEXT NULL,
                working_directory TEXT NOT NULL DEFAULT '',
                arguments_json    TEXT NULL,
                PRIMARY KEY (owner_session_id, id)
            );
            CREATE INDEX IF NOT EXISTS ix_background_jobs_owner ON background_jobs (owner_session_id, started_at);
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        // The relaunch inputs arrived after the table itself: a file built by an earlier build of this unreleased feature is
        // missing the columns, and reading one of them fails the whole row the way a missing column always does.
        await EnsureColumnAsync(connection, "background_jobs", "call_id", "TEXT NULL", ct).ConfigureAwait(false);
        await EnsureColumnAsync(connection, "background_jobs", "working_directory", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
        await EnsureColumnAsync(connection, "background_jobs", "arguments_json", "TEXT NULL", ct).ConfigureAwait(false);
        await EnsureOwnedTimestampsAsync(connection, "background_jobs", ct).ConfigureAwait(false);
    }

    /// <summary>Creates the durable synthetic-message outbox table when the file does not have it yet (a side table, not a ladder step).</summary>
    public static async Task EnsureSessionMessageOutboxAsync(SqliteConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS session_message_outbox (
                id              TEXT PRIMARY KEY,
                session_id      TEXT NOT NULL,
                from_session_id TEXT NULL,
                message_json    TEXT NOT NULL,
                created_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_session_message_outbox_session ON session_message_outbox (session_id, created_at);
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await EnsureOwnedTimestampsAsync(connection, "session_message_outbox", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the durable run-claim table when the file does not have it yet (a new side table, not a ladder step): one
    /// row per in-flight turn, sub-agent run or background job, carrying the process that owns it and how many restarts
    /// already resumed it.
    /// </summary>
    public static async Task EnsureRunClaimsAsync(SqliteConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS run_claims (
                kind            TEXT NOT NULL,
                scope           TEXT NOT NULL,
                target          TEXT NOT NULL DEFAULT '',
                owner_pid       INTEGER NOT NULL,
                owner_started   INTEGER NOT NULL,
                started_at      TEXT NOT NULL,
                resume_attempts INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (kind, scope, target)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_run_claims_owner ON run_claims (owner_pid, owner_started);
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await EnsureOwnedTimestampsAsync(connection, "run_claims", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the tool-call tally table when the file does not have it yet (a new side table, not a ladder step). Rows are
    /// accumulated at execution time, so top-level calls and calls a <c>run_code</c> script made both live here by tool name.
    /// </summary>
    public static async Task EnsureToolCallCountsAsync(SqliteConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS tool_call_counts (
                session_id TEXT NOT NULL,
                tool_name  TEXT NOT NULL,
                calls      INTEGER NOT NULL,
                PRIMARY KEY (session_id, tool_name)
            ) WITHOUT ROWID;
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates the message-to-media reference table when the file does not have it yet and fills it from any messages
    /// already carrying external media ids. The table is a side table outside the schema ladder, like the other owner
    /// tables: once created it is maintained transactionally with messages and never rebuilt.
    /// </summary>
    public static async Task EnsureMessageMediaRefsAsync(SqliteConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var transaction = connection.BeginTransaction(deferred: false);
        long existed;
        await using (var probe = connection.CreateCommand())
        {
            probe.Transaction = transaction;
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'message_media_refs'";
            existed = Convert.ToInt64(await probe.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        await using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS message_media_refs (
                    session_id TEXT NOT NULL,
                    seq        INTEGER NOT NULL,
                    media_id   TEXT NOT NULL,
                    PRIMARY KEY (session_id, seq, media_id)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS ix_message_media_refs_media ON message_media_refs (media_id);
                """;
            await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (existed > 0)
        {
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        var backfill = new List<(string SessionId, long Seq, HashSet<string> Ids)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT session_id, seq, content_json FROM messages
                WHERE content_json IS NOT NULL AND instr(content_json, '"media_id"') > 0
                """;
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                CollectMediaIds(reader.GetFieldValue<byte[]>(2), ids);
                if (ids.Count > 0)
                {
                    backfill.Add((reader.GetString(0), reader.GetInt64(1), ids));
                }
            }
        }

        foreach (var entry in backfill)
        {
            foreach (var id in entry.Ids)
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT OR IGNORE INTO message_media_refs (session_id, seq, media_id) VALUES ($session, $seq, $media)";
                insert.Parameters.AddWithValue("$session", entry.SessionId);
                insert.Parameters.AddWithValue("$seq", entry.Seq);
                insert.Parameters.AddWithValue("$media", id);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static void CollectMediaIds(ReadOnlySpan<byte> content, HashSet<string> ids)
    {
        ReadOnlySpan<byte> marker = "\"media_id\":\""u8;
        var offset = 0;
        while (offset < content.Length)
        {
            var relative = content[offset..].IndexOf(marker);
            if (relative < 0)
            {
                return;
            }

            offset += relative + marker.Length;
            var end = content[offset..].IndexOf((byte)'"');
            if (end < 0)
            {
                return;
            }

            if (end is > 0 and <= 64)
            {
                var id = Encoding.ASCII.GetString(content.Slice(offset, end));
                if (id.All(static character => char.IsAsciiLetterOrDigit(character)))
                {
                    ids.Add(id);
                }
            }

            offset += end + 1;
        }
    }

    /// <summary>Adds a column an older build of an owner-created table did not have; a no-op once it is there.</summary>
    private static async Task EnsureColumnAsync(
        SqliteConnection connection,
        string table,
        string column,
        string definition,
        CancellationToken ct)
    {
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $column";
            probe.Parameters.AddWithValue("$table", table);
            probe.Parameters.AddWithValue("$column", column);
            var existing = await probe.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (Convert.ToInt64(existing, CultureInfo.InvariantCulture) > 0)
            {
                return;
            }
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        try
        {
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1 && exception.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
        {
            // Another connection added the column concurrently between probe and ALTER.
        }
    }

    public static void ThrowIfNewer(int version, string databasePath)
    {
        if (version > Version)
        {
            throw new InvalidDataException(
                $"Database '{databasePath}' uses schema {version.ToString(CultureInfo.InvariantCulture)}; this version of Forge supports {Version.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

    public static int ReadUserVersion(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var value = command.ExecuteScalar();
        return (int)(value is long version ? version : Convert.ToInt64(value, CultureInfo.InvariantCulture));
    }

    private static async Task<int> ReadUserVersionAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return (int)(value is long version ? version : Convert.ToInt64(value, CultureInfo.InvariantCulture));
    }

    private static void SetUserVersion(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version = " + version.ToString(CultureInfo.InvariantCulture);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Applies exactly one pending step. The version is re-read inside the write transaction, so two processes
    /// opening the same new file cannot apply the same <c>ALTER TABLE</c> twice.
    /// </summary>
    private static async Task<int> MigrateNextAsync(SqliteConnection connection, string databasePath, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        var current = ReadUserVersion(connection, transaction);
        ThrowIfNewer(current, databasePath);
        if (current >= Version)
        {
            transaction.Rollback();
            return current;
        }

        switch (current)
        {
            case 0:
                await MigrateToV1Async(connection, transaction, databasePath, ct).ConfigureAwait(false);
                break;
            case 1:
                await ExecuteAsync(connection, transaction, V2SchemaSql, ct).ConfigureAwait(false);
                break;
            case 2:
                await MigrateToV3Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 3:
                await MigrateToV4Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 4:
                await MigrateToV5Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 5:
                await MigrateToV6Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 6:
                await MigrateToV7Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 7:
                await MigrateToV8Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 8:
                await MigrateToV9Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 9:
                await MigrateToV10Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 10:
                // No structural step: the removed plan revision history table went straight out of the schema, and no
                // deployed database needs it created only to be dropped again at v35.
                break;
            case 11:
                await ExecuteAsync(connection, transaction, V12SchemaSql, ct).ConfigureAwait(false);
                break;
            case 12:
                await MigrateToV13Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 13:
                // No structural step: v14's column went straight into the V1 base script, and no deployed database
                // needs upgrading (the product is not in production). The case exists because a fresh database climbs
                // the ladder one step at a time, so 13→14 is where the version catches up with the base script. A
                // database from before the column has it missing after the climb; the metrics store's shape probe
                // bypasses the feature there until the database is rebuilt — no ALTER, nothing carried over.
                break;
            case 14:
                await MigrateToV15Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 15:
            case 16:
            case 17:
            case 18:
            case 19:
            case 21:
                // No structural step: the removed turn-ledger tables and columns went straight into the scripts, and no
                // deployed database needs upgrading (the product is not in production). Any leftover ledger tables an
                // older database carries are dropped at the v25 step.
                break;
            case 20:
                // No structural step of its own: v21's steps_json went straight into the V1 create script, so a fresh
                // database is born with it. A database from before it gains the column at step 23 instead of being rebuilt.
                break;
            case 22:
                await MigrateToV23Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 23:
                await ExecuteAsync(connection, transaction, ProviderSessionsSql, ct).ConfigureAwait(false);
                await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 24:
                await MigrateToV25Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 25:
                await MigrateToV26Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 26:
                await MigrateToV27Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 27:
                await MigrateToV28Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 28:
                await MigrateToV29Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 29:
                await MigrateToV30Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 30:
                await MigrateToV31Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 31:
                await MigrateToV32Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 32:
                await MigrateToV33Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 33:
                await MigrateToV34Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 34:
                await MigrateToV35Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            case 35:
                await MigrateToV36Async(connection, transaction, ct).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException($"No migration from schema {current.ToString(CultureInfo.InvariantCulture)}.");
        }

        var next = current + 1;
        SetUserVersion(connection, transaction, next);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return next;
    }

    private static async Task MigrateToV1Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string databasePath,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, BaseSchemaSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionColumnsSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, V1SchemaSql, ct).ConfigureAwait(false);
        // A fresh database is born with the ACP continuation table and the auxiliary usage table; older ones gain them at
        // their ladder steps (v24 and v33).
        await ExecuteAsync(connection, transaction, ProviderSessionsSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionUsageSql, ct).ConfigureAwait(false);
        await BackfillActivityAsync(connection, transaction, databasePath, ct).ConfigureAwait(false);
    }

    /// <summary>Existing sessions become active and their last activity is the moment they were created.</summary>
    private static async Task BackfillActivityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string databasePath,
        CancellationToken ct)
    {
        var rows = new List<(string Id, string CreatedAt)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, created_at FROM sessions WHERE last_active_ticks = 0";
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, createdAt) in rows)
        {
            var at = StorageDb.ParseCanonicalTimestamp(createdAt, "created_at", databasePath, id);
            await using var update = StorageDb.Command(
                connection,
                transaction,
                "UPDATE sessions SET status = $status, last_active_at = $at, last_active_ticks = $ticks WHERE id = $id");
            update.Parameters.AddWithValue("$status", StatusActive);
            update.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            update.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(at));
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The v3 step: repair timestamps a writer outside Forge stored in another legal spelling, then make the database
    /// itself refuse that spelling. The repair runs first, because the guards it installs afterwards would reject the
    /// very history being repaired; both halves share the step's transaction, so an interrupted upgrade leaves the
    /// data and the trigger set exactly as they were. Only the tables that exist at this point are touched: a table a
    /// later step adds (the v4 <c>todo_groups</c>) is normalized and guarded by the step that creates it.
    /// </summary>
    private static async Task MigrateToV3Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        foreach (var (table, key, columns) in TimestampColumns)
        {
            if (!tables.TryGetValue(table, out var existing))
            {
                continue;
            }

            foreach (var column in columns)
            {
                if (existing.Contains(column))
                {
                    await NormalizeTimestampColumnAsync(connection, transaction, table, key, column, ct).ConfigureAwait(false);
                }
            }
        }

        await ExecuteAsync(connection, transaction, TimestampGuardSql(tables), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v4 step: named plans (<c>todo_groups</c>) and the two columns that place a todo item in one - <c>group_id</c>
    /// (null for a loose item of the session's queue) and its <c>origin</c>. Existing rows need no rewrite: their
    /// <c>group_id</c> stays null, which is exactly the loose queue, and their <c>order_index</c> already is the queue
    /// order. The new timestamp column is registered in <see cref="TimestampColumns"/>, so the guards are installed once
    /// more - every pair is dropped and recreated from that list, which is why the step is idempotent for v3's triggers.
    /// </summary>
    private static async Task MigrateToV4Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, V4SchemaSql, ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v5 step, occupancy: <c>sessions.occupancy_key</c> is computed in C# for every row (the same
    /// <see cref="OccupancyKey.Compute"/> the runtime writes use, never a SQL expression), duplicate Active root sessions
    /// of one key are reduced to the most recently active one (tie: the larger id, ordinal) by archiving the others -
    /// only their status changes - and then the unique partial index is created. The archived ids are recorded in
    /// <c>storage_notices</c> so the app can tell the user. Every part is re-runnable: the column is added only when
    /// missing, the key is recomputed, a second pass finds no duplicates and writes no notice.
    /// </summary>
    private static async Task MigrateToV5Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "occupancy_key", "TEXT", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, StorageNoticesSql, ct).ConfigureAwait(false);

        var rows = new List<(string Id, string Key)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT id, worktree_path, workspace_path FROM sessions";
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var worktree = reader.IsDBNull(1) ? null : reader.GetString(1);
                var workspace = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                rows.Add((reader.GetString(0), ComputeKeyOrRaw(worktree, workspace)));
            }
        }

        foreach (var (id, key) in rows)
        {
            await using var update = StorageDb.Command(connection, transaction, "UPDATE sessions SET occupancy_key = $key WHERE id = $id");
            update.Parameters.AddWithValue("$key", key);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var active = new List<(string Id, string Key, long Ticks)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText =
                "SELECT id, occupancy_key, last_active_ticks FROM sessions WHERE status = 'Active' AND parent_session_id IS NULL";
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                active.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
            }
        }

        var archived = new List<string>();
        foreach (var group in active.GroupBy(static row => row.Key, StringComparer.Ordinal))
        {
            var keep = group
                .OrderByDescending(static row => row.Ticks)
                .ThenByDescending(static row => row.Id, StringComparer.Ordinal)
                .First();
            foreach (var row in group)
            {
                if (!string.Equals(row.Id, keep.Id, StringComparison.Ordinal))
                {
                    archived.Add(row.Id);
                }
            }
        }

        archived.Sort(StringComparer.Ordinal);
        foreach (var id in archived)
        {
            await using var update = StorageDb.Command(connection, transaction, "UPDATE sessions SET status = 'Archived' WHERE id = $id");
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ExecuteAsync(connection, transaction, OccupancyIndexSql, ct).ConfigureAwait(false);
        if (archived.Count > 0)
        {
            await InsertNoticeAsync(connection, transaction, Forge.Abstractions.StorageNoticeKinds.DedupeArchived, archived, ct).ConfigureAwait(false);
        }

        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>The v6 step, soft delete: <c>sessions.deleted_at</c>. No backfill.</summary>
    private static async Task MigrateToV6Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "deleted_at", "TEXT NULL", ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>The v7 step, soft close of projects: <c>projects.closed_at</c>. No backfill.</summary>
    private static async Task MigrateToV7Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "projects", "closed_at", "TEXT NULL", ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>The v8 step, parallel forks: <c>fork_of_branch</c> and <c>fork_base_sha</c>. No backfill.</summary>
    private static async Task MigrateToV8Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "fork_of_branch", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "fork_base_sha", "TEXT NULL", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v9 step, lineage and prompt-cache bookkeeping. Every existing session is its own lineage root and began cold.
    /// (The inheritance columns this step once added were dropped again in v15; a fresh climb never creates them.)
    /// </summary>
    private static async Task MigrateToV9Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "lineage_root_id", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "origin_kind", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "prefix_fingerprint", "TEXT NULL", ct).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            transaction,
            """
            UPDATE sessions SET lineage_root_id = id WHERE lineage_root_id IS NULL;
            UPDATE sessions SET origin_kind = 'cold' WHERE origin_kind IS NULL;
            """,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v10 step, automations: the <c>automation_runs</c> table (unique <c>occurrence</c>, <c>started_ticks</c> for
    /// ordering across offsets), the <c>automation_state</c> key/value table, and the two session columns that mark a
    /// session an automation created. Existing sessions keep null in both. The timestamp guards are installed once more
    /// so the new table's timestamp columns are covered.
    /// </summary>
    private static async Task MigrateToV10Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "automation_id", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "automation_run_id", "TEXT NULL", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, V10SchemaSql, ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v12 step: who named a session's title. NULL is the creation default - still nameable - so every existing row
    /// keeps reading as unnamed until something writes a title through <c>TryTitleAsync</c>.
    /// </summary>
    private const string V12SchemaSql = "ALTER TABLE sessions ADD COLUMN title_source TEXT;";

    /// <summary>
    /// The v13 step: the reasoning step each turn ran with. <c>turn_metrics</c> is created by the V1 script, so a database that
    /// never used the feature has no table and the step alters nothing — a table an older build created for it after this
    /// step already ran fails the recorder's shape probe and stays bypassed (see <c>SqliteTurnMetricsStore</c>), which is why
    /// the step does not assume the table is there. Every existing row keeps NULL: a turn recorded before the column names no
    /// step, and the readers show no suffix instead of guessing one.
    /// </summary>
    private static async Task MigrateToV13Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        if (tables.ContainsKey("turn_metrics"))
        {
            await AddColumnIfMissingAsync(connection, transaction, "turn_metrics", "effort", "TEXT NULL", ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The v15 step: full inheritance is gone, so its two session columns and their index go with it. A database that
    /// already went through v9 has them and a row or two may name a parent; the step only drops the bookkeeping — the
    /// messages themselves were never copied into the child, so nothing of the child's own history changes, and the child
    /// simply starts at its own first message. An <c>origin_kind</c> of <c>full</c> — a value this build no longer writes
    /// or reads — is folded back to <c>cold</c> here rather than left to fail the strict reader.
    /// </summary>
    private static async Task MigrateToV15Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        if (!tables.TryGetValue("sessions", out var columns))
        {
            return;
        }

        await ExecuteAsync(connection, transaction, "DROP INDEX IF EXISTS ix_sessions_inherits", ct).ConfigureAwait(false);
        if (columns.Contains("inherits_from_session_id"))
        {
            await ExecuteAsync(connection, transaction, "ALTER TABLE sessions DROP COLUMN inherits_from_session_id", ct)
                .ConfigureAwait(false);
        }

        if (columns.Contains("inherits_up_to_seq"))
        {
            await ExecuteAsync(connection, transaction, "ALTER TABLE sessions DROP COLUMN inherits_up_to_seq", ct)
                .ConfigureAwait(false);
        }

        await ExecuteAsync(connection, transaction, "UPDATE sessions SET origin_kind = 'cold' WHERE origin_kind = 'full'", ct)
            .ConfigureAwait(false);
    }

    private static async Task MigrateToV25Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            """
            DROP TABLE IF EXISTS turn_ledger_fts; DROP TABLE IF EXISTS turn_ledger; DROP TABLE IF EXISTS turn_ledger_text;
            DROP TABLE IF EXISTS summaries;
            CREATE TABLE IF NOT EXISTS session_compactions (
                session_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                status TEXT NOT NULL,
                reason TEXT NOT NULL,
                summary TEXT NOT NULL,
                provider TEXT NULL,
                model TEXT NULL,
                keep_seq INTEGER NULL,
                error TEXT NULL,
                usage_json TEXT NULL,
                metadata_json TEXT NULL,
                native_json TEXT NULL,
                input_id TEXT NULL,
                error_type TEXT NULL,
                input_delivery TEXT NULL,
                at TEXT NOT NULL,
                PRIMARY KEY (session_id, seq)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_session_compactions_session ON session_compactions (session_id, status, seq);
            """,
            ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v26 step: repairs a database that recorded the pre-compaction v25 shape (no <c>session_compactions</c> table), records
    /// which model produced each measured assistant message, and removes the old single-session search index.
    /// </summary>
    private static async Task MigrateToV26Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            """
            DROP TABLE IF EXISTS summaries;
            DROP TABLE IF EXISTS messages_fts;
            CREATE TABLE IF NOT EXISTS session_compactions (
                session_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                status TEXT NOT NULL,
                reason TEXT NOT NULL,
                summary TEXT NOT NULL,
                provider TEXT NULL,
                model TEXT NULL,
                keep_seq INTEGER NULL,
                error TEXT NULL,
                usage_json TEXT NULL,
                metadata_json TEXT NULL,
                native_json TEXT NULL,
                input_id TEXT NULL,
                error_type TEXT NULL,
                input_delivery TEXT NULL,
                at TEXT NOT NULL,
                PRIMARY KEY (session_id, seq)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_session_compactions_session ON session_compactions (session_id, status, seq);
            """,
            ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "messages", "model_key", "TEXT NULL", ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v27 step: sessions are independent main rows (multiple Active sessions may share a workspace, legacy user-driven
    /// child sessions become roots, handover summaries are no longer an origin), each main session persists its selected
    /// model, and compactions store native windows, idempotent input ids and structured error types.
    /// </summary>
    private static async Task MigrateToV27Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "model", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "model_provider", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "model_effort", "INTEGER NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "session_compactions", "native_json", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "session_compactions", "input_id", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "session_compactions", "error_type", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "session_compactions", "input_delivery", "TEXT NULL", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DROP INDEX IF EXISTS ux_sessions_occupancy;", ct).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            transaction,
            """
            UPDATE sessions SET parent_session_id = NULL, child_driver = NULL WHERE child_driver = 'user';
            UPDATE sessions SET origin_kind = 'blank' WHERE origin_kind = 'summary';
            UPDATE session_compactions SET input_id = NULL
            WHERE input_id IS NOT NULL
              AND EXISTS (
                  SELECT 1 FROM session_compactions other
                  WHERE other.input_id = session_compactions.input_id
                    AND (other.session_id < session_compactions.session_id
                         OR (other.session_id = session_compactions.session_id AND other.seq < session_compactions.seq))
              );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_session_compactions_input ON session_compactions (input_id) WHERE input_id IS NOT NULL;
            """,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v28 step: a session may hold its own working directory (the composer's <c>/cd</c>), kept apart from
    /// <c>workspace_path</c> so project/worktree ownership and removal keep following the original workspace.
    /// </summary>
    private static async Task MigrateToV28Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "working_directory", "TEXT NULL", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v29 step: the cross-session search triggers compute each indexed row from the trigger's own row instead of
    /// querying the source view, and index only standard user/assistant messages. Rebuilds the document table, FTS index,
    /// triggers and backfilled rows once, so a v28 database also drops the rows the old view indexed for shell,
    /// location-switched, skill and synthetic messages.
    /// </summary>
    private static async Task MigrateToV29Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await InstallSessionSearchAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v30 step: the token estimate of the request-time injected tail the measured assistant prompt carried, so a
    /// resumed session's context estimate subtracts the same tail it added; existing rows default to 0.
    /// </summary>
    private static async Task MigrateToV30Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(
            connection,
            transaction,
            "messages",
            "injected_tokens",
            "INTEGER NOT NULL DEFAULT 0",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v31 step: the opaque credential identity of a provider-native compaction window, so switching accounts does
    /// not replay an encrypted window from another credential. Existing rows leave it null and stay replayable.
    /// </summary>
    private static async Task MigrateToV31Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "session_compactions", "credential_id", "TEXT NULL", ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The v32 step: titles derived from the first message are no longer a source. Their text stays as a placeholder while
    /// the source is cleared, so the summary model can replace it on the session's next turn.
    /// </summary>
    private static async Task MigrateToV32Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            "UPDATE sessions SET title_source = NULL WHERE title_source = 'derived';",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v33 step: auxiliary session usage outside messages and compactions, starting with background title requests;
    /// the timestamps are guarded like every other table.
    /// </summary>
    private static async Task MigrateToV33Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, SessionUsageSql, ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v34 step: session-management features shared with remote clients. Sessions gain persisted unread, archive
    /// time and fork lineage; messages gain a stable external id; pending inputs, staged rewinds, paired devices, device
    /// read marks, media metadata, notification feed, typed forms and idempotent API input records each get a side table.
    /// Existing messages are backfilled with their historical <c>m&lt;seq&gt;</c> id; new rows get fresh ids so a committed
    /// rewind never reuses an external id.
    /// </summary>
    private static async Task MigrateToV34Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "unread", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "archived_at", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "fork_session_id", "TEXT NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "sessions", "fork_boundary_seq", "INTEGER NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "messages", "message_id", "TEXT NULL", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, V34SchemaSql, ct).ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            transaction,
            """
            UPDATE messages SET message_id = 'm' || seq WHERE message_id IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_messages_external_id ON messages (session_id, message_id) WHERE message_id IS NOT NULL;
            """,
            ct).ConfigureAwait(false);
        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v35 step: the plan approval, plan revision history and step baseline fingerprint are gone. The replaced plan
    /// summaries table drops to the summary text and its timestamp, the revision history table is dropped, and the todos table
    /// loses <c>baseline_tree</c>. Existing summary text and updated timestamps are carried over; nothing is backfilled.
    /// </summary>
    private static async Task MigrateToV35Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            """
            DROP TABLE IF EXISTS plan_summary_revisions;
            CREATE TABLE plan_summaries_new (
                session_id TEXT PRIMARY KEY,
                text       TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            INSERT INTO plan_summaries_new (session_id, text, updated_at)
                SELECT session_id, text, updated_at FROM plan_summaries;
            DROP TABLE plan_summaries;
            ALTER TABLE plan_summaries_new RENAME TO plan_summaries;
            """,
            ct).ConfigureAwait(false);
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        if (tables.TryGetValue("todos", out var todoColumns) && todoColumns.Contains("baseline_tree"))
        {
            await ExecuteAsync(connection, transaction, "ALTER TABLE todos DROP COLUMN baseline_tree", ct).ConfigureAwait(false);
        }

        await InstallTimestampGuardsAsync(connection, transaction, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The v36 step: the spill count and bytes a turn's tool results moved to retained files. The columns are in the V1
    /// create script for a fresh database; an older table gains them here, and rows written before it keep NULL (unknown).
    /// </summary>
    private static async Task MigrateToV36Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        if (!tables.ContainsKey("turn_metrics"))
        {
            return;
        }

        await AddColumnIfMissingAsync(connection, transaction, "turn_metrics", "spill_count", "INTEGER NULL", ct).ConfigureAwait(false);
        await AddColumnIfMissingAsync(connection, transaction, "turn_metrics", "spill_bytes", "INTEGER NULL", ct).ConfigureAwait(false);
    }

    private const string V34SchemaSql = """
        CREATE TABLE IF NOT EXISTS session_inbox (
            seq         INTEGER PRIMARY KEY AUTOINCREMENT,
            id          TEXT NOT NULL UNIQUE,
            session_id  TEXT NOT NULL,
            kind        TEXT NOT NULL,
            delivery    TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            receipt     INTEGER NOT NULL DEFAULT 0,
            input_id    TEXT NULL,
            from_session_id TEXT NULL,
            enqueued_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_session_inbox_session ON session_inbox (session_id, seq);

        CREATE TABLE IF NOT EXISTS api_inputs (
            input_id   TEXT PRIMARY KEY,
            kind       TEXT NOT NULL,
            session_id TEXT NULL,
            result_json TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_api_inputs_session ON api_inputs (session_id);

        CREATE TABLE IF NOT EXISTS session_reverts (
            session_id  TEXT PRIMARY KEY,
            from_seq    INTEGER NOT NULL,
            from_turn   INTEGER NOT NULL,
            restore_json TEXT NOT NULL,
            staged_at   TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS remote_devices (
            id            TEXT PRIMARY KEY,
            name          TEXT NOT NULL,
            token_hash    TEXT NOT NULL UNIQUE,
            scopes        TEXT NOT NULL,
            created_at    TEXT NOT NULL,
            last_seen_at  TEXT NULL,
            revoked_at    TEXT NULL,
            push_token    TEXT NULL,
            push_platform TEXT NULL,
            muted_until   TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS session_reads (
            session_id TEXT NOT NULL,
            device_id  TEXT NOT NULL,
            read_at    TEXT NOT NULL,
            PRIMARY KEY (session_id, device_id)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS media_blobs (
            id           TEXT PRIMARY KEY,
            session_id   TEXT NULL,
            file_name    TEXT NOT NULL,
            content_type TEXT NOT NULL,
            size_bytes   INTEGER NOT NULL,
            sha256       TEXT NOT NULL,
            created_at   TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_media_blobs_session ON media_blobs (session_id, created_at);

        CREATE TABLE IF NOT EXISTS remote_notifications (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id TEXT NULL,
            kind       TEXT NOT NULL,
            title      TEXT NOT NULL,
            body       TEXT NOT NULL,
            dedupe_key TEXT NULL,
            created_at TEXT NOT NULL,
            read_at    TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_remote_notifications_created ON remote_notifications (created_at, id);

        CREATE TABLE IF NOT EXISTS typed_forms (
            id            TEXT PRIMARY KEY,
            session_id    TEXT NULL,
            title         TEXT NOT NULL,
            schema_json   TEXT NOT NULL,
            response_json TEXT NULL,
            status        TEXT NOT NULL,
            created_at    TEXT NOT NULL,
            updated_at    TEXT NOT NULL,
            cancelled_at  TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_typed_forms_session ON typed_forms (session_id, created_at);
        """;

    /// <summary>
    /// The v23 step, the per-step timings the duration bar draws: <c>turn_metrics.steps_json</c>. The column has been in the V1
    /// create script since v21, but a database older than that never received it, and the metrics store's shape probe reads
    /// such a table as "no table" — every turn of every session then went without tokens, elapsed time or steps. Adding the
    /// column here is what lets an existing installation keep its turns instead of requiring a rebuilt database.
    /// </summary>
    private static async Task MigrateToV23Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        if (!tables.ContainsKey("turn_metrics"))
        {
            return;
        }

        await AddColumnIfMissingAsync(connection, transaction, "turn_metrics", "steps_json", "TEXT NULL", ct).ConfigureAwait(false);
    }

    private const string V10SchemaSql = """
        CREATE TABLE IF NOT EXISTS automation_runs (
            id                 TEXT PRIMARY KEY,
            automation_id      TEXT NOT NULL,
            automation_name    TEXT NOT NULL,
            source             TEXT NOT NULL,
            occurrence         TEXT NOT NULL,
            status             TEXT NOT NULL,
            started_at         TEXT NOT NULL,
            started_ticks      INTEGER NOT NULL,
            ended_at           TEXT NULL,
            detail             TEXT NULL,
            session_id         TEXT NULL,
            target_session_id  TEXT NULL,
            cause_run_id       TEXT NULL,
            chain_depth        INTEGER NOT NULL DEFAULT 0,
            target_key         TEXT NULL,
            resume_at          TEXT NULL,
            input_tokens       INTEGER NULL,
            output_tokens      INTEGER NULL,
            cache_read_tokens  INTEGER NULL,
            cache_write_tokens INTEGER NULL,
            message            TEXT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_automation_runs_occurrence ON automation_runs (occurrence);
        CREATE INDEX IF NOT EXISTS ix_automation_runs_automation ON automation_runs (automation_id, started_ticks DESC);
        CREATE INDEX IF NOT EXISTS ix_automation_runs_status ON automation_runs (status);

        CREATE TABLE IF NOT EXISTS automation_state (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """;

    /// <summary>The key of a stored row; a path <see cref="Path.GetFullPath(string)"/> refuses keeps its raw text so the step never fails on it.</summary>
    private static string ComputeKeyOrRaw(string? worktreePath, string workspacePath)
    {
        try
        {
            return OccupancyKey.Compute(worktreePath, workspacePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.IsNullOrWhiteSpace(worktreePath) ? workspacePath : worktreePath;
        }
    }

    /// <summary>Writes one <c>storage_notices</c> row whose payload is <c>{"sessionIds":[...]}</c>.</summary>
    internal static async Task InsertNoticeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string kind,
        IReadOnlyList<string> sessionIds,
        CancellationToken ct)
    {
        await using var insert = StorageDb.Command(
            connection,
            transaction,
            "INSERT INTO storage_notices (kind, payload_json, created_at) VALUES ($kind, $payload, $at)");
        insert.Parameters.AddWithValue("$kind", kind);
        insert.Parameters.AddWithValue("$payload", NoticePayload(sessionIds));
        insert.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(DateTimeOffset.UtcNow));
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary><c>{"sessionIds":[...]}</c>, written without reflection.</summary>
    internal static string NoticePayload(IReadOnlyList<string> sessionIds)
    {
        using var buffer = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("sessionIds");
            foreach (var id in sessionIds)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Parses <see cref="NoticePayload"/>; an unreadable payload yields an empty list rather than failing the read.</summary>
    internal static IReadOnlyList<string> ParseNoticePayload(string payload)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("sessionIds", out var ids) ||
                ids.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<string>(ids.GetArrayLength());
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind == System.Text.Json.JsonValueKind.String && id.GetString() is { } value)
                {
                    list.Add(value);
                }
            }

            return list;
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        string definition,
        CancellationToken ct)
    {
        var columns = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        if (columns.TryGetValue(table, out var existing) && existing.Contains(column))
        {
            return;
        }

        await ExecuteAsync(connection, transaction, $"ALTER TABLE {table} ADD COLUMN {column} {definition}", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rewrites the rows of one timestamp column whose text is a legal instant but not the shape this codebase reads.
    /// Rows whose text names no unambiguous instant are left exactly as they are: the strict read reports them with
    /// their row id, and inventing a value here would hide the only evidence of what went wrong.
    /// </summary>
    private static async Task NormalizeTimestampColumnAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string[] key,
        string column,
        CancellationToken ct)
    {
        var stale = new List<(object[] Key, string Value)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText =
                $"SELECT {string.Join(", ", key)}, {column} FROM {table} " +
                $"WHERE {column} IS NOT NULL AND NOT ({column} GLOB $pattern)";
            select.Parameters.AddWithValue("$pattern", StorageDb.TimestampGlobPattern);
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetValue(key.Length) is not string text || StorageDb.TryNormalizeTimestamp(text) is not { } normalized)
                {
                    continue;
                }

                var values = new object[key.Length];
                for (var index = 0; index < key.Length; index++)
                {
                    values[index] = reader.GetValue(index);
                }

                stale.Add((values, normalized));
            }
        }

        var predicate = string.Join(" AND ", key.Select(static name => $"{name} = ${name}"));
        foreach (var (values, value) in stale)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = $"UPDATE {table} SET {column} = $value WHERE {predicate}";
            update.Parameters.AddWithValue("$value", value);
            for (var index = 0; index < key.Length; index++)
            {
                update.Parameters.AddWithValue("$" + key[index], values[index]);
            }

            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Installs the guards of every table that exists at this point in the ladder. A table registered in
    /// <see cref="TimestampColumns"/> is only guarded once the step that creates it has run: the v3 step precedes the
    /// <c>todo_groups</c> table, the v4 step follows it and installs the whole set again (dropping a trigger and creating
    /// it again is idempotent).
    /// </summary>
    private static async Task InstallTimestampGuardsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = await ExistingColumnsAsync(connection, transaction, ct).ConfigureAwait(false);
        var sql = TimestampGuardSql(tables);
        if (sql.Length > 0)
        {
            await ExecuteAsync(connection, transaction, sql, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Existing tables with their column names; a column a later step adds is absent until that step ran.</summary>
    private static async Task<Dictionary<string, HashSet<string>>> ExistingColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                tables[reader.GetString(0)] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        foreach (var (table, columns) in tables)
        {
            await using var info = StorageDb.Command(connection, transaction, "SELECT name FROM pragma_table_info($table)");
            info.Parameters.AddWithValue("$table", table);
            await using var reader = await info.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                columns.Add(reader.GetString(0));
            }
        }

        return tables;
    }

    /// <summary>
    /// One <c>BEFORE INSERT</c> and one <c>BEFORE UPDATE</c> trigger per timestamp column of <paramref name="tables"/>,
    /// each aborting any write whose text does not match <see cref="StorageDb.TimestampGlobPattern"/>. The database
    /// enforces the shape the readers require, so neither a newer build nor a script that opens <c>forge.db</c> on its
    /// own can store a value every later read would refuse; a nullable column still accepts NULL.
    /// </summary>
    private static string TimestampGuardSql(IReadOnlyDictionary<string, HashSet<string>> tables)
    {
        var sql = new System.Text.StringBuilder();
        foreach (var (table, _, columns) in TimestampColumns)
        {
            if (!tables.TryGetValue(table, out var existing))
            {
                continue;
            }

            foreach (var column in columns)
            {
                if (!existing.Contains(column))
                {
                    continue;
                }

                var condition =
                    $"NEW.{column} IS NOT NULL AND NOT (NEW.{column} GLOB '{StorageDb.TimestampGlobPattern}')";
                var message = $"{table}.{column} must hold the canonical forge.db timestamp (yyyy-MM-ddTHH:mm:ss.fffffff+HH:mm)";
                foreach (var (kind, suffix) in new[] { ("INSERT", "insert"), ("UPDATE", "update") })
                {
                    var name = TriggerName(table, column, suffix);
                    sql.Append($"DROP TRIGGER IF EXISTS {name};\n");
                    sql.Append($"CREATE TRIGGER {name} BEFORE {kind} ON {table} FOR EACH ROW WHEN {condition}\n");
                    sql.Append($"BEGIN SELECT RAISE(ABORT, '{message}'); END;\n");
                }
            }
        }

        return sql.ToString();
    }

    /// <summary>The name one guard of <paramref name="column"/> is installed under.</summary>
    private static string TriggerName(string table, string column, string suffix) => $"trg_{table}_{column}_{suffix}";

    /// <summary>The guards of a single table, built exactly as the ladder builds the whole set.</summary>
    private static string TimestampGuardSql(string table, string[] columns) =>
        TimestampGuardSql(new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            [table] = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase),
        });

    /// <summary>
    /// Repairs and guards the timestamp columns of a table its owner creates outside the ladder, from the same
    /// <see cref="TimestampColumns"/> registration, with the same normalization and the same trigger names a migration
    /// step would use. A legacy <c>artifacts</c> table from an older database is normally created after the database
    /// already reached <see cref="Version"/>, so no step is left to install its guard - and a step that ran before the
    /// table existed could not have. The repair goes first for the reason it does in v3: the guards would reject the very
    /// history they are installed over. Re-runnable and a no-op once the guards are there, so opening the table again
    /// stays a read.
    /// </summary>
    internal static async Task EnsureOwnedTimestampsAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (var (name, key, columns) in TimestampColumns)
        {
            if (!string.Equals(name, table, StringComparison.Ordinal))
            {
                continue;
            }

            if (await GuardsInstalledAsync(connection, table, columns, null, ct).ConfigureAwait(false))
            {
                return;
            }

            using var transaction = connection.BeginTransaction(deferred: false);
            // Re-check under the write lock: another process opening the same file may have installed them already.
            if (await GuardsInstalledAsync(connection, table, columns, transaction, ct).ConfigureAwait(false))
            {
                transaction.Rollback();
                return;
            }

            foreach (var column in columns)
            {
                await NormalizeTimestampColumnAsync(connection, transaction, table, key, column, ct).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, transaction, TimestampGuardSql(table, columns), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>True when both guards of every column of <paramref name="table"/> are already in <c>sqlite_master</c>.</summary>
    private static async Task<bool> GuardsInstalledAsync(
        SqliteConnection connection,
        string table,
        string[] columns,
        SqliteTransaction? transaction,
        CancellationToken ct)
    {
        foreach (var column in columns)
        {
            foreach (var suffix in new[] { "insert", "update" })
            {
                await using var command = StorageDb.Command(
                    connection, transaction, "SELECT 1 FROM sqlite_master WHERE type = 'trigger' AND name = $name");
                command.Parameters.AddWithValue("$name", TriggerName(table, column, suffix));
                if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
