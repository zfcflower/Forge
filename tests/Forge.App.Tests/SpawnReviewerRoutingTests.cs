using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Reviewer kind of <c>spawn_agent</c> is the review pipeline's only entry: it runs the same <see cref="ReviewRunner"/> a
/// person's review runs, so its verdict is parsed, its conclusion recorded and its report
/// shaped — never a bare read-only child whose empty text would report as a completed run. A host
/// without the pipeline refuses the kind instead of starting it bare, and a child of any kind that ends with no text is a
/// failure the receipt names, not a completion with an empty report. The shared construction path
/// for a review of the session's current work lives in the runner.
/// </summary>
public sealed class SpawnReviewerRoutingTests
{
    private const string Session = "s1";

    /// <summary>
    /// A spawn of the reviewer kind runs the review pipeline: the tool result is the review's own start line (the reviewer's
    /// id and what it is reading), a reviewer child is started through the scheduler, and when it answers, its verdict is
    /// parsed and its conclusion recorded. Nothing of the bare-spawn receipt —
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
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, reviewArguments: true);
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
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the badge fix in SubAgentView.axaml."}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        // The reviewer was started through the scheduler like any review, and the tool answered with the review's own
        // start line - agent id and change set included, no spawn receipt.
        var reviewer = Assert.Single(scheduler.Instances);
        Assert.Equal("Reviewer", reviewer.Definition.Name);
        Assert.True(scheduler.HasLiveRuns);
        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            "Review started: Reviewer 'Reviewer-1' (session " + reviewer.SessionId
            + ") is reading 1 file at 1111111 against 2222222. It runs in the background, so there is no verdict yet: its verdict, findings "
            + "and guide arrive later as a `<background-result kind=\"subagent\">` message in this conversation. Advance other work of the task while it reads; when nothing else is left, end your turn instead of waiting - the report starts your next turn "
            + "(subagent {\"action\":\"stop\",\"agentId\":\"Reviewer-1\"} ends it).",
            result.Content);
        Assert.DoesNotContain("still running, so there is no report yet", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("\"steer\"", result.Content, StringComparison.Ordinal);

        // The reviewer answers: its verdict is parsed out of its text and its conclusion recorded, the way the pipeline does
        // for any review. A spawned branch review has no step, so the conclusion carries none.
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"The change does what the task says.\",\"findings\":[]}\n```");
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
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, reviewArguments: false);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the badge fix."}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Equal(
            "spawn_agent cannot start a Reviewer on this host: it has no review pipeline, so the reviewer's text would never "
            + "be parsed into a verdict and its findings would never be recorded. Spawn a Scout for read-only analysis instead.",
            result.Content);
        Assert.Empty(scheduler.Instances);

        // The catalogue keeps the kind: the tool still describes it, and the review pipeline (or a later host with one) runs it.
        Assert.Contains("Reviewer:", tool.Definition.Description, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Reviewer takes a per-spawn model override like every kind: the caller's instruction wins over the kind's configured
    /// settings and the review runs on it. The baseline the resolver reads is the scheduler's current definition, so a
    /// thinking-only override keeps the model the settings page carries now.
    /// </summary>
    [Fact]
    public async Task A_reviewer_spawn_runs_the_model_the_caller_names_and_resolves_against_the_current_kind()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        SpawnModelRequest? asked = null;
        var picked = new ModelSettings("picked", ThinkingEffort.High, null, "probe");
        var tool = new SpawnAgentTool(
            scheduler,
            scheduler.Kinds,
            request =>
            {
                asked = request;
                return SpawnModelChoice.Resolved(picked);
            },
            reviewRunner: new ReviewRunner(scheduler, new ChangeSets()),
            reviewArguments: true);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the badge fix.","model":"picked","thinking":"high"}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.False(result.IsError, result.Content);
        Assert.Contains("Review started", result.Content, StringComparison.Ordinal);
        Assert.NotNull(asked);
        Assert.Equal("m", asked.Current.Model);
        var reviewer = Assert.Single(scheduler.Instances);
        Assert.Equal(picked, reviewer.Definition.Model);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
    }

    /// <summary>
    /// A saved Reviewer default reaches the next review without a host rebuild: the runner reads the scheduler's current
    /// definition at start. A reviewer that ran the old model is not continued - a continued instance keeps its model - so the
    /// changed model also splits the reuse pool.
    /// </summary>
    [Fact]
    public async Task A_review_after_a_settings_change_uses_the_new_model_and_a_new_reviewer()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var runner = new ReviewRunner(scheduler, new ChangeSets());
        var delivered = new SemaphoreSlim(0);
        scheduler.BackgroundReports = _ =>
        {
            delivered.Release();
            return ValueTask.CompletedTask;
        };

        var context = new ToolContext(Session, "wd") { AgentId = "main" };
        var first = await runner.RunAsync(ReviewRunner.BranchReview(context, "main", NoOpAgentEventSink.Instance, intent: "review the badge"), ct);
        Assert.Equal(ReviewRunStatus.Started, first.Status);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await delivered.WaitAsync(TimeSpan.FromMinutes(1), ct);

        // The settings page moves the Reviewer to another model: the next review reads it when it starts.
        scheduler.SetCatalog(new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m2"), ToolPermissions.FromAllowList(["read"]))]));
        var second = await runner.RunAsync(ReviewRunner.BranchReview(context, "main", NoOpAgentEventSink.Instance, intent: "review the badge"), ct);
        Assert.Equal(ReviewRunStatus.Started, second.Status);
        await delivered.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(2, scheduler.Instances.Count);
        var models = scheduler.Instances.Select(static instance => instance.Definition.Model.Model).OrderBy(static model => model, StringComparer.Ordinal).ToArray();
        Assert.Equal(["m", "m2"], models);
    }

    /// <summary>
    /// A review request on any other kind is refused instead of silently dropped: a Worker must not run a review nobody asked
    /// for, and a caller that sent <c>review</c> must learn its delegation never happened.
    /// </summary>
    [Fact]
    public async Task A_review_object_on_another_kind_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(
            [
                new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"])),
                new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"])),
            ]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: new ReviewRunner(scheduler, new ChangeSets()), reviewArguments: true);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Worker","task":"Implement the badge","review":{"stepId":"1"}}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Equal(
            "spawn_agent's 'review' object only applies to kind \"Reviewer\": drop it, or name the Reviewer to review the change set.",
            result.Content);
        Assert.Empty(scheduler.Instances);
    }

    /// <summary>
    /// The review arguments are a host capability, not a constant: a host whose review arguments are switched off keeps the
    /// Reviewer kind for branch reviews but must not offer (or accept) a <c>review</c> object. The definition is what a model
    /// reads, so its schema is the observable answer.
    /// </summary>
    [Fact]
    public async Task Review_arguments_are_offered_only_when_the_host_offers_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var runner = new ReviewRunner(scheduler, new ChangeSets());
        var off = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, reviewArguments: false);
        var on = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, reviewArguments: true);

        Assert.DoesNotContain("\"review\"", off.Definition.InputSchemaJson, StringComparison.Ordinal);
        Assert.Contains("\"review\"", on.Definition.InputSchemaJson, StringComparison.Ordinal);
        // The schema is composed from parts, so both shapes must still be valid JSON for every provider that forwards it raw.
        using var offSchema = JsonDocument.Parse(off.Definition.InputSchemaJson);
        using var onSchema = JsonDocument.Parse(on.Definition.InputSchemaJson);
        Assert.Equal(JsonValueKind.Object, offSchema.RootElement.ValueKind);
        Assert.Equal(JsonValueKind.Object, onSchema.RootElement.ValueKind);
        Assert.True(onSchema.RootElement.GetProperty("properties").TryGetProperty("review", out _));
        Assert.False(offSchema.RootElement.GetProperty("properties").TryGetProperty("review", out _));

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await off.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the step","review":{"stepId":"1"}}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Contains("step reviews are switched off", result.Content, StringComparison.Ordinal);
        Assert.Empty(scheduler.Instances);
    }

    /// <summary>
    /// A branch review from a spawn is not bound to a worktree fingerprint: it answers no completion gate, so taking one would
    /// be a probe nobody reads (the binding rule lives in <see cref="ReviewRunner.BranchReview"/>). It runs with the review
    /// arguments switched off too: the Reviewer kind is a pipeline capability, not a review-argument one.
    /// </summary>
    [Fact]
    public async Task A_branch_review_from_a_spawn_binds_no_worktree_fingerprint()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var probe = new CountingProbe();
        var runner = new ReviewRunner(scheduler, new ChangeSets(), changeProbe: probe);
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, reviewArguments: false);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the badge fix in SubAgentView.axaml."}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);
        Assert.False(result.IsError, result.Content);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(0, probe.Calls);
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
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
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
            NoOpAgentEventSink.Instance,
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
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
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

    /// <summary>A probe that records any use: a branch review must take no fingerprint at all.</summary>
    private sealed class CountingProbe : IStepChangeProbe
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new StepChangeProbe(StepChangeState.Dirty, "1 change", "T1"));
        }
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
