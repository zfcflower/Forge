using Forge.Abstractions;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The cross-session search index and transcript paging against the real SQLite schema: only standard user/assistant
/// messages are indexed, v28 search triggers are rebuilt with their rows, and cursor pages cover the visible transcript
/// without gaps across messages, compactions and system-row visibility.
/// </summary>
public sealed class SessionSearchStorageTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-session-search-storage-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Search_excludes_shell_location_skill_and_synthetic_messages()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "kinds", ct);
        await store.AppendAsync(session.Id, ChatMessage.User("keptword marker"), null, ct);
        await store.AppendAsync(session.Id, ChatMessage.Shell("shellword command", "shellword output"), null, ct);
        await store.AppendAsync(session.Id, ChatMessage.LocationSwitched("/locationword"), null, ct);
        await store.AppendAsync(session.Id, ChatMessage.Skill("skillword", "skillword body"), null, ct);
        await store.AppendAsync(session.Id, ChatMessage.Synthetic("syntheticword", "label", "automation"), null, ct);

        var kept = await store.SearchSessionsAsync(new SessionSearchQuery("keptword", SessionId: session.Id), ct);
        var match = Assert.Single(Assert.Single(kept.Results!).Matches);
        Assert.Equal("user", match.Type);
        Assert.Equal(await ExternalIdAtAsync(store, session.Id, 1, ct), match.MessageId);
        Assert.StartsWith("msg_", match.MessageId, StringComparison.Ordinal);

        Assert.Empty((await store.SearchSessionsAsync(new SessionSearchQuery("shellword", SessionId: session.Id), ct)).Results!);
        Assert.Empty((await store.SearchSessionsAsync(new SessionSearchQuery("locationword", SessionId: session.Id), ct)).Results!);
        Assert.Empty((await store.SearchSessionsAsync(new SessionSearchQuery("skillword", SessionId: session.Id), ct)).Results!);
        Assert.Empty((await store.SearchSessionsAsync(new SessionSearchQuery("syntheticword", SessionId: session.Id), ct)).Results!);
    }

    [Fact]
    public async Task Search_joins_text_blocks_in_order_for_a_snippet()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "blocks", ct);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.User, [new TextBlock("first block"), new TextBlock("second block")]),
            null,
            ct);

        var result = await store.SearchSessionsAsync(new SessionSearchQuery("second", SessionId: session.Id), ct);

        var match = Assert.Single(Assert.Single(result.Results!).Matches);
        Assert.Equal(await ExternalIdAtAsync(store, session.Id, 1, ct), match.MessageId);
        Assert.Equal("first block second block", match.Text);
    }

    [Fact]
    public async Task Opening_a_v28_database_replaces_old_search_triggers_and_reindexes_messages()
    {
        Directory.CreateDirectory(directory);
        string sessionId;
        await using (var store = new SqliteSessionStore(directory))
        {
            var session = await store.CreateSessionAsync(directory, "upgrade v28", ct);
            sessionId = session.Id;
            await store.AppendAsync(sessionId, ChatMessage.User("keptword standard"), null, ct);
            await store.AppendAsync(sessionId, ChatMessage.Shell("shellword command", "shellword output"), null, ct);
        }

        await DowngradeToV28WithStaleShellRowAsync(sessionId);

        await using var upgraded = new SqliteSessionStore(directory);
        Assert.Empty((await upgraded.SearchSessionsAsync(new SessionSearchQuery("shellword", SessionId: sessionId), ct)).Results!);
        var kept = await upgraded.SearchSessionsAsync(new SessionSearchQuery("keptword", SessionId: sessionId), ct);
        Assert.Equal(await ExternalIdAtAsync(upgraded, sessionId, 1, ct), Assert.Single(Assert.Single(kept.Results!).Matches).MessageId);
        var seq = await upgraded.AppendAsync(sessionId, ChatMessage.User("newword after upgrade"), null, ct);
        Assert.Equal(3L, seq);
        var added = await upgraded.SearchSessionsAsync(new SessionSearchQuery("newword", SessionId: sessionId), ct);
        Assert.Equal(await ExternalIdAtAsync(upgraded, sessionId, 3, ct), Assert.Single(Assert.Single(added.Results!).Matches).MessageId);
        Assert.Equal((long)StorageSchema.Version, await ReadUserVersionAsync());
    }

    [Fact]
    public async Task Search_pages_sessions_by_offset_and_reports_the_next_offset()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var sessions = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            var session = await store.CreateSessionAsync(directory, $"match {index}", ct);
            sessions.Add(session.Id);
            await store.AppendAsync(session.Id, ChatMessage.User($"sharedterm {index}"), null, ct);
        }

        var first = await store.SearchSessionsAsync(new SessionSearchQuery("sharedterm", Limit: 2, Offset: 0), ct);
        Assert.Equal(2, first.Results!.Count);
        Assert.Equal(2, first.Next);
        var second = await store.SearchSessionsAsync(new SessionSearchQuery("sharedterm", Limit: 2, Offset: 2), ct);
        Assert.Single(second.Results!);
        Assert.Null(second.Next);
        var paged = first.Results.Concat(second.Results!).Select(static hit => hit.Session.Id).ToArray();
        Assert.Equal(sessions.Order(StringComparer.Ordinal), paged.Order(StringComparer.Ordinal));
        Assert.Equal(3, paged.Distinct(StringComparer.Ordinal).Count());

        var beyond = await store.SearchSessionsAsync(new SessionSearchQuery("sharedterm", Limit: 2, Offset: 10), ct);
        Assert.Empty(beyond.Results!);
        Assert.Null(beyond.Next);
    }

    [Fact]
    public async Task Read_after_cursor_walks_visible_rows()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var sessionId = await SeedTranscriptAsync(store, directory, ct);
        var ids = await MessageIdsAsync(store, sessionId, ct);

        var first = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, Direction: "after", Limit: 2), ct);
        Assert.Equal([ids[1], ids[2]], first!.Messages.Select(static row => row.MessageId));
        Assert.Null(first.Older);
        Assert.Equal(ids[2], first.Newer);

        var second = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, ids[2], "after", 2), ct);
        Assert.Equal([ids[4], "c5"], second!.Messages.Select(static row => row.MessageId));
        Assert.Equal("compaction", second.Messages[1].Type);
        Assert.Equal(ids[4], second.Older);
        Assert.Equal("c5", second.Newer);

        var legacy = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, "m2", "after", 2), ct);
        Assert.Equal([ids[4], "c5"], legacy!.Messages.Select(static row => row.MessageId));

        var third = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, "c5", "after", 2), ct);
        Assert.Equal([ids[6], ids[7]], third!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[6], third.Older);
        Assert.Null(third.Newer);
    }

    [Fact]
    public async Task Read_full_includes_system_rows()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var sessionId = await SeedTranscriptAsync(store, directory, ct);
        var ids = await MessageIdsAsync(store, sessionId, ct);

        var full = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, Direction: "after", Limit: 50, Full: true), ct);

        Assert.Equal([ids[1], ids[2], ids[3], ids[4], "c5", ids[6], ids[7]], full!.Messages.Select(static row => row.MessageId));
    }

    [Fact]
    public async Task Read_before_cursor_walks_backwards_to_the_oldest_row()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var sessionId = await SeedTranscriptAsync(store, directory, ct);
        var ids = await MessageIdsAsync(store, sessionId, ct);

        var newest = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, Direction: "before", Limit: 2), ct);
        Assert.Equal([ids[6], ids[7]], newest!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[6], newest.Older);
        Assert.Null(newest.Newer);

        var older = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, newest.Older, "before", 2), ct);
        Assert.Equal([ids[4], "c5"], older!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[4], older.Older);
        Assert.Equal("c5", older.Newer);

        var oldest = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, older.Older, "before", 2), ct);
        Assert.Equal([ids[1], ids[2]], oldest!.Messages.Select(static row => row.MessageId));
        Assert.Null(oldest.Older);
        Assert.Equal(ids[2], oldest.Newer);
    }

    [Fact]
    public async Task Read_around_cursor_surrounds_compaction_and_handles_single_row_page()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var sessionId = await SeedTranscriptAsync(store, directory, ct);
        var ids = await MessageIdsAsync(store, sessionId, ct);

        var around = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, "c5", "around", 3), ct);
        Assert.Equal([ids[4], "c5", ids[6]], around!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[4], around.Older);
        Assert.Equal(ids[6], around.Newer);

        var single = await store.ReadSessionPageAsync(new SessionReadQuery(sessionId, ids[2], "around", 1), ct);
        Assert.Equal([ids[2]], single!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[2], single.Older);
        Assert.Equal(ids[2], single.Newer);
    }

    [Fact]
    public async Task Read_keeps_archived_session_readable()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "archived", ct);
        await store.AppendAsync(session.Id, ChatMessage.User("still readable"), null, ct);
        var expectedId = await ExternalIdAtAsync(store, session.Id, 1, ct);
        await store.SetStatusAsync(session.Id, SessionStatus.Archived, ct);

        var page = await store.ReadSessionPageAsync(new SessionReadQuery(session.Id), ct);

        Assert.Equal(expectedId, Assert.Single(page!.Messages).MessageId);
    }

    [Fact]
    public async Task Read_empty_session_returns_empty_page()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "empty", ct);

        var page = await store.ReadSessionPageAsync(new SessionReadQuery(session.Id), ct);

        Assert.NotNull(page);
        Assert.Empty(page!.Messages);
        Assert.Null(page.Older);
        Assert.Null(page.Newer);
    }

    private static async Task<Dictionary<long, string>> MessageIdsAsync(
        SqliteSessionStore store,
        string sessionId,
        CancellationToken ct)
    {
        var ids = new Dictionary<long, string>();
        await foreach (var row in store.ReadAsync(sessionId, 1, long.MaxValue, ct))
        {
            ids[row.Seq] = row.MessageId;
        }

        return ids;
    }

    private static async Task<string> ExternalIdAtAsync(
        SqliteSessionStore store,
        string sessionId,
        long seq,
        CancellationToken ct)
    {
        await foreach (var row in store.ReadAsync(sessionId, seq, seq, ct))
        {
            return row.MessageId;
        }

        throw new InvalidOperationException($"No message at seq {seq} in {sessionId}.");
    }

    private static async Task<string> SeedTranscriptAsync(
        SqliteSessionStore store,
        string directory,
        CancellationToken ct)
    {
        var session = await store.CreateSessionAsync(directory, "paging", ct);
        await store.AppendAsync(session.Id, ChatMessage.User("u1"), null, ct);
        await store.AppendAsync(session.Id, ChatMessage.Assistant("a2"), null, ct);
        await store.AppendAsync(session.Id, new ChatMessage(MessageRole.System, [new TextBlock("s3")]), null, ct);
        await store.AppendAsync(session.Id, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("call", "tool4")]), null, ct);
        await store.AppendCompactionAsync(
            session.Id,
            new CompactionRecord(session.Id, 0, CompactionStatus.Completed, CompactionReason.Auto, "summary"),
            ct);
        await store.AppendAsync(session.Id, ChatMessage.User("u6"), null, ct);
        await store.AppendAsync(session.Id, ChatMessage.Assistant("a7"), null, ct);
        return session.Id;
    }

    private async Task DowngradeToV28WithStaleShellRowAsync(string sessionId)
    {
        SqliteConnection.ClearAllPools();
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "forge.db"),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync(ct);
        await using (var staleDocument = connection.CreateCommand())
        {
            staleDocument.CommandText =
                "INSERT INTO session_search_document (source_id, session_id, source_type, seq, at, text) " +
                "SELECT 'msg:' || session_id || ':' || seq, session_id, 'user', seq, at, 'shellword output' " +
                "FROM messages WHERE session_id = $id AND seq = 2";
            staleDocument.Parameters.AddWithValue("$id", sessionId);
            await staleDocument.ExecuteNonQueryAsync(ct);
        }

        await using (var staleFts = connection.CreateCommand())
        {
            staleFts.CommandText =
                "INSERT INTO session_search (rowid, title, summary, user_text, assistant_text) " +
                "SELECT id, NULL, NULL, text, NULL FROM session_search_document " +
                "WHERE source_id = 'msg:' || $id || ':2'";
            staleFts.Parameters.AddWithValue("$id", sessionId);
            await staleFts.ExecuteNonQueryAsync(ct);
        }

        await using (var staleTrigger = connection.CreateCommand())
        {
            staleTrigger.CommandText = """
                DROP TRIGGER session_search_message_insert;
                CREATE TRIGGER session_search_message_insert AFTER INSERT ON messages BEGIN SELECT 1; END;
                PRAGMA user_version = 28;
                """;
            await staleTrigger.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task<long> ReadUserVersionAsync()
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "forge.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }
}
