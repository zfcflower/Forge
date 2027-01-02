using System.Globalization;
using CushtyUI;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Core.Tools.Web;
using Forge.Mcp;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private static readonly ForgeLocalizedLabels WebSearchBackendLabels = new("web.backend.none", "=Exa", "=Tavily", "=DeepSeek", "=Brave Search", "=SearXNG");
    private static readonly string[] WebSearchBackendTokens = ["", "exa", "tavily", "deepseek", "brave", "searxng"];
    private static readonly string[] CoreSkillCollectionKeys = ["regular", "main", "Scout", "Worker", "Plan", "Reviewer"];
    private static readonly ForgeLocalizedLabels CoreSkillCollectionLabels = new("skills.root.regular", "skills.root.main", "providers.agents.scout", "providers.agents.worker", "providers.agents.plan", "providers.agents.reviewer");
    private string[] _skillCollectionKeys = ["regular", "main", "Scout", "Worker", "Plan", "Reviewer"];
    private string[] _skillCollectionLabels = new ForgeLocalizedLabels("skills.root.regular", "skills.root.main", "providers.agents.scout", "providers.agents.worker", "providers.agents.plan", "providers.agents.reviewer").Value;
    private readonly List<string> _skillAgentNames = [];
    private bool[] _skillMembershipCache = [];
    private readonly Dictionary<int, ChipState> _skillCollectionChipStates = new();
    private static readonly ForgeLocalizedLabels McpPresetLabels = new("settings.mcp.preset.filesystem", "settings.mcp.preset.context7", "settings.mcp.preset.memory", "settings.mcp.preset.playwright", "git.settings.section", "settings.mcp.preset.fetch", "settings.mcp.preset.time");

    private readonly record struct BuiltInToolDef(string Name, string GroupKey, bool CanDisable = true)
    {
        public string Group => Loc.Instance[GroupKey];
    }

    private static readonly BuiltInToolDef[] BuiltInToolCatalog =
    [
        new("copy", "settings.tools.group.files"),
        new("delete", "settings.tools.group.files"),
        new("edit", "settings.tools.group.files"),
        new("file_symbols", "settings.tools.group.files"),
        new("find", "settings.tools.group.files"),
        new("find_references", "settings.tools.group.files"),
        new("find_symbol", "settings.tools.group.files"),
        new("grep", "settings.tools.group.files"),
        new("ls", "settings.tools.group.files"),
        new("move", "settings.tools.group.files"),
        new("patch", "settings.tools.group.files"),
        new("read", "settings.tools.group.files"),
        new("repo_map", "settings.tools.group.files"),
        new("shell", "settings.tools.group.files"),
        new("write", "settings.tools.group.files"),
        new("git_branch", "settings.tools.group.git"),
        new("git_commit", "settings.tools.group.git"),
        new("git_diff", "settings.tools.group.git"),
        new("git_fetch", "settings.tools.group.git"),
        new("git_log", "settings.tools.group.git"),
        new("git_status", "settings.tools.group.git"),
        new("git_sync", "settings.tools.group.git"),
        new("web_fetch", "settings.tools.group.web"),
        new("web_search", "settings.tools.group.web"),
        new("ask_user_question", "settings.tools.group.session"),
        new("cancel", "settings.tools.group.session"),
        new("message_session", "settings.tools.group.session", false),
        new("skill", "settings.tools.group.session", false),
        new("todo_add", "settings.tools.group.session"),
        new("todo_list", "settings.tools.group.session"),
        new("todo_plan_summary", "settings.tools.group.session"),
        new("todo_promote", "settings.tools.group.session"),
        new("todo_remove", "settings.tools.group.session"),
        new("todo_update", "settings.tools.group.session"),
        new("todo_write", "settings.tools.group.session"),
        new("models", "settings.tools.group.agents"),
        new("review_comment_resolve", "settings.tools.group.agents"),
        new("review_comments", "settings.tools.group.agents"),
        new("spawn_agent", "settings.tools.group.agents"),
        new("subagent", "settings.tools.group.agents", false),
        new("mcp_resource", "settings.tools.group.retrieval"),
        new("session_read", "settings.tools.group.retrieval", false),
        new("session_search", "settings.tools.group.retrieval", false),
        new("spec_edit", "settings.tools.group.retrieval"),
        new("spec_get", "settings.tools.group.retrieval"),
        new("spec_graph", "settings.tools.group.retrieval"),
        new("spec_search", "settings.tools.group.retrieval"),
        new("spec_validate", "settings.tools.group.retrieval"),
        new("verify_specs", "settings.tools.group.retrieval", false),
        new("extension", "settings.tools.group.extensions"),
        new("run_code", "settings.tools.group.extensions"),
    ];

    // Group 3 state
    private int _webSearchBackendIdx;
    private string _webSearchStatus = string.Empty;
    private bool[] _webSearchBackendUsable = [false, true, false, false, false, false];
    private int _webSearchUsabilityVersion;

    private readonly List<ForgeSkillItem> _skills = [];
    private readonly List<string> _pluginToolNames = [];
    private readonly List<string> _mcpToolNames = [];
    private readonly List<string> _mcpToolServers = [];
    private readonly List<string> _mcpToolDetails = [];
    private string _toolsInventoryText = string.Empty;
    private int _inventoryPluginCount;
    private int _inventoryToolCount;
    private int _inventoryCommandCount;
    private bool _hasInventoryCounts;
    private readonly List<ForgeMcpServerItem> _mcpServers = [];
    private readonly List<ForgeExtensionItem> _extensions = [];
    private readonly List<(string? Problem, string[] ToolNames)> _extensionRaw = [];
    private readonly List<string> _extensionCardIds = [];

    private readonly Dictionary<string, McpExpandedState> _mcpExpanded = new(StringComparer.Ordinal);
    private int _mcpReloadVersion;
    private int _mcpImportScanVersion;
    private bool _isEditingMcp;
    private bool _mcpEditorIsHttp;
    private bool _mcpEditorIsProject;
    private bool _mcpEditingDisabled;
    private string? _mcpEditingSourcePath;
    private bool _showMcpImportPanel;
    private string? _editingMcpOriginalName;
    private string _mcpStatusMessage = string.Empty;
    private bool _mcpStatusIsError;
    private readonly List<ForgeMcpImportCandidate> _mcpImportCandidates = [];
    private readonly List<bool> _mcpImportChecked = [];
    private string _mcpImportProblem = string.Empty;
    private bool _mcpImportToProject;
    private McpServerManager? _mcpManager;
    private HttpClient? _mcpHttp;
    private bool _ownsMcpManager;
    private readonly Dictionary<string, McpServerState> _mcpStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _mcpStatusLabels = new(StringComparer.Ordinal);
    private string _mcpStatusLabelsLanguage = string.Empty;
    private readonly List<string> _mcpDiagnostics = [];
    private readonly List<string> _mcpFileDiagnostics = [];
    private readonly object _mcpEventLock = new();
    private string _mcpPendingEventServer = string.Empty;
    private string _mcpPendingResourceUri = string.Empty;
    private bool _mcpHasProjectTarget;
    private readonly List<string> _mcpEditorIssues = [];
    private string _mcpEditorShadowWarning = string.Empty;
    private readonly HashSet<string> _mcpGlobalNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _mcpProjectNames = new(StringComparer.Ordinal);
    private string _mcpGlobalTargetText = string.Empty;
    private string _mcpProjectTargetText = string.Empty;
    private string _mcpGlobalPath = string.Empty;
    private string _mcpProjectPath = string.Empty;
    private readonly List<McpKeyValueRowState> _mcpEnvRows = [];
    private readonly List<McpKeyValueRowState> _mcpHeaderRows = [];
    private bool _mcpBusy;

    private sealed class McpKeyValueRowState
    {
        public readonly TextEditor Key = new() { Multiline = false };
        public readonly TextEditor Value = new() { Multiline = false };
    }

    private sealed record McpToolView(string Name, string Description, string Effect);
    private sealed record McpResourceView(string Uri, string Name, bool Subscribed);

    private sealed class McpExpandedState
    {
        public readonly List<McpToolView> Tools = [];
        public readonly List<McpResourceView> Resources = [];
        public bool ToolsLoaded;
        public bool ResourcesLoaded;
        public bool ToolsTruncated;
        public string ToolsTruncatedText = string.Empty;
        public string Stderr = string.Empty;
        public string ResourceUpdatedText = string.Empty;
        public string ResourceReadResult = string.Empty;
        public string TestResultText = string.Empty;
    }

    private int _confirmDeleteExtIdx = -1;
    private Forge.PluginRuntime.PluginRuntimeService? _pluginRuntime;
    private bool _pluginRuntimeInitialized;
    private bool _ownsPluginRuntime;
    private LocText _extUnavailableLoc;
    private string _extUnavailable = string.Empty;
    private string _extActionProblem = string.Empty;
    private bool _extRefreshing;
    private int _extGeneration;
    private ExtensionRepositoryService? _extRepoService;
    private readonly List<RepositoryPackage> _extRepoPackages = [];
    private readonly List<string> _extRepoCardIds = [];
    private string _extRepoProblem = string.Empty;
    private bool _extRepoBrowsing;
    private IReadOnlyDictionary<string, string> _extInstalledVersions = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> _extInstallingIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extProgressTexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Received, long Total)> _extProgressValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extRepoInstalledTexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _extInstallCts = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Received, long Total)> _extPendingProgress = new(StringComparer.Ordinal);

    // Pre-allocated editors for Group 3
    private readonly TextEditor _toolsIgnoredDirsEditor = new() { Multiline = false };
    private readonly TextEditor _toolsShellPathEditor = new() { Multiline = false };
    private readonly TextEditor _toolsRipgrepPathEditor = new() { Multiline = false };
    private readonly TextEditor _codeScriptToolsEditor = new() { Multiline = false };
    private readonly TextEditor _webSearchApiKeyEditor = new() { Multiline = false };
    private readonly TextEditor _webSearchSearxngEditor = new() { Multiline = false };

    private readonly List<ForgeSkillCandidate> _skillCandidates = [];
    private readonly List<bool> _skillCandidateChecked = [];
    private int _skillReloadVersion;
    private int _skillScanVersion;
    private bool _skillAddOpen;
    private string _skillAddFolder = string.Empty;
    private string _skillAddConfirmText = string.Empty;
    private string _skillSummaryText = string.Empty;
    private string _skillSourcesText = string.Empty;

    private readonly TextEditor _mcpNameEditor = new() { Multiline = false };
    private readonly TextEditor _mcpCmdEditor = new() { Multiline = false };
    private readonly TextEditor _mcpArgsEditor = new() { Multiline = true };
    private readonly TextEditor _mcpCwdEditor = new() { Multiline = false };
    private readonly TextEditor _mcpUrlEditor = new() { Multiline = false };
    private readonly TextEditor _mcpReadOnlyToolsEditor = new() { Multiline = true };
    private readonly TextEditor _mcpTimeoutEditor = new() { Multiline = false };

    private readonly TextEditor _extRepoUrlEditor = new() { Multiline = false };

    private void SyncToolsExtensionsFromDisk()
    {
        _toolsIgnoredDirsEditor.SetText(_prefs.ToolsIgnoredDirectories);
        _toolsShellPathEditor.SetText(_prefs.ToolsShellPath);
        _toolsRipgrepPathEditor.SetText(_prefs.ToolsRipgrepPath);
        _codeScriptToolsEditor.SetText(_prefs.CodeScriptTools);

        _webSearchBackendIdx = Math.Max(0, Array.FindIndex(WebSearchBackendTokens, t => string.Equals(t, _webSearch.SearchBackend, StringComparison.OrdinalIgnoreCase)));
        _webSearchSearxngEditor.SetText(_webSearch.SearxngUrl);
        _webSearchApiKeyEditor.SetText(string.Empty);

        _skillAddOpen = false;
        _skillScanVersion++;
        _skillCandidates.Clear();
        _skillCandidateChecked.Clear();
        if (_host is null)
        {
            ReloadSkillsSync();
        }
        else
        {
            _skillReloadVersion++;
            _skills.Clear();
            RebuildSkillMembershipCache();
            RefreshSkillSummaryTexts();
        }

        _mcpBusy = false;
        if (_host is null)
        {
            ApplyMcpListSnapshot(LoadMcpListSnapshot(DataDir, WorkspaceDir));
            EnsureMcpManager();
            RefreshMcpSnapshot();
            ClearMcpExpandedDetails();
        }
        else
        {
            _mcpReloadVersion++;
            _mcpServers.Clear();
            ClearMcpExpandedDetails();
        }

        CancelAllExtensionInstalls();
        _extensions.Clear();
        _extensionRaw.Clear();
        _extInstalledVersions = new Dictionary<string, string>(StringComparer.Ordinal);
        _extActionProblem = string.Empty;
        _extRepoProblem = string.Empty;
        _extRepoPackages.Clear();
        _extRepoCardIds.Clear();
        _extRepoBrowsing = false;
        _extRefreshing = false;
        _confirmDeleteExtIdx = -1;
        EnsurePluginRuntime();
        _extRepoUrlEditor.SetText(_prefs.ExtensionRepositoryUrl);
    }

    // ─── Commands: Tools ────────────────────────────────────────────────────
    [Command]
    private void SetToolsPermission(int idx)
    {
        _prefs = _prefs with { ToolsPermission = idx == 1 ? "all" : "workspace" };
        SavePreferences(string.Empty);
    }

    [Command]
    private void ToolsTextFieldsChanged()
    {
        _prefs = _prefs with
        {
            ToolsIgnoredDirectories = _toolsIgnoredDirsEditor.Text.ToString(),
            ToolsShellPath = _toolsShellPathEditor.Text.ToString().Trim(),
            ToolsRipgrepPath = _toolsRipgrepPathEditor.Text.ToString().Trim(),
            CodeScriptTools = _codeScriptToolsEditor.Text.ToString().Trim(),
        };
        SavePreferences(string.Empty);
    }

    [Command]
    private void SelectWebSearchBackend()
    {
        _webSearchBackendIdx = Math.Clamp(_selectStates[30].Selected, 0, WebSearchBackendTokens.Length - 1);
        _openDropdownId = 0;
        _webSearch = _webSearch with { SearchBackend = WebSearchBackendTokens[_webSearchBackendIdx] };
        _webSearchApiKeyEditor.SetText(string.Empty);
        SaveWebSearchNow(newApiKey: null);
    }

    [Command]
    private void ToggleWebAllowPrivateNet()
    {
        _webSearch = _webSearch with { AllowPrivateNetwork = !_webSearch.AllowPrivateNetwork };
        SaveWebSearchNow(newApiKey: null);
    }

    [Command]
    private async void SaveWebSearchConfig()
    {
        var backend = WebSearchBackendTokens[Math.Clamp(_webSearchBackendIdx, 0, WebSearchBackendTokens.Length - 1)];
        var showsKey = string.Equals(backend, "exa", StringComparison.Ordinal)
            || string.Equals(backend, "tavily", StringComparison.Ordinal)
            || string.Equals(backend, "deepseek", StringComparison.Ordinal)
            || string.Equals(backend, "brave", StringComparison.Ordinal);
        var showsUrl = string.Equals(backend, "searxng", StringComparison.Ordinal);
        var key = _webSearchApiKeyEditor.Text.ToString().Trim();
        var next = _webSearch with { SearchBackend = backend };
        if (showsUrl)
        {
            next = next with { SearxngUrl = _webSearchSearxngEditor.Text.ToString().Trim() };
        }

        if (!CanPersist)
        {
            _webSearch = next with { HasStoredApiKey = _webSearch.HasStoredApiKey || (showsKey && key.Length > 0) };
            _webSearchStatus = Loc.Instance["web.status.saved"];
            if (showsKey && key.Length > 0)
            {
                _webSearchApiKeyEditor.SetText(string.Empty);
            }

            RefreshWebSearchBackendUsabilityAsync();
            return;
        }

        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        var saveKey = showsKey && key.Length > 0 ? key : null;
        var res = await Task.Run(() => ForgeSettingsStore.SaveWebSearchSettings(settingsPath, dataDir, next, saveKey))
            .ConfigureAwait(true);
        if (res.Ok)
        {
            var hasKey = saveKey is not null ||
                         HasWebSecret(ForgeProviderConfigReader.ReadEncryptedSecrets(dataDir), ForgeSettingsStore.WebSearchSecretRef(backend));
            _webSearch = next with { HasStoredApiKey = hasKey };
            _webSearchStatus = Loc.Instance["web.status.saved"];
            if (saveKey is not null)
            {
                _webSearchApiKeyEditor.SetText(string.Empty);
            }

            RefreshWebSearchBackendUsabilityAsync();
        }
        else
        {
            _webSearchStatus = Loc.Instance["web.status.saveFailed"] + ": " + res.Message;
        }
    }

    private async void RefreshWebSearchBackendUsabilityAsync()
    {
        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        var settings = _webSearch;
        var version = ++_webSearchUsabilityVersion;
        var usable = await Task.Run(() => ComputeWebSearchBackendUsability(settingsPath, dataDir, settings))
            .ConfigureAwait(true);
        if (version == _webSearchUsabilityVersion)
        {
            _webSearchBackendUsable = usable;
            Invalidate();
        }
    }

    private static bool[] ComputeWebSearchBackendUsability(string settingsPath, string dataDir, ForgeWebSearchSettings settings)
    {
        var usable = new bool[WebSearchBackendTokens.Length];
        usable[1] = true;
        var secrets = string.IsNullOrWhiteSpace(dataDir) ? null : ForgeProviderConfigReader.ReadEncryptedSecrets(dataDir);
        usable[2] = HasWebSecret(secrets, "web.tavily.apiKey");
        usable[4] = HasWebSecret(secrets, "web.brave.apiKey");
        var deepseek = HasWebSecret(secrets, "web.deepseek.apiKey");
        if (!deepseek && !string.IsNullOrWhiteSpace(settingsPath))
        {
            var providers = ForgeProviderConfigReader.Load(settingsPath, dataDir);
            foreach (var model in providers.Models)
            {
                if (IsDeepSeekModelProvider(model) && !string.IsNullOrWhiteSpace(model.ApiKey))
                {
                    deepseek = true;
                    break;
                }
            }
        }

        usable[3] = deepseek;
        var searxUrl = (settings.SearxngUrl ?? string.Empty).Trim();
        usable[5] = Uri.TryCreate(searxUrl, UriKind.Absolute, out var searxUri) && searxUri.Scheme is "http" or "https";
        return usable;
    }

    private static bool HasWebSecret(Dictionary<string, string>? secrets, string reference) =>
        secrets is not null && secrets.TryGetValue(reference, out var value) && !string.IsNullOrWhiteSpace(value);

    private static bool IsDeepSeekModelProvider(ForgeConfiguredModel model) =>
        Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("deepseek.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".deepseek.com", StringComparison.OrdinalIgnoreCase));

    [Command]
    private async void TestWebSearch()
    {
        var backendToken = WebSearchBackendTokens[Math.Clamp(_webSearchBackendIdx, 0, WebSearchBackendTokens.Length - 1)];
        if (backendToken.Length == 0)
        {
            _webSearchStatus = Loc.Instance["web.status.notConfigured"];
            return;
        }

        var url = _webSearchSearxngEditor.Text.ToString().Trim();
        var newKey = _webSearchApiKeyEditor.Text.ToString().Trim();
        var storedKey = newKey;
        if (storedKey.Length == 0 && !string.IsNullOrWhiteSpace(DataDir))
        {
            var secrets = ForgeProviderConfigReader.ReadEncryptedSecrets(DataDir);
            var secretRef = ForgeSettingsStore.WebSearchSecretRef(backendToken);
            if (secretRef.Length > 0 && secrets.TryGetValue(secretRef, out var stored))
            {
                storedKey = stored;
            }
        }

        if (backendToken == "deepseek" && storedKey.Length == 0)
        {
            var providers = ForgeProviderConfigReader.Load(SettingsPath, DataDir);
            foreach (var model in providers.Models)
            {
                if (IsDeepSeekModelProvider(model) && !string.IsNullOrWhiteSpace(model.ApiKey))
                {
                    storedKey = model.ApiKey;
                    break;
                }
            }
        }

        Forge.Core.Tools.Web.IWebSearchBackend? backend = null;
        using var http = ForgeNetworkRuntime.CreateMetadataClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        switch (backendToken)
        {
            case "exa":
                backend = new Forge.Core.Tools.Web.ExaSearchBackend(http, storedKey.Length > 0 ? storedKey : null);
                break;
            case "tavily" when storedKey.Length > 0:
                backend = new Forge.Core.Tools.Web.TavilySearchBackend(http, storedKey);
                break;
            case "deepseek" when storedKey.Length > 0:
                backend = new Forge.Core.Tools.Web.DeepSeekSearchBackend(http, storedKey);
                break;
            case "brave" when storedKey.Length > 0:
                backend = new Forge.Core.Tools.Web.BraveSearchBackend(http, storedKey);
                break;
            case "searxng" when Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https":
                backend = new Forge.Core.Tools.Web.SearxngSearchBackend(http, url);
                break;
        }

        if (backend is null)
        {
            _webSearchStatus = Loc.Instance["web.status.notConfigured"];
            return;
        }

        _webSearchStatus = Loc.Instance["web.status.testing"];
        try
        {
            var results = await backend.SearchAsync("forge", 1, CancellationToken.None).ConfigureAwait(true);
            _webSearchStatus = Loc.Instance["web.status.testOk"] + ": " + results.Count.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _webSearchStatus = Loc.Instance["web.status.testFailed"] + ": " + ex.Message;
        }
    }

    private void SaveWebSearchNow(string? newApiKey)
    {
        if (!CanPersist)
        {
            _webSearchStatus = Loc.Instance["web.status.saved"];
            return;
        }

        var res = ForgeSettingsStore.SaveWebSearchSettings(SettingsPath, DataDir, _webSearch, newApiKey);
        if (res.Ok)
        {
            _webSearchStatus = Loc.Instance["web.status.saved"];
            return;
        }

        _webSearchStatus = Loc.Instance["web.status.saveFailed"] + ": " + res.Message;
        _webSearch = ForgeSettingsStore.LoadWebSearchSettings(SettingsPath, DataDir);
        _webSearchBackendIdx = Math.Max(0, Array.FindIndex(WebSearchBackendTokens, t => string.Equals(t, _webSearch.SearchBackend, StringComparison.OrdinalIgnoreCase)));
        _webSearchSearxngEditor.SetText(_webSearch.SearxngUrl);
    }

    [Command]
    private void ToggleBuiltInTool(int catalogIdx)
    {
        if (catalogIdx < 0 || catalogIdx >= BuiltInToolCatalog.Length)
        {
            return;
        }

        var def = BuiltInToolCatalog[catalogIdx];
        if (!def.CanDisable)
        {
            return;
        }

        var name = def.Name;
        var disabled = (_prefs.ToolsDisabled ?? []).ToList();
        if (def.Name == "extension")
        {
            // The stored switch is the synthetic "extension" name for the built-in extension tools group.
        }

        var existingIdx = disabled.FindIndex(t => string.Equals(t, name, StringComparison.Ordinal));
        if (existingIdx >= 0)
        {
            disabled.RemoveAt(existingIdx);
        }
        else
        {
            disabled.Add(name);
        }

        _prefs = _prefs with { ToolsDisabled = [.. disabled] };
        SavePreferences(string.Empty);
    }

    // ─── Commands: Skills ───────────────────────────────────────────────────
    private void RefreshSkillCollections()
    {
        var keys = new List<string>(CoreSkillCollectionKeys);
        var labels = new List<string>(CoreSkillCollectionLabels.Value);
        for (var i = 0; i < _skillAgentNames.Count; i++)
        {
            var label = _skillAgentNames[i];
            if (label.Length == 0 || keys.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            keys.Add(label);
            labels.Add(label);
        }

        foreach (var entry in _prefs.SkillSets ?? [])
        {
            var sep = entry.IndexOf('|', StringComparison.Ordinal);
            var key = UnescapeSkillTableText((sep < 0 ? entry : entry[..sep]).Trim());
            if (key.Length == 0 || keys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            keys.Add(key);
            labels.Add(key);
        }

        _skillCollectionKeys = [.. keys];
        _skillCollectionLabels = [.. labels];
    }

    private void ReloadSkills()
    {
        if (_host is null)
        {
            ReloadSkillsSync();
            return;
        }

        _ = ReloadSkillsAsync();
    }

    private Task ReloadSkillsForMutationAsync()
    {
        if (_host is null)
        {
            ReloadSkillsSync();
            return Task.CompletedTask;
        }

        return ReloadSkillsAsync();
    }

    private void ApplyDiscoveredSkills(List<ForgeSkillItem> discovered)
    {
        RefreshSkillCollections();
        _skills.Clear();
        _skills.AddRange(discovered);
        _skillCollectionChipStates.Clear();
        RebuildSkillMembershipCache();
        RefreshSkillSummaryTexts();
    }

    private void RefreshSkillSummaryTexts()
    {
        var enabled = 0;
        var project = 0;
        var global = 0;
        var builtIn = 0;
        for (var i = 0; i < _skills.Count; i++)
        {
            var sk = _skills[i];
            if (IsSkillEnabled(sk))
            {
                enabled++;
            }

            if (string.Equals(sk.Scope, "project", StringComparison.Ordinal))
            {
                project++;
            }
            else if (string.Equals(sk.Scope, "global", StringComparison.Ordinal))
            {
                global++;
            }
            else if (string.Equals(sk.Scope, "builtin", StringComparison.Ordinal))
            {
                builtIn++;
            }
        }

        var imports = _prefs.SkillImports?.Length ?? 0;
        _skillSummaryText = string.Format(
            Loc.Instance["skills.summary"],
            TextFormat.Number(_skills.Count),
            TextFormat.Number(enabled),
            TextFormat.Number(imports));
        _skillSourcesText = string.Format(
            Loc.Instance["skills.sources"],
            TextFormat.Number(project),
            TextFormat.Number(imports),
            TextFormat.Number(global),
            TextFormat.Number(builtIn)) + " · " + Loc.Instance["skills.sourcesReadOnly"];
    }

    private int SkillAddSelectedCount()
    {
        var selected = 0;
        for (var i = 0; i < _skillCandidates.Count && i < _skillCandidateChecked.Count; i++)
        {
            if (_skillCandidateChecked[i] && string.Equals(_skillCandidates[i].State, "addable", StringComparison.Ordinal))
            {
                selected++;
            }
        }

        return selected;
    }

    private void UpdateSkillAddConfirmText()
    {
        _skillAddConfirmText = string.Format(
            Loc.Instance["skills.add.confirmCount"],
            TextFormat.Number(SkillAddSelectedCount()));
    }

    private void ResetSkillAddState()
    {
        _skillAddOpen = false;
        _skillScanVersion++;
        _skillCandidates.Clear();
        _skillCandidateChecked.Clear();
        _skillAddConfirmText = string.Empty;
    }

    private string ExtensionInstalledText(string version)
    {
        if (!_extRepoInstalledTexts.TryGetValue(version, out var text))
        {
            text = string.Format(Loc.Instance["extensions.settings.repositoryInstalled"], version);
            _extRepoInstalledTexts[version] = text;
        }

        return text;
    }

    private void RefreshLocalizedSettingsCaches()
    {
        _extUnavailable = _extUnavailableLoc.Resolve();
        _extRepoInstalledTexts.Clear();
        for (var i = 0; i < _extensions.Count && i < _extensionRaw.Count; i++)
        {
            var raw = _extensionRaw[i];
            _extensions[i] = _extensions[i] with
            {
                Error = ExtensionProblemText(raw.Problem),
                ToolsText = ExtensionToolsText(raw.ToolNames),
            };
        }

        foreach (var entry in _extProgressValues)
        {
            _extProgressTexts[entry.Key] = ExtensionProgressText(entry.Value.Received, entry.Value.Total);
        }
        RefreshNetworkLoadProblemText();
        ValidateNetworkInputs();
        RefreshProjectDirectoryState();
        RefreshAutomationLocalizedCaches();
        RefreshUpdatesLocalizedCache();
        if (_lastEnvironmentReport is not null)
        {
            ApplyEnvironmentReport(_lastEnvironmentReport);
        }
        else if (_prerequisiteService is not null)
        {
            ReloadEnvironmentDependencies();
        }

        RefreshEnvironmentLocalizedPaths();
        RebuildToolsInventoryText();
        if (_capturingKeymapActionId is not null && _keymapConflictText.Length > 0)
        {
            var conflict = FindKeymapConflict(_capturingKeymapActionId, _keymapCapturedGesture);
            _keymapConflictText = conflict is null ? string.Empty : string.Format(Loc.Instance["keymap.conflict"], conflict);
        }
        RefreshAcpLocalizedCaches();
        RefreshMcpTargetTexts();
        RefreshLanguageLabels();
        RefreshCatalogStatusFromDisk();
        RefreshProviderProblemFromStore();
        RecalculateProviderModelStats();
        RebuildAgentRows();
        if (_modelPickerFor != -1)
        {
            RefreshOpenPickerEffort();
            _modelPickerStatus = string.Empty;
        }

        if (_speechMicrophoneTokens.Length > 0 && _speechMicrophoneTokens[0].Length == 0)
        {
            _speechMicrophoneLabels[0] = Loc.Instance["speech.settings.microphone.system"];
        }

        UpdateEffectiveFontTexts();
        UpdateFontPickerHint();
        RefreshKeymapDisplayCache();
        _paletteLimitHint = string.Format(Loc.Instance["palette.settings.limitHint"], 10, 500);
        SetSpeechProblem(_speechProblemRaw);
        RefreshSkillCollections();
        RefreshSkillSummaryTexts();
        if (_skillAddOpen)
        {
            UpdateSkillAddConfirmText();
        }

        RefreshVerificationTexts();
        if (_mcpManager is not null)
        {
            RefreshMcpSnapshot();
        }
    }

    private void RebuildToolsInventoryText()
    {
        _toolsInventoryText = !_hasInventoryCounts
            ? string.Empty
            : string.Format(
                Loc.Instance["settings.tools.inventory"],
                TextFormat.Number(_inventoryPluginCount),
                TextFormat.Number(_inventoryToolCount),
                TextFormat.Number(_inventoryCommandCount));
    }

    private void ReloadSkillsSync()
    {
        var version = ++_skillReloadVersion;
        var discovered = ForgeSettingsStore.DiscoverSkills(DataDir, WorkspaceDir, _prefs.SkillImports);
        var agents = ForgeSettingsStore.LoadPromptAgentNames(DataDir, WorkspaceDir);
        if (version != _skillReloadVersion)
        {
            return;
        }

        _skillAgentNames.Clear();
        _skillAgentNames.AddRange(agents);
        ApplyDiscoveredSkills(discovered);
    }

    private async Task ReloadSkillsAsync()
    {
        var version = ++_skillReloadVersion;
        var dataDir = DataDir;
        var workspace = WorkspaceDir;
        var imports = _prefs.SkillImports;
        var loaded = await Task.Run(() => (
            Skills: ForgeSettingsStore.DiscoverSkills(dataDir, workspace, imports),
            Agents: ForgeSettingsStore.LoadPromptAgentNames(dataDir, workspace))).ConfigureAwait(true);
        if (version != _skillReloadVersion)
        {
            return;
        }

        _skillAgentNames.Clear();
        _skillAgentNames.AddRange(loaded.Agents);
        ApplyDiscoveredSkills(loaded.Skills);
    }

    private void RebuildSkillMembershipCache()
    {
        const int maxColumns = 16;
        var colCount = Math.Min(_skillCollectionKeys.Length, maxColumns);
        if (_skillMembershipCache.Length < _skills.Count * maxColumns)
        {
            _skillMembershipCache = new bool[_skills.Count * maxColumns];
        }
        else
        {
            Array.Clear(_skillMembershipCache);
        }

        for (var c = 0; c < colCount; c++)
        {
            var colKey = _skillCollectionKeys[c];
            var members = EffectiveSkillCollection(colKey);
            for (var i = 0; i < _skills.Count; i++)
            {
                var skill = _skills[i];
                for (var m = 0; m < members.Count; m++)
                {
                    if (string.Equals(members[m], skill.Id, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(members[m], skill.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        _skillMembershipCache[(i * maxColumns) + c] = true;
                        break;
                    }
                }
            }
        }
    }

    private bool IsSkillInCollectionCached(int skillIdx, int colIdx)
    {
        var offset = (skillIdx * 16) + colIdx;
        return offset >= 0 && offset < _skillMembershipCache.Length && _skillMembershipCache[offset];
    }

    [Command]
    private async void RequestAddSkillFolder()
    {
        var start = !string.IsNullOrWhiteSpace(WorkspaceDir) && Directory.Exists(WorkspaceDir)
            ? WorkspaceDir
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var answer = await ShowFileDialog(new FileDialog { Kind = FileDialogKind.Folder, Location = start });
        var picked = string.Empty;
        foreach (var path in answer.Paths)
        {
            picked = path;
            break;
        }

        if (picked.Length == 0)
        {
            return;
        }

        _skillAddFolder = picked;
        var scanVersion = ++_skillScanVersion;
        var workspace = WorkspaceDir;
        var imports = _prefs.SkillImports;
        var existing = _skills.ToArray();
        _skillCandidates.Clear();
        _skillCandidateChecked.Clear();
        var scanned = await Task.Run(() => ForgeSettingsStore.ScanSkillAddCandidates(picked, workspace, imports, existing)).ConfigureAwait(true);
        if (scanVersion != _skillScanVersion)
        {
            return;
        }

        _skillCandidates.AddRange(scanned);
        for (var i = 0; i < _skillCandidates.Count; i++)
        {
            _skillCandidateChecked.Add(string.Equals(_skillCandidates[i].State, "addable", StringComparison.Ordinal));
        }

        _skillAddOpen = true;
        UpdateSkillAddConfirmText();
        TryOpenSkillsAddWindow();
    }

    [Command]
    private void CancelAddSkillFolder()
    {
        ResetSkillAddState();
    }

    [Command]
    private void ToggleSkillCandidate(int idx)
    {
        if (idx < 0 || idx >= _skillCandidateChecked.Count || !string.Equals(_skillCandidates[idx].State, "addable", StringComparison.Ordinal))
        {
            return;
        }

        _skillCandidateChecked[idx] = !_skillCandidateChecked[idx];
        UpdateSkillAddConfirmText();
    }

    [Command]
    private async void ConfirmAddSkillFolder()
    {
        var added = 0;
        var list = (_prefs.SkillImports ?? []).ToList();
        for (var i = 0; i < _skillCandidates.Count && i < _skillCandidateChecked.Count; i++)
        {
            if (!_skillCandidateChecked[i] || !string.Equals(_skillCandidates[i].State, "addable", StringComparison.Ordinal))
            {
                continue;
            }

            var entry = _skillCandidates[i].Entry;
            if (!list.Contains(entry, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(entry);
                added++;
            }
        }

        if (added > 0)
        {
            _prefs = _prefs with { SkillImports = ForgeSettingsStoreNormalizeImports(list) };
            SavePreferences(string.Empty);
        }

        _skillAddOpen = false;
        _skillCandidates.Clear();
        _skillCandidateChecked.Clear();
        _skillAddConfirmText = string.Empty;
        await ReloadSkillsForMutationAsync().ConfigureAwait(true);
    }

    private static string[] ForgeSettingsStoreNormalizeImports(IEnumerable<string> entries)
    {
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var text = entry?.Trim() ?? string.Empty;
            if (text.Length > 0)
            {
                set.Add(text);
            }
        }

        return [.. set];
    }

    [Command]
    private async void RemoveSkillImport(int skillIdx)
    {
        if (skillIdx < 0 || skillIdx >= _skills.Count)
        {
            return;
        }

        var target = _skills[skillIdx];
        var removeEntry = target.ImportEntry ?? ForgeSettingsStore.StoreSkillImportPath(target.FolderPath, WorkspaceDir);
        var list = (_prefs.SkillImports ?? []).Where(p => !string.Equals(p, removeEntry, StringComparison.OrdinalIgnoreCase)).ToArray();
        _prefs = _prefs with { SkillImports = list };
        SavePreferences(string.Empty);
        await ReloadSkillsForMutationAsync().ConfigureAwait(true);
    }

    [Command]
    private void RevealSkillFolder(int skillIdx)
    {
        if (skillIdx < 0 || skillIdx >= _skills.Count)
        {
            return;
        }

        var res = ForgeBackendService.RevealInExplorer(_skills[skillIdx].FolderPath);
        if (!res.Ok)
        {
            Forge.Logging.ForgeLog.Warn("settings", "revealing the skill folder failed: " + res.Message);
        }
    }

    [Command]
    private void OpenSkillFile(int skillIdx)
    {
        if (skillIdx < 0 || skillIdx >= _skills.Count)
        {
            return;
        }

        var path = _skills[skillIdx].FilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (_host is IForgeSettingsShellHost shell && shell.OpenInEditor(path))
        {
            Window.RequestClose();
            return;
        }

        Forge.Logging.ForgeLog.Warn("settings", "opening the skill file failed: " + path);
    }

    [Command]
    private void ToggleSkillEnabled(int skillIdx)
    {
        if (skillIdx < 0 || skillIdx >= _skills.Count)
        {
            return;
        }

        var skill = _skills[skillIdx];
        var disabled = (_prefs.SkillsDisabled ?? []).ToList();
        var idx = disabled.FindIndex(s => string.Equals(s, skill.Id, StringComparison.Ordinal) || string.Equals(s, skill.Name, StringComparison.Ordinal));
        if (idx >= 0)
        {
            disabled.RemoveAll(s => string.Equals(s, skill.Id, StringComparison.Ordinal) || string.Equals(s, skill.Name, StringComparison.Ordinal));
        }
        else
        {
            disabled.Add(skill.Id);
        }

        _prefs = _prefs with { SkillsDisabled = [.. disabled] };
        RebuildSkillMembershipCache();
        RefreshSkillSummaryTexts();
        SavePreferences(string.Empty);
    }

    private List<string>? GetSkillSetValues(string key)
    {
        foreach (var entry in _prefs.SkillSets ?? [])
        {
            var sep = entry.IndexOf('|', StringComparison.Ordinal);
            var entryKey = UnescapeSkillTableText((sep < 0 ? entry : entry[..sep]).Trim());
            if (string.Equals(entryKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return sep < 0
                    ? []
                    : entry[(sep + 1)..]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(UnescapeSkillTableText)
                        .ToList();
            }
        }

        return null;
    }

    private List<string> DefaultSkillCollection(string colKey)
    {
        if (colKey is "regular" or "main")
        {
            var ids = new List<string>();
            for (var i = 0; i < _skills.Count; i++)
            {
                if (_skills[i].IsEffective && IsSkillEnabled(_skills[i]))
                {
                    ids.Add(_skills[i].Id);
                }
            }

            return ids;
        }

        return string.Equals(colKey, Loc.Instance["providers.agents.worker"], StringComparison.OrdinalIgnoreCase)
            ? ["codemode", "csharp-file-apps"]
            : [];
    }

    private List<string> EffectiveSkillCollection(string colKey) =>
        GetSkillSetValues(colKey) ?? DefaultSkillCollection(colKey);

    private static bool SameSkillMembership(List<string> left, List<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        var a = new HashSet<string>(left, StringComparer.OrdinalIgnoreCase);
        var b = new HashSet<string>(right, StringComparer.OrdinalIgnoreCase);
        return a.SetEquals(b);
    }

    private static string EscapeSkillTableText(string text) =>
        text.Replace("%", "%25", StringComparison.Ordinal)
            .Replace("|", "%7C", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal);

    private static string UnescapeSkillTableText(string text) =>
        text.Replace("%2C", ",", StringComparison.Ordinal)
            .Replace("%7C", "|", StringComparison.Ordinal)
            .Replace("%25", "%", StringComparison.Ordinal);

    private void SyncSkillCollectionChips(int skillIndex, ChipState state)
    {
        var same = true;
        var expected = 0;
        for (var c = 0; c < _skillCollectionKeys.Length && c < _skillCollectionLabels.Length && c < 16; c++)
        {
            if (!IsSkillInCollectionCached(skillIndex, c))
            {
                continue;
            }

            if (expected >= state.Chips.Count ||
                !string.Equals(state.Chips[expected], _skillCollectionLabels[c], StringComparison.OrdinalIgnoreCase))
            {
                same = false;
                break;
            }

            expected++;
        }

        if (same && expected == state.Chips.Count)
        {
            return;
        }

        state.Chips.Clear();
        for (var c = 0; c < _skillCollectionKeys.Length && c < _skillCollectionLabels.Length && c < 16; c++)
        {
            if (IsSkillInCollectionCached(skillIndex, c))
            {
                state.Chips.Add(_skillCollectionLabels[c]);
            }
        }
    }

    [Command]
    private void SkillCollectionsChanged(int skillIndex)
    {
        if (skillIndex < 0 || skillIndex >= _skills.Count ||
            !_skillCollectionChipStates.TryGetValue(skillIndex, out var state) ||
            !_skills[skillIndex].IsEffective)
        {
            return;
        }

        for (var c = 0; c < _skillCollectionKeys.Length && c < _skillCollectionLabels.Length && c < 16; c++)
        {
            var label = _skillCollectionLabels[c];
            var selected = false;
            for (var chip = 0; chip < state.Chips.Count; chip++)
            {
                if (string.Equals(state.Chips[chip], label, StringComparison.OrdinalIgnoreCase))
                {
                    selected = true;
                    break;
                }
            }

            if (selected != IsSkillInCollectionCached(skillIndex, c))
            {
                ToggleSkillCollectionMembership((skillIndex * 16) + c);
            }
        }
    }

    private void ToggleSkillCollectionMembership(int packedIdx)
    {
        var skillIdx = packedIdx / 16;
        var colIdx = packedIdx % 16;
        if (skillIdx < 0 || skillIdx >= _skills.Count || colIdx < 0 || colIdx >= _skillCollectionKeys.Length)
        {
            return;
        }

        var skill = _skills[skillIdx];
        if (!skill.IsEffective)
        {
            return;
        }

        var colKey = _skillCollectionKeys[colIdx];
        var members = new List<string>(EffectiveSkillCollection(colKey));
        var mIdx = members.FindIndex(m =>
            string.Equals(m, skill.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m, skill.Name, StringComparison.OrdinalIgnoreCase));
        if (mIdx >= 0)
        {
            members.RemoveAll(m =>
                string.Equals(m, skill.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m, skill.Name, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            members.Add(skill.Id);
        }

        var sets = (_prefs.SkillSets ?? []).ToList();
        var existingIdx = sets.FindIndex(e =>
        {
            var sep = e.IndexOf('|', StringComparison.Ordinal);
            return string.Equals(UnescapeSkillTableText((sep < 0 ? e : e[..sep]).Trim()), colKey, StringComparison.OrdinalIgnoreCase);
        });
        if (SameSkillMembership(members, DefaultSkillCollection(colKey)))
        {
            if (existingIdx >= 0)
            {
                sets.RemoveAt(existingIdx);
            }
        }
        else
        {
            var updatedEntry = EscapeSkillTableText(colKey) + "|" + string.Join(',', members.Select(EscapeSkillTableText));
            if (existingIdx >= 0)
            {
                sets[existingIdx] = updatedEntry;
            }
            else
            {
                sets.Add(updatedEntry);
            }
        }

        _prefs = _prefs with { SkillSets = [.. sets] };
        RebuildSkillMembershipCache();
        SavePreferences(string.Empty);
    }

    // ─── Commands: MCP ──────────────────────────────────────────────────────
    private void DisposeMcpRuntime()
    {
        var manager = _mcpManager;
        var http = _mcpHttp;
        var owned = _ownsMcpManager;
        _mcpManager = null;
        _mcpHttp = null;
        _ownsMcpManager = false;
        if (manager is not null)
        {
            manager.StateChanged -= OnMcpManagerStateChanged;
            manager.ToolsChanged -= OnMcpManagerToolsChanged;
            manager.ResourcesChanged -= OnMcpManagerResourcesChanged;
            manager.ResourceUpdated -= OnMcpManagerResourceUpdated;
            if (owned)
            {
                try
                {
                    Task.Run(async () => await manager.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Forge.Logging.ForgeLog.Warn("settings", "disposing the MCP manager failed: " + ex.Message, ex);
                }
            }
        }

        http?.Dispose();
    }

    private void AttachMcpManager(McpServerManager manager, bool owned)
    {
        manager.StateChanged += OnMcpManagerStateChanged;
        manager.ToolsChanged += OnMcpManagerToolsChanged;
        manager.ResourcesChanged += OnMcpManagerResourcesChanged;
        manager.ResourceUpdated += OnMcpManagerResourceUpdated;
        _mcpManager = manager;
        _ownsMcpManager = owned;
    }

    private void EnsureMcpManager()
    {
        if (_mcpManager is not null)
        {
            return;
        }

        if (_sharedRuntime is not null && _sharedRuntime.TryGetMcpManager(out var shared))
        {
            AttachMcpManager(shared, owned: false);
            return;
        }

        McpConfig config;
        try
        {
            config = McpConfigLoader.Load(string.IsNullOrWhiteSpace(WorkspaceDir) ? null : WorkspaceDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _mcpFileDiagnostics.Add("mcp.json: " + ex.Message);
            config = McpConfig.Empty;
        }

        var runtimeManager = _sharedRuntime?.GetOrCreateMcpManager(config, WorkspaceDir);
        if (runtimeManager is not null)
        {
            AttachMcpManager(runtimeManager, owned: false);
            return;
        }

        CreateMcpManager(config);
    }

    private async Task EnsureMcpManagerAsync()
    {
        if (_mcpManager is not null)
        {
            return;
        }

        if (_sharedRuntime is not null && _sharedRuntime.TryGetMcpManager(out var shared))
        {
            AttachMcpManager(shared, owned: false);
            return;
        }

        var workspace = WorkspaceDir;
        var loaded = await Task.Run(() =>
        {
            try
            {
                return (Config: McpConfigLoader.Load(string.IsNullOrWhiteSpace(workspace) ? null : workspace), Error: (string?)null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return (Config: McpConfig.Empty, Error: ex.Message);
            }
        }).ConfigureAwait(true);
        if (_mcpManager is not null)
        {
            return;
        }

        if (loaded.Error is not null)
        {
            _mcpFileDiagnostics.Add("mcp.json: " + loaded.Error);
        }

        var runtimeManager = _sharedRuntime?.GetOrCreateMcpManager(loaded.Config, workspace);
        if (runtimeManager is not null)
        {
            AttachMcpManager(runtimeManager, owned: false);
            return;
        }

        CreateMcpManager(loaded.Config);
    }

    private void CreateMcpManager(McpConfig config)
    {
        _mcpHttp = new HttpClient(
            ForgeNetworkRuntime.Stack.CreateHandler(new NetworkHandlerOptions
            {
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            }),
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        var workspace = string.IsNullOrWhiteSpace(WorkspaceDir) ? null : WorkspaceDir;
        var tokenStore = string.IsNullOrWhiteSpace(DataDir) ? null : new ForgeMcpTokenStore(DataDir);
        var oauthUi = new ForgeMcpOAuthUi();
        var manager = new McpServerManager(config, () => new McpServerManagerOptions
        {
            HttpClient = _mcpHttp,
            TokenStore = tokenStore,
            OAuthUi = oauthUi,
            DefaultWorkingDirectory = workspace,
            RequestTimeout = TimeSpan.FromSeconds(_prefs.McpRequestTimeoutSeconds),
            InitialReconnectDelay = TimeSpan.FromSeconds(_prefs.McpReconnectInitialDelaySeconds),
            StderrCapacityChars = McpServerManagerOptions.StderrCapacityForLines(_prefs.McpStderrTailLines),
            Roots = ForgeAppRuntime.McpRootsFor(workspace),
        });
        AttachMcpManager(manager, owned: true);
    }

    private void OnMcpManagerStateChanged(McpServerState state) => Post(McpManagerStateChangedCommand);

    private void OnMcpManagerToolsChanged() => Post(McpManagerToolsChangedCommand);

    private void OnMcpManagerResourcesChanged(string serverName)
    {
        lock (_mcpEventLock)
        {
            _mcpPendingEventServer = serverName;
        }

        Post(McpManagerResourcesChangedCommand);
    }

    private void OnMcpManagerResourceUpdated(string serverName, McpResourceUpdated update)
    {
        lock (_mcpEventLock)
        {
            _mcpPendingEventServer = serverName;
            _mcpPendingResourceUri = update.Uri;
        }

        Post(McpManagerResourceUpdatedCommand);
    }

    private string[] ExpandedMcpNames()
    {
        var names = new string[_mcpExpanded.Count];
        var index = 0;
        foreach (var name in _mcpExpanded.Keys)
        {
            names[index++] = name;
        }

        return names;
    }

    [Command]
    private async void McpManagerStateChanged()
    {
        if (_mcpManager is null)
        {
            return;
        }

        RefreshMcpSnapshot();
        var names = ExpandedMcpNames();
        for (var i = 0; i < names.Length; i++)
        {
            if (_mcpExpanded.ContainsKey(names[i]))
            {
                await LoadMcpExpandedDetailsAsync(names[i]).ConfigureAwait(true);
            }
        }
    }

    [Command]
    private async void McpManagerToolsChanged()
    {
        if (_mcpManager is null)
        {
            return;
        }

        var names = ExpandedMcpNames();
        for (var i = 0; i < names.Length; i++)
        {
            if (_mcpExpanded.ContainsKey(names[i]))
            {
                await LoadMcpExpandedToolsAsync(names[i], refresh: false).ConfigureAwait(true);
            }
        }
    }

    [Command]
    private async void McpManagerResourcesChanged()
    {
        string serverName;
        lock (_mcpEventLock)
        {
            serverName = _mcpPendingEventServer;
        }

        if (_mcpManager is not null && _mcpExpanded.ContainsKey(serverName))
        {
            await LoadMcpExpandedResourcesAsync(serverName, userAction: false).ConfigureAwait(true);
        }
    }

    [Command]
    private async void McpManagerResourceUpdated()
    {
        string serverName;
        string uri;
        lock (_mcpEventLock)
        {
            serverName = _mcpPendingEventServer;
            uri = _mcpPendingResourceUri;
        }

        if (_mcpManager is null || !_mcpExpanded.TryGetValue(serverName, out var state))
        {
            return;
        }

        state.ResourceUpdatedText = string.Format(Loc.Instance["settings.mcp.resource.updated"], uri);
        await LoadMcpExpandedResourcesAsync(serverName, userAction: false).ConfigureAwait(true);
    }

    private string McpStatusLabelOf(string name, McpServerState? state)
    {
        var tag = Loc.Instance.Language.Tag;
        if (!string.Equals(_mcpStatusLabelsLanguage, tag, StringComparison.Ordinal))
        {
            _mcpStatusLabelsLanguage = tag;
            _mcpStatusLabels.Clear();
            foreach (var expanded in _mcpExpanded.Values)
            {
                expanded.ToolsTruncatedText = string.Empty;
            }
        }

        if (_mcpStatusLabels.TryGetValue(name, out var cached))
        {
            return cached;
        }

        var label = state is { Status: McpServerStatus.Ready }
            ? (state.ReadyAt is { } readyAt
                ? string.Format(Loc.Instance["settings.mcp.row.readyAt"], TextFormat.Clock(readyAt))
                : Loc.Instance["settings.mcp.row.ready"])
            : state is { Status: McpServerStatus.Starting }
                ? Loc.Instance["settings.mcp.row.starting"]
                : state is { Status: McpServerStatus.Failed }
                    ? Loc.Instance["settings.mcp.row.failed"]
                    : Loc.Instance["settings.mcp.row.stopped"];
        _mcpStatusLabels[name] = label;
        return label;
    }

    private void RefreshMcpSnapshot()
    {
        _mcpStates.Clear();
        _mcpStatusLabels.Clear();
        _mcpDiagnostics.Clear();
        foreach (var line in _mcpFileDiagnostics)
        {
            _mcpDiagnostics.Add(line);
        }

        if (_mcpManager is null)
        {
            return;
        }

        foreach (var state in _mcpManager.States)
        {
            _mcpStates[state.Name] = state;
        }

        try
        {
            _mcpToolNames.Clear();
            _mcpToolServers.Clear();
            _mcpToolDetails.Clear();
            var mcpTools = new List<(string Name, string Server)>();
            foreach (var tool in _mcpManager.Tools)
            {
                mcpTools.Add((tool.ExposedName, tool.ServerName));
            }

            mcpTools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
            foreach (var (toolName, serverName) in mcpTools)
            {
                _mcpToolNames.Add(toolName);
                _mcpToolServers.Add(serverName);
                _mcpToolDetails.Add(serverName + " · " + Loc.Instance["settings.tools.followsSource"]);
            }

            var fromFiles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var server in _mcpServers)
            {
                fromFiles.Add(server.Name);
            }

            foreach (var config in _mcpManager.ConfiguredServers())
            {
                if (!fromFiles.Contains(config.Name))
                {
                    _mcpDiagnostics.Add(string.Format(
                        Loc.Instance["settings.mcp.diag.keptServer"],
                        config.Name,
                        config.Source ?? string.Empty));
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            Forge.Logging.ForgeLog.Warn("mcp", "reading MCP server state failed: " + ex.Message, ex);
        }
    }

    private sealed record McpListSnapshot(
        List<ForgeMcpServerItem> Servers,
        string GlobalPath,
        string ProjectPath,
        string GlobalTargetText,
        string ProjectTargetText,
        bool HasProjectTarget,
        List<string> GlobalNames,
        List<string> ProjectNames,
        List<string> FileDiagnostics);

    private static McpListSnapshot LoadMcpListSnapshot(string dataDir, string? workspaceDir)
    {
        var servers = ForgeSettingsStore.LoadMcpServers(dataDir, workspaceDir);
        var globalPath = McpConfigLoader.GlobalPath;
        var hasProject = !string.IsNullOrWhiteSpace(workspaceDir);
        var projectPath = hasProject ? McpConfigLoader.ProjectPath(workspaceDir!) : string.Empty;
        var globalNames = new List<string>();
        var projectNames = new List<string>();
        var diagnostics = new List<string>();
        ReadMcpFileInfo(globalPath, globalNames, diagnostics);
        if (hasProject)
        {
            ReadMcpFileInfo(projectPath, projectNames, diagnostics);
        }

        return new McpListSnapshot(
            servers,
            globalPath,
            hasProject ? projectPath : string.Empty,
            FormatMcpTargetText(globalPath, isProject: false),
            hasProject ? FormatMcpTargetText(projectPath, isProject: true) : string.Empty,
            hasProject,
            globalNames,
            projectNames,
            diagnostics);
    }

    private static string FormatMcpTargetText(string path, bool isProject) => string.Format(
        Loc.Instance["settings.mcp.editor.target.line"],
        Loc.Instance[isProject ? "settings.mcp.editor.target.project" : "settings.mcp.editor.target.global"],
        path);

    private void RefreshMcpTargetTexts()
    {
        _mcpGlobalTargetText = _mcpGlobalPath.Length > 0 ? FormatMcpTargetText(_mcpGlobalPath, isProject: false) : string.Empty;
        _mcpProjectTargetText = _mcpHasProjectTarget && _mcpProjectPath.Length > 0 ? FormatMcpTargetText(_mcpProjectPath, isProject: true) : string.Empty;
    }

    private static void ReadMcpFileInfo(string path, List<string> names, List<string> diagnostics)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            var read = McpConfigFile.Read(File.ReadAllText(path), path);
            foreach (var diagnostic in read.Diagnostics)
            {
                diagnostics.Add(string.Format(Loc.Instance["settings.mcp.diag.file"], diagnostic.Source, diagnostic.Message));
            }

            foreach (var entry in read.Entries)
            {
                names.Add(entry.Name);
                foreach (var issue in entry.Validate())
                {
                    diagnostics.Add(string.Format(
                        Loc.Instance["settings.mcp.diag.entry"],
                        entry.Name,
                        ForgeSettingsStore.FormatMcpIssue(issue)));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Forge.Logging.ForgeLog.Warn("mcp", "reading " + path + " failed: " + ex.Message, ex);
            diagnostics.Add(string.Format(Loc.Instance["settings.mcp.diag.file"], path, ex.Message));
        }
    }

    private void ApplyMcpListSnapshot(McpListSnapshot snapshot)
    {
        _mcpServers.Clear();
        _mcpServers.AddRange(snapshot.Servers);
        _mcpGlobalPath = snapshot.GlobalPath;
        _mcpProjectPath = snapshot.ProjectPath;
        _mcpGlobalTargetText = snapshot.GlobalTargetText;
        _mcpProjectTargetText = snapshot.ProjectTargetText;
        _mcpHasProjectTarget = snapshot.HasProjectTarget;
        _mcpGlobalNames.Clear();
        foreach (var name in snapshot.GlobalNames)
        {
            _mcpGlobalNames.Add(name);
        }

        _mcpProjectNames.Clear();
        foreach (var name in snapshot.ProjectNames)
        {
            _mcpProjectNames.Add(name);
        }

        _mcpFileDiagnostics.Clear();
        _mcpFileDiagnostics.AddRange(snapshot.FileDiagnostics);
    }

    private string UniqueMcpName(string baseName)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in _mcpServers)
        {
            taken.Add(server.Name);
        }

        if (_mcpManager is not null)
        {
            foreach (var name in _mcpManager.ServerNames)
            {
                taken.Add(name);
            }
        }

        if (!taken.Contains(baseName))
        {
            return baseName;
        }

        for (var index = 2; ; index++)
        {
            var candidate = baseName + "-" + index.ToString(CultureInfo.InvariantCulture);
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private void ClearMcpExpandedDetails()
    {
        _mcpExpanded.Clear();
    }

    private async Task<string?> ApplyMcpConfigToManagerAsync()
    {
        if (_mcpManager is null)
        {
            return null;
        }

        string? error = null;
        var workspace = WorkspaceDir;
        try
        {
            var config = await Task.Run(() => McpConfigLoader.Load(string.IsNullOrWhiteSpace(workspace) ? null : workspace)).ConfigureAwait(true);
            await _mcpManager.ApplyConfigAsync(config, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = string.Format(Loc.Instance["settings.mcp.status.error"], ex.Message);
        }
        finally
        {
            RefreshMcpSnapshot();
        }

        return error;
    }

    private async Task RefreshMcpOnShowAsync()
    {
        var version = ++_mcpReloadVersion;
        var expandedNames = ExpandedMcpNames();
        var dataDir = DataDir;
        var workspace = WorkspaceDir;
        var snapshot = await Task.Run(() => LoadMcpListSnapshot(dataDir, workspace)).ConfigureAwait(true);
        if (version != _mcpReloadVersion)
        {
            return;
        }

        ApplyMcpListSnapshot(snapshot);
        await EnsureMcpManagerAsync().ConfigureAwait(true);
        if (version != _mcpReloadVersion)
        {
            return;
        }

        RefreshMcpSnapshot();
        _mcpExpanded.Clear();
        for (var e = 0; e < expandedNames.Length; e++)
        {
            var expandedName = expandedNames[e];
            for (var i = 0; i < _mcpServers.Count; i++)
            {
                if (string.Equals(_mcpServers[i].Name, expandedName, StringComparison.Ordinal))
                {
                    _mcpExpanded[expandedName] = new McpExpandedState();
                    await LoadMcpExpandedDetailsAsync(expandedName).ConfigureAwait(true);
                    break;
                }
            }
        }

        Invalidate();
    }

    private async Task RefreshToolsSectionOnShowAsync()
    {
        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        var loaded = await Task.Run(() =>
        {
            var webSearch = ForgeSettingsStore.LoadWebSearchSettings(settingsPath, dataDir);
            return (webSearch, usability: ComputeWebSearchBackendUsability(settingsPath, dataDir, webSearch));
        }).ConfigureAwait(true);
        _webSearch = loaded.webSearch;
        _webSearchBackendUsable = loaded.usability;
        _webSearchUsabilityVersion++;
        _webSearchBackendIdx = Math.Max(0, Array.FindIndex(WebSearchBackendTokens, t => string.Equals(t, _webSearch.SearchBackend, StringComparison.OrdinalIgnoreCase)));
        _webSearchSearxngEditor.SetText(_webSearch.SearxngUrl);
        _webSearchApiKeyEditor.SetText(string.Empty);
        _webSearchStatus = string.Empty;
        await EnsureMcpManagerAsync().ConfigureAwait(true);
        RefreshMcpSnapshot();
        if (!string.IsNullOrWhiteSpace(DataDir))
        {
            await ReloadExtensionsAsync().ConfigureAwait(true);
        }
    }

    private async Task ReloadMcpServersCoreAsync(string status)
    {
        var version = ++_mcpReloadVersion;
        var dataDir = DataDir;
        var workspace = WorkspaceDir;
        var snapshot = await Task.Run(() => LoadMcpListSnapshot(dataDir, workspace)).ConfigureAwait(true);
        if (version != _mcpReloadVersion)
        {
            return;
        }

        ApplyMcpListSnapshot(snapshot);
        ClearMcpExpandedDetails();
        await EnsureMcpManagerAsync().ConfigureAwait(true);
        if (version != _mcpReloadVersion)
        {
            return;
        }

        var error = await ApplyMcpConfigToManagerAsync().ConfigureAwait(true);
        if (version != _mcpReloadVersion)
        {
            return;
        }

        SetMcpStatus(error ?? status, isError: error is not null);
    }

    private void SetMcpStatus(string message, bool isError)
    {
        _mcpStatusMessage = message;
        _mcpStatusIsError = isError && message.Length > 0;
    }

    [Command]
    private async void ReloadMcpServers() => await ReloadMcpServersCoreAsync(Loc.Instance["settings.mcp.status.reloaded"]).ConfigureAwait(true);

    [Command]
    private async void StartMcpServer(int idx)
    {
        if (_mcpManager is null || idx < 0 || idx >= _mcpServers.Count || _mcpBusy)
        {
            return;
        }

        var name = _mcpServers[idx].Name;
        _mcpBusy = true;
        try
        {
            await _mcpManager.StartAsync(name, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetMcpStatus(Loc.Instance.Format("settings.mcp.status.error", ex.Message), isError: true);
        }
        finally
        {
            _mcpBusy = false;
            RefreshMcpSnapshot();
        }
    }

    [Command]
    private async void StopMcpServer(int idx)
    {
        if (_mcpManager is null || idx < 0 || idx >= _mcpServers.Count || _mcpBusy)
        {
            return;
        }

        var name = _mcpServers[idx].Name;
        _mcpBusy = true;
        try
        {
            await _mcpManager.StopAsync(name, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetMcpStatus(Loc.Instance.Format("settings.mcp.status.error", ex.Message), isError: true);
        }
        finally
        {
            _mcpBusy = false;
            RefreshMcpSnapshot();
        }
    }

    [Command]
    private async void RestartMcpServer(int idx)
    {
        if (_mcpManager is null || idx < 0 || idx >= _mcpServers.Count || _mcpBusy)
        {
            return;
        }

        var name = _mcpServers[idx].Name;
        _mcpBusy = true;
        try
        {
            await _mcpManager.RestartAsync(name, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetMcpStatus(Loc.Instance.Format("settings.mcp.status.error", ex.Message), isError: true);
        }
        finally
        {
            _mcpBusy = false;
            RefreshMcpSnapshot();
        }
    }

    [Command]
    private async void SignMcpServerIn(int idx)
    {
        if (_mcpManager is null || idx < 0 || idx >= _mcpServers.Count || _mcpBusy)
        {
            return;
        }

        _mcpBusy = true;
        try
        {
            await _mcpManager.SignInAsync(_mcpServers[idx].Name, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetMcpStatus(Loc.Instance.Format("settings.mcp.status.error", ex.Message), isError: true);
        }
        finally
        {
            _mcpBusy = false;
            RefreshMcpSnapshot();
        }
    }

    [Command]
    private async void SignMcpServerOut(int idx)
    {
        if (_mcpManager is null || idx < 0 || idx >= _mcpServers.Count || _mcpBusy)
        {
            return;
        }

        _mcpBusy = true;
        try
        {
            await _mcpManager.SignOutAsync(_mcpServers[idx].Name, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetMcpStatus(Loc.Instance.Format("settings.mcp.status.error", ex.Message), isError: true);
        }
        finally
        {
            _mcpBusy = false;
            RefreshMcpSnapshot();
        }
    }

    [Command]
    private async void TestMcpServer(int idx)
    {
        if (_mcpManager is null || idx < 0 || idx >= _mcpServers.Count || _mcpBusy)
        {
            return;
        }

        var name = _mcpServers[idx].Name;
        if (!_mcpExpanded.TryGetValue(name, out var details))
        {
            details = new McpExpandedState();
            _mcpExpanded[name] = details;
        }

        _mcpBusy = true;
        details.TestResultText = Loc.Instance["settings.mcp.row.testing"];
        try
        {
            var probe = await _mcpManager.ProbeAsync(name, CancellationToken.None).ConfigureAwait(true);
            details.TestResultText = probe.IsReady
                ? string.Format(
                    Loc.Instance["settings.mcp.row.test.ok"],
                    TextFormat.Elapsed(probe.Elapsed),
                    TextFormat.Number(probe.Tools.Count),
                    McpCapabilitiesText(probe.Capabilities))
                : string.Format(
                    Loc.Instance["settings.mcp.row.test.failed"],
                    TextFormat.Elapsed(probe.Elapsed),
                    probe.Error ?? "-");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            details.TestResultText = string.Format(
                Loc.Instance["settings.mcp.row.test.failed"],
                "-",
                ex.Message);
            SetMcpStatus(ex.Message, isError: true);
        }
        finally
        {
            _mcpBusy = false;
            RefreshMcpSnapshot();
        }
    }

    private static string McpCapabilitiesText(McpServerCapabilities caps)
    {
        var parts = new List<string>(5);
        if (caps.Tools) parts.Add(Loc.Instance["settings.mcp.row.cap.tools"]);
        if (caps.Prompts) parts.Add(Loc.Instance["settings.mcp.row.cap.prompts"]);
        if (caps.Resources) parts.Add(Loc.Instance["settings.mcp.row.cap.resources"]);
        if (caps.Logging) parts.Add(Loc.Instance["settings.mcp.row.cap.logging"]);
        if (caps.Completions) parts.Add(Loc.Instance["settings.mcp.row.cap.completions"]);
        return parts.Count == 0 ? Loc.Instance["settings.mcp.row.caps.none"] : string.Join(" · ", parts);
    }

    private static string TailMcpLines(string? text, int maxLines)
    {
        if (string.IsNullOrEmpty(text) || maxLines <= 0)
        {
            return string.Empty;
        }

        var lines = text.Split('\n');
        if (lines.Length <= maxLines)
        {
            return text;
        }

        return string.Join('\n', lines, lines.Length - maxLines, maxLines);
    }

    private async Task LoadMcpExpandedDetailsAsync(string name)
    {
        if (!_mcpExpanded.TryGetValue(name, out var details))
        {
            details = new McpExpandedState();
            _mcpExpanded[name] = details;
        }

        details.Stderr = string.Empty;
        details.Tools.Clear();
        details.Resources.Clear();
        details.ToolsLoaded = false;
        details.ResourcesLoaded = false;
        details.ToolsTruncated = false;
        details.ResourceReadResult = string.Empty;
        details.ResourceUpdatedText = string.Empty;
        if (_mcpManager is null)
        {
            return;
        }

        try
        {
            var state = _mcpManager.GetState(name);
            details.Stderr = TailMcpLines(state.StderrTail, _prefs.McpStderrTailLines);
            await LoadMcpExpandedToolsAsync(name, refresh: false).ConfigureAwait(true);
            var isHttp = false;
            foreach (var server in _mcpServers)
            {
                if (string.Equals(server.Name, name, StringComparison.Ordinal))
                {
                    isHttp = string.Equals(server.Transport, Loc.Instance["settings.mcp.transport.http"], StringComparison.OrdinalIgnoreCase);
                    break;
                }
            }

            if (isHttp)
            {
                await LoadMcpExpandedResourcesAsync(name, userAction: false).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            details.Stderr = ex.Message;
        }
    }

    private async Task LoadMcpExpandedToolsAsync(string name, bool refresh)
    {
        if (!_mcpExpanded.TryGetValue(name, out var details))
        {
            details = new McpExpandedState();
            _mcpExpanded[name] = details;
        }

        details.Tools.Clear();
        details.ToolsTruncated = false;
        details.ToolsLoaded = true;
        if (_mcpManager is null)
        {
            return;
        }

        try
        {
            IReadOnlyList<McpToolAdapter> tools;
            if (refresh && _mcpManager.GetState(name).IsReady)
            {
                tools = await _mcpManager.RefreshToolsAsync(name, CancellationToken.None).ConfigureAwait(true);
            }
            else
            {
                tools = _mcpManager.ToolsOf(name);
            }

            const int maxVisible = 500;
            details.Tools.Clear();
            details.ToolsTruncated = tools.Count > maxVisible;
            details.ToolsTruncatedText = string.Empty;
            var kept = Math.Min(tools.Count, maxVisible);
            for (var i = 0; i < kept; i++)
            {
                var tool = tools[i];
                var effect = tool.SideEffect switch
                {
                    ToolSideEffect.ReadOnly => Loc.Instance["extensions.sideEffect.readOnly"],
                    ToolSideEffect.Write => Loc.Instance["extensions.sideEffect.write"],
                    _ => Loc.Instance["extensions.sideEffect.execute"],
                };
                details.Tools.Add(new McpToolView(tool.ExposedName, tool.Definition.Description ?? string.Empty, effect));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (refresh)
            {
                SetMcpStatus(string.Format(Loc.Instance["settings.mcp.status.error"], ex.Message), isError: true);
            }
            else
            {
                Forge.Logging.ForgeLog.Warn("mcp", "loading MCP tools failed: " + ex.Message, ex);
            }
        }
    }

    private async Task LoadMcpExpandedResourcesAsync(string name, bool userAction)
    {
        if (!_mcpExpanded.TryGetValue(name, out var details))
        {
            details = new McpExpandedState();
            _mcpExpanded[name] = details;
        }

        details.Resources.Clear();
        details.ResourcesLoaded = true;
        if (_mcpManager is null)
        {
            return;
        }

        try
        {
            var resources = await _mcpManager.ListResourcesAsync(name, CancellationToken.None).ConfigureAwait(true);
            details.Resources.Clear();
            foreach (var resource in resources)
            {
                var displayName = string.IsNullOrWhiteSpace(resource.Name) ? resource.Uri : resource.Name;
                details.Resources.Add(new McpResourceView(resource.Uri, displayName, _mcpManager.IsSubscribed(name, resource.Uri)));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (userAction)
            {
                SetMcpStatus(string.Format(Loc.Instance["settings.mcp.status.error"], ex.Message), isError: true);
            }
            else
            {
                Forge.Logging.ForgeLog.Warn("mcp", "listing MCP resources failed: " + ex.Message, ex);
            }
        }
    }

    [Command]
    private async void RefreshMcpExpandedTools(int idx)
    {
        if (idx >= 0 && idx < _mcpServers.Count)
        {
            await LoadMcpExpandedToolsAsync(_mcpServers[idx].Name, refresh: true).ConfigureAwait(true);
        }
    }

    [Command]
    private async void RefreshMcpExpandedResources(int idx)
    {
        if (idx >= 0 && idx < _mcpServers.Count)
        {
            await LoadMcpExpandedResourcesAsync(_mcpServers[idx].Name, userAction: true).ConfigureAwait(true);
        }
    }

    [Command]
    private async void ReadMcpResource(int serverIdx, int resourceIdx)
    {
        if (_mcpManager is null || serverIdx < 0 || serverIdx >= _mcpServers.Count
            || !_mcpExpanded.TryGetValue(_mcpServers[serverIdx].Name, out var details)
            || resourceIdx < 0 || resourceIdx >= details.Resources.Count)
        {
            return;
        }

        var serverName = _mcpServers[serverIdx].Name;
        var resource = details.Resources[resourceIdx];
        try
        {
            var result = await _mcpManager.ReadResourceAsync(serverName, resource.Uri, CancellationToken.None).ConfigureAwait(true);
            details.ResourceReadResult = string.Format(
                Loc.Instance["settings.mcp.resource.readResult"],
                resource.Uri,
                TruncateMcpResourceText(result.Text));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            details.ResourceReadResult = string.Empty;
            SetMcpStatus(string.Format(Loc.Instance["settings.mcp.status.error"], ex.Message), isError: true);
        }
    }

    [Command]
    private async void ToggleMcpResourceSubscription(int serverIdx, int resourceIdx)
    {
        if (_mcpManager is null || serverIdx < 0 || serverIdx >= _mcpServers.Count
            || !_mcpExpanded.TryGetValue(_mcpServers[serverIdx].Name, out var details)
            || resourceIdx < 0 || resourceIdx >= details.Resources.Count)
        {
            return;
        }

        var serverName = _mcpServers[serverIdx].Name;
        var resource = details.Resources[resourceIdx];
        var subscribe = !resource.Subscribed;
        try
        {
            if (subscribe)
            {
                await _mcpManager.SubscribeAsync(serverName, resource.Uri, CancellationToken.None).ConfigureAwait(true);
            }
            else
            {
                await _mcpManager.UnsubscribeAsync(serverName, resource.Uri, CancellationToken.None).ConfigureAwait(true);
            }

            if (resourceIdx < details.Resources.Count)
            {
                details.Resources[resourceIdx] = resource with { Subscribed = subscribe };
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetMcpStatus(string.Format(Loc.Instance["settings.mcp.status.error"], ex.Message), isError: true);
        }
    }

    private static string TruncateMcpResourceText(string text)
    {
        const int max = 64 * 1024;
        if (text.Length <= max)
        {
            return text;
        }

        return string.Concat(text.AsSpan(0, max), "\n", HarnessMarkers.Fact("truncated"));
    }

    private static void SetMcpPairRows(string text, List<McpKeyValueRowState> rows)
    {
        rows.Clear();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var eq = line.IndexOf('=');
            var row = new McpKeyValueRowState();
            if (eq > 0)
            {
                row.Key.SetText(line.AsSpan(0, eq).Trim().ToString());
                row.Value.SetText(line.AsSpan(eq + 1).ToString());
            }
            else
            {
                row.Key.SetText(line.Trim());
            }

            rows.Add(row);
        }
    }

    private static string BuildMcpPairLines(List<McpKeyValueRowState> rows)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            var key = rows[i].Key.Text.ToString().Trim();
            if (key.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append(key);
            builder.Append('=');
            var valueText = rows[i].Value.Text.ToString();
            builder.Append(valueText.AsSpan());
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> SplitMcpTextLines(string text)
    {
        var list = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length > 0)
            {
                list.Add(trimmed);
            }
        }

        return list;
    }

    private double? ParseMcpEditorTimeout(out bool invalid)
    {
        invalid = false;
        var text = _mcpTimeoutEditor.Text.ToString().Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value))
        {
            invalid = true;
            return null;
        }

        return value;
    }

    private McpServerEntry BuildMcpEditorEntry()
    {
        var timeout = ParseMcpEditorTimeout(out _);
        var args = SplitMcpTextLines(_mcpArgsEditor.Text.ToString());
        var readOnly = SplitMcpTextLines(_mcpReadOnlyToolsEditor.Text.ToString());
        var env = new List<KeyValuePair<string, string>>();
        foreach (var row in _mcpEnvRows)
        {
            var key = row.Key.Text.ToString().Trim();
            if (key.Length > 0)
            {
                env.Add(new KeyValuePair<string, string>(key, row.Value.Text.ToString()));
            }
        }

        var headers = new List<KeyValuePair<string, string>>();
        foreach (var row in _mcpHeaderRows)
        {
            var key = row.Key.Text.ToString().Trim();
            if (key.Length > 0)
            {
                headers.Add(new KeyValuePair<string, string>(key, row.Value.Text.ToString()));
            }
        }

        var entry = new McpServerEntry
        {
            Name = _mcpNameEditor.Text.ToString(),
            Command = _mcpEditorIsHttp ? null : _mcpCmdEditor.Text.ToString(),
            Args = _mcpEditorIsHttp ? [] : args,
            WorkingDirectory = _mcpEditorIsHttp ? null : _mcpCwdEditor.Text.ToString(),
            Env = env,
            Url = _mcpEditorIsHttp ? _mcpUrlEditor.Text.ToString() : null,
            Headers = _mcpEditorIsHttp ? headers : [],
            Disabled = _mcpEditingDisabled,
            TimeoutSeconds = timeout,
            ReadOnlyTools = readOnly,
            RawNodeJson = null,
            SourcePath = _mcpEditingSourcePath,
        };
        return entry.Normalized();
    }

    private void RefreshMcpEditorState()
    {
        _mcpEditorIssues.Clear();
        var entry = BuildMcpEditorEntry();
        foreach (var issue in entry.Validate())
        {
            _mcpEditorIssues.Add(ForgeSettingsStore.FormatMcpIssue(issue));
        }

        ParseMcpEditorTimeout(out var timeoutInvalid);
        if (timeoutInvalid)
        {
            // A typo in timeoutSeconds used to read as "no timeout" and silently dropped the stored value.
            _mcpEditorIssues.Add(Loc.Instance["settings.mcp.editor.timeoutInvalid"]);
        }

        _mcpEditorShadowWarning = string.Empty;
        var name = entry.Name;
        if (name.Length > 0 && !string.Equals(name, _editingMcpOriginalName, StringComparison.Ordinal))
        {
            if (_mcpEditorIsProject && _mcpGlobalNames.Contains(name))
            {
                _mcpEditorShadowWarning = Loc.Instance["settings.mcp.editor.shadowedByProject"];
            }
            else if (!_mcpEditorIsProject && _mcpProjectNames.Contains(name))
            {
                _mcpEditorShadowWarning = Loc.Instance["settings.mcp.editor.shadowedByGlobal"];
            }
        }
    }

    [Command]
    private void McpEditorChanged() => RefreshMcpEditorState();

    [Command]
    private void AddMcpEnvRow()
    {
        _mcpEnvRows.Add(new McpKeyValueRowState());
        RefreshMcpEditorState();
    }

    [Command]
    private void AddMcpHeaderRow()
    {
        _mcpHeaderRows.Add(new McpKeyValueRowState());
        RefreshMcpEditorState();
    }

    [Command]
    private void RemoveMcpEnvRow(int idx)
    {
        if (idx >= 0 && idx < _mcpEnvRows.Count)
        {
            _mcpEnvRows.RemoveAt(idx);
            RefreshMcpEditorState();
        }
    }

    [Command]
    private void RemoveMcpHeaderRow(int idx)
    {
        if (idx >= 0 && idx < _mcpHeaderRows.Count)
        {
            _mcpHeaderRows.RemoveAt(idx);
            RefreshMcpEditorState();
        }
    }

    private void OpenNewMcpEditor(McpServerEntry entry)
    {
        _isEditingMcp = true;
        _showMcpImportPanel = false;
        _editingMcpOriginalName = null;
        _mcpEditingSourcePath = null;
        _mcpEditingDisabled = false;
        _mcpEditorIsHttp = entry.IsHttp;
        _mcpEditorIsProject = false;
        _mcpNameEditor.SetText(entry.Name);
        _mcpCmdEditor.SetText(entry.Command ?? string.Empty);
        _mcpArgsEditor.SetText(string.Join('\n', entry.Args));
        _mcpCwdEditor.SetText(entry.WorkingDirectory ?? string.Empty);
        _mcpUrlEditor.SetText(entry.Url ?? string.Empty);
        SetMcpPairRows(string.Join('\n', entry.Env.Select(static pair => pair.Key + "=" + pair.Value)), _mcpEnvRows);
        SetMcpPairRows(string.Join('\n', entry.Headers.Select(static pair => pair.Key + "=" + pair.Value)), _mcpHeaderRows);
        _mcpReadOnlyToolsEditor.SetText(string.Join('\n', entry.ReadOnlyTools));
        _mcpTimeoutEditor.SetText(entry.TimeoutSeconds?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty);
        RefreshMcpEditorState();
    }

    [Command]
    private void StartNewMcpServer()
    {
        OpenNewMcpEditor(new McpServerEntry { Name = UniqueMcpName("server") });
    }

    [Command]
    private void EditMcpServer(int idx)
    {
        if (idx < 0 || idx >= _mcpServers.Count)
        {
            return;
        }

        var srv = _mcpServers[idx];
        _showMcpImportPanel = false;
        _editingMcpOriginalName = srv.Name;
        _mcpEditingSourcePath = srv.SourcePath;
        _mcpEditingDisabled = srv.Disabled;
        OpenNewMcpEditor(new McpServerEntry
        {
            Name = srv.Name,
            Command = string.Equals(srv.Transport, Loc.Instance["settings.mcp.transport.http"], StringComparison.OrdinalIgnoreCase) ? null : srv.Command,
            Args = string.Equals(srv.Transport, Loc.Instance["settings.mcp.transport.http"], StringComparison.OrdinalIgnoreCase) ? [] : SplitMcpTextLines(srv.Args),
            WorkingDirectory = srv.Cwd,
            Url = string.Equals(srv.Transport, Loc.Instance["settings.mcp.transport.http"], StringComparison.OrdinalIgnoreCase) ? srv.Url : null,
            Env = ParseMcpEditorPairs(srv.EnvText),
            Headers = ParseMcpEditorPairs(srv.HeadersText),
            ReadOnlyTools = SplitMcpTextLines(srv.ReadOnlyToolsText),
            TimeoutSeconds = srv.TimeoutSeconds,
            Disabled = srv.Disabled,
            SourcePath = srv.SourcePath,
        });
        _editingMcpOriginalName = srv.Name;
        _mcpEditingSourcePath = srv.SourcePath;
        _mcpEditingDisabled = srv.Disabled;
        _mcpEditorIsProject = srv.IsProject;
        RefreshMcpEditorState();
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ParseMcpEditorPairs(string text)
    {
        var list = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return list;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = line[..eq].Trim();
            if (key.Length > 0)
            {
                list.Add(new KeyValuePair<string, string>(key, line[(eq + 1)..]));
            }
        }

        return list;
    }

    [Command]
    private void ApplyMcpPreset(int idx)
    {
        _openDropdownId = 0;
        if (idx < 0 || idx >= McpPresets.All.Count)
        {
            return;
        }

        var preset = McpPresets.All[idx];
        var path = preset.NeedsPath && !string.IsNullOrWhiteSpace(WorkspaceDir) ? WorkspaceDir : null;
        var entry = McpPresets.ToEntry(preset, UniqueMcpName(preset.Id), path);
        OpenNewMcpEditor(entry);
    }

    [Command]
    private async void ToggleMcpImportPanel()
    {
        if (_showMcpImportPanel)
        {
            CancelMcpImport();
            return;
        }

        _isEditingMcp = false;
        var scanVersion = ++_mcpImportScanVersion;
        var dataDir = DataDir;
        var workspace = WorkspaceDir;
        _mcpImportCandidates.Clear();
        _mcpImportChecked.Clear();
        _mcpImportToProject = false;
        _mcpImportProblem = string.Empty;
        var scan = await Task.Run(() => ForgeSettingsStore.ScanMcpImportSources(dataDir, workspace)).ConfigureAwait(true);
        if (scanVersion != _mcpImportScanVersion)
        {
            return;
        }

        var importCount = Math.Min(scan.Candidates.Count, 500);
        for (var i = 0; i < importCount; i++)
        {
            _mcpImportCandidates.Add(scan.Candidates[i]);
            _mcpImportChecked.Add(!scan.Candidates[i].AlreadyExists);
        }

        _mcpImportProblem = !scan.AnySourceFound
            ? string.Format(Loc.Instance["settings.mcp.import.sourceMissing"], scan.MissingSourcesText)
            : scan.Problem is { Length: > 0 } problem
                ? string.Format(Loc.Instance["settings.mcp.import.sourceError"], problem)
                : string.Empty;
        _showMcpImportPanel = true;
    }

    [Command]
    private void CancelMcpImport()
    {
        _mcpImportScanVersion++;
        _showMcpImportPanel = false;
        _mcpImportCandidates.Clear();
        _mcpImportChecked.Clear();
        _mcpImportProblem = string.Empty;
    }

    [Command]
    private void ToggleMcpImportCandidate(int idx)
    {
        if (idx >= 0 && idx < _mcpImportChecked.Count)
        {
            _mcpImportChecked[idx] = !_mcpImportChecked[idx];
        }
    }

    [Command]
    private void SetMcpImportTarget(int idx)
    {
        if (idx == 1 && !_mcpHasProjectTarget)
        {
            return;
        }

        _mcpImportToProject = idx == 1;
    }

    [Command]
    private async void ApplyMcpImport()
    {
        var selected = new List<McpServerEntry>();
        for (var i = 0; i < _mcpImportCandidates.Count && i < _mcpImportChecked.Count; i++)
        {
            if (_mcpImportChecked[i])
            {
                selected.Add(_mcpImportCandidates[i].Entry);
            }
        }

        if (selected.Count == 0)
        {
            SetMcpStatus(Loc.Instance["settings.mcp.import.noneSelected"], isError: true);
            return;
        }

        string status;
        if (CanPersist)
        {
            var dataDir = DataDir;
            var workspace = WorkspaceDir;
            var toProject = _mcpImportToProject;
            var res = await Task.Run(() => ForgeSettingsStore.ImportMcpServers(dataDir, workspace, toProject, selected)).ConfigureAwait(true);
            if (!res.Ok)
            {
                _mcpImportProblem = res.Message;
                return;
            }

            status = res.Message;
            _host?.OnSettingsRefreshRequested();
        }
        else
        {
            status = string.Format(Loc.Instance["settings.mcp.status.imported"], TextFormat.Number(selected.Count));
        }

        _showMcpImportPanel = false;
        _mcpImportCandidates.Clear();
        _mcpImportChecked.Clear();
        _mcpImportProblem = string.Empty;
        await ReloadMcpServersCoreAsync(status).ConfigureAwait(true);
    }

    [Command]
    private void SetMcpEditorTransport(int idx)
    {
        _mcpEditorIsHttp = idx == 1;
        RefreshMcpEditorState();
    }

    [Command]
    private void SetMcpEditorScope(int idx)
    {
        if (idx == 1 && !_mcpHasProjectTarget)
        {
            return;
        }

        _mcpEditorIsProject = idx == 1;
        RefreshMcpEditorState();
    }

    [Command]
    private void CancelMcpEditor() => _isEditingMcp = false;

    [Command]
    private async void SaveMcpEditor()
    {
        if (_mcpEditorIsProject && !_mcpHasProjectTarget)
        {
            SetMcpStatus(Loc.Instance["backend.mcp.noWorkspace"], isError: true);
            return;
        }

        RefreshMcpEditorState();
        if (_mcpEditorIssues.Count > 0)
        {
            SetMcpStatus(Loc.Instance["settings.mcp.editor.invalid"], isError: true);
            return;
        }

        var timeout = ParseMcpEditorTimeout(out _);
        var item = new ForgeMcpServerItem(
            Name: _mcpNameEditor.Text.ToString().Trim(),
            IsProject: _mcpEditorIsProject,
            SourcePath: _mcpEditingSourcePath ?? string.Empty,
            Transport: _mcpEditorIsHttp ? Loc.Instance["settings.mcp.transport.http"] : Loc.Instance["settings.mcp.transport.stdio"],
            Command: _mcpEditorIsHttp ? string.Empty : _mcpCmdEditor.Text.ToString().Trim(),
            Args: _mcpArgsEditor.Text.ToString(),
            Cwd: _mcpEditorIsHttp ? string.Empty : _mcpCwdEditor.Text.ToString().Trim(),
            Url: _mcpEditorIsHttp ? _mcpUrlEditor.Text.ToString().Trim() : string.Empty,
            EnvText: BuildMcpPairLines(_mcpEnvRows),
            HeadersText: BuildMcpPairLines(_mcpHeaderRows),
            ReadOnlyToolsText: _mcpReadOnlyToolsEditor.Text.ToString(),
            TimeoutSeconds: timeout,
            Disabled: _mcpEditingDisabled,
            StatusText: _mcpEditingDisabled ? Loc.Instance["backend.mcp.disabled"] : Loc.Instance["backend.mcp.standby"]);

        if (CanPersist)
        {
            var dataDir = DataDir;
            var workspace = WorkspaceDir;
            var replacedName = _editingMcpOriginalName;
            var replacedPath = _mcpEditingSourcePath;
            var res = await Task.Run(() => ForgeSettingsStore.SaveMcpServer(dataDir, workspace, item, replacedName, replacedPath)).ConfigureAwait(true);
            SetMcpStatus(res.Message, isError: !res.Ok);
            if (res.Ok)
            {
                _isEditingMcp = false;
                _host?.OnSettingsRefreshRequested();
                await ReloadMcpServersCoreAsync(Loc.Instance["settings.mcp.status.saved"]).ConfigureAwait(true);
            }
        }
        else
        {
            if (_editingMcpOriginalName is not null)
            {
                for (var i = 0; i < _mcpServers.Count; i++)
                {
                    if (string.Equals(_mcpServers[i].Name, _editingMcpOriginalName, StringComparison.Ordinal))
                    {
                        _mcpServers[i] = item;
                        break;
                    }
                }
            }
            else
            {
                _mcpServers.Add(item);
            }

            _isEditingMcp = false;
            SetMcpStatus(Loc.Instance["settings.mcp.status.saved"], isError: false);
        }
    }

    [Command]
    private async void ToggleMcpServerEnabled(int idx)
    {
        if (idx < 0 || idx >= _mcpServers.Count)
        {
            return;
        }

        var current = _mcpServers[idx];
        var disabled = !current.Disabled;
        if (CanPersist && !string.IsNullOrWhiteSpace(current.SourcePath))
        {
            var sourcePath = current.SourcePath;
            var name = current.Name;
            var res = await Task.Run(() => ForgeSettingsStore.SetMcpServerDisabled(sourcePath, name, disabled)).ConfigureAwait(true);
            if (!res.Ok)
            {
                SetMcpStatus(res.Message, isError: true);
                return;
            }

            _host?.OnSettingsRefreshRequested();
            await ReloadMcpServersCoreAsync(
                disabled
                    ? Loc.Instance.Format("backend.mcp.serverDisabled", current.Name)
                    : Loc.Instance.Format("backend.mcp.serverEnabled", current.Name)).ConfigureAwait(true);
        }
        else
        {
            _mcpServers[idx] = current with
            {
                Disabled = disabled,
                StatusText = disabled ? Loc.Instance["backend.mcp.disabled"] : Loc.Instance["backend.mcp.standby"],
            };
            SetMcpStatus(
                disabled
                    ? Loc.Instance.Format("backend.mcp.serverDisabled", current.Name)
                    : Loc.Instance.Format("backend.mcp.serverEnabled", current.Name),
                isError: false);
        }
    }

    [Command]
    private async void ToggleMcpExpand(int idx)
    {
        if (idx < 0 || idx >= _mcpServers.Count)
        {
            return;
        }

        var name = _mcpServers[idx].Name;
        if (_mcpExpanded.Remove(name))
        {
            return;
        }

        _mcpExpanded[name] = new McpExpandedState();
        await LoadMcpExpandedDetailsAsync(name).ConfigureAwait(true);
    }

    [Command]
    private async void DeleteMcpServer(int idx)
    {
        if (idx < 0 || idx >= _mcpServers.Count)
        {
            return;
        }

        var srv = _mcpServers[idx];
        if (CanPersist && !string.IsNullOrWhiteSpace(srv.SourcePath))
        {
            var sourcePath = srv.SourcePath;
            var name = srv.Name;
            var res = await Task.Run(() => ForgeSettingsStore.DeleteMcpServer(sourcePath, name)).ConfigureAwait(true);
            if (res.Ok)
            {
                _host?.OnSettingsRefreshRequested();
                await ReloadMcpServersCoreAsync(string.Format(Loc.Instance["settings.mcp.status.deleted"], srv.Name)).ConfigureAwait(true);
            }
            else
            {
                SetMcpStatus(res.Message, isError: true);
            }
        }
        else
        {
            _mcpServers.RemoveAt(idx);
            _mcpExpanded.Remove(srv.Name);
            SetMcpStatus(string.Format(Loc.Instance["settings.mcp.status.deleted"], srv.Name), isError: false);
        }
    }

    // ─── Commands: Extensions ───────────────────────────────────────────────
    private void SetExtUnavailable(LocText text)
    {
        _extUnavailableLoc = text;
        _extUnavailable = text.Resolve();
    }

    private void ClearExtUnavailable()
    {
        _extUnavailableLoc = default;
        _extUnavailable = string.Empty;
    }

    private void EnsurePluginRuntime()
    {
        if (_pluginRuntimeInitialized)
        {
            return;
        }

        _pluginRuntimeInitialized = true;
        if (_sharedRuntime is not null)
        {
            _pluginRuntime = _sharedRuntime.EnsurePluginRuntime();
            if (_pluginRuntime is not null)
            {
                _pluginRuntime.Changed += OnPluginRuntimeChanged;
            }

            var unavailable = _sharedRuntime.PluginUnavailable;
            if (!unavailable.IsEmpty)
            {
                SetExtUnavailable(unavailable);
            }

            _ownsPluginRuntime = false;
            return;
        }

        ExtensionRepositoryService.ClearInstallTempRoot();
        if (string.IsNullOrWhiteSpace(DataDir))
        {
            SetExtUnavailable(new LocText("extensions.settings.noHost"));
            return;
        }

        string? workerPath;
        try
        {
            workerPath = Forge.WorkerHost.WorkerHostOptions.Locate();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            SetExtUnavailable(new LocText("backend.runtime.clrWorkerMissing", [ex.Message]));
            return;
        }

        if (workerPath is null)
        {
            SetExtUnavailable(new LocText("extensions.settings.noHost"));
            return;
        }

        try
        {
            var hostData = Path.Combine(DataDir, "extension-host");
            _pluginRuntime = new Forge.PluginRuntime.PluginRuntimeService(new Forge.PluginRuntime.PluginRuntimeOptions
            {
                PluginsDirectory = Path.Combine(hostData, "plugins"),
                DataDirectory = hostData,
                WorkerExecutablePath = workerPath,
            });
            _pluginRuntime.Changed += OnPluginRuntimeChanged;
            _ownsPluginRuntime = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException or Forge.PluginRuntime.PluginRuntimeException)
        {
            SetExtUnavailable(new LocText("backend.runtime.clrWorkerMissing", [ex.Message]));
        }
    }

    private void DisposePluginRuntime()
    {
        var active = new List<CancellationTokenSource>(_extInstallCts.Values);
        CancelAllExtensionInstalls();
        foreach (var cts in active)
        {
            cts.Dispose();
        }

        _extRepoService?.Dispose();
        _extRepoService = null;
        var runtime = _pluginRuntime;
        var owned = _ownsPluginRuntime;
        _pluginRuntime = null;
        _ownsPluginRuntime = false;
        if (runtime is not null)
        {
            runtime.Changed -= OnPluginRuntimeChanged;
        }

        if (runtime is not null && owned)
        {
            try
            {
                Task.Run(async () => await runtime.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Forge.Logging.ForgeLog.Warn("settings", "disposing the plugin runtime failed: " + ex.Message, ex);
            }
        }
    }

    private void CancelAllExtensionInstalls()
    {
        foreach (var entry in _extInstallCts)
        {
            entry.Value.Cancel();
        }

        _extInstallCts.Clear();
        _extInstallingIds.Clear();
        _extProgressTexts.Clear();
        _extProgressValues.Clear();
        _extPendingProgress.Clear();
    }

    [Command]
    private async void RefreshExtensions()
    {
        await ReloadExtensionsAsync().ConfigureAwait(true);
    }

    private void OnPluginRuntimeChanged() => Post(RefreshPluginRuntimeFromChangeCommand);

    [Command]
    private void RefreshPluginRuntimeFromChange()
    {
        if (_closed || _pluginRuntime is null)
        {
            return;
        }

        _ = ReloadExtensionsAsync();
    }

    private async Task ReloadExtensionsAsync()
    {
        EnsurePluginRuntime();
        _confirmDeleteExtIdx = -1;
        var current = ++_extGeneration;
        _extRefreshing = true;
        try
        {
            if (_pluginRuntime is null)
            {
                return;
            }

            IReadOnlyList<Forge.PluginRuntime.InstalledPlugin> read;
            try
            {
                read = await _pluginRuntime.ListInstalledAsync(CancellationToken.None).ConfigureAwait(true);
                var catalog = await _pluginRuntime.ReadCatalogAsync(CancellationToken.None).ConfigureAwait(true);
                if (current == _extGeneration)
                {
                    _pluginToolNames.Clear();
                    foreach (var tool in catalog.Tools)
                    {
                        _pluginToolNames.Add(tool.Tool.Name);
                    }

                    _pluginToolNames.Sort(StringComparer.Ordinal);
                    _inventoryPluginCount = catalog.PluginCount;
                    _inventoryToolCount = catalog.Tools.Count;
                    _inventoryCommandCount = catalog.CommandCount;
                    _hasInventoryCounts = true;
                    RebuildToolsInventoryText();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (current == _extGeneration)
                {
                    SetExtUnavailable(new LocText("extensions.settings.unavailable", [ex.Message]));
                    _extensions.Clear();
                    _extensionRaw.Clear();
                    _extInstalledVersions = new Dictionary<string, string>(StringComparer.Ordinal);
                    _pluginToolNames.Clear();
                    _hasInventoryCounts = false;
                    _toolsInventoryText = string.Empty;
                }

                return;
            }

            if (current != _extGeneration)
            {
                return;
            }

            ClearExtUnavailable();
            var installed = new List<Forge.PluginRuntime.InstalledPlugin>(read);
            installed.Sort(static (left, right) =>
            {
                var byRunnable = (left.IsRunnable ? 0 : 1).CompareTo(right.IsRunnable ? 0 : 1);
                return byRunnable != 0 ? byRunnable : string.CompareOrdinal(left.PluginId, right.PluginId);
            });

            _extensions.Clear();
            _extensionRaw.Clear();
            var versions = new Dictionary<string, string>(StringComparer.Ordinal);
            while (_extensionCardIds.Count < installed.Count)
            {
                _extensionCardIds.Add("card_ext_" + _extensionCardIds.Count.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var plugin in installed)
            {
                var toolNames = plugin.ToolNames.ToArray();
                _extensionRaw.Add((plugin.Problem, toolNames));
                _extensions.Add(new ForgeExtensionItem(
                    plugin.PluginId,
                    plugin.Version,
                    string.Empty,
                    string.Empty,
                    plugin.Enabled,
                    toolNames.Length,
                    ExtensionProblemText(plugin.Problem),
                    ExtensionToolsText(toolNames)));
                versions[plugin.PluginId] = plugin.Version;
            }

            _extInstalledVersions = versions;
        }
        finally
        {
            if (current == _extGeneration)
            {
                _extRefreshing = false;
            }
        }
    }

    private async Task RequireActiveExtensionVersionAsync(ForgeExtensionItem ext)
    {
        if (_pluginRuntime is null)
        {
            throw new Forge.PluginRuntime.PluginRuntimeException("unknown_plugin", $"No plugin '{ext.Id}' is installed.");
        }

        var installed = await _pluginRuntime.ListInstalledAsync(CancellationToken.None).ConfigureAwait(true);
        Forge.PluginRuntime.InstalledPlugin? active = null;
        foreach (var plugin in installed)
        {
            if (string.Equals(plugin.PluginId, ext.Id, StringComparison.Ordinal))
            {
                active = plugin;
                break;
            }
        }

        if (active is null)
        {
            throw new Forge.PluginRuntime.PluginRuntimeException("unknown_plugin", $"No plugin '{ext.Id}' is installed.");
        }

        if (!string.Equals(active.Version, ext.Version, StringComparison.Ordinal))
        {
            throw new Forge.PluginRuntime.PluginRuntimeException(
                "version_mismatch",
                $"Plugin '{ext.Id}' is installed at version '{active.Version}', not '{ext.Version}'.");
        }
    }

    [Command]
    private async void ToggleExtensionEnabled(int idx)
    {
        if (idx < 0 || idx >= _extensions.Count || _pluginRuntime is null)
        {
            return;
        }

        var ext = _extensions[idx];
        try
        {
            await RequireActiveExtensionVersionAsync(ext).ConfigureAwait(true);
            await _pluginRuntime.SetEnabledAsync(ext.Id, !ext.Enabled, CancellationToken.None).ConfigureAwait(true);
            _extActionProblem = string.Empty;
            await ReloadExtensionsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _extActionProblem = string.Format(Loc.Instance["extensions.settings.actionFailed"], ex.Message);
            await ReloadExtensionsAsync().ConfigureAwait(true);
        }
    }

    [Command]
    private void RequestDeleteExtension(int idx) => _confirmDeleteExtIdx = idx;

    [Command]
    private void CancelDeleteExtension() => _confirmDeleteExtIdx = -1;

    [Command]
    private async void ConfirmDeleteExtension(int idx)
    {
        _confirmDeleteExtIdx = -1;
        if (idx < 0 || idx >= _extensions.Count || _pluginRuntime is null)
        {
            return;
        }

        var ext = _extensions[idx];
        try
        {
            await RequireActiveExtensionVersionAsync(ext).ConfigureAwait(true);
            await _pluginRuntime.DeletePluginAsync(ext.Id, CancellationToken.None).ConfigureAwait(true);
            _extActionProblem = string.Empty;
            await ReloadExtensionsAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _extActionProblem = string.Format(Loc.Instance["extensions.settings.actionFailed"], ex.Message);
            await ReloadExtensionsAsync().ConfigureAwait(true);
        }
    }

    [Command]
    private void ExtensionRepoUrlChanged()
    {
        _prefs = _prefs with { ExtensionRepositoryUrl = _extRepoUrlEditor.Text.ToString() };
        SavePreferences(string.Empty);
    }

    private ExtensionRepositoryService EnsureRepositoryService()
    {
        _extRepoService ??= new ExtensionRepositoryService();
        return _extRepoService;
    }

    [Command]
    private async void BrowseExtensionRepository()
    {
        if (_extRepoBrowsing || _pluginRuntime is null)
        {
            return;
        }

        var url = _prefs.ExtensionRepositoryUrl.Trim();
        if (url.Length == 0)
        {
            return;
        }

        _extRepoProblem = string.Empty;
        _extRepoBrowsing = true;
        try
        {
            var service = EnsureRepositoryService();
            var index = await service.FetchIndexAsync(url, CancellationToken.None).ConfigureAwait(true);
            CancelAllExtensionInstalls();
            _extRepoPackages.Clear();
            _extRepoPackages.AddRange(index.Packages);
            while (_extRepoCardIds.Count < _extRepoPackages.Count)
            {
                _extRepoCardIds.Add("card_ext_pkg_" + _extRepoCardIds.Count.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CancelAllExtensionInstalls();
            _extRepoProblem = string.Format(Loc.Instance["extensions.settings.repositoryFailed"], ex.Message);
            _extRepoPackages.Clear();
        }
        finally
        {
            _extRepoBrowsing = false;
        }
    }

    [Command]
    private void CancelExtensionInstall(string packageId)
    {
        if (_extInstallCts.TryGetValue(packageId, out var cts))
        {
            cts.Cancel();
        }
    }

    private static string ExtensionToolsText(IReadOnlyList<string> toolNames) => toolNames.Count == 0
        ? string.Empty
        : string.Format(Loc.Instance["extensions.settings.toolsLine"], string.Join(", ", toolNames));

    private static string? ExtensionProblemText(string? problem) => string.IsNullOrEmpty(problem)
        ? null
        : string.Format(Loc.Instance["extensions.settings.problem"], problem);

    private static string ExtensionProgressText(long received, long total) => total > 0
        ? string.Format(Loc.Instance["extensions.settings.repositoryProgress"], TextFormat.Number(received), TextFormat.Number(total))
        : string.Format(Loc.Instance["extensions.settings.repositoryProgressBytes"], TextFormat.Number(received));

    [Command]
    private void ExtensionInstallProgress(string packageId)
    {
        if (!_extInstallingIds.Contains(packageId) || !_extPendingProgress.TryRemove(packageId, out var pending))
        {
            return;
        }

        _extProgressValues[packageId] = (pending.Received, pending.Total);
        _extProgressTexts[packageId] = ExtensionProgressText(pending.Received, pending.Total);
    }

    [Command]
    private async void InstallRepositoryPackage(int idx)
    {
        if (idx < 0 || idx >= _extRepoPackages.Count || _pluginRuntime is null)
        {
            return;
        }

        var package = _extRepoPackages[idx];
        var installedVersion = _extInstalledVersions.TryGetValue(package.Id, out var known) ? known : null;
        var comparison = ExtensionRepositoryService.CompareVersions(installedVersion, package.Version);
        if (comparison is not (VersionComparison.Older or VersionComparison.Incomparable))
        {
            return;
        }

        if (_extInstallingIds.Contains(package.Id))
        {
            return;
        }

        _extInstallingIds.Add(package.Id);
        _extProgressValues[package.Id] = (0, 0);
        _extProgressTexts[package.Id] = ExtensionProgressText(0, 0);
        _extRepoProblem = string.Empty;
        var cts = new CancellationTokenSource();
        _extInstallCts[package.Id] = cts;
        var extracted = string.Empty;
        var installed = false;
        try
        {
            var progress = new ExtDownloadProgress(this, package.Id);
            extracted = await EnsureRepositoryService()
                .DownloadAndExtractAsync(package, ExtensionRepositoryService.DefaultInstallTempRoot(), progress, cts.Token)
                .ConfigureAwait(true);
            var result = await _pluginRuntime.InstallPackageAsync(extracted, cts.Token).ConfigureAwait(true);
            if (!result.Success || result.Installed is null)
            {
                throw new Forge.PluginRuntime.PluginRuntimeException(
                    "install_failed",
                    result.ErrorText ?? "The package could not be installed.");
            }

            installed = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _extRepoProblem = string.Format(Loc.Instance["extensions.settings.actionFailed"], ex.Message);
        }
        finally
        {
            if (extracted.Length > 0)
            {
                ExtensionRepositoryService.TryDeleteDirectory(extracted);
            }

            _extInstallingIds.Remove(package.Id);
            _extProgressTexts.Remove(package.Id);
            _extProgressValues.Remove(package.Id);
            _extPendingProgress.TryRemove(package.Id, out _);
            if (_extInstallCts.TryGetValue(package.Id, out var current) && ReferenceEquals(current, cts))
            {
                _extInstallCts.Remove(package.Id);
            }

            cts.Dispose();
        }

        if (installed)
        {
            await ReloadExtensionsAsync().ConfigureAwait(true);
        }
    }

    [Command]
    private async void InstallLocalExtensionZip()
    {
        if (_pluginRuntime is null)
        {
            return;
        }

        FileDialogResult answer;
        try
        {
            answer = await ShowFileDialog(new FileDialog
            {
                Kind = FileDialogKind.Open,
                Title = Loc.Instance["extensions.settings.installLocalZip"],
                Location = !string.IsNullOrWhiteSpace(WorkspaceDir) ? WorkspaceDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Filters = [new FileFilter { Name = "ZIP", Pattern = "zip" }],
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return;
        }

        var zipPath = string.Empty;
        foreach (var p in answer.Paths)
        {
            zipPath = p;
            break;
        }

        if (zipPath.Length == 0)
        {
            return;
        }

        var extracted = string.Empty;
        var installed = false;
        try
        {
            extracted = await ExtensionRepositoryService
                .ExtractLocalZipAsync(zipPath, ExtensionRepositoryService.DefaultInstallTempRoot(), CancellationToken.None)
                .ConfigureAwait(true);
            var result = await _pluginRuntime.InstallPackageAsync(extracted, CancellationToken.None).ConfigureAwait(true);
            if (!result.Success || result.Installed is null)
            {
                throw new Forge.PluginRuntime.PluginRuntimeException(
                    "install_failed",
                    result.ErrorText ?? "The package could not be installed.");
            }

            await ReloadExtensionsAsync().ConfigureAwait(true);
            installed = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _extRepoProblem = string.Format(Loc.Instance["extensions.settings.actionFailed"], ex.Message);
        }
        finally
        {
            if (extracted.Length > 0)
            {
                ExtensionRepositoryService.TryDeleteDirectory(extracted);
            }

            if (installed)
            {
                _extRepoProblem = string.Empty;
            }
        }
    }

    // ─── Render: Group 3 ────────────────────────────────────────────────────
    private void RenderToolsSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["settings.tools.title"], Loc.Instance["settings.tools.hint"]);

        using (BeginGroupCard(ui, p, Loc.Instance["settings.tools.permission.heading"], "card_tools_perm"))
        {
            using (ui.Column(id: "tools_perm_col").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f))
            {
                var isAll = string.Equals(_prefs.ToolsPermission, "all", StringComparison.OrdinalIgnoreCase);
                using (ui.RadioGroup(label: Loc.Instance["settings.tools.permission.heading"]).Direction(Axis.Row).Gap(18f).ItemsCenter())
                {
                    ui.Radio(Loc.Instance["settings.tools.permission.workspace"], !isAll, SetToolsPermissionCommand(0), id: "tool_perm_ws");
                    ui.Radio(Loc.Instance["settings.tools.permission.all"], isAll, SetToolsPermissionCommand(1), id: "tool_perm_all");
                }

                ui.Text(Loc.Instance["settings.tools.permission.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["tools.limits.section"], "card_tools_shell"))
        {
            using (ui.Row(id: "tools_ign_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["tools.limits.ignoredDirectories"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["tools.limits.ignoredDirectoriesHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(300f))
                {
                    ui.ForgeTextField(_toolsIgnoredDirsEditor, string.Empty, onChange: ToolsTextFieldsChangedCommand, id: "tools_ign", ariaLabel: Loc.Instance["tools.limits.ignoredDirectories"]);
                }
            }

            RenderGroupDivider(ui, p, 1);
            using (ui.Row(id: "tools_shell_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["tools.shell.path"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["tools.shell.pathHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(300f))
                {
                    ui.ForgeTextField(_toolsShellPathEditor, string.Empty, onChange: ToolsTextFieldsChangedCommand, id: "tools_sh", ariaLabel: Loc.Instance["tools.shell.path"], mono: true);
                }
            }

            RenderGroupDivider(ui, p, 2);
            using (ui.Row(id: "tools_rg_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["tools.shell.ripgrep"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["tools.shell.ripgrepHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(300f))
                {
                    ui.ForgeTextField(_toolsRipgrepPathEditor, string.Empty, onChange: ToolsTextFieldsChangedCommand, id: "tools_rg", ariaLabel: Loc.Instance["tools.shell.ripgrep"], mono: true);
                }
            }

            RenderGroupDivider(ui, p, 3);
            RenderNumericRow(ui, p, Loc.Instance["tools.shell.timeout"], Loc.Instance["tools.shell.timeoutHint"], _prefs.ToolsBashTimeoutSeconds, 1, 600, 1, "tools_bash_to");
            RenderGroupDivider(ui, p, 4);
            RenderNumericRow(ui, p, Loc.Instance["tools.limits.spill"], Loc.Instance["tools.limits.spillHint"], _prefs.ChatArtifactSpillBytes, 4000, 256000, 1024, "tools_spill");
        }

        using (BeginGroupCard(ui, p, Loc.Instance["codeMode.settings.heading"], "card_tools_rc"))
        {
            using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
            {
                ui.Text(Loc.Instance["codeMode.settings.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }

            RenderGroupDivider(ui, p, 1);
            RenderNumericRow(ui, p, Loc.Instance["codeMode.settings.concurrency"], Loc.Instance["codeMode.settings.concurrencyHint"], _prefs.CodeScriptMaxConcurrentCalls, 1, 32, 1, "rc_conc");
            RenderGroupDivider(ui, p, 2);
            var minInner = Math.Max(500, _prefs.ChatArtifactSpillBytes);
            RenderNumericRow(ui, p, Loc.Instance["codeMode.settings.innerResultBytes"], Loc.Instance["codeMode.settings.innerResultBytesHint"], Math.Max(minInner, _prefs.CodeScriptInnerResultBytes), minInner, 400000, 1024, "rc_bytes");
            RenderGroupDivider(ui, p, 3);
            using (ui.Row(id: "rc_tools_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["codeMode.settings.tools"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["codeMode.settings.toolsHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(300f))
                {
                    ui.ForgeTextField(_codeScriptToolsEditor, string.Empty, onChange: ToolsTextFieldsChangedCommand, id: "rc_tools_in", ariaLabel: Loc.Instance["codeMode.settings.tools"]);
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["web.section"], "card_tools_web"))
        {
            using (ui.Row(id: "web_intro_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
            {
                ui.Text(Loc.Instance["web.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }

            RenderGroupDivider(ui, p, 1);
            RenderDropdownRow(ui, p, Loc.Instance["web.backend"], string.Empty, WebSearchBackendLabels.Value, _webSearchBackendIdx, 30, SelectWebSearchBackendCommand, minWidth: 180f, usable: _webSearchBackendUsable);
            var backend = WebSearchBackendTokens[Math.Clamp(_webSearchBackendIdx, 0, WebSearchBackendTokens.Length - 1)];
            var showsKey = string.Equals(backend, "exa", StringComparison.Ordinal)
                || string.Equals(backend, "tavily", StringComparison.Ordinal)
                || string.Equals(backend, "deepseek", StringComparison.Ordinal)
                || string.Equals(backend, "brave", StringComparison.Ordinal);
            var showsUrl = string.Equals(backend, "searxng", StringComparison.Ordinal);
            if (showsKey || showsUrl)
            {
                RenderGroupDivider(ui, p, 2);
                if (showsUrl)
                {
                    using (ui.Column(id: "web_url_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                    {
                        ui.Text(Loc.Instance["web.searxngUrl"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                        ui.ForgeTextField(_webSearchSearxngEditor, "https://searx.example.org", id: "web_searx_url", ariaLabel: Loc.Instance["web.searxngUrl"], mono: true);
                    }
                }
                else
                {
                    using (ui.Column(id: "web_key_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
                    {
                        ui.Text(Loc.Instance["web.apiKey"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                        ui.ForgePasswordField(_webSearchApiKeyEditor, Loc.Instance["web.apiKey.placeholder"], label: Loc.Instance["web.apiKey"], id: "web_api_key", ariaLabel: Loc.Instance["web.apiKey"]);
                        if (_webSearch.HasStoredApiKey)
                        {
                            ui.Text(Loc.Instance["web.apiKey.stored"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }

                        if (string.Equals(backend, "exa", StringComparison.Ordinal))
                        {
                            ui.Text(Loc.Instance["web.apiKey.optional"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }
                        else if (string.Equals(backend, "deepseek", StringComparison.Ordinal))
                        {
                            ui.Text(Loc.Instance["web.apiKey.shared"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }
                    }
                }
            }

            RenderGroupDivider(ui, p, 3);
            using (ui.Column(id: "web_actions_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                using (ui.Row().Gap(8f).ItemsCenter())
                {
                    ui.ForgeButton(Loc.Instance["web.save"], SaveWebSearchConfigCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "web_save_btn");
                    ui.ForgeButton(Loc.Instance["web.test"], TestWebSearchCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "web_test_btn");
                }

                if (!string.IsNullOrEmpty(_webSearchStatus))
                {
                    ui.Text(_webSearchStatus).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }
            }

            RenderGroupDivider(ui, p, 4);
            RenderToggleRow(ui, p, Loc.Instance["web.allowPrivate"], Loc.Instance["web.allowPrivate.hint"], _webSearch.AllowPrivateNetwork, 1, ToggleWebAllowPrivateNetCommand);
        }

        if (_toolsInventoryText.Length > 0)
        {
            ui.Text(_toolsInventoryText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
        }

        using (ui.Column().FillWidth().Gap(14f))
        {
            var toolGroupStart = 0;
            while (toolGroupStart < BuiltInToolCatalog.Length)
            {
                var groupName = BuiltInToolCatalog[toolGroupStart].Group;
                var groupEnd = toolGroupStart;
                while (groupEnd < BuiltInToolCatalog.Length && string.Equals(BuiltInToolCatalog[groupEnd].Group, groupName, StringComparison.Ordinal))
                {
                    groupEnd++;
                }

                var groupHasListed = false;
                for (var i = toolGroupStart; i < groupEnd; i++)
                {
                    if (IsBuiltInToolListed(BuiltInToolCatalog[i].Name))
                    {
                        groupHasListed = true;
                        break;
                    }
                }

                if (!groupHasListed)
                {
                    toolGroupStart = groupEnd;
                    continue;
                }

                using (BeginGroupCard(ui, p, groupName, ToolGroupCardId(toolGroupStart)))
                {
                    for (var i = toolGroupStart; i < groupEnd; i++)
                    {
                        var def = BuiltInToolCatalog[i];
                        if (!IsBuiltInToolListed(def.Name))
                        {
                            continue;
                        }

                        var isEnabled = !(_prefs.ToolsDisabled?.Contains(def.Name, StringComparer.Ordinal) ?? false);
                        using (ui.Row(id: 5000 + i).FillWidth().BorderBottom(1f, p.DividerSubtle).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(16f).ItemsCenter())
                        {
                            using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                            {
                                ui.Text(def.Name).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Ellipsis();
                                if (!def.CanDisable)
                                {
                                    ui.Text(Loc.Instance["settings.tools.required"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                                }
                            }

                            if (def.CanDisable)
                            {
                                ui.Switch(isEnabled, ToggleBuiltInToolCommand(i), ForgeThemeFactory.SwitchStyleFor(p), id: 20000 + i, label: def.Name);
                            }
                        }
                    }
                }

                toolGroupStart = groupEnd;
            }

            if (_pluginToolNames.Count > 0)
            {
                using (BeginGroupCard(ui, p, Loc.Instance["settings.tools.group.extensionTools"], "card_tools_ext_tools"))
                {
                    for (var i = 0; i < _pluginToolNames.Count; i++)
                    {
                        using (ui.Column(id: 8000 + i).FillWidth().BorderBottom(1f, p.DividerSubtle).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(2f))
                        {
                            ui.Text(_pluginToolNames[i]).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Ellipsis();
                            ui.Text(Loc.Instance["settings.tools.followsSource"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                        }
                    }
                }
            }

            if (_mcpToolNames.Count > 0)
            {
                using (BeginGroupCard(ui, p, Loc.Instance["settings.tools.group.mcp"], "card_tools_mcp_tools"))
                {
                    for (var i = 0; i < _mcpToolNames.Count; i++)
                    {
                        using (ui.Column(id: 9000 + i).FillWidth().BorderBottom(1f, p.DividerSubtle).Pad(new Edges(12f, 10f, 12f, 10f)).Gap(2f))
                        {
                            ui.Text(_mcpToolNames[i]).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Ellipsis();
                            ui.Text(i < _mcpToolDetails.Count ? _mcpToolDetails[i] : Loc.Instance["settings.tools.followsSource"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
                        }
                    }
                }
            }
        }
    }

    private bool IsBuiltInToolListed(string name)
    {
        if (string.Equals(name, "web_search", StringComparison.Ordinal))
        {
            var index = Math.Clamp(_webSearchBackendIdx, 0, _webSearchBackendUsable.Length - 1);
            return _webSearchBackendUsable[index];
        }

        if (string.Equals(name, "extension", StringComparison.Ordinal) || string.Equals(name, "run_code", StringComparison.Ordinal))
        {
            return _pluginRuntime is not null;
        }

        return true;
    }

    private static string ToolGroupCardId(int index) => index switch
    {
        0 => "card_tools_g0",
        15 => "card_tools_g15",
        22 => "card_tools_g22",
        24 => "card_tools_g24",
        35 => "card_tools_g35",
        40 => "card_tools_g40",
        49 => "card_tools_g49",
        _ => "card_tools_group",
    };

    private static string SkillScopeGroupTitle(string scope) => scope switch
    {
        "project" => Loc.Instance["skills.group.project"],
        "import" => Loc.Instance["skills.group.imported"],
        "global" => Loc.Instance["skills.group.global"],
        _ => Loc.Instance["skills.group.builtin"],
    };

    private bool IsSkillEnabled(ForgeSkillItem skill)
    {
        if (!skill.IsEffective)
        {
            return false;
        }

        var disabled = _prefs.SkillsDisabled;
        if (disabled is null)
        {
            return true;
        }

        for (var i = 0; i < disabled.Length; i++)
        {
            if (string.Equals(disabled[i], skill.Id, StringComparison.Ordinal)
                || string.Equals(disabled[i], skill.Name, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void RenderSkillsSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionSubtitle(ui, p, Loc.Instance["settings.skills.hint"]);

        using (ui.Column(id: "skills_summary_block").FillWidth().Gap(4f))
        {
            ui.Text(_skillSummaryText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            using (ui.Row(id: "skills_sources_row").FillWidth().Gap(12f).ItemsCenter())
            {
                ui.Text(_skillSourcesText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap().Grow();
                ui.ForgeButton(Loc.Instance["skills.add"], RequestAddSkillFolderCommand, tier: ForgeButtonTier.Tinted, size: ForgeButtonSize.Small, id: "skills_add");
            }
        }

        if (_skillAddOpen && _skillsAddWindowApp is null)
        {
            using (BeginGroupCard(ui, p, Loc.Instance["skills.add.heading"], "card_skills_add"))
            {
                using (ui.Column(id: "skills_add_fallback_col").FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Gap(8f))
                {
                    ui.Text(_skillAddFolder).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                    ui.Text(Loc.Instance["skills.add.hint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                    if (_skillCandidates.Count == 0)
                    {
                        ui.Text(Loc.Instance["skills.add.none"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                    }
                    else
                    {
                        for (var i = 0; i < _skillCandidates.Count; i++)
                        {
                            var c = _skillCandidates[i];
                            var addable = string.Equals(c.State, "addable", StringComparison.Ordinal);
                            var isChecked = i < _skillCandidateChecked.Count && _skillCandidateChecked[i];
                            using (ui.Row(id: 4000 + i).FillWidth().Margin(new Edges(0f, 4f, 0f, 4f)).Gap(10f).ItemsStart())
                            {
                                using (ui.Row().Margin(new Edges(0f, 2f, 0f, 0f)))
                                {
                                    ui.Checkbox(isChecked && addable, ToggleSkillCandidateCommand(i), id: 4100 + i, label: c.Name).Disabled(!addable);
                                }
                                using (ui.Column().Grow().MinWidth(0f).Gap(1f))
                                {
                                    ui.Text(c.Name).Id(4300 + i).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary).Ellipsis();
                                    if (c.Description.Length > 0)
                                    {
                                        ui.Text(c.Description).Id(4600 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                                    }

                                    ui.Text(c.Entry).Id(4700 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                                }

                                var stateText = addable
                                    ? Loc.Instance["skills.add.addable"]
                                    : string.Equals(c.State, "added", StringComparison.Ordinal)
                                        ? Loc.Instance["skills.add.added"]
                                        : c.Problem;
                                ui.Text(stateText).Id(4900 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            }
                        }
                    }

                    using (ui.Row(id: "skills_add_fallback_actions").FillWidth().Gap(8f).ItemsCenter())
                    {
                        ui.Spacer();
                        ui.ForgeButton(Loc.Instance["skills.add.cancel"], CancelAddSkillFolderCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "skills_add_cancel");
                        ui.ForgeButton(_skillAddConfirmText, ConfirmAddSkillFolderCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: SkillAddSelectedCount() == 0, id: "skills_add_confirm");
                    }
                }
            }
        }

        if (_skills.Count == 0)
        {
            ui.Text(Loc.Instance["settings.skills.empty"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted);
            return;
        }

        using (ui.Column(id: "skills_groups").FillWidth().Margin(new Edges(0f, 2f, 0f, 0f)).Gap(12f))
        {
        string[] scopes = ["project", "import", "global", "builtin"];
        for (var s = 0; s < scopes.Length; s++)
        {
            var scope = scopes[s];
            var any = false;
            for (var i = 0; i < _skills.Count; i++)
            {
                if (string.Equals(_skills[i].Scope, scope, StringComparison.Ordinal))
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                continue;
            }

            using (BeginGroupCard(ui, p, SkillScopeGroupTitle(scope), scope == "project" ? "card_skills_project" : scope == "import" ? "card_skills_import" : scope == "global" ? "card_skills_global" : "card_skills_builtin"))
            {
                var rowIndex = 0;
                for (var i = 0; i < _skills.Count; i++)
                {
                    var sk = _skills[i];
                    if (!string.Equals(sk.Scope, scope, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (rowIndex > 0)
                    {
                        RenderGroupDivider(ui, p, rowIndex);
                    }

                    rowIndex++;
                    var enabled = IsSkillEnabled(sk);
                    using (ui.Grid(id: 5800 + i).FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Columns(Track.Fr(1f), Track.Auto).Gap(12f).ItemsStart())
                    {
                        using (ui.Column(id: 5900 + i).Cell(0, 0, 1, 1).FillWidth().MinWidth(0f).Gap(3f))
                        {
                            using (ui.Row().Gap(6f).Wrap().ItemsCenter())
                            {
                                ui.Text(sk.Name).Id(6000 + i).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(enabled ? p.TextPrimary : p.TextSecondary).Ellipsis();
                                ui.ForgeGroupBadge(SkillScopeGroupTitle(sk.Scope), ForgeTone.Neutral);
                                if (sk.IsWorkflow)
                                {
                                    ui.ForgeGroupBadge(Loc.Instance["skills.workflow"], ForgeTone.Brand);
                                }
                            }

                            if (!string.IsNullOrEmpty(sk.Description))
                            {
                                ui.Text(sk.Description).Id(6100 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(enabled ? p.TextMuted : p.TextSecondary).Wrap();
                            }

                            if (!string.IsNullOrEmpty(sk.Problem))
                            {
                                ui.Text(sk.Problem).Id(6200 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusWarning).Wrap();
                            }

                            using (ui.Row().Gap(2f).Wrap().ItemsCenter())
                            {
                                if (!string.IsNullOrEmpty(sk.FilePath))
                                {
                                    var pathRow = ui.Row(id: 7000 + i, role: Role.Link, label: sk.FilePath)
                                        .Gap(4f)
                                        .Cursor(PointerCursor.Pointer)
                                        .Focusable(true)
                                        .FocusRing(true)
                                        .Tooltip(sk.FilePath)
                                        .OnClick(OpenSkillFileCommand(i));
                                    using (pathRow)
                                    {
                                        ui.Text(sk.FilePath).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.BrandAction).Ellipsis().MaxWidth(520f);
                                    }
                                }

                                if (sk.IsEffective && !string.IsNullOrEmpty(sk.FilePath))
                                {
                                    ui.ForgeIconButton(ForgeIcons.Folder, Loc.Instance["skills.reveal"], RevealSkillFolderCommand(i), size: ForgeIconButtonSize.Large, disabled: !enabled, usePrimaryInk: true, tooltip: Loc.Instance["skills.reveal"], id: 7100 + i);
                                }

                                if (string.Equals(sk.Scope, "import", StringComparison.Ordinal))
                                {
                                    ui.ForgeDangerLinkButton(Loc.Instance["skills.remove"], RemoveSkillImportCommand(i), id: 7200 + i);
                                }
                            }

                            if (sk.IsEffective)
                            {
                                if (!_skillCollectionChipStates.TryGetValue(i, out var chipState))
                                {
                                    chipState = new ChipState { MustMatch = true };
                                    _skillCollectionChipStates[i] = chipState;
                                }

                                SyncSkillCollectionChips(i, chipState);
                                ui.ChipField(
                                    chipState,
                                    _skillCollectionLabels,
                                    SkillCollectionsChangedCommand(i),
                                    placeholder: string.Empty,
                                    id: 8000 + i,
                                    label: sk.Name).FillWidth().Disabled(!enabled);
                            }
                        }

                        if (sk.IsEffective)
                        {
                            using (ui.Row().Cell(1, 0, 1, 1).Margin(new Edges(0f, 2f, 0f, 0f)).Tooltip(Loc.Instance["skills.row.enabledHint"]))
                            {
                                ui.Checkbox(enabled, ToggleSkillEnabledCommand(i), id: 6300 + i, label: sk.Name);
                            }
                        }
                    }
                }
            }
        }
        }
    }

    private static readonly ForgeLocalizedLabels McpPresetDescriptions = new(
        "settings.mcp.preset.filesystem.desc",
        "settings.mcp.preset.context7.desc",
        "settings.mcp.preset.memory.desc",
        "settings.mcp.preset.playwright.desc",
        "settings.mcp.preset.git.desc",
        "settings.mcp.preset.fetch.desc",
        "settings.mcp.preset.time.desc");

    private void RenderMcpSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionSubtitle(ui, p, Loc.Instance["settings.mcp.page.hint"]);

        using (ui.Row(id: "mcp_toolbar").FillWidth().Gap(8f).Wrap().ItemsCenter())
        {
            ui.ForgeButton(Loc.Instance["settings.mcp.page.add"], StartNewMcpServerCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "mcp_add_btn");
            ui.ForgeButton(Loc.Instance["settings.mcp.page.import"], ToggleMcpImportPanelCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "mcp_imp_btn");
            using (ui.Column(id: "mcp_presets_anchor"))
            {
                ui.ForgeButton(Loc.Instance["settings.mcp.page.presets"], ToggleDropdownCommand(35), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "mcp_presets_btn");
                if (_openDropdownId == 35)
                {
                    using (ui.ForgeFlyout(
                        ToggleDropdownCommand(35),
                        placement: PopupPlacement.Below,
                        minWidth: 360f,
                        maxWidth: 360f,
                        maxHeight: ForgeMetrics.MenuMaxHeight,
                        scrollableItems: true,
                        id: "mcp_presets_flyout"))
                    {
                        for (var i = 0; i < McpPresetLabels.Length; i++)
                        {
                            var needsPath = i < McpPresets.All.Count && McpPresets.All[i].NeedsPath;
                            var option = ui.Row(id: 3500 + i, role: Role.MenuItem, label: McpPresetLabels[i])
                                .FillWidth()
                                .MinHeight(ForgeMetrics.MenuRowMinHeight)
                                .Pad(new Edges(8f, 3f, 8f, 3f))
                                .Radius(ForgeMetrics.RadiusSm)
                                .HoverFill(p.SurfaceHover)
                                .PressedFill(p.IconButtonHover)
                                .Cursor(PointerCursor.Pointer)
                                .Focusable(true)
                                .FocusRing(true)
                                .OnClick(ApplyMcpPresetCommand(i));
                            using (option)
                            {
                                using (ui.Column().FillWidth().Gap(2f))
                                {
                                    using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                                    {
                                        ui.Text(McpPresetLabels[i]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary);
                                        if (needsPath)
                                        {
                                            using (ui.Row(id: 3800 + i).Pad(new Edges(6f, 1f, 6f, 1f)).Radius(ForgeMetrics.RadiusSm).Fill(p.SurfaceSubtle).ItemsCenter())
                                            {
                                                ui.Text(Loc.Instance["settings.mcp.preset.needsPath"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                                            }
                                        }
                                    }

                                    if (i < McpPresetDescriptions.Length)
                                    {
                                        ui.Text(McpPresetDescriptions[i]).Id(3700 + i).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                                    }
                                }
                            }
                        }
                    }
                }
            }

            ui.ForgeButton(Loc.Instance["settings.mcp.page.reload"], ReloadMcpServersCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "mcp_reload_btn");
        }

        if (_mcpDiagnostics.Count > 0)
        {
            using (ui.Column(id: "mcp_diagnostics_notice").FillWidth().Margin(new Edges(0f, 3f, 0f, 3f)).Pad(new Edges(8f, 3f, 8f, 3f)).Border(new Edges(2f, 0f, 0f, 0f), p.StatusError).Gap(2f))
            {
                ui.Text(Loc.Instance["settings.mcp.diag.title"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                for (var i = 0; i < _mcpDiagnostics.Count; i++)
                {
                    ui.Text(_mcpDiagnostics[i]).Id(i).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                }
            }
        }

        if (!string.IsNullOrEmpty(_mcpStatusMessage))
        {
            ui.Text(_mcpStatusMessage).FontSize(ForgeMetrics.FontSizeXs).TextColor(_mcpStatusIsError ? p.StatusError : p.TextMuted).Wrap();
        }

        if (_mcpServers.Count == 0)
        {
            ui.Text(Loc.Instance["settings.mcp.page.empty"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextSecondary).Wrap();
        }
        else
        {
            for (var i = 0; i < _mcpServers.Count; i++)
            {
                var srv = _mcpServers[i];
                _mcpStates.TryGetValue(srv.Name, out var state);
                var isReady = state is { Status: McpServerStatus.Ready };
                var isStarting = state is { Status: McpServerStatus.Starting };
                var isFailed = state is { Status: McpServerStatus.Failed };
                var needsSignIn = state is { NeedsSignIn: true };
                var isHttp = string.Equals(srv.Transport, Loc.Instance["settings.mcp.transport.http"], StringComparison.OrdinalIgnoreCase);
                var statusLabel = McpStatusLabelOf(srv.Name, state);
                using (ui.Column(id: i).FillWidth().Margin(new Edges(0f, 0f, 0f, 8f)).Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Clip().Pad(new Edges(14f, 10f, 14f, 10f)).Gap(6f))
                {
                    using (ui.Grid(id: 20000 + i).FillWidth().Columns(Track.Auto, Track.Fr(1f), Track.Auto, Track.Auto).Gap(10f).ItemsCenter())
                    {
                        using (ui.Row(id: 20100 + i).Gap(6f).ItemsCenter().MaxWidth(340f))
                        {
                            ui.Text(srv.Name).Id(20200 + i).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Ellipsis();
                            ui.ForgeGroupBadge(srv.Transport, ForgeTone.Neutral);
                            ui.ForgeGroupBadge(srv.IsProject ? Loc.Instance["settings.mcp.scope.project"] : Loc.Instance["settings.mcp.scope.global"], ForgeTone.Info);
                        }

                        ui.Text(statusLabel).Id(20300 + i).Cell(1, 0, 1, 1).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                        using (ui.Row(id: 20400 + i).Cell(2, 0, 1, 1).ItemsCenter())
                        {
                            ui.Switch(!srv.Disabled, ToggleMcpServerEnabledCommand(i), ForgeThemeFactory.SwitchStyleFor(p), id: 20500 + i, label: srv.Name);
                        }

                        using (ui.Row(id: 20600 + i).Cell(3, 0, 1, 1).Gap(4f).Wrap().ItemsCenter())
                        {
                            if (isReady)
                            {
                                ui.ForgeButton(Loc.Instance["settings.mcp.row.stop"], StopMcpServerCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _mcpBusy, id: 20700 + i);
                            }
                            else
                            {
                                ui.ForgeButton(Loc.Instance["settings.mcp.row.start"], StartMcpServerCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _mcpBusy, id: 20800 + i);
                            }

                            ui.ForgeButton(Loc.Instance["settings.mcp.row.restart"], RestartMcpServerCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _mcpBusy, id: 20900 + i);
                            var signedIn = _mcpManager?.IsSignedIn(srv.Name) == true;
                            if (needsSignIn)
                            {
                                ui.ForgeButton(Loc.Instance["settings.mcp.row.signIn"], SignMcpServerInCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _mcpBusy, id: 21000 + i);
                            }
                            else if (signedIn)
                            {
                                ui.ForgeButton(Loc.Instance["settings.mcp.row.signOut"], SignMcpServerOutCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _mcpBusy, id: 21100 + i);
                            }

                            ui.ForgeButton(Loc.Instance["settings.mcp.row.test"], TestMcpServerCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _mcpBusy, id: 21200 + i);
                            ui.ForgeButton(Loc.Instance["settings.mcp.row.edit"], EditMcpServerCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 21300 + i);
                            ui.ForgeDangerLinkButton(Loc.Instance["settings.mcp.row.delete"], DeleteMcpServerCommand(i), id: 21600 + i);
                        }
                    }

                    var isExpanded = _mcpExpanded.TryGetValue(srv.Name, out var details);
                    using (ui.Row(id: 21700 + i).FillWidth().ItemsCenter())
                    {
                        ui.ForgeLinkButton(isExpanded ? Loc.Instance["settings.mcp.row.collapse"] : Loc.Instance["settings.mcp.row.expand"], ToggleMcpExpandCommand(i), id: 21800 + i);
                        ui.Spacer();
                    }

                    if (isExpanded && details is not null)
                    {
                        var idBase = i * 100000;
                        using (ui.Column(id: 8100 + i).FillWidth().Gap(6f))
                        {
                            if (needsSignIn)
                            {
                                ui.Text(Loc.Instance["settings.mcp.row.needsSignIn"]).Id(8200 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                            }
                            else if (state?.LastError is { Length: > 0 } lastError)
                            {
                                ui.Text(lastError).Id(8200 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                            }

                            if (details.Stderr.Length > 0)
                            {
                                ui.Text(Loc.Instance["settings.mcp.row.stderr"]).Id(8300 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                using (ui.Column(id: 8400 + i).FillWidth().MaxHeight(160f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
                                {
                                    ui.Text(details.Stderr).Id(8500 + i).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextSecondary).Wrap();
                                }
                            }

                            using (ui.Row(id: 8600 + i).FillWidth().Gap(8f).ItemsCenter())
                            {
                                ui.Text(Loc.Instance["settings.mcp.row.cap.tools"]).Id(8700 + i).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                ui.ForgeLinkButton(Loc.Instance["settings.mcp.row.refreshTools"], RefreshMcpExpandedToolsCommand(i), disabled: _mcpBusy, id: 15000 + i);
                            }

                            if (details.ToolsLoaded && details.Tools.Count == 0)
                            {
                                ui.Text(Loc.Instance["settings.mcp.row.toolsEmpty"]).Id(8800 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                            }
                            else
                            {
                                for (var t = 0; t < details.Tools.Count; t++)
                                {
                                    var tool = details.Tools[t];
                                    using (ui.Row(id: 6000 + idBase + t).FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Gap(8f).ItemsCenter())
                                    {
                                        ui.Text(tool.Name).Id(7000 + idBase + t).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary);
                                        if (tool.Description.Length > 0)
                                        {
                                            ui.Text(tool.Description).Id(8000 + idBase + t).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Grow().Wrap();
                                        }
                                        else
                                        {
                                            ui.Spacer();
                                        }

                                        ui.ForgeGroupBadge(tool.Effect, ForgeTone.Neutral);
                                    }
                                }

                                if (details.ToolsTruncated)
                                {
                                    if (details.ToolsTruncatedText.Length == 0)
                                    {
                                        details.ToolsTruncatedText = string.Format(Loc.Instance["settings.mcp.row.toolsTruncated"], TextFormat.Number(500));
                                    }

                                    ui.Text(details.ToolsTruncatedText).Id(8900 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                }
                            }

                            if (isHttp)
                            {
                                using (ui.Row(id: 9000 + i).FillWidth().Gap(8f).ItemsCenter())
                                {
                                    ui.Text(Loc.Instance["settings.mcp.resource.title"]).Id(9100 + i).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                    ui.ForgeLinkButton(Loc.Instance["settings.mcp.resource.refresh"], RefreshMcpExpandedResourcesCommand(i), disabled: _mcpBusy, id: 15100 + i);
                                }

                                if (details.ResourceUpdatedText.Length > 0)
                                {
                                    ui.Text(details.ResourceUpdatedText).Id(9200 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                                }

                                for (var r = 0; r < details.Resources.Count; r++)
                                {
                                    var resource = details.Resources[r];
                                    using (ui.Row(id: 9000 + idBase + r).FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Gap(8f).ItemsCenter())
                                    {
                                        ui.Text(resource.Name).Id(10000 + idBase + r).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Grow().Ellipsis();
                                        if (resource.Subscribed)
                                        {
                                            ui.ForgeGroupBadge(Loc.Instance["settings.mcp.resource.subscribed"], ForgeTone.Success);
                                        }

                                        ui.ForgeLinkButton(Loc.Instance["settings.mcp.resource.read"], ReadMcpResourceCommand(i, r), disabled: _mcpBusy, id: 11000 + idBase + r);
                                        ui.ForgeLinkButton(resource.Subscribed ? Loc.Instance["settings.mcp.resource.unsubscribe"] : Loc.Instance["settings.mcp.resource.subscribe"], ToggleMcpResourceSubscriptionCommand(i, r), disabled: _mcpBusy, id: 12000 + idBase + r);
                                    }
                                }

                                if (details.ResourcesLoaded && details.Resources.Count == 0)
                                {
                                    ui.Text(Loc.Instance["settings.mcp.resource.empty"]).Id(9300 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                                }

                                if (details.ResourceReadResult.Length > 0)
                                {
                                    ui.Text(details.ResourceReadResult).Id(9400 + i).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextSecondary).Wrap();
                                }
                            }

                            if (details.TestResultText.Length > 0)
                            {
                                ui.Text(details.TestResultText).Id(9500 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            }
                        }
                    }
                }
            }
        }

        if (_isEditingMcp)
        {
            var editorTitle = _editingMcpOriginalName is null
                ? Loc.Instance["settings.mcp.editor.title.add"]
                : string.Format(Loc.Instance["settings.mcp.editor.title.edit"], _mcpNameEditor.Text.ToString());
            using (BeginGroupCard(ui, p, string.Empty, "card_mcp_editor"))
            {
                using (ui.Column().FillWidth().Pad(new Edges(14f, 12f, 14f, 12f)).Gap(8f))
                {
                    ui.Text(editorTitle).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.name"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.Column().Cell(1, 0, 1, 1).FillWidth())
                        {
                            ui.ForgeTextField(_mcpNameEditor, Loc.Instance["settings.mcp.editor.namePlaceholder"], ariaLabel: Loc.Instance["settings.mcp.editor.name"], onChange: McpEditorChangedCommand, id: "mcp_ed_name");
                        }
                    }

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.transport"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.RadioGroup(label: Loc.Instance["settings.mcp.editor.transport"]).Cell(1, 0, 1, 1).FillWidth().Direction(Axis.Row).Gap(12f).ItemsCenter())
                        {
                            ui.Radio(Loc.Instance["settings.mcp.editor.transport.stdio"], !_mcpEditorIsHttp, SetMcpEditorTransportCommand(0), id: "mcp_tr_stdio");
                            ui.Radio(Loc.Instance["settings.mcp.editor.transport.http"], _mcpEditorIsHttp, SetMcpEditorTransportCommand(1), id: "mcp_tr_http");
                        }
                    }

                    if (_mcpEditorIsHttp)
                    {
                        using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsCenter())
                        {
                            ui.Text(Loc.Instance["settings.mcp.editor.url"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column().Cell(1, 0, 1, 1).FillWidth())
                            {
                                ui.ForgeTextField(_mcpUrlEditor, Loc.Instance["settings.mcp.editor.urlPlaceholder"], ariaLabel: Loc.Instance["settings.mcp.editor.url"], onChange: McpEditorChangedCommand, id: "mcp_ed_url");
                            }
                        }
                    }
                    else
                    {
                        using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsCenter())
                        {
                            ui.Text(Loc.Instance["settings.mcp.editor.command"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column().Cell(1, 0, 1, 1).FillWidth())
                            {
                                ui.ForgeTextField(_mcpCmdEditor, Loc.Instance["settings.mcp.editor.commandPlaceholder"], ariaLabel: Loc.Instance["settings.mcp.editor.command"], onChange: McpEditorChangedCommand, id: "mcp_ed_cmd");
                            }
                        }

                        using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsStart())
                        {
                            ui.Text(Loc.Instance["settings.mcp.editor.args"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column().Cell(1, 0, 1, 1).FillWidth())
                            {
                                ui.ForgeTextArea(_mcpArgsEditor, Loc.Instance["settings.mcp.editor.argsPlaceholder"], ariaLabel: Loc.Instance["settings.mcp.editor.args"], minHeight: 54f, maxHeight: 100f, onChange: McpEditorChangedCommand, id: "mcp_ed_args");
                            }
                        }

                        using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsCenter())
                        {
                            ui.Text(Loc.Instance["settings.mcp.editor.cwd"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column().Cell(1, 0, 1, 1).FillWidth())
                            {
                                ui.ForgeTextField(_mcpCwdEditor, Loc.Instance["settings.mcp.editor.cwdPlaceholder"], ariaLabel: Loc.Instance["settings.mcp.editor.cwd"], onChange: McpEditorChangedCommand, id: "mcp_ed_cwd");
                            }
                        }
                    }

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsStart())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.env"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.Column().Cell(1, 0, 1, 1).FillWidth().Gap(4f))
                        {
                            for (var i = 0; i < _mcpEnvRows.Count; i++)
                            {
                                var row = _mcpEnvRows[i];
                                using (ui.Row(id: 5000 + i).FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Gap(6f).ItemsCenter())
                                {
                                    ui.ForgeTextField(row.Key, Loc.Instance["settings.mcp.editor.envKey"], grow: true, ariaLabel: Loc.Instance["settings.mcp.editor.envKey"], onChange: McpEditorChangedCommand, id: 5100 + i);
                                    ui.ForgeTextField(row.Value, Loc.Instance["settings.mcp.editor.envValue"], grow: true, ariaLabel: Loc.Instance["settings.mcp.editor.envValue"], onChange: McpEditorChangedCommand, id: 5200 + i);
                                    ui.ForgeButton(Loc.Instance["settings.mcp.editor.removeRow"], RemoveMcpEnvRowCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 5300 + i);
                                }
                            }

                            using (ui.Row())
                            {
                                ui.ForgeLinkButton(Loc.Instance["settings.mcp.editor.addRow"], AddMcpEnvRowCommand, id: "mcp_env_add");
                                ui.Spacer();
                            }
                        }
                    }

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsStart())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.headers"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.Column().Cell(1, 0, 1, 1).FillWidth().Gap(4f))
                        {
                            for (var i = 0; i < _mcpHeaderRows.Count; i++)
                            {
                                var row = _mcpHeaderRows[i];
                                using (ui.Row(id: 5400 + i).FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Gap(6f).ItemsCenter())
                                {
                                    ui.ForgeTextField(row.Key, Loc.Instance["settings.mcp.editor.headersKey"], grow: true, ariaLabel: Loc.Instance["settings.mcp.editor.headersKey"], onChange: McpEditorChangedCommand, id: 5500 + i);
                                    ui.ForgeTextField(row.Value, Loc.Instance["settings.mcp.editor.headersValue"], grow: true, ariaLabel: Loc.Instance["settings.mcp.editor.headersValue"], onChange: McpEditorChangedCommand, id: 5600 + i);
                                    ui.ForgeButton(Loc.Instance["settings.mcp.editor.removeRow"], RemoveMcpHeaderRowCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 5700 + i);
                                }
                            }

                            using (ui.Row())
                            {
                                ui.ForgeLinkButton(Loc.Instance["settings.mcp.editor.addRow"], AddMcpHeaderRowCommand, id: "mcp_hdr_add");
                                ui.Spacer();
                            }
                        }
                    }

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsStart())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.readOnlyTools"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.Column().Cell(1, 0, 1, 1).FillWidth())
                        {
                            ui.ForgeTextArea(_mcpReadOnlyToolsEditor, string.Empty, ariaLabel: Loc.Instance["settings.mcp.editor.readOnlyTools"], minHeight: 54f, maxHeight: 100f, onChange: McpEditorChangedCommand, id: "mcp_ed_ro");
                        }
                    }

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsCenter())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.timeout"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.Row().Cell(1, 0, 1, 1).FillWidth())
                        {
                            using (ui.Column().Width(132f))
                            {
                                ui.ForgeTextField(_mcpTimeoutEditor, string.Empty, ariaLabel: Loc.Instance["settings.mcp.editor.timeout"], onChange: McpEditorChangedCommand, id: "mcp_ed_to");
                            }
                        }
                    }

                    using (ui.Grid().FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Columns(Track.Px(150f), Track.Fr(1f)).ItemsStart())
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.saveTarget"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        using (ui.RadioGroup(label: Loc.Instance["settings.mcp.editor.saveTarget"]).Cell(1, 0, 1, 1).FillWidth().Gap(2f))
                        {
                            ui.Radio(_mcpGlobalTargetText, !_mcpEditorIsProject, SetMcpEditorScopeCommand(0), id: "mcp_ed_target_global");
                            if (_mcpHasProjectTarget)
                            {
                                ui.Radio(_mcpProjectTargetText, _mcpEditorIsProject, SetMcpEditorScopeCommand(1), id: "mcp_ed_target_project");
                            }
                        }
                    }

                    if (_mcpEditorShadowWarning.Length > 0)
                    {
                        ui.Text(_mcpEditorShadowWarning).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                    }

                    if (_mcpEditorIssues.Count > 0)
                    {
                        ui.Text(Loc.Instance["settings.mcp.editor.issue"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).UiBold();
                        for (var i = 0; i < _mcpEditorIssues.Count; i++)
                        {
                            ui.Text(_mcpEditorIssues[i]).Id(5800 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                        }
                    }

                    using (ui.Row().FillWidth().Margin(new Edges(0f, 4f, 0f, 0f)).Gap(6f).ItemsCenter())
                    {
                        ui.ForgeButton(Loc.Instance["settings.mcp.editor.save"], SaveMcpEditorCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "mcp_ed_save");
                        ui.ForgeButton(Loc.Instance["settings.mcp.editor.cancel"], CancelMcpEditorCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "mcp_ed_cancel");
                    }
                }
            }
        }

        if (_showMcpImportPanel)
        {
            using (BeginGroupCard(ui, p, string.Empty, "card_mcp_import"))
            {
                using (ui.Column().FillWidth().Pad(new Edges(14f, 12f, 14f, 12f)).Gap(8f))
                {
                    ui.Text(Loc.Instance["settings.mcp.import.title"]).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["settings.mcp.import.hint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                    using (ui.RadioGroup(label: Loc.Instance["settings.mcp.import.title"]).Direction(Axis.Row).Gap(12f).ItemsCenter())
                    {
                        ui.Radio(_mcpGlobalTargetText, !_mcpImportToProject, SetMcpImportTargetCommand(0), id: "mcp_imp_global");
                        if (_mcpHasProjectTarget)
                        {
                            ui.Radio(_mcpProjectTargetText, _mcpImportToProject, SetMcpImportTargetCommand(1), id: "mcp_imp_project");
                        }
                    }

                    var selected = 0;
                    for (var i = 0; i < _mcpImportChecked.Count; i++)
                    {
                        if (_mcpImportChecked[i])
                        {
                            selected++;
                        }
                    }

                    for (var i = 0; i < _mcpImportCandidates.Count && i < _mcpImportChecked.Count; i++)
                    {
                        var c = _mcpImportCandidates[i];
                        using (ui.Row(id: 4100 + i).FillWidth().Margin(new Edges(0f, 2f, 0f, 2f)).Gap(8f).ItemsCenter())
                        {
                            ui.Checkbox(_mcpImportChecked[i], ToggleMcpImportCandidateCommand(i), id: 4200 + i, label: c.Name);
                            ui.Text(c.Name).Id(4250 + i).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary);
                            if (c.Detail.Length > 0)
                            {
                                ui.Text(c.Detail).Id(4300 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Grow().Ellipsis();
                            }
                            else
                            {
                                ui.Spacer();
                            }
                            if (c.SourceText.Length > 0)
                            {
                                ui.ForgeGroupBadge(c.SourceText, ForgeTone.Neutral);
                            }

                            ui.ForgeGroupBadge(c.Transport == Loc.Instance["settings.mcp.transport.http"] ? Loc.Instance["settings.mcp.transport.http"] : Loc.Instance["settings.mcp.transport.stdio"], ForgeTone.Neutral);
                            if (c.AlreadyExists)
                            {
                                ui.ForgeGroupBadge(Loc.Instance["settings.mcp.import.exists"], ForgeTone.Warning);
                            }
                        }
                    }

                    if (_mcpImportProblem.Length > 0)
                    {
                        ui.Text(_mcpImportProblem).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                    }
                    else if (_mcpImportCandidates.Count == 0)
                    {
                        ui.Text(Loc.Instance["settings.mcp.import.none"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                    }
                    else
                    {
                        var selectedText = TextFormat.Number(selected);
                        var totalText = TextFormat.Number(_mcpImportCandidates.Count);
                        var summaryText = string.Format(Loc.Instance["settings.mcp.import.summary"], selectedText, totalText);
                        ui.Text(summaryText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                    }

                    using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                    {
                        ui.ForgeButton(Loc.Instance["settings.mcp.import.apply"], ApplyMcpImportCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "mcp_imp_apply");
                        ui.ForgeButton(Loc.Instance["settings.mcp.import.cancel"], CancelMcpImportCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "mcp_imp_cancel");
                    }
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["settings.mcp.pref.heading"], "card_mcp_globals"))
        {
            RenderNumericRow(ui, p, Loc.Instance["settings.mcp.pref.requestTimeout"], Loc.Instance["settings.mcp.pref.requestTimeoutHint"], _prefs.McpRequestTimeoutSeconds, 5, 600, 5, "mcp_g_to");
            RenderGroupDivider(ui, p, 1);
            RenderNumericRow(ui, p, Loc.Instance["settings.mcp.pref.reconnectDelay"], Loc.Instance["settings.mcp.pref.reconnectDelayHint"], _prefs.McpReconnectInitialDelaySeconds, 1, 60, 1, "mcp_g_rec");
            RenderGroupDivider(ui, p, 2);
            RenderNumericRow(ui, p, Loc.Instance["settings.mcp.pref.toolLimit"], Loc.Instance["settings.mcp.pref.toolLimitHint"], _prefs.McpToolSearchLimit, 0, 1000, 10, "mcp_g_lim");
            RenderGroupDivider(ui, p, 3);
            RenderNumericRow(ui, p, Loc.Instance["settings.mcp.pref.stderrLines"], Loc.Instance["settings.mcp.pref.stderrLinesHint"], _prefs.McpStderrTailLines, 20, 2000, 20, "mcp_g_tail");
        }
    }

    private void RenderExtensionsSection(Ui<Command> ui, ForgePalette p)
    {
        using (ui.Row(id: "ext_head").FillWidth().Gap(12f).ItemsCenter())
        {
            ui.Text(Loc.Instance["extensions.settings.installed"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
            ui.ForgeButton(_extRefreshing ? Loc.Instance["extensions.settings.loading"] : Loc.Instance["extensions.settings.refresh"], RefreshExtensionsCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: _extRefreshing, id: "ext_refresh_btn");
        }

        ui.Text(Loc.Instance["extensions.settings.hint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();

        if (_extUnavailable.Length > 0)
        {
            RenderNotice(ui, p, _extUnavailable, isError: false, id: "ext_unavailable_notice");
        }

        if (_extActionProblem.Length > 0)
        {
            RenderNotice(ui, p, _extActionProblem, isError: true, id: "ext_problem_notice");
        }

        if (_extUnavailable.Length > 0)
        {
            return;
        }

        if (_extensions.Count == 0)
        {
            if (!_extRefreshing)
            {
                ui.Text(Loc.Instance["extensions.settings.noInstalled"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
            }
        }
        else
        {
            for (var i = 0; i < _extensions.Count; i++)
            {
                var ext = _extensions[i];
                var cardId = i < _extensionCardIds.Count ? _extensionCardIds[i] : "card_ext_empty";
                using (ui.Column(id: cardId).FillWidth().Margin(new Edges(0f, 0f, 0f, 8f)).Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Clip())
                {
                    using (ui.Column(id: 4000 + i).FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Gap(4f))
                    {
                        using (ui.Grid(id: 4100 + i).FillWidth().Columns(Track.Auto, Track.Fr(1f), Track.Auto).Gap(8f).ItemsCenter())
                        {
                            ui.Text(ext.Id).Id(4200 + i).Cell(0, 0, 1, 1).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Selectable(true).OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand(4200 + i));
                            ui.Text(ext.Version).Id(4300 + i).Cell(1, 0, 1, 1).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                            if (string.IsNullOrEmpty(ext.Error))
                            {
                                using (ui.Row(id: 4400 + i).Cell(2, 0, 1, 1).ItemsCenter())
                                {
                                    ui.Switch(ext.Enabled, ToggleExtensionEnabledCommand(i), ForgeThemeFactory.SwitchStyleFor(p), id: 4500 + i, label: ext.Id);
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(ext.ToolsText))
                        {
                            ui.Text(ext.ToolsText).Id(4600 + i).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }

                        if (!string.IsNullOrEmpty(ext.Error))
                        {
                            ui.Text(ext.Error).Id(4700 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                        }

                        using (ui.Row(id: 4800 + i).FillWidth().Margin(new Edges(0f, 4f, 0f, 0f)).Gap(6f).Wrap().ItemsCenter())
                        {
                            if (_confirmDeleteExtIdx == i)
                            {
                                ui.ForgeDangerLinkButton(Loc.Instance["extensions.settings.deleteConfirm"], ConfirmDeleteExtensionCommand(i), id: "ext_del_ok");
                                ui.ForgeButton(Loc.Instance["extensions.settings.cancel"], CancelDeleteExtensionCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "ext_del_no");
                            }
                            else
                            {
                                ui.ForgeDangerLinkButton(Loc.Instance["extensions.settings.delete"], RequestDeleteExtensionCommand(i), id: "ext_del");
                            }
                        }
                    }
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["extensions.settings.repository"], "card_ext_repo"))
        {
            using (ui.Column(id: "ext_repo_col").FillWidth().Pad(new Edges(14f, 12f, 14f, 12f)).Gap(8f))
            {
                var hasRepoUrl = !string.IsNullOrWhiteSpace(_prefs.ExtensionRepositoryUrl);
                using (ui.Row(id: "ext_repo_url_row").FillWidth().Gap(8f).ItemsCenter())
                {
                    ui.ForgeTextField(_extRepoUrlEditor, Loc.Instance["extensions.settings.repositoryUrl"], grow: true, onChange: ExtensionRepoUrlChangedCommand, id: "ext_repo_in", ariaLabel: Loc.Instance["extensions.settings.repositoryUrl"]);
                    ui.ForgeButton(_extRepoBrowsing ? Loc.Instance["extensions.settings.repositoryLoading"] : Loc.Instance["extensions.settings.repositoryBrowse"], BrowseExtensionRepositoryCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: _extRepoBrowsing || !hasRepoUrl, id: "ext_repo_browse");
                }

                using (ui.Row(id: "ext_zip_row").FillWidth())
                {
                    ui.ForgeButton(Loc.Instance["extensions.settings.installLocalZip"], InstallLocalExtensionZipCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "ext_zip_btn");
                    ui.Spacer();
                }

                if (_extRepoProblem.Length > 0)
                {
                    RenderNotice(ui, p, _extRepoProblem, isError: true, id: "ext_repo_problem_notice");
                }
            }
        }

        if (_extRepoPackages.Count > 0)
        {
            using (ui.Column(id: "ext_repo_list").FillWidth().Margin(new Edges(0f, 8f, 0f, 0f)))
            {
                for (var i = 0; i < _extRepoPackages.Count; i++)
                {
                    var pkg = _extRepoPackages[i];
                    var isInstalling = _extInstallingIds.Contains(pkg.Id);
                    var installedVersion = _extInstalledVersions.TryGetValue(pkg.Id, out var v) ? v : null;
                    var compare = ExtensionRepositoryService.CompareVersions(installedVersion, pkg.Version);
                    var isUpdate = compare == VersionComparison.Older;
                    var isInstalled = compare is VersionComparison.Same or VersionComparison.Newer;
                    var canInstall = compare is VersionComparison.Older or VersionComparison.Incomparable;
                    var pkgCardId = i < _extRepoCardIds.Count ? _extRepoCardIds[i] : "card_ext_pkg_empty";
                    using (ui.Column(id: pkgCardId).FillWidth().Margin(new Edges(0f, 0f, 0f, 8f)).Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Clip())
                    {
                        using (ui.Column(id: 5000 + i).FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Gap(3f))
                        {
                            using (ui.Grid(id: 5100 + i).FillWidth().Columns(Track.Auto, Track.Fr(1f), Track.Auto, Track.Auto).Gap(8f).ItemsCenter())
                            {
                                ui.Text(pkg.Id).Id(5200 + i).Cell(0, 0, 1, 1).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary).Selectable(true).OnContextMenuCommand(ForgeTextContextMenu.SelectableCommand(5200 + i));
                                ui.Text(pkg.Version).Id(5300 + i).Cell(1, 0, 1, 1).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Ellipsis();
                                using (ui.Column(id: 6300 + i).Cell(2, 0, 1, 1))
                                {
                                    ui.ForgeButton(isUpdate ? Loc.Instance["extensions.settings.repositoryUpdate"] : Loc.Instance["extensions.settings.repositoryInstall"], InstallRepositoryPackageCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, disabled: isInstalling || !canInstall, id: 5400 + i);
                                }

                                if (isInstalling)
                                {
                                    using (ui.Column(id: 6400 + i).Cell(3, 0, 1, 1))
                                    {
                                        ui.ForgeButton(Loc.Instance["extensions.settings.repositoryCancel"], CancelExtensionInstallCommand(pkg.Id), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 5500 + i);
                                    }
                                }
                            }

                            ui.Text(pkg.Title.Length > 0 ? pkg.Title : pkg.Id).Id(5600 + i).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Wrap();

                            if (pkg.Description.Length > 0)
                            {
                                ui.Text(pkg.Description).Id(5700 + i).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                            }

                            if (isInstalled && installedVersion is not null)
                            {
                                ui.Text(ExtensionInstalledText(installedVersion)).Id(5800 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                            }

                            if (isInstalling && _extProgressTexts.TryGetValue(pkg.Id, out var progressText))
                            {
                                ui.Text(progressText).Id(5900 + i).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                            }
                        }
                    }
                }
            }
        }
        else if (!_extRepoBrowsing && _extRepoProblem.Length == 0)
        {
            ui.Text(Loc.Instance["extensions.settings.repositoryNoPackages"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Margin(new Edges(0f, 6f, 0f, 0f));
        }
    }

    private sealed class ExtDownloadProgress(ForgeSettingsWindowApp owner, string packageId) : IProgress<RepositoryDownloadProgress>
    {
        public void Report(RepositoryDownloadProgress value)
        {
            owner._extPendingProgress[packageId] = (value.BytesReceived, value.TotalBytes ?? 0);
            owner.Post(owner.ExtensionInstallProgressCommand(packageId));
        }
    }
}
