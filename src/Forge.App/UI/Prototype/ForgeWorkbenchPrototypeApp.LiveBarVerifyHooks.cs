using System.Runtime.CompilerServices;
using CushtyUI.Imaging;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Storage;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private static StampedAgentEvent BarEvent(string sessionId, AgentEvent ev) => new()
    {
        SessionId = sessionId,
        Event = ev,
        SessionOwned = true,
        Model = null,
        TurnGeneration = 0,
    };

    private PendingBackendDelta BarDelta(string sessionId, string text, bool thinking)
    {
        var delta = new PendingBackendDelta
        {
            AgentId = "root",
            IsText = !thinking,
            IsThinking = thinking,
            IsCompaction = false,
            SessionOwned = false,
            SessionId = sessionId,
            TurnGeneration = Interlocked.Read(ref _turnGeneration),
        };
        delta.Text.Append(text);
        return delta;
    }

    /// <summary>
    /// Drives the live turn's timing-block paths: a parked session keeps its buffered rows when a chatty background job
    /// reports its output, and a transcript rebuilt from the store re-attaches the turn the backend is still running.
    /// Returns an empty string on success.
    /// </summary>
    internal string RunLiveBarSelfChecksForTest()
    {
        var errors = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition)
            {
                errors.Add(message);
            }
        }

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
            true);

        // Regression: a background job's tail progress is not a row. While a session was parked behind another tab, a
        // chatty job took one buffer slot per output burst and filled the 512-slot buffer, after which every later step of
        // the still-running turn was dropped and never replayed on return.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedJobsOwner = _liveJobsOwnerSessionId;
            var savedJobs = _liveBackgroundJobs;
            var savedTurnNumber = _liveTurnNumber;
            var savedGeneration = Interlocked.Read(ref _turnGeneration);

            const string parkedId = "verify-bar-parked";
            const string parkedJobId = "shell-verify-parked";
            var parked = new SessionInfo(parkedId, TranscriptWorkspaceRoot, "Parked", DateTimeOffset.UtcNow);
            var other = new SessionInfo("verify-bar-other", TranscriptWorkspaceRoot, "Other", DateTimeOffset.UtcNow);

            _sessionEventBuffers.Remove(parkedId);
            _liveBackgroundJobsBySession.Remove(parkedId);
            _liveBackgroundJobsBySession.Remove(other.Id);
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _liveTurnNumber = 0;
            _activeLiveSession = parked;
            _isRunning = true;
            _runningLiveSessionId = parkedId;
            AdoptLiveBackgroundJobsForSession(parkedId);

            var turnGen = NextTurnGeneration();
            Interlocked.Exchange(ref _turnGeneration, turnGen);
            StartLiveTurn(parkedId, model, "parked prompt", null);
            var shellCall = new ToolCall("call_bar_shell", "shell", "{}");
            HandleLiveAgentEvent(new AgentToolStarted("root", shellCall), null);
            ProcessBackendSessionEntry(
                BarEvent(
                    parkedId,
                    new AgentBackgroundJobStarted("root", parkedJobId, "shell", "watch output", parkedId, parkedId, shellCall.Id)),
                replay: false);

            // The window parks this session behind another tab.
            CaptureActiveSessionUiState(parkedId);
            _activeLiveSession = other;
            ClearLiveSessionTranscriptState();
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            AdoptLiveBackgroundJobsForSession(other.Id);

            for (var i = 0; i < 600; i++)
            {
                ProcessBackendSessionEntry(
                    BarEvent(
                        parkedId,
                        new AgentBackgroundJobProgress("root", parkedJobId, "shell", "watch output", parkedId, parkedId, "line " + i)),
                    replay: false);
            }

            var readCall = new ToolCall("call_bar_read", "read", "{}");
            ProcessBackendSessionEntry(
                BarEvent(parkedId, new AgentToolStarted("root", readCall)),
                replay: false);
            ProcessBackendSessionEntry(
                BarEvent(parkedId, new AgentToolFinished("root", readCall, new ToolResult("read output")) { Executed = true }),
                replay: false);

            var parkedJobs = _liveBackgroundJobsBySession.TryGetValue(parkedId, out var jobs) ? jobs : [];
            var tailAfterFlood = parkedJobs.Count > 0 ? parkedJobs[0].Tail : null;

            // Returning restores the parked session's live state and replays what its buffer still holds.
            _activeLiveSession = parked;
            AdoptLiveBackgroundJobsForSession(parkedId);
            TryRestoreSessionUiState(parked);

            var stage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var readStep = stage?.Steps?.LastOrDefault(static step => string.Equals(step.Title, "read", StringComparison.Ordinal));
            Check(readStep is { IsCompleted: true },
                $"Expected the step produced behind the parked tab to be replayed after 600 job progress events [steps={stage?.Steps?.Count}]");
            Check(string.Equals(tailAfterFlood, "line 599", StringComparison.Ordinal),
                $"Expected the parked session's job list to keep the latest tail without buffering it [tail={tailAfterFlood}]");

            _sessionUiStates.Remove(parkedId);
            _sessionUiStateOrder.Remove(parkedId);
            _sessionEventBuffers.Remove(parkedId);
            _liveBackgroundJobsBySession.Remove(parkedId);
            _liveBackgroundJobsBySession.Remove(other.Id);
            _selectedBackgroundJobBySession.Remove(parkedId);
            _selectedBackgroundJobBySession.Remove(other.Id);
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
            Interlocked.Exchange(ref _turnGeneration, savedGeneration);
            _liveJobsOwnerSessionId = savedJobsOwner;
            _liveBackgroundJobs = savedJobs;
            SyncBottomJobsTab();
        }

        // Regression: a transcript rebuilt from the store while its turn still runs has no live state, and without one
        // every later event of that turn was dropped - the rest of the turn's steps and timing blocks never appeared.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var session = new SessionInfo("verify-bar-attach", TranscriptWorkspaceRoot, "Attach", DateTimeOffset.UtcNow);

            // What the mapper writes for a turn that is still running: a round header, its rows and a finished divider (the
            // in-flight turn has no metric yet, so the stored round reads as completed).
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            var replayedPrompt = new ForgeTranscriptItem
            {
                Id = "msg_42_user",
                Kind = ForgeTranscriptRowKind.UserMessage,
                Seq = 42,
                Round = 3,
                Text = "running prompt",
            };
            var replayedMeta = new ForgeTranscriptItem
            {
                Id = "meta_3",
                Kind = ForgeTranscriptRowKind.TurnMeta,
                Round = 3,
                Seq = 42,
                TurnStatus = ForgeTurnStatus.Completed,
                TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Completed),
                TurnHeaderMeta = "第 3 轮 · 10:00:00",
                HasRailBelow = true,
            };
            replayedMeta.SetRefresh(
                ForgeTranscriptRefreshKind.TurnMeta,
                new ForgeTurnMetaRefresh(false, 3, TimeSpan.FromSeconds(4), "10:00:00", 4, 2, 3, 134.0));
            var replayedStage = new ForgeTranscriptItem
            {
                Id = "stage_3_1",
                Kind = ForgeTranscriptRowKind.TurnProcess,
                Round = 3,
                Seq = 42,
                TurnStatus = ForgeTurnStatus.Completed,
            };
            var replayedDivider = new ForgeTranscriptItem
            {
                Id = "divider_3",
                Kind = ForgeTranscriptRowKind.SystemDivider,
                Round = 3,
                Seq = 42,
                TurnStatus = ForgeTurnStatus.Completed,
            };
            _transcriptItems.Add(replayedPrompt);
            _transcriptItems.Add(replayedMeta);
            _transcriptItems.Add(replayedStage);
            _transcriptItems.Add(replayedDivider);
            _transcriptRows.Reset(4);

            // The reload itself: the live state is dropped first, then the stored rows land (ApplyTranscriptRowsClean).
            ClearLiveSessionTranscriptState();
            _liveTurn = null;
            _liveTurnNumber = 3;
            _activeLiveSession = session;
            _isRunning = false;
            _runningLiveSessionId = null;
            // The backend names the round in flight: the seq of the message that opened it.
            var activeTurn = _backend?.BeginActiveTurnForTest(session.Id, userSeq: 42);

            HandleLiveAgentEvent(new AgentThinkingDelta("root", "after reload"), null);
            var attachedMetaCount = _transcriptItems.Count(static row => row.Kind == ForgeTranscriptRowKind.TurnMeta && row.Round == 3);
            var attachedStage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var attachedThinking = attachedStage?.Steps?.LastOrDefault(static step => step.Family == ForgeStepFamily.Thinking);
            Check(_liveTurn is { TurnNumber: 3, StepCount: 5, StageCount: 3, ToolCount: 3 } && ReferenceEquals(_liveTurn.MetaRow, replayedMeta),
                $"Expected the attached turn to take over the reloaded round header and count on from it (4 steps, 2 stages, 3 tools) [turn={_liveTurn?.TurnNumber}; steps={_liveTurn?.StepCount}; stages={_liveTurn?.StageCount}; tools={_liveTurn?.ToolCount}; adopted={ReferenceEquals(_liveTurn?.MetaRow, replayedMeta)}]");
            Check(_liveTurn?.Gap == TimeSpan.FromSeconds(4) && _liveTurn.TimeText == "10:00:00" &&
                  _liveTurn.StartedAt < DateTimeOffset.UtcNow - TimeSpan.FromSeconds(120),
                $"Expected the attached turn to keep the round's gap, start time and elapsed instead of restarting at zero [gap={_liveTurn?.Gap}; time={_liveTurn?.TimeText}; started={_liveTurn?.StartedAt}]");
            Check(attachedMetaCount == 1 && replayedMeta.TurnStatus == ForgeTurnStatus.Running && replayedMeta.RefreshKind == ForgeTranscriptRefreshKind.None,
                $"Expected one running round header instead of a second one [headers={attachedMetaCount}; status={replayedMeta.TurnStatus}; refresh={replayedMeta.RefreshKind}]");
            Check(_transcriptItems.All(static row => row.Kind != ForgeTranscriptRowKind.SystemDivider),
                "Expected the finished divider of the still-running round to be dropped");
            Check(!ReferenceEquals(attachedStage, replayedStage) && attachedThinking is { IsCompleted: false, TextState: ForgeStepTextState.Thinking },
                $"Expected the attached turn to append the continuing reasoning as a new stage row [steps={attachedStage?.Steps?.Count}]");
            Check(attachedStage?.Segments is [{ Family: ForgeStepFamily.Thinking }],
                $"Expected the attached turn to draw its reasoning timing block [segments={attachedStage?.Segments?.Count}]");

            activeTurn?.Dispose();

            // Nothing running: a stray root event must not invent a turn.
            _liveTurn = null;
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "stray"), null);
            Check(_liveTurn is null && _transcriptItems.Count == 0,
                $"Expected no live turn to be attached when the session has no running turn [rows={_transcriptItems.Count}]");

            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
        }

        // Regression: a page read before the running round's prompt row landed carries only the previous, finished round. The
        // attach must take the round from the backend (its seq is not in the page), never take over that finished round.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var session = new SessionInfo("verify-bar-stale-page", TranscriptWorkspaceRoot, "Stale", DateTimeOffset.UtcNow);

            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            var previousPrompt = new ForgeTranscriptItem
            {
                Id = "msg_30_user",
                Kind = ForgeTranscriptRowKind.UserMessage,
                Seq = 30,
                Round = 2,
                Text = "finished prompt",
            };
            var previousMeta = new ForgeTranscriptItem
            {
                Id = "meta_2",
                Kind = ForgeTranscriptRowKind.TurnMeta,
                Round = 2,
                Seq = 30,
                TurnStatus = ForgeTurnStatus.Completed,
                TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Completed),
                TurnHeaderMeta = "第 2 轮 · 09:00:00",
            };
            previousMeta.SetRefresh(
                ForgeTranscriptRefreshKind.TurnMeta,
                new ForgeTurnMetaRefresh(false, 2, null, "09:00:00", 2, 1, 1, 60.0));
            var previousDivider = new ForgeTranscriptItem
            {
                Id = "divider_2",
                Kind = ForgeTranscriptRowKind.SystemDivider,
                Round = 2,
                Seq = 30,
                TurnStatus = ForgeTurnStatus.Completed,
            };
            _transcriptItems.Add(previousPrompt);
            _transcriptItems.Add(previousMeta);
            _transcriptItems.Add(previousDivider);
            _transcriptRows.Reset(3);

            ClearLiveSessionTranscriptState();
            _liveTurn = null;
            _liveTurnNumber = 2;
            _activeLiveSession = session;
            _isRunning = false;
            _runningLiveSessionId = null;
            var activeTurn = _backend?.BeginActiveTurnForTest(session.Id, userSeq: 77);

            HandleLiveAgentEvent(new AgentThinkingDelta("root", "third round"), null);
            Check(!ReferenceEquals(_liveTurn?.MetaRow, previousMeta) && previousMeta.TurnStatus == ForgeTurnStatus.Completed &&
                  previousMeta.RefreshKind == ForgeTranscriptRefreshKind.TurnMeta,
                $"Expected the finished round's header to stay finished and unowned [owned={ReferenceEquals(_liveTurn?.MetaRow, previousMeta)}; status={previousMeta.TurnStatus}; refresh={previousMeta.RefreshKind}]");
            Check(_transcriptItems.Any(static row => row.Kind == ForgeTranscriptRowKind.SystemDivider && row.Round == 2),
                "Expected the finished round's divider to stay in the transcript");
            Check(_liveTurn is { TurnNumber: 3 } &&
                  _transcriptItems.Any(static row => row.Kind == ForgeTranscriptRowKind.TurnMeta && row.Round == 3 && row.TurnStatus == ForgeTurnStatus.Running),
                $"Expected a fresh running header for the round the backend names [turn={_liveTurn?.TurnNumber}]");

            activeTurn?.Dispose();
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
        }

        // The background marker survives the store: a replayed turn draws that call as a fixed job segment.
        {
            var at = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
            var messages = new List<StoredMessage>
            {
                new(1, ChatMessage.User("background prompt"), null, at),
                new(
                    2,
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("call_bg_1", "shell", "{\"command\":\"watch\"}")]),
                    null,
                    at.AddSeconds(1)),
                new(
                    3,
                    new ChatMessage(
                        MessageRole.Tool,
                        [new ToolResultBlock("call_bg_1", [new TextBlock("started")], IsError: false)]),
                    null,
                    at.AddSeconds(2)),
            };
            var steps = new List<TurnStepRecord>
            {
                new(TurnStepKind.Tool, "shell", "call_bg_1", 0, 500, TurnStepStatus.Ok, 1) { Background = true },
            };
            var metrics = new List<TurnMetric>
            {
                new(
                    "bg-session",
                    3,
                    at,
                    at.AddSeconds(2),
                    TurnMetricStatus.Completed,
                    Provider: "openai",
                    Model: "gpt-5.4",
                    InputTokens: 1,
                    OutputTokens: 1,
                    ToolCalls: 1,
                    StreamElapsed: TimeSpan.FromSeconds(1),
                    LastSeq: 3,
                    StepsJson: TurnStepsJson.Encode(steps)),
            };
            var rows = ForgeTranscriptMapper.MapMessages(messages, turnMetrics: metrics);
            var replayStage = rows.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var replayStep = replayStage?.Steps?.FirstOrDefault(static step => step.Id == "call_bg_1");
            ForgeDurationSegment? replaySegment = replayStage?.Segments is { Count: > 0 } segments ? segments[0] : null;
            Check(replayStep is { IsBackgroundJob: true } && replaySegment is { IsFixed: true },
                $"Expected the stored background marker to replay as a fixed job segment [step={replayStep?.IsBackgroundJob}; fixed={replaySegment?.IsFixed}]");
            var decoded = TurnStepsJson.Decode(TurnStepsJson.Encode(steps));
            Check(decoded.Count == 1 && decoded[0].Background,
                $"Expected the stored step text to keep the background marker [count={decoded.Count}; background={(decoded.Count == 1 ? decoded[0].Background : (bool?)null)}]");

            // A tracked background job leaves the same marker for the replay.
            var tracker = new ForgeTurnStepTracker(DateTimeOffset.UtcNow.AddSeconds(-2));
            var backgroundCall = new ToolCall("call_bg_2", "shell", "{}");
            tracker.Observe(new AgentToolStarted("root", backgroundCall));
            tracker.Observe(new AgentBackgroundJobStarted("root", "shell-bg-2", "shell", "watch", "s", "s", backgroundCall.Id));
            tracker.Observe(new AgentToolFinished("root", backgroundCall, new ToolResult("started")));
            var tracked = TurnStepsJson.Decode(tracker.Finish(DateTimeOffset.UtcNow).StepsJson);
            Check(tracked.Count == 1 && tracked[0].Background,
                $"Expected a tracked background call to record its background marker [steps={tracked.Count}; background={(tracked.Count == 1 ? tracked[0].Background : (bool?)null)}]");
        }

        // The job segment's colour is its own: no step family uses it, in either theme.
        {
            var collisions = new List<string>();
            foreach (var dark in new[] { false, true })
            {
                var job = ForgePalette.GetBackgroundJobColors(dark);
                foreach (var family in Enum.GetValues<ForgeStepFamily>())
                {
                    var familyColors = ForgePalette.GetSegmentColors(family, dark);
                    if (familyColors.Fill == job.Fill || familyColors.Edge == job.Edge)
                    {
                        collisions.Add($"{family}/dark={dark}");
                    }
                }
            }

            Check(collisions.Count == 0,
                $"Expected the background job colour to differ from every step family [{string.Join(",", collisions)}]");

            // The bar actually picks those colours for a job segment and the family's for a plain one.
            var palette = ForgePalette.Dark;
            var jobSegment = new ForgeDurationSegment(ForgeStepFamily.Execute, "shell", 1f, "1s", IsFixed: true);
            var plainSegment = new ForgeDurationSegment(ForgeStepFamily.Execute, "shell", 1f, "1s");
            Check(ForgeTranscript.SegmentColors(palette, jobSegment) == palette.GetBackgroundJobColorsForTheme() &&
                  ForgeTranscript.SegmentColors(palette, plainSegment) == palette.GetSegmentColorsForTheme(ForgeStepFamily.Execute),
                "Expected the bar to colour a fixed background job segment with the job colours and a plain segment with its family's");
        }
        // Regression: an overflowed parked buffer leaves the session with no cached transcript, so opening it again loads
        // the turn from the store - also while that turn still runs, where the reload used to be skipped.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;

            const string overflowId = "verify-bar-overflow";
            const string overflowOtherId = "verify-bar-overflow-other";
            var overflow = new SessionInfo(overflowId, TranscriptWorkspaceRoot, "Overflow", DateTimeOffset.UtcNow);
            var overflowOther = new SessionInfo(overflowOtherId, TranscriptWorkspaceRoot, "Other", DateTimeOffset.UtcNow);
            _sessionUiStates.Remove(overflowId);
            _sessionUiStateOrder.Remove(overflowId);
            _sessionEventBuffers.Remove(overflowId);
            _overflowReloadPending.Remove(overflowId);
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _activeLiveSession = overflow;
            // The snapshot has to carry the running turn, otherwise the replay below would run with the turn idle and could
            // never catch a reload that is skipped for running turns.
            _isRunning = true;
            _runningLiveSessionId = overflowId;
            CaptureActiveSessionUiState(overflowId);

            // Parked behind another tab while its turn keeps running: more events arrive than the buffer holds.
            _activeLiveSession = overflowOther;
            _isRunning = false;
            _runningLiveSessionId = null;
            ClearLiveSessionTranscriptState();
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            for (var i = 0; i < 520; i++)
            {
                ProcessBackendSessionEntry(BarEvent(overflowId, new AgentUserMessagePersisted("root", i + 1)), replay: false);
            }

            _activeLiveSession = overflow;
            TryRestoreSessionUiState(overflow);
            Check(_isRunning, "Expected the restored snapshot to report the parked turn as still running");
            // Leaving again before the queued reload ran: the truncated copy must not be cached, so the next visit loads
            // the turn from the store.
            CaptureActiveSessionUiState(overflowId);

            Check(!TryRestoreSessionUiState(overflow),
                "Expected an overflowed parked buffer to leave the session without a cached transcript so the next visit loads from the store");

            _sessionUiStates.Remove(overflowId);
            _sessionUiStateOrder.Remove(overflowId);
            _sessionEventBuffers.Remove(overflowId);
            _overflowReloadPending.Remove(overflowId);
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
        }

        // Regression: one reasoning stretch is one timing block. A notice arriving while reasoning streams, and a blank text
        // chunk (ACP agents send "\n\n" between content blocks), used to end the stretch and open a second reasoning block.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var session = new SessionInfo("verify-bar-stretch", TranscriptWorkspaceRoot, "Stretch", DateTimeOffset.UtcNow);
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _liveTurnNumber = 0;
            _activeLiveSession = session;
            _isRunning = true;
            _runningLiveSessionId = session.Id;
            StartLiveTurn(session.Id, model, "thinking prompt", null);

            HandleLiveAgentEvent(new AgentThinkingDelta("root", "first part "), null);
            HandleLiveAgentEvent(new AgentNotice("root", "provider notice"), null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "\n\n"), null);
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "second part"), null);
            var stages = _transcriptItems.Count(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var stretchStage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var thinkingSteps = stretchStage?.Steps?.Count(static step => step.Family == ForgeStepFamily.Thinking) ?? 0;
            var thinkingStep = stretchStage?.Steps?.LastOrDefault(static step => step.Family == ForgeStepFamily.Thinking);
            Check(stages == 1 && thinkingSteps == 1 && thinkingStep is { IsCompleted: false } &&
                  stretchStage?.Segments is [{ Family: ForgeStepFamily.Thinking }],
                $"Expected one reasoning stretch to stay one step and one timing block across a notice and a blank chunk [stages={stages}; thinking={thinkingSteps}; segments={stretchStage?.Segments?.Count}]");
            Check(!_transcriptItems.Any(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse),
                "Expected a blank text chunk to open no response row");

            // The held blank chunk leads the answer that follows it instead of being dropped.
            StartLiveTurn(session.Id, model, "prefix prompt", null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "\n\n"), null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "answer"), null);
            var prefixed = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse);
            Check(string.Equals(prefixed?.Text, "\n\nanswer", StringComparison.Ordinal),
                $"Expected the answer to keep the blank chunk it started with [text={prefixed?.Text}]");

            // The recorded steps of a reopened turn group the same way.
            var tracker = new ForgeTurnStepTracker(DateTimeOffset.UtcNow.AddSeconds(-1));
            tracker.Observe(new AgentThinkingDelta("root", "a"));
            tracker.Observe(new AgentNotice("root", "provider notice"));
            tracker.Observe(new AgentTextDelta("root", "\n\n"));
            tracker.Observe(new AgentThinkingDelta("root", "b"));
            var recorded = TurnStepsJson.Decode(tracker.Finish(DateTimeOffset.UtcNow).StepsJson);
            Check(recorded.Count == 1 && recorded[0].Kind == TurnStepKind.Thinking,
                $"Expected the recorded steps to keep one reasoning step across a notice and a blank chunk [steps={recorded.Count}]");

            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
        }

        // Regression: a sub-agent row rebuilt from storage carries the scheduler's agent id for a run still in flight (so the
        // finish reaching the window retires it), reads 已中断 when the process cut its child off mid-turn, and drops that mark
        // the moment a resumed run takes the row over.
        {
            var savedActiveSession = _activeLiveSession;
            var savedSubAgents = _liveSubAgentList.ToList();
            var savedById = new Dictionary<string, ForgeLiveSubAgent>(_liveSubAgentsById, StringComparer.Ordinal);
            var savedOrphans = new Dictionary<string, AgentSubAgentFinished>(_orphanChildFinishes, StringComparer.Ordinal);
            _liveSubAgentList.Clear();
            _liveSubAgentsById.Clear();
            _orphanChildFinishes.Clear();
            var session = new SessionInfo("verify-bar-subagent", TranscriptWorkspaceRoot, "SubAgent", DateTimeOffset.UtcNow);
            _activeLiveSession = session;

            ForgeLiveSubAgent Restored(string agentId, string childId, SubAgentStatus status) => new()
            {
                ParentSessionId = session.Id,
                ParentSessionTitle = session.Title,
                AgentId = agentId,
                ParentAgentId = "root",
                ChildSessionId = childId,
                Kind = "Reviewer",
                Task = "review",
                LastTask = "review",
                Model = "verify-model",
                BottomTabId = "btab_sub_" + agentId,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                Status = status,
                StatusNote = string.Empty,
                FromStoredRow = true,
                HistoryLoaded = true,
            };

            var running = Restored("Reviewer-verify-running", "child-verify-running", SubAgentStatus.Running);
            AddRestoredSubAgent(running);
            HandleLiveAgentEvent(
                new AgentSubAgentFinished("Reviewer-verify-running", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromSeconds(2), null, DateTimeOffset.UtcNow, 0),
                null);
            Check(running.Status == SubAgentStatus.Completed && running.FinishedAt is not null,
                $"Expected a restored running row to retire on the finish event [status={running.Status}; finished={running.FinishedAt}]");

            // A finish that landed before its row existed is applied when the row is added, not dropped.
            HandleLiveAgentEvent(
                new AgentSubAgentFinished("Reviewer-verify-late", SubAgentStatus.Failed, TokenUsage.Empty, TimeSpan.FromSeconds(1), "boom", DateTimeOffset.UtcNow, 0),
                null);
            var late = Restored("Reviewer-verify-late", "child-verify-late", SubAgentStatus.Running);
            AddRestoredSubAgent(late);
            Check(late.Status == SubAgentStatus.Failed && late.Error == "boom",
                $"Expected a finish that arrived before its row to be applied on add [status={late.Status}; error={late.Error}]");

            var interrupted = Restored("Reviewer-verify-interrupted", "child-verify-interrupted", SubAgentStatus.Stopped);
            interrupted.Interrupted = true;
            interrupted.IsReadOnly = true;
            interrupted.FinishedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
            AddRestoredSubAgent(interrupted);
            Check(interrupted.StatusText == Loc.Instance["subagent.interrupted"],
                $"Expected an interrupted restored row to read 已中断 [text={interrupted.StatusText}]");
            HandleLiveAgentEvent(
                new AgentSubAgentStarted("root", "Reviewer-verify-interrupted", "Reviewer", "review again", "verify-model", "child-verify-interrupted", DateTimeOffset.UtcNow),
                null);
            Check(!interrupted.Interrupted && interrupted.Status == SubAgentStatus.Queued &&
                  interrupted.StatusText == Loc.Instance["subagent.queued"],
                $"Expected a resumed row to drop the interrupted mark [interrupted={interrupted.Interrupted}; status={interrupted.Status}; text={interrupted.StatusText}]");

            _liveSubAgentList.Clear();
            _liveSubAgentList.AddRange(savedSubAgents);
            _liveSubAgentsById.Clear();
            foreach (var pair in savedById)
            {
                _liveSubAgentsById[pair.Key] = pair.Value;
            }

            _orphanChildFinishes.Clear();
            foreach (var pair in savedOrphans)
            {
                _orphanChildFinishes[pair.Key] = pair.Value;
            }

            _activeLiveSession = savedActiveSession;
        }

        // Regression: a rewind refuses while a sub-agent is still running instead of stopping it on its own - only the
        // sub-agent's own stop button may stop it. Only the running-row half of the guard is exercised here: the fabricated
        // session has no host in the headless app, so the backend's HasLiveSubAgents reads false.
        {
            var savedActiveSession = _activeLiveSession;
            var savedStatus = _statusMessage;
            var savedSubAgents = _liveSubAgentList.ToList();
            var savedTranscriptItems = _transcriptItems;
            var savedTranscriptRows = _transcriptRows;
            _liveSubAgentList.Clear();
            var session = new SessionInfo("verify-stop-session", TranscriptWorkspaceRoot, "Stop", DateTimeOffset.UtcNow);
            _activeLiveSession = session;
            _liveSubAgentList.Add(new ForgeLiveSubAgent
            {
                ParentSessionId = session.Id,
                ParentSessionTitle = session.Title,
                AgentId = "Reviewer-verify-stop",
                ParentAgentId = "root",
                ChildSessionId = "child-verify-stop",
                Kind = "Reviewer",
                Task = "review",
                LastTask = "review",
                Model = "verify-model",
                BottomTabId = "btab_sub_Reviewer-verify-stop",
                StartedAt = DateTimeOffset.UtcNow,
                Status = SubAgentStatus.Running,
                StatusNote = string.Empty,
                FromStoredRow = true,
                HistoryLoaded = true,
            });
            _transcriptItems = new ForgeVirtualTranscriptList();
            _transcriptRows = new ListRows(estimate: 76f, capacity: 256);
            _transcriptItems.Add(new ForgeTranscriptItem
            {
                Id = "msg_verify_stop_user",
                Kind = ForgeTranscriptRowKind.UserMessage,
                Seq = 5,
                Round = 1,
                Text = "rewind target",
            });
            _transcriptRows.Reset(1);
            BeginRevertToUserRow(0);
            Check(_statusMessage == Loc.Instance["session.message.revertSubagentRunning"] && !_revertOperationRunning &&
                  string.Equals(_activeLiveSession?.Id, session.Id, StringComparison.Ordinal),
                $"Expected a rewind to refuse while a sub-agent runs [status={_statusMessage}; revert={_revertOperationRunning}]");

            _transcriptItems = savedTranscriptItems;
            _transcriptRows = savedTranscriptRows;
            _liveSubAgentList.Clear();
            _liveSubAgentList.AddRange(savedSubAgents);
            _statusMessage = savedStatus;
            _activeLiveSession = savedActiveSession;
        }

        return string.Join(" | ", errors);
    }

    private static readonly DateTimeOffset FixedMemoryTestTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal (WeakReference TurnWeak, ForgeTranscriptItem MetaRow, int ArgsAfterStart, int ArgsAfterPersist, bool NeedsStoreLoadAfterPersist, string TargetSummary)
        RunAndFinalizeLiveTurnForTest(ForgeConfiguredModel model, string workspaceDir)
    {
        var session = new SessionInfo("live-turn-mem", workspaceDir, "Mem", FixedMemoryTestTimestamp);
        _activeLiveSession = session;
        StartLiveTurn(session.Id, model, "write notes", null, null, null, null);

        var turn = _liveTurn!;
        var turnWeak = new WeakReference(turn);
        var metaRow = turn.MetaRow!;
        var argsJson = "{\"path\":\"notes.txt\",\"content\":\"" + new string('A', 64 * 1024) + "\"}";
        var call = new ToolCall("tc1", "write", argsJson);

        HandleLiveAgentEvent(new AgentAssistantPersisted("root", 2, 0), session.Id);
        HandleLiveAgentEvent(new AgentToolStarted("root", call) { MessageSeq = 2 }, session.Id);

        var stepItem = turn.AllSteps[0].Item;
        var argsAfterStart = stepItem.ArgumentsText?.Length ?? 0;

        HandleLiveAgentEvent(new AgentToolFinished("root", call, new ToolResult(new string('B', 32 * 1024), false)), session.Id);
        HandleLiveAgentEvent(new AgentToolPersisted("root", "tc1", 3), session.Id);

        var argsAfterPersist = stepItem.ArgumentsText?.Length ?? 0;
        var needsLoad = stepItem.NeedsStoreLoad;
        var summary = stepItem.TargetSummary;

        FinalizeLiveTurn(turn, ForgeTurnStatus.Completed, "done", null, null);
        return (turnWeak, metaRow, argsAfterStart, argsAfterPersist, needsLoad, summary);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal (ImageSource ComposerThumb, ImageSource RowImage) ExerciseAttachmentImageLifecycleForTest(byte[] pngBytes)
    {
        var composerThumb = ImageSource.FromEncoded(pngBytes);
        _attachments.Add(new ForgeComposerAttachment(
            "a1", "x.png", "Image", ForgeIcons.Image, IsImage: true,
            Thumbnail: composerThumb,
            Caption: "10 B", Tooltip: "x.png",
            Block: new ImageBlock("image/png", Convert.ToBase64String(pngBytes)),
            MediaType: "image/png"));
        TakeComposerAttachments(keepThumbnails: false);

        var imgAtt = new ForgeMessageAttachment
        {
            Id = "row-img",
            IsImage = true,
            Name = "x.png",
            MediaType = "image/png",
            Base64Data = Convert.ToBase64String(pngBytes),
        };
        var rowImage = imgAtt.GetImage()!;
        ApplyTranscriptRowsClean(
            [new ForgeTranscriptItem { Id = "u1", Kind = ForgeTranscriptRowKind.UserMessage, Text = "hi", Attachments = [imgAtt] }],
            null,
            false,
            false);
        ApplyTranscriptRowsClean([], null, false, false);
        return (composerThumb, rowImage);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal (bool Overflowed, int EntryCount, long TotalEventBytes, bool ParkedStateKept)
        ExerciseParkedBufferOverflowForTest(ForgeConfiguredModel model, string workspaceDir)
    {
        var parked = new SessionInfo("parked-overflow", workspaceDir, "Parked", FixedMemoryTestTimestamp);
        var other = new SessionInfo("other-active", workspaceDir, "Other", FixedMemoryTestTimestamp);
        _activeLiveSession = parked;
        CaptureActiveSessionUiState(parked.Id);
        _activeLiveSession = other;

        var largePayload = new string('X', 600 * 1024);
        for (var i = 0; i < 6; i++)
        {
            var ev = new AgentToolFinished("root", new ToolCall($"c{i}", "shell", "{}"), new ToolResult(largePayload, false));
            var stamped = new StampedAgentEvent
            {
                SessionId = parked.Id,
                Event = ev,
                SessionOwned = true,
                Model = model,
                TurnGeneration = 0,
            };
            ProcessBackendSessionEntry(stamped, replay: false);
        }

        var buffer = _sessionEventBuffers[parked.Id];
        return (buffer.Overflowed, buffer.Entries.Count, buffer.TotalEventBytes, _sessionUiStates.ContainsKey(parked.Id));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal ForgeMessageAttachment RunLiveToolImagePersistForTest(ForgeConfiguredModel model, string workspaceDir, byte[] pngBytes)
    {
        var session = new SessionInfo("live-tool-img-mem", workspaceDir, "ImgMem", FixedMemoryTestTimestamp);
        _activeLiveSession = session;
        StartLiveTurn(session.Id, model, "capture", null, null, null, null);
        var turn = _liveTurn!;
        var call = new ToolCall("tc-img", "view", "{}");
        var imgBlock = new ImageBlock("image/png", Convert.ToBase64String(pngBytes)) { Name = "shot.png" };

        HandleLiveAgentEvent(new AgentToolStarted("root", call), session.Id);
        HandleLiveAgentEvent(new AgentToolFinished("root", call, new ToolResult("ok", false) { Blocks = [imgBlock] }), session.Id);
        var image = turn.AllSteps[0].Item.Images![0];
        _ = image.GetImage();
        HandleLiveAgentEvent(new AgentToolPersisted("root", "tc-img", 42), session.Id);
        FinalizeLiveTurn(turn, ForgeTurnStatus.Completed, "done", null, null);
        return image;
    }
}
