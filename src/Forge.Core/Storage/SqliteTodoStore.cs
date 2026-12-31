using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>
/// Per-session checklist in <c>forge.db</c>. <see cref="TodoItem.Order"/> is dense and zero-based inside the item's own
/// layer - the session's loose queue (a null <see cref="TodoItem.GroupId"/>) or one group - and every insert and removal
/// rewrites the orders of that layer only, in the same transaction: callers never have to compact gaps, two items of
/// one layer never share an order, and editing one layer never renumbers another. <see cref="TodoGroup.Order"/> is dense
/// and zero-based across the session's groups. Writing <see cref="TodoStatus.InProgress"/> also returns the session's
/// other in-progress item to <see cref="TodoStatus.Pending"/> in the same transaction, so one step runs at a time
/// whichever entry wrote it. <see cref="Changed"/> is raised after the commit, outside the writer lock, so a subscriber
/// cannot deadlock the store or observe a row that is not durable yet.
/// </summary>
public sealed partial class SqliteTodoStore : ITodoStore, ITodoGroupStore, IPlanStore, IAsyncDisposable, IDisposable
{
    private const string InsertColumns =
        "id, session_id, title, status, note, order_index, updated_at, group_id, origin";

    private const string Columns = InsertColumns + ", commit_subject, summary, verification, commit_id, commit_error, artifacts_json";

    private const string GroupColumns = "id, session_id, title, order_index, updated_at";

    private readonly SqliteWriter _writer;
    private readonly string _databasePath;
    private int _disposed;

    public SqliteTodoStore(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var directory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(directory);
        _databasePath = StorageDb.DatabasePath(directory);
        _writer = new SqliteWriter(StorageDb.ConnectionString(_databasePath), _databasePath);
    }

    public SqliteTodoStore(SqliteConnectionStringBuilder connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ArgumentException.ThrowIfNullOrEmpty(connectionString.DataSource, nameof(connectionString));
        _databasePath = Path.GetFullPath(connectionString.DataSource);
        _writer = new SqliteWriter(StorageDb.ConnectionString(connectionString), _databasePath);
    }

    public event Action<string>? Changed;

    public string ConnectionString => _writer.ConnectionString;

    /// <summary>Full path of the database file this store reads and writes.</summary>
    public string DatabasePath => _databasePath;

    /// <summary>Every item of the session - loose queue and group steps alike - ordered by <c>order_index</c>, then id.</summary>
    public Task<IReadOnlyList<TodoItem>> ListAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return _writer.ReadAsync(
            async connection =>
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT {Columns} FROM todos WHERE session_id = $session ORDER BY order_index, id";
                command.Parameters.AddWithValue("$session", sessionId);
                var items = new List<TodoItem>();
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    items.Add(ReadItem(reader));
                }

                return (IReadOnlyList<TodoItem>)items;
            },
            ct);
    }

    /// <summary>
    /// The plain add of the pre-group contract: appends to the session's loose queue, or right after
    /// <paramref name="afterId"/> (a loose item) when given, and records the agent as the origin.
    /// </summary>
    public Task<TodoItem> AddAsync(string sessionId, string title, string? note, string? afterId, CancellationToken ct) =>
        AddAsync(new TodoAddRequest(sessionId, title, note, afterId), ct);

    /// <summary>
    /// Appends to the request's layer - the loose queue, or the group it names - or inserts right after
    /// <paramref name="request"/>.<see cref="TodoAddRequest.AfterId"/> when given. An anchor item may live in any layer
    /// of the session (its layer is inherited and <see cref="TodoAddRequest.GroupId"/> ignored); a missing or cross-session
    /// anchor or an unknown group writes nothing and throws <see cref="ArgumentException"/>. The title is flattened.
    /// </summary>
    public async Task<TodoItem> AddAsync(TodoAddRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        StoragePaths.SafeSegment(request.SessionId, nameof(request));
        var title = FlattenTitle(DecodeIfAgent(request.Title, request.Origin));
        if (title.Length == 0)
        {
            throw new ArgumentException("A todo requires a non-empty title.", nameof(request));
        }

        var note = string.IsNullOrEmpty(request.Note) ? null : DecodeIfAgent(request.Note, request.Origin);
        var item = await _writer.WriteAsync(
            async (connection, transaction) =>
            {
                string? layerGroupId;
                int order;
                if (request.AfterId is not null)
                {
                    var after = await FindAsync(connection, transaction, request.AfterId, ct).ConfigureAwait(false);
                    if (after is null || !string.Equals(after.SessionId, request.SessionId, StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            $"'{request.AfterId}' is not a todo of session '{request.SessionId}'.",
                            nameof(request));
                    }

                    layerGroupId = after.GroupId;
                    order = after.Order + 1;
                    await ShiftAsync(connection, transaction, request.SessionId, layerGroupId, order, 1, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    layerGroupId = request.GroupId;
                    await EnsureGroupAsync(connection, transaction, request.SessionId, layerGroupId, nameof(request), ct)
                        .ConfigureAwait(false);
                    order = await CountLayerAsync(connection, transaction, request.SessionId, layerGroupId, ct)
                        .ConfigureAwait(false);
                }

                var created = new TodoItem(
                    Guid.NewGuid().ToString("n"),
                    request.SessionId,
                    title,
                    TodoStatus.Pending,
                    note,
                    order,
                    DateTimeOffset.UtcNow,
                    GroupId: layerGroupId,
                    Origin: request.Origin);
                await ExecuteAsync(
                    connection,
                    transaction,
                    $"INSERT INTO todos ({InsertColumns}) VALUES ($id, $session, $title, $status, $note, $order, $at, $group, $origin)",
                    ct,
                    ("$id", created.Id),
                    ("$session", created.SessionId),
                    ("$title", created.Title),
                    ("$status", StatusName(created.Status)),
                    ("$note", created.Note ?? (object)DBNull.Value),
                    ("$order", created.Order),
                    ("$at", StorageDb.FormatTimestamp(created.UpdatedAt)),
                    ("$group", created.GroupId ?? (object)DBNull.Value),
                    ("$origin", OriginName(created.Origin))).ConfigureAwait(false);
                return created;
            },
            ct);

        RaiseChanged(item.SessionId);
        return item;
    }

    public Task<TodoUpdateOutcome?> UpdateAsync(string id, string? title, TodoStatus? status, string? note, CancellationToken ct) =>
        UpdateAsync(id, title, status, note, null, ct);

    /// <summary>
    /// The plain update plus the agent-written step fields in the same write. A null property of <paramref name="step"/>
    /// leaves that column unchanged; an empty string clears it. The title is flattened; a note of <c>""</c> clears it.
    /// A status of <see cref="TodoStatus.InProgress"/> sends the session's other in-progress item back to
    /// <see cref="TodoStatus.Pending"/> in the same transaction and returns it in <see cref="TodoUpdateOutcome.Paused"/>.
    /// Moving a step from Done to any other status clears its step fields (summary, verification, commit subject) and its
    /// commit result (<see cref="TodoItem.CommitId"/> and <see cref="TodoItem.CommitError"/>), unless the same call
    /// supplies a fresh step-field value, which wins. A status that stays Done, or is not given, leaves them alone.
    /// </summary>
    public async Task<TodoUpdateOutcome?> UpdateAsync(
        string id,
        string? title,
        TodoStatus? status,
        string? note,
        TodoStepFields? step,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        StoragePaths.SafeSegment(id, nameof(id));
        if (title is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
        }

        var outcome = await _writer.WriteAsync<TodoUpdateOutcome?>(
            async (connection, transaction) =>
            {
                var existing = await FindAsync(connection, transaction, id, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    return null;
                }

                var leavingDone = existing.Status == TodoStatus.Done && status is { } next && next != TodoStatus.Done;
                var artifacts = MergeArtifacts(existing.Artifacts, step?.Artifacts);
                var item = existing with
                {
                    Title = title is null ? existing.Title : FlattenTitle(DecodeIfAgent(title, existing.Origin)),
                    Status = status ?? existing.Status,
                    Note = note is null
                        ? existing.Note
                        : note.Length == 0 ? null : DecodeIfAgent(note, existing.Origin),
                    CommitSubject = MergeStepField(step?.CommitSubject, leavingDone ? null : existing.CommitSubject, existing.Origin, markdown: false),
                    Summary = MergeStepField(step?.Summary, leavingDone ? null : existing.Summary, existing.Origin, markdown: true),
                    Verification = MergeStepField(step?.Verification, leavingDone ? null : existing.Verification, existing.Origin, markdown: true),
                    CommitId = leavingDone ? null : existing.CommitId,
                    CommitError = leavingDone ? null : existing.CommitError,
                    Artifacts = artifacts,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                await ExecuteAsync(
                    connection,
                    transaction,
                    "UPDATE todos SET title = $title, status = $status, note = $note, commit_subject = $subject, summary = $summary, verification = $verification, commit_id = $commit, commit_error = $error, artifacts_json = $artifacts, updated_at = $at WHERE id = $id",
                    ct,
                    ("$title", item.Title),
                    ("$status", StatusName(item.Status)),
                    ("$note", item.Note ?? (object)DBNull.Value),
                    ("$subject", item.CommitSubject ?? (object)DBNull.Value),
                    ("$summary", item.Summary ?? (object)DBNull.Value),
                    ("$verification", item.Verification ?? (object)DBNull.Value),
                    ("$commit", item.CommitId ?? (object)DBNull.Value),
                    ("$error", item.CommitError ?? (object)DBNull.Value),
                    ("$artifacts", SerializeArtifacts(item.Artifacts) ?? (object)DBNull.Value),
                    ("$at", StorageDb.FormatTimestamp(item.UpdatedAt)),
                    ("$id", item.Id)).ConfigureAwait(false);

                var paused = new List<TodoItem>();
                if (status == TodoStatus.InProgress)
                {
                    await using (var query = StorageDb.Command(
                        connection,
                        transaction,
                        $"SELECT {Columns} FROM todos WHERE session_id = $session AND status = $running AND id <> $id ORDER BY order_index, id"))
                    {
                        query.Parameters.AddWithValue("$session", item.SessionId);
                        query.Parameters.AddWithValue("$running", StorageSchema.TodoInProgress);
                        query.Parameters.AddWithValue("$id", item.Id);
                        await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            paused.Add(ReadItem(reader) with { Status = TodoStatus.Pending, UpdatedAt = item.UpdatedAt });
                        }
                    }

                    if (paused.Count > 0)
                    {
                        await ExecuteAsync(
                            connection,
                            transaction,
                            "UPDATE todos SET status = $pending, updated_at = $at WHERE session_id = $session AND status = $running AND id <> $id",
                            ct,
                            ("$pending", StorageSchema.TodoPending),
                            ("$running", StorageSchema.TodoInProgress),
                            ("$at", StorageDb.FormatTimestamp(item.UpdatedAt)),
                            ("$session", item.SessionId),
                            ("$id", item.Id)).ConfigureAwait(false);
                    }
                }

                return new TodoUpdateOutcome(item, paused);
            },
            ct);

        if (outcome is null)
        {
            return null;
        }

        RaiseChanged(outcome.Item.SessionId);
        return outcome;
    }

    /// <summary>
    /// Stores the outcome of a step commit: the commit id or the failure reason, never both (an empty string counts as
    /// absent). Touches no other column except <c>updated_at</c> and <c>artifacts_json</c>.
    /// </summary>
    public async Task<TodoItem?> SetCommitResultAsync(string id, string? commitId, string? commitError, CancellationToken ct)
    {
        StoragePaths.SafeSegment(id, nameof(id));
        var sha = NullIfEmpty(commitId);
        var error = NullIfEmpty(commitError);
        if (sha is not null && error is not null)
        {
            throw new ArgumentException("A step commit result is either a commit id or an error, not both.", nameof(commitError));
        }

        var updated = await _writer.WriteAsync<TodoItem?>(
            async (connection, transaction) =>
            {
                var existing = await FindAsync(connection, transaction, id, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    return null;
                }

                var artifacts = sha is not null
                    ? AppendArtifact(existing.Artifacts, new TodoArtifact(TodoArtifactKind.Commit, sha))
                    : existing.Artifacts;
                var item = existing with { CommitId = sha, CommitError = error, Artifacts = artifacts, UpdatedAt = DateTimeOffset.UtcNow };
                await ExecuteAsync(
                    connection,
                    transaction,
                    "UPDATE todos SET commit_id = $commit, commit_error = $error, artifacts_json = $artifacts, updated_at = $at WHERE id = $id",
                    ct,
                    ("$commit", item.CommitId ?? (object)DBNull.Value),
                    ("$error", item.CommitError ?? (object)DBNull.Value),
                    ("$artifacts", SerializeArtifacts(item.Artifacts) ?? (object)DBNull.Value),
                    ("$at", StorageDb.FormatTimestamp(item.UpdatedAt)),
                    ("$id", item.Id)).ConfigureAwait(false);
                return item;
            },
            ct);

        if (updated is null)
        {
            return null;
        }

        RaiseChanged(updated.SessionId);
        return updated;
    }

    /// <summary>
    /// Replaces the step's artifacts and commit outcome in one write (see <see cref="ITodoStore.SetStepArtifactsAsync"/>).
    /// </summary>
    public async Task<TodoItem?> SetStepArtifactsAsync(
        string id,
        IReadOnlyList<TodoArtifact>? artifacts,
        string? commitId,
        string? commitError,
        CancellationToken ct)
    {
        StoragePaths.SafeSegment(id, nameof(id));
        var sha = NullIfEmpty(commitId);
        var error = NullIfEmpty(commitError);
        if (sha is not null && error is not null)
        {
            throw new ArgumentException("A step commit result is either a commit id or an error, not both.", nameof(commitError));
        }

        IReadOnlyList<TodoArtifact>? normalized = null;
        if (artifacts is { Count: > 0 })
        {
            var list = new List<TodoArtifact>(artifacts.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var artifact in artifacts)
            {
                if (string.IsNullOrWhiteSpace(artifact.Value))
                {
                    continue;
                }

                var value = artifact.Value.Trim();
                var key = (artifact.Kind == TodoArtifactKind.Commit ? "c\u001f" : "o\u001f")
                    + artifact.Kind.ToString()
                    + "\u001f"
                    + (artifact.Kind == TodoArtifactKind.Commit ? value.ToUpperInvariant() : value);
                if (seen.Add(key))
                {
                    list.Add(new TodoArtifact(artifact.Kind, value));
                }
            }

            if (list.Count > 0)
            {
                normalized = list;
            }
        }

        var updated = await _writer.WriteAsync<TodoItem?>(
            async (connection, transaction) =>
            {
                var existing = await FindAsync(connection, transaction, id, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    return null;
                }

                var item = existing with
                {
                    CommitId = sha,
                    CommitError = error,
                    Artifacts = normalized,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                await ExecuteAsync(
                    connection,
                    transaction,
                    "UPDATE todos SET commit_id = $commit, commit_error = $error, artifacts_json = $artifacts, updated_at = $at WHERE id = $id",
                    ct,
                    ("$commit", item.CommitId ?? (object)DBNull.Value),
                    ("$error", item.CommitError ?? (object)DBNull.Value),
                    ("$artifacts", SerializeArtifacts(item.Artifacts) ?? (object)DBNull.Value),
                    ("$at", StorageDb.FormatTimestamp(item.UpdatedAt)),
                    ("$id", item.Id)).ConfigureAwait(false);
                return item;
            },
            ct);

        if (updated is null)
        {
            return null;
        }

        RaiseChanged(updated.SessionId);
        return updated;
    }

    /// <summary>Appends a deduplicated artifact to the given todo item. Returns null when the item does not exist.</summary>
    public async Task<TodoItem?> AppendArtifactAsync(string id, TodoArtifact artifact, CancellationToken ct)
    {
        StoragePaths.SafeSegment(id, nameof(id));
        ArgumentNullException.ThrowIfNull(artifact);
        if (string.IsNullOrWhiteSpace(artifact.Value))
        {
            throw new ArgumentException("Artifact value cannot be empty.", nameof(artifact));
        }

        var updated = await _writer.WriteAsync<TodoItem?>(
            async (connection, transaction) =>
            {
                var existing = await FindAsync(connection, transaction, id, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    return null;
                }

                var normalized = new TodoArtifact(artifact.Kind, artifact.Value.Trim());
                var artifacts = AppendArtifact(existing.Artifacts, normalized);
                var commitId = normalized.Kind == TodoArtifactKind.Commit && string.IsNullOrWhiteSpace(existing.CommitId)
                    ? normalized.Value
                    : existing.CommitId;
                var item = existing with { Artifacts = artifacts, CommitId = commitId, UpdatedAt = DateTimeOffset.UtcNow };
                await ExecuteAsync(
                    connection,
                    transaction,
                    "UPDATE todos SET commit_id = $commit, artifacts_json = $artifacts, updated_at = $at WHERE id = $id",
                    ct,
                    ("$commit", item.CommitId ?? (object)DBNull.Value),
                    ("$artifacts", SerializeArtifacts(item.Artifacts) ?? (object)DBNull.Value),
                    ("$at", StorageDb.FormatTimestamp(item.UpdatedAt)),
                    ("$id", item.Id)).ConfigureAwait(false);
                return item;
            },
            ct);

        if (updated is null)
        {
            return null;
        }

        RaiseChanged(updated.SessionId);
        return updated;
    }

    /// <summary>
    /// Identity-preserving reconcile of the session's whole grouped plan (<c>todo_write</c> semantics): written steps match
    /// existing agent steps of a group by flattened group + step title (consuming duplicates in order) and keep their id,
    /// status, summary, verification, commit subject and artifacts - only the note is refreshed. Unmatched written steps are
    /// created fresh; a status passed for a matched step is ignored. Loose items, completed steps, user items and empty
    /// promoted groups are carried forward; completed loose agent items move to a <c>Completed</c> group. At most one
    /// <see cref="TodoStatus.InProgress"/> survives (display order, group steps first), and the session's plan summary is cleared.
    /// </summary>
    public async Task ReplaceAllAsync(string sessionId, IReadOnlyList<TodoWriteGroup> groups, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(groups);

        // Flatten and validate the input before opening the write transaction.
        var desired = new List<(string Title, List<(string Title, TodoWriteItem Item)> Items)>(groups.Count);
        foreach (var group in groups)
        {
            if (group is null)
            {
                throw new ArgumentException("A todo write group cannot be null.", nameof(groups));
            }

            var title = FlattenTitle(DecodeUnicode(group.Title ?? string.Empty));
            if (title.Length == 0)
            {
                throw new ArgumentException("A todo write group requires a non-empty title.", nameof(groups));
            }

            if (group.Todos is null)
            {
                throw new ArgumentException($"todo write group '{title}' requires a todos array.", nameof(groups));
            }

            var items = new List<(string Title, TodoWriteItem Item)>(group.Todos.Count);
            foreach (var item in group.Todos)
            {
                if (item is null)
                {
                    throw new ArgumentException($"todo write group '{title}' has a null item.", nameof(groups));
                }

                var itemTitle = FlattenTitle(DecodeUnicode(item.Title ?? string.Empty));
                if (itemTitle.Length == 0)
                {
                    throw new ArgumentException($"todo write group '{title}' has an item without a title.", nameof(groups));
                }

                items.Add((itemTitle, item));
            }

            desired.Add((title, items));
        }

        await _writer.WriteAsync(
            async (connection, transaction) =>
            {
                var now = DateTimeOffset.UtcNow;
                var currentGroups = await ReadGroupsAsync(connection, transaction, sessionId, ct).ConfigureAwait(false);
                var allItems = await ReadSessionItemsAsync(connection, transaction, sessionId, ct).ConfigureAwait(false);
                var currentById = new Dictionary<string, TodoGroup>(StringComparer.Ordinal);
                foreach (var group in currentGroups)
                {
                    currentById[group.Id] = group;
                }

                var byGroup = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
                var currentLoose = new List<TodoItem>();
                foreach (var item in allItems)
                {
                    if (item.GroupId is { } groupId && currentById.ContainsKey(groupId))
                    {
                        if (!byGroup.TryGetValue(groupId, out var steps))
                        {
                            byGroup[groupId] = steps = [];
                        }

                        steps.Add(item);
                    }
                    else
                    {
                        currentLoose.Add(item.GroupId is null ? item : item with { GroupId = null });
                    }
                }

                // Existing agent grouped steps indexed by flattened (group title, step title), in traversal order.
                var existingByKey = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
                foreach (var group in currentGroups)
                {
                    if (!byGroup.TryGetValue(group.Id, out var steps))
                    {
                        continue;
                    }

                    var groupKey = FlattenTitle(group.Title);
                    foreach (var step in steps)
                    {
                        if (step.Origin != TodoOrigin.Agent)
                        {
                            continue;
                        }

                        var key = groupKey + "\0" + FlattenTitle(step.Title);
                        if (!existingByKey.TryGetValue(key, out var bucket))
                        {
                            existingByKey[key] = bucket = [];
                        }

                        bucket.Add(step);
                    }
                }

                var consumed = new HashSet<string>(StringComparer.Ordinal);
                var freshGroups = new List<TodoGroup>(desired.Count);
                var freshSteps = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
                foreach (var (groupTitle, items) in desired)
                {
                    var freshId = Guid.NewGuid().ToString("n");
                    var freshGroup = new TodoGroup(freshId, sessionId, groupTitle, freshGroups.Count, now);
                    freshGroups.Add(freshGroup);
                    var steps = new List<TodoItem>(items.Count);
                    freshSteps[freshId] = steps;
                    foreach (var (itemTitle, write) in items)
                    {
                        var key = groupTitle + "\0" + itemTitle;
                        TodoItem? hit = null;
                        if (existingByKey.TryGetValue(key, out var bucket))
                        {
                            foreach (var candidate in bucket)
                            {
                                if (consumed.Add(candidate.Id))
                                {
                                    hit = candidate;
                                    break;
                                }
                            }
                        }

                        if (hit is not null)
                        {
                            var merged = hit with { GroupId = freshId };
                            if (write.Note is not null)
                            {
                                var note = DecodeUnicode(write.Note);
                                merged = merged with
                                {
                                    Note = note.Length == 0 ? null : note,
                                    UpdatedAt = now,
                                };
                            }

                            steps.Add(merged);
                        }
                        else
                        {
                            steps.Add(new TodoItem(
                                Guid.NewGuid().ToString("n"),
                                sessionId,
                                itemTitle,
                                write.Status ?? TodoStatus.Pending,
                                string.IsNullOrEmpty(write.Note) ? null : DecodeUnicode(write.Note),
                                0,
                                now,
                                Summary: string.IsNullOrEmpty(write.Summary) ? null : DecodeMarkdown(write.Summary),
                                Verification: string.IsNullOrEmpty(write.Verification) ? null : DecodeMarkdown(write.Verification),
                                GroupId: freshId,
                                Origin: TodoOrigin.Agent,
                                Artifacts: MergeArtifacts(null, write.Artifacts)));
                        }
                    }
                }

                // Leftovers carried forward: open or user loose items, user items from rewritten groups, done steps, empty promoted groups.
                var resultLoose = new List<TodoItem>();
                foreach (var item in currentLoose)
                {
                    if (item.Origin == TodoOrigin.User || item.Status != TodoStatus.Done)
                    {
                        resultLoose.Add(item);
                    }
                }

                var carriedGroups = new List<TodoGroup>();
                var carriedSteps = new Dictionary<string, List<TodoItem>>(StringComparer.Ordinal);
                foreach (var old in currentGroups)
                {
                    if (byGroup.TryGetValue(old.Id, out var oldSteps) && oldSteps.Count > 0)
                    {
                        continue;
                    }

                    var oldTitle = FlattenTitle(old.Title);
                    if (freshGroups.Any(group => string.Equals(group.Title, oldTitle, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    carriedGroups.Add(old);
                    carriedSteps[old.Id] = [];
                }

                foreach (var old in currentGroups)
                {
                    if (!byGroup.TryGetValue(old.Id, out var oldSteps) || oldSteps.Count == 0)
                    {
                        continue;
                    }

                    var oldTitle = FlattenTitle(old.Title);
                    var carriedDone = new List<TodoItem>();
                    foreach (var item in oldSteps)
                    {
                        if (consumed.Contains(item.Id))
                        {
                            continue;
                        }

                        if (item.Origin == TodoOrigin.User)
                        {
                            resultLoose.Add(item with { GroupId = null });
                        }
                        else if (item.Status == TodoStatus.Done)
                        {
                            var match = freshGroups.Find(group => string.Equals(group.Title, oldTitle, StringComparison.Ordinal));
                            if (match is not null)
                            {
                                freshSteps[match.Id].Add(item with { GroupId = match.Id });
                            }
                            else
                            {
                                carriedDone.Add(item);
                            }
                        }
                    }

                    if (carriedDone.Count > 0)
                    {
                        var carriedId = Guid.NewGuid().ToString("n");
                        carriedGroups.Add(new TodoGroup(carriedId, sessionId, old.Title, carriedGroups.Count, now));
                        carriedSteps[carriedId] = [.. carriedDone.Select(item => item with { GroupId = carriedId })];
                    }
                }

                // An agent done item left in the loose lane moves into a Completed group instead of disappearing.
                var carriedLooseDone = new List<TodoItem>();
                foreach (var item in currentLoose)
                {
                    if (item.Origin == TodoOrigin.Agent && item.Status == TodoStatus.Done)
                    {
                        carriedLooseDone.Add(item);
                    }
                }

                if (carriedLooseDone.Count > 0)
                {
                    var completed = freshGroups.Find(group => string.Equals(group.Title, "Completed", StringComparison.Ordinal));
                    if (completed is not null)
                    {
                        freshSteps[completed.Id].AddRange(carriedLooseDone.Select(item => item with { GroupId = completed.Id }));
                    }
                    else
                    {
                        var carriedId = Guid.NewGuid().ToString("n");
                        carriedGroups.Add(new TodoGroup(carriedId, sessionId, "Completed", carriedGroups.Count, now));
                        carriedSteps[carriedId] = [.. carriedLooseDone.Select(item => item with { GroupId = carriedId })];
                    }
                }

                // Order: fresh groups then carried groups, steps and loose items dense inside their layer.
                var orderedGroups = new List<(TodoGroup Group, List<TodoItem> Items)>(freshGroups.Count + carriedGroups.Count);
                var groupOrder = 0;
                foreach (var group in freshGroups)
                {
                    orderedGroups.Add((group with { Order = groupOrder++ }, freshSteps[group.Id]));
                }

                foreach (var group in carriedGroups)
                {
                    orderedGroups.Add((group with { Order = groupOrder++ }, carriedSteps[group.Id]));
                }

                var keptInProgress = false;
                foreach (var (group, items) in orderedGroups)
                {
                    for (var index = 0; index < items.Count; index++)
                    {
                        var item = items[index] with { Order = index, GroupId = group.Id };
                        if (item.Status == TodoStatus.InProgress)
                        {
                            if (keptInProgress)
                            {
                                item = item with { Status = TodoStatus.Pending, UpdatedAt = now };
                            }
                            else
                            {
                                keptInProgress = true;
                            }
                        }

                        items[index] = item;
                    }
                }

                for (var index = 0; index < resultLoose.Count; index++)
                {
                    var item = resultLoose[index] with { Order = index, GroupId = null };
                    if (item.Status == TodoStatus.InProgress)
                    {
                        if (keptInProgress)
                        {
                            item = item with { Status = TodoStatus.Pending, UpdatedAt = now };
                        }
                        else
                        {
                            keptInProgress = true;
                        }
                    }

                    resultLoose[index] = item;
                }

                // Rewrite the session's grouped plan and loose lane, and clear the plan summary (replaceAll carries no summary).
                await ExecuteAsync(connection, transaction, "DELETE FROM todos WHERE session_id = $session", ct, ("$session", sessionId)).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, "DELETE FROM todo_groups WHERE session_id = $session", ct, ("$session", sessionId)).ConfigureAwait(false);
                await ExecuteAsync(connection, transaction, "DELETE FROM plan_summaries WHERE session_id = $session", ct, ("$session", sessionId)).ConfigureAwait(false);
                foreach (var (group, items) in orderedGroups)
                {
                    await InsertGroupAsync(connection, transaction, group, ct).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        await InsertItemAsync(connection, transaction, item, ct).ConfigureAwait(false);
                    }
                }

                foreach (var item in resultLoose)
                {
                    await InsertItemAsync(connection, transaction, item, ct).ConfigureAwait(false);
                }

                return true;
            },
            ct);

        RaiseChanged(sessionId);
    }

    public Task<PlanSummary?> GetPlanSummaryAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return _writer.ReadAsync<PlanSummary?>(
            async connection =>
            {
                await using var command = StorageDb.Command(
                    connection,
                    "SELECT session_id, text, updated_at FROM plan_summaries WHERE session_id = $session");
                command.Parameters.AddWithValue("$session", sessionId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                var row = $"plan summary of session {sessionId}";
                return new PlanSummary(
                    StorageDb.ReadText(reader, 0, "session_id", _databasePath, row),
                    StorageDb.ReadText(reader, 1, "text", _databasePath, row),
                    StorageDb.ParseCanonicalTimestamp(
                        StorageDb.ReadText(reader, 2, "updated_at", _databasePath, row),
                        "updated_at",
                        _databasePath,
                        row));
            },
            ct);
    }

    /// <summary>Upserts the trimmed session's plan summary and raises <see cref="Changed"/> after the commit.</summary>
    public async Task<PlanSummary> SetPlanSummaryAsync(string sessionId, string text, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var normalized = DecodeMarkdown(text.Trim());
        var summary = await _writer.WriteAsync(
            async (connection, transaction) =>
            {
                var written = new PlanSummary(sessionId, normalized, DateTimeOffset.UtcNow);
                await ExecuteAsync(
                    connection,
                    transaction,
                    "INSERT INTO plan_summaries (session_id, text, updated_at) VALUES ($session, $text, $at) ON CONFLICT (session_id) DO UPDATE SET text = excluded.text, updated_at = excluded.updated_at",
                    ct,
                    ("$session", written.SessionId),
                    ("$text", written.Text),
                    ("$at", StorageDb.FormatTimestamp(written.UpdatedAt))).ConfigureAwait(false);
                return written;
            },
            ct);

        RaiseChanged(summary.SessionId);
        return summary;
    }

    /// <summary>Deletes the session's plan summary and raises <see cref="Changed"/> after the commit.</summary>
    public async Task ClearPlanSummaryAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        await _writer.WriteAsync(
            async (connection, transaction) =>
            {
                await ExecuteAsync(
                    connection,
                    transaction,
                    "DELETE FROM plan_summaries WHERE session_id = $session",
                    ct,
                    ("$session", sessionId)).ConfigureAwait(false);
                return true;
            },
            ct);
        RaiseChanged(sessionId);
    }

    /// <summary>The session's groups - the named plans the steps belong to - ordered by <c>order_index</c>, then id.</summary>
    public Task<IReadOnlyList<TodoGroup>> ListGroupsAsync(string sessionId, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        return _writer.ReadAsync(
            async connection =>
            {
                var groups = new List<TodoGroup>();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    $"SELECT {GroupColumns} FROM todo_groups WHERE session_id = $session ORDER BY order_index, id";
                command.Parameters.AddWithValue("$session", sessionId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    groups.Add(ReadGroup(reader));
                }

                return (IReadOnlyList<TodoGroup>)groups;
            },
            ct);
    }

    /// <summary>
    /// The session's group whose flattened title is <paramref name="title"/> (flattened), or a new empty group appended
    /// after the existing ones. Raising <see cref="Changed"/> happens only when a group was created: looking an existing
    /// one up writes nothing.
    /// </summary>
    public async Task<TodoGroup> FindOrCreateGroupAsync(string sessionId, string title, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        var wanted = FlattenTitle(DecodeUnicode(title));
        if (wanted.Length == 0)
        {
            throw new ArgumentException("A todo group requires a non-empty title.", nameof(title));
        }

        var (group, created) = await _writer.WriteAsync(
            async (connection, transaction) =>
            {
                var existing = await ReadGroupsAsync(connection, transaction, sessionId, ct).ConfigureAwait(false);
                foreach (var candidate in existing)
                {
                    if (string.Equals(FlattenTitle(candidate.Title), wanted, StringComparison.Ordinal))
                    {
                        return (candidate, false);
                    }
                }

                var appended = new TodoGroup(
                    Guid.NewGuid().ToString("n"),
                    sessionId,
                    wanted,
                    existing.Count,
                    DateTimeOffset.UtcNow);
                await InsertGroupAsync(connection, transaction, appended, ct).ConfigureAwait(false);
                return (appended, true);
            },
            ct);

        if (created)
        {
            RaiseChanged(group.SessionId);
        }

        return group;
    }

    /// <summary>
    /// Turns a loose item of the session's queue into a group of its own: the group takes over the item's id, and its
    /// flattened title unless <paramref name="title"/> replaces it; the item itself leaves the queue, which is renumbered.
    /// A missing item, a grouped step, an empty resolved title or a title an existing group already takes return the
    /// matching failure and write nothing.
    /// </summary>
    public async Task<TodoPromoteResult> PromoteAsync(string itemId, string? title, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return TodoPromoteResult.Failed(TodoPromoteFailure.UnknownId);
        }

        StoragePaths.SafeSegment(itemId, nameof(itemId));
        var (result, changedSession) = await _writer.WriteAsync(
            async (connection, transaction) =>
            {
                var existing = await FindAsync(connection, transaction, itemId, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    return (TodoPromoteResult.Failed(TodoPromoteFailure.UnknownId), (string?)null);
                }

                if (existing.GroupId is not null)
                {
                    return (TodoPromoteResult.Failed(TodoPromoteFailure.GroupedStep), (string?)null);
                }

                var groupTitle = FlattenTitle(title is null ? existing.Title : DecodeUnicode(title));
                if (groupTitle.Length == 0)
                {
                    return (TodoPromoteResult.Failed(TodoPromoteFailure.EmptyTitle), (string?)null);
                }

                var groups = await ReadGroupsAsync(connection, transaction, existing.SessionId, ct).ConfigureAwait(false);
                foreach (var candidate in groups)
                {
                    if (string.Equals(FlattenTitle(candidate.Title), groupTitle, StringComparison.Ordinal))
                    {
                        return (TodoPromoteResult.Failed(TodoPromoteFailure.TitleCollision), (string?)null);
                    }
                }

                var group = new TodoGroup(
                    existing.Id,
                    existing.SessionId,
                    groupTitle,
                    groups.Count,
                    DateTimeOffset.UtcNow);
                await ExecuteAsync(
                    connection,
                    transaction,
                    "DELETE FROM todos WHERE id = $id",
                    ct,
                    ("$id", existing.Id)).ConfigureAwait(false);
                await InsertGroupAsync(connection, transaction, group, ct).ConfigureAwait(false);
                await DensifyAsync(connection, transaction, existing.SessionId, null, ct).ConfigureAwait(false);
                return (TodoPromoteResult.Succeeded(group), existing.SessionId);
            },
            ct);

        if (changedSession is not null)
        {
            RaiseChanged(changedSession);
        }

        return result;
    }

    public async Task<bool> RemoveAsync(string id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        StoragePaths.SafeSegment(id, nameof(id));
        var sessionId = await _writer.WriteAsync<string?>(
            async (connection, transaction) =>
            {
                var existing = await FindAsync(connection, transaction, id, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    return null;
                }

                await ExecuteAsync(
                    connection,
                    transaction,
                    "DELETE FROM todos WHERE id = $id",
                    ct,
                    ("$id", id)).ConfigureAwait(false);
                if (existing.GroupId is null)
                {
                    await DensifyAsync(connection, transaction, existing.SessionId, null, ct).ConfigureAwait(false);
                }
                else
                {
                    var remaining = await CountLayerAsync(connection, transaction, existing.SessionId, existing.GroupId, ct)
                        .ConfigureAwait(false);
                    if (remaining == 0)
                    {
                        await ExecuteAsync(
                            connection,
                            transaction,
                            "DELETE FROM todo_groups WHERE id = $id",
                            ct,
                            ("$id", existing.GroupId)).ConfigureAwait(false);
                        await DensifyGroupsAsync(connection, transaction, existing.SessionId, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await DensifyAsync(connection, transaction, existing.SessionId, existing.GroupId, ct).ConfigureAwait(false);
                    }
                }

                return existing.SessionId;
            },
            ct);

        if (sessionId is null)
        {
            return false;
        }

        RaiseChanged(sessionId);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _writer.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _writer.Dispose();
    }

    internal static string StatusName(TodoStatus status) => status switch
    {
        TodoStatus.Pending => StorageSchema.TodoPending,
        TodoStatus.InProgress => StorageSchema.TodoInProgress,
        TodoStatus.Done => StorageSchema.TodoDone,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown todo status."),
    };

    internal static TodoStatus ParseStatus(string value, string databasePath, string row) => value switch
    {
        StorageSchema.TodoPending => TodoStatus.Pending,
        StorageSchema.TodoInProgress => TodoStatus.InProgress,
        StorageSchema.TodoPaused => TodoStatus.Pending,
        StorageSchema.TodoDone => TodoStatus.Done,
        _ => throw StorageDb.Malformed(
            databasePath,
            "status",
            row,
            $"'{value}' is not one of Pending, InProgress, Done",
            null),
    };

    internal static string OriginName(TodoOrigin origin) => origin switch
    {
        TodoOrigin.Agent => StorageSchema.TodoOriginAgent,
        TodoOrigin.User => StorageSchema.TodoOriginUser,
        _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Unknown todo origin."),
    };

    /// <summary>A row written before the origin column existed, or by a script that left it alone, belongs to the agent.</summary>
    internal static TodoOrigin ParseOrigin(string? value, string databasePath, string row) => value switch
    {
        null or StorageSchema.TodoOriginAgent => TodoOrigin.Agent,
        StorageSchema.TodoOriginUser => TodoOrigin.User,
        _ => throw StorageDb.Malformed(
            databasePath,
            "origin",
            row,
            $"'{value}' is not one of agent, user",
            null),
    };

    private TodoItem ReadItem(SqliteDataReader reader)
    {
        // Ordinals follow Columns: the eight insert columns, then the five step columns; the record takes the step
        // fields before its group id and origin, which is why those two are read last.
        var id = StorageDb.ReadText(reader, 0, "id", _databasePath, "a todo whose id cannot be read");
        var row = $"todo {id}";
        return new TodoItem(
            id,
            StorageDb.ReadText(reader, 1, "session_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "title", _databasePath, row),
            ParseStatus(StorageDb.ReadText(reader, 3, "status", _databasePath, row), _databasePath, row),
            StorageDb.ReadOptionalText(reader, 4, "note", _databasePath, row),
            (int)StorageDb.ReadInt64(reader, 5, "order_index", _databasePath, row),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 6, "updated_at", _databasePath, row),
                "updated_at",
                _databasePath,
                row),
            StorageDb.ReadOptionalText(reader, 9, "commit_subject", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 10, "summary", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 11, "verification", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 12, "commit_id", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 13, "commit_error", _databasePath, row),
            StorageDb.ReadOptionalText(reader, 7, "group_id", _databasePath, row),
            ParseOrigin(StorageDb.ReadOptionalText(reader, 8, "origin", _databasePath, row), _databasePath, row),
            DeserializeArtifacts(StorageDb.ReadOptionalText(reader, 14, "artifacts_json", _databasePath, row)));
    }

    private static IReadOnlyList<TodoArtifact>? AppendArtifact(IReadOnlyList<TodoArtifact>? existing, TodoArtifact next)
    {
        var list = existing is null ? new List<TodoArtifact>(1) : new List<TodoArtifact>(existing);
        var comparison = next.Kind == TodoArtifactKind.Commit ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!list.Any(item => item.Kind == next.Kind && string.Equals(item.Value, next.Value, comparison)))
        {
            list.Add(next);
        }

        return list;
    }

    private static IReadOnlyList<TodoArtifact>? MergeArtifacts(IReadOnlyList<TodoArtifact>? existing, IReadOnlyList<TodoArtifact>? incoming)
    {
        if (incoming is null || incoming.Count == 0)
        {
            return existing;
        }

        var list = existing is null ? new List<TodoArtifact>(incoming.Count) : new List<TodoArtifact>(existing);
        for (var i = 0; i < incoming.Count; i++)
        {
            var artifact = incoming[i];
            if (string.IsNullOrWhiteSpace(artifact.Value))
            {
                continue;
            }

            var normalized = new TodoArtifact(artifact.Kind, artifact.Value.Trim());
            var comparison = normalized.Kind == TodoArtifactKind.Commit ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!list.Any(item => item.Kind == normalized.Kind && string.Equals(item.Value, normalized.Value, comparison)))
            {
                list.Add(normalized);
            }
        }

        return list.Count == 0 ? null : list;
    }

    private static string? SerializeArtifacts(IReadOnlyList<TodoArtifact>? artifacts)
    {
        if (artifacts is null || artifacts.Count == 0)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var i = 0; i < artifacts.Count; i++)
            {
                var item = artifacts[i];
                writer.WriteStartObject();
                writer.WriteString("kind", item.Kind.ToString().ToLowerInvariant());
                writer.WriteString("value", item.Value);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static IReadOnlyList<TodoArtifact>? DeserializeArtifacts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var list = new List<TodoArtifact>();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var value = entry.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.String
                    ? valueEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var kindRaw = entry.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String
                    ? kindEl.GetString()?.Trim().ToLowerInvariant()
                    : null;
                var kind = kindRaw switch
                {
                    "spec" => TodoArtifactKind.Spec,
                    "change" => TodoArtifactKind.Change,
                    "commit" => TodoArtifactKind.Commit,
                    _ => TodoArtifactKind.File,
                };
                list.Add(new TodoArtifact(kind, value.Trim()));
            }

            return list.Count == 0 ? null : list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private TodoGroup ReadGroup(SqliteDataReader reader)
    {
        var id = StorageDb.ReadText(reader, 0, "id", _databasePath, "a todo group whose id cannot be read");
        var row = $"todo group {id}";
        return new TodoGroup(
            id,
            StorageDb.ReadText(reader, 1, "session_id", _databasePath, row),
            StorageDb.ReadText(reader, 2, "title", _databasePath, row),
            (int)StorageDb.ReadInt64(reader, 3, "order_index", _databasePath, row),
            StorageDb.ParseCanonicalTimestamp(
                StorageDb.ReadText(reader, 4, "updated_at", _databasePath, row),
                "updated_at",
                _databasePath,
                row));
    }

    /// <summary>Null keeps the stored value, an empty string clears it, anything else replaces it after decoding.</summary>
    private static string? MergeStepField(string? incoming, string? existing, TodoOrigin origin, bool markdown) =>
        incoming is null ? existing
        : incoming.Length == 0 ? null
        : markdown ? DecodeMarkdownIfAgent(incoming, origin) : DecodeIfAgent(incoming, origin);

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private async Task<TodoItem?> FindAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM todos WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadItem(reader) : null;
    }

    /// <summary>Rejects a group id that names no group of <paramref name="sessionId"/>; a null id is the loose queue.</summary>
    private static async Task EnsureGroupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string? groupId,
        string paramName,
        CancellationToken ct)
    {
        if (groupId is null)
        {
            return;
        }

        await using var command = StorageDb.Command(connection, transaction, "SELECT session_id FROM todo_groups WHERE id = $id");
        command.Parameters.AddWithValue("$id", groupId);
        var owner = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (owner is not string stored || !string.Equals(stored, sessionId, StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{groupId}' is not a todo group of session '{sessionId}'.", paramName);
        }
    }

    private async Task<List<TodoGroup>> ReadGroupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        CancellationToken ct)
    {
        await using var command = StorageDb.Command(
            connection,
            transaction,
            $"SELECT {GroupColumns} FROM todo_groups WHERE session_id = $session ORDER BY order_index, id");
        command.Parameters.AddWithValue("$session", sessionId);
        var groups = new List<TodoGroup>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            groups.Add(ReadGroup(reader));
        }

        return groups;
    }

    private async Task<List<TodoItem>> ReadSessionItemsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        CancellationToken ct)
    {
        await using var command = StorageDb.Command(
            connection,
            transaction,
            $"SELECT {Columns} FROM todos WHERE session_id = $session ORDER BY order_index, id");
        command.Parameters.AddWithValue("$session", sessionId);
        var items = new List<TodoItem>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            items.Add(ReadItem(reader));
        }

        return items;
    }

    private static Task<int> InsertItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoItem item,
        CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            $"INSERT INTO todos ({Columns}) VALUES ($id, $session, $title, $status, $note, $order, $at, $group, $origin, $subject, $summary, $verification, $commit, $error, $artifacts)",
            ct,
            ("$id", item.Id),
            ("$session", item.SessionId),
            ("$title", item.Title),
            ("$status", StatusName(item.Status)),
            ("$note", item.Note ?? (object)DBNull.Value),
            ("$order", item.Order),
            ("$at", StorageDb.FormatTimestamp(item.UpdatedAt)),
            ("$group", item.GroupId ?? (object)DBNull.Value),
            ("$origin", OriginName(item.Origin)),
            ("$subject", item.CommitSubject ?? (object)DBNull.Value),
            ("$summary", item.Summary ?? (object)DBNull.Value),
            ("$verification", item.Verification ?? (object)DBNull.Value),
            ("$commit", item.CommitId ?? (object)DBNull.Value),
            ("$error", item.CommitError ?? (object)DBNull.Value),
            ("$artifacts", SerializeArtifacts(item.Artifacts) ?? (object)DBNull.Value));

    private static string DecodeIfAgent(string value, TodoOrigin origin) =>
        origin == TodoOrigin.Agent ? DecodeUnicode(value) : value;

    private static string DecodeMarkdownIfAgent(string value, TodoOrigin origin) =>
        origin == TodoOrigin.Agent ? DecodeMarkdown(value) : value;

    private static string DecodeMarkdown(string value)
    {
        var decoded = DecodeUnicode(value);
        if (!decoded.Contains("\\n", StringComparison.Ordinal))
        {
            return decoded;
        }

        decoded = MarkdownParagraphBreakRegex().Replace(decoded, "\n\n");
        return MarkdownStructureBreakRegex().Replace(decoded, "\n");
    }

    private static string DecodeUnicode(string value)
    {
        if (!value.Contains("\\u", StringComparison.Ordinal))
        {
            return value;
        }

        return UnicodeEscapeRegex().Replace(
            value,
            static match => ((char)int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
    }

    [GeneratedRegex(@"(?<!\\)\\u([0-9a-fA-F]{4})", RegexOptions.CultureInvariant)]
    private static partial Regex UnicodeEscapeRegex();

    [GeneratedRegex(@"(?<!\\)\\n\\n", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownParagraphBreakRegex();

    [GeneratedRegex(@"(?<!\\)\\n(?=[-*+] |[0-9]+\. |#{1,6} |> |```|-{3,}|={3,})", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownStructureBreakRegex();

    /// <summary>Collapses whitespace runs to one space and trims; the title identity the plan matching uses.</summary>
    internal static string FlattenTitle(string title)
    {
        var builder = new StringBuilder(title.Length);
        var gap = false;
        foreach (var character in title)
        {
            if (char.IsWhiteSpace(character))
            {
                gap = builder.Length > 0;
                continue;
            }

            if (gap)
            {
                builder.Append(' ');
                gap = false;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    private static async Task InsertGroupAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TodoGroup group,
        CancellationToken ct) =>
        await ExecuteAsync(
            connection,
            transaction,
            $"INSERT INTO todo_groups ({GroupColumns}) VALUES ($id, $session, $title, $order, $at)",
            ct,
            ("$id", group.Id),
            ("$session", group.SessionId),
            ("$title", group.Title),
            ("$order", group.Order),
            ("$at", StorageDb.FormatTimestamp(group.UpdatedAt))).ConfigureAwait(false);

    private static Task<int> CountLayerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string? groupId,
        CancellationToken ct) =>
        CountRowsAsync(
            connection,
            transaction,
            "todos",
            "session_id = $session AND group_id IS $group",
            ct,
            ("$session", sessionId),
            ("$group", groupId ?? (object)DBNull.Value));

    private static async Task<int> CountRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string predicate,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {predicate}";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var counted = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return (int)(counted is long count ? count : Convert.ToInt64(counted, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task<List<string>> OrderedIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string? groupId,
        CancellationToken ct)
    {
        await using var command = StorageDb.Command(
            connection,
            transaction,
            "SELECT id FROM todos WHERE session_id = $session AND group_id IS $group ORDER BY order_index, id");
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$group", groupId ?? (object)DBNull.Value);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <summary>Renumbers one layer 0..n-1, leaving every other layer and the group order alone.</summary>
    private static async Task DensifyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string? groupId,
        CancellationToken ct)
    {
        var ids = await OrderedIdsAsync(connection, transaction, sessionId, groupId, ct).ConfigureAwait(false);
        for (var index = 0; index < ids.Count; index++)
        {
            await ExecuteAsync(
                connection,
                transaction,
                "UPDATE todos SET order_index = $order WHERE id = $id AND order_index <> $order",
                ct,
                ("$order", index),
                ("$id", ids[index])).ConfigureAwait(false);
        }
    }

    /// <summary>Renumbers the session's groups 0..n-1 by their existing order.</summary>
    private static async Task DensifyGroupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        CancellationToken ct)
    {
        await using var query = StorageDb.Command(
            connection,
            transaction,
            "SELECT id FROM todo_groups WHERE session_id = $session ORDER BY order_index, id");
        query.Parameters.AddWithValue("$session", sessionId);
        var ids = new List<string>();
        await using (var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ids.Add(reader.GetString(0));
            }
        }

        for (var index = 0; index < ids.Count; index++)
        {
            await ExecuteAsync(
                connection,
                transaction,
                "UPDATE todo_groups SET order_index = $order WHERE id = $id AND order_index <> $order",
                ct,
                ("$order", index),
                ("$id", ids[index])).ConfigureAwait(false);
        }
    }

    private static Task<int> ShiftAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        string? groupId,
        int fromOrder,
        int delta,
        CancellationToken ct) =>
        ExecuteAsync(
            connection,
            transaction,
            "UPDATE todos SET order_index = order_index + $delta WHERE session_id = $session AND group_id IS $group AND order_index >= $from",
            ct,
            ("$delta", delta),
            ("$session", sessionId),
            ("$group", groupId ?? (object)DBNull.Value),
            ("$from", fromOrder));

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (parameterName, value) in parameters)
        {
            command.Parameters.AddWithValue(parameterName, value);
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private void RaiseChanged(string sessionId)
    {
        if (Changed is not { } handlers)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string>)handler)(sessionId);
            }
            catch (Exception)
            {
                // A subscriber failure must not fail a write that already committed.
            }
        }
    }
}
