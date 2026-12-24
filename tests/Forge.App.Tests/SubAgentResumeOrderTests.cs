using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent tab that has replayed its stored history and is then handed another task by the parent: the resumed run
/// must draw its own turn in the round the new task bubble opened. The replayed page used to leave its last (closed)
/// card as the transcript's current turn, so the resumed run's stage bar and text were appended to the previous round -
/// above its round-end row - while the task bubble the run was answering sat at the very bottom of the tab.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentResumeOrderTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-subagent-resume-order-");
    private readonly HttpClient http = new();
    private static readonly DateTimeOffset At = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_resumed_child_draws_its_turn_under_the_task_bubble_it_was_handed() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateAsync(new SessionCreate(directory, "root session"), CancellationToken.None);
        var child = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "first task")
            {
                ParentSessionId = root.Id,
                AgentKind = "Worker",
                Task = "first task",
            },
            CancellationToken.None);
        await store.AppendAsync(child.Id, ChatMessage.User("first task"), null, CancellationToken.None);
        await store.AppendAsync(child.Id, ChatMessage.Assistant("answer one"), null, CancellationToken.None);

        var session = new SessionWorkspaceViewModel(
            root,
            runtime: null,
            checkpoints: null,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)))
        {
            ChildQuery = (parent, _) => Task.FromResult<IReadOnlyList<SessionInfo>>(
                string.Equals(parent, root.Id, StringComparison.Ordinal) ? [child] : []),
        };
        try
        {
            await session.LoadHistoryAsync(CancellationToken.None);
            Pump();
            var agent = Assert.Single(session.Finished);

            // What choosing the finished row in the menu does: the tab's history is replayed from the child's session store.
            await agent.ReplayHistoryAsync(store, null, CancellationToken.None);
            Pump();
            var replayed = Assert.Single(agent.Transcript.Rounds);

            // A replayed page names no open turn: its last card is closed, so the transcript must not offer it as the
            // current one for the next run's content to join.
            Assert.Null(agent.Transcript.Current);

            // The parent hands that child its next task, and the run answers it.
            session.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-9", "Worker", "second task", "test-model", child.Id, At));
            Pump();
            session.OnAgentEvent(new AgentThinkingDelta("Worker-9", "thinking two"));
            session.OnAgentEvent(new AgentTextDelta("Worker-9", "answer two"));
            Pump();

            var rounds = agent.Transcript.Rounds;
            Assert.Equal(2, rounds.Count);
            Assert.Same(replayed, rounds[0]);

            // The replayed round folds to its task row and its round-end row when the resumed run opens its own turn, and
            // keeps nothing the resumed run produced: its closed card is no longer where new blocks land.
            Assert.Equal(2, replayed.Rows.Count);
            Assert.Equal("first task", Assert.IsType<UserMessageViewModel>(replayed.Rows[0]).Text);
            Assert.IsType<TurnDividerViewModel>(replayed.Rows[1]);

            // The resumed run's stage bar and reply sit in the round its task bubble opened, below that bubble.
            var rows = rounds[1].Rows.ToList();
            Assert.Equal("second task", Assert.IsType<UserMessageViewModel>(rows[0]).Text);
            var bar = Assert.Single(rows.OfType<TurnBarViewModel>());
            var answer = Assert.Single(rows.OfType<TurnTextViewModel>());
            Assert.Equal("answer two", answer.CopyText);
            Assert.True(rows.IndexOf(bar) > 0, "the resumed stage bar must follow the task bubble");
            Assert.True(rows.IndexOf(answer) > rows.IndexOf(bar), "the resumed reply must follow its stage bar");
            Assert.Same(rounds[1].Card, agent.Transcript.Current);
        }
        finally
        {
            session.Dispose();
        }
    });

    private static void Pump()
    {
        for (var pass = 0; pass < 4; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }
}
