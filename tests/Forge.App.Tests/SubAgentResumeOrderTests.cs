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

            // The parent hands that child its next task, and the run answers it.
            session.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-9", "Worker", "second task", "test-model", child.Id, At));
            Pump();
            session.OnAgentEvent(new AgentThinkingDelta("Worker-9", "thinking two"));
            session.OnAgentEvent(new AgentTextDelta("Worker-9", "answer two"));
            Pump();

            var rounds = agent.Transcript.Rounds;
            Assert.Equal(2, rounds.Count);
            Assert.Same(replayed, rounds[0]);
            Assert.IsType<TurnDividerViewModel>(replayed.Rows[^1]);
            Assert.DoesNotContain(replayed.Rows, static row => row is TurnTextViewModel text && text.CopyText.Contains("answer two", StringComparison.Ordinal));

            var resumed = rounds[1];
            Assert.Equal("second task", Assert.IsType<UserMessageViewModel>(resumed.Rows[0]).Text);
            Assert.IsType<TurnBarViewModel>(resumed.Rows[2]);
            Assert.Equal("answer two", Assert.IsType<TurnTextViewModel>(resumed.Rows[3]).CopyText);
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