using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A startup resume that can only leave the continuation message in the session's history (the window kept it but no turn
/// started) must release the durable claim, so later startups do not append the same continuation again.
/// </summary>
public sealed class ResumeTurnClaimTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-resume-turn-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task A_continuation_kept_only_in_history_releases_its_claim_and_is_not_delivered_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Path.Combine(directory, "data");
        var workspaceDir = Path.Combine(directory, "ws");
        var generalDir = Path.Combine(directory, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(generalDir);

        string sessionId;
        await using (var store = new SqliteSessionStore(dataDir))
        {
            var session = await store.CreateSessionAsync(workspaceDir, "interrupted turn", ct);
            sessionId = session.Id;
            await store.ClaimTurnRunAsync(sessionId, ct);
            await using var connection = new SqliteConnection("Data Source=" + store.DatabasePath + ";Pooling=False");
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE run_claims
                SET owner_pid = 999999, owner_started = 1
                WHERE kind = 'turn' AND scope = $scope
                """;
            command.Parameters.AddWithValue("$scope", sessionId);
            await command.ExecuteNonQueryAsync(ct);
        }

        var paths = new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), workspaceDir, generalDir);
        var first = new RecordingEndpoint();
        await using (var backend = new ForgeBackendService(paths))
        {
            backend.SessionMessagesEndpoint = first;
            await backend.LoadProjectsAndSessionsAsync(ct);
            Assert.Empty(await backend.ListRunClaimsAsync(ct));
        }

        var receipt = Assert.Single(first.Receipts);
        Assert.Equal(sessionId, receipt.SessionId);
        Assert.Equal(SyntheticSources.Resume, receipt.Source);
        Assert.Equal(ForgeBackendService.ResumeContinuationText, receipt.Text);

        var second = new RecordingEndpoint();
        await using (var backend = new ForgeBackendService(paths))
        {
            backend.SessionMessagesEndpoint = second;
            await backend.LoadProjectsAndSessionsAsync(ct);
        }

        Assert.Empty(second.Receipts);
    }

    private sealed class RecordingEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private readonly List<(string SessionId, string Source, string Text)> receipts = [];

        public IReadOnlyList<(string SessionId, string Source, string Text)> Receipts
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
            var text = string.Concat(message.Content.OfType<TextBlock>().Select(static block => block.Text));
            lock (gate)
            {
                receipts.Add((initiatorSessionId, message.Source ?? string.Empty, text));
            }

            return Task.FromResult(true);
        }
    }
}
