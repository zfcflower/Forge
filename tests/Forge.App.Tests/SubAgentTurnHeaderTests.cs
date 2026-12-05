using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The model line above a sub-agent round's task bubble (forge-app-sessions「转录与渲染」): a child's round draws no header row
/// of its own, so the message row that opened it says which model ran the round and how long it has been running. The line
/// appears with the round (a task waiting for a run slot has no model yet) and freezes on the round's own wall clock when the
/// round ends - the number its round-end row prints as "耗时". A main-session round has no such line: its round-end row already
/// carries the model, and the message row has no turn attached at all.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentTurnHeaderTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The word a round uses before the clock while it runs, without the placeholder filled in.</summary>
    private static string RunningWord => SessionStrings.TurnHeaderRunning(string.Empty).Trim();

    /// <summary>The same word once the round ended.</summary>
    private static string ElapsedWord => SessionStrings.TurnHeaderElapsed(string.Empty).Trim();

    [Fact]
    // forge-app-sessions/R10
    public void A_childs_round_names_the_model_that_ran_it_and_freezes_its_own_clock()
    {
        // The tab installs the stamp itself, so this also guards the wiring from the run's start event (provider, model and
        // the reasoning step) into every round the transcript begins.
        var agent = new SubAgentViewModel(
            "session",
            "Worker-1",
            "child-session",
            "Worker",
            "find the tests that depend on the clock",
            "child-model",
            stopRequested: null,
            providerId: "probe")
        {
            Thinking = ThinkingEffort.High,
        };
        var transcript = agent.Transcript;
        var task = transcript.AddUserMessage("find the tests that depend on the clock", At);

        // The line belongs to the round, not to the task: a child still queued for a slot has run nothing yet.
        Assert.False(task.HasTurnHeader);
        Assert.Equal(string.Empty, task.TurnHeader);

        var card = transcript.BeginTurn(At, closePrevious: true);

        // The reference is the round-end row's own (provider/model:step, the step a live child now carries from its start
        // event), followed by the round's live clock.
        Assert.True(task.HasTurnHeader);
        Assert.StartsWith("probe/child-model:high · ", task.TurnHeader, StringComparison.Ordinal);
        Assert.Contains(RunningWord, task.TurnHeader, StringComparison.Ordinal);

        card.Finish(TimeSpan.FromSeconds(2), null);

        // Frozen on the round's wall clock, the same number the round-end row shows, and no longer worded as running.
        Assert.Contains(ElapsedWord, task.TurnHeader, StringComparison.Ordinal);
        Assert.Contains(TextFormat.Elapsed(TimeSpan.FromSeconds(2)), task.TurnHeader, StringComparison.Ordinal);
        Assert.DoesNotContain(RunningWord, task.TurnHeader, StringComparison.Ordinal);
    }

    [Fact]
    // forge-app-sessions/R10
    public void A_main_session_message_carries_no_model_line()
    {
        // The root's rounds keep their numbers on the meta line and their model on the round-end row; the message row must not
        // grow a second copy of it just because a card followed the message.
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        var message = transcript.AddUserMessage("look at the failing build", At);
        var card = transcript.BeginTurn(At);

        card.Finish(TimeSpan.FromSeconds(1), null);

        Assert.False(message.HasTurnHeader);
        Assert.Equal(string.Empty, message.TurnHeader);
    }
}
