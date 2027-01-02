using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Storage;

namespace Forge.App.Backend;

internal readonly record struct ForgeTurnStepSummary(int ToolCalls, string StepsJson, int SpillCount, long SpillBytes);

/// <summary>
/// One step of the round in flight, as a window attaching to that turn draws it: the stage card it belongs to and when it
/// started and ended in absolute time, <c>EndedAt</c> null while the step still runs. The stored
/// <see cref="TurnStepRecord"/> counts milliseconds from the round's start and only exists once the round has ended, so a
/// window that arrives mid-round cannot read its steps from there.
/// </summary>
internal readonly record struct ForgeTurnLiveStep(
    int Stage,
    TurnStepKind Kind,
    string Name,
    string CallId,
    string ToolKind,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    TurnStepStatus Status,
    bool Background);

/// <summary>
/// Event-derived turn steps for the metrics row: mirrors the live transcript's stage grouping and step durations so a
/// reopened turn draws the same bar the live one did instead of re-deriving durations from message clocks.
/// </summary>
internal sealed class ForgeTurnStepTracker
{
    private readonly Lock _gate = new();
    private readonly DateTimeOffset _origin;
    private readonly List<TrackedStep> _steps = [];
    private readonly List<TrackedStep> _unboundThinking = [];
    private readonly Dictionary<string, TrackedStep> _toolSteps = new(StringComparer.Ordinal);
    private readonly HashSet<string> _questionCalls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _backgroundCalls = new(StringComparer.Ordinal);
    private TrackedStep? _openThinking;
    private bool _stageOpen;
    private bool _textSinceStep;
    private int _stage;
    private int _toolCalls;
    private int _spillCount;
    private long _spillBytes;
    private bool _finished;
    private ForgeTurnStepSummary _summary;

    private sealed class TrackedStep
    {
        public required TurnStepKind Kind { get; init; }
        public required string Name { get; init; }
        public required string CallId { get; init; }
        public required string ToolKind { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public DateTimeOffset? EndedAt { get; set; }
        public TurnStepStatus Status { get; set; }
        public int Stage { get; set; }
        public bool IsTool => Kind == TurnStepKind.Tool;
        public bool IsAskUser => IsTool && string.Equals(Name, AskUserTool.Name, StringComparison.Ordinal);
    }

    public ForgeTurnStepTracker(DateTimeOffset origin)
    {
        _origin = origin == default ? DateTimeOffset.UtcNow : origin;
    }

    /// <summary>Steps recorded so far in the round, for the running header a reopened transcript draws.</summary>
    internal int StepCount
    {
        get
        {
            lock (_gate)
            {
                return _steps.Count;
            }
        }
    }

    /// <summary>Stage cards the round has opened so far.</summary>
    internal int StageCount
    {
        get
        {
            lock (_gate)
            {
                return _stage;
            }
        }
    }

    /// <summary>Tool calls the round has started so far.</summary>
    internal int ToolCount
    {
        get
        {
            lock (_gate)
            {
                return _toolCalls;
            }
        }
    }

    /// <summary>
    /// The steps recorded so far in the round, in absolute time, for a window attaching to the turn it runs: what
    /// <see cref="Finish"/> would encode, except that a step still in flight keeps <c>EndedAt</c> null. Nothing is closed or
    /// finished here, so the live steps keep counting.
    /// </summary>
    internal IReadOnlyList<ForgeTurnLiveStep> Snapshot()
    {
        lock (_gate)
        {
            var steps = new List<ForgeTurnLiveStep>(_steps.Count);
            for (var i = 0; i < _steps.Count; i++)
            {
                var step = _steps[i];
                steps.Add(new ForgeTurnLiveStep(
                    step.Stage,
                    step.Kind,
                    step.Name,
                    step.CallId,
                    step.ToolKind,
                    step.StartedAt,
                    step.EndedAt,
                    step.Status,
                    step.IsTool && step.CallId.Length > 0 && _backgroundCalls.Contains(step.CallId)));
            }

            return steps;
        }
    }

    internal void Observe(AgentEvent ev)
    {
        lock (_gate)
        {
            if (_finished)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            switch (ev)
            {
                case AgentTextDelta delta:
                    // The live transcript holds a blank text chunk back instead of letting it end the reasoning stretch
                    // (ACP agents emit "\n\n" between blocks); the recorded steps have to group the same way.
                    if (_openThinking is not null && string.IsNullOrWhiteSpace(delta.Text))
                    {
                        break;
                    }

                    CloseThinking(TurnStepStatus.Ok, now);
                    // Text alone is no stage cut: a thought chunk the answer stream interleaves stays in the card above the
                    // answer (the answer stays one row), while a tool call after the text opens the next card - the live
                    // transcript cuts the same way.
                    _textSinceStep = true;
                    break;
                case AgentThinkingDelta:
                    if (_openThinking is null)
                    {
                        var step = new TrackedStep
                        {
                            Kind = TurnStepKind.Thinking,
                            Name = string.Empty,
                            CallId = string.Empty,
                            ToolKind = string.Empty,
                            StartedAt = now,
                        };
                        AddStep(step);
                        _openThinking = step;
                        _unboundThinking.Add(step);
                    }

                    break;
                case AgentAssistantPersisted:
                    _unboundThinking.Clear();
                    break;
                case AgentToolStarted started:
                    HandleToolStarted(started, now);
                    break;
                case AgentToolFinished finished:
                    HandleToolFinished(finished, now);
                    break;
                case AgentApprovalDenied denied:
                    HandleApprovalDenied(denied, now);
                    break;
                case AgentBackgroundJobStarted started:
                    // The call started a job that outlives it: the replayed bar draws that segment as a background job.
                    if (started.CallId is { Length: > 0 } callId)
                    {
                        _backgroundCalls.Add(callId);
                    }

                    break;
                case AgentCompactionStarted:
                    CloseThinking(TurnStepStatus.Ok, now);
                    SealStage();
                    break;
                case AgentRetryWait retry:
                    if (retry.ResetPartial)
                    {
                        for (var i = 0; i < _unboundThinking.Count; i++)
                        {
                            _steps.Remove(_unboundThinking[i]);
                        }

                        if (_openThinking is { } openThinking)
                        {
                            _steps.Remove(openThinking);
                        }

                        _unboundThinking.Clear();
                        _openThinking = null;
                        _textSinceStep = false;
                        if (_stage > 0 && !_steps.Any(s => s.Stage == _stage))
                        {
                            _stage = _steps.Count > 0 ? _steps[^1].Stage : 0;
                            _stageOpen = false;
                        }
                    }

                    SealForNotice();
                    break;
                case AgentInterjected:
                case AgentNotice:
                case AgentBudgetWait:
                case AgentQuotaExhausted:
                case AgentSubAgentSteered:
                case AgentSubAgentFollowUpQueued:
                case AgentFailed:
                    SealForNotice();
                    break;
            }
        }
    }

    internal ForgeTurnStepSummary Finish(DateTimeOffset endedAt, DateTimeOffset? originOverride = null)
    {
        lock (_gate)
        {
            if (_finished)
            {
                return _summary;
            }

            _finished = true;
            CloseThinking(TurnStepStatus.Ok, endedAt);
            foreach (var step in _steps)
            {
                if (step.EndedAt is not null)
                {
                    continue;
                }

                if (step.Kind == TurnStepKind.Thinking)
                {
                    step.Status = TurnStepStatus.Ok;
                    step.EndedAt = endedAt;
                    continue;
                }

                step.Status = TurnStepStatus.Error;
                step.EndedAt = step.IsAskUser
                    ? step.StartedAt
                    : endedAt > step.StartedAt ? endedAt : step.StartedAt;
            }

            var origin = originOverride is { } chosen && chosen != default ? chosen : _origin;
            var records = new List<TurnStepRecord>(_steps.Count);
            foreach (var step in _steps)
            {
                var start = ToMilliseconds(step.StartedAt, origin);
                var endAt = step.EndedAt ?? step.StartedAt;
                var end = Math.Max(start, ToMilliseconds(endAt, origin));
                records.Add(new TurnStepRecord(
                    step.Kind,
                    step.Name,
                    step.CallId,
                    start,
                    end,
                    step.Status,
                    step.Stage,
                    step.ToolKind)
                {
                    Background = step.IsTool && step.CallId.Length > 0 && _backgroundCalls.Contains(step.CallId),
                });
            }

            _summary = new ForgeTurnStepSummary(_toolCalls, TurnStepsJson.Encode(records), _spillCount, _spillBytes);
            return _summary;
        }
    }

    private void HandleToolStarted(AgentToolStarted started, DateTimeOffset now)
    {
        var call = started.Call;
        var callId = call.Id;
        if (callId.Length > 0 && (_toolSteps.ContainsKey(callId) || _questionCalls.Contains(callId)))
        {
            return;
        }

        CloseThinking(TurnStepStatus.Ok, now);
        _unboundThinking.Clear();
        if (IsQuestionCall(call))
        {
            // An ask_user_question call is a question card in the transcript, not a step of the timing bar: it ends the
            // stage above it (the card sits between stages), counts as the round's tool call and records no step, so its
            // stage number stays free for the card the turn draws next.
            SealStage();
            _toolCalls++;
            if (callId.Length > 0)
            {
                _questionCalls.Add(callId);
            }

            return;
        }

        if (_textSinceStep)
        {
            SealStage();
        }

        var step = new TrackedStep
        {
            Kind = TurnStepKind.Tool,
            Name = call.Name,
            CallId = callId,
            ToolKind = call.ToolKind ?? string.Empty,
            StartedAt = now,
        };
        if (callId.Length > 0)
        {
            _toolSteps[callId] = step;
        }

        AddStep(step);
    }

    private void HandleToolFinished(AgentToolFinished finished, DateTimeOffset now)
    {
        var call = finished.Call;
        var callId = call.Id;
        TrackedStep? step = null;
        if (callId.Length > 0)
        {
            _toolSteps.TryGetValue(callId, out step);
        }

        if (step is null && callId.Length > 0 && _questionCalls.Contains(callId))
        {
            // The question card owns the call's row; there is no step to close.
            return;
        }

        var spillBytes = 0;
        var spilled = finished.Executed
            && SpillNote.TryParse(finished.Result.Content, out _, out spillBytes);
        if (step is not null)
        {
            if (step.EndedAt is not null)
            {
                return;
            }

            var elapsed = finished.Result.RunElapsed
                ?? (step.IsAskUser ? TimeSpan.Zero : now - step.StartedAt);
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            step.EndedAt = step.StartedAt + elapsed;
            step.Status = finished.Result.IsError ? TurnStepStatus.Error : TurnStepStatus.Ok;
            if (spilled)
            {
                CountSpill(spillBytes);
            }

            return;
        }

        var askUser = string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal);
        if (_textSinceStep || askUser)
        {
            SealStage();
        }

        var late = new TrackedStep
        {
            Kind = TurnStepKind.Tool,
            Name = call.Name,
            CallId = callId,
            ToolKind = call.ToolKind ?? string.Empty,
            StartedAt = now,
        };
        AddStep(late);
        if (callId.Length > 0)
        {
            _toolSteps[callId] = late;
        }

        var lateElapsed = finished.Result.RunElapsed
            ?? (askUser ? TimeSpan.Zero : now - late.StartedAt);
        if (lateElapsed < TimeSpan.Zero)
        {
            lateElapsed = TimeSpan.Zero;
        }

        late.EndedAt = late.StartedAt + lateElapsed;
        late.Status = finished.Result.IsError ? TurnStepStatus.Error : TurnStepStatus.Ok;
        if (spilled)
        {
            CountSpill(spillBytes);
        }
    }

    private void CountSpill(int spillBytes)
    {
        _spillCount++;
        _spillBytes += spillBytes;
    }

    private void HandleApprovalDenied(AgentApprovalDenied denied, DateTimeOffset now)
    {
        var callId = denied.Call.Id;
        TrackedStep? step = null;
        if (callId.Length > 0)
        {
            _toolSteps.TryGetValue(callId, out step);
        }

        if (step is null)
        {
            if (callId.Length > 0 && _questionCalls.Contains(callId))
            {
                return;
            }

            SealForNotice();
            return;
        }

        step.Status = TurnStepStatus.Denied;
        step.EndedAt = step.IsAskUser
            ? step.StartedAt
            : now > step.StartedAt ? now : step.StartedAt;
    }

    private void AddStep(TrackedStep step)
    {
        if (!_stageOpen)
        {
            _stage++;
            _stageOpen = true;
        }

        step.Stage = _stage;
        _steps.Add(step);
        if (step.IsTool)
        {
            _toolCalls++;
        }
    }

    private void CloseThinking(TurnStepStatus status, DateTimeOffset at)
    {
        if (_openThinking is not { } thinking)
        {
            return;
        }

        if (thinking.EndedAt is null)
        {
            thinking.Status = status;
            thinking.EndedAt = at > thinking.StartedAt ? at : thinking.StartedAt;
        }

        _openThinking = null;
    }

    /// <summary>
    /// A notice is not one of the turn's own steps: while reasoning is still streaming the live transcript neither ends that
    /// stretch nor closes its stage card, so the recorded steps must keep one reasoning step across it as well.
    /// </summary>
    private void SealForNotice()
    {
        if (_openThinking is not null)
        {
            return;
        }

        SealStage();
    }

    private void SealStage()
    {
        _stageOpen = false;
        _textSinceStep = false;
    }

    /// <summary>The calls the transcript draws as a question card instead of a step (the same rule the mapper applies).</summary>
    private static bool IsQuestionCall(ToolCall call) =>
        string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal) &&
        ForgeQuestionParser.ParseQuestions(call.ArgumentsJson).Count > 0;

    private static int ToMilliseconds(DateTimeOffset at, DateTimeOffset origin)
    {
        var value = (at - origin).TotalMilliseconds;
        return value <= 0 ? 0 : value >= int.MaxValue ? int.MaxValue : (int)value;
    }
}
