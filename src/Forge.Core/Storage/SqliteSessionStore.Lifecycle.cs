using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Logging;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// Session / worktree lifecycle of <see cref="SqliteSessionStore"/>. Sessions are independent rows: any number of Active
/// sessions may share one workspace, and only model-spawned sub-agent sessions carry a parent link.
/// </summary>
public sealed partial class SqliteSessionStore
{
    /// <summary>The rows of <c>$ids</c> (a JSON array of session ids) and all their descendants, through <c>parent_session_id</c>.</summary>
    private const string TreeCte = """
        WITH RECURSIVE tree(id) AS (
            SELECT value FROM json_each($ids)
            UNION
            SELECT s.id FROM sessions s JOIN tree t ON s.parent_session_id = t.id)
        """;

    /// <summary>Descendants of <c>$id</c> only (not the row itself).</summary>
    private const string DescendantsCte = """
        WITH RECURSIVE tree(id) AS (
            SELECT id FROM sessions WHERE parent_session_id = $id
            UNION
            SELECT s.id FROM sessions s JOIN tree t ON s.parent_session_id = t.id)
        """;

    /// <inheritdoc />
    public Task<bool> ActivateAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new ActivateOp(sessionId, ct), ct);
    }

    /// <inheritdoc />
    public Task<int> SoftDeleteAsync(IReadOnlyList<string> sessionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        foreach (var id in sessionIds)
        {
            StoragePaths.SafeSegment(id, nameof(sessionIds));
        }

        return sessionIds.Count == 0
            ? Task.FromResult(0)
            : EnqueueAsync(new SoftDeleteOp(JsonArray(sessionIds), ct), ct);
    }

    /// <inheritdoc />
    /// <remarks>An id with no row purges nothing and returns an empty list.</remarks>
    public Task<IReadOnlyList<string>> PurgeAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new PurgeOp(this, sessionId, ct), ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SessionInfo>> ListHistoryAsync(SessionQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        return QuerySessionsAsync(query, "status IN ('Archived', 'Deleted')", ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The directory probes run on the caller's thread before the write, never inside the writer transaction; the write
    /// re-checks that each candidate is still an Active / Archived root, so a session resumed or removed in between is
    /// left alone. A root whose stored <c>worktree_path</c> is blank falls back to <c>workspace_path</c>, like the key.
    /// </remarks>
    public async Task<IReadOnlyList<string>> HealMissingDirectoriesAsync(
        Func<string, bool> directoryExists,
        Func<string, bool> projectRootExists,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(directoryExists);
        ArgumentNullException.ThrowIfNull(projectRootExists);
        await EnsureInitializedAsync().ConfigureAwait(false);
        var rows = new List<(string Id, string Directory, string ProjectRoot)>();
        await using (var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.id, COALESCE(NULLIF(TRIM(s.worktree_path), ''), s.workspace_path), p.root_path
                FROM sessions s JOIN projects p ON p.id = s.project_id
                WHERE s.parent_session_id IS NULL AND s.status IN ('Active', 'Archived')
                ORDER BY s.id
                """;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        var roots = new Dictionary<string, bool>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var (id, directory, projectRoot) in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!roots.TryGetValue(projectRoot, out var rootExists))
            {
                rootExists = projectRootExists(projectRoot);
                roots[projectRoot] = rootExists;
            }

            if (rootExists && !directoryExists(directory))
            {
                missing.Add(id);
            }
        }

        return missing.Count == 0
            ? []
            : await EnqueueAsync(new HealOp(JsonArray(missing), ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> SetPrefixFingerprintAsync(string sessionId, string fingerprint, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        return EnqueueAsync(new SetFingerprintOp(sessionId, fingerprint, ct), ct);
    }

    /// <inheritdoc />
    public Task<int> RenameBranchAsync(string projectId, string worktreePath, string oldBranch, string newBranch, CancellationToken ct)
    {
        StoragePaths.SafeSegment(projectId, nameof(projectId));
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(oldBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(newBranch);
        var key = OccupancyKey.Compute(worktreePath, worktreePath);
        return EnqueueAsync(new RenameBranchOp(projectId, key, oldBranch, newBranch, ct), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StorageNotice>> ReadNoticesAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, kind, payload_json, created_at FROM storage_notices WHERE acknowledged_at IS NULL ORDER BY id";
        var notices = new List<StorageNotice>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0);
            var row = $"storage notice {id}";
            var payload = StorageDb.ReadText(reader, 2, "payload_json", _databasePath, row);
            notices.Add(new StorageNotice(
                id,
                StorageDb.ReadText(reader, 1, "kind", _databasePath, row),
                StorageSchema.ParseNoticePayload(payload),
                payload,
                StorageDb.ParseCanonicalTimestamp(
                    StorageDb.ReadText(reader, 3, "created_at", _databasePath, row),
                    "created_at",
                    _databasePath,
                    row)));
        }

        return notices;
    }

    /// <inheritdoc />
    public Task AcknowledgeNoticesAsync(IReadOnlyList<long> noticeIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(noticeIds);
        return noticeIds.Count == 0
            ? Task.CompletedTask
            : EnqueueAsync(new AcknowledgeNoticesOp(JsonArray(noticeIds), ct), ct);
    }

    private static (SessionInfo Session, string Key) PrepareCreate(SessionCreate request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkspacePath);
        ArgumentNullException.ThrowIfNull(request.Title);
        if (request.ParentSessionId is { } parent)
        {
            StoragePaths.SafeSegment(parent, nameof(request));
        }

        _ = OriginName(request.Origin);
        var key = OccupancyKey.Compute(request.WorktreePath, request.WorkspacePath);
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid().ToString("n");
        var session = new SessionInfo(id, request.WorkspacePath, request.Title, now)
        {
            ProjectId = request.ProjectId,
            WorktreePath = request.WorktreePath,
            Branch = request.Branch,
            WorkingDirectory = request.WorkingDirectory,
            ParentSessionId = request.ParentSessionId,
            AgentKind = request.AgentKind,
            Task = request.Task,
            Model = request.Model,
            Status = SessionStatus.Active,
            LastActiveAt = now,
            ForkOfBranch = request.ForkOfBranch,
            ForkBaseSha = request.ForkBaseSha,
            ForkSessionId = request.ForkSessionId,
            ForkBoundarySeq = request.ForkBoundarySeq,
            LineageRootId = request.LineageRootId ?? id,
            Origin = request.Origin,
            AutomationId = request.AutomationId,
            AutomationRunId = request.AutomationRunId,
        };
        return (session, key);
    }

    internal static string OriginName(SessionOrigin origin) => origin switch
    {
        SessionOrigin.Cold => StorageSchema.OriginCold,
        SessionOrigin.Blank => StorageSchema.OriginBlank,
        SessionOrigin.Resume => StorageSchema.OriginResume,
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Unknown session origin."),
    };

    /// <summary>NULL reads as <see cref="SessionOrigin.Cold"/> (the v9 backfill value); legacy summary maps to blank.</summary>
    private static SessionOrigin ParseOrigin(string? value, string databasePath, string row) => value switch
    {
        null or StorageSchema.OriginCold => SessionOrigin.Cold,
        StorageSchema.OriginSummary or StorageSchema.OriginBlank => SessionOrigin.Blank,
        StorageSchema.OriginResume => SessionOrigin.Resume,
        _ => throw StorageDb.Malformed(databasePath, "origin_kind", row, $"'{value}' is not one of cold, summary, blank, resume", null),
    };

    private static string JsonArray(IReadOnlyList<string> values)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                writer.WriteStringValue(value);
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string JsonArray(IReadOnlyList<long> values)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                writer.WriteNumberValue(value);
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql) =>
        StorageDb.Command(connection, transaction, sql);

    private static void BindNullable(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    /// <summary>Inserts <paramref name="session"/> as an independent row; multiple Active sessions may share a workspace.</summary>
    private static async Task InsertSessionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SessionInfo session,
        string key)
    {
        var sql = $"""
            INSERT INTO sessions ({InsertColumns})
            VALUES ($id, $ws, $title, $at, $project, $worktree, $branch, $parent, $kind, $task, 'Active', $active, $ticks, $key,
                    $fork, $forkSha, $lineage, $origin, $automation, $automationRun, NULL, $model, $modelProvider, $modelEffort, $workingDirectory,
                    $forkSession, $forkBoundary)
            """;
        await using var command = Command(connection, transaction, sql);
        command.Parameters.AddWithValue("$id", session.Id);
        command.Parameters.AddWithValue("$ws", session.WorkspacePath);
        command.Parameters.AddWithValue("$title", session.Title);
        command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(session.CreatedAt));
        BindNullable(command, "$project", session.ProjectId);
        BindNullable(command, "$worktree", session.WorktreePath);
        BindNullable(command, "$branch", session.Branch);
        BindNullable(command, "$parent", session.ParentSessionId);
        BindNullable(command, "$kind", session.AgentKind);
        BindNullable(command, "$task", session.Task);
        command.Parameters.AddWithValue("$active", StorageDb.FormatTimestamp(session.LastActiveAt));
        command.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(session.LastActiveAt));
        command.Parameters.AddWithValue("$key", key);
        BindNullable(command, "$fork", session.ForkOfBranch);
        BindNullable(command, "$forkSha", session.ForkBaseSha);
        command.Parameters.AddWithValue("$lineage", session.LineageRootId ?? session.Id);
        command.Parameters.AddWithValue("$origin", OriginName(session.Origin));
        BindNullable(command, "$automation", session.AutomationId);
        BindNullable(command, "$automationRun", session.AutomationRunId);
        BindNullable(command, "$model", session.Model?.Model);
        BindNullable(command, "$modelProvider", session.Model?.ProviderId);
        command.Parameters.AddWithValue("$modelEffort", session.Model is { } model ? (int)model.Thinking : DBNull.Value);
        BindNullable(command, "$workingDirectory", session.WorkingDirectory);
        BindNullable(command, "$forkSession", session.ForkSessionId);
        command.Parameters.AddWithValue("$forkBoundary", session.ForkBoundarySeq is { } boundary ? boundary : DBNull.Value);
        var changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        if (changed != 1)
        {
            throw new InvalidOperationException($"Session {session.Id} could not be inserted.");
        }
    }

    /// <summary>
    /// Conditional <c>Archived|Deleted -> Active</c> of one row (clears <c>deleted_at</c>), then Deleted descendants ->
    /// Archived. Returns null when there is no such row; throws when the row is already Active and
    /// <paramref name="allowActive"/> forbids it. Restoring never changes parent links or other sessions.
    /// </summary>
    private static async Task<bool?> ActivateRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        bool allowActive)
    {
        string? status;
        await using (var read = Command(connection, transaction, "SELECT status FROM sessions WHERE id = $id"))
        {
            read.Parameters.AddWithValue("$id", sessionId);
            await using var reader = await read.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
            if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                return null;
            }

            status = reader.GetString(0);
        }

        if (status == StorageSchema.StatusActive)
        {
            return allowActive
                ? true
                : throw new InvalidOperationException($"Session {sessionId} is already active.");
        }

        await using (var update = Command(
            connection,
            transaction,
            "UPDATE sessions SET status = 'Active', deleted_at = NULL, archived_at = NULL WHERE id = $id AND status IN ('Archived', 'Deleted')"))
        {
            update.Parameters.AddWithValue("$id", sessionId);
            if (await update.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException($"Session {sessionId} could not be activated.");
            }
        }

        await ReviveDescendantsAsync(connection, transaction, sessionId).ConfigureAwait(false);
        return true;
    }

    /// <summary>The row's own <c>Deleted</c> descendants come back as <c>Archived</c> (deleted_at cleared).</summary>
    private static async Task ReviveDescendantsAsync(SqliteConnection connection, SqliteTransaction transaction, string sessionId)
    {
        await using var children = Command(
            connection,
            transaction,
            DescendantsCte + "\nUPDATE sessions SET status = 'Archived', deleted_at = NULL, archived_at = COALESCE(archived_at, $at) WHERE id IN (SELECT id FROM tree) AND status = 'Deleted'");
        children.Parameters.AddWithValue("$id", sessionId);
        children.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(DateTimeOffset.UtcNow));
        await children.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
    private static async Task<int> SoftDeleteTreeAsync(SqliteConnection connection, SqliteTransaction transaction, string idsJson)
    {
        int changed;
        await using (var command = Command(
            connection,
            transaction,
            TreeCte + "\nUPDATE sessions SET status = 'Deleted', deleted_at = $at WHERE id IN (SELECT id FROM tree) AND status <> 'Deleted'"))
        {
            command.Parameters.AddWithValue("$ids", idsJson);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(DateTimeOffset.UtcNow));
            changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // A deleted tree's ACP continuations and pending inbox items end with it.
        await InvalidateProviderSessionsAsync(
            connection,
            transaction,
            TreeCte + "\nDELETE FROM provider_sessions WHERE session_id IN (SELECT id FROM tree)",
            command => command.Parameters.AddWithValue("$ids", idsJson)).ConfigureAwait(false);
        await using (var inbox = Command(
                         connection,
                         transaction,
                         TreeCte + "\nDELETE FROM session_inbox WHERE session_id IN (SELECT id FROM tree)"))
        {
            inbox.Parameters.AddWithValue("$ids", idsJson);
            await inbox.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (await TableExistsAsync(connection, transaction, "session_message_outbox").ConfigureAwait(false))
        {
            await using var outbox = Command(
                connection,
                transaction,
                TreeCte + "\nDELETE FROM session_message_outbox WHERE session_id IN (SELECT id FROM tree)");
            outbox.Parameters.AddWithValue("$ids", idsJson);
            await outbox.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>Deletes every row of the purged sessions from one table keyed by <c>session_id</c>.</summary>
    private static async Task DeleteSessionRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string idsJson)
    {
        await using var delete = Command(
            connection,
            transaction,
            $"DELETE FROM {table} WHERE session_id IN (SELECT value FROM json_each($ids))");
        delete.Parameters.AddWithValue("$ids", idsJson);
        await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>True when this database has <paramref name="table"/>; a search table only one kind of build created is absent.</summary>
    private static async Task<bool> TableExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string table)
    {
        await using var probe = Command(connection, transaction, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name");
        probe.Parameters.AddWithValue("$name", table);
        return await probe.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not null;
    }

    private async Task<SessionInfo> ReadSessionAsync(SqliteConnection connection, SqliteTransaction transaction, string sessionId)
    {
        await using var command = Command(connection, transaction, $"SELECT {SessionColumns} FROM sessions WHERE id = $id");
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await ExecuteSessionReadAsync(command, CancellationToken.None).ConfigureAwait(false);
        return await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false)
            ? ReadSession(reader, sessionId)
            : throw new InvalidOperationException($"Session {sessionId} does not exist.");
    }

    private sealed class CreateSessionOp(SessionInfo session, string key, CancellationToken ct)
        : WriteOp<SessionInfo>(ct)
    {
        public override bool UsesSavepoint => session.ParentSessionId is null;

        protected override async ValueTask<SessionInfo> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await InsertSessionAsync(connection, transaction, session, key).ConfigureAwait(false);
            return session;
        }
    }
    private sealed class UpdateSessionOp(string sql, string value, string sessionId, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$value", value);
            command.Parameters.AddWithValue("$id", sessionId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    /// <summary>
    /// The precedence write: only a null source (creation default or legacy placeholder) is replaceable, and the condition
    /// is part of the statement, so a rename or earlier generation that lands between a read and this write cannot be
    /// overwritten by a stale "still unnamed" decision.
    /// </summary>
    private sealed class TryTitleOp(string title, string source, string sessionId, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            const string sql = "UPDATE sessions SET title = $value, title_source = $source WHERE id = $id AND title_source IS NULL";
            await using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$value", title);
            command.Parameters.AddWithValue("$source", source);
            command.Parameters.AddWithValue("$id", sessionId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    /// <summary>
    /// The guarded regeneration write: replaces the title only while its text and source are still the ones the
    /// generation read, so a person's rename landing mid-flight wins. The new title is stamped as generated.
    /// </summary>
    private sealed class TryRegenerateTitleOp(
        string title,
        string sessionId,
        string expectedTitle,
        string? expectedSource,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            const string sql = """
                UPDATE sessions SET title = $value, title_source = $source
                WHERE id = $id AND title = $expected AND title_source IS $expectedSource
                """;
            await using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$value", title);
            command.Parameters.AddWithValue("$source", SessionTitleSource.Agent);
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$expected", expectedTitle);
            command.Parameters.AddWithValue("$expectedSource", (object?)expectedSource ?? DBNull.Value);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    /// <summary>
    /// The status write: archiving cascades to descendants (#39), stamps/keeps <c>archived_at</c>, restores clear it, and
    /// archiving or restoring ends the session's ACP continuation.
    /// </summary>
    private sealed class SetStatusOp(string sessionId, SessionStatus status, CancellationToken ct) : WriteOp<bool>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            var now = StorageDb.FormatTimestamp(DateTimeOffset.UtcNow);
            int changed;
            if (status == SessionStatus.Archived)
            {
                // Archiving a root takes its Active/Archived descendants with it; a Deleted descendant stays Deleted.
                await using var command = Command(
                    connection,
                    transaction,
                    """
                    WITH RECURSIVE tree(id) AS (
                        SELECT $id
                        UNION
                        SELECT s.id FROM sessions s JOIN tree t ON s.parent_session_id = t.id)
                    UPDATE sessions
                    SET status = 'Archived', archived_at = COALESCE(archived_at, $at), deleted_at = NULL
                    WHERE id IN (SELECT id FROM tree) AND status <> 'Deleted'
                    """);
                command.Parameters.AddWithValue("$id", sessionId);
                command.Parameters.AddWithValue("$at", now);
                changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else if (status == SessionStatus.Deleted)
            {
                await using var command = Command(
                    connection,
                    transaction,
                    "UPDATE sessions SET status = 'Deleted', deleted_at = COALESCE(deleted_at, $at) WHERE id = $id");
                command.Parameters.AddWithValue("$id", sessionId);
                command.Parameters.AddWithValue("$at", now);
                changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await using var command = Command(
                    connection,
                    transaction,
                    "UPDATE sessions SET status = 'Active', deleted_at = NULL, archived_at = NULL WHERE id = $id");
                command.Parameters.AddWithValue("$id", sessionId);
                changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await InvalidateProviderSessionAsync(connection, transaction, sessionId).ConfigureAwait(false);
            return changed > 0;
        }
    }
    private sealed class ActivateOp(string sessionId, CancellationToken ct) : WriteOp<bool>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences) =>
            await ActivateRowAsync(connection, transaction, sessionId, allowActive: true).ConfigureAwait(false) ?? false;
    }

    private sealed class SoftDeleteOp(string idsJson, CancellationToken ct) : WriteOp<int>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<int> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences) =>
            await SoftDeleteTreeAsync(connection, transaction, idsJson).ConfigureAwait(false);
    }

    private sealed class PurgeOp(SqliteSessionStore store, string sessionId, CancellationToken ct) : WriteOp<IReadOnlyList<string>>(ct)
    {
        private List<string> _purged = [];
        private List<string> _mediaFiles = [];

        public override bool UsesSavepoint => true;

        protected override async ValueTask<IReadOnlyList<string>> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _purged = [];
            _mediaFiles = [];
            await using (var status = Command(connection, transaction, "SELECT status FROM sessions WHERE id = $id"))
            {
                status.Parameters.AddWithValue("$id", sessionId);
                switch (await status.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    case null:
                        return [];
                    case string value when value is not (StorageSchema.StatusArchived or StorageSchema.StatusDeleted):
                        throw new InvalidOperationException($"Session {sessionId} is {value}; only an archived or removed session can be purged.");
                }
            }

            // Self first, then descendants by depth (the depth cap only guards against a corrupt parent cycle).
            var ids = new List<string>();
            await using (var tree = Command(
                connection,
                transaction,
                """
                WITH RECURSIVE tree(id, depth) AS (
                    SELECT $id, 0
                    UNION
                    SELECT s.id, t.depth + 1 FROM sessions s JOIN tree t ON s.parent_session_id = t.id WHERE t.depth < 1024)
                SELECT id FROM tree GROUP BY id ORDER BY MIN(depth), id
                """))
            {
                tree.Parameters.AddWithValue("$id", sessionId);
                await using var reader = await tree.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    ids.Add(reader.GetString(0));
                }
            }

            var json = JsonArray(ids);
            var messageMediaIds = await CollectMessageMediaRefsAsync(connection, transaction, json).ConfigureAwait(false);
            await DeleteSessionRowsAsync(connection, transaction, "message_media_refs", json).ConfigureAwait(false);
            await DeleteSessionRowsAsync(connection, transaction, "messages", json).ConfigureAwait(false);

            // Media bytes live outside the database (<data>/media/<id>); remember the ids so the files leave with their rows.
            await using (var media = Command(
                             connection,
                             transaction,
                             "SELECT id FROM media_blobs WHERE session_id IN (SELECT value FROM json_each($ids))"))
            {
                media.Parameters.AddWithValue("$ids", json);
                await using var reader = await media.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    var mediaId = reader.GetString(0);
                    if (IsSafeMediaId(mediaId))
                    {
                        _mediaFiles.Add(mediaId);
                    }
                }
            }

            // A job's claim hangs off its owner session while its row hangs off the session that started it: a child
            // session's job row would leave its claim behind with no row. Those claims go with the rows they name.
            if (await TableExistsAsync(connection, transaction, "run_claims").ConfigureAwait(false))
            {
                await using var jobClaims = Command(
                    connection,
                    transaction,
                    """
                    DELETE FROM run_claims
                    WHERE kind = $jobKind
                      AND EXISTS (
                          SELECT 1 FROM background_jobs b
                          WHERE b.owner_session_id = run_claims.scope
                            AND b.id = run_claims.target
                            AND b.session_id IN (SELECT value FROM json_each($ids)))
                    """);
                jobClaims.Parameters.AddWithValue("$ids", json);
                jobClaims.Parameters.AddWithValue("$jobKind", ClaimKindText(RunClaimKind.Job));
                await jobClaims.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            foreach (var table in new[]
                     {
                         "session_compactions", "session_usage", "todos", "todo_groups", "plan_summaries",
                         "turn_checkpoints", "background_jobs", "session_message_outbox", "session_inbox",
                         "session_reverts", "session_reads", "api_inputs", "media_blobs", "remote_notifications",
                         "typed_forms",
                     })
            {
                await DeleteSessionRowsAsync(connection, transaction, table, json).ConfigureAwait(false);
            }

            await using (var drafts = Command(
                             connection,
                             transaction,
                             "DELETE FROM ui_state WHERE key IN (SELECT 'draft:' || value FROM json_each($ids))"))
            {
                drafts.Parameters.AddWithValue("$ids", json);
                await drafts.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            // turn_metrics rides the V1 build script without a ladder step (the no-backcompat stance), so a database from
            // before the feature has no such table. The purge must not fail on one: the feature bypasses such a database
            // entirely, so the rows cannot exist and the delete is simply skipped.
            if (await TableExistsAsync(connection, transaction, "turn_metrics").ConfigureAwait(false))
            {
                await DeleteSessionRowsAsync(connection, transaction, "turn_metrics", json).ConfigureAwait(false);
            }

            // Same stance for the sub-agent state: created outside the ladder on every open, so a file may not have it.
            if (await TableExistsAsync(connection, transaction, "sub_agent_state").ConfigureAwait(false))
            {
                await DeleteSessionRowsAsync(connection, transaction, "sub_agent_state", json).ConfigureAwait(false);
            }

            // The write journal is created outside the ladder on every open, like the sub-agent state above, so a file
            // may not have it. A purged session's rows must not linger, or they would keep subtracting live paths.
            if (await TableExistsAsync(connection, transaction, "session_written_paths").ConfigureAwait(false))
            {
                await DeleteSessionRowsAsync(connection, transaction, "session_written_paths", json).ConfigureAwait(false);
            }

            // The tool-call tally is the same kind of side table; its rows die with the session like the others.
            if (await TableExistsAsync(connection, transaction, "tool_call_counts").ConfigureAwait(false))
            {
                await DeleteSessionRowsAsync(connection, transaction, "tool_call_counts", json).ConfigureAwait(false);
            }

            // The run claims are the same kind of side table, keyed by scope rather than session_id: a purged session's
            // claims must not outlive it, or a later startup would resume work whose session is gone.
            if (await TableExistsAsync(connection, transaction, "run_claims").ConfigureAwait(false))
            {
                await using var claims = Command(
                    connection,
                    transaction,
                    "DELETE FROM run_claims WHERE scope IN (SELECT value FROM json_each($ids))");
                claims.Parameters.AddWithValue("$ids", json);
                await claims.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            // The ACP continuation state arrives with the v24 step; a database at an older version has no table yet.
            if (await TableExistsAsync(connection, transaction, "provider_sessions").ConfigureAwait(false))
            {
                await DeleteSessionRowsAsync(connection, transaction, "provider_sessions", json).ConfigureAwait(false);
            }

            await using (var sessions = Command(connection, transaction, "DELETE FROM sessions WHERE id IN (SELECT value FROM json_each($ids))"))
            {
                sessions.Parameters.AddWithValue("$ids", json);
                await sessions.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (messageMediaIds.Count > 0)
            {
                // Media is content-addressed and shared by forks: delete a file only when no surviving message still
                // references its media_id.
                var unreferenced = await RemoveUnreferencedMediaRefsAsync(connection, transaction, messageMediaIds).ConfigureAwait(false);
                foreach (var mediaId in unreferenced)
                {
                    if (IsSafeMediaId(mediaId))
                    {
                        _mediaFiles.Add(mediaId);
                    }
                }
            }

            _purged = ids;
            return ids;
        }

        protected override void OnCommitted()
        {
            foreach (var id in _purged)
            {
                store._lastSeq.TryRemove(id, out _);
            }

            foreach (var id in _mediaFiles)
            {
                store.DeleteMediaFileIfUnprotected(id);
            }
        }

        private static bool IsSafeMediaId(string id) =>
            id.Length > 255 ? false : id.All(static character => char.IsAsciiLetterOrDigit(character));
    }

    private sealed class HealOp(string candidatesJson, CancellationToken ct) : WriteOp<IReadOnlyList<string>>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<IReadOnlyList<string>> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            var healed = new List<string>();
            await using (var still = Command(
                connection,
                transaction,
                """
                SELECT id FROM sessions
                WHERE id IN (SELECT value FROM json_each($ids)) AND parent_session_id IS NULL AND status IN ('Active', 'Archived')
                ORDER BY id
                """))
            {
                still.Parameters.AddWithValue("$ids", candidatesJson);
                await using var reader = await still.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    healed.Add(reader.GetString(0));
                }
            }

            if (healed.Count == 0)
            {
                return [];
            }

            await SoftDeleteTreeAsync(connection, transaction, JsonArray(healed)).ConfigureAwait(false);
            await StorageSchema.InsertNoticeAsync(connection, transaction, StorageNoticeKinds.HealDeleted, healed, CancellationToken.None).ConfigureAwait(false);
            return healed;
        }
    }

    private sealed class SetFingerprintOp(string sessionId, string fingerprint, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = Command(
                connection,
                transaction,
                "UPDATE sessions SET prefix_fingerprint = $value WHERE id = $id AND prefix_fingerprint IS NOT $value");
            command.Parameters.AddWithValue("$value", fingerprint);
            command.Parameters.AddWithValue("$id", sessionId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class RenameBranchOp(string projectId, string key, string oldBranch, string newBranch, CancellationToken ct) : WriteOp<int>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<int> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            // A branch rename is a different branch: the ACP continuations of the sessions it renames are invalidated with
            // it. The old branch is invalidated before its rows move, so
            // continuations of other branches in the same worktree keep theirs.
            await InvalidateBranchProviderSessionsAsync(connection, transaction, projectId, key, oldBranch).ConfigureAwait(false);

            int changed;
            await using (var branch = Command(
                connection,
                transaction,
                "UPDATE sessions SET branch = $new WHERE project_id = $project AND occupancy_key = $key AND branch = $old"))
            {
                branch.Parameters.AddWithValue("$new", newBranch);
                branch.Parameters.AddWithValue("$old", oldBranch);
                branch.Parameters.AddWithValue("$project", projectId);
                branch.Parameters.AddWithValue("$key", key);
                changed = await branch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await using var forks = Command(
                connection,
                transaction,
                "UPDATE sessions SET fork_of_branch = $new WHERE project_id = $project AND fork_of_branch = $old");
            forks.Parameters.AddWithValue("$new", newBranch);
            forks.Parameters.AddWithValue("$old", oldBranch);
            forks.Parameters.AddWithValue("$project", projectId);
            var renamed = await forks.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);

            return changed + renamed;
        }
    }

    private sealed class AcknowledgeNoticesOp(string idsJson, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = Command(
                connection,
                transaction,
                "UPDATE storage_notices SET acknowledged_at = $at WHERE id IN (SELECT value FROM json_each($ids)) AND acknowledged_at IS NULL");
            command.Parameters.AddWithValue("$ids", idsJson);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(DateTimeOffset.UtcNow));
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }
}
