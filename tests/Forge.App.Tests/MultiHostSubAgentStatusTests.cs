using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A session can carry a second AgentHost after a model/workspace switch while an older host still runs a sub-agent. Live
/// status, sub-agent lookup and the running mark must see every host of the session, not only the newest pointer.
/// </summary>
public sealed class MultiHostSubAgentStatusTests
{
    private static ForgeConfiguredModel Model(string modelId) => new(
        "p1", "Provider", "openai", "https://example.invalid", modelId, "Model", "key",
        ApiKeyEnv: null, ThinkingEffort.Off, 128000, IsConfigured: true);

    [Fact]
    public async Task A_child_running_on_an_older_host_still_marks_the_session_running_after_a_model_switch()
    {
        var tempRoot = TempDirectories.Create("forge-multi-host-status-");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var wsDir = Path.Combine(tempRoot, "ws");
            var generalDir = Path.Combine(tempRoot, "general");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(generalDir);
            var paths = new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), wsDir, generalDir);
            using var backend = new ForgeBackendService(paths);
            const string sessionId = "multi-host-session";
            var firstHost = backend.AcquireSessionHostInstanceForTest(sessionId, Model("model-a"), wsDir);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<AgentRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            firstHost.SubAgents.Runner = async (instance, _, _, token) =>
            {
                instance.Control?.Admit();
                entered.TrySetResult();
                return await release.Task.WaitAsync(token).ConfigureAwait(false);
            };

            var spawn = firstHost.SubAgents.SpawnAsync(
                "Worker",
                "hold the child open",
                resumeId: null,
                new ToolContext(sessionId, wsDir, 0),
                NoOpAgentEventSink.Instance,
                "root",
                CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var child = Assert.Single(firstHost.SubAgents.Instances);

            _ = backend.AcquireSessionHostInstanceForTest(sessionId, Model("model-b"), wsDir);

            Assert.True(backend.HasLiveSubAgents(sessionId));
            Assert.Equal(child.Id, backend.LiveAgentIdForChildSession(sessionId, child.SessionId));
            Assert.Equal(SubAgentStatus.Running, backend.LiveSubAgentStatus(sessionId, child.SessionId));
            Assert.True(backend.GetSessionLiveState(sessionId).IsRunning);

            release.SetResult(new AgentRunResult("done", TokenUsage.Empty, StopReason.EndTurn));
            var outcome = await spawn.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(outcome.IsError);
            Assert.False(backend.HasLiveSubAgents(sessionId));
            Assert.Null(backend.LiveSubAgentStatus(sessionId, child.SessionId));
            Assert.Equal(1, backend.CachedHostCountForTest);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }
}
