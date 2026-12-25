using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Targeted tests for the ThinkRail todos/review alignment: todo write batch reconcile, multi-commit artifacts +
/// PR fallback summary, code-level remove guard, persisted reviewedShas watermark, durable auto-rereview round cap,
/// reopen verdict preservation, multi-commit delta re-review, and serial Review All.
/// </summary>
public sealed class ThinkRailAlignmentTests : IDisposable
{
    private const string Session = "thinkrail-s1";
    private const string Workspace = "D:/work/thinkrail-repo";
    private readonly string dir = TempDirectories.Create("forge-thinkrail-align-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    [Fact]
    public async Task TodoTools_write_reconciles_by_title_preserves_done_and_loose_and_single_in_progress()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var loose = await todos.AddAsync(Session, "User loose reminder", null, null, ct);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var doneStep = await todos.AddAsync(new TodoAddRequest(Session, "Finished step", GroupId: group.Id), ct);
        await todos.UpdateAsync(doneStep.Id, null, TodoStatus.Done, null, null, ct);
        var existingStep = await todos.AddAsync(new TodoAddRequest(Session, "Wire parser", GroupId: group.Id), ct);
        var obsoleteStep = await todos.AddAsync(new TodoAddRequest(Session, "Obsolete step", GroupId: group.Id), ct);

        var tool = new TodoWriteTool(todos);
        var args = """
            {
              "groups": [
                {
                  "title": "Plan",
                  "todos": [
                    { "title": "Wire parser", "status": "in_progress" },
                    { "title": "Add tests", "status": "in_progress" }
                  ]
                }
              ]
            }
            """;

        var result = await tool.InvokeAsync(new ToolCall("c1", TodoWriteTool.Name, args), new ToolContext(Session, Workspace), ct);
        Assert.False(result.IsError, result.Content);

        var items = await todos.ListAsync(Session, ct);
        // Loose item untouched.
        Assert.Contains(items, i => i.Id == loose.Id && i.GroupId is null);
        // Done step preserved even though omitted from write items, appended to the fresh group of the same title.
        Assert.Contains(items, i => i.Id == doneStep.Id && i.Status == TodoStatus.Done);
        // Matched by title: same id, passed status ignored (stays pending).
        var matched = Assert.Single(items, i => i.Id == existingStep.Id);
        Assert.Equal("Wire parser", matched.Title);
        Assert.Equal(TodoStatus.Pending, matched.Status);
        // Obsolete pending step dropped.
        Assert.DoesNotContain(items, i => i.Id == obsoleteStep.Id);
        // New step created with its initial status.
        Assert.Contains(items, i => i.Title == "Add tests" && i.Status == TodoStatus.InProgress);
        // Single in_progress enforced across the whole session.
        Assert.Equal(1, items.Count(static i => i.Status == TodoStatus.InProgress));
    }

    [Fact]
    public async Task SqliteTodoStore_persists_multi_commit_artifacts_and_PrBodyRenderer_renders_fallback_and_commits()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Feature", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Implement core", GroupId: group.Id), ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, new TodoStepFields(Summary: "Core logic done"), ct);
        await todos.SetCommitResultAsync(step.Id, "1111111aaaaaaa", null, ct);
        await todos.SetCommitResultAsync(step.Id, "2222222bbbbbbb", null, ct);
        await todos.AppendArtifactAsync(step.Id, new TodoArtifact(TodoArtifactKind.Spec, "demo-1"), ct);

        var reloaded = Assert.Single(await todos.ListAsync(Session, ct));
        var commits = reloaded.AllCommitIds();
        Assert.Equal(["1111111aaaaaaa", "2222222bbbbbbb"], commits);
        Assert.Contains(reloaded.Artifacts ?? [], a => a.Kind == TodoArtifactKind.Spec && a.Value == "demo-1");

        // PrBodyRenderer with null planSummary generates fallback ## Summary and lists both short commit SHAs.
        var body = PrBodyRenderer.Render(summary: null, [reloaded], [group]);
        Assert.Contains("## Summary", body, StringComparison.Ordinal);
        Assert.Contains("Implement core", body, StringComparison.Ordinal);
        Assert.Contains("`1111111`", body, StringComparison.Ordinal);
        Assert.Contains("`2222222`", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Todo_remove_rejects_done_and_reviewing_steps_and_keeps_their_ledger_record()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var doneStep = await todos.AddAsync(new TodoAddRequest(Session, "Completed step", GroupId: group.Id), ct);
        await todos.UpdateAsync(doneStep.Id, null, TodoStatus.Done, null, null, ct);
        var reviewingStep = await todos.AddAsync(new TodoAddRequest(Session, "In-flight review step", GroupId: group.Id), ct);

        var ledger = new StepReviewLedger();
        ledger.Record(Session, doneStep.Id, ReviewVerdict.Approve, "sha-done", ["sha-done"]);
        ledger.Record(Session, reviewingStep.Id, ReviewVerdict.RequestChanges, "sha-review", ["sha-review"]);
        ledger.TryReserveReviewPending(Session, reviewingStep.Id, "tok-1", reportsToConversation: false);
        var tool = new TodoRemoveTool(todos, ledger);

        var removeDone = await tool.InvokeAsync(
            new ToolCall("c1", TodoRemoveTool.Name, $$"""{"id":"{{doneStep.Id}}"}"""),
            new ToolContext(Session, Workspace),
            ct);
        Assert.True(removeDone.IsError, removeDone.Content);
        Assert.Contains("already done", removeDone.Content, StringComparison.Ordinal);
        Assert.NotNull(ledger.Find(Session, doneStep.Id));

        var removeReviewing = await tool.InvokeAsync(
            new ToolCall("c2", TodoRemoveTool.Name, $$"""{"id":"{{reviewingStep.Id}}"}"""),
            new ToolContext(Session, Workspace),
            ct);
        Assert.True(removeReviewing.IsError, removeReviewing.Content);
        Assert.Contains("under review", removeReviewing.Content, StringComparison.Ordinal);
        Assert.NotNull(ledger.Find(Session, reviewingStep.Id));
        Assert.Equal(2, (await todos.ListAsync(Session, ct)).Count);
    }

    [Fact]
    public async Task StepReviewLedger_persists_reviewed_shas_and_enforces_durable_auto_cycle_cap()
    {
        var ct = TestContext.Current.CancellationToken;
        var reviews = new ReviewStore(dir);
        var ledgerStore = new StepReviewLedgerStore(reviews);
        var ledger1 = new StepReviewLedger(ledgerStore);

        ledger1.Record(Session, "step-1", ReviewVerdict.RequestChanges, "sha1", ["sha1"]);
        ledger1.Record(Session, "step-1", ReviewVerdict.RequestChanges, "sha2", ["sha2"]);
        ledger1.Record(Session, "step-1", ReviewVerdict.RequestChanges, "sha3", ["sha3"]);
        await ledger1.FlushAsync();

        // Reload in a brand-new ledger (simulates host restart).
        var ledger2 = new StepReviewLedger(ledgerStore);
        await ledger2.EnsureLoadedAsync(Session, ct);

        var reloaded = ledger2.Find(Session, "step-1");
        Assert.NotNull(reloaded);
        Assert.Equal(3, ledger2.Rounds(Session, "step-1"));
        Assert.Equal(["sha1", "sha2", "sha3"], reloaded!.ReviewedShas);

        // UnreviewedShas returns only newly appended commit sha4 before it is reviewed.
        var step = new TodoItem(
            "step-1",
            Session,
            "Fix bug",
            TodoStatus.Done,
            Note: null,
            Order: 0,
            UpdatedAt: DateTimeOffset.UtcNow,
            CommitId: "sha4",
            Artifacts:
            [
                new TodoArtifact(TodoArtifactKind.Commit, "sha1"),
                new TodoArtifact(TodoArtifactKind.Commit, "sha2"),
                new TodoArtifact(TodoArtifactKind.Commit, "sha3"),
                new TodoArtifact(TodoArtifactKind.Commit, "sha4"),
            ]);
        Assert.Equal(["sha4"], ledger2.UnreviewedShas(Session, step));

        // Three delivered fix rounds still earn the re-review of the third fix; the same verdict is claimed only once.
        Assert.True(ledger2.TryClaimAutoRereview(Session, "step-1"));
        Assert.False(ledger2.TryClaimAutoRereview(Session, "step-1"));

        // A fix round that was already delivered still gets its re-review even if the limit is lowered meanwhile.
        ledger2.Record(Session, "step-1", ReviewVerdict.RequestChanges, "sha4", ["sha4"]);
        Assert.True(ledger2.TryClaimAutoRereview(Session, "step-1"));

        // The terminal mark (a fourth non-approving review past the cap, or auto-fix off) persists through reload and blocks
        // any further automatic re-review until an approval clears it.
        ledger2.MarkTerminal(Session, "step-1");
        await ledger2.FlushAsync();
        var ledger3 = new StepReviewLedger(ledgerStore);
        await ledger3.EnsureLoadedAsync(Session, ct);
        Assert.Equal(StepReviewLedger.TerminalRounds, ledger3.Rounds(Session, "step-1"));
        Assert.False(ledger3.TryClaimAutoRereview(Session, "step-1"));

        ledger3.Record(Session, "step-1", ReviewVerdict.RequestChanges, "sha5", ["sha5"]);
        Assert.Equal(StepReviewLedger.TerminalRounds, ledger3.Rounds(Session, "step-1"));
        ledger3.Record(Session, "step-1", ReviewVerdict.Approve, "sha6", ["sha6"]);
        Assert.Equal(0, ledger3.Rounds(Session, "step-1"));
        Assert.False(ledger3.TryClaimAutoRereview(Session, "step-1"));
    }

    [Fact]
    public async Task Todo_reopen_preserves_request_changes_watermark_but_forgets_approve()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var stepRc = await todos.AddAsync(new TodoAddRequest(Session, "Needs fix", GroupId: group.Id), ct);
        var stepOk = await todos.AddAsync(new TodoAddRequest(Session, "Already approved", GroupId: group.Id), ct);
        await todos.UpdateAsync(stepRc.Id, null, TodoStatus.Done, null, null, ct);
        await todos.UpdateAsync(stepOk.Id, null, TodoStatus.Done, null, null, ct);

        var ledger = new StepReviewLedger();
        ledger.Record(Session, stepRc.Id, ReviewVerdict.RequestChanges, "sha-rc", ["sha-rc"]);
        ledger.Record(Session, stepOk.Id, ReviewVerdict.Approve, "sha-ok", ["sha-ok"]);

        var tool = new TodoUpdateTool(todos, ledger: ledger);

        // Reopening a RequestChanges step keeps its verdict, rounds, and ReviewedShas.
        var reopenRc = await tool.InvokeAsync(
            new ToolCall("c1", TodoUpdateTool.Name, $$"""{"id":"{{stepRc.Id}}","status":"in_progress"}"""),
            new ToolContext(Session, Workspace),
            ct);
        Assert.False(reopenRc.IsError, reopenRc.Content);
        var rcRecord = ledger.Find(Session, stepRc.Id);
        Assert.NotNull(rcRecord);
        Assert.Equal(ReviewVerdict.RequestChanges, rcRecord!.Verdict);
        Assert.Equal(1, ledger.Rounds(Session, stepRc.Id));
        Assert.Equal(["sha-rc"], rcRecord.ReviewedShas);

        // Reopening an Approve step forgets the approval so new work must be reviewed again.
        var reopenOk = await tool.InvokeAsync(
            new ToolCall("c2", TodoUpdateTool.Name, $$"""{"id":"{{stepOk.Id}}","status":"in_progress"}"""),
            new ToolContext(Session, Workspace),
            ct);
        Assert.False(reopenOk.IsError, reopenOk.Content);
        Assert.Null(ledger.Find(Session, stepOk.Id));
    }

    [Fact]
    public async Task ReviewRunner_uses_reviewed_shas_watermark_for_multi_commit_delta_rereview()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Multi-commit step", GroupId: group.Id), ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "aaaa1111", null, ct);
        await todos.SetCommitResultAsync(step.Id, "bbbb2222", null, ct);
        var reloaded = Assert.Single(await todos.ListAsync(Session, ct));

        var ledger = new StepReviewLedger();
        ledger.Record(Session, reloaded.Id, ReviewVerdict.RequestChanges, "aaaa1111", ["aaaa1111"]);

        var requests = new List<ReviewChangeSetRequest>();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ReviewRunner(
            CreateScheduler(_ => reply.Task),
            new RecordingChangeSets(requests),
            todos,
            ledger: ledger,
            reviewCompleted: notice => settled.TrySetResult(notice));

        var run = await runner.RunAsync(
            ReviewRunner.StepReview(new ToolContext(Session, Workspace), "main", NoOpAgentEventSink.Instance, reloaded),
            ct);

        Assert.Equal(ReviewRunStatus.Started, run.Status);
        var sent = Assert.Single(requests);
        // Only the unreviewed fix commit bbbb2222 is sent for delta re-review.
        var delta = Assert.IsType<ReviewScope.CommitSet>(sent.Scope);
        Assert.Equal(["bbbb2222"], delta.Revisions);
        Assert.Empty(sent.Paths);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var completion = await settled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, completion.Verdict);
        Assert.Equal(["aaaa1111", "bbbb2222"], ledger.Find(Session, reloaded.Id)?.ReviewedShas);
    }

    [Fact]
    public async Task ReviewStarter_StartReviewAllAsync_queues_unreviewed_done_steps_serially_and_skips_approved()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);

        var approvedStep = await todos.AddAsync(new TodoAddRequest(Session, "Step 1 approved", GroupId: group.Id), ct);
        var unreviewedStep = await todos.AddAsync(new TodoAddRequest(Session, "Step 2 unreviewed", GroupId: group.Id), ct);
        var fixAddedStep = await todos.AddAsync(new TodoAddRequest(Session, "Step 3 new fix", GroupId: group.Id), ct);
        var pendingStep = await todos.AddAsync(new TodoAddRequest(Session, "Step 4 pending", GroupId: group.Id), ct);

        await todos.UpdateAsync(approvedStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(approvedStep.Id, "sha-s1", null, ct);

        await todos.UpdateAsync(unreviewedStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(unreviewedStep.Id, "sha-s2", null, ct);

        await todos.UpdateAsync(fixAddedStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(fixAddedStep.Id, "sha-s3a", null, ct);
        await todos.SetCommitResultAsync(fixAddedStep.Id, "sha-s3b", null, ct);

        var ledger = new StepReviewLedger();
        ledger.Record(Session, approvedStep.Id, ReviewVerdict.Approve, "sha-s1", ["sha-s1"]);
        ledger.Record(Session, fixAddedStep.Id, ReviewVerdict.Approve, "sha-s3a", ["sha-s3a"]);

        var completedOrder = new List<string>();
        var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<ReviewChangeSetRequest>();
        var scheduler = CreateScheduler(_ => Task.FromResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```"));
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets(requests),
            todos,
            ledger: ledger,
            reviewCompleted: notice =>
            {
                if (notice.StepId is { } id)
                {
                    lock (completedOrder)
                    {
                        completedOrder.Add(id);
                        if (completedOrder.Count == 2)
                        {
                            allDone.TrySetResult();
                        }
                    }
                }
            });
        var starter = new ReviewStarter(runner, scheduler);

        var first = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Started, first.Status);
        await allDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Only unreviewedStep and fixAddedStep ran, serially, in order; approvedStep and pendingStep were skipped.
        Assert.Equal([unreviewedStep.Id, fixAddedStep.Id], completedOrder);
        Assert.DoesNotContain(approvedStep.Id, completedOrder);
        Assert.DoesNotContain(pendingStep.Id, completedOrder);
    }

    [Fact]
    public async Task Todo_write_matches_by_title_ignoring_status_and_preserves_done_commit_and_ledger()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var approvedStep = await todos.AddAsync(new TodoAddRequest(Session, "Approved step", GroupId: group.Id), ct);
        var rcStep = await todos.AddAsync(new TodoAddRequest(Session, "RequestChanges step", GroupId: group.Id), ct);
        await todos.UpdateAsync(approvedStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(approvedStep.Id, "aaaa1111", null, ct);
        await todos.UpdateAsync(rcStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(rcStep.Id, "bbbb2222", null, ct);

        var ledger = new StepReviewLedger();
        ledger.Record(Session, approvedStep.Id, ReviewVerdict.Approve, "aaaa1111", ["aaaa1111"]);
        ledger.Record(Session, rcStep.Id, ReviewVerdict.RequestChanges, "bbbb2222", ["bbbb2222"]);

        var tool = new TodoWriteTool(todos);
        var args = """
            {
              "groups": [
                {
                  "title": "Plan",
                  "todos": [
                    { "title": "Approved step", "status": "pending" },
                    { "title": "RequestChanges step", "status": "in_progress" }
                  ]
                }
              ]
            }
            """;

        var result = await tool.InvokeAsync(new ToolCall("c1", TodoWriteTool.Name, args), new ToolContext(Session, Workspace), ct);
        Assert.False(result.IsError, result.Content);

        var items = await todos.ListAsync(Session, ct);
        var updatedApproved = Assert.Single(items, i => i.Id == approvedStep.Id);
        var updatedRc = Assert.Single(items, i => i.Id == rcStep.Id);
        // A status passed for a matched step is ignored; done progress and commit outcome survive a re-plan.
        Assert.Equal(TodoStatus.Done, updatedApproved.Status);
        Assert.Equal("aaaa1111", updatedApproved.CommitId);
        Assert.Equal(TodoStatus.Done, updatedRc.Status);
        Assert.Equal("bbbb2222", updatedRc.CommitId);
        // todo_write never touches the review ledger.
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, approvedStep.Id)?.Verdict);
        Assert.Equal(ReviewVerdict.RequestChanges, ledger.Find(Session, rcStep.Id)?.Verdict);
    }

    [Fact]
    public async Task ReviewStarter_StartReviewAllAsync_handles_empty_leading_step_and_rejects_duplicate_calls()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);

        var emptyStep = await todos.AddAsync(new TodoAddRequest(Session, "Empty step", GroupId: group.Id), ct);
        var realStep = await todos.AddAsync(new TodoAddRequest(Session, "Real step", GroupId: group.Id), ct);
        await todos.UpdateAsync(emptyStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(emptyStep.Id, "empty-sha", null, ct);
        await todos.UpdateAsync(realStep.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(realStep.Id, "real-sha", null, ct);

        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var realDone = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = CreateScheduler(_ => reply.Task);
        var requests = new List<ReviewChangeSetRequest>();
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets(requests, emptyCommit: "empty-sha"),
            todos,
            ledger: new StepReviewLedger(),
            reviewCompleted: notice =>
            {
                if (notice.StepId == realStep.Id)
                {
                    realDone.TrySetResult(notice);
                }
            });
        var starter = new ReviewStarter(runner, scheduler);

        // Both targets are queued synchronously; the leading emptyStep returns NothingToReview internally and the queue
        // still advances to realStep, which stays in flight until reply lands.
        var first = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Started, first.Status);
        Assert.Equal(2, first.QueuedCount);

        // A duplicate Review All while the queue is active adds nothing new and answers Busy.
        var duplicate = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Busy, duplicate.Status);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var completion = await realDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, completion.Verdict);
    }

    [Fact]
    public async Task ReviewRunner_serializes_reviews_of_the_same_plan_behind_the_active_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var stepA = await todos.AddAsync(Session, "Step A", null, null, ct);
        var stepB = await todos.AddAsync(Session, "Step B", null, null, ct);
        stepA = (await todos.SetCommitResultAsync(stepA.Id, "sha-step-a", null, ct))!;
        stepB = (await todos.SetCommitResultAsync(stepB.Id, "sha-step-b", null, ct))!;
        var replyA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maxActive = 0;
        var entered = new List<string>();
        var scheduler = CreateScheduler(prompt =>
        {
            var now = Interlocked.Increment(ref active);
            lock (entered)
            {
                if (now > maxActive)
                {
                    maxActive = now;
                }

                entered.Add(prompt.Contains("Step A", StringComparison.Ordinal) ? "A" : "B");
            }

            var reply = prompt.Contains("Step A", StringComparison.Ordinal) ? replyA.Task : replyB.Task;
            return FinishAsync(reply);
        });

        async Task<string> FinishAsync(Task<string> reply)
        {
            try
            {
                return await reply.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var completedA = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedB = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<ReviewChangeSetRequest>();
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets(requests),
            todos,
            ledger: new StepReviewLedger(),
            reviewCompleted: notice =>
            {
                if (notice.StepId == stepA.Id)
                {
                    completedA.TrySetResult(notice);
                }
                else if (notice.StepId == stepB.Id)
                {
                    completedB.TrySetResult(notice);
                }
            });

        var runA = await runner.RunAsync(
            ReviewRunner.StepReview(new ToolContext(Session, Workspace), "main", NoOpAgentEventSink.Instance, stepA),
            ct);
        Assert.Equal(ReviewRunStatus.Started, runA.Status);

        // The second review of the same plan waits on the runner's plan gate instead of starting a second reviewer.
        var pendingB = runner.RunAsync(
            ReviewRunner.StepReview(new ToolContext(Session, Workspace), "main", NoOpAgentEventSink.Instance, stepB),
            ct);
        Assert.False(pendingB.IsCompleted);

        replyA.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var completionA = await completedA.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, completionA.Verdict);

        var runB = await pendingB.AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewRunStatus.Started, runB.Status);
        replyB.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var completionB = await completedB.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, completionB.Verdict);

        Assert.Equal(1, maxActive);
        Assert.Equal(["A", "B"], entered);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task ReviewStarter_queued_review_is_not_dropped_while_another_review_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var todos = TempDirectories.Todos(dir);
        var stepA = await todos.AddAsync(Session, "Step A", null, null, ct);
        var stepB = await todos.AddAsync(Session, "Step B", null, null, ct);
        stepA = (await todos.SetCommitResultAsync(stepA.Id, "sha-step-a", null, ct))!;
        stepB = (await todos.SetCommitResultAsync(stepB.Id, "sha-step-b", null, ct))!;
        var replyA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maxActive = 0;
        var gate = new object();
        var scheduler = CreateScheduler(prompt =>
        {
            var now = Interlocked.Increment(ref active);
            lock (gate)
            {
                if (now > maxActive)
                {
                    maxActive = now;
                }
            }

            return FinishAsync(prompt.Contains("Step A", StringComparison.Ordinal)
                ? replyA.Task
                : Task.FromResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```"));
        });

        async Task<string> FinishAsync(Task<string> reply)
        {
            try
            {
                return await reply.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var completed = new List<string>();
        var bothDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets([]),
            todos,
            ledger: ledger,
            reviewCompleted: notice =>
            {
                if (notice.StepId is not { } id)
                {
                    return;
                }

                lock (completed)
                {
                    completed.Add(id);
                    if (completed.Count == 2)
                    {
                        bothDone.TrySetResult();
                    }
                }
            });
        var starter = new ReviewStarter(runner, scheduler);

        var startedA = await starter.StartStepReviewAsync(Session, Workspace, stepA.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, startedA.Status);
        Assert.True(starter.EnqueueStepReview(Session, Workspace, stepB.Id));
        // The queued step shows as checking immediately, before the active review finishes.
        Assert.True(ledger.TryGetReviewPending(Session, stepB.Id, out _));
        Assert.Contains(stepB.Id, ledger.ReviewingStepIds(Session));

        replyA.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(1, maxActive);
        Assert.Contains(stepA.Id, completed);
        Assert.Contains(stepB.Id, completed);
    }

    [Fact]
    public async Task Review_all_queues_behind_an_active_review_reserves_every_target_and_keeps_group_order()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos-queue"));
        var group1 = await todos.FindOrCreateGroupAsync(Session, "Group 1", ct);
        var group2 = await todos.FindOrCreateGroupAsync(Session, "Group 2", ct);
        var stepA = await todos.AddAsync(new TodoAddRequest(Session, "Step A", GroupId: group1.Id), ct);
        var stepB = await todos.AddAsync(new TodoAddRequest(Session, "Step B", GroupId: group1.Id), ct);
        var stepC = await todos.AddAsync(new TodoAddRequest(Session, "Step C", GroupId: group2.Id), ct);
        foreach (var step in new[] { stepA, stepB, stepC })
        {
            await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
            await todos.SetCommitResultAsync(step.Id, "sha-" + step.Id, null, ct);
        }

        var replyA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        var completed = new List<string>();
        var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = CreateScheduler(prompt =>
        {
            lock (order)
            {
                order.Add(prompt.Contains("Step A", StringComparison.Ordinal) ? "A"
                    : prompt.Contains("Step B", StringComparison.Ordinal) ? "B" : "C");
            }

            return prompt.Contains("Step A", StringComparison.Ordinal)
                ? replyA.Task
                : Task.FromResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        });
        var ledger = new StepReviewLedger();
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets([]),
            todos,
            ledger: ledger,
            reviewCompleted: notice =>
            {
                if (notice.StepId is not { } id)
                {
                    return;
                }

                lock (completed)
                {
                    completed.Add(id);
                    if (completed.Count == 3)
                    {
                        allDone.TrySetResult();
                    }
                }
            });
        var starter = new ReviewStarter(runner, scheduler);

        var active = await starter.StartStepReviewAsync(Session, Workspace, stepA.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, active.Status);
        Assert.True(ledger.TryGetReviewPending(Session, stepA.Id, out _));

        var queued = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Started, queued.Status);
        Assert.Equal(2, queued.QueuedCount);
        Assert.True(ledger.TryGetReviewPending(Session, stepB.Id, out _));
        Assert.True(ledger.TryGetReviewPending(Session, stepC.Id, out _));
        Assert.Equal(ReviewStartStatus.Busy, (await starter.StartReviewAllAsync(Session, Workspace, ct)).Status);

        replyA.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        await allDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(["A", "B", "C"], order);
        Assert.Equal([stepA.Id, stepB.Id, stepC.Id], completed);
    }

    [Fact]
    public async Task Review_all_skips_steps_without_a_change_set_and_continues_after_a_failed_target()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos-skip"));
        var noChange = await todos.AddAsync(Session, "Ran checks only", null, null, ct);
        await todos.UpdateAsync(noChange.Id, null, TodoStatus.Done, null, null, ct);
        var bad = await todos.AddAsync(Session, "Bad change set", null, null, ct);
        await todos.UpdateAsync(bad.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(bad.Id, "bad-sha", null, ct);
        var good = await todos.AddAsync(Session, "Good change set", null, null, ct);
        await todos.UpdateAsync(good.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(good.Id, "good-sha", null, ct);

        var goodDone = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new List<string>();
        var scheduler = CreateScheduler(_ => Task.FromResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```"));
        var runner = new ReviewRunner(
            scheduler,
            new SelectiveChangeSets(requested, badCommit: "bad-sha"),
            todos,
            ledger: new StepReviewLedger(),
            reviewCompleted: notice =>
            {
                if (notice.StepId == good.Id)
                {
                    goodDone.TrySetResult(notice);
                }
            });
        var starter = new ReviewStarter(runner, scheduler);

        var queued = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Started, queued.Status);
        Assert.Equal(2, queued.QueuedCount);

        var notice = await goodDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(good.Id, notice.StepId);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
        Assert.Equal(["bad-sha", "good-sha"], requested);
    }

    private sealed class SelectiveChangeSets(List<string> requested, string badCommit) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            var commit = request.Scope switch
            {
                ReviewScope.Commit single => single.Revision,
                ReviewScope.CommitSet set when set.Revisions.Count > 0 => set.Revisions[^1],
                _ => string.Empty,
            };
            lock (requested)
            {
                requested.Add(commit);
            }

            if (string.Equals(commit, badCommit, StringComparison.Ordinal))
            {
                return Task.FromResult(ReviewChangeSetResult.Failed("change set unreadable"));
            }

            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                HeadCommit = commit,
                Files = ["src/Demo.cs"],
                Commits = [new ReviewCommit(commit, "commit " + commit)],
            }));
        }
    }

    [Fact]
    public async Task Step_review_without_a_change_set_is_refused_before_any_change_set_read()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos-no-change-review"));
        var step = await todos.AddAsync(Session, "Ran checks only", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        var requests = new List<ReviewChangeSetRequest>();
        var scheduler = CreateScheduler(_ => Task.FromResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```"));
        var notices = new List<ReviewCompletion>();
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets(requests),
            todos,
            ledger: new StepReviewLedger(),
            reviewCompleted: notice => notices.Add(notice));
        var starter = new ReviewStarter(runner, scheduler);

        var result = await starter.StartStepReviewAsync(Session, Workspace, step.Id, ct);

        Assert.Equal(ReviewStartStatus.Refused, result.Status);
        Assert.Equal($"TODO \"{step.Id}\" has no change set to review.", result.Reason);
        Assert.Empty(requests);
        Assert.Empty(scheduler.Instances);
        var notice = Assert.Single(notices);
        Assert.Equal(ReviewCompletionStatus.Failed, notice.Status);
    }

    [Fact]
    public async Task Step_review_with_only_a_change_artifact_reviews_its_recorded_paths()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos-change-artifact"));
        var step = await todos.AddAsync(Session, "Ran checks only", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        step = (await todos.AppendArtifactAsync(step.Id, new TodoArtifact(TodoArtifactKind.Change, "src/A.cs"), ct))!;
        var requests = new List<ReviewChangeSetRequest>();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = CreateScheduler(_ => reply.Task);
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets(requests),
            todos,
            ledger: new StepReviewLedger(),
            reviewCompleted: notice => completed.TrySetResult(notice));
        var starter = new ReviewStarter(runner, scheduler);

        var direct = ReviewRunner.StepReview(new ToolContext(Session, Workspace), "main", NoOpAgentEventSink.Instance, step);
        Assert.Equal(new ReviewScope.Branch(), direct.ChangeSet.Scope);
        Assert.True(direct.ChangeSet.NarrowToSession);
        Assert.Equal(["src/A.cs"], direct.ChangeSet.Paths);

        var started = await starter.StartStepReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        var request = Assert.Single(requests);
        Assert.Equal(new ReviewScope.Branch(), request.Scope);
        Assert.True(request.NarrowToSession);
        Assert.Equal(["src/A.cs"], request.Paths);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
    }

    [Fact]
    public async Task Review_all_reports_busy_when_a_single_review_is_running_and_nothing_new_is_queued()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos-review-busy"));
        var step = await todos.AddAsync(Session, "Only step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "sha-only", null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduler = CreateScheduler(_ => reply.Task);
        var runner = new ReviewRunner(
            scheduler,
            new RecordingChangeSets([]),
            todos,
            ledger: new StepReviewLedger(),
            reviewCompleted: notice => completed.TrySetResult(notice));
        var starter = new ReviewStarter(runner, scheduler);

        var active = await starter.StartStepReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, active.Status);
        Assert.Equal(ReviewStartStatus.Busy, (await starter.StartReviewAllAsync(Session, Workspace, ct)).Status);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
    }

    [Fact]
    public async Task Agent_host_forwards_pending_changes_and_lists_in_flight_steps()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = TempDirectories.Todos(Path.Combine(dir, "todos-pending-host"));
        var step = await todos.AddAsync(Session, "Watched step", null, null, ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.Done, null, null, ct);
        await todos.SetCommitResultAsync(step.Id, "sha-watched", null, ct);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ReviewCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingChanges = new List<string>();
        using var reviews = new ReviewStore(Path.Combine(dir, "reviews-pending-host"));
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = static _ => throw new InvalidOperationException("no model is asked here"),
            Todos = todos,
            Tools = [],
            Agents = [new AgentDefinition("Reviewer", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))],
            Layers = new PromptLayers("sys", null, null),
            Composer = new PromptComposer(),
            Reviews = new RecordingChangeSets([]),
            StepReviewStore = new StepReviewLedgerStore(reviews),
            ReviewPendingChanged = pendingChanges.Add,
            ReviewCompleted = notice => completed.TrySetResult(notice),
            Options = new AgentOptions { MaxSubAgentDepth = 2 },
        });
        host.SubAgents.Runner = async (instance, message, sink, token) =>
        {
            instance.Add(message, 1);
            var text = await reply.Task.WaitAsync(token).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };

        var started = await host.StartReviewAsync(Session, Workspace, step.Id, ct);
        Assert.Equal(ReviewStartStatus.Started, started.Status);
        Assert.Equal([Session], pendingChanges);
        Assert.Contains(step.Id, host.ReviewingStepIds(Session));

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var notice = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, notice.Verdict);
        Assert.Equal([Session, Session], pendingChanges);
        Assert.Empty(host.ReviewingStepIds(Session));
    }

    [Fact]
    public void Step_review_ledger_announces_pending_changes_for_plan_refresh()
    {
        var ledger = new StepReviewLedger();
        var changed = new List<string>();
        ledger.ReviewingChanged += changed.Add;

        Assert.True(ledger.TryReserveReviewPending(Session, "s1", "t1", reportsToConversation: true));
        Assert.True(ledger.TryGetReviewPending(Session, "s1", out var modelReview) && modelReview.ReportsToConversation);
        Assert.Equal([Session], changed);
        Assert.False(ledger.TryReserveReviewPending(Session, "s1", "t2", reportsToConversation: true));
        Assert.Equal([Session], changed);
        Assert.True(ledger.TryCompleteReview(Session, "s1", "t1"));
        Assert.Equal([Session, Session], changed);

        Assert.True(ledger.TryReserveReviewPending(Session, "s2", "t3", reportsToConversation: false));
        Assert.True(ledger.TryGetReviewPending(Session, "s2", out var hostReview) && !hostReview.ReportsToConversation);
        ledger.Forget(Session, "s2");
        Assert.Equal([Session, Session, Session, Session], changed);
    }

    private static SubAgentScheduler CreateScheduler(Func<string, Task<string>> respond)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog(BuiltInAgents.All),
            new PromptLayers("sys", null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, _, ct) =>
        {
            var prompt = string.Join("\n", message.Content.OfType<TextBlock>().Select(static b => b.Text));
            instance.Add(message, 1);
            var text = await respond(prompt).WaitAsync(ct).ConfigureAwait(false);
            instance.Add(ChatMessage.Assistant(text), 2);
            return new AgentRunResult(text, TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    private sealed class RecordingChangeSets(List<ReviewChangeSetRequest> requests, string? emptyCommit = null) : IReviewChangeSetSource
    {
        public Task<ReviewChangeSetResult> BuildAsync(ReviewChangeSetRequest request, CancellationToken ct)
        {
            lock (requests)
            {
                requests.Add(request);
            }

            if (emptyCommit is not null
                && request.Scope is ReviewScope.Commit emptySingle
                && string.Equals(emptySingle.Revision, emptyCommit, StringComparison.Ordinal))
            {
                return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
                {
                    WorkingDirectory = request.WorkingDirectory,
                    HeadCommit = emptyCommit,
                    Scope = request.Scope,
                    Files = [],
                    Commits = [],
                }));
            }

            var single = request.Scope as ReviewScope.Commit;
            var revisions = request.Scope is ReviewScope.CommitSet set ? set.Revisions : [];
            var commitSha = single?.Revision ?? (revisions.Count > 0 ? revisions[^1] : "head1234");
            // Match ReviewChangeSetSource ordering: newest-first.
            var commits = revisions.Count > 0
                ? revisions.Reverse().Select(static sha => new ReviewCommit(sha, "commit " + sha)).ToList()
                : [new ReviewCommit(commitSha, "commit " + commitSha)];

            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                HeadCommit = commitSha,
                Base = request.Scope is ReviewScope.Branch branch ? branch.Base : null,
                Scope = request.Scope,
                Files = ["src/Demo.cs"],
                Commits = commits,
            }));
        }
    }
}
