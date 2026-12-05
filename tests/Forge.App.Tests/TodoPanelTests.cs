using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The TODO panel over a real <c>forge.db</c>: a status the agent writes lands on the row already on screen (the panel patches
/// rows instead of rebuilding them), only an item the user added can be deleted, adding one while the agent is idle hands it
/// over, and deleting the item the agent is working on stops the turn.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TodoPanelTests : IDisposable
{
    private const string SessionId = "s1";
    private readonly string dir = TempDirectories.Create("forge-todo-panel-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(dir);
    }

    /// <summary>The shell seam as a test double: the flags the panel reads and the two commands it runs.</summary>
    private sealed class FakeHost : ITodoPanelHost
    {
        public bool IsRunning { get; set; }

        public bool HasQueuedWork { get; set; }

        public AgentHandoff Outcome { get; set; } = AgentHandoff.Sent;

        public bool PlanAwaitsApproval { get; set; }

        public List<string> Prompts { get; } = [];

        public int PlansOpened { get; private set; }

        public int Stops { get; private set; }

        public void OpenPlan() => PlansOpened++;

        public AgentHandoff HandoffToAgent(string prompt)
        {
            Prompts.Add(prompt);
            return Outcome;
        }

        public void StopTurn() => Stops++;
    }

    /// <summary>A panel attached to the session, with the first read already applied.</summary>
    private static async Task<TodoListViewModel> AttachAsync(SqliteTodoStore store, ITodoPanelHost? host = null)
    {
        var panel = new TodoListViewModel(store, committer: null, host);
        panel.Attach(SessionId);
        await panel.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
        return panel;
    }

    /// <summary>
    /// The status the agent writes reaches the row that is already on screen: the same object changes state, then moves into the
    /// done section when the step finishes - no rebuild, so nothing the user is pointing at is replaced.
    /// </summary>
    [Fact]
    public Task A_status_written_by_the_agent_updates_the_row_on_screen() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        var panel = await AttachAsync(store);
        panel.NewTitle = "把控件形态补上";
        await panel.AddAsync(CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);

        var row = Assert.Single(panel.Loose);
        Assert.True(row.IsUserAdded);
        Assert.True(row.IsPending);

        await store.UpdateAsync(row.Id, null, TodoStatus.InProgress, null, CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);

        Assert.Same(row, Assert.Single(panel.Loose));
        Assert.True(row.IsInProgress);

        await store.UpdateAsync(row.Id, null, TodoStatus.Done, null, CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);

        Assert.Empty(panel.Loose);
        Assert.Same(row, Assert.Single(panel.DoneLoose));
        Assert.True(row.IsDone);
        Assert.False(row.CanRemove);
    });

    /// <summary>
    /// Only an item the user added carries the delete button; a step of the plan and a loose item the agent queued are the
    /// agent's to finish or correct.
    /// </summary>
    // forge-app-editor/R5
    [Fact]
    public Task Only_an_item_the_user_added_can_be_deleted() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        var group = await store.FindOrCreateGroupAsync(SessionId, "Plan", CancellationToken.None);
        await store.AddAsync(new TodoAddRequest(SessionId, "计划里的步骤", GroupId: group.Id), CancellationToken.None);
        await store.AddAsync(new TodoAddRequest(SessionId, "agent 自己加的散项"), CancellationToken.None);
        var panel = await AttachAsync(store);
        panel.NewTitle = "我自己加的";
        await panel.AddAsync(CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);

        var step = Assert.Single(panel.Groups.SelectMany(static model => model.Entries));
        Assert.False(step.CanRemove);
        Assert.False(step.RemoveCommand.CanExecute(null));

        var loose = panel.Loose.ToDictionary(static row => row.Title);
        Assert.False(loose["agent 自己加的散项"].CanRemove);
        var mine = loose["我自己加的"];
        Assert.True(mine.CanRemove);
        Assert.True(mine.RemoveCommand.CanExecute(null));

        await panel.RemoveAsync(mine, CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);

        Assert.Equal(["agent 自己加的散项"], panel.Loose.Select(static row => row.Title));
    });

    /// <summary>
    /// Adding an item while the agent sits idle and its queue is empty hands the item over, so the work starts without a second
    /// action from the user; a running turn or a waiting message means the agent already has something to do.
    /// </summary>
    [Fact]
    public Task Adding_an_item_hands_it_to_an_idle_agent_only() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        var idle = new FakeHost();
        var panel = await AttachAsync(store, idle);
        panel.NewTitle = "把控件形态补上";

        await panel.AddAsync(CancellationToken.None);

        var added = Assert.Single(await store.ListAsync(SessionId, CancellationToken.None));
        var prompt = Assert.Single(idle.Prompts);
        Assert.Contains(added.Id, prompt, StringComparison.Ordinal);
        Assert.Contains(added.Title, prompt, StringComparison.Ordinal);
        Assert.Equal(InspectorStrings.TodoHandoffSent(added.Title), panel.StatusText);

        // A turn is already running: the item waits in the checklist and nothing is said to the agent.
        var busy = new FakeHost { IsRunning = true };
        var second = await AttachAsync(store, busy);
        second.NewTitle = "第二轮再加一条";
        await second.AddAsync(CancellationToken.None);

        Assert.Empty(busy.Prompts);
        Assert.Equal(2, (await store.ListAsync(SessionId, CancellationToken.None)).Count);

        // The composer holds unsent text: the panel must not overwrite it, and it says so.
        var blocked = new FakeHost { Outcome = AgentHandoff.BlockedByDraft };
        var third = await AttachAsync(store, blocked);
        third.NewTitle = "第三条";
        await third.AddAsync(CancellationToken.None);

        Assert.Equal(InspectorStrings.TodoHandoffBlocked, third.StatusText);
        Assert.True(third.StatusIsFailure);
    });

    /// <summary>
    /// Deleting the item whose hand-off started the running turn stops that turn; deleting any other item leaves it alone.
    /// </summary>
    [Fact]
    public Task Deleting_the_item_the_agent_is_working_on_stops_the_turn() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        var host = new FakeHost();
        var panel = await AttachAsync(store, host);
        panel.NewTitle = "把它停掉";
        await panel.AddAsync(CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);
        var handed = Assert.Single(panel.Loose);

        // A second item the panel did not hand over, so deleting it must not touch the turn.
        panel.NewTitle = "这条不该停";
        host.IsRunning = true;
        await panel.AddAsync(CancellationToken.None);
        await panel.RefreshAsync(CancellationToken.None);
        var other = panel.Loose.Single(static row => !string.Equals(row.Title, "把它停掉", StringComparison.Ordinal));

        await panel.RemoveAsync(other, CancellationToken.None);

        Assert.Equal(0, host.Stops);
        Assert.Equal(["把它停掉"], (await store.ListAsync(SessionId, CancellationToken.None)).Select(static item => item.Title));

        await panel.RemoveAsync(handed, CancellationToken.None);

        Assert.Equal(1, host.Stops);
        Assert.Equal(InspectorStrings.TodoStopped("把它停掉"), panel.StatusText);
        Assert.Empty(await store.ListAsync(SessionId, CancellationToken.None));
    });

    /// <summary>The plan overlay's entry lives in the panel now: it opens the plan and needs a session to do it.</summary>
    [Fact]
    public Task The_input_row_opens_the_plan_of_its_session() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Todos(dir);
        var host = new FakeHost();
        var panel = new TodoListViewModel(store, committer: null, host);
        Assert.False(panel.OpenPlanCommand.CanExecute(null));

        panel.Attach(SessionId);
        await panel.RefreshAsync(CancellationToken.None);

        Assert.True(panel.OpenPlanCommand.CanExecute(null));
        panel.OpenPlanCommand.Execute(null);
        Assert.Equal(1, host.PlansOpened);
        Assert.False(panel.PlanAwaitsApproval);

        host.PlanAwaitsApproval = true;
        panel.RefreshPlanBadge();
        Assert.True(panel.PlanAwaitsApproval);
    });
}
