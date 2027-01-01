using System.Collections.Concurrent;
using Forge.Abstractions;
using Forge.App.Localization;
using Forge.Core.Agents;
using Forge.Logging;
using Forge.Core.Prompts;
using Forge.Core.Tools.Web;
using Forge.Mcp;
using Forge.RunCodeHost;
using Forge.Workspace;

namespace Forge.App.Backend;

internal sealed partial class ForgeBackendService
{
    private static readonly (string Name, string Group)[] ResourceCoreTools =
    [
        (SessionSearchTool.Name, ToolGroups.Retrieval),
        (SessionReadTool.Name, ToolGroups.Retrieval),
        (TodoListTool.Name, ToolGroups.Session),
        (TodoAddTool.Name, ToolGroups.Session),
        (TodoUpdateTool.Name, ToolGroups.Session),
        (TodoPromoteTool.Name, ToolGroups.Session),
        (TodoRemoveTool.Name, ToolGroups.Session),
        (TodoWriteTool.Name, ToolGroups.Session),
        (TodoPlanSummaryTool.Name, ToolGroups.Session),
        ("ask_user_question", ToolGroups.Session),
        (SpawnAgentTool.Name, ToolGroups.Agents),
        (SubAgentControlTool.Name, ToolGroups.Agents),
        (Forge.Abstractions.SessionReplies.ToolName, ToolGroups.Session),
        (CancelTool.Name, ToolGroups.Session),
    ];

    private readonly ConcurrentDictionary<string, ForgePromptSourceWatcher> _promptWatchersBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _promptsStaleBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _pendingPromptReload = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _compactionsBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _scoutSpawnsBySession = new(StringComparer.Ordinal);

    public event Action? ResourceStateChanged;

    public bool HasMcpFailure => _runtime.TryGetMcpManager(out var manager) && HasFailedMcpServer(manager);

    public IReadOnlyList<ForgeDiscoveredSkill> DiscoverComposerSkills(
        string? workspaceDir,
        IReadOnlyList<string>? imports,
        IReadOnlySet<string>? disabled)
    {
        var found = ForgeSkillSources.Discover(
            workspaceDir,
            ForgeSettingsStore.UserForgeDirectory,
            _productSkillsDirectory,
            imports);
        var preferences = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        var disabledTools = ForgeToolPreferences.EffectiveDisabled(preferences);
        var gitWorkspace = !string.IsNullOrWhiteSpace(workspaceDir)
            && (Directory.Exists(Path.Combine(workspaceDir, ".git")) || File.Exists(Path.Combine(workspaceDir, ".git")));
        bool ToolAvailable(string name)
        {
            if (disabledTools.Contains(name, StringComparer.Ordinal))
            {
                return false;
            }

            return name switch
            {
                "run_code" => RunCodeAvailable(preferences),
                "git_diff" or "git_commit" or "review_comments" or "review_comment_resolve" => gitWorkspace,
                _ => true,
            };
        }

        var filtered = new List<ForgeDiscoveredSkill>(found.Count);
        for (var i = 0; i < found.Count; i++)
        {
            var skill = found[i];
            if (!ForgeBuiltInSkillAvailability.IsAvailable(skill, ToolAvailable))
            {
                continue;
            }

            if (disabled is { Count: > 0 } && (disabled.Contains(skill.Id) || disabled.Contains(skill.Name)))
            {
                continue;
            }

            filtered.Add(skill);
        }

        return filtered;
    }

    public bool ArePromptsStale(string? sessionId) =>
        !string.IsNullOrEmpty(sessionId) && _promptsStaleBySession.ContainsKey(sessionId);

    private static readonly IReadOnlyDictionary<string, (int Tools, int Chars, int Tokens)> EmptyResourceMcpUsage =
        new Dictionary<string, (int Tools, int Chars, int Tokens)>(StringComparer.Ordinal);

    private sealed record ResourceSnapshotCache(
        AgentDefinition? RootDefinition,
        ExternalTools? PublishedTools,
        IReadOnlyList<McpToolAdapter>? McpTools,
        IReadOnlyList<ITool>? PluginTools,
        ITool? ExtensionTool,
        bool AppliedAgentReview,
        string? McpInstructions,
        int CodeScriptMaxConcurrentCalls,
        int CodeScriptInnerResultBytes,
        string CodeScriptTools,
        string WorkspaceDir,
        string LanguageTag,
        IReadOnlyDictionary<string, (int Tools, int Chars, int Tokens)> McpUsage,
        ForgeResourceInspectorSnapshot Snapshot)
    {
        public bool Matches(
            AgentDefinition? rootDefinition,
            ExternalTools? publishedTools,
            IReadOnlyList<McpToolAdapter>? mcpTools,
            IReadOnlyList<ITool>? pluginTools,
            ITool? extensionTool,
            bool appliedAgentReview,
            string? mcpInstructions,
            int codeScriptMaxConcurrentCalls,
            int codeScriptInnerResultBytes,
            string codeScriptTools,
            string workspaceDir,
            string languageTag) =>
            ReferenceEquals(RootDefinition, rootDefinition)
            && ReferenceEquals(PublishedTools, publishedTools)
            && ReferenceEquals(McpTools, mcpTools)
            && ReferenceEquals(PluginTools, pluginTools)
            && ReferenceEquals(ExtensionTool, extensionTool)
            && AppliedAgentReview == appliedAgentReview
            && string.Equals(McpInstructions, mcpInstructions, StringComparison.Ordinal)
            && CodeScriptMaxConcurrentCalls == codeScriptMaxConcurrentCalls
            && CodeScriptInnerResultBytes == codeScriptInnerResultBytes
            && string.Equals(CodeScriptTools, codeScriptTools, StringComparison.Ordinal)
            && string.Equals(WorkspaceDir, workspaceDir, StringComparison.Ordinal)
            && string.Equals(LanguageTag, languageTag, StringComparison.Ordinal);
    }

    public ForgeResourceInspectorSnapshot BuildResourceSnapshot(
        string? sessionId,
        string? workspaceDir,
        IReadOnlyDictionary<string, int> toolCallCounts)
    {
        AgentHost? host = null;
        ForgeHostSurface? surface = null;
        if (!string.IsNullOrWhiteSpace(sessionId)
            && _hostBySession.TryGetValue(sessionId, out var liveHost)
            && _hostSurfaces.TryGetValue(liveHost, out var liveSurface))
        {
            host = liveHost;
            surface = liveSurface;
        }

        var manager = _runtime.TryGetMcpManager(out var mcpManager) ? mcpManager : null;
        if (host is null || surface is null)
        {
            // Usage returns ResourceUsage.Empty until the first turn builds the host; MCP rows still come
            // from the app-wide manager so an enabled server that failed can be reconnected before any turn.
            return ForgeResourceSnapshotBuilder.Build(
                ForgeSettingsStore.UserForgeDirectory,
                workspaceDir,
                toolCallCounts,
                [],
                [],
                ArePromptsStale(sessionId),
                hasHost: false,
                layerFiles: null,
                systemFilePath: null,
                mcpServers: BuildResourceMcpRows(manager, EmptyResourceMcpUsage),
                hasMcpFailure: HasFailedMcpServer(manager),
                roleText: null,
                roleLabel: null,
                chatRenderingText: null,
                profile: PromptProfile.Coding);
        }

        AgentInstance? root = null;
        if (!string.IsNullOrEmpty(sessionId))
        {
            _rootBySession.TryGetValue(sessionId, out root);
        }

        var preferences = ForgeSettingsStore.LoadPreferencesSnapshot(_paths.SettingsPath);
        var rootDefinition = root?.Definition;
        var pluginTools = _pluginCatalog?.Tools;
        var extensionTool = _extensionTool;
        var codeScriptMaxConcurrentCalls = preferences.CodeScriptMaxConcurrentCalls;
        var codeScriptInnerResultBytes = Math.Max(
            preferences.CodeScriptInnerResultBytes,
            ForgeToolPreferences.ReadMaxBytes(preferences));
        var codeScriptTools = preferences.CodeScriptTools ?? string.Empty;
        var languageTag = Loc.Instance.Language.Tag;
        var effectiveWorkspace = workspaceDir ?? string.Empty;
        lock (surface.ResourceSnapshotGate)
        {
            var publishedTools = surface.PublishedTools;
            var mcpTools = manager?.Tools;
            var appliedAgentReview = surface.AppliedAgentReview;
            var mcpInstructions = surface.McpInstructions;
            var cache = surface.ResourceSnapshotCache;
            if (cache is null
                || !cache.Matches(
                    rootDefinition,
                    publishedTools,
                    mcpTools,
                    pluginTools,
                    extensionTool,
                    appliedAgentReview,
                    mcpInstructions,
                    codeScriptMaxConcurrentCalls,
                    codeScriptInnerResultBytes,
                    codeScriptTools,
                    effectiveWorkspace,
                    languageTag))
            {
                cache = BuildResourceSnapshotCache(
                    surface,
                    host,
                    root,
                    manager,
                    workspaceDir,
                    languageTag,
                    appliedAgentReview,
                    mcpInstructions,
                    codeScriptMaxConcurrentCalls,
                    codeScriptInnerResultBytes,
                    codeScriptTools,
                    pluginTools,
                    extensionTool,
                    publishedTools,
                    mcpTools,
                    toolCallCounts);
                surface.ResourceSnapshotCache = cache;
            }

            var mcpRows = BuildResourceMcpRows(manager, cache.McpUsage);
            var updated = ForgeResourceSnapshotBuilder.Update(
                cache.Snapshot,
                toolCallCounts,
                mcpRows,
                ArePromptsStale(sessionId),
                HasFailedMcpServer(manager));
            if (!ReferenceEquals(updated, cache.Snapshot))
            {
                surface.ResourceSnapshotCache = cache with { Snapshot = updated };
            }

            return updated;
        }
    }

    private ResourceSnapshotCache BuildResourceSnapshotCache(
        ForgeHostSurface surface,
        AgentHost host,
        AgentInstance? root,
        McpServerManager? manager,
        string? workspaceDir,
        string languageTag,
        bool appliedAgentReview,
        string? mcpInstructions,
        int codeScriptMaxConcurrentCalls,
        int codeScriptInnerResultBytes,
        string codeScriptTools,
        IReadOnlyList<ITool>? pluginTools,
        ITool? extensionTool,
        ExternalTools? publishedTools,
        IReadOnlyList<McpToolAdapter>? mcpTools,
        IReadOnlyDictionary<string, int> toolCallCounts)
    {
        var descriptors = BuildResourceDescriptors(surface, manager, pluginTools, extensionTool);
        var selected = host.SelectTools(root?.Definition, 0);
        var registeredTools = new List<ForgeRegisteredTool>();
        var mcpUsage = new Dictionary<string, (int Tools, int Chars, int Tokens)>(StringComparer.Ordinal);
        CollectTools(selected.Tools, inScripts: false);
        CollectTools(selected.Scripted, inScripts: true);
        var snapshotSkills = surface.Skills is not null && root is not null && ForgeSkillPrompt.CanLoadSkills(root.Definition)
            ? surface.Skills.RootSkills
            : [];
        string? chatRendering = null;
        string? roleText = null;
        string? roleLabel = null;
        if (root is not null)
        {
            chatRendering = ForgeChatRenderingPrompt.Build();
            (roleText, roleLabel) = BuildResourceRolePrompt(
                root,
                surface,
                snapshotSkills,
                chatRendering,
                appliedAgentReview,
                mcpInstructions);
        }

        var snapshot = ForgeResourceSnapshotBuilder.Build(
            ForgeSettingsStore.UserForgeDirectory,
            workspaceDir,
            toolCallCounts,
            snapshotSkills,
            registeredTools,
            promptsStale: false,
            hasHost: true,
            layerFiles: surface.LayerFiles,
            systemFilePath: surface.SystemPromptPath,
            mcpServers: [],
            hasMcpFailure: false,
            roleText: roleText,
            roleLabel: roleLabel,
            chatRenderingText: chatRendering,
            profile: PromptProfiles.Of(selected.Tools, selected.Scripted));
        return new ResourceSnapshotCache(
            root?.Definition,
            publishedTools,
            mcpTools,
            pluginTools,
            extensionTool,
            appliedAgentReview,
            mcpInstructions,
            codeScriptMaxConcurrentCalls,
            codeScriptInnerResultBytes,
            codeScriptTools,
            workspaceDir ?? string.Empty,
            languageTag,
            mcpUsage,
            snapshot);

        void CollectTools(IReadOnlyList<ITool> tools, bool inScripts)
        {
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                var definition = tool.Definition;
                var name = definition.Name ?? string.Empty;
                if (!descriptors.TryGetValue(name, out var descriptor))
                {
                    continue;
                }

                var chars = inScripts
                    ? 0
                    : (definition.Name?.Length ?? 0) + (definition.Description?.Length ?? 0) + (definition.InputSchemaJson?.Length ?? 0);
                var tokens = inScripts
                    ? 0
                    : ApproximateTokenCounter.Count(definition.Name, definition.Description, definition.InputSchemaJson);
                if (descriptor.Origin == ToolOrigin.Mcp)
                {
                    var server = descriptor.Source ?? descriptor.Group;
                    mcpUsage.TryGetValue(server, out var usage);
                    mcpUsage[server] = (usage.Tools + 1, usage.Chars + chars, usage.Tokens + tokens);
                    continue;
                }

                var group = descriptor.Origin == ToolOrigin.Extension ? ToolGroups.Extensions : descriptor.Group;
                registeredTools.Add(new ForgeRegisteredTool(group, name, chars, tokens, inScripts));
            }
        }
    }

    private Dictionary<string, ToolDescriptor> BuildResourceDescriptors(
        ForgeHostSurface surface,
        McpServerManager? manager,
        IReadOnlyList<ITool>? pluginTools,
        ITool? extensionTool)
    {
        var descriptors = new Dictionary<string, ToolDescriptor>(StringComparer.Ordinal);
        void Add(string? name, ToolOrigin origin, string group, string? source = null)
        {
            if (!string.IsNullOrEmpty(name))
            {
                descriptors.TryAdd(name, new ToolDescriptor(name, origin, group, source));
            }
        }

        foreach (var (name, group) in ResourceCoreTools)
        {
            Add(name, ToolOrigin.BuiltIn, group);
        }

        foreach (var tool in surface.WrappedFileTools)
        {
            Add(tool.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Files);
        }

        Add(surface.FileTools.RepoMap.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Files);
        foreach (var name in CodeToolNames.All)
        {
            Add(name, ToolOrigin.BuiltIn, ToolGroups.Files);
        }

        if (surface.GitTools is { } gitTools)
        {
            foreach (var tool in gitTools.All)
            {
                Add(tool.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Git);
            }
        }

        foreach (var tool in surface.ReviewTools)
        {
            Add(tool.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Agents);
        }

        foreach (var tool in surface.SpecTools.All)
        {
            Add(tool.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Retrieval);
        }

        Add(VerificationToolNames.VerifySpecs, ToolOrigin.BuiltIn, ToolGroups.Retrieval);
        Add(surface.SkillTool.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Session);
        Add(surface.ModelsTool.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Agents);
        Add(WebFetchTool.Name, ToolOrigin.BuiltIn, ToolGroups.Web);
        Add(WebSearchTool.Name, ToolOrigin.BuiltIn, ToolGroups.Web);

        Add(extensionTool?.Definition.Name, ToolOrigin.BuiltIn, ToolGroups.Extensions);
        if (pluginTools is not null)
        {
            for (var i = 0; i < pluginTools.Count; i++)
            {
                Add(pluginTools[i].Definition.Name, ToolOrigin.Extension, ToolGroups.Extensions);
            }
        }

        Add(RunCodeTool.Name, ToolOrigin.BuiltIn, ToolGroups.Extensions);
        Add(McpResourceTool.Name, ToolOrigin.BuiltIn, ToolGroups.Retrieval);
        Add(McpToolSearchTool.Name, ToolOrigin.BuiltIn, ToolGroups.Retrieval);
        if (manager is not null)
        {
            foreach (var adapter in manager.Tools)
            {
                Add(adapter.ExposedName, ToolOrigin.Mcp, adapter.ServerName, adapter.ServerName);
            }
        }

        return descriptors;
    }

    private static (string? Text, string? Label) BuildResourceRolePrompt(
        AgentInstance root,
        ForgeHostSurface surface,
        IReadOnlyList<ForgeDiscoveredSkill> rootSkills,
        string? chatRendering,
        bool appliedAgentReview,
        string? mcpInstructions)
    {
        var definition = root.Definition;
        var role = definition.Prompt ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(chatRendering))
        {
            var suffix = "\n\n" + chatRendering;
            if (role.EndsWith(suffix, StringComparison.Ordinal))
            {
                role = role[..^suffix.Length];
            }
            else if (string.Equals(role, chatRendering, StringComparison.Ordinal))
            {
                role = string.Empty;
            }
            else
            {
                var marker = role.LastIndexOf("\n\n<chat-rendering>", StringComparison.Ordinal);
                if (marker >= 0)
                {
                    role = role[..marker];
                }
                else if (role.StartsWith("<chat-rendering>", StringComparison.Ordinal))
                {
                    role = string.Empty;
                }
            }
        }

        var todoSuffix = string.Empty;
        if (role.EndsWith(ForgeSkillPrompt.TodoRule, StringComparison.Ordinal))
        {
            if (role.Length == ForgeSkillPrompt.TodoRule.Length)
            {
                todoSuffix = ForgeSkillPrompt.TodoRule;
                role = string.Empty;
            }
            else if (role.EndsWith("\n\n" + ForgeSkillPrompt.TodoRule, StringComparison.Ordinal))
            {
                todoSuffix = "\n\n" + ForgeSkillPrompt.TodoRule;
                role = role[..^todoSuffix.Length];
            }
        }

        var orchestration = surface.Skills is null
            ? string.Empty
            : ForgeSkillDiscovery.DescribeOrchestrationPrompt(rootSkills).Text;
        if (orchestration.Length > 0)
        {
            var suffix = "\n\n" + orchestration;
            if (role.EndsWith(suffix, StringComparison.Ordinal))
            {
                role = role[..^suffix.Length];
            }
            else if (string.Equals(role, orchestration, StringComparison.Ordinal))
            {
                role = string.Empty;
            }
            else
            {
                var marker = role.LastIndexOf("\n\n<skills>", StringComparison.Ordinal);
                if (marker >= 0)
                {
                    role = role[..marker];
                }
                else if (role.StartsWith("<skills>", StringComparison.Ordinal))
                {
                    role = string.Empty;
                }
            }
        }

        var own = role;
        var stable = StableContextFor(surface, root, surface.GitEnabled && appliedAgentReview, mcpInstructions);
        var text = own + todoSuffix;
        if (!string.IsNullOrWhiteSpace(stable))
        {
            text = text.Length == 0 ? stable : text + "\n\n" + stable;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null);
        }

        var label = own.Length > 0
            ? Loc.Instance.Format("resources.prompts.role", definition.Name)
            : Loc.Instance["resources.prompts.roleName"];
        return (text, label);
    }

    private static IReadOnlyList<ForgeMcpServerRow> BuildResourceMcpRows(
        McpServerManager? manager,
        IReadOnlyDictionary<string, (int Tools, int Chars, int Tokens)> usage)
    {
        if (manager is null)
        {
            return [];
        }

        var rows = new List<ForgeMcpServerRow>();
        foreach (var state in manager.States)
        {
            var used = usage.TryGetValue(state.Name, out var found) ? found : default;
            if (used.Tools == 0 && (state.Status == McpServerStatus.Ready || !state.Enabled))
            {
                continue;
            }

            var statusText = !state.Enabled
                ? Loc.Instance["resources.mcp.disabled"]
                : state.Status switch
                {
                    McpServerStatus.Ready => state.ReadyAt is { } readyAt
                        ? Loc.Instance.Format("settings.mcp.row.readyAt", TextFormat.Clock(readyAt))
                        : Loc.Instance["settings.mcp.row.ready"],
                    McpServerStatus.Starting => Loc.Instance["settings.mcp.row.starting"],
                    McpServerStatus.Failed => Loc.Instance["settings.mcp.row.failed"],
                    _ => Loc.Instance["settings.mcp.row.stopped"],
                };
            var isRunning = state.Status is McpServerStatus.Ready or McpServerStatus.Starting;
            var tooltip = state is { Status: McpServerStatus.Failed, LastError.Length: > 0 } failed
                ? statusText + " · " + failed.LastError
                : statusText;
            rows.Add(new ForgeMcpServerRow(
                state.Name,
                statusText,
                state.Status == McpServerStatus.Failed,
                isRunning,
                state.Enabled,
                isRunning ? Loc.Instance["resources.mcp.stop"] : Loc.Instance["resources.mcp.connect"],
                tooltip,
                state.NeedsSignIn && manager.IsOAuthAvailable,
                Loc.Instance["resources.mcp.signIn"],
                used.Tools,
                used.Chars,
                used.Tokens));
        }

        return rows;
    }

    private static bool HasFailedMcpServer(McpServerManager? manager)
    {
        if (manager is null)
        {
            return false;
        }

        foreach (var state in manager.States)
        {
            if (state is { Enabled: true, Status: McpServerStatus.Failed })
            {
                return true;
            }
        }

        return false;
    }

    public async Task ToggleMcpServerAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || !_runtime.TryGetMcpManager(out var manager))
        {
            return;
        }

        var state = manager.GetState(name);
        switch (state.Status)
        {
            case McpServerStatus.Ready or McpServerStatus.Starting:
                await manager.StopAsync(name, ct).ConfigureAwait(false);
                break;
            case McpServerStatus.Failed:
                await manager.RestartAsync(name, ct).ConfigureAwait(false);
                break;
            default:
                await manager.StartAsync(name, ct).ConfigureAwait(false);
                break;
        }
    }

    public Task SignInMcpServerAsync(string name, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(name) && _runtime.TryGetMcpManager(out var manager)
            ? manager.SignInAsync(name, ct)
            : Task.CompletedTask;

    private void OnRuntimeMcpChanged() => ResourceStateChanged?.Invoke();

    public bool CanReloadSessionPrompts(string sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || !HasLiveHost(sessionId) || HasActiveTurn(sessionId))
        {
            return false;
        }

        if (_compactionsBySession.ContainsKey(sessionId) || _scoutSpawnsBySession.ContainsKey(sessionId))
        {
            return false;
        }

        return !HasLiveSubAgents(sessionId);
    }

    public bool ReloadSessionPrompts(string sessionId)
    {
        if (!CanReloadSessionPrompts(sessionId))
        {
            return false;
        }

        _pendingPromptReload[sessionId] = 0;
        _promptsStaleBySession.TryRemove(sessionId, out _);
        ResourceStateChanged?.Invoke();
        return true;
    }

    private void StartPromptWatcher(string sessionId, string workspaceDir, IReadOnlyList<string>? imports)
    {
        StopPromptWatcher(sessionId);
        var watcher = new ForgePromptSourceWatcher(
            ForgeSettingsStore.UserForgeDirectory,
            workspaceDir,
            ResolvePromptImportFolders(workspaceDir, imports));
        watcher.Changed += () => OnPromptSourceChanged(sessionId, watcher);
        _promptWatchersBySession[sessionId] = watcher;
        watcher.Arm();
    }

    private void StopPromptWatcher(string sessionId)
    {
        if (_promptWatchersBySession.TryRemove(sessionId, out var watcher))
        {
            watcher.Dispose();
        }

        _promptsStaleBySession.TryRemove(sessionId, out _);
        _pendingPromptReload.TryRemove(sessionId, out _);
    }

    private void DisposePromptWatchers()
    {
        foreach (var pair in _promptWatchersBySession)
        {
            if (_promptWatchersBySession.TryRemove(pair.Key, out var watcher))
            {
                watcher.Dispose();
            }
        }

        _promptsStaleBySession.Clear();
        _pendingPromptReload.Clear();
    }

    private void OnPromptSourceChanged(string sessionId, ForgePromptSourceWatcher source)
    {
        if (Volatile.Read(ref _disposed) != 0
            || _pendingPromptReload.ContainsKey(sessionId)
            || !_promptWatchersBySession.TryGetValue(sessionId, out var current)
            || !ReferenceEquals(current, source))
        {
            return;
        }

        if (_promptsStaleBySession.TryAdd(sessionId, 0))
        {
            ResourceStateChanged?.Invoke();
            _ = NotifyPromptsStaleAsync(sessionId);
        }
    }

    private async Task NotifyPromptsStaleAsync(string sessionId)
    {
        var title = sessionId;
        try
        {
            var session = await _sessions.GetSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            if (session is not null && !string.IsNullOrWhiteSpace(session.Title))
            {
                title = session.Title;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("notify", $"reading the title of '{sessionId}' for the prompts-stale notice failed: {exception.Message}", exception);
        }

        ForgeNotificationCenter.Current.Notify(
            ForgeNotificationLevel.Info,
            new LocText("session.prompts.changedTitle"),
            new LocText("session.prompts.changedBody", [title]),
            "prompts-stale:" + sessionId);
    }

    private static IReadOnlyList<string> ResolvePromptImportFolders(string workspaceDir, IReadOnlyList<string>? imports)
    {
        if (imports is not { Count: > 0 })
        {
            return [];
        }

        List<string>? folders = null;
        for (var i = 0; i < imports.Count; i++)
        {
            var entry = imports[i]?.Trim() ?? string.Empty;
            if (entry.Length == 0)
            {
                continue;
            }

            try
            {
                var relative = !Path.IsPathRooted(entry);
                var full = relative ? Path.GetFullPath(Path.Combine(workspaceDir, entry)) : Path.GetFullPath(entry);
                if (relative && !File.Exists(Path.Combine(full, "SKILL.md")))
                {
                    continue;
                }

                (folders ??= []).Add(full);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Forge.Logging.ForgeLog.Warn("composer", $"skill import folder '{entry}' could not be watched: {exception.Message}", exception);
            }
        }

        return folders ?? [];
    }

    private void EnterResourceBusy(ConcurrentDictionary<string, int> map, string sessionId)
    {
        map.AddOrUpdate(sessionId, 1, static (_, count) => count + 1);
        NotifySessionLiveWorkChanged(sessionId);
    }

    private void ExitResourceBusy(ConcurrentDictionary<string, int> map, string sessionId)
    {
        while (map.TryGetValue(sessionId, out var count))
        {
            if (count <= 1)
            {
                if (map.TryRemove(new KeyValuePair<string, int>(sessionId, count)))
                {
                    break;
                }
            }
            else if (map.TryUpdate(sessionId, count - 1, count))
            {
                break;
            }
        }

        ResourceStateChanged?.Invoke();
        NotifySessionLiveWorkSettled(sessionId);
    }

    private AgentHost? ApplyPendingPromptReload(string sessionId)
    {
        return _pendingPromptReload.TryRemove(sessionId, out _)
            ? DetachSessionHosts(sessionId)
            : null;
    }

    private void CompletePromptReload(string sessionId, AgentHost? previous, AgentHost current)
    {
        if (previous is null)
        {
            return;
        }

        if (!ReferenceEquals(previous, current))
        {
            current.SubAgents.TakeOverFrom(previous.SubAgents);
            ReleaseHostSurface(sessionId, previous);
            previous.Dispose();
        }

        ResourceStateChanged?.Invoke();
    }

    private void RemoveSessionHosts(string sessionId)
    {
        if (DetachSessionHosts(sessionId) is { } primary)
        {
            ReleaseHostSurface(sessionId, primary);
            primary.Dispose();
        }

        _pendingPromptReload.TryRemove(sessionId, out _);
    }

    private AgentHost? DetachSessionHosts(string sessionId)
    {
        StopPromptWatcher(sessionId);
        List<AgentHost> hosts = [];
        AgentHost? primary;
        lock (_sessionHostLifecycleLock)
        {
            _hostBySession.TryGetValue(sessionId, out primary);
            DetachSessionHostsLocked(sessionId, hosts);
        }

        for (var i = 0; i < hosts.Count; i++)
        {
            if (!ReferenceEquals(hosts[i], primary))
            {
                ReleaseHostSurface(sessionId, hosts[i]);
                hosts[i].Dispose();
            }
        }

        return primary;
    }
}
