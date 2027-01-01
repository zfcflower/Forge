using System.Globalization;
using System.Text;
using System.Text.Json;
using CushtyUI;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Core.Tools;

namespace Forge.App.Backend;

internal sealed record ForgeCompactionBoundaryPlan(
    int[] KeepBoundaryIndices,
    int? InsertBeforeIndex,
    long? KeepSeq,
    int? SplitRowIndex = null,
    int SplitStepIndex = -1);

/// <summary>
/// Replays stored session messages into the flat virtualized transcript row list, preserving the legacy
/// <c>TranscriptReplay</c> semantics: message kinds (synthetic/shell/location/skill), in-message block order,
/// multi-stage bars, narration vs final answer, top-level and in-card compactions, KeepSeq retain boundary,
/// turn-meta text and round-end dividers paired with <see cref="TurnMetric"/> rows by <c>LastSeq</c>.
/// </summary>
internal static class ForgeTranscriptMapper
{
    private sealed record MappedToolResult(
        string CallId,
        long Seq,
        string Text,
        bool IsError,
        string? Footer,
        IReadOnlyList<ForgeMessageAttachment>? Images,
        TimeSpan? RunElapsed,
        bool TerminateTurn,
        DateTimeOffset At);

    private sealed class StageInfo
    {
        public int RowIndex { get; set; }
        public int StageIndex { get; set; }
        public List<ForgeStepItem> Steps { get; set; } = [];
        public int ToolCount { get; set; }
    }

    private sealed class TurnBuilder
    {
        private readonly bool _subAgent;
        private readonly long _userSeq;
        private readonly string _userText;
        private readonly IReadOnlyList<ForgeMessageAttachment> _userAttachments;
        private readonly IReadOnlyList<ContentBlock> _userMentions;
        private readonly string _userTimeText;
        private readonly TimeSpan? _gap;
        private readonly DateTimeOffset _startedAt;
        private readonly long? _turnId;

        public int Number { get; set; }
        public long FirstSeq { get; set; }
        public long LastSeq { get; set; }
        public bool HasUser => _userSeq > 0 || _userText.Length > 0 || _userAttachments.Count > 0;
        public TurnMetric? Metric { get; set; }
        public bool Open { get; set; }
        public bool HasError { get; private set; }
        public List<ForgeTranscriptItem> Rows { get; } = new();
        public List<StageInfo> Stages { get; } = new();

        private readonly StringBuilder _textBuffer = new();
        private DateTimeOffset _openResponseAt;
        private int _openResponseIndex = -1;
        private int _openStageIndex = -1;
        private bool _stageReopened;
        private int _stageCount;
        private int _stepCount;
        private int _toolCount;
        private int _responseCount;
        private DateTimeOffset _lastEventAt;

        public TurnBuilder(
            bool subAgent,
            long userSeq,
            string userText,
            IReadOnlyList<ForgeMessageAttachment> userAttachments,
            IReadOnlyList<ContentBlock> userMentions,
            DateTimeOffset startedAt,
            string userTimeText,
            TimeSpan? gap,
            long? turnId = null)
        {
            _subAgent = subAgent;
            _userSeq = userSeq;
            _userText = userText;
            _userAttachments = userAttachments;
            _userMentions = userMentions;
            _startedAt = startedAt;
            _userTimeText = userTimeText;
            _gap = gap;
            _turnId = turnId;
            FirstSeq = userSeq;
            LastSeq = userSeq;
            _lastEventAt = startedAt;
        }

        public void AddText(string text, DateTimeOffset at, long seq)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (_openResponseIndex < 0)
            {
                SealStage();
                var row = new ForgeTranscriptItem
                {
                    Id = RowId(seq, "asst", ++_responseCount),
                    Kind = ForgeTranscriptRowKind.AssistantResponse,
                    Seq = seq,
                    Timestamp = at != default
                        ? at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                        : string.Empty,
                    AuthorLabel = "Forge",
                    Text = string.Empty,
                };
                Rows.Add(row);
                _openResponseIndex = Rows.Count - 1;
                _openResponseAt = at;
                _textBuffer.Clear();
            }
            else if (at != default)
            {
                Rows[_openResponseIndex].Timestamp = at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            }

            _textBuffer.Append(text);
            _lastEventAt = at;
        }

        public void SealResponse(bool intermediate)
        {
            if (_openResponseIndex < 0)
            {
                return;
            }

            var row = Rows[_openResponseIndex];
            row.Text = _textBuffer.ToString();
            row.MarkdownDoc = null;
            if (intermediate)
            {
                var offset = _startedAt != default && _openResponseAt > _startedAt
                    ? _openResponseAt - _startedAt
                    : TimeSpan.Zero;
                row.NarrationBadge = offset > TimeSpan.Zero
                    ? ForgeTranscriptLocalization.NarrationBadge(offset)
                    : ForgeTranscriptLocalization.NarrationText;
                row.SetRefresh(ForgeTranscriptRefreshKind.Narration, offset);
            }
            else
            {
                row.NarrationBadge = string.Empty;
            }

            _openResponseIndex = -1;
            _textBuffer.Clear();
        }

        public bool HasToolStep(string callId)
        {
            for (var s = 0; s < Stages.Count; s++)
            {
                var steps = Stages[s].Steps;
                for (var i = 0; i < steps.Count; i++)
                {
                    if (string.Equals(steps[i].Id, callId, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public ForgeTranscriptItem AddThinking(ThinkingBlock block, DateTimeOffset at, long seq, int blockIndex)
        {
            var durationMs = at > _lastEventAt ? (at - _lastEventAt).TotalMilliseconds : 0.0;
            var step = new ForgeStepItem
            {
                Id = "think_" + seq.ToString(CultureInfo.InvariantCulture) + "_" + blockIndex.ToString(CultureInfo.InvariantCulture),
                Family = ForgeStepFamily.Thinking,
                Title = ForgeTranscriptLocalization.ReasoningTitle,
                TargetSummary = FirstLine(block.Text, 96),
                DurationText = FormatElapsed(durationMs / 1000.0),
                DurationMs = durationMs,
                TextState = ForgeStepTextState.Thinking,
                IsCompleted = true,
                DetailText = null,
                ThinkingSeq = seq,
                ThinkingBlockIndex = blockIndex,
                NeedsStoreLoad = true,
            };
            if (_openResponseIndex >= 0)
            {
                // Thinking after text with no tool call between is one answer a provider interleaved thought into: the
                // answer keeps its row and the step joins the card above it, the same way the live transcript groups it.
                ReopenStageAboveResponse(at);
            }
            else
            {
                SealResponse(intermediate: true);
            }

            AddStep(step, at, isTool: false);
            return Rows[Stages[_openStageIndex].RowIndex];
        }

        public ForgeTranscriptItem? AddToolCall(
            ToolCallBlock call,
            MappedToolResult? result,
            string sessionId,
            string workingDirectory,
            DateTimeOffset at,
            long seq,
            List<(ForgeQuestionPrompt Prompt, int RowIndex)> questions)
        {
            SealResponse(intermediate: true);
            if (_stageReopened)
            {
                // The answer a thought chunk joined is narration after all: the call opens the next card below it.
                SealStage();
            }

            // Sub-agents cannot ask the user: only the root session's ask_user_question becomes an interactive card.
            var isAskUser = !_subAgent && string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal);
            if (isAskUser && result?.IsError != true)
            {
                var prompt = ForgeQuestionParser.TryCreatePrompt(
                    "q_" + call.Id,
                    sessionId,
                    call.ArgumentsJson,
                    workingDirectory,
                    seq);
                if (prompt is not null)
                {
                    // The question card is this call's transcript row: the call takes no stage, drawer row or timing
                    // block, and it still counts as one tool call of the round.
                    SealStage();
                    if (result is not null)
                    {
                        ApplyQuestionResult(prompt, result);
                    }

                    var qRow = new ForgeTranscriptItem
                    {
                        Id = call.Id + "_question",
                        Kind = ForgeTranscriptRowKind.QuestionCard,
                        Seq = seq,
                        Timestamp = at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                        Question = prompt,
                        QuestionPrompt = prompt.Questions.Count > 0 ? prompt.Questions[0].Question : string.Empty,
                        QuestionIsAnswered = prompt.State != ForgeQuestionState.Pending,
                        QuestionIsReceiptExpanded = prompt.IsReceiptExpanded,
                        QuestionAnswerSummary = prompt.AnswerSummary,
                    };
                    qRow.SetRefresh(ForgeTranscriptRefreshKind.Question);
                    Rows.Add(qRow);
                    questions.Add((prompt, Rows.Count - 1));
                    _toolCount++;
                    _lastEventAt = at;
                    return qRow;
                }
            }

            // A failed ask_user_question stays a plain tool row (its error and arguments stay visible), matching
            // IsQuestionCard = IsAskUser && !IsError in the legacy transcript.
            var lazyArguments = seq > 0 && !(isAskUser && result?.IsError == true);
            var step = new ForgeStepItem
            {
                Id = call.Id,
                Family = InferStepFamily(call.Name),
                Title = call.Name,
                TargetSummary = SummarizeArguments(call.ArgumentsJson, 160),
                DurationText = result is null
                    ? ForgeTranscriptLocalization.RecordedStep
                    : result.IsError
                        ? SessionStrings.TurnStatusFailed
                        : SessionStrings.TurnStatusCompleted,
                TextState = result is null
                    ? ForgeStepTextState.Recorded
                    : result.IsError
                        ? ForgeStepTextState.Failed
                        : ForgeStepTextState.Completed,
                IsCompleted = true,
                HasError = result?.IsError == true,
                ArgumentsText = lazyArguments ? null : call.ArgumentsJson,
                ArgumentsSeq = seq,
                TargetPath = ExtractPathArgument(call.ArgumentsJson),
                OutputText = result?.Text,
                ResultSeq = result?.Seq ?? 0,
                FooterText = result?.Footer,
                ProgressTail = null,
                Images = result?.Images,
                NeedsStoreLoad = lazyArguments || result is not null && result.Seq > 0,
            };
            if (result is not null)
            {
                ApplyResultMetadata(step, call.Name, result);
                if (SpillNote.TryParse(result.Text, out var savedPath, out _))
                {
                    step.SavedOutputPath = savedPath;
                }

                step.DetailText = null;
            }

            if (result is not null)
            {
                var measured = result.RunElapsed ??
                    (result.At > at ? result.At - at : (TimeSpan?)null);
                if (measured is { } elapsed)
                {
                    step.DurationMs = Math.Max(0.0, elapsed.TotalMilliseconds);
                    step.DurationText = FormatElapsed(elapsed.TotalSeconds);
                    step.TextState = ForgeStepTextState.None;
                }
            }

            if (result?.IsError == true)
            {
                HasError = true;
            }

            AddStep(step, at, isTool: true);
            return Rows[Stages[_openStageIndex].RowIndex];
        }

        public void CompleteLateTool(MappedToolResult result, string callName, DateTimeOffset at)
        {
            SealResponse(intermediate: true);
            if (_stageReopened)
            {
                SealStage();
            }

            var step = new ForgeStepItem
            {
                Id = result.CallId.Length > 0 ? result.CallId : "late_" + result.Seq.ToString(CultureInfo.InvariantCulture),
                Family = InferStepFamily(callName),
                Title = string.IsNullOrEmpty(callName) ? ForgeTranscriptLocalization.ToolTitle : callName,
                TargetSummary = FirstLine(result.Text, 120),
                DurationText = result.IsError ? SessionStrings.TurnStatusFailed : SessionStrings.TurnStatusCompleted,
                TextState = result.IsError ? ForgeStepTextState.Failed : ForgeStepTextState.Completed,
                IsCompleted = true,
                HasError = result.IsError,
                OutputText = result.Seq > 0 ? null : result.Text,
                ResultSeq = result.Seq,
                FooterText = result.Footer,
                Images = result.Images,
                NeedsStoreLoad = result.Seq > 0,
                DurationMs = Math.Max(1.0, result.RunElapsed?.TotalMilliseconds ?? 100.0),
            };
            if (result.IsError)
            {
                HasError = true;
            }

            AddStep(step, at, isTool: true);
        }

        private void ApplyResultMetadata(ForgeStepItem step, string toolName, MappedToolResult result)
        {
            step.HasError = result.IsError;
            if (!_subAgent && string.Equals(toolName, AskUserTool.Name, StringComparison.Ordinal))
            {
                // ask_user_question results stay inline for the receipt renderer.
                step.NeedsStoreLoad = false;
            }
            else if (result.Seq > 0)
            {
                // Persisted result text is lazy-loaded from the store when the drawer opens.
                step.NeedsStoreLoad = true;
                if (result.Text.Length > 0)
                {
                    step.OutputText = null;
                }
            }
        }

        public void AddNotice(
            string text,
            bool isError,
            bool fromUser = false,
            string? fullText = null,
            ForgeTranscriptRowKind kind = ForgeTranscriptRowKind.Notice,
            string? syntheticDetail = null,
            string? syntheticTooltip = null,
            ForgeTone tone = ForgeTone.Brand,
            bool reviewApproved = false,
            bool reviewChanges = false,
            bool reviewUnstructured = false,
            long seq = 0,
            string? id = null,
            ForgeTranscriptRefreshKind refreshKind = ForgeTranscriptRefreshKind.None,
            object? refreshState = null)
        {
            SealResponse(intermediate: true);
            SealStage();
            var row = new ForgeTranscriptItem
            {
                Id = id ?? RowId(seq, "notice", Rows.Count),
                Kind = kind,
                Seq = seq,
                Text = text,
                NoticeDetail = syntheticDetail ?? string.Empty,
                NoticeTooltip = syntheticTooltip,
                NoticeFromUser = fromUser,
                NoticeTone = tone,
                IsError = isError,
                IsReviewApproved = reviewApproved,
                IsReviewChangesRequested = reviewChanges,
                IsReviewUnstructured = reviewUnstructured,
                NoticeTitle = kind == ForgeTranscriptRowKind.SyntheticNotice ? text : string.Empty,
            };
            if (refreshKind != ForgeTranscriptRefreshKind.None)
            {
                row.SetRefresh(refreshKind, refreshState);
            }

            Rows.Add(row);
        }

        public void AddSyntheticNotice(ForgeSyntheticNoticeContent content, long seq, DateTimeOffset at)
        {
            SealResponse(intermediate: true);
            SealStage();
            Rows.Add(BuildSyntheticNoticeRow(content, seq, at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), at, RowId(seq, "synthetic", Rows.Count)));
        }

        public void AddCompaction(ForgeTranscriptItem row)
        {
            SealResponse(intermediate: true);
            SealStage();
            Rows.Add(row);
        }

        public void AddUsage(TokenUsage usage, string? modelKey)
        {
            if (usage.InputTokens == 0 && usage.OutputTokens == 0 && usage.CacheReadTokens == 0 &&
                usage.CacheWriteTokens == 0 && usage.CacheWrite1hTokens == 0)
            {
                return;
            }

            if (_savedUsage is null)
            {
                _savedUsage = new SavedUsage();
            }

            _savedUsage.Add(usage);
            if (!string.IsNullOrEmpty(modelKey))
            {
                _modelKey = modelKey;
            }
        }

        private SavedUsage? _savedUsage;
        private string? _modelKey;

        private sealed class SavedUsage
        {
            public int Input;
            public int Output;
            public int CacheRead;
            public int CacheWrite;
            public int CacheWrite1h;

            public void Add(TokenUsage u)
            {
                Input += u.InputTokens;
                Output += u.OutputTokens;
                CacheRead += u.CacheReadTokens;
                CacheWrite += u.CacheWriteTokens;
                CacheWrite1h += u.CacheWrite1hTokens;
            }

            public TokenUsage ToUsage() => new(Input, Output, CacheRead, CacheWrite, CacheWrite1h);
        }

        private void AddStep(ForgeStepItem step, DateTimeOffset at, bool isTool)
        {
            EnsureStage(at);
            var stage = Stages[^1];
            stage.Steps.Add(step);
            Rows[stage.RowIndex].Steps = stage.Steps;
            _stepCount++;
            if (isTool)
            {
                _toolCount++;
                stage.ToolCount++;
            }

            _lastEventAt = at;
        }

        private void EnsureStage(DateTimeOffset at)
        {
            if (_openStageIndex >= 0)
            {
                return;
            }

            _stageCount++;
            var steps = new List<ForgeStepItem>();
            Rows.Add(CreateStageRow(_stageCount, at, steps));
            var rowIndex = Rows.Count - 1;
            Stages.Add(new StageInfo { RowIndex = rowIndex, StageIndex = _stageCount, Steps = steps });
            _openStageIndex = Stages.Count - 1;
            _stageReopened = false;
        }

        private ForgeTranscriptItem CreateStageRow(int stageIndex, DateTimeOffset at, List<ForgeStepItem> steps) =>
            new()
            {
                Id = RowId(_turnId ?? _userSeq, "stage", stageIndex),
                Kind = ForgeTranscriptRowKind.TurnProcess,
                Seq = _turnId ?? _userSeq,
                Timestamp = at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                StageIndex = stageIndex,
                TurnStatus = ForgeTurnStatus.Running,
                StepSummaryText = string.Empty,
                Steps = steps,
                Segments = new List<ForgeDurationSegment>(),
            };

        /// <summary>
        /// A thought block that follows text with no tool call between belongs to the card the answer sits under. The
        /// card is reopened for it; a turn whose answer began before any card has none there yet, so one is inserted
        /// above the answer row - where the live transcript draws it too.
        /// </summary>
        private void ReopenStageAboveResponse(DateTimeOffset at)
        {
            if (Stages.Count > 0 && _openResponseIndex > 0 && Stages[^1].RowIndex == _openResponseIndex - 1)
            {
                _openStageIndex = Stages.Count - 1;
                _stageReopened = true;
                return;
            }

            _stageCount++;
            var steps = new List<ForgeStepItem>();
            var rowIndex = Math.Clamp(_openResponseIndex, 0, Rows.Count);
            Rows.Insert(rowIndex, CreateStageRow(_stageCount, at, steps));
            for (var i = 0; i < Stages.Count; i++)
            {
                if (Stages[i].RowIndex >= rowIndex)
                {
                    Stages[i].RowIndex++;
                }
            }

            _openResponseIndex++;
            Stages.Add(new StageInfo { RowIndex = rowIndex, StageIndex = _stageCount, Steps = steps });
            _openStageIndex = Stages.Count - 1;
            _stageReopened = true;
        }

        private void SealStage()
        {
            _openStageIndex = -1;
            _stageReopened = false;
        }

        private static string RowId(long seq, string suffix, int ordinal) =>
            "msg_" + seq.ToString(CultureInfo.InvariantCulture) + "_" + suffix + "_" + ordinal.ToString(CultureInfo.InvariantCulture);

        private void ApplyRecordedStepMetrics(string stepsJson)
        {
            var decoded = TurnStepsJson.Decode(stepsJson);
            if (decoded.Count == 0)
            {
                return;
            }

            // A question card owns its ask_user_question call: rows recorded before that rule still carry the call as a
            // step, and it must never come back as a stage, drawer row or timing block.
            var recorded = new List<TurnStepRecord>(decoded.Count);
            for (var i = 0; i < decoded.Count; i++)
            {
                var step = decoded[i];
                if (!_subAgent &&
                    step.Kind == TurnStepKind.Tool &&
                    string.Equals(step.Name, AskUserTool.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                recorded.Add(step);
            }

            if (recorded.Count == 0)
            {
                return;
            }

            var stageRows = new Dictionary<StageInfo, ForgeTranscriptItem>();
            var stageThinking = new Dictionary<StageInfo, List<ForgeStepItem>>();
            var allThinking = new List<ForgeStepItem>();
            var toolStepsByCall = new Dictionary<string, ForgeStepItem>(StringComparer.Ordinal);
            var callStage = new Dictionary<string, StageInfo>(StringComparer.Ordinal);
            for (var i = 0; i < Stages.Count; i++)
            {
                var stage = Stages[i];
                var row = Rows[stage.RowIndex];
                stageRows[stage] = row;
                var thinking = new List<ForgeStepItem>();
                for (var s = 0; s < stage.Steps.Count; s++)
                {
                    var step = stage.Steps[s];
                    if (step.Family == ForgeStepFamily.Thinking)
                    {
                        thinking.Add(step);
                        allThinking.Add(step);
                    }
                    else
                    {
                        toolStepsByCall[step.Id] = step;
                        callStage[step.Id] = stage;
                    }
                }

                stageThinking[stage] = thinking;
            }

            var staged = false;
            for (var i = 0; i < recorded.Count; i++)
            {
                if (recorded[i].Stage > 0)
                {
                    staged = true;
                    break;
                }
            }

            var plans = new Dictionary<StageInfo, List<TurnStepRecord>>();
            var usedStages = new HashSet<StageInfo>();

            StageInfo CreateStage()
            {
                var steps = new List<ForgeStepItem>();
                var ordinal = Rows.Count + 1;
                var row = new ForgeTranscriptItem
                {
                    Id = RowId(_turnId ?? _userSeq, "stage", ordinal),
                    Kind = ForgeTranscriptRowKind.TurnProcess,
                    Seq = _turnId ?? _userSeq,
                    Timestamp = _startedAt != default
                        ? _startedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                        : string.Empty,
                    StageIndex = Stages.Count + 1,
                    TurnStatus = ForgeTurnStatus.Completed,
                    StepSummaryText = string.Empty,
                    Steps = steps,
                    Segments = new List<ForgeDurationSegment>(),
                };
                Rows.Add(row);
                var info = new StageInfo { RowIndex = Rows.Count - 1, StageIndex = Stages.Count + 1, Steps = steps };
                Stages.Add(info);
                stageRows[info] = row;
                stageThinking[info] = [];
                return info;
            }

            if (staged)
            {
                var groups = new List<(int Stage, List<TurnStepRecord> Records)>();
                var byStage = new Dictionary<int, List<TurnStepRecord>>();
                for (var i = 0; i < recorded.Count; i++)
                {
                    var rec = recorded[i];
                    if (!byStage.TryGetValue(rec.Stage, out var group))
                    {
                        byStage[rec.Stage] = group = [];
                        groups.Add((rec.Stage, group));
                    }

                    group.Add(rec);
                }

                groups.Sort(static (left, right) => left.Stage.CompareTo(right.Stage));
                var next = 0;
                StageInfo? previous = null;
                for (var g = 0; g < groups.Count; g++)
                {
                    var group = groups[g].Records;
                    StageInfo? target = null;
                    var hasTool = false;
                    for (var r = 0; r < group.Count; r++)
                    {
                        if (group[r].Kind != TurnStepKind.Tool)
                        {
                            continue;
                        }

                        hasTool = true;
                        if (!string.IsNullOrEmpty(group[r].CallId) &&
                            callStage.TryGetValue(group[r].CallId, out var known))
                        {
                            target = known;
                            break;
                        }
                    }

                    if (target is null || !usedStages.Add(target))
                    {
                        while (next < Stages.Count && usedStages.Contains(Stages[next]))
                        {
                            next++;
                        }

                        if (next < Stages.Count)
                        {
                            target = Stages[next];
                            usedStages.Add(target);
                            next++;
                        }
                        else if (!hasTool && previous is not null)
                        {
                            // A recorded segment holding nothing but reasoning is a thought chunk the answer stream
                            // interleaved (ACP agents send agent_thought_chunk between agent_message_chunks, while the
                            // stored message merges the chunks into one thinking block ahead of one text block): it
                            // belongs to the card above the answer, never to a card of its own after the answer.
                            plans[previous].AddRange(group);
                            continue;
                        }
                        else
                        {
                            target = CreateStage();
                            usedStages.Add(target);
                        }
                    }

                    plans[target] = group;
                    previous = target;
                }
            }
            else
            {
                if (Stages.Count == 0)
                {
                    CreateStage();
                }

                StageInfo? current = null;
                List<TurnStepRecord>? pending = null;
                for (var i = 0; i < recorded.Count; i++)
                {
                    var rec = recorded[i];
                    if (rec.Kind != TurnStepKind.Tool)
                    {
                        (pending ??= []).Add(rec);
                        continue;
                    }

                    StageInfo? target = null;
                    if (!string.IsNullOrEmpty(rec.CallId) && callStage.TryGetValue(rec.CallId, out var known))
                    {
                        target = known;
                    }

                    target ??= current ?? Stages[0];
                    current = target;
                    if (!plans.TryGetValue(target, out var group))
                    {
                        plans[target] = group = [];
                    }

                    if (pending is not null)
                    {
                        group.AddRange(pending);
                        pending = null;
                    }

                    group.Add(rec);
                }

                if (pending is not null)
                {
                    var target = current ?? Stages[0];
                    if (!plans.TryGetValue(target, out var group))
                    {
                        plans[target] = group = [];
                    }

                    group.AddRange(pending);
                }
            }

            var globalThinking = new Queue<ForgeStepItem>(allThinking);
            var stageThinkingQueues = new Dictionary<StageInfo, Queue<ForgeStepItem>>();
            if (staged)
            {
                foreach (var pair in stageThinking)
                {
                    stageThinkingQueues[pair.Key] = new Queue<ForgeStepItem>(pair.Value);
                }
            }

            var keptStageRows = new HashSet<ForgeTranscriptItem>();
            var finalStages = new List<StageInfo>();
            var createdThinking = 0;
            var createdTools = 0;
            for (var i = 0; i < Stages.Count; i++)
            {
                var stage = Stages[i];
                if (!plans.TryGetValue(stage, out var records) || records.Count == 0)
                {
                    continue;
                }

                var newSteps = new List<ForgeStepItem>(records.Count);
                for (var r = 0; r < records.Count; r++)
                {
                    var rec = records[r];
                    ForgeStepItem? step = null;
                    if (rec.Kind == TurnStepKind.Tool)
                    {
                        if (!string.IsNullOrEmpty(rec.CallId))
                        {
                            toolStepsByCall.TryGetValue(rec.CallId, out step);
                        }

                        if (step is null)
                        {
                            createdTools++;
                            step = new ForgeStepItem
                            {
                                Id = !string.IsNullOrEmpty(rec.CallId)
                                    ? rec.CallId
                                    : "rec_tool_" + createdTools.ToString(CultureInfo.InvariantCulture),
                                Family = InferStepFamily(rec.Name),
                                Title = string.IsNullOrEmpty(rec.Name) ? ForgeTranscriptLocalization.ToolTitle : rec.Name,
                                TargetSummary = string.Empty,
                                DurationText = string.Empty,
                                TextState = ForgeStepTextState.None,
                                IsCompleted = true,
                            };
                        }
                    }
                    else
                    {
                        if (staged)
                        {
                            if (stageThinkingQueues.TryGetValue(stage, out var queue) && queue.Count > 0)
                            {
                                step = queue.Dequeue();
                            }
                        }
                        else if (globalThinking.Count > 0)
                        {
                            step = globalThinking.Dequeue();
                        }

                        if (step is null)
                        {
                            createdThinking++;
                            step = new ForgeStepItem
                            {
                                Id = "rec_think_" + createdThinking.ToString(CultureInfo.InvariantCulture),
                                Family = ForgeStepFamily.Thinking,
                                Title = ForgeTranscriptLocalization.ReasoningTitle,
                                TargetSummary = string.Empty,
                                DurationText = string.Empty,
                                TextState = ForgeStepTextState.None,
                                IsCompleted = true,
                            };
                        }
                    }

                    var durMs = Math.Max(1.0, rec.Duration.TotalMilliseconds);
                    step.DurationMs = durMs;
                    step.DurationText = FormatElapsed(durMs / 1000.0);
                    step.TextState = ForgeStepTextState.None;
                    step.IsCompleted = true;
                    step.IsAwaitingApproval = false;
                    step.HasError = rec.Status is TurnStepStatus.Error or TurnStepStatus.Denied;
                    step.IsDenied = rec.Status == TurnStepStatus.Denied;
                    step.IsBackgroundJob = rec.Background;
                    newSteps.Add(step);
                }

                if (newSteps.Count == 0)
                {
                    continue;
                }

                stage.Steps = newSteps;
                finalStages.Add(stage);
                keptStageRows.Add(stageRows[stage]);
            }

            foreach (var pair in stageRows)
            {
                if (!keptStageRows.Contains(pair.Value))
                {
                    Rows.Remove(pair.Value);
                }
            }

            Stages.Clear();
            Stages.AddRange(finalStages);
            var stageIndex = 0;
            var stepCount = 0;
            var toolCount = 0;
            for (var i = 0; i < finalStages.Count; i++)
            {
                var stage = finalStages[i];
                var row = stageRows[stage];
                stage.StageIndex = ++stageIndex;
                stage.RowIndex = Rows.IndexOf(row);
                stage.ToolCount = 0;
                for (var s = 0; s < stage.Steps.Count; s++)
                {
                    stepCount++;
                    if (stage.Steps[s].Family != ForgeStepFamily.Thinking)
                    {
                        stage.ToolCount++;
                        toolCount++;
                    }
                }

                row.StageIndex = stageIndex;
                row.Steps = stage.Steps;
            }

            _stageCount = stageIndex;
            _stepCount = stepCount;
            _toolCount = Math.Max(_toolCount, toolCount);
        }

        public void FinalizeAndAppend(
            List<ForgeTranscriptItem> result,
            IReadOnlyList<TurnMetric>? metrics,
            Dictionary<long, TurnMetric>? metricsByLastSeq,
            long? latestCompletedCompactionSeq,
            string? modelBadge,
            Func<TokenUsage, string?, string?, string?>? resolveCost)
        {
            SealResponse(intermediate: false);
            SealStage();

            TurnMetric? matched = null;
            if (metricsByLastSeq is not null && metricsByLastSeq.Count > 0)
            {
                if (LastSeq > 0 && metricsByLastSeq.TryGetValue(LastSeq, out var bySeq))
                {
                    matched = bySeq;
                }
                else if (Metric is not null && Metric.LastSeq is { } metricLast && metricLast >= FirstSeq && metricLast <= Math.Max(LastSeq, Metric.LastSeq ?? 0))
                {
                    matched = Metric;
                }
            }
            else if (Metric is not null)
            {
                matched = Metric;
            }

            Metric = matched;

            if (matched is not null && !string.IsNullOrWhiteSpace(matched.StepsJson))
            {
                ApplyRecordedStepMetrics(matched.StepsJson);
            }

            var effectiveStart = matched is not null && matched.StartedAt != default ? matched.StartedAt : _startedAt;
            var effectiveEnd = matched is not null && matched.EndedAt >= effectiveStart
                ? matched.EndedAt
                : _lastEventAt >= effectiveStart ? _lastEventAt : effectiveStart;
            var elapsed = matched is not null && matched.EndedAt >= matched.StartedAt
                ? matched.EndedAt - matched.StartedAt
                : effectiveEnd - effectiveStart;
            var elapsedSeconds = Math.Max(0.0, elapsed.TotalSeconds);

            var status = matched?.Status switch
            {
                TurnMetricStatus.Failed => ForgeTurnStatus.Failed,
                TurnMetricStatus.Stopped => ForgeTurnStatus.Stopped,
                TurnMetricStatus.Limit => ForgeTurnStatus.Limit,
                _ => ForgeTurnStatus.Completed,
            };

            var badge = ForgeTranscriptLocalization.TurnBadge(status);

            var toolCount = _toolCount;
            if (matched?.ToolCalls is { } recordedTools && recordedTools > toolCount)
            {
                toolCount = recordedTools;
            }

            // Build stage headers and segments after metrics application.
            for (var i = 0; i < Stages.Count; i++)
            {
                var stage = Stages[i];
                var row = Rows[stage.RowIndex];
                var stageElapsedSec = SumStageDurationSeconds(stage.Steps);
                var stageName = PickDominantStageName(stage.Steps);
                row.Steps = stage.Steps;
                row.Segments = BuildSegmentsFromSteps(stage.Steps, stageElapsedSec);
                row.Round = Number;
                row.StepSummaryText = BuildStageHeaderText(stage.StageIndex, stageName, stage.Steps.Count, stage.ToolCount, stageElapsedSec);
                row.StageElapsedSeconds = stageElapsedSec;
                row.ElapsedText = FormatElapsed(stageElapsedSec);
                row.TurnStatus = status == ForgeTurnStatus.Failed || stage.Steps.Any(static s => s.HasError)
                    ? ForgeTurnStatus.Failed
                    : ForgeTurnStatus.Completed;
                row.TurnStatusBadge = string.Empty;
                row.SetRefresh(ForgeTranscriptRefreshKind.Stage);
            }

            var round = Number;
            var subAgent = _subAgent;
            var gapValue = _gap;
            var roundLabel = !subAgent && round > 0 ? ForgeTranscriptLocalization.RoundLabel(round) : string.Empty;
            var timeText = _startedAt != default
                ? _startedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : _userTimeText;
            var gapText = gapValue is { } gap && gap > TimeSpan.Zero ? ForgeTranscriptLocalization.GapLabel(gap) : string.Empty;
            var stepCount = _stepCount;
            var stageCount = _stageCount;
            var elapsedTotal = elapsedSeconds;
            var metaText = BuildTurnMetaText(roundLabel, gapText, timeText, stepCount, stageCount, toolCount, elapsedTotal);

            var metaRow = new ForgeTranscriptItem
            {
                Id = "meta_" + (_turnId ?? _userSeq).ToString(CultureInfo.InvariantCulture),
                Kind = ForgeTranscriptRowKind.TurnMeta,
                Seq = _turnId ?? _userSeq,
                Round = round,
                TurnStatus = status,
                TurnStatusBadge = badge,
                TurnHeaderMeta = metaText,
                Timestamp = timeText,
            };
            metaRow.SetRefresh(
                ForgeTranscriptRefreshKind.TurnMeta,
                new ForgeTurnMetaRefresh(subAgent, round, gapValue, timeText, stepCount, stageCount, toolCount, elapsedTotal));

            ForgeTranscriptItem? userRow = null;
            if (HasUser)
            {
                userRow = new ForgeTranscriptItem
                {
                    Id = "msg_" + _userSeq.ToString(CultureInfo.InvariantCulture) + "_user",
                    Kind = ForgeTranscriptRowKind.UserMessage,
                    Seq = _userSeq,
                    Round = round,
                    RoundLabel = roundLabel,
                    GapLabel = gapText,
                    At = _startedAt,
                    Timestamp = timeText,
                    AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
                    Text = _userText,
                    Attachments = _userAttachments.Count > 0 ? _userAttachments : null,
                    MentionBlocks = _userMentions.Count > 0 ? _userMentions : null,
                    CanCopy = _userText.Length > 0,
                    CanFork = !subAgent,
                    CanRevert = !subAgent,
                };
                userRow.SetRefresh(
                    ForgeTranscriptRefreshKind.UserMessage,
                    new ForgeUserMessageRefresh(subAgent, round, gapValue));
            }

            if (userRow is not null)
            {
                result.Add(userRow);
            }

            result.Add(metaRow);
            result.AddRange(Rows);

            if (status is ForgeTurnStatus.Failed or ForgeTurnStatus.Stopped or ForgeTurnStatus.Limit)
            {
                var error = matched?.Error;
                var footnote = status switch
                {
                    ForgeTurnStatus.Failed => string.IsNullOrWhiteSpace(error) ? SessionStrings.TurnFailedUnknown : error!,
                    ForgeTurnStatus.Stopped => SessionStrings.TurnStatusStopped,
                    _ => SessionStrings.TurnLimitReached,
                };
                var footnoteRow = new ForgeTranscriptItem
                {
                    Id = "footnote_" + (_turnId ?? _userSeq).ToString(CultureInfo.InvariantCulture),
                    Kind = ForgeTranscriptRowKind.TurnFootnote,
                    Seq = _turnId ?? _userSeq,
                    Round = Number,
                    TurnStatus = status,
                    TurnFootnoteText = footnote,
                    Text = footnote,
                };
                footnoteRow.SetRefresh(
                    ForgeTranscriptRefreshKind.TurnFootnote,
                    new ForgeFootnoteRefresh(error, 0, 0, string.Empty));
                result.Add(footnoteRow);
            }

            var usage = _savedUsage?.ToUsage() ?? TokenUsage.Empty;
            var hasUsage = _savedUsage is not null;
            var dividerUsage = hasUsage ? usage : (TokenUsage?)null;
            if (dividerUsage is null &&
                matched is not null &&
                (matched.InputTokens is not null || matched.OutputTokens is not null ||
                 matched.CacheReadTokens is not null || matched.CacheWriteTokens is not null ||
                 matched.CacheWrite1hTokens is not null))
            {
                dividerUsage = new TokenUsage(
                    matched.InputTokens ?? 0,
                    matched.OutputTokens ?? 0,
                    matched.CacheReadTokens ?? 0,
                    matched.CacheWriteTokens ?? 0,
                    matched.CacheWrite1hTokens ?? 0);
            }

            var dividerInput = dividerUsage?.InputTokens ?? matched?.InputTokens;
            var dividerOutput = dividerUsage?.OutputTokens ?? matched?.OutputTokens;
            var dividerCacheRead = dividerUsage?.CacheReadTokens ?? matched?.CacheReadTokens;
            var dividerCacheWrite = dividerUsage?.CacheWriteTokens ?? matched?.CacheWriteTokens;
            var dividerCacheWrite1h = dividerUsage?.CacheWrite1hTokens ?? matched?.CacheWrite1hTokens;
            var dividerStream = matched?.StreamElapsed ?? TimeSpan.Zero;
            var dividerError = matched?.Error;
            var costProvider = matched?.Provider;
            var costModel = matched?.Model;
            var costEffort = matched?.Effort;
            if (!string.IsNullOrEmpty(_modelKey) && (string.IsNullOrEmpty(costModel) || costEffort is null))
            {
                var modelParts = _modelKey.Split('\u001f');
                if (modelParts.Length >= 2)
                {
                    if (string.IsNullOrEmpty(costModel))
                    {
                        costProvider = string.IsNullOrEmpty(costProvider) ? modelParts[0] : costProvider;
                        costModel = modelParts[1];
                    }

                    if (costEffort is null && modelParts.Length >= 3 &&
                        Enum.TryParse(modelParts[2], ignoreCase: false, out ThinkingEffort parsedEffort) &&
                        Enum.IsDefined(parsedEffort))
                    {
                        costEffort = parsedEffort;
                    }
                }
            }

            var dividerRefresh = new ForgeDividerRefresh(
                status,
                dividerUsage,
                dividerStream,
                dividerError,
                dividerInput,
                dividerOutput,
                dividerCacheRead,
                dividerCacheWrite,
                dividerCacheWrite1h,
                dividerUsage is { } dividerSpendUsage
                    ? resolveCost?.Invoke(dividerSpendUsage, costProvider, costModel)
                    : null);
            var dividerRow = new ForgeTranscriptItem
            {
                Id = "divider_" + (_turnId ?? _userSeq).ToString(CultureInfo.InvariantCulture),
                Kind = ForgeTranscriptRowKind.SystemDivider,
                Seq = _turnId ?? _userSeq,
                Round = Number,
                Timestamp = timeText,
                DividerHasFailed = status != ForgeTurnStatus.Completed,
                DividerModelLabel = matched is not null && !string.IsNullOrEmpty(matched.Model)
                    ? BuildModelLabel(matched.Provider, matched.Model, costEffort)
                    : !string.IsNullOrEmpty(costModel)
                        ? BuildModelLabel(costProvider, costModel, costEffort)
                        : modelBadge ?? string.Empty,
            };
            dividerRow.SetRefresh(ForgeTranscriptRefreshKind.Divider, dividerRefresh);
            ForgeTranscriptLocalization.ApplyDivider(dividerRow, dividerRefresh);
            result.Add(dividerRow);

            // Rail continuity within the turn: user bubble -> meta -> blocks -> footnote.
            SetRailFlags(result, userRow, metaRow, Rows, status);
        }

        private static void SetRailFlags(
            List<ForgeTranscriptItem> result,
            ForgeTranscriptItem? userRow,
            ForgeTranscriptItem metaRow,
            List<ForgeTranscriptItem> rows,
            ForgeTurnStatus status)
        {
            if (userRow is not null)
            {
                userRow.HasRailBelow = true;
            }

            metaRow.HasRailAbove = false;
            metaRow.HasRailBelow = true;
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].HasRailAbove = true;
                rows[i].HasRailBelow = i < rows.Count - 1;
            }
        }
    }

    public static List<ForgeTranscriptItem> MapMessages(
        IReadOnlyList<StoredMessage> messages,
        IReadOnlyList<CompactionRecord>? compactions = null,
        long? latestCompletedCompactionSeq = null,
        IReadOnlyList<TurnMetric>? turnMetrics = null,
        bool subAgent = false,
        string? modelBadge = null,
        long turnsBefore = 0,
        Func<TokenUsage, string?, string?, string?>? resolveCost = null)
    {
        var result = new List<ForgeTranscriptItem>(messages.Count * 2 + (compactions?.Count ?? 0) * 2 + 8);
        if (messages.Count == 0 && (compactions is null || compactions.Count == 0))
        {
            return result;
        }

        Dictionary<long, TurnMetric>? metricsByLastSeq = null;
        TurnMetric[]? sortedSeqMetrics = null;
        if (turnMetrics is { Count: > 0 })
        {
            var seqList = new List<TurnMetric>(turnMetrics.Count);
            metricsByLastSeq = new Dictionary<long, TurnMetric>(turnMetrics.Count);
            for (var i = 0; i < turnMetrics.Count; i++)
            {
                var metric = turnMetrics[i];
                if (metric.LastSeq is { } seq)
                {
                    metricsByLastSeq[seq] = metric;
                    seqList.Add(metric);
                }
            }

            if (seqList.Count > 0)
            {
                seqList.Sort(static (a, b) => a.LastSeq!.Value.CompareTo(b.LastSeq!.Value));
                sortedSeqMetrics = seqList.ToArray();
            }
        }

        CompactionRecord[]? orderedCompactions = null;
        if (compactions is { Count: > 0 })
        {
            orderedCompactions = [.. compactions];
            Array.Sort(orderedCompactions, static (a, b) => a.Seq.CompareTo(b.Seq));
        }

        // Pre-scan tool results by call id (text, error, images, footer) so assistant calls map in one pass.
        Dictionary<string, MappedToolResult>? toolResults = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var stored = messages[i];
            if (stored.Message.Role != MessageRole.Tool)
            {
                continue;
            }

            foreach (var block in stored.Message.Content)
            {
                if (block is ToolResultBlock tr)
                {
                    toolResults ??= new Dictionary<string, MappedToolResult>(StringComparer.Ordinal);
                    toolResults[tr.CallId] = BuildMappedResult(tr, stored.Seq, stored.At);
                }
            }
        }

        // Messages before the first mapped page may not matter for pairing; keep metrics pointers.
        var metricIndex = 0;
        var compactionIndex = 0;
        var roundSeed = (int)Math.Min(int.MaxValue, Math.Max(0, turnsBefore));
        var turnNumber = roundSeed;
        var lastUserAt = (DateTimeOffset?)null;
        TurnBuilder? turn = null;
        var turnOpen = false;
        var questions = new List<(ForgeQuestionPrompt Prompt, int RowIndex)>();
        var segments = new List<(TurnBuilder? Turn, ForgeTranscriptItem? Row)>();

        void FlushTurn()
        {
            if (turn is not null)
            {
                segments.Add((turn, null));
                turn = null;
                turnOpen = false;
                questions.Clear();
            }
        }

        void EmitStandalone(ForgeTranscriptItem row) => segments.Add((null, row));

        void EmitCompaction(CompactionRecord record, bool inCard)
        {
            if (inCard && turn is not null)
            {
                turn.AddCompaction(BuildCompactionRow(record, latestCompletedCompactionSeq));
                return;
            }

            FlushTurn();
            EmitStandalone(BuildCompactionRow(record, latestCompletedCompactionSeq));
        }

        TurnMetric? CoveredMetric(long seq)
        {
            if (sortedSeqMetrics is null)
            {
                return null;
            }

            while (metricIndex < sortedSeqMetrics.Length && sortedSeqMetrics[metricIndex].LastSeq!.Value < seq)
            {
                metricIndex++;
            }

            return metricIndex < sortedSeqMetrics.Length ? sortedSeqMetrics[metricIndex] : null;
        }

        bool InCard(CompactionRecord record)
        {
            if (turn is null)
            {
                return false;
            }

            if (metricIndex < (sortedSeqMetrics?.Length ?? 0))
            {
                return sortedSeqMetrics![metricIndex].LastSeq is { } last && last >= record.Seq;
            }

            return turnOpen;
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var stored = messages[i];

            while (orderedCompactions is not null && compactionIndex < orderedCompactions.Length && orderedCompactions[compactionIndex].Seq < stored.Seq)
            {
                var comp = orderedCompactions[compactionIndex++];
                EmitCompaction(comp, InCard(comp));
            }

            var msg = stored.Message;
            var timeText = stored.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var covered = CoveredMetric(stored.Seq);
            var strict = covered is not null;

            switch (msg.Role)
            {
                case MessageRole.User:
                {
                    if (msg.Kind == MessageKind.Synthetic && ForgeSyntheticNotice.TryCreate(msg) is { } synthetic)
                    {
                        var insideCard = turn is not null && strict && turnOpen && turn.Metric == covered;
                        if (insideCard)
                        {
                            turn!.AddSyntheticNotice(synthetic, stored.Seq, stored.At);
                        }
                        else
                        {
                            FlushTurn();
                            EmitStandalone(BuildSyntheticNoticeRow(synthetic, stored.Seq, timeText, stored.At));
                        }

                        break;
                    }

                    if (msg.Kind == MessageKind.Shell)
                    {
                        var shellCommand = msg.ShellCommand ?? string.Empty;
                        var shellOutput = CompactText(ShellOutputOf(msg), 600);
                        var text = SessionStrings.SessionShellFinished(shellCommand, shellOutput);
                        if (turn is not null && strict && turnOpen && turn.Metric == covered)
                        {
                            turn.AddNotice(text, isError: false, seq: stored.Seq,
                                refreshKind: ForgeTranscriptRefreshKind.ShellFinished,
                                refreshState: new ForgePairTextRefresh(shellCommand, shellOutput));
                        }
                        else
                        {
                            FlushTurn();
                            var row = BuildNoticeRow(text, stored.Seq, timeText, isError: false);
                            row.SetRefresh(ForgeTranscriptRefreshKind.ShellFinished, new ForgePairTextRefresh(shellCommand, shellOutput));
                            EmitStandalone(row);
                        }

                        break;
                    }

                    if (msg.Kind == MessageKind.LocationSwitched)
                    {
                        var directory = msg.Directory ?? string.Empty;
                        var text = SessionStrings.SessionWorkingDirectoryChanged(directory);
                        if (turn is not null && strict && turnOpen && turn.Metric == covered)
                        {
                            turn.AddNotice(text, isError: false, seq: stored.Seq,
                                refreshKind: ForgeTranscriptRefreshKind.LocationChanged,
                                refreshState: directory);
                        }
                        else
                        {
                            FlushTurn();
                            var row = BuildNoticeRow(text, stored.Seq, timeText, isError: false);
                            row.SetRefresh(ForgeTranscriptRefreshKind.LocationChanged, directory);
                            EmitStandalone(row);
                        }

                        break;
                    }

                    var attachments = BuildAttachments(msg.Content, "att_", stored.Seq);
                    var mentions = ExtractMentionBlocks(msg.Content);
                    var textBody = msg.Kind == MessageKind.Skill
                        ? msg.Description is { Length: > 0 } desc
                            ? desc
                            : SessionStrings.SessionSkillActivated(msg.SkillName ?? string.Empty)
                        : StripOrchestration(ExtractUserText(msg.Content));
                    if (textBody.Length == 0 && attachments.Count == 0)
                    {
                        break;
                    }

                    var midTurn = turn is not null && strict && turnOpen && turn.Metric == covered;
                    if (midTurn)
                    {
                        var shown = textBody.Length == 0 ? string.Empty : CompactText(textBody, 160);
                        var names = MessageAttachmentNames(attachments);
                        var noticeText = ForgeTranscriptLocalization.InterjectedNotice(shown, names);
                        turn!.AddNotice(noticeText, isError: false, fromUser: true, fullText: textBody.Length > 0 ? textBody : null, seq: stored.Seq,
                            refreshKind: ForgeTranscriptRefreshKind.Interjected,
                            refreshState: new ForgeInterjectedRefresh(shown, names));
                        turn.LastSeq = Math.Max(turn.LastSeq, stored.Seq);
                        break;
                    }

                    FlushTurn();
                    turnNumber++;
                    TimeSpan? gap = null;
                    if (lastUserAt is { } previous)
                    {
                        if (stored.At > previous)
                        {
                            gap = stored.At - previous;
                            lastUserAt = stored.At;
                        }
                    }
                    else
                    {
                        lastUserAt = stored.At;
                    }

                    turn = new TurnBuilder(
                        subAgent,
                        stored.Seq,
                        textBody,
                        attachments,
                        mentions,
                        stored.At,
                        timeText,
                        gap,
                        turnId: stored.Seq);
                    turn.Number = turnNumber;
                    turn.Metric = covered;
                    turn.Open = true;
                    turnOpen = true;
                    questions.Clear();
                    break;
                }

                case MessageRole.Assistant:
                {
                    if (turn is null)
                    {
                        if (!subAgent)
                        {
                            turnNumber++;
                        }

                        turn = new TurnBuilder(
                            subAgent,
                            0,
                            string.Empty,
                            [],
                            [],
                            stored.At,
                            timeText,
                            null,
                            turnId: stored.Seq)
                        {
                            Number = subAgent ? 0 : turnNumber,
                            Metric = covered,
                        };
                    }

                    turn.LastSeq = Math.Max(turn.LastSeq, stored.Seq);

                    var hasToolCall = false;
                    var thinkingBlockIndex = 0;
                    foreach (var block in msg.Content)
                    {
                        switch (block)
                        {
                            case ThinkingBlock thinking when !string.IsNullOrWhiteSpace(thinking.Text):
                                turn.AddThinking(thinking, stored.At, stored.Seq, thinkingBlockIndex++);
                                break;

                            case TextBlock text when !string.IsNullOrEmpty(text.Text):
                                turn.AddText(text.Text, stored.At, stored.Seq);
                                break;

                            case ToolCallBlock call:
                                hasToolCall = true;
                                MappedToolResult? mappedResult = null;
                                toolResults?.TryGetValue(call.Id, out mappedResult);
                                turn.AddToolCall(call, mappedResult, string.Empty, string.Empty, stored.At, stored.Seq, questions);
                                break;
                        }
                    }

                    if (stored.Usage is { } usage && (usage.InputTokens > 0 || usage.OutputTokens > 0 || usage.CacheReadTokens > 0))
                    {
                        turn.AddUsage(usage, stored.ModelKey);
                    }

                    turnOpen = hasToolCall;
                    break;
                }

                case MessageRole.Tool:
                {
                    if (turn is null)
                    {
                        break;
                    }

                    turn.LastSeq = Math.Max(turn.LastSeq, stored.Seq);
                    foreach (var block in msg.Content)
                    {
                        if (block is not ToolResultBlock tr)
                        {
                            continue;
                        }

                        var mapped = toolResults is not null && toolResults.TryGetValue(tr.CallId, out var existing)
                            ? existing
                            : BuildMappedResult(tr, stored.Seq, stored.At);

                        // Update the question receipt for ask_user_question results already mapped.
                        var questionHit = false;
                        for (var q = 0; q < questions.Count; q++)
                        {
                            if (string.Equals(questions[q].Prompt.RequestId, "q_" + tr.CallId, StringComparison.Ordinal))
                            {
                                ApplyQuestionResult(questions[q].Prompt, mapped);
                                var row = turn.Rows[questions[q].RowIndex];
                                var questionPrompt = questions[q].Prompt;
                                row.QuestionIsAnswered = questionPrompt.State != ForgeQuestionState.Pending;
                                row.QuestionAnswerSummary = questionPrompt.AnswerSummary;
                                row.SetRefresh(ForgeTranscriptRefreshKind.Question);
                                questionHit = true;
                                break;
                            }
                        }

                        if (questionHit)
                        {
                            continue;
                        }

                        // If the call was mapped, update its step's error/result lazily; late results without a call row are added.
                        if (!turn.HasToolStep(tr.CallId))
                        {
                            turn.CompleteLateTool(mapped, string.Empty, stored.At);
                        }
                    }

                    turnOpen = true;
                    break;
                }

                case MessageRole.System:
                {
                    var text = ExtractTextAll(msg.Content);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var title = msg.Description ?? Loc.Instance["session.systemNotice"];
                        if (turn is not null && turnOpen)
                        {
                            turn.AddNotice(title + "\n" + text, isError: false, seq: stored.Seq,
                                refreshKind: ForgeTranscriptRefreshKind.NoticePair,
                                refreshState: new ForgePairTextRefresh(title, text));
                        }
                        else
                        {
                            var noticeRow = BuildNoticeRow(title + "\n" + text, stored.Seq, timeText, isError: false);
                            noticeRow.SetRefresh(ForgeTranscriptRefreshKind.NoticePair, new ForgePairTextRefresh(title, text));
                            EmitStandalone(noticeRow);
                        }
                    }

                    break;
                }
            }
        }

        FlushTurn();

        if (orderedCompactions is not null)
        {
            while (compactionIndex < orderedCompactions.Length)
            {
                var comp = orderedCompactions[compactionIndex++];
                segments.Add((null, BuildCompactionRow(comp, latestCompletedCompactionSeq)));
            }
        }

        // A page's round numbers stay one sequence: the replay count orders them, while the metrics rows name the
        // absolute turn numbers. The rows can only correct where the sequence starts, once for the whole page, and
        // only when every paired card derives the same offset (mirroring TranscriptReplay's ShiftRoundNumbers).
        var shift = 0;
        if (metricsByLastSeq is { Count: > 0 })
        {
            var paired = 0;
            int? turnsBeforePage = null;
            var turnsBeforeAgree = true;
            for (var s = 0; s < segments.Count; s++)
            {
                if (segments[s].Turn is not { } candidate || candidate.Number <= 0 || candidate.LastSeq <= 0)
                {
                    continue;
                }

                if (!metricsByLastSeq.TryGetValue(candidate.LastSeq, out var metric))
                {
                    continue;
                }

                var derived = metric.Turn - (candidate.Number - roundSeed);
                if (turnsBeforePage is not { } known)
                {
                    turnsBeforePage = derived;
                }
                else if (known != derived)
                {
                    turnsBeforeAgree = false;
                }

                paired++;
            }

            if (paired > 0 && turnsBeforeAgree && turnsBeforePage is { } baseTurn)
            {
                shift = baseTurn - roundSeed;
            }
        }

        if (shift != 0)
        {
            for (var s = 0; s < segments.Count; s++)
            {
                if (segments[s].Turn is { } candidate && candidate.Number > 0)
                {
                    candidate.Number += shift;
                }
            }
        }

        for (var s = 0; s < segments.Count; s++)
        {
            var segment = segments[s];
            if (segment.Turn is { } finalized)
            {
                finalized.FinalizeAndAppend(result, turnMetrics, metricsByLastSeq, latestCompletedCompactionSeq, modelBadge, resolveCost);
            }
            else if (segment.Row is { } row)
            {
                result.Add(row);
            }
        }

        var hasCompletedDivider = false;
        for (var i = 0; i < result.Count; i++)
        {
            var row = result[i];
            if (row.Kind == ForgeTranscriptRowKind.CompactionDivider && row.CompactionKind == ForgeCompactionKind.Divider)
            {
                hasCompletedDivider = true;
                break;
            }
        }

        NormalizeCompactionBoundaryRows(result, promoteNewestCompleted: hasCompletedDivider);
        return result;
    }

    private static string ShellOutputOf(ChatMessage message)
    {
        var text = ExtractTextAll(message.Content);
        const string marker = "\n\nOutput:\n";
        var index = text.LastIndexOf(marker, StringComparison.Ordinal);
        return index >= 0 ? text[(index + marker.Length)..] : text;
    }

    private static string ExtractUserText(IReadOnlyList<ContentBlock> blocks)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is TextBlock text && !TextAttachment.IsAttachment(text))
            {
                if (sb.Length > 0)
                {
                    sb.Append("\n\n");
                }

                sb.Append(text.Text);
            }
            else if (blocks[i] is TextBlock mention && TextAttachment.TryParse(mention.Text, out _, out _))
            {
                // Inline text attachments are shown as chips, not typed prose.
            }
        }

        return sb.ToString();
    }

    private static string ExtractTextAll(IReadOnlyList<ContentBlock> blocks)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is TextBlock text)
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(text.Text);
            }
        }

        return sb.ToString();
    }

    internal static IReadOnlyList<ForgeMessageAttachment> BuildAttachments(IReadOnlyList<ContentBlock> blocks, string idPrefix = "att_", long messageSeq = 0)
    {
        List<ForgeMessageAttachment>? list = null;
        var index = 0;
        var lazyFromStore = messageSeq > 0;
        for (var blockIndex = 0; blockIndex < blocks.Count; blockIndex++)
        {
            var block = blocks[blockIndex];
            ForgeMessageAttachment? item = null;
            switch (block)
            {
                case ImageBlock img:
                    item = new ForgeMessageAttachment
                    {
                        Id = idPrefix + "i_" + (index++).ToString(CultureInfo.InvariantCulture),
                        IsImage = true,
                        Name = img.Name ?? Loc.Instance["session.attachments.kind.image"],
                        MediaType = img.MediaType,
                        MetaText = img.Name ?? img.MediaType,
                        Base64Data = lazyFromStore ? null : img.Data,
                        SourceBlock = lazyFromStore ? null : block,
                        MessageSeq = messageSeq,
                        BlockIndex = blockIndex,
                    };
                    break;

                case FileBlock file:
                    item = new ForgeMessageAttachment
                    {
                        Id = idPrefix + "f_" + (index++).ToString(CultureInfo.InvariantCulture),
                        IsImage = false,
                        Name = file.Name ?? Loc.Instance["files.name"],
                        MediaType = file.MediaType,
                        MetaText = FormatByteSize(file.Media?.SizeBytes ?? EstimateBase64Bytes(file.Data)),
                        Base64Data = lazyFromStore ? null : file.Data,
                        SourceBlock = lazyFromStore ? null : block,
                        MessageSeq = messageSeq,
                        BlockIndex = blockIndex,
                    };
                    break;

                case TextBlock text when TextAttachment.IsAttachment(text) && TextAttachment.TryParse(text.Text, out var name, out var bytes):
                    item = new ForgeMessageAttachment
                    {
                        Id = idPrefix + "t_" + (index++).ToString(CultureInfo.InvariantCulture),
                        IsImage = false,
                        Name = name,
                        MediaType = "text/plain",
                        MetaText = FormatByteSize(bytes),
                        SourceBlock = lazyFromStore ? null : block,
                        MessageSeq = messageSeq,
                        BlockIndex = blockIndex,
                    };
                    break;
            }

            if (item is not null)
            {
                (list ??= []).Add(item);
            }
        }

        return list ?? (IReadOnlyList<ForgeMessageAttachment>)[];
    }

    private static long EstimateBase64Bytes(string base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return 0;
        }

        var padding = base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0;
        return Math.Max(0, (base64.Length * 3L) / 4 - padding);
    }

    private static string FormatByteSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        >= 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => bytes.ToString(CultureInfo.InvariantCulture) + " B",
    };

    private static IReadOnlyList<ContentBlock> ExtractMentionBlocks(IReadOnlyList<ContentBlock> blocks)
    {
        List<ContentBlock>? list = null;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is FileMentionBlock or AgentMentionBlock or SkillMentionBlock or SessionMentionBlock)
            {
                (list ??= []).Add(blocks[i]);
            }
        }

        return list ?? (IReadOnlyList<ContentBlock>)[];
    }

    private static string StripOrchestration(string text)
    {
        const string open = "<orchestration>";
        const string close = "</orchestration>";
        if (!text.StartsWith(open, StringComparison.Ordinal))
        {
            return text;
        }

        var end = text.IndexOf(close, StringComparison.Ordinal);
        return end < 0 ? text : text[(end + close.Length)..].TrimStart('\n', '\r');
    }

    private static string[] MessageAttachmentNames(IReadOnlyList<ForgeMessageAttachment> attachments)
    {
        if (attachments.Count == 0)
        {
            return [];
        }

        var names = new string[attachments.Count];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = attachments[i].Name;
        }

        return names;
    }

    private static MappedToolResult BuildMappedResult(ToolResultBlock tr, long seq, DateTimeOffset at)
    {
        var text = tr.Text;
        var blocks = tr.Blocks;
        List<ForgeMessageAttachment>? images = null;
        var index = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is ImageBlock img)
            {
                (images ??= []).Add(new ForgeMessageAttachment
                {
                    Id = "toolimg_" + seq.ToString(CultureInfo.InvariantCulture) + "_" + (index++).ToString(CultureInfo.InvariantCulture),
                    IsImage = true,
                    Name = img.Name ?? Loc.Instance["session.attachments.kind.image"],
                    MediaType = img.MediaType,
                    MetaText = img.Name ?? img.MediaType,
                    Base64Data = seq > 0 ? null : img.Data,
                    SourceBlock = seq > 0 ? null : img,
                    MessageSeq = seq,
                    BlockIndex = i,
                    ToolCallId = tr.CallId,
                });
            }
            else if (blocks[i] is TextBlock tb)
            {
                if (text.Length == 0)
                {
                    text = tb.Text;
                }
            }
        }

        return new MappedToolResult(tr.CallId, seq, text, tr.IsError, null, images, null, false, at);
    }

    internal static bool ApplyTerminalQuestionResult(ForgeQuestionPrompt prompt, string text, bool isError, bool terminateTurn)
    {
        if (terminateTurn && ForgeQuestionParser.IsTerminalDeferredResult(text))
        {
            prompt.State = ForgeQuestionState.Deferred;
            prompt.SetAnswerSummaryKey("questions.receipt.deferredSummary");
            for (var i = 0; i < prompt.ReceiptQuestionDiscuss.Length; i++)
            {
                prompt.ReceiptQuestionDiscuss[i] = true;
            }

            return true;
        }

        if (ForgeQuestionParser.IsTerminalCancelledResult(text))
        {
            prompt.State = ForgeQuestionState.Cancelled;
            prompt.SetAnswerSummaryKey("questions.transcript.cancelled");
            return true;
        }

        if (ForgeQuestionParser.IsDeclinedResult(text))
        {
            prompt.State = ForgeQuestionState.Declined;
            prompt.SetAnswerSummaryKey("questions.receipt.declinedAnswer");
            for (var i = 0; i < prompt.ReceiptQuestionDeclined.Length; i++)
            {
                prompt.ReceiptQuestionDeclined[i] = true;
            }

            return true;
        }

        if (isError)
        {
            prompt.State = ForgeQuestionState.Declined;
            prompt.AnswerSummary = ForgeQuestionPrompt.SingleLine(text, 120);
            return true;
        }

        return false;
    }

    private static void ApplyQuestionResult(ForgeQuestionPrompt prompt, MappedToolResult result)
    {
        if (ApplyTerminalQuestionResult(prompt, result.Text, result.IsError, result.TerminateTurn))
        {
            return;
        }

        prompt.State = ForgeQuestionState.Answered;
        prompt.AnswerSummary = ForgeQuestionParser.SummarizeReceipt(result.Text, result.IsError);
        ForgeQuestionParser.ApplyReceipt(prompt, result.Text);
    }

    internal static ForgeTranscriptItem BuildSyntheticNoticeRow(
        ForgeSyntheticNoticeContent content,
        long seq,
        string timeText,
        DateTimeOffset at,
        string? id = null)
    {
        var tone = content.ReviewVerdict switch
        {
            ReviewVerdict.Approve => ForgeTone.Success,
            ReviewVerdict.RequestChanges => ForgeTone.Warning,
            ReviewVerdict.Unstructured => ForgeTone.Neutral,
            _ => content.Tone switch
            {
                ForgeSyntheticTone.Completed => ForgeTone.Success,
                ForgeSyntheticTone.Warning => ForgeTone.Warning,
                ForgeSyntheticTone.Error => ForgeTone.Error,
                _ => ForgeTone.Brand,
            },
        };
        return new ForgeTranscriptItem
        {
            Id = id ?? ("msg_" + seq.ToString(CultureInfo.InvariantCulture) + "_synthetic"),
            Kind = ForgeTranscriptRowKind.SyntheticNotice,
            Seq = seq,
            At = at,
            Timestamp = timeText,
            Text = content.Body,
            NoticeTitle = content.Heading,
            NoticeDetail = content.Detail,
            NoticeTooltip = content.Tooltip,
            NoticeTargetId = content.TargetId,
            NoticeTargetIsSubAgent = content.TargetIsSubAgent,
            NoticeTone = tone,
            IsError = content.IsError,
            IsReviewApproved = content.IsReviewApproved,
            IsReviewChangesRequested = content.IsReviewChangesRequested,
            IsReviewUnstructured = content.IsReviewUnstructured,
        };
    }

    private static ForgeTranscriptItem BuildNoticeRow(string text, long seq, string timeText, bool isError) =>
        new()
        {
            Id = "msg_" + seq.ToString(CultureInfo.InvariantCulture) + "_notice",
            Kind = ForgeTranscriptRowKind.Notice,
            Seq = seq,
            Timestamp = timeText,
            Text = text,
            IsError = isError,
        };

    internal static ForgeTranscriptItem BuildKeepBoundary(long seq)
    {
        var row = new ForgeTranscriptItem
        {
            Id = "keep_" + seq.ToString(CultureInfo.InvariantCulture),
            Kind = ForgeTranscriptRowKind.KeepBoundary,
            Seq = seq,
            Text = ForgeTranscriptLocalization.KeepBoundary,
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.KeepBoundary);
        return row;
    }

    internal static ForgeCompactionBoundaryPlan PlanCompactionBoundary(
        IReadOnlyList<ForgeTranscriptItem> items,
        bool promoteNewestCompleted = true)
    {
        ForgeTranscriptItem? lastCompleted = null;
        ForgeTranscriptItem? existingDivider = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (IsCompletedCompaction(item))
            {
                lastCompleted = item;
                if (item.CompactionKind == ForgeCompactionKind.Divider)
                {
                    existingDivider = item;
                }
            }
        }

        ForgeTranscriptItem? boundary = null;
        if (promoteNewestCompleted)
        {
            // The caller may have already named the active divider (a replay whose newer completed row does not replay);
            // keep that choice, and promote the last completed row only when none is marked as the divider.
            boundary = existingDivider ?? lastCompleted;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!IsCompletedCompaction(item) || ReferenceEquals(item, boundary))
                {
                    continue;
                }

                MarkCompactionSuperseded(item);
            }

            if (boundary is not null)
            {
                MarkCompactionDivider(boundary);
            }
        }
        else
        {
            ForgeTranscriptItem? knownDivider = null;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (IsCompletedCompaction(item) && item.CompactionKind == ForgeCompactionKind.Divider)
                {
                    knownDivider = item;
                }
            }

            boundary = knownDivider;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!IsCompletedCompaction(item) || ReferenceEquals(item, boundary))
                {
                    continue;
                }

                MarkCompactionSuperseded(item);
            }

            if (boundary is not null)
            {
                MarkCompactionDivider(boundary);
            }
        }

        List<int>? keepIndices = null;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Kind == ForgeTranscriptRowKind.KeepBoundary)
            {
                (keepIndices ??= []).Add(i);
            }
        }

        int? insertBefore = null;
        long? keepSeq = null;
        int? splitRow = null;
        var splitStep = -1;
        if (boundary?.CompactionKeepSeq is { } seq && seq > 0)
        {
            var target = FindKeepBoundaryTarget(items, seq);
            if (target is { } match)
            {
                keepSeq = seq;
                if (match.SplitStepIndex > 0 && match.SplitStepIndex < (items[match.RowIndex].Steps?.Count ?? 0))
                {
                    // The retained message starts inside a multi-step stage card: split the card so the boundary sits
                    // between the summarized earlier steps and the retained later steps.
                    splitRow = match.RowIndex;
                    splitStep = match.SplitStepIndex;
                    insertBefore = match.RowIndex + 1;
                }
                else
                {
                    insertBefore = match.RowIndex;
                }
            }
        }

        return new ForgeCompactionBoundaryPlan(
            keepIndices?.ToArray() ?? [],
            insertBefore,
            keepSeq,
            splitRow,
            splitStep);
    }

    internal static void NormalizeCompactionBoundaryRows(
        List<ForgeTranscriptItem> items,
        bool promoteNewestCompleted = true)
    {
        if (items.Count == 0)
        {
            return;
        }

        var plan = PlanCompactionBoundary(items, promoteNewestCompleted);
        ApplyCompactionBoundaryPlan(
            plan,
            items.RemoveAt,
            static _ => { },
            (index, row) => items.Insert(index, row),
            static _ => { },
            (index, stepIndex) =>
            {
                var (before, after) = SplitStageRow(items[index], stepIndex);
                items[index] = before;
                items.Insert(index + 1, after);
            },
            static _ => { });
    }

    /// <summary>
    /// Splits the previous retain boundaries, the stage card a boundary lands inside, and inserts the planned boundary.
    /// The list callbacks mutate the owning rows; the after callbacks move external row indexes for each one-row change.
    /// </summary>
    internal static void ApplyCompactionBoundaryPlan(
        ForgeCompactionBoundaryPlan plan,
        Action<int> removeAt,
        Action<int> afterRemove,
        Action<int, ForgeTranscriptItem> insertAt,
        Action<int> afterInsert,
        Action<int, int>? splitAt = null,
        Action<int>? afterSplit = null)
    {
        var splitRow = plan.SplitRowIndex;
        if (splitRow is { } split && plan.SplitStepIndex > 0)
        {
            if (splitAt is null)
            {
                throw new InvalidOperationException("A boundary plan that splits a stage card requires a split callback.");
            }

            splitAt(split, plan.SplitStepIndex);
            afterSplit?.Invoke(split + 1);
        }

        var insertBefore = plan.InsertBeforeIndex;
        for (var i = plan.KeepBoundaryIndices.Length - 1; i >= 0; i--)
        {
            var original = plan.KeepBoundaryIndices[i];
            var index = splitRow is { } splitIndex && original > splitIndex ? original + 1 : original;
            removeAt(index);
            afterRemove(index);
            if (insertBefore is { } at && index < at)
            {
                insertBefore = at - 1;
            }
        }

        if (insertBefore is { } target && plan.KeepSeq is { } seq)
        {
            insertAt(target, BuildKeepBoundary(seq));
            afterInsert(target);
        }
    }

    private static bool IsCompletedCompaction(ForgeTranscriptItem item) =>
        item.Kind == ForgeTranscriptRowKind.CompactionDivider &&
        item.CompactionKind is ForgeCompactionKind.Divider or ForgeCompactionKind.Superseded;

    private static void MarkCompactionSuperseded(ForgeTranscriptItem item)
    {
        if (item.CompactionKind != ForgeCompactionKind.Superseded)
        {
            item.CompactionKind = ForgeCompactionKind.Superseded;
            item.IsCompactionExpanded = false;
            item.ReleaseClosedDrawerDetails();
        }

        item.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Superseded);
    }

    private static void MarkCompactionDivider(ForgeTranscriptItem item)
    {
        item.CompactionKind = ForgeCompactionKind.Divider;
        item.CompactionTitle = ForgeTranscriptLocalization.CompactionTitle(ForgeCompactionKind.Divider);
    }

    private readonly record struct KeepBoundaryTarget(int RowIndex, int SplitStepIndex);

    private static KeepBoundaryTarget? FindKeepBoundaryTarget(IReadOnlyList<ForgeTranscriptItem> items, long seq)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Kind == ForgeTranscriptRowKind.KeepBoundary)
            {
                continue;
            }

            if (item.Kind == ForgeTranscriptRowKind.TurnProcess && item.Steps is { } steps)
            {
                for (var s = 0; s < steps.Count; s++)
                {
                    var step = steps[s];
                    if (step.ThinkingSeq == seq || step.ArgumentsSeq == seq || step.ResultSeq == seq)
                    {
                        return new KeepBoundaryTarget(i, s > 0 && s < steps.Count ? s : -1);
                    }
                }
            }

            if (item.Kind != ForgeTranscriptRowKind.CompactionDivider && item.Seq == seq)
            {
                return new KeepBoundaryTarget(i, -1);
            }
        }

        return null;
    }

    /// <summary>
    /// Splits a stage card at <paramref name="stepIndex"/> into two cards with the same stage number, preserving step
    /// order and rebuilding each part's header and duration bar.
    /// </summary>
    internal static (ForgeTranscriptItem Before, ForgeTranscriptItem After) SplitStageRow(
        ForgeTranscriptItem source,
        int stepIndex)
    {
        var steps = source.Steps ?? [];
        var beforeSteps = new List<ForgeStepItem>(stepIndex);
        for (var i = 0; i < stepIndex && i < steps.Count; i++)
        {
            beforeSteps.Add(steps[i]);
        }

        var afterSteps = new List<ForgeStepItem>(Math.Max(0, steps.Count - stepIndex));
        for (var i = stepIndex; i < steps.Count; i++)
        {
            afterSteps.Add(steps[i]);
        }

        return (CloneStagePart(source, beforeSteps, stepIndex, "before"),
            CloneStagePart(source, afterSteps, stepIndex, "after"));
    }

    private static ForgeTranscriptItem CloneStagePart(
        ForgeTranscriptItem source,
        List<ForgeStepItem> steps,
        int splitStepIndex,
        string suffix)
    {
        var elapsed = SumStageDurationSeconds(steps);
        var toolCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Family != ForgeStepFamily.Thinking)
            {
                toolCount++;
            }
        }

        var row = new ForgeTranscriptItem
        {
            Id = source.Id + "_split" + splitStepIndex.ToString(CultureInfo.InvariantCulture) + "_" + suffix,
            Kind = ForgeTranscriptRowKind.TurnProcess,
            Seq = source.Seq,
            Round = source.Round,
            At = source.At,
            Timestamp = source.Timestamp,
            TurnStatus = source.TurnStatus,
            TurnStatusBadge = source.TurnStatusBadge,
            StageIndex = source.StageIndex,
            StepSummaryText = ForgeTranscriptLocalization.StageHeaderText(
                source.StageIndex,
                ForgeTranscriptLocalization.DominantStageName(steps),
                steps.Count,
                toolCount,
                elapsed),
            ElapsedText = ForgeTranscriptLocalization.FormatDuration(elapsed),
            Steps = steps,
            Segments = BuildSegmentsFromSteps(steps, elapsed),
            HasRailAbove = source.HasRailAbove || suffix == "after",
            HasRailBelow = source.HasRailBelow || suffix == "before",
            IsStageCurrent = false,
        };
        row.StageElapsedSeconds = elapsed;
        row.SetRefresh(ForgeTranscriptRefreshKind.Stage);
        return row;
    }

    private static ForgeTranscriptItem BuildCompactionRow(CompactionRecord record, long? latestCompletedSeq)
    {
        var kind = record.Status switch
        {
            CompactionStatus.Completed => latestCompletedSeq.HasValue && record.Seq == latestCompletedSeq.Value
                ? ForgeCompactionKind.Divider
                : ForgeCompactionKind.Superseded,
            CompactionStatus.Running => ForgeCompactionKind.Running,
            CompactionStatus.Failed => string.Equals(record.ErrorType, CompactionErrors.Interrupted, StringComparison.Ordinal)
                ? ForgeCompactionKind.Interrupted
                : ForgeCompactionKind.Failed,
            _ => ForgeCompactionKind.Failed,
        };

        var title = ForgeTranscriptLocalization.CompactionTitle(kind);
        var usage = record.Usage;
        var usageText = usage is { } u && (u.InputTokens > 0 || u.OutputTokens > 0)
            ? ForgeTranscriptLocalization.CompactionUsage(u.InputTokens, u.OutputTokens)
            : string.Empty;

        var summary = (record.Summary ?? string.Empty).Trim();
        var error = kind is ForgeCompactionKind.Failed or ForgeCompactionKind.Interrupted
            ? (record.Error ?? string.Empty).Trim()
            : string.Empty;
        if (kind == ForgeCompactionKind.Interrupted && error.Length == 0)
        {
            error = CompactionStrings.CompactionManualInterrupted;
        }

        var row = new ForgeTranscriptItem
        {
            Id = "comp_" + record.Seq.ToString(CultureInfo.InvariantCulture),
            Kind = ForgeTranscriptRowKind.CompactionDivider,
            Seq = record.Seq,
            Timestamp = record.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            CompactionKind = kind,
            CompactionTitle = title,
            CompactionUsageText = usageText,
            CompactionSummary = kind is ForgeCompactionKind.Running or ForgeCompactionKind.Failed or ForgeCompactionKind.Interrupted
                ? string.Empty
                : summary,
            CompactionError = error,
            CompactionKeepSeq = record.KeepSeq,
            IsCompactionExpanded = false,
            CompactionSummaryDoc = null,
            Text = kind is ForgeCompactionKind.Failed or ForgeCompactionKind.Interrupted ? error : summary,
        };
        row.SetRefresh(ForgeTranscriptRefreshKind.Compaction, new ForgeCompactionRefresh(usage, record.Error, summary));
        return row;
    }

    internal static string BuildModelLabel(string? provider, string? model, ThinkingEffort? effort)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return ForgeTranscriptLocalization.None;
        }

        var reference = !string.IsNullOrWhiteSpace(provider) ? provider + "/" + model : model;
        return effort is { } step ? reference + ":" + EffortName(step) : reference;
    }

    private static string EffortName(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "max",
        _ => "off",
    };

    internal static string BuildTurnMetaText(
        string? roundLabel,
        string? gapText,
        string startTimeText,
        int totalSteps,
        int stageCount,
        int totalTools,
        double totalElapsedSec) =>
        ForgeTranscriptLocalization.TurnMetaText(
            roundLabel,
            gapText,
            startTimeText,
            totalSteps,
            stageCount,
            totalTools,
            totalElapsedSec);

    internal static string BuildStageHeaderText(
        int stageIndex,
        string stageName,
        int stepCount,
        int toolCount,
        double stageElapsedSec) =>
        ForgeTranscriptLocalization.StageHeaderText(stageIndex, stageName, stepCount, toolCount, stageElapsedSec);

    internal static string PickDominantStageName(IReadOnlyList<ForgeStepItem> steps) =>
        ForgeTranscriptLocalization.DominantStageName(steps);

    internal static string FormatElapsed(double seconds) =>
        ForgeTranscriptLocalization.FormatDuration(seconds);

    internal static string FormatGap(TimeSpan gap) => TextFormat.Elapsed(gap);

    internal static string FormatCompactTokens(int tokens) =>
        ForgeTranscriptLocalization.FormatCompactTokens(tokens);

    internal static ForgeStepFamily InferStepFamily(string toolName)
    {
        if (string.IsNullOrEmpty(toolName))
        {
            return ForgeStepFamily.Other;
        }

        if (toolName.StartsWith("git_", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("git", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Git;
        }

        if (toolName.Contains("delete", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("remove", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Delete;
        }

        if (toolName.Contains("run_code", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("script", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Script;
        }

        if (toolName.Contains("shell", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("exec", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("terminal", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("run", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Execute;
        }

        if (toolName.Contains("search", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("grep", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("find", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("glob", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Retrieval;
        }

        if (toolName.Contains("edit", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("write", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("patch", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("replace", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Edit;
        }

        if (toolName.Contains("web", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("http", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("fetch", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("browse", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Web;
        }

        if (toolName.Contains("agent", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("subagent", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("delegate", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Agents;
        }

        if (toolName.Contains("todo", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("ask", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("session", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("plan", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Session;
        }

        if (toolName.Contains("mcp", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("skill", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("plugin", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Extensions;
        }

        if (toolName.Contains("read", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("file", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("list", StringComparison.OrdinalIgnoreCase) ||
            toolName.Contains("dir", StringComparison.OrdinalIgnoreCase))
        {
            return ForgeStepFamily.Files;
        }

        return ForgeStepFamily.Other;
    }

    private static readonly string[] SummaryArgumentKeys =
        ["command", "cmd", "path", "file_path", "filePath", "pattern", "query", "url", "description", "task"];

    private static readonly string[] PathArgumentKeys =
        ["file_path", "filePath", "path"];

    internal static string SummarizeArguments(string argumentsJson, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                for (var i = 0; i < SummaryArgumentKeys.Length; i++)
                {
                    if (document.RootElement.TryGetProperty(SummaryArgumentKeys[i], out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        var text = value.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            return CompactText(text, maxChars);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return CompactText(argumentsJson, maxChars);
    }

    internal static string? ExtractPathArgument(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson) || !argumentsJson.Contains("path", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            for (var i = 0; i < PathArgumentKeys.Length; i++)
            {
                if (document.RootElement.TryGetProperty(PathArgumentKeys[i], out var value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } path)
                {
                    return path;
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    internal static string CompactText(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        var capacity = Math.Min(maxChars, text.Length) + 1;
        Span<char> buffer = capacity <= 256 ? stackalloc char[capacity] : new char[capacity];
        var len = 0;
        var lastWasSpace = false;
        for (var i = 0; i < text.Length && len < maxChars; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace && len > 0)
                {
                    buffer[len++] = ' ';
                    lastWasSpace = true;
                }

                continue;
            }

            buffer[len++] = c;
            lastWasSpace = false;
        }

        while (len > 0 && char.IsWhiteSpace(buffer[len - 1]))
        {
            len--;
        }

        if (text.Length > maxChars)
        {
            buffer[len++] = '…';
        }

        return new string(buffer[..len]);
    }

    private static string FirstLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var lineEnd = text.IndexOfAny(['\r', '\n']);
        var line = lineEnd >= 0 ? text[..lineEnd] : text;
        return CompactText(line, maxChars);
    }

    /// <summary>
    /// The timing blocks a replayed stage draws: one per step, each naming its step. A step that started a background job
    /// outlived its own call, so it keeps its row in the drawer and produces no block.
    /// </summary>
    private static List<ForgeDurationSegment> BuildSegmentsFromSteps(List<ForgeStepItem> steps, double stageElapsedSec)
    {
        var count = steps.Count;
        var segments = new List<ForgeDurationSegment>(count);
        if (count == 0)
        {
            return segments;
        }

        var sumMs = 0.0;
        for (var i = 0; i < count; i++)
        {
            sumMs += steps[i].DurationMs > 0 ? steps[i].DurationMs : 0;
        }

        var fallbackMs = stageElapsedSec > 0.05 ? (stageElapsedSec * 1000.0) / count : 250.0;
        for (var i = 0; i < count; i++)
        {
            var step = steps[i];
            // A step that started a background job is no part of the bar: the job outlives the call, so the call's own
            // segment would stand for something that already returned. The step keeps its row in the transcript drawer.
            if (step.IsBackgroundJob)
            {
                continue;
            }

            var durMs = step.DurationMs > 0 ? step.DurationMs : fallbackMs;
            var durSec = durMs / 1000.0;
            var preview = BuildStepTooltip(step, i + 1, durMs);
            segments.Add(new ForgeDurationSegment(
                Family: step.Family,
                Label: step.Family == ForgeStepFamily.Thinking
                    ? ForgeTranscriptLocalization.ThinkingName
                    : CompactSegmentLabel(step.Title),
                Weight: (float)Math.Max(0.04, Math.Sqrt(Math.Max(0.04, durSec))),
                DurationText: FormatElapsed(durSec),
                HasError: step.HasError,
                DurationMs: durMs,
                IsActive: false,
                StepIndex: i,
                HoverPreview: preview));
        }

        return segments;
    }

    /// <summary>
    /// Shortens verbose tool titles for narrow duration bar segments (legacy TurnDurationBar.CompactSegmentLabel):
    /// "Read D:\repo\src\File.cs" becomes "Read File.cs", a bare path becomes its file name.
    /// </summary>
    internal static string CompactSegmentLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return string.Empty;
        }

        var trimmed = label.Trim();
        var sep = trimmed.IndexOfAny([' ', '\t']);
        if (sep <= 0)
        {
            var lastSlash = trimmed.LastIndexOfAny(['/', '\\']);
            return lastSlash >= 0 && lastSlash + 1 < trimmed.Length ? trimmed[(lastSlash + 1)..] : trimmed;
        }

        var verb = trimmed[..sep];
        var rest = trimmed[(sep + 1)..].Trim();
        if (rest.Length == 0)
        {
            return verb;
        }

        if (rest.IndexOfAny([' ', '\t']) < 0)
        {
            var clean = rest.TrimEnd('/', '\\');
            var slash = clean.LastIndexOfAny(['/', '\\']);
            if (slash >= 0 && slash + 1 < clean.Length)
            {
                return string.Concat(verb, " ", clean[(slash + 1)..]);
            }
        }

        return trimmed;
    }

    internal static string BuildStepTooltip(ForgeStepItem step, int index, double durationMs) =>
        ForgeTranscriptLocalization.StepTooltip(step, index, durationMs);

    private static double SumStageDurationSeconds(List<ForgeStepItem> steps)
    {
        var totalMs = 0.0;
        for (var i = 0; i < steps.Count; i++)
        {
            totalMs += steps[i].DurationMs;
        }

        return totalMs / 1000.0;
    }

}

