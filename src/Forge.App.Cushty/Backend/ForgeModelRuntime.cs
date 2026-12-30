using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// The per-host resolver for model metadata, compaction windows and wire capabilities: loads the configured providers and
/// models once, then answers the per-model questions <see cref="AgentOptions"/> and <see cref="CompactionPolicy"/> ask.
/// </summary>
internal sealed class ForgeModelRuntime
{
    private readonly string _settingsPath;
    private readonly string _dataDirectory;
    private readonly List<ForgeEditableProvider> _providers;
    private readonly ModelCatalogView _catalog;
    private readonly IReadOnlyDictionary<string, string> _secrets;
    private readonly Lock _gate = new();
    private readonly Lock _reportedGate = new();
    private readonly Dictionary<string, IReadOnlyDictionary<string, ModelMetadata>> _reported = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ProviderId, string ModelId), ModelMetadata> _resolved = [];

    public ForgeModelRuntime(string settingsPath, string dataDirectory, ModelCatalogSnapshot? catalogSnapshot)
    {
        _settingsPath = settingsPath;
        _dataDirectory = dataDirectory;
        Models = ForgeProviderConfigReader.Load(settingsPath, dataDirectory).Models;
        _providers = ForgeSettingsStore.ListEditableProviders(settingsPath, dataDirectory);
        _catalog = catalogSnapshot is null ? ModelCatalogView.Empty : ModelCatalogView.Create(catalogSnapshot);
        _secrets = ForgeProviderConfigReader.ReadEncryptedSecrets(dataDirectory);
    }

    public IReadOnlyList<ForgeConfiguredModel> Models { get; }

    public ModelInputs? ModelInputs(ModelSettings model) =>
        MetadataFor(model.ProviderId, model.Model).Capabilities?.Inputs;

    public bool NativeSystemUpdates(ModelSettings model) =>
        MetadataFor(model.ProviderId, model.Model).Capabilities?.SystemUpdates == true;

    public bool NativeCompaction(ModelSettings model) =>
        MetadataFor(model.ProviderId, model.Model).NativeCompaction == true;

    public string? CredentialId(ModelSettings model)
    {
        var provider = FindProvider(model.ProviderId);
        if (provider is not null)
        {
            return CredentialFingerprint(provider);
        }

        if (!string.IsNullOrWhiteSpace(model.ProviderId) && _providers.Count > 0)
        {
            return null;
        }

        var configured = FindConfiguredModel(model.ProviderId, model.Model)
            ?? (string.IsNullOrWhiteSpace(model.ProviderId) && Models.Count > 0 ? Models[0] : null);
        return configured is null || configured.IsAcp ? null : CredentialFingerprint(configured);
    }

    public bool WireCarriesMedia(ModelSettings model, string mediaType)
    {
        var provider = FindProvider(model.ProviderId) ?? DefaultProvider();
        if (provider is not null)
        {
            var protocol = ParseProtocol(provider.Protocol);
            if (protocol == ProviderProtocol.Acp)
            {
                return true;
            }

            if (string.Equals(provider.PresetId, ProviderPresets.XAiId, StringComparison.OrdinalIgnoreCase)
                && ProviderAttachments.KindOf(mediaType) == Forge.Abstractions.ModelInputs.Image)
            {
                // xAI rejects images outside png/jpeg/webp with invalid_image.
                return mediaType.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/webp";
            }

            return ProviderAttachments.CanCarry(protocol, mediaType);
        }

        if (_providers.Count > 0)
        {
            return true;
        }

        var configured = FindConfiguredModel(model.ProviderId, model.Model) ?? (Models.Count > 0 ? Models[0] : null);
        if (configured is null || configured.IsAcp
            || string.Equals(configured.ProviderKind, ProviderFactory.AcpKind, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ProviderAttachments.CanCarry(configured.ProviderKind, mediaType);
    }

    public string? CacheTtl(ModelSettings model)
    {
        if (string.IsNullOrWhiteSpace(model.ProviderId))
        {
            return null;
        }

        var provider = FindProvider(model.ProviderId);
        var ttl = provider?.CacheTtl ?? FindConfiguredModel(model.ProviderId, model.Model)?.PromptCacheTtl;
        return CompactionPolicy.IsCacheTtl(ttl) ? ttl : null;
    }

    public int? CompactionWindow(ModelSettings model)
    {
        var metadata = MetadataFor(model.ProviderId, model.Model);
        var configured = FindConfiguredModel(model.ProviderId, model.Model);
        var input = metadata.InputLimit is > 0 ? metadata.InputLimit : null;
        var context = metadata.ContextWindow is > 0
            ? metadata.ContextWindow
            : configured is { ContextWindowTokens: > 0 } ? configured.ContextWindowTokens : null;
        return input is { } limit && context is { } window
            ? Math.Min(limit, window)
            : input ?? context;
    }

    public int? ContextLimit(ModelSettings model)
    {
        var metadata = MetadataFor(model.ProviderId, model.Model);
        if (metadata.ContextWindow is > 0)
        {
            return metadata.ContextWindow;
        }

        var configured = FindConfiguredModel(model.ProviderId, model.Model);
        return configured is { ContextWindowTokens: > 0 } ? configured.ContextWindowTokens : null;
    }

    public int? MaxOutputTokens(ModelSettings model)
    {
        var metadata = MetadataFor(model.ProviderId, model.Model);
        if (metadata.MaxOutputTokens is > 0)
        {
            return metadata.MaxOutputTokens;
        }

        var provider = FindProvider(model.ProviderId);
        var providerMaxOutput = provider?.MaxOutputTokens;
        return providerMaxOutput is > 0 ? providerMaxOutput : null;
    }

    public int? WireMaxOutput(string? providerId, string? modelId)
    {
        var provider = FindProvider(providerId);
        if (provider is null || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        int? pinned;
        if (provider.ModelMeta is not null
            && provider.ModelMeta.TryGetValue(modelId, out var overridden)
            && overridden.MaxOutputTokens is > 0)
        {
            pinned = overridden.MaxOutputTokens;
        }
        else
        {
            pinned = provider.MaxOutputTokens;
        }

        var pin = pinned is > 0 ? pinned : null;
        if (ParseProtocol(provider.Protocol) == ProviderProtocol.Anthropic)
        {
            return pin;
        }

        return OutputCeiling.Compatible(pin, MetadataFor(provider.Id, modelId).MaxOutputTokens);
    }

    public ForgeConfiguredModel? ResolveSummaryModel()
    {
        var defaults = ForgeSettingsStore.LoadAgentDefaults(_settingsPath);
        if (!defaults.TryGetValue("compaction", out var entry) || string.IsNullOrWhiteSpace(entry.Model))
        {
            return null;
        }

        ForgeConfiguredModel? candidate = null;
        ForgeEditableProvider? target = null;
        if (!string.IsNullOrWhiteSpace(entry.ProviderId))
        {
            target = FindProvider(entry.ProviderId);
            if (target is null)
            {
                if (_providers.Count > 0)
                {
                    return null;
                }
            }
        }
        else
        {
            target = DefaultProvider();
            if (target is null && _providers.Count > 0)
            {
                return null;
            }
        }

        if (target is not null)
        {
            if (target.IsAcp || string.Equals(target.Protocol, "acp", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            foreach (var configured in Models)
            {
                if (!string.Equals(configured.ProviderId, target.Id, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(configured.ModelId, entry.Model, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                candidate = configured;
                break;
            }
        }
        else
        {
            foreach (var configured in Models)
            {
                if (!string.Equals(configured.ModelId, entry.Model, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(entry.ProviderId)
                        && !string.Equals(configured.ProviderId, entry.ProviderId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.ProviderId)
                    && !configured.IsDefaultProvider
                    && Models.Any(m => m.IsDefaultProvider))
                {
                    continue;
                }

                candidate = configured;
                break;
            }
        }

        if (candidate is null || candidate.IsAcp)
        {
            return null;
        }

        var steps = ThinkingLevels.For(candidate.ModelId);
        if (steps.Count <= 1)
        {
            var catalogSteps = _catalog.ReasoningStepsFor(
                target?.PresetId,
                candidate.ProviderId,
                candidate.ProviderLabel,
                candidate.ModelId);
            if (catalogSteps is { Count: > 0 })
            {
                steps = catalogSteps;
            }
        }

        var thinking = Enum.TryParse<ThinkingEffort>(entry.Thinking, ignoreCase: true, out var parsed)
            ? parsed
            : candidate.DefaultThinking;
        thinking = ForgeUsageFormatter.ClampThinkingEffort(thinking, steps);
        return candidate with { DefaultThinking = thinking };
    }

    private ModelMetadata MetadataFor(string? providerId, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return ModelMetadata.Unknown;
        }

        if (!string.IsNullOrWhiteSpace(providerId) && FindProvider(providerId) is { } chosen)
        {
            return ResolveMetadataForProvider(chosen, modelId);
        }

        if (!string.IsNullOrWhiteSpace(providerId) && FindConfiguredModel(providerId, modelId) is { } configured)
        {
            return ResolveMetadataForConfigured(configured, modelId);
        }

        var defaultProvider = DefaultProvider();
        if (defaultProvider is not null)
        {
            var resolved = ResolveMetadataForProvider(defaultProvider, modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        foreach (var provider in _providers)
        {
            if (ReferenceEquals(provider, defaultProvider))
            {
                continue;
            }

            var resolved = ResolveMetadataForProvider(provider, modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        if (string.IsNullOrWhiteSpace(providerId) && FindConfiguredModel(null, modelId) is { } configuredModel
            && FindProvider(configuredModel.ProviderId) is null)
        {
            var resolved = ResolveMetadataForConfigured(configuredModel, modelId);
            if (resolved.IsKnown)
            {
                return resolved;
            }
        }

        var catalogMetadata = _catalog.Lookup(null, null, null, modelId);
        return catalogMetadata.IsKnown ? catalogMetadata : ModelMetadata.Unknown;
    }

    private ModelMetadata ResolveMetadataForProvider(ForgeEditableProvider provider, string modelId)
    {
        var key = (provider.Id, modelId);
        lock (_gate)
        {
            if (_resolved.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var catalogMetadata = _catalog.Lookup(provider.PresetId, provider.Id, provider.Name, modelId);
        var reported = ReportedFor(provider.Id, modelId);
        ModelMetadata? overridden = null;
        if (provider.ModelMeta is not null && provider.ModelMeta.TryGetValue(modelId, out var entry))
        {
            overridden = ToMetadata(entry);
        }

        var resolved = ModelMetadataResolver.Resolve(modelId, catalogMetadata, reported, overridden);
        if (resolved.NativeCompaction is null && provider.NativeCompaction)
        {
            resolved = resolved with { NativeCompaction = true };
        }

        lock (_gate)
        {
            _resolved[key] = resolved;
        }

        return resolved;
    }

    private ModelMetadata ResolveMetadataForConfigured(ForgeConfiguredModel configured, string modelId)
    {
        var key = (configured.ProviderId, modelId);
        lock (_gate)
        {
            if (_resolved.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var catalogMetadata = _catalog.Lookup(null, configured.ProviderId, configured.ProviderLabel, modelId);
        var reported = ReportedFor(configured.ProviderId, modelId);
        var resolved = ModelMetadataResolver.Resolve(modelId, catalogMetadata, reported, null);
        lock (_gate)
        {
            _resolved[key] = resolved;
        }

        return resolved;
    }

    private ModelMetadata? ReportedFor(string providerId, string modelId)
    {
        IReadOnlyDictionary<string, ModelMetadata> table;
        lock (_reportedGate)
        {
            if (_reported.TryGetValue(providerId, out var known))
            {
                table = known;
            }
            else
            {
                table = ForgeProviderProbe.ReadCachedModelMetadata(_dataDirectory, providerId);
                _reported[providerId] = table;
            }
        }

        return table.TryGetValue(modelId, out var metadata) ? metadata : null;
    }

    private ForgeEditableProvider? DefaultProvider()
    {
        foreach (var provider in _providers)
        {
            if (provider.IsDefault && !IsUnprobed(provider))
            {
                return provider;
            }
        }

        foreach (var provider in _providers)
        {
            if (!IsUnprobed(provider))
            {
                return provider;
            }
        }

        return null;
    }

    private bool IsUnprobed(ForgeEditableProvider provider) =>
        provider.IsAcp && !Models.Any(m => string.Equals(m.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase));

    private ForgeEditableProvider? FindProvider(string? providerId) =>
        string.IsNullOrWhiteSpace(providerId)
            ? DefaultProvider()
            : _providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));

    private ForgeConfiguredModel? FindConfiguredModel(string? providerId, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(providerId))
        {
            foreach (var model in Models)
            {
                if (string.Equals(model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(model.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    return model;
                }
            }

            return null;
        }

        var defaultProvider = DefaultProvider();
        if (defaultProvider is not null)
        {
            foreach (var model in Models)
            {
                if (string.Equals(model.ProviderId, defaultProvider.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(model.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    return model;
                }
            }
        }

        foreach (var model in Models)
        {
            if (string.Equals(model.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
            {
                return model;
            }
        }

        return null;
    }

    private string? CredentialFingerprint(ForgeEditableProvider provider)
    {
        if (provider.IsAcp)
        {
            return null;
        }

        var authKind = string.IsNullOrWhiteSpace(provider.AuthKind)
            ? "api-key"
            : provider.AuthKind.Trim().ToLowerInvariant();
        string kindName;
        string? material;
        switch (authKind)
        {
            case "api-key":
                kindName = "ApiKey";
                material = ResolveApiKey(provider.Id);
                break;
            case "github-copilot":
                kindName = "GitHubCopilot";
                material = Secret("copilot:" + provider.Id);
                break;
            case "kimi-code":
                kindName = "KimiCode";
                material = Secret("kimi:" + provider.Id);
                break;
            case "xai-subscription":
                kindName = "XAiSubscription";
                material = Secret("xai:" + provider.Id);
                break;
            case "meta-subscription":
                kindName = "MetaSubscription";
                material = Secret("meta:" + provider.Id);
                break;
            case "chatgpt-subscription":
                kindName = "ChatGptSubscription";
                material = Secret("chatgpt:" + provider.Id);
                break;
            default:
                return null;
        }

        if (string.IsNullOrEmpty(material))
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(kindName + "\0" + material);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private string? CredentialFingerprint(ForgeConfiguredModel configured)
    {
        var authKind = string.IsNullOrWhiteSpace(configured.AuthKind)
            ? "api-key"
            : configured.AuthKind.Trim().ToLowerInvariant();
        string kindName;
        string? material;
        switch (authKind)
        {
            case "api-key":
                kindName = "ApiKey";
                material = !string.IsNullOrWhiteSpace(configured.ApiKeyEnv)
                    ? Environment.GetEnvironmentVariable(configured.ApiKeyEnv)
                    : null;
                if (string.IsNullOrEmpty(material))
                {
                    material = configured.ApiKey;
                }

                break;
            case "github-copilot":
                kindName = "GitHubCopilot";
                material = Secret("copilot:" + configured.ProviderId);
                break;
            case "kimi-code":
                kindName = "KimiCode";
                material = Secret("kimi:" + configured.ProviderId);
                break;
            case "xai-subscription":
                kindName = "XAiSubscription";
                material = Secret("xai:" + configured.ProviderId);
                break;
            case "meta-subscription":
                kindName = "MetaSubscription";
                material = Secret("meta:" + configured.ProviderId);
                break;
            case "chatgpt-subscription":
                kindName = "ChatGptSubscription";
                material = Secret("chatgpt:" + configured.ProviderId);
                break;
            default:
                return null;
        }

        if (string.IsNullOrEmpty(material))
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(kindName + "\0" + material);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private string? ResolveApiKey(string providerId)
    {
        ForgeConfiguredModel? configured = null;
        foreach (var model in Models)
        {
            if (string.Equals(model.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                configured = model;
                break;
            }
        }

        if (configured is not null && !string.IsNullOrWhiteSpace(configured.ApiKeyEnv))
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(configured.ApiKeyEnv);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                return fromEnvironment;
            }
        }

        var apiKey = configured?.ApiKey;
        return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
    }

    private string? Secret(string reference) =>
        _secrets.TryGetValue(reference, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static ModelMetadata? ToMetadata(ForgeModelMetaOverride entry)
    {
        if (entry.IsEmpty)
        {
            return null;
        }

        var pricing = entry.Input is not null || entry.Output is not null
            ? new ModelPricing(entry.Input ?? 0, entry.Output ?? 0, entry.CacheRead ?? 0, entry.CacheWrite ?? 0)
            : null;
        var metadata = new ModelMetadata(
            entry.ContextWindow is > 0 ? entry.ContextWindow : null,
            pricing,
            entry.MaxOutputTokens is > 0 ? entry.MaxOutputTokens : null)
        {
            Capabilities = entry.SystemUpdates is { } systemUpdates
                ? new ModelCapabilities(null, null) { SystemUpdates = systemUpdates }
                : null,
            NativeCompaction = entry.CompactionNative,
        };
        return metadata.IsKnown ? metadata : null;
    }

    private static ProviderProtocol ParseProtocol(string? protocol) =>
        (protocol ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "anthropic" => ProviderProtocol.Anthropic,
            "openai-responses" => ProviderProtocol.OpenAiResponses,
            "google-gemini" => ProviderProtocol.GoogleGemini,
            "acp" => ProviderProtocol.Acp,
            _ => ProviderProtocol.OpenAiCompatible,
        };
}
