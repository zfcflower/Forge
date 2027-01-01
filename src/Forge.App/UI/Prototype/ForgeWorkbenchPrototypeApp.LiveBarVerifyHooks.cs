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
            true);

        // Regression: a session parked behind another tab keeps its own view, so a chatty background job behind another tab
        // neither buries the step produced during it nor loses the rest of the turn: the job's tail lands on its own job
        // list and the turn keeps drawing into the parked session's rows.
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

            // Returning restores the parked session's live state, including everything that arrived while it was parked.
            _activeLiveSession = parked;
            AdoptLiveBackgroundJobsForSession(parkedId);
            TryRestoreSessionUiState(parked);

            var stage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var readStep = stage?.Steps?.LastOrDefault(static step => string.Equals(step.Title, "read", StringComparison.Ordinal));
            Check(readStep is { IsCompleted: true },
                $"Expected the step produced behind the parked tab to be in that session's view after 600 job progress events [steps={stage?.Steps?.Count}]");
            Check(string.Equals(tailAfterFlood, "line 599", StringComparison.Ordinal),
                $"Expected the parked session's job list to keep the latest tail [tail={tailAfterFlood}]");

            // The call that started the job keeps its step row but has no segment: the bar draws the read step alone and
            // names the step it draws, so the bar's positions are not step indices.
            var barSegments = stage?.Segments;
            var shellStep = stage?.Steps?.FirstOrDefault(static step => step.Title == "shell");
            Check(shellStep is { BackgroundJob: not null } &&
                  barSegments is { Count: 1 } &&
                  barSegments[0].StepIndex == 1 &&
                  barSegments[0].Family == ForgeStepFamily.Files,
                $"Expected the bar to draw only the step after the background job's call, naming it [jobStep={shellStep?.BackgroundJob is not null}; segments={barSegments?.Count}; stepIndex={(barSegments is { Count: > 0 } firstBarSegment ? firstBarSegment[0].StepIndex : -1)}; family={(barSegments is { Count: > 0 } namedBarSegment ? namedBarSegment[0].Family : ForgeStepFamily.Execute)}]");

            _sessionUiStates.Remove(parkedId);
            _sessionUiStateOrder.Remove(parkedId);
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

        // Regression: a round opened by a synthetic notice (a resume after a restart, a receipt) is replayed as a standalone
        // notice row without a round of its own, with the round opened by the output after it - while the backend's turn
        // number counts checkpoints. The attach used to label its header with that checkpoint number when the notice row
        // carried no round, colliding with the finished round before it and leaving two headers with one round number.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var session = new SessionInfo("verify-bar-notice-round", TranscriptWorkspaceRoot, "NoticeRound", DateTimeOffset.UtcNow);

            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            var firstRoundMeta = new ForgeTranscriptItem
            {
                Id = "meta_1",
                Kind = ForgeTranscriptRowKind.TurnMeta,
                Round = 1,
                Seq = 10,
                TurnStatus = ForgeTurnStatus.Completed,
                TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Completed),
                TurnHeaderMeta = "第 1 轮 · 10:00:00",
            };
            firstRoundMeta.SetRefresh(
                ForgeTranscriptRefreshKind.TurnMeta,
                new ForgeTurnMetaRefresh(false, 1, null, "10:00:00", 3, 1, 2, 0.3));
            var notice = new ForgeTranscriptItem
            {
                Id = "msg_30_notice",
                Kind = ForgeTranscriptRowKind.SyntheticNotice,
                Seq = 30,
                Round = 0,
                Text = "The previous run was interrupted because the application closed or crashed.",
            };
            var secondRoundMeta = new ForgeTranscriptItem
            {
                Id = "meta_2",
                Kind = ForgeTranscriptRowKind.TurnMeta,
                Round = 2,
                Seq = 31,
                TurnStatus = ForgeTurnStatus.Completed,
                TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Completed),
                TurnHeaderMeta = "第 2 轮 · 10:00:09",
            };
            secondRoundMeta.SetRefresh(
                ForgeTranscriptRefreshKind.TurnMeta,
                new ForgeTurnMetaRefresh(false, 2, null, "10:00:09", 1, 1, 1, 1.0));
            var secondRoundStage = new ForgeTranscriptItem
            {
                Id = "stage_2_1",
                Kind = ForgeTranscriptRowKind.TurnProcess,
                Seq = 31,
                Round = 0,
                TurnStatus = ForgeTurnStatus.Completed,
            };
            _transcriptItems.Add(firstRoundMeta);
            _transcriptItems.Add(notice);
            _transcriptItems.Add(secondRoundMeta);
            _transcriptItems.Add(secondRoundStage);
            _transcriptRows.Reset(4);

            ClearLiveSessionTranscriptState();
            _liveTurn = null;
            _liveTurnNumber = 2;
            _activeLiveSession = session;
            _isRunning = false;
            _runningLiveSessionId = null;
            var noticeTurn = _backend?.BeginActiveTurnForTest(session.Id, userSeq: 30);
            var noticeStartedAt = DateTimeOffset.UtcNow.AddSeconds(-3);
            // The checkpoint counter is one behind the transcript's rounds here: the crashed turn took a checkpoint without
            // the transcript ever giving it a round of its own.
            _backend?.AttachLiveTurnForTest(session.Id, turnNumber: 1, noticeStartedAt, new ForgeTurnStepTracker(noticeStartedAt));

            AttachBackendLiveState(session);
            var noticeHeaders = _transcriptItems.Count(static row => row.Kind == ForgeTranscriptRowKind.TurnMeta);
            Check(_liveTurn is { TurnNumber: 2 } && ReferenceEquals(_liveTurn?.MetaRow, secondRoundMeta),
                $"Expected the attached turn to take over the round the replay opened for it, not the backend's checkpoint number [turn={_liveTurn?.TurnNumber}; adopted={ReferenceEquals(_liveTurn?.MetaRow, secondRoundMeta)}]");
            Check(noticeHeaders == 2 && secondRoundMeta.TurnStatus == ForgeTurnStatus.Running &&
                  firstRoundMeta.TurnStatus == ForgeTurnStatus.Completed,
                $"Expected one header per round with the finished round left alone [headers={noticeHeaders}; running={secondRoundMeta.TurnStatus}; first={firstRoundMeta.TurnStatus}]");

            noticeTurn?.Dispose();

            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
        }

        // Regression: a view read back from the store knows no round of its own, so the first event of the round still
        // running names it. Reading such a view as knowing the previous round's number dropped every later event of the
        // running turn: its remaining steps and its answer never appeared, and the round finished without ever being drawn.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var savedGeneration = Interlocked.Read(ref _turnGeneration);
            const string reloadedId = "verify-bar-reloaded";
            var session = new SessionInfo(reloadedId, TranscriptWorkspaceRoot, "Reloaded", DateTimeOffset.UtcNow);

            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _liveTurnNumber = 0;
            _activeLiveSession = session;
            _isRunning = true;
            _runningLiveSessionId = reloadedId;
            Interlocked.Exchange(ref _turnGeneration, 0);
            var reloadedTurn = _backend?.BeginActiveTurnForTest(session.Id, userSeq: 42);

            ProcessBackendSessionEntry(
                new StampedAgentEvent
                {
                    SessionId = reloadedId,
                    Event = new AgentThinkingDelta("root", "first event after the reload"),
                    SessionOwned = false,
                    Model = null,
                    TurnGeneration = 7,
                },
                replay: false);
            var adoptedGeneration = Interlocked.Read(ref _turnGeneration);
            var reloadedStage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var reloadedSteps = reloadedStage?.Steps?.Count ?? 0;
            Check(adoptedGeneration == 7 && _liveTurn is not null && reloadedSteps == 1,
                $"Expected the first event of the running round to name it after a store reload [generation={adoptedGeneration}; turn={_liveTurn is not null}; steps={reloadedSteps}]");

            ProcessBackendSessionEntry(
                new StampedAgentEvent
                {
                    SessionId = reloadedId,
                    Event = new AgentToolStarted("root", new ToolCall("call_stale_round", "shell", "{}")),
                    SessionOwned = false,
                    Model = null,
                    TurnGeneration = 6,
                },
                replay: false);
            var stepsAfterStale = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess)?.Steps?.Count ?? 0;
            var generationAfterStale = Interlocked.Read(ref _turnGeneration);
            Check(adoptedGeneration == 7 && generationAfterStale == 7 && stepsAfterStale == 1,
                $"Expected the round that is genuinely older to stay dropped [generation={generationAfterStale}; steps={stepsAfterStale}]");

            reloadedTurn?.Dispose();
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
            Interlocked.Exchange(ref _turnGeneration, savedGeneration);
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

        // The background marker survives the store: a replayed turn keeps that call's step row and draws no bar segment.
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
            Check(replayStep is { IsBackgroundJob: true } && replayStage?.Segments is { Count: 0 },
                $"Expected the stored background marker to keep its step row and give the bar no segment [step={replayStep?.IsBackgroundJob}; segments={replayStage?.Segments?.Count}]");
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

        // Regression: a thought chunk the agent interleaved into a streaming answer (ACP agents send agent_thought_chunk
        // between agent_message_chunks) cut the answer into a narration row and a second row with a stage card between
        // them. The answer stays one row and the reasoning joins the card above it; only a real step after the text cuts
        // the answer into narration plus a new card.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var session = new SessionInfo("verify-bar-interleaved", TranscriptWorkspaceRoot, "Interleaved", DateTimeOffset.UtcNow);
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _liveTurnNumber = 0;
            _activeLiveSession = session;
            _isRunning = true;
            _runningLiveSessionId = session.Id;

            int RowIndex(ForgeTranscriptItem? item)
            {
                if (item is null)
                {
                    return -1;
                }

                for (var i = 0; i < _transcriptItems.Count; i++)
                {
                    if (ReferenceEquals(_transcriptItems[i], item))
                    {
                        return i;
                    }
                }

                return -1;
            }

            StartLiveTurn(session.Id, model, "dispatch the review", null);
            var spawn = new ToolCall("call_interleaved_spawn", "spawn_agent", "{}");
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "first thought"), null);
            HandleLiveAgentEvent(new AgentToolStarted("root", spawn), null);
            HandleLiveAgentEvent(new AgentToolFinished("root", spawn, new ToolResult("review started")) { Executed = true }, null);
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "second thought"), null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "评审已派出"), null);
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "interleaved thought"), null);
            var midAnswerStages = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
            var midAnswerAnswer = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse);
            Check(midAnswerStages.Count == 1 && midAnswerAnswer is { IsStreaming: true } &&
                  RowIndex(midAnswerStages[0]) < RowIndex(midAnswerAnswer) &&
                  midAnswerStages[0].Steps?.Count == 4 &&
                  midAnswerStages[0].Steps!.Count(static step => step.Family == ForgeStepFamily.Thinking) == 3,
                $"Expected an interleaved thought chunk to join the card above the streaming answer [stages={midAnswerStages.Count}; steps={midAnswerStages.FirstOrDefault()?.Steps?.Count}; answerIdx={RowIndex(midAnswerAnswer)}]");
            HandleLiveAgentEvent(new AgentTextDelta("root", "，正在后台审核本会话的全部改动；"), null);
            HandleLiveAgentEvent(new AgentTurnCompleted("root", new TokenUsage(100, 20, 0, 0, 0), StopReason.EndTurn,
                TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow.AddSeconds(-2), DateTimeOffset.UtcNow, 0), null);
            var interleavedAnswers = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse).ToList();
            var interleavedStages = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
            Check(interleavedAnswers.Count == 1 &&
                  string.Equals(interleavedAnswers[0].Text, "评审已派出，正在后台审核本会话的全部改动；", StringComparison.Ordinal) &&
                  string.IsNullOrEmpty(interleavedAnswers[0].NarrationBadge) &&
                  interleavedStages.Count == 1 && RowIndex(interleavedStages[0]) < RowIndex(interleavedAnswers[0]),
                $"Expected the interrupted answer to stay one final row under its one card [answers={interleavedAnswers.Count}; text={interleavedAnswers.FirstOrDefault()?.Text}; badge={interleavedAnswers.FirstOrDefault()?.NarrationBadge}; stages={interleavedStages.Count}]");
            Check(_liveTurn is null, "Expected the interleaved turn to close its live state");

            // A tool call after the narration text still seals the text as narration and draws the next card below it.
            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            StartLiveTurn(session.Id, model, "narration prompt", null);
            var followUp = new ToolCall("call_interleaved_read", "read", "{\"path\":\"a.txt\"}");
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "plan"), null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "先查一下"), null);
            HandleLiveAgentEvent(new AgentToolStarted("root", followUp), null);
            HandleLiveAgentEvent(new AgentToolFinished("root", followUp, new ToolResult("file body")) { Executed = true }, null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "最终答案"), null);
            HandleLiveAgentEvent(new AgentTurnCompleted("root", new TokenUsage(100, 20, 0, 0, 0), StopReason.EndTurn,
                TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow.AddSeconds(-2), DateTimeOffset.UtcNow, 0), null);
            var narrationStages = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
            var narrationAnswers = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse).ToList();
            Check(narrationStages.Count == 2 && narrationAnswers.Count == 2 &&
                  RowIndex(narrationStages[0]) < RowIndex(narrationAnswers[0]) &&
                  RowIndex(narrationAnswers[0]) < RowIndex(narrationStages[1]) &&
                  RowIndex(narrationStages[1]) < RowIndex(narrationAnswers[1]) &&
                  !string.IsNullOrEmpty(narrationAnswers[0].NarrationBadge) &&
                  string.IsNullOrEmpty(narrationAnswers[1].NarrationBadge) &&
                  string.Equals(narrationAnswers[0].Text, "先查一下", StringComparison.Ordinal) &&
                  string.Equals(narrationAnswers[1].Text, "最终答案", StringComparison.Ordinal),
                $"Expected a tool call after the narration text to cut narration and the next card [stages={narrationStages.Count}; answers={narrationAnswers.Count}; badges={string.Join(",", narrationAnswers.Select(static row => row.NarrationBadge))}]");

            // The recorded steps of a reopened turn cut the stages the same way.
            var tracker = new ForgeTurnStepTracker(DateTimeOffset.UtcNow.AddSeconds(-1));
            tracker.Observe(new AgentThinkingDelta("root", "first thought"));
            tracker.Observe(new AgentToolStarted("root", spawn));
            tracker.Observe(new AgentThinkingDelta("root", "second thought"));
            tracker.Observe(new AgentTextDelta("root", "评审已派出"));
            tracker.Observe(new AgentThinkingDelta("root", "interleaved thought"));
            tracker.Observe(new AgentTextDelta("root", "，正在后台审核"));
            var recorded = TurnStepsJson.Decode(tracker.Finish(DateTimeOffset.UtcNow).StepsJson);
            Check(recorded.Count == 4 && recorded.All(static step => step.Stage == 1),
                $"Expected an interleaved thought chunk to stay in the stage the answer began in [stages={string.Join(",", recorded.Select(static step => step.Stage))}]");

            var narrationTracker = new ForgeTurnStepTracker(DateTimeOffset.UtcNow.AddSeconds(-1));
            narrationTracker.Observe(new AgentThinkingDelta("root", "plan"));
            narrationTracker.Observe(new AgentTextDelta("root", "先查一下"));
            narrationTracker.Observe(new AgentToolStarted("root", followUp));
            var narrated = TurnStepsJson.Decode(narrationTracker.Finish(DateTimeOffset.UtcNow).StepsJson);
            Check(narrated.Count == 2 && narrated[0].Stage == 1 && narrated[1].Stage == 2,
                $"Expected a tool call after the narration text to open the next stage [stages={string.Join(",", narrated.Select(static step => step.Stage))}]");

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

        // The unread mark and the finished-round announcement follow the tab group: the session the active conversation
        // tab shows takes no unread mark, a session the tab does not show takes one, and switching the tab moves both.
        // Whether the headless window counts as in front decides the announcement, so the check reads the gate it
        // observes instead of assuming a window state.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var savedTabs = _tabs.ToList();
            var savedActiveTabIndex = _activeTabIndex;
            var savedHomePage = _homePageActive;
            var shown = new SessionInfo("verify-unread-shown", TranscriptWorkspaceRoot, "Shown", DateTimeOffset.UtcNow);
            var offScreen = new SessionInfo("verify-unread-offscreen", TranscriptWorkspaceRoot, "Off screen", DateTimeOffset.UtcNow);
            var center = ForgeNotificationCenter.Current;
            var notificationsWereEnabled = center.IsEnabled;
            var notificationBuffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];

            _tabs.Clear();
            _tabs.Add(new WorkbenchTab { Id = "tab_verify_shown", Title = "Shown", Kind = WorkbenchTabKind.Conversation, SessionId = shown.Id, Icon = ForgeIcons.Chat, Tone = ForgeTabIconTone.Default, CanClose = true, DragKey = _nextDragKey++ });
            _tabs.Add(new WorkbenchTab { Id = "tab_verify_other", Title = "Other", Kind = WorkbenchTabKind.Conversation, SessionId = "verify-unread-other", Icon = ForgeIcons.Chat, Tone = ForgeTabIconTone.Default, CanClose = true, DragKey = _nextDragKey++ });
            _tabs.Add(new WorkbenchTab { Id = "tab_verify_offscreen", Title = "Off screen", Kind = WorkbenchTabKind.Conversation, SessionId = offScreen.Id, Icon = ForgeIcons.Chat, Tone = ForgeTabIconTone.Default, CanClose = true, DragKey = _nextDragKey++ });
            _activeTabIndex = 0;
            _homePageActive = false;
            _activeLiveSession = shown;
            _liveTurn = null;
            _isRunning = false;
            _runningLiveSessionId = null;
            _locallyUnreadIds.Remove(shown.Id);
            _locallyUnreadIds.Remove(offScreen.Id);
            if (!notificationsWereEnabled)
            {
                center.SetNotificationsEnabled(true);
            }

            center.SetForegroundOverride(true);

            var shownOnTab = IsSessionShownByActiveTab(shown.Id);
            var offScreenOnTab = IsSessionShownByActiveTab(offScreen.Id);
            var facingShown = IsFacingSidebarSession(shown.Id);
            var facingOffScreen = IsFacingSidebarSession(offScreen.Id);
            _turnDone.RecordTurnEnded(shown.Id, "Shown");
            _turnDone.TryAnnounce(shown.Id);
            var shownMarkedUnread = _locallyUnreadIds.Contains(shown.Id);
            _turnDone.RecordTurnEnded(offScreen.Id, "Off screen");
            _turnDone.TryAnnounce(offScreen.Id);
            var offScreenMarkedUnread = _locallyUnreadIds.Contains(offScreen.Id);

            var copyCount = center.CopyUiItems(notificationBuffer);
            var announcedShown = false;
            var announcedOffScreen = false;
            for (var i = 0; i < copyCount; i++)
            {
                if (string.Equals(notificationBuffer[i].Key, "turn-done:" + shown.Id, StringComparison.Ordinal))
                {
                    announcedShown = true;
                }
                else if (string.Equals(notificationBuffer[i].Key, "turn-done:" + offScreen.Id, StringComparison.Ordinal))
                {
                    announcedOffScreen = true;
                }
            }

            _activeTabIndex = 2;
            var shownAfterSwitch = IsSessionShownByActiveTab(shown.Id);
            var offScreenAfterSwitch = IsSessionShownByActiveTab(offScreen.Id);
            Check(shownOnTab && !offScreenOnTab && !facingOffScreen &&
                  !shownMarkedUnread && offScreenMarkedUnread &&
                  announcedShown == !facingShown && announcedOffScreen &&
                  !shownAfterSwitch && offScreenAfterSwitch,
                $"Expected the active tab's session to take no unread mark, the session off screen to take one, the announcement to follow whether the user is facing it, and the switch to move both [shownOnTab={shownOnTab}; offScreenOnTab={offScreenOnTab}; facingShown={facingShown}; facingOffScreen={facingOffScreen}; shownUnread={shownMarkedUnread}; offScreenUnread={offScreenMarkedUnread}; announcedShown={announcedShown}; announcedOffScreen={announcedOffScreen}; shownAfterSwitch={shownAfterSwitch}; offScreenAfterSwitch={offScreenAfterSwitch}]");

            center.Dismiss("turn-done:" + shown.Id);
            center.Dismiss("turn-done:" + offScreen.Id);
            center.SetForegroundOverride(null);
            if (!notificationsWereEnabled)
            {
                center.SetNotificationsEnabled(false);
            }
            _locallyUnreadIds.Remove(shown.Id);
            _locallyUnreadIds.Remove(offScreen.Id);
            _tabs.Clear();
            _tabs.AddRange(savedTabs);
            _activeTabIndex = savedActiveTabIndex;
            _homePageActive = savedHomePage;
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
        }

        // Regression: the round an event belongs to is its session's own. A turn another session starts moves that
        // session's generation; the running round's events must still reach this view, or the view reads "running" with
        // nothing running - which kept the session busy for good and took no receipt ever again.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedRunning = _isRunning;
            var savedRunningId = _runningLiveSessionId;
            var savedTurnNumber = _liveTurnNumber;
            var savedGeneration = Interlocked.Read(ref _turnGeneration);
            const string ownId = "verify-bar-own-round";
            const string foreignId = "verify-bar-foreign-round";
            var own = new SessionInfo(ownId, TranscriptWorkspaceRoot, "Own", DateTimeOffset.UtcNow);

            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _liveTurnNumber = 0;
            _activeLiveSession = own;
            var ownGen = NextTurnGeneration();
            SetLiveTurnGeneration(ownId, ownGen);
            _isRunning = true;
            _runningLiveSessionId = ownId;
            StartLiveTurn(ownId, model, "own prompt", null);

            // Another session's round starts and moves the window's generation field.
            SetLiveTurnGeneration(foreignId, NextTurnGeneration());
            ProcessBackendSessionEntry(
                new StampedAgentEvent
                {
                    SessionId = ownId,
                    Event = new AgentToolStarted("root", new ToolCall("call_own_round", "shell", "{}")),
                    SessionOwned = false,
                    Model = null,
                    TurnGeneration = ownGen,
                },
                replay: false);
            var ownRoundSteps = _liveTurn?.AllSteps.Count ?? 0;
            Check(ownRoundSteps == 1,
                $"Expected this round's own event to reach its view after another session's round moved the window field [steps={ownRoundSteps}]");

            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
            _liveTurnNumber = savedTurnNumber;
            Interlocked.Exchange(ref _turnGeneration, savedGeneration);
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
