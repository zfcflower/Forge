using System.Globalization;
using CushtyUI;
using CushtyUI.Platform;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Theme;
using Forge.Core.Providers;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private const int ModelPickerCompaction = -2;
    private const int ModelPickerSearchId = 23000;

    private static readonly ThinkingEffort[] PickerOffOnlySteps = [ThinkingEffort.Off];

    private sealed class ModelPickerOption
    {
        public required string Name { get; init; }
        public required string ProviderId { get; init; }
        public required string ProviderName { get; init; }
        public required string PriceText { get; init; }
        public int Index { get; set; }
    }

    private sealed class ModelPickerGroup
    {
        public required string ProviderId { get; init; }
        public required string ProviderName { get; init; }
        public required bool IsAcp { get; init; }
        public List<ModelPickerOption> Models { get; } = [];
    }

    private sealed class ModelPickerSnapshot
    {
        public List<ModelPickerGroup> Groups { get; } = [];
        public List<string> Pinned { get; } = [];
        public ModelCatalogView CatalogView { get; set; } = ModelCatalogView.Empty;
    }

    private readonly List<ModelPickerGroup> _modelPickerGroups = [];
    private readonly List<ModelPickerOption> _modelPickerAll = [];
    private readonly List<string> _modelPickerPinned = [];
    private readonly HashSet<string> _modelPickerExpanded = new(StringComparer.Ordinal);
    private readonly TextEditor _modelPickerSearchEditor = new() { Multiline = false };
    private ModelCatalogView _modelPickerCatalogView = ModelCatalogView.Empty;
    private Task _composerPinSaveTail = Task.CompletedTask;
    private int _modelPickerFor = -1;
    private int _modelPickerVersion;
    private bool _modelPickerRefreshBusy;
    private string _modelPickerStatus = string.Empty;
    private CancellationTokenSource? _modelPickerRefreshCts;
    private IReadOnlyList<ThinkingEffort> _modelPickerEffortSteps = PickerOffOnlySteps;
    private string[] _modelPickerEffortLabels = [Loc.Instance["session.composer.effort.off"]];
    private int _modelPickerEffortIndex;
    private Func<int, Command>? _modelPickerEffortSelector;
    private IReadOnlyList<ThinkingEffort> _compactionPickerSteps = PickerOffOnlySteps;
    private int _compactionPickerEffortIndex;

    private static ModelCatalogView LoadModelCatalogViewFor(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return ModelCatalogView.Empty;
        }

        try
        {
            var path = Path.Combine(dataDirectory, "model-catalog.json");
            if (File.Exists(path) &&
                ModelCatalogJson.TryRead(File.ReadAllBytes(path), out var snapshot, out _) &&
                snapshot is not null)
            {
                return ModelCatalogView.Create(snapshot);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Forge.Logging.ForgeLog.Warn("providers", "reading model-catalog.json failed: " + ex.Message, ex);
        }

        return ModelCatalogView.Empty;
    }

    private ForgeEditableProvider[] SnapshotEditableProviders()
    {
        var providers = _host is not null
            ? _host.EditableProviders
            : ForgeSettingsStore.ListEditableProviders(SettingsPath, DataDir);
        var copy = new ForgeEditableProvider[providers.Count];
        for (var i = 0; i < providers.Count; i++)
        {
            copy[i] = providers[i];
        }

        return copy;
    }

    private ForgeEditableProvider? FindPickerProvider(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        var providers = SnapshotEditableProviders();
        for (var i = 0; i < providers.Length; i++)
        {
            if (string.Equals(providers[i].Id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                return providers[i];
            }
        }

        return null;
    }

    private IReadOnlyList<ThinkingEffort> ModelPickerThinkingSteps(string? model, string? providerId)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return PickerOffOnlySteps;
        }

        if (!string.IsNullOrWhiteSpace(providerId) && FindPickerProvider(providerId) is { } chosen)
        {
            return ProviderThinkingSteps(chosen, model);
        }

        var providers = _host is not null
            ? _host.EditableProviders
            : ForgeSettingsStore.ListEditableProviders(SettingsPath, DataDir);
        if (providers.Count > 0)
        {
            ForgeEditableProvider? defaultProvider = null;
            for (var i = 0; i < providers.Count; i++)
            {
                if (providers[i].IsDefault)
                {
                    defaultProvider = providers[i];
                    break;
                }
            }

            defaultProvider ??= providers[0];
            var defaultSteps = ProviderThinkingSteps(defaultProvider, model);
            if (defaultSteps.Count > 1)
            {
                return defaultSteps;
            }

            for (var i = 0; i < providers.Count; i++)
            {
                var steps = ProviderThinkingSteps(providers[i], model);
                if (steps.Count > 1)
                {
                    return steps;
                }
            }
        }

        return ThinkingLevels.For(model);
    }

    private IReadOnlyList<ThinkingEffort> ProviderThinkingSteps(ForgeEditableProvider provider, string model) =>
        ThinkingLevels.Resolve(
            model,
            provider.IsAcp || string.Equals(provider.Protocol, "acp", StringComparison.OrdinalIgnoreCase)
                ? ForgeProviderProbe.ReadCachedAcpThinkingSteps(DataDir, provider.Id, model)
                : null,
            _modelPickerCatalogView.ReasoningStepsFor(provider.PresetId, provider.Id, provider.Name, model));

    private static ThinkingEffort ThinkingFromToken(string? token) => token?.Trim().ToLowerInvariant() switch
    {
        "minimal" => ThinkingEffort.Minimal,
        "low" => ThinkingEffort.Low,
        "medium" => ThinkingEffort.Medium,
        "high" => ThinkingEffort.High,
        "xhigh" => ThinkingEffort.XHigh,
        "max" => ThinkingEffort.Max,
        _ => ThinkingEffort.Off,
    };

    private static string ThinkingToToken(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "max",
        _ => "off",
    };

    private static string ThinkingTickLabel(ThinkingEffort effort) =>
        effort == ThinkingEffort.XHigh
            ? Loc.Instance["session.composer.effort.xhighCompact"]
            : ThinkingDisplayLabel(effort);

    private static string ThinkingDisplayLabel(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => Loc.Instance["session.composer.effort.minimal"],
        ThinkingEffort.Low => Loc.Instance["session.composer.effort.low"],
        ThinkingEffort.Medium => Loc.Instance["session.composer.effort.medium"],
        ThinkingEffort.High => Loc.Instance["session.composer.effort.high"],
        ThinkingEffort.XHigh => Loc.Instance["session.composer.effort.xhigh"],
        ThinkingEffort.Max => Loc.Instance["session.composer.effort.max"],
        _ => Loc.Instance["session.composer.effort.off"],
    };

    private static int ThinkingIndexOf(string? token, IReadOnlyList<ThinkingEffort> steps)
    {
        var wanted = ThinkingFromToken(token);
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] == wanted)
            {
                return i;
            }
        }

        return 0;
    }

    private static string ClampThinkingToken(string? token, IReadOnlyList<ThinkingEffort> steps)
    {
        var wanted = ThinkingFromToken(token);
        if (steps.Count == 0)
        {
            return "off";
        }

        if (steps.Contains(wanted))
        {
            return ThinkingToToken(wanted);
        }

        var best = steps[0];
        for (var i = 1; i < steps.Count; i++)
        {
            if (steps[i] < wanted)
            {
                best = steps[i];
            }
            else
            {
                break;
            }
        }

        return ThinkingToToken(best);
    }

    private static string ModelPickerPriceText(ForgeEffectiveModel model)
    {
        var pricing = model.Metadata.Pricing;
        var price = pricing is not null && (pricing.Input > 0 || pricing.Output > 0)
            ? string.Format(
                Loc.Instance["session.composer.modelPrice"],
                pricing.Input.ToString("0.###", CultureInfo.InvariantCulture),
                pricing.Output.ToString("0.###", CultureInfo.InvariantCulture))
            : string.Empty;
        // A window nobody stated is a budget, not a fact about the model: the picker shows no number rather than
        // presenting the 200k fallback as if the catalogue had said so.
        var window = model.WindowOrigin != ForgeWindowOrigin.Fallback
                     && model.Metadata.ContextWindow is { } tokens && tokens > 0
            ? ModelPickerWindowText(tokens)
            : string.Empty;
        return price.Length == 0 ? window : window.Length == 0 ? price : price + " · " + window;
    }

    private static string ModelPickerWindowText(int tokens) => tokens switch
    {
        >= 1_000_000 => (tokens / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (tokens / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => tokens.ToString(CultureInfo.InvariantCulture),
    };

    private static ModelPickerSnapshot LoadModelPickerSnapshot(
        string dataDirectory,
        string settingsPath,
        ForgeEditableProvider[] providers,
        string keepModel,
        string keepProviderId,
        bool allowAcp)
    {
        var snapshot = new ModelPickerSnapshot();
        snapshot.Pinned.AddRange(ForgeSettingsStore.LoadComposerPinnedModels(dataDirectory));
        var catalogView = LoadModelCatalogViewFor(dataDirectory);
        snapshot.CatalogView = catalogView;
        var globalWindow = ForgeModelWindow.ReadDefault(settingsPath);
        for (var i = 0; i < providers.Length; i++)
        {
            var provider = providers[i];
            var models = ForgeProviderProbe.EffectiveModels(dataDirectory, provider);
            if (models.Count == 0)
            {
                continue;
            }

            var cachedMetadata = ForgeProviderProbe.ReadCachedModelMetadata(dataDirectory, provider.Id);
            var providerName = string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name;
            var group = new ModelPickerGroup
            {
                ProviderId = provider.Id,
                ProviderName = providerName,
                IsAcp = provider.IsAcp || string.Equals(provider.Protocol, "acp", StringComparison.OrdinalIgnoreCase),
            };
            for (var m = 0; m < models.Count; m++)
            {
                var model = models[m];
                if (string.IsNullOrWhiteSpace(model))
                {
                    continue;
                }

                var catalogMeta = catalogView.Lookup(provider.PresetId, provider.Id, providerName, model);
                cachedMetadata.TryGetValue(model, out var providerMeta);
                ForgeModelMetaOverride? overridden = null;
                if (provider.ModelMeta is { } meta && meta.TryGetValue(model, out var stored))
                {
                    overridden = stored;
                }

                var merged = ForgeModelWindow.Apply(
                    ModelMetadataResolver.Resolve(model, catalogMeta, providerMeta, ForgeModelWindow.OverrideMetadata(overridden)),
                    overridden?.ContextWindow is > 0,
                    globalWindow);
                group.Models.Add(new ModelPickerOption
                {
                    Name = model,
                    ProviderId = provider.Id,
                    ProviderName = providerName,
                    PriceText = ModelPickerPriceText(merged),
                });
            }

            if (group.Models.Count > 0)
            {
                snapshot.Groups.Add(group);
            }
        }

        if (keepModel.Length > 0)
        {
            var owner = FindProviderById(providers, keepProviderId);
            owner ??= FindDefaultProvider(providers);
            if (owner is not null &&
                (allowAcp || !(owner.IsAcp || string.Equals(owner.Protocol, "acp", StringComparison.OrdinalIgnoreCase))))
            {
                var ownerGroup = snapshot.Groups.Find(candidate => string.Equals(candidate.ProviderId, owner.Id, StringComparison.OrdinalIgnoreCase));
                if (ownerGroup is null)
                {
                    ownerGroup = new ModelPickerGroup
                    {
                        ProviderId = owner.Id,
                        ProviderName = string.IsNullOrWhiteSpace(owner.Name) ? owner.Id : owner.Name,
                        IsAcp = owner.IsAcp || string.Equals(owner.Protocol, "acp", StringComparison.OrdinalIgnoreCase),
                    };
                    snapshot.Groups.Add(ownerGroup);
                }

                var alreadyListed = false;
                for (var m = 0; m < ownerGroup.Models.Count; m++)
                {
                    if (string.Equals(ownerGroup.Models[m].Name, keepModel, StringComparison.Ordinal))
                    {
                        alreadyListed = true;
                        break;
                    }
                }

                if (!alreadyListed)
                {
                    var optionProvider = FindProviderById(providers, keepProviderId);
                    var optionProviderName = keepProviderId.Length == 0
                        ? string.Empty
                        : optionProvider is null
                            ? keepProviderId
                            : string.IsNullOrWhiteSpace(optionProvider.Name) ? optionProvider.Id : optionProvider.Name;
                    var priceText = string.Empty;
                    if (keepProviderId.Length > 0 && optionProvider is not null)
                    {
                        var catalogMeta = catalogView.Lookup(optionProvider.PresetId, optionProvider.Id, optionProviderName, keepModel);
                        var cachedMetadata = ForgeProviderProbe.ReadCachedModelMetadata(dataDirectory, optionProvider.Id);
                        cachedMetadata.TryGetValue(keepModel, out var providerMeta);
                        ForgeModelMetaOverride? keepOverride = null;
                        if (optionProvider.ModelMeta is { } keepMeta && keepMeta.TryGetValue(keepModel, out var keepStored))
                        {
                            keepOverride = keepStored;
                        }

                        var merged = ForgeModelWindow.Apply(
                            ModelMetadataResolver.Resolve(
                                keepModel,
                                catalogMeta,
                                providerMeta,
                                ForgeModelWindow.OverrideMetadata(keepOverride)),
                            keepOverride?.ContextWindow is > 0,
                            globalWindow);
                        priceText = ModelPickerPriceText(merged);
                    }

                    ownerGroup.Models.Add(new ModelPickerOption
                    {
                        Name = keepModel,
                        ProviderId = keepProviderId,
                        ProviderName = optionProviderName,
                        PriceText = priceText,
                    });
                }
            }
        }

        return snapshot;
    }

    private static ForgeEditableProvider? FindProviderById(ForgeEditableProvider[] providers, string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        for (var i = 0; i < providers.Length; i++)
        {
            if (string.Equals(providers[i].Id, providerId, StringComparison.OrdinalIgnoreCase))
            {
                return providers[i];
            }
        }

        return null;
    }

    private static ForgeEditableProvider? FindDefaultProvider(ForgeEditableProvider[] providers)
    {
        if (providers.Length == 0)
        {
            return null;
        }

        for (var i = 0; i < providers.Length; i++)
        {
            if (providers[i].IsDefault)
            {
                return providers[i];
            }
        }

        return providers[0];
    }

    private void RefreshAgentPickerSteps(AgentRowView row)
    {
        if (_agentDefaults.TryGetValue(row.Id, out var entry) && entry.Model.Length > 0)
        {
            var steps = ModelPickerThinkingSteps(entry.Model, entry.ProviderId ?? string.Empty);
            row.ThinkingSteps = steps;
            row.ThinkingIndex = ThinkingIndexOf(entry.Thinking, steps);
        }
        else
        {
            row.ThinkingSteps = PickerOffOnlySteps;
            row.ThinkingIndex = 0;
        }
    }

    private void RefreshCompactionPickerSteps()
    {
        if (_agentDefaults.TryGetValue("compaction", out var entry) &&
            entry.Model.Length > 0 &&
            !PickerModelUsesAcpProvider(entry.Model, entry.ProviderId))
        {
            _compactionPickerSteps = ModelPickerThinkingSteps(entry.Model, entry.ProviderId ?? string.Empty);
            _compactionPickerEffortIndex = ThinkingIndexOf(entry.Thinking, _compactionPickerSteps);
        }
        else
        {
            _compactionPickerSteps = PickerOffOnlySteps;
            _compactionPickerEffortIndex = 0;
        }
    }

    private bool PickerModelUsesAcpProvider(string model, string? providerId)
    {
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            var provider = FindPickerProvider(providerId);
            if (provider is null)
            {
                var providers = SnapshotEditableProviders();
                provider = providers.Length > 0
                    ? Array.Find(providers, static p => p.IsDefault) ?? providers[0]
                    : null;
            }

            return provider is not null &&
                   (provider.IsAcp || string.Equals(provider.Protocol, "acp", StringComparison.OrdinalIgnoreCase));
        }

        for (var g = 0; g < _modelPickerGroups.Count; g++)
        {
            var group = _modelPickerGroups[g];
            for (var m = 0; m < group.Models.Count; m++)
            {
                if (string.Equals(group.Models[m].Name, model, StringComparison.Ordinal))
                {
                    return group.IsAcp;
                }
            }
        }

        return false;
    }

    private bool TryGetPickerAgentId(int code, out string agentId)
    {
        if (code == ModelPickerCompaction)
        {
            agentId = "compaction";
            return true;
        }

        if (code >= 0 && code < _agentRows.Count)
        {
            agentId = _agentRows[code].Id;
            return true;
        }

        agentId = string.Empty;
        return false;
    }

    private bool TryGetPickerSelection(int code, out string model, out string providerId, out string thinking)
    {
        model = string.Empty;
        providerId = string.Empty;
        thinking = "off";
        if (!TryGetPickerAgentId(code, out var agentId))
        {
            return false;
        }

        if (_agentDefaults.TryGetValue(agentId, out var entry))
        {
            model = entry.Model;
            providerId = entry.ProviderId ?? string.Empty;
            thinking = entry.Thinking;
        }

        return true;
    }

    private void RefreshOpenPickerEffort()
    {
        if (!TryGetPickerSelection(_modelPickerFor, out var model, out var providerId, out var thinking))
        {
            _modelPickerEffortSteps = PickerOffOnlySteps;
            _modelPickerEffortLabels = [Loc.Instance["session.composer.effort.off"]];
            _modelPickerEffortIndex = 0;
            return;
        }

        var steps = ModelPickerThinkingSteps(model, providerId);
        _modelPickerEffortSteps = steps;
        var labels = new string[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            labels[i] = ThinkingTickLabel(steps[i]);
        }

        _modelPickerEffortLabels = labels;
        _modelPickerEffortIndex = ThinkingIndexOf(thinking, steps);
        _modelPickerEffortSelector ??= ModelPickerEffortSelector;
    }

    private Command ModelPickerEffortSelector(int index) => ModelPickerEffortSelectCommand(index);

    private void EnsurePinnedOptions()
    {
        for (var p = 0; p < _modelPickerPinned.Count; p++)
        {
            var pinned = _modelPickerPinned[p];
            var exists = false;
            for (var i = 0; i < _modelPickerAll.Count; i++)
            {
                if (string.Equals(_modelPickerAll[i].Name, pinned, StringComparison.Ordinal))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                var option = new ModelPickerOption
                {
                    Name = pinned,
                    ProviderId = string.Empty,
                    ProviderName = string.Empty,
                    PriceText = string.Empty,
                    Index = _modelPickerAll.Count,
                };
                _modelPickerAll.Add(option);
            }
        }
    }

    private void ExpandSelectedPickerProvider()
    {
        if (!TryGetPickerSelection(_modelPickerFor, out var model, out var providerId, out _) || model.Length == 0)
        {
            return;
        }

        if (providerId.Length > 0)
        {
            _modelPickerExpanded.Add(providerId);
            return;
        }

        for (var g = 0; g < _modelPickerGroups.Count; g++)
        {
            var group = _modelPickerGroups[g];
            for (var m = 0; m < group.Models.Count; m++)
            {
                if (string.Equals(group.Models[m].Name, model, StringComparison.Ordinal))
                {
                    _modelPickerExpanded.Add(group.ProviderId);
                    return;
                }
            }
        }
    }

    private async Task ReloadModelPickerAsync()
    {
        var version = ++_modelPickerVersion;
        var dataDir = DataDir;
        var settingsPath = SettingsPath;
        var providers = SnapshotEditableProviders();
        var keepModel = string.Empty;
        var keepProviderId = string.Empty;
        if (_modelPickerFor != -1 && TryGetPickerSelection(_modelPickerFor, out var selectedModel, out var selectedProviderId, out _))
        {
            keepModel = selectedModel;
            keepProviderId = selectedProviderId;
        }

        var allowAcp = _modelPickerFor != ModelPickerCompaction;
        var snapshot = await Task.Run(
            () => LoadModelPickerSnapshot(dataDir, settingsPath, providers, keepModel, keepProviderId, allowAcp)).ConfigureAwait(true);
        if (version != _modelPickerVersion)
        {
            return;
        }

        _modelPickerGroups.Clear();
        _modelPickerGroups.AddRange(snapshot.Groups);
        _modelPickerAll.Clear();
        for (var g = 0; g < _modelPickerGroups.Count; g++)
        {
            var models = _modelPickerGroups[g].Models;
            for (var m = 0; m < models.Count; m++)
            {
                models[m].Index = _modelPickerAll.Count;
                _modelPickerAll.Add(models[m]);
            }
        }

        _modelPickerPinned.Clear();
        _modelPickerPinned.AddRange(snapshot.Pinned);
        EnsurePinnedOptions();
        _modelPickerCatalogView = snapshot.CatalogView;
        ExpandSelectedPickerProvider();
        if (_modelPickerFor != -1)
        {
            RefreshOpenPickerEffort();
        }

        RefreshAgentInheritedTexts();
        RefreshCompactionPickerSteps();
        Invalidate();
    }

    private void CancelModelPickerRefresh()
    {
        _modelPickerVersion++;
        var cts = _modelPickerRefreshCts;
        _modelPickerRefreshCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }
    }

    [Command]
    private void ToggleModelPicker(int code)
    {
        if (_modelPickerFor == code)
        {
            DismissModelPicker();
            return;
        }

        _modelPickerFor = code;
        _modelPickerSearchEditor.SetText(string.Empty);
        _modelPickerStatus = string.Empty;
        _modelPickerExpanded.Clear();
        RefreshOpenPickerEffort();
        _ = ReloadModelPickerAsync();
    }

    [Command]
    private void DismissModelPicker()
    {
        _modelPickerFor = -1;
        _modelPickerSearchEditor.SetText(string.Empty);
        _modelPickerStatus = string.Empty;
    }

    [Command]
    private void ModelPickerSearchChanged() => Invalidate();

    [Command]
    private void ToggleModelPickerGroup(string providerId)
    {
        if (!_modelPickerExpanded.Add(providerId))
        {
            _modelPickerExpanded.Remove(providerId);
        }
    }

    [Command]
    private void ModelPickerRefresh()
    {
        if (_modelPickerRefreshBusy)
        {
            return;
        }

        _ = RefreshModelPickerAsync();
    }

    private async Task RefreshModelPickerAsync()
    {
        if (_modelPickerRefreshBusy)
        {
            return;
        }

        _modelPickerRefreshBusy = true;
        _modelPickerStatus = string.Empty;
        var dataDir = DataDir;
        var providers = SnapshotEditableProviders();
        var cts = new CancellationTokenSource();
        var previous = _modelPickerRefreshCts;
        _modelPickerRefreshCts = cts;
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            previous.Dispose();
        }

        var fetched = 0;
        string? failure = null;
        try
        {
            for (var i = 0; i < providers.Length; i++)
            {
                var provider = providers[i];
                if (!ForgeModelCatalogRefreshService.IsProviderReady(provider))
                {
                    continue;
                }

                try
                {
                    var list = await ForgeProviderProbe.FetchModelsAsync(dataDir, provider, null, cts.Token).ConfigureAwait(true);
                    if (cts.IsCancellationRequested)
                    {
                        return;
                    }

                    ForgeProviderProbe.WriteCachedModels(dataDir, provider.Id, list);
                    fetched++;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failure ??= ex.Message;
                    Forge.Logging.ForgeLog.Warn("providers", "model picker refresh failed for " + provider.Id + ": " + ex.Message, ex);
                }
            }

            if (cts.IsCancellationRequested)
            {
                return;
            }

            await ReloadModelPickerAsync().ConfigureAwait(true);
            _host?.OnSettingsRefreshRequested();
            RecalculateProviderModelStats();
            _modelPickerStatus = failure is null
                ? string.Format(Loc.Instance["session.composer.modelsFetched"], TextFormat.Number(_modelPickerAll.Count))
                : string.Format(Loc.Instance["session.composer.modelFetchFailed"], failure);
            if (failure is not null)
            {
                ForgeNotificationCenter.Current.Notify(
                    ForgeNotificationLevel.Warning,
                    new LocText("notifications.title.providerMissing"),
                    LocText.Literal(_modelPickerStatus),
                    "model-fetch");
            }
        }
        finally
        {
            _modelPickerRefreshBusy = false;
            if (ReferenceEquals(_modelPickerRefreshCts, cts))
            {
                _modelPickerRefreshCts = null;
            }

            cts.Dispose();
            Invalidate();
        }
    }

    private async void ApplyAgentDefaultChange(string agentId, ForgeAgentDefaultEntry? entry)
    {
        if (entry is null)
        {
            _agentDefaults.Remove(agentId);
        }
        else
        {
            _agentDefaults[agentId] = entry;
        }

        RefreshAgentInheritedTexts();
        RefreshCompactionPickerSteps();
        if (CanPersist)
        {
            var settingsPath = SettingsPath;
            var res = await Task.Run(() => ForgeSettingsStore.SaveAgentDefault(settingsPath, agentId, entry)).ConfigureAwait(true);
            _agentProblem = res.Ok ? string.Empty : string.Format(Loc.Instance["providers.agents.saveFailed"], res.Message);
        }
        else
        {
            _agentProblem = string.Empty;
        }

        _host?.OnSettingsRefreshRequested();
    }

    [Command]
    private void ModelPickerSelect(int code, int optionIndex)
    {
        if (optionIndex < 0 || optionIndex >= _modelPickerAll.Count || !TryGetPickerAgentId(code, out var agentId))
        {
            return;
        }

        var option = _modelPickerAll[optionIndex];
        var providerId = option.ProviderId.Length > 0 ? option.ProviderId : CurrentPickerProviderId(code);
        _agentDefaults.TryGetValue(agentId, out var existing);
        var steps = ModelPickerThinkingSteps(option.Name, providerId);
        var thinking = ClampThinkingToken(existing?.Thinking, steps);
        var entry = new ForgeAgentDefaultEntry(agentId, providerId.Length > 0 ? providerId : null, option.Name, thinking);
        ApplyAgentDefaultChange(agentId, entry);
        RefreshOpenPickerEffort();
    }

    private string CurrentPickerProviderId(int code)
    {
        if (!TryGetPickerSelection(code, out var model, out var providerId, out _))
        {
            return string.Empty;
        }

        return providerId.Length > 0 ? providerId : ResolvePickerProviderForModel(model);
    }

    private string ResolvePickerProviderForModel(string model)
    {
        for (var g = 0; g < _modelPickerGroups.Count; g++)
        {
            var group = _modelPickerGroups[g];
            for (var m = 0; m < group.Models.Count; m++)
            {
                var option = group.Models[m];
                if (option.ProviderId.Length > 0 && string.Equals(option.Name, model, StringComparison.Ordinal))
                {
                    return group.ProviderId;
                }
            }
        }

        return string.Empty;
    }

    [Command]
    private void ModelPickerEffortSelect(int index)
    {
        if (!TryGetPickerSelection(_modelPickerFor, out var model, out _, out _) || model.Length == 0)
        {
            return;
        }

        if (index < 0 || index >= _modelPickerEffortSteps.Count || !TryGetPickerAgentId(_modelPickerFor, out var agentId))
        {
            return;
        }

        if (!_agentDefaults.TryGetValue(agentId, out var existing))
        {
            return;
        }

        var token = ThinkingToToken(_modelPickerEffortSteps[index]);
        if (string.Equals(token, existing.Thinking, StringComparison.Ordinal))
        {
            return;
        }

        var resolvedProvider = string.IsNullOrWhiteSpace(existing.ProviderId)
            ? ResolvePickerProviderForModel(model)
            : existing.ProviderId;
        var entry = existing with
        {
            ProviderId = string.IsNullOrWhiteSpace(resolvedProvider) ? existing.ProviderId : resolvedProvider,
            Thinking = token,
        };
        ApplyAgentDefaultChange(agentId, entry);
        if (_modelPickerFor != -1)
        {
            RefreshOpenPickerEffort();
        }
    }

    [Command]
    private void ModelPickerTogglePin(int optionIndex)
    {
        if (optionIndex < 0 || optionIndex >= _modelPickerAll.Count)
        {
            return;
        }

        var name = _modelPickerAll[optionIndex].Name;
        if (!_modelPickerPinned.Remove(name))
        {
            _modelPickerPinned.Add(name);
        }

        var dataDir = DataDir;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            var copy = _modelPickerPinned.ToArray();
            _composerPinSaveTail = SaveComposerPinsAfterAsync(_composerPinSaveTail, dataDir, copy);
        }
    }

    private async Task SaveComposerPinsAfterAsync(Task previous, string dataDir, string[] copy)
    {
        try
        {
            await previous.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Forge.Logging.ForgeLog.Warn("settings", "previous composer pin save failed: " + ex.Message, ex);
        }

        var saved = await Task.Run(() => ForgeSettingsStore.SaveComposerPinnedModels(dataDir, copy)).ConfigureAwait(true);
        if (saved && !_closed)
        {
            _host?.OnSettingsRefreshRequested();
        }
    }

    [Command]
    private void ModelPickerCopyModel(int optionIndex)
    {
        if (optionIndex < 0 || optionIndex >= _modelPickerAll.Count)
        {
            return;
        }

        var option = _modelPickerAll[optionIndex];
        var text = option.ProviderId.Length > 0
            ? "provider: " + option.ProviderId + " → model: " + option.Name
            : "model: " + option.Name;
        SetClipboard(text);
    }

    private bool IsPickerProviderAcp(string providerId)
    {
        for (var g = 0; g < _modelPickerGroups.Count; g++)
        {
            if (string.Equals(_modelPickerGroups[g].ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                return _modelPickerGroups[g].IsAcp;
            }
        }

        return false;
    }

    private bool ModelPickerOptionShows(
        ModelPickerOption option,
        ReadOnlySpan<char> query,
        string currentModel,
        string currentProviderId)
    {
        if (query.Length > 0 &&
            !option.Name.AsSpan().Contains(query, StringComparison.OrdinalIgnoreCase) &&
            !option.ProviderName.AsSpan().Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ForgeHiddenModels.Contains(_prefs.ModelsHidden, option.ProviderId, option.Name))
        {
            var isCurrent = string.Equals(option.Name, currentModel, StringComparison.Ordinal) &&
                            (currentProviderId.Length == 0 ||
                             string.Equals(option.ProviderId, currentProviderId, StringComparison.Ordinal));
            if (!isCurrent && !_modelPickerPinned.Contains(option.Name))
            {
                return false;
            }
        }

        return true;
    }

    private void RenderModelPicker(
        Ui<Command> ui,
        ForgePalette p,
        int code,
        string model,
        string? providerId,
        string thinking,
        string unsetLabel,
        IReadOnlyList<ThinkingEffort> steps,
        int effortIndex,
        float? width = null)
    {
        var offset = code >= 0 ? code : 90;
        var isOpen = _modelPickerFor == code;
        var hasModel = model.Length > 0;
        var canPick = HasConnectedProvider();
        var display = hasModel ? model : unsetLabel;
        var column = ui.Column(id: 21000 + offset).Gap(4f);
        if (width is { } w)
        {
            column.Width(w);
        }
        else
        {
            column.FillWidth();
        }

        using (column)
        {
            var chip = ui.Row(id: 21100 + offset, role: Role.Button, label: display)
                .FillWidth()
                .MinHeight(24f)
                .Pad(new Edges(7f, 2f, 7f, 2f))
                .Gap(6f)
                .Radius(ForgeMetrics.RadiusSm)
                .Fill(p.SidebarBg)
                .Tooltip(Loc.Instance["session.composer.modelTooltip"])
                .ItemsCenter();
            if (canPick)
            {
                chip.HoverFill(p.SurfaceHover)
                    .PressedFill(p.IconButtonHover)
                    .Cursor(PointerCursor.Pointer)
                    .Focusable(true)
                    .FocusRing(true)
                    .OnClick(ToggleModelPickerCommand(code));
            }
            else
            {
                chip.Disabled(true).Opacity(0.45f).Cursor(PointerCursor.Default);
            }
            using (chip)
            {
                ui.Text(display)
                    .FontSize(ForgeMetrics.FontSizeSm)
                    .TextColor(hasModel ? p.TextPrimary : p.TextSecondary)
                    .Grow()
                    .Ellipsis();
                if (hasModel)
                {
                    RenderThinkingBars(ui, p, steps, effortIndex, offset);
                }

                ui.Icon(ForgeIcons.ChevronDown).Size(12f).TextColor(p.TextMuted).Decorative();
            }

            if (isOpen && canPick)
            {
                RenderModelPickerPopup(ui, p, code, model, providerId ?? string.Empty, steps, effortIndex, offset);
            }
        }
    }

    private static void RenderThinkingBars(
        Ui<Command> ui,
        ForgePalette p,
        IReadOnlyList<ThinkingEffort> steps,
        int selectedIndex,
        int offset)
    {
        if (steps.Count == 0)
        {
            return;
        }

        using (ui.Row().Gap(1.5f).ItemsEnd().Height(10f))
        {
            for (var i = 0; i < steps.Count; i++)
            {
                var height = steps.Count == 1 ? 10f : 4f + (6f * i / (steps.Count - 1));
                var active = i <= selectedIndex;
                ui.Box(id: 21200 + offset * 10 + i)
                    .Width(2.5f)
                    .Height(height)
                    .Fill(p.TextSecondary)
                    .Opacity(active ? 1f : 0.3f);
            }
        }
    }

    private void RenderModelPickerPopup(
        Ui<Command> ui,
        ForgePalette p,
        int code,
        string currentModel,
        string currentProviderId,
        IReadOnlyList<ThinkingEffort> steps,
        int effortIndex,
        int offset)
    {
        var allowAcp = code != ModelPickerCompaction;
        var query = _modelPickerSearchEditor.Text.Trim();
        Span<char> countBuffer = stackalloc char[16];
        using (ui.ForgeFlyout(
            DismissModelPickerCommand,
            placement: PopupPlacement.Below,
            minWidth: 434f,
            maxWidth: 434f,
            maxHeight: 460f,
            scrollableItems: false,
            itemGap: 0f,
            id: 21300 + offset))
        {
            using (ui.Column(id: 21301 + offset).FillWidth().Pad(new Edges(8f, 8f, 8f, 8f)).Gap(6f))
            {
            using (ui.Row(id: 21400 + offset).FillWidth().Gap(6f).ItemsCenter().Margin(new Edges(0f, 0f, 0f, 4f)))
            {
                ui.ForgeTextField(
                    _modelPickerSearchEditor,
                    Loc.Instance["session.composer.searchModels"],
                    leadingIcon: ForgeIcons.Search,
                    grow: true,
                    onChange: ModelPickerSearchChangedCommand,
                    id: ModelPickerSearchId + offset);
                ui.ForgeButton(
                    Loc.Instance["session.composer.refresh"],
                    ModelPickerRefreshCommand,
                    tier: ForgeButtonTier.Outlined,
                    size: ForgeButtonSize.Small,
                    leadingIcon: ForgeIcons.Refresh,
                    disabled: _modelPickerRefreshBusy,
                    tooltip: Loc.Instance["session.composer.refresh"],
                    id: 21500 + offset);
            }

            using (ui.Column(id: 21302 + offset).FillWidth().MaxHeight(ForgeMetrics.MenuMaxHeightCompact).Gap(1f).ScrollY().Scrollbars(ForgeMetrics.ScrollBarSize, false))
            {
                    var hasAny = false;
                    var pinnedShown = 0;
                    for (var i = 0; i < _modelPickerAll.Count; i++)
                    {
                        var option = _modelPickerAll[i];
                        if (!_modelPickerPinned.Contains(option.Name))
                        {
                            continue;
                        }

                        if (!allowAcp && option.ProviderId.Length > 0 && IsPickerProviderAcp(option.ProviderId))
                        {
                            continue;
                        }

                        if (ModelPickerOptionShows(option, query, currentModel, currentProviderId))
                        {
                            pinnedShown++;
                        }
                    }

                    if (pinnedShown > 0)
                    {
                        hasAny = true;
                        using (ui.Row(id: 21600 + offset).FillWidth().Pad(new Edges(0f, 6f, 0f, 2f)).ItemsCenter())
                        {
                            ui.Text(Loc.Instance["session.composer.pinnedSection"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                        }

                        for (var i = 0; i < _modelPickerAll.Count; i++)
                        {
                            var option = _modelPickerAll[i];
                            if (!_modelPickerPinned.Contains(option.Name))
                            {
                                continue;
                            }

                            if (!allowAcp && option.ProviderId.Length > 0 && IsPickerProviderAcp(option.ProviderId))
                            {
                                continue;
                            }

                            if (ModelPickerOptionShows(option, query, currentModel, currentProviderId))
                            {
                                RenderModelPickerOption(ui, p, code, option, currentModel, currentProviderId);
                            }
                        }
                    }

                    for (var g = 0; g < _modelPickerGroups.Count; g++)
                    {
                        var group = _modelPickerGroups[g];
                        if (!allowAcp && group.IsAcp)
                        {
                            continue;
                        }

                        var groupCount = 0;
                        for (var m = 0; m < group.Models.Count; m++)
                        {
                            var option = group.Models[m];
                            if (_modelPickerPinned.Contains(option.Name))
                            {
                                continue;
                            }

                            if (ModelPickerOptionShows(option, query, currentModel, currentProviderId))
                            {
                                groupCount++;
                            }
                        }

                        if (groupCount == 0)
                        {
                            continue;
                        }

                        hasAny = true;
                        var expanded = query.Length > 0 || _modelPickerExpanded.Contains(group.ProviderId);
                        var providerId = group.ProviderId;
                        var header = ui.Row(id: 21700 + offset * 100 + g, role: Role.Button, label: group.ProviderName)
                            .FillWidth()
                            .MinHeight(28f)
                            .Pad(new Edges(8f, 3f, 8f, 3f))
                            .Margin(new Edges(0f, 0f, 0f, 1f))
                            .Radius(ForgeMetrics.RadiusSm)
                            .Fill(p.SurfaceHover)
                            .HoverFill(p.IconButtonHover)
                            .PressedFill(p.IconButtonPressed)
                            .Cursor(PointerCursor.Pointer)
                            .Focusable(true)
                            .FocusRing(true)
                            .ItemsCenter()
                            .OnClick(ToggleModelPickerGroupCommand(providerId));
                        using (header)
                        {
                            ui.Text(group.ProviderName).FontSize(ForgeMetrics.FontSizeBase).UiBold().TextColor(p.TextPrimary).Grow().Ellipsis();
                            if (groupCount.TryFormat(countBuffer, out var written, default, CultureInfo.InvariantCulture))
                            {
                                ui.Text(countBuffer[..written]).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Margin(new Edges(8f, 0f, 0f, 0f));
                            }

                            ui.Icon(expanded ? ForgeIcons.ChevronDown : ForgeIcons.TreeChevronGeometry)
                                .Size(14f)
                                .TextColor(p.TextMuted)
                                .Margin(new Edges(12f, 0f, 0f, 0f))
                                .Decorative();
                        }

                        if (!expanded)
                        {
                            continue;
                        }

                        for (var m = 0; m < group.Models.Count; m++)
                        {
                            var option = group.Models[m];
                            if (_modelPickerPinned.Contains(option.Name))
                            {
                                continue;
                            }

                            if (ModelPickerOptionShows(option, query, currentModel, currentProviderId))
                            {
                                RenderModelPickerOption(ui, p, code, option, currentModel, currentProviderId);
                            }
                        }
                    }

                    if (!hasAny)
                    {
                        ui.Text(Loc.Instance["session.composer.noModels"])
                            .FontSize(ForgeMetrics.FontSizeXs)
                            .TextColor(p.TextMuted)
                            .Wrap()
                            .Pad(new Edges(8f, 4f, 8f, 4f));
                    }
            }

            ui.Box().FillWidth().Height(1f).Margin(new Edges(8f, 4f, 8f, 4f)).Fill(p.Border);
            using (ui.Column(id: 21800 + offset).FillWidth().Gap(5f))
            {
                ui.Text(Loc.Instance["session.composer.effort"]).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextSecondary);
                var effortSelected = Math.Clamp(_modelPickerEffortIndex, 0, Math.Max(0, _modelPickerEffortLabels.Length - 1));
                using (ui.Segmented(id: 21900 + offset, label: Loc.Instance["session.composer.effort"]).Accent().FillWidth().MinHeight(ForgeMetrics.SegmentHeight).Fill(p.BrandTint).Border(1f, p.BrandTintBorder).Disabled(currentModel.Length == 0))
                {
                    for (var i = 0; i < _modelPickerEffortLabels.Length; i++)
                    {
                        ui.Segment(_modelPickerEffortLabels[i], i == effortSelected, _modelPickerEffortSelector!(i), id: i).Share().PadY(2f).HoverFill(ForgeThemeFactory.SegmentHoverFill(p, i == effortSelected));
                    }
                }
            }

            if (_modelPickerStatus.Length > 0)
            {
                ui.Text(_modelPickerStatus).FontSize(ForgeMetrics.FontSizeXs).TextColor(p.TextMuted).Wrap().Margin(new Edges(8f, 0f, 8f, 0f));
            }
            }
        }
    }

    private void RenderModelPickerOption(
        Ui<Command> ui,
        ForgePalette p,
        int code,
        ModelPickerOption option,
        string currentModel,
        string currentProviderId)
    {
        var optionIndex = option.Index;
        var selected = string.Equals(option.Name, currentModel, StringComparison.Ordinal) &&
                       (currentProviderId.Length == 0 ||
                        string.Equals(option.ProviderId, currentProviderId, StringComparison.Ordinal));
        var pinned = _modelPickerPinned.Contains(option.Name);
        var displayName = pinned && option.ProviderName.Length > 0
            ? option.ProviderName + "/" + option.Name
            : option.Name;
        var row = ui.Row(id: 22000 + optionIndex, role: Role.Option, label: displayName)
            .FillWidth()
            .MinHeight(28f)
            .Pad(new Edges(0f, 3f, 4f, 3f))
            .Gap(6f)
            .Radius(ForgeMetrics.RadiusSm)
            .Fill(ColorF.Transparent)
            .HoverFill(p.PanelBand)
            .Cursor(PointerCursor.Pointer)
            .Focusable(true)
            .FocusRing(true)
            .ItemsCenter()
            .OnClick(ModelPickerSelectCommand(code, optionIndex));
        using (row)
        {
            ui.Box(id: 22100 + optionIndex).Width(2f).Height(28f).Radius(1f).Fill(selected ? p.BrandAction : p.Border);
            using (ui.Column().Grow().MinWidth(0f).Gap(1f))
            {
                ui.Text(displayName).FontSize(ForgeMetrics.FontSizeBase).TextColor(p.TextPrimary).Ellipsis();
                if (option.PriceText.Length > 0)
                {
                    ui.Text(option.PriceText).FontSize(ForgeMetrics.FontSizeSm).TextColor(p.TextMuted).Ellipsis();
                }
            }

            var pinBox = ui.Row(id: 22200 + optionIndex, role: Role.Button, label: Loc.Instance["session.composer.pin"])
                .Width(24f)
                .Height(24f)
                .Radius(ForgeMetrics.RadiusSm)
                .ItemsCenter()
                .Justify(Justify.Center)
                .HoverFill(p.IconButtonHover)
                .PressedFill(p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .Tooltip(Loc.Instance["session.composer.pin"])
                .OnClick(ModelPickerTogglePinCommand(optionIndex));
            using (pinBox)
            {
                ui.Icon(pinned ? ForgeIcons.PinSolid : ForgeIcons.Pin)
                    .Size(14f)
                    .TextColor(pinned ? p.StatusWarning : p.TextMuted)
                    .Opacity(pinned ? 1f : 0.6f)
                    .Decorative();
            }

            var copyBox = ui.Row(id: 22300 + optionIndex, role: Role.Button, label: Loc.Instance["session.composer.copyModelId"])
                .Width(24f)
                .Height(24f)
                .Radius(ForgeMetrics.RadiusSm)
                .ItemsCenter()
                .Justify(Justify.Center)
                .HoverFill(p.IconButtonHover)
                .PressedFill(p.IconButtonPressed)
                .Cursor(PointerCursor.Pointer)
                .Focusable(true)
                .FocusRing(true)
                .Tooltip(Loc.Instance["session.composer.copyModelId"])
                .OnClick(ModelPickerCopyModelCommand(optionIndex));
            using (copyBox)
            {
                ui.Icon(ForgeIcons.Copy).Size(14f).TextColor(p.TextMuted).Decorative();
            }
        }
    }
}
