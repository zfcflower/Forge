using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

// Regressions from the round-container redesign: what a reopened session must still show (the reasoning of every turn), how a
// sub-agent round hosts its task row, and how the ask_user_question card and the tool card grid present themselves.
public sealed class TranscriptRoundsTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    private static TranscriptViewModel MainTranscript() => new(collapseOlderTurns: false);

    /// <summary>A stored assistant message exactly as a provider reports it: reasoning, then the answer, then the calls.</summary>
    private static StoredMessage Assistant(long seq, params ContentBlock[] content) =>
        new(seq, new ChatMessage(MessageRole.Assistant, content), null, At);

    /// <summary><paramref name="turns"/> stored turns of a question and its answer each, one message per seq.</summary>
    private static List<StoredMessage> Turns(int turns)
    {
        var messages = new List<StoredMessage>(turns * 2);
        for (var turn = 1; turn <= turns; turn++)
        {
            messages.Add(new StoredMessage(messages.Count + 1, ChatMessage.User($"question {turn}"), null, At));
            messages.Add(new StoredMessage(messages.Count + 1, ChatMessage.Assistant($"answer {turn}"), null, At));
        }

        return messages;
    }

    /// <summary>One metrics row: a completed turn numbered <paramref name="turn"/>, ending at <paramref name="lastSeq"/>.</summary>
    private static TurnMetric Row(int turn, long lastSeq) =>
        new("s", turn, At, At.AddSeconds(3), TurnMetricStatus.Completed, LastSeq: lastSeq);

    [Fact]
    public void A_reopened_session_shows_a_thinking_segment_for_every_turn()
    {
        var transcript = MainTranscript();
        var call = new ToolCallBlock("t1", "read", "{\"path\":\"a.cs\"}");
        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("look at a.cs"), null, At),
            Assistant(1, new ThinkingBlock("first thought"), new TextBlock("here it is"), call),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t1", [new TextBlock("ok")])]), null, At),
        };

        TranscriptReplay.Apply(transcript, messages, []);

        var rows = transcript.FlatRows();
        // Reasoning is not stored, so a replay has no words for it - but it still has its segment, and it sits before the
        // answer it produced, exactly as it did live.
        var bar = Assert.IsType<TurnBarViewModel>(rows[2]);
        Assert.Contains(bar.Steps, step => step.Kind == TurnStepKind.Thinking);
        Assert.IsType<TurnTextViewModel>(rows[3]);
    }

    /// <summary>
    /// A reopened turn with no stored steps: a stored message carries one instant for its reasoning and its answer, so the
    /// reasoning step opened and closed on that same instant and every reopened segment read `0ms`. It begins where the
    /// previous message ended instead - the interval the store can actually witness - so the segment keeps a length a reader
    /// can compare with the step next to it.
    /// </summary>
    [Fact]
    public void A_replayed_reasoning_step_without_stored_steps_measures_the_interval_since_the_previous_message()
    {
        var transcript = MainTranscript();
        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("look at a.cs"), null, At),
            new StoredMessage(
                1,
                new ChatMessage(MessageRole.Assistant, [new ThinkingBlock("a thought"), new TextBlock("here it is")]),
                null,
                At.AddSeconds(7)),
        };

        TranscriptReplay.Apply(transcript, messages, []);

        var bar = Assert.Single(transcript.FlatRows().OfType<TurnBarViewModel>());
        var step = Assert.Single(bar.Steps);
        Assert.Equal(TurnStepKind.Thinking, step.Kind);
        Assert.Equal(TimeSpan.FromSeconds(7), step.Duration);
        Assert.False(step.IsRunning);
    }

    [Fact]
    public void A_replayed_turn_stays_one_stage_across_its_tool_results()
    {
        // A turn of two calls: the page holds both results, and each one used to close the turn - the next call then opened a
        // new bar and was closed as a failure, which is how one stage came back as nine failures after a tab was reopened.
        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("go"), null, At),
            Assistant(1, new TextBlock("working"), new ToolCallBlock("t1", "read", "{\"path\":\"a.cs\"}")),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t1", [new TextBlock("ok")])]), null, At.AddSeconds(2)),
            Assistant(3, new ThinkingBlock("more"), new ToolCallBlock("t2", "grep", "{\"pattern\":\"x\"}")),
            new StoredMessage(4, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t2", [new TextBlock("ok")])]), null, At.AddSeconds(9)),
        };

        var transcript = MainTranscript();
        TranscriptReplay.Apply(transcript, messages, []);

        var card = Assert.Single(transcript.Rounds.Select(round => round.Card).OfType<TurnCardViewModel>());
        var bar = Assert.Single(card.Blocks.OfType<TurnBarViewModel>());
        Assert.Equal(3, bar.Steps.Count);
        Assert.All(bar.Steps, step => Assert.Equal(TurnStepStatus.Ok, step.Status));

        // The lengths come from the stored moments, not from the moment the page was opened.
        var tool = bar.Steps.Where(step => step.Kind == TurnStepKind.Tool).ToArray();
        Assert.Equal(TimeSpan.FromSeconds(2), tool[0].Duration);
        Assert.Equal(TimeSpan.FromSeconds(9), tool[1].Duration);
    }

    /// <summary>
    /// A turn that reasoned, narrated and then reasoned again: the stored steps name the segment each one was drawn in, so the
    /// replay puts every stretch of reasoning back in its own segment with the words the message store kept - the order the
    /// messages alone imply put both of them after the narration.
    /// </summary>
    [Fact]
    public void A_replayed_segment_keeps_its_own_reasoning_text()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendThinking("first thought", At);
        card.AppendText("looking at a.cs", At.AddSeconds(1));
        card.AppendThinking("second thought", At.AddSeconds(2));
        var call = new ToolCall("t1", "read", "{\"path\":\"a.cs\"}");
        card.AddTool(call, At.AddSeconds(3));
        card.CompleteTool(call, new ToolResult([new TextBlock("ok")]), At.AddSeconds(5));
        card.Finish(TimeSpan.FromSeconds(5), null);

        var records = TurnStepsJson.Decode(card.StepsJson);
        Assert.Equal([1, 2, 2], records.Select(record => record.Stage));

        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("go"), null, At),
            Assistant(
                1,
                new ThinkingBlock("first thought"),
                new TextBlock("looking at a.cs"),
                new ThinkingBlock("second thought"),
                new ToolCallBlock("t1", "read", "{\"path\":\"a.cs\"}")),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t1", [new TextBlock("ok")])]), null, At.AddSeconds(5)),
        };
        var metric = new TurnMetric(
            "s", 1, At, At.AddSeconds(5), TurnMetricStatus.Completed, LastSeq: 2, StepsJson: card.StepsJson);

        var replayed = MainTranscript();
        TranscriptReplay.Apply(replayed, messages, [metric]);

        var bars = replayed.FlatRows().OfType<TurnBarViewModel>().ToArray();
        Assert.Equal(2, bars.Length);

        // The first segment is the reasoning the narration cut off, with its words - not an empty step after the narration.
        var first = Assert.Single(bars[0].Steps);
        Assert.Equal(TurnStepKind.Thinking, first.Kind);
        Assert.Equal("first thought", first.Thinking!.Text);
        Assert.Equal(TimeSpan.FromSeconds(1), first.Duration);

        // The second holds the reasoning that came after the narration and the call it produced.
        Assert.Equal([TurnStepKind.Thinking, TurnStepKind.Tool], bars[1].Steps.Select(step => step.Kind));
        Assert.Equal("second thought", bars[1].Steps[0].Thinking!.Text);
        Assert.Equal("t1", bars[1].Steps[1].CallId);
    }

    /// <summary>
    /// A row written before the segment key existed: the replay still rebuilds the steps, placing the reasoning before the call
    /// it precedes - the shape the replay itself derives from the messages.
    /// </summary>
    [Fact]
    public void Steps_from_a_row_without_a_segment_still_replay()
    {
        const string json =
            """[{"k":"x","s":0,"e":900,"r":"ok"},{"k":"t","n":"read","c":"t1","s":900,"e":4200,"r":"ok"}]""";
        Assert.All(TurnStepsJson.Decode(json), record => Assert.Equal(0, record.Stage));

        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("go"), null, At),
            Assistant(1, new ThinkingBlock("a thought"), new TextBlock("reading"), new ToolCallBlock("t1", "read", "{\"path\":\"a.cs\"}")),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t1", [new TextBlock("ok")])]), null, At.AddSeconds(4)),
        };
        var metric = new TurnMetric(
            "s", 1, At, At.AddSeconds(4), TurnMetricStatus.Completed, LastSeq: 2, StepsJson: json);

        var replayed = MainTranscript();
        TranscriptReplay.Apply(replayed, messages, [metric]);

        var bar = Assert.Single(replayed.FlatRows().OfType<TurnBarViewModel>());
        Assert.Equal([TurnStepKind.Thinking, TurnStepKind.Tool], bar.Steps.Select(step => step.Kind));
        Assert.Equal(TimeSpan.FromMilliseconds(3300), bar.Steps[1].Duration);
        Assert.Equal("a thought", bar.Steps[0].Thinking!.Text);
    }

    [Fact]
    public void A_narration_that_outgrows_its_clamp_opens_with_a_toggle_and_lifts_it()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendText("short narration");
        var text = Assert.Single(card.Blocks.OfType<TurnTextViewModel>());
        Assert.False(text.IsLong);
        Assert.False(text.IsClamped);

        // The clamp's two answers are raised as the text grows: the fade and the "show all" button hang off them, and a
        // get-only property would have left both stuck at the length the row opened with.
        var raised = new List<string?>();
        text.PropertyChanged += (_, change) => raised.Add(change.PropertyName);
        card.AppendText(new string('x', 300));
        Assert.True(text.IsLong);
        Assert.True(text.IsClamped);
        Assert.Contains(nameof(TurnTextViewModel.IsClamped), raised);

        text.IsExpanded = true;
        Assert.False(text.IsClamped);
        Assert.Equal(double.PositiveInfinity, text.ClampMaxHeight);
    }

    [Fact]
    public void A_streaming_reply_is_the_answer_and_only_a_cut_stretch_becomes_narration()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendText("partial answer");
        var streaming = Assert.Single(card.Blocks.OfType<TurnTextViewModel>());
        Assert.True(streaming.IsFinal);
        Assert.False(streaming.IsIntermediate);
        Assert.True(streaming.IsStreaming);

        var raised = new List<string?>();
        streaming.PropertyChanged += (_, change) => raised.Add(change.PropertyName);
        var call = new ToolCall("t1", "read", "{\"path\":\"a.cs\"}");
        var row = card.AddTool(call);
        row.Complete(new ToolResult([new TextBlock("ok")]));
        Assert.True(streaming.IsIntermediate);
        Assert.False(streaming.IsFinal);
        Assert.False(streaming.IsStreaming);
        Assert.Contains(nameof(TurnTextViewModel.IsFinal), raised);

        card.AppendText("final answer");
        var answer = card.Blocks.OfType<TurnTextViewModel>().Last();
        Assert.True(answer.IsFinal);
        card.Finish(TimeSpan.FromSeconds(2), null);
        Assert.True(streaming.IsIntermediate);
        Assert.True(answer.IsFinal);
    }

    [Fact]
    public void Text_cut_by_a_step_is_narration_and_the_last_text_is_the_answer()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendText("first, this is narration");
        var row = card.AddTool(new ToolCall("t1", "read", "{\"path\":\"a.cs\"}"));
        row.Complete(new ToolResult([new TextBlock("ok")]));
        card.AppendText("and this is the answer");
        card.Finish(TimeSpan.FromSeconds(2), null);

        var texts = card.Blocks.OfType<TurnTextViewModel>().ToArray();
        Assert.Equal(2, texts.Length);
        Assert.True(texts[0].IsIntermediate);
        Assert.False(texts[0].IsFinal);
        Assert.True(texts[1].IsFinal);
        Assert.False(texts[1].IsIntermediate);
    }

    [Fact]
    public void Step_durations_come_from_the_events_not_from_the_flush()
    {
        // The producer stamps each event; the UI flush can arrive long after a whole tool call. A step whose start and finish
        // share one flush must still measure the time it really took.
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendThinking("weighing it up", At);
        var call = new ToolCall("t1", "shell", "{\"command\":\"ls\"}");
        card.AddTool(call, At.AddSeconds(3));
        card.CompleteTool(call, new ToolResult([new TextBlock("ok")]), At.AddSeconds(5));
        card.AppendText("done", At.AddSeconds(5));
        card.Finish(TimeSpan.FromSeconds(5), null);

        var steps = card.Blocks.OfType<TurnBarViewModel>().SelectMany(bar => bar.Steps).ToArray();
        Assert.Equal(TimeSpan.FromSeconds(3), Assert.Single(steps, step => step.Kind == TurnStepKind.Thinking).Duration);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(steps, step => step.Kind == TurnStepKind.Tool).Duration);

        var records = TurnStepsJson.Decode(card.StepsJson);
        Assert.Equal(0, records[0].StartMs);
        Assert.Equal(3000, records[0].EndMs);
        Assert.Equal(3000, records[1].StartMs);
        Assert.Equal(5000, records[1].EndMs);
    }

    [Fact]
    public void A_turns_steps_are_stored_and_hand_their_rows_back_on_replay()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("look at a.cs", At);
        var card = transcript.BeginTurn(At);
        card.AppendThinking("weighing it up");
        var call = new ToolCall("t1", "read", "{\"path\":\"a.cs\"}");
        card.AddTool(call);
        card.CompleteTool(call, new ToolResult([new TextBlock("ok")]));
        card.AppendText("here it is");
        card.Finish(TimeSpan.FromSeconds(3), null);

        var steps = TurnStepsJson.Decode(card.StepsJson);
        Assert.Equal(2, steps.Count);
        Assert.Equal(TurnStepKind.Thinking, steps[0].Kind);
        Assert.Equal(TurnStepKind.Tool, steps[1].Kind);
        Assert.Equal("t1", steps[1].CallId);
        Assert.True(steps[1].EndMs >= steps[1].StartMs);

        // The stored messages of the same turn, paired by their last seq with the metrics row that carries the steps.
        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("look at a.cs"), null, At),
            Assistant(1, new ThinkingBlock("weighing it up"), new TextBlock("here it is"), new ToolCallBlock("t1", "read", "{\"path\":\"a.cs\"}")),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t1", [new TextBlock("ok")])]), null, At),
        };
        var metric = new TurnMetric(
            "s",
            1,
            At,
            At.AddSeconds(3),
            TurnMetricStatus.Completed,
            LastSeq: 2,
            StepsJson: card.StepsJson);

        var replayed = MainTranscript();
        TranscriptReplay.Apply(replayed, messages, [metric]);

        var bars = replayed.FlatRows().OfType<TurnBarViewModel>().ToArray();
        var toolStep = Assert.Single(bars.SelectMany(bar => bar.Steps), step => step.Kind == TurnStepKind.Tool);
        Assert.Same("t1", toolStep.CallId);
        Assert.False(toolStep.IsRunning);
        Assert.NotNull(toolStep.Tool);
        Assert.Equal(TurnStepStatus.Ok, toolStep.Status);
        Assert.Contains(bars.SelectMany(bar => bar.Steps), step => step.Kind == TurnStepKind.Thinking);
    }

    /// <summary>
    /// A reopened turn draws the durations the live turn measured, not the distance from the turn's start to each step's end.
    /// A step that began late in the turn used to come back lasting its whole offset from the start - every step near the end
    /// of a turn showed nearly the same inflated time, and the stage total multiplied it.
    /// </summary>
    [Fact]
    public void A_reopened_turn_keeps_each_steps_real_duration_and_the_stage_total()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AppendThinking("planning", At.AddSeconds(20));
        var read = new ToolCall("t1", "read", "{\"path\":\"a.cs\"}");
        card.AddTool(read, At.AddSeconds(25));
        card.CompleteTool(read, new ToolResult([new TextBlock("ok")]), At.AddSeconds(27));
        var shell = new ToolCall("t2", "shell", "{\"command\":\"ls\"}");
        card.AddTool(shell, At.AddSeconds(40));
        card.CompleteTool(shell, new ToolResult([new TextBlock("ok")]), At.AddSeconds(49));
        card.AppendText("done", At.AddSeconds(50));
        card.Finish(TimeSpan.FromSeconds(50), null);

        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("go"), null, At),
            Assistant(1, new ThinkingBlock("planning"), new ToolCallBlock("t1", "read", "{\"path\":\"a.cs\"}")),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t1", [new TextBlock("ok")])]), null, At.AddSeconds(27)),
            Assistant(3, new ToolCallBlock("t2", "shell", "{\"command\":\"ls\"}")),
            new StoredMessage(4, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("t2", [new TextBlock("ok")])]), null, At.AddSeconds(49)),
            Assistant(5, new TextBlock("done")),
        };
        var metric = new TurnMetric(
            "s", 1, At, At.AddSeconds(50), TurnMetricStatus.Completed, LastSeq: 5, StepsJson: card.StepsJson);

        var replayed = MainTranscript();
        TranscriptReplay.Apply(replayed, messages, [metric]);

        var bar = Assert.Single(replayed.FlatRows().OfType<TurnBarViewModel>());
        Assert.Equal(
            [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(9)],
            bar.Steps.Select(step => step.Duration));
        Assert.Equal(TimeSpan.FromSeconds(16), bar.Elapsed);
    }

    [Fact]
    public void A_sub_agent_round_holds_its_task_row_and_its_turn_together()
    {
        // A sub-agent transcript folds older turns, but the task row and the turn it opened belong to one round: two rounds
        // would cut the axis between the task's node and the turn's first node. The turn itself is never a row — the rows
        // are its blocks, and its numbers ride the round-end rule.
        var transcript = new TranscriptViewModel(collapseOlderTurns: true);
        transcript.AddUserMessage("summarise the diff", At);
        var card = transcript.BeginTurn(At);
        card.AppendText("done");

        var round = Assert.Single(transcript.Rounds);
        // The task row, the turn's meta line and its one reply: three rows, one round, one axis.
        Assert.Equal(3, round.Rows.Count);
        Assert.IsType<UserMessageViewModel>(round.Rows[0]);
        Assert.IsType<TurnMetaViewModel>(round.Rows[1]);
        Assert.Same(card.Blocks[1], round.Rows[2]);
        Assert.Same(card, round.Card);
    }

    [Fact]
    public void A_running_command_shows_its_streamed_output_in_the_drawer()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("t1", "shell", "{\"command\":\"dotnet build\"}");
        var row = card.AddTool(call, At);
        row.AttachLive(new LiveToolViewModel(call, At));
        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        bar.Select(0, 1);

        row.Live!.RecordTail("first line\nsecond line\n");
        row.Live!.RefreshTail(50);

        // The drawer's output block follows the call as it prints; its arguments stay the command it was given, drawn as the
        // JSON they are - pretty-printed, because a reader reads the panel rather than re-parsing it.
        Assert.Equal("first line\nsecond line\n", bar.OutputText);
        Assert.Equal(
            "{" + Environment.NewLine + "  \"command\": \"dotnet build\"" + Environment.NewLine + "}",
            bar.ArgumentsCode);
        Assert.Equal("json", bar.ArgumentsLanguage);

        card.CompleteTool(call, new ToolResult("all good"), At.AddSeconds(1));
        Assert.Equal("all good", bar.OutputText);
    }

    [Fact]
    public void Drawer_arguments_keep_JSON_symbols_as_typed()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("t1", "shell", "{\"command\":\"dotnet build 2>&1 | Select-Object -Last 6\"}");
        card.AddTool(call, At);
        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);
        bar.Select(0, 1);

        Assert.Equal(
            "{" + Environment.NewLine + "  \"command\": \"dotnet build 2>&1 | Select-Object -Last 6\"" + Environment.NewLine + "}",
            bar.ArgumentsCode);
    }

    [Fact]
    public void A_question_receipt_offers_every_option_and_marks_the_chosen_one()
    {
        const string arguments = """
            {"questions":[{"header":"Scope","question":"Which files?","options":[
              {"label":"Only the diff","description":"Review what changed"},
              {"label":"The whole file","description":"Read every line"}]}]}
            """;
        var row = new ToolRowViewModel("ask_user_question", arguments);
        row.Complete(new ToolResult([new TextBlock("User has answered your questions: \"Which files?\"=\"Only the diff\". You can now continue with the user's answers in mind.")]));

        Assert.True(row.IsQuestionCard);
        var question = Assert.Single(row.QuestionPairs);
        Assert.Equal("Which files?", question.Prompt);
        var options = question.Options;
        Assert.Equal(2, options.Count);
        Assert.True(options[0].IsChosen);
        Assert.False(options[1].IsChosen);
        Assert.Equal("Only the diff", question.SelectedText);
        Assert.Equal("Read every line", options[1].Description);

        // The tool joins the picked labels with ", ", so a comma-separated answer must mark every pick.
        var multi = new ToolRowViewModel(
            "ask_user_question",
            """{"questions":[{"header":"Files","question":"Which?","multiSelect":true,"options":[{"label":"a.cs","description":""},{"label":"b.cs","description":""},{"label":"c.cs","description":""}]}]}""");
        multi.Complete(new ToolResult([new TextBlock("User has answered your questions: \"Which?\"=\"a.cs, c.cs\". You can now continue with the user's answers in mind.")]));
        var picks = Assert.Single(multi.QuestionPairs).Options;
        Assert.True(picks[0].IsChosen);
        Assert.False(picks[1].IsChosen);
        Assert.True(picks[2].IsChosen);
    }

    /// <summary>
    /// The metrics table can skip a turn (the recorder may drop a row) or repeat one (a live counter that ran ahead of the
    /// stored user messages). A replay still labels its rounds 1..N in reading order: adopting the row's own number card by
    /// card is what made two rounds of one page both read "第 4 轮" and the numbers between them disappear.
    /// </summary>
    [Fact]
    public void Rounds_stay_one_sequence_even_when_the_metrics_rows_skip_and_repeat()
    {
        var transcript = MainTranscript();
        TranscriptReplay.Apply(
            transcript,
            Turns(4),
            [Row(1, lastSeq: 2), Row(3, lastSeq: 4), Row(4, lastSeq: 6), Row(4, lastSeq: 8)]);

        Assert.Equal([1, 2, 3, 4], transcript.Rounds.Select(round => round.Card!.Round));
        Assert.Equal<int?>(
            [1, 2, 3, 4],
            transcript.Rounds.Select(round => Assert.IsType<UserMessageViewModel>(round.Rows[0]).Round));
    }

    /// <summary>
    /// The count a page is seeded with is an approximation - stored user messages exist that opened no live turn (receipts,
    /// interjections). When every paired row agrees on how many turns preceded the page, the page moves to that number in one
    /// step, and the turn after it continues from the moved sequence.
    /// </summary>
    [Fact]
    public void Agreeing_rows_move_the_page_to_where_its_turns_really_were()
    {
        var transcript = MainTranscript();
        transcript.SeedRoundCounter(2);
        TranscriptReplay.Apply(transcript, Turns(2), [Row(2, lastSeq: 2), Row(3, lastSeq: 4)]);

        Assert.Equal([2, 3], transcript.Rounds.Select(round => round.Card!.Round));

        transcript.AddUserMessage("next", At);
        Assert.Equal(4, Assert.IsType<UserMessageViewModel>(transcript.Rounds[^1].Rows[0]).Round);
    }

    [Fact]
    public void A_reopened_turn_takes_its_numbers_from_the_metrics_row_even_when_the_clocks_drifted()
    {
        var transcript = MainTranscript();
        var at = new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
        transcript.AddUserMessage("hi", at);
        var card = transcript.BeginTurn(at);
        card.AppendText("hello");
        card.AddUsage(new Forge.Abstractions.TokenUsage(10, 20, 0, 0, 0), Forge.Abstractions.StopReason.EndTurn);
        transcript.EndTurn(TimeSpan.FromSeconds(9), null);

        // The stored turn started behind a checkpoint, so its clock sits minutes away from the message the replay stamps.
        // Pairing is by the row's seq, so the distance never enters the decision — the row's numbers arrive whole.
        card.SeedReplayMetrics(
            new Forge.Core.Storage.TurnMetric(
                "s", 1, at.AddMinutes(-4), at.AddMinutes(-4) + TimeSpan.FromSeconds(9), Forge.Core.Storage.TurnMetricStatus.Completed,
                "openai", "gpt-5", null, 10, 20, 0, 0, 0, 1, TimeSpan.FromSeconds(4)));

        var divider = Assert.IsType<TurnDividerViewModel>(transcript.FlatRows()[^1]);
        // The model is not a reading of the turn: it stays on the card for a sub-agent header, off the rule and its hover.
        Assert.Equal("openai/gpt-5", divider.Card.DividerModelText);
        Assert.DoesNotContain("gpt-5", divider.Line, StringComparison.Ordinal);
        Assert.Contains("tok/s", divider.Line, StringComparison.Ordinal);

        // The clock is no longer on the rule; the round's own statistics line is where it reads, and it took the row's value
        // rather than the drifted message's.
        var meta = Assert.IsType<TurnMetaViewModel>(transcript.Rounds[0].Rows[1]);
        Assert.Contains(TextFormat.Duration(TimeSpan.FromSeconds(9)), meta.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_running_turn_shows_the_working_row_only_while_nothing_is_in_flight()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);

        // The turn started and nothing else arrived yet: the row is there.
        Assert.Contains(transcript.FlatRows(), row => row is TurnWorkingViewModel);

        // Reasoning that just arrived speaks for the turn: the row leaves.
        card.AppendThinking("thinking about it");
        Assert.DoesNotContain(transcript.FlatRows(), row => row is TurnWorkingViewModel);

        card.AppendText("answer");
        Assert.DoesNotContain(transcript.FlatRows(), row => row is TurnWorkingViewModel);

        // The turn ends: nothing is left to announce.
        transcript.EndTurn(TimeSpan.FromSeconds(2), null);
        Assert.DoesNotContain(transcript.FlatRows(), row => row is TurnWorkingViewModel);
    }

    [Fact]
    public void A_typed_answer_is_the_custom_own_answer_of_the_pair()
    {
        var row = new ToolRowViewModel(
            "ask_user_question",
            """{"questions":[{"header":"Scope","question":"Which files?","options":[{"label":"Only the diff","description":""},{"label":"Everything","description":""}]}]}""");
        row.Complete(new ToolResult([new TextBlock("User has answered your questions: \"Which files?\"=\"the new parser only\". You can now continue with the user's answers in mind.")]));

        var question = Assert.Single(row.QuestionPairs);
        Assert.Equal("the new parser only", question.OwnAnswer);
        Assert.Equal(string.Empty, question.SelectedText);
        var custom = Assert.Single(question.Options, option => option.IsCustom);
        Assert.Equal("the new parser only", custom.Label);
        Assert.False(question.Options[0].IsChosen);
    }

    private const string QuestionArguments = """
        {"questions":[
          {"header":"Scope","question":"Which files?","options":[{"label":"Only the diff","description":""},{"label":"Everything","description":""}]},
          {"header":"Style","question":"Which style?","options":[{"label":"Concise","description":""},{"label":"Detailed","description":""}]}]}
        """;

    [Fact]
    public void A_still_waiting_question_shows_the_stub_not_a_receipt()
    {
        var pending = new ToolRowViewModel("ask_user_question", QuestionArguments);

        Assert.True(pending.IsQuestionStub);
        Assert.Empty(pending.QuestionPairs);
    }

    [Fact]
    public void A_partial_answer_marks_the_missing_question_skipped()
    {
        var row = new ToolRowViewModel("ask_user_question", QuestionArguments);
        row.Complete(new ToolResult([new TextBlock("User has answered your questions: \"Which files?\"=\"Only the diff\". The user declined to answer: \"Which style?\". You can now continue with the user's answers in mind.")]));

        Assert.Equal("已回答 1/2 个问题", row.QuestionReceiptHeadline);
        Assert.True(row.QuestionPairs[0].Options[0].IsChosen);
        Assert.True(row.QuestionPairs[1].IsDeclined);
    }

    [Fact]
    public void A_discussed_question_keeps_its_reason_and_note()
    {
        var discussed = new ToolRowViewModel("ask_user_question", QuestionArguments);
        discussed.Complete(new ToolResult([new TextBlock("User has answered your questions: \"Which files?\"=\"Only the diff\". \"Which style?\"=(the user wants to discuss this question first: the question is unclear to them). user notes: pick the tone with me. Do not guess answers to the questions the user wants to discuss first: explain each in plain words (what is being decided and why it matters), then ask it again in a later round. You can now continue with the user's answers in mind.")]));

        Assert.Equal(2, discussed.QuestionPairs.Count);
        var question = discussed.QuestionPairs[1];
        Assert.True(question.IsDiscuss);
        Assert.Equal("pick the tone with me", question.Note);
        Assert.Equal("不清楚", question.ReasonText);
    }

    [Fact]
    public void A_skipped_round_is_one_record_line()
    {
        var skipped = new ToolRowViewModel("ask_user_question", QuestionArguments);
        skipped.Complete(new ToolResult([new TextBlock("User declined to answer questions")]));

        Assert.Empty(skipped.QuestionPairs);
        Assert.Equal("已拒绝问题", skipped.QuestionRecordText);
    }

    [Fact]
    public void A_late_ask_user_result_still_creates_the_question_block_once()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("need input", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("q1", AskUserTool.Name, QuestionArguments);

        card.CompleteTool(call, new ToolResult(AskUserTool.DeclinedText), At);
        var row = card.AddTool(call, At);

        var question = Assert.Single(card.Blocks.OfType<TurnQuestionViewModel>());
        Assert.Same(row, question.Row);
        Assert.Equal(1, card.ToolCount);
    }

    [Fact]
    public void An_ask_user_block_seals_the_previous_bar_before_the_next_tool()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("need input", At);
        var card = transcript.BeginTurn(At);
        card.AddTool(new ToolCall("t1", "read", "{}"), At);
        card.AddTool(new ToolCall("q1", AskUserTool.Name, QuestionArguments), At);
        card.AddTool(new ToolCall("t2", "read", "{}"), At);

        var blocks = card.Blocks.Where(static block => block is TurnBarViewModel or TurnQuestionViewModel).ToList();
        Assert.Collection(
            blocks,
            block => Assert.IsType<TurnBarViewModel>(block),
            block => Assert.IsType<TurnQuestionViewModel>(block),
            block => Assert.IsType<TurnBarViewModel>(block));
        Assert.Equal(2, card.BarCount);
    }

    /// <summary>
    /// A long result is drawn whole: the panel owns the one scroll area and its height, so no block keeps a fold of its own
    /// (the retired 200px cap plus "show all" is what used to split one result across two scrollbars).
    /// </summary>
    [Fact]
    public void A_long_result_keeps_its_whole_text_for_the_panel_to_scroll()
    {
        var text = string.Join(Environment.NewLine, Enumerable.Range(0, 40).Select(n => "line " + n));
        var row = new ToolRowViewModel("shell", "{\"command\":\"dir\"}");
        row.Complete(new ToolResult([new TextBlock(text)]));
        Assert.Equal(text, row.OutputBody);
    }

    /// <summary>
    /// A merged run's list is a state of the drawer, not "the selection is the slot's first step". That test looks right and is
    /// wrong: the run's first child IS that step, so opening row one of the list only ever re-showed the list - the first step
    /// of a merged run could not be opened at all.
    /// </summary>
    [Fact]
    public void The_first_row_of_a_merged_run_opens_that_step()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        card.AddTool(new ToolCall("t1", "read", "{\"path\":\"a.cs\"}"), At);
        card.AddTool(new ToolCall("t2", "grep", "{\"pattern\":\"x\"}"), At.AddSeconds(1));
        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);

        bar.Select(0, 2);
        Assert.True(bar.IsCluster);
        var first = bar.ClusterSteps[0];
        Assert.Equal("t1", first.CallId);

        first.OpenCommand!.Execute(null);

        Assert.False(bar.IsCluster);
        Assert.Same(first, bar.Selected);
        Assert.True(bar.IsSingleTool);
    }

    /// <summary>
    /// The drawer draws a step's text as code where a grammar is known: a script's arguments are the program it ran (C#), every
    /// other call's are its JSON, and only <c>read</c>'s answer is a file whose suffix names its language.
    /// </summary>
    [Fact]
    public void The_drawer_knows_which_texts_are_code()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("go", At);
        var card = transcript.BeginTurn(At);
        var script = card.AddTool(new ToolCall("t1", "run_code", "{\"code\":\"return 1;\",\"timeoutSeconds\":30}"), At);
        var read = card.AddTool(new ToolCall("t2", "read", "{\"path\":\"src/a.cs\"}"), At.AddSeconds(1));
        var bar = Assert.IsType<TurnBarViewModel>(card.LastBar);

        bar.Select(0, 1);
        Assert.Equal("return 1;", bar.ArgumentsCode);
        Assert.Equal("cs", bar.ArgumentsLanguage);

        bar.Select(1, 1);
        Assert.Equal("{\"path\":\"src/a.cs\"}", read.Arguments);
        Assert.Equal("cs", bar.OutputLanguage);

        // A shell's output is nobody's file: no grammar, so the drawer keeps it plain.
        card.AddTool(new ToolCall("t3", "shell", "{\"command\":\"dir\"}"), At.AddSeconds(2));
        bar.Select(2, 1);
        Assert.Equal(string.Empty, bar.OutputLanguage);
        Assert.Equal(
            "{" + Environment.NewLine + "  \"command\": \"dir\"" + Environment.NewLine + "}",
            bar.ArgumentsCode);
    }

    [Fact]
    public void Consecutive_calls_share_one_bar_and_the_drawer_follows_the_click()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("run everything", At);
        var card = transcript.BeginTurn(At);
        for (var i = 0; i < 6; i++)
        {
            var call = new ToolCall($"t{i}", "read", $"{{\"path\":\"f{i}.cs\"}}");
            var row = card.AddTool(call);
            row.Complete(new ToolResult([new TextBlock("ok")]));
        }

        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        Assert.Equal(6, bar.Steps.Count);
        Assert.Equal(1, card.BarCount);
        Assert.False(bar.HasDrawer);

        // One click opens that step, another switches to it, and the same slot again closes the drawer.
        bar.Select(1, 1);
        Assert.True(bar.HasDrawer);
        Assert.Same(bar.Steps[1], bar.Selected);
        Assert.True(bar.IsSingleTool);

        bar.Select(3, 1);
        Assert.Same(bar.Steps[3], bar.Selected);

        bar.Select(3, 1);
        Assert.False(bar.HasDrawer);
        Assert.Null(bar.Selected);
    }

    [Fact]
    public void A_result_that_overtakes_its_calls_start_shows_the_call_once()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("read it", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("t1", "read", """{"path":"a.cs"}""");

        // The timeline rides the frame coalescer, so a result can land before the call's own start event. The row the result
        // opened is the row; a second one here would be the same call twice, on the card and in the turn's count.
        card.CompleteTool(call, new ToolResult([new TextBlock("ok")]));
        var row = card.AddTool(call);

        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        Assert.Same(row, Assert.Single(bar.Steps).Tool);
        Assert.Equal("ok", row.Result);
        Assert.Equal(1, card.ToolCount);
    }

    [Fact]
    public void Ask_user_step_does_not_accumulate_wait_time_live_or_on_replay()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("need input", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall(
            "q1",
            AskUserTool.Name,
            """{"questions":[{"header":"Scope","question":"Which?","options":[{"label":"A","description":""}]}]}""");

        card.AddTool(call, At);
        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        var step = Assert.Single(bar.Steps);
        Assert.True(step.ExcludesWait);
        Assert.False(bar.HasTickingStep);
        Assert.Equal(TimeSpan.Zero, step.Duration);
        Assert.Equal(TimeSpan.Zero, step.DurationAt(At.AddMinutes(3)));
        Assert.Equal(TimeSpan.Zero, bar.Elapsed);

        // Even after a 3-minute user wait, completing with RunElapsed records only active run time (35ms).
        var result = new ToolResult([new TextBlock("User has answered your questions: \"Which?\"=\"A\". You can now continue with the user's answers in mind.")]) { RunElapsed = TimeSpan.FromMilliseconds(35) };
        card.CompleteTool(call, result, At.AddMinutes(3));
        card.AppendText("done", At.AddMinutes(3));
        card.Finish(TimeSpan.FromMinutes(3), null);

        Assert.Equal(TimeSpan.FromMilliseconds(35), step.Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(35), bar.Elapsed);

        var records = TurnStepsJson.Decode(card.StepsJson);
        var askRecord = Assert.Single(records);
        Assert.Equal(0, askRecord.StartMs);
        Assert.Equal(35, askRecord.EndMs);

        // Replaying StepsJson restores the 35ms active duration rather than the 3-minute wall-clock wait.
        var messages = new[]
        {
            new StoredMessage(0, ChatMessage.User("need input"), null, At),
            Assistant(1, new ToolCallBlock("q1", AskUserTool.Name, call.ArgumentsJson)),
            new StoredMessage(2, new ChatMessage(MessageRole.Tool, [new ToolResultBlock("q1", [new TextBlock("User has answered your questions: \"Which?\"=\"A\". You can now continue with the user's answers in mind.")])]), null, At.AddMinutes(3)),
            Assistant(3, new TextBlock("done")),
        };
        var metric = new TurnMetric(
            "s", 1, At, At.AddMinutes(3), TurnMetricStatus.Completed, LastSeq: 3, StepsJson: card.StepsJson);

        var replayed = MainTranscript();
        TranscriptReplay.Apply(replayed, messages, [metric]);

        var replayedBar = Assert.Single(replayed.FlatRows().OfType<TurnBarViewModel>());
        Assert.Equal(TimeSpan.FromMilliseconds(35), Assert.Single(replayedBar.Steps).Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(35), replayedBar.Elapsed);
    }

    [Fact]
    public void Ask_user_step_cancelled_or_closed_without_RunElapsed_does_not_count_wait_duration()
    {
        var transcript = MainTranscript();
        transcript.AddUserMessage("need input", At);
        var card = transcript.BeginTurn(At);
        var call = new ToolCall("q1", AskUserTool.Name, """{"questions":[{"header":"S","question":"Q?","options":[{"label":"A","description":""}]}]}""");
        card.AddTool(call, At);

        card.CompleteTool(call, new ToolResult("cancelled"), At.AddMinutes(4));
        var bar = Assert.IsType<TurnBarViewModel>(Assert.Single(card.Blocks.OfType<TurnBarViewModel>()));
        Assert.Equal(TimeSpan.Zero, Assert.Single(bar.Steps).Duration);
        Assert.Equal(TimeSpan.Zero, bar.Elapsed);
    }
}
