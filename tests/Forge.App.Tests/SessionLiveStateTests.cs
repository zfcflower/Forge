using Forge.Abstractions;
using Forge.App.Backend;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The backend's live picture of a running session is what a window reopening that session draws its running turn, its
/// unpersisted output and its waiting prompts from. These tests pin the rules the reloaded view depends on: root output
/// is tracked until the store has it, a tool call is tracked with its arguments until it finishes, the running mark
/// changes are announced, and a prompt waiting for the user can be read back with the request it showed.
/// </summary>
public sealed class SessionLiveStateTests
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
    public void Live_turn_reports_root_output_until_it_is_persisted_and_clears_when_the_turn_ends()
    {
        var tempRoot = TempDirectories.Create("forge-live-state-");
        try
        {
            using var backend = new ForgeBackendService(CreatePaths(tempRoot));
            const string sessionId = "live-turn-session";
            Assert.False(backend.GetSessionLiveState(sessionId).IsRunning);
            Assert.False(backend.GetSessionLiveState(sessionId).HasActiveTurn);
            Assert.Equal(0, backend.GetSessionLiveState(sessionId).TurnNumber);

            var turn = backend.BeginActiveTurnForTest(sessionId, userSeq: 42);
            var started = backend.GetSessionLiveState(sessionId);
            Assert.True(started.IsRunning);
            Assert.True(started.HasActiveTurn);
            Assert.Equal(42, started.ActiveTurnUserSeq);

            var startedAt = DateTimeOffset.UtcNow.AddSeconds(-2);
            var steps = new ForgeTurnStepTracker(startedAt);
            backend.AttachLiveTurnForTest(sessionId, turnNumber: 7, startedAt, steps);
            steps.Observe(new AgentThinkingDelta("root", "想"));
            steps.Observe(new AgentToolStarted("root", new ToolCall("call_round", "shell", "{}")));
            var round = backend.GetSessionLiveState(sessionId);
            Assert.Equal(7, round.TurnNumber);
            Assert.Equal(startedAt, round.TurnStartedAt);
            Assert.Equal(2, round.StepCount);
            Assert.Equal(1, round.StageCount);
            Assert.Equal(1, round.ToolCount);

            // The steps the round already recorded ride on the live picture, so a window attaching to it can draw the stage
            // card and its timing bar: the finished reasoning stretch closed, the tool call still open.
            var recordedSteps = round.Steps;
            Assert.Equal(2, recordedSteps.Count);
            Assert.Equal(TurnStepKind.Thinking, recordedSteps[0].Kind);
            Assert.Equal(1, recordedSteps[0].Stage);
            Assert.True(recordedSteps[0].StartedAt >= startedAt);
            Assert.NotNull(recordedSteps[0].EndedAt);
            Assert.Equal(TurnStepKind.Tool, recordedSteps[1].Kind);
            Assert.Equal("shell", recordedSteps[1].Name);
            Assert.Equal("call_round", recordedSteps[1].CallId);
            Assert.Equal(1, recordedSteps[1].Stage);
            Assert.Null(recordedSteps[1].EndedAt);

            backend.NoteLiveTurnEventForTest(sessionId, new AgentThinkingDelta("root", "先想一想"));
            backend.NoteLiveTurnEventForTest(sessionId, new AgentTextDelta("root", "你好"));
            backend.NoteLiveTurnEventForTest(sessionId, new AgentTextDelta("root", "，世界"));
            backend.NoteLiveTurnEventForTest(sessionId, new AgentTextDelta("child-1", "子 agent 的话"));
            backend.NoteLiveTurnEventForTest(sessionId, new AgentToolStarted("root", new ToolCall("call_1", "shell", "{\"command\":\"ls\"}")));
            backend.NoteLiveTurnEventForTest(sessionId, new AgentToolStarted("child-1", new ToolCall("call_child", "read", "{}")));

            var running = backend.GetSessionLiveState(sessionId);
            Assert.Equal("先想一想", running.PartialThinking);
            Assert.Equal("你好，世界", running.PartialText);
            var tool = Assert.Single(running.ActiveTools);
            Assert.Equal("call_1", tool.Id);
            Assert.Equal("shell", tool.Name);
            Assert.Equal("{\"command\":\"ls\"}", tool.ArgumentsJson);

            // The step's answer is in the store once it is persisted: the live picture must not carry it a second time.
            backend.NoteLiveTurnEventForTest(sessionId, new AgentAssistantPersisted("root", 101, 1));
            var afterPersist = backend.GetSessionLiveState(sessionId);
            Assert.Equal(string.Empty, afterPersist.PartialText);
            Assert.Equal(string.Empty, afterPersist.PartialThinking);
            Assert.Single(afterPersist.ActiveTools);

            backend.NoteLiveTurnEventForTest(sessionId, new AgentToolFinished("root", new ToolCall("call_1", "shell", "{}"), new ToolResult("ok")));
            Assert.Empty(backend.GetSessionLiveState(sessionId).ActiveTools);

            backend.NoteLiveTurnEventForTest(sessionId, new AgentTextDelta("root", "下一段"));
            Assert.Equal("下一段", backend.GetSessionLiveState(sessionId).PartialText);

            turn.Dispose();
            var idle = backend.GetSessionLiveState(sessionId);
            Assert.False(idle.IsRunning);
            Assert.False(idle.HasActiveTurn);
            Assert.Equal(0, idle.ActiveTurnUserSeq);
            Assert.Equal(string.Empty, idle.PartialText);
            Assert.Equal(string.Empty, idle.PartialThinking);
            Assert.Empty(idle.ActiveTools);
        }
        finally
        {
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void TurnStepTracker_ResetPartial_discards_closed_uncommitted_thinking_but_keeps_committed_thinking()
    {
        var origin = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var tracker = new ForgeTurnStepTracker(origin);

        // Attempt 1: thinking -> text (closes _openThinking) -> mid-stream drop with ResetPartial.
        tracker.Observe(new AgentThinkingDelta("root", "discarded thought"));
        tracker.Observe(new AgentTextDelta("root", "partial answer"));
        tracker.Observe(new AgentRetryWait("root", "gw", TimeSpan.FromSeconds(1), 2, 5, RetryReason.Transport) { ResetPartial = true });

        Assert.Equal(0, tracker.StepCount);
        Assert.Equal(0, tracker.StageCount);

        // Attempt 2: thinking -> text -> persisted (committed).
        tracker.Observe(new AgentThinkingDelta("root", "kept thought"));
        tracker.Observe(new AgentTextDelta("root", "committed answer"));
        tracker.Observe(new AgentAssistantPersisted("root", 10, 1));
        Assert.Equal(1, tracker.StepCount);
        Assert.Equal(1, tracker.StageCount);

        // Subsequent uncommitted attempt in same turn drops only its own thinking, preserving the committed one.
        tracker.Observe(new AgentThinkingDelta("root", "second discarded thought"));
        tracker.Observe(new AgentTextDelta("root", "second partial"));
        tracker.Observe(new AgentRetryWait("root", "gw", TimeSpan.FromSeconds(1), 2, 5, RetryReason.Transport) { ResetPartial = true });

        var snapshot = tracker.Snapshot();
        var kept = Assert.Single(snapshot);
        Assert.Equal(TurnStepKind.Thinking, kept.Kind);
        Assert.Equal(1, kept.Stage);
        Assert.Equal(1, tracker.StageCount);
    }

    [Fact]
    public void Running_mark_changes_are_announced_when_a_turn_starts_and_when_it_ends()
    {
        var tempRoot = TempDirectories.Create("forge-live-work-");
        try
        {
            using var backend = new ForgeBackendService(CreatePaths(tempRoot));
            const string sessionId = "live-work-session";
            var changed = new List<string>();
            backend.SessionLiveWorkChanged += id =>
            {
                lock (changed)
                {
                    changed.Add(id);
                }
            };

            var turn = backend.BeginActiveTurnForTest(sessionId);
            lock (changed)
            {
                Assert.Equal([sessionId], changed);
            }

            turn.Dispose();
            lock (changed)
            {
                Assert.Equal([sessionId, sessionId], changed);
            }
        }
        finally
        {
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Stopping_a_turn_keeps_the_session_busy_until_the_turn_unwinds()
    {
        var tempRoot = TempDirectories.Create("forge-live-work-stop-");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var paths = CreatePaths(tempRoot);
            await using var backend = new ForgeBackendService(paths);
            const string sessionId = "stopping-turn-session";
            await backend.ListRunClaimsAsync(ct);
            await using (var seed = new SqliteSessionStore(paths.UserDataDirectory))
            {
                await seed.ClaimTurnRunAsync(sessionId, ct);
            }

            var turn = backend.BeginActiveTurnForTest(sessionId);

            backend.CancelActiveTurn(sessionId);

            Assert.True(backend.HasActiveTurn(sessionId));
            Assert.True(backend.GetSessionLiveState(sessionId).IsRunning);
            turn.Dispose();
            Assert.False(backend.HasActiveTurn(sessionId));
            Assert.False(backend.GetSessionLiveState(sessionId).IsRunning);
            await backend.DisposeAsync();
            await using var verify = new SqliteSessionStore(paths.UserDataDirectory);
            Assert.Empty(await verify.ListRunClaimsAsync(ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Stopping_a_child_agent_clears_its_active_tool_from_watch_activity()
    {
        var tempRoot = TempDirectories.Create("forge-live-child-tool-");
        try
        {
            using var backend = new ForgeBackendService(CreatePaths(tempRoot));
            const string sessionId = "child-tool-session";
            var turn = backend.BeginActiveTurnForTest(sessionId);
            backend.NoteLiveTurnEventForTest(sessionId, new AgentToolStarted("child-1", new ToolCall("call-child", "shell", "{}")));

            var running = Assert.Single(backend.LoadAutomationActivity(), activity => activity.SessionId == sessionId);
            Assert.True(running.IsToolRunning);

            backend.NoteLiveTurnEventForTest(
                sessionId,
                new AgentSubAgentFinished(
                    "child-1",
                    SubAgentStatus.Stopped,
                    TokenUsage.Empty,
                    TimeSpan.Zero,
                    null,
                    DateTimeOffset.UtcNow));
            var stopped = Assert.Single(backend.LoadAutomationActivity(), activity => activity.SessionId == sessionId);
            Assert.False(stopped.IsToolRunning);
            turn.Dispose();
        }
        finally
        {
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Prompts_waiting_for_the_user_are_read_back_with_their_request()
    {
        var tempRoot = TempDirectories.Create("forge-pending-prompts-");
        try
        {
            using var backend = new ForgeBackendService(CreatePaths(tempRoot));
            const string sessionId = "pending-prompts-session";
            var approvalRequest = new ApprovalRequest(
                ToolName: "shell",
                ArgumentsJson: "{\"command\":\"git push\"}",
                SideEffect: ToolSideEffect.Execute,
                WorkingDirectory: Path.Combine(tempRoot, "ws"),
                Scope: ToolCallScope.OutsideWorkspace);
            var questionRequest = new UserQuestionRequest(
                SessionId: sessionId,
                AgentId: "root",
                AgentName: "Forge",
                Questions: [new UserQuestion("发布", "现在发布吗？", [new UserQuestionOption("发布", "现在发布")])]);

            var approval = backend.BeginPendingApprovalForTest(sessionId, approvalRequest);
            var question = backend.BeginPendingQuestionForTest(sessionId, questionRequest);

            var pendingApproval = Assert.Single(backend.PendingApprovals(sessionId));
            Assert.Equal(approvalRequest, pendingApproval.Request);
            Assert.Empty(backend.PendingApprovals("another-session"));
            var pendingQuestion = Assert.Single(backend.PendingQuestions(sessionId));
            Assert.Equal(questionRequest, pendingQuestion.Request);
            Assert.Empty(backend.PendingQuestions("another-session"));

            backend.ResolveApproval(pendingApproval.Id, allow: true);
            backend.ResolveQuestion(pendingQuestion.Id, UserQuestionResponse.Declined);
            Assert.Equal(ApprovalDecision.Allow, await approval);
            Assert.Equal(UserQuestionResponse.Declined, await question);
            Assert.Empty(backend.PendingApprovals(sessionId));
            Assert.Empty(backend.PendingQuestions(sessionId));
        }
        finally
        {
            TempDirectories.Delete(tempRoot);
        }
    }
}
