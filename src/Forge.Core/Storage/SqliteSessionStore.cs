using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Forge.Abstractions;
using Forge.Logging;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// SQLite-backed session store. All writes funnel through one writer loop (a bounded channel of
/// write operations committed in small batches), so sequence assignment is serialized and a caller
/// only observes a sequence number after the transaction carrying it has committed. Reads use
/// short-lived pooled connections against the same WAL database and therefore never block the writer.
/// The same file is the session catalog: project/worktree bindings, parent links, archive state and
/// activity are columns of the <c>sessions</c> row, so there is no second place to keep in sync.
/// </summary>
public sealed partial class SqliteSessionStore : ISessionStore, ISessionCatalog, ISessionLifecycleStore, ISessionHistoryStore, ISessionSearchStore, ISubAgentStateStore, IProviderSessionStore, IBackgroundJobStore, ISessionMessageOutbox, ISessionUsageStore, ISessionInboxStore, ISessionRevertStore, IRemoteDeviceStore, IMediaBlobStore, IMediaStore, IMediaStreamStore, IMessageContentRewriter, INotificationFeedStore, ITypedFormStore, IAsyncDisposable, IDisposable
{
    private const int WriterBatchLimit = 128;
    private const int WriterQueueCapacity = 4096;
    private const int LockRetryCount = 5;

    /// <summary>Columns <see cref="ReadSession"/> reads, in ordinal order; a missing lineage root reads as the row's own id.</summary>
    private const string SessionColumns =
        "id, workspace_path, title, created_at, project_id, worktree_path, branch, parent_session_id, agent_kind, task, status, " +
        "last_active_at, deleted_at, fork_of_branch, fork_base_sha, " +
        "COALESCE(lineage_root_id, id), origin_kind, prefix_fingerprint, automation_id, automation_run_id, " +
        "title_source, model, model_provider, model_effort, working_directory, " +
        "unread, archived_at, fork_session_id, fork_boundary_seq";

    /// <summary>Columns a new session row is written with; <c>occupancy_key</c> is still recorded for directory matching.</summary>
    private const string InsertColumns =
        "id, workspace_path, title, created_at, project_id, worktree_path, branch, parent_session_id, agent_kind, task, status, " +
        "last_active_at, last_active_ticks, occupancy_key, fork_of_branch, fork_base_sha, " +
        "lineage_root_id, origin_kind, automation_id, automation_run_id, child_driver, model, model_provider, model_effort, working_directory, " +
        "fork_session_id, fork_boundary_seq";

    /// <summary>Name of the savepoint each occupancy-changing / lifecycle write runs under inside a writer batch.</summary>
    private const string OperationSavepoint = "forge_op";

    private readonly string? _dataDirectory;
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly Channel<IWriteOp> _writes;
    private readonly ConcurrentDictionary<string, long> _lastSeq = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingMediaUse> _pendingMedia = new(StringComparer.Ordinal);
    private readonly Lock _mediaFileGate = new();
    private readonly Lazy<Task> _initialization;

    private Task? _writerLoop;
    private Exception? _writerFault;
    private int _disposed;

    public SqliteSessionStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _databasePath = StorageDb.DatabasePath(_dataDirectory);
        _connectionString = StorageDb.ConnectionString(_databasePath);
        _writes = CreateChannel();
        _initialization = new Lazy<Task>(InitializeAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Creates a store over an existing connection string; used by hosts that own the database file.</summary>
    public SqliteSessionStore(SqliteConnectionStringBuilder connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentException.ThrowIfNullOrEmpty(connectionString.DataSource, nameof(connectionString));
        _databasePath = ResolveDatabasePath(connectionString.DataSource);
        _connectionString = StorageDb.ConnectionString(connectionString);
        _writes = CreateChannel();
        _initialization = new Lazy<Task>(InitializeAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string ConnectionString => _connectionString;

    /// <summary>Full path of the database file this store reads and writes.</summary>
    public string DatabasePath => _databasePath;

    /// <summary>Same as <see cref="CreateAsync"/> with only the workspace and a title.</summary>
    public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(workspacePath);
        ArgumentNullException.ThrowIfNull(title);
        return CreateAsync(new SessionCreate(workspacePath, title), ct);
    }

    /// <summary>Inserts a session as an independent row; any number of Active sessions may share a workspace.</summary>
    public async Task<SessionInfo> CreateAsync(SessionCreate request, CancellationToken ct)
    {
        var (session, key) = PrepareCreate(request);
        return await EnqueueAsync(new CreateSessionOp(session, key, ct), ct).ConfigureAwait(false);
    }

    public async Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionColumns} FROM sessions WHERE id = $id";
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await ExecuteSessionReadAsync(command, ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSession(reader, sessionId) : null;
    }

    public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = workspacePath is null
            ? $"SELECT {SessionColumns} FROM sessions WHERE status <> 'Deleted' ORDER BY created_at DESC, id"
            : $"SELECT {SessionColumns} FROM sessions WHERE workspace_path = $ws AND status <> 'Deleted' ORDER BY created_at DESC, id";
        if (workspacePath is not null)
        {
            command.Parameters.AddWithValue("$ws", workspacePath);
        }

        var sessions = new List<SessionInfo>();
        await using var reader = await ExecuteSessionReadAsync(command, ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            sessions.Add(ReadSession(reader, null));
        }

        return sessions;
    }

    /// <summary>
    /// Filters by the non-null members of <paramref name="query"/>; newest activity first. Deleted sessions are left out
    /// unless <see cref="SessionQuery.Status"/> asks for <see cref="SessionStatus.Deleted"/> explicitly.
    /// </summary>
    public Task<IReadOnlyList<SessionInfo>> QueryAsync(SessionQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var status = query.Status is { } wanted
            ? $"status = '{StatusName(wanted)}'"
            : "status <> 'Deleted'";
        return QuerySessionsAsync(query, status, ct);
    }

    private async Task<IReadOnlyList<SessionInfo>> QuerySessionsAsync(SessionQuery query, string statusCondition, CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var conditions = new List<string>(4) { statusCondition };
        if (query.ProjectId is not null)
        {
            conditions.Add("project_id = $project");
            command.Parameters.AddWithValue("$project", query.ProjectId);
        }

        if (query.WorktreePath is not null)
        {
            conditions.Add("worktree_path = $worktree");
            command.Parameters.AddWithValue("$worktree", query.WorktreePath);
        }

        if (query.WorkspacePath is not null)
        {
            conditions.Add("workspace_path = $workspace");
            command.Parameters.AddWithValue("$workspace", query.WorkspacePath);
        }

        if (query.ParentSessionId is { } parent)
        {
            if (parent.Length == 0)
            {
                conditions.Add("parent_session_id IS NULL");
            }
            else
            {
                conditions.Add("parent_session_id = $parent");
                command.Parameters.AddWithValue("$parent", parent);
            }
        }

        command.CommandText =
            $"SELECT {SessionColumns} FROM sessions WHERE {string.Join(" AND ", conditions)} ORDER BY last_active_ticks DESC, id";

        var sessions = new List<SessionInfo>();
        await using var reader = await ExecuteSessionReadAsync(command, ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            sessions.Add(ReadSession(reader, null));
        }

        return sessions;
    }

    /// <summary>
    /// <summary>Raw status write (no cascade). Active and Archived clear <c>deleted_at</c>; Deleted stamps it when unset.</summary>
    public Task<bool> SetStatusAsync(string sessionId, SessionStatus status, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        _ = StatusName(status);
        return EnqueueAsync(new SetStatusOp(sessionId, status, ct), ct);
    }

    public Task<bool> RenameAsync(string sessionId, string title, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(title);
        return EnqueueAsync(new UpdateSessionOp(
            "UPDATE sessions SET title = $value, title_source = 'user' WHERE id = $id",
            title,
            sessionId,
            ct), ct);
    }

    public Task<bool> TryTitleAsync(string sessionId, string title, string source, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(title);
        // The reader refuses a source it does not know, so a wrong value written here would make the session unreadable for
        // good. Only the generated-time source is accepted; a person's name goes through RenameAsync, which stamps "user".
        if (source != SessionTitleSource.Agent)
        {
            throw new ArgumentException(
                $"'{source}' is not a title source this write may set: pass '{SessionTitleSource.Agent}', "
                + "or use RenameAsync for a name a person typed.",
                nameof(source));
        }

        return EnqueueAsync(new TryTitleOp(title, source, sessionId, ct), ct);
    }

    public Task<bool> TryRegenerateTitleAsync(
        string sessionId,
        string title,
        string expectedTitle,
        string? expectedSource,
        CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(expectedTitle);
        if (expectedSource is not null and not SessionTitleSource.User and not SessionTitleSource.Agent)
        {
            throw new ArgumentException($"'{expectedSource}' is not a title source this store writes.", nameof(expectedSource));
        }

        return EnqueueAsync(
            new TryRegenerateTitleOp(title, sessionId, expectedTitle, expectedSource, ct),
            ct);
    }

    public Task TouchAsync(string sessionId, DateTimeOffset at, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new TouchSessionOp(sessionId, at, ct), ct);
    }

    public Task<bool> SetModelAsync(string sessionId, ModelSettings model, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(model);
        if (string.IsNullOrWhiteSpace(model.Model))
        {
            throw new ArgumentException("The session model must not be empty.", nameof(model));
        }

        return EnqueueAsync(new SetModelOp(sessionId, model, ct), ct);
    }

    public Task<bool> SetAgentKindAsync(string sessionId, string? agentKind, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return EnqueueAsync(new SetAgentKindOp(sessionId, string.IsNullOrWhiteSpace(agentKind) ? null : agentKind, ct), ct);
    }

    public Task<bool> MoveWorkingDirectoryAsync(string sessionId, string? directory, ChatMessage message, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        if (directory is not null && string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("The session working directory must not be blank.", nameof(directory));
        }

        ArgumentNullException.ThrowIfNull(message);
        if (message.Kind != MessageKind.LocationSwitched)
        {
            throw new ArgumentException("A working-directory move must record a location-switched message.", nameof(message));
        }

        return EnqueueAsync(new MoveWorkingDirectoryOp(sessionId, directory, message, DateTimeOffset.UtcNow, ct), ct);
    }

    public async Task<long> AppendAsync(
        string sessionId,
        ChatMessage message,
        TokenUsage? usage,
        CancellationToken ct,
        string? modelKey = null)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(message);
        var stored = await MessageMedia.ExternalizeAsync(this, message, ct).ConfigureAwait(false);
        return await EnqueueAsync(
            new AppendOp(this, sessionId, stored, usage, DateTimeOffset.UtcNow, modelKey, ct),
            ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<StoredMessage> ReadAsync(
        string sessionId,
        long fromSeq,
        long? toSeq,
        [EnumeratorCancellation] CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            "SELECT seq, content_json, usage_json, at, model_key, injected_tokens, message_id FROM messages WHERE session_id = $id AND seq >= $from AND seq <= $to ORDER BY seq");
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$from", fromSeq);
        command.Parameters.AddWithValue("$to", toSeq ?? long.MaxValue);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            yield return ReadMessage(reader, sessionId);
        }
    }

    public Task<SessionPage> ReadTailAsync(string sessionId, long beforeSeq, int maxMessages, CancellationToken ct) =>
        ReadTailAsync(sessionId, beforeSeq, maxMessages, turnsAboveBeforeSeq: null, ct);

    /// <summary>
    /// The tail page. <paramref name="turnsAboveBeforeSeq"/> carries the count the paging reader already has (the user
    /// messages below <paramref name="beforeSeq"/>): numbering the page is then one pass over the page's own rows instead
    /// of a walk over the whole prefix through <c>json_extract</c> (10k messages: 21-45 ms of every page, measured). The
    /// "is there more" probe is unchanged, and null counts the prefix exactly as before.
    /// <para><paramref name="maxMessages"/> bounds the page from below: a boundary that lands inside a turn's content is moved
    /// back to the newest stored user message above it (one extra read, only for such a page), because user messages are the
    /// boundaries this store can name by itself. A stored user message can also be an interjection inside a turn, so the
    /// reader moves the start on to the turn's opening user message from the metrics rows it holds (App:
    /// <c>TranscriptReplay.ReadPageAsync</c>); the derived count stays exact either way, because every user message between
    /// the two boundaries ends up inside the page.</para>
    /// </summary>
    public async Task<SessionPage> ReadTailAsync(
        string sessionId, long beforeSeq, int maxMessages, long? turnsAboveBeforeSeq, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        var messages = new List<StoredMessage>(Math.Min(maxMessages, 512));
        await using (var command = StorageDb.Command(
                         connection,
                         """
                         SELECT seq, content_json, usage_json, at, model_key, injected_tokens, message_id FROM (
                             SELECT seq, content_json, usage_json, at, model_key, injected_tokens, message_id FROM messages
                             WHERE session_id = $id AND seq < $before ORDER BY seq DESC LIMIT $limit)
                         ORDER BY seq
                         """))
        {
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$before", beforeSeq);
            command.Parameters.AddWithValue("$limit", maxMessages);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                messages.Add(ReadMessage(reader, sessionId));
            }
        }

        await ExtendToOpeningTurnAsync(connection, sessionId, messages, ct).ConfigureAwait(false);
        if (messages.Count == 0)
        {
            return new SessionPage(messages, 0, HasMore: false);
        }

        var oldest = messages[0].Seq;
        var turns = turnsAboveBeforeSeq is { } above
            ? above - CountUserMessages(messages)
            : await CountTurnsBeforeAsync(connection, sessionId, oldest, ct).ConfigureAwait(false);

        bool hasMore;
        await using (var command = StorageDb.Command(
                         connection,
                         "SELECT EXISTS(SELECT 1 FROM messages WHERE session_id = $id AND seq < $oldest)"))
        {
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$oldest", oldest);
            hasMore = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) != 0;
        }

        return new SessionPage(messages, turns, hasMore);
    }

    /// <summary>
    /// Moves a page's start back to the user message that opened the turn its oldest message belongs to, so a paged
    /// transcript never splits a turn over two pages. The extra read is bounded by one turn and happens only when the
    /// message boundary falls inside one.
    /// </summary>
    private async Task ExtendToOpeningTurnAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string sessionId,
        List<StoredMessage> messages,
        CancellationToken ct)
    {
        if (messages.Count == 0 || messages[0].Message.Role == MessageRole.User)
        {
            return;
        }

        var boundary = messages[0].Seq;
        var prefix = new List<StoredMessage>();
        await using (var command = StorageDb.Command(
                         connection,
                         """
                         SELECT seq, content_json, usage_json, at, model_key, injected_tokens, message_id FROM messages
                         WHERE session_id = $id AND seq < $boundary AND seq >= COALESCE((
                             SELECT MAX(seq) FROM messages
                             WHERE session_id = $id AND seq < $boundary
                               AND role = 'user'
                               AND COALESCE(json_extract(content_json, '$.kind'), '') NOT IN ('shell', 'location-switched')), 0)
                         ORDER BY seq
                         """))
        {
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$boundary", boundary);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                prefix.Add(ReadMessage(reader, sessionId));
            }
        }

        if (prefix.Count > 0)
        {
            messages.InsertRange(0, prefix);
        }
    }

    /// <summary>Whether a stored message opens a turn; shell and location-switched context rows never do.</summary>
    private static bool IsTurnOpener(ChatMessage message) =>
        message.Role == MessageRole.User && message.Kind is not (MessageKind.Shell or MessageKind.LocationSwitched);

    /// <summary>The turn-opening user messages inside a page: the rounds the page itself opens.</summary>
    private static long CountUserMessages(List<StoredMessage> messages)
    {
        var count = 0L;
        foreach (var message in messages)
        {
            if (IsTurnOpener(message.Message))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>The turn-opening user messages stored above <paramref name="oldest"/>: the transcript's round count for the page below.</summary>
    private static async Task<long> CountTurnsBeforeAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection, string sessionId, long oldest, CancellationToken ct)
    {
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT COUNT(*) FROM messages
            WHERE session_id = $id AND seq < $oldest AND role = 'user'
              AND COALESCE(json_extract(content_json, '$.kind'), '') NOT IN ('shell', 'location-switched')
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$oldest", oldest);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <summary>One message row as the schema stores it; every read path maps it the same way.</summary>
    private StoredMessage ReadMessage(Microsoft.Data.Sqlite.SqliteDataReader reader, string sessionId)
    {
        var seq = reader.GetInt64(0);
        // Read the raw UTF-8 bytes directly from SQLite so JSON parsing skips the UTF-16 string allocation and
        // UTF-16 -> UTF-8 re-encoding round-trip.
        var contentBytes = reader.IsDBNull(1) ? [] : reader.GetFieldValue<byte[]>(1);
        var message = MessageJson.Deserialize(contentBytes);
        var usage = reader.IsDBNull(2) ? null : MessageJson.ParseUsage(reader.GetFieldValue<byte[]>(2));
        var row = $"message {seq.ToString(CultureInfo.InvariantCulture)} of session {sessionId}";
        var at = StorageDb.ParseCanonicalTimestamp(
            StorageDb.ReadText(reader, 3, "at", _databasePath, row),
            "at",
            _databasePath,
            row);
        var modelKey = reader.IsDBNull(4) ? null : reader.GetString(4);
        var injectedTokens = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
        var messageId = reader.IsDBNull(6) ? SessionMessageIds.ForMessage(seq) : reader.GetString(6);
        return new StoredMessage(seq, message, usage, at, modelKey, injectedTokens) { MessageId = messageId };
    }

    public async Task<long> LastSeqAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        if (_lastSeq.TryGetValue(sessionId, out var cached))
        {
            return cached;
        }

        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        return await ReadLastSeqAsync(connection, null, sessionId, ct).ConfigureAwait(false);
    }

    public async Task<long> AppendCompactionAsync(string sessionId, CompactionRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Summary);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        if (!string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The compaction row's session id must match the target session.", nameof(record));
        }

        return await EnqueueAsync(new AppendCompactionOp(sessionId, record with { Seq = 0 }, ct), ct).ConfigureAwait(false);
    }

    public async Task UpdateCompactionAsync(CompactionRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Summary);
        StoragePaths.SafeSegment(record.SessionId, nameof(record));
        if (!await EnqueueAsync(new UpdateCompactionOp(record, ct), ct).ConfigureAwait(false))
        {
            ForgeLog.Warn("compaction", $"compaction row {record.Seq} of session {record.SessionId} was not found to update");
        }
    }

    public async Task<long> MoveCompactionAsync(string sessionId, long fromSeq, CompactionRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Summary);
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentOutOfRangeException.ThrowIfLessThan(fromSeq, 1);
        if (!string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The compaction row's session id must match the target session.", nameof(record));
        }

        return await EnqueueAsync(new MoveCompactionOp(sessionId, fromSeq, record, ct), ct).ConfigureAwait(false);
    }

    /// <summary>All compaction rows of the session, oldest first.</summary>
    public async Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                   metadata_json, at, native_json, input_id, error_type, input_delivery, credential_id
            FROM session_compactions WHERE session_id = $id ORDER BY seq
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        var rows = new List<CompactionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadCompaction(reader, _databasePath));
        }

        return rows;
    }

    /// <summary>Highest message sequence number of the session, or 0 when empty.</summary>
    public async Task<long> GetLastSeqAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        if (_lastSeq.TryGetValue(sessionId, out var cached))
        {
            return cached;
        }

        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            "SELECT COALESCE(MAX(seq), 0) FROM messages WHERE session_id = $id");
        command.Parameters.AddWithValue("$id", sessionId);
        var last = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        _lastSeq.TryAdd(sessionId, last);
        return last;
    }

    /// <summary>Compaction rows of the session with fromSeq &lt;= seq &lt; beforeSeq, oldest first, omitting <c>native_json</c>.</summary>
    public async Task<IReadOnlyList<CompactionRecord>> GetCompactionSummariesAsync(
        string sessionId,
        long fromSeq,
        long beforeSeq,
        CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        if (beforeSeq <= fromSeq)
        {
            return [];
        }

        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                   metadata_json, at, NULL, input_id, error_type, input_delivery, credential_id
            FROM session_compactions WHERE session_id = $id AND seq >= $from AND seq < $before ORDER BY seq
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$from", fromSeq);
        command.Parameters.AddWithValue("$before", beforeSeq);
        var rows = new List<CompactionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadCompaction(reader, _databasePath));
        }

        return rows;
    }

    /// <summary>The sequence number of the newest completed compaction row of the session, or null when none completed.</summary>
    public async Task<long?> GetLatestCompletedCompactionSeqAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            "SELECT seq FROM session_compactions WHERE session_id = $id AND status = 'completed' ORDER BY seq DESC LIMIT 1");
        command.Parameters.AddWithValue("$id", sessionId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Settles the session's Running compaction rows with a status-guarded update, so a row another writer already completed
    /// is never overwritten. Returns the rows this call actually settled, newest first.
    /// </summary>
    public async Task<IReadOnlyList<CompactionRecord>> SettleRunningCompactionsAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        var running = new List<CompactionRecord>();
        await using (var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false))
        await using (var command = StorageDb.Command(
                         connection,
                         """
                         SELECT session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                                metadata_json, at, NULL, input_id, error_type, input_delivery, credential_id
                         FROM session_compactions
                         WHERE session_id = $id AND status = 'running'
                         ORDER BY seq DESC
                         """))
        {
            command.Parameters.AddWithValue("$id", sessionId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                running.Add(ReadCompaction(reader, _databasePath));
            }
        }

        if (running.Count == 0)
        {
            return [];
        }

        List<CompactionRecord>? settled = null;
        foreach (var row in running)
        {
            if (!await EnqueueAsync(new SettleRunningCompactionOp(sessionId, row.Seq, ct), ct).ConfigureAwait(false))
            {
                continue;
            }

            (settled ??= []).Add(row with
            {
                Status = CompactionStatus.Failed,
                Error = CompactionErrors.InterruptedMessage,
                ErrorType = CompactionErrors.Interrupted,
            });
        }

        return settled ?? [];
    }

    /// <summary>Compaction rows of the session with fromSeq &lt;= seq &lt; beforeSeq, oldest first.</summary>
    public async Task<IReadOnlyList<CompactionRecord>> GetCompactionsAsync(
        string sessionId,
        long fromSeq,
        long beforeSeq,
        CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        if (beforeSeq <= fromSeq)
        {
            return [];
        }

        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                   metadata_json, at, native_json, input_id, error_type, input_delivery, credential_id
            FROM session_compactions WHERE session_id = $id AND seq >= $from AND seq < $before ORDER BY seq
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$from", fromSeq);
        command.Parameters.AddWithValue("$before", beforeSeq);
        var rows = new List<CompactionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadCompaction(reader, _databasePath));
        }

        return rows;
    }

    /// <summary>The newest completed compaction row of the session, or null when none completed.</summary>
    public async Task<CompactionRecord?> GetLatestCompletedCompactionAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                   metadata_json, at, native_json, input_id, error_type, input_delivery, credential_id
            FROM session_compactions WHERE session_id = $id AND status = 'completed' ORDER BY seq DESC LIMIT 1
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadCompaction(reader, _databasePath) : null;
    }

    public async Task<CompactionRecord?> FindCompactionByInputIdAsync(string inputId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputId);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                   metadata_json, at, native_json, input_id, error_type, input_delivery, credential_id
            FROM session_compactions WHERE input_id = $input
            """);
        command.Parameters.AddWithValue("$input", inputId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadCompaction(reader, _databasePath) : null;
    }

    private static CompactionRecord ReadCompaction(SqliteDataReader reader, string databasePath)
    {
        var sessionId = reader.GetString(0);
        var seq = reader.GetInt64(1);
        var row = $"compaction {seq.ToString(CultureInfo.InvariantCulture)} of session {sessionId}";
        var usage = reader.IsDBNull(9) ? null : MessageJson.ParseUsage(reader.GetFieldValue<byte[]>(9));
        return new CompactionRecord(
            sessionId,
            seq,
            ParseCompactionStatus(reader.GetString(2)),
            ParseCompactionReason(reader.GetString(3)),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            usage,
            reader.IsDBNull(10) ? null : reader.GetString(10),
            StorageDb.ParseCanonicalTimestamp(StorageDb.ReadText(reader, 11, "at", databasePath, row), "at", databasePath, row))
        {
            NativeJson = reader.IsDBNull(12) ? null : reader.GetString(12),
            InputId = reader.IsDBNull(13) ? null : reader.GetString(13),
            ErrorType = reader.IsDBNull(14) ? null : reader.GetString(14),
            InputDelivery = reader.IsDBNull(15) ? null : reader.GetString(15),
            CredentialId = reader.IsDBNull(16) ? null : reader.GetString(16),
        };
    }

    private static string CompactionStatusName(CompactionStatus status) => status switch
    {
        CompactionStatus.Running => "running",
        CompactionStatus.Completed => "completed",
        CompactionStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static string CompactionReasonName(CompactionReason reason) => reason switch
    {
        CompactionReason.Auto => "auto",
        CompactionReason.Manual => "manual",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    private static CompactionStatus ParseCompactionStatus(string status) => status switch
    {
        "running" => CompactionStatus.Running,
        "completed" => CompactionStatus.Completed,
        "failed" => CompactionStatus.Failed,
        _ => throw new InvalidOperationException($"Unknown compaction status '{status}'."),
    };

    private static CompactionReason ParseCompactionReason(string reason) => reason switch
    {
        "auto" => CompactionReason.Auto,
        "manual" => CompactionReason.Manual,
        _ => throw new InvalidOperationException($"Unknown compaction reason '{reason}'."),
    };

    /// <summary>
    /// The session's executed tool calls by name, read from the tally recorded at execution time: top-level calls and the
    /// calls scripts made inside <c>run_code</c> both sit here, each under the tool that ran it. Most used first, ties by
    /// name. A session with no recorded calls (including one from before the tally existed) reports none.
    /// </summary>
    public async Task<IReadOnlyList<ToolCallCount>> ToolCallsAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        await using var command = StorageDb.Command(
            connection,
            """
            SELECT tool_name, calls
            FROM tool_call_counts
            WHERE session_id = $session
            ORDER BY calls DESC, tool_name
            """);
        command.Parameters.AddWithValue("$session", sessionId);
        var counts = new List<ToolCallCount>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0))
            {
                continue;
            }

            counts.Add(new ToolCallCount(reader.GetString(0), reader.GetInt32(1)));
        }

        return counts;
    }

    /// <summary>Adds executed calls of one tool to the session's tally; see <see cref="ISessionStore.RecordToolCallsAsync"/>.</summary>
    public Task RecordToolCallsAsync(string sessionId, string toolName, int calls, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(calls);
        return EnqueueAsync(new RecordToolCallsOp(sessionId, toolName, calls, ct), ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _writes.Writer.TryComplete();
        if (_writerLoop is not null)
        {
            await _writerLoop.ConfigureAwait(false);
        }

        SqliteConnection.ClearAllPools();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _writes.Writer.TryComplete();
        try
        {
            _writerLoop?.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Shutdown must not throw; failures already surfaced through the write operations.
        }

        SqliteConnection.ClearAllPools();
    }

    internal static string StatusName(SessionStatus status) => status switch
    {
        SessionStatus.Active => StorageSchema.StatusActive,
        SessionStatus.Archived => StorageSchema.StatusArchived,
        SessionStatus.Deleted => StorageSchema.StatusDeleted,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown session status."),
    };

    private static SessionStatus ParseStatus(string value, string databasePath, string row) => value switch
    {
        StorageSchema.StatusActive => SessionStatus.Active,
        StorageSchema.StatusArchived => SessionStatus.Archived,
        StorageSchema.StatusDeleted => SessionStatus.Deleted,
        _ => throw StorageDb.Malformed(databasePath, "status", row, $"'{value}' is not one of Active, Archived, Deleted", null),
    };

    private static string? ParseTitleSource(string? value, string databasePath, string row) => value switch
    {
        null or SessionTitleSource.Agent or SessionTitleSource.User => value,
        _ => throw StorageDb.Malformed(databasePath, "title_source", row, $"'{value}' is not a title source this build writes", null),
    };

    private static ModelSettings? ReadModel(
        SqliteDataReader reader,
        string databasePath,
        string row)
    {
        var model = StorageDb.ReadOptionalText(reader, 21, "model", databasePath, row);
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var provider = StorageDb.ReadOptionalText(reader, 22, "model_provider", databasePath, row);
        var effort = 0;
        if (!reader.IsDBNull(23))
        {
            effort = reader.GetInt32(23);
            if (!Enum.IsDefined(typeof(ThinkingEffort), effort))
            {
                throw StorageDb.Malformed(databasePath, "model_effort", row, $"'{effort}' is not a thinking effort", null);
            }
        }

        return new ModelSettings(model, (ThinkingEffort)effort, ProviderId: provider);
    }

    private static string ResolveDatabasePath(string dataSource) =>
        dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
        dataSource.StartsWith(":memory:", StringComparison.OrdinalIgnoreCase)
            ? dataSource
            : Path.GetFullPath(dataSource);

    /// <summary>
    /// Runs a <c>sessions</c> read. A broken old schema is explained instead of surfacing SQLite's bare "no such column".
    /// </summary>
    private static async Task<SqliteDataReader> ExecuteSessionReadAsync(SqliteCommand command, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.Message.Contains("no such column", StringComparison.Ordinal))
        {
            throw new InvalidDataException("forge.db is missing a sessions column; rebuild the database.", exception);
        }
    }
    private SessionInfo ReadSession(SqliteDataReader reader, string? knownId)
    {
        var id = StorageDb.ReadText(reader, 0, "id", _databasePath, knownId ?? "a session whose id cannot be read");
        var row = $"session {id}";
        var createdAt = StorageDb.ParseCanonicalTimestamp(
            StorageDb.ReadText(reader, 3, "created_at", _databasePath, row),
            "created_at",
            _databasePath,
            row);
        return new SessionInfo(
            id,
            StorageDb.ReadText(reader, 1, "workspace_path", _databasePath, row),
            StorageDb.ReadText(reader, 2, "title", _databasePath, row),
            createdAt)
        {
            ProjectId = StorageDb.ReadOptionalText(reader, 4, "project_id", _databasePath, row),
            WorktreePath = StorageDb.ReadOptionalText(reader, 5, "worktree_path", _databasePath, row),
            Branch = StorageDb.ReadOptionalText(reader, 6, "branch", _databasePath, row),
            ParentSessionId = StorageDb.ReadOptionalText(reader, 7, "parent_session_id", _databasePath, row),
            AgentKind = StorageDb.ReadOptionalText(reader, 8, "agent_kind", _databasePath, row),
            Task = StorageDb.ReadOptionalText(reader, 9, "task", _databasePath, row),
            Status = ParseStatus(StorageDb.ReadText(reader, 10, "status", _databasePath, row), _databasePath, row),
            LastActiveAt = StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 11, "last_active_at", _databasePath, row),
                "last_active_at",
                _databasePath,
                row),
            DeletedAt = StorageDb.ReadOptionalText(reader, 12, "deleted_at", _databasePath, row) is { } deletedAt
                ? StorageDb.ParseCanonicalTimestamp(deletedAt, "deleted_at", _databasePath, row)
                : null,
            ForkOfBranch = StorageDb.ReadOptionalText(reader, 13, "fork_of_branch", _databasePath, row),
            ForkBaseSha = StorageDb.ReadOptionalText(reader, 14, "fork_base_sha", _databasePath, row),
            LineageRootId = StorageDb.ReadText(reader, 15, "lineage_root_id", _databasePath, row),
            Origin = ParseOrigin(StorageDb.ReadOptionalText(reader, 16, "origin_kind", _databasePath, row), _databasePath, row),
            PrefixFingerprint = StorageDb.ReadOptionalText(reader, 17, "prefix_fingerprint", _databasePath, row),
            AutomationId = StorageDb.ReadOptionalText(reader, 18, "automation_id", _databasePath, row),
            AutomationRunId = StorageDb.ReadOptionalText(reader, 19, "automation_run_id", _databasePath, row),
            TitleSource = ParseTitleSource(
                StorageDb.ReadOptionalText(reader, 20, "title_source", _databasePath, row),
                _databasePath,
                row),
            Model = ReadModel(reader, _databasePath, row),
            WorkingDirectory = StorageDb.ReadOptionalText(reader, 24, "working_directory", _databasePath, row),
            Unread = !reader.IsDBNull(25) && reader.GetInt64(25) != 0,
            ArchivedAt = StorageDb.ReadOptionalText(reader, 26, "archived_at", _databasePath, row) is { } archivedAt
                ? StorageDb.ParseCanonicalTimestamp(archivedAt, "archived_at", _databasePath, row)
                : null,
            ForkSessionId = StorageDb.ReadOptionalText(reader, 27, "fork_session_id", _databasePath, row),
            ForkBoundarySeq = reader.IsDBNull(28) ? null : reader.GetInt64(28),
        };
    }

    private static Channel<IWriteOp> CreateChannel() => Channel.CreateBounded<IWriteOp>(
        new BoundedChannelOptions(WriterQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

    private Task EnsureInitializedAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _initialization.Value;
    }

    private async Task InitializeAsync()
    {
        if (_dataDirectory is not null)
        {
            Directory.CreateDirectory(_dataDirectory);
        }

        await using (var connection = await StorageDb.OpenAsync(_connectionString, CancellationToken.None).ConfigureAwait(false))
        {
            await StorageDb.ConfigureAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureAsync(connection, _databasePath, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureSubAgentStateAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureBackgroundJobsAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureSessionMessageOutboxAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureToolCallCountsAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureRunClaimsAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await StorageSchema.EnsureMessageMediaRefsAsync(connection, CancellationToken.None).ConfigureAwait(false);
            await SweepMediaFilesAsync(connection, CancellationToken.None).ConfigureAwait(false);
        }

        _writerLoop = Task.Run(RunWriterAsync, CancellationToken.None);
    }

    private async Task RunWriterAsync()
    {
        try
        {
            await using var connection = await StorageDb.OpenAsync(_connectionString, CancellationToken.None).ConfigureAwait(false);
            await StorageDb.ConfigureAsync(connection, CancellationToken.None).ConfigureAwait(false);
            var batch = new List<IWriteOp>(WriterBatchLimit);
            var sequences = new SeqAllocator(this);
            while (await _writes.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < WriterBatchLimit && _writes.Reader.TryRead(out var op))
                {
                    batch.Add(op);
                }

                await ExecuteBatchAsync(connection, batch, sequences).ConfigureAwait(false);
            }
        }
        catch (Exception fatal)
        {
            Volatile.Write(ref _writerFault, fatal);
            _writes.Writer.TryComplete(fatal);
            while (_writes.Reader.TryRead(out var pending))
            {
                pending.Fail(fatal);
            }
        }
    }

    private static async Task ExecuteBatchAsync(SqliteConnection connection, List<IWriteOp> batch, SeqAllocator sequences)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                foreach (var op in batch)
                {
                    op.BeginAttempt();
                }

                // BEGIN IMMEDIATE: the writer takes the write lock up front, so a busy database surfaces here (and is
                // retried) instead of on the first write statement halfway through the batch.
                await using var transaction = connection.BeginTransaction(deferred: false);
                foreach (var op in batch)
                {
                    if (op.Cancellation.IsCancellationRequested)
                    {
                        op.Fail(new OperationCanceledException(op.Cancellation));
                        continue;
                    }

                    if (op.UsesSavepoint)
                    {
                        await RunContainedAsync(transaction, op, connection, sequences).ConfigureAwait(false);
                    }
                    else
                    {
                        await op.RunAsync(connection, transaction, sequences).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                sequences.Commit();
                foreach (var op in batch)
                {
                    op.Complete();
                }

                return;
            }
            catch (SqliteException exception) when (attempt < LockRetryCount && IsTransient(exception))
            {
                sequences.Reset();
                await Task.Delay(5 * (attempt + 1), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                sequences.Reset();
                foreach (var op in batch)
                {
                    op.Fail(exception);
                }

                return;
            }
        }
    }

    /// <summary>
    /// Runs one op under its own savepoint (I1): a failure of the op - an occupancy conflict, a refused handover or
    /// purge, any statement error - rolls back only to that savepoint and fails only that op once the batch commits;
    /// the other writes of the batch go through. A transient lock error and a failed savepoint rollback still fail the
    /// whole batch (the transaction itself is no longer usable then).
    /// </summary>
    private static async Task RunContainedAsync(
        SqliteTransaction transaction,
        IWriteOp op,
        SqliteConnection connection,
        SeqAllocator sequences)
    {
        await transaction.SaveAsync(OperationSavepoint, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await op.RunAsync(connection, transaction, sequences).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not SqliteException { SqliteErrorCode: 5 or 6 })
        {
            await transaction.RollbackAsync(OperationSavepoint, CancellationToken.None).ConfigureAwait(false);
            await transaction.ReleaseAsync(OperationSavepoint, CancellationToken.None).ConfigureAwait(false);
            op.Defer(exception);
            return;
        }

        await transaction.ReleaseAsync(OperationSavepoint, CancellationToken.None).ConfigureAwait(false);
    }

    private static bool IsTransient(SqliteException exception) => exception.SqliteErrorCode is 5 or 6;

    private async Task<T> EnqueueAsync<T>(WriteOp<T> op, CancellationToken ct)
    {
        await EnsureInitializedAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _writerFault) is { } fault)
        {
            throw new InvalidOperationException("The session store writer has stopped.", fault);
        }
        if (!_writes.Writer.TryWrite(op))
        {
            await _writes.Writer.WriteAsync(op, ct).ConfigureAwait(false);
        }

        return await op.Task.ConfigureAwait(false);
    }

    private static async Task<long> ReadLastSeqAsync(SqliteConnection connection, SqliteTransaction? transaction, string sessionId, CancellationToken ct)
    {
        await using var command = StorageDb.Command(
            connection,
            transaction,
            """
            SELECT COALESCE((
                SELECT MAX(seq) FROM (
                    SELECT MAX(seq) AS seq FROM messages WHERE session_id = $id
                    UNION ALL
                    SELECT MAX(seq) AS seq FROM session_compactions WHERE session_id = $id
                )
            ), 0)
            """);
        command.Parameters.AddWithValue("$id", sessionId);
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long value ? value : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private static async Task InsertMessageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        long seq,
        ChatMessage message,
        TokenUsage? usage,
        string? modelKey,
        DateTimeOffset at)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO messages (session_id, seq, role, content_json, usage_json, model_key, injected_tokens, at, message_id)
            VALUES ($id, $seq, $role, CAST($content AS TEXT), $usage, $model, 0, $at, $messageId)
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$seq", seq);
        command.Parameters.AddWithValue("$messageId", "msg_" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$role", MessageJson.RoleName(message.Role));
        command.Parameters.AddWithValue("$content", MessageJson.SerializeUtf8(message));
        command.Parameters.AddWithValue("$usage", (object?)MessageJson.SerializeUsage(usage) ?? DBNull.Value);
        command.Parameters.AddWithValue("$model", (object?)modelKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        await InsertMessageMediaRefsAsync(connection, transaction, sessionId, seq, message).ConfigureAwait(false);
    }
    private interface IWriteOp
    {
        CancellationToken Cancellation { get; }

        /// <summary>True for an op that must not fail the rest of its batch; it runs under <see cref="OperationSavepoint"/>.</summary>
        bool UsesSavepoint { get; }

        ValueTask RunAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences);

        /// <summary>Clears a failure recorded by an earlier, retried attempt of the batch.</summary>
        void BeginAttempt();

        /// <summary>Records a contained failure; reported by <see cref="Complete"/> once the batch commits.</summary>
        void Defer(Exception exception);

        void Complete();

        void Fail(Exception exception);
    }

    private abstract class WriteOp<T> : IWriteOp
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T _result = default!;
        private Exception? _deferred;

        protected WriteOp(CancellationToken cancellationToken) => Cancellation = cancellationToken;

        public CancellationToken Cancellation { get; }

        public virtual bool UsesSavepoint => false;

        public Task<T> Task => _completion.Task;

        public async ValueTask RunAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences) =>
            _result = await ExecuteAsync(connection, transaction, sequences).ConfigureAwait(false);

        public void BeginAttempt() => _deferred = null;

        public void Defer(Exception exception) => _deferred = exception;

        public void Complete()
        {
            if (_deferred is { } failure)
            {
                _completion.TrySetException(failure);
                return;
            }

            if (_completion.Task.IsCompleted)
            {
                return;
            }

            OnCommitted();
            _completion.TrySetResult(_result);
        }

        public void Fail(Exception exception) => _completion.TrySetException(exception);

        protected abstract ValueTask<T> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences);

        /// <summary>Runs after the op's transaction committed and before its result is published to awaiters.</summary>
        protected virtual void OnCommitted()
        {
        }
    }

    private sealed class SeqAllocator(SqliteSessionStore owner)
    {
        private readonly Dictionary<string, long> _pending = new(StringComparer.Ordinal);

        public async ValueTask<long> NextAsync(SqliteConnection connection, SqliteTransaction transaction, string sessionId)
        {
            if (!_pending.TryGetValue(sessionId, out var current))
            {
                current = owner._lastSeq.TryGetValue(sessionId, out var cached)
                    ? cached
                    : await ReadLastSeqAsync(connection, transaction, sessionId, CancellationToken.None).ConfigureAwait(false);
            }

            var next = current + 1;
            _pending[sessionId] = next;
            return next;
        }

        public void Commit()
        {
            foreach (var pair in _pending)
            {
                owner._lastSeq[pair.Key] = pair.Value;
            }

            _pending.Clear();
        }

        public void Reset() => _pending.Clear();
    }

    private sealed class RecordToolCallsOp(string sessionId, string toolName, int calls, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = StorageDb.Command(
                connection,
                transaction,
                """
                INSERT INTO tool_call_counts (session_id, tool_name, calls)
                VALUES ($session, $tool, $calls)
                ON CONFLICT (session_id, tool_name) DO UPDATE SET calls = calls + excluded.calls
                """);
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$tool", toolName);
            command.Parameters.AddWithValue("$calls", calls);
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class TouchSessionOp(string sessionId, DateTimeOffset at, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE sessions SET last_active_at = $at, last_active_ticks = $ticks WHERE id = $id";
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            command.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(at));
            command.Parameters.AddWithValue("$id", sessionId);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class AppendOp(
        SqliteSessionStore owner,
        string sessionId,
        ChatMessage message,
        TokenUsage? usage,
        DateTimeOffset at,
        string? modelKey,
        CancellationToken ct) : WriteOp<long>(ct)
    {
        protected override async ValueTask<long> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            var seq = await sequences.NextAsync(connection, transaction, sessionId).ConfigureAwait(false);
            await SqliteSessionStore.InsertMessageAsync(
                connection,
                transaction,
                sessionId,
                seq,
                message,
                usage,
                modelKey,
                at).ConfigureAwait(false);
            // A message is activity: the idle-archive sweep must see a session whose turn just started as active, not wait for the reply.
            await using var touch = connection.CreateCommand();
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE sessions SET last_active_at = $at, last_active_ticks = $ticks WHERE id = $id";
            touch.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            touch.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(at));
            touch.Parameters.AddWithValue("$id", sessionId);
            await touch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return seq;
        }

        protected override void OnCommitted() => owner.ReleasePendingMedia(message);
    }

    private sealed class SetModelOp(string sessionId, ModelSettings model, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE sessions
                SET model = $model, model_provider = $provider, model_effort = $effort
                WHERE id = $id
                  AND (model IS NOT $model OR model_provider IS NOT $provider OR model_effort IS NOT $effort)
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$model", model.Model);
            command.Parameters.AddWithValue("$provider", (object?)model.ProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$effort", (int)model.Thinking);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class SetAgentKindOp(string sessionId, string? agentKind, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE sessions
                SET agent_kind = $kind
                WHERE id = $id AND agent_kind IS NOT $kind
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$kind", (object?)agentKind ?? DBNull.Value);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class MoveWorkingDirectoryOp(
        string sessionId,
        string? directory,
        ChatMessage message,
        DateTimeOffset at,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE sessions SET working_directory = $directory WHERE id = $id";
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$directory", (object?)directory ?? DBNull.Value);
            var changed = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
            if (!changed)
            {
                return false;
            }

            // An ACP continuation is bound to the directory it was created in; the next turn starts a fresh one.
            await InvalidateProviderSessionAsync(connection, transaction, sessionId).ConfigureAwait(false);

            var seq = await sequences.NextAsync(connection, transaction, sessionId).ConfigureAwait(false);
            await InsertMessageAsync(connection, transaction, sessionId, seq, message, null, null, at).ConfigureAwait(false);

            await using var touch = connection.CreateCommand();
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE sessions SET last_active_at = $at, last_active_ticks = $ticks WHERE id = $id";
            touch.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(at));
            touch.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(at));
            touch.Parameters.AddWithValue("$id", sessionId);
            await touch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class AppendCompactionOp(string sessionId, CompactionRecord record, CancellationToken ct) : WriteOp<long>(ct)
    {
        // A duplicate input_id from another session is an ordinary admission conflict, not a reason to roll back the rest of the
        // writer batch (messages and compactions of other sessions queued with it).
        public override bool UsesSavepoint => true;

        protected override async ValueTask<long> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            var seq = await sequences.NextAsync(connection, transaction, sessionId).ConfigureAwait(false);
            await InsertCompactionAsync(connection, transaction, record with { Seq = seq }).ConfigureAwait(false);
            await using var touch = connection.CreateCommand();
            touch.Transaction = transaction;
            touch.CommandText = "UPDATE sessions SET last_active_at = $at, last_active_ticks = $ticks WHERE id = $id";
            touch.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(record.At));
            touch.Parameters.AddWithValue("$ticks", StorageDb.TimestampTicks(record.At));
            touch.Parameters.AddWithValue("$id", sessionId);
            await touch.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return seq;
        }
    }

    private sealed class UpdateCompactionOp(CompactionRecord record, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE session_compactions
                SET status = $status, reason = $reason, summary = $summary, provider = $provider, model = $model,
                    keep_seq = $keep, error = $error, usage_json = $usage, metadata_json = $metadata,
                    native_json = $native, error_type = $errorType, credential_id = $credential
                WHERE session_id = $id AND seq = $seq
                """;
            command.Parameters.AddWithValue("$id", record.SessionId);
            command.Parameters.AddWithValue("$seq", record.Seq);
            command.Parameters.AddWithValue("$status", CompactionStatusName(record.Status));
            command.Parameters.AddWithValue("$reason", CompactionReasonName(record.Reason));
            command.Parameters.AddWithValue("$summary", record.Summary);
            command.Parameters.AddWithValue("$provider", (object?)record.ProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", (object?)record.Model ?? DBNull.Value);
            command.Parameters.AddWithValue("$keep", (object?)record.KeepSeq ?? DBNull.Value);
            command.Parameters.AddWithValue("$error", (object?)record.Error ?? DBNull.Value);
            command.Parameters.AddWithValue("$usage", (object?)MessageJson.SerializeUsage(record.Usage) ?? DBNull.Value);
            command.Parameters.AddWithValue("$metadata", (object?)record.MetadataJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$native", (object?)record.NativeJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$errorType", (object?)record.ErrorType ?? DBNull.Value);
            command.Parameters.AddWithValue("$credential", (object?)record.CredentialId ?? DBNull.Value);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class SettleRunningCompactionOp(string sessionId, long seq, CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE session_compactions
                SET status = 'failed', error = $error, error_type = $errorType
                WHERE session_id = $id AND seq = $seq AND status = 'running'
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$seq", seq);
            command.Parameters.AddWithValue("$error", CompactionErrors.InterruptedMessage);
            command.Parameters.AddWithValue("$errorType", CompactionErrors.Interrupted);
            return await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
        }
    }

    private sealed class MoveCompactionOp(string sessionId, long fromSeq, CompactionRecord record, CancellationToken ct) : WriteOp<long>(ct)
    {
        public override bool UsesSavepoint => true;

        protected override async ValueTask<long> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            await using (var exists = connection.CreateCommand())
            {
                exists.Transaction = transaction;
                exists.CommandText = "SELECT 1 FROM session_compactions WHERE session_id = $id AND seq = $fromSeq";
                exists.Parameters.AddWithValue("$id", sessionId);
                exists.Parameters.AddWithValue("$fromSeq", fromSeq);
                if (await exists.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is null)
                {
                    throw new InvalidOperationException($"Compaction row {fromSeq} of session {sessionId} was not found to move.");
                }
            }

            var seq = await sequences.NextAsync(connection, transaction, sessionId).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE session_compactions
                SET seq = $newSeq, status = $status, reason = $reason, summary = $summary, provider = $provider, model = $model,
                    keep_seq = $keep, error = $error, usage_json = $usage, metadata_json = $metadata, native_json = $native,
                    error_type = $errorType, credential_id = $credential, input_id = $input, input_delivery = $inputDelivery, at = $at
                WHERE session_id = $id AND seq = $fromSeq
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$fromSeq", fromSeq);
            command.Parameters.AddWithValue("$newSeq", seq);
            command.Parameters.AddWithValue("$status", CompactionStatusName(record.Status));
            command.Parameters.AddWithValue("$reason", CompactionReasonName(record.Reason));
            command.Parameters.AddWithValue("$summary", record.Summary);
            command.Parameters.AddWithValue("$provider", (object?)record.ProviderId ?? DBNull.Value);
            command.Parameters.AddWithValue("$model", (object?)record.Model ?? DBNull.Value);
            command.Parameters.AddWithValue("$keep", (object?)record.KeepSeq ?? DBNull.Value);
            command.Parameters.AddWithValue("$error", (object?)record.Error ?? DBNull.Value);
            command.Parameters.AddWithValue("$usage", (object?)MessageJson.SerializeUsage(record.Usage) ?? DBNull.Value);
            command.Parameters.AddWithValue("$metadata", (object?)record.MetadataJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$native", (object?)record.NativeJson ?? DBNull.Value);
            command.Parameters.AddWithValue("$errorType", (object?)record.ErrorType ?? DBNull.Value);
            command.Parameters.AddWithValue("$credential", (object?)record.CredentialId ?? DBNull.Value);
            command.Parameters.AddWithValue("$input", (object?)record.InputId ?? DBNull.Value);
            command.Parameters.AddWithValue("$inputDelivery", (object?)record.InputDelivery ?? DBNull.Value);
            command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(record.At));
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            return seq;
        }
    }

    private static async Task InsertCompactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CompactionRecord record)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO session_compactions
                (session_id, seq, status, reason, summary, provider, model, keep_seq, error, usage_json,
                 metadata_json, at, native_json, input_id, error_type, input_delivery, credential_id)
            VALUES ($id, $seq, $status, $reason, $summary, $provider, $model, $keep, $error, $usage,
                    $metadata, $at, $native, $input, $errorType, $inputDelivery, $credential)
            """;
        command.Parameters.AddWithValue("$id", record.SessionId);
        command.Parameters.AddWithValue("$seq", record.Seq);
        command.Parameters.AddWithValue("$status", CompactionStatusName(record.Status));
        command.Parameters.AddWithValue("$reason", CompactionReasonName(record.Reason));
        command.Parameters.AddWithValue("$summary", record.Summary);
        command.Parameters.AddWithValue("$provider", (object?)record.ProviderId ?? DBNull.Value);
        command.Parameters.AddWithValue("$model", (object?)record.Model ?? DBNull.Value);
        command.Parameters.AddWithValue("$keep", (object?)record.KeepSeq ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)record.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$usage", (object?)MessageJson.SerializeUsage(record.Usage) ?? DBNull.Value);
        command.Parameters.AddWithValue("$metadata", (object?)record.MetadataJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", StorageDb.FormatTimestamp(record.At));
        command.Parameters.AddWithValue("$native", (object?)record.NativeJson ?? DBNull.Value);
        command.Parameters.AddWithValue("$input", (object?)record.InputId ?? DBNull.Value);
        command.Parameters.AddWithValue("$errorType", (object?)record.ErrorType ?? DBNull.Value);
        command.Parameters.AddWithValue("$inputDelivery", (object?)record.InputDelivery ?? DBNull.Value);
        command.Parameters.AddWithValue("$credential", (object?)record.CredentialId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
