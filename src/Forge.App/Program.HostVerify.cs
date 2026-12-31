using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Localization;
using Forge.App.UI.Controls;
using Forge.Core.Agents;
using Forge.Core.Automations;
using Forge.Core.Storage;
using Forge.Workspace;

namespace Forge.App;

internal static partial class Program
{
    private static async Task<int> RunHeadlessHostVerificationAsync(string? reportPath)
    {
        var sb = new StringBuilder();
        var exitCode = 0;
        var tempRoot = Path.Combine(Path.GetTempPath(), "forge_host_verify_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var repoDir = Path.Combine(tempRoot, "repo");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(repoDir);

        try
        {
            var git = new GitCli();
            await git.RunAsync(repoDir, ["init", "-b", "main"]).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "seed\n", Encoding.UTF8).ConfigureAwait(false);
            await git.RunAsync(repoDir, ["add", "."]).ConfigureAwait(false);
            await git.RunAsync(repoDir, ["-c", "user.name=Verify", "-c", "user.email=verify@forge.local", "commit", "-m", "seed"]).ConfigureAwait(false);

            static string LastMessageRole(string body)
            {
                using var document = JsonDocument.Parse(body);
                var messages = document.RootElement.GetProperty("messages");
                return messages[messages.GetArrayLength() - 1].GetProperty("role").GetString() ?? string.Empty;
            }

            var titleRequestCapped = 0;
            using var server = new FakeOpenAiServer((body, usage) =>
            {
                if (!body.Contains("\"tools\":[{", StringComparison.Ordinal))
                {
                    // The session title request carries no tools. Like a model that reasons by default, the answer spends
                    // its output budget on reasoning before it ever reaches a title: a request that carries an output cap
                    // comes back cut off with reasoning only, so no title text exists to name the session with.
                    if (body.Contains("\"max_completion_tokens\":", StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref titleRequestCapped, 1);
                        return ChatReasoningOnlyPayload("weighing a title for the conversation", usage);
                    }

                    return ChatTextPayload("Release notes check", usage);
                }

                if (string.Equals(LastMessageRole(body), "tool", StringComparison.Ordinal))
                {
                    return ChatTextPayload("fake assistant reply marker", usage);
                }

                if (body.Contains("write revert-me.txt second", StringComparison.Ordinal))
                {
                    return ToolCallPayload(
                        "call_host_write_second",
                        "write",
                        "{\"path\":\"revert-me-second.txt\",\"content\":\"second\\n\"}",
                        usage);
                }

                if (body.Contains("write revert-me.txt", StringComparison.Ordinal))
                {
                    return ToolCallPayload(
                        "call_host_write",
                        "write",
                        "{\"path\":\"revert-me.txt\",\"content\":\"after\\n\"}",
                        usage);
                }

                return ChatTextPayload("fake assistant reply marker", usage);
            });

            var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The verify process path is unavailable.");
            var fakeAcpArguments = string.Equals(
                Path.GetFileNameWithoutExtension(processPath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase)
                ? new[] { Path.Combine(AppContext.BaseDirectory, typeof(Program).Assembly.GetName().Name + ".dll"), "--fake-acp-agent" }
                : ["--fake-acp-agent"];
            var settingsPath = Path.Combine(dataDir, "settings.json");
            await File.WriteAllTextAsync(
                settingsPath,
                "{\"providers\":{\"items\":[{\"id\":\"p-fake\",\"name\":\"Fake Local\","
                + "\"protocol\":\"openai-compatible\",\"baseUrl\":\"" + server.BaseUrl + "\","
                + "\"model\":\"fake-model\",\"models\":[\"fake-model\"],\"thinking\":\"off\"},"
                + "{\"id\":\"p-acp\",\"name\":\"Fake ACP\",\"protocol\":\"acp\",\"command\":"
                + JsonQuote(processPath)
                + ",\"arguments\":[" + string.Join(",", fakeAcpArguments.Select(JsonQuote))
                + "],\"environment\":{\"ACP_DEMO\":\"value\"},"
                + "\"models\":[\"acp-model-a\"],\"thinking\":\"off\"}]},"
                + "\"preferences\":{\"language\":\"zh-Hans\",\"toolsPermission\":\"workspace\",\"toolsDisabled\":[]}}",
                Encoding.UTF8).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                Path.Combine(dataDir, "provider-models.json"),
                "{\"version\":1,\"providers\":{},\"acp\":{\"p-acp\":{\"models\":[\"acp-model-a\",\"acp-model-b\"]}}}",
                Encoding.UTF8).ConfigureAwait(false);

            var paths = ForgeAppPaths.Create(dataDir, repoDir);
            await using var backend = new ForgeBackendService(paths);
            var snapshots = await backend.LoadProjectsAndSessionsAsync().ConfigureAwait(false);
            var project = snapshots[0].Project;
            var session = await backend.CreateSessionAsync(project, "Host Verify").ConfigureAwait(false);
            var configured = backend.LoadProviders().Models.FirstOrDefault(model => model.IsConfigured);
            if (configured is null)
            {
                sb.AppendLine("[Host] No configured model was loaded");
                exitCode = 1;
                sb.AppendLine($"[Result] ExitCode={exitCode}");
                return await FinishHostVerifyAsync(sb, reportPath, exitCode, tempRoot).ConfigureAwait(false);
            }

            var providerLoad = backend.LoadProviders();
            var acpModels = providerLoad.Models.Where(static model => model.IsAcp).ToList();
            var acpOk = acpModels.Count == 2
                && acpModels.All(model => model.ProviderId == "p-acp"
                    && model.IsConfigured
                    && model.ProviderKind == "acp"
                    && model.Acp is { } acp
                    && string.Equals(acp.Command, processPath, StringComparison.Ordinal)
                    && acp.Arguments.SequenceEqual(fakeAcpArguments, StringComparer.Ordinal)
                    && acp.Environment.TryGetValue("ACP_DEMO", out var demo)
                    && demo == "value")
                && acpModels.Any(static model => model.ModelId == "acp-model-b");
            sb.AppendLine($"[HostProviders] FakeDefault={configured.ModelId}, AcpModels={acpModels.Count}, AcpOk={acpOk}");
            if (!acpOk)
            {
                sb.AppendLine("  - Expected the ACP provider to load its cached models and launch configuration");
                exitCode = 1;
            }

            var events = new List<AgentEvent>();
            await backend.RunAgentTurnAsync(
                session,
                configured,
                ThinkingEffort.Off,
                "write revert-me.txt",
                ev => events.Add(ev),
                (_, approvalId) => backend.ResolveApproval(approvalId, allow: false)).ConfigureAwait(false);

            var wroteFile = File.Exists(Path.Combine(repoDir, "revert-me.txt"));
            var fileText = wroteFile ? await File.ReadAllTextAsync(Path.Combine(repoDir, "revert-me.txt")).ConfigureAwait(false) : string.Empty;
            var completed = events.OfType<AgentTurnCompleted>().Any(turn => turn.AgentId == "root");
            var toolRan = events.OfType<AgentToolFinished>().Any(tool => tool.Call.Name == "write" && !tool.Result.IsError);
            sb.AppendLine($"[HostTurn] Completed={completed}, ToolRan={toolRan}, WroteFile={wroteFile}, TextMatch={fileText == "after\n"}");
            if (!completed || !toolRan || !wroteFile || fileText != "after\n")
            {
                sb.AppendLine("  - Expected the root turn to complete and the write tool to create revert-me.txt");
                exitCode = 1;
            }

            var turnMetrics = await backend.LoadSessionTurnMetricsAsync(session.Id).ConfigureAwait(false);
            var turnMetric = turnMetrics.Count > 0 ? turnMetrics[turnMetrics.Count - 1] : null;
            var recordedSteps = TurnStepsJson.Decode(turnMetric?.StepsJson);
            var recordedToolStep = recordedSteps.FirstOrDefault(static step =>
                step.Kind == TurnStepKind.Tool
                && string.Equals(step.CallId, "call_host_write", StringComparison.Ordinal));
            var metricOk = turnMetric is { ToolCalls: >= 1, SpillCount: 0, SpillBytes: 0 }
                && recordedToolStep is not null;
            sb.AppendLine($"[HostTurnMetrics] ToolCalls={turnMetric?.ToolCalls}, Steps={recordedSteps.Count}, RecordedStatus={recordedToolStep?.Status}, Spill={turnMetric?.SpillCount}/{turnMetric?.SpillBytes}");
            if (!metricOk)
            {
                sb.AppendLine("  - Expected the persisted turn metric to carry the write tool count, zero spills and its encoded step");
                exitCode = 1;
            }

            var pageLoad = await backend.LoadSessionPageAsync(session.Id).ConfigureAwait(false);
            var replayedRows = ForgeTranscriptMapper.MapMessages(
                pageLoad.Page.Messages,
                pageLoad.Compactions,
                pageLoad.LatestCompletedCompactionSeq,
                pageLoad.Metrics);
            var replayedStage = replayedRows.FirstOrDefault(static row => row.Kind == ForgeTranscriptRowKind.TurnProcess);
            var replayedToolStep = replayedStage?.Steps?.FirstOrDefault(static step =>
                string.Equals(step.Id, "call_host_write", StringComparison.Ordinal));
            var seed = await backend.LoadSessionUsageSeedAsync(
                session.Id,
                pageLoad.Page.Messages,
                pageLoad.Metrics,
                pageLoad.Compactions,
                pageLoad.MetricsKnown).ConfigureAwait(false);
            var cumulativeOk = seed.Cumulative.InputTokens >= 200
                && seed.Cumulative.OutputTokens >= 40
                && seed.Cumulative.CacheReadTokens >= 80;
            sb.AppendLine($"[HostTurnReplay] StageSteps={replayedStage?.Steps?.Count ?? 0}, ToolStep={replayedToolStep?.Title}, SeedTurns={seed.TurnCount}, SeedTools={seed.ToolCalls}, SeedIn={seed.Cumulative.InputTokens}, SeedOut={seed.Cumulative.OutputTokens}, SeedCacheRead={seed.Cumulative.CacheReadTokens}, SeedSpill={seed.SpillCount}/{seed.SpillBytes}");
            if (replayedToolStep is null || seed.TurnCount < 1 || seed.ToolCalls < 1 || !cumulativeOk)
            {
                sb.AppendLine("  - Expected the metrics replay to rebuild the tool stage and the usage seed to restore turns/tools/usage");
                exitCode = 1;
            }

            // Cross-page usage aggregation: the seed must sum every stored message, not just the tail page.
            var usageSession = await backend.CreateGeneralSessionAsync("Usage Seed Verify").ConfigureAwait(false);
            await using (var store = new SqliteSessionStore(dataDir))
            {
                for (var i = 0; i < 65; i++)
                {
                    await store.AppendAsync(
                        usageSession.Id,
                        ChatMessage.User("stored question " + i),
                        null,
                        CancellationToken.None).ConfigureAwait(false);
                    var storedMessage = new ChatMessage(MessageRole.Assistant, [new TextBlock("stored answer " + i)]);
                    await store.AppendAsync(
                        usageSession.Id,
                        storedMessage,
                        new TokenUsage(10, 1, 2, 0, 0),
                        CancellationToken.None).ConfigureAwait(false);
                }
            }

            var usagePage = await backend.LoadSessionPageAsync(usageSession.Id, long.MaxValue, 100, null).ConfigureAwait(false);
            var tailInputSum = 0;
            for (var i = 0; i < usagePage.Page.Messages.Count; i++)
            {
                if (usagePage.Page.Messages[i].Usage is { } tailUsage)
                {
                    tailInputSum += tailUsage.InputTokens;
                }
            }

            var usageSeedWatch = Stopwatch.StartNew();
            var usageSeed = await backend.LoadSessionUsageSeedAsync(
                usageSession.Id,
                usagePage.Page.Messages,
                usagePage.Metrics,
                usagePage.Compactions,
                usagePage.MetricsKnown).ConfigureAwait(false);
            usageSeedWatch.Stop();
            var crossPageOk = usageSeed.Cumulative.InputTokens == 650
                && usageSeed.Cumulative.OutputTokens == 65
                && usageSeed.Cumulative.CacheReadTokens == 130
                && tailInputSum == 500
                && usageSeed.Cumulative.InputTokens > tailInputSum
                && usageSeed.TurnCount == 0
                && usageSeed.SpillCount == 0
                && usageSeed.SpillBytes == 0;
            sb.AppendLine($"[HostUsageSeed] FullIn={usageSeed.Cumulative.InputTokens}, TailIn={tailInputSum}, FullOut={usageSeed.Cumulative.OutputTokens}, FullCacheRead={usageSeed.Cumulative.CacheReadTokens}, Turns={usageSeed.TurnCount}, Spill={usageSeed.SpillCount}/{usageSeed.SpillBytes}, Ms={usageSeedWatch.ElapsedMilliseconds}");
            if (!crossPageOk)
            {
                sb.AppendLine("  - Expected the usage seed to aggregate all stored messages across pages and report known zero turns/spills");
                exitCode = 1;
            }

            // Spill totals come from turn_metrics; rows written before the spill columns read as unknown, never zero.
            var spillSession = await backend.CreateGeneralSessionAsync("Spill Seed Verify").ConfigureAwait(false);
            var unknownSpillSession = await backend.CreateGeneralSessionAsync("Spill Unknown Verify").ConfigureAwait(false);
            var metricAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            await using (var metricsStore = new SqliteTurnMetricsStore(dataDir))
            {
                await metricsStore.WriteAsync(
                    new TurnMetric(
                        spillSession.Id,
                        1,
                        metricAt,
                        metricAt.AddSeconds(1),
                        TurnMetricStatus.Completed,
                        LastSeq: 2,
                        SpillCount: 2,
                        SpillBytes: 300),
                    CancellationToken.None).ConfigureAwait(false);
                await metricsStore.WriteAsync(
                    new TurnMetric(
                        spillSession.Id,
                        2,
                        metricAt.AddSeconds(2),
                        metricAt.AddSeconds(3),
                        TurnMetricStatus.Completed,
                        LastSeq: 4,
                        SpillCount: 1,
                        SpillBytes: 100),
                    CancellationToken.None).ConfigureAwait(false);
                await metricsStore.WriteAsync(
                    new TurnMetric(
                        unknownSpillSession.Id,
                        1,
                        metricAt,
                        metricAt.AddSeconds(1),
                        TurnMetricStatus.Completed,
                        LastSeq: 2),
                    CancellationToken.None).ConfigureAwait(false);
            }

            var spillPage = await backend.LoadSessionPageAsync(spillSession.Id, long.MaxValue, 100, null).ConfigureAwait(false);
            var spillSeed = await backend.LoadSessionUsageSeedAsync(
                spillSession.Id,
                spillPage.Page.Messages,
                spillPage.Metrics,
                spillPage.Compactions,
                spillPage.MetricsKnown).ConfigureAwait(false);
            var unknownSpillPage = await backend.LoadSessionPageAsync(unknownSpillSession.Id, long.MaxValue, 100, null).ConfigureAwait(false);
            var unknownSpillSeed = await backend.LoadSessionUsageSeedAsync(
                unknownSpillSession.Id,
                unknownSpillPage.Page.Messages,
                unknownSpillPage.Metrics,
                unknownSpillPage.Compactions,
                unknownSpillPage.MetricsKnown).ConfigureAwait(false);
            var spillSeedOk = spillSeed.TurnCount == 2
                && spillSeed.SpillCount == 3
                && spillSeed.SpillBytes == 400
                && unknownSpillSeed.TurnCount == 1
                && unknownSpillSeed.SpillCount is null
                && unknownSpillSeed.SpillBytes is null;
            sb.AppendLine($"[HostSpillSeed] Known={spillSeed.SpillCount}/{spillSeed.SpillBytes}, LegacyNull={unknownSpillSeed.SpillCount?.ToString() ?? "null"}/{unknownSpillSeed.SpillBytes?.ToString() ?? "null"}");
            if (!spillSeedOk)
            {
                sb.AppendLine("  - Expected turn_metrics spill totals to sum exactly and legacy NULL rows to stay unknown");
                exitCode = 1;
            }

            var turnRequest = FirstRequestBody(server, "\"tools\":[{");
            var toolNames = ReadToolNames(turnRequest);
            string[] expectedTools =
            [
                "read", "write", "edit", "ls", "find", "grep", "repo_map", "skill",
                "web_fetch", "git_status", "git_commit",
                "spawn_agent", "message_session", "todo_list", "ask_user_question",
            ];
            var missing = expectedTools.Where(name => !toolNames.Contains(name, StringComparer.Ordinal)).ToArray();
            var hasRunCode = toolNames.Contains("run_code", StringComparer.Ordinal);
            var scriptCatalogHasSpecs = !hasRunCode
                || (turnRequest.Contains("spec_edit", StringComparison.Ordinal)
                    && turnRequest.Contains("spec_validate", StringComparison.Ordinal));
            var hasModels = toolNames.Contains("models", StringComparer.Ordinal)
                || turnRequest.Contains("- models", StringComparison.Ordinal);
            var hasExtension = toolNames.Contains("extension", StringComparer.Ordinal);
            sb.AppendLine($"[HostTools] Count={toolNames.Count}, Missing=[{string.Join(",", missing)}], HasRunCode={hasRunCode}, ScriptCatalogHasSpecs={scriptCatalogHasSpecs}, HasModels={hasModels}, HasExtension={hasExtension}");
            if (missing.Length > 0 || !scriptCatalogHasSpecs || !hasModels || !hasExtension)
            {
                sb.AppendLine($"  - Expected the assembled host surface to include: {string.Join(", ", expectedTools)}, extension authoring (and spec tools through the script catalog)");
                exitCode = 1;
            }

            var hasCacheKey = turnRequest.Contains("\"prompt_cache_key\":\"", StringComparison.Ordinal);
            var hasCacheRetention = turnRequest.Contains("\"prompt_cache_retention\":\"", StringComparison.Ordinal);
            sb.AppendLine($"[HostCacheWire] PromptCacheKey={hasCacheKey}, Retention={hasCacheRetention}");
            if (!hasCacheKey || !hasCacheRetention)
            {
                sb.AppendLine("  - Expected the openai-compatible host request to carry prompt_cache_key and prompt_cache_retention");
                exitCode = 1;
            }

            var hasSkillIndex = turnRequest.Contains("<skills>", StringComparison.Ordinal);
            var skillRoot = Path.Combine(dataDir, "builtin-skills");
            var materializedSkills = Directory.Exists(skillRoot)
                ? Directory.GetFiles(skillRoot, "SKILL.md", SearchOption.AllDirectories).Length
                : 0;
            sb.AppendLine($"[HostSkills] SkillIndexInPrompt={hasSkillIndex}, MaterializedSkills={materializedSkills}");
            if (!hasSkillIndex || materializedSkills == 0)
            {
                sb.AppendLine("  - Expected built-in skills to materialize and the skill index to be part of the root prompt");
                exitCode = 1;
            }

            // The auto title request runs in the background after the first user message is persisted.
            string? generatedTitle = null;
            string? generatedSource = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var current = await backend.LoadSessionAsync(session.Id).ConfigureAwait(false);
                if (current is { TitleSource: not null })
                {
                    generatedTitle = current.Title;
                    generatedSource = current.TitleSource;
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            sb.AppendLine($"[HostTitle] Title='{generatedTitle}', Source={generatedSource}, RequestCapped={Volatile.Read(ref titleRequestCapped)}");
            if (!string.Equals(generatedTitle, "Release notes check", StringComparison.Ordinal)
                || generatedSource != SessionTitleSource.Agent)
            {
                sb.AppendLine("  - Expected the background title request to name the session from the model answer");
                exitCode = 1;
            }

            if (Volatile.Read(ref titleRequestCapped) != 0)
            {
                sb.AppendLine("  - Expected the background title request to carry no output cap that reasoning can exhaust");
                exitCode = 1;
            }

            // ACP end to end: the real AcpHost/AcpProvider stack starts the fake ACP process, initializes it, opens a
            // session, streams the prompt answer, and derives the session title through the temporary completion session.
            var acpSession = await backend.CreateGeneralSessionAsync("ACP Verify").ConfigureAwait(false);
            var acpModel = acpModels.First(static model => model.ModelId == "acp-model-a");
            var acpEvents = new List<AgentEvent>();
            await backend.RunAgentTurnAsync(
                acpSession,
                acpModel,
                ThinkingEffort.Off,
                "hello fake acp",
                ev => acpEvents.Add(ev),
                (_, approvalId) => backend.ResolveApproval(approvalId, allow: false)).ConfigureAwait(false);
            var acpCompleted = acpEvents.OfType<AgentTurnCompleted>().Any(static turn => turn.AgentId == "root");
            var acpStored = await backend.LoadSessionMessagesAsync(acpSession.Id).ConfigureAwait(false);
            var acpReply = acpStored.Any(static stored => stored.Message.Content.Any(
                static block => block is TextBlock text && text.Text.Contains("fake acp reply", StringComparison.Ordinal)));
            string? acpTitle = null;
            string? acpTitleSource = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var current = await backend.LoadSessionAsync(acpSession.Id).ConfigureAwait(false);
                if (current is { TitleSource: not null })
                {
                    acpTitle = current.Title;
                    acpTitleSource = current.TitleSource;
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            var acpE2eOk = acpCompleted
                && acpReply
                && string.Equals(acpTitle, "ACP Fake Title", StringComparison.Ordinal)
                && acpTitleSource == SessionTitleSource.Agent;
            sb.AppendLine($"[HostAcpE2E] Completed={acpCompleted}, Reply={acpReply}, Title='{acpTitle}', Source={acpTitleSource}");
            if (!acpE2eOk)
            {
                sb.AppendLine("  - Expected the fake ACP process to answer a real ACP turn and generate the session title");
                exitCode = 1;
            }

            // Rewind: a second turn adds another file; staging to the second prompt then staging again to the first prompt
            // must leave both files at the first prompt's pre-turn state (absent), and Undo must restore the state before
            // the first rewind ("after\n" + "second\n"), not the intermediate state. Commit clears the history tail.
            var secondEvents = new List<AgentEvent>();
            await backend.RunAgentTurnAsync(
                session,
                configured,
                ThinkingEffort.Off,
                "write revert-me.txt second",
                ev => secondEvents.Add(ev),
                (_, approvalId) => backend.ResolveApproval(approvalId, allow: false),
                generateTitle: false).ConfigureAwait(false);
            var secondPath = Path.Combine(repoDir, "revert-me-second.txt");
            var secondText = File.Exists(secondPath)
                ? await File.ReadAllTextAsync(secondPath).ConfigureAwait(false)
                : string.Empty;
            var messages = await backend.LoadSessionMessagesAsync(session.Id).ConfigureAwait(false);
            var userSeqs = messages
                .Where(static message => message.Message.Role == MessageRole.User && message.Message.Kind != MessageKind.Synthetic)
                .Select(static message => message.Seq)
                .OrderBy(static seq => seq)
                .ToList();
            if (userSeqs.Count < 2 || secondText.Replace("\r\n", "\n", StringComparison.Ordinal) != "second\n")
            {
                sb.AppendLine($"[HostRevert] SecondTurnText={secondText.Replace("\r\n", "\\n", StringComparison.Ordinal)}, UserMessages={userSeqs.Count}");
                sb.AppendLine("  - Expected a second persisted user turn writing revert-me-second.txt");
                exitCode = 1;
            }
            else
            {
                var firstSeq = userSeqs[0];
                var secondSeq = userSeqs[1];
                await backend.StageRevertAsync(session.Id, secondSeq, 0).ConfigureAwait(false);
                var firstStageRemovedSecond = !File.Exists(secondPath) && File.Exists(Path.Combine(repoDir, "revert-me.txt"));
                await backend.StageRevertAsync(session.Id, firstSeq, 0).ConfigureAwait(false);
                var repeatedStagedRemoved = !File.Exists(Path.Combine(repoDir, "revert-me.txt")) && !File.Exists(secondPath);
                var undoResult = await backend.UndoRevertAsync(session.Id).ConfigureAwait(false);
                var undoFirst = File.Exists(Path.Combine(repoDir, "revert-me.txt"))
                    ? await File.ReadAllTextAsync(Path.Combine(repoDir, "revert-me.txt")).ConfigureAwait(false)
                    : string.Empty;
                var undoSecond = File.Exists(secondPath)
                    ? await File.ReadAllTextAsync(secondPath).ConfigureAwait(false)
                    : string.Empty;
                await backend.StageRevertAsync(session.Id, firstSeq, 0).ConfigureAwait(false);
                var committed = await backend.CommitRevertAsync(session.Id).ConfigureAwait(false);
                var messagesAfter = await backend.LoadSessionMessagesAsync(session.Id).ConfigureAwait(false);
                var secondCommit = await backend.CommitRevertAsync(session.Id).ConfigureAwait(false);
                var undoFirstNormalized = undoFirst.Replace("\r\n", "\n", StringComparison.Ordinal);
                var undoSecondNormalized = undoSecond.Replace("\r\n", "\n", StringComparison.Ordinal);
                sb.AppendLine($"[HostRevert] FirstStageRemovedSecond={firstStageRemovedSecond}, RepeatedStagedRemoved={repeatedStagedRemoved}, UndoResult={undoResult}, UndoFirst={undoFirstNormalized.Replace("\n", "\\n", StringComparison.Ordinal)}, UndoSecond={undoSecondNormalized.Replace("\n", "\\n", StringComparison.Ordinal)}, Committed={committed}, MessagesBefore={messages.Count}, MessagesAfter={messagesAfter.Count}, StagedCleared={!secondCommit}");
                if (!firstStageRemovedSecond || !repeatedStagedRemoved || undoResult != true || undoFirstNormalized != "after\n" || undoSecondNormalized != "second\n" || !committed || messagesAfter.Count >= messages.Count || secondCommit)
                {
                    sb.AppendLine("  - Expected repeated rewind to restore files at each boundary, Undo to restore the pre-first-rewind files, and commit to clear the history tail");
                    exitCode = 1;
                }
            }

            // Notifications: keyed dedupe, dismiss, and the settings switch shutting every notification off.
            var center = ForgeNotificationCenter.Current;
            center.ConfigureSettingsPath(settingsPath);
            var owner = new object();
            center.AttachUi(owner, static () => { });
            center.SetForegroundOverride(true);
            center.SetNotificationsEnabled(true);
            var shown = center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Verify Title"), LocText.Literal("Verify Body"), "verify:key");
            var shownAgain = center.Notify(ForgeNotificationLevel.Success, LocText.Literal("Verify Title"), LocText.Literal("Verify Body"), "verify:key");
            var buffer = new ForgeNotificationView[ForgeNotificationCenter.MaxItems];
            var uiCount = center.CopyUiItems(buffer);
            var deduped = uiCount == 1 && buffer[0].Key == "verify:key" && buffer[0].Count == 2;
            var dismissed = center.Dismiss("verify:key");
            var afterDismiss = center.CopyUiItems(buffer);
            var dismissLeaving = afterDismiss == 1 && buffer[0].IsLeaving;
            center.SetNotificationsEnabled(false);
            var disabledResult = center.Notify(ForgeNotificationLevel.Info, LocText.Literal("Off"), LocText.Literal("Off body"), "verify:off");
            center.SetNotificationsEnabled(true);
            center.DetachUi(owner);
            sb.AppendLine($"[HostNotifications] Shown={shown}, Deduped={deduped}, Dismissed={dismissed}, DismissLeaving={dismissLeaving}, DisabledBlocked={!disabledResult}");
            if (!shown || !shownAgain || !deduped || !dismissed || !dismissLeaving || disabledResult)
            {
                sb.AppendLine("  - Expected keyed dedupe, dismiss and the live notifications switch to behave");
                exitCode = 1;
            }

            if (!await RunNotificationCenterSelfCheckAsync(sb).ConfigureAwait(false))
            {
                exitCode = 1;
            }

            var inboxId = "verify-inbox-" + Guid.NewGuid().ToString("N")[..8];
            var enqueued = await backend.EnqueueInboxAsync(new SessionInboxItem(
                inboxId,
                session.Id,
                SessionInboxKind.User,
                SessionInboxDelivery.Queue,
                "persisted pending prompt",
                [new FileBlock("text/plain", "attachment payload", "note.txt")])).ConfigureAwait(false);
            var inboxAfterEnqueue = await backend.LoadInboxAsync(session.Id).ConfigureAwait(false);
            var deliveryChanged = await backend.ChangeInboxDeliveryAsync(session.Id, inboxId, SessionInboxDelivery.Steer).ConfigureAwait(false);
            var inboxAfterChange = await backend.LoadInboxAsync(session.Id).ConfigureAwait(false);
            var removed = await backend.RemoveInboxAsync(inboxId).ConfigureAwait(false);
            var inboxAfterRemove = await backend.LoadInboxAsync(session.Id).ConfigureAwait(false);
            var inboxOk = enqueued.Created
                && inboxAfterEnqueue.Count == 1
                && inboxAfterEnqueue[0].Id == inboxId
                && inboxAfterEnqueue[0].Text == "persisted pending prompt"
                && inboxAfterEnqueue[0].Attachments is { Count: 1 }
                && deliveryChanged
                && inboxAfterChange.Count == 1
                && inboxAfterChange[0].Delivery == SessionInboxDelivery.Steer
                && removed
                && inboxAfterRemove.Count == 0;
            var steered = inboxAfterChange.Count == 1 && inboxAfterChange[0].Delivery == SessionInboxDelivery.Steer;
            sb.AppendLine($"[HostInbox] Created={enqueued.Created}, Listed={inboxAfterEnqueue.Count}, DeliveryChanged={deliveryChanged}, Steer={steered}, Removed={removed}, Remaining={inboxAfterRemove.Count}");
            if (!inboxOk)
            {
                sb.AppendLine("  - Expected session_inbox to persist, update delivery and remove pending prompts");
                exitCode = 1;
            }

            var automation = backend.Runtime.EnsureAutomationRuntime();
            automation.AttachBackend(backend);
            var sameAutomation = ReferenceEquals(automation, backend.Runtime.EnsureAutomationRuntime());

            var configVerifyDir = Path.Combine(tempRoot, "automation-config-verify");
            Directory.CreateDirectory(configVerifyDir);
            await File.WriteAllTextAsync(
                ForgeSettingsStore.AutomationConfigPath(configVerifyDir),
                "{\"definitions\":[{\"id\":\"user.bad\",\"name\":\"Bad\",\"action\":\"bogus\"}]}",
                Encoding.UTF8).ConfigureAwait(false);
            var badLoad = ForgeSettingsStore.LoadAutomationConfig(configVerifyDir);
            var keyedError = badLoad.Errors.Count == 1 && badLoad.Errors[0].MessageKey is { Length: > 0 };
            var duplicateSave = ForgeSettingsStore.SaveAutomationConfig(
                configVerifyDir,
                new AutomationConfig
                {
                    Definitions =
                    [
                        new AutomationDefinition("user.dup", "A"),
                        new AutomationDefinition("user.dup", "B"),
                    ],
                });
            var validSave = ForgeSettingsStore.SaveAutomationConfig(
                configVerifyDir,
                new AutomationConfig
                {
                    Definitions =
                    [
                        new AutomationDefinition("user.one", "One")
                        {
                            Prompt = "prompt",
                            Triggers =
                            [
                                new AutomationTrigger(AutomationTriggerKind.Daily)
                                {
                                    Times = [new AutomationTime(9, 0)],
                                },
                            ],
                        },
                    ],
                });
            var roundtrip = ForgeSettingsStore.LoadAutomationConfig(configVerifyDir);
            var configOk = keyedError &&
                           !duplicateSave.Ok &&
                           validSave.Ok &&
                           roundtrip.Errors.Count == 0 &&
                           roundtrip.Config.Definitions.Count == 1 &&
                           roundtrip.Config.Definitions[0].Id == "user.one" &&
                           roundtrip.Config.Definitions[0].Triggers.Count == 1 &&
                           roundtrip.Config.Definitions[0].Triggers[0].Times[0] == new AutomationTime(9, 0);
            sb.AppendLine($"[HostAutomationConfig] KeyedError={keyedError}, DuplicateRefused={!duplicateSave.Ok}, Roundtrip={validSave.Ok && roundtrip.Errors.Count == 0}");
            if (!configOk)
            {
                sb.AppendLine("  - Expected strict per-entry keyed parse errors, duplicate id refusal and a validated atomic save round trip");
                exitCode = 1;
            }

            // Automation end to end: CI failure watcher -> CiChain runner (Scout + fix turn without a commit), quota
            // exhausted -> QuotaResume runner -> delivered continue turn, and a waiting quota run cancelled by a user turn.
            await File.WriteAllTextAsync(
                ForgeSettingsStore.AutomationConfigPath(dataDir),
                "{\"disabledBuiltIns\":[\"builtin.model-catalog-refresh\"]}",
                Encoding.UTF8).ConfigureAwait(false);
            var fakeBinDir = PrepareFakeCliBin(tempRoot);
            var fakeCiLog = Path.Combine(tempRoot, "fake-ci-cli.log");
            var savedPath = Environment.GetEnvironmentVariable("PATH");
            var savedCiLog = Environment.GetEnvironmentVariable("FORGE_FAKE_CLI_LOG");
            var savedPrView = Environment.GetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON");
            var savedChecks = Environment.GetEnvironmentVariable("FORGE_FAKE_CHECKS_JSON");
            var savedCheckLog = Environment.GetEnvironmentVariable("FORGE_FAKE_CHECK_LOG");
            Environment.SetEnvironmentVariable("PATH", fakeBinDir + Path.PathSeparator + savedPath);
            Environment.SetEnvironmentVariable("FORGE_FAKE_CLI_LOG", fakeCiLog);
            Environment.SetEnvironmentVariable(
                "FORGE_FAKE_PR_VIEW_JSON",
                "{\"number\":42,\"url\":\"https://github.com/verify/repo/pull/42\",\"state\":\"OPEN\","
                + "\"title\":\"CI verify PR\",\"body\":\"Body\",\"headRefName\":\"verify-ci\",\"baseRefName\":\"main\","
                + "\"headRefOid\":\"abc123\",\"isDraft\":false,\"isCrossRepository\":false}");
            Environment.SetEnvironmentVariable(
                "FORGE_FAKE_CHECKS_JSON",
                "[{\"name\":\"build\",\"state\":\"FAILURE\",\"bucket\":\"fail\","
                + "\"link\":\"https://github.com/verify/repo/actions/runs/1/job/2\",\"workflow\":\"CI\","
                + "\"description\":\"build failed\"}]");
            Environment.SetEnvironmentVariable("FORGE_FAKE_CHECK_LOG", "compile started\nsrc/main.cs(1): error CS0001\n");

            using var ciRunStore = new SqliteAutomationRunStore(dataDir);
            async Task<AutomationRun?> WaitForRunAsync(string automationId, string targetSessionId, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow < deadline)
                {
                    var list = await ciRunStore.QueryAsync(
                        new AutomationRunQuery { AutomationId = automationId, Limit = 50 },
                        CancellationToken.None).ConfigureAwait(false);
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (string.Equals(list[i].TargetSessionId, targetSessionId, StringComparison.Ordinal)
                            && !AutomationRunStatuses.IsActive(list[i].Status))
                        {
                            return list[i];
                        }
                    }

                    await Task.Delay(100).ConfigureAwait(false);
                }

                return null;
            }

            await automation.StartSchedulerAsync(CancellationToken.None).ConfigureAwait(false);
            var ciHeadBefore = await git.RevParseAsync(repoDir, "HEAD").ConfigureAwait(false);
            var ciRun = await WaitForRunAsync(BuiltInAutomations.CiChain, session.Id, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            var ciHeadAfter = await git.RevParseAsync(repoDir, "HEAD").ConfigureAwait(false);
            var ciMessages = await backend.LoadSessionMessagesAsync(session.Id).ConfigureAwait(false);
            var ciFixDelivered = ciMessages.Any(static stored => stored.Message.Content.Any(
                static block => block is TextBlock text && text.Text.Contains("Fix the root cause", StringComparison.Ordinal)));
            var ciReplyDelivered = ciMessages.Any(static stored => stored.Message.Content.Any(
                static block => block is TextBlock text && text.Text.Contains("fake assistant reply marker", StringComparison.Ordinal)));
            var ciCalls = ReadFakeCliLog(fakeCiLog);
            var ciChecksCalled = ciCalls.Any(static call =>
                call.Args.Length >= 2 && call.Args[0] == "pr" && call.Args[1] == "checks");
            var ciLogCalled = ciCalls.Any(static call =>
                call.Args.Length >= 2 && call.Args[0] == "run" && call.Args[1] == "view");
            var ciOk = ciRun is { Status: AutomationRunStatus.Completed }
                && string.Equals(ciHeadBefore, ciHeadAfter, StringComparison.Ordinal)
                && ciFixDelivered
                && ciReplyDelivered
                && ciChecksCalled
                && ciLogCalled;

            var quotaSession = await backend.CreateGeneralSessionAsync("Quota Verify").ConfigureAwait(false);
            automation.OnQuotaExhausted(
                quotaSession.Id,
                quotaSession.Title,
                new ProviderQuotaExhausted("p-fake", "fake-model", DateTimeOffset.UtcNow.AddSeconds(-61), "quota exhausted"));
            var quotaRun = await WaitForRunAsync(BuiltInAutomations.QuotaResume, quotaSession.Id, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            var quotaMessages = await backend.LoadSessionMessagesAsync(quotaSession.Id).ConfigureAwait(false);
            var quotaPromptDelivered = quotaMessages.Any(static stored => stored.Message.Content.Any(
                static block => block is TextBlock text && text.Text.Contains("Model quota is restored", StringComparison.Ordinal)));
            var quotaReplyDelivered = quotaMessages.Any(static stored => stored.Message.Content.Any(
                static block => block is TextBlock text && text.Text.Contains("fake assistant reply marker", StringComparison.Ordinal)));
            var quotaOk = quotaRun is { Status: AutomationRunStatus.Completed } && quotaPromptDelivered && quotaReplyDelivered;

            var cancelSession = await backend.CreateGeneralSessionAsync("Quota Cancel Verify").ConfigureAwait(false);
            automation.OnQuotaExhausted(
                cancelSession.Id,
                cancelSession.Title,
                new ProviderQuotaExhausted("p-fake", "fake-model", DateTimeOffset.UtcNow.AddMinutes(10), "quota exhausted"));
            var cancelDeadline = DateTime.UtcNow.AddSeconds(10);
            var waitingSeen = false;
            while (DateTime.UtcNow < cancelDeadline)
            {
                var list = await ciRunStore.QueryAsync(
                    new AutomationRunQuery { AutomationId = BuiltInAutomations.QuotaResume, Limit = 50 },
                    CancellationToken.None).ConfigureAwait(false);
                if (list.Any(run => string.Equals(run.TargetSessionId, cancelSession.Id, StringComparison.Ordinal)
                        && run.Status == AutomationRunStatus.WaitingQuota))
                {
                    waitingSeen = true;
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            var activeWaitingRun = automation.ActiveRunFor(cancelSession.Id);
            var activeWaitingSeen = activeWaitingRun is { Status: AutomationRunStatus.WaitingQuota } && automation.ActiveCount > 0;
            automation.OnUserTurnStarted(cancelSession.Id);
            var cancelRun = await WaitForRunAsync(BuiltInAutomations.QuotaResume, cancelSession.Id, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var cancelOk = waitingSeen && activeWaitingSeen && cancelRun is { Status: AutomationRunStatus.Cancelled };

            var missingModelConfig = new AutomationConfig
            {
                DisabledBuiltIns = [BuiltInAutomations.ModelCatalogRefresh],
                Definitions =
                [
                    new AutomationDefinition("user.missing-model", "Missing model")
                    {
                        Action = AutomationAction.Prompt,
                        Placement = AutomationPlacement.Scratch,
                        Prompt = "check",
                        Triggers = [new AutomationTrigger(AutomationTriggerKind.Daily) { Times = [new AutomationTime(9, 0)] }],
                        Model = new ModelSettings("missing-model", ThinkingEffort.Off, null, "missing-provider"),
                    },
                ],
            };
            await automation.UpdateConfigAsync(missingModelConfig, CancellationToken.None).ConfigureAwait(false);
            var missingStart = await automation.RunNowAsync("user.missing-model", missingModelConfig, CancellationToken.None).ConfigureAwait(false);
            AutomationRun? missingRun = null;
            var missingDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < missingDeadline)
            {
                var runs = await ciRunStore.QueryAsync(
                    new AutomationRunQuery { AutomationId = "user.missing-model", Limit = 10 },
                    CancellationToken.None).ConfigureAwait(false);
                var finished = runs.FirstOrDefault(static run => !AutomationRunStatuses.IsActive(run.Status));
                if (finished is not null)
                {
                    missingRun = finished;
                    break;
                }

                await Task.Delay(50).ConfigureAwait(false);
            }

            var missingModelOk = missingStart.Status == AutomationStartStatus.Started
                && missingRun is { Status: AutomationRunStatus.Failed };

            var watchFindings = await automation.CheckSessionWatchAsync(CancellationToken.None).ConfigureAwait(false);
            Environment.SetEnvironmentVariable("PATH", savedPath);
            Environment.SetEnvironmentVariable("FORGE_FAKE_CLI_LOG", savedCiLog);
            Environment.SetEnvironmentVariable("FORGE_FAKE_PR_VIEW_JSON", savedPrView);
            Environment.SetEnvironmentVariable("FORGE_FAKE_CHECKS_JSON", savedChecks);
            Environment.SetEnvironmentVariable("FORGE_FAKE_CHECK_LOG", savedCheckLog);

            sb.AppendLine($"[HostAutomation] SharedInstance={sameAutomation}, WatchIdleFindings={watchFindings.Count}");
            sb.AppendLine($"[HostAutomationE2E] Ci={ciRun?.Status}/{ciFixDelivered}/{ciReplyDelivered}/{ciChecksCalled}/{ciLogCalled}, Quota={quotaRun?.Status}/{quotaPromptDelivered}/{quotaReplyDelivered}, Cancel={waitingSeen}/{activeWaitingSeen}/{cancelRun?.Status}");
            sb.AppendLine($"[HostAutomationStrictModel] Start={missingStart.Status}, Run={missingRun?.Status}");
            if (!sameAutomation || watchFindings.Count != 0 || !ciOk || !quotaOk || !cancelOk || !missingModelOk)
            {
                sb.AppendLine("  - Expected CI watcher/runner, quota resume runner, user-turn cancellation and strict missing-model failure to behave end to end");
                exitCode = 1;
            }

            sb.AppendLine($"[Result] ExitCode={exitCode}");
        }
        catch (Exception ex)
        {
            exitCode = 2;
            sb.AppendLine($"[Exception] {ex}");
        }

        return await FinishHostVerifyAsync(sb, reportPath, exitCode, tempRoot).ConfigureAwait(false);
    }

    private static string FirstRequestBody(FakeOpenAiServer server, string marker)
    {
        for (var i = 0; i < server.RequestBodies.Count; i++)
        {
            var body = server.RequestBodies[i];
            if (body.Contains(marker, StringComparison.Ordinal))
            {
                return body;
            }
        }

        return string.Empty;
    }

    private static async Task<int> FinishHostVerifyAsync(StringBuilder sb, string? reportPath, int exitCode, string tempRoot)
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                DeleteDirectoryRobust(tempRoot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sb.AppendLine("[Cleanup] " + ex.Message);
        }

        var output = sb.ToString();
        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            await File.WriteAllTextAsync(reportPath, output, Encoding.UTF8).ConfigureAwait(false);
        }
        else
        {
            Console.WriteLine(output);
        }

        return exitCode;
    }

    private static void DeleteDirectoryRobust(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        Directory.Delete(path, recursive: true);
    }

    private static HashSet<string> ReadToolNames(string requestBody)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(requestBody))
        {
            return names;
        }

        using var document = JsonDocument.Parse(requestBody);
        if (!document.RootElement.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
        {
            return names;
        }

        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.TryGetProperty("function", out var function)
                && function.TryGetProperty("name", out var name)
                && name.GetString() is { Length: > 0 } value)
            {
                names.Add(value);
            }
        }

        return names;
    }

    private static string ChatTextPayload(string content, FakeUsage usage)
    {
        var escaped = JsonEncodedText.Encode(content).ToString();
        return "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
            + "\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"" + escaped + "\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
            + "\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
            + usage.ChunkJson()
            + "data: [DONE]\n\n";
    }

    /// <summary>An answer cut off at its output cap while still reasoning: reasoning content, no text, finish reason length.</summary>
    private static string ChatReasoningOnlyPayload(string reasoning, FakeUsage usage)
    {
        var escaped = JsonEncodedText.Encode(reasoning).ToString();
        return "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
            + "\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"" + escaped + "\"},\"finish_reason\":null}]}\n\n"
            + "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
            + "\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"length\"}]}\n\n"
            + usage.ChunkJson()
            + "data: [DONE]\n\n";
    }

    private static string ToolCallPayload(string callId, string toolName, string argumentsJson, FakeUsage usage)
    {
        var escapedArguments = JsonEncodedText.Encode(argumentsJson).ToString();
        var escapedName = JsonEncodedText.Encode(toolName).ToString();
        var escapedId = JsonEncodedText.Encode(callId).ToString();
        return "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
            + "\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"" + escapedId
            + "\",\"type\":\"function\",\"function\":{\"name\":\"" + escapedName + "\",\"arguments\":\"" + escapedArguments
            + "\"}}]},\"finish_reason\":null}]}\n\n"
            + "data: {\"id\":\"fake\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"fake-model\","
            + "\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
            + usage.ChunkJson()
            + "data: [DONE]\n\n";
    }
}
