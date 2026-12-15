using Forge.Abstractions;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.HostClient;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// P0-3R: a transcript row keeps only its facts and the drawer reads the dropped arguments / result / reasoning text back
/// from the session store for its one selected step, releasing it when the selection moves or the drawer closes. Live rows
/// bind their stored positions from <see cref="AgentAssistantPersisted"/> and <see cref="AgentToolPersisted"/>; a
/// transcript without a store keeps its text inline.
/// </summary>
public sealed class TranscriptTextOnDemandTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    private readonly string directory = TempDirectories.Create("forge-transcript-text-");

    public void Dispose() => TempDirectories.Delete(directory);

    private async Task<SqliteSessionStore> OpenStoreAsync()
    {
        Directory.CreateDirectory(directory);
        return new SqliteSessionStore(directory);
    }

    private static async Task<List<StoredMessage>> ReadAllAsync(ISessionStore store, string sessionId)
    {
        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, CancellationToken.None))
        {
            messages.Add(stored);
        }

        return messages;
    }

    private static TurnBarViewModel OnlyBar(TranscriptViewModel transcript)
    {
        var card = Assert.Single(transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>());
        return Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
    }

    [Fact]
    public async Task A_replayed_tool_row_keeps_only_facts_and_the_open_drawer_reads_its_text_from_the_store()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "text"), CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("run it"), null, CancellationToken.None);
        var arguments = """{"code":"return 42;"}""";
        await store.AppendAsync(session.Id, new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "run_code", arguments)]), null, CancellationToken.None);
        var ledger = new RunLedger();
        ledger.Add(new InnerToolCall("read", """{"path":"src/a.cs"}""", InnerCallOutcome.Ok, "1→x"));
        var resultText = "built with 1 error\n\n" + ledger.Footer();
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", resultText)]),
            null,
            CancellationToken.None);

        var messages = await ReadAllAsync(store, session.Id);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false)
        {
            MessageSource = new TranscriptMessageSource(store, session.Id),
        };
        TranscriptReplay.Apply(transcript, messages, []);
        var bar = OnlyBar(transcript);
        var row = Assert.Single(bar.Steps).Tool!;

        // Facts survive the drop; the arguments and result text do not stay on the row.
        Assert.Equal("run_code", row.Name);
        Assert.True(row.HasResult);
        Assert.True(row.HasOutputBody);
        Assert.Equal("""{"code":"return 42;"}""", row.ArgumentSummary);
        Assert.Empty(row.Arguments);
        Assert.Null(row.Result);
        Assert.True(row.NeedsDrawerText);

        bar.Select(0, 1);
        Assert.NotNull(bar.TextLoad);
        await bar.TextLoad!;

        // The drawer shows the same texts it always did: the script extracted from {"code": …} and the body without the
        // harness ledger, which the drawer lists on its own.
        Assert.Equal("return 42;", bar.ArgumentsCode);
        Assert.Equal("cs", bar.ArgumentsLanguage);
        Assert.Equal("built with 1 error", bar.OutputText);
        Assert.True(row.HasScriptCalls);
        Assert.Equal(("read", 1), (row.ScriptCallGroups.Single().Tool, row.ScriptCallGroups.Single().Count));

        // Closing the drawer releases the loaded text - the single slot belongs to the open selection only.
        bar.Close();
        Assert.Empty(row.Arguments);
        Assert.Empty(row.OutputBody);
        Assert.True(row.NeedsDrawerText);
    }

    [Fact]
    public async Task Switching_segments_releases_the_previous_rows_loaded_text()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "switch"), CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("read both"), null, CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(
                MessageRole.Assistant,
                [new ToolCallBlock("c1", "read", """{"path":"a.cs"}"""), new ToolCallBlock("c2", "read", """{"path":"b.cs"}""")]),
            null,
            CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(
                MessageRole.Tool,
                [new ToolResultBlock("c1", "first content"), new ToolResultBlock("c2", "second content")]),
            null,
            CancellationToken.None);

        var messages = await ReadAllAsync(store, session.Id);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false)
        {
            MessageSource = new TranscriptMessageSource(store, session.Id),
        };
        TranscriptReplay.Apply(transcript, messages, []);
        var bar = OnlyBar(transcript);
        var first = bar.Steps[0].Tool!;
        var second = bar.Steps[1].Tool!;

        bar.Select(0, 1);
        await bar.TextLoad!;
        Assert.Equal("first content", bar.OutputText);
        Assert.Equal("{" + Environment.NewLine + "  \"path\": \"a.cs\"" + Environment.NewLine + "}", bar.ArgumentsCode);

        bar.Select(1, 1);
        await bar.TextLoad!;
        Assert.Equal("second content", bar.OutputText);
        Assert.Equal("{" + Environment.NewLine + "  \"path\": \"b.cs\"" + Environment.NewLine + "}", bar.ArgumentsCode);
        Assert.Empty(first.Arguments);
        Assert.Empty(first.OutputBody);
        Assert.Equal("second content", second.Result);
    }

    [Fact]
    public async Task A_replayed_reasoning_stretch_keeps_its_gist_and_the_drawer_reads_the_text_back()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "thinking"), CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("think"), null, CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(
                MessageRole.Assistant,
                [new ThinkingBlock("first line\n\n\nsecond line"), new ToolCallBlock("c1", "read", """{"path":"a.cs"}""")]),
            null,
            CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "ok")]),
            null,
            CancellationToken.None);

        var messages = await ReadAllAsync(store, session.Id);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false)
        {
            MessageSource = new TranscriptMessageSource(store, session.Id),
        };
        TranscriptReplay.Apply(transcript, messages, []);
        var bar = OnlyBar(transcript);
        var thinkingStep = Assert.Single(bar.Steps, static step => step.Kind == TurnStepKind.Thinking);
        var thinking = thinkingStep.Thinking!;

        Assert.Equal("first line", thinking.Gist);
        Assert.Equal(string.Empty, thinking.Text);
        Assert.True(thinking.NeedsDrawerText);

        bar.Select(thinkingStep.Index - 1, 1);
        Assert.NotNull(bar.TextLoad);
        await bar.TextLoad!;

        // The same paragraph collapsing the live view applies: runs of blank lines become one line break.
        Assert.Equal("first line\nsecond line", thinking.Text);
    }

    [Fact]
    public async Task Live_rows_bind_their_stored_positions_from_the_persisted_events_and_drop_the_text()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "live"), CancellationToken.None);
        var arguments = """{"path":"a.cs"}""";
        var assistantSeq = await store.AppendAsync(
            session.Id,
            new ChatMessage(
                MessageRole.Assistant,
                [new ThinkingBlock("first line\n\nsecond line"), new ToolCallBlock("c1", "read", arguments)]),
            null,
            CancellationToken.None);
        var toolSeq = await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "file content")]),
            null,
            CancellationToken.None);

        var transcript = new TranscriptViewModel(collapseOlderTurns: false)
        {
            MessageSource = new TranscriptMessageSource(store, session.Id),
        };
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendThinking("first line\n\nsecond line", At);
        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        var thinking = Assert.Single(bar.Steps, static step => step.Kind == TurnStepKind.Thinking).Thinking!;

        // Streaming reasoning keeps its text until the assistant message is stored.
        Assert.Equal("first line\nsecond line", thinking.Text);
        Assert.False(thinking.NeedsDrawerText);

        card.AttachAssistantPersisted(assistantSeq, thinkingBlocks: 1);
        Assert.Equal(string.Empty, thinking.Text);
        Assert.Equal("first line", thinking.Gist);
        Assert.True(thinking.NeedsDrawerText);

        // A live call keeps its arguments until it settles; the result stays inline until the tool message is stored.
        var row = card.AddTool(new ToolCall("c1", "read", arguments), At, messageSeq: assistantSeq);
        Assert.Equal(arguments, row.Arguments);
        row.Complete(new ToolResult("file content"));
        Assert.Equal(string.Empty, row.Arguments);
        Assert.Equal("file content", row.Result);
        Assert.Equal("file content", row.OutputBody);

        card.AttachToolPersisted("c1", toolSeq);
        Assert.Null(row.Result);
        Assert.Empty(row.OutputBody);
        Assert.True(row.NeedsDrawerText);

        var toolStep = bar.Steps.Single(static step => step.Kind == TurnStepKind.Tool);
        bar.Select(toolStep.Index - 1, 1);
        Assert.NotNull(bar.TextLoad);
        await bar.TextLoad!;
        Assert.Equal("file content", bar.OutputText);
        Assert.Equal("{" + Environment.NewLine + "  \"path\": \"a.cs\"" + Environment.NewLine + "}", bar.ArgumentsCode);

        bar.Select(0, 1);
        Assert.NotNull(bar.TextLoad);
        await bar.TextLoad!;
        Assert.Equal("first line\nsecond line", thinking.Text);
        Assert.Empty(row.Arguments);
        Assert.Empty(row.OutputBody);
    }

    [Fact]
    public async Task An_ask_user_row_keeps_its_own_text_for_the_question_card()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "question"), CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("ask"), null, CancellationToken.None);
        var arguments = """{"questions":[{"header":"Scope","question":"Which?","about":"Decides the reach.","options":[{"label":"A"}]}]}""";
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("q1", AskUserTool.Name, arguments)]),
            null,
            CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q1", "Scope: A")]),
            null,
            CancellationToken.None);

        var messages = await ReadAllAsync(store, session.Id);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false)
        {
            MessageSource = new TranscriptMessageSource(store, session.Id),
        };
        TranscriptReplay.Apply(transcript, messages, []);
        var bar = OnlyBar(transcript);
        var row = Assert.Single(bar.Steps).Tool!;

        // The question card rebuilds its texts on a language switch, so the row keeps them inline.
        Assert.Equal(arguments, row.Arguments);
        Assert.Equal("Scope: A", row.Result);
        Assert.False(row.NeedsDrawerText);
        var question = Assert.Single(row.QuestionItems);
        Assert.Equal("Decides the reach.", question.About);
        Assert.True(question.Options[0].IsChosen);
    }

    [Fact]
    public async Task A_transcript_without_a_store_keeps_the_rows_text_inline()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "fallback"), CancellationToken.None);
        await store.AppendAsync(session.Id, ChatMessage.User("run"), null, CancellationToken.None);
        var arguments = """{"code":"return 1;"}""";
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "run_code", arguments)]),
            null,
            CancellationToken.None);
        await store.AppendAsync(
            session.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "done")]),
            null,
            CancellationToken.None);

        var messages = await ReadAllAsync(store, session.Id);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        TranscriptReplay.Apply(transcript, messages, []);
        var row = Assert.Single(OnlyBar(transcript).Steps).Tool!;

        Assert.Equal(arguments, row.Arguments);
        Assert.Equal("done", row.Result);
        Assert.False(row.NeedsDrawerText);
    }

    [Fact]
    public async Task A_missing_stored_message_settles_to_empty_text_without_retrying()
    {
        await using var store = await OpenStoreAsync();
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "missing"), CancellationToken.None);
        var source = new TranscriptMessageSource(store, session.Id);
        var row = new ToolRowViewModel("read", """{"path":"gone.cs"}""", "c404", source, argumentsSeq: 99);
        row.Complete(new ToolResult("gone"), resultSeq: 99);

        Assert.Empty(row.Arguments);
        Assert.Null(row.Result);
        Assert.True(row.NeedsDrawerText);

        await row.LoadDrawerTextAsync(CancellationToken.None);

        Assert.Equal(string.Empty, row.Arguments);
        Assert.Equal(string.Empty, row.OutputBody);
        Assert.False(row.NeedsDrawerText);
    }
}
