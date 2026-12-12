using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The plan approval gate seen through the <c>todo</c> tool over a real <c>forge.db</c>: with approval required, a step of the
/// plan is reminded once and then goes through, loose items are never judged, and a session's first step and its plan summary
/// are written by one call.
/// </summary>
public sealed class PlanApprovalGateTests : IDisposable
{
    private const string Session = "s1";
    private readonly string dir = TempDirectories.Create("forge-plan-approval-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private static TodoTool ToolFor(SqliteTodoStore store, bool required) => new(store, planApprovalRequired: () => required);

    private async Task<ToolResult> CallAsync(TodoTool tool, string json, int depth = 0) =>
        await tool.InvokeAsync(new ToolCall("c", TodoTool.Name, json), new ToolContext(Session, dir, depth), CancellationToken.None);

    /// <summary>Approves the plan exactly as the store holds it, the way the panel does from what it shows.</summary>
    private static async Task ApproveAsync(SqliteTodoStore store)
    {
        var summary = await store.GetPlanSummaryAsync(Session, CancellationToken.None);
        var items = await store.ListAsync(Session, CancellationToken.None);
        Assert.True(await store.SetPlanApprovalAsync(
            Session,
            PlanApproval.TextHash(summary!.Text),
            PlanApproval.StepsFingerprint(items),
            CancellationToken.None));
    }

    /// <summary>Adds a step to the "Plan" group through the tool and returns its id ("Added #id to group ...").</summary>
    private async Task<string> AddStepAsync(TodoTool tool, string title, string? text = null)
    {
        var added = await CallAsync(
            tool,
            text is null
                ? $$"""{"operation":"add","title":{{Json(title)}},"group":"Plan"}"""
                : $$"""{"operation":"add","title":{{Json(title)}},"group":"Plan","planSummary":{{Json(text)}}}""");
        Assert.False(added.IsError, added.Content);
        return added.Content.Split('#')[1].Split(' ')[0];
    }

    /// <summary>A JSON string literal for <paramref name="value"/>, so a multi-line summary can be passed through the tool.</summary>
    private static string Json(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value);
    /// <summary>Puts a step into the "Plan" group straight into the store, for the states the tool does not write.</summary>
    private static async Task<TodoItem> SeedStepAsync(SqliteTodoStore store, string title)
    {
        var group = await store.FindOrCreateGroupAsync(Session, "Plan", CancellationToken.None);
        return await store.AddAsync(new TodoAddRequest(Session, title, GroupId: group.Id), CancellationToken.None);
    }

    private const string NoSummaryLine =
        "plan approval is required and there is no summary yet: no step can start - write it with the 'planSummary' of an add into "
        + "a group, then tell the user the plan waits for approval in the plan panel and end your turn (do not use ask_user for it).";

    private const string PendingLine =
        "plan approval is required and the plan is not approved: no step can start - tell the user the plan waits for "
        + "approval in the plan panel and end your turn (do not use ask_user for it).";

    private const string ApprovedLine = "plan approval is required and the plan is approved: steps may start.";

    [Fact]
    public async Task The_checklist_says_up_front_where_the_plan_stands_for_the_approval_gate()
    {
        var store = TempDirectories.Todos(dir);
        var tool = new TodoTool(store, planApprovalRequired: () => true);
        await SeedStepAsync(store, "first");

        // Laid out with a group and no summary: the header answers before any step tries to start, which is the moment the
        // plan is chosen. Without it the agent learns the same fact only from a refused update.
        var listed = (await CallAsync(tool, """{"operation":"list"}""")).Content;
        Assert.StartsWith(NoSummaryLine + "\n1 group, 1 item:\nGroup ", listed, StringComparison.Ordinal);

        await CallAsync(tool, """{"operation":"add","title":"second","group":"Plan","planSummary":"v1"}""");
        Assert.StartsWith(PendingLine + "\n1 group, 2 items:\n", (await CallAsync(tool, """{"operation":"list"}""")).Content, StringComparison.Ordinal);

        await ApproveAsync(store);
        Assert.StartsWith(ApprovedLine + "\n1 group, 2 items:\n", (await CallAsync(tool, """{"operation":"list"}""")).Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_checklist_still_carries_the_approval_line()
    {
        var store = TempDirectories.Todos(dir);
        var tool = new TodoTool(store, planApprovalRequired: () => true);

        // The first call of a session: no step yet is exactly when the agent has to learn the plan needs approval.
        Assert.Equal(NoSummaryLine + "\nThe checklist is empty.", (await CallAsync(tool, """{"operation":"list"}""")).Content);
    }

    [Fact]
    public async Task The_checklist_carries_no_approval_line_where_the_gate_would_not_refuse()
    {
        var store = TempDirectories.Todos(dir);
        var required = new TodoTool(store, planApprovalRequired: () => true);
        await SeedStepAsync(store, "first");
        var off = new TodoTool(store, planApprovalRequired: () => false);
        var none = new TodoTool(store);

        Assert.StartsWith("1 group, 1 item:\n", (await CallAsync(off, """{"operation":"list"}""")).Content, StringComparison.Ordinal);
        Assert.StartsWith("1 group, 1 item:\n", (await CallAsync(none, """{"operation":"list"}""")).Content, StringComparison.Ordinal);
        Assert.StartsWith("1 group, 1 item:\n", (await CallAsync(required, """{"operation":"list"}""", depth: 1)).Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_first_add_into_a_group_writes_the_summary_with_it_and_without_it_the_add_is_refused()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);

        // Without a summary there is nothing to approve, so the first step and the summary are one call. The refusal comes
        // before the group is created: a refused add leaves no trace.
        var refused = await CallAsync(tool, """{"operation":"add","title":"first","group":"Plan"}""");
        Assert.True(refused.IsError);
        Assert.Equal(
            "todo add into a group requires 'planSummary' while this session has no plan summary (Summary, Changes and Testing sections): the summary and the first step are written together.",
            refused.Content);
        Assert.Null(await store.GetPlanSummaryAsync(Session, CancellationToken.None));
        Assert.Empty(await store.ListAsync(Session, CancellationToken.None));
        Assert.Empty(await store.ListGroupsAsync(Session, CancellationToken.None));

        var added = await CallAsync(tool, """{"operation":"add","title":"first","group":"Plan","planSummary":"## Summary\nDo it"}""");
        Assert.False(added.IsError, added.Content);
        Assert.EndsWith("\nPlan summary saved (16 characters).", added.Content, StringComparison.Ordinal);
        Assert.Equal("## Summary\nDo it", (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!.Text);

        // The summary exists now, so the next step of the same plan needs no text.
        Assert.False((await CallAsync(tool, """{"operation":"add","title":"second","group":"Plan"}""")).IsError);
    }

    [Fact]
    public async Task A_loose_add_never_needs_a_summary()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);

        var added = await CallAsync(tool, """{"operation":"add","title":"queued thing"}""");

        Assert.False(added.IsError, added.Content);
        Assert.Null(await store.GetPlanSummaryAsync(Session, CancellationToken.None));
    }

    [Fact]
    public async Task An_unapproved_plan_reminds_a_step_once_and_lets_the_next_attempt_through()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first", text: "## Summary\nDo it");

        var reminded = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        Assert.True(reminded.IsError);
        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), reminded.Content);
        Assert.Equal(TodoStatus.Pending, (await store.ListAsync(Session, CancellationToken.None)).Single().Status);

        // The gate is a reminder, not a wall: the same step attempted again goes through, unapproved plan and all.
        var started = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        Assert.False(started.IsError, started.Content);
        Assert.Equal(TodoStatus.InProgress, (await store.ListAsync(Session, CancellationToken.None)).Single().Status);
    }

    [Fact]
    public async Task A_plan_without_a_summary_reminds_once_too_and_the_reminder_names_the_way_to_write_one()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await SeedStepAsync(store, "first");

        var reminded = await CallAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress"}""");
        Assert.True(reminded.IsError);
        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.NoSummary), reminded.Content);
        Assert.Contains("the 'planSummary' of the first todo add into a group", reminded.Content, StringComparison.Ordinal);

        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress"}""")).IsError);
    }

    [Fact]
    public async Task Each_step_gets_its_own_reminder_and_revising_the_plan_does_not_repeat_one_already_given()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var first = await AddStepAsync(tool, "first", text: "v1");
        var second = await AddStepAsync(tool, "second");

        Assert.True((await CallAsync(tool, $$"""{"operation":"update","id":"{{first}}","status":"in_progress"}""")).IsError);

        // Revising the plan withdraws the approval again, but a step already told once is not interrupted a second time.
        Assert.False((await CallAsync(tool, """{"operation":"update","planSummary":"v2"}""")).IsError);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{first}}","status":"in_progress"}""")).IsError);

        // The step that was never reminded still gets exactly one.
        var reminded = await CallAsync(tool, $$"""{"operation":"update","id":"{{second}}","status":"in_progress"}""");
        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), reminded.Content);
    }

    [Fact]
    public async Task An_update_without_an_id_only_rewrites_the_planSummary()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first", text: "v1");

        var rewritten = await CallAsync(tool, """{"operation":"update","planSummary":"## Summary\nDone\n\n## Changes\nx\n\n## Testing\ny"}""");

        Assert.False(rewritten.IsError, rewritten.Content);
        Assert.Equal("## Summary\nDone\n\n## Changes\nx\n\n## Testing\ny", (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!.Text);
        Assert.Equal(TodoStatus.Pending, (await store.ListAsync(Session, CancellationToken.None)).Single(item => item.Id == step).Status);

        // Without an id the other fields have no target, and without either there is nothing to do.
        Assert.Equal(
            "todo update without 'id' only rewrites the plan summary; give the 'id' of an item to change it.",
            (await CallAsync(tool, """{"operation":"update","status":"done"}""")).Content);
        Assert.Equal(
            "todo update requires the 'id' of an item, or a non-empty 'planSummary' for the plan summary.",
            (await CallAsync(tool, """{"operation":"update"}""")).Content);
    }

    [Fact]
    public async Task Loose_items_are_never_judged_by_the_plan_approval_gate()
    {
        var store = TempDirectories.Todos(dir);
        var queued = await store.AddAsync(new TodoAddRequest(Session, "user queued", Origin: TodoOrigin.User), CancellationToken.None);
        var tool = ToolFor(store, required: true);

        // Not part of the plan, so neither starting nor finishing one is refused - not even once.
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{queued.Id}}","status":"in_progress"}""")).IsError);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{queued.Id}}","status":"done","summary":"s","verification":"v"}""")).IsError);
        Assert.Equal(TodoStatus.Done, (await store.ListAsync(Session, CancellationToken.None)).Single().Status);
    }

    [Fact]
    public async Task Reopening_a_done_step_gets_the_reminder_too()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first", text: "v1");
        await ApproveAsync(store);
        await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"done","summary":"s","verification":"v"}""");

        await store.ClearPlanApprovalAsync(Session, CancellationToken.None);

        Assert.Equal(
            PlanApproval.Refusal(PlanApprovalState.Pending),
            (await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""")).Content);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""")).IsError);
    }

    [Fact]
    public async Task A_step_cannot_start_under_the_approval_of_its_old_title_by_renaming_it_in_the_same_call()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first", text: "v1");
        await ApproveAsync(store);

        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress","title":"something else entirely"}""");

        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), refused.Content);
        Assert.Equal(TodoStatus.Pending, (await store.ListAsync(Session, CancellationToken.None)).Single(item => item.Id == step).Status);
    }

    [Fact]
    public async Task A_user_driven_child_session_is_not_gated()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await SeedStepAsync(store, "first");

        var started = await CallAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress"}""", depth: 1);

        Assert.False(started.IsError, started.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_the_requirement_neither_a_group_step_nor_a_loose_item_waits_for_anything(bool nullSwitch)
    {
        var store = TempDirectories.Todos(dir);
        var tool = nullSwitch ? new TodoTool(store) : ToolFor(store, required: false);
        var step = await SeedStepAsync(store, "first");
        var loose = await store.AddAsync(Session, "queued", null, null, CancellationToken.None);

        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{step.Id}}","status":"in_progress"}""")).IsError);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{loose.Id}}","status":"in_progress"}""")).IsError);
    }

    [Fact]
    public async Task The_store_approves_only_what_the_user_saw_and_an_approval_is_not_an_edit_of_the_summary()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        await AddStepAsync(tool, "first", text: "what the user read");
        var written = (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!;
        var items = await store.ListAsync(Session, CancellationToken.None);
        var seenText = PlanApproval.TextHash(written.Text);
        var seenSteps = PlanApproval.StepsFingerprint(items);

        // The agent rewrites the summary after the user read it and before the click lands.
        await CallAsync(tool, """{"operation":"update","planSummary":"what the agent wrote since"}""");
        Assert.False(await store.SetPlanApprovalAsync(Session, seenText, seenSteps, CancellationToken.None));
        Assert.Null((await store.GetPlanSummaryAsync(Session, CancellationToken.None))!.ApprovedAt);

        var current = (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!;
        Assert.True(await store.SetPlanApprovalAsync(Session, PlanApproval.TextHash(current.Text), seenSteps, CancellationToken.None));
        var approved = (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!;
        Assert.NotNull(approved.ApprovedAt);
        Assert.Equal(current.UpdatedAt, approved.UpdatedAt);
        Assert.Equal(PlanApprovalState.Approved, PlanApproval.Evaluate(approved, items));

        await store.ClearPlanApprovalAsync(Session, CancellationToken.None);
        var cleared = (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!;
        Assert.Null(cleared.ApprovedTextHash);
        Assert.Equal(PlanApprovalState.Pending, PlanApproval.Evaluate(cleared, items));
    }

    [Fact]
    public async Task An_update_naming_an_item_of_another_session_writes_no_summary()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first", text: "v1");

        // The item check runs before the summary write, so an id that is not this session's cannot leave a half-applied update.
        var refused = await CallAsync(tool, """{"operation":"update","id":"not-an-item","planSummary":"v2"}""");

        Assert.Equal("No todo item 'not-an-item' in this session.", refused.Content);
        Assert.Equal("v1", (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!.Text);
        Assert.Equal(TodoStatus.Pending, (await store.ListAsync(Session, CancellationToken.None)).Single(item => item.Id == step).Status);
    }
    [Fact]
    public async Task The_standalone_summary_operation_is_gone_and_says_which_ones_exist()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);

        Assert.Equal(
            "todo operation must be one of list, add, update, remove, promote, plan_summary_get.",
            (await CallAsync(tool, """{"operation":"plan_summary_set","planSummary":"x"}""")).Content);
    }
}

/// <summary>
/// The plan panel's approval flow over a real store: the record is written before the agent is told, an approval is taken only
/// for what the panel showed, and a send-back reason survives a hand-off that could not be delivered.
/// </summary>
[Collection("forge-app-ui")]
public sealed class PlanPanelApprovalTests : IDisposable
{
    private const string SessionId = "s1";
    private readonly string dir = TempDirectories.Create("forge-plan-panel-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    private sealed class FakeHost(AgentHandoff outcome, bool required = true) : IPlanPanelHost
    {
        public List<string> Prompts { get; } = [];

        /// <summary>What the host reports as each commit's changed-file count; a commit missing here reads as unknown.</summary>
        public Dictionary<string, int> FileCounts { get; } = new(StringComparer.Ordinal);

        public PlanPanelSession? PlanSession => new(SessionId, "session", IsReadOnly: false);

        public bool PlanApprovalRequired => required;

        public bool CanOpenPlanPullRequest => false;

        public void OpenPlanPullRequest()
        {
        }

        public AgentHandoff HandoffToAgent(string prompt)
        {
            Prompts.Add(prompt);
            return outcome;
        }

        public Task<int?> StepCommitFileCountAsync(string commitId, CancellationToken ct) =>
            Task.FromResult(FileCounts.TryGetValue(commitId, out var count) ? count : (int?)null);

        public void ClosePlan()
        {
        }
    }

    private sealed class FixedVerdicts(params StepReviewEntry[] entries) : IStepReviewStore
    {
        public Task<IReadOnlyList<StepReviewEntry>> LoadAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StepReviewEntry>>(entries);

        public Task SaveAsync(string sessionId, StepReviewEntry entry, CancellationToken ct) => Task.CompletedTask;

        public Task DeleteAsync(string sessionId, string stepId, CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<(SqliteTodoStore Store, TodoItem Step)> PlanAsync()
    {
        var store = TempDirectories.Todos(dir);
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", CancellationToken.None);
        var step = await store.AddAsync(new TodoAddRequest(SessionId, "first", GroupId: group.Id), CancellationToken.None);
        await store.SetPlanSummaryAsync(SessionId, "## Summary\nDo it", CancellationToken.None);
        return (store, step);
    }

    [Fact]
    public Task Approving_writes_the_record_even_when_the_agent_cannot_be_told_and_says_so() => SharedUi.RunAsync(async () =>
    {
        var (store, _) = await PlanAsync();
        var host = new FakeHost(AgentHandoff.BlockedByDraft);
        using var panel = new PlanPanelViewModel(store, host);
        await panel.RefreshAsync(CancellationToken.None);

        await panel.ApproveAsync(CancellationToken.None);

        var summary = (await store.GetPlanSummaryAsync(SessionId, CancellationToken.None))!;
        Assert.Equal(PlanApprovalState.Approved, PlanApproval.Evaluate(summary, await store.ListAsync(SessionId, CancellationToken.None)));
        Assert.Equal([PlanStrings.ApprovedPrompt], host.Prompts);
        Assert.True(panel.StatusIsFailure);
    });

    [Fact]
    public Task An_approval_of_a_plan_the_agent_rewrote_after_the_panel_read_it_is_refused_and_nobody_is_told() => SharedUi.RunAsync(async () =>
    {
        var (store, _) = await PlanAsync();
        var host = new FakeHost(AgentHandoff.Sent);
        using var panel = new PlanPanelViewModel(store, host);
        await panel.RefreshAsync(CancellationToken.None);

        await store.SetPlanSummaryAsync(SessionId, "## Summary\nSomething else", CancellationToken.None);
        await panel.ApproveAsync(CancellationToken.None);

        Assert.Null((await store.GetPlanSummaryAsync(SessionId, CancellationToken.None))!.ApprovedAt);
        Assert.Empty(host.Prompts);
        Assert.True(panel.StatusIsFailure);
        Assert.Equal(PlanStrings.PlanApprovalStale, panel.StatusText);
    });

    [Fact]
    public Task Sending_the_plan_back_clears_the_approval_and_keeps_the_reason_only_while_the_agent_was_not_told() => SharedUi.RunAsync(async () =>
    {
        var (store, _) = await PlanAsync();
        var blocked = new FakeHost(AgentHandoff.BlockedByDraft);
        using (var panel = new PlanPanelViewModel(store, blocked))
        {
            await panel.RefreshAsync(CancellationToken.None);
            await panel.ApproveAsync(CancellationToken.None);
            panel.RejectReason = "split step one";

            await panel.RejectAsync(CancellationToken.None);

            var summary = (await store.GetPlanSummaryAsync(SessionId, CancellationToken.None))!;
            Assert.Null(summary.ApprovedAt);
            Assert.Equal("split step one", panel.RejectReason);
            Assert.Equal(PlanStrings.RejectedPrompt("split step one"), blocked.Prompts[^1]);
        }

        var delivered = new FakeHost(AgentHandoff.Queued);
        using var second = new PlanPanelViewModel(store, delivered);
        await second.RefreshAsync(CancellationToken.None);
        second.RejectReason = "split step one";

        await second.RejectAsync(CancellationToken.None);

        Assert.Equal(string.Empty, second.RejectReason);
        Assert.Equal([PlanStrings.RejectedPrompt("split step one")], delivered.Prompts);
    });

    [Fact]
    public Task A_step_row_shows_its_last_review_verdict_and_an_unreviewed_step_shows_none() => SharedUi.RunAsync(async () =>
    {
        var (store, reviewed) = await PlanAsync();
        var group = (await store.ListGroupsAsync(SessionId, CancellationToken.None)).Single();
        var unreviewed = await store.AddAsync(new TodoAddRequest(SessionId, "second", GroupId: group.Id), CancellationToken.None);
        var verdicts = new FixedVerdicts(
            new StepReviewEntry(reviewed.Id, new StepReviewRecord(ReviewVerdict.RequestChanges, null, DateTimeOffset.UtcNow), Rounds: 2));
        using var panel = new PlanPanelViewModel(store, new FakeHost(AgentHandoff.Sent), verdicts);

        await panel.RefreshAsync(CancellationToken.None);

        var rows = panel.Rows.Where(static row => row.IsStepRow).ToDictionary(static row => row.Id!);
        Assert.Equal(PlanStrings.ReviewLine(ReviewVerdict.RequestChanges, 2), rows[reviewed.Id].ReviewText);
        Assert.False(rows[unreviewed.Id].HasReview);
    });

    [Fact]
    public Task Without_the_requirement_the_panel_offers_no_approval() => SharedUi.RunAsync(async () =>
    {
        var (store, _) = await PlanAsync();
        using var panel = new PlanPanelViewModel(store, new FakeHost(AgentHandoff.Sent, required: false));

        await panel.RefreshAsync(CancellationToken.None);

        Assert.False(panel.ShowApproval);
        Assert.False(panel.ApproveCommand.CanExecute(null));
    });

    /// <summary>
    /// The step row's receipt: closed it is a title and one line of the change, opened it carries the change, each verification
    /// check and the commit, and the changed-file count comes from git rather than the store. The step the plan says is next
    /// opens itself; every other row stays closed until the user opens it, and a row keeps that choice across a refresh.
    /// </summary>
    [Fact]
    public Task A_step_shows_a_one_line_preview_and_opens_into_its_recorded_result() => SharedUi.RunAsync(async () =>
    {
        var (store, first) = await PlanAsync();
        var group = (await store.ListGroupsAsync(SessionId, CancellationToken.None)).Single();
        var second = await store.AddAsync(new TodoAddRequest(SessionId, "second", GroupId: group.Id), CancellationToken.None);
        await store.UpdateAsync(
            first.Id,
            title: null,
            status: TodoStatus.Done,
            note: null,
            new TodoStepFields(
                CommitSubject: "cap the bubble",
                Summary: "The bubble scrolls inside a 240 DIP box.\nWhy: the transcript must not grow with the message.",
                Verification: "- dotnet build src/Forge.App → 0 errors\n- dotnet test --filter-class \"*TurnTests*\" → 2 passed"),
            CancellationToken.None);
        await store.SetCommitResultAsync(first.Id, "3f2a1c9d4e5f", null, CancellationToken.None);
        var host = new FakeHost(AgentHandoff.Sent);
        host.FileCounts["3f2a1c9d4e5f"] = 3;
        using var panel = new PlanPanelViewModel(store, host);

        await panel.RefreshAsync(CancellationToken.None);

        var rows = panel.Rows.Where(static row => row.IsStepRow).ToDictionary(static row => row.Id!);
        var done = rows[first.Id];
        Assert.Equal("The bubble scrolls inside a 240 DIP box.", done.SummaryPreview);
        Assert.Equal(["dotnet build src/Forge.App → 0 errors", "dotnet test --filter-class \"*TurnTests*\" → 2 passed"], done.VerificationLines);
        Assert.Equal("3f2a1c9 · cap the bubble", done.CommitLine);
        Assert.Equal(PlanStrings.PlanFiles(3), done.FilesText);
        Assert.True(done.HasResults);

        // The pending step is the plan's next step, so it opens itself; the done one stays closed until it is opened.
        Assert.False(done.IsExpanded);
        Assert.True(rows[second.Id].IsExpanded);
        done.ToggleCommand!.Execute(null);
        Assert.True(done.IsExpanded);
        Assert.False(done.ShowPreview);

        await panel.RefreshAsync(CancellationToken.None);

        // The refresh patched the same rows: the row the user opened is still open.
        Assert.Same(done, panel.Rows.Single(row => row.Id == first.Id));
        Assert.True(panel.Rows.Single(row => row.Id == first.Id).IsExpanded);
    });

    /// <summary>
    /// A step that recorded anything at all - a refused commit here, a note there - has an outcome to show, so the receipt must
    /// not also read "nothing recorded yet": that line is for a step the agent has not finished, and beside a red failure or a
    /// note it says the opposite of what the same block shows.
    /// </summary>
    [Fact]
    public Task A_recorded_outcome_never_sits_beside_the_empty_hint() => SharedUi.RunAsync(async () =>
    {
        var (store, failed) = await PlanAsync();
        await store.UpdateAsync(failed.Id, null, TodoStatus.Done, null, new TodoStepFields(Summary: "did it"), CancellationToken.None);
        await store.SetCommitResultAsync(failed.Id, null, "pre-commit hook refused", CancellationToken.None);
        var group = (await store.ListGroupsAsync(SessionId, CancellationToken.None)).Single();
        var noted = await store.AddAsync(new TodoAddRequest(SessionId, "waiting on the answer", GroupId: group.Id), CancellationToken.None);
        await store.UpdateAsync(noted.Id, null, null, "blocked until the user answers", CancellationToken.None);
        using var panel = new PlanPanelViewModel(store, new FakeHost(AgentHandoff.Sent));

        await panel.RefreshAsync(CancellationToken.None);

        var refused = panel.Rows.Single(candidate => candidate.Id == failed.Id);
        Assert.Equal("pre-commit hook refused", refused.CommitError);
        Assert.True(refused.HasCommitError);
        Assert.True(refused.HasResults);

        var withNote = panel.Rows.Single(candidate => candidate.Id == noted.Id);
        Assert.True(withNote.HasNote);
        Assert.True(withNote.HasResults);
    });
}