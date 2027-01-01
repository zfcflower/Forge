using System.Text;
using CushtyUI;
using CushtyUI.Hosting;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Prototype;
using Forge.App.UI.Theme;
using Forge.Core.Storage;

namespace Forge.App;

internal static partial class Program
{
    private static async Task<int> RunHeadlessTranscriptInteractionsVerification(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_transcript_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var workspaceDir = Path.Combine(tempRoot, "workspace");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspaceDir);

        void CheckState(HeadlessHost host, string label)
        {
            var issues = host.Check();
            sb.AppendLine($"[{label}] problems={issues.Count}");
            foreach (var issue in issues)
            {
                sb.AppendLine($"  - {issue}");
                exitCode = 1;
            }
        }

        void Expect(bool condition, string failure)
        {
            if (!condition)
            {
                sb.AppendLine("  - " + failure);
                exitCode = 1;
            }
        }

        try
        {
            using var app = new ForgeWorkbenchPrototypeApp(dataDir, workspaceDir);
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Title = "Forge Transcript Interactions Verify",
                Width = 1440,
                Height = 900,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            });
            var backendDeadline = DateTime.UtcNow.AddSeconds(5);
            while ((!app.IsBackendLoadedForTest || app.HasPendingBackgroundLoadsForTest) && DateTime.UtcNow < backendDeadline)
            {
                host.Advance(0.016);
                host.Pump();
                await Task.Delay(10).ConfigureAwait(false);
            }

            app.SeedTranscriptInteractionFixtureForTest();
            host.Settle();
            app.ApplyLanguageForTest("zh-Hans");
            host.Settle();
            CheckState(host, "Transcript Initial");

            // Context menu: Select all on the first selectable user row.
            var firstPrompt = app.FirstUserPromptForTest;
            Expect(firstPrompt.Length > 0, "Expected a demo user prompt to exist");
            app.ShowTranscriptRowAtTopForTest(0);
            host.Settle();
            app.OpenRowContextMenuForTest(0);
            host.Settle();
            CheckState(host, "Row ContextMenu Open");
            host.Click("全选", Role.MenuItem);
            host.Settle();
            Expect(app.HasTextSelectionForTest, "Expected Select all to create a text selection");
            CheckState(host, "Row ContextMenu SelectAll");

            // Drawer grip: open a TurnProcess drawer, drag its bottom grip and verify the stored height changes.
            app.OpenFirstTurnDrawerForTest();
            host.Settle();
            CheckState(host, "Turn Drawer Open");
            app.ScrollFirstExpandedDrawerToBottomForTest();
            host.Settle();
            var initialDrawerScroll = app.FirstExpandedDrawerScrollOffsetForTest;
            Expect(initialDrawerScroll > 0f,
                $"Expected the fixture drawer to scroll to the bottom before dragging [scroll={initialDrawerScroll}]");
            var grip = host.Find("调整详情抽屉高度", Role.Separator);
            Expect(grip.Bounds.Height > 0f, "Expected the drawer bottom grip to be visible");
            var drawerContentMax = app.FirstExpandedDrawerContentMaxHeightForTest;
            Expect(drawerContentMax > 120f,
                $"Expected the fixture drawer content to exceed the minimum height [contentMax={drawerContentMax}]");
            var dragX = grip.Bounds.X + (grip.Bounds.Width * 0.5f);
            var dragY = grip.Bounds.Y + (grip.Bounds.Height * 0.5f);
            host.DragTo(dragX, dragY, dragX, dragY + 400f);
            host.Settle();
            var draggedHeight = app.FirstExpandedDrawerHeightForTest;
            Expect(draggedHeight > 120f && Math.Abs(draggedHeight - drawerContentMax) < 1f,
                $"Expected dragging the drawer grip down to stop at the drawer content max height [height={draggedHeight}, contentMax={drawerContentMax}]");
            var finalDrawerScroll = app.FirstExpandedDrawerScrollOffsetForTest;
            var finalDrawerRange = app.FirstExpandedDrawerScrollRangeForTest;
            Expect(finalDrawerScroll <= finalDrawerRange + 0.5f,
                $"Expected dragging a bottom-scrolled drawer to clamp its scroll offset [scroll={finalDrawerScroll}, range={finalDrawerRange}]");
            CheckState(host, "Turn Drawer Grip Drag");

            // Mermaid failure block: invalid Mermaid renders a failure card with a Fix button that hands
            // the fixed-English repair prompt to the composer.
            app.InjectInvalidMermaidRowForTest();
            host.Settle();
            CheckState(host, "Mermaid Failure Card");
            var fix = host.Find("让模型修正", Role.Button);
            host.Click(fix.Bounds.X + (fix.Bounds.Width * 0.5f), fix.Bounds.Y + (fix.Bounds.Height * 0.5f));
            host.Settle();
            Expect(app.ComposerTextForTest.Contains("This Mermaid diagram failed to render locally", StringComparison.Ordinal),
                "Expected Mermaid Fix to place the repair prompt in the composer");
            CheckState(host, "Mermaid Failure Fix");

            // Standalone Markdown images render through the thumbnail path with a clickable link role.
            var markdownImage = Path.Combine(AppContext.BaseDirectory, "Assets", "forge.png");
            Expect(app.SeedMarkdownImageForTest(markdownImage), "Expected the Markdown image fixture to exist");
            host.Settle();
            var thumbnail = host.Find("thumbnail", Role.Link);
            Expect(thumbnail.Bounds.Width > 0f && thumbnail.Bounds.Height > 0f,
                $"Expected the Markdown image to render as a clickable thumbnail [bounds={thumbnail.Bounds}]");
            CheckState(host, "Markdown Image Thumbnail");

            // Docked question keyboard: arrows move the option cursor, Enter picks, D toggles discuss,
            // Space picks and opens the option note editor, Ctrl+Enter submits.
            Expect(app.SeedDockedQuestionForTest(), "Expected docked question seeding to succeed");
            host.Settle();
            CheckState(host, "Docked Question Open");
            Expect(app.SeededQuestionActiveOptionForTest == 0, "Expected initial active option 0");
            host.Key((int)Keys.Down, KeyModifiers.None);
            host.Settle();
            Expect(app.SeededQuestionActiveOptionForTest == 1, "Expected Down to move the active option to 1");
            host.Key((int)Keys.Enter, KeyModifiers.None);
            host.Settle();
            Expect(app.SeededQuestionSelectedOptionForTest == 1, "Expected Enter to select the active option 1");
            host.Key((int)Keys.D, KeyModifiers.None);
            host.Settle();
            Expect(app.SeededQuestionDiscussingForTest, "Expected D to start discussing the question");
            host.Key((int)Keys.D, KeyModifiers.None);
            host.Settle();
            Expect(!app.SeededQuestionDiscussingForTest, "Expected D to stop discussing the question");
            host.Key((int)Keys.Up, KeyModifiers.None);
            host.Settle();
            Expect(app.SeededQuestionActiveOptionForTest == 0, "Expected Up to move the active option to 0");
            host.Key((int)Keys.Space, KeyModifiers.None);
            host.Settle();
            Expect(app.SeededQuestionSelectedOptionForTest == 0, "Expected Space to select the active option 0");
            Expect(app.SeededQuestionNoteEditorExistsForTest, "Expected Space to open the option note editor");
            host.Key((int)Keys.Enter, KeyModifiers.Ctrl);
            host.Settle();
            Expect(app.SeededQuestionStateForTest == ForgeQuestionState.Answered,
                "Expected Ctrl+Enter to submit the docked question");
            CheckState(host, "Docked Question Submitted");

            // Historical mapper rows keep the same wording in the newly selected language.
            app.AppendHistoricalProbeRowsForTest();
            host.Settle();
            var probeMetaChinese = app.HistoricalProbeMetaForTest;
            var probeDividerChinese = app.HistoricalProbeDividerForTest;
            var usageProbeDividerChinese = app.HistoricalUsageProbeDividerForTest;
            var probeCompactionChinese = app.HistoricalProbeCompactionForTest;
            Expect(probeMetaChinese.Contains("第 1 轮", StringComparison.Ordinal) &&
                   probeMetaChinese.Contains("失败", StringComparison.Ordinal) &&
                   probeDividerChinese.StartsWith("失败 · ↑1,234 ↓567", StringComparison.Ordinal) &&
                   usageProbeDividerChinese.StartsWith("↑3,322 ↓222 · 22.2 tok/s| · $0.0123 · R 3,222 · RC 97.0%|", StringComparison.Ordinal) &&
                   usageProbeDividerChinese.Contains("缓存命中率: 97.0%", StringComparison.Ordinal) &&
                   !usageProbeDividerChinese.Contains("51.5%", StringComparison.Ordinal) &&
                   probeCompactionChinese.Contains("上下文压缩已中断 · 未压缩", StringComparison.Ordinal) &&
                   probeCompactionChinese.Contains("压缩已中断", StringComparison.Ordinal),
                "Expected historical mapper rows to start in Chinese" +
                $" [usageDivider={usageProbeDividerChinese}]");

            var spendDividerRow = app.SpendDividerRowIndexForTest;
            Expect(spendDividerRow >= 0, "Expected a historical divider row carrying spend text");
            app.ShowTranscriptRowAtTopForTest(spendDividerRow);
            host.Settle();
            Expect(host.FindAll("↑3,322 ↓222 · 22.2 tok/s · $0.0123 · R 3,222 · RC 97.0%", Role.Text).Count > 0,
                "Expected the rendered divider row to append the spend text to its line");

            // Runtime language switch updates rendered composer and transcript labels without restarting.
            var englishTag = app.ApplyLanguageForTest("en");
            host.Settle();
            var usageProbeDividerEnglish = app.HistoricalUsageProbeDividerForTest;
            Expect(string.Equals(englishTag, "en", StringComparison.Ordinal) &&
                   string.Equals(app.ComposerPlaceholderForTest, "Describe the task…", StringComparison.Ordinal) &&
                   string.Equals(app.OrchestrationAutoLabelForTest, "Auto", StringComparison.Ordinal) &&
                   string.Equals(app.FixtureStageSummaryForTest, "Stage 1 · edit · 8 steps · 6 tools · 17.7s", StringComparison.Ordinal) &&
                   string.Equals(app.FixtureNarrationBadgeForTest, "Narration · +22.1s", StringComparison.Ordinal) &&
                   app.HistoricalProbeMetaForTest.Contains("Turn 1", StringComparison.Ordinal) &&
                   app.HistoricalProbeMetaForTest.Contains("Failed", StringComparison.Ordinal) &&
                   app.HistoricalProbeMetaForTest.Contains("0 steps · 0 segments · 0 tools", StringComparison.Ordinal) &&
                   app.HistoricalProbeDividerForTest.StartsWith("Failed · ↑1,234 ↓567", StringComparison.Ordinal) &&
                   app.HistoricalProbeDividerForTest.Contains("Status: Failed · probe failure", StringComparison.Ordinal) &&
                   usageProbeDividerEnglish.StartsWith("↑3,322 ↓222 · 22.2 tok/s| · $0.0123 · R 3,222 · RC 97.0%|", StringComparison.Ordinal) &&
                   usageProbeDividerEnglish.Contains("Cache hit rate: 97.0%", StringComparison.Ordinal) &&
                   !usageProbeDividerEnglish.Contains("51.5%", StringComparison.Ordinal) &&
                   app.HistoricalProbeCompactionForTest.Contains("Compaction interrupted · not compacted", StringComparison.Ordinal) &&
                   app.HistoricalProbeCompactionForTest.Contains("Compaction was interrupted", StringComparison.Ordinal),
                "Expected switching to English to update the composer, orchestration and stored transcript row labels" +
                $" [meta={app.HistoricalProbeMetaForTest}; divider={app.HistoricalProbeDividerForTest}; usageDivider={usageProbeDividerEnglish}; comp={app.HistoricalProbeCompactionForTest}]");
            app.ShowTranscriptRowAtTopForTest(app.SpendDividerRowIndexForTest);
            host.Settle();
            Expect(host.FindAll("↑3,322 ↓222 · 22.2 tok/s · $0.0123 · R 3,222 · RC 97.0%", Role.Text).Count > 0,
                "Expected the rendered divider row to keep spend text after switching to English");
            app.OpenRowContextMenuForTest(0);
            host.Settle();
            var copyEnglish = host.Find("Copy", Role.MenuItem);
            var selectAllEnglish = host.Find("Select all", Role.MenuItem);
            Expect(copyEnglish.Bounds.Width > 0f && selectAllEnglish.Bounds.Width > 0f,
                "Expected switching to English to update transcript context menu labels");
            CheckState(host, "Language Switch English");

            var chineseTag = app.ApplyLanguageForTest("zh-Hans");
            host.Settle();
            Expect(string.Equals(chineseTag, "zh-Hans", StringComparison.Ordinal) &&
                   string.Equals(app.ComposerPlaceholderForTest, "描述要完成的任务…", StringComparison.Ordinal) &&
                   string.Equals(app.OrchestrationAutoLabelForTest, "自动", StringComparison.Ordinal) &&
                   string.Equals(app.FixtureStageSummaryForTest, "阶段 1 · edit · 8 步 · 工具 6 · 17.7s", StringComparison.Ordinal) &&
                   string.Equals(app.FixtureNarrationBadgeForTest, "过程旁白 · +22.1s", StringComparison.Ordinal) &&
                   app.HistoricalProbeMetaForTest.Contains("第 1 轮", StringComparison.Ordinal) &&
                   app.HistoricalProbeMetaForTest.Contains("0 步 · 0 段执行 · 工具 0", StringComparison.Ordinal) &&
                   app.HistoricalProbeDividerForTest.StartsWith("失败 · ↑1,234 ↓567", StringComparison.Ordinal) &&
                   app.HistoricalProbeDividerForTest.Contains("状态: 失败 · probe failure", StringComparison.Ordinal) &&
                   app.HistoricalUsageProbeDividerForTest.StartsWith("↑3,322 ↓222 · 22.2 tok/s| · $0.0123 · R 3,222 · RC 97.0%|", StringComparison.Ordinal) &&
                   app.HistoricalUsageProbeDividerForTest.Contains("缓存命中率: 97.0%", StringComparison.Ordinal) &&
                   app.HistoricalProbeCompactionForTest.Contains("上下文压缩已中断 · 未压缩", StringComparison.Ordinal),
                "Expected switching back to Chinese to update the composer, orchestration and stored transcript row labels" +
                $" [meta={app.HistoricalProbeMetaForTest}; divider={app.HistoricalProbeDividerForTest}; usageDivider={app.HistoricalUsageProbeDividerForTest}; comp={app.HistoricalProbeCompactionForTest}]");
            app.ShowTranscriptRowAtTopForTest(app.SpendDividerRowIndexForTest);
            host.Settle();
            Expect(host.FindAll("↑3,322 ↓222 · 22.2 tok/s · $0.0123 · R 3,222 · RC 97.0%", Role.Text).Count > 0,
                "Expected the rendered divider row to restore spend text after switching back to Chinese");
            app.OpenRowContextMenuForTest(0);
            host.Settle();
            var copyChinese = host.Find("复制", Role.MenuItem);
            var selectAllChinese = host.Find("全选", Role.MenuItem);
            Expect(copyChinese.Bounds.Width > 0f && selectAllChinese.Bounds.Width > 0f,
                "Expected switching back to Chinese to update transcript context menu labels");
            CheckState(host, "Language Switch Chinese");

            // Replay/aggregation parity checks: stored step records rebuild stages/status, round shift follows metrics,
            // compaction usage is counted, and the retain boundary tracks the newest completed compaction.
            var replayAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            var replayMessages = new List<StoredMessage>
            {
                new(1, ChatMessage.User("replay question"), null, replayAt),
                new(
                    2,
                    new ChatMessage(
                        MessageRole.Assistant,
                        [
                            new ThinkingBlock("replay thinking"),
                            new ToolCallBlock("call_replay_1", "write", "{\"path\":\"a.txt\"}"),
                        ]),
                    new TokenUsage(100, 20, 0, 0, 0),
                    replayAt.AddSeconds(1)),
                new(
                    3,
                    new ChatMessage(
                        MessageRole.Tool,
                        [new ToolResultBlock("call_replay_1", [new TextBlock("ok")], IsError: false)]),
                    null,
                    replayAt.AddSeconds(2)),
            };
            var replaySteps = new List<TurnStepRecord>
            {
                new(TurnStepKind.Thinking, string.Empty, string.Empty, 0, 120, TurnStepStatus.Ok, 1),
                new(TurnStepKind.Tool, "write", "call_replay_1", 120, 520, TurnStepStatus.Ok, 1),
            };
            var replayMetrics = new List<TurnMetric>
            {
                new(
                    "replay-session",
                    3,
                    replayAt,
                    replayAt.AddSeconds(2),
                    TurnMetricStatus.Completed,
                    Provider: "openai",
                    Model: "gpt-5.4",
                    InputTokens: 100,
                    OutputTokens: 20,
                    ToolCalls: 1,
                    StreamElapsed: TimeSpan.FromSeconds(1),
                    LastSeq: 3,
                    StepsJson: TurnStepsJson.Encode(replaySteps)),
            };
            var replayCompactions = new List<CompactionRecord>
            {
                new(
                    "replay-session",
                    2,
                    CompactionStatus.Completed,
                    CompactionReason.Auto,
                    "old compaction",
                    KeepSeq: 2,
                    Usage: new TokenUsage(10, 2, 0, 0, 0),
                    At: replayAt.AddSeconds(3)),
                new(
                    "replay-session",
                    4,
                    CompactionStatus.Completed,
                    CompactionReason.Manual,
                    "latest compaction",
                    KeepSeq: 3,
                    Usage: new TokenUsage(30, 5, 0, 0, 0),
                    At: replayAt.AddSeconds(4)),
            };
            var replayRows = ForgeTranscriptMapper.MapMessages(
                replayMessages,
                replayCompactions,
                latestCompletedCompactionSeq: 4,
                turnMetrics: replayMetrics);
            var replayUser = replayRows.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.UserMessage);
            var replayMeta = replayRows.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnMeta);
            var replayStages = replayRows.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
            var replayToolStage = replayStages.FirstOrDefault(
                static stage => stage.Steps?.Any(static step => step.Id == "call_replay_1") == true);
            var replayToolStep = replayToolStage?.Steps?.FirstOrDefault(static step => step.Id == "call_replay_1");
            var replayCompactionRows = replayRows.Where(static row => row.Kind == ForgeTranscriptRowKind.CompactionDivider).ToList();
            var replayKeepRows = replayRows.Where(static row => row.Kind == ForgeTranscriptRowKind.KeepBoundary).ToList();
            Expect(replayMeta?.Round == 3 && replayUser?.Round == 3 &&
                   replayUser.RoundLabel.Contains('3'),
                $"Expected metrics round 3 to shift the replayed round [meta={replayMeta?.Round}; user={replayUser?.Round}; label={replayUser?.RoundLabel}]");
            Expect(replayStages.Count == 2 &&
                   replayStages[0].Steps?.Count == 1 && replayStages[1].Steps?.Count == 1 &&
                   replayToolStep is not null && Math.Abs(replayToolStep.DurationMs - 400.0) < 1.0 &&
                   replayStages[0].ElapsedText.Length > 0 && replayStages[1].ElapsedText.Length > 0 &&
                   replayStages[0].StepSummaryText.Contains("120", StringComparison.Ordinal) &&
                   replayStages[1].StepSummaryText.Contains("400", StringComparison.Ordinal) &&
                   replayKeepRows.Count == 1 &&
                   replayRows.IndexOf(replayKeepRows[0]) > replayRows.IndexOf(replayStages[0]) &&
                   replayRows.IndexOf(replayKeepRows[0]) < replayRows.IndexOf(replayStages[1]),
                $"Expected stored steps to split the stage at the retain boundary and keep each part's durations [stages={replayStages.Count}; steps={string.Join(",", replayStages.Select(static stage => stage.Steps?.Count))}; toolMs={replayToolStep?.DurationMs}; headers={string.Join(" | ", replayStages.Select(static stage => stage.StepSummaryText))}]");
            Expect(ForgeTranscriptLocalization.StageHeaderText(1, "edit", 1, 1, 0.01).Contains("ms", StringComparison.OrdinalIgnoreCase),
                "Expected stage headers to keep sub-50ms durations");
            Expect(replayCompactionRows.Count == 2 &&
                   replayCompactionRows.Count(static row => row.CompactionKind == ForgeCompactionKind.Divider) == 1 &&
                   replayCompactionRows.First(static row => row.Seq == 2).CompactionKind == ForgeCompactionKind.Superseded &&
                   replayCompactionRows.First(static row => row.Seq == 4).CompactionKind == ForgeCompactionKind.Divider &&
                   replayKeepRows.Count == 1 && replayKeepRows[0].Seq == 3,
                $"Expected only the newest completed compaction to be the divider with its retain boundary [rows={string.Join(",", replayCompactionRows.Select(static row => row.Seq + ":" + row.CompactionKind))}; keeps={replayKeepRows.Count}]");

            var olderRows = ForgeTranscriptMapper.MapMessages(
                replayMessages,
                [replayCompactions[0]],
                latestCompletedCompactionSeq: 4,
                turnMetrics: replayMetrics);
            Expect(olderRows.All(static row => row.Kind != ForgeTranscriptRowKind.KeepBoundary) &&
                   olderRows.First(static row => row.Kind == ForgeTranscriptRowKind.CompactionDivider).CompactionKind == ForgeCompactionKind.Superseded,
                "Expected an older page without the latest compaction to draw no divider or guessed retain boundary");

            // Regression: a thought chunk the answer stream interleaved (ACP agents send agent_thought_chunk between
            // agent_message_chunks; the stored message merges them into one thinking block ahead of one text block) was
            // recorded as a stage of its own, which the replay drew as a stray card after the answer. It belongs to the
            // card above the answer.
            var interleavedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            const string interleavedAnswer = "评审已派出，正在后台审核本会话的全部改动；";
            var interleavedMessages = new List<StoredMessage>
            {
                new(1, ChatMessage.User("审一遍"), null, interleavedAt),
                new(
                    2,
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ThinkingBlock("先想"), new ToolCallBlock("call_interleaved_1", "spawn_agent", "{}")]),
                    null,
                    interleavedAt.AddSeconds(1)),
                new(
                    3,
                    new ChatMessage(
                        MessageRole.Tool,
                        [new ToolResultBlock("call_interleaved_1", [new TextBlock("started")], IsError: false)]),
                    null,
                    interleavedAt.AddSeconds(2)),
                new(
                    4,
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ThinkingBlock("再想"), new TextBlock(interleavedAnswer)]),
                    null,
                    interleavedAt.AddSeconds(3)),
            };
            var interleavedSteps = new List<TurnStepRecord>
            {
                new(TurnStepKind.Thinking, string.Empty, string.Empty, 0, 120, TurnStepStatus.Ok, 1),
                new(TurnStepKind.Tool, "spawn_agent", "call_interleaved_1", 120, 520, TurnStepStatus.Ok, 1),
                new(TurnStepKind.Thinking, string.Empty, string.Empty, 620, 720, TurnStepStatus.Ok, 1),
                new(TurnStepKind.Thinking, string.Empty, string.Empty, 720, 726, TurnStepStatus.Ok, 2),
            };
            var interleavedMetrics = new List<TurnMetric>
            {
                new(
                    "interleaved-session",
                    1,
                    interleavedAt,
                    interleavedAt.AddSeconds(3),
                    TurnMetricStatus.Completed,
                    Provider: "opencode",
                    Model: "deepseek-v4.1-flash",
                    InputTokens: 100,
                    OutputTokens: 20,
                    ToolCalls: 1,
                    StreamElapsed: TimeSpan.FromSeconds(1),
                    LastSeq: 4,
                    StepsJson: TurnStepsJson.Encode(interleavedSteps)),
            };
            var interleavedRows = ForgeTranscriptMapper.MapMessages(interleavedMessages, turnMetrics: interleavedMetrics);
            var interleavedStages = interleavedRows.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
            var interleavedAnswerRow = interleavedRows.Single(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse);
            Expect(interleavedStages.Count == 1 && interleavedStages[0].Steps?.Count == 4 &&
                   interleavedStages[0].Steps!.Count(static step => step.Family == ForgeStepFamily.Thinking) == 3 &&
                   interleavedRows.IndexOf(interleavedStages[0]) < interleavedRows.IndexOf(interleavedAnswerRow),
                $"Expected an interleaved thought chunk to stay in the card above the answer with no card after it [stages={interleavedStages.Count}; steps={interleavedStages.FirstOrDefault()?.Steps?.Count}; answerIdx={interleavedRows.IndexOf(interleavedAnswerRow)}]");
            Expect(string.Equals(interleavedAnswerRow.Text, interleavedAnswer, StringComparison.Ordinal) &&
                   string.IsNullOrEmpty(interleavedAnswerRow.NarrationBadge),
                $"Expected the one answer to replay as one final row [text={interleavedAnswerRow.Text}; badge={interleavedAnswerRow.NarrationBadge}]");

            // The same interleaving stored as separate blocks (providers that keep block order, e.g. Anthropic extended
            // thinking) replays as one answer under the reasoning card above it too.
            var blockInterleavedMessages = new List<StoredMessage>
            {
                new(1, ChatMessage.User("审一遍"), null, interleavedAt),
                new(
                    2,
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new TextBlock("评审已派出"), new ThinkingBlock("夹在中间"), new TextBlock("，正在后台审核")]),
                    null,
                    interleavedAt.AddSeconds(1)),
            };
            var blockInterleavedRows = ForgeTranscriptMapper.MapMessages(blockInterleavedMessages);
            var blockInterleavedStages = blockInterleavedRows.Where(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess).ToList();
            var blockInterleavedAnswers = blockInterleavedRows.Where(static row => row.Kind == ForgeTranscriptRowKind.AssistantResponse).ToList();
            Expect(blockInterleavedAnswers.Count == 1 &&
                   string.Equals(blockInterleavedAnswers[0].Text, "评审已派出，正在后台审核", StringComparison.Ordinal) &&
                   string.IsNullOrEmpty(blockInterleavedAnswers[0].NarrationBadge) &&
                   blockInterleavedStages.Count == 1 && blockInterleavedStages[0].Steps?.Count == 1 &&
                   blockInterleavedRows.IndexOf(blockInterleavedStages[0]) < blockInterleavedRows.IndexOf(blockInterleavedAnswers[0]),
                $"Expected interleaved blocks to replay as one answer under one card [answers={blockInterleavedAnswers.Count}; text={blockInterleavedAnswers.FirstOrDefault()?.Text}; stages={blockInterleavedStages.Count}]");

            sb.AppendLine($"[ReplayStats] Round={replayMeta?.Round}, Stages={replayStages.Count}, Steps={replayStages.Sum(static stage => stage.Steps?.Count ?? 0)}, KeepSeq={replayKeepRows.FirstOrDefault()?.Seq}");

            var liveSelfCheck = app.RunLiveTranscriptSelfChecksForTest();
            sb.AppendLine($"[LiveStatsSelfCheck] Ok={liveSelfCheck.Length == 0}");
            if (liveSelfCheck.Length > 0)
            {
                sb.AppendLine("  - " + liveSelfCheck);
                exitCode = 1;
            }

            var liveBarSelfCheck = app.RunLiveBarSelfChecksForTest();
            sb.AppendLine($"[LiveBarSelfCheck] Ok={liveBarSelfCheck.Length == 0}");
            if (liveBarSelfCheck.Length > 0)
            {
                sb.AppendLine("  - " + liveBarSelfCheck);
                exitCode = 1;
            }

            var (queuedQuestionSeq, standaloneQuestionSeq) = app.RunQuestionCardSeqParityForTest(42, "verify_question_seq");
            sb.AppendLine($"[QuestionCardSeq] Queued={queuedQuestionSeq}, Standalone={standaloneQuestionSeq}");
            Expect(queuedQuestionSeq == 42 && standaloneQuestionSeq == 42,
                $"Expected queued and standalone question cards to bind the assistant message seq [queued={queuedQuestionSeq}; standalone={standaloneQuestionSeq}]");

            var liveSplit = app.RunLiveStageKeepBoundarySplitForTest();
            sb.AppendLine(
                $"[LiveStageSplit] Stages={liveSplit.StageCount}, Before={liveSplit.BeforeSteps}, After={liveSplit.AfterSteps}, KeepBetween={liveSplit.KeepBetween}");
            Expect(liveSplit.StageCount == 2 && liveSplit.BeforeSteps == 1 && liveSplit.AfterSteps == 1 &&
                   liveSplit.BeforeStageIndex == liveSplit.AfterStageIndex && liveSplit.KeepBetween && liveSplit.LiveProcessSealed,
                "Expected the live multi-step stage card to split at the retain boundary and keep the live stage sealed");

            foreach (var requestFirst in new[] { true, false })
            {
                var ask = app.RunLiveAskQuestionForTest(requestFirst);
                sb.AppendLine(
                    $"[AskQuestionCard] RequestFirst={requestFirst}, Cards={ask.Cards}, AskStages={ask.AskStages}, AskSteps={ask.AskSteps}, AskSegments={ask.AskSegments}, CardState={ask.CardState}, Steps={ask.TurnSteps}, Stages={ask.TurnStages}, Tools={ask.TurnTools}");
                Expect(ask.Cards == 1 && ask.AskStages == 0 && ask.AskSteps == 0 && ask.AskSegments == 0 &&
                       ask.CardSeq == 102 && ask.CardState == ForgeQuestionState.Answered &&
                       ask.TurnSteps == 1 && ask.TurnStages == 1 && ask.TurnTools == 1,
                    $"Expected one answered question card and no ask stage, step or timing block [requestFirst={requestFirst}; cards={ask.Cards}; askStages={ask.AskStages}; askSteps={ask.AskSteps}; askSegments={ask.AskSegments}; seq={ask.CardSeq}; state={ask.CardState}; steps={ask.TurnSteps}; stages={ask.TurnStages}; tools={ask.TurnTools}]");
            }

            // Duration bar clicks in a long stage: 400 steps split into two single blocks (#1 and #301) and two merged
            // clusters (299 and 99 steps), so the blocks sit past step 256, segment 128 and 64 merged segments - every
            // block still opens the drawer of the steps it covers. One step inside the first cluster owns no segment, as
            // a replayed background call has it, so a block's segment range and its step range are not the same.
            app.SeedWideStageForBarClickTest(400);
            host.Settle();
            app.ShowTranscriptRowAtTopForTest(1);
            host.Settle();
            CheckState(host, "Wide Stage Bar");

            var wideStage = app.WideStageForTest;
            var blockPrefix = $"{ForgeTranscriptLocalization.RoundLabel(3)} · {Loc.Instance.Format("turn.stage", "1")}";
            host.Click(
                $"{blockPrefix} · #2–#300 {Loc.Instance.Format("turn.clusterTooltip", "299")}",
                Role.Button);
            host.Settle();
            Expect(
                wideStage is { IsStepsExpanded: true, ActiveClusterFirst: 1, ActiveClusterCount: 299 } &&
                host.FindAll("#2–#300", Role.Text).Count > 0,
                $"Expected the 299-step cluster block to open its drawer [expanded={wideStage?.IsStepsExpanded}; first={wideStage?.ActiveClusterFirst}; count={wideStage?.ActiveClusterCount}]");
            CheckState(host, "Wide Stage Cluster Drawer");

            // The cluster's own step list drills beyond step 256 too.
            host.Click("step-258", Role.Button);
            host.Settle();
            Expect(
                wideStage is { IsStepsExpanded: true, ActiveSegmentIndex: 257, DrilledFromCluster: true, ActiveClusterFirst: 1, ActiveClusterCount: 299 },
                $"Expected the cluster drawer's step row past step 256 to drill into that step [expanded={wideStage?.IsStepsExpanded}; step={wideStage?.ActiveSegmentIndex}; drilled={wideStage?.DrilledFromCluster}]");
            CheckState(host, "Wide Stage Cluster Drill");

            host.Click($"{blockPrefix} · #301 step-301", Role.Button);
            host.Settle();
            Expect(
                wideStage is { IsStepsExpanded: true, ActiveSegmentIndex: 300, ActiveClusterFirst: -1 } &&
                wideStage.DrilledFromCluster == false,
                $"Expected the single block past step 256 to open its drawer [expanded={wideStage?.IsStepsExpanded}; step={wideStage?.ActiveSegmentIndex}; clusterFirst={wideStage?.ActiveClusterFirst}]");
            CheckState(host, "Wide Stage Single Drawer");

            host.Click(
                $"{blockPrefix} · #302–#400 {Loc.Instance.Format("turn.clusterTooltip", "99")}",
                Role.Button);
            host.Settle();
            Expect(
                wideStage is { IsStepsExpanded: true, ActiveClusterFirst: 301, ActiveClusterCount: 99 } &&
                host.FindAll("#302–#400", Role.Text).Count > 0,
                $"Expected the cluster block past segment 128 to open its drawer [expanded={wideStage?.IsStepsExpanded}; first={wideStage?.ActiveClusterFirst}; count={wideStage?.ActiveClusterCount}]");
            CheckState(host, "Wide Stage Late Cluster Drawer");

            // A language switch relabels the segments, so the cached block names have to go with them.
            app.ApplyLanguageForTest("en");
            host.Settle();
            var englishPrefix = $"{ForgeTranscriptLocalization.RoundLabel(3)} · {Loc.Instance.Format("turn.stage", "1")}";
            host.Click(
                $"{englishPrefix} · #2–#300 {Loc.Instance.Format("turn.clusterTooltip", "299")}",
                Role.Button);
            host.Settle();
            Expect(
                wideStage is { IsStepsExpanded: true, ActiveClusterFirst: 1, ActiveClusterCount: 299 },
                $"Expected the block names to follow a language switch [expanded={wideStage?.IsStepsExpanded}; first={wideStage?.ActiveClusterFirst}; count={wideStage?.ActiveClusterCount}]");
            CheckState(host, "Wide Stage Language Switch");
            app.ApplyLanguageForTest("zh-Hans");
            host.Settle();
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sb.AppendLine("[Cleanup] " + ex.Message);
                exitCode = 2;
            }
        }

        sb.AppendLine($"[Result] ExitCode={exitCode}");
        var output = sb.ToString();
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            File.WriteAllText(reportPath, output, Encoding.UTF8);
        }
        else
        {
            Console.WriteLine(output);
        }

        return exitCode;
    }
}
