using System.Globalization;
using CushtyUI;
using Forge.Abstractions;
using CushtyUI.Platform;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Core.Prompts.Templates;
using Forge.Core.Providers;
using Forge.IO;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private static readonly string[] ProtocolChoices = ["openai-compatible", "anthropic", "openai-responses", "google-gemini"];
    private static readonly ForgeLocalizedLabels ProtocolLabels = new("providers.protocol.openaiCompatible", "providers.protocol.anthropic", "providers.protocol.openaiResponses", "providers.protocol.googleGemini");
    private static readonly ForgeLocalizedLabels CacheTtlLabels = new("providers.cacheTtl.auto", "providers.cacheTtl.short", "providers.cacheTtl.long");
    private static readonly string[] CacheTtlTokens = ["auto", "5m", "1h"];
    private static readonly string[] ThinkingLabels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] CompactionThinkingLabels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] AgentBuiltinIds = ["main", "scout", "worker", "plan", "reviewer"];
    private static readonly ForgeLocalizedLabels AgentBuiltinTitles = new("providers.agents.main", "providers.agents.scout", "providers.agents.worker", "providers.agents.plan", "providers.agents.reviewer");
    private static readonly ForgeLocalizedLabels PromptKindLabels = new("prompts.kind.command", "prompts.kind.agent");
    private static readonly string[] PromptKindTokens = ["command", "agent"];
    private static readonly ForgeLocalizedLabels PromptScopeLabels = new("prompts.scope.global", "prompts.scope.project");
    private static readonly ForgeLocalizedLabels PromptGlobalScopeLabels = new("prompts.scope.global");

    private static readonly string[] BuiltInOrder = ["anthropic", "openai", "github-copilot", "openrouter", "kimi-for-coding", "meta", "xai", "google-gemini", "google-vertex"];

    // Provider state
    private int _selectedProviderIdx;
    private int _providerProtocolIdx;
    private int _providerAuthModeIdx; // 0 = secret, 1 = envVar
    private string _providerPresetId = ProviderPresets.CustomId;
    private bool _providerIsAcp;
    private bool _isCreatingNewProvider;
    private bool _isEditingProvider;
    private bool _providerSaving;
    private int _providerRowTtlSaveVersion;
    private bool _confirmDeleteProvider;
    private int _providerTestState; // 0 = untested, 1 = testing, 2 = passed
    private int _providerTestVersion;
    private string _providerExistingAuthKind = "api-key";
    private string? _providerDraftId;
    private List<string>? _providerTestedModels;
    private string _providerLocationHint = string.Empty;
    private CancellationTokenSource? _providerTestCts;
    private string _providerTestStatus = string.Empty;
    private string _providerProblem = string.Empty;
    private bool _providerFieldErrorsVisible;
    private string _provNameError = string.Empty;
    private string _provAcpCommandError = string.Empty;
    private string _provBaseUrlError = string.Empty;
    private string _provKeyError = string.Empty;
    private string _provHeadersError = string.Empty;
    private string _provVertexError = string.Empty;
    private string _provMaxOutError = string.Empty;
    private string _providerTestFingerprint = string.Empty;
    private string _providerDeleteId = string.Empty;
    private string _providerDeleteName = string.Empty;
    private string _providerDeleteMessage = string.Empty;
    private readonly List<(string Id, string Name)> _removedProviders = [];
    private bool _modelMetaOpen;
    private string _modelMetaProviderId = string.Empty;
    private string _modelMetaTitle = string.Empty;
    private string _modelMetaStatus = string.Empty;
    private bool _modelMetaStatusError;
    private bool _modelMetaBusy;
    private bool _modelMetaShowCacheWrite;
    private int _modelMetaEditRow = -1;
    private int _modelMetaEditField = -1;
    private readonly List<ModelMetaRowState> _modelMetaRows = [];
    private bool _loginOpen;
    private int _loginKind;
    private string _loginPresetId = string.Empty;
    private string _loginTitle = string.Empty;
    private string _loginHint = string.Empty;
    private string _loginCode = string.Empty;
    private string _loginCodeText = string.Empty;
    private string _loginCodeHint = string.Empty;
    private string _loginState = string.Empty;
    private string _loginError = string.Empty;
    private bool _loginBusy;
    private int _loginVersion;
    private CancellationTokenSource? _loginCts;
    private string _catalogSyncStatus = Loc.Instance["modelCatalog.never"];
    private string _catalogProblem = string.Empty;
    private bool _catalogBusy;
    private ForgeModelCatalogRefreshService? _ownedModelCatalogRefresh;
    private ForgeModelCatalogRefreshService? _catalogRefreshService;
    private bool _catalogUrlHadFocus;
    private bool _defaultContextWindowHadFocus;
    private string _verificationWorkspacePathText = string.Empty;
    private string _verificationProblemText = string.Empty;
    private string _providerModelStatsText = string.Empty;
    private bool _hasReadyProvider;
    private readonly Dictionary<string, ProviderRowCache> _providerRowCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextEditor _provAcpEnvEditor = new() { Multiline = true };
    private readonly TextEditor _provAcpDataDirEditor = new() { Multiline = false };
    private readonly TextEditor _modelMetaCellEditor = new() { Multiline = false };

    // Agents state
    private string _agentProblem = string.Empty;
    private string _compactionProblem = string.Empty;
    private bool _compactionBufferHadFocus;

    // Prompts state
    private const string PromptCommandSkeleton = "---\ndescription: \n---\n";
    private const string PromptAgentSkeleton = "---\nname: \ndescription: \n---\n";
    private readonly List<ForgePromptItem> _promptItems = [];
    private readonly List<string> _promptProblems = [];
    private int _promptFilterIdx; // 0=All, 1=BuiltIn, 2=Custom
    private int _selectedPromptIdx;
    private bool _isCreatingPrompt;
    private bool _confirmDeletePrompt;
    private int _newPromptKindIdx;
    private int _newPromptScopeIdx;
    private string _promptStatus = string.Empty;
    private bool _promptStatusIsError;
    private string _promptListProblem = string.Empty;
    private bool _promptDirty;
    private bool _promptDiscardArmed;
    private int _promptDiscardTarget = -2;
    private int _promptReloadVersion;
    private int _promptValidationVersion;
    private CancellationTokenSource? _promptValidationCts;

    private sealed record PromptLoadResult(List<ForgePromptItem> Items, string? ListProblem);

    // Verification state
    private bool _verificationWorkspaceScope;

    // Pre-allocated editors for Group 2
    private readonly TextEditor _catalogUrlEditor = new() { Multiline = false };
    private readonly TextEditor _provIdEditor = new() { Multiline = false };
    private readonly TextEditor _provNameEditor = new() { Multiline = false };
    private readonly TextEditor _provBaseUrlEditor = new() { Multiline = false };
    private readonly TextEditor _provApiKeyEditor = new() { Multiline = false };
    private readonly TextEditor _provEnvVarEditor = new() { Multiline = false };
    private readonly TextEditor _provMaxOutEditor = new() { Multiline = false };
    private readonly TextEditor _provHeadersEditor = new() { Multiline = true };
    private readonly TextEditor _provAcpCmdEditor = new() { Multiline = false };
    private readonly TextEditor _provAcpArgsEditor = new() { Multiline = false };
    private readonly TextEditor _provVertexProjEditor = new() { Multiline = false };
    private readonly TextEditor _provVertexLocEditor = new() { Multiline = false };

    private readonly TextEditor _defaultContextWindowEditor = new() { Multiline = false };
    private readonly TextEditor _compactionKeepTokensEditor = new() { Multiline = false };
    private readonly TextEditor _compactionBufferEditor = new() { Multiline = false };

    private readonly TextEditor _promptIdEditor = new() { Multiline = false };
    private readonly TextEditor _promptContentEditor = new() { Multiline = true };

    private void SyncAgentEditorsFromState()
    {
        _catalogUrlEditor.SetText(_modelCatalog.SourceUrl);
        _catalogProblem = string.Empty;
        _catalogBusy = false;
        RefreshCatalogStatusFromDisk();
        RefreshVerificationTexts();
        _defaultContextWindowEditor.SetText(_modelCatalog.DefaultContextWindow);
        _defaultContextWindowHadFocus = false;
        _compactionKeepTokensEditor.SetText(_compaction.KeepTokens.ToString(CultureInfo.InvariantCulture));
        _compactionBufferEditor.SetText(_compaction.Buffer);
        _compactionProblem = string.Empty;
        _compactionBufferHadFocus = false;
        _modelPickerCatalogView = LoadModelCatalogViewFor(DataDir);

        RefreshProviderProblemFromStore();
        SyncProviderFormFromSelection();

        if (_host is null)
        {
            ReloadPromptItemsSync();
        }

        ReloadAgentPromptEntries();
        RebuildAgentRows();
        RefreshCompactionPickerSteps();
    }

    private void ReloadAgentsSectionFromDisk()
    {
        _agentDefaults = ForgeSettingsStore.LoadAgentDefaults(SettingsPath);
        _compaction = ForgeSettingsStore.LoadCompactionSettings(SettingsPath);
        _modelCatalog = ForgeSettingsStore.LoadModelCatalogSettings(SettingsPath);
        _agentProblem = string.Empty;
        _compactionProblem = string.Empty;
        _defaultContextWindowEditor.SetText(_modelCatalog.DefaultContextWindow);
        _defaultContextWindowHadFocus = false;
        _compactionKeepTokensEditor.SetText(_compaction.KeepTokens.ToString(CultureInfo.InvariantCulture));
        _compactionBufferEditor.SetText(_compaction.Buffer);
        _compactionBufferHadFocus = false;
        RefreshCatalogStatusFromDisk();
        ReloadAgentPromptEntries();
        RebuildAgentRows();
        RefreshCompactionPickerSteps();
    }

    private readonly List<(string Id, string Name)> _agentPromptEntries = [];

    private void ReloadAgentPromptEntries()
    {
        _agentPromptEntries.Clear();
        _agentPromptEntries.AddRange(ForgeSettingsStore.LoadPromptAgentEntries(DataDir, null));
    }

    private void RefreshRemovedProviders()
    {
        _removedProviders.Clear();
        if (string.IsNullOrWhiteSpace(SettingsPath))
        {
            return;
        }

        _removedProviders.AddRange(ForgeSettingsStore.ListRemovedProviders(SettingsPath));
    }

    private sealed class AgentRowView
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public string InheritedText = string.Empty;
        public IReadOnlyList<ThinkingEffort> ThinkingSteps = PickerOffOnlySteps;
        public int ThinkingIndex;
    }

    private readonly List<AgentRowView> _agentRows = [];

    private void RebuildAgentRows()
    {
        _agentRows.Clear();
        for (var i = 0; i < AgentBuiltinIds.Length; i++)
        {
            _agentRows.Add(new AgentRowView { Id = AgentBuiltinIds[i], Title = AgentBuiltinTitles[i] });
        }

        for (var i = 0; i < _agentPromptEntries.Count; i++)
        {
            var entry = _agentPromptEntries[i];
            if (entry.Id.Length == 0 || string.Equals(entry.Id, "compaction", StringComparison.Ordinal))
            {
                continue;
            }

            var exists = false;
            for (var r = 0; r < _agentRows.Count; r++)
            {
                if (string.Equals(_agentRows[r].Id, entry.Id, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                _agentRows.Add(new AgentRowView { Id = entry.Id, Title = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name });
            }
        }

        if (_modelPickerFor >= 0)
        {
            _modelPickerFor = -1;
        }

        RefreshAgentInheritedTexts();
    }

    private void RefreshAgentInheritedTexts()
    {
        for (var i = 0; i < _agentRows.Count; i++)
        {
            _agentRows[i].InheritedText = AgentInheritedLabel(_agentRows[i].Id);
            RefreshAgentPickerSteps(_agentRows[i]);
        }
    }

    private string AgentInheritedLabel(string agentId)
    {
        if (string.Equals(agentId, "reviewer", StringComparison.OrdinalIgnoreCase))
        {
            if (_agentDefaults.ContainsKey("main"))
            {
                return string.Format(Loc.Instance["providers.agents.inheritMain"], Loc.Instance["providers.agents.main"]);
            }

            return HasConnectedProvider() ? Loc.Instance["providers.agents.inheritFirst"] : Loc.Instance["providers.agents.notSet"];
        }

        if (!string.Equals(agentId, "worker", StringComparison.Ordinal) && _agentDefaults.ContainsKey("worker"))
        {
            return string.Format(Loc.Instance["providers.agents.inheritWorker"], Loc.Instance["providers.agents.worker"]);
        }

        return HasConnectedProvider() ? Loc.Instance["providers.agents.inheritFirst"] : Loc.Instance["providers.agents.notSet"];
    }

    private List<ForgeEditableProvider>? _standaloneEditableProviders;

    private IReadOnlyList<ForgeEditableProvider> CurrentEditableProviders()
    {
        if (_host is not null)
        {
            return _host.EditableProviders;
        }

        return _standaloneEditableProviders ??= ForgeSettingsStore.ListEditableProviders(SettingsPath, DataDir);
    }

    private void InvalidateStandaloneProviders() => _standaloneEditableProviders = null;

    private bool HasConnectedProvider() => CurrentEditableProviders().Count > 0;

    private static bool IsSubscriptionAuthKind(string? authKind) => authKind is
        "github-copilot" or "kimi-code" or "xai-subscription" or "meta-subscription" or "chatgpt-subscription";

    private void ClearProviderFieldErrors()
    {
        _providerFieldErrorsVisible = false;
        _provNameError = string.Empty;
        _provAcpCommandError = string.Empty;
        _provBaseUrlError = string.Empty;
        _provKeyError = string.Empty;
        _provHeadersError = string.Empty;
        _provVertexError = string.Empty;
        _provMaxOutError = string.Empty;
    }

    private void RefreshProviderProblemFromStore()
    {
        _providerProblem = ForgeSettingsStore.GetProviderSettingsProblem(SettingsPath, DataDir) ?? string.Empty;
    }

    private void SyncProviderFormFromSelection()
    {
        CancelProviderTest();
        ClearProviderFieldErrors();
        InvalidateStandaloneProviders();
        var providers = CurrentEditableProviders();
        if (providers is not { Count: > 0 })
        {
            _selectedProviderIdx = 0;
            _isCreatingNewProvider = true;
            _isEditingProvider = false;
            ClearProviderForm();
            RecalculateProviderModelStats();
            return;
        }

        _selectedProviderIdx = Math.Clamp(_selectedProviderIdx, 0, providers.Count - 1);
        _isCreatingNewProvider = false;
        var prov = providers[_selectedProviderIdx];
        _provIdEditor.SetText(prov.Id);
        _provNameEditor.SetText(prov.Name);
        _provBaseUrlEditor.SetText(prov.BaseUrl);
        _provApiKeyEditor.SetText(string.Empty);
        _provEnvVarEditor.SetText(prov.ApiKeyEnv ?? string.Empty);
        _provMaxOutEditor.SetText(prov.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        _provHeadersEditor.SetText(prov.CustomHeaders);
        _provAcpCmdEditor.SetText(prov.AcpCommand);
        _provAcpArgsEditor.SetText(prov.AcpArgs);
        _provAcpEnvEditor.SetText(prov.AcpEnvironment);
        _provAcpDataDirEditor.SetText(prov.AcpDataDir);
        _provVertexProjEditor.SetText(prov.VertexProject);
        _provVertexLocEditor.SetText(prov.VertexLocation);
        _providerPresetId = string.IsNullOrWhiteSpace(prov.PresetId) ? ProviderPresets.CustomId : prov.PresetId;
        _providerIsAcp = prov.IsAcp || string.Equals(prov.Protocol, "acp", StringComparison.OrdinalIgnoreCase);
        _providerExistingAuthKind = string.IsNullOrWhiteSpace(prov.AuthKind) ? "api-key" : prov.AuthKind;
        _providerDraftId = null;

        var protoIdx = Array.FindIndex(ProtocolChoices, c => string.Equals(c, prov.Protocol, StringComparison.OrdinalIgnoreCase));
        _providerProtocolIdx = protoIdx >= 0 ? protoIdx : 0;
        _providerAuthModeIdx = string.IsNullOrWhiteSpace(prov.ApiKeyEnv) ? 0 : 1;
        _providerTestState = 2;
        _providerTestedModels = null;
        _providerTestFingerprint = TryBuildProviderCandidate(out var initialCandidate, out _, out _)
            ? ComputeProviderFingerprint(initialCandidate, null)
            : string.Empty;
        _providerTestStatus = string.Empty;
        UpdateProviderLocationHint();
        RecalculateProviderModelStats();
    }

    private void RecalculateProviderModelStats()
    {
        _providerRowCache.Clear();
        _hasReadyProvider = false;
        var providers = CurrentEditableProviders();
        if (providers.Count == 0)
        {
            _providerModelStatsText = string.Format(
                Loc.Instance["providers.section.modelStats"],
                TextFormat.Number(0),
                TextFormat.Number(0));
            return;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < providers.Count; i++)
        {
            var p = providers[i];
            var models = ForgeProviderProbe.EffectiveModels(DataDir, p);
            for (var m = 0; m < models.Count; m++)
            {
                if (!string.IsNullOrWhiteSpace(models[m]))
                {
                    names.Add(models[m]);
                }
            }

            var rowCache = BuildProviderRowCache(p, models.Count);
            _providerRowCache[p.Id] = rowCache;
            if (rowCache.StatusKind == ProviderRowStatusKind.Ready)
            {
                _hasReadyProvider = true;
            }
        }

        var hidden = _prefs.ModelsHidden;
        var visible = 0;
        foreach (var name in names)
        {
            if (hidden is null || Array.IndexOf(hidden, name) < 0)
            {
                visible++;
            }
        }

        _providerModelStatsText = string.Format(
            Loc.Instance["providers.section.modelStats"],
            TextFormat.Number(visible),
            TextFormat.Number(names.Count));
    }

    private void ClearProviderForm()
    {
        ClearProviderFieldErrors();
        _provIdEditor.SetText(string.Empty);
        _provNameEditor.SetText(string.Empty);
        _provBaseUrlEditor.SetText(string.Empty);
        _provApiKeyEditor.SetText(string.Empty);
        _provEnvVarEditor.SetText(string.Empty);
        _provMaxOutEditor.SetText(string.Empty);
        _provHeadersEditor.SetText(string.Empty);
        _provAcpCmdEditor.SetText(string.Empty);
        _provAcpArgsEditor.SetText(string.Empty);
        _provAcpEnvEditor.SetText(string.Empty);
        _provAcpDataDirEditor.SetText(string.Empty);
        _provVertexProjEditor.SetText(string.Empty);
        _provVertexLocEditor.SetText(string.Empty);
        _providerPresetId = ProviderPresets.CustomId;
        _providerProtocolIdx = 0;
        _providerAuthModeIdx = 0;
        _providerIsAcp = false;
        _providerExistingAuthKind = "api-key";
        _providerTestState = 0;
        _providerTestedModels = null;
        _providerTestFingerprint = string.Empty;
        _providerDraftId = null;
        _providerProblem = string.Empty;
        _providerTestStatus = string.Empty;
        _providerLocationHint = string.Empty;
    }

    private void CancelProviderTest()
    {
        _providerTestVersion++;
        var cts = _providerTestCts;
        _providerTestCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void MarkProviderUntested()
    {
        if (_providerTestState == 1)
        {
            CancelProviderTest();
            _providerTestState = 0;
            _providerTestedModels = null;
            _providerTestStatus = string.Empty;
            return;
        }

        if (_providerTestState == 2)
        {
            _providerTestState = 0;
            _providerTestedModels = null;
            _providerTestStatus = string.Empty;
        }
    }

    private void UpdateProviderLocationHint()
    {
        var location = _provVertexLocEditor.Text.ToString().Trim();
        var host = GoogleEndpoints.TryHost(location, out var resolved) ? resolved : "—";
        _providerLocationHint = string.Format(Loc.Instance["providers.editor.locationHint"], host);
    }

    internal void RefreshProviderEditorLocalizedState()
    {
        UpdateProviderLocationHint();
        if (_providerFieldErrorsVisible)
        {
            TryBuildProviderCandidate(out _, out _, out _);
        }
    }

    private static string ProviderProtocolToken(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => "anthropic",
        ProviderProtocol.OpenAiResponses => "openai-responses",
        ProviderProtocol.GoogleGemini => "google-gemini",
        ProviderProtocol.Acp => "acp",
        _ => "openai-compatible",
    };

    // ─── Commands: Provider ─────────────────────────────────────────────────
    [Command]
    private void SelectProvider(int idx)
    {
        _selectedProviderIdx = Math.Max(0, idx);
        _confirmDeleteProvider = false;
        _providerTestStatus = string.Empty;
        _isEditingProvider = true;
        _isCreatingNewProvider = false;
        SyncProviderFormFromSelection();
        ShowProviderEditorWindow();
    }

    [Command]
    private void SelectProviderProtocol(int idx)
    {
        _providerProtocolIdx = Math.Clamp(idx, 0, ProtocolChoices.Length - 1);
        _openDropdownId = 0;
        MarkProviderUntested();
    }

    [Command]
    private void ToggleProviderKeyIsSecret()
    {
        _providerAuthModeIdx = _providerAuthModeIdx == 0 ? 1 : 0;
        if (_providerAuthModeIdx == 0)
        {
            _provApiKeyEditor.SetText(string.Empty);
        }
        else
        {
            var preset = ProviderPresets.FindOrDefault(_providerPresetId);
            _provEnvVarEditor.SetText(preset.EnvironmentVariable ?? string.Empty);
        }

        MarkProviderUntested();
        if (_providerFieldErrorsVisible)
        {
            TryBuildProviderCandidate(out _, out _, out _);
        }
    }

    [Command]
    private void ProviderFormChanged()
    {
        MarkProviderUntested();
        if (string.Equals(_providerPresetId, ProviderPresets.VertexId, StringComparison.Ordinal))
        {
            UpdateProviderLocationHint();
        }

        if (_providerFieldErrorsVisible)
        {
            TryBuildProviderCandidate(out _, out _, out _);
        }
    }

    [Command]
    private void ProviderLayoutChanged()
    {
        if (_providerFieldErrorsVisible)
        {
            TryBuildProviderCandidate(out _, out _, out _);
        }
    }

    [Command]
    private void ProviderVertexLocationChanged()
    {
        MarkProviderUntested();
        UpdateProviderLocationHint();
        if (_providerFieldErrorsVisible)
        {
            TryBuildProviderCandidate(out _, out _, out _);
        }
    }

    [Command]
    private void CancelProviderEdit()
    {
        CancelProviderEditCore();
        CloseProviderEditorWindowOnly();
    }

    private void CancelProviderEditCore()
    {
        CancelProviderTest();
        _providerProblem = string.Empty;
        _providerTestStatus = string.Empty;
        _providerTestState = 0;
        _providerTestedModels = null;
        _confirmDeleteProvider = false;
        _isEditingProvider = false;
        _isCreatingNewProvider = false;
        _providerDraftId = null;
        SyncProviderFormFromSelection();
    }

    [Command]
    private void StartNewProvider()
    {
        CancelProviderTest();
        _isCreatingNewProvider = true;
        _isEditingProvider = true;
        _confirmDeleteProvider = false;
        _providerProblem = string.Empty;
        _providerTestStatus = string.Empty;
        _providerTestState = 0;
        _providerTestedModels = null;
        ClearProviderForm();
        ShowProviderEditorWindow();
    }

    [Command]
    private void StartBuiltInApiKey(int presetIdx)
    {
        if (presetIdx < 0 || presetIdx >= BuiltInOrder.Length)
        {
            return;
        }

        var preset = ProviderPresets.Find(BuiltInOrder[presetIdx]);
        if (preset is null)
        {
            return;
        }

        CancelProviderTest();
        ClearProviderForm();
        _isCreatingNewProvider = true;
        _isEditingProvider = true;
        _confirmDeleteProvider = false;
        _providerPresetId = preset.Id;
        _providerIsAcp = false;
        _provIdEditor.SetText(UniqueProviderId(preset.Id));
        _provNameEditor.SetText(preset.DisplayName);
        _provBaseUrlEditor.SetText(preset.BaseUrl);
        _provEnvVarEditor.SetText(preset.EnvironmentVariable ?? string.Empty);
        _providerProtocolIdx = Math.Max(0, Array.FindIndex(ProtocolChoices, c => string.Equals(c, ProviderProtocolToken(preset.Protocol), StringComparison.Ordinal)));
        _providerAuthModeIdx = 0;
        _providerTestState = 0;
        UpdateProviderLocationHint();
        ShowProviderEditorWindow();
    }

    [Command]
    private void StartBuiltInLogin(int presetIdx)
    {
        if (presetIdx < 0 || presetIdx >= BuiltInOrder.Length)
        {
            return;
        }

        var preset = ProviderPresets.Find(BuiltInOrder[presetIdx]);
        if (preset is null)
        {
            return;
        }

        CancelLogin();
        _loginOpen = true;
        _loginPresetId = preset.Id;
        _loginTitle = string.Format(Loc.Instance["providers.login.title"], preset.DisplayName);
        _loginState = string.Empty;
        _loginError = string.Empty;
        _loginCode = string.Empty;
        _loginCodeText = string.Empty;
        _loginCodeHint = string.Empty;
        _loginBusy = false;
        if (preset.Auth.HasFlag(ProviderAuthOptions.GitHubCopilot))
        {
            _loginHint = Loc.Instance["providers.editor.copilotHint"];
            _loginKind = 0;
        }
        else if (preset.Auth.HasFlag(ProviderAuthOptions.KimiCode))
        {
            _loginHint = Loc.Instance["providers.login.kimiHint"];
            _loginKind = 1;
        }
        else if (preset.Auth.HasFlag(ProviderAuthOptions.XAiSubscription))
        {
            _loginHint = Loc.Instance["providers.login.xaiHint"];
            _loginKind = 2;
        }
        else if (preset.Auth.HasFlag(ProviderAuthOptions.MetaSubscription))
        {
            _loginHint = Loc.Instance["providers.login.metaHint"];
            _loginKind = 3;
        }
        else if (preset.Auth.HasFlag(ProviderAuthOptions.ChatGptSubscription))
        {
            _loginHint = Loc.Instance["providers.login.chatGptHint"];
            _loginKind = 4;
        }
        else
        {
            _loginHint = Loc.Instance["providers.login.openRouterHint"];
            _loginKind = 5;
        }
    }

    private void CancelLogin()
    {
        _loginVersion++;
        var cts = _loginCts;
        _loginCts = null;
        cts?.Cancel();
    }

    [Command]
    private void CloseProviderLogin()
    {
        CancelLogin();
        _loginOpen = false;
        _loginBusy = false;
        _loginError = string.Empty;
        _loginState = string.Empty;
        _loginCode = string.Empty;
        _loginCodeText = string.Empty;
    }

    [Command]
    private async void StartProviderLogin()
    {
        if (_loginBusy)
        {
            return;
        }

        var preset = ProviderPresets.Find(_loginPresetId);
        if (preset is null)
        {
            return;
        }

        if (!CanPersist)
        {
            _loginError = Loc.Instance["providers.store.saveFailed"];
            return;
        }

        var kind = _loginKind;
        var providerId = UniqueProviderId(preset.Id);
        var authKind = kind switch
        {
            0 => "github-copilot",
            1 => "kimi-code",
            2 => "xai-subscription",
            3 => "meta-subscription",
            4 => "chatgpt-subscription",
            _ => "api-key",
        };
        var version = ++_loginVersion;
        var cts = new CancellationTokenSource();
        _loginCts = cts;
        _loginBusy = true;
        _loginError = string.Empty;
        _loginCode = string.Empty;
        _loginCodeText = string.Empty;
        _loginState = kind == 5 ? Loc.Instance["providers.login.openRouterWaiting"] : Loc.Instance["providers.editor.deviceCodeWaiting"];
        var storedSecretReference = (string?)null;
        try
        {
            void ShowCode(string code)
            {
                if (version == _loginVersion && _loginOpen)
                {
                    _loginCode = code;
                    _loginCodeText = FormatProviderLoginCode(kind, code);
                }
            }

            void OpenUrl(string url)
            {
                if (version == _loginVersion && _loginOpen)
                {
                    OpenExternalUrl(url);
                }
            }

            switch (kind)
            {
                case 0:
                    await ForgeProviderAuthService
                        .SignInCopilotAsync(DataDir, providerId, ShowCode, OpenUrl, cts.Token)
                        .ConfigureAwait(true);
                    break;
                case 1:
                    await ForgeProviderAuthService
                        .SignInKimiAsync(DataDir, providerId, ShowCode, OpenUrl, cts.Token)
                        .ConfigureAwait(true);
                    break;
                case 2:
                    await ForgeProviderAuthService
                        .SignInXAiAsync(DataDir, providerId, ShowCode, OpenUrl, cts.Token)
                        .ConfigureAwait(true);
                    break;
                case 3:
                    await ForgeProviderAuthService
                        .SignInMetaAsync(
                            DataDir,
                            providerId,
                            ShowCode,
                            url =>
                            {
                                if (url is not null)
                                {
                                    OpenUrl(url);
                                }
                            },
                            () => _loginState = Loc.Instance["providers.login.metaEnabling"],
                            cts.Token)
                        .ConfigureAwait(true);
                    break;
                case 4:
                    await ForgeProviderAuthService
                        .SignInChatGptAsync(DataDir, providerId, ShowCode, OpenUrl, cts.Token)
                        .ConfigureAwait(true);
                    break;
                default:
                {
                    var key = await ForgeProviderAuthService.SignInOpenRouterAsync(OpenUrl, cts.Token).ConfigureAwait(true);
                    storedSecretReference = "provider:" + providerId;
                    var storeRes = ForgeSettingsStore.UpsertEncryptedSecret(DataDir, storedSecretReference, key);
                    if (!storeRes.Ok)
                    {
                        storedSecretReference = null;
                        throw new InvalidOperationException(storeRes.Message);
                    }

                    break;
                }
            }

            _loginState = Loc.Instance["providers.editor.signedIn"];
            _loginCode = string.Empty;
            _loginCodeText = string.Empty;

            var candidate = BuildLoginProvider(providerId, preset, authKind, models: null);
            if (!string.Equals(authKind, "chatgpt-subscription", StringComparison.Ordinal))
            {
                try
                {
                    var list = await ForgeProviderProbe.FetchModelsAsync(DataDir, candidate, null, cts.Token).ConfigureAwait(true);
                    if (list.Ids.Count > 0)
                    {
                        ForgeProviderProbe.WriteCachedModels(DataDir, providerId, list);
                        candidate = BuildLoginProvider(providerId, preset, authKind, list.Ids);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    // The sign-in succeeded; listing is the optional step that decorates it, exactly like the old dialog.
                    Forge.Logging.ForgeLog.Warn("providers", "listing models after sign-in failed: " + ex.Message, ex);
                }
            }

            if (cts.IsCancellationRequested || version != _loginVersion || !_loginOpen)
            {
                return;
            }

            var providers = CurrentEditableProviders();
            var res = ForgeSettingsStore.SaveProvider(
                SettingsPath,
                DataDir,
                candidate,
                newApiKey: null,
                setAsDefault: providers.Count == 0);
            if (!res.Ok)
            {
                throw new InvalidOperationException(res.Message);
            }

            storedSecretReference = null;
            _host?.OnSettingsRefreshRequested();
            RefreshRemovedProviders();
            _loginOpen = false;
            _loginBusy = false;
            _loginState = string.Empty;
            _loginError = string.Empty;
            _selectedProviderIdx = 0;
            InvalidateStandaloneProviders();
            var refreshed = CurrentEditableProviders();
            for (var i = 0; i < refreshed.Count; i++)
            {
                if (string.Equals(refreshed[i].Id, providerId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedProviderIdx = i;
                    break;
                }
            }

            RecalculateProviderModelStats();
            RefreshProviderProblemFromStore();
            if (_isEditingProvider && !_isCreatingNewProvider)
            {
                SyncProviderFormFromSelection();
            }
        }
        catch (OperationCanceledException)
        {
            if (version == _loginVersion)
            {
                _loginState = string.Empty;
                _loginCode = string.Empty;
                _loginCodeText = string.Empty;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (version == _loginVersion)
            {
                _loginError = ex.Message;
                _loginState = string.Empty;
                _loginCode = string.Empty;
                _loginCodeText = string.Empty;
            }
        }
        finally
        {
            if (storedSecretReference is not null)
            {
                ForgeSettingsStore.RemoveEncryptedSecret(DataDir, storedSecretReference);
            }

            if (ReferenceEquals(_loginCts, cts))
            {
                _loginCts = null;
            }

            cts.Dispose();
            if (version == _loginVersion)
            {
                _loginBusy = false;
            }
        }
    }

    private static void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return;
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "opening provider sign-in page failed: " + ex.Message);
        }
    }

    private static ForgeEditableProvider BuildLoginProvider(
        string providerId,
        ProviderPreset preset,
        string authKind,
        IReadOnlyList<string>? models)
    {
        var subscription = IsSubscriptionAuthKind(authKind) ? preset.Subscription : null;
        var protocol = ProviderProtocolToken(subscription?.Protocol ?? preset.Protocol);
        var baseUrl = subscription?.BaseUrl ?? preset.BaseUrl;
        IReadOnlyList<string> seeds = subscription?.SeedModels ?? preset.SeedModels;
        string[] modelArray;
        if (models is { Count: > 0 })
        {
            modelArray = [.. models];
        }
        else if (seeds.Count > 0)
        {
            modelArray = [.. seeds];
        }
        else
        {
            modelArray = [];
        }

        return new ForgeEditableProvider(
            Id: providerId,
            Name: preset.DisplayName,
            Protocol: protocol,
            BaseUrl: baseUrl,
            DefaultModel: modelArray.Length > 0 ? modelArray[0] : string.Empty,
            Thinking: "medium",
            SecretRef: null,
            HasStoredSecret: false,
            ApiKeyEnv: null,
            IsDefault: false,
            PresetId: preset.Id,
            AuthKind: authKind,
            Models: modelArray);
    }

    private bool TryBuildProviderCandidate(out ForgeEditableProvider candidate, out string? error, out string? draftSecret)
    {
        candidate = null!;
        error = null;
        draftSecret = null;
        if (_providerFieldErrorsVisible)
        {
            _provNameError = string.Empty;
            _provAcpCommandError = string.Empty;
            _provBaseUrlError = string.Empty;
            _provKeyError = string.Empty;
            _provHeadersError = string.Empty;
            _provVertexError = string.Empty;
            _provMaxOutError = string.Empty;
        }

        string? firstError = null;
        var valid = true;
        var name = _provNameEditor.Text.ToString().Trim();
        if (name.Length == 0)
        {
            var message = Loc.Instance["validation.required"];
            firstError ??= message;
            if (_providerFieldErrorsVisible)
            {
                _provNameError = message;
            }

            valid = false;
        }

        var providers = CurrentEditableProviders();
        ForgeEditableProvider? existing = null;
        if (!_isCreatingNewProvider && providers is { Count: > 0 } && _selectedProviderIdx >= 0 && _selectedProviderIdx < providers.Count)
        {
            existing = providers[_selectedProviderIdx];
        }

        var preset = ProviderPresets.FindOrDefault(_providerPresetId);
        var draftId = existing?.Id ?? _providerDraftId ?? UniqueProviderId(SlugProviderId(name.Length > 0 ? name : "provider"));
        if (_providerIsAcp)
        {
            var command = _provAcpCmdEditor.Text.ToString().Trim();
            if (command.Length == 0)
            {
                var message = Loc.Instance["validation.required"];
                firstError ??= message;
                if (_providerFieldErrorsVisible)
                {
                    _provAcpCommandError = message;
                }

                valid = false;
            }

            if (!valid)
            {
                error = firstError;
                candidate = null!;
                draftSecret = null;
                return false;
            }

            if (existing is null)
            {
                _providerDraftId ??= draftId;
            }

            IReadOnlyList<string> acpModels;
            if (_providerTestedModels is not null)
            {
                acpModels = _providerTestedModels;
            }
            else if (existing?.Models is { Length: > 0 } acpExistingModels)
            {
                acpModels = acpExistingModels;
            }
            else
            {
                acpModels = [];
            }
            var acpDefault = existing?.DefaultModel ?? string.Empty;
            if ((acpDefault.Length == 0 || !acpModels.Contains(acpDefault)) && acpModels.Count > 0)
            {
                acpDefault = acpModels[0];
            }

            error = null;
            candidate = new ForgeEditableProvider(
                Id: draftId,
                Name: name,
                Protocol: "acp",
                BaseUrl: string.Empty,
                DefaultModel: acpDefault,
                Thinking: existing?.Thinking ?? "off",
                SecretRef: existing?.SecretRef,
                HasStoredSecret: existing?.HasStoredSecret ?? false,
                ApiKeyEnv: null,
                IsDefault: existing?.IsDefault ?? false,
                CacheTtl: existing?.CacheTtl ?? "auto",
                MaxOutputTokens: existing?.MaxOutputTokens,
                CustomHeaders: string.Empty,
                IsAcp: true,
                AcpCommand: command,
                AcpArgs: _provAcpArgsEditor.Text.ToString().Trim(),
                VertexProject: existing?.VertexProject ?? string.Empty,
                VertexLocation: existing?.VertexLocation ?? string.Empty,
                PresetId: ProviderPresets.CustomId,
                AuthKind: existing?.AuthKind ?? "none",
                SendPromptCacheKey: existing?.SendPromptCacheKey ?? true,
                NativeCompaction: existing?.NativeCompaction ?? false,
                AcpEnvironment: _provAcpEnvEditor.Text.ToString(),
                AcpDataDir: _provAcpDataDirEditor.Text.ToString().Trim(),
                AcpAgent: existing?.AcpAgent ?? string.Empty,
                AcpAgentVersion: existing?.AcpAgentVersion ?? string.Empty,
                Models: [.. acpModels],
                ModelMeta: existing?.ModelMeta);
            return true;
        }

        var isCustom = string.Equals(_providerPresetId, ProviderPresets.CustomId, StringComparison.Ordinal);
        var proto = isCustom
            ? ProtocolChoices[Math.Clamp(_providerProtocolIdx, 0, ProtocolChoices.Length - 1)]
            : existing is not null ? ProviderProtocolToken(existing.CoreProtocol) : ProviderProtocolToken(preset.Protocol);
        var isVertex = string.Equals(_providerPresetId, ProviderPresets.VertexId, StringComparison.Ordinal);
        if (isVertex)
        {
            proto = "google-gemini";
        }

        var baseUrl = _provBaseUrlEditor.Text.ToString().Trim();
        if (baseUrl.Length == 0)
        {
            var message = Loc.Instance["validation.required"];
            firstError ??= message;
            if (_providerFieldErrorsVisible)
            {
                _provBaseUrlError = message;
            }

            valid = false;
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
        {
            var message = Loc.Instance["validation.absoluteHttpUrl"];
            firstError ??= message;
            if (_providerFieldErrorsVisible)
            {
                _provBaseUrlError = message;
            }

            valid = false;
        }

        if (isVertex &&
            (_provVertexProjEditor.Text.ToString().Trim().Length == 0 || _provVertexLocEditor.Text.ToString().Trim().Length == 0))
        {
            var message = Loc.Instance["providers.editor.vertexRequired"];
            firstError ??= message;
            if (_providerFieldErrorsVisible)
            {
                _provVertexError = message;
            }

            valid = false;
        }

        var existingAuthKind = string.IsNullOrWhiteSpace(_providerExistingAuthKind) ? "api-key" : _providerExistingAuthKind;
        var showsKey = !IsSubscriptionAuthKind(existingAuthKind);
        string? envVar = null;
        if (showsKey)
        {
            if (_providerAuthModeIdx == 1)
            {
                envVar = _provEnvVarEditor.Text.ToString().Trim();
                if (!IsValidEnvironmentVariable(envVar))
                {
                    var message = Loc.Instance["validation.environmentVariable"];
                    firstError ??= message;
                    if (_providerFieldErrorsVisible)
                    {
                        _provKeyError = message;
                    }

                    valid = false;
                }
            }
            else
            {
                var typed = _provApiKeyEditor.Text.ToString().Trim();
                if (typed.Length > 0)
                {
                    draftSecret = typed;
                }
            }
        }
        else
        {
            envVar = existing?.ApiKeyEnv;
        }

        if (!ForgeSettingsStore.TryParseHeaderLines(_provHeadersEditor.Text.ToString(), out _, out var badHeaderLine))
        {
            var message = string.Format(Loc.Instance["providers.editor.headersInvalid"], badHeaderLine.ToString(CultureInfo.InvariantCulture));
            firstError ??= message;
            if (_providerFieldErrorsVisible)
            {
                _provHeadersError = message;
            }

            valid = false;
        }

        int? maxOut = null;
        var maxOutText = _provMaxOutEditor.Text.ToString().Trim();
        if (maxOutText.Length > 0)
        {
            if (!int.TryParse(maxOutText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMaxOut) ||
                parsedMaxOut is <= 0 or > 1_000_000)
            {
                var message = Loc.Instance["validation.positiveInteger"];
                firstError ??= message;
                if (_providerFieldErrorsVisible)
                {
                    _provMaxOutError = message;
                }

                valid = false;
            }
            else
            {
                maxOut = parsedMaxOut;
            }
        }

        if (!valid)
        {
            error = firstError;
            candidate = null!;
            draftSecret = null;
            return false;
        }

        if (existing is null)
        {
            _providerDraftId ??= draftId;
        }

        error = null;
        var models = _providerTestedModels ?? (existing?.Models is { Length: > 0 } existingModels ? existingModels.ToList() : preset.SeedModels.ToList());
        var defaultModel = existing?.DefaultModel ?? string.Empty;
        if (defaultModel.Length == 0 || !models.Contains(defaultModel, StringComparer.Ordinal))
        {
            defaultModel = models.Count > 0 ? models[0] : string.Empty;
        }

        candidate = new ForgeEditableProvider(
            Id: draftId,
            Name: name,
            Protocol: proto,
            BaseUrl: baseUrl,
            DefaultModel: defaultModel,
            Thinking: existing?.Thinking ?? "medium",
            SecretRef: showsKey ? "provider:" + draftId : existing?.SecretRef,
            HasStoredSecret: existing?.HasStoredSecret ?? false,
            ApiKeyEnv: envVar,
            IsDefault: existing?.IsDefault ?? false,
            CacheTtl: existing?.CacheTtl ?? "auto",
            MaxOutputTokens: maxOut,
            CustomHeaders: _provHeadersEditor.Text.ToString(),
            IsAcp: false,
            AcpCommand: string.Empty,
            AcpArgs: string.Empty,
            VertexProject: isVertex ? _provVertexProjEditor.Text.ToString().Trim() : existing?.VertexProject ?? string.Empty,
            VertexLocation: isVertex ? _provVertexLocEditor.Text.ToString().Trim() : existing?.VertexLocation ?? string.Empty,
            PresetId: _providerPresetId,
            AuthKind: showsKey ? "api-key" : existingAuthKind,
            SendPromptCacheKey: existing?.SendPromptCacheKey ?? true,
            NativeCompaction: existing?.NativeCompaction ?? false,
            AcpEnvironment: string.Empty,
            AcpDataDir: string.Empty,
            AcpAgent: string.Empty,
            AcpAgentVersion: string.Empty,
            Models: [.. models],
            ModelMeta: existing?.ModelMeta);
        return true;
    }

    private static bool IsValidEnvironmentVariable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (!char.IsAsciiLetter(trimmed[0]) && trimmed[0] != '_')
        {
            return false;
        }

        for (var i = 1; i < trimmed.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(trimmed[i]) && trimmed[i] != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static string ComputeProviderFingerprint(ForgeEditableProvider candidate, string? draftSecret) =>
        candidate.Protocol + "\u001f" + candidate.BaseUrl + "\u001f" +
        candidate.AuthKind + "\u001f" + (candidate.ApiKeyEnv ?? string.Empty) + "\u001f" + (draftSecret ?? string.Empty) + "\u001f" +
        candidate.CustomHeaders + "\u001f" + candidate.AcpCommand + "\u001f" + candidate.AcpArgs + "\u001f" +
        candidate.AcpEnvironment + "\u001f" + candidate.AcpDataDir + "\u001f" +
        candidate.VertexProject + "\u001f" + candidate.VertexLocation;

    [Command]
    private async void ProviderTestOrSave()
    {
        await ProviderTestOrSaveAsync().ConfigureAwait(true);
    }

    private async Task ProviderTestOrSaveAsync()
    {
        if (_providerSaving)
        {
            return;
        }

        if (_providerTestState == 2)
        {
            if (TryBuildProviderCandidate(out var candidate, out _, out var draftSecret) &&
                string.Equals(ComputeProviderFingerprint(candidate, draftSecret), _providerTestFingerprint, StringComparison.Ordinal))
            {
                await SaveCurrentProviderAsync().ConfigureAwait(true);
                return;
            }

            MarkProviderUntested();
        }

        await TestProviderConnectionAsync().ConfigureAwait(true);
    }

    private async Task TestProviderConnectionAsync()
    {
        if (_providerTestState == 1)
        {
            return;
        }

        _providerProblem = string.Empty;
        _providerFieldErrorsVisible = true;
        if (!TryBuildProviderCandidate(out var candidate, out _, out var draftSecret))
        {
            return;
        }

        CancelProviderTest();
        var version = _providerTestVersion;
        var cts = new CancellationTokenSource();
        _providerTestCts = cts;
        _providerTestState = 1;
        _providerTestStatus = string.Empty;
        try
        {
            var preset = ProviderPresets.FindOrDefault(candidate.PresetId);
            if (candidate.IsAcp)
            {
                if (string.IsNullOrWhiteSpace(DataDir))
                {
                    throw new InvalidOperationException(Loc.Instance["settings.mcp.status.unavailable"]);
                }

                var result = await EnsureAcpService().ProbeAsync(candidate, cts.Token).ConfigureAwait(true);
                if (version != _providerTestVersion)
                {
                    return;
                }

                if (!result.Ok)
                {
                    _providerTestState = 0;
                    _providerTestStatus = string.Empty;
                    _providerProblem = (result.Error ?? Loc.Instance["settings.mcp.row.failed"]) +
                                       (result.LoginRequired
                                           ? " " + Loc.Instance["providers.acp.loginHint"]
                                           : string.Empty);
                    return;
                }

                _providerTestedModels = [.. result.Models];
                var agentVersion = string.IsNullOrWhiteSpace(candidate.AcpAgentVersion) ? Loc.Instance["providers.editor.acpVersionUnknown"] : candidate.AcpAgentVersion;
                _providerTestStatus = string.Format(
                    Loc.Instance["providers.editor.acpTestPassed"],
                    TextFormat.Number(result.Models.Count),
                    agentVersion);
            }
            else if (preset.SupportsModelListing)
            {
                var list = await ForgeProviderProbe.FetchModelsAsync(DataDir, candidate, draftSecret, cts.Token).ConfigureAwait(true);
                if (version != _providerTestVersion)
                {
                    return;
                }

                _providerTestedModels = [.. list.Ids];
                ForgeProviderProbe.WriteCachedModels(DataDir, candidate.Id, list);
                _providerTestStatus = string.Format(Loc.Instance["providers.editor.testPassed"], TextFormat.Number(list.Ids.Count));
            }
            else
            {
                await ForgeProviderProbe.VerifyChatAsync(DataDir, candidate, draftSecret, cts.Token).ConfigureAwait(true);
                if (version != _providerTestVersion)
                {
                    return;
                }

                _providerTestedModels = candidate.Models is { Length: > 0 } ? [.. candidate.Models] : [];
                _providerTestStatus = Loc.Instance["providers.editor.testPassedNoList"];
            }

            if (TryBuildProviderCandidate(out var testedCandidate, out _, out var testedSecret))
            {
                _providerTestFingerprint = ComputeProviderFingerprint(testedCandidate, testedSecret);
            }

            _providerTestState = 2;
            _providerProblem = string.Empty;
        }
        catch (OperationCanceledException)
        {
            if (version == _providerTestVersion)
            {
                _providerTestState = 0;
                _providerTestStatus = string.Empty;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (version == _providerTestVersion)
            {
                _providerTestState = 0;
                _providerTestStatus = string.Empty;
                _providerProblem = ex.Message;
            }
        }
        finally
        {
            if(ReferenceEquals(_providerTestCts, cts))
            {
                _providerTestCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task SaveCurrentProviderAsync()
    {
        if (_providerSaving)
        {
            return;
        }

        _providerProblem = string.Empty;
        if (!CanPersist)
        {
            _providerProblem = Loc.Instance["providers.store.saveFailed"];
            return;
        }

        _providerFieldErrorsVisible = true;
        if (!TryBuildProviderCandidate(out var editable, out _, out var draftSecret))
        {
            return;
        }

        var providers = CurrentEditableProviders();
        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        var setAsDefault = editable.IsDefault || providers.Count == 0;
        _providerSaving = true;
        Invalidate();
        try
        {
            var res = await Task.Run(
                () => ForgeSettingsStore.SaveProvider(settingsPath, dataDir, editable, draftSecret, setAsDefault))
                .ConfigureAwait(true);
            if (!res.Ok)
            {
                _providerProblem = res.Message;
                return;
            }

            _provApiKeyEditor.SetText(string.Empty);
            _isCreatingNewProvider = false;
            _isEditingProvider = false;
            _providerDraftId = null;
            _providerTestState = 0;
            _providerTestedModels = null;
            _providerTestStatus = string.Empty;
            _confirmDeleteProvider = false;
            _host?.OnSettingsRefreshRequested();
            RefreshRemovedProviders();
            var refreshed = CurrentEditableProviders();
            _selectedProviderIdx = 0;
            for (var i = 0; i < refreshed.Count; i++)
            {
                if (string.Equals(refreshed[i].Id, editable.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedProviderIdx = i;
                    break;
                }
            }

            RefreshProviderProblemFromStore();
            SyncProviderFormFromSelection();
            _isEditingProvider = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _providerProblem = ex.Message;
        }
        finally
        {
            _providerSaving = false;
            Invalidate();
        }
    }

    private string UniqueProviderId(string baseId)
    {
        var providers = CurrentEditableProviders();
        if (providers.Count == 0)
        {
            return baseId;
        }

        var candidate = baseId;
        var suffix = 2;
        while (true)
        {
            var taken = false;
            for (var i = 0; i < providers.Count; i++)
            {
                if (string.Equals(providers[i].Id, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    taken = true;
                    break;
                }
            }

            if (!taken)
            {
                return candidate;
            }

            candidate = baseId + "-" + suffix.ToString(CultureInfo.InvariantCulture);
            suffix++;
        }
    }

    private void SetPromptStatus(string text, bool isError)
    {
        _promptStatus = text;
        _promptStatusIsError = isError;
    }

    private void SyncPromptEditorFromSelection()
    {
        _isCreatingPrompt = false;
        _confirmDeletePrompt = false;
        SetPromptStatus(string.Empty, isError: false);
        _promptDirty = false;
        _promptDiscardArmed = false;
        _promptDiscardTarget = -2;
        if (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count)
        {
            var item = _promptItems[_selectedPromptIdx];
            _promptIdEditor.SetText(item.Id);
            _promptContentEditor.SetText(item.Content);
        }
        else
        {
            _promptIdEditor.SetText(string.Empty);
            _promptContentEditor.SetText(string.Empty);
        }

        UpdatePromptValidation();
    }

    private void CancelPromptValidation()
    {
        var cts = _promptValidationCts;
        _promptValidationCts = null;
        _promptValidationVersion++;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void ApplyPromptProblems(IReadOnlyList<PromptTemplateProblem> problems)
    {
        _promptProblems.Clear();
        for (var i = 0; i < problems.Count; i++)
        {
            _promptProblems.Add(ForgeSettingsStore.FormatPromptProblem(problems[i]));
        }
    }

    private bool TryGetPromptValidationTarget(out string kind, out string id, out string content)
    {
        kind = string.Empty;
        id = string.Empty;
        content = string.Empty;
        if (_isCreatingPrompt)
        {
            kind = PromptKindTokens[Math.Clamp(_newPromptKindIdx, 0, PromptKindTokens.Length - 1)];
            var typed = _promptIdEditor.Text.ToString();
            id = typed.Length == 0 ? "new" : typed;
            content = _promptContentEditor.Text.ToString();
            return true;
        }

        if (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count)
        {
            var item = _promptItems[_selectedPromptIdx];
            if (string.Equals(item.Scope, "builtin", StringComparison.Ordinal))
            {
                return false;
            }

            kind = item.Kind;
            id = item.Id;
            content = _promptContentEditor.Text.ToString();
            return true;
        }

        return false;
    }

    private void UpdatePromptValidation()
    {
        CancelPromptValidation();
        if (!TryGetPromptValidationTarget(out var kind, out var id, out var content))
        {
            _promptProblems.Clear();
            return;
        }

        ApplyPromptProblems(ForgeSettingsStore.ValidatePromptTemplate(kind, id, content));
    }

    private void SchedulePromptValidation()
    {
        CancelPromptValidation();
        if (!TryGetPromptValidationTarget(out var kind, out var id, out var content))
        {
            _promptProblems.Clear();
            return;
        }

        var cts = new CancellationTokenSource();
        _promptValidationCts = cts;
        var version = _promptValidationVersion;
        _ = DebouncedPromptValidationAsync(version, kind, id, content, cts.Token);
    }

    private async Task DebouncedPromptValidationAsync(int version, string kind, string id, string content, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(true);
            var problems = await Task.Run(() => ForgeSettingsStore.ValidatePromptTemplate(kind, id, content), token).ConfigureAwait(true);
            if (token.IsCancellationRequested || version != _promptValidationVersion)
            {
                return;
            }

            ApplyPromptProblems(problems);
        }
        catch (OperationCanceledException)
        {
            // A newer edit or another selection superseded this check.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("prompts", "prompt validation failed: " + ex.Message, ex);
        }
    }

    private string CurrentPromptSkeleton() =>
        Math.Clamp(_newPromptKindIdx, 0, PromptKindTokens.Length - 1) == 1 ? PromptAgentSkeleton : PromptCommandSkeleton;

    private Task<PromptLoadResult> LoadPromptItemsOffThreadAsync()
    {
        var dataDir = DataDir;
        var workspace = WorkspaceDir;
        return Task.Run(() =>
        {
            var items = ForgeSettingsStore.LoadPromptTemplates(dataDir, workspace, out var listProblem);
            return new PromptLoadResult(items, listProblem);
        });
    }

    private void RefreshPromptListOnShow()
    {
        if (_host is null)
        {
            RefreshPromptListOnShowSync();
            return;
        }

        _ = RefreshPromptListOnShowAsync();
    }

    private void RefreshPromptListOnShowSync()
    {
        var hadSelection = !_isCreatingPrompt && _selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count;
        var keepId = hadSelection ? _promptItems[_selectedPromptIdx].Id : null;
        var keepKind = hadSelection ? _promptItems[_selectedPromptIdx].Kind : null;
        var keepScope = hadSelection ? _promptItems[_selectedPromptIdx].Scope : null;
        var creating = _isCreatingPrompt;
        var version = ++_promptReloadVersion;
        var items = ForgeSettingsStore.LoadPromptTemplates(DataDir, WorkspaceDir, out var listProblem);
        if (version != _promptReloadVersion)
        {
            return;
        }

        _promptListProblem = listProblem ?? string.Empty;
        _promptItems.Clear();
        _promptItems.AddRange(items);
        if (creating)
        {
            RebuildAgentRows();
            return;
        }

        var found = -1;
        if (keepId is not null)
        {
            for (var i = 0; i < _promptItems.Count; i++)
            {
                var it = _promptItems[i];
                if (string.Equals(it.Id, keepId, StringComparison.Ordinal)
                    && string.Equals(it.Kind, keepKind, StringComparison.Ordinal)
                    && string.Equals(it.Scope, keepScope, StringComparison.Ordinal))
                {
                    found = i;
                    break;
                }
            }
        }

        _selectedPromptIdx = found;
        if (found < 0)
        {
            SyncPromptEditorFromSelection();
        }

        RebuildAgentRows();
    }

    private async Task RefreshPromptListOnShowAsync()
    {
        var hadSelection = !_isCreatingPrompt && _selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count;
        var keepId = hadSelection ? _promptItems[_selectedPromptIdx].Id : null;
        var keepKind = hadSelection ? _promptItems[_selectedPromptIdx].Kind : null;
        var keepScope = hadSelection ? _promptItems[_selectedPromptIdx].Scope : null;
        var creating = _isCreatingPrompt;
        var version = ++_promptReloadVersion;
        var result = await LoadPromptItemsOffThreadAsync().ConfigureAwait(true);
        if (version != _promptReloadVersion)
        {
            return;
        }

        _promptListProblem = result.ListProblem ?? string.Empty;
        _promptItems.Clear();
        _promptItems.AddRange(result.Items);
        if (creating)
        {
            RebuildAgentRows();
            return;
        }

        var found = -1;
        if (keepId is not null)
        {
            for (var i = 0; i < _promptItems.Count; i++)
            {
                var it = _promptItems[i];
                if (string.Equals(it.Id, keepId, StringComparison.Ordinal)
                    && string.Equals(it.Kind, keepKind, StringComparison.Ordinal)
                    && string.Equals(it.Scope, keepScope, StringComparison.Ordinal))
                {
                    found = i;
                    break;
                }
            }
        }

        _selectedPromptIdx = found;
        if (found < 0)
        {
            SyncPromptEditorFromSelection();
        }

        RebuildAgentRows();
    }

    private void RefreshVerificationTexts()
    {
        _verificationWorkspacePathText = string.IsNullOrWhiteSpace(WorkspaceDir)
            ? string.Empty
            : string.Format(Loc.Instance["verification.scope.workspacePath"], WorkspaceDir);
        _verificationProblemText = _verification.Problem.Length == 0
            ? string.Empty
            : string.Format(Loc.Instance["verification.problem"], _verification.Problem);
    }

    private void ReloadVerificationFromDisk()
    {
        _verification = ForgeSettingsStore.LoadVerificationSettings(SettingsPath, WorkspaceDir, _verificationWorkspaceScope);
        RefreshVerificationTexts();
    }

    private void ReloadPromptItemsSync()
    {
        _promptListProblem = string.Empty;
        _promptItems.Clear();
        _promptItems.AddRange(ForgeSettingsStore.LoadPromptTemplates(DataDir, WorkspaceDir, out var listProblem));
        _promptListProblem = listProblem ?? string.Empty;
        _selectedPromptIdx = _promptItems.Count > 0 ? 0 : -1;
        SyncPromptEditorFromSelection();
    }

    private async Task ReloadPromptItemsAsync(string? selectId = null, string? selectScope = null, string? selectKind = null)
    {
        var hadSelection = _selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count;
        var keepId = selectId ?? (hadSelection ? _promptItems[_selectedPromptIdx].Id : null);
        var keepKind = selectKind ?? (selectId is null && hadSelection ? _promptItems[_selectedPromptIdx].Kind : null);
        var keepScope = selectScope ?? (selectId is null && hadSelection ? _promptItems[_selectedPromptIdx].Scope : null);
        var keepDirtyItem = _promptDirty && !_isCreatingPrompt && hadSelection ? _promptItems[_selectedPromptIdx] : null;
        var keepDirtyContent = keepDirtyItem is not null ? _promptContentEditor.Text.ToString() : null;
        var version = ++_promptReloadVersion;
        var result = await LoadPromptItemsOffThreadAsync().ConfigureAwait(true);
        if (version != _promptReloadVersion)
        {
            return;
        }

        _promptListProblem = result.ListProblem ?? string.Empty;
        _promptItems.Clear();
        _promptItems.AddRange(result.Items);
        _selectedPromptIdx = _promptItems.Count > 0 ? 0 : -1;
        _promptDirty = false;
        _promptDiscardArmed = false;
        _promptDiscardTarget = -2;
        if (keepId is not null)
        {
            for (var i = 0; i < _promptItems.Count; i++)
            {
                var it = _promptItems[i];
                if (string.Equals(it.Id, keepId, StringComparison.Ordinal)
                    && (keepScope is null || string.Equals(it.Scope, keepScope, StringComparison.Ordinal))
                    && (keepKind is null || string.Equals(it.Kind, keepKind, StringComparison.Ordinal)))
                {
                    _selectedPromptIdx = i;
                    if (keepDirtyItem is not null)
                    {
                        _promptItems[i] = keepDirtyItem;
                    }

                    break;
                }
            }
        }

        SyncPromptEditorFromSelection();
        if (keepDirtyItem is not null && keepDirtyContent is not null
            && _selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count
            && ReferenceEquals(_promptItems[_selectedPromptIdx], keepDirtyItem))
        {
            // The editor keeps its unsaved text and revision across a list reload.
            _promptContentEditor.SetText(keepDirtyContent);
            _promptDirty = true;
            UpdatePromptValidation();
        }

        RebuildAgentRows();
    }

    private static string SlugProviderId(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        var lastDash = false;
        foreach (var ch in name.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (sb.Length > 0 && !lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "provider" : slug;
    }

    [Command]
    private async void MakeProviderDefault(string providerId)
    {
        if (!CanPersist)
        {
            return;
        }

        var settingsPath = SettingsPath;
        var res = await Task.Run(() => ForgeSettingsStore.SetDefaultProvider(settingsPath, providerId)).ConfigureAwait(true);
        _providerProblem = res.Ok ? string.Empty : res.Message;
        if (res.Ok)
        {
            _host?.OnSettingsRefreshRequested();
            RefreshRemovedProviders();
            RefreshProviderProblemFromStore();
            SyncProviderFormFromSelection();
            RefreshAfterProviderListChange(providerId);
        }
    }

    [Command]
    private void RequestDeleteProvider(string providerId)
    {
        var name = providerId;
        var providers = CurrentEditableProviders();
        for (var i = 0; i < providers.Count; i++)
        {
            if (string.Equals(providers[i].Id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                name = providers[i].Name;
                break;
            }
        }

        _providerDeleteId = providerId;
        _providerDeleteName = name;
        _providerDeleteMessage = string.Format(Loc.Instance["providers.deleteConfirm.message"], name);
        _confirmDeleteProvider = true;
    }

    [Command]
    private void CancelDeleteProvider()
    {
        _confirmDeleteProvider = false;
        _providerDeleteId = string.Empty;
        _providerDeleteName = string.Empty;
        _providerDeleteMessage = string.Empty;
    }

    [Command]
    private async void ConfirmDeleteProvider()
    {
        var providerId = _providerDeleteId;
        _confirmDeleteProvider = false;
        _providerDeleteId = string.Empty;
        _providerDeleteName = string.Empty;
        _providerDeleteMessage = string.Empty;
        if (providerId.Length == 0 || !CanPersist)
        {
            return;
        }

        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        var res = await Task.Run(() => ForgeSettingsStore.DeleteProvider(settingsPath, dataDir, providerId)).ConfigureAwait(true);
        _providerProblem = res.Ok ? string.Empty : res.Message;
        if (res.Ok)
        {
            var before = CurrentEditableProviders();
            var wasSelected = _selectedProviderIdx >= 0 && _selectedProviderIdx < before.Count &&
                              string.Equals(before[_selectedProviderIdx].Id, providerId, StringComparison.OrdinalIgnoreCase);
            _host?.OnSettingsRefreshRequested();
            RefreshRemovedProviders();
            RefreshProviderProblemFromStore();
            if (wasSelected || string.Equals(_provIdEditor.Text.ToString(), providerId, StringComparison.OrdinalIgnoreCase))
            {
                _isEditingProvider = false;
                _isCreatingNewProvider = false;
                _selectedProviderIdx = 0;
                SyncProviderFormFromSelection();
                if (CurrentEditableProviders().Count == 0)
                {
                    _isCreatingNewProvider = true;
                    _isEditingProvider = false;
                    ClearProviderForm();
                }
            }

            RecalculateProviderModelStats();
        }
    }

    private void RefreshAfterProviderListChange(string? selectId)
    {
        InvalidateStandaloneProviders();
        var refreshed = CurrentEditableProviders();
        _selectedProviderIdx = 0;
        if (selectId is not null && selectId.Length > 0)
        {
            for (var i = 0; i < refreshed.Count; i++)
            {
                if (string.Equals(refreshed[i].Id, selectId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedProviderIdx = i;
                    break;
                }
            }
        }

        RecalculateProviderModelStats();
        if (_isEditingProvider && !_isCreatingNewProvider)
        {
            SyncProviderFormFromSelection();
        }
    }

    private Func<int, Command> ProviderRowCacheTtlSelector(int providerIndex) =>
        ttlIndex => SelectProviderRowCacheTtlCommand((providerIndex * 8) + ttlIndex);

    [Command]
    private async void SelectProviderRowCacheTtl(int packed)
    {
        _openDropdownId = 0;
        var index = packed / 8;
        var ttlIndex = packed % 8;
        var providers = CurrentEditableProviders();
        if (index < 0 || index >= providers.Count || !CanPersist)
        {
            return;
        }

        var prov = providers[index];
        var updated = prov with { CacheTtl = CacheTtlTokens[Math.Clamp(ttlIndex, 0, CacheTtlTokens.Length - 1)] };
        var settingsPath = SettingsPath;
        var dataDir = DataDir;
        var version = ++_providerRowTtlSaveVersion;
        var res = await Task.Run(
            () => ForgeSettingsStore.SaveProvider(settingsPath, dataDir, updated, newApiKey: null, setAsDefault: updated.IsDefault))
            .ConfigureAwait(true);
        if (version != _providerRowTtlSaveVersion)
        {
            return;
        }

        if (!res.Ok)
        {
            _providerProblem = res.Message;
        }
        else
        {
            _host?.OnSettingsRefreshRequested();
            RefreshRemovedProviders();
            InvalidateStandaloneProviders();
            RecalculateProviderModelStats();
        }
    }

    private static string ModelMetaWindowRuleMessage => Loc.Instance["validation.positiveInteger"];
    private static string ModelMetaPriceRuleMessage => string.Format(Loc.Instance["validation.nonNegativeDecimal"], 6);
    private static string ModelMetaPriceSetMessage => Loc.Instance["validation.priceSet"];
    private static string ModelMetaSourceServer => Loc.Instance["providers.meta.source.server"];
    private static string ModelMetaSourceCatalog => Loc.Instance["providers.meta.source.catalog"];
    private static string ModelMetaSourceGlobal => Loc.Instance["providers.meta.source.global"];
    private static string ProviderCacheTtlTooltipText => Loc.Instance["providers.cacheTtl.tooltip"];

    private enum ProviderRowStatusKind
    {
        Ready,
        NeedsKey,
        NeedsSignIn,
        Error,
        Unprobed,
    }

    private sealed class ProviderRowCache
    {
        public required string CredentialText { get; init; }
        public required string ModelsLabel { get; init; }
        public required string StatusTooltip { get; init; }
        public required string StatusDetail { get; init; }
        public ProviderRowStatusKind StatusKind { get; init; }
        public bool SupportsCacheTtl { get; init; }
    }

    private sealed class ModelMetaRowState
    {
        public required string Model { get; init; }
        public bool Visible;
        public bool ShowCacheWrite;
        public ForgeModelMetaOverride Override = new();
        public ModelMetadata Inherited = ModelMetadata.Unknown;
        public string? WindowSourceText;
        public string? MaxOutputSourceText;
        public string? PricingSourceText;
        public bool ContextInvalid;
        public bool MaxOutputInvalid;
        public bool InputInvalid;
        public bool OutputInvalid;
        public bool CacheReadInvalid;
        public bool CacheWriteInvalid;
        public string? WindowError;
        public string? MaxOutputError;
        public string? InputError;
        public string? OutputError;
        public string? CacheReadError;
        public string? CacheWriteError;
        public string? PriceSetError;
        public string ContextText = string.Empty;
        public string MaxOutputText = string.Empty;
        public string InputText = string.Empty;
        public string OutputText = string.Empty;
        public string CacheReadText = string.Empty;
        public string CacheWriteText = string.Empty;
        public string ContextTooltip = string.Empty;
        public string MaxOutputTooltip = string.Empty;
        public string InputTooltip = string.Empty;
        public string OutputTooltip = string.Empty;
        public string CacheReadTooltip = string.Empty;
        public string CacheWriteTooltip = string.Empty;
        public bool ContextInherited;
        public bool MaxOutputInherited;
        public bool InputInherited;
        public bool OutputInherited;
        public bool CacheReadInherited;
        public bool CacheWriteInherited;
        public bool ContextOwn;
        public bool MaxOutputOwn;
        public bool InputOwn;
        public bool OutputOwn;
        public bool CacheReadOwn;
        public bool CacheWriteOwn;
        public bool HasTextInput;
        public bool HasImageInput;
        public bool HasPdfInput;
        public bool HasAudioInput;
        public bool HasVideoInput;
        public bool HasReasoning;
        public bool HasReasoningText;
        public string ReasoningText = string.Empty;
        public string ReasoningLabel = string.Empty;
        public string CapabilitiesText = string.Empty;

        public bool HasErrors =>
            WindowError is not null || MaxOutputError is not null || InputError is not null || OutputError is not null ||
            CacheReadError is not null || CacheWriteError is not null || PriceSetError is not null;
    }

    private ForgeEditableProvider? FindEditableProvider(string providerId)
    {
        var providers = _host is not null
            ? _host.EditableProviders
            : ForgeSettingsStore.ListEditableProviders(SettingsPath, DataDir);
        for (var i = 0; i < providers.Count; i++)
        {
            if (string.Equals(providers[i].Id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                return providers[i];
            }
        }

        return null;
    }

    private static (int Tokens, int Percent) ParseModelWindowDefault(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (0, 0);
        }

        if (trimmed.EndsWith('%'))
        {
            var share = trimmed[..^1].TrimEnd();
            if (int.TryParse(share, NumberStyles.None, CultureInfo.InvariantCulture, out var percent) &&
                percent is >= 1 and <= 1000)
            {
                return (0, percent);
            }

            return (0, 0);
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var tokens) && tokens > 0
            ? (tokens, 0)
            : (0, 0);
    }

    private static ModelMetadata ApplyGlobalModelWindow((int Tokens, int Percent) global, ModelMetadata merged)
    {
        if (global.Tokens > 0)
        {
            return merged.ContextWindow == global.Tokens ? merged : merged with { ContextWindow = global.Tokens };
        }

        if (global.Percent > 0 && merged.ContextWindow is { } window && window > 0)
        {
            var scaled = (long)window * global.Percent / 100;
            var value = scaled < 1 ? 1 : (int)Math.Min(scaled, int.MaxValue);
            return value == window ? merged : merged with { ContextWindow = value };
        }

        return merged;
    }

    private ModelCatalogView LoadModelCatalogView() => LoadModelCatalogViewFor(DataDir);

    private static double? RoundNullable(double? value) =>
        value is { } number ? Math.Round(number, 6) : null;

    private static ForgeModelMetaOverride NormalizeModelMetaOverride(ForgeModelMetaOverride value) =>
        value with
        {
            Input = RoundNullable(value.Input),
            Output = RoundNullable(value.Output),
            CacheRead = RoundNullable(value.CacheRead),
            CacheWrite = RoundNullable(value.CacheWrite),
        };

    private void BuildModelMetaRows(ForgeEditableProvider provider, bool ignoreOverrides)
    {
        _modelMetaRows.Clear();
        _modelMetaEditRow = -1;
        _modelMetaEditField = -1;
        _modelMetaShowCacheWrite = BuildModelMetaRowsInto(_modelMetaRows, provider, ignoreOverrides);
    }

    private bool BuildModelMetaRowsInto(List<ModelMetaRowState> rows, ForgeEditableProvider provider, bool ignoreOverrides)
    {
        rows.Clear();
        var models = ForgeProviderProbe.EffectiveModels(DataDir, provider);
        var cachedMetadata = ForgeProviderProbe.ReadCachedModelMetadata(DataDir, provider.Id);
        var catalogView = LoadModelCatalogView();
        var globalWindow = ParseModelWindowDefault(_modelCatalog.DefaultContextWindow);
        var hidden = _prefs.ModelsHidden;
        var overrides = ignoreOverrides ? null : provider.ModelMeta;
        var showCacheWrite = string.Equals(provider.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase);
        if (overrides is not null)
        {
            foreach (var value in overrides.Values)
            {
                if (value.CacheWrite is not null)
                {
                    showCacheWrite = true;
                    break;
                }
            }
        }

        for (var i = 0; i < models.Count; i++)
        {
            var model = models[i];
            var snapshotMetadata = catalogView.Lookup(provider.PresetId, provider.Id, provider.Name, model);
            cachedMetadata.TryGetValue(model, out var report);
            var merged = ModelMetadataResolver.Resolve(model, snapshotMetadata, report, null);
            var inherited = ApplyGlobalModelWindow(globalWindow, merged);
            var row = new ModelMetaRowState
            {
                Model = model,
                Visible = hidden is null || Array.IndexOf(hidden, model) < 0,
                Override = overrides is not null && overrides.TryGetValue(model, out var stored)
                    ? NormalizeModelMetaOverride(stored)
                    : new ForgeModelMetaOverride(),
                Inherited = inherited,
                WindowSourceText = inherited.ContextWindow is > 0 && inherited.ContextWindow != merged.ContextWindow
                    ? ModelMetaSourceGlobal
                    : FieldSourceText(merged.ContextWindow is > 0, report?.ContextWindow is > 0),
                MaxOutputSourceText = FieldSourceText(merged.MaxOutputTokens is > 0, report?.MaxOutputTokens is > 0),
                PricingSourceText = FieldSourceText(merged.Pricing is not null, report?.Pricing is not null),
            };
            if (!showCacheWrite && inherited.Pricing is { CacheWrite: > 0 })
            {
                showCacheWrite = true;
            }

            BuildModelMetaCapabilities(row);
            rows.Add(row);
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            row.ShowCacheWrite = showCacheWrite;
            ValidateModelMetaRow(row);
            RefreshModelMetaRowPresentation(row);
        }

        return showCacheWrite;
    }

    private static string? FieldSourceText(bool known, bool fromServer) =>
        !known ? null : fromServer ? ModelMetaSourceServer : ModelMetaSourceCatalog;

    private static string EffortName(ThinkingEffort effort) => ThinkingDisplayLabel(effort);

    private static void BuildModelMetaCapabilities(ModelMetaRowState row)
    {
        var capabilities = row.Inherited.Capabilities;
        if (capabilities is not { IsKnown: true })
        {
            row.HasTextInput = false;
            row.HasImageInput = false;
            row.HasPdfInput = false;
            row.HasAudioInput = false;
            row.HasVideoInput = false;
            row.HasReasoning = false;
            row.HasReasoningText = false;
            row.ReasoningText = string.Empty;
            row.ReasoningLabel = string.Empty;
            row.CapabilitiesText = string.Empty;
            return;
        }

        var inputs = capabilities.Inputs ?? ModelInputs.None;
        row.HasTextInput = (inputs & ModelInputs.Text) != 0;
        row.HasImageInput = (inputs & ModelInputs.Image) != 0;
        row.HasPdfInput = (inputs & ModelInputs.Pdf) != 0;
        row.HasAudioInput = (inputs & ModelInputs.Audio) != 0;
        row.HasVideoInput = (inputs & ModelInputs.Video) != 0;
        if (capabilities.ReasoningSteps is { Count: > 1 } steps)
        {
            row.HasReasoning = true;
            row.ReasoningLabel = string.Format(
                Loc.Instance["providers.metadata.capability.reasoning"],
                (steps.Count - 1).ToString(CultureInfo.InvariantCulture));
            var parts = new List<string>(steps.Count);
            for (var i = 0; i < steps.Count; i++)
            {
                if (steps[i] != ThinkingEffort.Off)
                {
                    parts.Add(EffortName(steps[i]));
                }
            }

            row.ReasoningText = string.Join("/", parts);
            row.HasReasoningText = row.ReasoningText.Length > 0;
        }
        else if (capabilities.Reasoning == true)
        {
            row.HasReasoning = true;
            row.ReasoningText = string.Empty;
            row.HasReasoningText = false;
            row.ReasoningLabel = Loc.Instance["providers.metadata.capability.reasoningUnknownSteps"];
        }
        else
        {
            row.HasReasoning = false;
            row.ReasoningText = string.Empty;
            row.HasReasoningText = false;
            row.ReasoningLabel = string.Empty;
        }

        var groups = new List<string>(2);
        var names = new List<string>(5);
        if (row.HasTextInput)
        {
            names.Add(Loc.Instance["providers.metadata.capability.text"]);
        }

        if (row.HasImageInput)
        {
            names.Add(Loc.Instance["providers.metadata.capability.image"]);
        }

        if (row.HasPdfInput)
        {
            names.Add(Loc.Instance["providers.metadata.capability.pdf"]);
        }

        if (row.HasAudioInput)
        {
            names.Add(Loc.Instance["providers.metadata.capability.audio"]);
        }

        if (row.HasVideoInput)
        {
            names.Add(Loc.Instance["providers.metadata.capability.video"]);
        }

        if (names.Count > 0)
        {
            groups.Add(string.Join("·", names));
        }

        if (row.ReasoningLabel.Length > 0)
        {
            groups.Add(row.ReasoningLabel);
        }

        row.CapabilitiesText = string.Join(" · ", groups);
    }

    private static string FormatModelMetaInteger(int? value) =>
        value is { } number ? number.ToString(CultureInfo.InvariantCulture) : string.Empty;

    private static string FormatModelMetaPrice(double? value) =>
        value is { } number ? number.ToString("0.######", CultureInfo.InvariantCulture) : string.Empty;

    private static void ValidateModelMetaRow(ModelMetaRowState row)
    {
        row.WindowError = row.ContextInvalid ||
                          (row.Override.ContextWindow is { } window && window <= 0)
            ? ModelMetaWindowRuleMessage
            : null;
        row.MaxOutputError = row.MaxOutputInvalid ||
                             (row.Override.MaxOutputTokens is { } maxOutput && maxOutput <= 0)
            ? ModelMetaWindowRuleMessage
            : null;
        row.InputError = row.InputInvalid || row.Override.Input is < 0 ? ModelMetaPriceRuleMessage : null;
        row.OutputError = row.OutputInvalid || row.Override.Output is < 0 ? ModelMetaPriceRuleMessage : null;
        row.CacheReadError = row.CacheReadInvalid || row.Override.CacheRead is < 0 ? ModelMetaPriceRuleMessage : null;
        row.CacheWriteError = row.CacheWriteInvalid || row.Override.CacheWrite is < 0 ? ModelMetaPriceRuleMessage : null;

        var hasInput = row.Override.Input is not null || row.InputInvalid;
        var hasOutput = row.Override.Output is not null || row.OutputInvalid;
        var hasCacheRead = row.Override.CacheRead is not null || row.CacheReadInvalid;
        var hasCacheWrite = row.Override.CacheWrite is not null || row.CacheWriteInvalid;
        var hasAnyPrice = hasInput || hasOutput || hasCacheRead || (row.ShowCacheWrite && hasCacheWrite);
        var allPrices = hasInput && hasOutput && hasCacheRead && (!row.ShowCacheWrite || hasCacheWrite);
        row.PriceSetError = hasAnyPrice && !allPrices ? ModelMetaPriceSetMessage : null;
    }

    private static void RefreshModelMetaRowPresentation(ModelMetaRowState row)
    {
        var pricing = row.Inherited.Pricing;
        row.ContextText = row.Override.ContextWindow is { } window
            ? FormatModelMetaInteger(window)
            : FormatModelMetaInteger(row.Inherited.ContextWindow);
        row.MaxOutputText = row.Override.MaxOutputTokens is { } maxOutput
            ? FormatModelMetaInteger(maxOutput)
            : FormatModelMetaInteger(row.Inherited.MaxOutputTokens);
        row.InputText = row.Override.Input is { } input ? FormatModelMetaPrice(input) : FormatModelMetaPrice(pricing?.Input);
        row.OutputText = row.Override.Output is { } output ? FormatModelMetaPrice(output) : FormatModelMetaPrice(pricing?.Output);
        row.CacheReadText = row.Override.CacheRead is { } cacheRead
            ? FormatModelMetaPrice(cacheRead)
            : FormatModelMetaPrice(pricing?.CacheRead);
        row.CacheWriteText = row.Override.CacheWrite is { } cacheWrite
            ? FormatModelMetaPrice(cacheWrite)
            : FormatModelMetaPrice(pricing?.CacheWrite);

        row.ContextOwn = row.Override.ContextWindow is not null;
        row.MaxOutputOwn = row.Override.MaxOutputTokens is not null;
        row.InputOwn = row.Override.Input is not null;
        row.OutputOwn = row.Override.Output is not null;
        row.CacheReadOwn = row.Override.CacheRead is not null;
        row.CacheWriteOwn = row.Override.CacheWrite is not null;

        row.ContextInherited = row.ContextText.Length > 0 && !row.ContextOwn;
        row.MaxOutputInherited = row.MaxOutputText.Length > 0 && !row.MaxOutputOwn;
        row.InputInherited = row.InputText.Length > 0 && !row.InputOwn;
        row.OutputInherited = row.OutputText.Length > 0 && !row.OutputOwn;
        row.CacheReadInherited = row.CacheReadText.Length > 0 && !row.CacheReadOwn;
        row.CacheWriteInherited = row.CacheWriteText.Length > 0 && !row.CacheWriteOwn;

        row.ContextTooltip = row.WindowError ?? (row.ContextInherited ? row.WindowSourceText ?? string.Empty : string.Empty);
        row.MaxOutputTooltip = row.MaxOutputError ?? (row.MaxOutputInherited ? row.MaxOutputSourceText ?? string.Empty : string.Empty);
        var pricingTooltip = row.PricingSourceText ?? string.Empty;
        row.InputTooltip = row.InputError ?? row.PriceSetError ?? (row.InputInherited ? pricingTooltip : string.Empty);
        row.OutputTooltip = row.OutputError ?? row.PriceSetError ?? (row.OutputInherited ? pricingTooltip : string.Empty);
        row.CacheReadTooltip = row.CacheReadError ?? row.PriceSetError ?? (row.CacheReadInherited ? pricingTooltip : string.Empty);
        row.CacheWriteTooltip = row.CacheWriteError ?? row.PriceSetError ?? (row.CacheWriteInherited ? pricingTooltip : string.Empty);
    }

    private static string ModelMetaCellRawText(ModelMetaRowState row, int field) => field switch
    {
        0 => FormatModelMetaInteger(row.Override.ContextWindow),
        1 => FormatModelMetaInteger(row.Override.MaxOutputTokens),
        2 => FormatModelMetaPrice(row.Override.Input),
        3 => FormatModelMetaPrice(row.Override.Output),
        4 => FormatModelMetaPrice(row.Override.CacheRead),
        5 => FormatModelMetaPrice(row.Override.CacheWrite),
        _ => string.Empty,
    };

    private static bool TryParseModelMetaPrice(string text, out double value)
    {
        value = 0;
        if (text.Length == 0)
        {
            return false;
        }

        var dot = -1;
        var digits = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '.')
            {
                if (dot >= 0)
                {
                    return false;
                }

                dot = i;
                continue;
            }

            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }

            digits++;
        }

        if (digits == 0 || dot == text.Length - 1)
        {
            return false;
        }

        if (dot >= 0 && text.Length - dot - 1 > 6)
        {
            return false;
        }

        return double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    [Command]
    private void OpenModelMetadata(string providerId)
    {
        var provider = FindEditableProvider(providerId);
        if (provider is null)
        {
            return;
        }

        if (_host is not null && TryOpenModelMetadataWindow(provider.Id))
        {
            return;
        }

        _modelMetaProviderId = provider.Id;
        _modelMetaTitle = string.Format(Loc.Instance["providers.meta.title"], provider.Name);
        BuildModelMetaRows(provider, ignoreOverrides: false);
        _modelMetaStatus = string.Empty;
        _modelMetaStatusError = false;
        _modelMetaBusy = false;
        _modelMetaOpen = true;
    }

    [Command]
    private void CloseModelMetadata()
    {
        _modelMetaOpen = false;
        _modelMetaStatus = string.Empty;
        _modelMetaEditRow = -1;
        _modelMetaEditField = -1;
    }

    [Command]
    private void ToggleModelMetaModel(int idx)
    {
        if (idx >= 0 && idx < _modelMetaRows.Count)
        {
            _modelMetaRows[idx].Visible = !_modelMetaRows[idx].Visible;
        }
    }

    [Command]
    private void ToggleAllModelMeta()
    {
        var showAll = false;
        for (var i = 0; i < _modelMetaRows.Count; i++)
        {
            if (!_modelMetaRows[i].Visible)
            {
                showAll = true;
                break;
            }
        }

        for (var i = 0; i < _modelMetaRows.Count; i++)
        {
            _modelMetaRows[i].Visible = showAll;
        }
    }

    [Command]
    private void EditModelMetaCell(int packed)
    {
        var rowIndex = packed / 8;
        var field = packed % 8;
        if (rowIndex < 0 || rowIndex >= _modelMetaRows.Count || field < 0 || field > 5)
        {
            return;
        }

        _modelMetaEditRow = rowIndex;
        _modelMetaEditField = field;
        _modelMetaCellEditor.SetText(ModelMetaCellRawText(_modelMetaRows[rowIndex], field));
        Focus(7000 + rowIndex * 8 + field);
    }

    [Command]
    private void CommitModelMetaCell()
    {
        if (_modelMetaEditRow < 0 || _modelMetaEditRow >= _modelMetaRows.Count)
        {
            _modelMetaEditRow = -1;
            _modelMetaEditField = -1;
            return;
        }

        var row = _modelMetaRows[_modelMetaEditRow];
        ValidateModelMetaRow(row);
        RefreshModelMetaRowPresentation(row);
        _modelMetaEditRow = -1;
        _modelMetaEditField = -1;
    }

    [Command]
    private void ModelMetaCellChanged()
    {
        if (_modelMetaEditRow < 0 || _modelMetaEditRow >= _modelMetaRows.Count || _modelMetaEditField < 0 || _modelMetaEditField > 5)
        {
            return;
        }

        var row = _modelMetaRows[_modelMetaEditRow];
        var text = _modelMetaCellEditor.Text.ToString().Trim();
        var field = _modelMetaEditField;
        if (field is 0 or 1)
        {
            if (text.Length == 0)
            {
                row.Override = field == 0
                    ? row.Override with { ContextWindow = null }
                    : row.Override with { MaxOutputTokens = null };
                if (field == 0)
                {
                    row.ContextInvalid = false;
                }
                else
                {
                    row.MaxOutputInvalid = false;
                }
            }
            else if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                row.Override = field == 0
                    ? row.Override with { ContextWindow = value }
                    : row.Override with { MaxOutputTokens = value };
                if (field == 0)
                {
                    row.ContextInvalid = false;
                }
                else
                {
                    row.MaxOutputInvalid = false;
                }
            }
            else if (field == 0)
            {
                row.ContextInvalid = true;
            }
            else
            {
                row.MaxOutputInvalid = true;
            }
        }
        else
        {
            double? parsed = null;
            var valid = text.Length == 0;
            if (!valid && TryParseModelMetaPrice(text, out var price))
            {
                valid = true;
                parsed = price;
            }

            switch (field)
            {
                case 2:
                    row.InputInvalid = !valid;
                    if (valid)
                    {
                        row.Override = row.Override with { Input = parsed };
                    }

                    break;
                case 3:
                    row.OutputInvalid = !valid;
                    if (valid)
                    {
                        row.Override = row.Override with { Output = parsed };
                    }

                    break;
                case 4:
                    row.CacheReadInvalid = !valid;
                    if (valid)
                    {
                        row.Override = row.Override with { CacheRead = parsed };
                    }

                    break;
                default:
                    row.CacheWriteInvalid = !valid;
                    if (valid)
                    {
                        row.Override = row.Override with { CacheWrite = parsed };
                    }

                    break;
            }
        }

        ValidateModelMetaRow(row);
        RefreshModelMetaRowPresentation(row);
    }

    [Command]
    private void ResetModelMetadata()
    {
        var provider = FindEditableProvider(_modelMetaProviderId);
        if (provider is null)
        {
            return;
        }

        BuildModelMetaRows(provider, ignoreOverrides: true);
        _modelMetaStatus = Loc.Instance["appearance.reset"];
        _modelMetaStatusError = false;
    }

    [Command]
    private async void SaveModelMetadata()
    {
        if (_modelMetaBusy)
        {
            return;
        }

        for (var i = 0; i < _modelMetaRows.Count; i++)
        {
            ValidateModelMetaRow(_modelMetaRows[i]);
        }

        var invalid = 0;
        for (var i = 0; i < _modelMetaRows.Count; i++)
        {
            if (_modelMetaRows[i].HasErrors)
            {
                invalid++;
            }
        }

        if (invalid > 0)
        {
            _modelMetaStatus = string.Format(Loc.Instance["validation.saveBlocked"], invalid.ToString(CultureInfo.InvariantCulture));
            _modelMetaStatusError = true;
            Invalidate();
            return;
        }

        _modelMetaBusy = true;
        try
        {
            var (ok, message) = await PersistModelMetadataRowsAsync(_modelMetaProviderId, _modelMetaRows).ConfigureAwait(true);
            if (_modelMetaOpen)
            {
                _modelMetaStatus = message;
                _modelMetaStatusError = !ok;
            }
        }
        finally
        {
            _modelMetaBusy = false;
            Invalidate();
        }
    }

    private async Task<(bool Ok, string Message)> PersistModelMetadataRowsAsync(string providerId, List<ModelMetaRowState> rows)
    {
        Dictionary<string, ForgeModelMetaOverride>? overrides = null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        var rowModels = new string[rows.Count];
        var rowVisible = new bool[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            rowModels[i] = row.Model;
            rowVisible[i] = row.Visible;
            names.Add(row.Model);
            if (!row.Override.IsEmpty)
            {
                overrides ??= new Dictionary<string, ForgeModelMetaOverride>(StringComparer.Ordinal);
                overrides[row.Model] = row.Override;
            }
        }

        if (CanPersist)
        {
            var provider = FindEditableProvider(providerId);
            if (provider is null)
            {
                return (false, Loc.Instance["providers.store.saveFailed"]);
            }

            var updated = provider with { ModelMeta = overrides };
            var settingsPath = SettingsPath;
            var dataDir = DataDir;
            var res = await Task.Run(
                () => ForgeSettingsStore.SaveProvider(settingsPath, dataDir, updated, newApiKey: null, setAsDefault: updated.IsDefault))
                .ConfigureAwait(true);
            if (!res.Ok)
            {
                return (false, res.Message);
            }
        }

        var hidden = new List<string>();
        var existing = _prefs.ModelsHidden;
        if (existing is not null)
        {
            foreach (var name in existing)
            {
                if (!names.Contains(name))
                {
                    hidden.Add(name);
                }
            }
        }

        for (var i = 0; i < rowModels.Length; i++)
        {
            if (!rowVisible[i])
            {
                hidden.Add(rowModels[i]);
            }
        }

        hidden.Sort(StringComparer.Ordinal);
        _prefs = _prefs with { ModelsHidden = [.. hidden] };
        SyncModelMetadataWindowVisibility();
        SavePreferences(string.Empty);
        _host?.OnSettingsRefreshRequested();
        RefreshRemovedProviders();
        RecalculateProviderModelStats();
        return (true, Loc.Instance["providers.meta.saved"]);
    }

    [Command]
    private async void RefreshModelMetadata()
    {
        if (_modelMetaBusy || _modelMetaProviderId.Length == 0)
        {
            return;
        }

        var provider = FindEditableProvider(_modelMetaProviderId);
        if (provider is null)
        {
            return;
        }

        _modelMetaBusy = true;
        _modelMetaStatus = string.Empty;
        _modelMetaStatusError = false;
        try
        {
            var list = await ForgeProviderProbe.FetchModelsAsync(DataDir, provider, null, CancellationToken.None).ConfigureAwait(true);
            if (!_modelMetaOpen || !string.Equals(_modelMetaProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            ForgeProviderProbe.WriteCachedModels(DataDir, provider.Id, list);
            BuildModelMetaRows(provider, ignoreOverrides: false);
            _modelMetaStatus = string.Format(Loc.Instance["providers.editor.modelsFetched"], TextFormat.Number(list.Ids.Count));
            _modelMetaStatusError = false;
            _host?.OnSettingsRefreshRequested();
            RecalculateProviderModelStats();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_modelMetaOpen)
            {
                _modelMetaStatus = ex.Message;
                _modelMetaStatusError = true;
            }
        }
        finally
        {
            _modelMetaBusy = false;
            Invalidate();
        }
    }

    private void RefreshCatalogStatusFromDisk()
    {
        if (_catalogRefreshService?.IsBusy == true)
        {
            _catalogSyncStatus = Loc.Instance["modelCatalog.updating"];
            return;
        }

        if (string.IsNullOrWhiteSpace(DataDir))
        {
            _catalogSyncStatus = Loc.Instance["modelCatalog.never"];
            return;
        }

        var path = Path.Combine(DataDir, "model-catalog.json");
        try
        {
            if (!File.Exists(path))
            {
                _catalogSyncStatus = Loc.Instance["modelCatalog.never"];
                return;
            }

            if (ModelCatalogJson.TryReadHeader(File.ReadAllBytes(path), out var header, out _) && header is not null)
            {
                var updatedText = string.Format(
                    Loc.Instance["modelCatalog.updated"],
                    header.FetchedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                _catalogSyncStatus = header.ModelCount > 0
                    ? updatedText + " · " + string.Format(
                        Loc.Instance["modelCatalog.counts"],
                        TextFormat.Number(header.ProviderCount),
                        TextFormat.Number(header.ModelCount))
                    : updatedText;
            }
            else
            {
                _catalogSyncStatus = Loc.Instance["modelCatalog.never"];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _catalogSyncStatus = Loc.Instance["modelCatalog.never"];
        }
    }

    [Command]
    private void CatalogUrlFocusChanged()
    {
        if (FocusIsIn("settings_catalog_url"))
        {
            _catalogUrlHadFocus = true;
            return;
        }

        if (_catalogUrlHadFocus)
        {
            _catalogUrlHadFocus = false;
            CommitCatalogSource();
        }
    }

    [Command]
    private async void CommitCatalogSource()
    {
        var url = _catalogUrlEditor.Text.ToString().Trim();
        if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
        {
            _catalogProblem = Loc.Instance["modelCatalog.sourceInvalid"];
            return;
        }

        _catalogProblem = string.Empty;
        var changed = !string.Equals(url, _modelCatalog.SourceUrl, StringComparison.Ordinal);
        if (!await SaveCatalogSourceAsync(url).ConfigureAwait(true))
        {
            return;
        }

        if (changed)
        {
            await FetchCatalogAsync(forceRefresh: true).ConfigureAwait(true);
        }
    }

    private async Task<bool> SaveCatalogSourceAsync(string url)
    {
        if (CanPersist)
        {
            var settingsPath = SettingsPath;
            var catalog = _modelCatalog with { SourceUrl = url };
            var res = await Task.Run(() => ForgeSettingsStore.SaveModelCatalogSettings(settingsPath, catalog)).ConfigureAwait(true);
            if (!res.Ok)
            {
                _catalogProblem = res.Message;
                return false;
            }
        }

        _modelCatalog = _modelCatalog with { SourceUrl = url };
        return true;
    }

    [Command]
    private async void SyncModelCatalog()
    {
        if (_catalogBusy)
        {
            return;
        }

        var url = _catalogUrlEditor.Text.ToString().Trim();
        if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
        {
            _catalogProblem = Loc.Instance["modelCatalog.sourceInvalid"];
            return;
        }

        _catalogProblem = string.Empty;
        if (!string.Equals(url, _modelCatalog.SourceUrl, StringComparison.Ordinal) &&
            !await SaveCatalogSourceAsync(url).ConfigureAwait(true))
        {
            return;
        }

        await FetchCatalogAsync(forceRefresh: true).ConfigureAwait(true);
    }

    private ForgeModelCatalogRefreshService GetModelCatalogRefreshService()
    {
        ForgeModelCatalogRefreshService service;
        if (_automationRuntime is not null)
        {
            service = _automationRuntime.ModelCatalogRefresh;
        }
        else if (CanPersist && !string.IsNullOrWhiteSpace(DataDir) && !string.IsNullOrWhiteSpace(SettingsPath))
        {
            service = EnsureAutomationRuntime().ModelCatalogRefresh;
        }
        else
        {
            service = _ownedModelCatalogRefresh ??= new ForgeModelCatalogRefreshService(
                SettingsPath,
                DataDir,
                () => _modelCatalog.SourceUrl);
        }

        if (!ReferenceEquals(_catalogRefreshService, service))
        {
            if (_catalogRefreshService is not null)
            {
                _catalogRefreshService.Changed -= OnCatalogRefreshServiceChanged;
            }

            _catalogRefreshService = service;
            service.Changed += OnCatalogRefreshServiceChanged;
            if (service.IsBusy)
            {
                _catalogSyncStatus = Loc.Instance["modelCatalog.updating"];
            }
        }

        return service;
    }

    private void OnCatalogRefreshServiceChanged() => Post(SyncCatalogRefreshStateCommand);

    [Command]
    private void SyncCatalogRefreshState()
    {
        var service = _catalogRefreshService;
        if (_closed || service is null)
        {
            return;
        }

        if (service.IsBusy)
        {
            _catalogSyncStatus = Loc.Instance["modelCatalog.updating"];
            Invalidate();
            return;
        }

        if (_catalogBusy)
        {
            return;
        }

        RefreshCatalogStatusFromDisk();
        RecalculateProviderModelStats();
        _host?.OnSettingsRefreshRequested();
        Invalidate();
    }

    private async Task FetchCatalogAsync(bool forceRefresh = false)
    {
        if (_catalogBusy)
        {
            return;
        }

        _catalogBusy = true;
        _catalogProblem = string.Empty;
        _catalogSyncStatus = Loc.Instance["modelCatalog.updating"];
        try
        {
            var service = GetModelCatalogRefreshService();
            var result = await service
                .RefreshAsync(ForgeModelCatalogRefreshMode.Manual, forceRefresh, CancellationToken.None)
                .ConfigureAwait(true);
            if (result.Outcome == ForgeModelCatalogRefreshOutcome.Skipped && service.IsBusy)
            {
                // Another caller (a scheduled/startup refresh) is using the single-flight service; its Changed event
                // will bring the status back up to date once it finishes.
                _catalogSyncStatus = Loc.Instance["modelCatalog.updating"];
                Invalidate();
                return;
            }

            if (result.Outcome == ForgeModelCatalogRefreshOutcome.Failed)
            {
                _catalogProblem = string.Format(
                    Loc.Instance["modelCatalog.failed"],
                    result.Failure ?? Loc.Instance["backend.settings.operationFailed"]);
                RefreshCatalogStatusFromDisk();
                return;
            }

            RefreshCatalogStatusFromDisk();
            _host?.OnSettingsRefreshRequested();
            RecalculateProviderModelStats();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _catalogProblem = string.Format(Loc.Instance["modelCatalog.failed"], ex.Message);
            RefreshCatalogStatusFromDisk();
        }
        finally
        {
            _catalogBusy = false;
        }
    }

    // ─── Commands: Agents & Compaction ──────────────────────────────────────
    [Command]
    private void ClearAgentDefaultAt(int idx)
    {
        if (idx < 0 || idx >= _agentRows.Count)
        {
            return;
        }

        var agentId = _agentRows[idx].Id;
        if (_modelPickerFor == idx)
        {
            _modelPickerFor = -1;
        }

        ApplyAgentDefaultChange(agentId, null);
    }

    [Command]
    private void ToggleToolImagesToModel()
    {
        _prefs = _prefs with { ChatToolImagesToModel = !_prefs.ChatToolImagesToModel };
        SavePreferences(string.Empty);
    }

    [Command]
    private void DefaultContextWindowFocusChanged()
    {
        if (FocusIsIn("ag_dcw_input"))
        {
            _defaultContextWindowHadFocus = true;
            return;
        }

        if (_defaultContextWindowHadFocus)
        {
            _defaultContextWindowHadFocus = false;
            SaveDefaultContextWindow();
        }
    }

    [Command]
    private async void SaveDefaultContextWindow()
    {
        var text = _defaultContextWindowEditor.Text.ToString().Trim();
        if (!ForgeSettingsStore.IsValidContextWindowText(text))
        {
            _agentProblem = Loc.Instance["providers.defaults.contextWindowInvalid"];
            return;
        }

        _agentProblem = string.Empty;
        _modelCatalog = _modelCatalog with { DefaultContextWindow = text };
        if (CanPersist)
        {
            var settingsPath = SettingsPath;
            var catalog = _modelCatalog;
            var res = await Task.Run(() => ForgeSettingsStore.SaveModelCatalogSettings(settingsPath, catalog)).ConfigureAwait(true);
            _agentProblem = res.Ok ? string.Empty : res.Message;
        }
        else
        {
            _agentProblem = string.Empty;
        }
    }

    [Command]
    private void ToggleCompactionFlag(int flagId)
    {
        _compaction = flagId switch
        {
            1 => _compaction with { Auto = !_compaction.Auto },
            2 => _compaction with { Background = !_compaction.Background },
            3 => _compaction with { IdleCompaction = !_compaction.IdleCompaction },
            4 => _compaction with { CompactionJobs = !_compaction.CompactionJobs },
            _ => _compaction,
        };
        SaveCompactionNow();
    }

    [Command]
    private void CommitCompactionKeepTokens()
    {
        var text = _compactionKeepTokensEditor.Text.ToString().Trim();
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var keepTokens) || keepTokens < 0)
        {
            _compactionProblem = Loc.Instance["compaction.settings.keepTokensInvalid"];
            return;
        }

        _compactionProblem = string.Empty;
        _compaction = _compaction with { KeepTokens = keepTokens };
        SaveCompactionNow();
    }

    [Command]
    private void CommitCompactionBuffer()
    {
        var buffer = _compactionBufferEditor.Text.ToString().Trim();
        if (!ForgeSettingsStore.TryParseCompactionBuffer(buffer, out var parsedBuffer))
        {
            _compactionProblem = Loc.Instance["compaction.settings.bufferInvalid"];
            return;
        }

        _compactionProblem = string.Empty;
        _compaction = _compaction with { Buffer = parsedBuffer?.Format() ?? string.Empty };
        SaveCompactionNow();
    }

    [Command]
    private void CompactionBufferFocusChanged()
    {
        if (FocusIsIn("ag_comp_buf"))
        {
            _compactionBufferHadFocus = true;
            return;
        }

        if (_compactionBufferHadFocus)
        {
            _compactionBufferHadFocus = false;
            CommitCompactionBuffer();
        }
    }

    [Command]
    private void ClearCompactionSummaryModel()
    {
        if (_modelPickerFor == ModelPickerCompaction)
        {
            _modelPickerFor = -1;
        }

        ApplyAgentDefaultChange("compaction", null);
    }

    private async void SaveCompactionNow()
    {
        if (CanPersist)
        {
            var settingsPath = SettingsPath;
            var compaction = _compaction;
            var res = await Task.Run(() => ForgeSettingsStore.SaveCompactionSettings(settingsPath, compaction)).ConfigureAwait(true);
            _compactionProblem = res.Ok ? string.Empty : res.Message;
            if (res.Ok)
            {
                _host?.OnSettingsRefreshRequested();
            }
        }
        else
        {
            _compactionProblem = string.Empty;
        }
    }

    // ─── Commands: Prompts ──────────────────────────────────────────────────
    [Command]
    private void SetPromptFilter(int idx) => _promptFilterIdx = Math.Clamp(idx, 0, 2);

    private bool ConfirmPromptDiscard(int target)
    {
        if (!_promptDirty || (_promptDiscardArmed && _promptDiscardTarget == target))
        {
            _promptDiscardArmed = false;
            _promptDiscardTarget = -2;
            return true;
        }

        _promptDiscardArmed = true;
        _promptDiscardTarget = target;
        SetPromptStatus(Loc.Instance["prompts.message.unsaved"], isError: true);
        return false;
    }

    [Command]
    private void SelectPromptItem(int idx)
    {
        if (idx < 0 || idx >= _promptItems.Count)
        {
            return;
        }

        if (!_isCreatingPrompt && idx == _selectedPromptIdx && _promptDirty)
        {
            return;
        }

        if (!ConfirmPromptDiscard(idx))
        {
            return;
        }

        _selectedPromptIdx = idx;
        _isCreatingPrompt = false;
        _promptReloadVersion++;
        CancelPromptValidation();
        SyncPromptEditorFromSelection();
    }

    private void OpenNewPrompt(string? body)
    {
        _promptReloadVersion++;
        _isCreatingPrompt = true;
        _confirmDeletePrompt = false;
        _newPromptKindIdx = 0;
        _newPromptScopeIdx = 0;
        SetPromptStatus(string.Empty, isError: false);
        _promptDirty = false;
        _promptDiscardArmed = false;
        _promptDiscardTarget = -2;
        _promptProblems.Clear();
        _promptIdEditor.SetText(string.Empty);
        _promptContentEditor.SetText(PromptCommandSkeleton + (body ?? string.Empty));
        UpdatePromptValidation();
    }

    [Command]
    private void StartNewPrompt()
    {
        if (!ConfirmPromptDiscard(-1))
        {
            return;
        }

        OpenNewPrompt(null);
    }

    [Command]
    private void PromptContentChanged()
    {
        if (_isCreatingPrompt)
        {
            var content = _promptContentEditor.Text.ToString();
            var id = _promptIdEditor.Text.ToString();
            _promptDirty = id.Length > 0 || !string.Equals(content, CurrentPromptSkeleton(), StringComparison.Ordinal);
            _promptDiscardArmed = false;
            SchedulePromptValidation();
            return;
        }

        if (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count)
        {
            var current = _promptItems[_selectedPromptIdx];
            if (string.Equals(current.Scope, "builtin", StringComparison.Ordinal))
            {
                return;
            }

            _promptDirty = !string.Equals(_promptContentEditor.Text.ToString(), current.Content, StringComparison.Ordinal);
            _promptDiscardArmed = false;
            SchedulePromptValidation();
        }
    }

    [Command]
    private void PromptIdChanged()
    {
        if (_isCreatingPrompt)
        {
            _promptDirty = true;
            _promptDiscardArmed = false;
            SchedulePromptValidation();
        }
    }

    internal void OpenNewPromptPrefilled(string content)
    {
        NavigateToSection("prompts");
        if (!ConfirmPromptDiscard(-1))
        {
            Invalidate();
            return;
        }

        OpenNewPrompt(content ?? string.Empty);
        if (_host is not null)
        {
            _ = RefreshPromptListOnShowAsync();
        }

        Invalidate();
    }

    [Command]
    private void SelectNewPromptKind(int idx)
    {
        var clamped = Math.Clamp(idx, 0, PromptKindLabels.Length - 1);
        _newPromptKindIdx = clamped;
        _openDropdownId = 0;
        if (_isCreatingPrompt)
        {
            var text = _promptContentEditor.Text.ToString();
            if (!_promptDirty
                || string.Equals(text, PromptCommandSkeleton, StringComparison.Ordinal)
                || string.Equals(text, PromptAgentSkeleton, StringComparison.Ordinal))
            {
                _promptContentEditor.SetText(CurrentPromptSkeleton());
                _promptDirty = false;
            }

            SchedulePromptValidation();
        }
    }

    [Command]
    private void SelectNewPromptScope(int idx) =>
        _newPromptScopeIdx = string.IsNullOrWhiteSpace(WorkspaceDir) ? 0 : Math.Clamp(idx, 0, 1);

    [Command]
    private async void CopyPromptToScope(int scopeIdx)
    {
        if (_selectedPromptIdx < 0 || _selectedPromptIdx >= _promptItems.Count)
        {
            return;
        }

        var src = _promptItems[_selectedPromptIdx];
        var scope = scopeIdx == 1 ? "project" : "global";
        if (scope == "project" && string.IsNullOrWhiteSpace(WorkspaceDir))
        {
            SetPromptStatus(Loc.Instance["prompts.editor.noWorkspace"], isError: true);
            return;
        }

        var copy = src with { Scope = scope, IsOverride = src.HasBuiltIn, Content = _promptContentEditor.Text.ToString(), Revision = null };
        if (CanPersist)
        {
            var dataDir = DataDir;
            var workspace = WorkspaceDir;
            var res = await Task.Run(() => ForgeSettingsStore.SavePromptTemplate(dataDir, workspace, copy, expectedRevision: null)).ConfigureAwait(true);
            if (!res.Ok)
            {
                SetPromptStatus(res.Message, isError: true);
                return;
            }

            await ReloadPromptItemsAsync(selectId: src.Id, selectScope: scope, selectKind: src.Kind).ConfigureAwait(true);
            SetPromptStatus(Loc.Instance["prompts.message.copied"], isError: false);
        }
        else
        {
            copy = copy with { Title = src.Id, IsOverride = src.HasBuiltIn };
            _promptItems.Add(copy);
            _selectedPromptIdx = _promptItems.Count - 1;
            _isCreatingPrompt = false;
            SyncPromptEditorFromSelection();
            SetPromptStatus(Loc.Instance["prompts.message.copied"], isError: false);
        }
    }

    [Command]
    private async void SaveCurrentPrompt()
    {
        var id = _isCreatingPrompt
            ? _promptIdEditor.Text.ToString().Trim()
            : (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count ? _promptItems[_selectedPromptIdx].Id : string.Empty);
        var kind = _isCreatingPrompt
            ? PromptKindTokens[Math.Clamp(_newPromptKindIdx, 0, PromptKindTokens.Length - 1)]
            : (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count ? _promptItems[_selectedPromptIdx].Kind : "command");
        var scope = _isCreatingPrompt
            ? (_newPromptScopeIdx == 1 ? "project" : "global")
            : (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count ? _promptItems[_selectedPromptIdx].Scope : "global");
        if (string.Equals(scope, "builtin", StringComparison.Ordinal))
        {
            SetPromptStatus(Loc.Instance["prompts.message.readOnly"], isError: true);
            return;
        }

        if (scope == "project" && string.IsNullOrWhiteSpace(WorkspaceDir))
        {
            SetPromptStatus(Loc.Instance["prompts.editor.noWorkspace"], isError: true);
            return;
        }

        if (!PromptTemplateIds.IsValid(id))
        {
            SetPromptStatus(Loc.Instance["prompts.message.invalidId"], isError: true);
            return;
        }

        var content = _promptContentEditor.Text.ToString();
        IReadOnlyList<PromptTemplateProblem> problems;
        try
        {
            problems = await Task.Run(() => ForgeSettingsStore.ValidatePromptTemplate(kind, id, content)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetPromptStatus(string.Format(Loc.Instance["prompts.message.failed"], ex.Message), isError: true);
            return;
        }

        if (problems.Count > 0)
        {
            CancelPromptValidation();
            ApplyPromptProblems(problems);
            SetPromptStatus(Loc.Instance["prompts.message.invalid"], isError: true);
            return;
        }

        var wasCreating = _isCreatingPrompt;
        var expectedRevision = wasCreating
            ? null
            : (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count ? _promptItems[_selectedPromptIdx].Revision : null);
        var item = new ForgePromptItem(id, id, kind, scope, string.Empty, content, IsOverride: true, HasBuiltIn: kind != "slot" && ForgeSettingsStore.PromptHasBuiltIn(kind, id));

        if (CanPersist)
        {
            var dataDir = DataDir;
            var workspace = WorkspaceDir;
            var res = await Task.Run(() => ForgeSettingsStore.SavePromptTemplate(dataDir, workspace, item, expectedRevision)).ConfigureAwait(true);
            if (!res.Ok)
            {
                SetPromptStatus(res.Message, isError: true);
                return;
            }

            _isCreatingPrompt = false;
            _promptDirty = false;
            _promptDiscardArmed = false;
            _promptDiscardTarget = -2;
            await ReloadPromptItemsAsync(selectId: id, selectScope: scope, selectKind: kind).ConfigureAwait(true);
            SetPromptStatus(Loc.Instance["prompts.message.saved"], isError: false);
        }
        else
        {
            if (wasCreating)
            {
                _promptItems.Add(item with { Revision = string.Empty });
                _selectedPromptIdx = _promptItems.Count - 1;
                _isCreatingPrompt = false;
            }
            else if (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count)
            {
                var prior = _promptItems[_selectedPromptIdx];
                _promptItems[_selectedPromptIdx] = item with
                {
                    Revision = prior.Revision,
                    FilePath = prior.FilePath,
                    Description = prior.Description,
                    Mode = prior.Mode,
                    IsShadowed = prior.IsShadowed,
                    Title = prior.Title,
                };
            }

            _promptDirty = false;
            SyncPromptEditorFromSelection();
            SetPromptStatus(Loc.Instance["prompts.message.saved"], isError: false);
        }
    }

    [Command]
    private async void RevertCurrentPrompt()
    {
        if (_isCreatingPrompt)
        {
            _promptContentEditor.SetText(CurrentPromptSkeleton());
            _promptDirty = false;
            _promptDiscardArmed = false;
            _promptDiscardTarget = -2;
            SetPromptStatus(string.Empty, isError: false);
            UpdatePromptValidation();
            return;
        }

        if (_selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count
            && string.Equals(_promptItems[_selectedPromptIdx].Scope, "builtin", StringComparison.Ordinal))
        {
            return;
        }

        _promptDirty = false;
        _promptDiscardArmed = false;
        _promptDiscardTarget = -2;
        await ReloadPromptItemsAsync().ConfigureAwait(true);
    }

    [Command]
    private void RequestDeletePrompt() => _confirmDeletePrompt = true;

    [Command]
    private void CancelDeletePrompt() => _confirmDeletePrompt = false;

    [Command]
    private async void DeleteCurrentPrompt()
    {
        _confirmDeletePrompt = false;
        if (_selectedPromptIdx < 0 || _selectedPromptIdx >= _promptItems.Count)
        {
            return;
        }

        var item = _promptItems[_selectedPromptIdx];
        if (CanPersist && !string.IsNullOrWhiteSpace(item.Revision))
        {
            var dataDir = DataDir;
            var workspace = WorkspaceDir;
            var res = await Task.Run(() => ForgeSettingsStore.DeletePromptTemplate(dataDir, workspace, item)).ConfigureAwait(true);
            if (!res.Ok)
            {
                SetPromptStatus(res.Message, isError: true);
                return;
            }

            _promptDirty = false;
            _promptDiscardArmed = false;
            await ReloadPromptItemsAsync(selectId: item.Id, selectKind: item.Kind, selectScope: "builtin").ConfigureAwait(true);
            var showsBuiltIn = _selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count
                && string.Equals(_promptItems[_selectedPromptIdx].Scope, "builtin", StringComparison.Ordinal)
                && string.Equals(_promptItems[_selectedPromptIdx].Id, item.Id, StringComparison.Ordinal)
                && string.Equals(_promptItems[_selectedPromptIdx].Kind, item.Kind, StringComparison.Ordinal);
            if (showsBuiltIn)
            {
                SetPromptStatus(Loc.Instance["prompts.message.deleted"], isError: false);
            }
            else
            {
                _selectedPromptIdx = -1;
                SyncPromptEditorFromSelection();
            }
        }
        else
        {
            _promptItems.RemoveAt(_selectedPromptIdx);
            _promptDirty = false;
            _selectedPromptIdx = _promptItems.Count > 0 ? Math.Clamp(_selectedPromptIdx, 0, _promptItems.Count - 1) : 0;
            SyncPromptEditorFromSelection();
            SetPromptStatus(Loc.Instance["prompts.message.deleted"], isError: false);
        }
    }

    // ─── Commands: Verification ─────────────────────────────────────────────
    [Command]
    private void SetVerificationScope(int idx)
    {
        _verificationWorkspaceScope = idx == 1;
        _verification = ForgeSettingsStore.LoadVerificationSettings(SettingsPath, WorkspaceDir, _verificationWorkspaceScope);
        RefreshVerificationTexts();
    }

    [Command]
    private void SetVerificationMode(int idx)
    {
        var mode = idx == 1 ? "formal-e2e" : "hybrid";
        _verification = _verification with { Mode = mode };
        SaveVerificationNow();
    }

    [Command]
    private void ToggleVerificationGuardrail(int flagId)
    {
        _verification = flagId switch
        {
            1 => _verification with { RequireFullTraceability = !_verification.RequireFullTraceability },
            2 => _verification with { RejectVacuousProofs = !_verification.RejectVacuousProofs },
            3 => _verification with { ExemptLegacyUnitTests = !_verification.ExemptLegacyUnitTests },
            _ => _verification,
        };
        SaveVerificationNow();
    }

    [Command]
    private void ClearWorkspaceVerificationOverride()
    {
        if (CanPersist)
        {
            var res = ForgeSettingsStore.ClearWorkspaceVerificationOverride(WorkspaceDir);
            if (res.Ok)
            {
                _host?.OnSettingsVerificationPolicyChanged(
                    string.Equals(_verification.Mode, "formal-e2e", StringComparison.OrdinalIgnoreCase) ? "FormalE2E" : "Hybrid");
            }
        }

        _verification = ForgeSettingsStore.LoadVerificationSettings(SettingsPath, WorkspaceDir, _verificationWorkspaceScope);
        RefreshVerificationTexts();
    }

    [Command]
    private void ToggleReviewGateFlag(int flagId)
    {
        _prefs = flagId switch
        {
            1 => _prefs with { AgentReviewEnabled = !_prefs.AgentReviewEnabled },
            2 => _prefs with { ReviewAutoFix = !_prefs.ReviewAutoFix },
            _ => _prefs,
        };
        SavePreferences(string.Empty);
    }

    private void SaveVerificationNow()
    {
        var ok = true;
        if (CanPersist)
        {
            var res = ForgeSettingsStore.SaveVerificationSettings(SettingsPath, WorkspaceDir, _verificationWorkspaceScope, _verification);
            ok = res.Ok;
            if (res.Ok)
            {
                _verification = _verification with
                {
                    HasWorkspaceOverride = _verificationWorkspaceScope || _verification.HasWorkspaceOverride,
                    Problem = string.Empty,
                };
            }
            else
            {
                _verification = _verification with { Problem = res.Message };
            }
        }
        else
        {
            _verification = _verification with { Problem = string.Empty };
        }

        if (ok)
        {
            _host?.OnSettingsVerificationPolicyChanged(
                string.Equals(_verification.Mode, "formal-e2e", StringComparison.OrdinalIgnoreCase) ? "FormalE2E" : "Hybrid");
        }

        RefreshVerificationTexts();
    }

    // ─── Render: Group 2 ────────────────────────────────────────────────────
    private bool HasReadyProvider() => _hasReadyProvider;

    private static ProviderRowCache BuildProviderRowCache(ForgeEditableProvider prov, int modelCount)
    {
        var isAcp = prov.IsAcp || string.Equals(prov.Protocol, "acp", StringComparison.OrdinalIgnoreCase);
        ProviderRowStatusKind kind;
        string credentialText;
        string statusDetail;
        if (isAcp)
        {
            if (modelCount > 0)
            {
                kind = ProviderRowStatusKind.Ready;
                statusDetail = string.Format(Loc.Instance["providers.status.acp"], TextFormat.Number(modelCount));
                credentialText = statusDetail;
            }
            else
            {
                kind = ProviderRowStatusKind.Unprobed;
                statusDetail = Loc.Instance["providers.status.acpUnprobed"];
                credentialText = statusDetail;
            }
        }
        else
        {
            var authKind = string.IsNullOrWhiteSpace(prov.AuthKind) ? "api-key" : prov.AuthKind.Trim().ToLowerInvariant();
            if (IsSubscriptionAuthKind(authKind))
            {
                kind = prov.HasStoredSecret ? ProviderRowStatusKind.Ready : ProviderRowStatusKind.NeedsSignIn;
                credentialText = authKind switch
                {
                    "github-copilot" => prov.HasStoredSecret ? Loc.Instance["providers.status.copilot"] : Loc.Instance["providers.status.copilotSignIn"],
                    "kimi-code" => prov.HasStoredSecret ? Loc.Instance["providers.status.kimi"] : Loc.Instance["providers.status.kimiSignIn"],
                    "xai-subscription" => prov.HasStoredSecret ? Loc.Instance["providers.status.xai"] : Loc.Instance["providers.status.xaiSignIn"],
                    "meta-subscription" => prov.HasStoredSecret ? Loc.Instance["providers.status.meta"] : Loc.Instance["providers.status.metaSignIn"],
                    _ => prov.HasStoredSecret ? Loc.Instance["providers.status.chatGpt"] : Loc.Instance["providers.status.chatGptSignIn"],
                };
                statusDetail = credentialText;
            }
            else
            {
                var envVar = prov.ApiKeyEnv;
                var envPresent = !string.IsNullOrWhiteSpace(envVar) && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envVar));
                if (envPresent)
                {
                    kind = ProviderRowStatusKind.Ready;
                    credentialText = string.Format(
                        Loc.Instance["providers.status.environment"],
                        envVar,
                        Loc.Instance["providers.status.managed"]);
                }
                else if (prov.HasStoredSecret)
                {
                    kind = ProviderRowStatusKind.Ready;
                    credentialText = string.Format(
                        Loc.Instance["providers.status.storedKey"],
                        Loc.Instance["providers.status.managed"]);
                }
                else if (!string.IsNullOrWhiteSpace(envVar))
                {
                    kind = ProviderRowStatusKind.NeedsKey;
                    credentialText = string.Format(Loc.Instance["providers.status.needsKeyVariable"], envVar);
                }
                else
                {
                    kind = ProviderRowStatusKind.NeedsKey;
                    credentialText = Loc.Instance["providers.status.needsKey"];
                }

                statusDetail = credentialText;
            }

            if (string.IsNullOrWhiteSpace(prov.BaseUrl))
            {
                kind = ProviderRowStatusKind.Error;
                statusDetail = Loc.Instance["providers.status.noBaseUrl"];
            }
        }

        var modelsLabel = modelCount == 0
            ? Loc.Instance["providers.row.modelsNone"]
            : string.Format(Loc.Instance["providers.row.models"], TextFormat.Number(modelCount));

        return new ProviderRowCache
        {
            CredentialText = credentialText,
            ModelsLabel = modelsLabel,
            StatusTooltip = kind switch
            {
                ProviderRowStatusKind.Ready => Loc.Instance["providers.section.connected"],
                ProviderRowStatusKind.NeedsKey => Loc.Instance["providers.status.needsKey"],
                ProviderRowStatusKind.NeedsSignIn => Loc.Instance["providers.row.statusNeedsSignIn"],
                ProviderRowStatusKind.Error => Loc.Instance["providers.row.statusError"],
                _ => Loc.Instance["providers.status.acpUnprobed"],
            },
            StatusDetail = statusDetail,
            StatusKind = kind,
            SupportsCacheTtl = ProviderSupportsCacheTtl(prov),
        };
    }

    private ProviderRowCache ProviderRowCacheFor(ForgeEditableProvider prov)
    {
        if (_providerRowCache.TryGetValue(prov.Id, out var cached))
        {
            return cached;
        }

        var count = ForgeProviderProbe.EffectiveModels(DataDir, prov).Count;
        cached = BuildProviderRowCache(prov, count);
        _providerRowCache[prov.Id] = cached;
        return cached;
    }

    private static ColorF ProviderStatusColor(ForgePalette p, ProviderRowStatusKind kind) => kind switch
    {
        ProviderRowStatusKind.Ready => p.StatusSuccess,
        ProviderRowStatusKind.Error => p.StatusError,
        _ => p.StatusWarning,
    };

    private static bool ProviderSupportsCacheTtl(ForgeEditableProvider prov)
    {
        var preset = ProviderPresets.FindOrDefault(prov.PresetId);
        return prov.CoreProtocol == ProviderProtocol.Anthropic || preset.CacheWiring == ProviderCacheWiring.OpenAi;
    }

    private static int ProviderCacheTtlIndex(string? ttl) => ttl switch
    {
        "5m" => 1,
        "1h" => 2,
        _ => 0,
    };

    private void RenderProviderSection(Ui<Command> ui, ForgePalette p)
    {
        var providers = CurrentEditableProviders();
        if (!HasReadyProvider())
        {
            using (ui.Row(id: "need_prov_banner").FillWidth().Pad(new Edges(14f, 10f, 14f, 10f)).Radius(ForgeMetrics.RadiusLg).Fill(p.SurfaceHover).Border(1f, p.StatusWarning).Gap(8f).ItemsCenter())
            {
                ui.Text(Loc.Instance["providers.banner.needProvider"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.StatusWarning).Wrap().Grow();
            }
        }

        using (BeginGroupCard(ui, p, string.Empty, "card_prov_catalog"))
        {
            using (ui.Column().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                using (ui.Row(id: "prov_cat_row").FillWidth().Gap(10f).ItemsCenter())
                {
                    ui.Text(Loc.Instance["modelCatalog.label"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(_catalogSyncStatus).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                    using (ui.Column().Grow().MinWidth(220f))
                    {
                        ui.ForgeTextField(_catalogUrlEditor, string.Empty, onSubmit: CommitCatalogSourceCommand, onFocusChange: CatalogUrlFocusChangedCommand, id: "settings_catalog_url", ariaLabel: Loc.Instance["modelCatalog.sourceLabel"]);
                    }

                    ui.ForgeButton(_catalogBusy ? Loc.Instance["modelCatalog.updating"] : Loc.Instance["modelCatalog.update"], SyncModelCatalogCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, leadingIcon: ForgeIcons.Refresh, disabled: _catalogBusy, id: "sync_catalog_btn");
                }

                ui.Text(Loc.Instance["modelCatalog.sourceHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                if (!string.IsNullOrEmpty(_catalogProblem))
                {
                    ui.Text(_catalogProblem).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.StatusError).Wrap();
                }
            }
        }

        using (ui.Column().FillWidth().Gap(6f))
        {
            using (ui.Row(id: "prov_connected_head").FillWidth().Pad(new Edges(2f, 0f, 0f, 0f)).Gap(12f).ItemsCenter())
            {
                ui.Text(Loc.Instance["providers.section.connected"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                ui.Text(_providerModelStatsText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                ui.ForgeButton(Loc.Instance["providers.section.refresh"], RefreshSettingsCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, leadingIcon: ForgeIcons.Refresh, id: "providers_refresh");
            }

            using (BeginGroupCard(ui, p, string.Empty, "card_prov_connected"))
            {
            if (providers.Count > 0)
            {
                for (var i = 0; i < providers.Count; i++)
                {
                    var prov = providers[i];
                    var rowCache = ProviderRowCacheFor(prov);
                    var statusColor = ProviderStatusColor(p, rowCache.StatusKind);
                    using (ui.Row(id: prov.Id).FillWidth().BorderBottom(1f, p.Border).Pad(new Edges(14f, 10f, 14f, 10f)).Gap(8f).ItemsCenter())
                    {
                        using (ui.Row().Grow().MinWidth(0f).Gap(8f).ItemsCenter())
                        {
                            ui.Text(prov.Name).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Ellipsis();
                            if (prov.IsDefault)
                            {
                                ui.ForgeGroupBadge(Loc.Instance["providers.row.default"], ForgeTone.Brand);
                            }
                        }

                        ui.Text(rowCache.CredentialText).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextMuted).Ellipsis();
                        if (rowCache.SupportsCacheTtl)
                        {
                            ui.ForgeDropdown(
                                CacheTtlLabels.Value,
                                ProviderCacheTtlIndex(prov.CacheTtl),
                                _openDropdownId == 400 + i,
                                ToggleDropdownCommand(400 + i),
                                DismissDropdownCommand,
                                ProviderRowCacheTtlSelector(i),
                                ForgeIcons.ChevronDown,
                                ForgeIcons.Check,
                                minWidth: 104f,
                                id: 400 + i,
                                tooltip: ProviderCacheTtlTooltipText);
                        }

                        ui.Box().Size(8f).Radius(4f).Fill(statusColor).Tooltip(rowCache.StatusTooltip);
                        ui.ForgeButton(rowCache.ModelsLabel, OpenModelMetadataCommand(prov.Id), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, leadingIcon: ForgeIcons.Eye, tooltip: rowCache.StatusDetail, id: 410 + i);
                        if (!prov.IsDefault)
                        {
                            ui.ForgeButton(Loc.Instance["providers.row.makeDefault"], MakeProviderDefaultCommand(prov.Id), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 420 + i);
                        }

                        ui.ForgeIconButton(ForgeIcons.Edit, Loc.Instance["providers.row.edit"], SelectProviderCommand(i), size: ForgeIconButtonSize.Large, usePrimaryInk: true, tooltip: Loc.Instance["providers.row.edit"], id: 430 + i);
                        ui.ForgeIconButton(ForgeIcons.Trash, Loc.Instance["providers.row.delete"], RequestDeleteProviderCommand(prov.Id), size: ForgeIconButtonSize.Large, isDanger: true, tooltip: Loc.Instance["providers.row.delete"], id: 440 + i);
                    }
                }
            }
            }
        }

        if (!string.IsNullOrEmpty(_providerProblem))
        {
            ui.Text(_providerProblem).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
        }

        if (_removedProviders.Count > 0)
        {
            using (BeginGroupCard(ui, p, Loc.Instance["providers.removed.title"], "card_prov_removed"))
            {
                for (var i = 0; i < _removedProviders.Count; i++)
                {
                    var removed = _removedProviders[i];
                    using (ui.Column(id: 4500 + i).FillWidth().BorderBottom(1f, p.Border).Pad(new Edges(14f, 10f, 14f, 10f)).Gap(2f))
                    {
                        using (ui.Row().Gap(8f).ItemsCenter())
                        {
                            ui.Text(removed.Name).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                            ui.ForgeGroupBadge(Loc.Instance["providers.removed.badge"], ForgeTone.Warning);
                        }

                        ui.Text(Loc.Instance["providers.removed.hint"])
                            .FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                    }
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["providers.section.custom"], "card_prov_custom"))
        {
            using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(10f).ItemsCenter())
            {
                ui.Text(Loc.Instance["providers.section.customHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap().Grow();
                ui.ForgeButton(Loc.Instance["providers.section.acp"], ToggleAcpCatalogPanelCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "prov_acp_btn");
                ui.ForgeButton(Loc.Instance["providers.section.addServer"], StartNewProviderCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Small, leadingIcon: ForgeIcons.Plus, id: "prov_new_btn");
            }
        }

        RenderAcpCatalogPanel(ui, p);

        using (ui.Column().FillWidth().Gap(6f))
        {
            using (ui.Column().FillWidth().Gap(6f))
            {
                ui.Text(Loc.Instance["providers.section.builtIn"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                ui.Text(Loc.Instance["providers.section.builtInHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
            }

            using (BeginGroupCard(ui, p, string.Empty, "card_prov_builtins"))
            {
                for (var i = 0; i < BuiltInOrder.Length; i++)
                {
                    var preset = ProviderPresets.Find(BuiltInOrder[i]);
                    if (preset is null)
                    {
                        continue;
                    }

                    var showsLogin = preset.Auth.HasFlag(ProviderAuthOptions.GitHubCopilot)
                        || preset.Auth.HasFlag(ProviderAuthOptions.KimiCode)
                        || preset.Auth.HasFlag(ProviderAuthOptions.XAiSubscription)
                        || preset.Auth.HasFlag(ProviderAuthOptions.MetaSubscription)
                        || preset.Auth.HasFlag(ProviderAuthOptions.ChatGptSubscription)
                        || preset.Auth.HasFlag(ProviderAuthOptions.OpenRouterOAuth);
                    using (ui.Row(id: preset.Id).FillWidth().BorderBottom(1f, p.Border).Pad(new Edges(14f, 10f, 14f, 10f)).Gap(8f).ItemsCenter())
                    {
                        ui.Text(preset.DisplayName).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow();
                        if (showsLogin)
                        {
                            ui.ForgeButton(Loc.Instance["providers.row.login"], StartBuiltInLoginCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 600 + i);
                        }

                        if (preset.Auth.HasFlag(ProviderAuthOptions.ApiKey))
                        {
                            ui.ForgeButton(Loc.Instance["providers.row.apiKey"], StartBuiltInApiKeyCommand(i), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: 620 + i);
                        }
                    }
                }
            }
        }
    }

    private void RenderProviderDeleteDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_confirmDeleteProvider)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            Loc.Instance["providers.row.delete"],
            CancelDeleteProviderCommand,
            ForgeIcons.Close,
            width: 460f,
            id: "provider_delete_dialog"))
        {
            using (ui.BeginForgeDialogBody())
            {
                ui.Text(_providerDeleteMessage)
                    .FontSize(ForgeMetrics.FontSizeBase)
                    .TextColor(p.TextPrimary)
                    .Wrap();
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["automations.banner.cancel"], CancelDeleteProviderCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "provider_delete_cancel");
                ui.ForgeButton(Loc.Instance["providers.deleteConfirm.action"], ConfirmDeleteProviderCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "provider_delete_confirm");
            }
        }
    }

    private const float ModelMetaVisibilityWidth = 84f;
    private const float ModelMetaCapabilitiesWidth = 124f;
    private const float ModelMetaReasoningWidth = 150f;
    private const float ModelMetaContextWidth = 112f;
    private const float ModelMetaMaxOutputWidth = 92f;
    private const float ModelMetaPriceWidth = 86f;

    private void RenderModelMetaNumberCell(
        Ui<Command> ui,
        ForgePalette p,
        int index,
        int field,
        float width,
        string text,
        string tooltip,
        bool own,
        bool inherited,
        bool invalid)
    {
        if (_modelMetaEditRow == index && _modelMetaEditField == field)
        {
            using (ui.Column().Width(width).KeepSize().Height(30f).Justify(Justify.Center))
            {
                ui.ForgeTextField(
                    _modelMetaCellEditor,
                    string.Empty,
                    onSubmit: CommitModelMetaCellCommand,
                    onChange: ModelMetaCellChangedCommand,
                    id: 7000 + index * 8 + field);
            }

            return;
        }

        var bg = own ? p.BrandTintStrong : p.BrandTint;
        var border = invalid ? p.StatusError : p.Border;
        var textColor = invalid ? p.StatusError : inherited ? p.TextSecondary : p.TextPrimary;
        var cell = ui.Row(id: 6000 + index * 8 + field)
            .Width(width)
            .KeepSize()
            .Height(30f)
            .PadX(6f)
            .Fill(bg)
            .BorderBottom(1f, border)
            .HoverFill(p.BrandTintHover)
            .Cursor(PointerCursor.Pointer)
            .OnClick(EditModelMetaCellCommand(index * 8 + field))
            .ItemsCenter();
        if (tooltip.Length > 0)
        {
            cell.Tooltip(tooltip);
        }

        using (cell)
        {
            if (text.Length > 0)
            {
                ui.Text(text).FontSize(ForgeMetrics.FontSizeSm).TextColor(textColor).Ellipsis();
            }
        }
    }

    private void RenderModelMetaRow(Ui<Command> ui, ForgePalette p, int index)
    {
        if (index < 0 || index >= _modelMetaRows.Count)
        {
            return;
        }

        var row = _modelMetaRows[index];
        using (ui.Row(id: 5000 + index).FillWidth().Height(30f).ItemsCenter())
        {
            using (ui.Row().Width(ModelMetaVisibilityWidth).KeepSize().Height(30f).ItemsCenter().Justify(Justify.Center).BorderBottom(1f, p.Border))
            {
                ui.ForgeCheckbox(
                    string.Empty,
                    row.Visible,
                    ToggleModelMetaModelCommand(index),
                    ForgeIcons.Check,
                    id: 6300 + index);
            }

            var modelCell = ui.Row().Grow().MinWidth(80f).Height(30f).PadX(8f).BorderBottom(1f, p.Border).ItemsCenter();
            modelCell.Tooltip(row.Model);
            using (modelCell)
            {
                ui.Text(row.Model).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextPrimary).Ellipsis();
            }

            var capCell = ui.Row().Width(ModelMetaCapabilitiesWidth).KeepSize().Height(30f).PadX(6f).BorderBottom(1f, p.Border).ItemsCenter();
            if (row.CapabilitiesText.Length > 0)
            {
                capCell.Tooltip(row.CapabilitiesText);
            }

            using (capCell)
            {
                if (row.HasTextInput)
                {
                    ui.Icon(ForgeIcons.Text).Size(14f).TextColor(p.TextSecondary).Decorative();
                }

                if (row.HasImageInput)
                {
                    ui.Icon(ForgeIcons.Image).Size(14f).TextColor(p.TextSecondary).Decorative();
                }

                if (row.HasPdfInput)
                {
                    ui.Icon(ForgeIcons.Pdf).Size(14f).TextColor(p.TextSecondary).Decorative();
                }

                if (row.HasAudioInput)
                {
                    ui.Icon(ForgeIcons.Audio).Size(14f).TextColor(p.TextSecondary).Decorative();
                }

                if (row.HasVideoInput)
                {
                    ui.Icon(ForgeIcons.Video).Size(14f).TextColor(p.TextSecondary).Decorative();
                }
            }

            var reasonCell = ui.Row().Width(ModelMetaReasoningWidth).KeepSize().Height(30f).PadX(6f).BorderBottom(1f, p.Border).Gap(4f).ItemsCenter();
            if (row.ReasoningLabel.Length > 0)
            {
                reasonCell.Tooltip(row.ReasoningLabel);
            }

            using (reasonCell)
            {
                if (row.HasReasoning)
                {
                    ui.Icon(ForgeIcons.Reasoning).Size(14f).TextColor(p.TextSecondary).Decorative();
                }

                if (row.HasReasoningText)
                {
                    ui.Text(row.ReasoningText).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Ellipsis();
                }
            }

            RenderModelMetaNumberCell(ui, p, index, 0, ModelMetaContextWidth, row.ContextText, row.ContextTooltip, row.ContextOwn, row.ContextInherited, row.WindowError is not null);
            RenderModelMetaNumberCell(ui, p, index, 1, ModelMetaMaxOutputWidth, row.MaxOutputText, row.MaxOutputTooltip, row.MaxOutputOwn, row.MaxOutputInherited, row.MaxOutputError is not null);
            RenderModelMetaNumberCell(ui, p, index, 2, ModelMetaPriceWidth, row.InputText, row.InputTooltip, row.InputOwn, row.InputInherited, row.InputError is not null || row.PriceSetError is not null);
            RenderModelMetaNumberCell(ui, p, index, 3, ModelMetaPriceWidth, row.OutputText, row.OutputTooltip, row.OutputOwn, row.OutputInherited, row.OutputError is not null || row.PriceSetError is not null);
            RenderModelMetaNumberCell(ui, p, index, 4, ModelMetaPriceWidth, row.CacheReadText, row.CacheReadTooltip, row.CacheReadOwn, row.CacheReadInherited, row.CacheReadError is not null || row.PriceSetError is not null);
            if (_modelMetaShowCacheWrite)
            {
                RenderModelMetaNumberCell(ui, p, index, 5, ModelMetaPriceWidth, row.CacheWriteText, row.CacheWriteTooltip, row.CacheWriteOwn, row.CacheWriteInherited, row.CacheWriteError is not null || row.PriceSetError is not null);
            }
        }
    }

    private static void RenderModelMetaHeaderCell(Ui<Command> ui, ForgePalette p, float width, string label, bool grow = false)
    {
        var cell = ui.Row().Height(30f).PadX(6f).Fill(p.SurfaceSubtle).BorderBottom(1f, p.Border).ItemsCenter();
        if (grow)
        {
            cell.Grow().MinWidth(80f);
        }
        else
        {
            cell.Width(width).KeepSize();
        }

        using (cell)
        {
            ui.Text(label).FontSize(ForgeMetrics.FontSizeSm).UiBold().TextColor(p.TextSecondary).Ellipsis();
        }
    }

    private void RenderModelMetadataDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_modelMetaOpen)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            _modelMetaTitle,
            CloseModelMetadataCommand,
            ForgeIcons.Close,
            width: 1000f,
            id: "model_metadata_dialog"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 560f))
            {
                using (ui.Column().FillWidth().Gap(8f))
                {
                    ui.Text(Loc.Instance["providers.meta.intro"])
                        .FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();

                    if (_modelMetaRows.Count == 0)
                    {
                        ui.Text(Loc.Instance["providers.meta.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary).Wrap();
                    }
                    else
                    {
                        var allShown = true;
                        for (var i = 0; i < _modelMetaRows.Count; i++)
                        {
                            if (!_modelMetaRows[i].Visible)
                            {
                                allShown = false;
                                break;
                            }
                        }

                        using (ui.Row(id: "model_meta_header").FillWidth().Height(30f).Border(1f, p.Border).Clip().ItemsCenter())
                        {
                            using (ui.Row().Width(ModelMetaVisibilityWidth).KeepSize().Height(30f).Fill(p.SurfaceSubtle).PadX(4f).BorderBottom(1f, p.Border).ItemsCenter())
                            {
                                ui.ForgeCheckbox(Loc.Instance["providers.meta.visibility"], allShown, ToggleAllModelMetaCommand, ForgeIcons.Check, id: "model_meta_all_shown");
                            }

                            RenderModelMetaHeaderCell(ui, p, 0f, Loc.Instance["providers.meta.model"], grow: true);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaCapabilitiesWidth, Loc.Instance["providers.metadata.capabilities"]);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaReasoningWidth, Loc.Instance["providers.metadata.reasoning"]);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaContextWidth, Loc.Instance["providers.meta.context"]);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaMaxOutputWidth, Loc.Instance["providers.meta.maxOutput"]);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaPriceWidth, Loc.Instance["providers.meta.input"]);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaPriceWidth, Loc.Instance["providers.meta.output"]);
                            RenderModelMetaHeaderCell(ui, p, ModelMetaPriceWidth, Loc.Instance["providers.meta.cacheRead"]);
                            if (_modelMetaShowCacheWrite)
                            {
                                RenderModelMetaHeaderCell(ui, p, ModelMetaPriceWidth, Loc.Instance["providers.meta.cacheWrite"]);
                            }
                        }

                        var tableHeight = Math.Clamp(_modelMetaRows.Count * 30f, 30f, 400f);
                        using (Container<Command> list = ui.Column(id: "model_metadata_rows")
                            .FillWidth()
                            .Height(tableHeight)
                            .MinHeight(0f)
                            .Gap(0f)
                            .Border(1f, p.Border)
                            .Clip()
                            .Scrollbars(ForgeMetrics.ScrollBarSize, false)
                            .Virtualize(_modelMetaRows.Count, 30f))
                        {
                            foreach (int rowIndex in list.RowsOnScreen)
                            {
                                if ((uint)rowIndex < (uint)_modelMetaRows.Count)
                                {
                                    RenderModelMetaRow(ui, p, rowIndex);
                                }
                            }
                        }
                    }
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Text(Loc.Instance["providers.meta.perMillion"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextSecondary);
                if (_modelMetaStatus.Length > 0)
                {
                    ui.Text(_modelMetaStatus).FontSize(ForgeMetrics.FontSizeXs).TextColor(_modelMetaStatusError ? p.StatusError : p.StatusSuccess);
                }

                ui.Spacer();
                ui.ForgeButton(Loc.Instance["providers.meta.refresh"], RefreshModelMetadataCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: _modelMetaBusy, id: "model_meta_refresh");
                ui.ForgeButton(Loc.Instance["appearance.reset"], ResetModelMetadataCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: _modelMetaBusy, id: "model_meta_reset");
                ui.ForgeButton(Loc.Instance["automations.settings.editor.save"], SaveModelMetadataCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _modelMetaBusy, id: "model_meta_save");
            }
        }
    }

    private string ProviderLoginStartText() => _loginKind switch
    {
        0 => Loc.Instance["providers.login.copilotStart"],
        1 => Loc.Instance["providers.login.kimiStart"],
        2 => Loc.Instance["providers.login.xaiStart"],
        3 => Loc.Instance["providers.login.metaStart"],
        4 => Loc.Instance["providers.login.chatGptStart"],
        5 => Loc.Instance["providers.login.openRouterStart"],
        _ => Loc.Instance["providers.login.kimiStart"],
    };

    private static string FormatProviderLoginCode(int kind, string code) => kind switch
    {
        0 => string.Format(Loc.Instance["providers.editor.deviceCode"], code),
        1 => string.Format(Loc.Instance["providers.login.kimiCode"], code),
        2 => string.Format(Loc.Instance["providers.login.xaiCode"], code),
        3 => string.Format(Loc.Instance["providers.login.metaCode"], code),
        4 => string.Format(Loc.Instance["providers.login.chatGptCode"], code),
        _ => string.Empty,
    };

    private void RenderProviderLoginDialog(Ui<Command> ui, ForgePalette p)
    {
        if (!_loginOpen)
        {
            return;
        }

        using (ui.BeginForgeDialog(
            _loginTitle,
            CloseProviderLoginCommand,
            ForgeIcons.Close,
            width: 520f,
            id: "provider_login_dialog"))
        {
            using (ui.BeginForgeDialogBody(maxBodyHeight: 600f))
            {
                using (ui.Column().FillWidth().Gap(12f))
                {
                    using (ui.Column(id: "provider_login_form").FillWidth().Gap(8f))
                    {
                        ui.Text(_loginHint).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        using (ui.Row(id: "provider_login_start_row").FillWidth())
                        {
                            ui.ForgeButton(ProviderLoginStartText(), StartProviderLoginCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: _loginBusy, id: "provider_login_start");
                            ui.Spacer();
                        }

                        if (_loginCode.Length > 0)
                        {
                            using (ui.Column(id: "provider_login_code_col").FillWidth().Gap(4f))
                            {
                                ui.Text(_loginCodeText).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary).Wrap();
                                ui.Text(_loginCodeHint.Length > 0 ? _loginCodeHint : Loc.Instance["providers.editor.deviceCodeHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            }
                        }

                        if (_loginState.Length > 0)
                        {
                            ui.Text(_loginState).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }
                    }

                    if (_loginError.Length > 0)
                    {
                        ui.Text(_loginError).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                    }
                }
            }

            using (ui.BeginForgeDialogFooter())
            {
                ui.Spacer();
                ui.ForgeButton(Loc.Instance["providers.editor.cancel"], CloseProviderLoginCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "provider_login_cancel");
            }
        }
    }

    private void RenderAgentsSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["agents.section"], Loc.Instance["providers.agents.hint"]);

        using (BeginGroupCard(ui, p, Loc.Instance["agents.groupAgents"], "card_ag_budget"))
        {
            RenderNumericRow(ui, p, Loc.Instance["agents.maxParallel"], Loc.Instance["agents.maxParallelHint"], _prefs.AgentsMaxParallelSubAgents, 1, 16, 1, "ag_max_par");
        }

        using (ui.Column(id: "ag_models_group").FillWidth().Gap(6f))
        {
            ui.Text(Loc.Instance["providers.agents.title"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
            using (ui.Column().FillWidth().Gap(10f))
            {
                for (var start = 0; start < _agentRows.Count; start += 3)
                {
                    using (ui.Row(id: 4500 + start).FillWidth().Gap(10f).ItemsStart())
                    {
                        for (var slot = 0; slot < 3; slot++)
                        {
                            var agentIndex = start + slot;
                            if (agentIndex >= _agentRows.Count)
                            {
                                using (ui.Column(id: 4900 + agentIndex).Grow())
                                {
                                }

                                continue;
                            }

                            var row = _agentRows[agentIndex];
                            var hasOverride = _agentDefaults.TryGetValue(row.Id, out var agentEntry);
                            using (ui.Column(id: row.Id)
                                .Grow()
                                .Pad(new Edges(12f, 10f, 12f, 10f))
                                .Gap(8f)
                                .Radius(ForgeMetrics.RadiusLg)
                                .Fill(p.SidebarBg)
                                .Border(1f, p.Border)
                                .Clip())
                            {
                                using (ui.Row().FillWidth().Gap(6f).ItemsCenter())
                                {
                                    ui.Text(row.Title).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary).Grow().Ellipsis();
                                    if (hasOverride)
                                    {
                                        ui.ForgeIconButton(ForgeIcons.Close, Loc.Instance["providers.agents.clear"], ClearAgentDefaultAtCommand(agentIndex), size: ForgeIconButtonSize.Small, tooltip: Loc.Instance["providers.agents.clear"], id: 4700 + agentIndex);
                                    }
                                }

                                var model = hasOverride && agentEntry is not null ? agentEntry.Model : string.Empty;
                                var provider = hasOverride && agentEntry is not null ? agentEntry.ProviderId : null;
                                var thinking = hasOverride && agentEntry is not null ? agentEntry.Thinking : "off";
                                RenderModelPicker(ui, p, agentIndex, model, provider, thinking, row.InheritedText, row.ThinkingSteps, row.ThinkingIndex);
                            }
                        }
                    }

                }

                if (!string.IsNullOrEmpty(_agentProblem))
                {
                    ui.Text(_agentProblem).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.StatusError).Wrap();
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["agents.groupChat"], "card_ag_chat"))
        {
            using (ui.Row(id: "ag_dcw_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["providers.defaults.contextWindow"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["providers.defaults.contextWindowHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(132f))
                {
                    ui.ForgeTextField(_defaultContextWindowEditor, string.Empty, onSubmit: SaveDefaultContextWindowCommand, onFocusChange: DefaultContextWindowFocusChangedCommand, id: "ag_dcw_input", ariaLabel: Loc.Instance["providers.defaults.contextWindow"]);
                }
            }

            RenderGroupDivider(ui, p, 1);
            RenderToggleRow(ui, p, Loc.Instance["chat.settings.sendToolImages"], Loc.Instance["chat.settings.hint"], _prefs.ChatToolImagesToModel, 1, ToggleToolImagesToModelCommand);
            RenderGroupDivider(ui, p, 2);
            RenderNumericRow(ui, p, Loc.Instance["tools.limits.spill"], Loc.Instance["tools.limits.spillHint"], _prefs.ChatArtifactSpillBytes, 4000, 256000, 1024, "ag_spill");
        }

        using (BeginGroupCard(ui, p, Loc.Instance["compaction.settings.title"], "card_ag_compact"))
        {
            using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
            {
                ui.Text(Loc.Instance["compaction.settings.intro"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }

            RenderGroupDivider(ui, p, 1);
            RenderToggleRow(ui, p, Loc.Instance["compaction.settings.auto"], Loc.Instance["compaction.settings.autoHint"], _compaction.Auto, 1, ToggleCompactionFlagCommand(1));
            RenderGroupDivider(ui, p, 2);
            RenderToggleRow(ui, p, Loc.Instance["compaction.settings.background"], Loc.Instance["compaction.settings.backgroundHint"], _compaction.Background, 2, ToggleCompactionFlagCommand(2));
            RenderGroupDivider(ui, p, 3);
            RenderToggleRow(ui, p, Loc.Instance["compaction.settings.idleCompaction"], Loc.Instance["compaction.settings.idleCompactionHint"], _compaction.IdleCompaction, 3, ToggleCompactionFlagCommand(3));
            RenderGroupDivider(ui, p, 4);
            RenderToggleRow(ui, p, Loc.Instance["compaction.settings.compactionJobs"], Loc.Instance["compaction.settings.compactionJobsHint"], _compaction.CompactionJobs, 4, ToggleCompactionFlagCommand(4));
            RenderGroupDivider(ui, p, 5);
            using (ui.Row(id: "ag_keep_tok_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(20f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["compaction.settings.keepTokens"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["compaction.settings.keepTokensHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(132f))
                {
                    ui.ForgeTextField(_compactionKeepTokensEditor, string.Empty, onChange: CommitCompactionKeepTokensCommand, onSubmit: CommitCompactionKeepTokensCommand, id: "ag_keep_tok_input", ariaLabel: Loc.Instance["compaction.settings.keepTokens"]);
                }
            }

            RenderGroupDivider(ui, p, 6);
            using (ui.Row(id: "ag_comp_buf_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(12f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["compaction.settings.buffer"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["compaction.settings.bufferHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                using (ui.Column().Width(132f))
                {
                    ui.ForgeTextField(
                        _compactionBufferEditor,
                        string.Empty,
                        onSubmit: CommitCompactionBufferCommand,
                        onFocusChange: CompactionBufferFocusChangedCommand,
                        id: "ag_comp_buf",
                        ariaLabel: Loc.Instance["compaction.settings.buffer"]);
                }
            }

            if (!string.IsNullOrEmpty(_compactionProblem))
            {
                RenderGroupDivider(ui, p, 70);
                using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
                {
                    ui.Text(_compactionProblem).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
                }
            }

            RenderGroupDivider(ui, p, 7);
            using (ui.Row(id: "ag_comp_sum_model_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(10f).ItemsCenter())
            {
                using (ui.Column().Grow().MinWidth(0f).Gap(2f))
                {
                    ui.Text(Loc.Instance["compaction.settings.summaryModel"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                    ui.Text(Loc.Instance["compaction.settings.summaryModelHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                }

                var hasCompactionModel = _agentDefaults.TryGetValue("compaction", out var compEntry) && compEntry is not null;
                var showCompactionModel = hasCompactionModel && !PickerModelUsesAcpProvider(compEntry!.Model, compEntry.ProviderId);
                RenderModelPicker(
                    ui,
                    p,
                    ModelPickerCompaction,
                    showCompactionModel ? compEntry!.Model : string.Empty,
                    showCompactionModel ? compEntry!.ProviderId : null,
                    showCompactionModel ? compEntry!.Thinking : "off",
                    Loc.Instance["compaction.settings.summaryModelInherit"],
                    _compactionPickerSteps,
                    _compactionPickerEffortIndex,
                    width: 220f);
                if (hasCompactionModel)
                {
                    ui.ForgeIconButton(ForgeIcons.Close, Loc.Instance["providers.agents.clear"], ClearCompactionSummaryModelCommand, size: ForgeIconButtonSize.Small, tooltip: Loc.Instance["providers.agents.clear"], id: "agent_clear_compaction");
                }
            }
        }
    }

    private static string PromptKindLabel(string kind) => kind switch
    {
        "command" => Loc.Instance["prompts.kind.command"],
        "agent" => Loc.Instance["prompts.kind.agent"],
        _ => Loc.Instance["prompts.kind.slot"],
    };

    private static string PromptScopeLabel(string scope) => scope switch
    {
        "builtin" => Loc.Instance["prompts.scope.builtIn"],
        "project" => Loc.Instance["prompts.scope.project"],
        _ => Loc.Instance["prompts.scope.global"],
    };

    private void RenderPromptProblems(Ui<Command> ui, ForgePalette p)
    {
        if (_promptProblems.Count == 0)
        {
            return;
        }

        ui.Text(Loc.Instance["prompts.editor.problems"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.StatusError);
        for (var i = 0; i < _promptProblems.Count; i++)
        {
            ui.Text(_promptProblems[i]).Id(4400 + i).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
        }
    }

    private void RenderPromptsSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionSubtitle(ui, p, Loc.Instance["prompts.hint"]);
        if (_promptListProblem.Length > 0)
        {
            ui.Text(_promptListProblem).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
        }

        using (ui.Grid(id: "pr_split").FillWidth().Columns(Track.Px(300f), Track.Fr(1f)).Gap(16f))
        {
            using (ui.Column(id: "pr_left_pane").Cell(0, 0, 1, 1).FillWidth().Gap(8f))
            {
                using (ui.Row(id: "pr_left_toolbar").FillWidth().Gap(8f).ItemsCenter())
                {
                    using (ui.Row(id: "pr_filters").Gap(4f).ItemsCenter())
                    {
                        ui.ForgeRadioButton(Loc.Instance["prompts.filter.all"], _promptFilterIdx == 0, SetPromptFilterCommand(0), id: "prompts_filter_all");
                        ui.ForgeRadioButton(Loc.Instance["prompts.filter.builtIn"], _promptFilterIdx == 1, SetPromptFilterCommand(1), id: "prompts_filter_builtin");
                        ui.ForgeRadioButton(Loc.Instance["prompts.filter.custom"], _promptFilterIdx == 2, SetPromptFilterCommand(2), id: "prompts_filter_custom");
                    }

                    ui.Spacer();
                    ui.ForgeButton(Loc.Instance["prompts.editor.new"], StartNewPromptCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, id: "pr_new_btn");
                }

                var visibleCount = 0;
                for (var i = 0; i < _promptItems.Count; i++)
                {
                    var it = _promptItems[i];
                    if (_promptFilterIdx == 1 && !string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (_promptFilterIdx == 2 && string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    visibleCount++;
                }

                if (visibleCount == 0)
                {
                    ui.Text(Loc.Instance["prompts.list.empty"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted);
                }

                using (ui.Column(id: "pr_list_pane").FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Pad(6f))
                {
                    using (ui.Column(id: "pr_list_scroll").FillWidth().MaxHeight(560f).Gap(2f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
                    {
                        for (var kindIdx = 0; kindIdx < 3; kindIdx++)
                        {
                            var kindToken = kindIdx == 0 ? "command" : kindIdx == 1 ? "agent" : "slot";
                            var groupTitle = kindIdx == 0
                                ? Loc.Instance["prompts.group.commands"]
                                : kindIdx == 1
                                    ? Loc.Instance["prompts.group.agents"]
                                    : Loc.Instance["prompts.group.slots"];
                            var anyInGroup = false;
                            for (var i = 0; i < _promptItems.Count; i++)
                            {
                                var it = _promptItems[i];
                                if (!string.Equals(it.Kind, kindToken, StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                if (_promptFilterIdx == 1 && !string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                if (_promptFilterIdx == 2 && string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                                {
                                    continue;
                                }

                                anyInGroup = true;
                                break;
                            }

                            if (!anyInGroup)
                            {
                                continue;
                            }

                            using (ui.Column(id: 1000 + kindIdx).FillWidth().Margin(new Edges(0f, 0f, 0f, 8f)).Gap(2f))
                            {
                                ui.Text(groupTitle).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Pad(new Edges(8f, 4f, 0f, 2f));

                                for (var i = 0; i < _promptItems.Count; i++)
                                {
                                    var it = _promptItems[i];
                                    if (!string.Equals(it.Kind, kindToken, StringComparison.Ordinal))
                                    {
                                        continue;
                                    }

                                    if (_promptFilterIdx == 1 && !string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                                    {
                                        continue;
                                    }

                                    if (_promptFilterIdx == 2 && string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                                    {
                                        continue;
                                    }

                                    var isSel = !_isCreatingPrompt && i == _selectedPromptIdx;
                                    var displayName = string.IsNullOrWhiteSpace(it.Title) ? it.Id : it.Title;
                                    var rowElement = ui.Row(id: 2000 + i, role: Role.Button, label: displayName)
                                        .FillWidth()
                                        .Pad(new Edges(8f, 6f, 8f, 6f))
                                        .Gap(8f)
                                        .Radius(6f)
                                        .Fill(isSel ? p.SurfaceSelected : ColorF.Transparent)
                                        .HoverFill(p.IconButtonHover)
                                        .Cursor(PointerCursor.Pointer)
                                        .Focusable(true)
                                        .FocusRing(true)
                                        .ItemsStart()
                                        .OnClick(SelectPromptItemCommand(i));
                                    var rowTip = !string.IsNullOrEmpty(it.FilePath) ? it.FilePath : it.Description;
                                    if (rowTip.Length > 0)
                                    {
                                        rowElement.Tooltip(rowTip);
                                    }

                                    if (it.IsShadowed)
                                    {
                                        rowElement.Opacity(0.55f);
                                    }

                                    using (rowElement)
                                    {
                                        ui.Icon(kindIdx == 0 ? ForgeIcons.Slash : kindIdx == 1 ? ForgeIcons.Bot : ForgeIcons.Gear)
                                            .Size(14f)
                                            .TextColor(p.TextSecondary)
                                            .Decorative();
                                        using (ui.Column().Grow().MinWidth(0f).Gap(3f))
                                        {
                                            ui.Text(displayName).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Ellipsis();
                                            if (it.IsOverride || (string.Equals(it.Mode, "append", StringComparison.OrdinalIgnoreCase) && !string.Equals(it.Scope, "builtin", StringComparison.Ordinal)) || it.IsShadowed || !it.IsValid || it.ValidationError is not null)
                                            {
                                                using (ui.Row().Gap(4f).Wrap().ItemsCenter())
                                                {
                                                    if (it.IsOverride)
                                                    {
                                                        ui.ForgeGroupBadge(Loc.Instance["prompts.badge.overrides"], ForgeTone.Neutral);
                                                    }

                                                    if (!string.Equals(it.Scope, "builtin", StringComparison.Ordinal) && string.Equals(it.Mode, "append", StringComparison.OrdinalIgnoreCase))
                                                    {
                                                        ui.ForgeGroupBadge(Loc.Instance["prompts.badge.append"], ForgeTone.Neutral);
                                                    }

                                                    if (it.IsShadowed)
                                                    {
                                                        ui.ForgeGroupBadge(Loc.Instance["prompts.badge.shadowed"], ForgeTone.Neutral);
                                                    }

                                                    if (!it.IsValid || it.ValidationError is not null)
                                                    {
                                                        if (!string.IsNullOrEmpty(it.ValidationError))
                                                        {
                                                            using (ui.Row().Tooltip(it.ValidationError))
                                                            {
                                                                ui.ForgeGroupBadge(Loc.Instance["prompts.badge.invalid"], ForgeTone.Error);
                                                            }
                                                        }
                                                        else
                                                        {
                                                            ui.ForgeGroupBadge(Loc.Instance["prompts.badge.invalid"], ForgeTone.Error);
                                                        }
                                                    }
                                                }
                                            }
                                        }

                                        if (string.Equals(it.Scope, "builtin", StringComparison.Ordinal))
                                        {
                                            ui.ForgeGroupBadge(PromptScopeLabel(it.Scope), ForgeTone.Neutral, leadingIcon: ForgeIcons.Lock);
                                        }
                                        else if (string.Equals(it.Scope, "project", StringComparison.Ordinal))
                                        {
                                            ui.ForgeGroupBadge(PromptScopeLabel(it.Scope), ForgeTone.Info);
                                        }
                                        else
                                        {
                                            ui.ForgeGroupBadge(PromptScopeLabel(it.Scope), ForgeTone.Brand);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            var hasSelection = !_isCreatingPrompt && _selectedPromptIdx >= 0 && _selectedPromptIdx < _promptItems.Count;
            if (!_isCreatingPrompt && !hasSelection)
            {
                using (ui.Column().Cell(1, 0, 1, 1).FillWidth().Gap(8f))
                {
                    ui.Text(Loc.Instance["prompts.editor.selectHint"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                }
            }
            else
            {
                using (ui.Column(id: "pr_editor_pane").Cell(1, 0, 1, 1).FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.Border).Pad(new Edges(14f, 12f, 14f, 12f)).Gap(8f))
                {
                    var isBuiltInSelected = hasSelection && string.Equals(_promptItems[_selectedPromptIdx].Scope, "builtin", StringComparison.Ordinal);
                    var cur = hasSelection ? _promptItems[_selectedPromptIdx] : null;

                    if (_isCreatingPrompt)
                    {
                        ui.Text(Loc.Instance["prompts.editor.new"]).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary).Ellipsis();
                        using (ui.Grid().FillWidth().Columns(Track.Auto, Track.Fr(1f)).Gap(12f, 6f))
                        {
                            ui.Text(Loc.Instance["prompts.editor.kind"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column(id: "pr_new_kind_cell").Cell(1, 0, 1, 1).FillWidth())
                            {
                                ui.ForgeDropdown(PromptKindLabels.Value, _newPromptKindIdx, _openDropdownId == 25, ToggleDropdownCommand(25), DismissDropdownCommand, SelectNewPromptKindCommand, ForgeIcons.ChevronDown, ForgeIcons.Check, minWidth: 180f, id: 25);
                            }

                            ui.Text(Loc.Instance["prompts.editor.scope"]).Cell(0, 1, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column(id: "pr_new_scope_cell").Cell(1, 1, 1, 1).FillWidth())
                            {
                                ui.ForgeDropdown(string.IsNullOrWhiteSpace(WorkspaceDir) ? PromptGlobalScopeLabels.Value : PromptScopeLabels.Value, _newPromptScopeIdx, _openDropdownId == 26, ToggleDropdownCommand(26), DismissDropdownCommand, SelectNewPromptScopeCommand, ForgeIcons.ChevronDown, ForgeIcons.Check, minWidth: 180f, id: 26);
                            }

                            ui.Text(Loc.Instance["prompts.editor.id"]).Cell(0, 2, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            using (ui.Column(id: "pr_new_id_cell").Cell(1, 2, 1, 1).FillWidth())
                            {
                                ui.ForgeTextField(_promptIdEditor, string.Empty, grow: true, onChange: PromptIdChangedCommand, id: "pr_new_id", ariaLabel: Loc.Instance["prompts.editor.id"], mono: true);
                            }
                        }

                        if (string.IsNullOrWhiteSpace(WorkspaceDir))
                        {
                            ui.Text(Loc.Instance["prompts.editor.noWorkspace"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }

                        ui.ForgeTextArea(_promptContentEditor, string.Empty, label: Loc.Instance["prompts.editor.text"], minHeight: 360f, maxHeight: 360f, onChange: PromptContentChangedCommand, id: "pr_content_area", mono: true);
                        ui.Text(Loc.Instance["prompts.editor.appendHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        RenderPromptProblems(ui, p);
                        if (_promptStatus.Length > 0)
                        {
                            ui.Text(_promptStatus).FontSize(ForgeMetrics.FontSizeXs).TextColor(_promptStatusIsError ? p.StatusError : p.TextMuted).Wrap();
                        }

                        using (ui.Row().Gap(6f).ItemsCenter())
                        {
                            ui.ForgeButton(Loc.Instance["prompts.action.create"], SaveCurrentPromptCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "pr_save");
                            ui.ForgeButton(Loc.Instance["prompts.action.revert"], RevertCurrentPromptCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: !_promptDirty, id: "pr_revert");
                        }
                    }
                    else if (cur is not null)
                    {
                        var displayName = string.IsNullOrWhiteSpace(cur.Title) ? cur.Id : cur.Title;
                        ui.Text(displayName).FontSize(ForgeMetrics.FontSizeMd).UiBold().TextColor(p.TextPrimary).Ellipsis();
                        if (!string.IsNullOrEmpty(cur.Description))
                        {
                            ui.Text(cur.Description).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }

                        if (string.IsNullOrWhiteSpace(WorkspaceDir) && isBuiltInSelected)
                        {
                            ui.Text(Loc.Instance["prompts.editor.noWorkspace"]).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                        }

                        using (ui.Grid().FillWidth().Columns(Track.Auto, Track.Fr(1f)).Gap(12f, 6f))
                        {
                            ui.Text(Loc.Instance["prompts.editor.id"]).Cell(0, 0, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            ui.Text(cur.Id).Cell(1, 0, 1, 1).Font(ForgeFonts.Code).FontSize(ForgeMetrics.FontSizeCode).TextColor(p.TextPrimary);
                            ui.Text(Loc.Instance["prompts.editor.kind"]).Cell(0, 1, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            ui.Text(PromptKindLabel(cur.Kind)).Cell(1, 1, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary);
                            ui.Text(Loc.Instance["prompts.editor.scope"]).Cell(0, 2, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                            ui.Text(PromptScopeLabel(cur.Scope)).Cell(1, 2, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary);
                            if (!string.IsNullOrEmpty(cur.FilePath))
                            {
                                ui.Text(Loc.Instance["prompts.editor.file"]).Cell(0, 3, 1, 1).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                                ui.Text(cur.FilePath).Cell(1, 3, 1, 1).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap();
                            }
                        }

                        ui.ForgeTextArea(_promptContentEditor, Loc.Instance["prompts.editor.text"], label: Loc.Instance["prompts.editor.text"], minHeight: 360f, maxHeight: 360f, readOnly: isBuiltInSelected, onChange: PromptContentChangedCommand, id: "pr_content_area", mono: true);
                        if (isBuiltInSelected)
                        {
                            ui.Text(Loc.Instance["prompts.editor.builtInReadOnly"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }
                        else
                        {
                            ui.Text(Loc.Instance["prompts.editor.appendHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                            RenderPromptProblems(ui, p);
                        }

                        if (_promptStatus.Length > 0)
                        {
                            ui.Text(_promptStatus).FontSize(ForgeMetrics.FontSizeXs).TextColor(_promptStatusIsError ? p.StatusError : p.TextMuted).Wrap();
                        }

                        if (isBuiltInSelected)
                        {
                            using (ui.Row().Gap(6f).ItemsCenter())
                            {
                                ui.ForgeButton(Loc.Instance["prompts.action.copyGlobal"], CopyPromptToScopeCommand(0), tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, id: "pr_copy_global");
                                ui.ForgeButton(Loc.Instance["prompts.action.copyProject"], CopyPromptToScopeCommand(1), tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: string.IsNullOrWhiteSpace(WorkspaceDir), id: "pr_copy_project");
                            }
                        }
                        else
                        {
                            using (ui.Row().Gap(6f).ItemsCenter())
                            {
                                ui.ForgeButton(Loc.Instance["prompts.action.save"], SaveCurrentPromptCommand, tier: ForgeButtonTier.Primary, size: ForgeButtonSize.Large, disabled: !_promptDirty, id: "pr_save");
                                ui.ForgeButton(Loc.Instance["prompts.action.revert"], RevertCurrentPromptCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Large, disabled: !_promptDirty, id: "pr_revert");
                            }

                            if (_confirmDeletePrompt)
                            {
                                using (ui.Row().Gap(6f).ItemsCenter())
                                {
                                    ui.ForgeDangerLinkButton(Loc.Instance["prompts.action.deleteConfirm"], DeleteCurrentPromptCommand, id: "pr_confirm_del");
                                    ui.ForgeButton(Loc.Instance["prompts.action.deleteCancel"], CancelDeletePromptCommand, tier: ForgeButtonTier.Flat, size: ForgeButtonSize.Small, id: "pr_cancel_del");
                                }
                            }
                            else
                            {
                                using (ui.Row().Gap(6f).ItemsCenter())
                                {
                                    ui.ForgeDangerLinkButton(Loc.Instance["prompts.action.delete"], RequestDeletePromptCommand, id: "pr_del");
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private void RenderVerificationSection(Ui<Command> ui, ForgePalette p)
    {
        RenderSectionHeader(ui, p, Loc.Instance["verification.section"], Loc.Instance["verification.intro"]);

        using (BeginGroupCard(ui, p, Loc.Instance["verification.scope"], "card_ver_scope"))
        {
            using (ui.Column(id: "ver_scope_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(8f))
            {
                using (ui.Row().Gap(16f).ItemsCenter())
                {
                    ui.ForgeRadioButton(Loc.Instance["verification.scope.global"], !_verificationWorkspaceScope, SetVerificationScopeCommand(0), id: "ver_scope_global");
                    ui.ForgeRadioButton(Loc.Instance["verification.scope.workspace"], _verificationWorkspaceScope, SetVerificationScopeCommand(1), id: "ver_scope_workspace");
                }

                if (_verificationWorkspaceScope)
                {
                    using (ui.Column(id: "ver_ws_status").FillWidth().Gap(6f))
                    {
                        if (_verificationWorkspacePathText.Length > 0)
                        {
                            ui.Text(_verificationWorkspacePathText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Ellipsis();
                        }

                        if (!_verification.HasWorkspaceOverride)
                        {
                            ui.Text(Loc.Instance["verification.scope.inherited"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
                        }

                        if (_verification.HasWorkspaceOverride)
                        {
                            using (ui.Row())
                            {
                                ui.ForgeButton(Loc.Instance["verification.scope.clear"], ClearWorkspaceVerificationOverrideCommand, tier: ForgeButtonTier.Outlined, size: ForgeButtonSize.Small, id: "ver_clear_ws");
                                ui.Spacer();
                            }
                        }
                    }
                }
            }

            RenderGroupDivider(ui, p, 1);
            using (ui.Column(id: "ver_mode_row").FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)).Gap(6f))
            {
                ui.Text(Loc.Instance["verification.mode"]).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary);
                var isFormal = string.Equals(_verification.Mode, "formal-e2e", StringComparison.OrdinalIgnoreCase);
                ui.ForgeRadioButton(Loc.Instance["verification.mode.hybrid"], !isFormal, SetVerificationModeCommand(0), id: "ver_mode_hybrid");
                ui.Text(Loc.Instance["verification.mode.hybridHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Pad(new Edges(24f, 0f, 0f, 4f)).Wrap();
                ui.ForgeRadioButton(Loc.Instance["verification.mode.formalE2e"], isFormal, SetVerificationModeCommand(1), id: "ver_mode_formal");
                ui.Text(Loc.Instance["verification.mode.formalE2eHint"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Pad(new Edges(24f, 0f, 0f, 0f)).Wrap();
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["verification.guardrails"], "card_ver_guard"))
        {
            RenderToggleRow(ui, p, Loc.Instance["verification.traceability"], Loc.Instance["verification.traceabilityHint"], _verification.RequireFullTraceability, 1, ToggleVerificationGuardrailCommand(1));
            RenderGroupDivider(ui, p, 1);
            RenderToggleRow(ui, p, Loc.Instance["verification.vacuous"], Loc.Instance["verification.vacuousHint"], _verification.RejectVacuousProofs, 2, ToggleVerificationGuardrailCommand(2));
            RenderGroupDivider(ui, p, 2);
            RenderToggleRow(ui, p, Loc.Instance["verification.legacyExemption"], Loc.Instance["verification.legacyExemptionHint"], _verification.ExemptLegacyUnitTests, 3, ToggleVerificationGuardrailCommand(3));
        }

        if (_verificationProblemText.Length > 0)
        {
            using (ui.Column(id: "card_ver_problem").FillWidth().Radius(ForgeMetrics.RadiusLg).Fill(p.SidebarBg).Border(1f, p.StatusErrorEdge))
            {
                using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
                {
                    ui.Text(_verificationProblemText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.StatusError).Wrap();
                }
            }
        }

        using (BeginGroupCard(ui, p, Loc.Instance["agents.groupReview"], "card_ver_review"))
        {
            using (ui.Row().FillWidth().Pad(new Edges(12f, 10f, 12f, 10f)))
            {
                ui.Text(Loc.Instance["agents.review.intro"]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Wrap();
            }

            RenderGroupDivider(ui, p, 1);
            RenderToggleRow(ui, p, Loc.Instance["agents.review.tool"], Loc.Instance["agents.review.toolHint"], _prefs.AgentReviewEnabled, 1, ToggleReviewGateFlagCommand(1));
            RenderGroupDivider(ui, p, 2);
            RenderToggleRow(ui, p, Loc.Instance["agents.review.autoFix"], Loc.Instance["agents.review.autoFixHint"], _prefs.ReviewAutoFix, 2, ToggleReviewGateFlagCommand(2));
            RenderGroupDivider(ui, p, 3);
            RenderNumericRow(ui, p, Loc.Instance["agents.review.maxRounds"], Loc.Instance["agents.review.maxRoundsHint"], _prefs.ReviewAutoFixRounds, 1, 10, 1, "ver_autofix_rounds", disabled: !_prefs.ReviewAutoFix);
        }
    }
}
