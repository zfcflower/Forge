using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class TodoToolsTests : IDisposable
{
    private const string Session = "todo-tools-s1";
    private const string Workspace = "D:/work/repo";
    private const string ConsistencyNudge = "note: nothing is in_progress — flip the step you're working on.";

    private readonly string dir = TempDirectories.Create("forge-todo-tools-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private SqliteTodoStore CreateStore() => new(Path.Combine(dir, "forge.db"));

    private static async Task<ToolResult> InvokeAsync(
        ITool tool,
        string json,
        CancellationToken ct,
        ToolContext? context = null) =>
        await tool.InvokeAsync(
            new ToolCall("c", tool.Definition.Name, json),
            context ?? new ToolContext(Session, Workspace),
            ct);

    private static ToolContext RootContext(SqliteTodoStore store) =>
        new(Session, Workspace) { Tools = new ToolRegistry([new TodoPlanSummaryTool(store)]) };

    private static string FirstLine(ToolResult result) => result.Content.Split('\n')[0];

    private sealed class RecordingCommitter(SqliteTodoStore store, StepCommitResult result) : IStepCommitter
    {
        public List<TodoItem> Committed { get; } = [];

        public Task StepStartedAsync(TodoItem item, CancellationToken ct) => Task.CompletedTask;

        public Task StepRemovedAsync(TodoItem item, CancellationToken ct) => Task.CompletedTask;

        public async Task<StepCommitResult> CommitStepAsync(TodoItem item, CancellationToken ct)
        {
            Committed.Add(item);
            if (result.Outcome == StepCommitOutcome.Failed)
            {
                await store.SetCommitResultAsync(item.Id, null, result.Message, ct);
            }
            else if (result.Outcome == StepCommitOutcome.Committed && result.CommitId is not null)
            {
                await store.SetCommitResultAsync(item.Id, result.CommitId, null, ct);
            }

            return result;
        }
    }

    [Fact]
    public async Task Todo_tools_have_the_expected_names_schemas_and_side_effects()
    {
        await using var todos = CreateStore();
        ITool[] tools =
        [
            new TodoListTool(todos),
            new TodoAddTool(todos),
            new TodoUpdateTool(todos),
            new TodoPromoteTool(todos),
            new TodoRemoveTool(todos),
            new TodoWriteTool(todos),
            new TodoPlanSummaryTool(todos),
        ];
        Assert.Equal(
            ["todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary"],
            tools.Select(static tool => tool.Definition.Name));
        Assert.Equal(ToolSideEffect.ReadOnly, tools[0].SideEffect);
        foreach (var tool in tools.Skip(1))
        {
            Assert.Equal(ToolSideEffect.Write, tool.SideEffect);
        }

        foreach (var tool in tools)
        {
            using var schema = JsonDocument.Parse(tool.Definition.InputSchemaJson);
            Assert.Equal(JsonValueKind.Object, schema.RootElement.ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(tool.Definition.Description));
        }
    }

    [Fact]
    public async Task AgentHost_registers_all_seven_todo_tools()
    {
        await using var todos = CreateStore();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = static _ => throw new InvalidOperationException("no provider is built in this test"),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Todos = todos,
        });

        var names = host.AllTools.BuiltIns.Select(static tool => tool.Definition.Name).ToList();
        foreach (var expected in new[] { "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary" })
        {
            Assert.Contains(expected, names);
        }

        Assert.DoesNotContain("todo", names);
    }

    [Fact]
    public async Task Todo_tools_validate_missing_and_wrong_type_arguments()
    {
        await using var todos = CreateStore();
        var add = new TodoAddTool(todos);
        var update = new TodoUpdateTool(todos);
        var write = new TodoWriteTool(todos);
        var planSummary = new TodoPlanSummaryTool(todos);
        var list = new TodoListTool(todos);
        var ct = TestContext.Current.CancellationToken;

        var missingTitle = await InvokeAsync(add, "{}", ct);
        Assert.True(missingTitle.IsError);
        Assert.Equal(
            $"TodoAddRequest: there is no argument given that corresponds to the required parameter 'title'\nCorrect structure: {ToolStructures.Of("todo_add")}",
            missingTitle.Content);

        var missingId = await InvokeAsync(update, "{}", ct);
        Assert.True(missingId.IsError);
        Assert.Equal(ToolArgumentError.RequiredArgument("todo_update", "id"), missingId.Content);

        var badStatus = await InvokeAsync(update, """{"id":"x","status":"bogus"}""", ct);
        Assert.True(badStatus.IsError);
        Assert.Equal(
            ToolArgumentError.Refusal("todo_update", "'status' must be one of pending, in_progress or done"),
            badStatus.Content);

        var missingGroups = await InvokeAsync(write, "{}", ct);
        Assert.True(missingGroups.IsError);
        Assert.Equal(
            $"TodoWriteRequest: there is no argument given that corresponds to the required parameter 'groups'\nCorrect structure: {ToolStructures.Of("todo_write")}",
            missingGroups.Content);

        var missingTodos = await InvokeAsync(write, """{"groups":[{"title":"Plan"}]}""", ct);
        Assert.True(missingTodos.IsError);
        Assert.Equal(
            $"TodoWriteRequest: group 1 requires a 'todos' array\nCorrect structure: {ToolStructures.Of("todo_write")}",
            missingTodos.Content);

        var missingSummary = await InvokeAsync(planSummary, "{}", ct);
        Assert.True(missingSummary.IsError);
        Assert.Equal(
            $"TodoPlanSummaryRequest: there is no argument given that corresponds to the required parameter 'summary'\nCorrect structure: {ToolStructures.Of("todo_plan_summary")}",
            missingSummary.Content);

        var notObject = await list.InvokeAsync(new ToolCall("c", TodoListTool.Name, "[]"), new ToolContext(Session, Workspace), ct);
        Assert.True(notObject.IsError);
        Assert.Equal(
            $"TodoListRequest: the arguments are not a JSON object (got an array)\nCorrect structure: {ToolStructures.Of("todo_list")}",
            notObject.Content);

        var invalidJson = await list.InvokeAsync(new ToolCall("c", TodoListTool.Name, "{"), new ToolContext(Session, Workspace), ct);
        Assert.True(invalidJson.IsError);
        Assert.Contains(
            "TodoListRequest: the arguments are not valid JSON: ",
            invalidJson.Content,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Todo_list_renders_groups_with_glyphs_loose_last_and_filters_by_status()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var plan = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var draft = await todos.AddAsync(new TodoAddRequest(Session, "Draft", GroupId: plan.Id), ct);
        var build = await todos.AddAsync(new TodoAddRequest(Session, "Build", GroupId: plan.Id), ct);
        var verify = await todos.AddAsync(new TodoAddRequest(Session, "Verify", GroupId: plan.Id), ct);
        await todos.UpdateAsync(build.Id, null, TodoStatus.InProgress, null, ct);
        await todos.UpdateAsync(verify.Id, null, TodoStatus.Done, null, ct);
        await todos.FindOrCreateGroupAsync(Session, "Later", ct);
        var note = await todos.AddAsync(new TodoAddRequest(Session, "Note", Origin: TodoOrigin.User), ct);

        var tool = new TodoListTool(todos);
        var all = await InvokeAsync(tool, "{}", ct);
        Assert.False(all.IsError, all.Content);
        Assert.Equal(
            [
                "▸ Plan [active 1/3]",
                $"  [ ] Draft — {draft.Id}",
                $"  [~] Build — {build.Id}",
                $"  [x] Verify — {verify.Id}",
                "▸ Later [pending 0/0]",
                "Loose queue:",
                $"[ ] Note — {note.Id}",
            ],
            all.Content.Split('\n'));

        var done = await InvokeAsync(tool, """{"status":"done"}""", ct);
        Assert.False(done.IsError, done.Content);
        Assert.Equal($"[x] Verify — {verify.Id}", done.Content);

        var pending = await InvokeAsync(tool, """{"status":"pending"}""", ct);
        Assert.Equal($"[ ] Draft — {draft.Id}\n[ ] Note — {note.Id}", pending.Content);

        var noMatches = await InvokeAsync(tool, """{"status":"in_progress"}""", ct);
        Assert.Equal($"[~] Build — {build.Id}", noMatches.Content);
        await todos.UpdateAsync(build.Id, null, TodoStatus.Pending, null, ct);
        noMatches = await InvokeAsync(tool, """{"status":"in_progress"}""", ct);
        Assert.Equal("No in_progress TODOs.", noMatches.Content);
    }

    [Fact]
    public async Task Todo_list_reports_empty_plan_no_more_lines_and_rejects_bad_offsets()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var tool = new TodoListTool(todos);

        var empty = await InvokeAsync(tool, "{}", ct);
        Assert.Equal("The plan is empty.", empty.Content);

        await InvokeAsync(new TodoAddTool(todos), """{"title":"Only"}""", ct);
        var pastEnd = await InvokeAsync(tool, """{"offset":99}""", ct);
        Assert.Equal("No more plan lines. Restart at offset: 0 if the plan changed.", pastEnd.Content);

        foreach (var (bad, expected) in new[]
        {
            ("""{"offset":-1}""", "TodoListRequest: Use a nonnegative integer offset"),
            ("""{"offset":1.5}""", "TodoListRequest: cannot convert argument 'offset' from 'a number' to 'int?'"),
            ("""{"offset":"1"}""", "TodoListRequest: cannot convert argument 'offset' from 'a string' to 'int?'"),
        })
        {
            var rejected = await InvokeAsync(tool, bad, ct);
            Assert.True(rejected.IsError, bad);
            Assert.Equal($"{expected}\nCorrect structure: {ToolStructures.Of("todo_list")}", rejected.Content);
        }
    }

    [Fact]
    public async Task Todo_list_pages_by_offset_and_reports_continuation()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var add = new TodoAddTool(todos);
        var ids = new List<string>();
        foreach (var title in new[] { "One", "Two", "Three", "Four", "Five" })
        {
            var added = await InvokeAsync(add, $$"""{"title":"{{title}}"}""", ct);
            ids.Add(FirstLine(added)[(FirstLine(added).IndexOf(" — ", StringComparison.Ordinal) + 3)..]);
        }

        // 3 rendered lines per page (MaxLines 13 - 10 reserve lines); 5 items + nudge = 6 lines.
        var tool = new TodoListTool(todos, OutputBudget.Create(OutputBudget.DefaultInlineBytes, maxLines: 13));
        var first = await InvokeAsync(tool, "{}", ct);
        Assert.False(first.IsError, first.Content);
        Assert.Equal(
            [
                $"[ ] One — {ids[0]}",
                $"[ ] Two — {ids[1]}",
                $"[ ] Three — {ids[2]}",
                "More plan lines: call todo_list with offset: 3. Restart at offset: 0 after plan edits.",
            ],
            first.Content.Split('\n'));

        var second = await InvokeAsync(tool, """{"offset":3}""", ct);
        Assert.Equal(
            [
                $"[ ] Four — {ids[3]}",
                $"[ ] Five — {ids[4]}",
                ConsistencyNudge,
            ],
            second.Content.Split('\n'));

        var filtered = await InvokeAsync(tool, """{"status":"pending"}""", ct);
        Assert.Equal(
            [
                $"[ ] One — {ids[0]}",
                $"[ ] Two — {ids[1]}",
                $"[ ] Three — {ids[2]}",
                "More plan lines: call todo_list with offset: 3 and status: pending. Restart at offset: 0 after plan edits.",
            ],
            filtered.Content.Split('\n'));
    }

    [Fact]
    public async Task Todo_list_returns_an_oversized_first_line_whole_and_continues_at_the_next_line()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var longTitle = new string('x', 200);
        var longItem = await todos.AddAsync(new TodoAddRequest(Session, longTitle), ct);
        var next = await todos.AddAsync(new TodoAddRequest(Session, "Next"), ct);

        // 2200 - 2048 = 152 bytes per page: the first line is larger and comes back whole, the body advances one line.
        var tool = new TodoListTool(todos, OutputBudget.Create(2200, maxLines: OutputBudget.DefaultMaxLines));
        var first = await InvokeAsync(tool, "{}", ct);
        Assert.Equal(
            [
                $"[ ] {longTitle} — {longItem.Id}",
                "More plan lines: call todo_list with offset: 1. Restart at offset: 0 after plan edits.",
            ],
            first.Content.Split('\n'));

        var second = await InvokeAsync(tool, """{"offset":1}""", ct);
        Assert.Equal(
            [
                $"[ ] Next — {next.Id}",
                ConsistencyNudge,
            ],
            second.Content.Split('\n'));
    }

    [Fact]
    public async Task Todo_add_rejects_loose_and_unknown_anchors_and_after_wins_over_group()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var add = new TodoAddTool(todos);
        var loose = await todos.AddAsync(new TodoAddRequest(Session, "Loose ask"), ct);

        var looseAnchor = await InvokeAsync(add, $$"""{"title":"X","after":"{{loose.Id}}"}""", ct);
        Assert.True(looseAnchor.IsError);
        Assert.Equal(
            $"\"{loose.Id}\" is a loose item — anchor to a step inside a task, or pass `group` to append there (loose items are promoted into a group, not grown with siblings).",
            looseAnchor.Content);

        var unknownAnchor = await InvokeAsync(add, """{"title":"X","after":"missing"}""", ct);
        Assert.True(unknownAnchor.IsError);
        Assert.Equal("No step with id \"missing\" to insert after.", unknownAnchor.Content);

        var first = await InvokeAsync(add, """{"title":"First step","group":"  New   Task "}""", ct);
        Assert.False(first.IsError, first.Content);
        var firstId = FirstLine(first)[(FirstLine(first).IndexOf(" — ", StringComparison.Ordinal) + 3)..];
        Assert.Equal($"[ ] First step — {firstId}", FirstLine(first).Replace("Added: ", string.Empty, StringComparison.Ordinal));
        Assert.Contains(ConsistencyNudge, first.Content, StringComparison.Ordinal);
        var group = Assert.Single(await todos.ListGroupsAsync(Session, ct));
        Assert.Equal("New Task", group.Title);

        var second = await InvokeAsync(add, $$"""{"title":"Second step","group":"Other","after":"{{firstId}}"}""", ct);
        Assert.False(second.IsError, second.Content);
        Assert.Single(await todos.ListGroupsAsync(Session, ct));
        var steps = (await todos.ListAsync(Session, ct))
            .Where(item => item.GroupId == group.Id)
            .OrderBy(static item => item.Order)
            .ToList();
        Assert.Equal(["First step", "Second step"], steps.Select(static item => item.Title));
        Assert.Equal(group.Id, steps[1].GroupId);

        var looseAdded = await InvokeAsync(add, """{"title":"Loose note"}""", ct);
        Assert.False(looseAdded.IsError, looseAdded.Content);
        Assert.Contains(await todos.ListAsync(Session, ct), item => item.Title == "Loose note" && item.GroupId is null);
    }

    [Fact]
    public async Task Todo_update_pauses_the_previous_in_progress_item_and_reports_it()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var first = await todos.AddAsync(new TodoAddRequest(Session, "First", GroupId: group.Id), ct);
        var second = await todos.AddAsync(new TodoAddRequest(Session, "Second", GroupId: group.Id), ct);
        var update = new TodoUpdateTool(todos);

        var started = await InvokeAsync(update, $$"""{"id":"{{first.Id}}","status":"in_progress"}""", ct);
        Assert.Equal($"Updated: [~] First — {first.Id}", started.Content);

        var demoted = await InvokeAsync(update, $$"""{"id":"{{second.Id}}","status":"in_progress"}""", ct);
        Assert.Equal(
            [
                $"Updated: [~] Second — {second.Id}",
                $"(paused: {first.Id} \"First\" — back to pending)",
            ],
            demoted.Content.Split('\n'));
        var reloaded = await todos.ListAsync(Session, ct);
        Assert.Equal(TodoStatus.Pending, Assert.Single(reloaded, item => item.Id == first.Id).Status);
        Assert.Equal(TodoStatus.InProgress, Assert.Single(reloaded, item => item.Id == second.Id).Status);
    }

    [Fact]
    public async Task Todo_update_done_reports_next_step_and_plan_complete_nudges()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var first = await todos.AddAsync(new TodoAddRequest(Session, "First", GroupId: group.Id), ct);
        var second = await todos.AddAsync(new TodoAddRequest(Session, "Second", GroupId: group.Id), ct);
        var update = new TodoUpdateTool(todos);
        var context = RootContext(todos);

        await InvokeAsync(update, $$"""{"id":"{{first.Id}}","status":"in_progress"}""", ct, context);
        var doneFirst = await InvokeAsync(update, $$"""{"id":"{{first.Id}}","status":"done"}""", ct, context);
        Assert.Equal(
            [
                $"Updated: [x] First — {first.Id}",
                $"next: {second.Id} \"Second\" — mark it in_progress when you start.",
            ],
            doneFirst.Content.Split('\n'));

        await InvokeAsync(update, $$"""{"id":"{{second.Id}}","status":"in_progress"}""", ct, context);
        var doneLast = await InvokeAsync(update, $$"""{"id":"{{second.Id}}","status":"done"}""", ct, context);
        Assert.Equal(
            [
                $"Updated: [x] Second — {second.Id}",
                "plan complete — write a cumulative overall summary with todo_plan_summary covering EVERYTHING done across all tasks, not just the last step, in PR-body shape (## Summary / ## Changes / ## Testing).",
            ],
            doneLast.Content.Split('\n'));
    }

    [Fact]
    public async Task Todo_update_plan_complete_echoes_an_existing_summary_to_extend()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Only", GroupId: group.Id), ct);
        await todos.SetPlanSummaryAsync(Session, "## Summary\nEarlier work.", ct);
        var update = new TodoUpdateTool(todos);
        var context = RootContext(todos);

        await InvokeAsync(update, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct, context);
        var done = await InvokeAsync(update, $$"""{"id":"{{step.Id}}","status":"done"}""", ct, context);
        var lines = done.Content.Split('\n');
        Assert.Equal($"Updated: [x] Only — {step.Id}", lines[0]);
        Assert.Equal(
            "plan complete — a summary from an earlier completion is still here; EXTEND it with todo_plan_summary so it keeps covering EVERYTHING done across the whole plan (carry the earlier points forward, add the new work) — do not rewrite it down to only the latest step. Current summary to build on:\n## Summary\nEarlier work.",
            string.Join('\n', lines[1..]));
    }

    [Fact]
    public async Task Todo_update_leaving_done_clears_step_fields_and_same_patch_values_win()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Done step", GroupId: group.Id), ct);
        await todos.UpdateAsync(
            step.Id,
            null,
            TodoStatus.Done,
            null,
            new TodoStepFields("feat: x", "Summary", "check → ok", null),
            ct);
        await todos.SetCommitResultAsync(step.Id, "abc1234def", null, ct);
        var ledger = new StepReviewLedger();
        ledger.Record(Session, step.Id, ReviewVerdict.Approve, "abc1234def", ["abc1234def"]);
        var update = new TodoUpdateTool(todos, ledger: ledger);

        // Reopening with a fresh summary/commit subject keeps the fresh values, clears the omitted one and its commit result.
        var reopened = await InvokeAsync(
            update,
            $$"""{"id":"{{step.Id}}","status":"in_progress","summary":"Fresh summary","commitSubject":"feat: fresh"}""",
            ct);
        Assert.False(reopened.IsError, reopened.Content);
        var afterReopen = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.InProgress, afterReopen.Status);
        Assert.Equal("Fresh summary", afterReopen.Summary);
        Assert.Null(afterReopen.Verification);
        Assert.Equal("feat: fresh", afterReopen.CommitSubject);
        Assert.Null(afterReopen.CommitId);
        // The review verdict is a post-completion state: reopening to fix work does not erase it; the new commit is the
        // unreviewed delta and a path-list fallback is what drops the watermark.
        Assert.Equal(ReviewVerdict.Approve, ledger.Find(Session, step.Id)?.Verdict);

        // Another completed step reopened with no fresh values loses all three done-time fields.
        var other = await todos.AddAsync(new TodoAddRequest(Session, "Other done", GroupId: group.Id), ct);
        await todos.UpdateAsync(
            other.Id,
            null,
            TodoStatus.Done,
            null,
            new TodoStepFields("feat: other", "Other summary", "not verified", null),
            ct);
        var cleared = await InvokeAsync(update, $$"""{"id":"{{other.Id}}","status":"pending"}""", ct);
        Assert.False(cleared.IsError, cleared.Content);
        var afterClear = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == other.Id);
        Assert.Null(afterClear.Summary);
        Assert.Null(afterClear.Verification);
        Assert.Null(afterClear.CommitSubject);
    }

    [Fact]
    public async Task Todo_update_done_commits_and_a_failed_commit_is_retried_on_the_next_done()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Commit me", GroupId: group.Id), ct);

        var failing = new RecordingCommitter(todos, new StepCommitResult(StepCommitOutcome.Failed, null, "hook said no"));
        var update = new TodoUpdateTool(todos, failing);
        var context = RootContext(todos);
        await InvokeAsync(update, $$"""{"id":"{{step.Id}}","status":"in_progress"}""", ct, context);
        var failed = await InvokeAsync(update, $$"""{"id":"{{step.Id}}","status":"done"}""", ct, context);
        var firstDone = $"Updated: [x] Commit me — {step.Id}\n"
            + "plan complete — write a cumulative overall summary with todo_plan_summary covering EVERYTHING done across all tasks, not just the last step, in PR-body shape (## Summary / ## Changes / ## Testing).";
        Assert.Equal(firstDone, failed.Content);
        var failedItem = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.Done, failedItem.Status);
        Assert.Equal("hook said no", failedItem.CommitError);
        Assert.Null(failedItem.CommitId);
        Assert.Single(failing.Committed);

        var succeeding = new RecordingCommitter(todos, new StepCommitResult(StepCommitOutcome.Committed, "abc1234def5678", "Committed."));
        var retryTool = new TodoUpdateTool(todos, succeeding);
        var retried = await InvokeAsync(retryTool, $$"""{"id":"{{step.Id}}","status":"done"}""", ct, context);
        Assert.Equal($"Updated: [x] Commit me — {step.Id}", retried.Content);
        Assert.Single(succeeding.Committed);
        var committed = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal("abc1234def5678", committed.CommitId);
        Assert.Null(committed.CommitError);
    }

    [Fact]
    public async Task Todo_promote_maps_all_four_failures_and_promotes_with_the_same_id()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var tool = new TodoPromoteTool(todos);

        var unknown = await InvokeAsync(tool, """{"id":"missing"}""", ct);
        Assert.True(unknown.IsError);
        Assert.Equal(
            "No TODO with id \"missing\". Check the id with todo_list; a stale id from an older plan read never matches.",
            unknown.Content);

        var plan = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var grouped = await todos.AddAsync(new TodoAddRequest(Session, "Step", GroupId: plan.Id), ct);
        var groupedFailure = await InvokeAsync(tool, $$"""{"id":"{{grouped.Id}}"}""", ct);
        Assert.True(groupedFailure.IsError);
        Assert.Equal(
            $"\"{grouped.Id}\" is already a step inside a group. Promotion only applies to loose items (todo_promote adds a group of its own; a grouped step is already in one).",
            groupedFailure.Content);

        var collisionLoose = await todos.AddAsync(new TodoAddRequest(Session, "Plan"), ct);
        var collision = await InvokeAsync(tool, $$"""{"id":"{{collisionLoose.Id}}"}""", ct);
        Assert.True(collision.IsError);
        Assert.Equal(
            "A group titled the loose item's title already exists. Pass a disambiguating `title:` on todo_promote (a silent merge would make the loose ask disappear without adding any step).",
            collision.Content);
        var collisionOverride = await InvokeAsync(tool, $$"""{"id":"{{collisionLoose.Id}}","title":"Plan"}""", ct);
        Assert.Equal(
            "A group titled \"Plan\" already exists. Pass a disambiguating `title:` on todo_promote (a silent merge would make the loose ask disappear without adding any step).",
            collisionOverride.Content);

        var blankLoose = await todos.AddAsync(new TodoAddRequest(Session, "Blank target"), ct);
        var emptyOverride = await InvokeAsync(tool, $$"""{"id":"{{blankLoose.Id}}","title":"   "}""", ct);
        Assert.True(emptyOverride.IsError);
        Assert.Equal(
            "Resolved group title is empty (override \"   \" normalized to nothing). Pass a non-empty `title:` so the group has an addressable name for later todo_add group: calls.",
            emptyOverride.Content);
        var emptyBare = await InvokeAsync(tool, $$"""{"id":"{{blankLoose.Id}}","title":""}""", ct);
        Assert.Equal(
            "Resolved group title is empty. Pass a non-empty `title:` so the group has an addressable name for later todo_add group: calls.",
            emptyBare.Content);

        var ask = await todos.AddAsync(new TodoAddRequest(Session, "Take this ask"), ct);
        var promoted = await InvokeAsync(tool, $$"""{"id":"{{ask.Id}}","title":"  My   Task "}""", ct);
        Assert.False(promoted.IsError, promoted.Content);
        Assert.Equal(
            [
                $"Promoted {ask.Id} → group \"My Task\" ({ask.Id}). Add its first step with todo_add group:\"My Task\" and flip it in_progress.",
                ConsistencyNudge,
            ],
            promoted.Content.Split('\n'));
        var group = Assert.Single(await todos.ListGroupsAsync(Session, ct), candidate => candidate.Id == ask.Id);
        Assert.Equal("My Task", group.Title);
        Assert.DoesNotContain(await todos.ListAsync(Session, ct), item => item.Id == ask.Id);
    }

    [Fact]
    public async Task Todo_remove_prunes_a_group_it_empties_but_keeps_a_promoted_empty_group()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var loose = await todos.AddAsync(new TodoAddRequest(Session, "Promoted ask"), ct);
        var promoted = await todos.PromoteAsync(loose.Id, null, ct);
        Assert.True(promoted.Ok, promoted.Failure?.ToString());
        var promotedGroupId = promoted.Group!.Id;

        var work = await todos.FindOrCreateGroupAsync(Session, "Work", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Only step", GroupId: work.Id), ct);
        var remove = new TodoRemoveTool(todos);
        var removed = await InvokeAsync(remove, $$"""{"id":"{{step.Id}}"}""", ct);
        Assert.False(removed.IsError, removed.Content);
        Assert.Equal($"Removed {step.Id}.", removed.Content);

        var remainingGroup = Assert.Single(await todos.ListGroupsAsync(Session, ct));
        Assert.Equal(promotedGroupId, remainingGroup.Id);
        Assert.Equal("Promoted ask", remainingGroup.Title);
        Assert.Empty(await todos.ListAsync(Session, ct));

        var missing = await InvokeAsync(remove, """{"id":"nope"}""", ct);
        Assert.True(missing.IsError);
        Assert.Equal("No TODO with id \"nope\".", missing.Content);
    }

    [Fact]
    public async Task Todo_write_refreshes_only_note_ignores_status_clears_summary_and_rerun_is_lossless()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var step = await todos.AddAsync(new TodoAddRequest(Session, "Wire parser", GroupId: group.Id), ct);
        await todos.UpdateAsync(step.Id, null, TodoStatus.InProgress, "old note", ct);
        await todos.UpdateAsync(
            step.Id,
            null,
            null,
            null,
            new TodoStepFields("feat: parser", "Parser summary", "tests → green", null),
            ct);
        await todos.AppendArtifactAsync(step.Id, new TodoArtifact(TodoArtifactKind.File, "src/parser.cs"), ct);
        await todos.SetPlanSummaryAsync(Session, "## Summary\nOld plan summary", ct);
        var write = new TodoWriteTool(todos);

        var args = """
            {
              "groups": [
                { "title": "Plan", "todos": [ { "title": "Wire parser", "status": "done", "note": "new note" } ] }
              ]
            }
            """;
        var result = await InvokeAsync(write, args, ct);
        Assert.False(result.IsError, result.Content);
        Assert.Equal(
            $"Wrote the plan (1 item(s) total):\n▸ Plan [active 0/1]\n  [~] Wire parser — {step.Id}",
            result.Content);
        Assert.Null(await todos.GetPlanSummaryAsync(Session, ct));

        var first = (await todos.ListAsync(Session, ct)).OrderBy(static item => item.Id, StringComparer.Ordinal).ToList();
        var reloaded = Assert.Single(await todos.ListAsync(Session, ct));
        Assert.Equal(step.Id, reloaded.Id);
        Assert.Equal("Wire parser", reloaded.Title);
        Assert.Equal(TodoStatus.InProgress, reloaded.Status);
        Assert.Equal("new note", reloaded.Note);
        Assert.Equal("feat: parser", reloaded.CommitSubject);
        Assert.Equal("Parser summary", reloaded.Summary);
        Assert.Equal("tests → green", reloaded.Verification);
        Assert.Contains(reloaded.Artifacts ?? [], artifact => artifact.Kind == TodoArtifactKind.File && artifact.Value == "src/parser.cs");

        // Re-running the same plan keeps every item's id/status/fields and creates no duplicates.
        var rerun = await InvokeAsync(write, args, ct);
        Assert.False(rerun.IsError, rerun.Content);
        var afterRerun = Assert.Single(await todos.ListAsync(Session, ct));
        Assert.Equal(step.Id, afterRerun.Id);
        Assert.Equal(TodoStatus.InProgress, afterRerun.Status);
        Assert.Equal("new note", afterRerun.Note);
        Assert.Equal("Parser summary", afterRerun.Summary);
        Assert.Equal(first.Count, (await todos.ListAsync(Session, ct)).Count);
    }

    [Fact]
    public async Task Todo_write_carries_loose_done_and_empty_groups_and_user_steps()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var alpha = await todos.FindOrCreateGroupAsync(Session, "Alpha", ct);
        var doneA = await todos.AddAsync(new TodoAddRequest(Session, "Done A", GroupId: alpha.Id), ct);
        await todos.UpdateAsync(doneA.Id, null, TodoStatus.Done, null, ct);
        var dropA = await todos.AddAsync(new TodoAddRequest(Session, "Drop A", GroupId: alpha.Id), ct);
        var userInGroup = await todos.AddAsync(new TodoAddRequest(Session, "User in group", GroupId: alpha.Id, Origin: TodoOrigin.User), ct);

        var empty = await todos.FindOrCreateGroupAsync(Session, "Empty", ct);
        var gamma = await todos.FindOrCreateGroupAsync(Session, "Gamma", ct);
        var doneG = await todos.AddAsync(new TodoAddRequest(Session, "Done G", GroupId: gamma.Id), ct);
        await todos.UpdateAsync(doneG.Id, null, TodoStatus.Done, null, ct);

        var userLoose = await todos.AddAsync(new TodoAddRequest(Session, "User loose", Origin: TodoOrigin.User), ct);
        var agentLoose = await todos.AddAsync(new TodoAddRequest(Session, "Agent loose"), ct);
        var agentLooseDone = await todos.AddAsync(new TodoAddRequest(Session, "Agent loose done"), ct);
        await todos.UpdateAsync(agentLooseDone.Id, null, TodoStatus.Done, null, ct);

        var write = new TodoWriteTool(todos);
        var result = await InvokeAsync(
            write,
            """{"groups":[{"title":"Alpha","todos":[{"title":"New A"}]}]}""",
            ct);
        Assert.False(result.IsError, result.Content);

        var items = await todos.ListAsync(Session, ct);
        var groups = await todos.ListGroupsAsync(Session, ct);
        Assert.Equal(["Alpha", "Empty", "Gamma", "Completed"], groups.Select(static group => group.Title));
        Assert.Equal(empty.Id, groups.Single(static group => group.Title == "Empty").Id);

        // Alpha: dropped open agent step is gone; unmatched done A is appended to the fresh Alpha.
        var freshAlpha = groups.Single(static group => group.Title == "Alpha");
        Assert.NotEqual(alpha.Id, freshAlpha.Id);
        var newA = Assert.Single(items, item => item.Title == "New A");
        Assert.Equal(freshAlpha.Id, newA.GroupId);
        Assert.DoesNotContain(items, item => item.Id == dropA.Id);
        var carriedDoneA = Assert.Single(items, item => item.Id == doneA.Id);
        Assert.Equal(freshAlpha.Id, carriedDoneA.GroupId);
        Assert.Equal(0, newA.Order);
        Assert.Equal(1, carriedDoneA.Order);

        // Gamma is carried as a fresh group with a new id holding its original done item.
        var carriedGamma = groups.Single(static group => group.Title == "Gamma");
        Assert.NotEqual(gamma.Id, carriedGamma.Id);
        var carriedDoneG = Assert.Single(items, item => item.Id == doneG.Id);
        Assert.Equal(carriedGamma.Id, carriedDoneG.GroupId);

        // Loose: existing open/user loose items stay, the user's grouped item moves back, agent loose done lands in Completed.
        var loose = items.Where(static item => item.GroupId is null).OrderBy(static item => item.Order).ToList();
        Assert.Equal([userLoose.Id, agentLoose.Id, userInGroup.Id], loose.Select(static item => item.Id));
        var completed = groups.Single(static group => group.Title == "Completed");
        var completedItem = Assert.Single(items, item => item.Id == agentLooseDone.Id);
        Assert.Equal(completed.Id, completedItem.GroupId);
    }

    [Fact]
    public async Task Todo_write_result_text_when_empty_clears_the_plan()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var write = new TodoWriteTool(todos);
        var cleared = await InvokeAsync(write, """{"groups":[]}""", ct);
        Assert.Equal("Cleared the plan.", cleared.Content);
    }

    [Fact]
    public async Task Todo_plan_summary_saves_clears_and_flags_open_items()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var tool = new TodoPlanSummaryTool(todos);
        var first = await todos.AddAsync(new TodoAddRequest(Session, "Open one"), ct);
        var second = await todos.AddAsync(new TodoAddRequest(Session, "Open two"), ct);

        var savedOpen = await InvokeAsync(tool, """{"summary":"  ## Summary\nDone?  "}""", ct);
        Assert.Equal(
            [
                "Plan summary saved.",
                "note: 2 item(s) are still open — the summary shows once everything is done.",
            ],
            savedOpen.Content.Split('\n'));
        Assert.Equal("## Summary\nDone?", (await todos.GetPlanSummaryAsync(Session, ct))?.Text);

        await todos.UpdateAsync(first.Id, null, TodoStatus.Done, null, ct);
        await todos.UpdateAsync(second.Id, null, TodoStatus.Done, null, ct);
        var savedDone = await InvokeAsync(tool, """{"summary":"Final summary"}""", ct);
        Assert.Equal("Plan summary saved.", savedDone.Content);

        var cleared = await InvokeAsync(tool, """{"summary":"   "}""", ct);
        Assert.Equal("Plan summary cleared.", cleared.Content);
        Assert.Null(await todos.GetPlanSummaryAsync(Session, ct));
    }

    [Fact]
    public async Task Todo_tools_decode_agent_escaped_unicode_and_structural_markdown_newlines()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var add = new TodoAddTool(todos);
        var added = await InvokeAsync(add, JsonSerializer.Serialize(new
        {
            title = @"\u0411\u041b\u041e\u041a",
            group = @"\u0413\u0440\u0443\u043f\u043f\u0430",
            note = @"\u043d\u043e\u0442\u0435",
        }), ct);
        Assert.False(added.IsError, added.Content);
        var step = Assert.Single(await todos.ListAsync(Session, ct));
        Assert.Equal("БЛОК", step.Title);
        Assert.Equal("ноте", step.Note);
        Assert.Equal("Группа", Assert.Single(await todos.ListGroupsAsync(Session, ct)).Title);
        Assert.Equal($"Added: [ ] БЛОК — {step.Id}\n{ConsistencyNudge}", added.Content);

        var update = new TodoUpdateTool(todos);
        var updated = await InvokeAsync(update, JsonSerializer.Serialize(new
        {
            id = step.Id,
            status = "done",
            title = @"  Fix \u2705  bug ",
            note = @"\u0031\u0032",
            summary = @"Lead\u0021\n\n- one",
            verification = @"- unit \u2192 pass\n- lint \u2192 pass\ngrep '\n' src/foo.ts \u2192 2 matches",
            commitSubject = @"feat: \u0411",
        }), ct);
        Assert.False(updated.IsError, updated.Content);
        Assert.Equal($"Updated: [x] Fix ✅ bug — {step.Id}", updated.Content);
        var stored = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal("Fix ✅ bug", stored.Title);
        Assert.Equal("12", stored.Note);
        Assert.Equal("Lead!\n\n- one", stored.Summary);
        Assert.Equal("- unit → pass\n- lint → pass\\ngrep '\\n' src/foo.ts → 2 matches", stored.Verification);
        Assert.Equal("feat: Б", stored.CommitSubject);
    }

    [Fact]
    public async Task Todo_write_promote_plan_summary_decode_agent_escapes_and_user_text_stays_verbatim()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;

        var user = await todos.AddAsync(
            new TodoAddRequest(Session, @"about \u0041", Note: @"\u0042", Origin: TodoOrigin.User),
            ct);
        Assert.Equal(@"about \u0041", user.Title);
        Assert.Equal(@"\u0042", user.Note);
        await todos.UpdateAsync(user.Id, @"still \u0043", null, @"note \u0044", ct);
        var updatedUser = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == user.Id);
        Assert.Equal(@"still \u0043", updatedUser.Title);
        Assert.Equal(@"note \u0044", updatedUser.Note);

        var write = new TodoWriteTool(todos);
        var written = await InvokeAsync(write, JsonSerializer.Serialize(new
        {
            groups = new[]
            {
                new
                {
                    title = @"\u0422\u0430\u0441\u043a",
                    todos = new[]
                    {
                        new { title = @"\u0428\u0430\u0433", note = @"\u0437\u0430\u043c" },
                    },
                },
            },
        }), ct);
        Assert.False(written.IsError, written.Content);
        var step = Assert.Single(await todos.ListAsync(Session, ct), item => item.Origin == TodoOrigin.Agent);
        Assert.Equal("Шаг", step.Title);
        Assert.Equal("зам", step.Note);
        Assert.Equal("Таск", Assert.Single(await todos.ListGroupsAsync(Session, ct)).Title);

        var rewritten = await InvokeAsync(write, JsonSerializer.Serialize(new
        {
            groups = new[]
            {
                new
                {
                    title = @"\u0422\u0430\u0441\u043a",
                    todos = new[]
                    {
                        new { title = @"\u0428\u0430\u0433", status = "done", note = @"\u043d\u043e\u0432" },
                    },
                },
            },
        }), ct);
        Assert.False(rewritten.IsError, rewritten.Content);
        var matched = Assert.Single(await todos.ListAsync(Session, ct), item => item.Id == step.Id);
        Assert.Equal(TodoStatus.Pending, matched.Status);
        Assert.Equal("нов", matched.Note);

        var loose = await todos.AddAsync(new TodoAddRequest(Session, "loose ask"), ct);
        var promoted = await InvokeAsync(
            new TodoPromoteTool(todos),
            JsonSerializer.Serialize(new { id = loose.Id, title = @"\u2705 Group" }),
            ct);
        Assert.False(promoted.IsError, promoted.Content);
        Assert.Contains(await todos.ListGroupsAsync(Session, ct), group => group.Title == "✅ Group");

        var summary = await InvokeAsync(
            new TodoPlanSummaryTool(todos),
            JsonSerializer.Serialize(new { summary = @"Lead\u0021\n\n- one\n- two" }),
            ct);
        Assert.False(summary.IsError, summary.Content);
        Assert.Equal("Lead!\n\n- one\n- two", (await todos.GetPlanSummaryAsync(Session, ct))?.Text);
    }

    [Fact]
    public async Task Plan_complete_reminder_requires_root_summary_tool_and_fires_once_per_completion()
    {
        await using var todos = CreateStore();
        var ct = TestContext.Current.CancellationToken;
        var update = new TodoUpdateTool(todos);
        var group = await todos.FindOrCreateGroupAsync(Session, "Plan", ct);
        var writePrompt = "plan complete — write a cumulative overall summary with todo_plan_summary covering EVERYTHING done across all tasks, not just the last step, in PR-body shape (## Summary / ## Changes / ## Testing).";
        var extendPrompt = "plan complete — a summary from an earlier completion is still here; EXTEND it with todo_plan_summary so it keeps covering EVERYTHING done across the whole plan (carry the earlier points forward, add the new work) — do not rewrite it down to only the latest step. Current summary to build on:\n## Summary\nEarlier.";

        // No agent tool registry (a direct/script call): no reminder.
        var first = await todos.AddAsync(new TodoAddRequest(Session, "One", GroupId: group.Id), ct);
        var firstDone = await InvokeAsync(update, $$"""{"id":"{{first.Id}}","status":"done"}""", ct);
        Assert.Equal($"Updated: [x] One — {first.Id}", firstDone.Content);

        // A child agent or a root without todo_plan_summary: no reminder.
        var second = await todos.AddAsync(new TodoAddRequest(Session, "Two", GroupId: group.Id), ct);
        var childContext = new ToolContext(Session, Workspace, AgentDepth: 1)
        {
            Tools = new ToolRegistry([new TodoPlanSummaryTool(todos)]),
        };
        var secondDone = await InvokeAsync(update, $$"""{"id":"{{second.Id}}","status":"done"}""", ct, childContext);
        Assert.Equal($"Updated: [x] Two — {second.Id}", secondDone.Content);

        var third = await todos.AddAsync(new TodoAddRequest(Session, "Three", GroupId: group.Id), ct);
        var noSummaryTool = new ToolContext(Session, Workspace) { Tools = new ToolRegistry([]) };
        var thirdDone = await InvokeAsync(update, $$"""{"id":"{{third.Id}}","status":"done"}""", ct, noSummaryTool);
        Assert.Equal($"Updated: [x] Three — {third.Id}", thirdDone.Content);

        // Root with todo_plan_summary and no plan summary: one reminder on the final done flip.
        var rootContext = RootContext(todos);
        var fourth = await todos.AddAsync(new TodoAddRequest(Session, "Four", GroupId: group.Id), ct);
        var fourthDone = await InvokeAsync(update, $$"""{"id":"{{fourth.Id}}","status":"done"}""", ct, rootContext);
        Assert.Equal($"Updated: [x] Four — {fourth.Id}\n{writePrompt}", fourthDone.Content);

        // Repeating done on the already-done item does not remind a second time.
        var repeated = await InvokeAsync(update, $$"""{"id":"{{fourth.Id}}","status":"done"}""", ct, rootContext);
        Assert.Equal($"Updated: [x] Four — {fourth.Id}", repeated.Content);

        // A summary older than the newly finished step is echoed for extension.
        var fifth = await todos.AddAsync(new TodoAddRequest(Session, "Five", GroupId: group.Id), ct);
        await todos.SetPlanSummaryAsync(Session, "## Summary\nEarlier.", ct);
        var fifthDone = await InvokeAsync(update, $$"""{"id":"{{fifth.Id}}","status":"done"}""", ct, rootContext);
        Assert.Equal($"Updated: [x] Five — {fifth.Id}\n{extendPrompt}", fifthDone.Content);
    }
}
