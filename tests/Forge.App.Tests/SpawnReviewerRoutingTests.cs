using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The two ways a model starts a review are one pipeline: <c>spawn_agent</c> of the reviewer kind runs the same
/// <see cref="ReviewRunner"/> <c>request_review</c> runs, so its verdict is parsed, its conclusion recorded and its report
/// shaped — never a bare read-only child whose empty text would report as a completed run (forge-core-sessions/R8). A host
/// without the pipeline refuses the kind instead of starting it bare, and a child of any kind that ends with no text is a
/// failure the receipt names, not a completion with an empty report (forge-core-loop/R14). The shared construction path
/// for a review of the session's current work lives in the runner (forge-core-sessions/R8).
/// </summary>
public sealed class SpawnReviewerRoutingTests
{
    private const string Session = "s1";

    /// <summary>
    /// A spawn of the reviewer kind runs the review pipeline: the tool result is the review's own start line (the reviewer's
    /// id and what it is reading), a reviewer child is started through the scheduler, and when it answers, its verdict is
    /// parsed and its conclusion recorded exactly as <c>request_review</c>'s would be. Nothing of the bare-spawn receipt —
    /// "still running, so there is no report yet", the steer/followup/stop pointer — may appear.
    /// </summary>
    [Fact]
    public async Task A_spawn_of_the_reviewer_kind_runs_the_review_pipeline_and_records_its_verdict()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var conclusions = new Conclusions();
        var runner = new ReviewRunner(scheduler, new ChangeSets(), conclusions: conclusions);
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        // One permit for the parent turn and one for the background reviewer: the parent keeps its own while the child runs.
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(new Sink(), "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the badge fix in SubAgentView.axaml."}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        // The reviewer was started through the scheduler like any review, and the tool answered with the review's own
        // start line - the same text request_review answers with, agent id and change set included, no spawn receipt.
        var reviewer = Assert.Single(scheduler.Instances);
        Assert.Equal("Reviewer", reviewer.Definition.Name);
        Assert.True(scheduler.HasLiveRuns);
        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "Review started: Reviewer 'Reviewer-1' (session " + reviewer.SessionId
            + ") is reading 1 file at 1111111 against 2222222. It runs in the background, so there is no verdict yet: its findings "
            + "and the verdict line arrive later as a session-reply message in this conversation, and you can keep working meanwhile "
            + "(subagent_stop 'Reviewer-1' ends it).",
            result.Content);
        Assert.DoesNotContain("still running, so there is no report yet", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("subagent_steer", result.Content, StringComparison.Ordinal);

        // The reviewer answers: its verdict is parsed out of its text and its conclusion recorded, the way the pipeline does
        // for request_review. A spawned review has no step, so the conclusion carries none.
        reply.SetResult("verdict: approve\n\nThe change does what the task says.");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Completed, delivery.Status);
        Assert.StartsWith("verdict: approve", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("reviewed: 1111111 · 1 file", delivery.Report, StringComparison.Ordinal);
        var conclusion = Assert.Single(conclusions.Recorded);
        Assert.Equal(ReviewConclusionOutcome.Approve, conclusion.Outcome);
        Assert.Null(conclusion.StepId);
    }

    /// <summary>
    /// A host with no review pipeline refuses the reviewer kind with an explanation instead of starting a bare read-only
    /// child: without the pipeline, the reviewer's text would never be parsed into a verdict and its findings would never be
    /// recorded. The kind itself stays in the catalogue - it is a real agent definition, and a host that does have the
    /// pipeline still runs it.
    /// </summary>
    [Fact]
    public async Task A_spawn_of_the_reviewer_kind_without_a_review_pipeline_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        // The kind declares a usable tools list, so the refusal below can only be the missing pipeline - not the tools gate.
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(new Sink(), "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the badge fix."}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Equal(
            "spawn_agent cannot start a Reviewer on this host: it has no review pipeline, so the reviewer's text would never "
            + "be parsed into a verdict and its findings would never be recorded. Use request_review where available, or spawn "
            + "a Scout for read-only analysis instead.",
            result.Content);
        Assert.Empty(scheduler.Instances);

        // The catalogue keeps the kind: the tool still describes it, and the review pipeline (or a later host with one) runs it.
        Assert.Contains("Reviewer:", tool.Definition.Description, StringComparison.Ordinal);
    }

    /// <summary>
    /// A child that finishes without an error but with no text is a failed run, not a completed one: the receipt says it ended
    /// without any text, carries the explanatory sentence as its report and the short reason on its status line, so the
    /// parent session reads a failure instead of a "completed" report with nothing in it.
    /// </summary>
    [Fact]
    public async Task A_child_that_ends_with_no_text_fails_instead_of_completing()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        // A stand-in for the loop whose run ends normally but says nothing: no exception, no stop, no text.
        scheduler.Runner = (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            instance.Add(ChatMessage.Assistant(string.Empty), 2);
            return Task.FromResult(new AgentRunResult(string.Empty, TokenUsage.Empty, StopReason.EndTurn));
        };
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        var started = await scheduler.StartBackgroundAsync(
            "Worker",
            "summarise the repository",
            resumeId: null,
            new ToolContext(Session, "wd"),
            new Sink(),
            "root",
            ct: ct);
        Assert.Null(started.Refusal);

        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Failed, delivery.Status);
        Assert.Equal("the sub-agent ended without any text", delivery.Reason);
        Assert.Equal(
            "Sub-agent 'Worker-1' ended without any text: it produced nothing to report. Start it again, or give it a narrower task.",
            delivery.Report);
    }

    /// <summary>A scheduler whose reviewer kind declares a usable tools list, driven by a scripted runner that answers on demand.</summary>
    private static SubAgentScheduler Scheduler(TaskCompletionSource<string> reply)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        // A stand-in for the loop: the reviewer reads until the case lets it answer (a stop cancels the wait).
        scheduler.Runner = async (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private sealed class Sink : IAgentEventSink
    {
        public void Emit(AgentEvent value)
        {
        }
    }

    /// <summary>A change set Core would get from the app's git layer: one file against a base.</summary>
    private sealed class ChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = [new ReviewChangedFile("src/Forge.App/Views/SubAgentView.axaml", "modified", false)],
                DiffText = """
                    --- a/src/Forge.App/Views/SubAgentView.axaml
                    +++ b/src/Forge.App/Views/SubAgentView.axaml
                    @@ -1 +1 @@
                    -<TextBlock Text="7"/>
                    +<TextBlock Text="7" TextAlignment="Center"/>
                    """,
            }));
    }

    private sealed class Conclusions : IReviewConclusionStore
    {
        public List<NewReviewConclusion> Recorded { get; } = [];

        public Task<ReviewConclusion> AddAsync(NewReviewConclusion conclusion, CancellationToken ct = default)
        {
            Recorded.Add(conclusion);
            return Task.FromResult(new ReviewConclusion(
                Recorded.Count,
                conclusion.WorkspacePath,
                conclusion.SessionId,
                conclusion.StepId,
                conclusion.Base,
                conclusion.HeadCommit,
                conclusion.Outcome,
                conclusion.Text,
                DateTimeOffset.UnixEpoch));
        }

        public Task<IReadOnlyList<ReviewConclusion>> ListAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReviewConclusion>>([]);
    }
}
