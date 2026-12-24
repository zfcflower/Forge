using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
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
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, stepReviews: true);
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
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: null, stepReviews: false);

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
            stepReviews: true);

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
        var first = await runner.RunAsync(ReviewRunner.ScopeReview(context, "main", NoOpAgentEventSink.Instance, intent: "review the badge", scope: new ReviewScope.Branch()), ct);
        Assert.Equal(ReviewRunStatus.Started, first.Status);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await delivered.WaitAsync(TimeSpan.FromMinutes(1), ct);

        // The settings page moves the Reviewer to another model: the next review reads it when it starts.
        scheduler.SetCatalog(new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m2"), ToolPermissions.FromAllowList(["read"]))]));
        var second = await runner.RunAsync(ReviewRunner.ScopeReview(context, "main", NoOpAgentEventSink.Instance, intent: "review the badge", scope: new ReviewScope.Branch()), ct);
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
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: new ReviewRunner(scheduler, new ChangeSets()), stepReviews: true);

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
            ToolArgumentError.Refusal(
                "spawn_agent",
                "the 'review' object only applies to kind \"Reviewer\": drop it, or name the Reviewer to review the change set."),
            result.Content);
        Assert.Empty(scheduler.Instances);
    }

    /// <summary>
    /// The scope fields of <c>review</c> are offered whenever the host has a review pipeline, so a review the user asks for is
    /// never blocked by the switch; <c>stepId</c> (and the runtime acceptance of it) is the one thing
    /// <c>agentReviewEnabled</c> gates. The definition is what a model reads, so its schema is the observable answer.
    /// </summary>
    [Fact]
    public async Task Review_scope_fields_are_always_offered_and_stepId_only_while_step_reviews_are_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var runner = new ReviewRunner(scheduler, new ChangeSets());
        var off = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, stepReviews: false);
        var on = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, stepReviews: true);

        // The schema is composed from parts, so both shapes must still be valid JSON for every provider that forwards it raw.
        using var offSchema = JsonDocument.Parse(off.Definition.InputSchemaJson);
        using var onSchema = JsonDocument.Parse(on.Definition.InputSchemaJson);
        Assert.Equal(JsonValueKind.Object, offSchema.RootElement.ValueKind);
        Assert.Equal(JsonValueKind.Object, onSchema.RootElement.ValueKind);
        var offFields = offSchema.RootElement.GetProperty("properties").GetProperty("review").GetProperty("properties");
        var onFields = onSchema.RootElement.GetProperty("properties").GetProperty("review").GetProperty("properties");
        foreach (var field in new[] { "base", "to", "commit", "uncommitted", "steps", "paths", "focus" })
        {
            Assert.True(offFields.TryGetProperty(field, out _), field);
            Assert.True(onFields.TryGetProperty(field, out _), field);
        }

        Assert.False(offFields.TryGetProperty("stepId", out _));
        Assert.True(onFields.TryGetProperty("stepId", out _));
        Assert.DoesNotContain("review.stepId", off.Definition.Description, StringComparison.Ordinal);
        Assert.Contains("review.stepId", on.Definition.Description, StringComparison.Ordinal);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await off.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check the step","review":{"stepId":"1"}}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Contains("agent-triggered step reviews are switched off", result.Content, StringComparison.Ordinal);
        Assert.Empty(scheduler.Instances);
    }

    /// <summary>
    /// A branch review from a spawn runs with the review arguments switched off too: the Reviewer kind is a pipeline
    /// capability, not a review-argument one.
    /// </summary>
    [Fact]
    public async Task A_branch_review_from_a_spawn_runs_with_review_arguments_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var runner = new ReviewRunner(scheduler, new ChangeSets());
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, stepReviews: false);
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
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Completed, delivery.Status);
        Assert.StartsWith("verdict: approve", delivery.Report, StringComparison.Ordinal);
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

    [Fact]
    public void SpawnReviewRequest_mirrors_the_review_schema_parameters()
    {
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var tool = new SpawnAgentTool(
            scheduler,
            scheduler.Kinds,
            spawnModels: null,
            reviewRunner: new ReviewRunner(scheduler, new ChangeSets()),
            stepReviews: true);

        using var schema = JsonDocument.Parse(tool.Definition.InputSchemaJson);
        var schemaParameters = schema.RootElement.GetProperty("properties")
            .GetProperty("review")
            .GetProperty("properties")
            .EnumerateObject()
            .Select(static property => property.Name)
            .ToArray();
        var requestParameters = typeof(Forge.Scripting.Tools.SpawnReviewRequest)
            .GetConstructors()
            .Single()
            .GetParameters()
            .Select(static parameter => parameter.Name!)
            .ToArray();

        Assert.Equal(schemaParameters, requestParameters);
    }

    [Theory]
    [InlineData("""{"base":"main..HEAD"}""", "'review.base' takes one revision, not a range; pass 'base' and 'to' separately")]
    [InlineData("""{"to":"HEAD"}""", "'review.to' needs 'review.base' (to review one commit, pass 'review.commit')")]
    [InlineData("""{"base":"main","commit":"HEAD"}""", "'review.commit' cannot be combined with 'review.base' or 'review.to'")]
    [InlineData("""{"uncommitted":true,"base":"main"}""", "'review.uncommitted' cannot be combined with base, to, commit or steps")]
    [InlineData("""{"steps":["s1"],"base":"main"}""", "'review.steps' cannot be combined with base, to or commit")]
    [InlineData("""{"steps":[]}""", "'review.steps' must name at least one checklist step id")]
    [InlineData("""{"steps":["","  "]}""", "'review.steps' must name at least one checklist step id")]
    public async Task Review_scope_arguments_are_validated_before_any_review_starts(string review, string expectedError)
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: new ReviewRunner(scheduler, new ChangeSets()), stepReviews: true);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, $$"""{"kind":"Reviewer","task":"Check it","review":{{review}}}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Equal(ToolArgumentError.Refusal("spawn_agent", expectedError), result.Content);
        Assert.Empty(scheduler.Instances);
    }

    [Fact]
    public async Task Review_stepId_cannot_be_combined_with_a_scope_selection()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: new ReviewRunner(scheduler, new ChangeSets()), stepReviews: true);

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var result = await tool.InvokeAsync(
            new ToolCall("spawn", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check it","review":{"stepId":"1","base":"main"}}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.True(result.IsError, result.Content);
        Assert.Equal(
            ToolArgumentError.Refusal(
                "spawn_agent",
                "'review.stepId' cannot be combined with base, to, commit, uncommitted or steps: a step review covers the step's own change set."),
            result.Content);
        Assert.Empty(scheduler.Instances);
    }

    [Fact]
    public async Task A_scope_review_forwards_the_scope_paths_and_focus_to_the_change_set_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var requests = new List<ReviewChangeSetRequest>();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var runner = new ReviewRunner(scheduler, new RecordingChangeSets(requests));
        var tool = new SpawnAgentTool(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, stepReviews: false);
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
            new ToolCall(
                "spawn",
                SpawnAgentTool.Name,
                """{"kind":"Reviewer","task":"Check the range","review":{"base":"f682ceb7","to":"aaf7fa80","paths":["src/A.cs"],"focus":"leases"}}"""),
            new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" },
            ct);

        Assert.False(result.IsError, result.Content);
        var request = Assert.Single(requests);
        var range = Assert.IsType<ReviewScope.CommitRange>(request.Scope);
        Assert.Equal("f682ceb7", range.From);
        Assert.Equal("aaf7fa80", range.To);
        Assert.Equal(["src/A.cs"], request.Paths);
        Assert.NotNull(request);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Completed, delivery.Status);
    }

    [Fact]
    public async Task An_empty_scope_review_points_at_the_scope_arguments_instead_of_dead_ending()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var runner = new ReviewRunner(scheduler, new EmptyChangeSets());

        var branch = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, "wd"), "main", NoOpAgentEventSink.Instance, "Review the branch", new ReviewScope.Branch()),
            ct);
        Assert.Equal(ReviewRunStatus.NothingToReview, branch.Status);
        Assert.Contains("the branch and the uncommitted tree against 1111111 contain no change", branch.Text, StringComparison.Ordinal);
        Assert.Contains("review.commit, review.base + review.to, or review.steps", branch.Text, StringComparison.Ordinal);
        Assert.Empty(scheduler.Instances);

        var uncommitted = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, "wd"), "main", NoOpAgentEventSink.Instance, "Review the worktree", new ReviewScope.Uncommitted()),
            ct);
        Assert.Equal(ReviewRunStatus.NothingToReview, uncommitted.Status);
        Assert.Contains("the working tree has no uncommitted changes against HEAD", uncommitted.Text, StringComparison.Ordinal);
        Assert.Contains("omit review.uncommitted", uncommitted.Text, StringComparison.Ordinal);
        Assert.Empty(scheduler.Instances);
    }

    [Fact]
    public async Task Review_steps_resolves_listed_steps_into_a_commit_scope_and_tells_the_reviewer_what_they_were()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = TempDirectories.Create("forge-review-steps-");
        try
        {
            await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos"));
            var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
            var step = await todos.AddAsync(new TodoAddRequest(Session, "Wire parser", GroupId: group.Id), ct);
            await todos.UpdateAsync(
                step.Id,
                null,
                TodoStatus.Done,
                null,
                new TodoStepFields(Summary: "Parser wired", Verification: "dotnet test passed"),
                ct);
            await todos.SetCommitResultAsync(step.Id, "aaaa1111", null, ct);
            await todos.SetCommitResultAsync(step.Id, "bbbb2222", null, ct);

            var requests = new List<ReviewChangeSetRequest>();
            var prompts = new List<string>();
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var scheduler = Scheduler(reply, prompts);
            var runner = new ReviewRunner(scheduler, new RecordingChangeSets(requests), todos);
            var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
            scheduler.BackgroundReports = report =>
            {
                reported.TrySetResult(report);
                return ValueTask.CompletedTask;
            };

            var run = await runner.RunAsync(
                ReviewRunner.ScopeReview(
                    new ToolContext(Session, dir),
                    "main",
                    NoOpAgentEventSink.Instance,
                    "Review the steps the user named",
                    new ReviewScope.StepSet([step.Id])),
                ct);

            Assert.Equal(ReviewRunStatus.Started, run.Status);
            var request = Assert.Single(requests);
            var set = Assert.IsType<ReviewScope.CommitSet>(request.Scope);
            Assert.Equal(["aaaa1111", "bbbb2222"], set.Revisions);
            var prompt = Assert.Single(prompts);
            Assert.Contains("Steps covered by this scope:", prompt, StringComparison.Ordinal);
            Assert.Contains("- " + step.Id + ": Wire parser (commits aaaa111, bbbb222)", prompt, StringComparison.Ordinal);
            Assert.Contains("  summary: Parser wired", prompt, StringComparison.Ordinal);
            Assert.Contains("  verification: dotnet test passed", prompt, StringComparison.Ordinal);

            reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
            var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            Assert.Equal(SessionReplyStatus.Completed, delivery.Status);
        }
        finally
        {
            TempDirectories.Delete(dir);
        }
    }

    /// <summary>A scheduler whose reviewer kind declares a usable tools list, driven by a scripted runner that answers on demand.</summary>
    private static SubAgentScheduler Scheduler(TaskCompletionSource<string> reply, List<string>? prompts = null)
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
            prompts?.Add(string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text)));
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private sealed class RecordingChangeSets(List<ReviewChangeSetRequest> requests) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            lock (requests)
            {
                requests.Add(request);
            }

            return new ChangeSets().BuildAsync(request, ct);
        }
    }

    [Fact]
    public async Task A_scope_whose_net_change_is_empty_never_starts_a_reviewer_and_names_the_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        const string baseSha = "2222222222222222222222222222222222222222";
        const string headSha = "1111111111111111111111111111111111111111";
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var runner = new ReviewRunner(scheduler, new EmptyNetChangeSets(baseSha, headSha));

        var commit = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, "wd"), "main", NoOpAgentEventSink.Instance, "Review one commit", new ReviewScope.Commit(headSha)),
            ct);
        Assert.Equal(ReviewRunStatus.NothingToReview, commit.Status);
        Assert.Contains(
            "Nothing to review: commit 1111111 changes nothing against its parent. No reviewer was started.",
            commit.Text,
            StringComparison.Ordinal);

        var range = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, "wd"), "main", NoOpAgentEventSink.Instance, "Review the range", new ReviewScope.CommitRange(baseSha, headSha)),
            ct);
        Assert.Equal(ReviewRunStatus.NothingToReview, range.Status);
        Assert.Contains(
            "Nothing to review: commits 2222222..1111111 contain no net file changes. No reviewer was started.",
            range.Text,
            StringComparison.Ordinal);

        var set = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, "wd"), "main", NoOpAgentEventSink.Instance, "Review the commits", new ReviewScope.CommitSet([baseSha, headSha])),
            ct);
        Assert.Equal(ReviewRunStatus.NothingToReview, set.Status);
        Assert.Contains(
            "Nothing to review: the step commits 2222222..1111111 contain no net file changes. No reviewer was started.",
            set.Text,
            StringComparison.Ordinal);

        var rootSet = await runner.RunAsync(
            ReviewRunner.ScopeReview(new ToolContext(Session, "wd"), "main", NoOpAgentEventSink.Instance, "Review the root commit", new ReviewScope.CommitSet([headSha])),
            ct);
        Assert.Equal(ReviewRunStatus.NothingToReview, rootSet.Status);
        Assert.Contains(
            "Nothing to review: the step commits up to 1111111 contain no net file changes. No reviewer was started.",
            rootSet.Text,
            StringComparison.Ordinal);
        Assert.Empty(scheduler.Instances);
    }

    [Fact]
    public async Task Review_steps_refuses_a_mixed_or_change_less_step_set_before_reading_git()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = TempDirectories.Create("forge-review-steps-refusals-");
        try
        {
            await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos"));
            var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
            var committed = await todos.AddAsync(new TodoAddRequest(Session, "Committed step", GroupId: group.Id), ct);
            await todos.UpdateAsync(committed.Id, null, TodoStatus.Done, null, null, ct);
            await todos.SetCommitResultAsync(committed.Id, "aaaa1111", null, ct);
            var uncommitted = await todos.AddAsync(new TodoAddRequest(Session, "Uncommitted step", GroupId: group.Id), ct);
            await todos.UpdateAsync(uncommitted.Id, null, TodoStatus.Done, null, null, ct);
            await todos.AppendArtifactAsync(uncommitted.Id, new TodoArtifact(TodoArtifactKind.Change, "src/B.cs"), ct);
            var untouched = await todos.AddAsync(new TodoAddRequest(Session, "Checks only", GroupId: group.Id), ct);
            await todos.UpdateAsync(untouched.Id, null, TodoStatus.Done, null, null, ct);

            var requests = new List<ReviewChangeSetRequest>();
            var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            var runner = new ReviewRunner(scheduler, new RecordingChangeSets(requests), todos);
            var context = new ToolContext(Session, dir) { AgentId = "main" };

            var mixed = await runner.RunAsync(
                ReviewRunner.ScopeReview(context, "main", NoOpAgentEventSink.Instance, "Review both steps", new ReviewScope.StepSet([committed.Id, uncommitted.Id])),
                ct);
            Assert.Equal(ReviewRunStatus.Failed, mixed.Status);
            Assert.Equal(
                "'review.steps' mixes committed steps (" + committed.Id + ") with uncommitted steps (" + uncommitted.Id
                + "); review them as two requests - 'review.steps' with the committed steps, and 'review.uncommitted' with 'paths' for the rest - or review the branch.",
                mixed.Text);

            // Explicit review.paths must not turn a change-less step into a branch review of those paths.
            var nothing = await runner.RunAsync(
                ReviewRunner.ScopeReview(context, "main", NoOpAgentEventSink.Instance, "Review the checks step", new ReviewScope.StepSet([untouched.Id]), paths: ["src/A.cs"]),
                ct);
            Assert.Equal(ReviewRunStatus.Failed, nothing.Status);
            Assert.Equal("The steps named in 'review.steps' have no changes to review.", nothing.Text);
            Assert.Empty(requests);
            Assert.Empty(scheduler.Instances);
        }
        finally
        {
            TempDirectories.Delete(dir);
        }
    }

    [Fact]
    public void The_start_line_does_not_name_base_when_the_change_set_starts_at_head()
    {
        var scheduler = Scheduler(new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
        var runner = new ReviewRunner(scheduler, new ChangeSets());
        const string head = "bbbbbbb0000000000000000000000000000000000";
        var changeSet = new ReviewChangeSet
        {
            WorkingDirectory = "wd",
            Scope = new ReviewScope.Uncommitted(),
            Base = head,
            HeadCommit = head,
            WorktreeHead = head,
            IncludesWorktree = true,
            Files = [new ReviewChangedFile("src/A.cs", "modified", false)],
            DiffText = "diff\n+x\n",
        };

        var text = runner.StartText(
            new ReviewRunResult(ReviewRunStatus.Started, "ignored", changeSet, AgentId: "Reviewer-1", ChildSessionId: "child-1"),
            null);

        Assert.Contains("is reading 1 file at bbbbbbb. It runs in the background", text, StringComparison.Ordinal);
        Assert.DoesNotContain("against bbbbbbb", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_split_commit_set_names_no_base_in_its_start_or_result_line()
    {
        var ct = TestContext.Current.CancellationToken;
        const string baseSha = "2222222222222222222222222222222222222222";
        const string headSha = "1111111111111111111111111111111111111111";
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var runner = new ReviewRunner(scheduler, new SplitChangeSets(baseSha, headSha));

        var run = await runner.RunAsync(
            ReviewRunner.ScopeReview(
                new ToolContext(Session, "wd"),
                "main",
                NoOpAgentEventSink.Instance,
                "Review the two commits",
                new ReviewScope.CommitSet([headSha, baseSha])),
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        var startedText = runner.StartText(run, null);
        Assert.Contains("is reading 1 file at 1111111. It runs in the background", startedText, StringComparison.Ordinal);
        Assert.DoesNotContain("against 2222222", startedText, StringComparison.Ordinal);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Completed, delivery.Status);
        Assert.StartsWith("verdict: approve", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("reviewed: 1111111 · 1 file", delivery.Report, StringComparison.Ordinal);
        Assert.DoesNotContain("· base 2222222", delivery.Report, StringComparison.Ordinal);
    }

    private sealed class EmptyChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Scope = request.Scope,
                Base = "1111111111111111111111111111111111111111",
                HeadCommit = "2222222222222222222222222222222222222222",
                Files = [],
                Commits = [],
                DiffText = string.Empty,
            }));
    }

    /// <summary>A change set whose commits exist but whose net file changes are empty (an empty commit, a net-zero range).</summary>
    private sealed class EmptyNetChangeSets(string baseSha, string headSha) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            var revisions = request.Scope is ReviewScope.CommitSet set ? set.Revisions : [headSha];
            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Scope = request.Scope,
                Base = request.Scope is ReviewScope.CommitSet { Revisions.Count: 1 } ? null : baseSha,
                HeadCommit = headSha,
                Files = [],
                Commits = [.. revisions.AsEnumerable().Reverse().Select(static sha => new ReviewCommit(sha, "empty"))],
                DiffText = string.Empty,
            }));
        }
    }

    /// <summary>A change set whose commits were read one by one because they are not one parent chain.</summary>
    private sealed class SplitChangeSets(string baseSha, string headSha) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                Scope = request.Scope,
                Base = baseSha,
                HeadCommit = headSha,
                WorktreeHead = headSha,
                SingleSpan = false,
                Files = [new ReviewChangedFile("src/A.cs", "modified", false)],
                Commits = [new ReviewCommit(headSha, "newer"), new ReviewCommit(baseSha, "older")],
                DiffText = "diff --git a/src/A.cs b/src/A.cs\n+changed\n",
            }));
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
