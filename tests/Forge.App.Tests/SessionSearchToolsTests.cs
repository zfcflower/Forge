using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// OpenCode's session_search/session_read tools: cross-session SQLite FTS over titles, user/assistant text and completed
/// compaction summaries, listing/paging filters, and cursor-based transcript reads.
/// </summary>
public sealed class SessionSearchToolsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-session-search-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Search_matches_titles_messages_and_compaction_summaries_across_sessions()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var otherDirectory = Path.Combine(directory, "other");
        Directory.CreateDirectory(otherDirectory);
        var first = await store.CreateSessionAsync(directory, "Walrus notes", CancellationToken.None);
        var second = await store.CreateSessionAsync(otherDirectory, "Other session", CancellationToken.None);
        await store.AppendAsync(first.Id, ChatMessage.User("We decided on compact walrus layout"), null, CancellationToken.None);
        await store.AppendAsync(first.Id, ChatMessage.Assistant("regular answer"), null, CancellationToken.None);
        var firstUserId = await ExternalIdAtAsync(store, first.Id, 1, CancellationToken.None);
        await store.AppendAsync(second.Id, ChatMessage.User("unrelated"), null, CancellationToken.None);
        await store.AppendAsync(second.Id, ChatMessage.Assistant("the final decision was walrus"), null, CancellationToken.None);
        var compaction = await store.AppendCompactionAsync(
            second.Id,
            new CompactionRecord(second.Id, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
            CancellationToken.None);
        await store.UpdateCompactionAsync(
            new CompactionRecord(second.Id, compaction, CompactionStatus.Completed, CompactionReason.Auto, "## Objective\n- ship walrus feature"),
            CancellationToken.None);

        var result = await store.SearchSessionsAsync(
            new SessionSearchQuery("walrus", ProjectId: null, Subagents: true, Limit: 5),
            CancellationToken.None);

        Assert.NotNull(result.Results);
        Assert.Equal(2, result.Results!.Count);
        Assert.Contains(result.Results, entry => entry.Session.Id == first.Id);
        Assert.Contains(result.Results, entry => entry.Session.Id == second.Id);
        var secondHit = result.Results.Single(entry => entry.Session.Id == second.Id);
        Assert.Equal(secondHit.Matches.Select(static match => match.Type).OrderBy(static type => type), ["assistant", "compaction"]);
        Assert.Contains(secondHit.Matches, match => match.Type == "compaction" && match.MessageId == SessionMessageIds.ForCompaction(compaction));
        Assert.Contains(secondHit.Matches, match =>
            match.Type == "compaction" && match.Text.Contains("ship walrus feature", StringComparison.Ordinal));

        var scoped = await store.SearchSessionsAsync(
            new SessionSearchQuery("walrus", SessionId: first.Id),
            CancellationToken.None);
        var only = Assert.Single(scoped.Results!);
        Assert.Equal(first.Id, only.Session.Id);
        Assert.Contains(only.Matches, static match => match.Type == "title" && match.MessageId is null);
        Assert.Contains(only.Matches, match => match.Type == "user" && match.MessageId == firstUserId);
        Assert.StartsWith("msg_", firstUserId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listing_pages_filters_directory_and_subagents()
    {
        Directory.CreateDirectory(directory);
        var subDirectory = Path.Combine(directory, "sub");
        Directory.CreateDirectory(subDirectory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "root", CancellationToken.None);
        var child = await store.CreateAsync(
            new SessionCreate(directory, "child") { ParentSessionId = root.Id },
            CancellationToken.None);
        var nested = await store.CreateAsync(
            new SessionCreate(subDirectory, "nested"),
            CancellationToken.None);
        var other = await store.CreateAsync(
            new SessionCreate(subDirectory, "other"),
            CancellationToken.None);

        var all = await store.SearchSessionsAsync(new SessionSearchQuery(null, Subagents: true, Limit: 2, Offset: 0), CancellationToken.None);
        Assert.NotNull(all.Sessions);
        Assert.Equal(2, all.Sessions!.Count);
        Assert.Equal(2, all.Next);
        var page = await store.SearchSessionsAsync(new SessionSearchQuery(null, Subagents: true, Limit: 2, Offset: 2), CancellationToken.None);
        Assert.Equal(2, page.Sessions!.Count);
        Assert.Null(page.Next);

        var noSubagents = await store.SearchSessionsAsync(new SessionSearchQuery(null, Subagents: false), CancellationToken.None);
        Assert.Equal(3, noSubagents.Sessions!.Count);
        Assert.Contains(noSubagents.Sessions, session => session.Id == nested.Id);
        Assert.DoesNotContain(noSubagents.Sessions, session => session.Id == child.Id);

        var dir = await store.SearchSessionsAsync(new SessionSearchQuery(null, Directory: subDirectory, Subagents: true), CancellationToken.None);
        Assert.Equal(2, dir.Sessions!.Count);
        Assert.Contains(dir.Sessions, session => session.Id == nested.Id);
        Assert.Contains(dir.Sessions, session => session.Id == other.Id);
    }

    [Fact]
    public async Task Read_pages_around_before_and_after_message_ids_and_includes_pre_compaction_history()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "read", CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("one"), null, CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.Assistant("two"), null, CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("three"), null, CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.Assistant("four"), null, CancellationToken.None);
        var compaction = await store.AppendCompactionAsync(
            session.Id,
            new CompactionRecord(session.Id, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
            CancellationToken.None);
        await store.UpdateCompactionAsync(
            new CompactionRecord(session.Id, compaction, CompactionStatus.Completed, CompactionReason.Auto, "## Objective\n- summary"),
            CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("five"), null, CancellationToken.None);
        var ids = await MessageIdsAsync(store, session.Id, CancellationToken.None);

        var around = await store.ReadSessionPageAsync(
            new SessionReadQuery(session.Id, ids[3], "around", 3, false),
            CancellationToken.None);
        Assert.NotNull(around);
        Assert.Equal([ids[2], ids[3], ids[4]], around!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[2], around.Older);
        Assert.Equal(ids[4], around.Newer);

        var before = await store.ReadSessionPageAsync(
            new SessionReadQuery(session.Id, ids[3], "before", 1, false),
            CancellationToken.None);
        Assert.Equal([ids[2]], before!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[2], before.Older);
        Assert.Equal(ids[2], before.Newer);

        var after = await store.ReadSessionPageAsync(
            new SessionReadQuery(session.Id, ids[3], "after", 2, false),
            CancellationToken.None);
        Assert.Equal([ids[4], "c5"], after!.Messages.Select(static row => row.MessageId));
        Assert.Equal(ids[4], after.Older);
        Assert.Equal("c5", after.Newer);

        var newest = await store.ReadSessionPageAsync(
            new SessionReadQuery(session.Id, null, "around", 2, false),
            CancellationToken.None);
        Assert.Equal(["c5", ids[6]], newest!.Messages.Select(static row => row.MessageId));
        Assert.Equal("c5", newest.Older);
        Assert.Null(newest.Newer);
        Assert.Equal("## Objective\n- summary", newest.Messages[0].Compaction!.Summary);
    }

    [Fact]
    public async Task Tools_return_json_and_handle_full_calls_and_errors()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "tool session", CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("question"), null, CancellationToken.None);
        var arguments = "{\"path\":\"a.cs\",\"note\":\"" + new string('x', 300) + "\"}";
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Assistant, [new TextBlock("answer"), new ToolCallBlock("c1", "read", arguments)]),
            null,
            CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "file content")]),
            null,
            CancellationToken.None);
        var firstMessageId = await ExternalIdAtAsync(store, session.Id, 1, CancellationToken.None);

        var search = new SessionSearchTool(store, store);
        var searchResult = await search.InvokeAsync(
            new ToolCall("s1", SessionSearchTool.Name, """{"query":"question","scope":"all"}"""),
            new ToolContext(session.Id, directory),
            CancellationToken.None);
        Assert.False(searchResult.IsError);
        using (var document = JsonDocument.Parse(searchResult.Content))
        {
            var hit = Assert.Single(document.RootElement.GetProperty("results").EnumerateArray());
            Assert.Equal(session.Id, hit.GetProperty("sessionID").GetString());
            Assert.Equal(firstMessageId, hit.GetProperty("matches")[0].GetProperty("messageID").GetString());
        }

        var read = new SessionReadTool(store);
        var full = await read.InvokeAsync(
            new ToolCall("r1", SessionReadTool.Name, $$"""{"messageID":"{{firstMessageId}}","direction":"after","limit":2,"full":true}"""),
            new ToolContext(session.Id, directory),
            CancellationToken.None);
        Assert.False(full.IsError);
        using (var document = JsonDocument.Parse(full.Content))
        {
            var messages = document.RootElement.GetProperty("messages");
            Assert.Equal(2, messages.GetArrayLength());
            Assert.Equal("assistant", messages[0].GetProperty("type").GetString());
            Assert.Equal("answer", messages[0].GetProperty("text").GetString());
            var call = messages[0].GetProperty("calls")[0];
            Assert.Equal("read", call.GetProperty("name").GetString());
            Assert.Equal(arguments, call.GetProperty("input").GetString());
            Assert.Equal("file content", call.GetProperty("output").GetString());
            Assert.Equal("tool", messages[1].GetProperty("type").GetString());
        }

        var missing = await read.InvokeAsync(
            new ToolCall("r2", SessionReadTool.Name, """{"sessionID":"missing"}"""),
            new ToolContext(session.Id, directory),
            CancellationToken.None);
        Assert.True(missing.IsError);
        Assert.Equal("Session not found: missing", missing.Content);

        var missingMessage = await read.InvokeAsync(
            new ToolCall("r3", SessionReadTool.Name, """{"messageID":"m99"}"""),
            new ToolContext(session.Id, directory),
            CancellationToken.None);
        Assert.True(missingMessage.IsError);
        Assert.Equal($"Message m99 not found in session {session.Id}", missingMessage.Content);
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

    [Fact]
    public async Task Search_tool_scopes_project_by_default_and_all_widens()
    {
        Directory.CreateDirectory(directory);
        var sameDirectory = Path.Combine(directory, "same");
        var otherDirectory = Path.Combine(directory, "other");
        Directory.CreateDirectory(sameDirectory);
        Directory.CreateDirectory(otherDirectory);
        await using var store = new SqliteSessionStore(directory);
        var caller = await store.CreateAsync(
            new SessionCreate(directory, "caller") { ProjectId = "project-one" },
            CancellationToken.None);
        var same = await store.CreateAsync(
            new SessionCreate(sameDirectory, "same") { ProjectId = "project-one" },
            CancellationToken.None);
        var elsewhere = await store.CreateAsync(
            new SessionCreate(otherDirectory, "elsewhere") { ProjectId = "project-two" },
            CancellationToken.None);
        await store.AppendAsync(same.Id, ChatMessage.User("needle same project"), null, CancellationToken.None);
        await store.AppendAsync(elsewhere.Id, ChatMessage.User("needle other project"), null, CancellationToken.None);
        var tool = new SessionSearchTool(store, store);

        var project = await tool.InvokeAsync(
            new ToolCall("s1", SessionSearchTool.Name, """{"query":"needle"}"""),
            new ToolContext(caller.Id, directory),
            CancellationToken.None);
        using (var document = JsonDocument.Parse(project.Content))
        {
            var ids = document.RootElement.GetProperty("results").EnumerateArray()
                .Select(static item => item.GetProperty("sessionID").GetString()).ToArray();
            Assert.Equal([same.Id], ids);
        }

        var all = await tool.InvokeAsync(
            new ToolCall("s2", SessionSearchTool.Name, """{"query":"needle","scope":"all"}"""),
            new ToolContext(caller.Id, directory),
            CancellationToken.None);
        using (var document = JsonDocument.Parse(all.Content))
        {
            var ids = document.RootElement.GetProperty("results").EnumerateArray()
                .Select(static item => item.GetProperty("sessionID").GetString()).OrderBy(static id => id).ToArray();
            Assert.Equal(new[] { elsewhere.Id, same.Id }.OrderBy(static id => id), ids);
        }
    }

    [Fact]
    public async Task Search_limit_counts_sessions_before_matches()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var noisyDirectory = Path.Combine(directory, "noisy");
        var quietDirectory = Path.Combine(directory, "quiet");
        Directory.CreateDirectory(noisyDirectory);
        Directory.CreateDirectory(quietDirectory);
        var noisy = await store.CreateSessionAsync(noisyDirectory, "noisy", CancellationToken.None);
        // More than the old 100-hit floor: truncating raw hits before grouping could return only this session.
        for (var index = 0; index < 120; index++)
        {
            await store.AppendAsync(noisy.Id, ChatMessage.User("needle"), null, CancellationToken.None);
        }

        var quiet = await store.CreateSessionAsync(quietDirectory, "quiet", CancellationToken.None);
        await store.AppendAsync(
            quiet.Id,
            ChatMessage.User("needle " + new string('w', 400)),
            null,
            CancellationToken.None);

        var result = await store.SearchSessionsAsync(new SessionSearchQuery("needle", Limit: 2), CancellationToken.None);

        Assert.Equal(2, result.Results!.Count);
        var noisyResult = Assert.Single(result.Results, entry => entry.Session.Id == noisy.Id);
        Assert.Equal(3, noisyResult.Matches.Count);
        var quietResult = Assert.Single(result.Results, entry => entry.Session.Id == quiet.Id);
        Assert.Single(quietResult.Matches);
    }

    [Fact]
    public async Task Search_snippets_find_case_folded_matches_at_their_original_offset()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "snippet", CancellationToken.None);
        // 200 Hangul syllables fold to 600 characters, so the folded match offset is far from the original one.
        var text = new string('\uD55C', 200) + " WALRUS " + new string('z', 300);
        await store.AppendAsync(session.Id, ChatMessage.User(text), null, CancellationToken.None);

        var result = await store.SearchSessionsAsync(new SessionSearchQuery("walrus", Limit: 5), CancellationToken.None);

        var match = Assert.Single(Assert.Single(result.Results!).Matches);
        Assert.Equal(
            "…" + new string('\uD55C', 119) + " WALRUS " + new string('z', 113) + "…",
            match.Text);
    }

    [Fact]
    public async Task Search_snippets_window_ascii_matches_and_collapse_whitespace()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "snippet ascii", CancellationToken.None);
        var text = new string('x', 200) + "   BETA\n\nGAMMA " + new string('y', 300);
        await store.AppendAsync(session.Id, ChatMessage.User(text), null, CancellationToken.None);

        var result = await store.SearchSessionsAsync(new SessionSearchQuery("beta gamma", Limit: 5), CancellationToken.None);

        var match = Assert.Single(Assert.Single(result.Results!).Matches);
        Assert.Equal(
            "…" + new string('x', 117) + " BETA GAMMA " + new string('y', 108) + "…",
            match.Text);
    }

    [Fact]
    public async Task Search_snippets_keep_original_offset_for_stable_non_ascii_text()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "snippet cjk", CancellationToken.None);
        var text = new string('中', 200) + " needle " + new string('z', 300);
        await store.AppendAsync(session.Id, ChatMessage.User(text), null, CancellationToken.None);

        var result = await store.SearchSessionsAsync(new SessionSearchQuery("needle", Limit: 5), CancellationToken.None);

        var match = Assert.Single(Assert.Single(result.Results!).Matches);
        Assert.Equal(
            "…" + new string('中', 119) + " needle " + new string('z', 113) + "…",
            match.Text);
    }

    [Fact]
    public async Task Search_snippets_keep_utf16_offset_for_supplementary_uppercase_matches()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "snippet astral", CancellationToken.None);
        var text = new string('中', 200) + " \U00010400 " + new string('z', 300);
        await store.AppendAsync(session.Id, ChatMessage.User(text), null, CancellationToken.None);

        var result = await store.SearchSessionsAsync(new SessionSearchQuery("\U00010428", Limit: 5), CancellationToken.None);

        var match = Assert.Single(Assert.Single(result.Results!).Matches);
        Assert.Equal(
            "…" + new string('中', 119) + " \U00010400 " + new string('z', 117) + "…",
            match.Text);
    }

    [Fact]
    public async Task Read_tool_reports_deleted_sessions_as_missing()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = await store.CreateSessionAsync(directory, "deleted", CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("gone"), null, CancellationToken.None);
        await store.SetStatusAsync(session.Id, SessionStatus.Deleted, CancellationToken.None);

        Assert.Null(await store.ReadSessionPageAsync(new SessionReadQuery(session.Id), CancellationToken.None));
        var tool = new SessionReadTool(store);
        var result = await tool.InvokeAsync(
            new ToolCall("r1", SessionReadTool.Name, JsonSerializer.Serialize(new { sessionID = session.Id })),
            new ToolContext(session.Id, directory),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal($"Session not found: {session.Id}", result.Content);
    }

    [Fact]
    public async Task Title_rename_and_purge_update_the_search_index()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var session = (await store.CreateAsync(new SessionCreate(directory, "old title"), CancellationToken.None));
        await store.RenameAsync(session.Id, "new title", CancellationToken.None);
        var found = await store.SearchSessionsAsync(new SessionSearchQuery("new"), CancellationToken.None);
        Assert.Single(found.Results!);
        var old = await store.SearchSessionsAsync(new SessionSearchQuery("old"), CancellationToken.None);
        Assert.Empty(old.Results!);

        await store.SetStatusAsync(session.Id, SessionStatus.Archived, CancellationToken.None);
        await store.PurgeAsync(session.Id, CancellationToken.None);
        var afterPurge = await store.SearchSessionsAsync(new SessionSearchQuery("new"), CancellationToken.None);
        Assert.Empty(afterPurge.Results!);
    }
    [Fact]
    public async Task Opening_a_head_v25_database_repairs_compactions_model_keys_and_search()
    {
        Directory.CreateDirectory(directory);
        await using (var store = new SqliteSessionStore(directory))
        {
            var session = await store.CreateSessionAsync(directory, "upgrade", CancellationToken.None);
            await store.AppendAsync(session.Id, ChatMessage.User("pre-upgrade message"), null, CancellationToken.None);
        }

        await using (var connection = new SqliteConnection(
                         new SqliteConnectionStringBuilder
                         {
                             DataSource = Path.Combine(directory, "forge.db"),
                             Mode = SqliteOpenMode.ReadWrite,
                             Pooling = false,
                         }.ToString()))
        {
            var ct = TestContext.Current.CancellationToken;
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER session_search_session_insert; DROP TRIGGER session_search_session_update; DROP TRIGGER session_search_session_delete; DROP TRIGGER session_search_message_insert; DROP TRIGGER session_search_message_delete; DROP TRIGGER session_search_compaction_insert; DROP TRIGGER session_search_compaction_update; DROP TRIGGER session_search_compaction_delete; DROP VIEW IF EXISTS session_search_source; DROP TABLE session_search; DROP TABLE session_search_document; DROP TABLE session_compactions; ALTER TABLE messages DROP COLUMN model_key; PRAGMA user_version = 25;";
            await command.ExecuteNonQueryAsync(ct);
        }

        SqliteConnection.ClearAllPools();
        await using var upgraded = new SqliteSessionStore(directory);
        var sessions = await upgraded.ListSessionsAsync(directory, CancellationToken.None);
        var row = Assert.Single(sessions);
        Assert.Empty(await upgraded.GetCompactionsAsync(row.Id, CancellationToken.None));
        var seq = await upgraded.AppendAsync(
            row.Id,
            ChatMessage.Assistant("after upgrade"),
            new TokenUsage(10, 2),
            CancellationToken.None,
            "\u001fmodel");
        await foreach (var message in upgraded.ReadAsync(row.Id, seq, seq, CancellationToken.None))
        {
            Assert.Equal(seq, message.Seq);
            Assert.Equal("\u001fmodel", message.ModelKey);
        }

        var found = await upgraded.SearchSessionsAsync(new SessionSearchQuery("pre-upgrade"), CancellationToken.None);
        Assert.Single(found.Results!);
    }
}
