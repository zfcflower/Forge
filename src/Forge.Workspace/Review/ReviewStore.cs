using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Forge.Workspace;

/// <summary>
/// Review comments, review marks and review conclusions for every workspace in one SQLite database (WAL, outside the
/// repository). Writes are short transactions on pooled connections, so concurrent sessions do not serialize on a shared
/// writer. The schema is one idempotent script (<c>CREATE TABLE IF NOT EXISTS</c>), so a table added by a later wave appears
/// on the next open of an existing database and no version number has to be bumped; nothing here drops or rewrites a column.
/// </summary>
public sealed partial class ReviewStore : IDisposable
{
    public const string DatabaseFileName = "reviews.db";
    private const int CommandTimeoutSeconds = 30;
    private const int MaxQueryLimit = 5000;

    private const string Columns =
        "id, workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved, created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS review_comments (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_path TEXT NOT NULL,
            session_id TEXT NOT NULL,
            file_path TEXT NOT NULL,
            new_line_start INTEGER NOT NULL,
            new_line_end INTEGER NOT NULL,
            body TEXT NOT NULL,
            status TEXT NOT NULL,
            is_resolved INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            sent_at TEXT NULL,
            base_commit TEXT NULL,
            anchor_json TEXT NULL,
            reply_verdict TEXT NULL,
            reply_text TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_review_comments_scope ON review_comments (workspace_path, session_id, status);
        CREATE INDEX IF NOT EXISTS ix_review_comments_file ON review_comments (workspace_path, session_id, file_path);
        CREATE TABLE IF NOT EXISTS review_marks (
            workspace_path TEXT NOT NULL,
            session_id TEXT NOT NULL,
            kind INTEGER NOT NULL,
            file_path TEXT NOT NULL,
            item_hash TEXT NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (workspace_path, session_id, kind, file_path, item_hash)
        );
        CREATE TABLE IF NOT EXISTS step_review_verdicts (
            session_id TEXT NOT NULL,
            step_id TEXT NOT NULL,
            verdict INTEGER NOT NULL,
            commit_id TEXT NULL,
            at TEXT NOT NULL,
            tree TEXT NULL,
            rounds INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (session_id, step_id)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS review_conclusions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            workspace_path TEXT NOT NULL,
            session_id TEXT NOT NULL,
            step_id TEXT NULL,
            base_commit TEXT NULL,
            head_commit TEXT NULL,
            outcome INTEGER NOT NULL,
            body TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_review_conclusions_session ON review_conclusions (session_id, created_at);
        """;

    private readonly string dataDirectory;
    private readonly SemaphoreSlim initGate = new(1, 1);
    private readonly string connectionString;
    private int disposed;
    /// <summary>First opens between entry and exit, so <see cref="Dispose"/> never pulls the gate out from under one.</summary>
    private int active;

    /// <summary>
    /// The owner's teardown edge (the app's workspace services dispose the store they hold). The gate guards the once-only
    /// schema run; it is closed only when that run is not inside — it is waited on asynchronously only, so an open one
    /// releases nothing — and a store that is already initialized keeps answering exactly as before: only a <em>first</em>
    /// open after this point is refused, through the <see cref="IOException"/> channel its callers already degrade on.
    /// The pooled SQLite connections stay the process pool's to clear (the forge.db stores do that during their own
    /// teardown), so there is nothing else a Dispose here could release.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref active) == 0)
        {
            initGate.Dispose();
        }
    }
    private bool initialized;

    public ReviewStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        this.dataDirectory = Path.GetFullPath(dataDirectory);
        DatabasePath = Path.Combine(this.dataDirectory, DatabaseFileName);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = CommandTimeoutSeconds,
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task<ReviewComment> AddAsync(NewReviewComment comment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.WorkspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.FilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.Body);
        ArgumentOutOfRangeException.ThrowIfLessThan(comment.NewLineStart, 1);
        var end = comment.NewLineEnd ?? comment.NewLineStart;
        ArgumentOutOfRangeException.ThrowIfLessThan(end, comment.NewLineStart);

        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO review_comments
                (workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved,
                 created_at, updated_at, sent_at, base_commit, anchor_json)
            VALUES ($workspace, $session, $file, $start, $end, $body, $status, 0, $now, $now, NULL, $base, $anchor)
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$workspace", comment.WorkspacePath);
        command.Parameters.AddWithValue("$session", comment.SessionId);
        command.Parameters.AddWithValue("$file", comment.FilePath);
        command.Parameters.AddWithValue("$start", comment.NewLineStart);
        command.Parameters.AddWithValue("$end", end);
        command.Parameters.AddWithValue("$body", comment.Body);
        command.Parameters.AddWithValue("$status", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        command.Parameters.AddWithValue("$base", (object?)comment.BaseCommit ?? DBNull.Value);
        command.Parameters.AddWithValue("$anchor", comment.Anchor is null ? DBNull.Value : JsonSerializer.Serialize(comment.Anchor, WorkspaceJsonContext.Default.DiffAnchor));

        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        return (await GetAsync(id, ct).ConfigureAwait(false))!;
    }

    public async Task<ReviewComment?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM review_comments WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadComment(reader) : null;
    }

    /// <summary>Queries comments by workspace, session, file, status and resolution state; newest first.</summary>
    public async Task<IReadOnlyList<ReviewComment>> QueryAsync(ReviewQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var where = new List<string>();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (!string.IsNullOrWhiteSpace(query.WorkspacePath))
        {
            where.Add("workspace_path = $workspace");
            command.Parameters.AddWithValue("$workspace", query.WorkspacePath);
        }

        if (!string.IsNullOrWhiteSpace(query.SessionId))
        {
            where.Add("session_id = $session");
            command.Parameters.AddWithValue("$session", query.SessionId);
        }

        if (!string.IsNullOrWhiteSpace(query.FilePath))
        {
            where.Add("file_path = $file");
            command.Parameters.AddWithValue("$file", query.FilePath);
        }

        if (query.Status is { } status)
        {
            where.Add("status = $status");
            command.Parameters.AddWithValue("$status", StatusText(status));
        }

        if (query.IsResolved is { } resolved)
        {
            where.Add("is_resolved = $resolved");
            command.Parameters.AddWithValue("$resolved", resolved ? 1 : 0);
        }

        var limit = Math.Clamp(query.Limit, 1, MaxQueryLimit);
        command.CommandText =
            $"SELECT {Columns} FROM review_comments" +
            (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : string.Empty) +
            " ORDER BY created_at DESC, id DESC LIMIT $limit OFFSET $offset";
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", Math.Max(0, query.Offset));

        var comments = new List<ReviewComment>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            comments.Add(ReadComment(reader));
        }

        return comments;
    }

    public Task<IReadOnlyList<ReviewComment>> GetDraftsAsync(string workspacePath, string sessionId, CancellationToken ct = default) =>
        QueryAsync(new ReviewQuery
        {
            WorkspacePath = workspacePath,
            SessionId = sessionId,
            Status = ReviewCommentStatus.Draft,
            Limit = MaxQueryLimit,
        }, ct);

    public Task<IReadOnlyList<ReviewComment>> GetDraftsAsync(string workspacePath, string sessionId, string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        return QueryAsync(new ReviewQuery
        {
            WorkspacePath = workspacePath,
            SessionId = sessionId,
            FilePath = filePath,
            Status = ReviewCommentStatus.Draft,
            Limit = MaxQueryLimit,
        }, ct);
    }

    /// <summary>Moves a draft to the lines its code now occupies; sent comments keep the lines they were sent with.</summary>
    public async Task<bool> UpdateLocationAsync(long id, int newLineStart, int newLineEnd, DiffAnchor? anchor, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(newLineStart, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(newLineEnd, newLineStart);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE review_comments SET new_line_start = $start, new_line_end = $end, anchor_json = $anchor, updated_at = $now WHERE id = $id AND status = $draft";
        command.Parameters.AddWithValue("$start", newLineStart);
        command.Parameters.AddWithValue("$end", newLineEnd);
        command.Parameters.AddWithValue("$anchor", anchor is null ? DBNull.Value : JsonSerializer.Serialize(anchor, WorkspaceJsonContext.Default.DiffAnchor));
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> UpdateBodyAsync(long id, string body, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_comments SET body = $body, updated_at = $now WHERE id = $id";
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> SetResolvedAsync(long id, bool resolved, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_comments SET is_resolved = $resolved, updated_at = $now WHERE id = $id";
        command.Parameters.AddWithValue("$resolved", resolved ? 1 : 0);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM review_comments WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    /// <summary>Marks drafts as sent in one statement and returns the updated rows, in the order given.</summary>
    public async Task<IReadOnlyList<ReviewComment>> MarkSentAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var names = new List<string>(ids.Count);
        var order = new Dictionary<long, int>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "$id" + i.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            command.Parameters.AddWithValue(name, ids[i]);
            order[ids[i]] = i;
        }

        command.CommandText =
            $"UPDATE review_comments SET status = $sent, sent_at = $now, updated_at = $now WHERE status = $draft AND id IN ({string.Join(", ", names)})";
        command.Parameters.AddWithValue("$sent", StatusText(ReviewCommentStatus.Sent));
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var updated = new List<ReviewComment>(ids.Count);
        command.CommandText = $"SELECT {Columns} FROM review_comments WHERE id IN ({string.Join(", ", names)})";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            updated.Add(ReadComment(reader));
        }

        return updated.OrderBy(comment => order.TryGetValue(comment.Id, out var position) ? position : int.MaxValue).ToArray();
    }

    public async Task<bool> UpdateDraftBodyAsync(long id, string body, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_comments SET body = $body, updated_at = $now WHERE id = $id AND status = $draft";
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<int> RestoreDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return 0;
        }
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var names = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "$id" + i.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            command.Parameters.AddWithValue(name, ids[i]);
        }
        command.CommandText =
            $"UPDATE review_comments SET status = $draft, sent_at = NULL, updated_at = $now WHERE status = $sent AND id IN ({string.Join(", ", names)})";
        command.Parameters.AddWithValue("$sent", StatusText(ReviewCommentStatus.Sent));
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies every comment, mark and conclusion of <paramref name="fromSessionId"/> in the workspace to
    /// <paramref name="toSessionId"/> in one transaction. Only <c>session_id</c> changes: <c>workspace_path</c> and all other
    /// columns stay as they were, copied rows get new ids, and the source rows are left in place. Returns the number of
    /// comments copied (conclusions are copied as well and are not in that count, like marks).
    /// </summary>
    public async Task<int> CopySessionAsync(string workspacePath, string fromSessionId, string toSessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(toSessionId);
        if (string.Equals(fromSessionId, toSessionId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The source and target session must differ.", nameof(toSessionId));
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO review_comments
                (workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved,
                 created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text)
            SELECT workspace_path, $to, file_path, new_line_start, new_line_end, body, status, is_resolved,
                   created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text
            FROM review_comments WHERE workspace_path = $workspace AND session_id = $from ORDER BY id;
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$from", fromSessionId);
        command.Parameters.AddWithValue("$to", toSessionId);
        var copied = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        command.CommandText = """
            INSERT OR IGNORE INTO review_marks (workspace_path, session_id, kind, file_path, item_hash, created_at)
            SELECT workspace_path, $to, kind, file_path, item_hash, created_at
            FROM review_marks WHERE workspace_path = $workspace AND session_id = $from;
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await CopyConclusionsAsync(connection, transaction, fromSessionId, toSessionId, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return copied;
    }

    /// <summary>Deletes every comment, mark and conclusion of a session across all workspaces; returns the number of comments removed.</summary>
    public async Task<int> DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$session", sessionId);
        command.CommandText = "DELETE FROM review_comments WHERE session_id = $session";
        var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM review_marks WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM review_conclusions WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM step_review_verdicts WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Stores the agent's answer to a sent comment: the verdict (<c>apply</c>, <c>push_back</c> or <c>clarify</c>) and its
    /// text, replacing an earlier answer. <paramref name="resolve"/> also marks the comment resolved in the same write; a
    /// clarifying question leaves it open. Returns false when the comment does not exist.
    /// </summary>
    public async Task<bool> SetReplyAsync(long id, string verdict, string? text, bool resolve, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verdict);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = resolve
            ? "UPDATE review_comments SET reply_verdict = $verdict, reply_text = $text, is_resolved = 1, updated_at = $now WHERE id = $id"
            : "UPDATE review_comments SET reply_verdict = $verdict, reply_text = $text, updated_at = $now WHERE id = $id";
        command.Parameters.AddWithValue("$verdict", verdict);
        command.Parameters.AddWithValue("$text", string.IsNullOrWhiteSpace(text) ? DBNull.Value : text.Trim());
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (initialized)
        {
            return;
        }

        // The active count is taken before the disposed check and Dispose reads it after setting its own flag, so a
        // first open that passed the check is always inside the count a concurrent Dispose sees — the gate is only ever
        // closed while nothing can still be waiting on or releasing it.
        Interlocked.Increment(ref active);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                throw new IOException("the review store is gone with its owner");
            }

            await initGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (initialized)
                {
                    return;
                }

                Directory.CreateDirectory(dataDirectory);
                await using var connection = new SqliteConnection(connectionString);
                await connection.OpenAsync(ct).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                command.CommandText = SchemaSql;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                initialized = true;
            }
            finally
            {
                initGate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    private static ReviewComment ReadComment(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetInt32(4),
        reader.GetInt32(5),
        reader.GetString(6),
        ParseStatus(reader.GetString(7)),
        reader.GetInt64(8) != 0,
        ParseTimestamp(reader.GetString(9)),
        ParseTimestamp(reader.GetString(10)),
        reader.IsDBNull(11) ? null : ParseTimestamp(reader.GetString(11)),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.IsDBNull(13) ? null : JsonSerializer.Deserialize(reader.GetString(13), WorkspaceJsonContext.Default.DiffAnchor),
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15));

    private static string StatusText(ReviewCommentStatus status) => status == ReviewCommentStatus.Draft ? "draft" : "sent";

    private static ReviewCommentStatus ParseStatus(string text) =>
        string.Equals(text, "sent", StringComparison.Ordinal) ? ReviewCommentStatus.Sent : ReviewCommentStatus.Draft;

    private static string FormatTimestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
