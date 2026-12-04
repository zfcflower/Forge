using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A spawned child's events have exactly one destination: the session's own funnel when the host gave one, the launching
/// turn's sink only when it did not (a script, a test, the bench). Both at once is what this pins off - a terminal event
/// processed twice loses the run's baseline on the second pass, and a text delta carries no run identity a consumer could
/// de-duplicate by (forge-core-loop "作用域是会话的 Agent 树").
/// </summary>
public sealed class SessionOwnedSinkTests
{
    [Fact]
    public void The_session_funnel_takes_the_event_and_the_launching_run_does_not()
    {
        var run = new Recorder();
        var session = new Recorder();
        var sink = new SessionOwnedSink(run, session.Emit);

        sink.Emit(new AgentTextDelta("Worker-1", "half a sentence"));

        Assert.Empty(run.Events);
        Assert.Equal(["Worker-1: half a sentence"], session.Events);
    }

    [Fact]
    public void A_host_without_a_session_funnel_still_reaches_the_launching_run()
    {
        var run = new Recorder();
        var sink = new SessionOwnedSink(run, session: null);

        sink.Emit(new AgentTextDelta("Worker-1", "half a sentence"));

        Assert.Equal(["Worker-1: half a sentence"], run.Events);
    }

    private sealed class Recorder : IAgentEventSink
    {
        public List<string> Events { get; } = [];

        public void Emit(AgentEvent value) =>
            Events.Add(value is AgentTextDelta delta ? $"{delta.AgentId}: {delta.Text}" : value.AgentId);
    }
}
