using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Abstractions;
using Forge.Acp.Protocol;
using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>
/// Real HTTP provider checks for the settings window: model listing with the provider's credential, plus the
/// <c>provider-models.json</c> cache in the same schema as <c>Forge.App.Providers.ProviderModelsFile</c>.
/// </summary>
internal static class ForgeProviderProbe
{
    private const string ModelsCacheFileName = "provider-models.json";

    private sealed class ProbeTransport : IDisposable
    {
        public required HttpClient Http { get; init; }
        public required ProviderProtocol Protocol { get; init; }
        public required string BaseUrl { get; init; }
        public required Dictionary<string, string> Headers { get; init; }
        public required GoogleWire? Google { get; init; }
        public required string? ApiKey { get; init; }

        public void Dispose() => Http.Dispose();
    }

    public static async Task<ProviderModelList> FetchModelsAsync(
        string dataDirectory,
        ForgeEditableProvider provider,
        string? draftSecret,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        using var transport = await CreateTransportAsync(dataDirectory, provider, draftSecret, ct).ConfigureAwait(false);
        var (root, query, shape) = ProviderModelListing.ListRequest(transport.Protocol, transport.BaseUrl, transport.Google);
        return await ProviderModelListing.FetchAsync(root, transport.Headers, transport.Http, ct, query, shape).ConfigureAwait(false);
    }

    public static async Task VerifyChatAsync(
        string dataDirectory,
        ForgeEditableProvider provider,
        string? draftSecret,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        using var transport = await CreateTransportAsync(dataDirectory, provider, draftSecret, ct).ConfigureAwait(false);
        var preset = ProviderPresets.FindOrDefault(provider.PresetId);
        var model = provider.DefaultModel;
        if (string.IsNullOrWhiteSpace(model))
        {
            model = provider.Models is { Length: > 0 } models ? models[0] : preset.SeedModels.Count > 0 ? preset.SeedModels[0] : string.Empty;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(Loc.Instance["backend.provider.noModelToTest"]);
        }

        var config = new ProviderConfig(
            Id: provider.Id,
            Kind: ProtocolToFactoryKind(transport.Protocol),
            BaseUrl: transport.BaseUrl,
            ApiKey: transport.ApiKey,
            Headers: transport.Headers,
            AuthStyle: ProviderAuthStyle.Default,
            Google: transport.Google);
        var chat = ProviderFactory.Create(config, transport.Http, ProviderOptions.Default);
        var request = new ChatRequest(
            string.Empty,
            [],
            [ChatMessage.User("ping")],
            new ModelSettings(model, ThinkingEffort.Off, MaxOutputTokens: 16, ProviderId: provider.Id));
        await foreach (var _ in chat.StreamAsync(request, ct).ConfigureAwait(false))
        {
            return;
        }
    }

    private static async Task<ProbeTransport> CreateTransportAsync(
        string dataDirectory,
        ForgeEditableProvider provider,
        string? draftSecret,
        CancellationToken ct)
    {
        var handler = ForgeNetworkRuntime.Stack.CreateHandler(new NetworkHandlerOptions
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            var preset = ProviderPresets.FindOrDefault(provider.PresetId);
            var protocol = provider.CoreProtocol;
            if (protocol == ProviderProtocol.Acp || provider.IsAcp)
            {
                throw new InvalidOperationException(Loc.Instance["backend.provider.acpProbeRequired"]);
            }

            var baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl) ? preset.BaseUrl : provider.BaseUrl.Trim();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var authKind = string.IsNullOrWhiteSpace(provider.AuthKind) ? "api-key" : provider.AuthKind.Trim().ToLowerInvariant();
            var secrets = ForgeProviderConfigReader.ReadEncryptedSecrets(dataDirectory);
            string? resolvedKey = null;

            if (string.Equals(authKind, "api-key", StringComparison.Ordinal))
            {
                resolvedKey = draftSecret;
                if (string.IsNullOrWhiteSpace(resolvedKey) && !string.IsNullOrWhiteSpace(provider.ApiKeyEnv))
                {
                    resolvedKey = Environment.GetEnvironmentVariable(provider.ApiKeyEnv);
                }

                if (string.IsNullOrWhiteSpace(resolvedKey) && !string.IsNullOrWhiteSpace(provider.SecretRef) &&
                    secrets.TryGetValue(provider.SecretRef, out var stored))
                {
                    resolvedKey = stored;
                }

                if (string.IsNullOrWhiteSpace(resolvedKey) && secrets.TryGetValue("provider:" + provider.Id, out var fallback))
                {
                    resolvedKey = fallback;
                }

                if (string.IsNullOrWhiteSpace(resolvedKey))
                {
                    throw new InvalidOperationException(Loc.Instance["backend.provider.missingKey"]);
                }

                ApplyApiKeyHeaders(protocol, resolvedKey, headers);
            }
            else
            {
                var (token, accountId) = await ForgeProviderAuthService
                    .ResolveSubscriptionTokenAsync(dataDirectory, authKind, provider.Id, ct)
                    .ConfigureAwait(false);
                resolvedKey = token;
                if (string.Equals(authKind, "github-copilot", StringComparison.Ordinal))
                {
                    var session = await ForgeProviderAuthService
                        .ResolveCopilotSessionAsync(dataDirectory, provider.Id, ct)
                        .ConfigureAwait(false);
                    baseUrl = session.ApiBaseUrl;
                    resolvedKey = session.Token;
                    headers["Authorization"] = "Bearer " + session.Token;
                    headers["Copilot-Integration-Id"] = CopilotAuthentication.IntegrationId;
                    headers["Editor-Version"] = "Forge/1.0";
                    headers["Editor-Plugin-Version"] = "forge/1.0";
                }
                else if (string.Equals(authKind, "chatgpt-subscription", StringComparison.Ordinal))
                {
                    headers["Authorization"] = "Bearer " + token;
                    headers["chatgpt-account-id"] = accountId ?? string.Empty;
                    headers["OpenAI-Beta"] = "responses=experimental";
                    headers["accept"] = "text/event-stream";
                    baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl)
                        ? preset.Subscription?.BaseUrl ?? preset.BaseUrl
                        : provider.BaseUrl.Trim();
                }
                else
                {
                    headers["Authorization"] = "Bearer " + token;
                }
            }

            if (ForgeSettingsStore.TryParseHeaderLines(provider.CustomHeaders, out var customHeaders, out _))
            {
                foreach (var (name, value) in customHeaders)
                {
                    headers[name] = value;
                }
            }

            var isVertex = !string.IsNullOrWhiteSpace(provider.VertexProject) ||
                           !string.IsNullOrWhiteSpace(provider.VertexLocation) ||
                           string.Equals(provider.PresetId, ProviderPresets.VertexId, StringComparison.Ordinal);
            var google = isVertex ? new GoogleWire(provider.VertexProject, provider.VertexLocation) : null;
            return new ProbeTransport
            {
                Http = http,
                Protocol = protocol,
                BaseUrl = baseUrl,
                Headers = headers,
                Google = google,
                ApiKey = resolvedKey,
            };
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    private static void ApplyApiKeyHeaders(ProviderProtocol protocol, string apiKey, Dictionary<string, string> headers)
    {
        if (protocol == ProviderProtocol.Anthropic)
        {
            headers["x-api-key"] = apiKey;
            headers["anthropic-version"] = AnthropicProvider.Version;
        }
        else if (protocol == ProviderProtocol.GoogleGemini)
        {
            headers["x-goog-api-key"] = apiKey;
        }
        else
        {
            headers["Authorization"] = "Bearer " + apiKey;
        }
    }

    private static string ProtocolToFactoryKind(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => ProviderFactory.AnthropicKind,
        ProviderProtocol.OpenAiResponses => ProviderFactory.OpenAiResponsesKind,
        ProviderProtocol.GoogleGemini => ProviderFactory.GoogleGeminiKind,
        _ => ProviderFactory.OpenAiCompatibleKind,
    };

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static IReadOnlyList<string> ReadCachedModels(string dataDirectory, string providerId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return [];
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("version", out var version) ||
                !version.TryGetInt32(out var versionNumber) || versionNumber != 1 ||
                !doc.RootElement.TryGetProperty("providers", out var providers) ||
                providers.ValueKind != JsonValueKind.Object ||
                !providers.TryGetProperty(providerId, out var listElement) ||
                listElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var models = new List<string>();
            foreach (var entry in listElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = ReadString(entry, "id");
                if (!string.IsNullOrWhiteSpace(id) && !models.Contains(id, StringComparer.Ordinal))
                {
                    models.Add(id);
                }
            }

            return models;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void WriteCachedModels(string dataDirectory, string providerId, ProviderModelList list)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                root = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            root["version"] = 1;
            if (root["providers"] is not JsonObject providers)
            {
                providers = new JsonObject();
                root["providers"] = providers;
            }

            var array = new JsonArray();
            foreach (var id in list.Ids)
            {
                var entry = new JsonObject { ["id"] = id };
                if (list.Metadata.TryGetValue(id, out var metadata))
                {
                    if (metadata.ContextWindow is { } context)
                    {
                        entry["context"] = context;
                    }

                    if (metadata.Pricing is { } pricing)
                    {
                        entry["cost"] = new JsonArray(pricing.Input, pricing.Output, pricing.CacheRead, pricing.CacheWrite);
                    }
                }

                array.Add((JsonNode?)entry);
            }

            providers[providerId] = array;
            var bytes = System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            AtomicFile.WriteAllBytes(path, bytes);
            ForgeProviderConfigReader.InvalidateCache();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("providers", "writing provider-models.json failed: " + exception.Message);
        }
    }

    public static Dictionary<string, ModelMetadata> ReadCachedModelMetadata(string dataDirectory, string providerId)
    {
        var result = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return result;
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        if (!File.Exists(path))
        {
            return result;
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("version", out var version) ||
                !version.TryGetInt32(out var versionNumber) || versionNumber != 1 ||
                !doc.RootElement.TryGetProperty("providers", out var providers) ||
                providers.ValueKind != JsonValueKind.Object ||
                !providers.TryGetProperty(providerId, out var listElement) ||
                listElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var entry in listElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = ReadString(entry, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                int? context = entry.TryGetProperty("context", out var contextElement) &&
                               contextElement.ValueKind == JsonValueKind.Number &&
                               contextElement.TryGetInt32(out var contextWindow) && contextWindow > 0
                    ? contextWindow
                    : null;
                ModelPricing? pricing = null;
                if (entry.TryGetProperty("cost", out var costElement) &&
                    costElement.ValueKind == JsonValueKind.Array &&
                    costElement.GetArrayLength() == 4)
                {
                    var values = new double[4];
                    var index = 0;
                    foreach (var value in costElement.EnumerateArray())
                    {
                        values[index++] = value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : 0;
                    }

                    pricing = new ModelPricing(values[0], values[1], values[2], values[3]);
                }

                if (context is not null || pricing is not null)
                {
                    result[id] = new ModelMetadata(context, pricing);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return result;
        }

        return result;
    }

    public static IReadOnlyList<string> EffectiveModels(string dataDirectory, ForgeEditableProvider provider)
    {
        if (provider.IsAcp || string.Equals(provider.Protocol, "acp", StringComparison.OrdinalIgnoreCase))
        {
            var probed = ReadCachedAcpModels(dataDirectory, provider.Id);
            if (probed.Count > 0)
            {
                return probed;
            }
        }
        else
        {
            var cached = ReadCachedModels(dataDirectory, provider.Id);
            if (cached.Count > 0)
            {
                return cached;
            }
        }

        if (provider.Models is { Length: > 0 } models)
        {
            return models;
        }

        return string.IsNullOrWhiteSpace(provider.DefaultModel) ? [] : [provider.DefaultModel];
    }

    public static void WriteCachedAcpSurface(
        string dataDirectory,
        string providerId,
        IReadOnlyList<string> models,
        IReadOnlyList<AcpConfigOption> configOptions)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                root = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            root["version"] = 1;
            if (root["providers"] is not JsonObject)
            {
                root["providers"] = new JsonObject();
            }

            var acp = root["acp"] as JsonObject;
            if (acp is null)
            {
                acp = new JsonObject();
                root["acp"] = acp;
            }

            JsonObject providerObj;
            if (acp[providerId] is JsonObject existingProvider)
            {
                providerObj = existingProvider;
            }
            else
            {
                providerObj = new JsonObject();
                acp[providerId] = providerObj;
            }

            var modelArray = new JsonArray();
            foreach (var model in models)
            {
                if (!string.IsNullOrWhiteSpace(model))
                {
                    modelArray.Add((JsonNode?)model);
                }
            }

            providerObj["models"] = modelArray;

            var thinking = AcpSessionConfig.Find(configOptions, "thought_level");
            var (steps, unmapped) = AcpThinking.Steps(thinking);
            var fallbackSteps = new JsonArray();
            foreach (var step in steps)
            {
                fallbackSteps.Add((JsonNode?)ThinkingToken(step));
            }

            providerObj["fallbackSteps"] = fallbackSteps;
            if (unmapped.Count > 0)
            {
                var fallbackUnmapped = new JsonArray();
                foreach (var value in unmapped)
                {
                    fallbackUnmapped.Add((JsonNode?)value);
                }

                providerObj["fallbackUnmapped"] = fallbackUnmapped;
            }
            else
            {
                providerObj.Remove("fallbackUnmapped");
            }

            var currentModel = AcpSessionConfig.Find(configOptions, "model")?.CurrentValue;
            if (!string.IsNullOrWhiteSpace(currentModel))
            {
                JsonObject thinkingObj;
                if (providerObj["thinking"] is JsonObject existingThinking)
                {
                    thinkingObj = existingThinking;
                }
                else
                {
                    thinkingObj = new JsonObject();
                    providerObj["thinking"] = thinkingObj;
                }

                var modelThinking = new JsonObject();
                var modelSteps = new JsonArray();
                foreach (var step in steps)
                {
                    modelSteps.Add((JsonNode?)ThinkingToken(step));
                }

                modelThinking["steps"] = modelSteps;
                if (unmapped.Count > 0)
                {
                    var modelUnmapped = new JsonArray();
                    foreach (var value in unmapped)
                    {
                        modelUnmapped.Add((JsonNode?)value);
                    }

                    modelThinking["unmapped"] = modelUnmapped;
                }

                thinkingObj[currentModel] = modelThinking;
            }

            if (providerObj["thinking"] is JsonObject currentThinking && currentThinking.Count == 0)
            {
                providerObj.Remove("thinking");
            }

            WriteJsonAtomically(path, root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("providers", "writing ACP surface to provider-models.json failed: " + exception.Message, exception);
        }
    }

    public static void ClearCachedAcpSurface(string dataDirectory, string providerId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject root ||
                root["acp"] is not JsonObject acp ||
                !acp.Remove(providerId))
            {
                return;
            }

            if (acp.Count == 0)
            {
                root.Remove("acp");
            }

            WriteJsonAtomically(path, root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("providers", "removing ACP surface from provider-models.json failed: " + exception.Message, exception);
        }
    }

    public static IReadOnlyList<string> ReadCachedAcpModels(string dataDirectory, string providerId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return [];
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var versionNumber) ||
                versionNumber != 1 ||
                !root.TryGetProperty("acp", out var acp) ||
                acp.ValueKind != JsonValueKind.Object ||
                !acp.TryGetProperty(providerId, out var entry) ||
                entry.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            return ReadStringArray(entry, "models");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<ThinkingEffort> ReadCachedAcpThinkingSteps(
        string dataDirectory,
        string providerId,
        string? modelId)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || string.IsNullOrWhiteSpace(providerId))
        {
            return [ThinkingEffort.Off];
        }

        var path = Path.Combine(dataDirectory, ModelsCacheFileName);
        if (!File.Exists(path))
        {
            return [ThinkingEffort.Off];
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var versionNumber) ||
                versionNumber != 1 ||
                !root.TryGetProperty("acp", out var acp) ||
                acp.ValueKind != JsonValueKind.Object ||
                !acp.TryGetProperty(providerId, out var entry) ||
                entry.ValueKind != JsonValueKind.Object)
            {
                return [ThinkingEffort.Off];
            }

            if (!string.IsNullOrWhiteSpace(modelId) &&
                entry.TryGetProperty("thinking", out var thinking) &&
                thinking.ValueKind == JsonValueKind.Object &&
                thinking.TryGetProperty(modelId, out var modelThinking) &&
                modelThinking.ValueKind == JsonValueKind.Object)
            {
                return ReadThinkingSteps(modelThinking, "steps");
            }

            return ReadThinkingSteps(entry, "fallbackSteps");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [ThinkingEffort.Off];
        }
    }

    private static List<string> ReadStringArray(JsonElement parent, string name)
    {
        var result = new List<string>();
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
            {
                result.Add(text);
            }
        }

        return result;
    }

    private static List<ThinkingEffort> ReadThinkingSteps(JsonElement parent, string name)
    {
        var names = ReadStringArray(parent, name);
        if (names.Count == 0)
        {
            return [ThinkingEffort.Off];
        }

        var result = new List<ThinkingEffort>(names.Count);
        foreach (var item in names)
        {
            if (TryParseThinkingToken(item, out var step) && !result.Contains(step))
            {
                result.Add(step);
            }
        }

        return result.Count > 0 ? result : [ThinkingEffort.Off];
    }

    private static void WriteJsonAtomically(string path, JsonObject root)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        AtomicFile.WriteAllBytes(path, bytes);
        ForgeProviderConfigReader.InvalidateCache();
    }

    private static string ThinkingToken(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "max",
        _ => "off",
    };

    private static bool TryParseThinkingToken(string? text, out ThinkingEffort effort)
    {
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "off":
                effort = ThinkingEffort.Off;
                return true;
            case "minimal":
                effort = ThinkingEffort.Minimal;
                return true;
            case "low":
                effort = ThinkingEffort.Low;
                return true;
            case "medium":
                effort = ThinkingEffort.Medium;
                return true;
            case "high":
                effort = ThinkingEffort.High;
                return true;
            case "xhigh":
                effort = ThinkingEffort.XHigh;
                return true;
            case "max":
                effort = ThinkingEffort.Max;
                return true;
            default:
                effort = ThinkingEffort.Off;
                return false;
        }
    }
}
