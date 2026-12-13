using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The model line of a sub-agent round (forge-app-sessions「转录与渲染」): the panel's floating status row names the model that ran
/// the round the transcript is on, and how long that round has been running — it appears with the round (a task waiting for a run
/// slot has run nothing) and freezes on the round's own wall clock when the round ends, the number its round-end row prints as
/// "耗时". The round itself no longer repeats it above the task bubble.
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
        transcript.AddUserMessage("find the tests that depend on the clock", At);

        // The line belongs to the round, not to the task: a child still queued for a slot has run nothing yet.
        Assert.False(transcript.HasRoundHeader);
        Assert.Equal(string.Empty, transcript.RoundHeader);

        var card = transcript.BeginTurn(At, closePrevious: true);

        // The reference is the round-end row's own (provider/model:step, the step a live child now carries from its start
        // event), followed by the round's live clock.
        Assert.True(transcript.HasRoundHeader);
        Assert.StartsWith("probe/child-model:high · ", transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(RunningWord, transcript.RoundHeader, StringComparison.Ordinal);

        card.Finish(TimeSpan.FromSeconds(2), null);

        // Frozen on the round's wall clock, the same number the round-end row shows, and no longer worded as running.
        Assert.Contains(ElapsedWord, transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(TextFormat.Elapsed(TimeSpan.FromSeconds(2)), transcript.RoundHeader, StringComparison.Ordinal);
        Assert.DoesNotContain(RunningWord, transcript.RoundHeader, StringComparison.Ordinal);
    }
}
