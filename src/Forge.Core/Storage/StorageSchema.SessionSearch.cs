using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

internal static partial class StorageSchema
{
    private const string SessionSearchDocumentSql = """
        CREATE TABLE session_search_document (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            source_id TEXT NOT NULL UNIQUE,
            session_id TEXT NOT NULL,
            source_type TEXT NOT NULL,
            seq INTEGER NULL,
            at TEXT NOT NULL,
            text TEXT NOT NULL
        );
        CREATE INDEX ix_session_search_document_session ON session_search_document (session_id);
        """;

    private const string SessionSearchFtsSql = """
        CREATE VIRTUAL TABLE session_search USING fts5(
            title, summary, user_text, assistant_text,
            tokenize='porter unicode61 remove_diacritics 2');
        """;

    private const string SessionSearchObjectsSql = """
        SELECT name FROM sqlite_master
        WHERE type IN ('table', 'index', 'trigger')
          AND (name LIKE 'session_search%' OR name = 'ix_session_search_document_session')
        """;

    /// <summary>
    /// Keeps <c>session_search_document</c> and the FTS table in step with the base tables by computing each row from the
    /// trigger's own <c>NEW</c> row. Only standard user/assistant messages are indexed: synthetic, skill, shell and
    /// location-switched rows are harness-injected context rather than conversation text.
    /// </summary>
    private const string SessionSearchTriggersSql = """
        CREATE TRIGGER session_search_session_insert AFTER INSERT ON sessions
        WHEN trim(coalesce(NEW.title, '')) <> ''
        BEGIN
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            VALUES (NEW.id, NEW.id, 'title', NULL, NEW.created_at, NEW.title);
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT id, substr(text, 1, 65536), NULL, NULL, NULL
            FROM session_search_document WHERE source_id = NEW.id;
        END;

        CREATE TRIGGER session_search_session_update AFTER UPDATE OF title ON sessions
        WHEN coalesce(NEW.title, '') IS NOT coalesce(OLD.title, '')
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = OLD.id);
            DELETE FROM session_search_document WHERE source_id = OLD.id;
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT NEW.id, NEW.id, 'title', NULL, NEW.created_at, NEW.title
            WHERE trim(coalesce(NEW.title, '')) <> '';
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT id, substr(text, 1, 65536), NULL, NULL, NULL
            FROM session_search_document WHERE source_id = NEW.id;
        END;

        CREATE TRIGGER session_search_session_delete AFTER DELETE ON sessions
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = OLD.id);
            DELETE FROM session_search_document WHERE source_id = OLD.id;
        END;

        CREATE TRIGGER session_search_message_insert AFTER INSERT ON messages
        WHEN json_extract(NEW.content_json, '$.role') IN ('user', 'assistant')
          AND COALESCE(json_extract(NEW.content_json, '$.kind'), 'standard') = 'standard'
        BEGIN
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT
                'msg:' || NEW.session_id || ':' || NEW.seq,
                NEW.session_id,
                json_extract(NEW.content_json, '$.role'),
                NEW.seq,
                NEW.at,
                substr(texts.text, 1, 65536)
            FROM (
                SELECT group_concat(trim(json_extract(je.value, '$.text')), char(10) || char(10)) AS text
                FROM json_each(NEW.content_json, '$.content') je
                WHERE json_extract(je.value, '$.type') = 'text'
                  AND trim(coalesce(json_extract(je.value, '$.text'), '')) <> ''
            ) texts
            WHERE trim(coalesce(texts.text, '')) <> '';
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, NULL, NULL,
                   CASE WHEN d.source_type = 'user' THEN d.text END,
                   CASE WHEN d.source_type = 'assistant' THEN d.text END
            FROM session_search_document d
            WHERE d.source_id = 'msg:' || NEW.session_id || ':' || NEW.seq;
        END;

        CREATE TRIGGER session_search_message_delete AFTER DELETE ON messages
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = 'msg:' || OLD.session_id || ':' || OLD.seq);
            DELETE FROM session_search_document WHERE source_id = 'msg:' || OLD.session_id || ':' || OLD.seq;
        END;

        CREATE TRIGGER session_search_compaction_insert AFTER INSERT ON session_compactions
        WHEN NEW.status = 'completed' AND trim(coalesce(NEW.summary, '')) <> ''
        BEGIN
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            VALUES ('cmp:' || NEW.session_id || ':' || NEW.seq, NEW.session_id, 'compaction', NEW.seq, NEW.at, substr(NEW.summary, 1, 65536));
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, NULL, d.text, NULL, NULL
            FROM session_search_document d
            WHERE d.source_id = 'cmp:' || NEW.session_id || ':' || NEW.seq;
        END;

        CREATE TRIGGER session_search_compaction_update AFTER UPDATE OF status, summary ON session_compactions
        WHEN coalesce(NEW.status, '') IS NOT coalesce(OLD.status, '')
          OR coalesce(NEW.summary, '') IS NOT coalesce(OLD.summary, '')
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = 'cmp:' || OLD.session_id || ':' || OLD.seq);
            DELETE FROM session_search_document WHERE source_id = 'cmp:' || OLD.session_id || ':' || OLD.seq;
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT 'cmp:' || NEW.session_id || ':' || NEW.seq, NEW.session_id, 'compaction', NEW.seq, NEW.at, substr(NEW.summary, 1, 65536)
            WHERE NEW.status = 'completed' AND trim(coalesce(NEW.summary, '')) <> '';
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, NULL, d.text, NULL, NULL
            FROM session_search_document d
            WHERE d.source_id = 'cmp:' || NEW.session_id || ':' || NEW.seq;
        END;

        CREATE TRIGGER session_search_compaction_delete AFTER DELETE ON session_compactions
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = 'cmp:' || OLD.session_id || ':' || OLD.seq);
            DELETE FROM session_search_document WHERE source_id = 'cmp:' || OLD.session_id || ':' || OLD.seq;
        END;
        """;

    private const string DropSessionSearchSql = """
        DROP TRIGGER IF EXISTS session_search_session_insert;
        DROP TRIGGER IF EXISTS session_search_session_update;
        DROP TRIGGER IF EXISTS session_search_session_delete;
        DROP TRIGGER IF EXISTS session_search_message_insert;
        DROP TRIGGER IF EXISTS session_search_message_delete;
        DROP TRIGGER IF EXISTS session_search_compaction_insert;
        DROP TRIGGER IF EXISTS session_search_compaction_update;
        DROP TRIGGER IF EXISTS session_search_compaction_delete;
        DROP TRIGGER IF EXISTS session_session_search_insert;
        DROP TRIGGER IF EXISTS session_session_search_update;
        DROP TRIGGER IF EXISTS session_session_search_delete;
        DROP VIEW IF EXISTS session_search_source;
        DROP TABLE IF EXISTS session_search;
        DROP TABLE IF EXISTS session_search_document;
        """;

    private const string BackfillSessionSearchDocumentSql = """
        INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
        SELECT s.id, s.id, 'title', NULL, s.created_at, s.title
        FROM sessions s
        WHERE trim(coalesce(s.title, '')) <> '';
        INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
        SELECT
            'msg:' || m.session_id || ':' || m.seq,
            m.session_id,
            json_extract(m.content_json, '$.role'),
            m.seq,
            m.at,
            substr(texts.text, 1, 65536)
        FROM messages m
        JOIN (
            SELECT m2.session_id, m2.seq,
                   group_concat(trim(json_extract(je.value, '$.text')), char(10) || char(10)) AS text
            FROM messages m2, json_each(m2.content_json, '$.content') je
            WHERE json_extract(m2.content_json, '$.role') IN ('user', 'assistant')
              AND COALESCE(json_extract(m2.content_json, '$.kind'), 'standard') = 'standard'
              AND json_extract(je.value, '$.type') = 'text'
              AND trim(coalesce(json_extract(je.value, '$.text'), '')) <> ''
            GROUP BY m2.session_id, m2.seq
        ) texts ON texts.session_id = m.session_id AND texts.seq = m.seq
        WHERE trim(coalesce(texts.text, '')) <> '';
        INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
        SELECT 'cmp:' || c.session_id || ':' || c.seq, c.session_id, 'compaction', c.seq, c.at, substr(c.summary, 1, 65536)
        FROM session_compactions c
        WHERE c.status = 'completed' AND trim(coalesce(c.summary, '')) <> '';
        INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
        SELECT
            d.id,
            CASE WHEN d.source_type = 'title' THEN substr(d.text, 1, 65536) END,
            CASE WHEN d.source_type = 'compaction' THEN d.text END,
            CASE WHEN d.source_type = 'user' THEN d.text END,
            CASE WHEN d.source_type = 'assistant' THEN d.text END
        FROM session_search_document d;
        """;

    private static bool HasAllSessionSearchObjects(HashSet<string> objects) =>
        objects.Contains("session_search_document")
        && objects.Contains("ix_session_search_document_session")
        && objects.Contains("session_search")
        && objects.Contains("session_search_session_insert")
        && objects.Contains("session_search_session_update")
        && objects.Contains("session_search_session_delete")
        && objects.Contains("session_search_message_insert")
        && objects.Contains("session_search_message_delete")
        && objects.Contains("session_search_compaction_insert")
        && objects.Contains("session_search_compaction_update")
        && objects.Contains("session_search_compaction_delete");

    /// <summary>
    /// Makes sure the cross-session FTS index, its triggers and its index exist. Rebuilds from the base tables when any
    /// object is missing, so a database written before the index existed stays searchable.
    /// </summary>
    private static async Task EnsureSessionSearchAsync(SqliteConnection connection, CancellationToken ct)
    {
        var objects = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = SessionSearchObjectsSql;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                objects.Add(reader.GetString(0));
            }
        }

        if (HasAllSessionSearchObjects(objects))
        {
            return;
        }

        using var transaction = connection.BeginTransaction(deferred: false);
        var transactionObjects = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = StorageDb.Command(connection, transaction, SessionSearchObjectsSql))
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                transactionObjects.Add(reader.GetString(0));
            }
        }

        if (HasAllSessionSearchObjects(transactionObjects))
        {
            transaction.Rollback();
            return;
        }

        await InstallSessionSearchAsync(connection, transaction, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task InstallSessionSearchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, DropSessionSearchSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchDocumentSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchFtsSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchTriggersSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, BackfillSessionSearchDocumentSql, ct).ConfigureAwait(false);
    }
}
