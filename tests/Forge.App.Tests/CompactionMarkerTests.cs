using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// What a compaction row says in the transcript: the newest completed checkpoint is the divider the context was cut at,
/// an older one is a superseded line, a failure says nothing was compacted, and the retained tail is stated by one quiet
/// boundary above the stored message it starts at.
/// </summary>
[Collection("forge-app-ui")]
public sealed class CompactionMarkerTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-compaction-marker-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Replayed_divider_puts_the_keep_boundary_above_the_prompt_its_retained_tail_starts_at()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "keep boundary", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept q2 on", keepSeq: 3);

        var (transcript, _) = await ReplayAsync(store, row.Id);

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var retained = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q2");
        Assert.Equal(rows.IndexOf(retained) - 1, rows.IndexOf(boundary));

        var compaction = Assert.Single(rows.OfType<CompactionItemViewModel>());
        Assert.True(compaction.Content.IsDivider);
        Assert.Equal(CompactionStrings.MarkerTitle(), compaction.Content.Title);
        Assert.True(rows.IndexOf(boundary) < rows.IndexOf(compaction));
        Assert.False(compaction.Content.ShowSummaryPanel);
        Assert.False(compaction.Content.ShowInlineSummary);

        compaction.Content.IsExpanded = true;
        Assert.True(compaction.Content.ShowSummaryPanel);
        Assert.Equal("## Objective\n- kept q2 on", compaction.Content.Summary);
    }

    [Fact]
    public async Task Replayed_keep_boundary_lands_inside_the_card_above_the_assistant_message_its_tail_starts_at()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "mid turn keep boundary", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(
                MessageRole.Assistant,
                [new Forge.Abstractions.TextBlock("a1"), new ToolCallBlock("c1", "read", "{}")]),
            null,
            ct);
        await store.AppendAsync(
            row.Id,
            new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", [new Forge.Abstractions.TextBlock("ok")])]),
            null,
            ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept the second answer", keepSeq: 4);

        var (transcript, _) = await ReplayAsync(store, row.Id);

        var rows = transcript.FlatRows();
        var card = Assert.Single(transcript.Rounds.Select(static round => round.Card).OfType<TurnCardViewModel>());
        var boundary = Assert.Single(card.Blocks.OfType<TurnKeepBoundaryViewModel>());
        var retained = Assert.Single(card.Blocks.OfType<TurnTextViewModel>(), text => text.CopyText == "a2");
        Assert.Equal(rows.IndexOf(retained) - 1, rows.IndexOf(boundary));
        Assert.Empty(rows.OfType<KeepBoundaryItemViewModel>());
    }

    [Fact]
    public async Task Only_the_newest_completed_compaction_is_a_divider_and_failures_say_not_compacted()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "compaction states", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- first");
        await AddCompactionAsync(store, row.Id, CompactionStatus.Failed, "boom");
        await AddCompactionAsync(
            store,
            row.Id,
            CompactionStatus.Failed,
            "Compaction was interrupted",
            errorType: "compaction.interrupted");
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);

        var (transcript, _) = await ReplayAsync(store, row.Id);

        var rows = transcript.FlatRows();
        var compactions = rows.OfType<CompactionItemViewModel>().ToArray();
        Assert.Equal(3, compactions.Length);
        Assert.True(compactions[0].Content.IsDivider);
        Assert.False(compactions[0].Content.IsSuperseded);
        Assert.True(compactions[1].Content.IsError);
        Assert.Equal(CompactionStrings.FailedTitle(), compactions[1].Content.Title);
        Assert.False(compactions[1].Content.IsDivider);
        Assert.True(compactions[2].Content.IsError);
        Assert.Equal(CompactionStrings.InterruptedTitle(), compactions[2].Content.Title);
        Assert.Equal(CompactionStrings.InterruptedMessage(), compactions[2].Content.Summary);
        Assert.Empty(rows.OfType<KeepBoundaryItemViewModel>());
    }

    [Fact]
    public async Task Newer_compaction_demotes_the_previous_boundary_and_moves_the_keep_boundary()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary moves", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        var (transcript, _) = await ReplayAsync(store, row.Id);

        var first = new CompactionViewModel();
        first.Complete("first summary", null, superseded: false, keepSeq: 1);
        transcript.AddCompaction(first);
        transcript.NormalizeCompactionBoundary();
        var rows = transcript.FlatRows();
        var firstBoundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var q1 = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q1");
        Assert.Equal(rows.IndexOf(q1) - 1, rows.IndexOf(firstBoundary));

        var second = new CompactionViewModel();
        second.Complete("second summary", null, superseded: false, keepSeq: 3);
        transcript.AddCompaction(second);
        transcript.NormalizeCompactionBoundary();

        Assert.True(first.IsSuperseded);
        Assert.False(first.IsDivider);
        Assert.True(second.IsDivider);
        rows = transcript.FlatRows();
        var moved = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var q2 = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q2");
        Assert.Equal(rows.IndexOf(q2) - 1, rows.IndexOf(moved));
    }

    [Fact]
    public void Live_card_anchors_the_message_after_a_tool_call_above_its_own_blocks()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("q", at, seq: 1);
        var card = transcript.BeginTurn(at);
        card.AppendText("first answer");
        card.AttachAssistantPersisted(2, 0);
        card.AddTool(new ToolCall("c1", "read", "{}"), at, messageSeq: 2);
        card.CompleteTool(
            new ToolCall("c1", "read", "{}"),
            new ToolResult([new Forge.Abstractions.TextBlock("ok")]),
            at,
            resultSeq: 3);
        card.AppendText("second answer");
        card.AttachAssistantPersisted(4, 0);
        var content = new CompactionViewModel();
        transcript.AddCompaction(content);
        content.Complete("summary", null, superseded: false, keepSeq: 4);
        transcript.NormalizeCompactionBoundary();

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(card.Blocks.OfType<TurnKeepBoundaryViewModel>());
        var answer = Assert.Single(card.Blocks.OfType<TurnTextViewModel>(), text => text.CopyText == "second answer");
        var bar = Assert.Single(card.Blocks.OfType<TurnBarViewModel>());
        Assert.Equal(rows.IndexOf(answer) - 1, rows.IndexOf(boundary));
        Assert.True(rows.IndexOf(boundary) > rows.IndexOf(bar));
    }

    [Fact]
    public void Live_card_anchors_a_tool_only_message_at_the_bar_its_call_opens()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("q", at, seq: 1);
        var card = transcript.BeginTurn(at);
        card.AttachAssistantPersisted(2, 0);
        card.AddTool(new ToolCall("c1", "read", "{}"), at, messageSeq: 2);
        var content = new CompactionViewModel();
        transcript.AddCompaction(content);
        content.Complete("summary", null, superseded: false, keepSeq: 2);
        transcript.NormalizeCompactionBoundary();

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(card.Blocks.OfType<TurnKeepBoundaryViewModel>());
        var bar = Assert.Single(card.Blocks.OfType<TurnBarViewModel>());
        Assert.Equal(1, card.Blocks.IndexOf(boundary));
        Assert.Equal(rows.IndexOf(bar) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public void Live_card_anchors_the_second_of_two_tool_only_messages_in_one_bar()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("q", at, seq: 1);
        var card = transcript.BeginTurn(at);
        card.AttachAssistantPersisted(2, 0);
        card.AddTool(new ToolCall("c1", "read", "{}"), at, messageSeq: 2);
        card.CompleteTool(
            new ToolCall("c1", "read", "{}"),
            new ToolResult([new Forge.Abstractions.TextBlock("ok")]),
            at,
            resultSeq: 3);
        card.AttachAssistantPersisted(4, 0);
        card.AddTool(new ToolCall("c2", "read", "{}"), at, messageSeq: 4);
        var content = new CompactionViewModel();
        transcript.AddCompaction(content);
        content.Complete("summary", null, superseded: false, keepSeq: 4);
        transcript.NormalizeCompactionBoundary();

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(card.Blocks.OfType<TurnKeepBoundaryViewModel>());
        var bar = Assert.Single(card.Blocks.OfType<TurnBarViewModel>());
        Assert.Equal(card.Blocks.IndexOf(bar) - 1, card.Blocks.IndexOf(boundary));
        Assert.Equal(rows.IndexOf(bar) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public void Live_card_anchors_an_ask_user_question_message_at_its_question_stub()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("q", at, seq: 1);
        var card = transcript.BeginTurn(at);
        card.AttachAssistantPersisted(2, 0);
        card.AddTool(new ToolCall("c1", Forge.Core.Agents.AskUserTool.Name, "{}"), at, messageSeq: 2);
        var content = new CompactionViewModel();
        transcript.AddCompaction(content);
        content.Complete("summary", null, superseded: false, keepSeq: 2);
        transcript.NormalizeCompactionBoundary();

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(card.Blocks.OfType<TurnKeepBoundaryViewModel>());
        var stub = Assert.Single(card.Blocks.OfType<TurnQuestionViewModel>());
        Assert.Equal(card.Blocks.IndexOf(stub) - 1, card.Blocks.IndexOf(boundary));
        Assert.Equal(rows.IndexOf(stub) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public async Task Revert_that_keeps_the_boundary_row_still_places_it_when_the_older_page_lands()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary after revert", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept q1 on", keepSeq: 1);
        await store.AppendAsync(row.Id, ChatMessage.User("q3"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a3"), null, ct);

        var newest = await TranscriptReplay.ReadPageAsync(store, null, row.Id, long.MaxValue, 4, ct);
        var (transcript, _) = TranscriptReplay.ReplayPage(newest);
        Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.Empty(transcript.FlatRows().OfType<KeepBoundaryItemViewModel>());

        var q3 = Assert.Single(transcript.FlatRows().OfType<UserMessageViewModel>(), message => message.Text == "q3");
        transcript.TakeRoundsFrom(q3);
        Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());

        var older = await TranscriptReplay.ReadPageAsync(store, null, row.Id, 3, 100, ct);
        var (page, _) = TranscriptReplay.ReplayPage(older);
        transcript.PrependRounds(page);

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var retained = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q1");
        Assert.Equal(rows.IndexOf(retained) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public void Live_card_anchors_a_reasoning_message_at_the_bar_its_reasoning_opens()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("q", at, seq: 1);
        var card = transcript.BeginTurn(at);
        card.AppendThinking("plan");
        card.AppendText("answer");
        card.AttachAssistantPersisted(2, 0);
        var content = new CompactionViewModel();
        transcript.AddCompaction(content);
        content.Complete("summary", null, superseded: false, keepSeq: 2);
        transcript.NormalizeCompactionBoundary();

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(card.Blocks.OfType<TurnKeepBoundaryViewModel>());
        var bar = Assert.Single(card.Blocks.OfType<TurnBarViewModel>());
        Assert.Equal(1, card.Blocks.IndexOf(boundary));
        Assert.Equal(rows.IndexOf(bar) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public async Task Revert_that_cuts_away_the_newest_boundary_promotes_the_earlier_checkpoint()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary promoted", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- first", keepSeq: 1);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- second", keepSeq: 4);
        await store.AppendAsync(row.Id, ChatMessage.User("q3"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a3"), null, ct);

        var (transcript, _) = await ReplayAsync(store, row.Id);
        var rows = transcript.FlatRows();
        var divider = Assert.Single(rows.OfType<CompactionItemViewModel>(), item => item.Content.IsDivider);
        Assert.Equal("## Objective\n- second", divider.Content.Summary);

        var q2 = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q2");
        transcript.TakeRoundsFrom(q2);

        rows = transcript.FlatRows();
        var promoted = Assert.Single(rows.OfType<CompactionItemViewModel>());
        Assert.True(promoted.Content.IsDivider);
        Assert.Equal("## Objective\n- first", promoted.Content.Summary);
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var q1 = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q1");
        Assert.Equal(rows.IndexOf(q1) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public async Task Retain_boundary_lands_above_a_synthetic_message_the_retained_tail_starts_at()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary on synthetic", ct);
        const string receipt = "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\" command=\"echo hi\">\nhi\n</background-result>";
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Synthetic(receipt, "echo hi", SyntheticSources.Shell), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("done"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept the shell result", keepSeq: 2);

        var (transcript, _) = await ReplayAsync(store, row.Id);

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var notice = Assert.Single(rows.OfType<SyntheticNoticeViewModel>());
        Assert.Equal(rows.IndexOf(notice) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public async Task Retain_boundary_above_a_synthetic_message_resolves_when_its_page_lands()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "synthetic across pages", ct);
        const string receipt = "<background-result kind=\"shell\" id=\"shell-1\" state=\"completed\" command=\"echo hi\">\nhi\n</background-result>";
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Synthetic(receipt, "echo hi", SyntheticSources.Shell), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept the shell result", keepSeq: 2);

        var newest = await TranscriptReplay.ReadPageAsync(store, null, row.Id, long.MaxValue, 2, ct);
        var (transcript, _) = TranscriptReplay.ReplayPage(newest);
        Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.Empty(transcript.FlatRows().OfType<KeepBoundaryItemViewModel>());

        var older = await TranscriptReplay.ReadPageAsync(store, null, row.Id, 4, 100, ct);
        var (page, _) = TranscriptReplay.ReplayPage(older);
        transcript.PrependRounds(page);

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var notice = Assert.Single(rows.OfType<SyntheticNoticeViewModel>());
        Assert.Equal(rows.IndexOf(notice) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public async Task Provider_native_completion_is_the_same_divider_and_has_nothing_to_open()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "native divider", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await AddCompactionAsync(
            store,
            row.Id,
            CompactionStatus.Completed,
            string.Empty,
            nativeJson: """[{"type":"compaction"}]""");

        var (transcript, _) = await ReplayAsync(store, row.Id);

        var divider = Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.True(divider.Content.IsDivider);
        Assert.Equal(CompactionStrings.MarkerTitle(), divider.Content.Title);
        Assert.False(divider.Content.CanExpand);
        Assert.False(divider.Content.ShowSummaryPanel);
    }

    [Fact]
    public async Task Retain_boundary_appears_when_an_older_page_brings_in_the_message_it_names()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary catch up", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept q1 on", keepSeq: 1);

        var newest = await TranscriptReplay.ReadPageAsync(store, null, row.Id, long.MaxValue, 2, ct);
        var (transcript, _) = TranscriptReplay.ReplayPage(newest);
        Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.Empty(transcript.FlatRows().OfType<KeepBoundaryItemViewModel>());

        var older = await TranscriptReplay.ReadPageAsync(store, null, row.Id, 3, 100, ct);
        var (page, _) = TranscriptReplay.ReplayPage(older);
        transcript.PrependRounds(page);

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var retained = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q1");
        Assert.Equal(rows.IndexOf(retained) - 1, rows.IndexOf(boundary));
    }

    [Fact]
    public Task Compaction_row_renders_the_divider_and_folds_its_summary_until_opened() => SharedUi.RunAsync(() =>
    {
        var divider = new CompactionViewModel();
        divider.Complete("## Objective\n- shipped", new TokenUsage(1_200, 180), superseded: false, keepSeq: null);
        var older = new CompactionViewModel();
        older.Complete("older checkpoint", null, superseded: true, keepSeq: null);
        var window = new Window
        {
            Content = new StackPanel
            {
                Children =
                {
                    new ContentControl { Content = new CompactionItemViewModel(divider) },
                    new ContentControl { Content = new CompactionItemViewModel(older) },
                    new ContentControl { Content = new KeepBoundaryItemViewModel() },
                },
            },
        };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var visuals = window.GetVisualDescendants().ToArray();
            var dividerButton = Assert.Single(
                visuals.OfType<Button>(),
                button => AutomationProperties.GetAutomationId(button) == "compaction-divider" && button.IsEffectivelyVisible);
            Assert.Contains(
                dividerButton.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == CompactionStrings.MarkerTitle());

            var superseded = Assert.Single(
                visuals.OfType<Button>(),
                button => AutomationProperties.GetAutomationId(button) == "compaction-superseded" && button.IsEffectivelyVisible);
            Assert.Contains(
                superseded.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == CompactionStrings.SupersededTitle());

            Assert.Contains(
                visuals.OfType<TextBlock>(),
                text => text.Text == CompactionStrings.KeepBoundary() && text.IsEffectivelyVisible);

            var summary = Assert.Single(
                visuals.OfType<TextBlock>(),
                text => text.Classes.Contains("compaction-summary-text") && text.Text == "## Objective\n- shipped");
            Assert.False(summary.IsEffectivelyVisible);

            divider.ToggleCommand.Execute(null);
            SharedUi.Settle(window);
            summary = Assert.Single(
                window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("compaction-summary-text") && text.Text == "## Objective\n- shipped");
            Assert.True(summary.IsEffectivelyVisible);
            return Task.CompletedTask;
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public async Task Retain_boundary_sequence_survives_a_middle_page_and_resolves_on_the_oldest_page()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "boundary across pages", ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.User("q2"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a2"), null, ct);
        await AddCompactionAsync(store, row.Id, CompactionStatus.Completed, "## Objective\n- kept q1 on", keepSeq: 1);
        await store.AppendAsync(row.Id, ChatMessage.User("q3"), null, ct);
        await store.AppendAsync(row.Id, ChatMessage.Assistant("a3"), null, ct);

        var newest = await TranscriptReplay.ReadPageAsync(store, null, row.Id, long.MaxValue, 2, ct);
        var (transcript, _) = TranscriptReplay.ReplayPage(newest);
        Assert.Empty(transcript.FlatRows().OfType<CompactionItemViewModel>());

        var middle = await TranscriptReplay.ReadPageAsync(store, null, row.Id, 6, 2, ct);
        var (middlePage, _) = TranscriptReplay.ReplayPage(middle);
        Assert.Single(middlePage.FlatRows().OfType<CompactionItemViewModel>());
        transcript.PrependRounds(middlePage);
        Assert.Single(transcript.FlatRows().OfType<CompactionItemViewModel>());
        Assert.Empty(transcript.FlatRows().OfType<KeepBoundaryItemViewModel>());

        var oldest = await TranscriptReplay.ReadPageAsync(store, null, row.Id, 3, 100, ct);
        var (oldestPage, _) = TranscriptReplay.ReplayPage(oldest);
        transcript.PrependRounds(oldestPage);

        var rows = transcript.FlatRows();
        var boundary = Assert.Single(rows.OfType<KeepBoundaryItemViewModel>());
        var retained = Assert.Single(rows.OfType<UserMessageViewModel>(), message => message.Text == "q1");
        Assert.Equal(rows.IndexOf(retained) - 1, rows.IndexOf(boundary));
    }

    private async Task<(TranscriptViewModel Transcript, TokenUsage Usage)> ReplayAsync(ISessionStore store, string sessionId)
    {
        var load = await TranscriptReplay.ReadPageAsync(store, null, sessionId, long.MaxValue, 100, ct);
        return TranscriptReplay.ReplayPage(load);
    }

    private static async Task AddCompactionAsync(
        ISessionStore store,
        string sessionId,
        CompactionStatus status,
        string text,
        long? keepSeq = null,
        string? errorType = null,
        string? nativeJson = null)
    {
        var seq = await store.AppendCompactionAsync(
            sessionId,
            new CompactionRecord(sessionId, 0, CompactionStatus.Running, CompactionReason.Auto, string.Empty),
            CancellationToken.None);
        await store.UpdateCompactionAsync(
            new CompactionRecord(
                sessionId,
                seq,
                status,
                CompactionReason.Auto,
                text,
                KeepSeq: keepSeq,
                Error: status == CompactionStatus.Failed ? text : null)
            {
                NativeJson = nativeJson,
                ErrorType = errorType,
            },
            CancellationToken.None);
    }
}
