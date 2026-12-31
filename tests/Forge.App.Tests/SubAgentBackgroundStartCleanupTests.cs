using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A background spawn that is stopped after its preparation created the child session and wrote its unfinished state must
/// close that state and drop the never-run instance, or a later startup resumes the stopped child from its durable claim.
/// </summary>
public sealed class SubAgentBackgroundStartCleanupTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-subagent-start-cleanup-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_background_spawn_stopped_while_preparing_leaves_no_claim_or_instance()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        await using var inner = new SqliteSessionStore(directory);
        var root = await inner.CreateSessionAsync(directory, "root", ct);
        var store = new GatedCatalogStore(inner);
        var (scheduler, runs) = CreateScheduler(store);

        var start = scheduler.StartBackgroundAsync(
            "Worker",
            "do the task",
            resumeId: null,
            new ToolContext(root.Id, directory, 0),
            NoOpAgentEventSink.Instance,
            "root",
            ct: CancellationToken.None);
        await store.CreateEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        scheduler.CloseBackgroundRuns("test stop");
        store.ReleaseCreate.TrySetResult();

        var spawn = await start.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Null(spawn.Instance);
        Assert.NotNull(spawn.Refusal);
        Assert.Equal(0, Volatile.Read(ref runs[0]));
        Assert.Empty(await inner.ListRunClaimsAsync(ct));
        var stored = Assert.Single(await inner.LoadSubAgentStatesAsync(root.Id, ct));
        Assert.NotNull(stored.State.FinishedAt);
        Assert.False(stored.State.Reusable);
        Assert.Empty(scheduler.Instances);
    }

    private static (SubAgentScheduler Scheduler, int[] Runs) CreateScheduler(ISessionStore store)
    {
        var runs = new int[1];
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]))]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = (_, _, _, _) =>
        {
            Interlocked.Increment(ref runs[0]);
            return Task.FromResult(new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn));
        };
        return (scheduler, runs);
    }

    private sealed class GatedCatalogStore(ISessionStore inner) : ForwardingSessionStore(inner), ISessionCatalog, ISubAgentStateStore
    {
        private ISessionCatalog Catalog => (ISessionCatalog)Inner;

        private ISubAgentStateStore States => (ISubAgentStateStore)Inner;

        public TaskCompletionSource CreateEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SessionInfo> CreateAsync(SessionCreate request, CancellationToken ct)
        {
            CreateEntered.TrySetResult();
            await ReleaseCreate.Task.WaitAsync(ct).ConfigureAwait(false);
            return await Catalog.CreateAsync(request, ct).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<SessionInfo>> QueryAsync(SessionQuery query, CancellationToken ct) =>
            Catalog.QueryAsync(query, ct);

        public Task<bool> SetStatusAsync(string sessionId, SessionStatus status, CancellationToken ct) =>
            Catalog.SetStatusAsync(sessionId, status, ct);

        public Task<bool> RenameAsync(string sessionId, string title, CancellationToken ct) =>
            Catalog.RenameAsync(sessionId, title, ct);

        public Task<bool> TryTitleAsync(string sessionId, string title, string source, CancellationToken ct) =>
            Catalog.TryTitleAsync(sessionId, title, source, ct);

        public Task TouchAsync(string sessionId, DateTimeOffset at, CancellationToken ct) =>
            Catalog.TouchAsync(sessionId, at, ct);

        public Task SaveSubAgentStateAsync(SubAgentState state, CancellationToken ct = default) =>
            States.SaveSubAgentStateAsync(state, ct);

        public Task<IReadOnlyList<RestorableSubAgent>> LoadSubAgentStatesAsync(string rootSessionId, CancellationToken ct = default) =>
            States.LoadSubAgentStatesAsync(rootSessionId, ct);

        public Task<RestorableSubAgent?> FindSubAgentStateAsync(string rootSessionId, string id, CancellationToken ct = default) =>
            States.FindSubAgentStateAsync(rootSessionId, id, ct);
    }
}
