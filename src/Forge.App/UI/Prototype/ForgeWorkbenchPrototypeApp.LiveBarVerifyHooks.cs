using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;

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

            _transcriptItems.Clear();
            _transcriptRows.Reset(0);
            _liveTurn = null;
            _liveTurnNumber = 3;
            _activeLiveSession = session;
            _isRunning = true;
            _runningLiveSessionId = session.Id;

            HandleLiveAgentEvent(new AgentThinkingDelta("root", "after reload"), null);
            var attachedStage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var attachedThinking = attachedStage?.Steps?.LastOrDefault(static step => step.Family == ForgeStepFamily.Thinking);
            Check(_liveTurn is { TurnNumber: 3 } && attachedStage is not null &&
                  attachedThinking is { IsCompleted: false, TextState: ForgeStepTextState.Thinking },
                $"Expected a running turn to be attached after a store reload so its reasoning lands as a row [turn={_liveTurn is not null}; steps={attachedStage?.Steps?.Count}]");
            Check(attachedStage?.Segments is [{ Family: ForgeStepFamily.Thinking }],
                $"Expected the attached turn to draw its reasoning timing block [segments={attachedStage?.Segments?.Count}]");

            // Nothing running: a stray root event must not invent a turn.
            _liveTurn = null;
            _isRunning = false;
            _runningLiveSessionId = null;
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
            _isRunning = false;
            _runningLiveSessionId = null;
            CaptureActiveSessionUiState(overflowId);

            // Parked behind another tab while its turn keeps running: more events arrive than the buffer holds.
            _activeLiveSession = overflowOther;
            for (var i = 0; i < 520; i++)
            {
                ProcessBackendSessionEntry(BarEvent(overflowId, new AgentUserMessagePersisted("root", i + 1)), replay: false);
            }

            _activeLiveSession = overflow;
            _isRunning = true;
            _runningLiveSessionId = overflowId;
            TryRestoreSessionUiState(overflow);
            // Leaving again before the queued reload ran: the truncated copy must not be cached.
            CaptureActiveSessionUiState(overflowId);

            Check(!_sessionUiStates.ContainsKey(overflowId),
                "Expected an overflowed parked buffer to leave the session without a cached transcript so it reloads from the store");

            _sessionUiStates.Remove(overflowId);
            _sessionUiStateOrder.Remove(overflowId);
            _sessionEventBuffers.Remove(overflowId);
            _overflowReloadPending.Remove(overflowId);
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _isRunning = savedRunning;
            _runningLiveSessionId = savedRunningId;
        }

        return string.Join(" | ", errors);
    }
}
