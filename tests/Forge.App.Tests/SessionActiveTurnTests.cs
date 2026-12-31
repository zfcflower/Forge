using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A session runs one turn at a time: asking the backend to start a second turn while one is running must be refused
/// without touching the running turn's cancellation source, pending prompts or active-turn identity.
/// </summary>
public sealed class SessionActiveTurnTests
{
    private static ForgeAppPaths CreatePaths(string tempRoot)
    {
        var dataDir = Path.Combine(tempRoot, "data");
        var wsDir = Path.Combine(tempRoot, "ws");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(generalDir);
        return new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), wsDir, generalDir);
    }

    [Fact]
    public async Task A_new_turn_is_rejected_while_the_session_already_runs_one()
    {
        var tempRoot = TempDirectories.Create("forge-active-turn-guard-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var backend = new ForgeBackendService(paths);
            const string sessionId = "active-turn-guard-session";
            using var active = backend.BeginActiveTurnForTest(sessionId, userSeq: 7);
            var approval = backend.BeginPendingApprovalForTest(
                sessionId,
                new ApprovalRequest(
                    ToolName: "shell",
                    ArgumentsJson: "{\"command\":\"git push\"}",
                    SideEffect: ToolSideEffect.Execute,
                    WorkingDirectory: paths.WorkspaceDirectory,
                    Scope: ToolCallScope.OutsideWorkspace));

            var session = new SessionInfo(sessionId, paths.WorkspaceDirectory, "Active", DateTimeOffset.UtcNow);
            var model = new ForgeConfiguredModel(
                "verify",
                "Verify",
                "openai-compatible",
                "http://127.0.0.1:9",
                "verify-model",
                "Verify Model",
                null,
                null,
                ThinkingEffort.Off,
                200_000,
                IsConfigured: true);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                backend.RunAgentTurnAsync(
                    session,
                    model,
                    ThinkingEffort.Off,
                    "second turn",
                    static _ => { },
                    static (_, _) => { },
                    generateTitle: false,
                    externalCt: TestContext.Current.CancellationToken));

            Assert.Equal(Loc.Instance["session.localCommandBusy"], exception.Message);
            Assert.True(backend.HasActiveTurn(sessionId));
            var state = backend.GetSessionLiveState(sessionId);
            Assert.True(state.HasActiveTurn);
            Assert.Equal(7, state.ActiveTurnUserSeq);

            var pending = Assert.Single(backend.PendingApprovals(sessionId));
            Assert.False(approval.IsCompleted);
            backend.ResolveApproval(pending.Id, allow: true);
            Assert.Equal(ApprovalDecision.Allow, await approval);
        }
        finally
        {
            TempDirectories.Delete(tempRoot);
        }
    }
}
