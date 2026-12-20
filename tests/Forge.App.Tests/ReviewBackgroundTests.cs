using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A step review started through <c>spawn_agent</c>'s Reviewer kind runs in the background: the call returns while the reviewer
/// is still reading, the step it reviews cannot be marked done meanwhile (the gate says the review is still running instead of
/// "there is no verdict", which would start a second review of the same content), and the verdict is recorded in the ledger
/// the gate reads when the report lands. What a review leaves behind - the ledger entry, the conclusion, the pending mark - is
/// asserted here, never the scheduler's internals.
/// </summary>
public sealed class ReviewBackgroundTests : IDisposable
{
    private const string Session = "s1";

    private readonly string dir = TempDirectories.Create("forge-review-background-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    [Fact]
    public async Task The_call_returns_while_the_reviewer_runs_and_its_verdict_lands_when_it_ends()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var probe = new FixedProbe("T1");
        var gate = new StepGate(ledger, probe);
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger, changeProbe: probe));

        var started = await Review(tool, step.Id, ct);

        // Back from the call with the reviewer still reading: no verdict, and the report it waits for is named.
        Assert.False(started.IsError, started.Content);
        Assert.Contains("Review started", started.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("verdict: approve", started.Content, StringComparison.Ordinal);
        Assert.Contains("cannot be marked done before that report", started.Content, StringComparison.Ordinal);
        Assert.True(ledger.TryGetReviewPending(Session, step.Id, out _));
        Assert.Null(ledger.Find(Session, step.Id));
        // The tree counts the review as live from the spawn until its report is handed over: what a surface that must not pull the
        // host out from under a child asks (AgentHost.HasLiveSubAgents: a prompt hot reload refuses on it).
        Assert.True(scheduler.HasLiveRuns);

        // The gate knows a review is running: it refuses, and asks for the report rather than for another review.
        var refused = await gate.CheckAsync(step, "dotnet test → 12 pass", "wd", ct);
        Assert.False(refused.Allowed);
        Assert.Contains("its review is still running", refused.Reason, StringComparison.Ordinal);
        Assert.Contains("background-result", refused.NextStep, StringComparison.Ordinal);

        // The report lands: the verdict is in the ledger under the fingerprint the review was built from, and the step may be done.
        var reports = new List<BackgroundChildReport>();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Captured rather than asserted inside the callback: a throwing assertion here would be swallowed by the report's own
        // guard and the case would pass on nothing.
        var liveWhileReporting = false;
        scheduler.BackgroundReports = report =>
        {
            lock (reports)
            {
                reports.Add(report);
            }

            liveWhileReporting = scheduler.HasLiveRuns;
            reported.TrySetResult();
            return ValueTask.CompletedTask;
        };
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"The change does what the step says.\",\"findings\":[]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
        Assert.True(liveWhileReporting, "the run must still count as live while its report is handed over");
        var record = ledger.Find(Session, step.Id);
        Assert.NotNull(record);
        Assert.Equal(ReviewVerdict.Approve, record.Verdict);
        Assert.Equal("T1", record.Tree);
        var allowed = await gate.CheckAsync(step, "dotnet test → 12 pass", "wd", ct);
        Assert.True(allowed.Allowed, allowed.Reason);

        // The report the parent reads is the review the caller used to get as a tool result.
        var delivered = Assert.Single(reports);
        Assert.Equal(SessionReplyStatus.Completed, delivered.Status);
        Assert.StartsWith("verdict: approve", delivered.Report, StringComparison.Ordinal);
        Assert.Contains("reviewed: ", delivered.Report, StringComparison.Ordinal);
        Assert.Contains("The change does what the step says.", delivered.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_review_that_could_not_be_started_leaves_no_pending_mark()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        // The depth limit refuses the start; nothing runs, so nothing may keep the step gated.
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 0 });
        var ledger = new StepReviewLedger();
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));

        var result = await Review(tool, step.Id, ct);

        Assert.True(result.IsError, result.Content);
        Assert.Contains("could not be started", result.Content, StringComparison.Ordinal);
        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
        Assert.Null(ledger.Find(Session, step.Id));
    }

    [Fact]
    public async Task A_stopped_review_reports_that_it_has_no_verdict_and_keeps_no_mark()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var probe = new FixedProbe("T1");
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger, changeProbe: probe));
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(tool, step.Id, ct);
        var reviewer = Assert.Single(scheduler.Instances);
        Assert.Equal(SubAgentControlResult.Accepted, scheduler.Stop(reviewer.Id, "not needed any more"));

        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(SessionReplyStatus.Stopped, delivery.Status);
        Assert.Contains("stopped before it finished", delivery.Report, StringComparison.Ordinal);
        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
        Assert.Null(ledger.Find(Session, step.Id));
    }

    [Fact]
    public async Task A_running_review_of_content_that_changed_since_says_its_verdict_will_not_cover_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var probe = new MutableProbe("T1");
        var gate = new StepGate(ledger, probe);
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger, changeProbe: probe));
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = _ =>
        {
            reported.TrySetResult();
            return ValueTask.CompletedTask;
        };

        await Review(tool, step.Id, ct);

        // The reviewer is still reading the content it was given, and the worktree has moved on since: its verdict will be
        // rejected as stale the moment it lands, so the gate has to say that instead of letting the model wait for it.
        probe.Tree = "T2";
        var refused = await gate.CheckAsync(step, "dotnet test → 12 pass", "wd", ct);
        Assert.False(refused.Allowed);
        Assert.Contains("its review is still running", refused.Reason, StringComparison.Ordinal);
        Assert.Contains("changed since", refused.NextStep, StringComparison.Ordinal);
        Assert.Contains("spawn_agent", refused.NextStep, StringComparison.Ordinal);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
    }

    [Fact]
    public async Task A_report_that_lands_after_the_step_was_forgotten_records_no_verdict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var probe = new FixedProbe("T1");
        var gate = new StepGate(ledger, probe);
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger, changeProbe: probe));
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(tool, step.Id, ct);

        // The step leaves the list (or is reopened) while the reviewer is still reading: the gate forgets its verdict, which is
        // what makes the fix be reviewed again. The report that lands afterwards must not put its approve back.
        ledger.Forget(Session, step.Id);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Null(ledger.Find(Session, step.Id));
        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
        // What the reviewer said is still delivered: the parent reads it, it just cannot approve work it never saw.
        Assert.Contains("verdict: approve", delivery.Report, StringComparison.Ordinal);
        var refused = await gate.CheckAsync(step, "dotnet test → 12 pass", "wd", ct);
        Assert.False(refused.Allowed);
        Assert.Contains("no review verdict", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Explicit_null_optional_properties_are_treated_as_omitted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = _ =>
        {
            reported.TrySetResult();
            return ValueTask.CompletedTask;
        };
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos));

        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var started = await tool.InvokeAsync(
            new ToolCall("r1", SpawnAgentTool.Name, """{"kind":"Reviewer","task":"Check change","review":{"stepId":null,"base":null,"paths":null,"focus":null}}"""),
            new ToolContext(Session, dir) { AgentId = "main" },
            ct);

        Assert.False(started.IsError, started.Content);
        Assert.Contains("Review started", started.Content, StringComparison.Ordinal);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
    }

    [Fact]
    public async Task An_approving_report_with_open_findings_is_not_settled_and_records_no_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var conclusions = new RecordingConclusions();
        var notices = new List<ReviewCompletion>();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            conclusions: conclusions,
            ledger: ledger,
            changeProbe: new FixedProbe("T1"),
            reviewCompleted: notice => notices.Add(notice),
            openFindings: new OpenFindings(new BlockingReviewFinding(41, "src/A.cs", 2, 2)));
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Null(ledger.Find(Session, step.Id));
        Assert.Equal(ReviewConclusionOutcome.ApproveBlocked, Assert.Single(conclusions.Recorded).Outcome);
        Assert.Equal(ReviewCompletionStatus.ApproveBlocked, Assert.Single(notices).Status);
        Assert.Contains("NOT settled", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("1 earlier finding", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("still open", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("Open findings still to resolve:", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("- [#41] src/A.cs:2", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreadable_open_findings_store_blocks_the_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var conclusions = new RecordingConclusions();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            conclusions: conclusions,
            ledger: ledger,
            changeProbe: new FixedProbe("T1"),
            openFindings: new ThrowingFindings("reviews.db is offline"));
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Looks fine.\",\"findings\":[]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Null(ledger.Find(Session, step.Id));
        Assert.Equal(ReviewConclusionOutcome.ApproveBlocked, Assert.Single(conclusions.Recorded).Outcome);
        Assert.Contains("NOT settled", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("could not be read (reviews.db is offline)", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_report_leaves_no_verdict_and_records_no_findings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var conclusions = new RecordingConclusions();
        var writer = new RecordingFindingWriter();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            conclusions: conclusions,
            ledger: ledger,
            changeProbe: new FixedProbe("T1"),
            findingWriter: writer);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("Looks clean to me.");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Null(ledger.Find(Session, step.Id));
        Assert.Equal(ReviewConclusionOutcome.Unstructured, Assert.Single(conclusions.Recorded).Outcome);
        Assert.Empty(writer.Recorded);
        Assert.StartsWith("verdict: unstructured", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("report error:", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Findings_without_a_path_are_handed_to_the_finding_writer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var writer = new RecordingFindingWriter();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            ledger: new StepReviewLedger(),
            changeProbe: new FixedProbe("T1"),
            findingWriter: writer);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"body\":\"no location at all\"}]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var finding = Assert.Single(writer.Recorded);
        Assert.Null(finding.Path);
        Assert.Null(finding.StartLine);
        Assert.Equal(ReviewFindingSeverity.Major, finding.Severity);
        Assert.Equal("no location at all", finding.Body);
        Assert.Equal(step.Id, writer.StepId);
        Assert.Equal("wd", writer.WorkedDirectory);
        Assert.Contains("findings:\n- [#401] major review-level — no location at all", delivery.Report, StringComparison.Ordinal);
        Assert.DoesNotContain("```json", delivery.Report, StringComparison.Ordinal);
    }

    private sealed class OpenFindings(params BlockingReviewFinding[] open) : IReviewFindings
    {
        public Task<IReadOnlyList<BlockingReviewFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<BlockingReviewFinding>>(open);
    }

    private sealed class ThrowingFindings(string message) : IReviewFindings
    {
        public Task<IReadOnlyList<BlockingReviewFinding>> OpenBlockingAsync(string sessionId, string stepId, CancellationToken ct) =>
            throw new InvalidOperationException(message);
    }

    private sealed class RecordingFindingWriter : IReviewFindingWriter
    {
        public List<NewReviewFinding> Recorded { get; } = [];

        public string? StepId { get; private set; }

        public string? WorkedDirectory { get; private set; }

        public Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<NewReviewFinding> findings,
            CancellationToken ct)
        {
            StepId = stepId;
            WorkedDirectory = workedDirectory;
            Recorded.AddRange(findings);
            IReadOnlyList<RecordedReviewFinding> stored = findings
                .Select((finding, index) => new RecordedReviewFinding(
                    401 + index,
                    finding.Path,
                    finding.StartLine,
                    finding.EndLine,
                    finding.Severity,
                    finding.Body))
                .ToArray();
            return Task.FromResult(stored);
        }
    }

    private sealed class RecordingConclusions : IReviewConclusionStore
    {
        public List<ReviewConclusion> Recorded { get; } = [];

        public Task<ReviewConclusion> AddAsync(NewReviewConclusion conclusion, CancellationToken ct = default)
        {
            var row = new ReviewConclusion(
                Recorded.Count + 1,
                conclusion.WorkspacePath,
                conclusion.SessionId,
                conclusion.StepId,
                conclusion.Base,
                conclusion.HeadCommit,
                conclusion.Outcome,
                conclusion.Text,
                DateTimeOffset.UtcNow);
            Recorded.Add(row);
            return Task.FromResult(row);
        }

        public Task<IReadOnlyList<ReviewConclusion>> ListAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ReviewConclusion>>(Recorded);
    }

    private static SpawnAgentTool Tool(SubAgentScheduler scheduler, ReviewRunner runner) =>
        new(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, reviewArguments: true);

    private static async Task<ToolResult> Review(SpawnAgentTool tool, string stepId, CancellationToken ct)
    {
        // One permit for the parent turn and one for the background reviewer: the parent keeps its own while the child runs.
        var pool = new AgentSlotPool(2);
        using var permit = pool.TryAcquire();
        Assert.NotNull(permit);
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", permit!);
        var context = new ToolContext(Session, "wd") { AgentId = "main", AgentName = "main" };
        return await tool.InvokeAsync(
            new ToolCall("review", SpawnAgentTool.Name, "{\"kind\":\"Reviewer\",\"task\":\"Finish the badge fix\",\"review\":{\"stepId\":\"" + stepId + "\"}}"),
            context,
            ct);
    }

    private static SubAgentScheduler Scheduler(TaskCompletionSource<string> reply)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        // A stand-in for the loop: the reviewer reads until the case lets it answer (a stop cancels the wait).
        scheduler.Runner = async (instance, message, sink, ct) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(ct).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    /// <summary>A worktree with one uncommitted change, whose fingerprint is fixed so a verdict can be bound to it.</summary>
    private sealed class FixedProbe(string tree) : IStepChangeProbe
    {
        public Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct) =>
            Task.FromResult(new StepChangeProbe(StepChangeState.Dirty, "1 change", tree));
    }

    /// <summary>The same, for a worktree whose content moves while a review is running.</summary>
    private sealed class MutableProbe(string tree) : IStepChangeProbe
    {
        public string Tree { get; set; } = tree;

        public Task<StepChangeProbe> ProbeAsync(string sessionId, string workingDirectory, CancellationToken ct) =>
            Task.FromResult(new StepChangeProbe(StepChangeState.Dirty, "1 change", Tree));
    }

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
}