using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// ThinkRail's step completion flow: <c>todo_update</c> <c>done</c> completes the step and reconciles its work window
/// through the committer; a step review is a post-completion state that never blocks completion. Reopening keeps the
/// previous verdict/watermark (the next commit is the unreviewed delta), while a path-list fallback drops the verdict and
/// watermark but keeps the automatic fix round counts.
/// </summary>
public sealed class TodoStepReviewFlowTests : IDisposable
{
    private const string Session = "step-flow-s1";
    private const string Sha1 = "1111111111111111111111111111111111111111";
    private const string Sha2 = "2222222222222222222222222222222222222222";
    private readonly string dir = TempDirectories.Create("forge-step-flow-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private sealed class ScriptedCommitter(ITodoStore store, Func<TodoItem, StepCommitResult> next) : IStepCommitter
    {
        public List<TodoItem> Started { get; } = [];

        public List<TodoItem> Removed { get; } = [];

        public List<TodoItem> Committed { get; } = [];

        public Task StepStartedAsync(TodoItem item, CancellationToken ct)
        {
            Started.Add(item);
            return Task.CompletedTask;
        }

        public Task StepRemovedAsync(TodoItem item, CancellationToken ct)
        {
            Removed.Add(item);
            return Task.CompletedTask;
        }

        public async Task<StepCommitResult> CommitStepAsync(TodoItem item, CancellationToken ct)
        {
            Committed.Add(item);
            var result = next(item);
            if (result.Outcome == StepCommitOutcome.Committed && result.CommitId is { Length: > 0 } sha)
            {
                await store.SetCommitResultAsync(item.Id, sha, null, ct);
            }

            return result;
        }
    }

    private static Task<ToolResult> InvokeAsync(ITool tool, string json, CancellationToken ct) =>
        tool.InvokeAsync(
            new ToolCall("c", tool.Definition.Name, json),
            new ToolContext(Session, "wd"),
            ct).AsTask();

    private async Task<(SqliteTodoStore Todos, TodoItem Step)> StepAsync(string database, CancellationToken ct)
    {
        var todos = new SqliteTodoStore(Path.Combine(dir, database));
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Implement change", GroupId: group.Id), ct);
        return (todos, step);
    }

    [Fact]
    public async Task Done_completes_the_step_and_keeps_review_as_a_separate_post_completion_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("complete", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha1);
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha2, "Committed."));
        var tool = new TodoUpdateTool(todos, committer, ledger);

        var started = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        Assert.False(started.IsError, started.Content);
        Assert.Equal(TodoStatus.InProgress, Assert.Single(committer.Started).Status);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.False(done.IsError, done.Content);
        Assert.StartsWith("Updated: [x] Implement change", done.Content, StringComparison.Ordinal);
        var stored = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.Done, stored.Status);
        Assert.Equal(Sha2, stored.CommitId);
        Assert.Single(committer.Committed);
        // Review findings do not undo or delay completion, and a commit-backed completion keeps the verdict/watermark.
        Assert.Equal(ReviewVerdict.RequestChanges, ledger.Find(Session, step.Id)?.Verdict);
    }

    [Fact]
    public async Task Path_list_fallback_drops_the_verdict_and_watermark_but_keeps_fix_rounds()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("fallback", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha1);
        ledger.NoteBlockedApproval(Session, step.Id);
        var committer = new ScriptedCommitter(
            todos,
            _ => new StepCommitResult(StepCommitOutcome.NoChanges, null, "Attached changed paths.")
            {
                ChangePathsAttached = true,
            });
        var tool = new TodoUpdateTool(todos, committer, ledger);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.False(done.IsError, done.Content);
        Assert.Null(ledger.Find(Session, step.Id));
        Assert.Equal(1, ledger.Rounds(Session, step.Id));
        Assert.Equal(1, ledger.BlockedRounds(Session, step.Id));

        // The kept round count keeps counting: the next non-approving verdict is round two, not a fresh round one.
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha2);
        Assert.Equal(2, ledger.Rounds(Session, step.Id));
    }

    [Fact]
    public async Task Reopening_keeps_the_old_watermark_and_a_new_commit_is_marked_unreviewed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("reopen", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha1, "Committed."));
        var tool = new TodoUpdateTool(todos, committer, ledger);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        ledger.Record(Session, step.Id, ReviewVerdict.Approve, Sha1, [Sha1]);

        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha2, "Committed."));
        tool = new TodoUpdateTool(todos, committer, ledger);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        var stored = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        var record = ledger.Find(Session, step.Id);
        Assert.NotNull(record);
        Assert.Equal(ReviewVerdict.Approve, record.Verdict);
        Assert.Equal([Sha1], record.ReviewedShas);
        Assert.Equal([Sha2], ledger.UnreviewedShas(Session, stored));
    }

    [Fact]
    public async Task Repeating_done_reconciles_the_step_even_when_it_is_already_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("repeat-done", ct);
        await using var _ = todos;
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha1, "Committed."));
        var tool = new TodoUpdateTool(todos, committer);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);

        var first = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        var second = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.False(first.IsError, first.Content);
        Assert.False(second.IsError, second.Content);
        Assert.Equal(2, committer.Committed.Count);
    }

    [Fact]
    public void DropVerdict_invalidates_a_pending_review_and_keeps_the_fix_rounds()
    {
        var ledger = new StepReviewLedger();
        ledger.Record(Session, "step-1", ReviewVerdict.RequestChanges, Sha1);
        Assert.True(ledger.TryReserveReviewPending(Session, "step-1", "token-1", [Sha1]));

        ledger.DropVerdict(Session, "step-1");

        Assert.Null(ledger.Find(Session, "step-1"));
        Assert.False(ledger.TryGetReviewPending(Session, "step-1", out _));
        Assert.False(ledger.TryCompleteReview(Session, "step-1", "token-1", out _));
        Assert.False(ledger.TryRecordReview(Session, "step-1", "token-1", ReviewVerdict.Approve, Sha1, [Sha1], out _));
        Assert.Null(ledger.Find(Session, "step-1"));
        Assert.Equal(1, ledger.Rounds(Session, "step-1"));
    }

    [Fact]
    public async Task Waiting_for_a_pending_review_wakes_when_its_verdict_is_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var ledger = new StepReviewLedger();
        Assert.True(ledger.TryReserveReviewPending(Session, "step-1", "token-1", [Sha1]));

        var waiting = ledger.WaitForReviewPendingClearedAsync(Session, "step-1", ct);
        Assert.False(waiting.IsCompleted);
        Assert.True(ledger.TryRecordReview(Session, "step-1", "token-1", ReviewVerdict.Approve, Sha1, [Sha1], out var rounds));

        await waiting.WaitAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(0, rounds);
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, "step-1")?.Verdict);
        Assert.False(ledger.TryGetReviewPending(Session, "step-1", out _));
    }

    [Fact]
    public async Task A_failed_commit_or_recorded_commit_error_does_not_request_auto_review()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("failed-commit", ct);
        await using var _ = todos;
        var requested = 0;
        var failingCommitter = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Failed, null, "git failed"));
        var failingTool = new TodoUpdateTool(
            todos,
            failingCommitter,
            stepDone: (_, _, _) =>
            {
                requested++;
                return ValueTask.CompletedTask;
            });
        await InvokeAsync(failingTool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        var failedDone = await InvokeAsync(failingTool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.False(failedDone.IsError, failedDone.Content);
        Assert.Equal(0, requested);

        var (erroredTodos, erroredStep) = await StepAsync("commit-error", ct);
        await using var __ = erroredTodos;
        await InvokeAsync(new TodoUpdateTool(erroredTodos), $$"""{"id":"{{erroredStep.Id}}","status":"in_progress"}""", ct);
        await erroredTodos.SetCommitResultAsync(erroredStep.Id, null, "previous failure", ct);
        var erroredRequested = 0;
        var noChangeCommitter = new ScriptedCommitter(
            erroredTodos,
            _ => new StepCommitResult(StepCommitOutcome.NoChanges, null, "No changes."));
        var erroredTool = new TodoUpdateTool(
            erroredTodos,
            noChangeCommitter,
            stepDone: (_, _, _) =>
            {
                erroredRequested++;
                return ValueTask.CompletedTask;
            });
        var erroredDone = await InvokeAsync(erroredTool, $$"""{"id":"{{erroredStep.Id}}","status":"done"}""", ct);

        Assert.False(erroredDone.IsError, erroredDone.Content);
        Assert.Equal(0, erroredRequested);
    }

    [Fact]
    public async Task Starting_another_step_pauses_and_drops_the_previous_window()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, first) = await StepAsync("pause", ct);
        await using var _ = todos;
        var group = Assert.Single(await todos.ListGroupsAsync(Session, ct));
        var second = await todos.AddAsync(new TodoAddRequest(Session, "Second step", GroupId: group.Id), ct);
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.NoChanges, null, "No changes."));
        var tool = new TodoUpdateTool(todos, committer);

        await InvokeAsync(tool, $$"""{"id":"{{first.Id}}","status":"in_progress"}""", ct);
        await InvokeAsync(tool, $$"""{"id":"{{second.Id}}","status":"in_progress"}""", ct);

        Assert.Equal([first.Id, second.Id], committer.Started.Select(static item => item.Id));
        var removed = Assert.Single(committer.Removed);
        Assert.Equal(first.Id, removed.Id);
    }

    private static string ReviewNudgeOf(TodoItem step) =>
        $"review: step {step.Id} changed files — request its step review with spawn_agent " +
        $"(kind: \"Reviewer\", task: \"review step {step.Id}'s change set\", review.stepId: \"{step.Id}\").";

    private static Task<ToolResult> InvokeAsync(ITool tool, string json, ToolContext context, CancellationToken ct) =>
        tool.InvokeAsync(new ToolCall("c", tool.Definition.Name, json), context, ct).AsTask();

    /// <summary>A root agent that holds <see cref="SpawnAgentTool.Name"/>; the reminder is silent without it.</summary>
    private static ToolContext ReviewableContext(bool withSpawnAgent = true) =>
        new(Session, "wd")
        {
            Tools = withSpawnAgent ? new ToolRegistry([new NamedTool(SpawnAgentTool.Name)]) : new ToolRegistry([]),
        };

    /// <summary>One external tool whose only contribution is its name in the caller's registry.</summary>
    private sealed class NamedTool(string name) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "tool", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    [Fact]
    public async Task The_review_reminder_follows_the_agent_step_review_switch_and_the_agent_s_tools()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("nudge-switch", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var enabled = false;
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha1, "Committed."));
        var tool = new TodoUpdateTool(todos, committer, ledger, stepReviewsEnabled: () => enabled);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ReviewableContext(), ct);

        var off = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(), ct);
        Assert.False(off.IsError, off.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}", off.Content);

        // Switch on, but an agent whose spawn_agent is switched off must not be sent after a tool it does not hold.
        enabled = true;
        var noSpawn = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(withSpawnAgent: false), ct);
        Assert.False(noSpawn.IsError, noSpawn.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}", noSpawn.Content);

        var on = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(), ct);
        Assert.False(on.IsError, on.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}\n{ReviewNudgeOf(step)}", on.Content);
    }

    [Fact]
    public async Task A_step_that_changed_no_files_has_no_review_to_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("nudge-no-change", ct);
        await using var _ = todos;
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.NoChanges, null, "No changes."));
        var tool = new TodoUpdateTool(todos, committer, new StepReviewLedger(), stepReviewsEnabled: () => true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ReviewableContext(), ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(), ct);

        Assert.False(done.IsError, done.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}", done.Content);
    }

    [Fact]
    public async Task A_step_is_not_nudged_for_a_commit_its_verdict_already_covers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("nudge-reviewed", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.Approve, Sha1, [Sha1]);
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha1, "Committed."));
        var tool = new TodoUpdateTool(todos, committer, ledger, stepReviewsEnabled: () => true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ReviewableContext(), ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(), ct);

        Assert.False(done.IsError, done.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}", done.Content);
    }

    [Fact]
    public async Task A_terminal_auto_fix_history_is_not_nudged_into_another_review()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("nudge-terminal", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha1, [Sha1]);
        ledger.MarkTerminal(Session, step.Id);
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha2, "Committed."));
        var tool = new TodoUpdateTool(todos, committer, ledger, stepReviewsEnabled: () => true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ReviewableContext(), ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(), ct);

        Assert.False(done.IsError, done.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}", done.Content);
        Assert.Equal(StepReviewLedger.TerminalRounds, ledger.Rounds(Session, step.Id));
    }

    [Fact]
    public async Task The_host_owned_automatic_re_review_replaces_the_reminder()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync("nudge-auto-rereview", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, Sha1, [Sha1]);
        var committer = new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Committed, Sha2, "Committed."));
        var tool = new TodoUpdateTool(todos, committer, ledger, stepReviewsEnabled: () => true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ReviewableContext(), ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ReviewableContext(), ct);

        Assert.False(done.IsError, done.Content);
        Assert.Equal($"Updated: [x] Implement change — {step.Id}", done.Content);
        var stored = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.True(ledger.CanAutoRereview(Session, stored));
    }
}
