using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Forge.App.Views;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The live roster a session keeps: a child that finishes stays on it - tab docked, tree row intact, still the next task's
/// best context - until its reuse window (one hour, counted from the end of its last run) closes. Only a finished child can
/// be retired; closing the tab of a running one must change nothing, because the run still reports to that tab. The clock
/// is driven here so the window is a test fact rather than wall time.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentRosterTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-subagent-roster-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_finished_child_stays_on_the_roster_for_one_hour() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        var startedAt = clock.GetUtcNow();

        Start(session, startedAt);
        var agent = Assert.Single(session.SubAgents);

        Finish(session, SubAgentStatus.Completed, startedAt.AddMinutes(1));
        Assert.Same(agent, Assert.Single(session.SubAgents));
        Assert.Empty(session.Finished);
        Assert.Equal(startedAt.AddMinutes(1), agent.FinishedAt);
        Assert.False(agent.IsLive);

        // Half a minute short of the hour: still docked, still reusable.
        clock.Now = startedAt.AddMinutes(59);
        session.Tick();
        Assert.Single(session.SubAgents);

        // Past it: the tab and the row give way to the history menu.
        clock.Now = startedAt.AddMinutes(61);
        session.Tick();
        Assert.Empty(session.SubAgents);
        Assert.Same(agent, Assert.Single(session.Finished));

        session.Dispose();
    });

    [Fact]
    public Task A_running_child_is_never_retired() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        var startedAt = clock.GetUtcNow();

        Start(session, startedAt);
        session.OnAgentEvent(new AgentSubAgentRunning("Worker-1", startedAt));
        Pump();
        var agent = Assert.Single(session.SubAgents);

        // This is what closing a running child's tab asks for; it must be refused - the run keeps reporting to the tab, and
        // a child torn out of the roster would stream into nothing and never finish.
        session.RetireSubAgent(agent);
        Assert.Same(agent, Assert.Single(session.SubAgents));
        Assert.Empty(session.Finished);

        // Its window is meaningless while it runs: a finished stamp only ever comes from a run that ended.
        clock.Now = startedAt.AddHours(5);
        session.Tick();
        Assert.Single(session.SubAgents);

        session.Dispose();
    });

    [Fact]
    public Task A_resumed_child_comes_back_to_the_roster_after_being_retired() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        var startedAt = clock.GetUtcNow();

        Start(session, startedAt);
        Finish(session, SubAgentStatus.Completed, startedAt.AddMinutes(1));
        clock.Now = startedAt.AddHours(2);
        session.Tick();
        var retired = Assert.Single(session.Finished);
        Assert.Empty(session.SubAgents);

        // The parent hand the same child its next task: the tab is pulled back out of the history and continues.
        Start(session, clock.GetUtcNow(), "Worker-1");
        Assert.Same(retired, Assert.Single(session.SubAgents));
        Assert.Empty(session.Finished);
        Assert.Null(retired.FinishedAt);

        session.Dispose();
    });

    [Fact]
    public Task A_child_still_inside_its_window_comes_back_on_the_roster_after_a_restart() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var startedAt = clock.GetUtcNow();
        Directory.CreateDirectory(directory);
        SessionInfo root;
        SessionInfo child;
        await using (var seeding = new SqliteSessionStore(directory))
        {
            root = await seeding.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
            // The child as the store holds it after a restart: its own session row plus the state row the scheduler wrote
            // when its run ended. The state row is what says the child is still continuable and what it is called.
            child = await seeding.CreateAsync(
                new SessionCreate(directory, "Fix the badge.")
                {
                    ParentSessionId = root.Id,
                    AgentKind = "Worker",
                    Task = "Fix the badge.",
                },
                CancellationToken.None);
            await ((ISubAgentStateStore)seeding).SaveSubAgentStateAsync(
                new SubAgentState(child.Id, "Worker-1", "Worker", new ModelSettings("test-model"), startedAt.AddMinutes(1)),
                CancellationToken.None);
        }

        var reopened = new SessionWorkspaceViewModel(
            root,
            runtime: null,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
        {
            Clock = clock,
            ChildQuery = (parent, _) => Task.FromResult<IReadOnlyList<SessionInfo>>(
                string.Equals(parent, root.Id, StringComparison.Ordinal) ? [child] : []),
        };

        clock.Now = startedAt.AddMinutes(20);
        await reopened.LoadHistoryAsync(CancellationToken.None);
        Pump();

        // Inside the window the row is a live tab again, not a line in the history menu: named from its task and kind, and
        // still reusable.
        var docked = Assert.Single(reopened.SubAgents);
        Assert.Empty(reopened.Finished);
        Assert.Equal("Fix the badge · Worker", docked.DisplayName);
        Assert.Equal("test-model", docked.Model);
        Assert.Equal(startedAt.AddMinutes(1), docked.FinishedAt);
        Assert.False(docked.IsReadOnly);

        // The parent hands it the next task: the start event names the agent id, which must find this very row - keyed by
        // anything else, the same child session would get a second tab and the run would stream into neither.
        reopened.OnAgentEvent(new AgentSubAgentStarted(
            "root", "Worker-1", "Worker", "Next task.", "test-model", child.Id, clock.GetUtcNow()));
        Pump();
        Assert.Same(docked, Assert.Single(reopened.SubAgents));
        Assert.Empty(reopened.Finished);

        // It runs (its old end stamp cleared), ends, and then ages on the store's stamp rather than on the reload: past the
        // hour it drops into history like one that just ended.
        reopened.OnAgentEvent(new AgentSubAgentFinished(
            "Worker-1", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, clock.GetUtcNow()));
        Pump();
        clock.Now = startedAt.AddMinutes(100);
        reopened.Tick();
        Assert.Empty(reopened.SubAgents);
        Assert.Same(docked, Assert.Single(reopened.Finished));

        reopened.Dispose();
    });

    [Fact]
    public Task A_child_starting_keeps_a_new_sessions_minimized_bottom_group() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var opened = 0;
        var session = await SessionAsync(clock, subAgentOpened: _ => opened++);

        // New sessions start minimized: the agent spawning a child docks its tab silently instead of asking the shell
        // to open the bottom group.
        Assert.True(session.SubAgentsCollapsed);
        Start(session, clock.GetUtcNow());
        Assert.Equal(0, opened);

        // Once the user expands the group, the next child announces itself again so its tab is selected.
        session.SubAgentsCollapsed = false;
        Start(session, clock.GetUtcNow(), "Worker-2");
        Assert.Equal(1, opened);

        session.Dispose();
    });

    [Fact]
    public Task A_second_session_adopts_the_restored_layout_state_instead_of_overwriting_it() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var first = await SessionAsync(clock);
        var second = await SessionAsync(clock);
        try
        {
            // A restored v6 layout is expanded: each session adopts it once, so visiting a new session does not push its
            // minimized default over the saved manual expansion.
            MainWindowViewModel.AdoptBottomGroupState(first, layoutMinimized: false);
            MainWindowViewModel.AdoptBottomGroupState(second, layoutMinimized: false);
            Assert.False(first.SubAgentsCollapsed);
            Assert.False(second.SubAgentsCollapsed);
            Assert.True(first.BottomMinimizeAdopted);
            Assert.True(second.BottomMinimizeAdopted);

            // After adoption the session's own manual choice wins on every later sync.
            first.SubAgentsCollapsed = true;
            MainWindowViewModel.AdoptBottomGroupState(first, layoutMinimized: false);
            Assert.True(first.SubAgentsCollapsed);
        }
        finally
        {
            second.Dispose();
            first.Dispose();
        }
    });

    private async Task<SessionWorkspaceViewModel> SessionAsync(
        TimeProvider clock,
        Func<string, IReadOnlyList<SessionInfo>>? childRows = null,
        INotifications? notifications = null,
        Action<SubAgentViewModel>? subAgentOpened = null)
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
        // The stored children a reopened session reads back: keyed by the parent so the recursive descent the restore
        // walks does not find the same child under itself.
        Func<string, CancellationToken, Task<IReadOnlyList<SessionInfo>>>? query = null;
        if (childRows is not null)
        {
            var rows = childRows(root.Id);
            query = (parent, _) => Task.FromResult<IReadOnlyList<SessionInfo>>(
                rows.Where(row => string.Equals(row.ParentSessionId, parent, StringComparison.Ordinal)).ToArray());
        }

        return new SessionWorkspaceViewModel(
            root,
            runtime: null,
            checkpoints: null,
            store: TempDirectories.Sessions(directory),
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
            subAgentOpened,
            notifications: notifications)
        {
            Clock = clock,
            ChildQuery = query,
        };
    }

    [Fact]
    public Task A_stored_row_the_run_resumes_is_a_lived_tab_of_this_run() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var startedAt = clock.GetUtcNow();
        var session = await SessionAsync(
            clock,
            rootId => new[]
            {
                new SessionInfo("child-1", directory, "First task.", startedAt)
                {
                    ParentSessionId = rootId,
                    AgentKind = "Worker",
                    Task = "First task.",
                },
            });

        // The reopened tab replays the stored child into the history menu: a row of a run before this process, whose
        // dot in the menu must read as replayed history, not as a live tab of this run.
        await session.LoadHistoryAsync(CancellationToken.None);
        Pump();
        var stored = Assert.Single(session.Finished);
        Assert.True(stored.IsReadOnly);
        Assert.False(stored.WasLiveTab);

        // The scheduler hands that stored child its next task: the start event names the run id and, in its child
        // session, the id the menu's row is keyed by - the resume pulls the row back out of history onto the roster.
        session.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-9", "Worker", "Next task.", "test-model", "child-1", startedAt.AddMinutes(1)));
        Pump();
        Assert.Same(stored, Assert.Single(session.SubAgents));
        Assert.True(stored.WasLiveTab);
        Assert.Empty(session.Finished);

        // And back into the menu: the row's dot now says the tab was live in this run, whatever it was before.
        session.OnAgentEvent(new AgentSubAgentFinished("Worker-9", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, startedAt.AddMinutes(2)));
        Pump();
        clock.Now = startedAt.AddHours(2);
        session.Tick();
        Assert.Same(stored, Assert.Single(session.Finished));
        Assert.True(stored.WasLiveTab);

        session.Dispose();
    });

    [Fact]
    public Task The_bottom_group_stays_in_the_layout_while_a_child_runs_with_no_history() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        // No sub-agent activity at all: the group leaves the layout, as it always has.
        Assert.False(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));

        // A child runs; its tab is the group's only content, and the user can close or float it while it works.
        // The group must stay in the layout - folded to its title bar, with the restore button that opens even an
        // empty body - or the run's report has nowhere to land when the end event re-docks the tab.
        Start(session, clock.GetUtcNow());
        Pump();
        Assert.Empty(session.Finished);
        Assert.True(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));

        // The run ended and the window closed it into history: the finished menu alone carries the group, same verdict.
        Finish(session, SubAgentStatus.Completed, clock.GetUtcNow());
        clock.Now = clock.GetUtcNow().AddHours(2);
        session.Tick();
        Assert.Single(session.Finished);
        Assert.True(MainWindowViewModel.KeepsBottomGroupVisible(session.FinishedMenu, session));

        session.Dispose();
    });

    [Fact]
    public Task The_composer_chip_expand_asks_the_shell_to_open_the_region() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        session.SubAgentsCollapsed = true;

        // Without a shell attached (a standalone view, a test) the flag is all the expand can write.
        session.ToggleSubAgentsCommand.Execute(null);
        Assert.False(session.SubAgentsCollapsed);

        // With one, the expand half is an ask, not a flag write: the shell records the wish itself and then opens the
        // group's body - the empty state included - the way the title bar's restore button does.
        session.SubAgentsCollapsed = true;
        var asked = 0;
        session.SubAgentRegionRevealRequested += _ => asked++;
        session.ToggleSubAgentsCommand.Execute(null);
        Assert.Equal(1, asked);
        Assert.True(session.SubAgentsCollapsed);

        // The collapse half stays the plain flag write it always was, decided by the region the shell mirrors as open.
        session.SubAgentsCollapsed = false;
        session.SubAgentRegionOpen = true;
        session.ToggleSubAgentsCommand.Execute(null);
        Assert.Equal(1, asked);
        Assert.True(session.SubAgentsCollapsed);

        session.Dispose();
    });

    [Fact]
    public Task The_composer_chip_opens_a_folded_region_on_the_first_click() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        var asked = 0;
        session.SubAgentRegionRevealRequested += _ => asked++;

        // The bottom group folded itself when its last tab left (a child retired) while this session's wish stayed
        // expanded: the chip is drawn resting and the first click has to ask the shell to open the area, not write the
        // wish it already holds - that dead click was the bug.
        session.SubAgentsCollapsed = false;
        session.SubAgentRegionOpen = false;
        session.ToggleSubAgentsCommand.Execute(null);
        Assert.Equal(1, asked);
        Assert.False(session.SubAgentsCollapsed);

        session.Dispose();
    });

    [Fact]
    public Task The_composer_chip_appears_when_a_child_starts() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        var view = new SessionView { DataContext = session };
        var window = new Window { Width = 900, Height = 640, Content = view };
        window.Show();
        SharedUi.Settle(window);
        var chip = view.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.GetValue(AutomationProperties.AutomationIdProperty) as string == "strip-subagents");

        // Nothing yet: the chip is not drawn for a session without sub-agent activity.
        Assert.False(chip.IsVisible);

        Start(session, clock.GetUtcNow());
        Pump();
        SharedUi.Settle(window);
        Assert.True(session.ShowsSubAgentToggle);
        Assert.True(chip.IsVisible);

        session.Dispose();
        window.Close();
    });

    [Fact]
    public Task Only_the_session_on_screen_owns_a_child_s_tab() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        Start(session, clock.GetUtcNow());
        var child = Assert.Single(session.SubAgents);

        // The session on screen docks the tab of its own child.
        Assert.True(MainWindowViewModel.OwnsSubAgentTab(session, child));

        // Any other session - a background tab whose agent spawned this child - may not: the group shows what the main
        // area shows, so the tab would surface under a session the child has nothing to do with.
        Assert.False(MainWindowViewModel.OwnsSubAgentTab(session, Foreign(session.SessionId)));

        // With nothing on screen there is no group to belong to.
        Assert.False(MainWindowViewModel.OwnsSubAgentTab(null, child));

        session.Dispose();
    });

    /// <summary>A child that belongs to some other session than <paramref name="sessionId"/>.</summary>
    private static SubAgentViewModel Foreign(string sessionId) => new(
        sessionId + "-elsewhere", "Worker-1", "child-elsewhere", "Worker", "Do the thing.", "test-model", stopRequested: null);

    /// <summary>
    /// No ending of a child run announces itself: a clean finish, a stop and a failure all read as the tab's state word and
    /// the tree's status dot, and a failure keeps its reason on the row for the turn card's footnote. A toast for each of
    /// them sat on top of a report that already lands in the parent's transcript.
    /// </summary>
    [Fact]
    public Task No_ending_of_a_child_run_raises_a_notification() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var notifications = new RecordingNotifications();
        var session = await SessionAsync(clock, notifications: notifications);
        var startedAt = clock.GetUtcNow();
        Start(session, startedAt);

        // Counted as a delta: the session raises notifications of its own that this test is not about.
        var before = notifications.Shown.Count;

        var reason = "boom " + new string('x', 300);
        session.OnAgentEvent(new AgentSubAgentFinished(
            "Worker-1", SubAgentStatus.Failed, TokenUsage.Empty, TimeSpan.FromMinutes(1), reason, startedAt.AddMinutes(1)));
        Pump();

        var row = Assert.Single(session.SubAgents);
        Assert.Equal(SubAgentStatus.Failed, row.Status);
        Assert.Equal(reason, row.Error);
        Assert.False(row.HasStatusNote);
        Assert.Equal(before, notifications.Shown.Count);

        // The same child handed its next task ends as quietly: the ending that matters here is which one, not which level.
        Start(session, startedAt.AddMinutes(5));
        Finish(session, SubAgentStatus.Completed, startedAt.AddMinutes(6));
        Start(session, startedAt.AddMinutes(10));
        Finish(session, SubAgentStatus.Stopped, startedAt.AddMinutes(11));

        Assert.Equal(SubAgentStatus.Stopped, Assert.Single(session.SubAgents).Status);
        Assert.Equal(before, notifications.Shown.Count);

        session.Dispose();
    });

    private sealed class RecordingNotifications : INotifications
    {
        public List<(NotificationLevel Level, string Title, string Body, string? Key)> Shown { get; } = [];

        public Task NotifyAsync(NotificationLevel level, LocText title, LocText body, string? key = null, NotificationAction? action = null, bool sound = false, CancellationToken ct = default)
        {
            Shown.Add((level, title.Resolve(), body.Resolve(), key));
            return Task.CompletedTask;
        }
    }

    private async Task<SessionInfo> RootInfoAsync()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        return await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
    }

    private static void Start(SessionWorkspaceViewModel session, DateTimeOffset at, string childId = "Worker-1")
    {
        session.OnAgentEvent(new AgentSubAgentStarted("root", childId, "Worker", "Do the thing.", "test-model", childId + "-session", at));
        Pump();
    }

    private static void Finish(SessionWorkspaceViewModel session, SubAgentStatus status, DateTimeOffset at)
    {
        session.OnAgentEvent(new AgentSubAgentFinished("Worker-1", status, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, at));
        Pump();
    }

    /// <summary>Drains the dispatcher, which the coalescer posts the queued agent events to.</summary>
    /// <summary>
    /// A run ends once, but the tab does not assume it was told once: a second terminal event for a row that already ended is
    /// dropped, so the real ending (status, stamp, error, the baseline its usage was differenced against) survives. The
    /// duplicate here is a conflicting one on purpose - if it were processed the row would read as failed.
    /// </summary>
    [Fact]
    public Task A_terminal_event_that_arrives_twice_leaves_the_row_as_it_ended() => SharedUi.RunAsync(async () =>
    {
        var clock = new Clock();
        var session = await SessionAsync(clock);
        var startedAt = clock.GetUtcNow();

        session.OnAgentEvent(new AgentSubAgentStarted(
            "root", "Worker-1", "Worker", "Do the thing.", "test-model", "child-1", startedAt));
        Pump();
        session.OnAgentEvent(new AgentSubAgentFinished(
            "Worker-1", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, startedAt.AddMinutes(1)));
        Pump();
        var row = Assert.Single(session.SubAgents);
        Assert.Equal(SubAgentStatus.Completed, row.Status);

        session.OnAgentEvent(new AgentSubAgentFinished(
            "Worker-1", SubAgentStatus.Failed, TokenUsage.Empty, TimeSpan.FromMinutes(9), "late duplicate", startedAt.AddMinutes(5)));
        Pump();

        Assert.Same(row, Assert.Single(session.SubAgents));
        Assert.Empty(session.Finished);
        Assert.Equal(SubAgentStatus.Completed, row.Status);
        Assert.Equal(startedAt.AddMinutes(1), row.FinishedAt);
        Assert.Null(row.Error);
        session.Dispose();
    });

    private static void Pump()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
