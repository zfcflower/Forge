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

// The ask_user card's own content: the about line the agent must write, and the note the user adds to one picked option.
// The note has to survive three trips - panel view model to the tool result, the result text to the transcript card, and
// the option it belongs to - so each trip is pinned here.
public sealed class QuestionCardTests
{
    private const string Arguments = """
        {"questions":[{"header":"Scope","question":"Which files?","about":"Decides how much of the change the review reads.","options":[
          {"label":"Only the diff","description":"Review what changed"},
          {"label":"The whole file","description":"Read every line"}]}]}
        """;

    [Fact]
    public async Task The_tool_reports_a_note_on_its_own_line_under_the_option_it_explains()
    {
        var handler = new StubQuestionHandler(new UserQuestionResponse(
            UserQuestionOutcome.Answered,
            [new UserQuestionAnswer("q1", ["Only the diff"], Notes: [new UserQuestionOptionNote("Only the diff", "also read\nthe tests")])]));
        var tool = new AskUserTool(handler);

        var result = await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, Arguments),
            new ToolContext("session", Path.GetTempPath()),
            CancellationToken.None);

        Assert.False(result.IsError);
        // The note is one line of its own, so it never reads as another pick; its line break folds into a space.
        Assert.Equal("Scope: Only the diff\n  note Only the diff: also read the tests", result.Content);
        Assert.Equal("Decides how much of the change the review reads.", handler.Request?.Questions[0].About);
    }

    [Fact]
    public async Task A_question_without_its_about_is_refused_before_a_card_is_shown()
    {
        var handler = new StubQuestionHandler(UserQuestionResponse.Declined);
        var tool = new AskUserTool(handler);

        var result = await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, """
                {"questions":[{"header":"Scope","question":"Which files?","options":[{"label":"a"},{"label":"b"}]}]}
                """),
            new ToolContext("session", Path.GetTempPath()),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("ask_user: question 1: requires a non-empty 'about'.", result.Content);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void The_transcript_card_keeps_the_about_line_and_puts_each_note_under_its_option()
    {
        var row = new ToolRowViewModel(
            "ask_user",
            """
            {"questions":[{"header":"Files","question":"Which?","about":"Decides the review's reach.","multiSelect":true,"options":[
              {"label":"a.cs"},{"label":"b.cs"},{"label":"c.cs"}]}]}
            """);
        row.Complete(new ToolResult(
            [new TextBlock("Files: a.cs, c.cs\n  note a.cs: keep the parser\n  note c.cs: rename only")]));

        var question = Assert.Single(row.QuestionItems);
        Assert.Equal("Decides the review's reach.", question.About);
        var notes = question.Options.Select(option => (option.Label, option.Note)).ToArray();
        Assert.Equal([("a.cs", "keep the parser"), ("b.cs", string.Empty), ("c.cs", "rename only")], notes);
    }

    [Fact]
    public void A_note_stays_on_the_picked_label_even_when_the_note_text_starts_with_another_label()
    {
        // "A: B" is offered but not picked, and the note on "A" happens to start with "B: ": the note rides on the pick
        // the user made, never on the longer label its line could also be read as.
        var row = new ToolRowViewModel(
            "ask_user",
            """{"questions":[{"header":"Scope","question":"Which?","about":"Decides the reach.","options":[{"label":"A"},{"label":"A: B"}]}]}""");
        row.Complete(new ToolResult([new TextBlock("Scope: A\n  note A: B: keep the parser")]));

        var question = Assert.Single(row.QuestionItems);
        Assert.Equal(["A"], question.Options.Where(option => option.IsChosen).Select(option => option.Label));
        Assert.Equal("B: keep the parser", question.Options[0].Note);
        Assert.Equal(string.Empty, question.Options[1].Note);
    }

    // forge-app-sessions/「耗时取自事件本身」
    [Fact]
    public async Task Ask_user_RunElapsed_records_only_active_time_and_excludes_user_wait()
    {
        var clock = new SteppingClock(TimeSpan.FromMilliseconds(5));
        var handler = new WaitingQuestionHandler(
            () => clock.Advance(TimeSpan.FromMinutes(5)),
            _ => new UserQuestionResponse(
                UserQuestionOutcome.Answered,
                [new UserQuestionAnswer("q1", ["Only the diff"])]));
        var tool = new AskUserTool(handler, clock);

        var result = await tool.InvokeAsync(
            new ToolCall("call", AskUserTool.Name, Arguments),
            new ToolContext("session", Path.GetTempPath()),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        // Pre-wait parse step (5ms) + post-wait format step (5ms) count; the 5-minute user wait does not.
        Assert.Equal(TimeSpan.FromMilliseconds(10), result.RunElapsed);
    }

    // forge-app-sessions/「耗时取自事件本身」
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
        Assert.Equal("cancelled", cancelled.Content);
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
/// The note box belongs to a pick: it opens under a picked option only, clicking it never unpicks, and what it holds
/// travels with that option alone.
/// </summary>
[Collection("forge-app-ui")]
public sealed class QuestionPanelNoteTests
{
    [Fact]
    public Task The_note_box_opens_only_under_a_picked_option_and_clicking_it_keeps_the_pick() => SharedUi.RunAsync(() =>
    {
        var card = Card(out var view, out var window);
        var boxes = NoteBoxes(view);
        Assert.Equal(2, boxes.Length);
        Assert.All(boxes, box => Assert.False(box.IsEffectivelyVisible));

        var option = card.Questions[0].Options[0];
        option.IsSelected = true;
        SharedUi.Settle(window);
        Assert.True(boxes[0].IsEffectivelyVisible);
        Assert.False(boxes[1].IsEffectivelyVisible);

        // The box sits outside the option's toggle card: clicking it types into it and never unpicks the answer it explains.
        var centre = Centre(window, boxes[0]);
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        SharedUi.Settle(window);
        Assert.True(option.IsSelected);
        Assert.True(boxes[0].IsFocused);

        // Only a picked option's note reaches the agent, and the padding the user typed is not part of it.
        option.Note = "  only the parser  ";
        var answer = card.Questions[0].ToAnswer();
        Assert.Equal(["Only the diff"], answer.Selected);
        Assert.Equal("only the parser", Assert.Single(answer.Notes!).Text);
        Assert.Equal("Only the diff", answer.Notes![0].Label);

        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_new_pick_unpicks_the_old_one_on_screen_and_leaves_its_note_behind() => SharedUi.RunAsync(() =>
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

        // Single select: the second pick clears the first in the view as well as in the answer.
        card.Questions[0].Options[1].IsSelected = true;
        SharedUi.Settle(window);
        Assert.False(toggles[0].IsChecked);
        Assert.True(toggles[1].IsChecked);

        var answer = card.Questions[0].ToAnswer();
        Assert.Equal(["The whole file"], answer.Selected);
        Assert.Null(answer.Notes);

        window.Close();
        return Task.CompletedTask;
    });

    private static UserQuestionCardViewModel Card(out QuestionPanelView view, out Window window)
    {
        var request = new UserQuestionRequest("session", null, "main",
        [
            new UserQuestion(
                "q",
                "Scope",
                "Which files?",
                "Decides how much of the change the review reads.",
                [new UserQuestionOption("Only the diff", "Review what changed"), new UserQuestionOption("The whole file")]),
        ]);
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
            .Where(box => AutomationProperties.GetAutomationId(box) == "question-option-note")];

    /// <summary>The control's centre in window coordinates, the space the headless input helpers navigate in.</summary>
    private static Point Centre(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.NotNull(centre);
        return centre!.Value;
    }
}