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
/// The plan approval gate seen through the <c>todo</c> tool over a real <c>forge.db</c>: with approval required, a step starts
/// or finishes only while the user's approval matches the plan summary and the step set; everything else about the checklist
/// behaves as before.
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
    private async Task<string> AddStepAsync(TodoTool tool, string title)
    {
        var added = await CallAsync(tool, $$"""{"operation":"add","title":"{{title}}","group":"Plan"}""");
        Assert.False(added.IsError, added.Content);
        return added.Content.Split('#')[1].Split(' ')[0];
    }

    private const string NoSummaryLine =
        "plan approval is required and there is no summary yet: no step can start - write the summary with plan_summary_set, "
        + "then tell the user the plan waits for approval in the plan panel and end your turn (do not use ask_user for it).";

    private const string PendingLine =
        "plan approval is required and the plan is not approved: no step can start - tell the user the plan waits for "
        + "approval in the plan panel and end your turn (do not use ask_user for it).";

    private const string ApprovedLine = "plan approval is required and the plan is approved: steps may start.";

    [Fact]
    public async Task The_checklist_says_up_front_where_the_plan_stands_for_the_approval_gate()
    {
        var store = TempDirectories.Todos(dir);
        var tool = new TodoTool(store, planApprovalRequired: () => true);
        var step = await AddStepAsync(tool, "first");

        // Laid out with a group and no summary: the header answers before any step tries to start, which is the moment the
        // plan is chosen. Without it the agent learns the same fact only from a refused update.
        var listed = (await CallAsync(tool, """{"operation":"list"}""")).Content;
        Assert.StartsWith(NoSummaryLine + "\n1 group, 1 item:\nGroup ", listed, StringComparison.Ordinal);
        Assert.EndsWith("\"Plan\" 0/1\n  1. [pending] " + step + " first", listed, StringComparison.Ordinal);

        // The refusal states the same fact about the same plan, so a header and a refusal cannot describe two plans.
        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        Assert.True(refused.IsError);
        Assert.StartsWith("The plan has no summary yet, so there is nothing for the user to approve.", refused.Content, StringComparison.Ordinal);

        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v1"}""");
        Assert.StartsWith(PendingLine + "\n1 group, 1 item:\n", (await CallAsync(tool, """{"operation":"list"}""")).Content, StringComparison.Ordinal);

        await ApproveAsync(store);
        Assert.StartsWith(ApprovedLine + "\n1 group, 1 item:\n", (await CallAsync(tool, """{"operation":"list"}""")).Content, StringComparison.Ordinal);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""")).IsError);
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
        await AddStepAsync(required, "first");
        var off = new TodoTool(store, planApprovalRequired: () => false);
        var none = new TodoTool(store);

        Assert.StartsWith("1 group, 1 item:\n", (await CallAsync(off, """{"operation":"list"}""")).Content, StringComparison.Ordinal);
        Assert.StartsWith("1 group, 1 item:\n", (await CallAsync(none, """{"operation":"list"}""")).Content, StringComparison.Ordinal);
        Assert.StartsWith("1 group, 1 item:\n", (await CallAsync(required, """{"operation":"list"}""", depth: 1)).Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_without_a_summary_cannot_start_a_step_and_the_refusal_says_to_write_one()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first");

        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");

        Assert.True(refused.IsError);
        Assert.Contains("no summary", refused.Content, StringComparison.Ordinal);
        Assert.Contains("plan_summary_set", refused.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_summary_without_approval_refuses_and_says_to_wait_without_ask_user_then_the_approval_lets_it_start()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first");
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"## Summary\nDo it"}""");

        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        Assert.True(refused.IsError);
        Assert.Contains("waiting for the user's approval", refused.Content, StringComparison.Ordinal);
        Assert.Contains("Do not use ask_user", refused.Content, StringComparison.Ordinal);

        await ApproveAsync(store);
        var started = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        Assert.False(started.IsError, started.Content);
    }

    [Fact]
    public async Task Progress_updates_keep_the_approval_but_a_new_step_or_a_new_summary_withdraws_it()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var first = await AddStepAsync(tool, "first");
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v1"}""");
        await ApproveAsync(store);

        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{first}}","status":"in_progress","note":"working"}""")).IsError);

        // The agent adds a step: the step set is no longer the approved one, so the next step cannot start.
        var second = await AddStepAsync(tool, "second");
        var refusedAfterAdd = await CallAsync(tool, $$"""{"operation":"update","id":"{{second}}","status":"in_progress"}""");
        Assert.True(refusedAfterAdd.IsError);
        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), refusedAfterAdd.Content);

        // The step already in progress may still be finished: it started under an approval.
        var finished = await CallAsync(tool, $$"""{"operation":"update","id":"{{first}}","status":"done","summary":"s","verification":"v"}""");
        Assert.False(finished.IsError, finished.Content);

        await ApproveAsync(store);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{second}}","status":"in_progress"}""")).IsError);
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v2"}""");
        var third = await AddStepAsync(tool, "third");
        await ApproveAsync(store);
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v3"}""");
        var refusedAfterRewrite = await CallAsync(tool, $$"""{"operation":"update","id":"{{third}}","status":"in_progress"}""");
        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), refusedAfterRewrite.Content);
    }

    [Fact]
    public async Task Reopening_a_done_step_needs_the_approval_too()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first");
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v1"}""");
        await ApproveAsync(store);
        await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"done","summary":"s","verification":"v"}""");

        await store.ClearPlanApprovalAsync(Session, CancellationToken.None);

        var reopened = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""");
        Assert.True(reopened.IsError);
        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), reopened.Content);
    }

    [Fact]
    public async Task A_step_cannot_start_under_the_approval_of_its_old_title_by_renaming_it_in_the_same_call()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first");
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v1"}""");
        await ApproveAsync(store);

        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress","title":"something else entirely"}""");

        Assert.Equal(PlanApproval.Refusal(PlanApprovalState.Pending), refused.Content);
        Assert.Equal(TodoStatus.Pending, (await store.ListAsync(Session, CancellationToken.None)).Single(item => item.Id == step).Status);
    }

    [Fact]
    public async Task A_loose_item_already_in_progress_cannot_be_finished_by_the_agent_while_approval_is_required()
    {
        var store = TempDirectories.Todos(dir);
        var queued = await store.AddAsync(Session, "queued before the requirement", null, null, CancellationToken.None);
        await store.UpdateAsync(queued.Id, null, TodoStatus.InProgress, null, CancellationToken.None);
        var tool = ToolFor(store, required: true);

        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{queued.Id}}","status":"done"}""");

        Assert.True(refused.IsError);
        Assert.Contains("Promote it", refused.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_loose_item_cannot_be_started_until_it_is_promoted_into_the_plan()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"v1"}""");
        await ApproveAsync(store);
        var queued = await store.AddAsync(new TodoAddRequest(Session, "user queued", Origin: TodoOrigin.User), CancellationToken.None);

        var refused = await CallAsync(tool, $$"""{"operation":"update","id":"{{queued.Id}}","status":"in_progress"}""");

        Assert.True(refused.IsError);
        Assert.Contains("Promote it", refused.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_user_driven_child_session_is_not_gated()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        var step = await AddStepAsync(tool, "first");

        var started = await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""", depth: 1);

        Assert.False(started.IsError, started.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_the_requirement_neither_a_group_step_nor_a_loose_item_waits_for_anything(bool nullSwitch)
    {
        var store = TempDirectories.Todos(dir);
        var tool = nullSwitch ? new TodoTool(store) : ToolFor(store, required: false);
        var step = await AddStepAsync(tool, "first");
        var loose = await store.AddAsync(Session, "queued", null, null, CancellationToken.None);

        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{step}}","status":"in_progress"}""")).IsError);
        Assert.False((await CallAsync(tool, $$"""{"operation":"update","id":"{{loose.Id}}","status":"in_progress"}""")).IsError);
    }

    [Fact]
    public async Task The_store_approves_only_what_the_user_saw_and_an_approval_is_not_an_edit_of_the_summary()
    {
        var store = TempDirectories.Todos(dir);
        var tool = ToolFor(store, required: true);
        await AddStepAsync(tool, "first");
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"what the user read"}""");
        var written = (await store.GetPlanSummaryAsync(Session, CancellationToken.None))!;
        var items = await store.ListAsync(Session, CancellationToken.None);
        var seenText = PlanApproval.TextHash(written.Text);
        var seenSteps = PlanApproval.StepsFingerprint(items);

        // The agent rewrites the summary after the user read it and before the click lands.
        await CallAsync(tool, """{"operation":"plan_summary_set","text":"what the agent wrote since"}""");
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

    private sealed class FakeHost(PlanHandoff outcome, bool required = true) : IPlanPanelHost
    {
        public List<string> Prompts { get; } = [];

        public PlanPanelSession? PlanSession => new(SessionId, "session", IsReadOnly: false);

        public bool PlanApprovalRequired => required;

        public bool CanOpenPlanPullRequest => false;

        public void OpenPlanPullRequest()
        {
        }

        public PlanHandoff HandoffToAgent(string prompt)
        {
            Prompts.Add(prompt);
            return outcome;
        }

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
        var host = new FakeHost(PlanHandoff.BlockedByDraft);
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
        var host = new FakeHost(PlanHandoff.Sent);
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
        var blocked = new FakeHost(PlanHandoff.BlockedByDraft);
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

        var delivered = new FakeHost(PlanHandoff.Queued);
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
        using var panel = new PlanPanelViewModel(store, new FakeHost(PlanHandoff.Sent), verdicts);

        await panel.RefreshAsync(CancellationToken.None);

        var rows = panel.Rows.Where(static row => row.IsStepRow).ToDictionary(static row => row.Id!);
        Assert.Equal(PlanStrings.ReviewLine(ReviewVerdict.RequestChanges, 2), rows[reviewed.Id].ReviewText);
        Assert.False(rows[unreviewed.Id].HasReview);
    });

    [Fact]
    public Task Without_the_requirement_the_panel_offers_no_approval() => SharedUi.RunAsync(async () =>
    {
        var (store, _) = await PlanAsync();
        using var panel = new PlanPanelViewModel(store, new FakeHost(PlanHandoff.Sent, required: false));

        await panel.RefreshAsync(CancellationToken.None);

        Assert.False(panel.ShowApproval);
        Assert.False(panel.ApproveCommand.CanExecute(null));
    });
}
