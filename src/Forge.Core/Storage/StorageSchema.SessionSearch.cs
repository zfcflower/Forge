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

    private const string SessionSearchSourceSql = """
        CREATE VIEW session_search_source AS
        SELECT
            s.id AS source_id,
            s.id AS session_id,
            'title' AS source_type,
            NULL AS seq,
            s.created_at AS at,
            s.title AS text,
            substr(s.title, 1, 65536) AS title,
            NULL AS summary,
            NULL AS user_text,
            NULL AS assistant_text
        FROM sessions s
        WHERE trim(coalesce(s.title, '')) <> ''
        UNION ALL
        SELECT
            'msg:' || m.session_id || ':' || m.seq AS source_id,
            m.session_id AS session_id,
            CASE json_extract(m.content_json, '$.role') WHEN 'assistant' THEN 'assistant' ELSE 'user' END AS source_type,
            m.seq AS seq,
            m.at AS at,
            substr(texts.text, 1, 65536) AS text,
            NULL AS title,
            NULL AS summary,
            CASE WHEN json_extract(m.content_json, '$.role') = 'user' THEN substr(texts.text, 1, 65536) END AS user_text,
            CASE WHEN json_extract(m.content_json, '$.role') = 'assistant' THEN substr(texts.text, 1, 65536) END AS assistant_text
        FROM messages m
        JOIN (
            SELECT m2.session_id, m2.seq,
                   group_concat(trim(json_extract(je.value, '$.text')), char(10) || char(10)) AS text
            FROM messages m2, json_each(m2.content_json, '$.content') je
            WHERE json_extract(m2.content_json, '$.role') IN ('user', 'assistant')
              AND json_extract(je.value, '$.type') = 'text'
              AND trim(coalesce(json_extract(je.value, '$.text'), '')) <> ''
            GROUP BY m2.session_id, m2.seq
        ) texts ON texts.session_id = m.session_id AND texts.seq = m.seq
        WHERE trim(coalesce(texts.text, '')) <> ''
        UNION ALL
        SELECT
            'cmp:' || c.session_id || ':' || c.seq AS source_id,
            c.session_id AS session_id,
            'compaction' AS source_type,
            c.seq AS seq,
            c.at AS at,
            substr(c.summary, 1, 65536) AS text,
            NULL AS title,
            substr(c.summary, 1, 65536) AS summary,
            NULL AS user_text,
            NULL AS assistant_text
        FROM session_compactions c
        WHERE c.status = 'completed' AND trim(coalesce(c.summary, '')) <> '';
        """;

    private const string SessionSearchTriggersSql = """
        CREATE TRIGGER session_search_session_insert AFTER INSERT ON sessions
        WHEN trim(coalesce(NEW.title, '')) <> ''
        BEGIN
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT source_id, session_id, source_type, seq, at, text
            FROM session_search_source WHERE source_id = NEW.id;
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, s.title, s.summary, s.user_text, s.assistant_text
            FROM session_search_document d JOIN session_search_source s ON s.source_id = d.source_id
            WHERE d.source_id = NEW.id;
        END;

        CREATE TRIGGER session_search_session_update AFTER UPDATE OF title ON sessions
        WHEN coalesce(NEW.title, '') IS NOT coalesce(OLD.title, '')
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = OLD.id);
            DELETE FROM session_search_document WHERE source_id = OLD.id;
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT source_id, session_id, source_type, seq, at, text
            FROM session_search_source WHERE source_id = NEW.id;
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, s.title, s.summary, s.user_text, s.assistant_text
            FROM session_search_document d JOIN session_search_source s ON s.source_id = d.source_id
            WHERE d.source_id = NEW.id;
        END;

        CREATE TRIGGER session_search_session_delete AFTER DELETE ON sessions
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = OLD.id);
            DELETE FROM session_search_document WHERE source_id = OLD.id;
        END;

        CREATE TRIGGER session_search_message_insert AFTER INSERT ON messages
        WHEN json_extract(NEW.content_json, '$.role') IN ('user', 'assistant')
        BEGIN
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT source_id, session_id, source_type, seq, at, text
            FROM session_search_source WHERE source_id = 'msg:' || NEW.session_id || ':' || NEW.seq;
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, s.title, s.summary, s.user_text, s.assistant_text
            FROM session_search_document d JOIN session_search_source s ON s.source_id = d.source_id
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
            SELECT source_id, session_id, source_type, seq, at, text
            FROM session_search_source WHERE source_id = 'cmp:' || NEW.session_id || ':' || NEW.seq;
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, s.title, s.summary, s.user_text, s.assistant_text
            FROM session_search_document d JOIN session_search_source s ON s.source_id = d.source_id
            WHERE d.source_id = 'cmp:' || NEW.session_id || ':' || NEW.seq;
        END;

        CREATE TRIGGER session_search_compaction_update AFTER UPDATE OF status, summary ON session_compactions
        BEGIN
            DELETE FROM session_search WHERE rowid = (SELECT id FROM session_search_document WHERE source_id = 'cmp:' || OLD.session_id || ':' || OLD.seq);
            DELETE FROM session_search_document WHERE source_id = 'cmp:' || OLD.session_id || ':' || OLD.seq;
            INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text)
            SELECT source_id, session_id, source_type, seq, at, text
            FROM session_search_source WHERE source_id = 'cmp:' || NEW.session_id || ':' || NEW.seq;
            INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
            SELECT d.id, s.title, s.summary, s.user_text, s.assistant_text
            FROM session_search_document d JOIN session_search_source s ON s.source_id = d.source_id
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
        SELECT source_id, session_id, source_type, seq, at, text FROM session_search_source;
        INSERT INTO session_search (rowid, title, summary, user_text, assistant_text)
        SELECT d.id, s.title, s.summary, s.user_text, s.assistant_text
        FROM session_search_document d JOIN session_search_source s ON s.source_id = d.source_id;
        """;

    private static bool HasAllSessionSearchObjects(HashSet<string> objects) =>
        objects.Contains("session_search_document")
        && objects.Contains("session_search")
        && objects.Contains("session_search_source")
        && objects.Contains("session_search_session_insert")
        && objects.Contains("session_search_session_update")
        && objects.Contains("session_search_session_delete")
        && objects.Contains("session_search_message_insert")
        && objects.Contains("session_search_message_delete")
        && objects.Contains("session_search_compaction_insert")
        && objects.Contains("session_search_compaction_update")
        && objects.Contains("session_search_compaction_delete");

    /// <summary>
    /// Makes sure the cross-session FTS index and its triggers exist. Rebuilds from the source view when any object is
    /// missing, so a database written before the index existed stays searchable.
    /// </summary>
    private static async Task EnsureSessionSearchAsync(SqliteConnection connection, CancellationToken ct)
    {
        var objects = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT name FROM sqlite_master WHERE name LIKE 'session_search%' AND type IN ('table', 'view', 'trigger')";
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
        await using (var command = StorageDb.Command(
                         connection,
                         transaction,
                         "SELECT name FROM sqlite_master WHERE name LIKE 'session_search%' AND type IN ('table', 'view', 'trigger')"))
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

        await ExecuteAsync(connection, transaction, DropSessionSearchSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchDocumentSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchFtsSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchSourceSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, SessionSearchTriggersSql, ct).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, BackfillSessionSearchDocumentSql, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
