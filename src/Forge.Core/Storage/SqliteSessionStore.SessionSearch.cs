using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

public sealed partial class SqliteSessionStore
{
    public async Task<SessionSearchResult> SearchSessionsAsync(SessionSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        var text = query.Query?.Trim() ?? string.Empty;
        return text.Length == 0
            ? await ListSessionsAsync(connection, query, ct).ConfigureAwait(false)
            : await SearchSessionsTextAsync(connection, query, text, ct).ConfigureAwait(false);
    }

    private async Task<SessionSearchResult> ListSessionsAsync(
        SqliteConnection connection,
        SessionSearchQuery query,
        CancellationToken ct)
    {
        var limit = Math.Clamp(query.Limit ?? 20, 1, 100);
        var offset = Math.Max(0, query.Offset ?? 0);
        await using var command = connection.CreateCommand();
        var parameters = new List<(string Name, object Value)>();
        var filter = BuildSessionFilter(query, includeSubagentsDefault: false, parameters);
        command.CommandText =
            $"SELECT {SessionColumns} FROM sessions s WHERE {filter} ORDER BY s.last_active_ticks DESC, s.id DESC LIMIT $limit OFFSET $offset";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.Parameters.AddWithValue("$limit", limit + 1);
        command.Parameters.AddWithValue("$offset", offset);
        var sessions = new List<SessionInfo>();
        await using (var reader = await ExecuteSessionReadAsync(command, ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                sessions.Add(ReadSession(reader, null));
            }
        }

        var next = sessions.Count > limit ? offset + limit : (int?)null;
        if (sessions.Count > limit)
        {
            sessions.RemoveAt(limit);
        }

        return new SessionSearchResult(Sessions: sessions, Next: next);
    }

    private async Task<SessionSearchResult> SearchSessionsTextAsync(
        SqliteConnection connection,
        SessionSearchQuery query,
        string text,
        CancellationToken ct)
    {
        var folded = FoldText(text);
        var fallback = PlainOrQuery(folded);
        if (fallback is null)
        {
            return new SessionSearchResult(Results: []);
        }

        var limit = Math.Clamp(query.Limit ?? 5, 1, 20);
        var offset = Math.Max(0, query.Offset ?? 0);
        var raw = HasFtsSyntax(folded) ? folded : fallback;
        List<RawHit> hits;
        bool hasMore;
        try
        {
            (hits, hasMore) = await RunMatchAsync(connection, query, raw, limit, offset, ct).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            if (raw == fallback)
            {
                throw new SessionSearchUnavailableException("Session search index is unavailable.");
            }

            try
            {
                (hits, hasMore) = await RunMatchAsync(connection, query, fallback, limit, offset, ct).ConfigureAwait(false);
            }
            catch (SqliteException retry) when (retry.SqliteErrorCode == 1)
            {
                throw new SessionSearchUnavailableException("Session search index is unavailable.");
            }
        }

        var grouped = new Dictionary<string, List<RawHit>>(limit, StringComparer.Ordinal);
        var order = new List<string>(limit);
        foreach (var hit in hits)
        {
            if (!grouped.TryGetValue(hit.SessionId, out var matches))
            {
                if (grouped.Count >= limit)
                {
                    continue;
                }

                matches = new List<RawHit>(3);
                grouped[hit.SessionId] = matches;
                order.Add(hit.SessionId);
            }

            if (matches.Count < 3 && !ContainsSourceId(matches, hit.SourceId))
            {
                matches.Add(hit);
            }
        }

        var terms = SnippetTerms(text);
        var results = new List<SessionSearchHitSession>(order.Count);
        foreach (var sessionId in order)
        {
            var session = await ReadSessionByIdAsync(connection, sessionId, ct).ConfigureAwait(false);
            if (session is null)
            {
                continue;
            }

            var matches = new List<SessionSearchMatch>(grouped[sessionId].Count);
            foreach (var hit in grouped[sessionId])
            {
                var type = hit.SourceType == "title" ? "title" : hit.SourceType;
                string? messageId = null;
                if (hit.SourceType != "title" && hit.Seq is { } seq)
                {
                    messageId = hit.SourceType == "compaction"
                        ? SessionMessageIds.ForCompaction(seq)
                        : hit.MessageId ?? SessionMessageIds.ForMessage(seq);
                }

                matches.Add(new SessionSearchMatch(
                    messageId,
                    type,
                    ParseTimestamp(hit.At, $"search row {hit.SourceId}"),
                    MakeSnippet(hit.Text, terms)));
            }

            results.Add(new SessionSearchHitSession(session, matches));
        }

        return new SessionSearchResult(Results: results, Next: hasMore ? offset + limit : null);
    }

    private static bool ContainsSourceId(List<RawHit> matches, string sourceId)
    {
        for (var i = 0; i < matches.Count; i++)
        {
            if (string.Equals(matches[i].SourceId, sourceId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<(List<RawHit> Hits, bool HasMore)> RunMatchAsync(
        SqliteConnection connection,
        SessionSearchQuery query,
        string match,
        int limit,
        int offset,
        CancellationToken ct)
    {
        var sessionIds = await TopSessionsAsync(connection, query, match, limit + 1, offset, ct).ConfigureAwait(false);
        var hasMore = sessionIds.Count > limit;
        if (hasMore)
        {
            sessionIds.RemoveAt(limit);
        }

        var hits = new List<RawHit>(sessionIds.Count * 3);
        foreach (var sessionId in sessionIds)
        {
            hits.AddRange(await MatchSessionAsync(connection, sessionId, match, ct).ConfigureAwait(false));
        }

        return (hits, hasMore);
    }

    private static async Task<List<string>> TopSessionsAsync(
        SqliteConnection connection,
        SessionSearchQuery query,
        string match,
        int limit,
        int offset,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        var parameters = new List<(string Name, object Value)>();
        var filter = BuildSessionFilter(query, includeSubagentsDefault: true, parameters);
        command.CommandText = $"""
            WITH hits AS MATERIALIZED (
                SELECT d.session_id AS session_id, bm25(session_search) AS score
                FROM session_search
                JOIN session_search_document d ON d.id = session_search.rowid
                JOIN sessions s ON s.id = d.session_id
                WHERE session_search MATCH $match AND {filter}
            )
            SELECT session_id, MIN(score) AS score
            FROM hits
            GROUP BY session_id
            ORDER BY score, session_id
            LIMIT $limit OFFSET $offset
            """;
        command.Parameters.AddWithValue("$match", match);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var sessionIds = new List<string>(limit);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            sessionIds.Add(reader.GetString(0));
        }

        return sessionIds;
    }

    private static async Task<List<RawHit>> MatchSessionAsync(
        SqliteConnection connection,
        string sessionId,
        string match,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.source_id, d.session_id, d.source_type, d.seq, d.at, d.text, bm25(session_search) AS score,
                   m.message_id
            FROM session_search
            JOIN session_search_document d ON d.id = session_search.rowid
            LEFT JOIN messages m ON d.source_type NOT IN ('title', 'compaction')
                AND m.session_id = d.session_id AND m.seq = d.seq
            WHERE session_search MATCH $match AND d.session_id = $sessionId
            ORDER BY score, d.id
            LIMIT 3
            """;
        command.Parameters.AddWithValue("$match", match);
        command.Parameters.AddWithValue("$sessionId", sessionId);

        var hits = new List<RawHit>(3);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            hits.Add(new RawHit(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                -reader.GetDouble(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return hits;
    }

    private static string BuildSessionFilter(
        SessionSearchQuery query,
        bool includeSubagentsDefault,
        List<(string Name, object Value)> parameters)
    {
        var conditions = new List<string> { "s.status <> 'Deleted'" };
        if (!string.IsNullOrWhiteSpace(query.SessionId))
        {
            conditions.Add("s.id = $sessionId");
            parameters.Add(("$sessionId", query.SessionId));
        }
        else if (query.ProjectId is { } projectId)
        {
            if (projectId.Length == 0)
            {
                conditions.Add("s.project_id IS NULL");
            }
            else
            {
                conditions.Add("s.project_id = $projectId");
                parameters.Add(("$projectId", projectId));
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Directory))
        {
            var directory = NormalizeDirectory(query.Directory);
            var escaped = directory.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            conditions.Add(
                "(replace(rtrim(trim(s.workspace_path), '/'), char(92), '/') = $directory OR " +
                "replace(rtrim(trim(s.workspace_path), '/'), char(92), '/') LIKE $directoryPrefix ESCAPE '\\')");
            parameters.Add(("$directory", directory));
            parameters.Add(("$directoryPrefix", escaped + "/%"));
        }

        var includeSubagents = string.IsNullOrWhiteSpace(query.SessionId)
            ? query.Subagents ?? includeSubagentsDefault
            : true;
        if (!includeSubagents)
        {
            conditions.Add("s.parent_session_id IS NULL");
        }

        return string.Join(" AND ", conditions);
    }

    private async Task<SessionInfo?> ReadSessionByIdAsync(
        SqliteConnection connection,
        string sessionId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SessionColumns} FROM sessions WHERE id = $id AND status <> 'Deleted'";
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await ExecuteSessionReadAsync(command, ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSession(reader, sessionId) : null;
    }

    public async Task<SessionReadResult?> ReadSessionPageAsync(SessionReadQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureInitializedAsync().ConfigureAwait(false);
        await using var connection = await StorageDb.OpenAsync(_connectionString, ct).ConfigureAwait(false);
        var session = await ReadSessionByIdAsync(connection, query.SessionId, ct).ConfigureAwait(false);
        if (session is null)
        {
            return null;
        }

        SessionReadRow? anchor = null;
        if (!string.IsNullOrEmpty(query.MessageId))
        {
            bool compaction;
            long anchorSeq;
            if (SessionMessageIds.TryParse(query.MessageId, out compaction, out anchorSeq))
            {
                // Legacy cursor form (m<seq>/c<seq>): still accepted for callers that predate stable message ids.
            }
            else
            {
                compaction = false;
                await using var lookup = connection.CreateCommand();
                lookup.CommandText = "SELECT seq FROM messages WHERE session_id = $id AND message_id = $messageId";
                lookup.Parameters.AddWithValue("$id", query.SessionId);
                lookup.Parameters.AddWithValue("$messageId", query.MessageId);
                var found = await lookup.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (found is null or DBNull)
                {
                    throw new SessionMessageNotFoundException(query.SessionId, query.MessageId);
                }

                anchorSeq = Convert.ToInt64(found, CultureInfo.InvariantCulture);
            }

            anchor = await ReadAnchorAsync(connection, query.SessionId, compaction, anchorSeq, query.Full, ct).ConfigureAwait(false)
                     ?? throw new SessionMessageNotFoundException(query.SessionId, query.MessageId);
        }

        var limit = Math.Clamp(query.Limit, 1, 50);
        var direction = query.Direction is "before" or "after" ? query.Direction : "around";
        if (direction == "around" && anchor is not null)
        {
            var beforeCount = (limit - 1) / 2;
            var afterCount = limit - 1 - beforeCount;
            var before = await FetchRowsAsync(connection, query.SessionId, query.Full, older: true, anchor.Seq, beforeCount + 1, ct)
                .ConfigureAwait(false);
            var after = await FetchRowsAsync(connection, query.SessionId, query.Full, older: false, anchor.Seq, afterCount + 1, ct)
                .ConfigureAwait(false);
            var rows = new List<SessionReadRow>(beforeCount + 1 + afterCount);
            for (var index = Math.Min(beforeCount, before.Count) - 1; index >= 0; index--)
            {
                rows.Add(before[index]);
            }

            rows.Add(anchor);
            for (var index = 0; index < Math.Min(afterCount, after.Count); index++)
            {
                rows.Add(after[index]);
            }

            var olderCursor = before.Count > beforeCount ? rows[0].MessageId : null;
            var newerCursor = after.Count > afterCount ? rows[^1].MessageId : null;
            return new SessionReadResult(session, rows, olderCursor, newerCursor);
        }

        if (direction == "after")
        {
            var fetched = await FetchRowsAsync(connection, query.SessionId, query.Full, older: false, anchor?.Seq, limit + 1, ct)
                .ConfigureAwait(false);
            var page = fetched.Take(limit).ToList();
            var olderCursor = anchor is not null ? (page.Count > 0 ? page[0].MessageId : anchor.MessageId) : null;
            var newerCursor = fetched.Count > limit ? page[^1].MessageId : null;
            return new SessionReadResult(session, page, olderCursor, newerCursor);
        }

        {
            var fetched = await FetchRowsAsync(connection, query.SessionId, query.Full, older: true, anchor?.Seq, limit + 1, ct)
                .ConfigureAwait(false);
            var pageDescending = fetched.Take(limit).ToList();
            pageDescending.Reverse();
            var olderCursor = fetched.Count > limit ? pageDescending[0].MessageId : null;
            var newerCursor = anchor is not null ? (pageDescending.Count > 0 ? pageDescending[^1].MessageId : anchor.MessageId) : null;
            return new SessionReadResult(session, pageDescending, olderCursor, newerCursor);
        }
    }

    private async Task<SessionReadRow?> ReadAnchorAsync(
        SqliteConnection connection,
        string sessionId,
        bool compaction,
        long seq,
        bool full,
        CancellationToken ct)
    {
        var sql = compaction
            ? "SELECT 'c', seq, 'compaction', NULL, usage_json, at, summary, error, provider, model, keep_seq, reason, status, native_json, input_id, error_type, input_delivery, NULL FROM session_compactions WHERE session_id = $id AND seq = $seq"
            : "SELECT 'm', seq, role, content_json, usage_json, at, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, message_id FROM messages WHERE session_id = $id AND seq = $seq";
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$seq", seq);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadSessionRow(reader, sessionId) : null;
    }

    private async Task<List<SessionReadRow>> FetchRowsAsync(
        SqliteConnection connection,
        string sessionId,
        bool full,
        bool older,
        long? anchorSeq,
        int take,
        CancellationToken ct)
    {
        var visible = full
            ? "m.role IN ('user', 'assistant', 'tool', 'system')"
            : "m.role IN ('user', 'assistant', 'tool')";
        var messageSeqFilter = anchorSeq is null ? string.Empty : older ? " AND m.seq < $seq" : " AND m.seq > $seq";
        var compactionSeqFilter = anchorSeq is null ? string.Empty : older ? " AND c.seq < $seq" : " AND c.seq > $seq";
        var order = older ? "DESC" : "ASC";
        await using var command = connection.CreateCommand();
        // Each branch walks its primary key in page order and stops at the page window; the outer sort then sees at
        // most two pages instead of materializing every row between the anchor and either end of the session.
        command.CommandText = $"""
            SELECT kind, seq, type, content_json, usage_json, at, summary, error, provider, model, keep_seq, reason, status,
                   native_json, input_id, error_type, input_delivery, message_id
            FROM (
                SELECT * FROM (
                    SELECT 'm' AS kind, m.seq AS seq, m.role AS type, m.content_json AS content_json,
                           m.usage_json AS usage_json, m.at AS at, NULL AS summary, NULL AS error, NULL AS provider,
                           NULL AS model, NULL AS keep_seq, NULL AS reason, NULL AS status, NULL AS native_json,
                           NULL AS input_id, NULL AS error_type, NULL AS input_delivery, m.message_id AS message_id
                    FROM messages m
                    WHERE m.session_id = $id AND {visible}{messageSeqFilter}
                    ORDER BY m.seq {order}
                    LIMIT $limit
                )
                UNION ALL
                SELECT * FROM (
                    SELECT 'c' AS kind, c.seq AS seq, 'compaction' AS type, NULL AS content_json,
                           c.usage_json AS usage_json, c.at AS at, c.summary AS summary, c.error AS error,
                           c.provider AS provider, c.model AS model, c.keep_seq AS keep_seq, c.reason AS reason,
                           c.status AS status, c.native_json AS native_json, c.input_id AS input_id,
                           c.error_type AS error_type, c.input_delivery AS input_delivery, NULL AS message_id
                    FROM session_compactions c
                    WHERE c.session_id = $id{compactionSeqFilter}
                    ORDER BY c.seq {order}
                    LIMIT $limit
                )
            )
            ORDER BY seq {order}
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        if (anchorSeq is { } seq)
        {
            command.Parameters.AddWithValue("$seq", seq);
        }

        command.Parameters.AddWithValue("$limit", take);
        var rows = new List<SessionReadRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadSessionRow(reader, sessionId));
        }

        return rows;
    }

    private SessionReadRow ReadSessionRow(SqliteDataReader reader, string sessionId)
    {
        var kind = reader.GetString(0);
        var seq = reader.GetInt64(1);
        var type = reader.GetString(2);
        var row = $"{(kind == "c" ? "compaction" : "message")} {seq.ToString(CultureInfo.InvariantCulture)} of session {sessionId}";
        var at = StorageDb.ParseCanonicalTimestamp(reader.GetString(5), "at", _databasePath, row);
        if (kind == "c")
        {
            var usage = reader.IsDBNull(4) ? null : MessageJson.ParseUsage(reader.GetString(4));
            var compaction = new CompactionRecord(
                sessionId,
                seq,
                ParseCompactionStatus(reader.GetString(12)),
                ParseCompactionReason(reader.GetString(11)),
                reader.GetString(6),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                usage,
                At: at)
            {
                NativeJson = reader.IsDBNull(13) ? null : reader.GetString(13),
                InputId = reader.IsDBNull(14) ? null : reader.GetString(14),
                ErrorType = reader.IsDBNull(15) ? null : reader.GetString(15),
                InputDelivery = reader.IsDBNull(16) ? null : reader.GetString(16),
            };
            return new SessionReadRow(SessionMessageIds.ForCompaction(seq), "compaction", at, Compaction: compaction, Seq: seq);
        }

        var message = MessageJson.Deserialize(reader.GetString(3));
        var rowType = message.Kind switch
        {
            MessageKind.Synthetic => "synthetic",
            MessageKind.Skill => "skill",
            MessageKind.Shell => "shell",
            MessageKind.LocationSwitched => "location-switched",
            _ => type,
        };
        var messageId = reader.FieldCount > 17 && !reader.IsDBNull(17)
            ? reader.GetString(17)
            : SessionMessageIds.ForMessage(seq);
        return new SessionReadRow(messageId, rowType, at, Message: message, Seq: seq);
    }

    private static string NormalizeDirectory(string directory)
    {
        var normalized = directory.Trim().Replace('\\', '/').TrimEnd('/');
        return normalized.Length == 0 ? "/" : normalized;
    }

    private static bool HasFtsSyntax(string query) =>
        Regex.IsMatch(query, "[\"*]|\\b(?:AND|OR|NOT)\\b", RegexOptions.CultureInvariant);

    private static string? PlainOrQuery(string query)
    {
        var terms = new List<string>(4);
        foreach (var raw in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var cleaned = raw.Replace("\"", string.Empty, StringComparison.Ordinal);
            if (!HasLetterOrDigit(cleaned))
            {
                continue;
            }

            terms.Add("\"" + cleaned.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
        }

        return terms.Count > 0 ? string.Join(" OR ", terms) : null;
    }

    private static bool HasLetterOrDigit(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static string FoldText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (Ascii.IsValid(value))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(ch switch
                {
                    'đ' => 'd',
                    'Đ' => 'D',
                    _ => ch,
                });
            }
        }

        return builder.ToString();
    }

    private static List<string> SnippetTerms(string query)
    {
        var normalized = FoldText(query).ToLowerInvariant();
        var terms = new List<string>();
        var builder = new StringBuilder();
        Span<char> buffer = stackalloc char[2];
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                var written = rune.EncodeToUtf16(buffer);
                builder.Append(buffer[..written]);
                continue;
            }

            if (builder.Length > 0)
            {
                AddTerm(builder.ToString());
                builder.Clear();
            }
        }

        if (builder.Length > 0)
        {
            AddTerm(builder.ToString());
        }

        return terms;

        void AddTerm(string term)
        {
            if (term is "and" or "or" or "not" || terms.Contains(term, StringComparer.Ordinal))
            {
                return;
            }

            terms.Add(term);
        }
    }

    private static string MakeSnippet(string text, IReadOnlyList<string> terms)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var origin = terms.Count > 0 ? FindSnippetOrigin(text, terms) : 0;
        var start = Math.Max(0, origin - 120);
        var end = Math.Min(text.Length, origin + 120);
        var body = Regex.Replace(text[start..end], "\\s+", " ").Trim();
        return (start > 0 ? "…" : string.Empty) + body + (end < text.Length ? "…" : string.Empty);
    }

    private static int FindSnippetOrigin(string text, IReadOnlyList<string> terms)
    {
        var allAscii = Ascii.IsValid(text);
        if (allAscii)
        {
            foreach (var term in terms)
            {
                if (!Ascii.IsValid(term))
                {
                    allAscii = false;
                    break;
                }
            }
        }

        var origin = -1;
        if (allAscii)
        {
            // ASCII folds by lowercasing alone, so every normalized index is its own original offset.
            var haystack = text.AsSpan();
            foreach (var term in terms)
            {
                var index = haystack.IndexOf(term.AsSpan(), StringComparison.OrdinalIgnoreCase);
                if (index >= 0 && (origin < 0 || index < origin))
                {
                    origin = index;
                }
            }
        }
        else
        {
            var (normalized, origins) = FoldTextWithOrigins(text);
            foreach (var term in terms)
            {
                var index = normalized.IndexOf(term, StringComparison.Ordinal);
                if (index < 0)
                {
                    continue;
                }

                var position = origins is null ? index : origins[index];
                if (origin < 0 || position < origin)
                {
                    origin = position;
                }
            }
        }

        return origin < 0 ? 0 : origin;
    }

    /// <summary>
    /// Folds <paramref name="value"/> for snippet matching; <c>Origins</c> is null when every folded character keeps its
    /// original index (one character per text element).
    /// </summary>
    private static (string Text, List<int>? Origins) FoldTextWithOrigins(string value)
    {
        if (IsStableFold(value))
        {
            List<int>? origins = null;
            for (var index = 0; index < value.Length;)
            {
                var length = StringInfo.GetNextTextElementLength(value.AsSpan(index));
                if (origins is null && length == 1)
                {
                    index++;
                    continue;
                }

                if (origins is null)
                {
                    origins = new List<int>(value.Length);
                    for (var prior = 0; prior < index; prior++)
                    {
                        origins.Add(prior);
                    }
                }

                for (var offset = 0; offset < length; offset++)
                {
                    origins.Add(index);
                }

                index += length;
            }

            return (value, origins);
        }

        var builder = new StringBuilder(value.Length);
        var foldedOrigins = new List<int>(value.Length);
        for (var index = 0; index < value.Length;)
        {
            var start = index;
            var length = StringInfo.GetNextTextElementLength(value.AsSpan(index));
            if (length == 1 && char.IsAscii(value[index]))
            {
                var ch = value[index];
                builder.Append(ch is >= 'A' and <= 'Z' ? (char)(ch + ('a' - 'A')) : ch);
                foldedOrigins.Add(start);
            }
            else
            {
                var folded = FoldText(value.Substring(start, length)).ToLowerInvariant();
                foreach (var ch in folded)
                {
                    builder.Append(ch);
                    foldedOrigins.Add(start);
                }
            }

            index += length;
        }

        return (builder.ToString(), foldedOrigins);
    }

    private static bool IsStableFold(string value)
    {
        if (!value.IsNormalized(NormalizationForm.FormD))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsSurrogate(ch)
                || CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark
                || ch is 'đ' or 'Đ'
                || char.ToLowerInvariant(ch) != ch)
            {
                return false;
            }
        }

        return true;
    }

    private DateTimeOffset ParseTimestamp(string value, string row) =>
        StorageDb.ParseCanonicalTimestamp(value, "at", _databasePath, row);

    private sealed record RawHit(
        string SourceId,
        string SessionId,
        string SourceType,
        long? Seq,
        string At,
        string Text,
        double Score,
        string? MessageId);
}
