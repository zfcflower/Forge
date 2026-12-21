using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Forge-only todo gates are gone: a step starts and finishes without a plan summary or approval, and marking it done
/// needs neither an approving review verdict nor a verification.
/// </summary>
public sealed class TodoGateRemovalTests : IDisposable
{
    private const string Session = "gate-removal-s1";
    private readonly string dir = TempDirectories.Create("forge-gate-removal-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static Task<ToolResult> InvokeAsync(TodoTool tool, string json, CancellationToken ct) =>
        tool.InvokeAsync(new ToolCall("c", TodoTool.Name, json), new ToolContext(Session, "wd"), ct).AsTask();

    private sealed class RecordingCommitter : IStepCommitter
    {
        public List<TodoItem> Committed { get; } = [];

        public Task<StepCommitResult> CommitStepAsync(TodoItem item, CancellationToken ct)
        {
            Committed.Add(item);
            return Task.FromResult(new StepCommitResult(StepCommitOutcome.Committed, "abc1234def5678", "Committed."));
        }
    }

    [Fact]
    public async Task Step_starts_and_finishes_without_a_plan_summary()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "forge.db"));
        var tool = new TodoTool(todos);

        var write = await InvokeAsync(
            tool,
            """{"operation":"write","group":"Plan","items":[{"title":"Implement change"},{"title":"Add tests"}]}""",
            ct);
        Assert.False(write.IsError, write.Content);
        Assert.Null(await todos.GetPlanSummaryAsync(Session, ct));
        Assert.DoesNotContain("plan approval is required", write.Content, StringComparison.OrdinalIgnoreCase);

        var step = Assert.Single(await todos.ListAsync(Session, ct), item => item.Title == "Implement change");
        var started = await InvokeAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress"}""", ct);
        Assert.False(started.IsError, started.Content);

        var done = await InvokeAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"done"}""", ct);
        Assert.False(done.IsError, done.Content);
        Assert.Equal(
            TodoStatus.Done,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id).Status);
    }

    [Fact]
    public async Task Unreviewed_step_without_verification_finishes_and_commits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var todos = new SqliteTodoStore(Path.Combine(dir, "forge.db"));
        var ledger = new StepReviewLedger();
        var committer = new RecordingCommitter();
        var tool = new TodoTool(todos, committer, ledger);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Implement change", GroupId: group.Id), ct);
        ledger.Record(Session, step.Id, ReviewVerdict.RequestChanges, "older1234");

        var started = await InvokeAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress"}""", ct);
        Assert.False(started.IsError, started.Content);

        var done = await InvokeAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"done"}""", ct);
        Assert.False(done.IsError, done.Content);
        Assert.Contains("Step commit: committed", done.Content, StringComparison.Ordinal);
        Assert.Equal(step.Id, Assert.Single(committer.Committed).Id);
        Assert.Equal(
            TodoStatus.Done,
            Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id).Status);
    }
}
