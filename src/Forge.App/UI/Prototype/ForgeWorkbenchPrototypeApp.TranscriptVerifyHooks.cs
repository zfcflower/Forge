using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.App.UI.Theme;
using Forge.Core.Agents;
using Forge.Core.Storage;

namespace Forge.App.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    internal string FirstUserPromptForTest
    {
        get
        {
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                if (_transcriptItems[i].Kind == ForgeTranscriptRowKind.UserMessage)
                {
                    return _transcriptItems[i].Text;
                }
            }

            return string.Empty;
        }
    }

    internal bool HasTextSelectionForTest => HasTextSelection;

    internal string ComposerTextForTest => _composerEditor.Value;

    internal bool IsComposerSuggestionPopupOpenForTest =>
        _composerPopup is ForgeComposerPopupKind.AtMention or ForgeComposerPopupKind.SlashCommand;

    internal IReadOnlyList<(string Group, string Title)> ComposerSuggestionEntriesForTest
    {
        get
        {
            var entries = new List<(string Group, string Title)>(_composerSuggestionEntries.Count);
            for (var i = 0; i < _composerSuggestionEntries.Count; i++)
            {
                var entry = _composerSuggestionEntries[i];
                entries.Add((ComposerSuggestionGroupLabel(entry.Kind), entry.Title));
            }

            return entries;
        }
    }

    internal string ComposerAgentKindForTest => _composerAgentKind?.Name ?? string.Empty;

    internal string ActiveLiveSessionTitleForTest => _activeLiveSession?.Title ?? string.Empty;

    internal string ComposerSkillInvocationNameForTest(string text) => MatchComposerSkillInvocation(text)?.Name ?? string.Empty;

    internal string ComposerPlaceholderForTest
    {
        get
        {
            _ = Context;
            return DefaultComposerPlaceholder;
        }
    }

    internal string OrchestrationAutoLabelForTest =>
        _orchestrationOptions.Length > 0 ? _orchestrationOptions[0].Label : string.Empty;

    internal string FixtureStageSummaryForTest => FindFixtureRowForTest("row_stage_1")?.StepSummaryText ?? string.Empty;

    internal string FixtureNarrationBadgeForTest => FindFixtureRowForTest("row_narration_1")?.NarrationBadge ?? string.Empty;

    internal void SeedTranscriptInteractionFixtureForTest()
    {
        _transcriptItems.Clear();
        _transcriptItems.Add(new ForgeTranscriptItem
        {
            Id = "row_user_1",
            Kind = ForgeTranscriptRowKind.UserMessage,
            AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
            HasRailBelow = true,
            Text = "Verify transcript interactions prompt",
        });

        var diffLines = new string[100];
        diffLines[0] = "@@ -1,1 +1,1 @@";
        for (var d = 1; d < diffLines.Length; d++)
        {
            diffLines[d] = (d % 2 == 1 ? "-line " : "+line ") + d.ToString(CultureInfo.InvariantCulture);
        }

        var stage = new ForgeTranscriptItem
        {
            Id = "row_stage_1",
            Kind = ForgeTranscriptRowKind.TurnProcess,
            TurnStatus = ForgeTurnStatus.Completed,
            TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Completed),
            HasRailAbove = true,
            HasRailBelow = true,
            StepSummaryText = ForgeTranscriptLocalization.StageHeaderText(1, "edit", 8, 6, 17.7),
            ElapsedText = "17.7s",
            IsStepsExpanded = false,
            Segments =
            [
                new ForgeDurationSegment(ForgeStepFamily.Thinking, Loc.Instance["timeline.name.thinking"], 15.7f, "15.7s", DurationMs: 15700, StepIndex: 0, HoverPreview: "thinking · 15.7s"),
                new ForgeDurationSegment(ForgeStepFamily.Edit, "edit", 0.12f, "120ms", DurationMs: 120, StepIndex: 1, HoverPreview: "edit · 120ms"),
            ],
            Steps =
            [
                new ForgeStepItem
                {
                    Id = "step_fixture_1",
                    Family = ForgeStepFamily.Edit,
                    Title = "edit · fixture step",
                    TargetSummary = "fixture.txt",
                    DurationText = "120ms",
                    IsExpanded = true,
                    DiffLines = diffLines,
                },
            ],
        };
        stage.SetRefresh(ForgeTranscriptRefreshKind.StageFixture, new ForgeStageFixtureRefresh(1, "edit", 8, 6, 17.7));
        _transcriptItems.Add(stage);

        var narration = new ForgeTranscriptItem
        {
            Id = "row_narration_1",
            Kind = ForgeTranscriptRowKind.AssistantResponse,
            AuthorLabel = Loc.Instance["lifecycle.alreadyRunning.title"],
            HasRailAbove = true,
            Text = "Fixture narration text",
        };
        narration.SetRefresh(ForgeTranscriptRefreshKind.Narration, TimeSpan.FromSeconds(22.1));
        narration.NarrationBadge = ForgeTranscriptLocalization.NarrationBadge(TimeSpan.FromSeconds(22.1));
        _transcriptItems.Add(narration);
        _transcriptRows.Reset(_transcriptItems.Count);
        Invalidate();
    }

    /// <summary>
    /// A stage of <paramref name="steps"/> steps where only #1 and the one 100 steps from the end are long: the bar
    /// draws those two as single blocks and packs the rest into two clusters, so the blocks go past the step 256 and
    /// segment 128 boundaries of a long stage while each block keeps its own name. One step inside the first cluster
    /// started a background job and owns no segment, as a replayed stage has it, so the blocks' segment positions and
    /// their step numbers differ.
    /// </summary>
    internal void SeedWideStageForBarClickTest(int steps)
    {
        _transcriptItems.Clear();
        _transcriptItems.Add(new ForgeTranscriptItem
        {
            Id = "row_wide_user",
            Kind = ForgeTranscriptRowKind.UserMessage,
            AuthorLabel = ForgeTranscriptLocalization.UserAuthor,
            HasRailBelow = true,
            Text = "Verify a wide stage bar prompt",
        });

        var stepItems = new List<ForgeStepItem>(steps);
        var segments = new List<ForgeDurationSegment>(steps);
        var longStep = steps - 100;
        var backgroundStep = 150;
        for (var i = 0; i < steps; i++)
        {
            var durationMs = i == 0 ? 30000.0 : i == longStep ? 20000.0 : 15.0;
            var durationText = ForgeTranscriptMapper.FormatElapsed(durationMs / 1000.0);
            var stepName = "step-" + (i + 1).ToString(CultureInfo.InvariantCulture);
            stepItems.Add(new ForgeStepItem
            {
                Id = "wide_step_" + i.ToString(CultureInfo.InvariantCulture),
                Family = ForgeStepFamily.Execute,
                Title = stepName,
                TargetSummary = string.Empty,
                DurationText = durationText,
                IsBackgroundJob = i == backgroundStep,
            });

            if (i == backgroundStep)
            {
                continue;
            }

            segments.Add(new ForgeDurationSegment(
                ForgeStepFamily.Execute,
                "run_code",
                1f,
                durationText,
                DurationMs: durationMs,
                StepIndex: i,
                HoverPreview: "#" + (i + 1).ToString(CultureInfo.InvariantCulture) + " " + stepName));
        }

        // A second turn with a bar of the same shape: the blocks of the two turns must still answer to different names.
        ForgeTranscriptItem StageRow(string id, int round)
        {
            var row = new ForgeTranscriptItem
            {
                Id = id,
                Kind = ForgeTranscriptRowKind.TurnProcess,
                Round = round,
                StageIndex = 1,
                TurnStatus = ForgeTurnStatus.Completed,
                TurnStatusBadge = ForgeTranscriptLocalization.TurnBadge(ForgeTurnStatus.Completed),
                HasRailAbove = true,
                StepSummaryText = ForgeTranscriptLocalization.StageHeaderText(1, "run_code", steps, steps, 39.0),
                Steps = stepItems,
                Segments = segments,
            };
            row.SetRefresh(ForgeTranscriptRefreshKind.Stage);
            return row;
        }

        _transcriptItems.Add(StageRow("row_wide_earlier_stage", 1));
        _transcriptItems.Add(StageRow("row_wide_stage", 3));

        _transcriptRows.Reset(_transcriptItems.Count);
        Invalidate();
    }

    internal ForgeTranscriptItem? WideStageForTest => FindFixtureRowForTest("row_wide_stage");

    private List<ForgeTranscriptItem>? _historicalProbeRows;

    internal void AppendHistoricalProbeRowsForTest()
    {
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var messages = new List<StoredMessage>
        {
            new(1, ChatMessage.User("probe question"), null, at),
            new(2, ChatMessage.Assistant("probe answer"), null, at.AddSeconds(5)),
            new(3, ChatMessage.User("usage probe question"), null, at.AddSeconds(6)),
            new(4, ChatMessage.Assistant("usage probe answer"), new TokenUsage(3322, 222, 3222, 142, 42), at.AddSeconds(7)),
        };
        var metrics = new List<TurnMetric>
        {
            new(
                "probe-session",
                1,
                at,
                at.AddSeconds(67),
                TurnMetricStatus.Failed,
                Error: "probe failure",
                InputTokens: 1234,
                OutputTokens: 567,
                StreamElapsed: TimeSpan.FromSeconds(10),
                LastSeq: 2),
            new(
                "probe-session",
                2,
                at.AddSeconds(6),
                at.AddSeconds(16),
                TurnMetricStatus.Completed,
                Provider: "openai",
                Model: "gpt-5.4",
                InputTokens: 3322,
                OutputTokens: 222,
                CacheReadTokens: 3222,
                CacheWriteTokens: 142,
                CacheWrite1hTokens: 42,
                StreamElapsed: TimeSpan.FromSeconds(10),
                LastSeq: 4),
        };
        var compactions = new List<CompactionRecord>
        {
            new(
                "probe-session",
                3,
                CompactionStatus.Failed,
                CompactionReason.Auto,
                string.Empty,
                At: at.AddSeconds(70))
            {
                ErrorType = "compaction.interrupted",
            },
        };
        var rows = ForgeTranscriptMapper.MapMessages(
            messages,
            compactions,
            null,
            metrics,
            resolveCost: static (_, _, _) => "$0.0123");
        _historicalProbeRows = rows;
        for (var i = 0; i < rows.Count; i++)
        {
            _transcriptItems.Add(rows[i]);
        }

        _transcriptRows.Add(rows.Count);
    }

    internal string HistoricalProbeMetaForTest
    {
        get
        {
            if (_historicalProbeRows is not null)
            {
                for (var i = 0; i < _historicalProbeRows.Count; i++)
                {
                    if (_historicalProbeRows[i].Kind == ForgeTranscriptRowKind.TurnMeta)
                    {
                        return _historicalProbeRows[i].TurnHeaderMeta + "|" + _historicalProbeRows[i].TurnStatusBadge;
                    }
                }
            }

            return string.Empty;
        }
    }

    internal string HistoricalProbeDividerForTest
    {
        get
        {
            if (_historicalProbeRows is not null)
            {
                for (var i = 0; i < _historicalProbeRows.Count; i++)
                {
                    if (_historicalProbeRows[i].Kind == ForgeTranscriptRowKind.SystemDivider)
                    {
                        return _historicalProbeRows[i].DividerLine + "|" + _historicalProbeRows[i].DividerTooltip;
                    }
                }
            }

            return string.Empty;
        }
    }

    internal string HistoricalUsageProbeDividerForTest
    {
        get
        {
            var divider = FindProbeDividerForTest(1);
            return divider is null
                ? string.Empty
                : divider.DividerLine + "|" + divider.DividerSpendText + "|" + divider.DividerTooltip;
        }
    }

    internal int SpendDividerRowIndexForTest
    {
        get
        {
            for (var i = _transcriptItems.Count - 1; i >= 0; i--)
            {
                if (_transcriptItems[i].Kind == ForgeTranscriptRowKind.SystemDivider &&
                    !string.IsNullOrEmpty(_transcriptItems[i].DividerSpendText))
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private ForgeTranscriptItem? FindProbeDividerForTest(int ordinal)
    {
        if (_historicalProbeRows is null)
        {
            return null;
        }

        var seen = 0;
        for (var i = 0; i < _historicalProbeRows.Count; i++)
        {
            if (_historicalProbeRows[i].Kind != ForgeTranscriptRowKind.SystemDivider)
            {
                continue;
            }

            if (seen == ordinal)
            {
                return _historicalProbeRows[i];
            }

            seen++;
        }

        return null;
    }

    internal string HistoricalProbeCompactionForTest
    {
        get
        {
            if (_historicalProbeRows is not null)
            {
                for (var i = 0; i < _historicalProbeRows.Count; i++)
                {
                    if (_historicalProbeRows[i].Kind == ForgeTranscriptRowKind.CompactionDivider)
                    {
                        return _historicalProbeRows[i].CompactionTitle + "|" + _historicalProbeRows[i].CompactionError;
                    }
                }
            }

            return string.Empty;
        }
    }

    private ForgeTranscriptItem? FindFixtureRowForTest(string id)
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var item = _transcriptItems[i];
            if (string.Equals(item.Id, id, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return null;
    }

    internal string ApplyLanguageForTest(string language)
    {
        Loc.Instance.Apply(language);
        Language = Loc.Instance.Language.Tag;
        RefreshLocalizedCachesAfterLanguageChange();
        Invalidate();
        return Loc.Instance.Language.Tag;
    }

    internal bool HasPendingRevertForTest => _pendingRevert is not null;

    internal string? ActiveLiveSessionIdForTest => _activeLiveSession?.Id;

    internal bool IsCommandPaletteOpenForTest => _isCommandPaletteOpen;

    internal int PaletteResultCountForTest => _paletteResults.Count;

    internal string PaletteResultTitleForTest(int index) =>
        (uint)index < (uint)_paletteResults.Count ? _paletteResults[index].Title : string.Empty;

    internal string PalettePreviewTextForTest => _palettePreviewText;

    internal ForgeCodeLanguage PalettePreviewLanguageForTest => _palettePreviewLanguage;

    internal System.Numerics.Vector2 PalettePreviewScrollForTest => ScrollOffsetOf("palette_preview_text");

    internal System.Numerics.Vector2 PalettePreviewScrollRangeForTest => ScrollRangeOf("palette_preview_text");

    internal int ActiveCodeSelectionStartLineForTest
    {
        get
        {
            if (ActiveCodeState is not { } state)
            {
                return 0;
            }

            var text = state.Editor.Text;
            var offset = Math.Clamp(Math.Min(state.Editor.Anchor, state.Editor.Caret), 0, text.Length);
            var line = 1;
            for (var i = 0; i < offset; i++)
            {
                if (text[i] == '\n')
                {
                    line++;
                }
            }

            return line;
        }
    }

    internal bool IsLiveSessionLoadingForTest => _liveSessionLoading;

    internal IReadOnlyList<string> LiveSessionIdsForTest =>
        [.. _liveSessions.Select(static session => session.Id)];

    internal bool OpenLiveSidebarSessionByIdForTest(string sessionId) => OpenLiveSidebarSessionById(sessionId);

    internal void AddComposerTextAttachmentForTest(string name, string content)
    {
        var block = Forge.Core.Storage.TextAttachment.Create(name, content);
        RestoreComposerAttachments([block], []);
    }

    internal string FirstComposerAttachmentNameForTest => _attachments.Count > 0 ? _attachments[0].Name : string.Empty;

    internal void AddComposerMentionForTest(string token, string id, string name)
    {
        var text = _composerEditor.Value;
        var start = text.IndexOf(token, StringComparison.Ordinal);
        if (start < 0)
        {
            return;
        }

        _composerPickedMentions.Add(new ForgePickedMention(
            ForgePickedMentionKind.File,
            start,
            start + token.Length,
            token,
            id,
            name,
            0,
            0,
            "src/note.cs"));
        _composerPickedMentions.Sort(static (left, right) => left.Start.CompareTo(right.Start));
        UpdateComposerSuggestionsCore();
        Invalidate();
    }

    internal bool HasComposerMentionForTest(string token)
    {
        for (var i = 0; i < _composerPickedMentions.Count; i++)
        {
            if (string.Equals(_composerPickedMentions[i].Token, token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal bool IsRunningForTest => _isRunning;

    internal bool IsLiveTurnActiveForTest => _liveTurn is { Finalized: false };

    /// <summary>Whether the sidebar draws <paramref name="sessionId"/> as running right now.</summary>
    internal bool IsSidebarSessionRunningForTest(string sessionId) => IsSidebarLiveSessionRunning(sessionId);

    /// <summary>Closes the conversation tab of <paramref name="sessionId"/> the way the tab's close box does.</summary>
    internal bool CloseSessionTabForTest(string sessionId)
    {
        var index = FindSessionTabIndex(sessionId);
        if (index < 0)
        {
            return false;
        }

        CloseTab(index);
        return true;
    }

    /// <summary>Drops the parked view of <paramref name="sessionId"/> the way memory pressure does, so the next open rebuilds it.</summary>
    internal void ForgetParkedSessionViewForTest(string sessionId)
    {
        _sessionUiStateOrder.Remove(sessionId);
        if (_sessionUiStates.Remove(sessionId, out var dropped))
        {
            TrimTranscriptItemsForCache(dropped.Items);
            TrimSubAgentsForCache(dropped.SubAgents);
            ReleaseSessionSnapshotReferences(dropped);
        }
    }

    internal IReadOnlyList<string> LiveTurnStepTitlesForTest =>
        _liveTurn is { } turn ? [.. turn.AllSteps.Select(static step => step.Item.Title)] : [];

    /// <summary>The duration-bar segments of the live turn's current stage card.</summary>
    internal int LiveTurnBarSegmentCountForTest => _liveTurn?.ProcessRow?.Segments?.Count ?? 0;

    /// <summary>The stage cards the live turn drew, whether from its own events or from the backend's recorded steps.</summary>
    internal int LiveTurnStageCardCountForTest => _liveTurn?.StageRows.Count ?? 0;

    /// <summary>The reasoning the reopened view received from the backend's live picture, as its thinking step holds it.</summary>
    internal string LiveTurnThinkingTextForTest =>
        _liveTurn is { } turn
            ? turn.AllSteps.FirstOrDefault(static step => step.Item.Family == ForgeStepFamily.Thinking)?.Item.DetailText
              ?? turn.ThinkingBuffer.ToString()
            : string.Empty;

    /// <summary>
    /// Verification entry point: puts a turn in flight on the backend whose live output only the backend holds - the
    /// running round, the answer streaming now, the reasoning and a tool call still running.
    /// </summary>
    internal IDisposable BeginBackendLiveTurnForTest(
        string sessionId,
        long userSeq,
        int turnNumber,
        string partialText,
        string? partialThinking = null,
        ToolCall? activeTool = null,
        IReadOnlyList<(string Name, int Milliseconds)>? recordedTools = null)
    {
        if (_backend is not { } backend)
        {
            throw new InvalidOperationException("the window has no backend to run a turn on");
        }

        var turn = backend.BeginActiveTurnForTest(sessionId, userSeq);
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-5);
        var tracker = new ForgeTurnStepTracker(startedAt);
        backend.AttachLiveTurnForTest(sessionId, turnNumber, startedAt, tracker);
        if (!string.IsNullOrEmpty(partialThinking))
        {
            backend.NoteLiveTurnEventForTest(sessionId, new AgentThinkingDelta("root", partialThinking));
            tracker.Observe(new AgentThinkingDelta("root", partialThinking));
        }

        if (!string.IsNullOrEmpty(partialText))
        {
            backend.NoteLiveTurnEventForTest(sessionId, new AgentTextDelta("root", partialText));
        }

        if (recordedTools is not null)
        {
            // Steps the round already finished before any window looked at it: they exist only in the backend's tracker.
            for (var i = 0; i < recordedTools.Count; i++)
            {
                var call = new ToolCall("call_recorded_" + i.ToString(CultureInfo.InvariantCulture), recordedTools[i].Name, "{}");
                tracker.Observe(new AgentToolStarted("root", call));
                tracker.Observe(new AgentToolFinished("root", call, new ToolResult("ok", false)
                {
                    RunElapsed = TimeSpan.FromMilliseconds(recordedTools[i].Milliseconds),
                })
                {
                    Executed = true,
                });
            }
        }

        if (activeTool is not null)
        {
            backend.NoteLiveTurnEventForTest(sessionId, new AgentToolStarted("root", activeTool));
            tracker.Observe(new AgentToolStarted("root", activeTool));
        }

        return turn;
    }

    internal bool BeginSyntheticLiveTurnForTest(string prompt)
    {
        if (_activeLiveSession is not { } session)
        {
            return false;
        }

        ForgeConfiguredModel? model = null;
        for (var i = 0; i < _configuredModels.Count; i++)
        {
            if (_configuredModels[i].IsConfigured)
            {
                model = _configuredModels[i];
                break;
            }
        }

        model ??= _configuredModels.Count > 0 ? _configuredModels[0] : null;
        if (model is null)
        {
            return false;
        }

        var turnGen = NextTurnGeneration();
        SetLiveTurnGeneration(session.Id, turnGen);
        _isRunning = true;
        _runningLiveSessionId = session.Id;
        StartLiveTurn(session.Id, model, prompt, null);
        Invalidate();
        return true;
    }

    /// <summary>Background job rows of one session's job list, as the bottom jobs panel holds them; creates nothing.</summary>
    internal IReadOnlyList<(string JobId, BackgroundJobState State)> BackgroundJobStatesForTest(string sessionId) =>
        _liveBackgroundJobsBySession.TryGetValue(sessionId, out var jobs)
            ? [.. jobs.Select(static job => (job.JobId, job.State))]
            : [];

    /// <summary>The running background job count the bottom jobs panel badge shows for the session on screen.</summary>
    internal int RunningBackgroundJobCountForTest() => CountRunningBackgroundJobs();

    /// <summary>The job the bottom jobs panel has selected, as the clear-completed and cancel buttons read it.</summary>
    internal string? SelectedBackgroundJobIdForTest => _selectedBackgroundJobId;

    /// <summary>Whether the bottom dock carries the background jobs tab.</summary>
    internal bool HasBottomJobsTabForTest =>
        _bottomTabs.Exists(static tab => string.Equals(tab.Id, "btab_jobs", StringComparison.Ordinal));

    /// <summary>Starts a background job of the session on screen, as the runtime's Started event would.</summary>
    internal void StartBackgroundJobForTest(string jobId, string description)
    {
        var sessionId = _liveJobsOwnerSessionId ?? string.Empty;
        TrackBackgroundJobStarted(new AgentBackgroundJobStarted(
            "root",
            jobId,
            BackgroundJobKinds.Shell,
            description,
            sessionId,
            sessionId));
    }

    /// <summary>Settles the background job on screen as completed, as the runtime's Finished event would.</summary>
    internal void FinishBackgroundJobForTest(string jobId, string description)
    {
        var sessionId = _liveJobsOwnerSessionId ?? string.Empty;
        TrackBackgroundJobFinished(new AgentBackgroundJobFinished(
            "root",
            jobId,
            BackgroundJobKinds.Shell,
            false,
            description,
            sessionId,
            sessionId,
            null,
            BackgroundJobState.Completed,
            TimeSpan.FromSeconds(60),
            "background minute task done"));
    }

    /// <summary>Opens the bottom dock on the background jobs panel with <paramref name="jobId"/> selected.</summary>
    internal void RevealBackgroundJobPanelForTest(string jobId) => RevealBackgroundJobPanel(jobId);

    internal void EmitBackgroundTextDeltaForTest(string sessionId, string text)
    {
        EnqueueAgentEvent(new AgentTextDelta("root", text), null, sessionId, Interlocked.Read(ref _turnGeneration));
    }

    internal bool TranscriptContainsTextForTest(string text)
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (_transcriptItems.IsRealRow(i) &&
                _transcriptItems[i].Text.Contains(text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Drives the real live-transcript event handlers with synthetic root events and checks the parity behaviours:
    /// gap baseline, sub-agent isolation, per-turn tool counters, live persisted seq/retain boundary normalization and
    /// standalone compaction failure rows. Returns an empty string on success.
    /// </summary>
    internal string RunLiveTranscriptSelfChecksForTest()
    {
        var errors = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition)
            {
                errors.Add(message);
            }
        }

        int IndexOfRow(ForgeTranscriptItem? item)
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

        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _liveTurn = null;
        _liveSubAgentByIdClearForTest();

        const string sessionId = "verify-live-session";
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
        _lastLiveUserMessageAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        StartLiveTurn(sessionId, model, "live stats prompt", null);
        var rootTurn = _liveTurn;
        Check(rootTurn is not null && rootTurn.Gap > TimeSpan.FromMinutes(4),
            $"Expected a 5-minute gap from the replayed user timestamp [gap={rootTurn?.Gap}]");
        var baselineBeforeSubAgent = _lastLiveUserMessageAt;
        var child = new ForgeLiveSubAgent
        {
            ParentSessionId = sessionId,
            AgentId = "verify-child",
            ChildSessionId = "verify-child-session",
            BottomTabId = "verify-child-tab",
        };
        StartLiveTurn(sessionId, model, "child task", null, child);
        Check(_lastLiveUserMessageAt == baselineBeforeSubAgent, "Expected a sub-agent turn not to move the root gap baseline");
        Check(_liveTurn == rootTurn, "Expected a sub-agent turn not to replace the root live turn");
        ClearTestSubAgentTurn(child);

        if (rootTurn is not null)
        {
            HandleLiveAgentEvent(new AgentUserMessagePersisted("root", 101), null);
            HandleLiveAgentEvent(new AgentTextDelta("root", "answer one"), null);
            HandleLiveAgentEvent(new AgentAssistantPersisted("root", 102, 0), null);
            HandleLiveAgentEvent(new AgentToolStarted("root", new ToolCall("call_live_1", "run_code", "{}")), null);
            HandleLiveAgentEvent(
                new AgentToolFinished("root", new ToolCall("call_live_1", "run_code", "{}"), new ToolResult("tool output"))
                {
                    Executed = true,
                },
                null);
            HandleLiveAgentEvent(new AgentInnerToolFinished(
                "root",
                new ToolCall("call_live_1", "run_code", "{}"),
                new InnerToolCall("read", "{}", InnerCallOutcome.Ok, "ok")), null);
            Check(rootTurn.StatToolCalls == 1 && rootTurn.StatScriptCalls == 1 && rootTurn.StatInnerCalls == 1,
                $"Expected live tool statistics to count a script call and its inner call [tools={rootTurn.StatToolCalls}; scripts={rootTurn.StatScriptCalls}; inner={rootTurn.StatInnerCalls}]");
            Check(rootTurn.StatResultBytes > 0, $"Expected live tool statistics to count result bytes [bytes={rootTurn.StatResultBytes}]");

            HandleLiveAgentEvent(new AgentCompactionStarted("root", CompactionReason.Auto), null);
            HandleLiveAgentEvent(
                new AgentCompactionEnded("root", CompactionReason.Auto, "first summary")
                {
                    KeepSeq = 102,
                },
                null);
            var firstKeep = _transcriptItems.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.KeepBoundary);
            var firstAssistant = _transcriptItems.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse);
            Check(firstKeep is { Seq: 102 } && firstAssistant is not null &&
                   IndexOfRow(firstKeep) < IndexOfRow(firstAssistant),
                $"Expected the live retain boundary before the assistant row with seq 102 [keep={firstKeep?.Seq}; idx={IndexOfRow(firstKeep)}; assistant={IndexOfRow(firstAssistant)}]");

            HandleLiveAgentEvent(new AgentTextDelta("root", "answer two"), null);
            HandleLiveAgentEvent(new AgentAssistantPersisted("root", 103, 0), null);
            HandleLiveAgentEvent(new AgentCompactionStarted("root", CompactionReason.Auto), null);
            HandleLiveAgentEvent(
                new AgentCompactionEnded("root", CompactionReason.Auto, "second summary")
                {
                    KeepSeq = 103,
                },
                null);
            var keeps = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.KeepBoundary).ToList();
            var compactions = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.CompactionDivider).ToList();
            Check(keeps.Count == 1 && keeps[0].Seq == 103,
                $"Expected a newer compaction to replace the old retain boundary [count={keeps.Count}; seq={keeps.FirstOrDefault()?.Seq}]");
            Check(compactions.Count == 2 &&
                   compactions.Count(static row => row.CompactionKind == ForgeCompactionKind.Divider) == 1 &&
                   compactions.Count(static row => row.CompactionKind == ForgeCompactionKind.Superseded) == 1,
                "Expected the older live compaction to become superseded and keep one divider");

            HandleLiveAgentEvent(
                new AgentTurnCompleted(
                    "root",
                    new TokenUsage(100, 20, 0, 0, 0),
                    StopReason.EndTurn,
                    TimeSpan.FromSeconds(1),
                    DateTimeOffset.UtcNow.AddSeconds(-2),
                    DateTimeOffset.UtcNow,
                    103),
                null);
            Check(_liveTurn is null, "Expected a completed live turn to close the live state");
        }

        // Regression: a persisted assistant message binds only the reasoning stretches it carried, so an older
        // thinking step keeps its own stored position while a newer reasoning step is open.
        StartLiveTurn(sessionId, model, "thinking binding prompt", null);
        if (_liveTurn is not null)
        {
            var probeCall = new ToolCall("call_live_think_probe", "read", "{}");
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "older reasoning"), null);
            HandleLiveAgentEvent(new AgentAssistantPersisted("root", 201, 1), null);
            HandleLiveAgentEvent(new AgentToolStarted("root", probeCall), null);
            HandleLiveAgentEvent(
                new AgentToolFinished("root", probeCall, new ToolResult("tool output"))
                {
                    Executed = true,
                },
                null);
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "current reasoning"), null);
            HandleLiveAgentEvent(new AgentAssistantPersisted("root", 202, 1), null);
            var thinkingStage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var oldThinking = thinkingStage?.Steps?.FirstOrDefault(static step => step.Family == ForgeStepFamily.Thinking);
            var currentThinking = thinkingStage?.Steps?.LastOrDefault(static step => step.Family == ForgeStepFamily.Thinking);
            Check(oldThinking is { ThinkingSeq: 201, ThinkingBlockIndex: 0, NeedsStoreLoad: true } &&
                  currentThinking is { ThinkingSeq: 202, ThinkingBlockIndex: 0 } &&
                  !ReferenceEquals(oldThinking, currentThinking),
                $"Expected persisted thinking steps to keep their own stored positions [old={oldThinking?.ThinkingSeq}/{oldThinking?.ThinkingBlockIndex}; current={currentThinking?.ThinkingSeq}/{currentThinking?.ThinkingBlockIndex}]");
            var closeCall = new ToolCall("call_live_think_close", "read", "{}");
            HandleLiveAgentEvent(new AgentToolStarted("root", closeCall), null);
            HandleLiveAgentEvent(
                new AgentToolFinished("root", closeCall, new ToolResult("tool output"))
                {
                    Executed = true,
                },
                null);
            HandleLiveAgentEvent(new AgentThinkingDelta("root", "mismatched reasoning"), null);
            HandleLiveAgentEvent(new AgentAssistantPersisted("root", 203, 2), null);
            var mismatchCall = new ToolCall("call_live_think_mismatch", "read", "{}");
            HandleLiveAgentEvent(new AgentToolStarted("root", mismatchCall), null);
            var mismatchStage = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var fallbackThinking = mismatchStage?.Steps?.LastOrDefault(static step => step.Family == ForgeStepFamily.Thinking);
            Check(fallbackThinking is { ThinkingSeq: 0, NeedsStoreLoad: false, DetailText: "mismatched reasoning" },
                $"Expected an unbound thinking step to keep its streamed text [seq={fallbackThinking?.ThinkingSeq}; detail={fallbackThinking?.DetailText}]");
            HandleLiveAgentEvent(
                new AgentToolFinished("root", mismatchCall, new ToolResult("tool output"))
                {
                    Executed = true,
                },
                null);
            HandleLiveAgentEvent(
                new AgentTurnCompleted(
                    "root",
                    new TokenUsage(10, 2, 0, 0, 0),
                    StopReason.EndTurn,
                    TimeSpan.FromSeconds(1),
                    DateTimeOffset.UtcNow.AddSeconds(-2),
                    DateTimeOffset.UtcNow,
                    203),
                null);
        }

        HandleLiveAgentEvent(new AgentCompactionFailed("root", CompactionReason.Manual, "verify boom"), null);
        var failedCompaction = _transcriptItems.LastOrDefault(static row => row.Kind == ForgeTranscriptRowKind.CompactionDivider);
        Check(failedCompaction is { CompactionKind: ForgeCompactionKind.Failed } &&
               failedCompaction.CompactionError == "verify boom",
            $"Expected a standalone failed compaction without a Started event to draw a failed row [kind={failedCompaction?.CompactionKind}; error={failedCompaction?.CompactionError}]");

        // TTL null and language refresh checks on the composer readout.
        SetComposerCacheTtl("1h");
        NoteComposerContextMeasured(5_000, 100_000, 90_000, null);
        Check(_composerCacheTtlMeasured && _composerCacheTtlLabel.Length == 0,
            $"Expected a null measured cache TTL to clear the configured seed [label={_composerCacheTtlLabel}]");
        var zhTooltip = _composerContextTooltip;
        Loc.Instance.Apply("en");
        RefreshLocalizedCachesAfterLanguageChange();
        var enTooltip = _composerContextTooltip;
        Check(zhTooltip.Length > 0 && enTooltip.Length > 0 && !string.Equals(zhTooltip, enTooltip, StringComparison.Ordinal),
            $"Expected language switching to rebuild the composer context tooltip [zh={zhTooltip}][en={enTooltip}]");
        Loc.Instance.Apply("zh-Hans");
        RefreshLocalizedCachesAfterLanguageChange();

        // Regression: a background job that settled while its session was parked kept showing "running" in that session's
        // bottom jobs panel. The job state belongs to the session the event names, not to the job list on screen.
        {
            var savedActiveSession = _activeLiveSession;
            var savedTurn = _liveTurn;
            var savedJobsOwner = _liveJobsOwnerSessionId;
            var savedJobs = _liveBackgroundJobs;
            var savedSelectedJobId = _selectedBackgroundJobId;
            var savedSelectedJobIndex = _selectedBackgroundJobIndex;
            var parkedSession = new SessionInfo("verify-jobs-session-a", TranscriptWorkspaceRoot, "A", DateTimeOffset.UtcNow);
            var otherSession = new SessionInfo("verify-jobs-session-b", TranscriptWorkspaceRoot, "B", DateTimeOffset.UtcNow);
            const string parkedJobId = "shell-verify-1";

            _liveTurn = null;
            _activeLiveSession = parkedSession;
            AdoptLiveBackgroundJobsForSession(parkedSession.Id);
            ProcessBackendSessionEntry(
                new StampedAgentEvent
                {
                    SessionId = parkedSession.Id,
                    Event = new AgentBackgroundJobStarted(
                        "root",
                        parkedJobId,
                        "shell",
                        "sleep 60",
                        parkedSession.Id,
                        parkedSession.Id),
                    SessionOwned = true,
                    Model = null,
                    TurnGeneration = 0,
                },
                replay: false);
            var startedJobs = BackgroundJobStatesForTest(parkedSession.Id);

            // The window switches to another session: the parked session keeps its own view (its later events land there)
            // and the other session's job list becomes the one on screen.
            CaptureActiveSessionUiState(parkedSession.Id);
            _activeLiveSession = otherSession;
            AdoptLiveBackgroundJobsForSession(otherSession.Id);

            ProcessBackendSessionEntry(
                new StampedAgentEvent
                {
                    SessionId = parkedSession.Id,
                    Event = new AgentBackgroundJobFinished(
                        "root",
                        parkedJobId,
                        "shell",
                        false,
                        "sleep 60",
                        parkedSession.Id,
                        parkedSession.Id,
                        null,
                        BackgroundJobState.Completed,
                        TimeSpan.FromSeconds(60),
                        "background minute task done"),
                    SessionOwned = true,
                    Model = null,
                    TurnGeneration = 0,
                },
                replay: false);
            var settledWhileParked = BackgroundJobStatesForTest(parkedSession.Id);

            // Switching back adopts the parked session's job list.
            _activeLiveSession = parkedSession;
            AdoptLiveBackgroundJobsForSession(parkedSession.Id);
            var settledAfterReturn = BackgroundJobStatesForTest(parkedSession.Id);
            var badgeRunningCount = RunningBackgroundJobCountForTest();
            var composerRunningCount = CountRunningSubAgents();
            var otherSessionJobs = BackgroundJobStatesForTest(otherSession.Id);

            Check(startedJobs.Count == 1 && startedJobs[0] == (parkedJobId, BackgroundJobState.Running),
                $"Expected the started background job to sit in its own session's job list [jobs={string.Join(",", startedJobs)}]");
            Check(settledWhileParked.Count == 1 && settledWhileParked[0] == (parkedJobId, BackgroundJobState.Completed),
                $"Expected a background job that settled while its session was parked to stop running [jobs={string.Join(",", settledWhileParked)}]");
            Check(settledAfterReturn.Count == 1 && settledAfterReturn[0] == (parkedJobId, BackgroundJobState.Completed) &&
                  badgeRunningCount == 0 && composerRunningCount == 0,
                $"Expected the parked session's job list to read completed after returning to it [jobs={string.Join(",", settledAfterReturn)}; badge={badgeRunningCount}; composer={composerRunningCount}]");
            Check(otherSessionJobs.Count == 0,
                $"Expected the parked session's job events to leave the on-screen session's job list empty [jobs={string.Join(",", otherSessionJobs)}]");

            _sessionUiStates.Remove(parkedSession.Id);
            _sessionUiStateOrder.Remove(parkedSession.Id);
            _liveBackgroundJobsBySession.Remove(parkedSession.Id);
            _liveBackgroundJobsBySession.Remove(otherSession.Id);
            _selectedBackgroundJobBySession.Remove(parkedSession.Id);
            _selectedBackgroundJobBySession.Remove(otherSession.Id);
            _activeLiveSession = savedActiveSession;
            _liveTurn = savedTurn;
            _liveJobsOwnerSessionId = savedJobsOwner;
            _liveBackgroundJobs = savedJobs;
            _selectedBackgroundJobId = savedSelectedJobId;
            _selectedBackgroundJobIndex = savedSelectedJobIndex;
            SyncBottomJobsTab();
        }

        return string.Join(" | ", errors);
    }

    private void _liveSubAgentByIdClearForTest()
    {
        _liveSubAgentsById.Clear();
        _liveSubAgentList.Clear();
    }

    private static void ClearTestSubAgentTurn(ForgeLiveSubAgent child)
    {
        child.Turn = null;
        child.Items.Clear();
        child.Rows.Reset(0);
    }

    internal bool PrepareBackgroundQueuedTurnForTest(string sessionId) =>
        TryDispatchBackgroundQueuedPromptCore(sessionId, launchBackend: false);

    internal void SelectConversationTabForTest()
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            if (_tabs[i].Kind == WorkbenchTabKind.Conversation)
            {
                _activeTabIndex = i;
                Invalidate();
                return;
            }
        }
    }

    internal void SetComposerDraftForTest(string text)
    {
        _composerRestoringDraft = true;
        try
        {
            ClearComposerDraftCompletely();
            if (text.Length > 0)
            {
                SetComposerEditorText(text, text.Length, text.Length);
            }
        }
        finally
        {
            _composerRestoringDraft = false;
        }
    }

    internal void PrepareSpeechInsertionCheckForTest(
        string projectUrl,
        int projectUrlCaret,
        string projectName,
        int projectNameCaret,
        string composerText,
        int composerCaret)
    {
        _addProjectUrlEditor.SetText(projectUrl);
        _addProjectUrlEditor.MoveTo(projectUrlCaret, false);
        _addProjectNameEditor.SetText(projectName);
        _addProjectNameEditor.MoveTo(projectNameCaret, false);
        _composerEditor.SetText(composerText);
        _composerEditor.MoveTo(composerCaret, false);
        Invalidate();
    }

    internal string SpeechProjectUrlForTest => _addProjectUrlEditor.Value;

    internal int SpeechProjectUrlCaretForTest => _addProjectUrlEditor.Caret;

    internal string SpeechProjectNameForTest => _addProjectNameEditor.Value;

    internal int SpeechProjectNameCaretForTest => _addProjectNameEditor.Caret;

    internal int SpeechComposerCaretForTest => _composerEditor.Caret;

    internal RectF SpeechInputBoundsForTest(ElementId id) => BoundsOf(id);

    internal void CompleteSpeechTranscriptionForTest(string text) => OnSpeechTranscriptionCompleted(text);

    internal bool BeginRevertFirstPersistedUserMessageForTest()
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.UserMessage && item.Seq > 0)
            {
                BeginRevertToUserRow(i);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the send path would refuse <paramref name="text"/> as a local command while a revert is staged. False
    /// without a staged revert, so a probe can never start a shell command outside the state under test.
    /// </summary>
    internal bool ComposerLocalCommandBlockedForTest(string text) =>
        _pendingRevert is not null &&
        string.Equals(_composerEditor.Value.Trim(), text, StringComparison.Ordinal) &&
        TryHandleComposerLocalCommand();

    /// <summary>
    /// Whether the send path would refuse <paramref name="text"/> as a prototype command while a revert is staged. False
    /// without a staged revert, so a probe can never run a destructive command such as <c>/clear</c>.
    /// </summary>
    internal bool ComposerPrototypeCommandBlockedForTest(string text) =>
        _pendingRevert is not null &&
        string.Equals(_composerEditor.Value.Trim(), text, StringComparison.Ordinal) &&
        TryHandlePrototypeComposerCommand(text);

    internal void ShowTranscriptRowAtTopForTest(int rowIndex)
    {
        if (rowIndex >= 0 && rowIndex < _transcriptItems.Count)
        {
            _transcriptRows.ShowAtTop(rowIndex, 0f);
            Invalidate();
        }
    }

    internal void OpenFirstTurnDrawerForTest()
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            if (!_transcriptItems.IsRealRow(i))
            {
                continue;
            }

            var item = _transcriptItems[i];
            if (item.Kind != ForgeTranscriptRowKind.TurnProcess || item.Steps is not { Count: > 0 })
            {
                continue;
            }

            CloseOtherTurnDrawers(i, null);
            item.IsStepsExpanded = true;
            item.ActiveClusterFirst = -1;
            item.ActiveClusterCount = 0;
            item.DrilledFromCluster = false;
            item.ActiveSegmentIndex = 0;
            _transcriptRows.ShowAtTop(i, 0f);
            LoadStepFromStoreIfNeeded(item, 0, _activeLiveSession?.Id);
            Invalidate();
            return;
        }
    }

    internal float FirstExpandedDrawerHeightForTest
    {
        get
        {
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                var item = _transcriptItems[i];
                if (item.Kind == ForgeTranscriptRowKind.TurnProcess && item.IsStepsExpanded)
                {
                    return item.DrawerHeight;
                }
            }

            return -1f;
        }
    }

    internal float FirstExpandedDrawerContentMaxHeightForTest
    {
        get
        {
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                var item = _transcriptItems[i];
                if (item.Kind == ForgeTranscriptRowKind.TurnProcess && item.IsStepsExpanded)
                {
                    return BoundsOf(ForgeTranscript.DrawerContentId(i)).Height;
                }
            }

            return -1f;
        }
    }

    internal void ScrollFirstExpandedDrawerToBottomForTest()
    {
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var item = _transcriptItems[i];
            if (item.Kind == ForgeTranscriptRowKind.TurnProcess && item.IsStepsExpanded)
            {
                ScrollTo(ForgeTranscript.DrawerSelectableId(i), float.MaxValue);
                Invalidate();
                return;
            }
        }
    }

    internal float FirstExpandedDrawerScrollOffsetForTest
    {
        get
        {
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                var item = _transcriptItems[i];
                if (item.Kind == ForgeTranscriptRowKind.TurnProcess && item.IsStepsExpanded)
                {
                    return ScrollOffsetOf(ForgeTranscript.DrawerSelectableId(i)).Y;
                }
            }

            return 0f;
        }
    }

    internal float FirstExpandedDrawerScrollRangeForTest
    {
        get
        {
            for (var i = 0; i < _transcriptItems.Count; i++)
            {
                var item = _transcriptItems[i];
                if (item.Kind == ForgeTranscriptRowKind.TurnProcess && item.IsStepsExpanded)
                {
                    return ScrollRangeOf(ForgeTranscript.DrawerSelectableId(i)).Y;
                }
            }

            return 0f;
        }
    }

    internal void InjectInvalidMermaidRowForTest()
    {
        var doc = CushtyUI.Text.MarkdownDocument.Parse(
            "```mermaid\nflowchart ZZZ\n    A --> B\n```");
        _transcriptItems.Add(new ForgeTranscriptItem
        {
            Id = "verify_bad_mermaid",
            Kind = ForgeTranscriptRowKind.AssistantResponse,
            Timestamp = "00:00:00",
            AuthorLabel = "助手",
            Text = "```mermaid\nflowchart ZZZ\n    A --> B\n```",
            MarkdownDoc = doc,
            HasRailAbove = true,
        });
        _transcriptRows.Add(1);
        ScrollTranscriptToEnd();
        Invalidate();
    }

    internal bool SeedMarkdownImageForTest(string imagePath)
    {
        if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
        {
            return false;
        }

        var markdown = $"![thumbnail]({imagePath})";
        var row = new ForgeTranscriptItem
        {
            Id = "verify_markdown_image",
            Kind = ForgeTranscriptRowKind.AssistantResponse,
            Timestamp = "00:00:00",
            AuthorLabel = "助手",
            Text = markdown,
            MarkdownDoc = ForgeMarkdownImages.Parse(markdown),
            HasRailAbove = true,
        };
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
        ScrollTranscriptToEnd();
        Invalidate();
        return true;
    }

    internal float BottomDockHeightForTest => _bottomDockHeight;

    /// <summary>
    /// Drives both the queued restore and the standalone question-request path with <paramref name="messageSeq"/> and returns
    /// the seq each created card carries, so a test can compare them with the replayed tool call's seq.
    /// </summary>
    internal (long QueuedSeq, long StandaloneSeq) RunQuestionCardSeqParityForTest(long messageSeq, string requestPrefix)
    {
        const string sessionId = "verify-question-seq-session";
        var question = new UserQuestion(
            "Seq",
            "Which seq?",
            [new UserQuestionOption("2", "assistant message seq 2")]);

        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _questionBindings.Clear();
        _queuedQuestions.Clear();
        _liveTurn = null;
        _activeLiveSession = null;
        _activeLiveSessionReadOnly = false;

        var queuedId = requestPrefix + "_queued";
        RememberNotifiedRequest(_notifiedQuestionRequestIds, _notifiedQuestionOrder, queuedId);
        HandleLiveQuestionRequest(
            sessionId,
            new UserQuestionRequest(sessionId, "root", null, [question])
            {
                WorkingDirectory = TranscriptWorkspaceRoot,
                MessageSeq = messageSeq,
            },
            queuedId);
        _activeLiveSession = new SessionInfo(sessionId, TranscriptWorkspaceRoot, "Question seq", DateTimeOffset.UtcNow);
        RestoreQueuedQuestionsForActiveSession();
        var queuedRow = _transcriptItems.FirstOrDefault(row =>
            row.Kind == ForgeTranscriptRowKind.QuestionCard && string.Equals(row.Id, "live_q_" + queuedId, StringComparison.Ordinal));

        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _questionBindings.Clear();
        _queuedQuestions.Clear();

        var standaloneId = requestPrefix + "_standalone";
        RememberNotifiedRequest(_notifiedQuestionRequestIds, _notifiedQuestionOrder, standaloneId);
        HandleLiveQuestionRequest(
            sessionId,
            new UserQuestionRequest(sessionId, "root", null, [question])
            {
                WorkingDirectory = TranscriptWorkspaceRoot,
                MessageSeq = messageSeq,
            },
            standaloneId);
        var standaloneRow = _transcriptItems.FirstOrDefault(row =>
            row.Kind == ForgeTranscriptRowKind.QuestionCard && string.Equals(row.Id, "live_q_" + standaloneId, StringComparison.Ordinal));

        return (queuedRow?.Seq ?? -1, standaloneRow?.Seq ?? -1);
    }

    /// <summary>
    /// Drives one live <c>ask_user_question</c> call with a thinking stage above it - the question callback first when
    /// <paramref name="requestFirst"/> is set, the order the UI usually sees (the callback is enqueued straight from the
    /// tool's thread while the tool-started event travels the backend's event channel) - then answers it and finishes the
    /// call. Returns what the transcript drew: the question cards, the stages/steps/segments naming the ask tool, the
    /// card's answer state and the turn header.
    /// </summary>
    internal (
        int Cards,
        int AskStages,
        int AskSteps,
        int AskSegments,
        long CardSeq,
        ForgeQuestionState CardState,
        string AnswerSummary,
        int ThinkingSteps,
        int TurnSteps,
        int TurnStages,
        int TurnTools)
        RunLiveAskQuestionForTest(bool requestFirst)
    {
        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _questionBindings.Clear();
        _queuedQuestions.Clear();
        _liveTurn = null;
        _liveSubAgentByIdClearForTest();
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
        const string sessionId = "verify-ask-question-session";
        const string requestId = "verify_ask_request";
        const string prompt = "Which option?";
        StartLiveTurn(sessionId, model, "ask prompt", null);
        HandleLiveAgentEvent(new AgentUserMessagePersisted("root", 101), null);
        HandleLiveAgentEvent(new AgentAssistantPersisted("root", 102, 0), null);
        HandleLiveAgentEvent(new AgentThinkingDelta("root", "weigh the options"), null);
        var args = """{"questions":[{"header":"Interaction","question":"Which option?","options":[{"label":"A","description":"first"},{"label":"B","description":"second"}]}]}""";
        var call = new ToolCall("call_ask_verify", AskUserTool.Name, args);
        var question = new UserQuestion(
            "Interaction",
            prompt,
            [new UserQuestionOption("A", "first"), new UserQuestionOption("B", "second")]);
        var request = new UserQuestionRequest(sessionId, "root", null, [question])
        {
            WorkingDirectory = TranscriptWorkspaceRoot,
            MessageSeq = 102,
        };
        RememberNotifiedRequest(_notifiedQuestionRequestIds, _notifiedQuestionOrder, requestId);
        if (requestFirst)
        {
            HandleLiveQuestionRequest(sessionId, request, requestId);
            HandleLiveAgentEvent(new AgentToolStarted("root", call) { MessageSeq = 102 }, null);
        }
        else
        {
            HandleLiveAgentEvent(new AgentToolStarted("root", call) { MessageSeq = 102 }, null);
            HandleLiveQuestionRequest(sessionId, request, requestId);
        }

        if (FindQuestionBindingByCallId(call.Id) is { } binding)
        {
            binding.Prompt.SelectSingle(0);
            SubmitQuestionBinding(binding);
        }

        HandleLiveAgentEvent(
            new AgentToolFinished(
                "root",
                call,
                new ToolResult("User has answered your questions: \"Which option?\"=\"A\". You can now continue with the user's answers in mind.")),
            null);

        var cards = 0;
        var askStages = 0;
        var askSteps = 0;
        var askSegments = 0;
        var thinkingSteps = 0;
        ForgeTranscriptItem? card = null;
        for (var i = 0; i < _transcriptItems.Count; i++)
        {
            var row = _transcriptItems[i];
            if (row.Kind == ForgeTranscriptRowKind.QuestionCard)
            {
                cards++;
                card ??= row;
                continue;
            }

            if (row.Kind != ForgeTranscriptRowKind.TurnProcess || row.Steps is not { } steps)
            {
                continue;
            }

            var namesAsk = false;
            for (var s = 0; s < steps.Count; s++)
            {
                if (string.Equals(steps[s].Title, AskUserTool.Name, StringComparison.Ordinal))
                {
                    askSteps++;
                    namesAsk = true;
                }
                else if (steps[s].Family == ForgeStepFamily.Thinking)
                {
                    thinkingSteps++;
                }
            }

            if (namesAsk)
            {
                askStages++;
            }

            if (row.Segments is { } segments)
            {
                for (var g = 0; g < segments.Count; g++)
                {
                    var stepIndex = segments[g].StepIndex;
                    if ((uint)stepIndex < (uint)steps.Count &&
                        string.Equals(steps[stepIndex].Title, AskUserTool.Name, StringComparison.Ordinal))
                    {
                        askSegments++;
                    }
                }
            }
        }

        return (
            cards,
            askStages,
            askSteps,
            askSegments,
            card?.Seq ?? -1,
            card?.Question?.State ?? ForgeQuestionState.Cancelled,
            card?.Question?.AnswerSummary ?? string.Empty,
            thinkingSteps,
            _liveTurn?.StepCount ?? 0,
            _liveTurn?.StageCount ?? 0,
            _liveTurn?.ToolCount ?? 0);
    }

    /// <summary>
    /// Drives a live multi-step stage card whose later step starts at the retain boundary and returns the resulting split
    /// cards so a test can assert the boundary sits between them and the live turn keeps updating the later card.
    /// </summary>
    internal (
        int StageCount,
        int BeforeSteps,
        int AfterSteps,
        int BeforeStageIndex,
        int AfterStageIndex,
        bool KeepBetween,
        bool LiveProcessSealed) RunLiveStageKeepBoundarySplitForTest()
    {
        _transcriptItems.Clear();
        _transcriptRows.Reset(0);
        _questionBindings.Clear();
        _queuedQuestions.Clear();
        _liveTurn = null;
        _liveSubAgentByIdClearForTest();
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
        const string sessionId = "verify-stage-split-session";
        StartLiveTurn(sessionId, model, "stage split prompt", null);
        HandleLiveAgentEvent(new AgentUserMessagePersisted("root", 101), null);
        HandleLiveAgentEvent(new AgentAssistantPersisted("root", 102, 0), null);
        var firstCall = new ToolCall("call_split_1", "read", "{}");
        HandleLiveAgentEvent(new AgentToolStarted("root", firstCall) { MessageSeq = 102 }, null);
        HandleLiveAgentEvent(new AgentToolPersisted("root", firstCall.Id, 103), null);
        HandleLiveAgentEvent(new AgentAssistantPersisted("root", 104, 0), null);
        var secondCall = new ToolCall("call_split_2", "read", "{}");
        HandleLiveAgentEvent(new AgentToolStarted("root", secondCall) { MessageSeq = 104 }, null);
        HandleLiveAgentEvent(new AgentToolPersisted("root", secondCall.Id, 105), null);
        HandleLiveAgentEvent(new AgentCompactionStarted("root", CompactionReason.Auto), null);
        HandleLiveAgentEvent(
            new AgentCompactionEnded("root", CompactionReason.Auto, "split summary")
            {
                KeepSeq = 104,
            },
            null);

        var stages = _transcriptItems.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
        var keep = _transcriptItems.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.KeepBoundary);
        int IndexOf(ForgeTranscriptItem? item)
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

        var keepIndex = IndexOf(keep);
        var beforeIndex = stages.Count > 0 ? IndexOf(stages[0]) : -1;
        var afterIndex = stages.Count > 1 ? IndexOf(stages[1]) : -1;
        return (
            stages.Count,
            stages.Count > 0 ? stages[0].Steps?.Count ?? 0 : 0,
            stages.Count > 1 ? stages[1].Steps?.Count ?? 0 : 0,
            stages.Count > 0 ? stages[0].StageIndex : -1,
            stages.Count > 1 ? stages[1].StageIndex : -1,
            keepIndex >= 0 && beforeIndex >= 0 && afterIndex >= 0 && keepIndex > beforeIndex && keepIndex < afterIndex,
            _liveTurn?.ProcessRow is null);
    }

    internal bool SeedDockedQuestionForTest()
    {
        if (_activeLiveSession is not { } session)
        {
            return false;
        }

        var sessionId = session.Id;
        var question = new UserQuestion(
            "选择",
            "请选择一个选项",
            [
                new UserQuestionOption("选项甲", "第一个选项"),
                new UserQuestionOption("选项乙", "第二个选项"),
            ]);
        var request = new UserQuestionRequest(sessionId, "root", null, [question])
        {
            WorkingDirectory = session.WorkspacePath,
        };
        var prompt = ForgeQuestionPrompt.Create(request, "req_verify");
        var row = new ForgeTranscriptItem
        {
            Id = "verify_question_row",
            Kind = ForgeTranscriptRowKind.QuestionCard,
            Timestamp = "00:00:00",
            Question = prompt,
            QuestionPrompt = question.Question,
            HasRailAbove = true,
        };
        _transcriptItems.Add(row);
        _transcriptRows.Add(1);
        _questionBindings.Add(new ForgeLiveQuestionBinding
        {
            CallId = string.Empty,
            RequestId = "req_verify",
            SessionId = sessionId,
            Prompt = prompt,
            RowIndex = _transcriptItems.Count - 1,
        });
        FocusDockedQuestionOption(prompt);
        Invalidate();
        return true;
    }

    private ForgeLiveQuestionBinding? FindSeededQuestionForTest()
    {
        for (var i = 0; i < _questionBindings.Count; i++)
        {
            if (string.Equals(_questionBindings[i].RequestId, "req_verify", StringComparison.Ordinal))
            {
                return _questionBindings[i];
            }
        }

        return null;
    }

    internal int SeededQuestionActiveOptionForTest => FindSeededQuestionForTest()?.Prompt.ActiveOptionIndex ?? -1;

    internal int SeededQuestionSelectedOptionForTest
    {
        get
        {
            var prompt = FindSeededQuestionForTest()?.Prompt;
            return prompt is { SingleSelections.Length: > 0 } ? prompt.SingleSelections[0] : -1;
        }
    }

    internal bool SeededQuestionDiscussingForTest
    {
        get
        {
            var prompt = FindSeededQuestionForTest()?.Prompt;
            return prompt is { IsDiscussing.Length: > 0 } && prompt.IsDiscussing[0];
        }
    }

    internal bool SeededQuestionNoteEditorExistsForTest
    {
        get
        {
            var prompt = FindSeededQuestionForTest()?.Prompt;
            return prompt is { OptionNoteEditors.Length: > 0 } &&
                   prompt.OptionNoteEditors[0] is { Length: > 0 } editors &&
                   editors[0] is not null;
        }
    }

    internal ForgeQuestionState SeededQuestionStateForTest =>
        FindSeededQuestionForTest()?.Prompt.State ?? ForgeQuestionState.Cancelled;

    /// <summary>
    /// Regression: a receipt arriving while the window still marks its session running - and the backend has no turn to
    /// take it - was answered "kept nothing", which left it in the sender's durable outbox waiting for an idle signal
    /// that had already happened. It must be kept in the session's history and clear every stale running mark, both on
    /// the session on screen and on a parked one.
    /// </summary>
    internal async Task<string> DeliverReceiptToMarkedRunningIdleSessionForTestAsync(string marker)
    {
        if (_backend is not { } backend)
        {
            return "Active=Kept=False InHistory=False SidebarRunning=True Background=True Parked=Kept=False InHistory=False SidebarRunning=True ParkedRunning=True";
        }

        var active = await DeliverReceiptToMarkedRunningIdleSessionVariantAsync(backend, marker + "-active", parked: false)
            .ConfigureAwait(false);
        var parked = await DeliverReceiptToMarkedRunningIdleSessionVariantAsync(backend, marker + "-parked", parked: true)
            .ConfigureAwait(false);
        return $"Active={active} Parked={parked}";
    }

    private async Task<string> DeliverReceiptToMarkedRunningIdleSessionVariantAsync(
        Forge.App.Backend.ForgeBackendService backend,
        string marker,
        bool parked)
    {
        var session = await backend
            .CreateGeneralSessionAsync(parked ? "Receipt after stale parked mark" : "Receipt after stale running mark", CancellationToken.None)
            .ConfigureAwait(false);
        var savedActive = _activeLiveSession;
        var savedRunning = _isRunning;
        var savedRunningId = _runningLiveSessionId;
        var hadBackground = _backgroundTurnsRunning.TryAdd(session.Id, 0);
        if (parked)
        {
            var snapshot = CreateEmptySessionSnapshot(session.Id);
            snapshot.Session = session;
            snapshot.IsRunning = true;
            snapshot.RunningLiveSessionId = session.Id;
            StoreSessionUiState(snapshot);
        }
        else
        {
            _activeLiveSession = session;
            _isRunning = true;
            _runningLiveSessionId = session.Id;
        }

        var text = "<background-result kind=\"shell\" id=\"shell-verify\" state=\"completed\">\n" + marker + "\n</background-result>";
        var kept = await DeliverReceiptAsync(
            session.Id,
            ChatMessage.Synthetic(text, description: "shell verify", source: SyntheticSources.Shell),
            null).ConfigureAwait(false);
        var history = await backend.LoadSessionMessagesAsync(session.Id, 200).ConfigureAwait(false);
        var inHistory = false;
        for (var i = 0; i < history.Count; i++)
        {
            foreach (var block in history[i].Message.Content.OfType<TextBlock>())
            {
                if (block.Text.Contains(marker, StringComparison.Ordinal))
                {
                    inHistory = true;
                }
            }
        }

        var sidebarRunning = IsSidebarSessionRunningForTest(session.Id);
        var background = _backgroundTurnsRunning.ContainsKey(session.Id);
        var parkedRunning = _sessionUiStates.TryGetValue(session.Id, out var view) && view.IsRunning;

        if (!hadBackground)
        {
            _backgroundTurnsRunning.TryRemove(session.Id, out _);
        }

        if (parked)
        {
            _sessionUiStates.Remove(session.Id);
            _sessionUiStateOrder.Remove(session.Id);
            return $"Kept={kept} InHistory={inHistory} SidebarRunning={sidebarRunning} Background={background} ParkedRunning={parkedRunning}";
        }

        _activeLiveSession = savedActive;
        _isRunning = savedRunning;
        _runningLiveSessionId = savedRunningId;
        return $"Kept={kept} InHistory={inHistory} SidebarRunning={sidebarRunning} Background={background}";
    }
}
