using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A Reviewer interrupted by a process death is a one-shot child owned by the review pipeline: startup closes its state and
/// claim instead of resuming it as a bare sub-agent that would bypass report shaping and record no verdict.
/// </summary>
public sealed class ReviewerRestartTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-reviewer-restart-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_reviewer_left_running_by_a_dead_process_is_closed_and_its_claim_released()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(directory, "data");
        var workspaceDir = Path.Combine(directory, "ws");
        var generalDir = Path.Combine(directory, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(generalDir);

        string rootId;
        string reviewerId;
        await using (var store = new SqliteSessionStore(dataDir))
        {
            var root = await store.CreateSessionAsync(workspaceDir, "root", ct);
            rootId = root.Id;
            var reviewer = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(workspaceDir, "reviewer: review the tree")
                {
                    ParentSessionId = rootId,
                    AgentKind = "Reviewer",
                    Task = "review the tree",
                },
                ct);
            reviewerId = reviewer.Id;
            await store.SaveSubAgentStateAsync(
                new SubAgentState(reviewerId, "Reviewer-1", "Reviewer", new ModelSettings("fake-model"), FinishedAt: null)
                {
                    Task = "review the tree",
                },
                ct);
            await using var connection = new SqliteConnection("Data Source=" + store.DatabasePath + ";Pooling=False");
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE run_claims
                SET owner_pid = 999999, owner_started = 1
                WHERE kind = 'subagent' AND scope = $scope
                """;
            command.Parameters.AddWithValue("$scope", reviewerId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }

        var paths = new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), workspaceDir, generalDir);
        var endpoint = new RecordingEndpoint();
        await using (var backend = new ForgeBackendService(paths))
        {
            backend.SessionMessagesEndpoint = endpoint;
            await backend.LoadProjectsAndSessionsAsync(ct);

            Assert.DoesNotContain(
                await backend.ListRunClaimsAsync(ct),
                claim => claim.Kind == RunClaimKind.SubAgent && string.Equals(claim.Scope, reviewerId, StringComparison.Ordinal));
        }

        await using (var check = new SqliteSessionStore(dataDir))
        {
            var states = await check.LoadSubAgentStatesAsync(rootId, ct);
            var state = Assert.Single(states, candidate => candidate.State.SessionId == reviewerId).State;
            Assert.NotNull(state.FinishedAt);
            Assert.False(state.Reusable);
            Assert.Equal("review the tree", state.Task);
        }

        Assert.Empty(endpoint.Receipts);
    }

    private sealed class RecordingEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private readonly List<string> receipts = [];

        public IReadOnlyList<string> Receipts
        {
            get
            {
                lock (gate)
                {
                    return [.. receipts];
                }
            }
        }

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            lock (gate)
            {
                receipts.Add(initiatorSessionId);
            }

            return Task.FromResult(true);
        }
    }
}
