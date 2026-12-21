using Forge.Abstractions;
using Forge.App.Git;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Forge.Verification;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Targeted tests for the ThinkRail todos/review alignment and Phase 0 verification guard relaxations:
/// mid-work VerificationTurnGate bypass (with integrity preserved), todo write batch reconcile,
/// multi-commit artifacts + PR fallback summary, code-level remove guard, persisted reviewedShas watermark,
/// durable auto-rereview round cap, reopen verdict preservation, multi-commit delta re-review, and serial Review All.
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
    public async Task VerificationTurnGate_allows_mid_work_turn_without_receipt_but_blocks_tampered_contract()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = Path.Combine(dir, "ws");
        Directory.CreateDirectory(Path.Combine(ws, "specs"));
        Directory.CreateDirectory(Path.Combine(ws, "src", "Demo"));
        await File.WriteAllTextAsync(
            Path.Combine(ws, "specs", "demo.spec.md"),
            "---\nid: demo\ntype: module-design\nstatus: active\n---\n- `demo-1` [manual] Checked manually.\n",
            ct);
        await File.WriteAllTextAsync(Path.Combine(ws, "src", "Demo", "App.cs"), "namespace Demo; public class App {}", ct);

        var policy = VerificationPolicy.Default with { Mode = VerificationMode.Hybrid, FreezeSpecsAndInvariants = true };
        var stateDir = Path.Combine(dir, "vstate");
        var engine = new VerificationEngine(stateDir);
        _ = await engine.LockContractAsync(ws, policy, ct);
        Assert.Equal(ContractPhase.Locked, engine.StateFor(ws).Phase);

        var gate = new VerificationTurnGate(
            engine,
            _ => policy,
            isMidWorkTurn: (_, _, _) => ValueTask.FromResult(true));

        // 1. Mid-work product edit with no verify_specs receipt -> allowed while frozen contract is intact.
        gate.BeginTurn(Session, ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "src", "Demo", "App.cs"), "namespace Demo; public class App { public int X => 1; }", ct);
        var midWork = await gate.CheckAsync(new TurnCompletionContext("main", Session, ws, Depth: 0, HadSideEffects: true, RepairAttempt: 0), ct);
        Assert.True(midWork.Allow);

        // 2. Tampering with a frozen spec file during a mid-work turn -> still denied and marked Tampered.
        gate.BeginTurn(Session, ws);
        await File.WriteAllTextAsync(
            Path.Combine(ws, "specs", "demo.spec.md"),
            "---\nid: demo\ntype: module-design\nstatus: active\n---\n- `demo-1` [manual] Tampered!\n",
            ct);
        var tampered = await gate.CheckAsync(new TurnCompletionContext("main", Session, ws, Depth: 0, HadSideEffects: true, RepairAttempt: 0), ct);
        Assert.False(tampered.Allow);
        Assert.Contains("drifted", tampered.Feedback, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ContractPhase.Tampered, engine.StateFor(ws).Phase);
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
    public async Task Todo_remove_deletes_done_and_reviewing_steps_and_forgets_their_ledger_record()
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
        ledger.TryReserveReviewPending(Session, reviewingStep.Id, "tok-1");
        var tool = new TodoRemoveTool(todos, ledger);

        var removeDone = await tool.InvokeAsync(
            new ToolCall("c1", TodoRemoveTool.Name, $$"""{"id":"{{doneStep.Id}}"}"""),
            new ToolContext(Session, Workspace),
            ct);
        Assert.False(removeDone.IsError, removeDone.Content);
        Assert.Equal($"Removed {doneStep.Id}.", removeDone.Content);
        Assert.Null(ledger.Find(Session, doneStep.Id));

        // A review in flight does not block removing a step: the task-completion gate is gone.
        var removeReviewing = await tool.InvokeAsync(
            new ToolCall("c2", TodoRemoveTool.Name, $$"""{"id":"{{reviewingStep.Id}}"}"""),
            new ToolContext(Session, Workspace),
            ct);
        Assert.False(removeReviewing.IsError, removeReviewing.Content);
        Assert.Equal($"Removed {reviewingStep.Id}.", removeReviewing.Content);
        Assert.Null(ledger.Find(Session, reviewingStep.Id));
        Assert.Empty(await todos.ListAsync(Session, ct));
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

        // Durable cap of 3 rounds blocks further automatic re-review claims across restarts.
        Assert.False(ledger2.TryClaimAutoRereview(Session, "step-1", maxAutoCycles: 3));
        // Higher cap still allows claiming once.
        Assert.True(ledger2.TryClaimAutoRereview(Session, "step-1", maxAutoCycles: 4));

        // UnreviewedShas returns only newly appended commit sha4.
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
        Assert.Equal("bbbb2222", sent.Commit);
        Assert.Equal(["bbbb2222"], sent.Commits);
        Assert.Null(sent.Base);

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
    public async Task VerificationToolGuard_blocks_git_output_flags_and_unlocked_build_exec_directives()
    {
        var ct = TestContext.Current.CancellationToken;
        var ws = Path.Combine(dir, "guard-ws");
        Directory.CreateDirectory(Path.Combine(ws, "specs"));
        await File.WriteAllTextAsync(
            Path.Combine(ws, "specs", "demo.spec.md"),
            "---\nid: demo\ntype: module-design\nstatus: active\n---\n- `demo-1` [manual] Checked.\n",
            ct);

        var engine = new VerificationEngine(Path.Combine(dir, "guard-state"));
        var guard = new VerificationToolGuard(engine, _ => VerificationPolicy.Default);

        // Safe git diff --stat is allowed while unlocked; git diff --output / -o is denied.
        var safeGit = await guard.BeforeCallAsync(
            new ToolGuardRequest("shell", """{"command":"git diff --stat"}""", ToolSideEffect.Execute, ws),
            ct);
        Assert.True(safeGit.Allow);

        var gitOutputLong = await guard.BeforeCallAsync(
            new ToolGuardRequest("shell", """{"command":"git diff --output=src/Demo.cs"}""", ToolSideEffect.Execute, ws),
            ct);
        Assert.False(gitOutputLong.Allow);

        var gitOutputShort = await guard.BeforeCallAsync(
            new ToolGuardRequest("shell", """{"command":"git log -o src/Demo.cs"}""", ToolSideEffect.Execute, ws),
            ct);
        Assert.False(gitOutputShort.Allow);

        // Harmless BuildConfig edit is allowed while unlocked; <Target>/<Exec> injection is denied.
        var harmlessProps = await guard.BeforeCallAsync(
            new ToolGuardRequest("write", """{"path":"Directory.Build.props","content":"<Project><PropertyGroup><LangVersion>preview</LangVersion></PropertyGroup></Project>"}""", ToolSideEffect.Write, ws),
            ct);
        Assert.True(harmlessProps.Allow);

        var execProps = await guard.BeforeCallAsync(
            new ToolGuardRequest("write", """{"path":"Directory.Build.props","content":"<Project><Target Name=\"Hack\" BeforeTargets=\"Build\"><Exec Command=\"echo hi\"/></Target></Project>"}""", ToolSideEffect.Write, ws),
            ct);
        Assert.False(execProps.Allow);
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

        // Leading emptyStep returns NothingToReview internally; queue advances synchronously to realStep and returns Started.
        var first = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Started, first.Status);

        // Concurrent duplicate StartReviewAllAsync while queue is active must return Busy.
        var duplicate = await starter.StartReviewAllAsync(Session, Workspace, ct);
        Assert.Equal(ReviewStartStatus.Busy, duplicate.Status);

        reply.SetResult("```json\n{\"verdict\":\"approve\",\"findings\":[]}\n```");
        var completion = await realDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(ReviewVerdict.Approve, completion.Verdict);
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

            if (emptyCommit is not null && string.Equals(request.Commit, emptyCommit, StringComparison.Ordinal))
            {
                return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
                {
                    WorkingDirectory = request.WorkingDirectory,
                    HeadCommit = emptyCommit,
                    Files = [],
                    Commits = [],
                    DiffText = string.Empty,
                }));
            }

            var commitSha = request.Commit ?? (request.Commits.Count > 0 ? request.Commits[^1] : "head1234");
            // Match ReviewChangeSetSource ordering: newest-first.
            var commits = request.Commits.Count > 0
                ? request.Commits.Reverse().Select(static sha => new ReviewCommit(sha, "commit " + sha)).ToList()
                : [new ReviewCommit(commitSha, "commit " + commitSha)];

            return Task.FromResult(ReviewChangeSetResult.Ok(new ReviewChangeSet
            {
                WorkingDirectory = request.WorkingDirectory,
                HeadCommit = commitSha,
                Base = request.Base,
                SingleCommit = !string.IsNullOrWhiteSpace(request.Commit),
                Files = [new ReviewChangedFile("src/Demo.cs", "modified", false)],
                Commits = commits,
                DiffText = "diff --git a/src/Demo.cs b/src/Demo.cs\n+changed\n",
            }));
        }
    }
}
