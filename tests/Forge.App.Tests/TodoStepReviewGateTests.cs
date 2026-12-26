using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The step-review gate on marking a step done: with agent-triggered step reviews on, <c>todo_update</c> commits the step's
/// changes but keeps the step not done until its step review approves, and only a later call with an approval covering every
/// step commit sets <c>done</c>. With the switch off (or nothing changed) marking done stays the old commit-and-complete.
/// </summary>
public sealed class TodoStepReviewGateTests : IDisposable
{
    private const string Session = "review-gate-s1";
    private const string Sha1 = "1111111111111111111111111111111111111111";
    private const string Sha2 = "2222222222222222222222222222222222222222";
    private readonly string dir = TempDirectories.Create("forge-review-gate-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static Task<ToolResult> InvokeAsync(ITool tool, string json, CancellationToken ct, ToolContext? context = null) =>
        tool.InvokeAsync(
            new ToolCall("c", tool.Definition.Name, json),
            context ?? new ToolContext(Session, "wd"),
            ct).AsTask();

    private sealed class ScriptedCommitter(ITodoStore store, Func<TodoItem, StepCommitResult> next) : IStepCommitter
    {
        public async Task<StepCommitResult> CommitStepAsync(TodoItem item, CancellationToken ct)
        {
            var result = next(item);
            if (result.Outcome == StepCommitOutcome.Committed)
            {
                await store.SetCommitResultAsync(item.Id, result.CommitId, null, ct);
            }
            else if (result.Outcome == StepCommitOutcome.Failed)
            {
                await store.SetCommitResultAsync(item.Id, null, result.Message, ct);
            }

            return result;
        }
    }

    private static StepCommitResult Commit(string sha) =>
        new(StepCommitOutcome.Committed, sha, $"Committed {sha[..7]}: change");

    private static async Task<(SqliteTodoStore Todos, TodoItem Step)> StepAsync(string dir, string database, CancellationToken ct)
    {
        var todos = new SqliteTodoStore(Path.Combine(dir, database));
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Implement change", GroupId: group.Id), ct);
        return (todos, step);
    }

    [Fact]
    public async Task Done_commits_the_step_but_keeps_it_not_done_until_the_review_approves()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "first", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var tool = new TodoUpdateTool(
            todos,
            new ScriptedCommitter(todos, _ => Commit(Sha1)),
            ledger,
            stepReviews: true);
        var started = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        Assert.False(started.IsError, started.Content);

        var refused = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        Assert.True(refused.IsError, refused.Content);
        Assert.Contains("is not done", refused.Content, StringComparison.Ordinal);
        Assert.Contains("review.stepId", refused.Content, StringComparison.Ordinal);
        Assert.Contains("spawn_agent", refused.Content, StringComparison.Ordinal);
        Assert.Contains("1111111", refused.Content, StringComparison.Ordinal);
        var afterRefusal = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.InProgress, afterRefusal.Status);
        Assert.Equal(Sha1, afterRefusal.CommitId);

        ledger.Record(Session, step.Id, ReviewVerdict.Approve, Sha1);
        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        Assert.False(done.IsError, done.Content);
        Assert.StartsWith("Updated: [x] Implement change", done.Content, StringComparison.Ordinal);
        var afterDone = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.Done, afterDone.Status);
    }

    [Fact]
    public async Task A_commit_made_after_the_approval_is_not_covered_and_blocks_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "second", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var commit = Commit(Sha1);
        var tool = new TodoUpdateTool(todos, new ScriptedCommitter(todos, _ => commit), ledger, stepReviews: true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);

        var first = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        Assert.True(first.IsError, first.Content);
        ledger.Record(Session, step.Id, ReviewVerdict.Approve, Sha1);

        // The fix commits a new sha after the approval: the approval covers only the earlier commit.
        commit = Commit(Sha2);
        var stale = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        Assert.True(stale.IsError, stale.Content);
        Assert.Contains("unreviewed", stale.Content, StringComparison.Ordinal);
        var afterStale = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.InProgress, afterStale.Status);

        ledger.Record(Session, step.Id, ReviewVerdict.Approve, Sha2);
        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        Assert.False(done.IsError, done.Content);
        Assert.Equal(
            TodoStatus.Done,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id).Status);
    }

    [Fact]
    public async Task A_step_that_changed_nothing_finishes_without_a_review()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "third", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var tool = new TodoUpdateTool(
            todos,
            new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.NoChanges, null, "No uncommitted changes to commit.")),
            ledger,
            stepReviews: true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.False(done.IsError, done.Content);
        Assert.Equal(
            TodoStatus.Done,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id).Status);
    }

    [Fact]
    public async Task The_gate_is_off_when_step_reviews_are_switched_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "fourth", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var tool = new TodoUpdateTool(todos, new ScriptedCommitter(todos, _ => Commit(Sha1)), ledger);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.False(done.IsError, done.Content);
        var after = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.Done, after.Status);
        Assert.Equal(Sha1, after.CommitId);
    }

    [Fact]
    public async Task A_failed_commit_keeps_the_step_not_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "fifth", ct);
        await using var _ = todos;
        var tool = new TodoUpdateTool(
            todos,
            new ScriptedCommitter(todos, _ => new StepCommitResult(StepCommitOutcome.Failed, null, "git commit failed: hook said no")),
            new StepReviewLedger(),
            stepReviews: true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);

        var failed = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.True(failed.IsError, failed.Content);
        Assert.Contains("hook said no", failed.Content, StringComparison.Ordinal);
        var after = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.InProgress, after.Status);
        Assert.Equal("git commit failed: hook said no", after.CommitError);
    }

    [Fact]
    public async Task A_review_in_flight_keeps_the_step_not_done_and_says_wait()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "sixth", ct);
        await using var _ = todos;
        var ledger = new StepReviewLedger();
        var committed = false;
        var tool = new TodoUpdateTool(
            todos,
            new ScriptedCommitter(todos, _ =>
                committed ? new StepCommitResult(StepCommitOutcome.NoChanges, null, "No uncommitted changes to commit.") : Commit(Sha1)),
            ledger,
            stepReviews: true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        var first = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);
        Assert.True(first.IsError, first.Content);
        committed = true;
        Assert.True(ledger.TryReserveReviewPending(Session, step.Id, "token-1"));

        var waiting = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct);

        Assert.True(waiting.IsError, waiting.Content);
        Assert.Contains("in flight", waiting.Content, StringComparison.Ordinal);
        Assert.Equal(
            TodoStatus.InProgress,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id).Status);
    }

    [Fact]
    public async Task The_gate_needs_spawn_agent_in_the_agents_tool_set()
    {
        var ct = TestContext.Current.CancellationToken;
        var (todos, step) = await StepAsync(dir, "seventh", ct);
        await using var _ = todos;
        var tool = new TodoUpdateTool(
            todos,
            new ScriptedCommitter(todos, _ => Commit(Sha1)),
            new StepReviewLedger(),
            stepReviews: true);
        await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct);
        var context = new ToolContext(Session, "wd") { Tools = new ToolRegistry([]) };

        var done = await InvokeAsync(tool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct, context);

        Assert.False(done.IsError, done.Content);
        Assert.Equal(
            TodoStatus.Done,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id).Status);
    }

    [Fact]
    public async Task Todo_write_refuses_new_steps_starting_done_while_step_reviews_are_on()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "eighth"));
        var gated = new TodoWriteTool(todos, stepReviews: true);

        var refused = await InvokeAsync(
            gated,
            """{"groups":[{"title":"Plan","todos":[{"title":"Implement change","status":"done"}]}]}""",
            ct);
        Assert.True(refused.IsError, refused.Content);
        Assert.Empty(await todos.ListAsync(Session, ct));

        // Reconciling a plan that echoes an already existing step (matched by group + title) with "done" is allowed: the
        // status of a matched step is ignored, so no new done step is created.
        var seeded = new TodoWriteTool(todos);
        var seededWrite = await InvokeAsync(
            seeded,
            """{"groups":[{"title":"Plan","todos":[{"title":"Implement change"}]}]}""",
            ct);
        Assert.False(seededWrite.IsError, seededWrite.Content);
        var echoed = await InvokeAsync(
            gated,
            """{"groups":[{"title":"Plan","todos":[{"title":"Implement change","status":"done"}]}]}""",
            ct);
        Assert.False(echoed.IsError, echoed.Content);
        var echoedItem = Assert.Single(await todos.ListAsync(Session, ct));
        Assert.Equal("Implement change", echoedItem.Title);
        Assert.NotEqual(TodoStatus.Done, echoedItem.Status);

        var ungated = new TodoWriteTool(todos);
        var allowed = await InvokeAsync(
            ungated,
            """{"groups":[{"title":"Other","todos":[{"title":"Another change","status":"done"}]}]}""",
            ct);
        Assert.False(allowed.IsError, allowed.Content);
        Assert.Equal(
            TodoStatus.Done,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Title == "Another change").Status);
    }
}
