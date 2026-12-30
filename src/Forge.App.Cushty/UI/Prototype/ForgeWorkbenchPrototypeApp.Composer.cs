using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using CushtyUI.Text;
using Forge.Abstractions;
using Forge.App.Cushty.Backend;
using Forge.App.Cushty.Models;
using Forge.App.Localization;
using Forge.Core.Providers;
using Forge.Logging;
using Forge.UI.Cushty;

namespace Forge.App.Cushty.UI.Prototype;

public sealed partial class ForgeWorkbenchPrototypeApp
{
    private static string DefaultComposerPlaceholder => SessionStrings.SessionMessagePlaceholder;

    // Composer enhanced state
    private readonly TextEditor _historySearchEditor = new() { Multiline = false };
    private readonly HashSet<string> _pinnedModels = new(StringComparer.Ordinal);
    private readonly List<ForgeComposerHistoryEntry> _sessionHistoryEntries = [];

    // Dynamic per-model reasoning effort levels
    private ThinkingEffort[] _activeThinkingEfforts = [ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High];
    private ForgeComposerOption[] _activeEffortOptions =
    [
        new("effort_low", "低"),
        new("effort_medium", "中"),
        new("effort_high", "高"),
    ];
    private ThinkingEffort _selectedThinkingEffort = ThinkingEffort.Medium;

    // Orchestration options (Auto + Direct + discovered workflow skills)
    private IReadOnlyList<ForgeDiscoveredSkill> _discoveredSkills = [];
    private ForgeComposerOption[] _orchestrationOptions =
    [
        new("orch_auto", Loc.Instance["session.composer.orchestrationAuto"], Loc.Instance["session.composer.orchestrationAutoDescription"]),
        new("orch_direct", Loc.Instance["session.composer.orchestrationDirect"], Loc.Instance["session.composer.orchestrationDirectDescription"]),
    ];
    private ForgeOrchestrationChoice[] _orchestrationChoices =
    [
        ForgeOrchestrationChoice.Auto,
        ForgeOrchestrationChoice.Direct,
    ];

    // Full session usage metrics (matching SessionInstrumentsViewModel 13 rows)
    private int? _sessionSpillCount;
    private long? _sessionSpillBytes;
    private int _sessionTurnCount;
    private long _sessionTotalDurationMs;
    private bool _usageSeedLoadInProgress;
    private long _loadedMaxMetricLastSeq;
    private readonly List<(long LastSeq, long DurationMs)> _liveTurnsDuringSeedLoad = [];
    private readonly Dictionary<string, int> _sessionToolCallsByName = new(StringComparer.Ordinal);

    // Resource inspector modal state (matching ResourceInspectorView.axaml)
    private bool _isResourceInspectorOpen;
    private ForgeResourceInspectorSnapshot? _resourceSnapshot;
    private readonly HashSet<string> _expandedToolCategories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedPromptLayers = new(StringComparer.Ordinal);

    private void InitializeComposerEnhancements()
    {
        if (_backend is not null)
        {
            foreach (var key in ForgeComposerPreferences.LoadPinnedModels(_backend.Paths.UserDataDirectory))
            {
                _pinnedModels.Add(key);
            }
        }
        InitializeComposerParity();
        RefreshComposerCompactionBuffer();
        RefreshComposerModelGroupsAndPins();
        RefreshEffortOptionsForSelectedModel();
        RefreshOrchestrationAndResources(GetComposerWorkingDirectory());
        RefreshComposerInstrumentReadout();
    }

    private void ReloadComposerPinnedModelsFromSettings()
    {
        if (_backend is null)
        {
            return;
        }

        var next = ForgeComposerPreferences.LoadPinnedModels(_backend.Paths.UserDataDirectory);
        var same = next.Count == _pinnedModels.Count;
        if (same)
        {
            foreach (var key in next)
            {
                if (!_pinnedModels.Contains(key))
                {
                    same = false;
                    break;
                }
            }
        }

        if (same)
        {
            return;
        }

        _pinnedModels.Clear();
        foreach (var key in next)
        {
            _pinnedModels.Add(key);
        }

        RefreshComposerModelGroupsAndPins();
    }

    private string? GetActiveWorkspaceDirectory() =>
        _activeLiveSession?.WorkspacePath
        ?? (_liveProjects.Count > 0 ? _liveProjects[0].RootPath : _backend?.Paths.WorkspaceDirectory);

    private string GetSelectedModelId() => GetSelectedModelIdCore();

    private void RefreshComposerModelGroupsAndPins()
    {
        RebuildComposerModelInfos(resetGroups: true);
        RebuildComposerModelRows();
        RefreshComposerContextWindow();
        SeedComposerCacheTtl();
        RefreshComposerQuota();
        RefreshComposerAttachmentGate();
        RefreshComposerInstrumentReadout();
    }

    private void RefreshEffortOptionsForSelectedModel()
    {
        var modelId = GetSelectedModelId();
        string? providerId = null;
        string? providerName = null;
        if (_selectedModelIndex >= 0 && _selectedModelIndex < _composerModelInfos.Count)
        {
            var info = _composerModelInfos[_selectedModelIndex];
            providerId = info.ProviderId;
            providerName = info.ProviderName;
        }

        var allowed = _backend?.ResolveThinkingSteps(modelId, providerId, providerName) ?? ThinkingLevels.For(modelId);
        if (allowed.Count == 0)
        {
            _activeThinkingEfforts = [];
            _activeEffortOptions = [];
            _selectedEffortIndex = 0;
            _selectedThinkingEffort = ThinkingEffort.Off;
            return;
        }

        var efforts = new ThinkingEffort[allowed.Count];
        var options = new ForgeComposerOption[allowed.Count];
        for (var i = 0; i < allowed.Count; i++)
        {
            efforts[i] = allowed[i];
            options[i] = new ForgeComposerOption(
                "effort_" + allowed[i].ToString().ToLowerInvariant(),
                ForgeUsageFormatter.FormatThinkingLabel(allowed[i]));
        }

        _activeThinkingEfforts = efforts;
        _activeEffortOptions = options;

        var clamped = ForgeUsageFormatter.ClampThinkingEffort(_selectedThinkingEffort, allowed);
        _selectedThinkingEffort = clamped;
        _selectedEffortIndex = 0;
        for (var i = 0; i < efforts.Length; i++)
        {
            if (efforts[i] == clamped)
            {
                _selectedEffortIndex = i;
                break;
            }
        }
    }

    private void RefreshOrchestrationAndResources(string? workspaceDir)
    {
        workspaceDir ??= GetComposerWorkingDirectory();
        IReadOnlyList<string>? imports = null;
        IReadOnlySet<string>? disabled = null;
        if (_backend is not null)
        {
            try
            {
                var prefs = ForgeSettingsStore.LoadPreferencesSnapshot(_backend.Paths.SettingsPath);
                imports = prefs.SkillImports;
                if (prefs.SkillsDisabled is { Length: > 0 } off)
                {
                    var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < off.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(off[i]))
                        {
                            set.Add(off[i].Trim());
                        }
                    }

                    disabled = set;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ForgeLog.Warn("composer", "preferences for skills could not be read: " + ex.Message, ex);
            }
        }

        _discoveredSkills = _backend is not null
            ? _backend.DiscoverComposerSkills(workspaceDir, imports, disabled)
            : ForgeSkillDiscovery.Discover(ForgeSettingsStore.UserForgeDirectory, workspaceDir, imports, disabled);
        _composerTemplates = null;
        _composerTemplatesWorkspace = null;
        _composerFilesWorkspace = null;
        _composerWorkspaceFiles = [];
        _composerWorkspaceDirectories = [];
        _composerFilesLoading = false;
        _composerFilesLoaded = false;
        _composerFilesGeneration++;
        _composerCompactionBuffer = null;
        RefreshComposerCompactionBuffer();
        _composerPromptsStale = false;

        RefreshOrchestrationOptions();
        RefreshResourceSnapshot(workspaceDir);
    }

    private void RefreshOrchestrationOptions()
    {
        var opts = new List<ForgeComposerOption>(2 + _discoveredSkills.Count)
        {
            new("orch_auto", Loc.Instance["session.composer.orchestrationAuto"], Loc.Instance["session.composer.orchestrationAutoDescription"]),
            new("orch_direct", Loc.Instance["session.composer.orchestrationDirect"], Loc.Instance["session.composer.orchestrationDirectDescription"]),
        };
        var choices = new List<ForgeOrchestrationChoice>(2 + _discoveredSkills.Count)
        {
            ForgeOrchestrationChoice.Auto,
            ForgeOrchestrationChoice.Direct,
        };

        for (var i = 0; i < _discoveredSkills.Count; i++)
        {
            var skill = _discoveredSkills[i];
            if (!skill.IsWorkflow || string.Equals(skill.Id, ForgeOrchestrationDirective.RouterSkillName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            opts.Add(new ForgeComposerOption(
                "orch_skill_" + skill.Id,
                skill.Name,
                skill.Description));
            choices.Add(ForgeOrchestrationChoice.ForWorkflow(skill.Name));
        }

        _orchestrationOptions = opts.ToArray();
        _orchestrationChoices = choices.ToArray();
        if (_selectedModeIndex >= _orchestrationOptions.Length)
        {
            _selectedModeIndex = 0;
        }
    }

    private void RefreshResourceSnapshot(string? workspaceDir)
    {
        if (_backend is not null)
        {
            _resourceSnapshot = _backend.BuildResourceSnapshot(
                _activeLiveSession?.Id,
                workspaceDir,
                _sessionToolCallsByName,
                _discoveredSkills);
        }
        else
        {
            _resourceSnapshot = ForgeResourceSnapshotBuilder.Build(
                userDataDir: ForgeSettingsStore.UserForgeDirectory,
                workspaceDir: workspaceDir,
                toolCallCounts: _sessionToolCallsByName,
                skills: _discoveredSkills,
                registeredTools: [],
                promptsStale: _composerPromptsStale,
                hasHost: false,
                layerFiles: null,
                systemFilePath: null,
                mcpServers: [],
                hasMcpFailure: false,
                roleText: null,
                roleLabel: null,
                chatRenderingText: null,
                profile: PromptProfile.Coding);
        }
    }

    private ForgeOrchestrationChoice ConsumeSelectedOrchestrationChoice()
    {
        var choice = _selectedModeIndex >= 0 && _selectedModeIndex < _orchestrationChoices.Length
            ? _orchestrationChoices[_selectedModeIndex]
            : ForgeOrchestrationChoice.Auto;

        // Per Forge.App: orchestration choice applies only to the next message and resets back to Auto after send
        _selectedModeIndex = 0;
        return choice;
    }

    // ─── Usage 13-Row Builder (strictly matching SessionInstrumentsViewModel) ─

    private bool HasAnySessionUsage => ComposerHasUsageSummary;

    private void ApplySessionUsageSeed(ForgeSessionUsageSeed seed)
    {
        var liveInput = _sessionInputTokens;
        var liveOutput = _sessionOutputTokens;
        var liveCacheRead = _sessionCacheReadTokens;
        var liveCacheWrite = _sessionCacheWriteTokens;
        var liveCacheWrite1h = _sessionCacheWrite1hTokens;
        var liveSpillCount = _sessionSpillCount;
        var liveSpillBytes = _sessionSpillBytes;
        var liveHasContextMeasure = _composerHasContextMeasure;
        Dictionary<string, int>? liveToolCallsByName = null;
        if (_sessionToolCallsByName.Count > 0)
        {
            liveToolCallsByName = new Dictionary<string, int>(_sessionToolCallsByName, StringComparer.Ordinal);
        }

        var liveTurns = 0;
        long liveDurationMs = 0;
        for (var i = 0; i < _liveTurnsDuringSeedLoad.Count; i++)
        {
            var (lastSeq, durationMs) = _liveTurnsDuringSeedLoad[i];
            if (lastSeq <= 0 || lastSeq > seed.MaxMetricLastSeq)
            {
                liveTurns++;
                liveDurationMs += durationMs;
            }
        }

        _sessionInputTokens = seed.Cumulative.InputTokens + liveInput;
        _sessionOutputTokens = seed.Cumulative.OutputTokens + liveOutput;
        _sessionCacheReadTokens = seed.Cumulative.CacheReadTokens + liveCacheRead;
        _sessionCacheWriteTokens = seed.Cumulative.CacheWriteTokens + liveCacheWrite;
        _sessionCacheWrite1hTokens = seed.Cumulative.CacheWrite1hTokens + liveCacheWrite1h;
        _sessionSpillCount = AddOptional(seed.SpillCount, liveSpillCount);
        _sessionSpillBytes = AddOptional(seed.SpillBytes, liveSpillBytes);
        _composerHistoryTurnCount = seed.TurnCount;
        _sessionTurnCount = seed.TurnCount + liveTurns;
        _sessionTotalDurationMs = seed.TotalDurationMs + liveDurationMs;

        _sessionToolCallsByName.Clear();
        foreach (var kv in seed.ToolCallsByName)
        {
            _sessionToolCallsByName[kv.Key] = kv.Value;
        }

        if (liveToolCallsByName is not null)
        {
            foreach (var kv in liveToolCallsByName)
            {
                _sessionToolCallsByName[kv.Key] = _sessionToolCallsByName.TryGetValue(kv.Key, out var prev)
                    ? prev + kv.Value
                    : kv.Value;
            }
        }

        if (!liveHasContextMeasure)
        {
            if (seed.LastContextTokens > 0)
            {
                _composerHasContextMeasure = true;
                _composerContextTokens = seed.LastContextTokens;
            }
            else
            {
                _composerHasContextMeasure = false;
                _composerContextTokens = 0;
            }
        }

        _usageSeedLoadInProgress = false;
        _loadedMaxMetricLastSeq = seed.MaxMetricLastSeq;
        _liveTurnsDuringSeedLoad.Clear();
        RefreshComposerInstrumentReadout();
    }

    private static int? AddOptional(int? left, int? right) =>
        left is { } a && right is { } b ? a + b : null;

    private static long? AddOptional(long? left, long? right) =>
        left is { } a && right is { } b ? a + b : null;

    private static int TotalTokens(TokenUsage usage) =>
        usage.InputTokens + usage.OutputTokens + usage.CacheReadTokens + usage.CacheWriteTokens + usage.CacheWrite1hTokens;

    private void RebuildDetailedUsageRows() => RebuildComposerUsageRows();

    // ─── Session Message History Builder (1:1 ComposerHistory.cs) ────────────

    private void RebuildSessionHistoryEntries() => ComposerRebuildHistory();

    // ─── Enhanced Composer Commands ──────────────────────────────────────────

    [Command]
    private void ComposerQueueSend()
    {
        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = "历史会话为只读视图，不能发送消息";
            return;
        }

        ComposerQueueSendCore();
    }

    [Command]
    private void ComposerSteerSend()
    {
        if (_activeLiveSessionReadOnly)
        {
            _statusMessage = "历史会话为只读视图，不能发送消息";
            return;
        }

        ComposerSteerSendCore();
    }

    private void TryDispatchNextQueuedPrompt() => TryDispatchNextQueuedPromptCore();

    [Command]
    private void ComposerTogglePinModel(int index) => ComposerTogglePinModelCore(index);

    [Command]
    private void ComposerToggleProviderGroup(string groupKey) => ComposerToggleProviderGroupCore(groupKey);

    [Command]
    private void ComposerSaveHistoryAsInstruction(int index) => ComposerSaveHistoryAsInstructionCore(index);

    [Command]
    private void ComposerLocateHistoryMessage(int index) => ComposerLocateHistoryMessageCore(index);

    // ─── Resource Inspector Modal Commands & Renderer (1:1 ResourceInspectorView.axaml) ─

    [Command]
    private void CloseResourceInspector() => _isResourceInspectorOpen = false;

    [Command]
    private void OpenResourceAgent(string agentId)
    {
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (string.Equals(sub.AgentId, agentId, StringComparison.Ordinal))
            {
                OpenSubAgentTab(sub, reveal: true);
                _isResourceInspectorOpen = false;
                return;
            }
        }
    }

    [Command]
    private void StopResourceAgent(string agentId)
    {
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (string.Equals(sub.AgentId, agentId, StringComparison.Ordinal))
            {
                if (sub.CanStop)
                {
                    StopSubAgent(sub);
                }

                return;
            }
        }
    }

    [Command]
    private void ToggleResourceMcpServer(string name) =>
        RunResourceMcpAction(name, static (backend, server) => backend.ToggleMcpServerAsync(server));

    [Command]
    private void SignInResourceMcpServer(string name) =>
        RunResourceMcpAction(name, static (backend, server) => backend.SignInMcpServerAsync(server));

    private void RunResourceMcpAction(string name, Func<ForgeBackendService, string, Task> action)
    {
        if (_backend is null || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var backend = _backend;
        _ = Task.Run(async () =>
        {
            try
            {
                await action(backend, name).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("mcp", $"resource window: MCP server '{name}' action failed: {ex.Message}", ex);
            }
        });
    }

    private List<ForgeLiveSubAgent> LiveAutomationAgents()
    {
        var result = new List<ForgeLiveSubAgent>();
        var activeId = _activeLiveSession?.Id ?? string.Empty;
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (sub.IsAutomation
                && sub.IsRunning
                && (activeId.Length == 0 || string.Equals(sub.ParentSessionId, activeId, StringComparison.Ordinal)))
            {
                result.Add(sub);
            }
        }

        return result;
    }

    private int LiveAutomationAgentCount()
    {
        var activeId = _activeLiveSession?.Id ?? string.Empty;
        var count = 0;
        for (var i = 0; i < _liveSubAgentList.Count; i++)
        {
            var sub = _liveSubAgentList[i];
            if (sub.IsAutomation
                && sub.IsRunning
                && (activeId.Length == 0 || string.Equals(sub.ParentSessionId, activeId, StringComparison.Ordinal)))
            {
                count++;
            }
        }

        return count;
    }

    private static string ResourceAgentElapsedText(ForgeLiveSubAgent sub)
    {
        var elapsed = sub.IsRunning ? DateTimeOffset.UtcNow - sub.StartedAt : sub.Elapsed;
        return elapsed > TimeSpan.Zero ? ForgeUsageFormatter.FormatElapsed(elapsed) : ForgeTranscriptLocalization.None;
    }

    private string? ResourceReloadBlockedReason(ForgeResourceInspectorSnapshot? snap)
    {
        if (snap is not { HasHost: true })
        {
            return null;
        }

        var sessionId = _activeLiveSession?.Id ?? string.Empty;
        if (_activeLiveSession is null || _activeLiveSessionReadOnly || sessionId.Length == 0)
        {
            return null;
        }

        var turnRunning = _isRunning
            || string.Equals(_runningLiveSessionId, sessionId, StringComparison.Ordinal)
            || _composerCompacting
            || _composerLocalCommandRunning
            || _pendingRevert is not null;
        if (turnRunning)
        {
            return Loc.Instance["resources.prompts.turnRunning"];
        }

        if ((_backend is not null && !_backend.CanReloadSessionPrompts(sessionId))
            || HasRunningSubAgents(_liveSubAgentList, sessionId))
        {
            return Loc.Instance["resources.prompts.agentRunning"];
        }

        return null;
    }

    [Command]
    private void ToggleToolCategoryExpanded(string key)
    {
        if (!_expandedToolCategories.Add(key))
        {
            _expandedToolCategories.Remove(key);
        }
    }

    [Command]
    private void ToggleAllToolCategories()
    {
        if (_resourceSnapshot is null)
        {
            return;
        }

        var anyExpanded = false;
        for (var i = 0; i < _resourceSnapshot.ToolCategories.Count; i++)
        {
            if (_expandedToolCategories.Contains(_resourceSnapshot.ToolCategories[i].Key))
            {
                anyExpanded = true;
                break;
            }
        }

        if (anyExpanded)
        {
            _expandedToolCategories.Clear();
        }
        else
        {
            for (var i = 0; i < _resourceSnapshot.ToolCategories.Count; i++)
            {
                _expandedToolCategories.Add(_resourceSnapshot.ToolCategories[i].Key);
            }
        }
    }

    [Command]
    private void TogglePromptLayerExpanded(string key)
    {
        if (!_expandedPromptLayers.Add(key))
        {
            _expandedPromptLayers.Remove(key);
        }
    }

    [Command]
    private void ReloadResourcesSnapshot()
    {
        if (_backend is null || _activeLiveSession is not { } session || _activeLiveSessionReadOnly)
        {
            return;
        }

        if (!_backend.ReloadSessionPrompts(session.Id))
        {
            ForgeNotificationCenter.Current.Notify(
                ForgeNotificationLevel.Info,
                new LocText("session.prompts.reloadSkippedTitle"),
                new LocText("session.prompts.reloadSkipped"),
                "prompts-reload-skipped:" + session.Id);
            return;
        }

        _composerPromptsStale = false;
        RefreshOrchestrationAndResources(GetComposerWorkingDirectory());
        _statusMessage = "已重新加载提示词与技能资源";
        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Success,
            new LocText("session.prompts.reloadedTitle"),
            new LocText("session.prompts.reloaded"),
            "prompts-reloaded:" + session.Id);
    }

    private void RenderResourceInspectorModal(Ui<Command> ui, ForgePalette p)
    {
        if (!_isResourceInspectorOpen)
        {
            return;
        }

        var snap = _resourceSnapshot;

        using (ui.BeginForgeDialog(
            Loc.Instance["session.strip.resources"],
            CloseResourceInspectorCommand,
            ForgeIcons.Close,
            width: 760f,
            id: "resource_inspector_modal"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 620f))
            {
                using (ui.Column().FillWidth().Gap(14f))
                {
                    // 1. 自动化 Agent (matches old: lists automation children only, never ordinary turn sub-agents)
                    var automationAgents = LiveAutomationAgents();
                    ui.Text(Loc.Instance["resources.agents.title"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                    if (automationAgents.Count == 0)
                    {
                        ui.Text(Loc.Instance["resources.agents.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    }
                    else
                    {
                        using (ui.Column().FillWidth().Radius(ForgeMetrics.RadiusSm).Border(1f, p.Border).Clip().Gap(0f))
                        {
                            for (var i = 0; i < automationAgents.Count; i++)
                            {
                                var sub = automationAgents[i];
                                using (ui.Row(id: sub.ResourceRowId).FillWidth().Pad(new Edges(10f, 5f, 10f, 5f)).Gap(8f).ItemsCenter())
                                {
                                    ui.Text("●").FontSize(9f).TextColor(p.StatusSuccess).Decorative();
                                    ui.ForgeLinkButton(
                                        sub.DisplayName,
                                        OpenResourceAgentCommand(sub.AgentId),
                                        tooltip: Loc.Instance["resources.agents.openTooltip"],
                                        id: "resource_agent_" + sub.AgentId);
                                    ui.Text(sub.StatusText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Grow();
                                    ui.Text(ResourceAgentElapsedText(sub))
                                        .Font(ForgeFonts.Code)
                                        .FontSize(ForgeMetrics.FontSizeXs)
                                        .TextColor(p.TextMuted);
                                    if (sub.CanStop)
                                    {
                                        ui.ForgeButton(
                                            Loc.Instance["subagent.stop"],
                                            StopResourceAgentCommand(sub.AgentId),
                                            ForgeButtonTier.Flat,
                                            ForgeButtonSize.Compact,
                                            tooltip: Loc.Instance["subagent.stopTooltip"]);
                                    }
                                }
                            }
                        }
                    }

                    // 2. MCP 服务器
                    using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["resources.mcp.title"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                        ui.Text(Loc.Instance["resources.mcp.note"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    }

                    if (snap is { McpServers.Count: > 0 })
                    {
                        using (ui.Column().FillWidth().Radius(ForgeMetrics.RadiusSm).Border(1f, p.Border).Clip().Gap(0f))
                        {
                            using (ui.Row().FillWidth().Pad(new Edges(10f, 4f, 10f, 4f)).Fill(p.SurfaceSubtle).Gap(0f).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["resources.mcp.server"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Grow();
                                ui.Text(Loc.Instance["resources.mcp.status"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(110f);
                                ui.Text(Loc.Instance["resources.column.tools"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(50f).TextAlign(TextAlign.End);
                                ui.Text(Loc.Instance["resources.column.chars"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(70f).TextAlign(TextAlign.End);
                                ui.Text(Loc.Instance["resources.column.tokens"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(70f).TextAlign(TextAlign.End);
                            }

                            for (var i = 0; i < snap.McpServers.Count; i++)
                            {
                                var srv = snap.McpServers[i];
                                using (ui.Row(id: srv.RowElementId).FillWidth().Pad(new Edges(10f, 5f, 10f, 5f)).Gap(0f).ItemsCenter())
                                {
                                    ui.Text(srv.Name).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextPrimary).Ellipsis().Grow();
                                    using (ui.Row(id: srv.ActionsElementId).Width(110f).Gap(2f).ItemsCenter())
                                    {
                                        ui.Text(srv.StatusText)
                                            .FontSize(ForgeMetrics.FontSize2xs)
                                            .TextColor(srv.IsFailed ? p.StatusError : p.TextMuted)
                                            .Ellipsis()
                                            .Grow()
                                            .MinWidth(0f)
                                            .Tooltip(srv.ToggleTooltip);
                                        ui.ForgeIconButton(
                                            srv.IsRunning ? ForgeIcons.Stop : ForgeIcons.Plug,
                                            srv.ToggleText,
                                            ToggleResourceMcpServerCommand(srv.Name),
                                            size: ForgeIconButtonSize.Small,
                                            disabled: !srv.CanToggle,
                                            tooltip: srv.ToggleTooltip,
                                            id: "resource_mcp_toggle_" + srv.Name);
                                        if (srv.CanSignIn)
                                        {
                                            ui.ForgeLinkButton(
                                                srv.SignInText,
                                                SignInResourceMcpServerCommand(srv.Name),
                                                id: "resource_mcp_signin_" + srv.Name);
                                        }
                                    }

                                    ui.Text(CultureInfo.InvariantCulture, $"{srv.ToolCount}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(50f).TextAlign(TextAlign.End);
                                    ui.Text(CultureInfo.InvariantCulture, $"{srv.Chars:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(70f).TextAlign(TextAlign.End);
                                    ui.Text(CultureInfo.InvariantCulture, $"≈ {srv.Tokens:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(70f).TextAlign(TextAlign.End);
                                }
                            }
                        }
                    }
                    else
                    {
                        ui.Text(Loc.Instance["resources.mcp.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    }

                    // 3. 工具占用
                    using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["resources.tools.title"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                        ui.Text(Loc.Instance["resources.tools.note"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Ellipsis()
                            .Grow();
                        if (snap is { ToolCategories.Count: > 0 })
                        {
                            var anyExpanded = false;
                            for (var i = 0; i < snap.ToolCategories.Count; i++)
                            {
                                if (_expandedToolCategories.Contains(snap.ToolCategories[i].Key))
                                {
                                    anyExpanded = true;
                                    break;
                                }
                            }

                            ui.ForgeButton(
                                anyExpanded ? Loc.Instance["resources.tools.collapseAll"] : Loc.Instance["resources.tools.expandAll"],
                                ToggleAllToolCategoriesCommand,
                                tier: ForgeButtonTier.Flat,
                                size: ForgeButtonSize.Compact);
                        }
                    }

                    if (snap is { ToolCategories.Count: > 0 })
                    {
                        using (ui.Column().FillWidth().Radius(ForgeMetrics.RadiusSm).Border(1f, p.Border).Clip().Gap(0f))
                        {
                            using (ui.Row().FillWidth().Pad(new Edges(10f, 4f, 10f, 4f)).Fill(p.SurfaceSubtle).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["resources.tools.category"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Grow();
                                ui.Text(Loc.Instance["resources.column.tools"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(50f).TextAlign(TextAlign.End);
                                ui.Text(Loc.Instance["resources.column.calls"])
                                    .FontSize(ForgeMetrics.FontSizeXs)
                                    .TextColor(p.TextMuted)
                                    .Width(64f)
                                    .TextAlign(TextAlign.End)
                                    .Tooltip(Loc.Instance["resources.column.callsTooltip"]);
                                ui.Text(Loc.Instance["resources.column.chars"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(80f).TextAlign(TextAlign.End);
                                ui.Text(Loc.Instance["resources.column.tokens"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(80f).TextAlign(TextAlign.End);
                            }

                            for (var i = 0; i < snap.ToolCategories.Count; i++)
                            {
                                var cat = snap.ToolCategories[i];
                                var expanded = _expandedToolCategories.Contains(cat.Key);
                                using (ui.Row(id: cat.RowElementId, role: Role.Button, label: cat.Name)
                                    .FillWidth()
                                    .MinHeight(24f)
                                    .Pad(new Edges(10f, 5f, 10f, 5f))
                                    .HoverFill(p.SurfaceHover)
                                    .Cursor(PointerCursor.Pointer)
                                    .ItemsCenter()
                                    .OnClick(ToggleToolCategoryExpandedCommand(cat.Key))
                                    .Tooltip(Loc.Instance["resources.tools.groupTooltip"]))
                                {
                                    ui.Icon(expanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight).Size(12f).TextColor(p.TextMuted).Decorative();
                                    ui.Text(cat.Name).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextPrimary).Pad(new Edges(6f, 0f, 0f, 0f)).Ellipsis().Grow();
                                    ui.Text(CultureInfo.InvariantCulture, $"{cat.Tools.Count}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(50f).TextAlign(TextAlign.End);
                                    ui.Text(CultureInfo.InvariantCulture, $"{cat.Calls:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(64f).TextAlign(TextAlign.End);
                                    ui.Text(CultureInfo.InvariantCulture, $"{cat.Chars:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(80f).TextAlign(TextAlign.End);
                                    ui.Text(CultureInfo.InvariantCulture, $"≈ {cat.Tokens:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(80f).TextAlign(TextAlign.End);
                                }

                                if (expanded)
                                {
                                    for (var t = 0; t < cat.Tools.Count; t++)
                                    {
                                        var tool = cat.Tools[t];
                                        using (ui.Row(id: tool.RowElementId).FillWidth().Pad(new Edges(44f, 3f, 10f, 3f)).ItemsCenter())
                                        {
                                            ui.Text(tool.Name).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Ellipsis().Grow();
                                            ui.Box().Width(50f);
                                            ui.Text(CultureInfo.InvariantCulture, $"{tool.Calls:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Width(64f).TextAlign(TextAlign.End);
                                            if (tool.InScripts)
                                            {
                                                ui.Text(Loc.Instance["resources.tools.inScripts"])
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Width(80f)
                                                    .TextAlign(TextAlign.End);
                                                ui.Text("—")
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Width(80f)
                                                    .TextAlign(TextAlign.End);
                                            }
                                            else
                                            {
                                                ui.Text(CultureInfo.InvariantCulture, $"{tool.Chars:N0}")
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Width(80f)
                                                    .TextAlign(TextAlign.End);
                                                ui.Text(CultureInfo.InvariantCulture, $"≈ {tool.Tokens:N0}")
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Width(80f)
                                                    .TextAlign(TextAlign.End);
                                            }
                                        }
                                    }
                                }
                            }

                            using (ui.Row().FillWidth().Pad(new Edges(10f, 5f, 10f, 5f)).Fill(p.SurfaceSubtle).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["resources.total"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Grow();
                                ui.Text(CultureInfo.InvariantCulture, $"{snap.TotalTools}").FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(50f).TextAlign(TextAlign.End);
                                ui.Text(CultureInfo.InvariantCulture, $"{snap.TotalToolCalls:N0}").FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(64f).TextAlign(TextAlign.End);
                                ui.Text(CultureInfo.InvariantCulture, $"{snap.TotalToolChars:N0}").FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(80f).TextAlign(TextAlign.End);
                                ui.Text(CultureInfo.InvariantCulture, $"≈ {snap.TotalToolTokens:N0}").FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(80f).TextAlign(TextAlign.End);
                            }
                        }
                    }
                    else
                    {
                        ui.Text(Loc.Instance["resources.tools.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    }

                    // 4. 使用的提示词
                    using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["resources.prompts.title"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                        ui.Spacer();
                        if (ComposerPromptsAreStale)
                        {
                            using (ui.Row().PadX(6f).Height(18f).Radius(ForgeMetrics.RadiusSm).Fill(p.BrandTint).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["resources.prompts.stale"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction);
                            }
                        }

                        var reloadBlocked = ResourceReloadBlockedReason(snap);
                        ui.ForgeButton(
                            Loc.Instance["resources.prompts.reload"],
                            ReloadResourcesSnapshotCommand,
                            tier: ForgeButtonTier.Flat,
                            size: ForgeButtonSize.Compact,
                            disabled: reloadBlocked is not null
                                || snap is not { HasHost: true }
                                || _activeLiveSessionReadOnly
                                || _activeLiveSession is not { Status: SessionStatus.Active },
                            tooltip: reloadBlocked ?? Loc.Instance["resources.prompts.reloadTooltip"]);
                    }

                    if (snap is { PromptLayers.Count: > 0 })
                    {
                        using (ui.Column().FillWidth().Radius(ForgeMetrics.RadiusSm).Border(1f, p.Border).Clip().Gap(0f))
                        {
                            using (ui.Row().FillWidth().Pad(new Edges(10f, 4f, 10f, 4f)).Fill(p.SurfaceSubtle).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["resources.prompts.source"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(200f);
                                ui.Text(Loc.Instance["resources.prompts.file"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Grow();
                                ui.Text(Loc.Instance["resources.column.chars"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(70f).TextAlign(TextAlign.End);
                                ui.Text(Loc.Instance["resources.column.tokens"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Width(80f).TextAlign(TextAlign.End);
                            }

                            for (var i = 0; i < snap.PromptLayers.Count; i++)
                            {
                                var layer = snap.PromptLayers[i];
                                var hasParts = layer.Parts.Count > 0;
                                var expanded = hasParts && _expandedPromptLayers.Contains(layer.Key);
                                var row = ui.Row(id: layer.RowElementId)
                                    .FillWidth()
                                    .MinHeight(24f)
                                    .Pad(new Edges(10f, 5f, 10f, 5f))
                                    .ItemsCenter();
                                if (hasParts)
                                {
                                    row.HoverFill(p.SurfaceHover)
                                        .Cursor(PointerCursor.Pointer)
                                        .OnClick(TogglePromptLayerExpandedCommand(layer.Key))
                                        .Tooltip(Loc.Instance["resources.prompts.skillsTooltip"]);
                                }

                                using (row)
                                {
                                    if (hasParts)
                                    {
                                        ui.Icon(expanded ? ForgeIcons.ChevronDown : ForgeIcons.ChevronRight).Size(12f).TextColor(p.TextMuted).Decorative();
                                        ui.Text(layer.SourceName).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextPrimary).Width(hasParts ? 178f : 194f).Ellipsis();
                                    }
                                    else
                                    {
                                        ui.Text(layer.SourceName).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextPrimary).Width(200f).Ellipsis();
                                    }

                                    if (layer.IsLink && layer.FullPath is { } layerPath)
                                    {
                                        using (ui.Row(role: Role.Button, label: layer.FileText)
                                            .Grow()
                                            .Cursor(PointerCursor.Pointer)
                                            .OnClick(OpenResourcePathCommand(layerPath))
                                            .Tooltip(layer.FileTooltip))
                                        {
                                            ui.Text(layer.FileText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction).Ellipsis();
                                        }
                                    }
                                    else
                                    {
                                        ui.Text(layer.FileText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis().Grow().Tooltip(layer.FileTooltip);
                                    }

                                    ui.Text(CultureInfo.InvariantCulture, $"{layer.Chars:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(70f).TextAlign(TextAlign.End);
                                    ui.Text(CultureInfo.InvariantCulture, $"≈ {layer.Tokens:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary).Width(80f).TextAlign(TextAlign.End);
                                }

                                if (expanded)
                                {
                                    for (var j = 0; j < layer.Parts.Count; j++)
                                    {
                                        var part = layer.Parts[j];
                                        using (ui.Row(id: part.RowElementId).FillWidth().Pad(new Edges(44f, 3f, 10f, 3f)).ItemsCenter())
                                        {
                                            if (part.IsFramework)
                                            {
                                                ui.Text(part.Name)
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Width(176f)
                                                    .Ellipsis();
                                            }
                                            else
                                            {
                                                ui.Text(part.Name)
                                                    .Font(ForgeFonts.Code)
                                                    .FontSize(ForgeMetrics.FontSizeXs)
                                                    .TextColor(p.TextSecondary)
                                                    .Width(176f)
                                                    .Ellipsis();
                                            }
                                            if (part.IsLink && part.FilePath is { } partPath)
                                            {
                                                using (ui.Row(role: Role.Button, label: part.FileText)
                                                    .Grow()
                                                    .Cursor(PointerCursor.Pointer)
                                                    .OnClick(OpenResourcePathCommand(partPath))
                                                    .Tooltip(part.FileTooltip))
                                                {
                                                    ui.Text(part.FileText).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction).Ellipsis();
                                                }
                                            }
                                            else
                                            {
                                                ui.Text(part.FileText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis().Grow().Tooltip(part.FileTooltip);
                                            }

                                            ui.Text(CultureInfo.InvariantCulture, $"{part.Chars:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Width(70f).TextAlign(TextAlign.End);
                                            ui.Text(CultureInfo.InvariantCulture, $"≈ {part.Tokens:N0}").FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Width(80f).TextAlign(TextAlign.End);
                                        }
                                    }
                                }
                            }

                            using (ui.Row().FillWidth().Pad(new Edges(10f, 5f, 10f, 5f)).Fill(p.SurfaceSubtle).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["resources.total"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(200f);
                                ui.Spacer();
                                ui.Text(CultureInfo.InvariantCulture, $"{snap.TotalPromptChars:N0}").FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(70f).TextAlign(TextAlign.End);
                                ui.Text(CultureInfo.InvariantCulture, $"≈ {snap.TotalPromptTokens:N0}").FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary).Width(80f).TextAlign(TextAlign.End);
                            }
                        }
                    }
                    else
                    {
                        ui.Text(Loc.Instance["resources.prompts.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    }

                    // 5. 账号额度
                    if (IsComposerQuotaVisible() && _composerRateLimit is { } rate &&
                        (rate.FiveHourUtilization is not null || rate.WeeklyUtilization is not null ||
                         rate.FiveHourResetAt is not null || rate.WeeklyResetAt is not null ||
                         rate.FiveHour != RateLimitStatus.Unknown || rate.Weekly != RateLimitStatus.Unknown))
                    {
                        using (ui.Row().FillWidth().Gap(8f).ItemsCenter())
                        {
                            ui.Text(Loc.Instance["resources.usage.title"]).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextPrimary);
                            ui.Text(GetComposerCurrentConfiguredModel()?.ProviderLabel ?? string.Empty)
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted);
                            ui.Text(Loc.Instance.Format("resources.usage.observed", FormatComposerShortStamp(_composerRateLimitObservedAt)))
                                .FontSize(ForgeMetrics.FontSizeXs)
                                .TextColor(p.TextMuted);
                        }

                        using (ui.Row().FillWidth().Gap(18f).ItemsCenter())
                        {
                            RenderComposerProviderUsageChip(ui, p, Loc.Instance["session.strip.quota.fiveHour"], rate.FiveHourUtilization, rate.FiveHourResetAt, rate.FiveHour, id: "usage_5h");
                            RenderComposerProviderUsageChip(ui, p, Loc.Instance["session.strip.quota.weekly"], rate.WeeklyUtilization, rate.WeeklyResetAt, rate.Weekly, id: "usage_week");
                        }

                        ui.Text(Loc.Instance["resources.usage.hint"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Wrap();
                    }

                    ui.Text(Loc.Instance["resources.estimateNote"])
                        .FontSize(ForgeMetrics.FontSizeXs)
                        .TextColor(p.TextMuted)
                        .Wrap();
                }
            }
        }
    }

    private static void RenderComposerProviderUsageChip(
        Ui<Command> ui,
        ForgePalette p,
        string name,
        double? utilization,
        DateTimeOffset? resetAt,
        RateLimitStatus status,
        string id)
    {
        if (utilization is null && resetAt is null && status == RateLimitStatus.Unknown)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var percent = utilization is { } share
            ? FormatComposerQuotaPercent(share, "0") + "%"
            : "—";
        var resetText = resetAt is { } at && at > now
            ? Loc.Instance.Format("session.strip.quota.reset", FormatComposerCountdown(at - now))
            : string.Empty;
        var color = status == RateLimitStatus.Rejected
            ? p.StatusError
            : status == RateLimitStatus.AllowedWarning
                ? p.StatusWarning
                : p.BrandAction;
        var barWidth = utilization is { } width ? (float)Math.Round(Math.Clamp(width, 0, 1) * 64.0, 1) : 0f;

        using (ui.Row(id: id).Gap(6f).ItemsCenter())
        {
            ui.Text(name).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
            using (ui.Row().Width(64f).Height(4f).Radius(2f).Fill(p.SurfaceSubtle).ItemsCenter())
            {
                if (barWidth > 0f)
                {
                    ui.Box().Width(barWidth).Height(4f).Radius(2f).Fill(color);
                }
            }

            ui.Text(percent).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextPrimary);
            if (resetText.Length > 0)
            {
                ui.Text(resetText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            }
        }
    }
}
