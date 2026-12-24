using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Approval;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using TextBlock = Forge.Abstractions.TextBlock;
using Xunit;

namespace Forge.App.Tests;

// The ask_user_question contract, the ThinkRail-shaped model-facing envelope, the docked card's answer model and the
// transcript receipt parser.
public sealed class QuestionCardTests
{
    private const string Arguments = """
        {"questions":[{"header":"Scope","question":"Which files?","options":[
          {"label":"Only the diff","description":"Review what changed"},
          {"label":"The whole file","description":"Read every line"}]}]}
        """;

    [Fact]
    public void The_tool_definition_carries_the_thinkrail_questionnaire_schema()
    {
        var tool = new AskUserTool(new StubQuestionHandler(UserQuestionResponse.Declined));

        using var document = JsonDocument.Parse(tool.Definition.InputSchemaJson);
        var questions = document.RootElement.GetProperty("properties").GetProperty("questions");
        Assert.Equal(1, questions.GetProperty("minItems").GetInt32());
        Assert.False(questions.TryGetProperty("maxItems", out _));

        var item = questions.GetProperty("items");
        var itemProperties = item.GetProperty("properties");
        Assert.Equal(["question", "header", "options"], item.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        foreach (var field in new[] { "question", "header", "preview", "previewFile", "previewBefore", "multiSelect", "options" })
        {
            Assert.True(itemProperties.TryGetProperty(field, out _), "missing item field " + field);
        }

        var options = itemProperties.GetProperty("options");
        Assert.Equal(1, options.GetProperty("minItems").GetInt32());
        Assert.Equal(4, options.GetProperty("maxItems").GetInt32());
        var optionProperties = options.GetProperty("items").GetProperty("properties");
        foreach (var field in new[] { "label", "description", "preview", "previewFile", "previewBefore", "recommendedReason" })
        {
            Assert.True(optionProperties.TryGetProperty(field, out _), "missing option field " + field);
        }

        Assert.Contains("(Recommended)", tool.Definition.Description, StringComparison.Ordinal);
        Assert.Contains("ask_user_question", tool.Definition.Description, StringComparison.Ordinal);
        Assert.Contains(".forge/context/mockups/", tool.Definition.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_tool_reports_the_thinkrail_envelope_with_notes_and_answers()
    {
        var handler = new StubQuestionHandler(new UserQuestionResponse(
            UserQuestionOutcome.Answered,
            [new UserQuestionAnswer(0, "Which files?", UserQuestionAnswerKind.Option, Answer: "Only the diff", Notes: "also read\nthe tests")]));
        var tool = new AskUserTool(handler);

        var result = await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, Arguments),
            new ToolContext("session", Path.GetTempPath()),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Equal(
            "User has answered your questions: \"Which files?\"=\"Only the diff\". user notes: also read\nthe tests. You can now continue with the user's answers in mind.",
            result.Content);
        Assert.Equal("Which files?", handler.Request?.Questions[0].Question);
        Assert.Equal("Scope", handler.Request?.Questions[0].Header);
        Assert.Equal(Path.GetTempPath(), handler.Request?.WorkingDirectory);
    }

    [Fact]
    public async Task A_reserved_option_label_is_refused_before_a_card_is_shown()
    {
        var handler = new StubQuestionHandler(UserQuestionResponse.Declined);
        var tool = new AskUserTool(handler);

        var result = await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, """
                {"questions":[{"header":"Scope","question":"Which files?","options":[
                  {"label":"Other","description":"escape"},{"label":"b","description":"b"}]}]}
                """),
            new ToolContext("session", Path.GetTempPath()),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("ask_user_question: Option label is reserved (Other, Type something., Chat about this, Discuss this…, Next →)", result.Content);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Header_label_and_recommendedReason_limits_are_enforced_before_a_card_is_shown()
    {
        var handler = new StubQuestionHandler(UserQuestionResponse.Declined);
        var tool = new AskUserTool(handler);

        async Task<ToolResult> AskAsync(string arguments) => await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, arguments),
            new ToolContext("session", Path.GetTempPath()),
            CancellationToken.None);

        var header = await AskAsync($$"""
            {"questions":[{"header":"{{new string('h', 17)}}","question":"Which files?","options":[
              {"label":"a","description":"a"},{"label":"b","description":"b"}]}]}
            """);
        Assert.True(header.IsError);
        Assert.Equal("ask_user_question: question 1: header is 17 characters; the limit is 16", header.Content);

        var label = await AskAsync($$"""
            {"questions":[{"header":"Scope","question":"Which files?","options":[
              {"label":"{{new string('l', 61)}}","description":"a"},{"label":"b","description":"b"}]}]}
            """);
        Assert.True(label.IsError);
        Assert.Equal("ask_user_question: question 1: option label is 61 characters; the limit is 60", label.Content);

        var reason = await AskAsync($$"""
            {"questions":[{"header":"Scope","question":"Which files?","options":[
              {"label":"a","description":"a","recommendedReason":"{{new string('r', 161)}}"},
              {"label":"b","description":"b"}]}]}
            """);
        Assert.True(reason.IsError);
        Assert.Equal("ask_user_question: question 1: 'recommendedReason' is 161 characters; the limit is 160", reason.Content);
        Assert.Equal(0, handler.Calls);

        // The limits are inclusive: a header, a label and a reason exactly at the cap still reach the card.
        var atLimit = await AskAsync($$"""
            {"questions":[{"header":"{{new string('h', 16)}}","question":"Which files?","options":[
              {"label":"{{new string('l', 60)}}","description":"a","recommendedReason":"{{new string('r', 160)}}"},
              {"label":"b","description":"b"}]}]}
            """);
        Assert.False(atLimit.IsError, atLimit.Content);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_missing_file_preview_is_refused_before_a_card_is_shown()
    {
        var handler = new StubQuestionHandler(UserQuestionResponse.Declined);
        var tool = new AskUserTool(handler);
        var workspace = TempDirectories.Create("forge-question-preview-");
        try
        {
            var result = await tool.InvokeAsync(
                new ToolCall("call", AskUserTool.Name, """
                    {"questions":[{"header":"Design","question":"Which look?","previewFile":"missing.html","options":[
                      {"label":"A","description":"first"},{"label":"B","description":"second"}]}]}
                    """),
                new ToolContext("session", workspace),
                CancellationToken.None);

            Assert.True(result.IsError);
            Assert.Contains("ask_user_question: cannot show questions[0].previewFile (missing.html)", result.Content, StringComparison.Ordinal);
            Assert.EndsWith("Write the file first, then ask again", result.Content, StringComparison.Ordinal);
            Assert.Equal(0, handler.Calls);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void The_transcript_receipt_keeps_answers_notes_skipped_questions_and_options()
    {
        var row = new ToolRowViewModel(
            "ask_user_question",
            """
            {"questions":[
              {"header":"Files","question":"Which?","multiSelect":true,"options":[
                {"label":"a.cs","description":"alpha"},{"label":"b.cs","description":"beta"},{"label":"c.cs","description":"gamma"}]},
              {"header":"Tone","question":"Which tone?","options":[
                {"label":"Concise (Recommended)","description":"short","recommendedReason":"fast"},{"label":"Detailed","description":"long"}]}]}
            """);
        row.Complete(new ToolResult(
            [new TextBlock(
                "User has answered your questions: \"Which?\"=\"a.cs, c.cs\". user's own answer: \"also d.cs\". user notes: a.cs: keep the parser\nc.cs: rename only. The user declined to answer: \"Which tone?\". You can now continue with the user's answers in mind.")]));

        Assert.True(row.IsQuestionCard);
        Assert.True(row.IsQuestionAnsweredReceipt);
        Assert.Equal("已回答 1/2 个问题", row.QuestionReceiptHeadline);
        Assert.Equal("· a.cs, c.cs, also d.cs · 已拒绝", row.QuestionReceiptSummary);

        var first = row.QuestionPairs[0];
        Assert.Equal("Which?", first.Prompt);
        Assert.Equal("a.cs, c.cs", first.SelectedText);
        Assert.Equal("also d.cs", first.OwnAnswer);
        Assert.Equal("a.cs: keep the parser\nc.cs: rename only", first.Note);
        Assert.Equal(["a.cs", "b.cs", "c.cs"], first.Options.Where(option => !option.IsCustom).Select(option => option.Label));
        Assert.True(first.Options[0].IsChosen);
        Assert.False(first.Options[1].IsChosen);
        Assert.True(first.Options[2].IsChosen);
        var custom = Assert.Single(first.Options, option => option.IsCustom);
        Assert.Equal("also d.cs", custom.Label);

        var second = row.QuestionPairs[1];
        Assert.True(second.IsDeclined);
        Assert.Equal("已拒绝", second.DeclinedText);
    }

    [Fact]
    public void The_transcript_receipt_reads_quotes_commas_and_markers_inside_answers()
    {
        var row = new ToolRowViewModel(
            "ask_user_question",
            """
            {"questions":[
              {"header":"Quote","question":"Which quote?","options":[{"label":"A","description":"a"}]},
              {"header":"Files","question":"Which files?","multiSelect":true,"options":[
                {"label":"Use A, B","description":"ab"},{"label":"C","description":"c"}]}]}
            """);
        row.Complete(new ToolResult(
            [new TextBlock(
                "User has answered your questions: \"Which quote?\"=\"He said \"hi\". Done\". \"Which files?\"=\"Use A, B, C\". user's own answer: \"user notes: keep \"hmm\"\". You can now continue with the user's answers in mind.")]));

        Assert.Equal("He said \"hi\". Done", row.QuestionPairs[0].OwnAnswer);
        var multi = row.QuestionPairs[1];
        Assert.Equal("Use A, B, C", multi.SelectedText);
        Assert.Equal("user notes: keep \"hmm\"", multi.OwnAnswer);
        Assert.Equal(string.Empty, multi.Note);
        Assert.All(multi.Options.Where(option => !option.IsCustom), option => Assert.True(option.IsChosen));
    }

    [Fact]
    public void The_transcript_receipt_keeps_suffix_words_inside_answers_and_notes()
    {
        var row = new ToolRowViewModel("ask_user_question", Arguments);
        row.Complete(new ToolResult(
            [new TextBlock(
                "User has answered your questions: \"Which files?\"=\"Only the diff\". user notes: mentions You can now continue with the user's answers in mind. Do not guess answers to the questions the user wants to discuss first: explain each in plain words (what is being decided and why it matters), then ask it again in a later round.. You can now continue with the user's answers in mind.")]));

        var pair = Assert.Single(row.QuestionPairs);
        Assert.Equal("Only the diff", pair.SelectedText);
        Assert.Contains("Do not guess answers to the questions the user wants to discuss first", pair.Note, StringComparison.Ordinal);
        Assert.EndsWith("later round.", pair.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rolled_back_discussion_clears_the_mark_but_keeps_the_reason_for_re_marking()
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("Scope", "Which files?", [new UserQuestionOption("A", "alpha"), new UserQuestionOption("B", "beta")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "session");
        var question = card.Questions[0];
        question.Options[0].IsSelected = true;
        question.IsDiscussing = true;
        question.Reasons[0].IsSelected = true;

        // Picking the already-picked option ends the discuss mark without losing the typed reason.
        question.Options[0].IsSelected = true;
        Assert.False(question.IsDiscussing);
        Assert.True(question.Reasons[0].IsSelected);
        Assert.Equal(UserQuestionAnswerKind.Option, question.ToAnswer()!.Kind);

        // A note typed while discussing survives the pick that ends the discussion.
        question.IsDiscussing = true;
        question.Options[0].Note = "keep the tests";
        question.Options[0].IsSelected = true;
        Assert.False(question.IsDiscussing);
        Assert.Equal("keep the tests", question.ToAnswer()!.Notes);
    }

    [Fact]
    public void Typing_other_hides_the_option_preview_pane()
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("Scope", "Which files?", [new UserQuestionOption("A", "alpha", Preview: "```\nA\n```")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "session");
        var question = card.Questions[0];
        Assert.Same(question.Options[0], question.PreviewPaneOption);
        question.FreeText = "my own answer";
        Assert.Null(question.PreviewPaneOption);
        Assert.False(question.HasPreviewPaneContent);
    }

    [Fact]
    public async Task A_preview_file_outside_the_workspace_is_refused_before_a_card_is_shown()
    {
        var handler = new StubQuestionHandler(UserQuestionResponse.Declined);
        var tool = new AskUserTool(handler);
        var root = TempDirectories.Create("forge-question-preview-outside-");
        try
        {
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);
            await File.WriteAllTextAsync(Path.Combine(root, "outside.md"), "hidden", TestContext.Current.CancellationToken);
            var result = await tool.InvokeAsync(
                new ToolCall("call", AskUserTool.Name, """
                    {"questions":[{"header":"Design","question":"Which look?","previewFile":"../outside.md","options":[
                      {"label":"A","description":"first"}]}]}
                    """),
                new ToolContext("session", workspace),
                TestContext.Current.CancellationToken);

            Assert.True(result.IsError);
            Assert.Equal(
                "ask_user_question: cannot show questions[0].previewFile (../outside.md): path is outside the workspace. Write the file first, then ask again",
                result.Content);
            Assert.Equal(0, handler.Calls);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(
        """{"questions":[{"header":"Design","question":"Which look?","preview":"x","previewFile":"a.md","options":[{"label":"A","description":"first"}]}]}""",
        "ask_user_question: set either preview or previewFile on questions[0], not both")]
    [InlineData(
        """{"questions":[{"header":"Design","question":"Which look?","previewBefore":"before.md","options":[{"label":"A","description":"first"}]}]}""",
        "ask_user_question: questions[0].previewBefore needs previewFile (the after file)")]
    public void Preview_arguments_keep_their_mutual_exclusion_errors(string arguments, string expected)
    {
        var problem = AskUserTool.Parse(arguments, out _);

        Assert.Equal(expected, problem);
    }

    [Fact]
    public void The_transcript_card_marks_superseded_and_skipped_records()
    {
        var superseded = new ToolRowViewModel("ask_user_question", Arguments);
        superseded.Complete(new ToolResult([new TextBlock(AskUserTool.ChatText)]));
        Assert.True(superseded.IsQuestionRecord);
        Assert.True(superseded.IsQuestionSuperseded);
        Assert.Equal("已取代——你在聊天中回复而没有回答这些问题。", superseded.QuestionRecordText);

        var skipped = new ToolRowViewModel("ask_user_question", Arguments);
        skipped.Complete(new ToolResult([new TextBlock(AskUserTool.DeclinedText)]));
        Assert.True(skipped.IsQuestionRecord);
        Assert.Equal("已拒绝问题", skipped.QuestionRecordText);

        var pending = new ToolRowViewModel("ask_user_question", Arguments);
        Assert.True(pending.IsQuestionStub);
        Assert.Equal("Agent 提问 · 1 个问题", pending.QuestionStubText);
    }

    [Fact]
    public async Task Ask_user_RunElapsed_records_only_active_time_and_excludes_user_wait()
    {
        var clock = new SteppingClock(TimeSpan.FromMilliseconds(5));
        var handler = new WaitingQuestionHandler(
            () => clock.Advance(TimeSpan.FromMinutes(5)),
            _ => new UserQuestionResponse(
                UserQuestionOutcome.Answered,
                [new UserQuestionAnswer(0, "Which files?", UserQuestionAnswerKind.Option, Answer: "Only the diff")]));
        var tool = new AskUserTool(handler, clock);

        var result = await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, Arguments),
            new ToolContext("session", Path.GetTempPath()),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        // Pre-wait parse step (5ms) + post-wait format step (5ms) count; the 5-minute user wait does not.
        Assert.Equal(TimeSpan.FromMilliseconds(10), result.RunElapsed);
        Assert.Equal("User has answered your questions: \"Which files?\"=\"Only the diff\". You can now continue with the user's answers in mind.", result.Content);
    }

    [Fact]
    public async Task Ask_user_RunElapsed_excludes_wait_when_cancelled_or_handler_fails()
    {
        var cancelClock = new SteppingClock(TimeSpan.FromMilliseconds(5));
        var cancelledTool = new AskUserTool(
            new WaitingQuestionHandler(
                () => cancelClock.Advance(TimeSpan.FromMinutes(2)),
                _ => throw new OperationCanceledException()),
            cancelClock);
        var cancelled = await cancelledTool.InvokeAsync(
            new ToolCall("c1", AskUserTool.Name, Arguments),
            new ToolContext("session", Path.GetTempPath()),
            TestContext.Current.CancellationToken);
        Assert.False(cancelled.IsError);
        Assert.Equal(AskUserTool.AskStoppedError, cancelled.Content);
        Assert.True(cancelled.TerminateTurn);
        Assert.Equal(TimeSpan.FromMilliseconds(5), cancelled.RunElapsed);

        var errorClock = new SteppingClock(TimeSpan.FromMilliseconds(5));
        var failingTool = new AskUserTool(
            new WaitingQuestionHandler(
                () => errorClock.Advance(TimeSpan.FromMinutes(2)),
                _ => throw new InvalidOperationException("dialog closed")),
            errorClock);
        var failed = await failingTool.InvokeAsync(
            new ToolCall("c2", AskUserTool.Name, Arguments),
            new ToolContext("session", Path.GetTempPath()),
            TestContext.Current.CancellationToken);
        Assert.True(failed.IsError);
        Assert.Contains("dialog closed", failed.Content, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromMilliseconds(5), failed.RunElapsed);
    }

    [Fact]
    public void A_partial_answer_submits_only_the_answered_questions_and_discuss_needs_no_text()
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("First", "Which files?", [new UserQuestionOption("A", "alpha"), new UserQuestionOption("B", "beta")]),
            new UserQuestion("Second", "Which tone?", [new UserQuestionOption("Concise", "short"), new UserQuestionOption("Detailed", "long")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "session");
        Assert.False(card.CanSubmit);
        card.Questions[0].Options[0].IsSelected = true;
        Assert.True(card.CanSubmit);
        Assert.True(card.AttemptSubmit());
        Assert.NotNull(card.Response);
        var answer = Assert.Single(card.Response!.Answers);
        Assert.Equal(0, answer.QuestionIndex);
        Assert.Equal(UserQuestionAnswerKind.Option, answer.Kind);
        Assert.Equal("A", answer.Answer);

        var discussing = new UserQuestionCardViewModel(request, "session");
        discussing.Questions[1].IsDiscussing = true;
        Assert.True(discussing.CanSubmit);
        discussing.AttemptSubmit();
        var discuss = Assert.Single(discussing.Response!.Answers);
        Assert.Equal(UserQuestionAnswerKind.Discuss, discuss.Kind);
        Assert.Null(discuss.Reason);
        Assert.Null(discuss.Notes);
    }

    [Fact]
    public void Typing_a_note_while_discussing_answers_with_the_picked_option()
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("Scope", "Which files?", [new UserQuestionOption("A", "alpha"), new UserQuestionOption("B", "beta")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "session");
        var question = card.Questions[0];
        question.Options[0].IsSelected = true;
        question.IsDiscussing = true;
        Assert.Equal(UserQuestionAnswerKind.Discuss, question.ToAnswer()!.Kind);

        question.Options[0].Note = "keep the tests";

        Assert.False(question.IsDiscussing);
        var answer = question.ToAnswer()!;
        Assert.Equal(UserQuestionAnswerKind.Option, answer.Kind);
        Assert.Equal("keep the tests", answer.Notes);
    }

    [Fact]
    public void A_single_select_note_follows_the_new_pick()
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("Scope", "Which files?", [new UserQuestionOption("A", "alpha"), new UserQuestionOption("B", "beta")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "session");
        var question = card.Questions[0];
        question.Options[0].IsSelected = true;
        question.Options[0].Note = "keep the parser";
        question.Options[1].IsSelected = true;
        Assert.Equal(string.Empty, question.Options[0].Note);
        Assert.Equal("keep the parser", question.Options[1].Note);
        var answer = question.ToAnswer();
        Assert.NotNull(answer);
        Assert.Equal("B", answer!.Answer);
        Assert.Equal("keep the parser", answer.Notes);
    }

    [Fact]
    public void Typing_other_text_claims_the_single_select_answer_and_unchecks_the_radio()
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion("Scope", "Which files?", [new UserQuestionOption("A", "alpha"), new UserQuestionOption("B", "beta")]),
        ]);
        var card = new UserQuestionCardViewModel(request, "session");
        var question = card.Questions[0];
        question.Options[0].IsSelected = true;
        question.FreeText = "my own answer";
        Assert.False(question.Options[0].IsSelected);
        Assert.True(question.IsOtherSelected);
        var answer = question.ToAnswer();
        Assert.NotNull(answer);
        Assert.Equal(UserQuestionAnswerKind.Custom, answer!.Kind);
        Assert.Equal("my own answer", answer.Answer);
        question.FreeText = string.Empty;
        Assert.False(question.IsOtherSelected);
        Assert.Null(question.ToAnswer());
    }

    private sealed class WaitingQuestionHandler(Action onWait, Func<UserQuestionRequest, UserQuestionResponse> respond)
        : IUserQuestionHandler
    {
        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct)
        {
            onWait();
            return ValueTask.FromResult(respond(request));
        }
    }

    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long ticks;
        private bool started;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);

        public override long GetTimestamp()
        {
            if (!started)
            {
                started = true;
                return Interlocked.Read(ref ticks);
            }

            return Interlocked.Add(ref ticks, step.Ticks);
        }
    }

    private sealed class StubQuestionHandler(UserQuestionResponse response) : IUserQuestionHandler
    {
        public int Calls { get; private set; }

        public UserQuestionRequest? Request { get; private set; }

        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct)
        {
            Calls++;
            Request = request;
            return ValueTask.FromResult(response);
        }
    }
}

/// <summary>
/// The note box belongs to the picked option card: it appears the moment the option is picked (no button to press), sits
/// inside the card, clicking into it never unpicks the option, and what it holds travels with that option alone.
/// </summary>
[Collection("forge-app-ui")]
public sealed class QuestionPanelViewTests
{
    [Fact]
    public Task Picking_an_option_shows_its_note_box_inside_the_card_and_typing_in_it_keeps_the_pick() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        Assert.Empty(NoteBoxes(view));

        var option = card.Questions[0].Options[0];
        option.IsSelected = true;
        SharedUi.Settle(window);
        var box = Assert.Single(NoteBoxes(view));
        // The box lives inside the option's own card, beside the row that picks it.
        var cardRoot = OptionToggles(view)[0].GetVisualParent();
        Assert.NotNull(cardRoot);
        Assert.Contains(box, cardRoot!.GetVisualDescendants());
        Assert.False(box.IsFocused);

        var centre = Centre(window, box);
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        SharedUi.Settle(window);
        Assert.True(box.IsFocused);
        Assert.True(option.IsSelected);

        box.Text = "  only the parser  ";
        var answer = card.Questions[0].ToAnswer();
        Assert.Equal("Only the diff", answer!.Answer);
        Assert.Equal("only the parser", answer.Notes);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_new_pick_unpicks_the_old_one_on_screen_and_carries_its_note() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        var toggles = view.GetVisualDescendants()
            .OfType<ToggleButton>()
            .Where(toggle => toggle.Classes.Contains("choice-card"))
            .Take(2)
            .ToArray();
        Assert.Equal(2, toggles.Length);

        var first = card.Questions[0].Options[0];
        first.IsSelected = true;
        first.Note = "only the parser";
        SharedUi.Settle(window);
        Assert.True(toggles[0].IsChecked);
        Assert.Same(first, Assert.Single(NoteBoxes(view)).DataContext);

        // Single select: the second pick clears the first in the view as well as in the answer, and its note box follows.
        card.Questions[0].Options[1].IsSelected = true;
        SharedUi.Settle(window);
        Assert.False(toggles[0].IsChecked);
        Assert.True(toggles[1].IsChecked);
        var moved = Assert.Single(NoteBoxes(view));
        Assert.Same(card.Questions[0].Options[1], moved.DataContext);
        Assert.Equal("only the parser", moved.Text);

        var answer = card.Questions[0].ToAnswer();
        Assert.Equal("The whole file", answer!.Answer);
        Assert.Equal("only the parser", answer.Notes);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Keyboard_arrows_move_and_enter_picks() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        var options = OptionToggles(view);
        options[0].Focus();
        SharedUi.Settle(window);

        Press(window, Key.Down, RawInputModifiers.None);
        Assert.True(options[1].IsFocused);
        Press(window, Key.Enter, RawInputModifiers.None);
        Assert.True(card.Questions[0].Options[1].IsSelected);
        Assert.True(card.CanSubmit);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Space_picks_the_option_and_focuses_its_note_box_and_escape_parks_on_the_option() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        var options = OptionToggles(view);
        options[1].Focus();
        SharedUi.Settle(window);

        Press(window, Key.Space, RawInputModifiers.None);
        var box = Assert.Single(NoteBoxes(view));
        Assert.True(box.IsFocused);
        Assert.True(card.Questions[0].Options[1].IsSelected);
        box.Text = "keep the tests";
        Press(window, Key.Escape, RawInputModifiers.None);
        Assert.True(options[1].IsFocused);
        Assert.Single(NoteBoxes(view));

        Press(window, Key.Space, RawInputModifiers.None);
        Assert.True(Assert.Single(NoteBoxes(view)).IsFocused);
        Assert.Equal("keep the tests", card.Questions[0].ToAnswer()!.Notes);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_previous_button_walks_back_a_page_and_hides_on_the_first_page() => SharedUi.RunAsync(() =>
    {
        var card = Card(
            new UserQuestionRequest("session", null, "main",
            [
                new UserQuestion("One", "Which files?", [new UserQuestionOption("Only the diff", "Review what changed")]),
                new UserQuestion("Two", "Which branch?", [new UserQuestionOption("main", "")]),
            ]),
            out var view,
            out var window);

        Button? Previous() => view.GetVisualDescendants()
            .OfType<Button>()
            .SingleOrDefault(button => button.IsEffectivelyVisible && AutomationProperties.GetAutomationId(button) == "question-previous");

        Assert.Null(Previous());
        Click(window, view.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "question-next"));
        Assert.Equal(1, card.CurrentIndex);
        var previous = Assert.IsType<Button>(Previous());

        Click(window, previous);

        Assert.Equal(0, card.CurrentIndex);
        Assert.Null(Previous());
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_file_preview_path_is_the_open_link() => SharedUi.RunAsync(() =>
    {
        var workspace = TempDirectories.Create("forge-question-preview-");
        try
        {
            var file = Path.Combine(workspace, "plan.md");
            File.WriteAllText(file, "# plan");
            var request = new UserQuestionRequest("session", null, "main",
            [
                new UserQuestion("Scope", "Which files?", [new UserQuestionOption("Only the diff", "Review what changed")], PreviewFile: "plan.md"),
            ])
            {
                WorkingDirectory = workspace,
            };
            var card = Card(request, out var view, out var window);
            string? opened = null;
            card.OpenFile = path => opened = path;

            var link = view.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.IsEffectivelyVisible && AutomationProperties.GetAutomationId(button) == "question-preview-open");
            Assert.Contains("link", link.Classes);
            Assert.Equal("plan.md", Assert.IsType<Avalonia.Controls.TextBlock>(link.Content).Text);

            var centre = Centre(window, link);
            window.MouseDown(centre, MouseButton.Left);
            window.MouseUp(centre, MouseButton.Left);
            SharedUi.Settle(window);

            Assert.Equal(file, opened);
            window.Close();
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Arrows_from_a_note_box_move_to_the_next_choice() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        var options = OptionToggles(view);
        options[0].Focus();
        SharedUi.Settle(window);
        Press(window, Key.Enter, RawInputModifiers.None);
        Press(window, Key.Space, RawInputModifiers.None);
        NoteBoxes(view)[0].Text = "note";
        Press(window, Key.Escape, RawInputModifiers.None);

        Press(window, Key.Down, RawInputModifiers.None);

        Assert.True(options[1].IsFocused);
        Assert.True(card.Questions[0].Options[0].IsSelected);
        Assert.False(card.Questions[0].Options[1].IsSelected);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Escape_in_other_parks_on_the_other_row_and_enter_reopens_the_field() => SharedUi.RunAsync(() =>
    {
        Card(out var view, out var window);
        var field = view.GetVisualDescendants()
            .OfType<TextBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "question-other-text");
        var row = view.GetVisualDescendants()
            .OfType<Border>()
            .Single(border => AutomationProperties.GetAutomationId(border) == "question-other");
        field.Focus();
        SharedUi.Settle(window);

        Press(window, Key.Escape, RawInputModifiers.None);
        Assert.True(row.IsFocused);
        Press(window, Key.Enter, RawInputModifiers.None);
        Assert.True(field.IsFocused);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task An_arrow_the_other_field_cannot_use_lifts_to_the_choice_order() => SharedUi.RunAsync(() =>
    {
        Card(out var view, out var window);
        var field = view.GetVisualDescendants()
            .OfType<TextBox>()
            .Single(box => AutomationProperties.GetAutomationId(box) == "question-other-text");
        field.Focus();
        SharedUi.Settle(window);

        Press(window, Key.Up, RawInputModifiers.None);

        var options = OptionToggles(view);
        Assert.True(options[^1].IsFocused);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Ctrl_enter_submits_from_a_focused_option() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        var options = OptionToggles(view);
        options[1].Focus();
        SharedUi.Settle(window);
        Press(window, Key.Enter, RawInputModifiers.None);

        Press(window, Key.Enter, RawInputModifiers.Control);

        Assert.True(card.IsDecided);
        var answer = Assert.Single(card.Response!.Answers);
        Assert.Equal("The whole file", answer.Answer);
        window.Close();
        return Task.CompletedTask;
    });

    private static ToggleButton[] OptionToggles(QuestionPanelView view) =>
        [.. view.GetVisualDescendants()
            .OfType<ToggleButton>()
            .Where(toggle => AutomationProperties.GetAutomationId(toggle) == "question-option")];


    private static void Press(Window window, Key key, RawInputModifiers modifiers)
    {
        var physical = key switch
        {
            Key.Enter => PhysicalKey.Enter,
            Key.Escape => PhysicalKey.Escape,
            Key.Space => PhysicalKey.Space,
            Key.Up => PhysicalKey.ArrowUp,
            Key.Down => PhysicalKey.ArrowDown,
            Key.Left => PhysicalKey.ArrowLeft,
            Key.Right => PhysicalKey.ArrowRight,
            _ => PhysicalKey.None,
        };
        window.KeyPress(key, modifiers, physical, null);
        SharedUi.Settle(window);
    }

    private static UserQuestionCardViewModel Card(out QuestionPanelView view, out Window window) =>
        Card(
            new UserQuestionRequest("session", null, "main",
            [
                new UserQuestion(
                    "Scope",
                    "Which files?",
                    [new UserQuestionOption("Only the diff", "Review what changed"), new UserQuestionOption("The whole file", "")]),
            ]),
            out view,
            out window);

    private static UserQuestionCardViewModel Card(UserQuestionRequest request, out QuestionPanelView view, out Window window)
    {
        var card = new UserQuestionCardViewModel(request, "会话");
        view = new QuestionPanelView { DataContext = card };
        window = new Window { Width = 720, Height = 640, Content = view };
        window.Styles.Add(new StyleInclude(new Uri("avares://Forge.App/"))
        {
            Source = new Uri("avares://Forge.App/Resources/ChromeStyles.axaml"),
        });
        window.Show();
        SharedUi.Settle(window);
        return card;
    }

    private static TextBox[] NoteBoxes(QuestionPanelView view) =>
        [.. view.GetVisualDescendants()
            .OfType<TextBox>()
            .Where(box => box.IsEffectivelyVisible && AutomationProperties.GetAutomationId(box) == "question-option-note")];


    /// <summary>The control's centre in window coordinates, the space the headless input helpers navigate in.</summary>
    private static Point Centre(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        return centre!.Value;
    }

    /// <summary>One left click at the control's centre, the gesture a person makes on a header button.</summary>
    private static void Click(Window window, Control control)
    {
        var centre = Centre(window, control);
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        SharedUi.Settle(window);
    }
}
