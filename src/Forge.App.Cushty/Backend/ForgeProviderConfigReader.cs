using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Providers;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

internal sealed record ForgeConfiguredModel(
    string ProviderId,
    string ProviderLabel,
    string ProviderKind,
    string BaseUrl,
    string ModelId,
    string DisplayName,
    string? ApiKey,
    string? ApiKeyEnv,
    ThinkingEffort DefaultThinking,
    int ContextWindowTokens,
    bool IsConfigured,
    ProviderAuthStyle AuthStyle = ProviderAuthStyle.Default,
    IReadOnlyDictionary<string, string>? Headers = null,
    GoogleWire? Google = null,
    bool IsDefaultProvider = false,
    string? PromptCacheTtl = null,
    string AuthKind = "api-key",
    ForgeAcpRuntimeConfig? Acp = null,
    ProviderOptions? CacheOptions = null)
{
    public bool IsAcp => Acp is not null;
}

/// <summary>The launch configuration of one ACP provider read from <c>settings.json</c> with its secrets resolved.</summary>
internal sealed record ForgeAcpRuntimeConfig(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment,
    string? DataDirectory,
    string? AgentId,
    string? AgentVersion);

internal sealed record ForgeProviderLoadResult(
    IReadOnlyList<ForgeConfiguredModel> Models,
    int DefaultModelIndex,
    string StatusSummary);

/// <summary>
/// NativeAOT-safe, read-only reader for FORGE's <c>settings.json</c>, encrypted <c>provider-secrets.json</c>
/// (AES-GCM sidecar matching <c>Forge.App.Services.EncryptedSidecarFile</c>), and <c>provider-models.json</c>.
/// Supports the exact multi-provider <c>providers.items</c> schema (<c>protocol</c>, <c>preset</c>, <c>auth.kind</c>,
/// <c>auth.envVar</c>, <c>auth.secretRef</c>, <c>defaultId</c>, <c>headers</c>, Vertex <c>project</c>/<c>location</c>)
/// as well as the legacy single <c>provider</c> section, without ever mutating user files.
/// </summary>
internal static class ForgeProviderConfigReader
{
    private const string SecretsFileName = "provider-secrets.json";
    private const string KeyFileName = "provider-secrets.key";
    private const string ModelsCacheFileName = "provider-models.json";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int DefaultContextWindowTokens = 200_000;
    private static readonly Dictionary<string, ModelMetadata> NoCachedMetadata = new(StringComparer.OrdinalIgnoreCase);

    public static ForgeProviderLoadResult Load(string settingsPath, string? dataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return new ForgeProviderLoadResult(
                [],
                0,
                Loc.Instance["backend.providerConfig.settingsMissing"]);
        }

        var dir = !string.IsNullOrWhiteSpace(dataDirectory)
            ? dataDirectory
            : Path.GetDirectoryName(settingsPath) ?? string.Empty;

        var secrets = ReadEncryptedSecrets(dir);
        var cachedModelsByProvider = ReadCachedModelLists(dir);
        var modelCatalogView = ReadModelCatalogView(dir);

        try
        {
            using var stream = File.OpenRead(settingsPath);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ForgeProviderLoadResult([], 0, Loc.Instance["backend.providerConfig.rootNotObject"]);
            }

            var defaultContextWindow = ReadContextWindow(root);
            var models = new List<ForgeConfiguredModel>();

            string? defaultProviderId = null;

            if (root.TryGetProperty("providers", out var providersSection) &&
                providersSection.ValueKind == JsonValueKind.Object)
            {
                defaultProviderId = ReadString(providersSection, "defaultId");
                if (providersSection.TryGetProperty("items", out var items) &&
                    items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            ExtractProviderEntry(
                                item,
                                defaultContextWindow,
                                defaultProviderId,
                                dir,
                                modelCatalogView,
                                secrets,
                                cachedModelsByProvider,
                                models);
                        }
                    }
                }
            }

            if (models.Count == 0 &&
                root.TryGetProperty("provider", out var legacy) &&
                legacy.ValueKind == JsonValueKind.Object)
            {
                ExtractProviderEntry(
                    legacy,
                    defaultContextWindow,
                    defaultProviderId: null,
                    dir,
                    modelCatalogView,
                    secrets,
                    cachedModelsByProvider,
                    models);
            }

            if (models.Count == 0)
            {
                return new ForgeProviderLoadResult([], 0, Loc.Instance["backend.providerConfig.noModels"]);
            }

            var readyCount = 0;
            var defaultIndex = -1;
            var firstReadyIndex = -1;
            for (var i = 0; i < models.Count; i++)
            {
                if (models[i].IsConfigured)
                {
                    readyCount++;
                    if (firstReadyIndex < 0)
                    {
                        firstReadyIndex = i;
                    }

                    if (defaultIndex < 0 && models[i].IsDefaultProvider)
                    {
                        defaultIndex = i;
                    }
                }
            }

            if (defaultIndex < 0)
            {
                defaultIndex = firstReadyIndex >= 0 ? firstReadyIndex : 0;
            }

            return new ForgeProviderLoadResult(
                models,
                defaultIndex,
                Loc.Instance.Format("backend.providerConfig.loaded", models.Count, readyCount));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ForgeProviderLoadResult([], 0, Loc.Instance.Format("backend.providerConfig.readFailed", ex.Message));
        }
    }

    public static IChatProvider CreateProvider(ForgeConfiguredModel model, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(httpClient);

        var config = new ProviderConfig(
            Id: model.ProviderId,
            Kind: model.ProviderKind,
            BaseUrl: model.BaseUrl,
            ApiKey: model.ApiKey,
            Headers: model.Headers,
            AuthStyle: model.AuthStyle,
            Google: model.Google);

        return ProviderFactory.Create(config, httpClient, model.CacheOptions ?? ProviderOptions.Default);
    }

    private static void ExtractProviderEntry(
        JsonElement entry,
        (int Tokens, int Percent) defaultContextWindow,
        string? defaultProviderId,
        string dataDirectory,
        ModelCatalogView modelCatalogView,
        IReadOnlyDictionary<string, string> secrets,
        IReadOnlyDictionary<string, List<string>> cachedModelsByProvider,
        List<ForgeConfiguredModel> sink)
    {
        var presetId = ReadString(entry, "preset");
        var preset = ProviderPresets.FindOrDefault(presetId);

        // Match Forge.App ProviderDefinition.FromDocument: `protocol` is the primary field; `kind` is legacy.
        var rawProtocol = ReadString(entry, "protocol") ?? ReadString(entry, "kind");
        var protocol = ParseProtocol(rawProtocol, preset.Protocol);
        var id = ReadString(entry, "id")
            ?? (string.IsNullOrWhiteSpace(presetId) ? ProtocolToFactoryKind(protocol) : presetId);
        var label = ReadString(entry, "name") ?? ReadString(entry, "label") ?? preset.DisplayName;
        if (protocol == ProviderProtocol.Acp || !string.IsNullOrWhiteSpace(ReadString(entry, "command")))
        {
            ExtractAcpProviderEntry(
                entry,
                id,
                label,
                presetId,
                defaultContextWindow,
                defaultProviderId,
                dataDirectory,
                modelCatalogView,
                secrets,
                cachedModelsByProvider,
                sink);
            return;
        }

        var baseUrl = ReadString(entry, "baseUrl");
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            baseUrl = preset.BaseUrl;
        }

        var thinking = ParseThinking(ReadString(entry, "thinking"));
        var promptCacheTtl = ParsePromptCacheTtl(ReadString(entry, "promptCacheTtl"));
        var sendPromptCacheKey = entry.TryGetProperty("sendPromptCacheKey", out var sendCacheKeyElement)
            && sendCacheKeyElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? sendCacheKeyElement.GetBoolean()
                : (bool?)null;
        var cacheOptions = ProviderOptions.ForPromptCache(protocol, preset.CacheWiring, sendPromptCacheKey);
        var authKind = string.Empty;
        var apiKeyEnv = ReadString(entry, "apiKeyEnv");
        var secretRef = (string?)null;
        var apiKey = ReadString(entry, "apiKey");
        var authStyle = ProviderAuthStyle.Default;

        if (entry.TryGetProperty("auth", out var auth) && auth.ValueKind == JsonValueKind.Object)
        {
            authKind = (ReadString(auth, "kind") ?? string.Empty).ToLowerInvariant();
            if (string.Equals(authKind, "claude-subscription", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            apiKeyEnv ??= ReadString(auth, "envVar") ?? ReadString(auth, "apiKeyEnv") ?? ReadString(auth, "env");
            secretRef = ReadString(auth, "secretRef");
            apiKey ??= ReadString(auth, "apiKey");
        }

        // The environment wins when it holds a value, exactly like the old provider's ResolveApiKey.
        if (string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(apiKeyEnv))
        {
            apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
        }

        // Resolve credential from encrypted sidecar store (API key or OAuth/subscription bundle)
        if (string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(secretRef) &&
            secrets.TryGetValue(secretRef, out var storedSecret))
        {
            apiKey = storedSecret;
        }

        string? subscriptionAccountId = null;
        if (string.IsNullOrWhiteSpace(apiKey) && IsSubscriptionAuthKind(authKind))
        {
            apiKey = TryResolveSubscriptionToken(authKind, id, secrets, out authStyle, out subscriptionAccountId);
            if (preset.Subscription is { } sub)
            {
                if (string.IsNullOrWhiteSpace(ReadString(entry, "baseUrl")))
                {
                    baseUrl = sub.BaseUrl;
                }

                if (string.IsNullOrWhiteSpace(rawProtocol))
                {
                    protocol = sub.Protocol;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(apiKeyEnv))
        {
            apiKeyEnv = preset.EnvironmentVariable;
            if (string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(apiKeyEnv))
            {
                apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
            }
        }

        var headers = ReadHeaders(entry);
        if (string.Equals(authKind, "chatgpt-subscription", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(apiKey))
        {
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers["chatgpt-account-id"] = subscriptionAccountId ?? string.Empty;
            headers["OpenAI-Beta"] = "responses=experimental";
            headers["accept"] = "text/event-stream";
        }

        var project = ReadString(entry, "project");
        var location = ReadString(entry, "location");
        var isVertex = !string.IsNullOrWhiteSpace(project) || !string.IsNullOrWhiteSpace(location) ||
                       string.Equals(presetId, ProviderPresets.VertexId, StringComparison.OrdinalIgnoreCase);
        var googleWire = isVertex ? new GoogleWire(project ?? string.Empty, location ?? string.Empty) : null;

        // Custom headers-only gateways (e.g., local Ollama/vLLM or corporate gateway) can work without an explicit apiKey
        var hasCustomAuthHeader = headers is not null && headers.Count > 0;
        var isLocalEndpoint = IsLocalhostUrl(baseUrl);
        var isConfigured = (!string.IsNullOrWhiteSpace(apiKey) || hasCustomAuthHeader || isLocalEndpoint) &&
                           (!string.IsNullOrWhiteSpace(baseUrl) || isVertex);

        var modelIds = new List<string>();
        if (cachedModelsByProvider.TryGetValue(id, out var cached) && cached.Count > 0)
        {
            for (var i = 0; i < cached.Count; i++)
            {
                modelIds.Add(cached[i]);
            }
        }
        else
        {
            var primaryModel = ReadString(entry, "defaultModel") ?? ReadString(entry, "model");
            if (!string.IsNullOrWhiteSpace(primaryModel))
            {
                modelIds.Add(primaryModel);
            }

            if (entry.TryGetProperty("models", out var modelsArray) && modelsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in modelsArray.EnumerateArray())
                {
                    string? modelId = m.ValueKind switch
                    {
                        JsonValueKind.String => m.GetString(),
                        JsonValueKind.Object => ReadString(m, "id") ?? ReadString(m, "model"),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(modelId) && !modelIds.Contains(modelId, StringComparer.OrdinalIgnoreCase))
                    {
                        modelIds.Add(modelId);
                    }
                }
            }

            if (modelIds.Count == 0 && preset.SeedModels.Count > 0)
            {
                for (var i = 0; i < preset.SeedModels.Count; i++)
                {
                    modelIds.Add(preset.SeedModels[i]);
                }
            }
        }

        var factoryKind = ProtocolToFactoryKind(protocol);
        var isDefaultProvider = !string.IsNullOrWhiteSpace(defaultProviderId) &&
                                string.Equals(id, defaultProviderId, StringComparison.OrdinalIgnoreCase);
        var cachedMetadata = ForgeProviderProbe.ReadCachedModelMetadata(dataDirectory, id);

        foreach (var modelId in modelIds)
        {
            sink.Add(new ForgeConfiguredModel(
                ProviderId: id,
                ProviderLabel: label,
                ProviderKind: factoryKind,
                BaseUrl: baseUrl,
                ModelId: modelId,
                DisplayName: modelId,
                ApiKey: apiKey,
                ApiKeyEnv: apiKeyEnv,
                DefaultThinking: thinking,
                ContextWindowTokens: ResolveContextWindowTokens(
                    entry,
                    presetId,
                    id,
                    label,
                    modelId,
                    defaultContextWindow,
                    modelCatalogView,
                    cachedMetadata),
                IsConfigured: isConfigured,
                AuthStyle: authStyle,
                Headers: headers,
                Google: googleWire,
                IsDefaultProvider: isDefaultProvider,
                PromptCacheTtl: promptCacheTtl,
                AuthKind: string.IsNullOrWhiteSpace(authKind) ? "api-key" : authKind,
                CacheOptions: cacheOptions));
        }
    }

    private static void ExtractAcpProviderEntry(
        JsonElement entry,
        string id,
        string label,
        string? presetId,
        (int Tokens, int Percent) defaultContextWindow,
        string? defaultProviderId,
        string dataDirectory,
        ModelCatalogView modelCatalogView,
        IReadOnlyDictionary<string, string> secrets,
        IReadOnlyDictionary<string, List<string>> cachedModelsByProvider,
        List<ForgeConfiguredModel> sink)
    {
        var command = ReadString(entry, "command") ?? string.Empty;
        var arguments = new List<string>();
        if (entry.TryGetProperty("arguments", out var argsElement) && argsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var argument in argsElement.EnumerateArray())
            {
                if (argument.ValueKind == JsonValueKind.String && argument.GetString() is { } text)
                {
                    arguments.Add(text);
                }
            }
        }

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (entry.TryGetProperty("environment", out var envElement) && envElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in envElement.EnumerateObject())
            {
                environment[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : null;
            }
        }

        var resolvedEnvironment = AcpEnvironment.Resolve(
            environment,
            id,
            reference => secrets.TryGetValue(reference, out var secret) ? secret : null);
        var acp = new ForgeAcpRuntimeConfig(
            command,
            arguments,
            resolvedEnvironment,
            ReadString(entry, "dataDir"),
            ReadString(entry, "agent"),
            ReadString(entry, "agentVersion"));

        var modelIds = new List<string>();
        if (cachedModelsByProvider.TryGetValue(id, out var cached) && cached.Count > 0)
        {
            modelIds.AddRange(cached);
        }
        else
        {
            var primaryModel = ReadString(entry, "defaultModel") ?? ReadString(entry, "model");
            if (!string.IsNullOrWhiteSpace(primaryModel))
            {
                modelIds.Add(primaryModel);
            }

            if (entry.TryGetProperty("models", out var modelsArray) && modelsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in modelsArray.EnumerateArray())
                {
                    string? modelId = model.ValueKind switch
                    {
                        JsonValueKind.String => model.GetString(),
                        JsonValueKind.Object => ReadString(model, "id") ?? ReadString(model, "model"),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(modelId) && !modelIds.Contains(modelId, StringComparer.OrdinalIgnoreCase))
                    {
                        modelIds.Add(modelId);
                    }
                }
            }
        }

        if (modelIds.Count == 0)
        {
            return;
        }

        var thinking = ParseThinking(ReadString(entry, "thinking"));
        var isConfigured = !string.IsNullOrWhiteSpace(command);
        var isDefaultProvider = !string.IsNullOrWhiteSpace(defaultProviderId) &&
                                string.Equals(id, defaultProviderId, StringComparison.OrdinalIgnoreCase);
        foreach (var modelId in modelIds)
        {
            sink.Add(new ForgeConfiguredModel(
                ProviderId: id,
                ProviderLabel: label,
                ProviderKind: ProviderFactory.AcpKind,
                BaseUrl: string.Empty,
                ModelId: modelId,
                DisplayName: modelId,
                ApiKey: null,
                ApiKeyEnv: null,
                DefaultThinking: thinking,
                ContextWindowTokens: ResolveContextWindowTokens(
                    entry,
                    presetId,
                    id,
                    label,
                    modelId,
                    defaultContextWindow,
                    modelCatalogView,
                    NoCachedMetadata),
                IsConfigured: isConfigured,
                AuthStyle: ProviderAuthStyle.Default,
                Headers: null,
                Google: null,
                IsDefaultProvider: isDefaultProvider,
                PromptCacheTtl: null,
                AuthKind: "none",
                Acp: acp));
        }
    }

    internal static Dictionary<string, string> ReadEncryptedSecrets(string dataDirectory)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return result;
        }

        var secretsPath = Path.Combine(dataDirectory, SecretsFileName);
        var keyPath = Path.Combine(dataDirectory, KeyFileName);
        if (!File.Exists(secretsPath) || !File.Exists(keyPath))
        {
            return result;
        }

        byte[]? key = null;
        try
        {
            key = File.ReadAllBytes(keyPath);
            if (key.Length != KeyLength)
            {
                return result;
            }

            using var stream = File.OpenRead(secretsPath);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            using var aes = new AesGcm(key, TagLength);
            foreach (var prop in entries.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var nonceB64 = ReadString(prop.Value, "nonce");
                var tagB64 = ReadString(prop.Value, "tag");
                var dataB64 = ReadString(prop.Value, "data");
                if (nonceB64 is null || tagB64 is null || dataB64 is null)
                {
                    continue;
                }

                byte[]? plaintext = null;
                try
                {
                    var nonce = Convert.FromBase64String(nonceB64);
                    var tag = Convert.FromBase64String(tagB64);
                    var ciphertext = Convert.FromBase64String(dataB64);
                    if (nonce.Length != NonceLength || tag.Length != TagLength)
                    {
                        continue;
                    }

                    plaintext = new byte[ciphertext.Length];
                    aes.Decrypt(nonce, ciphertext, tag, plaintext);
                    var secret = Encoding.UTF8.GetString(plaintext);
                    if (secret.Length > 0)
                    {
                        result[prop.Name] = secret;
                    }
                }
                catch (Exception ex) when (ex is FormatException or CryptographicException)
                {
                    // Skip a single corrupted/undecryptable entry without dropping valid entries.
                    ForgeLog.Warn("providers", $"provider secret '{prop.Name}' could not be decrypted: {ex.Message}");
                }
                finally
                {
                    if (plaintext is not null)
                    {
                        CryptographicOperations.ZeroMemory(plaintext);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            // Never crash startup on unreadable sidecar secrets; fall back to env vars.
            ForgeLog.Warn("providers", "reading provider-secrets.json failed; falling back to environment variables: " + ex.Message, ex);
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        return result;
    }

    private static Dictionary<string, List<string>> ReadCachedModelLists(string dataDirectory)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dataDirectory))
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
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var versionNumber) ||
                versionNumber != 1)
            {
                return result;
            }

            if (root.TryGetProperty("providers", out var providers) && providers.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in providers.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var list = new List<string>();
                    foreach (var m in prop.Value.EnumerateArray())
                    {
                        var id = m.ValueKind == JsonValueKind.Object ? ReadString(m, "id") : null;
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            list.Add(id.Trim());
                        }
                    }

                    if (list.Count > 0)
                    {
                        result[prop.Name] = list;
                    }
                }
            }

            if (root.TryGetProperty("acp", out var acp) && acp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in acp.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object ||
                        !prop.Value.TryGetProperty("models", out var models) ||
                        models.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var list = new List<string>();
                    foreach (var model in models.EnumerateArray())
                    {
                        var id = model.ValueKind == JsonValueKind.String
                            ? model.GetString()
                            : model.ValueKind == JsonValueKind.Object ? ReadString(model, "id") : null;
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            list.Add(id.Trim());
                        }
                    }

                    if (list.Count > 0)
                    {
                        result[prop.Name] = list;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("providers", "reading provider-models.json failed: " + ex.Message, ex);
        }

        return result;
    }

    private static bool IsSubscriptionAuthKind(string authKind) => authKind is
        "github-copilot" or "kimi-code" or "xai-subscription" or "meta-subscription" or "chatgpt-subscription";

    private static string? TryResolveSubscriptionToken(
        string authKind,
        string providerId,
        IReadOnlyDictionary<string, string> secrets,
        out ProviderAuthStyle authStyle,
        out string? accountId)
    {
        authStyle = ProviderAuthStyle.BearerOnly;
        accountId = null;
        var prefix = authKind switch
        {
            "github-copilot" => "copilot:",
            "kimi-code" => "kimi:",
            "xai-subscription" => "xai:",
            "meta-subscription" => "meta:",
            "chatgpt-subscription" => "chatgpt:",
            _ => null,
        };
        if (prefix is null || !secrets.TryGetValue(prefix + providerId, out var raw))
        {
            return null;
        }

        if (raw.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                accountId = ReadString(doc.RootElement, "accountId");
                return ReadString(doc.RootElement, "accessToken")
                    ?? ReadString(doc.RootElement, "apiKey")
                    ?? ReadString(doc.RootElement, "token");
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return raw;
    }

    private static Dictionary<string, string>? ReadHeaders(JsonElement entry)
    {
        if (!entry.TryGetProperty("headers", out var headersObj) || headersObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string>? map = null;
        foreach (var prop in headersObj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var val = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    map ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    map[prop.Name.Trim()] = val.Trim();
                }
            }
        }

        return map;
    }

    private static ProviderProtocol ParseProtocol(string? raw, ProviderProtocol fallback) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            ProviderFactory.AnthropicKind => ProviderProtocol.Anthropic,
            ProviderFactory.OpenAiResponsesKind => ProviderProtocol.OpenAiResponses,
            ProviderFactory.GoogleGeminiKind => ProviderProtocol.GoogleGemini,
            ProviderFactory.AcpKind => ProviderProtocol.Acp,
            ProviderFactory.OpenAiCompatibleKind or "openai" => ProviderProtocol.OpenAiCompatible,
            _ => fallback,
        };

    private static string ProtocolToFactoryKind(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.Anthropic => ProviderFactory.AnthropicKind,
        ProviderProtocol.OpenAiResponses => ProviderFactory.OpenAiResponsesKind,
        ProviderProtocol.GoogleGemini => ProviderFactory.GoogleGeminiKind,
        ProviderProtocol.Acp => ProviderFactory.AcpKind,
        _ => ProviderFactory.OpenAiCompatibleKind,
    };

    private static bool IsLocalhostUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static (int Tokens, int Percent) ReadContextWindow(JsonElement root)
    {
        if (root.TryGetProperty("modelCatalog", out var cat) &&
            cat.ValueKind == JsonValueKind.Object &&
            cat.TryGetProperty("defaultContextWindow", out var cw))
        {
            if (cw.ValueKind == JsonValueKind.Number && cw.TryGetInt32(out var count) && count > 0)
            {
                return (count, 0);
            }

            if (cw.ValueKind == JsonValueKind.String &&
                ForgeSettingsStore.TryParseContextWindowDefaultText(cw.GetString(), out var tokens, out var percent))
            {
                return (tokens, percent);
            }
        }

        return (0, 0);
    }

    private static int ResolveContextWindowTokens(
        JsonElement entry,
        string? presetId,
        string providerId,
        string providerLabel,
        string modelId,
        (int Tokens, int Percent) global,
        ModelCatalogView modelCatalogView,
        IReadOnlyDictionary<string, ModelMetadata> cachedMetadata)
    {
        var overrideWindow = ReadModelContextWindowOverride(entry, modelId);
        cachedMetadata.TryGetValue(modelId, out var reported);
        var overrideMetadata = overrideWindow is > 0 ? new ModelMetadata(overrideWindow, null) : null;
        var resolved = ModelMetadataResolver.Resolve(
            modelId,
            modelCatalogView.Lookup(presetId, providerId, providerLabel, modelId),
            reported,
            overrideMetadata);
        var baseWindow = resolved.ContextWindow is > 0 ? resolved.ContextWindow : (int?)null;

        if (global.Tokens > 0)
        {
            // Old ProviderCatalog.WithGlobalWindow: an absolute global count sits above catalog/provider values but below a
            // per-model override that names its own window.
            return overrideWindow ?? global.Tokens;
        }

        if (global.Percent > 0 && baseWindow is { } window)
        {
            var scaled = (long)window * global.Percent / 100;
            return scaled < 1 ? 1 : (int)Math.Min(scaled, int.MaxValue);
        }

        return baseWindow ?? DefaultContextWindowTokens;
    }

    private static int? ReadModelContextWindowOverride(JsonElement entry, string modelId)
    {
        if (!entry.TryGetProperty("modelMeta", out var meta) || meta.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var target = modelId.Trim();
        foreach (var prop in meta.EnumerateObject())
        {
            if (!string.Equals(prop.Name.Trim(), target, StringComparison.Ordinal) ||
                prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (prop.Value.TryGetProperty("contextWindow", out var cw) &&
                cw.ValueKind == JsonValueKind.Number &&
                cw.TryGetInt32(out var window) &&
                window > 0)
            {
                return window;
            }
        }

        return null;
    }

    private static ModelCatalogView ReadModelCatalogView(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return ModelCatalogView.Empty;
        }

        var path = Path.Combine(dataDirectory, "model-catalog.json");
        if (!File.Exists(path))
        {
            return ModelCatalogView.Empty;
        }

        try
        {
            return ModelCatalogJson.TryRead(File.ReadAllBytes(path), out var snapshot, out _) && snapshot is not null
                ? ModelCatalogView.Create(snapshot)
                : ModelCatalogView.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("providers", "reading model-catalog.json failed: " + ex.Message, ex);
            return ModelCatalogView.Empty;
        }
    }

    private static string? ParsePromptCacheTtl(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "5m" => "5m",
        "1h" => "1h",
        "auto" => "auto",
        _ => null,
    };

    private static ThinkingEffort ParseThinking(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "minimal" => ThinkingEffort.Minimal,
        "low" => ThinkingEffort.Low,
        "medium" => ThinkingEffort.Medium,
        "high" => ThinkingEffort.High,
        "xhigh" => ThinkingEffort.XHigh,
        "max" => ThinkingEffort.Max,
        _ => ThinkingEffort.Off,
    };

    public static Forge.App.Cushty.Speech.ForgeSpeechConfigResult LoadSpeechConfig(string settingsPath, string? dataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return new Forge.App.Cushty.Speech.ForgeSpeechConfigResult(null, null, Loc.Instance["backend.speech.notConfigured"]);
        }

        var dir = !string.IsNullOrWhiteSpace(dataDirectory)
            ? dataDirectory
            : Path.GetDirectoryName(settingsPath) ?? string.Empty;

        try
        {
            using var stream = File.OpenRead(settingsPath);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("speech", out var section) ||
                section.ValueKind != JsonValueKind.Object)
            {
                return new Forge.App.Cushty.Speech.ForgeSpeechConfigResult(null, null, Loc.Instance["backend.speech.notConfigured"]);
            }

            var protocolText = ReadString(section, "protocol")?.ToLowerInvariant();
            Forge.Core.Speech.SpeechProtocol? protocol = protocolText switch
            {
                "openai-transcriptions" => Forge.Core.Speech.SpeechProtocol.OpenAiTranscriptions,
                "openai-chat-audio" => Forge.Core.Speech.SpeechProtocol.OpenAiChatAudio,
                _ => null,
            };
            if (protocol is null)
            {
                return new Forge.App.Cushty.Speech.ForgeSpeechConfigResult(null, null, Loc.Instance.Format("backend.speech.unsupportedProtocol", protocolText ?? Loc.Instance["backend.speech.notSet"]));
            }

            var baseUrl = ReadString(section, "baseUrl");
            var model = ReadString(section, "model");
            var language = ReadString(section, "language");
            var microphone = ReadString(section, "microphoneDevice");

            var secrets = ReadEncryptedSecrets(dir);
            secrets.TryGetValue("speech", out var apiKey);

            var isLocalEndpoint = IsLocalhostUrl(baseUrl);
            if (string.IsNullOrWhiteSpace(baseUrl) ||
                string.IsNullOrWhiteSpace(model) ||
                (!isLocalEndpoint && string.IsNullOrWhiteSpace(apiKey)))
            {
                return new Forge.App.Cushty.Speech.ForgeSpeechConfigResult(null, microphone, Loc.Instance["backend.speech.incomplete"]);
            }

            return new Forge.App.Cushty.Speech.ForgeSpeechConfigResult(
                new Forge.Core.Speech.SpeechProviderConfig(protocol.Value, baseUrl, apiKey ?? string.Empty, model, language),
                microphone,
                null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Forge.App.Cushty.Speech.ForgeSpeechConfigResult(null, null, Loc.Instance.Format("backend.speech.readFailed", ex.Message));
        }
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var s = prop.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        return null;
    }
}
