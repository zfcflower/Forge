using Forge.App.Backend;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression: a sub-agent row rebuilt from storage used to read a running child as failed, because the last message a turn
/// in flight leaves in the store is the tool call it is waiting on. The state now comes from the scheduler's live run and the
/// child's own recorded turns; these cases pin what each combination of facts may say.
/// </summary>
public sealed class SubAgentRestoreStateTests
{
    [Fact]
    public void A_live_run_is_running_whatever_the_stored_tail_says()
    {
        Assert.Equal(
            SubAgentRestoreState.Running,
            ForgeSubAgentRestore.Decide(live: true, TurnAt(TurnMetricStatus.Completed, lastSeq: 3), lastSeq: 9));
        Assert.Equal(SubAgentRestoreState.Running, ForgeSubAgentRestore.Decide(live: true, lastTurn: null, lastSeq: 0));
    }

    [Fact]
    public void The_last_recorded_turn_speaks_while_it_covers_the_childs_last_message()
    {
        Assert.Equal(
            SubAgentRestoreState.Completed,
            ForgeSubAgentRestore.Decide(live: false, TurnAt(TurnMetricStatus.Completed, lastSeq: 9), lastSeq: 9));
        // A reply cut at the model's limit is a finished turn, not a failure.
        Assert.Equal(
            SubAgentRestoreState.Completed,
            ForgeSubAgentRestore.Decide(live: false, TurnAt(TurnMetricStatus.Limit, lastSeq: 9), lastSeq: 9));
        Assert.Equal(
            SubAgentRestoreState.Stopped,
            ForgeSubAgentRestore.Decide(live: false, TurnAt(TurnMetricStatus.Stopped, lastSeq: 9), lastSeq: 9));
        Assert.Equal(
            SubAgentRestoreState.Failed,
            ForgeSubAgentRestore.Decide(live: false, TurnAt(TurnMetricStatus.Failed, lastSeq: 9), lastSeq: 9));
    }

    [Fact]
    public void Messages_written_after_the_last_recorded_turn_mean_that_turn_never_recorded_an_ending()
    {
        // The child's stored history ends in a tool call of a turn that was cut off with the process: interrupted, not failed.
        Assert.Equal(
            SubAgentRestoreState.Interrupted,
            ForgeSubAgentRestore.Decide(live: false, TurnAt(TurnMetricStatus.Completed, lastSeq: 3), lastSeq: 9));
        Assert.Equal(
            SubAgentRestoreState.Interrupted,
            ForgeSubAgentRestore.Decide(live: false, lastTurn: null, lastSeq: 9));
    }

    [Fact]
    public void Nothing_stored_claims_nothing()
    {
        Assert.Equal(SubAgentRestoreState.Unknown, ForgeSubAgentRestore.Decide(live: false, lastTurn: null, lastSeq: 0));
    }

    private static TurnMetric TurnAt(TurnMetricStatus status, long? lastSeq) =>
        new(
            "child-session",
            Turn: 1,
            StartedAt: new DateTimeOffset(2026, 12, 31, 13, 0, 0, TimeSpan.Zero),
            EndedAt: new DateTimeOffset(2026, 12, 31, 13, 1, 0, TimeSpan.Zero),
            Status: status,
            LastSeq: lastSeq);
}
