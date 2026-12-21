using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Forge.Workspace;

/// <summary>
/// Review comments, review marks and review conclusions for every workspace in one SQLite database (WAL, outside the
/// repository). Writes are short transactions on pooled connections, so concurrent sessions do not serialize on a shared
/// writer. The schema is one idempotent script (<c>CREATE TABLE IF NOT EXISTS</c>), so a table added by a later wave appears
/// on the next open of an existing database and no version number has to be bumped. A column added by a later wave is
/// appended by <c>ALTER TABLE ... ADD COLUMN</c> only when <c>PRAGMA table_info</c> does not list it yet, so a database
/// written by an older build still opens and its rows read back with the defaults those columns declare; nothing here
/// drops, renames or rewrites a column.
/// </summary>
public sealed partial class ReviewStore : IDisposable
{
    public const string DatabaseFileName = "reviews.db";
    private const int CommandTimeoutSeconds = 30;
    private const int MaxQueryLimit = 5000;

    /// <summary>
    /// The <see cref="ReviewComment.ResolvedBy"/> value a resolve by the agent writes (<see cref="SetReplyAsync"/>); a
    /// resolve by the user passes whatever word the caller wants to show.
    /// </summary>
    public const string AgentResolver = "agent";

    private const string Columns =
        "id, workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved, created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text, author, severity, step_id, state, resolved_by, kind, side, archived_at, region_json";

    /// <summary>
    /// The columns later waves added to <c>review_comments</c>, each as a complete <c>ADD COLUMN</c> clause. The definitions
    /// are kept identical to the <see cref="SchemaSql"/> ones, so a database that was migrated and one that was created
    /// fresh end up with the same shape. The defaults are what a row written before the column existed reads back as: the
    /// author is the user, the severity is <see cref="ReviewSeverity.Major"/> (nobody read a severity then, and an old row
    /// must not silently become a note), the state is <see cref="ReviewCommentState.None"/> and nothing is dismissed or
    /// resolved by anybody. An old row has no <c>step_id</c>, so it never enters a step's blocking set. It also has no
    /// <c>kind</c> or <c>side</c>, so it reads back as a line comment on the worktree side — which is what every row written
    /// before those columns existed is — and no <c>archived_at</c>, so an old row is never hidden from a query.
    /// </summary>
    private static readonly (string Name, string Definition)[] AddedCommentColumns =
    [
        ("author", "author TEXT NOT NULL DEFAULT 'user'"),
        ("severity", "severity INTEGER NOT NULL DEFAULT 2"),
        ("step_id", "step_id TEXT NULL"),
        ("state", "state INTEGER NOT NULL DEFAULT 0"),
        ("resolved_by", "resolved_by TEXT NULL"),
        ("kind", "kind INTEGER NOT NULL DEFAULT 0"),
        ("side", "side INTEGER NOT NULL DEFAULT 0"),
        ("archived_at", "archived_at TEXT NULL"),
        ("region_json", "region_json TEXT NULL"),
    ];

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
            reply_text TEXT NULL,
            author TEXT NOT NULL DEFAULT 'user',
            severity INTEGER NOT NULL DEFAULT 2,
            step_id TEXT NULL,
            state INTEGER NOT NULL DEFAULT 0,
            resolved_by TEXT NULL,
            kind INTEGER NOT NULL DEFAULT 0,
            side INTEGER NOT NULL DEFAULT 0,
            archived_at TEXT NULL,
            region_json TEXT NULL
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
            reviewed_shas_json TEXT NULL,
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
        CREATE TABLE IF NOT EXISTS review_guides (
            workspace_path TEXT NOT NULL,
            session_id TEXT NOT NULL,
            step_id TEXT NOT NULL,
            summary TEXT NULL,
            reading_order_json TEXT NOT NULL,
            head_commit TEXT NULL,
            at TEXT NOT NULL,
            PRIMARY KEY (workspace_path, session_id, step_id)
        ) WITHOUT ROWID;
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

    /// <summary>
    /// Raised once after a write to the review comments or marks committed, carrying the scope that changed: a batch over
    /// one scope fires once, never once per row. <c>review_conclusions</c> and the step verdict ledger are not announced —
    /// their writers refresh themselves. A subscriber that throws cannot fail the write that already committed (see
    /// <see cref="RaiseChanged(string, string)"/>).
    /// </summary>
    public event EventHandler<ReviewChangedEventArgs>? Changed;

    /// <summary>
    /// Stores one draft comment and returns the row as it was written. A line comment needs a file and a line range
    /// (<see cref="NewReviewComment.NewLineStart"/> ≥ 1); a review-level comment is about the review instead and is stored
    /// with an empty file and lines 0, and must carry no anchor, because an anchor is a position and it has none. A comment
    /// on the base side needs the base commit it was written against. Without a step it gates nothing.
    /// </summary>
    public async Task<ReviewComment> AddAsync(NewReviewComment comment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(comment);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.WorkspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(comment.Body);
        var isReview = comment.Kind == ReviewCommentKind.Review;
        var isRegion = comment.Region is not null;
        var start = comment.NewLineStart;
        var end = comment.NewLineEnd ?? comment.NewLineStart;
        if (isRegion)
        {
            // A region names its file and nothing else: a part of a picture or a table has no line numbers, and a diff anchor is a
            // position among lines, so the two cannot both be true of one comment.
            ArgumentException.ThrowIfNullOrWhiteSpace(comment.FilePath);
            if (comment.Anchor is not null)
            {
                throw new ArgumentException(
                    "A region comment is positioned by its region, so it cannot also carry a line anchor.",
                    nameof(comment));
            }
        }
        else if (!isReview)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(comment.FilePath);
            ArgumentOutOfRangeException.ThrowIfLessThan(start, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        }
        else if (comment.Anchor is not null)
        {
            throw new ArgumentException(
                "A review-level comment is about the review, not a line range, so it cannot carry an anchor.",
                nameof(comment));
        }

        if (comment.Side == ReviewCommentSide.Base && string.IsNullOrWhiteSpace(comment.BaseCommit))
        {
            throw new ArgumentException(
                "A comment on the base side needs the base commit it was written against.",
                nameof(comment));
        }

        // A review-level comment has no file and no lines; storing the two as if it had them would put a row in the file
        // groups of the panel that no file owns.
        var filePath = isReview ? string.Empty : comment.FilePath;
        start = isReview || isRegion ? 0 : start;
        end = isReview || isRegion ? 0 : end;

        // A comment that is not bound to a step is about the branch, and no gate reads a branch-level blocking comment
        // (findings that hold a step's review back are step-bound). Storing one as blocking would put a row in front of a
        // person that holds nothing back, so the write itself drops it to note.
        var severity = string.IsNullOrWhiteSpace(comment.StepId) ? ReviewSeverity.Note : comment.Severity;

        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO review_comments
                (workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved,
                 created_at, updated_at, sent_at, base_commit, anchor_json, author, severity, step_id, state, resolved_by,
                 kind, side, region_json)
            VALUES ($workspace, $session, $file, $start, $end, $body, $status, 0, $now, $now, NULL, $base, $anchor,
                    $author, $severity, $step, $state, NULL, $kind, $side, $region)
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$workspace", comment.WorkspacePath);
        command.Parameters.AddWithValue("$session", comment.SessionId);
        command.Parameters.AddWithValue("$file", filePath);
        command.Parameters.AddWithValue("$start", start);
        command.Parameters.AddWithValue("$end", end);
        command.Parameters.AddWithValue("$body", comment.Body);
        command.Parameters.AddWithValue("$status", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        command.Parameters.AddWithValue("$base", (object?)comment.BaseCommit ?? DBNull.Value);
        command.Parameters.AddWithValue("$anchor", comment.Anchor is null ? DBNull.Value : JsonSerializer.Serialize(comment.Anchor, WorkspaceJsonContext.Default.DiffAnchor));
        command.Parameters.AddWithValue("$author", AuthorText(comment.Author));
        command.Parameters.AddWithValue("$severity", (int)severity);
        command.Parameters.AddWithValue("$step", (object?)comment.StepId ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", (int)ReviewCommentState.None);
        command.Parameters.AddWithValue("$kind", (int)comment.Kind);
        command.Parameters.AddWithValue("$side", (int)comment.Side);
        command.Parameters.AddWithValue(
            "$region",
            comment.Region is null
                ? DBNull.Value
                : JsonSerializer.Serialize(comment.Region, WorkspaceJsonContext.Default.ReviewRegionAnchor));

        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        var added = (await GetAsync(id, ct).ConfigureAwait(false))!;
        RaiseChanged(added.WorkspacePath, added.SessionId);
        return added;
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

    /// <summary>
    /// Queries comments by workspace, session, file, status and resolution state; newest first. An archived comment is left
    /// out unless <see cref="ReviewQuery.IncludeArchived"/> asks for it.
    /// </summary>
    public async Task<IReadOnlyList<ReviewComment>> QueryAsync(ReviewQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var where = new List<string>();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (!query.IncludeArchived)
        {
            where.Add("archived_at IS NULL");
        }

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
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE review_comments SET new_line_start = $start, new_line_end = $end, anchor_json = $anchor, updated_at = $now WHERE id = $id AND status = $draft";
        command.Parameters.AddWithValue("$start", newLineStart);
        command.Parameters.AddWithValue("$end", newLineEnd);
        command.Parameters.AddWithValue("$anchor", anchor is null ? DBNull.Value : JsonSerializer.Serialize(anchor, WorkspaceJsonContext.Default.DiffAnchor));
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    public async Task<bool> UpdateBodyAsync(long id, string body, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_comments SET body = $body, updated_at = $now WHERE id = $id";
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    public async Task<bool> SetResolvedAsync(long id, bool resolved, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_comments SET is_resolved = $resolved, updated_at = $now WHERE id = $id";
        command.Parameters.AddWithValue("$resolved", resolved ? 1 : 0);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM review_comments WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// Files away the comments the user is done with: only a resolved or a dismissed comment is archived — an open one or a
    /// draft is skipped, because it still asks something of somebody — and only a row that is not archived yet is stamped, so
    /// a second click is a no-op instead of a new time. Archiving writes <c>archived_at</c> and nothing else: the row stays in
    /// the database and <see cref="QueryAsync"/> merely hides it until <see cref="ReviewQuery.IncludeArchived"/> asks for the
    /// history of a round. Returns how many rows this call archived, and raises one <see cref="Changed"/> per scope.
    /// </summary>
    public async Task<int> ArchiveAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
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

        // The status column only knows draft and sent; "resolved" and "dismissed" are is_resolved and state, so the two
        // halves of "done with it" are spelled out here instead of guessed from one word.
        command.CommandText =
            $"UPDATE review_comments SET archived_at = $now WHERE archived_at IS NULL AND (is_resolved = 1 OR state = $dismissed) AND id IN ({string.Join(", ", names)}) RETURNING workspace_path, session_id";
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$dismissed", (int)ReviewCommentState.Dismissed);
        var scopes = new List<CommentScope>(ids.Count);
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                scopes.Add(new CommentScope(reader.GetString(0), reader.GetString(1)));
            }
        }

        RaiseChanged(scopes);
        return scopes.Count;
    }

    /// <summary>
    /// Deletes the drafts of the batch and leaves everything else: a comment the agent was given is a record of what was
    /// asked and answered, so only a <see cref="ReviewCommentStatus.Draft"/> row can go, and an id that is not a draft is
    /// skipped rather than refused. Returns how many rows were removed, and raises one <see cref="Changed"/> per scope.
    /// </summary>
    public async Task<int> DeleteDraftsAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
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
            $"DELETE FROM review_comments WHERE status = $draft AND id IN ({string.Join(", ", names)}) RETURNING workspace_path, session_id";
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        var scopes = new List<CommentScope>(ids.Count);
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                scopes.Add(new CommentScope(reader.GetString(0), reader.GetString(1)));
            }
        }

        RaiseChanged(scopes);
        return scopes.Count;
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

        var ordered = updated.OrderBy(comment => order.TryGetValue(comment.Id, out var position) ? position : int.MaxValue).ToArray();
        RaiseChanged(ordered.Select(static comment => new CommentScope(comment.WorkspacePath, comment.SessionId)));
        return ordered;
    }

    public async Task<bool> UpdateDraftBodyAsync(long id, string body, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE review_comments SET body = $body, updated_at = $now WHERE id = $id AND status = $draft";
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$draft", StatusText(ReviewCommentStatus.Draft));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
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
        var restored = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (restored > 0)
        {
            // The rows still exist after the update, only their status changed, so their scope is read now: one query for
            // the whole batch and, since a batch normally spans one workspace and session, one event.
            RaiseChanged(await ReadScopesAsync(connection, ids, ct).ConfigureAwait(false));
        }

        return restored;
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
                 created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text,
                 author, severity, step_id, state, resolved_by, kind, side, archived_at, region_json)
            SELECT workspace_path, $to, file_path, new_line_start, new_line_end, body, status, is_resolved,
                   created_at, updated_at, sent_at, base_commit, anchor_json, reply_verdict, reply_text,
                   author, severity, step_id, state, resolved_by, kind, side, archived_at, region_json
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
        command.CommandText = """
            INSERT OR REPLACE INTO review_guides (workspace_path, session_id, step_id, summary, reading_order_json, head_commit, at)
            SELECT workspace_path, $to, step_id, summary, reading_order_json, head_commit, at
            FROM review_guides WHERE workspace_path = $workspace AND session_id = $from;
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await CopyConclusionsAsync(connection, transaction, fromSessionId, toSessionId, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        RaiseChanged(workspacePath, toSessionId);
        return copied;
    }

    /// <summary>
    /// Reassigns a batch of comments to <paramref name="targetSessionId"/> in one transaction. Used when a comment's original
    /// owning session is a model sub-agent or has been archived/removed and the send falls back to the active parent/root
    /// session, so the receiving agent can list and resolve those comments within its own session scope.
    /// </summary>
    public async Task<int> ReassignSessionAsync(IReadOnlyList<long> ids, string targetSessionId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSessionId);
        if (ids.Count == 0)
        {
            return 0;
        }

        var unique = ids.Distinct().ToArray();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        var scopes = new HashSet<CommentScope>();
        var updated = 0;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT workspace_path, session_id FROM review_comments WHERE id = $id";
            var idParam = select.Parameters.Add("$id", SqliteType.Integer);
            foreach (var id in unique)
            {
                idParam.Value = id;
                await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var workspace = reader.GetString(0);
                    var previousSession = reader.GetString(1);
                    if (!string.Equals(previousSession, targetSessionId, StringComparison.Ordinal))
                    {
                        scopes.Add(new CommentScope(workspace, previousSession));
                        scopes.Add(new CommentScope(workspace, targetSessionId));
                    }
                }
            }
        }

        if (scopes.Count > 0)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE review_comments SET session_id = $target WHERE id = $id AND session_id <> $target";
            update.Parameters.AddWithValue("$target", targetSessionId);
            var idParam = update.Parameters.Add("$id", SqliteType.Integer);
            foreach (var id in unique)
            {
                idParam.Value = id;
                updated += await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (updated > 0)
        {
            RaiseChanged(scopes);
        }

        return updated;
    }

    /// <summary>Deletes every comment, mark, guide, verdict and conclusion of a session across all workspaces; returns the number of comments removed.</summary>
    public async Task<int> DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$session", sessionId);
        var workspaces = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        command.CommandText = """
            SELECT DISTINCT workspace_path FROM review_comments WHERE session_id = $session
            UNION
            SELECT DISTINCT workspace_path FROM review_guides WHERE session_id = $session
            """;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                workspaces.Add(reader.GetString(0));
            }
        }

        command.CommandText = "DELETE FROM review_comments WHERE session_id = $session";
        var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM review_marks WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM review_guides WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM review_conclusions WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = "DELETE FROM step_review_verdicts WHERE session_id = $session";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        RaiseChanged(workspaces.Select(workspace => new CommentScope(workspace, sessionId)));
        return removed;
    }

    /// <summary>
    /// Stores the agent's answer to a sent comment: the verdict (<c>apply</c>, <c>push_back</c> or <c>clarify</c>) and its
    /// text, replacing an earlier answer, and moves the comment to the state that answer implies in the same write.
    /// <c>apply</c> (the caller passes <paramref name="resolve"/>) resolves it: the state returns to
    /// <see cref="ReviewCommentState.None"/> and <see cref="ReviewComment.ResolvedBy"/> becomes
    /// <see cref="AgentResolver"/>. <c>push_back</c> disputes it (<see cref="ReviewCommentState.Disputed"/>) and
    /// <c>clarify</c> awaits the user's answer (<see cref="ReviewCommentState.Awaiting"/>); both stay open. One statement, so
    /// a panel never reads half an answer. Returns false when the comment does not exist.
    /// </summary>
    public async Task<bool> SetReplyAsync(long id, string verdict, string? text, bool resolve, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verdict);
        var answer = verdict.Trim();
        // Only a resolve and the two waiting states a reply can produce are written; any other verdict leaves the state as
        // it is (the COALESCE below), so an unknown word cannot silently reopen or dismiss a comment.
        ReviewCommentState? state = resolve
            ? ReviewCommentState.None
            : answer switch
            {
                "push_back" => ReviewCommentState.Disputed,
                "clarify" => ReviewCommentState.Awaiting,
                _ => null,
            };
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE review_comments
            SET reply_verdict = $verdict, reply_text = $text, is_resolved = $resolved,
                state = COALESCE($state, state), resolved_by = COALESCE($resolver, resolved_by), updated_at = $now
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$verdict", answer);
        command.Parameters.AddWithValue("$text", string.IsNullOrWhiteSpace(text) ? DBNull.Value : text.Trim());
        command.Parameters.AddWithValue("$resolved", resolve ? 1 : 0);
        command.Parameters.AddWithValue("$state", state is { } next ? (object)(int)next : DBNull.Value);
        command.Parameters.AddWithValue("$resolver", resolve ? AgentResolver : DBNull.Value);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// Marks a comment resolved by <paramref name="resolvedBy"/> (the user's own word, or <see cref="AgentResolver"/>) and
    /// clears any dispute or question with the same write: a resolved comment is never disputed or awaiting. Returns false
    /// when the comment does not exist.
    /// </summary>
    public async Task<bool> ResolveAsync(long id, string resolvedBy, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedBy);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE review_comments
            SET is_resolved = 1, resolved_by = $by, state = $state, updated_at = $now
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$by", resolvedBy.Trim());
        command.Parameters.AddWithValue("$state", (int)ReviewCommentState.None);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// The user rejects a comment: it becomes <see cref="ReviewCommentState.Dismissed"/> and stays unresolved (dismissed is
    /// not resolved, it is "no action wanted"), which is what keeps it out of the open queue. Returns false when the comment
    /// does not exist.
    /// </summary>
    public async Task<bool> DismissAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE review_comments
            SET state = $state, is_resolved = 0, updated_at = $now
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$state", (int)ReviewCommentState.Dismissed);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// The user's decision on a disputed comment: accepting the push back dismisses the comment (the agent was right; no
    /// action wanted), rejecting it puts the comment back in the open queue for a new answer. Only a
    /// <see cref="ReviewCommentState.Disputed"/> comment is decided; the return value says whether this call changed a row,
    /// so a second click or a stale panel is a no-op rather than a silent rewrite.
    /// </summary>
    public async Task<bool> AdjudicateAsync(long id, bool accept, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE review_comments
            SET state = $state, updated_at = $now
            WHERE id = $id AND state = $disputed
            """;
        command.Parameters.AddWithValue("$state", accept ? (int)ReviewCommentState.Dismissed : (int)ReviewCommentState.None);
        command.Parameters.AddWithValue("$disputed", (int)ReviewCommentState.Disputed);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// The user answered a question the agent asked: the comment returns to <see cref="ReviewCommentState.None"/> and stays
    /// open. Only a <see cref="ReviewCommentState.Awaiting"/> comment is answered; the return value says whether this call
    /// changed a row.
    /// </summary>
    public async Task<bool> AnswerAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE review_comments
            SET state = $state, updated_at = $now
            WHERE id = $id AND state = $awaiting
            """;
        command.Parameters.AddWithValue("$state", (int)ReviewCommentState.None);
        command.Parameters.AddWithValue("$awaiting", (int)ReviewCommentState.Awaiting);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// Re-binds one comment to a step. A draft written while step A was in progress keeps A as its step even after A is done,
    /// so raising it to blocking later would hold back a step nobody is working on; the panel re-stamps it with the step that is
    /// in progress now, and a comment with no step blocks nothing.
    /// </summary>
    /// <remarks>
    /// Clearing the step also drops the severity to <see cref="ReviewSeverity.Note"/>: the row and its severity are then about
    /// the branch, and nothing consumes a branch-level blocking comment. Both move in one statement, so no reader ever sees a
    /// step-less row that still claims to block.
    /// </remarks>
    public async Task<bool> SetStepAsync(long id, string? stepId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE review_comments
            SET step_id = $step,
                severity = CASE WHEN $step IS NULL THEN $note ELSE severity END,
                updated_at = $now
            WHERE id = $id
            RETURNING workspace_path, session_id
            """;
        command.Parameters.AddWithValue("$step", string.IsNullOrWhiteSpace(stepId) ? DBNull.Value : stepId);
        command.Parameters.AddWithValue("$note", (int)ReviewSeverity.Note);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        var scopes = new List<CommentScope>(1);
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                scopes.Add(new CommentScope(reader.GetString(0), reader.GetString(1)));
            }
        }

        RaiseChanged(scopes);
        return scopes.Count > 0;
    }

    /// <summary>
    /// Sets the severity of one comment: the user's decision that a finding matters less (or more) than reported. A comment
    /// whose severity drops below <see cref="ReviewSeverity.Major"/> stops blocking its step in the same write. Returns false
    /// when the comment does not exist.
    /// </summary>
    /// <remarks>
    /// A branch-level comment (one with no step) is stored as <see cref="ReviewSeverity.Note" /> whatever is asked for: nothing
    /// consumes it as blocking, so writing a heavier value would only make the panel claim it holds something back.
    /// </remarks>
    public async Task<bool> SetSeverityAsync(long id, ReviewSeverity severity, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        var scopes = await ReadScopesAsync(connection, [id], ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The clamp lives in the statement, not above it: the row's own step decides, and reading it first would leave a window
        // in which SetStepAsync cleared the step between the read and the write.
        command.CommandText = """
            UPDATE review_comments
            SET severity = CASE WHEN step_id IS NULL OR step_id = '' THEN $note ELSE $severity END, updated_at = $now
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$note", (int)ReviewSeverity.Note);
        command.Parameters.AddWithValue("$severity", (int)severity);
        command.Parameters.AddWithValue("$now", FormatTimestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        RaiseChanged(scopes);
        return true;
    }

    /// <summary>
    /// Stores a reviewer's findings as review comments of their own — the same rows as the user's comments, authored by the
    /// reviewer and already sent (a reviewer writes no drafts) — in one transaction, and returns the inserted rows in the
    /// order given. A finding that names its own step keeps it, otherwise the batch's step is stored. A finding with no step
    /// (a branch review) is branch-level and, like every branch-level comment, stored as a <see cref="ReviewSeverity.Note"/>.
    /// An empty batch writes nothing and announces nothing.
    /// </summary>
    public async Task<IReadOnlyList<ReviewComment>> AddFindingsAsync(
        string workspacePath,
        string sessionId,
        string? stepId,
        IReadOnlyList<NewReviewFinding> findings,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0)
        {
            return [];
        }

        foreach (var finding in findings)
        {
            ArgumentNullException.ThrowIfNull(finding);
            ArgumentException.ThrowIfNullOrWhiteSpace(finding.Body);
            if (finding.Kind == ReviewCommentKind.Review)
            {
                if (finding.Anchor is not null)
                {
                    throw new ArgumentException("A review-level finding carries no anchor.", nameof(findings));
                }

                continue;
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(finding.FilePath);
            ArgumentOutOfRangeException.ThrowIfLessThan(finding.NewLineStart, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(finding.NewLineEnd ?? finding.NewLineStart, finding.NewLineStart);
        }

        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO review_comments
                (workspace_path, session_id, file_path, new_line_start, new_line_end, body, status, is_resolved,
                 created_at, updated_at, sent_at, base_commit, anchor_json, author, severity, step_id, state, resolved_by, kind)
            VALUES ($workspace, $session, $file, $start, $end, $body, $sent, 0, $now, $now, $now, $base, $anchor,
                    $reviewer, $severity, $step, $state, NULL, $kind)
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$sent", StatusText(ReviewCommentStatus.Sent));
        command.Parameters.AddWithValue("$now", FormatTimestamp(now));
        command.Parameters.AddWithValue("$reviewer", AuthorText(ReviewAuthor.Reviewer));
        command.Parameters.AddWithValue("$state", (int)ReviewCommentState.None);
        var file = command.Parameters.Add("$file", SqliteType.Text);
        var start = command.Parameters.Add("$start", SqliteType.Integer);
        var end = command.Parameters.Add("$end", SqliteType.Integer);
        var body = command.Parameters.Add("$body", SqliteType.Text);
        var baseCommit = command.Parameters.Add("$base", SqliteType.Text);
        var anchor = command.Parameters.Add("$anchor", SqliteType.Text);
        var severity = command.Parameters.Add("$severity", SqliteType.Integer);
        var step = command.Parameters.Add("$step", SqliteType.Text);
        var kind = command.Parameters.Add("$kind", SqliteType.Integer);

        var ids = new List<long>(findings.Count);
        foreach (var finding in findings)
        {
            var reviewLevel = finding.Kind == ReviewCommentKind.Review;
            file.Value = reviewLevel ? string.Empty : finding.FilePath;
            start.Value = reviewLevel ? 0 : finding.NewLineStart;
            end.Value = reviewLevel ? 0 : finding.NewLineEnd ?? finding.NewLineStart;
            body.Value = finding.Body;
            baseCommit.Value = reviewLevel || finding.BaseCommit is null ? DBNull.Value : finding.BaseCommit;
            anchor.Value = reviewLevel || finding.Anchor is null
                ? DBNull.Value
                : JsonSerializer.Serialize(finding.Anchor, WorkspaceJsonContext.Default.DiffAnchor);
            var findingStep = string.IsNullOrWhiteSpace(finding.StepId) ? stepId : finding.StepId;
            severity.Value = (int)(string.IsNullOrWhiteSpace(findingStep) ? ReviewSeverity.Note : finding.Severity);
            step.Value = string.IsNullOrWhiteSpace(findingStep) ? DBNull.Value : findingStep;
            kind.Value = (int)finding.Kind;
            ids.Add(Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture));
        }

        command.Parameters.Clear();
        var names = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "$id" + i.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            command.Parameters.AddWithValue(name, ids[i]);
        }

        command.CommandText = $"SELECT {Columns} FROM review_comments WHERE id IN ({string.Join(", ", names)})";
        var inserted = new Dictionary<long, ReviewComment>(ids.Count);
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var comment = ReadComment(reader);
                inserted[comment.Id] = comment;
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        RaiseChanged(workspacePath, sessionId);
        return ids.Select(id => inserted[id]).ToArray();
    }

    /// <summary>
    /// The findings that hold a step's review approval back: its open <see cref="ReviewSeverity.Major"/> and
    /// <see cref="ReviewSeverity.Blocking"/> comments, worst first and then by file and line. Only this session's rows of
    /// this step are read, so another session's findings never affect this one; the judgement itself is
    /// <see cref="ReviewComment.IsBlocking"/>, the same one the tools read. A review-level comment counts like any other — the
    /// review flow asks whether the approval may settle, not whether a line is good — so it appears here with an empty
    /// <see cref="BlockingReviewFinding.FilePath"/> and lines 0.
    /// </summary>
    public async Task<IReadOnlyList<BlockingReviewFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM review_comments WHERE session_id = $session AND step_id = $step AND status = 'sent' AND archived_at IS NULL";
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$step", stepId);
        var blocking = new List<ReviewComment>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var comment = ReadComment(reader);
            if (comment.IsBlocking)
            {
                blocking.Add(comment);
            }
        }

        return blocking
            .OrderByDescending(static comment => comment.Severity)
            .ThenBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .ThenBy(static comment => comment.NewLineStart)
            .ThenBy(static comment => comment.Id)
            .Select(static comment => new BlockingReviewFinding(
                comment.Id, comment.FilePath, comment.NewLineStart, comment.NewLineEnd, comment.Severity))
            .ToArray();
    }

    /// <summary>
    /// How many blocking comments each file of this workspace and session still has, which is what the "done with this file"
    /// refusal names. Every step counts, not one: the question is which files still hold something open. The judgement is
    /// <see cref="ReviewComment.IsBlocking"/> again — open, sent, major or blocking — so a draft and a dismissed comment count
    /// for nothing here either, and an archived one cannot appear (only a resolved or dismissed row is ever archived). A
    /// review-level comment has no file, so it is counted in a group of its own whose path is empty. Files come in ordinal
    /// order, which puts that group first.
    /// </summary>
    public async Task<IReadOnlyList<FileBlockingCount>> OpenBlockingByFileAsync(string workspacePath, string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {Columns} FROM review_comments WHERE workspace_path = $workspace AND session_id = $session AND status = 'sent' AND archived_at IS NULL";
        command.Parameters.AddWithValue("$workspace", workspacePath);
        command.Parameters.AddWithValue("$session", sessionId);
        var blocking = new List<ReviewComment>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var comment = ReadComment(reader);
            if (comment.IsBlocking)
            {
                blocking.Add(comment);
            }
        }

        return blocking
            .GroupBy(static comment => comment.FilePath, StringComparer.Ordinal)
            .Select(static group => new FileBlockingCount(group.Key, group.Count()))
            .OrderBy(static file => file.FilePath, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// How many blocking comments each step of this session still has, which is what a plan row names beside its verdict:
    /// one read answers every step of the plan, not one read per row. The judgement is <see cref="ReviewComment.IsBlocking"/>
    /// again — open, sent, major or blocking — over the same rows <see cref="OpenBlockingByFileAsync"/> counts, grouped by
    /// step instead of by file, so a draft and a dismissed comment count for nothing here either.
    /// <para><paramref name="workspacePath"/> narrows the read to the workspace the comments were written in; a blank one
    /// reads the whole session, which is what a caller that knows only the session can ask for (a session's comments all
    /// belong to its own directory, so the session already names them). A comment with no step belongs to no step's count.</para>
    /// Steps come in ordinal order.
    /// </summary>
    public async Task<IReadOnlyList<StepBlockingCount>> OpenBlockingByStepAsync(string workspacePath, string sessionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = string.IsNullOrWhiteSpace(workspacePath)
            ? $"SELECT {Columns} FROM review_comments WHERE session_id = $session AND status = 'sent' AND archived_at IS NULL"
            : $"SELECT {Columns} FROM review_comments WHERE workspace_path = $workspace AND session_id = $session AND status = 'sent' AND archived_at IS NULL";
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            command.Parameters.AddWithValue("$workspace", workspacePath);
        }

        command.Parameters.AddWithValue("$session", sessionId);
        var blocking = new List<ReviewComment>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var comment = ReadComment(reader);
            if (comment.IsBlocking && comment.StepId is { Length: > 0 })
            {
                blocking.Add(comment);
            }
        }

        return blocking
            .GroupBy(static comment => comment.StepId!, StringComparer.Ordinal)
            .Select(static group => new StepBlockingCount(group.Key, group.Count()))
            .OrderBy(static step => step.StepId, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(false);
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA cache_size=-512;";
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-512;";
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                command.CommandText = SchemaSql;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await AddMissingCommentColumnsAsync(connection, ct).ConfigureAwait(false);
                await AddMissingStepVerdictColumnsAsync(connection, ct).ConfigureAwait(false);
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
        reader.IsDBNull(15) ? null : reader.GetString(15),
        ParseAuthor(reader.GetString(16)),
        (ReviewSeverity)reader.GetInt32(17),
        reader.IsDBNull(18) ? null : reader.GetString(18),
        (ReviewCommentState)reader.GetInt32(19),
        reader.IsDBNull(20) ? null : reader.GetString(20),
        (ReviewCommentKind)reader.GetInt32(21),
        (ReviewCommentSide)reader.GetInt32(22),
        reader.IsDBNull(23) ? null : ParseTimestamp(reader.GetString(23)),
        reader.IsDBNull(24) ? null : JsonSerializer.Deserialize(reader.GetString(24), WorkspaceJsonContext.Default.ReviewRegionAnchor));

    private static string AuthorText(ReviewAuthor author) => author == ReviewAuthor.Reviewer ? "reviewer" : "user";

    private static ReviewAuthor ParseAuthor(string text) =>
        string.Equals(text, "reviewer", StringComparison.Ordinal) ? ReviewAuthor.Reviewer : ReviewAuthor.User;

    private static string StatusText(ReviewCommentStatus status) => status == ReviewCommentStatus.Draft ? "draft" : "sent";

    private static ReviewCommentStatus ParseStatus(string text) =>
        string.Equals(text, "sent", StringComparison.Ordinal) ? ReviewCommentStatus.Sent : ReviewCommentStatus.Draft;

    private static string FormatTimestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>The (workspace, session) a comment belongs to: the scope a change event names.</summary>
    private sealed record CommentScope(string WorkspacePath, string SessionId);

    /// <summary>
    /// Announces a committed write, once per changed scope: a batch over one session fires once, never once per row. The
    /// event is raised on the thread that committed; a subscriber that throws is swallowed, because a panel that fails to
    /// redraw must not turn a write that already committed into a failed call.
    /// </summary>
    private void RaiseChanged(string workspacePath, string sessionId)
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        var args = new ReviewChangedEventArgs(workspacePath, sessionId);
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<ReviewChangedEventArgs>)handler)(this, args);
            }
            catch
            {
                // A subscriber's failure belongs to the subscriber: the row is committed either way.
            }
        }
    }

    private void RaiseChanged(IEnumerable<CommentScope> scopes)
    {
        foreach (var scope in scopes.Distinct())
        {
            RaiseChanged(scope.WorkspacePath, scope.SessionId);
        }
    }

    /// <summary>
    /// Reads the scope of comments before a write that names only ids, so the committed change can be announced. An id that is
    /// gone cannot be written by the statement that follows, so nothing is announced for it.
    /// </summary>
    private static async Task<IReadOnlyList<CommentScope>> ReadScopesAsync(SqliteConnection connection, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        var names = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var name = "$scope" + i.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            command.Parameters.AddWithValue(name, ids[i]);
        }

        command.CommandText = $"SELECT DISTINCT workspace_path, session_id FROM review_comments WHERE id IN ({string.Join(", ", names)})";
        var scopes = new List<CommentScope>(ids.Count);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            scopes.Add(new CommentScope(reader.GetString(0), reader.GetString(1)));
        }

        return scopes;
    }

    /// <summary>
    /// Brings a database written by an earlier build up to the current shape of <c>review_comments</c>: every column
    /// <see cref="AddedCommentColumns"/> lists that <c>PRAGMA table_info</c> does not show is appended with the default its old
    /// rows read back as. <c>ALTER TABLE ... ADD COLUMN</c> has no <c>IF NOT EXISTS</c>, so the columns are read first; a
    /// duplicate-column failure means another store of this process migrated the same file in between, which is the same
    /// outcome.
    /// </summary>
    private static async Task AddMissingCommentColumnsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(review_comments)";
            await using var reader = await info.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existing.Add(reader.GetString(1));
            }
        }

        foreach (var (name, definition) in AddedCommentColumns)
        {
            if (existing.Contains(name))
            {
                continue;
            }

            await using var alter = connection.CreateCommand();
            alter.CommandText = $"ALTER TABLE review_comments ADD COLUMN {definition}";
            try
            {
                await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (exception.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
            {
                // Another store won the race for the same column: the shape is the one this call wanted.
            }
        }
        // Built here, not in SchemaSql: a database made before the step_id wave has no such column yet, and an index over a
        // missing column fails the whole script before the ALTERs above could add it.
        await using var index = connection.CreateCommand();
        index.CommandText = "CREATE INDEX IF NOT EXISTS ix_review_comments_step ON review_comments (session_id, step_id);";
        await index.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        // A branch-level comment is always a note (nothing reads it as blocking any more), so a row written before that rule kept
        // a heavy severity would claim to hold something back while gating nothing. The clamp runs after the ALTERs, because
        // step_id and severity are both added columns on an old database, and it is idempotent: a row it already lowered matches
        // nothing on the next open.
        await using var clamp = connection.CreateCommand();
        clamp.CommandText =
            "UPDATE review_comments SET severity = 0 WHERE (step_id IS NULL OR step_id = '') AND severity <> 0;";
        await clamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// How many blocking comments one step still has, as a plan row names it beside the step's verdict. The sibling of
/// <see cref="FileBlockingCount"/>: one file, one step, same judgement, same rows counted.
/// </summary>
public sealed record StepBlockingCount(string StepId, int Count);
