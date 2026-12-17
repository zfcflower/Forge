using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>Retrieval contracts that cross the loop, session store, turn ledger and artifact store.</summary>
public sealed class ContextRetrievalRegressionTests : IDisposable
{
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UnixEpoch;

    private readonly string directory = TempDirectories.Create("forge-context-retrieval-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Read_session_turns_returns_the_same_complete_entries_without_spilling_them()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var artifacts = NewArtifacts();
        var session = await CreateSessionAsync(sessions, "read context");
        await SeedTurnAsync(ledger, session.Id, 1, "first task", "first answer", 7, 9);
        await SeedTurnAsync(ledger, session.Id, 2, "second task", "second answer", 10, 12);
        var provider = new ScriptedProvider(index => index == 1
            ? Calls("read-context", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1,"toTurn":2}""")
            : Says("done"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = sessions,
            TurnLedger = ledger,
            Artifacts = artifacts,
            Options = new AgentOptions { Budget = OutputBudget.Create(4_000, OutputBudget.DefaultPreviewChars) },
        });

        await RunTurnAsync(host, host.CreateRoot(session.Id, directory), "read both turns");

        var result = ToolResultFor(provider.Requests[1], "read-context");
        Assert.Equal(
            "first task\n\nfirst answer\n\n{\"turn\":1,\"seq\":\"7-9\"}\n\n"
            + "second task\n\nsecond answer\n\n{\"turn\":2,\"seq\":\"10-12\"}\n\n",
            result.Content);
        Assert.False(SpillNote.TryParse(result.Content, out _, out _));
    }

    [Fact]
    public async Task A_folded_turn_is_read_back_whole_once_the_block_stands_in_for_it()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var artifacts = NewArtifacts();
        var session = await CreateSessionAsync(sessions, "folded read back");
        await SeedTurnAsync(ledger, session.Id, 1, "folded task", "folded answer", 7, 9);
        await SeedTurnAsync(ledger, session.Id, 2, "kept task", "kept answer", 10, 12);
        await ledger.MarkFoldedAsync(session.Id, 1, TestContext.Current.CancellationToken);

        var provider = new ScriptedProvider(index => index == 1
            ? Calls("fold-read", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1,"toTurn":1}""")
            : Says("done"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = sessions,
            TurnLedger = ledger,
            Artifacts = artifacts,
            Options = new AgentOptions { Budget = OutputBudget.Create(4_000, OutputBudget.DefaultPreviewChars) },
        });

        await RunTurnAsync(host, host.CreateRoot(session.Id, directory), "read the folded turn back");

        // The first request carries the block that stands in for turn 1, and says its body is gone: the pointer is the only way
        // back, so a model that follows it has to reach the entry itself, not a second receipt.
        var first = provider.Requests[0].Messages;
        Assert.Contains(first, message => FlatText(message).Contains("[--- compacted: turns 1–1", StringComparison.Ordinal));
        Assert.Contains(first, message => FlatText(message).Contains("body not in context", StringComparison.Ordinal));
        var result = ToolResultFor(provider.Requests[1], "fold-read");
        Assert.Equal("folded task\n\nfolded answer\n\n{\"turn\":1,\"seq\":\"7-9\"}\n\n", result.Content);
        Assert.False(SpillNote.TryParse(result.Content, out _, out _));
    }

    [Fact]
    public async Task Context_and_history_reads_stop_on_item_boundaries_and_point_forward()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var session = await CreateSessionAsync(sessions, "page reads");
        var firstSeq = await AppendAsync(sessions, session.Id, MessageRole.User, "first history message");
        var secondSeq = await AppendAsync(sessions, session.Id, MessageRole.Assistant, "second history message");
        var thirdSeq = await AppendAsync(sessions, session.Id, MessageRole.User, "late-history-" + new string('h', 1_200));
        await SeedTurnAsync(ledger, session.Id, 1, "task one", "answer one", firstSeq, firstSeq);
        await SeedTurnAsync(ledger, session.Id, 2, "task two", "answer two", secondSeq, secondSeq);
        await SeedTurnAsync(ledger, session.Id, 3, "late-context-task", new string('c', 1_200), thirdSeq, thirdSeq);

        var context = await new ReadSessionTool(null, ledger, budgetChars: 800).InvokeAsync(
            new ToolCall("context-page", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1,"toTurn":3}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);
        var history = await new ReadSessionTool(sessions, ledger, budgetChars: 800).InvokeAsync(
            new ToolCall("history-page", ReadSessionTool.Name, """{"fromSeq":1,"toSeq":3}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);

        Assert.False(context.IsError);
        Assert.Equal(
            "task one\n\nanswer one\n\n{\"turn\":1,\"seq\":\"1-1\"}\n\n"
            + "task two\n\nanswer two\n\n{\"turn\":2,\"seq\":\"2-2\"}\n\n"
            + "\n[--- next: read_session {\"scope\":\"turns\",\"fromTurn\":3,\"toTurn\":3} ---]",
            context.Content);
        Assert.DoesNotContain("late-context-task", context.Content, StringComparison.Ordinal);

        Assert.False(history.IsError);
        Assert.Equal(
            "#1 turn 1 user: first history message\n\n"
            + "#2 turn 2 assistant: second history message\n\n"
            + "\n[--- next: read_session {\"scope\":\"messages\",\"fromSeq\":3,\"toSeq\":3} ---]",
            history.Content);
        Assert.DoesNotContain("late-history-", history.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_history_refuses_an_inverted_range_instead_of_answering_empty()
    {
        var sessions = TempDirectories.Sessions(directory);
        var session = await CreateSessionAsync(sessions, "inverted range");
        await AppendAsync(sessions, session.Id, MessageRole.User, "one");
        await AppendAsync(sessions, session.Id, MessageRole.Assistant, "two");
        var tool = new ReadSessionTool(sessions, null, budgetChars: 16_000);
        var context = new ToolContext(session.Id, directory);

        var inverted = await tool.InvokeAsync(
            new ToolCall("inverted", ReadSessionTool.Name, """{"fromSeq":2,"toSeq":1}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.True(inverted.IsError);
        Assert.Equal("read_session needs a 'toSeq' at or after 'fromSeq'.", inverted.Content);

        // A negative toSeq is the same mistake, and it must not reach the store as an empty range either.
        var negative = await tool.InvokeAsync(
            new ToolCall("negative", ReadSessionTool.Name, """{"fromSeq":2,"toSeq":-1}"""),
            context,
            TestContext.Current.CancellationToken);
        Assert.Equal(inverted.Content, negative.Content);
    }

    [Fact]
    public async Task A_single_oversized_history_message_is_returned_whole_then_spilled_with_a_working_artifact_receipt()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var artifacts = NewArtifacts();
        var session = await CreateSessionAsync(sessions, "oversized history");
        var body = "whole-message-" + new string('x', 8_000);
        var seq = await AppendAsync(sessions, session.Id, MessageRole.User, body);
        await SeedTurnAsync(ledger, session.Id, 7, "stored task", "stored answer", seq, seq);
        var fullHistoryResult = $"#1 turn 7 user: {body}\n\n";
        var provider = new ScriptedProvider(index => index == 1
            ? Calls("history-call", ReadSessionTool.Name, """{"fromSeq":1,"toSeq":1}""")
            : Says("done"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = sessions,
            TurnLedger = ledger,
            Artifacts = artifacts,
            Options = new AgentOptions { Budget = OutputBudget.Create(4_000, 80) },
        });

        await RunTurnAsync(host, host.CreateRoot(session.Id, directory), "read the oversized message");

        var spill = ToolResultFor(provider.Requests[1], "history-call");
        Assert.True(SpillNote.TryParse(spill.Content, out var artifactId, out var storedChars));
        Assert.Equal(fullHistoryResult.Length, storedChars);
        Assert.EndsWith(
            $"next: read_artifact {{\"artifactId\":\"{artifactId}\",\"offset\":1}} ---]",
            spill.Content,
            StringComparison.Ordinal);

        var readback = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
            new ToolCall("artifact-call", ReadArtifactTool.Name, $$"""{"artifactId":"{{artifactId}}"}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);
        Assert.False(readback.IsError);
        Assert.Equal(
            $"[--- artifact '{artifactId}' · 2 lines · {Encoding.UTF8.GetByteCount(fullHistoryResult).ToString("N0", CultureInfo.InvariantCulture)} bytes ---]\n\n"
            + $"1→{fullHistoryResult.TrimEnd('\n')}\n2→\n",
            readback.Content);
    }

    [Fact]
    public async Task An_entry_over_the_reader_cap_is_spilled_even_when_the_user_threshold_is_higher()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var artifacts = NewArtifacts();
        var session = await CreateSessionAsync(sessions, "cap over threshold");
        var answer = "whole-entry-" + new string('y', 210_000);
        await SeedTurnAsync(ledger, session.Id, 1, "task", answer, 1, 1);
        var provider = new ScriptedProvider(index => index == 1
            ? Calls("context-call", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1,"toTurn":1}""")
            : Says("done"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = sessions,
            TurnLedger = ledger,
            Artifacts = artifacts,
            Options = new AgentOptions { Budget = OutputBudget.Create(256_000, 80) },
        });

        await RunTurnAsync(host, host.CreateRoot(session.Id, directory), "read the oversized entry");

        // 210,000 characters is under the user's 256,000 threshold but over the reader's 200,000 hard cap: one entry that
        // cannot be paged must still reach the artifact, or the hard cap is a lie at that setting.
        var spill = ToolResultFor(provider.Requests[1], "context-call");
        Assert.True(SpillNote.TryParse(spill.Content, out _, out var storedChars));
        Assert.Equal(("task\n\n" + answer + "\n\n{\"turn\":1,\"seq\":\"1-1\"}\n\n").Length, storedChars);
    }

    [Fact]
    public async Task A_preview_above_the_reader_cap_is_clamped_so_the_spill_still_shrinks()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var artifacts = NewArtifacts();
        var session = await CreateSessionAsync(sessions, "cap over preview");
        var answer = "whole-entry-" + new string('z', 210_000);
        await SeedTurnAsync(ledger, session.Id, 1, "task", answer, 1, 1);
        var provider = new ScriptedProvider(index => index == 1
            ? Calls("context-call", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1,"toTurn":1}""")
            : Says("done"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = sessions,
            TurnLedger = ledger,
            Artifacts = artifacts,
            Options = new AgentOptions { Budget = OutputBudget.Create(256_000, 220_000) },
        });

        await RunTurnAsync(host, host.CreateRoot(session.Id, directory), "read the oversized entry");

        // The user asked for a 220k preview; the 200k reader cap wins, so the spill keeps at most half of it inline and the
        // answer shrinks instead of growing.
        var spill = ToolResultFor(provider.Requests[1], "context-call");
        Assert.True(SpillNote.TryParse(spill.Content, out _, out var storedChars));
        var full = "task\n\n" + answer + "\n\n{\"turn\":1,\"seq\":\"1-1\"}\n\n";
        Assert.Equal(full.Length, storedChars);
        Assert.True(spill.Content.Length < full.Length / 2 + 1_000, $"the spilled answer was {spill.Content.Length} of {full.Length} characters");
    }

    [Fact]
    public async Task An_artifact_from_another_session_is_indistinguishable_from_a_missing_artifact()
    {
        var artifacts = NewArtifacts();
        var written = await artifacts.PutAsync(
            "session-a",
            "dump",
            Encoding.UTF8.GetBytes("private session output"),
            TestContext.Current.CancellationToken);

        var result = await new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars).InvokeAsync(
            new ToolCall("foreign-artifact", ReadArtifactTool.Name, $$"""{"artifactId":"{{written.Id}}"}"""),
            new ToolContext("session-b", directory),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal($"No artifact '{written.Id}' exists.", result.Content);
    }

    [Fact]
    public async Task Search_session_turns_formats_the_hit_with_its_turn_and_sequence_range()
    {
        var ledger = NewLedger();
        await SeedTurnAsync(ledger, "search-session", 3, string.Empty, "the xylophone case is closed", 7, 9);

        var result = await new SearchSessionTool(null, ledger).InvokeAsync(
            new ToolCall("search", SearchSessionTool.Name, """{"query":"xylophone","scope":"turns"}"""),
            new ToolContext("search-session", directory),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("turn 3 · seq 7-9 · 0.00: the [xylophone] case is closed\n", result.Content);
    }

    [Fact]
    public async Task The_wrong_scopes_lower_bound_is_refused_with_the_scope_that_takes_it()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var tool = new ReadSessionTool(sessions, ledger, budgetChars: 16_000);

        // A model that kept the other half's argument name is told which scope owns the number it passed, instead of
        // "requires a 'fromSeq'" against an argument it did see in the schema.
        var asMessages = await tool.InvokeAsync(
            new ToolCall("messages", ReadSessionTool.Name, """{"fromTurn":1}"""),
            new ToolContext("scope-hint", directory),
            TestContext.Current.CancellationToken);
        Assert.True(asMessages.IsError);
        Assert.Equal(
            "read_session with scope 'messages' takes 'fromSeq'; 'fromTurn' is the turns scope's lower bound - pass `scope: \"turns\"` for that one.",
            asMessages.Content);

        var asTurns = await tool.InvokeAsync(
            new ToolCall("turns", ReadSessionTool.Name, """{"scope":"turns","fromSeq":1}"""),
            new ToolContext("scope-hint", directory),
            TestContext.Current.CancellationToken);
        Assert.True(asTurns.IsError);
        Assert.Equal(
            "read_session with scope 'turns' takes 'fromTurn'; 'fromSeq' is the messages scope's lower bound - pass `scope: \"messages\"` for that one.",
            asTurns.Content);
    }


    [Fact]
    public async Task Read_session_messages_includes_the_owning_turn_only_when_a_ledger_is_available()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var session = await CreateSessionAsync(sessions, "history turn label");
        var seq = await AppendAsync(sessions, session.Id, MessageRole.User, "message in the ledger turn");
        await SeedTurnAsync(ledger, session.Id, 42, "task", "answer", seq, seq);

        var withLedger = await new ReadSessionTool(sessions, ledger, budgetChars: 16_000).InvokeAsync(
            new ToolCall("with-ledger", ReadSessionTool.Name, $$"""{"fromSeq":{{seq}},"toSeq":{{seq}}}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);
        var withoutLedger = await new ReadSessionTool(sessions, null, budgetChars: 16_000).InvokeAsync(
            new ToolCall("without-ledger", ReadSessionTool.Name, $$"""{"fromSeq":{{seq}},"toSeq":{{seq}}}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);

        Assert.False(withLedger.IsError);
        Assert.Equal($"#1 turn 42 user: message in the ledger turn\n\n", withLedger.Content);
        Assert.False(withoutLedger.IsError);
        Assert.Equal($"#1 user: message in the ledger turn\n\n", withoutLedger.Content);
    }

    [Fact]
    public async Task Read_and_search_session_messages_omit_internal_thinking_blocks()
    {
        var sessions = TempDirectories.Sessions(directory);
        var session = await CreateSessionAsync(sessions, "thinking excluded");
        var message = new ChatMessage(
            MessageRole.Assistant,
            [
                new ThinkingBlock("internal secret chain of thought"),
                new TextBlock("visible assistant conclusion"),
            ]);
        var seq = await sessions.AppendAsync(session.Id, message, null, TestContext.Current.CancellationToken);

        var readResult = await new ReadSessionTool(sessions, null, budgetChars: 16_000).InvokeAsync(
            new ToolCall("read-msg", ReadSessionTool.Name, $$"""{"fromSeq":{{seq}},"toSeq":{{seq}}}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);

        Assert.False(readResult.IsError, readResult.Content);
        Assert.Contains("visible assistant conclusion", readResult.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("internal secret chain of thought", readResult.Content, StringComparison.Ordinal);

        var searchTool = new SearchSessionTool(sessions, null);
        var visibleHit = await searchTool.InvokeAsync(
            new ToolCall("search-visible", SearchSessionTool.Name, """{"query":"conclusion"}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);
        var thinkingMiss = await searchTool.InvokeAsync(
            new ToolCall("search-thinking", SearchSessionTool.Name, """{"query":"secret"}"""),
            new ToolContext(session.Id, directory),
            TestContext.Current.CancellationToken);

        Assert.False(visibleHit.IsError, visibleHit.Content);
        Assert.Contains("visible assistant [conclusion]", visibleHit.Content, StringComparison.Ordinal);
        Assert.False(thinkingMiss.IsError, thinkingMiss.Content);
        Assert.DoesNotContain("internal secret chain of thought", thinkingMiss.Content, StringComparison.Ordinal);
        Assert.Contains("No stored message matches 'secret'.", thinkingMiss.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sub_agent_keeps_every_retrieval_tool_its_allow_list_does_not_name()
    {
        var sessions = TempDirectories.Sessions(directory);
        var ledger = NewLedger();
        var artifacts = NewArtifacts();
        _ = await CreateSessionAsync(sessions, "scoped tools");
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new ScriptedProvider(_ => Says("done")),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = sessions,
            TurnLedger = ledger,
            Artifacts = artifacts,
        });

        // A kind's list says what its work needs, not what reaching its own past needs: a resumable sub-agent has to find a turn
        // or a message whose range it was never handed, so the search tools ride along with the three the loop points at.
        var kind = new AgentDefinition("Scoped", "names one tool", string.Empty, new ModelSettings("test-model"), ["read"]);
        var selected = host.SelectTools(kind, depth: 1, isUserSession: false).Definitions
            .Select(static definition => definition.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains(ReadArtifactTool.Name, selected);
        Assert.Contains(ReadSessionTool.Name, selected);
        Assert.Contains(SearchSessionTool.Name, selected);

        // A model-spawned child keeps the same retrieval set at every depth: it can be resumed across turns and has to find
        // ranges it was not handed, and the no-grandchild rule does not take that away.
        var deepest = host.SelectTools(kind, depth: 2, isUserSession: false).Definitions
            .Select(static definition => definition.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains(ReadArtifactTool.Name, deepest);
        Assert.Contains(ReadSessionTool.Name, deepest);
        Assert.Contains(SearchSessionTool.Name, deepest);

        // A kind that names a search tool itself keeps it at every depth too.
        var naming = new AgentDefinition("Naming", "names a search", string.Empty, new ModelSettings("test-model"), ["read", SearchSessionTool.Name]);
        Assert.Contains(
            SearchSessionTool.Name,
            host.SelectTools(naming, depth: 2, isUserSession: false).Definitions.Select(static definition => definition.Name));

        // Only a session's top agent delegates: the root (depth 0) and a user-driven agent session (depth 1), each within the
        // structural depth cap; a model-spawned child at any depth never does. The branch and the request that reaches the model
        // share this one predicate, so its boundary is asserted here too.
        Assert.True(AgentHost.CanSpawnSubAgent(depth: 0, isUserSession: false, maxSubAgentDepth: 2));
        Assert.False(AgentHost.CanSpawnSubAgent(depth: 1, isUserSession: false, maxSubAgentDepth: 2));
        Assert.True(AgentHost.CanSpawnSubAgent(depth: 1, isUserSession: true, maxSubAgentDepth: 2));
        Assert.False(AgentHost.CanSpawnSubAgent(depth: 2, isUserSession: true, maxSubAgentDepth: 2));

        // The delegation and control tools follow the same predicate: the root (depth 0) and a user-driven agent session
        // (depth 1) hold spawn_agent/steer/followup/stop; a model-spawned child holds none of them at any depth.
        var rootTools = host.SelectTools(null, depth: 0, isUserSession: false).Definitions
            .Select(static definition => definition.Name).ToHashSet(StringComparer.Ordinal);
        var userTools = host.SelectTools(kind, depth: 1, isUserSession: true).Definitions
            .Select(static definition => definition.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in SubAgentTools.Names)
        {
            Assert.Contains(name, rootTools);
            Assert.Contains(name, userTools);
            Assert.DoesNotContain(name, selected);
            Assert.DoesNotContain(name, deepest);
        }
    }

    [Fact]
    public async Task Reading_the_tail_names_the_previous_page_positively()
    {
        var artifacts = NewArtifacts();
        var body = string.Join(Environment.NewLine, Enumerable.Range(1, 30).Select(line => $"line {line}"));
        var info = await artifacts.PutAsync("session", "find-agent", Encoding.UTF8.GetBytes(body), TestContext.Current.CancellationToken);
        var reader = new ReadArtifactTool(artifacts, OutputBudget.DefaultInlineChars);

        var tail = await reader.InvokeAsync(
            new ToolCall("call", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":-10}"""),
            new ToolContext("session", directory),
            TestContext.Current.CancellationToken);

        Assert.False(tail.IsError, tail.Content);
        Assert.EndsWith(
            $" · the artifact ends here · previous: read_artifact {{\"artifactId\":\"{info.Id}\",\"offset\":11}} ---]",
            tail.Content,
            StringComparison.Ordinal);

        var middle = await reader.InvokeAsync(
            new ToolCall("call", ReadArtifactTool.Name, $$"""{"artifactId":"{{info.Id}}","offset":21,"limit":5}"""),
            new ToolContext("session", directory),
            TestContext.Current.CancellationToken);

        Assert.False(middle.IsError, middle.Content);
        Assert.EndsWith(
            $"[--- truncated · shown lines 21–25 of 30 · next: read_artifact {{\"artifactId\":\"{info.Id}\",\"offset\":26}} · previous: read_artifact {{\"artifactId\":\"{info.Id}\",\"offset\":16}} ---]",
            middle.Content,
            StringComparison.Ordinal);
    }

    private SqliteTurnLedgerStore NewLedger() =>
        TempDirectories.Own(directory, new SqliteTurnLedgerStore(directory));

    private FileArtifactStore NewArtifacts() =>
        TempDirectories.Own(directory, FileArtifactStore.ForDataDirectory(directory));

    private async Task<SessionInfo> CreateSessionAsync(SqliteSessionStore store, string title) =>
        await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, title), TestContext.Current.CancellationToken);

    private static Task<long> AppendAsync(SqliteSessionStore store, string sessionId, MessageRole role, string text) =>
        store.AppendAsync(sessionId, new ChatMessage(role, [new TextBlock(text)]), null, TestContext.Current.CancellationToken);

    [Fact]
    public async Task All_generated_retrieval_pointers_match_tool_schemas_and_execute_cleanly()
    {
        var sessions = TempDirectories.Sessions(directory);
        var session = await CreateSessionAsync(sessions, "pointer schema consistency");
        var ledger = TempDirectories.Own(directory, new SqliteTurnLedgerStore(directory));
        await using var artifacts = NewArtifacts();

        // Seed 5 turns with messages seq 1..10 so every generated turn and seq pointer resolves real data.
        for (var turn = 1; turn <= 5; turn++)
        {
            var u = await AppendAsync(sessions, session.Id, MessageRole.User, $"task {turn} " + new string('a', 120));
            var a = await AppendAsync(sessions, session.Id, MessageRole.Assistant, $"answer {turn} " + new string('b', 120));
            await SeedTurnAsync(ledger, session.Id, turn, $"task {turn}", $"answer {turn}", u, a);
        }

        var artifactContent = string.Join('\n', Enumerable.Range(1, 500).Select(static i => $"line {i}: sample artifact text"));
        var savedArtifact = await artifacts.PutAsync(
            session.Id,
            "big-tool",
            System.Text.Encoding.UTF8.GetBytes(artifactContent),
            TestContext.Current.CancellationToken);

        var readSessionTool = new ReadSessionTool(sessions, ledger, budgetChars: 280);
        var readArtifactTool = new ReadArtifactTool(artifacts, windowChars: 4_000);
        var context = new ToolContext(session.Id, directory);

        // Collect every generated pointer text across all emission sites.
        var entries = await ledger.ListRangeAsync(session.Id, 1, 2, 10, TestContext.Current.CancellationToken);
        var foldText = ManagedContext.RenderFold(entries);

        var bigToolResult = new string('x', 5_000);
        var bigToolArgs = $$"""{"payload":"{{new string('y', 5_000)}}"}""";
        var elisionHistory = new List<AgentMessage>
        {
            new(ChatMessage.User("open"), 1),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "dump", bigToolArgs)]), 2),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", bigToolResult)]), 3),
            new(new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "dump", "{}")]), 4),
            new(new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c2", "kept")]), 5),
        };
        var elidedResultHistory = TurnResultElision.Apply(elisionHistory, firstInFlight: 0, keep: 1, out _)!;
        var collapsedHistory = TurnResultElision.Collapse(elisionHistory, firstInFlight: 0, keep: 1, null, out _, out _)!;

        var spillText = SpillNote.Render(savedArtifact.Id, 200, 200, artifactContent.Length, 500, -400);
        var turnsPage = await readSessionTool.InvokeAsync(
            new ToolCall("p1", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1,"toTurn":5}"""),
            context,
            TestContext.Current.CancellationToken);
        var messagesPage = await readSessionTool.InvokeAsync(
            new ToolCall("p2", ReadSessionTool.Name, """{"scope":"messages","fromSeq":1,"toSeq":10}"""),
            context,
            TestContext.Current.CancellationToken);
        var childReport = SessionReplies.BuildChildReport(
            "Worker",
            "Worker-1",
            SessionReplyStatus.Completed,
            reason: null,
            report: new string('r', 5_000),
            promptSeq: 2,
            artifactId: savedArtifact.Id);

        using var inputNoteDoc = System.Text.Json.JsonDocument.Parse(Assert.IsType<ToolCallBlock>(elidedResultHistory[1].Message.Content[0]).ArgumentsJson);
        var inputNoteText = inputNoteDoc.RootElement.GetProperty("moved_out_of_context").GetString()!;
        var sources = new (string Name, string Text, bool RequireExplicitScope)[]
        {
            ("Legend", ManagedContext.Legend, true),
            ("RenderFold", foldText, true),
            ("Elision.ResultNote", Assert.IsType<ToolResultBlock>(elidedResultHistory[2].Message.Content[0]).Content, true),
            ("Elision.InputNote", inputNoteText, true),
            ("Elision.Collapse", FlatText(collapsedHistory[1].Message), true),
            ("SpillNote", spillText, true),
            ("ReadSession.TurnsNext", turnsPage.Content, true),
            ("ReadSession.MessagesNext", messagesPage.Content, true),
            ("SessionReplies.ChildReport", childReport, true),
        };

        using var sessionSchema = System.Text.Json.JsonDocument.Parse(readSessionTool.Definition.InputSchemaJson);
        using var artifactSchema = System.Text.Json.JsonDocument.Parse(readArtifactTool.Definition.InputSchemaJson);

        var totalChecked = 0;
        foreach (var (sourceName, text, requireScope) in sources)
        {
            var calls = ExtractToolCalls(text);
            Assert.NotEmpty(calls);
            foreach (var (toolName, argsJson) in calls)
            {
                totalChecked++;
                using var parsed = System.Text.Json.JsonDocument.Parse(argsJson);
                if (toolName == ReadSessionTool.Name)
                {
                    ValidateAgainstSchema(sourceName, toolName, parsed.RootElement, sessionSchema.RootElement);
                    if (requireScope)
                    {
                        Assert.True(
                            parsed.RootElement.TryGetProperty("scope", out var scopeProp) && scopeProp.ValueKind == System.Text.Json.JsonValueKind.String,
                            $"{sourceName}: missing explicit 'scope' in {argsJson}");
                    }

                    var result = await readSessionTool.InvokeAsync(
                        new ToolCall("exec-" + totalChecked, ReadSessionTool.Name, argsJson),
                        context,
                        TestContext.Current.CancellationToken);
                    Assert.False(result.IsError, $"{sourceName} failed to execute {argsJson}: {result.Content}");
                }
                else
                {
                    Assert.Equal(ReadArtifactTool.Name, toolName);
                    ValidateAgainstSchema(sourceName, toolName, parsed.RootElement, artifactSchema.RootElement);
                    var result = await readArtifactTool.InvokeAsync(
                        new ToolCall("exec-" + totalChecked, ReadArtifactTool.Name, argsJson),
                        context,
                        TestContext.Current.CancellationToken);
                    Assert.False(result.IsError, $"{sourceName} failed to execute {argsJson}: {result.Content}");
                }
            }
        }

        Assert.True(totalChecked >= 10, $"Expected at least 10 pointers across all sources, got {totalChecked}.");
    }

    private static List<(string Tool, string ArgsJson)> ExtractToolCalls(string text)
    {
        var found = new List<(string Tool, string ArgsJson)>();
        ReadOnlySpan<string> toolNames = [ReadSessionTool.Name, ReadArtifactTool.Name];
        foreach (var tool in toolNames)
        {
            var prefix = tool + " {";
            var index = 0;
            while ((index = text.IndexOf(prefix, index, StringComparison.Ordinal)) >= 0)
            {
                var start = index + tool.Length + 1;
                var depth = 0;
                var inString = false;
                var escaped = false;
                var end = -1;
                for (var pos = start; pos < text.Length; pos++)
                {
                    var ch = text[pos];
                    if (inString)
                    {
                        if (escaped)
                        {
                            escaped = false;
                        }
                        else if (ch == '\\')
                        {
                            escaped = true;
                        }
                        else if (ch == '"')
                        {
                            inString = false;
                        }

                        continue;
                    }

                    if (ch == '"')
                    {
                        inString = true;
                    }
                    else if (ch == '{')
                    {
                        depth++;
                    }
                    else if (ch == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            end = pos;
                            break;
                        }
                    }
                }

                Assert.True(end > start, $"Unclosed JSON in {tool} pointer: {text[index..]}");
                found.Add((tool, text[start..(end + 1)]));
                index = end + 1;
            }
        }

        return found;
    }

    private static void ValidateAgainstSchema(
        string sourceName,
        string toolName,
        System.Text.Json.JsonElement args,
        System.Text.Json.JsonElement schema)
    {
        Assert.Equal(System.Text.Json.JsonValueKind.Object, args.ValueKind);
        var props = schema.GetProperty("properties");
        var forbidExtra = schema.TryGetProperty("additionalProperties", out var addProps)
            && addProps.ValueKind == System.Text.Json.JsonValueKind.False;

        if (schema.TryGetProperty("required", out var reqArray))
        {
            foreach (var req in reqArray.EnumerateArray())
            {
                var reqName = req.GetString()!;
                Assert.True(args.TryGetProperty(reqName, out _), $"{sourceName} ({toolName}): missing required '{reqName}' in {args}");
            }
        }

        foreach (var prop in args.EnumerateObject())
        {
            if (!props.TryGetProperty(prop.Name, out var propSchema))
            {
                Assert.False(forbidExtra, $"{sourceName} ({toolName}): unknown property '{prop.Name}' in {args}");
                continue;
            }

            var expectedType = propSchema.GetProperty("type").GetString();
            switch (expectedType)
            {
                case "string":
                    Assert.Equal(System.Text.Json.JsonValueKind.String, prop.Value.ValueKind);
                    if (propSchema.TryGetProperty("enum", out var enumArray))
                    {
                        var actual = prop.Value.GetString();
                        Assert.Contains(enumArray.EnumerateArray().Select(static e => e.GetString()), v => v == actual);
                    }

                    break;
                case "integer":
                    Assert.Equal(System.Text.Json.JsonValueKind.Number, prop.Value.ValueKind);
                    Assert.True(prop.Value.TryGetInt64(out var intVal), $"{sourceName} ({toolName}): '{prop.Name}' is not an integer");
                    if (propSchema.TryGetProperty("minimum", out var minProp))
                    {
                        Assert.True(intVal >= minProp.GetInt64(), $"{sourceName} ({toolName}): '{prop.Name}' ({intVal}) < minimum");
                    }

                    break;
            }
        }
    }

    private static async Task SeedTurnAsync(
        ITurnLedgerStore ledger,
        string sessionId,
        long turn,
        string task,
        string answer,
        long fromSeq,
        long toSeq)
    {
        var opened = new TurnLedgerBegin(sessionId, turn, task, "test", "test-model", "Root", 0, fromSeq, StartedAt);
        await ledger.BeginAsync(opened, TestContext.Current.CancellationToken);
        await ledger.CompleteAsync(
            new TurnLedgerCompletion(
                sessionId,
                turn,
                TurnLedgerStatus.Settled,
                answer,
                new TurnEvidence([], [], [], [], fromSeq, toSeq),
                toSeq,
                StartedAt.AddSeconds(1)),
            TestContext.Current.CancellationToken);
    }

    private static ChatMessage Calls(string id, string name, string arguments) =>
        new(MessageRole.Assistant, [new ToolCallBlock(id, name, arguments)]);

    private static string FlatText(ChatMessage message) =>
        string.Join('\n', message.Content.OfType<TextBlock>().Select(static block => block.Text));

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private static ToolResultBlock ToolResultFor(ChatRequest request, string callId) =>
        Assert.Single(
            request.Messages.SelectMany(static message => message.Content.OfType<ToolResultBlock>()),
            block => block.CallId == callId);

    private static async Task RunTurnAsync(AgentHost host, AgentInstance root, string task)
    {
        await foreach (var _ in host.RunAsync(root, task, TestContext.Current.CancellationToken))
        {
        }
    }

    private sealed class ScriptedProvider(Func<int, ChatMessage> response) : IChatProvider
    {
        private int calls;

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var message = response(Interlocked.Increment(ref calls));
            foreach (var text in message.Content.OfType<TextBlock>())
            {
                yield return new TextDelta(text.Text);
            }

            var stop = message.Content.OfType<ToolCallBlock>().Any() ? StopReason.ToolUse : StopReason.EndTurn;
            yield return new MessageCompleted(message, TokenUsage.Empty, stop);
        }
    }
}