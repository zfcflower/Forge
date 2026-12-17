using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The model line of a sub-agent round (forge-app-sessions「转录与渲染」): the panel's floating status row names the model that ran
/// the round the transcript is on, and how long that round has been running — it appears with the round (a task waiting for a run
/// slot has run nothing) and freezes on the round's own wall clock when the round ends, the number its round-end row prints as
/// "耗时". The round itself no longer repeats it above the task bubble.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentTurnHeaderTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The word a round uses before the clock while it runs, without the placeholder filled in.</summary>
    private static string RunningWord => SessionStrings.TurnHeaderRunning(string.Empty).Trim();

    /// <summary>The same word once the round ended.</summary>
    private static string ElapsedWord => SessionStrings.TurnHeaderElapsed(string.Empty).Trim();

    [Fact]
    // forge-app-sessions/R10
    public void A_childs_round_names_the_model_that_ran_it_and_freezes_its_own_clock()
    {
        // The tab installs the stamp itself, so this also guards the wiring from the run's start event (provider, model and
        // the reasoning step) into every round the transcript begins.
        var agent = new SubAgentViewModel(
            "session",
            "Worker-1",
            "child-session",
            "Worker",
            "find the tests that depend on the clock",
            "child-model",
            stopRequested: null,
            providerId: "probe")
        {
            Thinking = ThinkingEffort.High,
        };
        var transcript = agent.Transcript;
        transcript.AddUserMessage("find the tests that depend on the clock", At);

        // The line belongs to the round, not to the task: a child still queued for a slot has run nothing yet.
        Assert.False(transcript.HasRoundHeader);
        Assert.Equal(string.Empty, transcript.RoundHeader);

        var card = transcript.BeginTurn(At, closePrevious: true);

        // The reference is the round-end row's own (provider/model:step, the step a live child now carries from its start
        // event), followed by the round's live clock.
        Assert.True(transcript.HasRoundHeader);
        Assert.StartsWith("probe/child-model:high · ", transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(RunningWord, transcript.RoundHeader, StringComparison.Ordinal);

        card.Finish(TimeSpan.FromSeconds(2), null);

        // Frozen on the round's wall clock, the same number the round-end row shows, and no longer worded as running.
        Assert.Contains(ElapsedWord, transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(TextFormat.Elapsed(TimeSpan.FromSeconds(2)), transcript.RoundHeader, StringComparison.Ordinal);
        Assert.DoesNotContain(RunningWord, transcript.RoundHeader, StringComparison.Ordinal);
    }

    /// <summary>
    /// A run's end closes the round and forgets the open card (<see cref="TranscriptViewModel.EndIsolatedTurn"/>) so the next
    /// run begins a fresh one; the status row still names the last round it ran — its model reference, reasoning step and
    /// frozen clock are already on the card, so the panel keeps showing them after the run ends and when its tab is reopened.
    /// </summary>
    [Fact]
    // forge-app-sessions/R10
    public void The_status_row_keeps_the_last_rounds_model_line_after_the_run_ends()
    {
        var agent = new SubAgentViewModel(
            "session",
            "Worker-2",
            "child-session",
            "Worker",
            "count the tests that poke the clock",
            "child-model",
            stopRequested: null,
            providerId: "probe")
        {
            Thinking = ThinkingEffort.High,
        };
        var transcript = agent.Transcript;
        transcript.AddUserMessage("count the tests that poke the clock", At);
        transcript.BeginTurn(At, closePrevious: true);

        // The run ends: the card closes on the round's own clock and the transcript forgets it.
        transcript.EndIsolatedTurn(TimeSpan.FromSeconds(4), null);
        Assert.Null(transcript.Current);

        Assert.True(transcript.HasRoundHeader);
        Assert.StartsWith("probe/child-model:high · ", transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(ElapsedWord, transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(TextFormat.Elapsed(TimeSpan.FromSeconds(4)), transcript.RoundHeader, StringComparison.Ordinal);
        Assert.DoesNotContain(RunningWord, transcript.RoundHeader, StringComparison.Ordinal);
    }

    /// <summary>
    /// A round replayed from a history tab names the reference the live one did: provider, model and the reasoning step come
    /// back from its <c>turn_metrics</c> row, so a reopened child's status row still reads <c>provider/model:step</c>.
    /// </summary>
    [Fact]
    // forge-app-sessions/R10
    public void A_replayed_round_names_the_reasoning_step_its_metrics_row_recorded()
    {
        var transcript = new TranscriptViewModel(collapseOlderTurns: true);
        transcript.AddUserMessage("check the cache rows", At);
        var card = transcript.BeginTurn(At, closePrevious: true);
        // The replay's own order: the page closes its last card on its last message, then the metrics row seeds it.
        transcript.EndTurn(null, null, At.AddSeconds(2), replayed: true);

        card.SeedReplayMetrics(new TurnMetric(
            "child-session",
            1,
            At,
            At.AddSeconds(2),
            TurnMetricStatus.Completed,
            "probe",
            "child-model",
            Effort: ThinkingEffort.High,
            LastSeq: 2));

        Assert.True(transcript.HasRoundHeader);
        Assert.StartsWith("probe/child-model:high · ", transcript.RoundHeader, StringComparison.Ordinal);
        Assert.Contains(TextFormat.Elapsed(TimeSpan.FromSeconds(2)), transcript.RoundHeader, StringComparison.Ordinal);
    }

    /// <summary>
    /// The writer end of that line: the <c>turn_metrics</c> row a child's run records carries the reasoning step the run was
    /// started with — for a completed turn (its completion event closes the card) and for a failed run (no completion event;
    /// the finish event records the row) alike. A replay test that seeds the row by hand cannot catch either write going
    /// missing, so the two writers are pinned here through the session's own event funnel.
    /// </summary>
    [Fact]
    // forge-app-sessions/R10
    public Task A_childs_turn_metrics_row_carries_the_runs_reasoning_step() => SharedUi.RunAsync(async () =>
    {
        var directory = TempDirectories.Create("forge-subagent-turn-header-");
        using var http = new HttpClient();
        var metrics = new FakeTurnMetricsStore();
        var recorder = new TurnMetricsRecorder(metrics);
        await recorder.Probed;
        SessionWorkspaceViewModel? session = null;
        try
        {
            var store = TempDirectories.Sessions(directory);
            var root = await store.CreateAsync(new SessionCreate(directory, "root"), CancellationToken.None);
            session = new SessionWorkspaceViewModel(
                root,
                runtime: null,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
                instrumentSources: new RecorderSources(recorder, metrics));

            // A completed turn: the start event names the step and the completion writes it on the turn's row.
            session.OnAgentEvent(new AgentSubAgentStarted(
                "root", "Worker-1", "Worker", "count the rows", "child-model", "worker-1-session", At,
                ProviderId: "probe", Thinking: ThinkingEffort.High));
            Pump();
            Assert.Single(session.SubAgents).Transcript.BeginTurn(At, closePrevious: true);
            session.OnAgentEvent(new AgentTurnCompleted(
                "Worker-1", new TokenUsage(10, 5), StopReason.EndTurn, TimeSpan.FromSeconds(1), At, At.AddSeconds(2), LastSeq: 3));
            Pump();

            // A failed run has no completion event: its finish event writes the row, with the step the run started with.
            session.OnAgentEvent(new AgentSubAgentStarted(
                "root", "Worker-2", "Worker", "count them again", "child-model", "worker-2-session", At,
                ProviderId: "probe", Thinking: ThinkingEffort.Low));
            Pump();
            Assert.Single(session.SubAgents, agent => agent.AgentId == "Worker-2").Transcript.BeginTurn(At, closePrevious: true);
            session.OnAgentEvent(new AgentSubAgentFinished(
                "Worker-2", SubAgentStatus.Failed, new TokenUsage(4, 1), TimeSpan.FromSeconds(1), "boom", At.AddSeconds(2), LastSeq: 5));
            Pump();
        }
        finally
        {
            session?.Dispose();
            await recorder.DisposeAsync();
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(directory);
        }

        var completed = Assert.Single(metrics.Written, row => row.SessionId == "worker-1-session");
        Assert.Equal(TurnMetricStatus.Completed, completed.Status);
        Assert.Equal(ThinkingEffort.High, completed.Effort);

        var failed = Assert.Single(metrics.Written, row => row.SessionId == "worker-2-session");
        Assert.Equal(TurnMetricStatus.Failed, failed.Status);
        Assert.Equal(ThinkingEffort.Low, failed.Effort);
    });

    private static void Pump()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>The app's sources with the turn-metrics table and its real recorder wired in; every other reading is the null object.</summary>
    private sealed class RecorderSources(TurnMetricsRecorder recorder, ITurnMetricsStore metrics) : ISessionInstrumentSources
    {
        private readonly EmptySessionInstrumentSources empty = EmptySessionInstrumentSources.Instance;

        public bool McpFailed() => empty.McpFailed();

        public event Action? McpStateChanged
        {
            add { }
            remove { }
        }

        public ModelMetadata ModelMetadata(string modelId, string? providerId = null) => empty.ModelMetadata(modelId, providerId);

        public string? PromptCacheTtl(string? providerId) => empty.PromptCacheTtl(providerId);

        public Task<SessionTurnHistory> TurnHistoryAsync(string sessionId, CancellationToken ct, int? maxTurnExclusive = null) =>
            empty.TurnHistoryAsync(sessionId, ct, maxTurnExclusive);

        public TurnMetricsRecorder? TurnMetricsRecorder => recorder;

        public ITurnMetricsStore? TurnMetrics => metrics;

        public ITurnLedgerStore? TurnLedger => null;
    }
}
