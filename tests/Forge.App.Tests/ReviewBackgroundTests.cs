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
/// is still reading, and the verdict is recorded in the ledger when the report lands. What a review leaves behind - the ledger
/// entry, the conclusion, the pending mark - is asserted here, never the scheduler's internals.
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
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));

        var started = await Review(tool, step.Id, ct);

        // Back from the call with the reviewer still reading: no verdict, and the report it waits for is named.
        Assert.False(started.IsError, started.Content);
        Assert.Contains("Review started", started.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("verdict: approve", started.Content, StringComparison.Ordinal);
        Assert.Contains("has a review in flight", started.Content, StringComparison.Ordinal);
        Assert.True(ledger.TryGetReviewPending(Session, step.Id, out _));
        Assert.Null(ledger.Find(Session, step.Id));
        // The tree counts the review as live from the spawn until its report is handed over: what a surface that must not pull the
        // host out from under a child asks (AgentHost.HasLiveSubAgents: a prompt hot reload refuses on it).
        Assert.True(scheduler.HasLiveRuns);

        // The report lands: the verdict is in the ledger, and the step has an approving record.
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
        Assert.Equal("1111111111111111111111111111111111111111", record.CommitId);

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
        var step = await AddReviewableStepAsync(todos, ct);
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
    public async Task Failing_to_record_findings_reports_failure_without_a_verdict_round_or_open_findings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos-writer-fail"));
        var step = await AddReviewableStepAsync(todos, ct);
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
            reviewCompleted: notice =>
            {
                lock (notices)
                {
                    notices.Add(notice);
                }
            },
            fixPolicy: () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            findingWriter: new FailingFindingWriter("disk full"));
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Contains("could not record its findings: disk full", delivery.Report, StringComparison.Ordinal);
        Assert.Equal(ReviewConclusionOutcome.Failed, Assert.Single(conclusions.Recorded).Outcome);
        var notice = Assert.Single(notices);
        Assert.Equal(ReviewCompletionStatus.Failed, notice.Status);
        Assert.Equal(ReviewVerdict.Unstructured, notice.Verdict);
        Assert.Contains("disk full", notice.Detail, StringComparison.Ordinal);
        // All-or-nothing: no verdict or round was recorded and the pending mark is gone.
        Assert.Null(ledger.Find(Session, step.Id));
        Assert.Equal(0, ledger.Rounds(Session, step.Id));
        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
    }

    [Fact]
    public async Task A_stopped_review_reports_that_it_has_no_verdict_and_keeps_no_mark()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));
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
    public async Task A_report_that_lands_after_the_step_was_forgotten_records_no_verdict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(tool, step.Id, ct);

        // The step leaves the list (or is reopened) while the reviewer is still reading: the ledger forgets its verdict, which is
        // what makes the fix be reviewed again. The report that lands afterwards must not put its approve back.
        ledger.Forget(Session, step.Id);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Null(ledger.Find(Session, step.Id));
        Assert.False(ledger.TryGetReviewPending(Session, step.Id, out _));
        // What the reviewer said is still delivered: the parent reads it, it just cannot approve work it never saw.
        Assert.Contains("verdict: approve", delivery.Report, StringComparison.Ordinal);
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
        var step = await AddReviewableStepAsync(todos, ct);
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
    public async Task A_disputed_open_finding_asks_the_user_instead_of_looping_and_counts_the_block()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos-disputed"));
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            ledger: ledger,
            fixPolicy: () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 3),
            openFindings: new OpenFindings(new BlockingReviewFinding(41, "src/A.cs", 2, 2, AwaitsUser: true)));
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
        Assert.Equal(1, ledger.BlockedRounds(Session, step.Id));
        Assert.Contains("ask_user_question", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("waiting for the user's decision ([#41])", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("- [#41] src/A.cs:2 (awaiting user decision)", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreadable_open_findings_store_blocks_the_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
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
        var step = await AddReviewableStepAsync(todos, ct);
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
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var writer = new RecordingFindingWriter();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            ledger: new StepReviewLedger(),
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
        Assert.Equal([false], writer.RecordedSent);
        Assert.Equal(step.Id, writer.StepId);
        Assert.Equal("wd", writer.WorkedDirectory);
        Assert.Contains("findings:\n- [#401] major review-level — no location at all", delivery.Report, StringComparison.Ordinal);
        Assert.DoesNotContain("```json", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approving_report_with_advisory_findings_settles_without_filing_them_as_open_findings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        using var reviews = new Forge.Workspace.ReviewStore(Path.Combine(dir, "reviews"));
        var seam = new Forge.App.Backend.ForgeReviewFindingSeam(reviews, todos, new Forge.Workspace.GitCli());
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            ledger: ledger,
            findingWriter: seam,
            openFindings: seam);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Fine.\",\"findings\":[{\"severity\":\"minor\",\"body\":\"could be shorter\"}]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, step.Id)?.Verdict);
        Assert.Empty(await reviews.QueryAsync(new Forge.Workspace.ReviewQuery { SessionId = Session, Limit = 100 }, ct));
        Assert.Contains("could be shorter", delivery.Report, StringComparison.Ordinal);
        Assert.Contains("Nothing blocking was found", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Findings_are_sent_only_for_an_allowed_auto_fix_round_and_stay_draft_when_auto_fix_is_off()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var writer = new RecordingFindingWriter();
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            ledger: ledger,
            reviewCompleted: _ => { },
            fixPolicy: () => new ReviewFixPolicy(AutoFix: false, MaxRounds: 3),
            findingWriter: writer);
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```");
        var delivery = await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Empty(writer.MarkedSentIds);
        Assert.Equal(ReviewVerdict.RequestChanges, ledger.Find(Session, step.Id)?.Verdict);
        Assert.Equal(StepReviewLedger.TerminalRounds, ledger.Rounds(Session, step.Id));
        Assert.Contains("Do not fix these findings on your own", delivery.Report, StringComparison.Ordinal);
        Assert.DoesNotContain("Set this same step back to in_progress", delivery.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Findings_are_sent_for_the_last_allowed_fix_round_and_draft_again_once_the_cap_is_spent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var writer = new RecordingFindingWriter();
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            scheduler,
            new ChangeSets(),
            todos,
            ledger: ledger,
            reviewCompleted: _ => { },
            fixPolicy: () => new ReviewFixPolicy(AutoFix: true, MaxRounds: 1),
            findingWriter: writer);
        var firstReported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            if (!firstReported.TrySetResult(report))
            {
                secondReported.TrySetResult(report);
            }

            return ValueTask.CompletedTask;
        };

        await Review(Tool(scheduler, runner), step.Id, ct);
        reply.SetResult("```json\n{\"verdict\":\"request_changes\",\"findings\":[{\"severity\":\"major\",\"body\":\"still wrong\"}]}\n```");
        var first = await firstReported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        await writer.WaitForSentAsync(1, ct);
        Assert.Equal([401], writer.MarkedSentIds);
        Assert.Equal(ReviewVerdict.RequestChanges, ledger.Find(Session, step.Id)?.Verdict);
        Assert.Equal(1, ledger.Rounds(Session, step.Id));
        Assert.Contains("Set this same step back to in_progress", first.Report, StringComparison.Ordinal);
        // The host automatically re-reviews the step when its fix is marked done; the worker does not dispatch it.
        Assert.Contains("the host automatically reviews the step again", first.Report, StringComparison.Ordinal);
        Assert.DoesNotContain("dispatch the step review again yourself", first.Report, StringComparison.Ordinal);
        Assert.Contains("Fix package: step #" + step.Id + " \"Fix the badge\"", first.Report, StringComparison.Ordinal);
        Assert.Contains("changed paths: src/Forge.App/UI/Controls/ForgeTranscript.cs", first.Report, StringComparison.Ordinal);

        await Review(Tool(scheduler, runner), step.Id, ct);
        var second = await secondReported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal([401], writer.MarkedSentIds);
        Assert.Equal(StepReviewLedger.TerminalRounds, ledger.Rounds(Session, step.Id));
        Assert.Contains("beyond the limit", second.Report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Blocked_approval_keeps_the_old_guide_and_an_accepted_empty_guide_replaces_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos-guide"));
        var step = await AddReviewableStepAsync(todos, ct);
        var guides = new RecordingGuideWriter();

        var blockedReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedScheduler = Scheduler(blockedReply);
        var blockedReported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        blockedScheduler.BackgroundReports = report =>
        {
            blockedReported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var blockedRunner = new ReviewRunner(
            blockedScheduler,
            new ChangeSets(),
            todos,
            ledger: new StepReviewLedger(),
            guideWriter: guides,
            openFindings: new OpenFindings(new BlockingReviewFinding(41, "src/A.cs", 2, 2)));
        await Review(Tool(blockedScheduler, blockedRunner), step.Id, ct);
        blockedReply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Should not be saved.\",\"findings\":[]}\n```");
        await blockedReported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Empty(guides.Recorded);

        var acceptedReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedScheduler = Scheduler(acceptedReply);
        var acceptedReported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        acceptedScheduler.BackgroundReports = report =>
        {
            acceptedReported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var acceptedRunner = new ReviewRunner(
            acceptedScheduler,
            new ChangeSets(),
            todos,
            ledger: new StepReviewLedger(),
            guideWriter: guides);
        await Review(Tool(acceptedScheduler, acceptedRunner), step.Id, ct);
        acceptedReply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await acceptedReported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        var saved = Assert.Single(guides.Recorded);
        Assert.True(saved.IsEmpty);
    }

    private sealed class RecordingGuideWriter : IReviewGuideWriter
    {
        public List<ReviewGuide> Recorded { get; } = [];

        public Task RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            ReviewGuide guide,
            string? headCommit,
            CancellationToken ct)
        {
            Recorded.Add(guide);
            return Task.CompletedTask;
        }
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
        private readonly List<TaskCompletionSource> sentWaiters = [];
        private int markedSentCount;

        public List<NewReviewFinding> Recorded { get; } = [];

        public List<bool> RecordedSent { get; } = [];

        public string? StepId { get; private set; }

        public string? WorkedDirectory { get; private set; }

        public List<long> MarkedSentIds { get; } = [];

        public string? ReviewedSha { get; private set; }

        public Task WaitForSentAsync(int count, CancellationToken ct)
        {
            lock (sentWaiters)
            {
                if (markedSentCount >= count)
                {
                    return Task.CompletedTask;
                }

                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                sentWaiters.Add(waiter);
                return waiter.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
            }
        }

        public Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<NewReviewFinding> findings,
            string? reviewedSha,
            bool sent,
            CancellationToken ct)
        {
            RecordedSent.Add(sent);
            StepId = stepId;
            WorkedDirectory = workedDirectory;
            ReviewedSha = reviewedSha;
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

        public Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct)
        {
            lock (sentWaiters)
            {
                MarkedSentIds.AddRange(commentIds);
                markedSentCount += commentIds.Count;
                foreach (var waiter in sentWaiters)
                {
                    waiter.TrySetResult();
                }

                sentWaiters.Clear();
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FailingFindingWriter(string message) : IReviewFindingWriter
    {
        public Task<IReadOnlyList<RecordedReviewFinding>> RecordAsync(
            string sessionId,
            string? stepId,
            string workedDirectory,
            IReadOnlyList<NewReviewFinding> findings,
            string? reviewedSha,
            bool sent,
            CancellationToken ct) =>
            throw new InvalidOperationException(message);

        public Task MarkSentAsync(IReadOnlyList<long> commentIds, CancellationToken ct) => Task.CompletedTask;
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

    /// <summary>
    /// ThinkRail's one-review-per-plan chain: a second step's review queues behind the reviewer already reading the same
    /// plan, starts only once the first report finished, and the same step is refused while its pending mark is taken.
    /// </summary>
    [Fact]
    public async Task Reviews_of_two_different_steps_are_serialized_on_the_plan_chain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var first = await AddReviewableStepAsync(todos, ct);
        var second = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportCount = 0;
        scheduler.BackgroundReports = _ =>
        {
            if (Interlocked.Increment(ref reportCount) == 2)
            {
                reported.TrySetResult();
            }

            return ValueTask.CompletedTask;
        };
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));

        var firstStarted = await Review(tool, first.Id, ct);
        Assert.False(firstStarted.IsError, firstStarted.Content);
        Assert.Contains("Review started", firstStarted.Content, StringComparison.Ordinal);

        // Calling the tool starts synchronously up to the plan gate: its pending mark is reserved, but no second reviewer
        // exists while the first one is still reading.
        var secondTask = Review(tool, second.Id, ct);
        Assert.False(secondTask.IsCompleted);
        Assert.True(ledger.TryGetReviewPending(Session, second.Id, out _));
        Assert.Single(scheduler.Instances);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Nothing to fix.\",\"findings\":[]}\n```");
        var secondStarted = await secondTask.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.False(secondStarted.IsError, secondStarted.Content);
        Assert.Contains("is reading 1 file", secondStarted.Content, StringComparison.Ordinal);
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        Assert.Equal(2, reportCount);
        Assert.False(ledger.TryGetReviewPending(Session, first.Id, out _));
        Assert.False(ledger.TryGetReviewPending(Session, second.Id, out _));
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, first.Id)?.Verdict);
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, second.Id)?.Verdict);
    }

    [Fact]
    public async Task A_queued_review_yields_the_parent_slot_so_the_running_reviewer_can_finish_under_a_cap_of_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos-one-slot"));
        var first = await AddReviewableStepAsync(todos, ct);
        var second = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var pool = new AgentSlotPool(1);
        var parentSlot = pool.TryAcquire();
        Assert.NotNull(parentSlot);
        var firstReviewerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runnerCalls = 0;
        var waitingRunner = scheduler.Runner;
        // Every reviewer needs the one run slot, exactly as AgentLoop acquires it for a child run.
        scheduler.Runner = async (instance, message, sink, token) =>
        {
            if (Interlocked.Increment(ref runnerCalls) == 1)
            {
                firstReviewerEntered.TrySetResult();
            }

            using var slot = await pool.AcquireAsync(token).ConfigureAwait(false);
            return await waitingRunner(instance, message, sink, token).ConfigureAwait(false);
        };
        var ledger = new StepReviewLedger();
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportCount = 0;
        scheduler.BackgroundReports = _ =>
        {
            if (Interlocked.Increment(ref reportCount) == 2)
            {
                reported.TrySetResult();
            }

            return ValueTask.CompletedTask;
        };
        var yields = 0;
        var context = new ToolContext(Session, "wd")
        {
            AgentId = "main",
            AgentName = "main",
            YieldSlot = _ =>
            {
                Interlocked.Increment(ref yields);
                return (IAsyncDisposable)parentSlot.Detach(ct);
            },
        };
        using var scope = AgentScope.Enter(NoOpAgentEventSink.Instance, "main", parentSlot);

        var firstStarted = await tool.InvokeAsync(
            new ToolCall("r1", SpawnAgentTool.Name, "{\"kind\":\"Reviewer\",\"task\":\"Review\",\"review\":{\"stepId\":\"" + first.Id + "\"}}"),
            context,
            ct);
        Assert.False(firstStarted.IsError, firstStarted.Content);
        await firstReviewerEntered.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(0, yields);

        // The second review queues on the plan gate; while it waits, the parent's only slot is handed back so the
        // first reviewer can finish and release the gate (the deadlock under MaxParallel=1 without the yield).
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Nothing to fix.\",\"findings\":[]}\n```");
        var secondTask = tool.InvokeAsync(
            new ToolCall("r2", SpawnAgentTool.Name, "{\"kind\":\"Reviewer\",\"task\":\"Review\",\"review\":{\"stepId\":\"" + second.Id + "\"}}"),
            context,
            ct).AsTask();
        var secondStarted = await secondTask.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.False(secondStarted.IsError, secondStarted.Content);
        Assert.Contains("is reading", secondStarted.Content, StringComparison.Ordinal);
        Assert.True(yields >= 1);

        parentSlot.Dispose();
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(2, reportCount);
        Assert.False(ledger.TryGetReviewPending(Session, first.Id, out _));
        Assert.False(ledger.TryGetReviewPending(Session, second.Id, out _));
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, first.Id)?.Verdict);
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, second.Id)?.Verdict);
    }

    [Fact]
    public async Task The_same_step_cannot_be_reviewed_twice_while_its_first_review_is_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));

        var first = await Review(tool, step.Id, ct);
        var second = await Review(tool, step.Id, ct);

        Assert.False(first.IsError, first.Content);
        Assert.True(second.IsError, second.Content);
        Assert.Contains("already has a review in flight", second.Content, StringComparison.Ordinal);
        Assert.Single(scheduler.Instances);
        Assert.True(ledger.TryGetReviewPending(Session, step.Id, out _));
    }

    [Fact]
    public async Task A_commit_landing_while_the_review_runs_stays_outside_the_recorded_watermark()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "todos"));
        var step = await AddReviewableStepAsync(todos, ct);
        const string laterSha = "2222222222222222222222222222222222222222";
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = Scheduler(reply);
        var ledger = new StepReviewLedger();
        var reported = new TaskCompletionSource<BackgroundChildReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.BackgroundReports = report =>
        {
            reported.TrySetResult(report);
            return ValueTask.CompletedTask;
        };
        var tool = Tool(scheduler, new ReviewRunner(scheduler, new ChangeSets(), todos, ledger: ledger));

        var started = await Review(tool, step.Id, ct);
        Assert.False(started.IsError, started.Content);
        Assert.True(ledger.TryGetReviewPending(Session, step.Id, out var pending));
        Assert.Equal(["1111111111111111111111111111111111111111"], pending.Shas);

        // A new commit lands on the step while the reviewer is still reading: the pending snapshot is the watermark.
        var updated = await todos.SetStepArtifactsAsync(
            step.Id,
            [new TodoArtifact(TodoArtifactKind.Commit, "1111111111111111111111111111111111111111"), new TodoArtifact(TodoArtifactKind.Commit, laterSha)],
            laterSha,
            null,
            ct);
        Assert.NotNull(updated);
        reply.SetResult("```json\n{\"verdict\":\"approve\",\"summary\":\"Nothing to fix.\",\"findings\":[]}\n```");
        await reported.Task.WaitAsync(TimeSpan.FromMinutes(1), ct);

        var record = ledger.Find(Session, step.Id);
        Assert.NotNull(record);
        Assert.Equal(ReviewVerdict.Approve, record.Verdict);
        Assert.Equal(["1111111111111111111111111111111111111111"], record.ReviewedShas);
        Assert.Equal("1111111111111111111111111111111111111111", record.CommitId);
        Assert.Equal([laterSha], ledger.UnreviewedShas(Session, updated!));
    }

    private static async Task<TodoItem> AddReviewableStepAsync(SqliteTodoStore todos, CancellationToken ct)
    {
        var step = await todos.AddAsync(Session, "Fix the badge", null, null, ct);
        return (await todos.SetCommitResultAsync(step.Id, "1111111111111111111111111111111111111111", null, ct))!;
    }

    private static SpawnAgentTool Tool(SubAgentScheduler scheduler, ReviewRunner runner) =>
        new(scheduler, scheduler.Kinds, spawnModels: null, reviewRunner: runner, stepReviews: true);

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

    private sealed class ChangeSets : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct) =>
            Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                Branch = "main",
                HeadCommit = "1111111111111111111111111111111111111111",
                Base = "2222222222222222222222222222222222222222",
                Files = ["src/Forge.App/UI/Controls/ForgeTranscript.cs"],
            }));
    }
}