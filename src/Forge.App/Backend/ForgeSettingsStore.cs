using Forge.App.Localization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.Core.Providers;
using Forge.IO;
using Forge.Logging;

namespace Forge.App.Backend;

/// <summary>
/// The handful of preferences a cold start reads before anything else is loaded. <paramref name="ThemeMode"/> is the
/// stored theme choice — 0 light, 1 dark, 2 follow the system — so starting up can resolve "system" against the OS
/// instead of silently falling back to light.
/// </summary>
internal sealed record ForgeAppPreferences(int? ThemeMode, string? DefaultProviderId);

internal sealed record ForgeModelMetaOverride(
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    bool? SystemUpdates = null,
    double? Input = null,
    double? Output = null,
    double? CacheRead = null,
    double? CacheWrite = null,
    bool? CompactionNative = null)
{
    public bool IsEmpty =>
        ContextWindow is null && MaxOutputTokens is null && SystemUpdates is null &&
        Input is null && Output is null && CacheRead is null && CacheWrite is null && CompactionNative is null;
}

internal sealed record ForgeWorkbenchSettings(string? VerificationPolicy);

internal sealed record ForgeEditableProvider(
    string Id,
    string Name,
    string Protocol,
    string BaseUrl,
    string DefaultModel,
    string Thinking,
    string? SecretRef,
    bool HasStoredSecret,
    string? ApiKeyEnv,
    bool IsDefault,
    string CacheTtl = "auto",
    int? MaxOutputTokens = null,
    string CustomHeaders = "",
    bool IsAcp = false,
    string AcpCommand = "",
    string AcpArgs = "",
    string VertexProject = "",
    string VertexLocation = "",
    string PresetId = "",
    string AuthKind = "api-key",
    bool SendPromptCacheKey = true,
    bool NativeCompaction = false,
    string AcpEnvironment = "",
    string AcpDataDir = "",
    string AcpAgent = "",
    string AcpAgentVersion = "",
    string[]? Models = null,
    Dictionary<string, ForgeModelMetaOverride>? ModelMeta = null)
{
    public string SummaryLine { get; } = IsAcp
        ? "ACP · " + (string.IsNullOrWhiteSpace(AcpCommand) ? Id : AcpCommand)
        : string.IsNullOrWhiteSpace(DefaultModel)
            ? Protocol
            : Protocol + " · " + DefaultModel;

    public ProviderProtocol CoreProtocol => Protocol switch
    {
        "anthropic" => ProviderProtocol.Anthropic,
        "openai-responses" => ProviderProtocol.OpenAiResponses,
        "google-gemini" => ProviderProtocol.GoogleGemini,
        "acp" => ProviderProtocol.Acp,
        _ => ProviderProtocol.OpenAiCompatible,
    };
}

/// <summary>
/// NativeAOT-safe reader/writer for FORGE's <c>settings.json</c> and AES-GCM encrypted
/// <c>provider-secrets.json</c> + <c>provider-secrets.key</c> sidecar files.
/// Strictly aligned 1:1 with <c>Forge.App</c>'s top-level JSON sections (<c>preferences</c>,
/// <c>providers</c>, <c>modelCatalog</c>, <c>agents</c>, <c>compaction</c>, <c>speech</c>,
/// <c>verification</c>, <c>web</c>, <c>network</c>) while preserving all unrelated sections.
/// </summary>
internal static partial class ForgeSettingsStore
{
    private const string SecretsFileName = "provider-secrets.json";
    private const string KeyFileName = "provider-secrets.key";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private static readonly Lock SettingsIoLock = new();
    private static readonly JsonWriterOptions IndentedWriterOptions = new() { Indented = true };

    /// <summary>
    /// The editor column rulers as the editor reads them: whole numbers from 1 to 400, ordered and without duplicates.
    /// </summary>
    public static int[] ParseEditorColumnRulers(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        var columns = new List<int>(4);
        foreach (var part in value.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var column) || column < 1 || column > 400 || columns.Contains(column))
            {
                continue;
            }

            columns.Add(column);
        }

        columns.Sort();
        return [.. columns];
    }

    /// <summary>The column rulers written back the way the editor reads them, so a kept value shows its real form.</summary>
    public static string FormatEditorColumnRulers(IEnumerable<int> columns) => string.Join(",", columns);

    public static ForgeAppPreferences LoadPreferences(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return new ForgeAppPreferences(ThemeMode: null, DefaultProviderId: null);
        }

        try
        {
            using var stream = File.OpenRead(settingsPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ForgeAppPreferences(null, null);
            }

            int? themeMode = null;
            if (root.TryGetProperty("preferences", out var prefs) &&
                prefs.ValueKind == JsonValueKind.Object &&
                prefs.TryGetProperty("theme", out var prefThemeEl) &&
                prefThemeEl.ValueKind == JsonValueKind.String)
            {
                themeMode = ParseThemeMode(prefThemeEl.GetString());
            }
            else if (root.TryGetProperty("appearance", out var appearance) &&
                     appearance.ValueKind == JsonValueKind.Object &&
                     appearance.TryGetProperty("theme", out var themeEl) &&
                     themeEl.ValueKind == JsonValueKind.String)
            {
                themeMode = ParseThemeMode(themeEl.GetString());
            }

            string? defaultProviderId = null;
            if (root.TryGetProperty("providers", out var providers) &&
                providers.ValueKind == JsonValueKind.Object &&
                providers.TryGetProperty("defaultId", out var defEl) &&
                defEl.ValueKind == JsonValueKind.String)
            {
                defaultProviderId = defEl.GetString()?.Trim();
            }

            return new ForgeAppPreferences(themeMode, defaultProviderId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ForgeAppPreferences(null, null);
        }
    }

    /// <summary>The stored theme choice in the index form <see cref="ForgeTheme.ResolveIsDark"/> takes.</summary>
    internal static int? ParseThemeMode(string? themeStr) => themeStr?.Trim().ToLowerInvariant() switch
    {
        "light" => 0,
        "dark" => 1,
        "system" => 2,
        _ => null,
    };

    public static (bool Ok, string Message) SaveThemePreference(string settingsPath, bool isDark) =>
        SaveThemeModePreference(settingsPath, isDark ? "dark" : "light");

    public static (bool Ok, string Message) SaveThemeModePreference(string settingsPath, string themeToken)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            return (false, Loc.Instance["backend.settings.pathMissing"]);
        }

        var normalized = themeToken?.Trim().ToLowerInvariant() switch
        {
            "light" => "light",
            "dark" => "dark",
            _ => "system",
        };

        try
        {
            lock (SettingsIoLock)
            {
                var root = LoadPreferencesRootObject(settingsPath);
                var prefs = GetOrCreateObject(root, "preferences");
                prefs["theme"] = normalized;
                WriteRootObject(settingsPath, root);
            }

            return (true, normalized switch
            {
                "dark" => Loc.Instance["backend.settings.themeSavedDark"],
                "light" => Loc.Instance["backend.settings.themeSavedLight"],
                _ => Loc.Instance["backend.settings.themeSavedSystem"],
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, Loc.Instance.Format("backend.settings.saveThemeFailed", ex.Message));
        }
    }

    private static int ReadInt(JsonElement obj, string name, int fallback) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
            ? v
            : fallback;

    private static double ReadDouble(JsonElement obj, string name, double fallback) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) && !double.IsNaN(v)
            ? v
            : fallback;

    private static bool ReadBool(JsonElement obj, string name, bool fallback) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static string[] ReadStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var count = el.GetArrayLength();
        if (count == 0)
        {
            return [];
        }

        var list = new List<string>(count);
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
            {
                list.Add(s.Trim());
            }
        }

        return [.. list];
    }

    private static readonly HashSet<string> SubscriptionAuthKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "github-copilot", "kimi-code", "xai-subscription", "meta-subscription", "chatgpt-subscription",
    };

    private static string CanonicalProtocolToken(string? raw, ProviderProtocol fallback)
    {
        var token = (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "openai-compatible" or "openai-completions" or "openai" => "openai-compatible",
            "anthropic" or "anthropic-messages" => "anthropic",
            "openai-responses" => "openai-responses",
            "google-gemini" or "gemini" => "google-gemini",
            "acp" => "acp",
            _ => null,
        };

        return token ?? fallback switch
        {
            ProviderProtocol.Anthropic => "anthropic",
            ProviderProtocol.OpenAiResponses => "openai-responses",
            ProviderProtocol.GoogleGemini => "google-gemini",
            ProviderProtocol.Acp => "acp",
            _ => "openai-compatible",
        };
    }

    public static List<ForgeEditableProvider> ListEditableProviders(string settingsPath, string dataDirectory)
    {
        var list = new List<ForgeEditableProvider>();
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return list;
        }

        var existingSecretRefs = ReadSecretRefKeys(dataDirectory);

        try
        {
            using var stream = File.OpenRead(settingsPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("providers", out var providersEl) ||
                providersEl.ValueKind != JsonValueKind.Object)
            {
                return list;
            }

            var defaultId = ReadString(providersEl, "defaultId");
            if (!providersEl.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var entry in itemsEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var presetId = ReadString(entry, "preset") ?? string.Empty;
                var preset = ProviderPresets.FindOrDefault(presetId);
                var id = ReadString(entry, "id") ?? (string.IsNullOrWhiteSpace(presetId) ? string.Empty : presetId);
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string authKind = "api-key";
                string? secretRef = null;
                string? apiKeyEnv = ReadString(entry, "apiKeyEnv");
                if (entry.TryGetProperty("auth", out var auth) && auth.ValueKind == JsonValueKind.Object)
                {
                    authKind = (ReadString(auth, "kind") ?? "api-key").ToLowerInvariant();
                    secretRef = ReadString(auth, "secretRef");
                    apiKeyEnv ??= ReadString(auth, "envVar") ?? ReadString(auth, "apiKeyEnv") ?? ReadString(auth, "env");
                }

                if (string.Equals(authKind, "claude-subscription", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawProtocol = ReadString(entry, "protocol") ?? ReadString(entry, "kind");
                var protocol = CanonicalProtocolToken(rawProtocol, preset.Protocol);
                var isAcp = string.Equals(protocol, "acp", StringComparison.Ordinal) ||
                            !string.IsNullOrWhiteSpace(ReadString(entry, "command"));
                if (isAcp)
                {
                    protocol = "acp";
                }

                var name = ReadString(entry, "name") ?? ReadString(entry, "label") ?? preset.DisplayName;
                var baseUrl = ReadString(entry, "baseUrl") ?? preset.BaseUrl;
                var defaultModel = ReadString(entry, "defaultModel") ?? ReadString(entry, "model") ?? string.Empty;
                var thinking = ReadString(entry, "thinking") ?? "off";

                var models = new List<string>();
                if (entry.TryGetProperty("models", out var modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in modelsEl.EnumerateArray())
                    {
                        if (m.ValueKind == JsonValueKind.String && m.GetString()?.Trim() is { Length: > 0 } modelId &&
                            !models.Contains(modelId, StringComparer.Ordinal))
                        {
                            models.Add(modelId);
                        }
                    }
                }

                if (models.Count == 0 && !isAcp)
                {
                    models.AddRange(preset.SeedModels);
                }

                if (defaultModel.Length > 0 && !models.Contains(defaultModel, StringComparer.Ordinal))
                {
                    models.Insert(0, defaultModel);
                }

                if (defaultModel.Length == 0 && models.Count > 0)
                {
                    defaultModel = models[0];
                }

                var hasSecret = (!string.IsNullOrWhiteSpace(secretRef) && existingSecretRefs.Contains(secretRef)) ||
                                !string.IsNullOrWhiteSpace(ReadString(entry, "apiKey"));
                if (!hasSecret && SubscriptionAuthKinds.Contains(authKind))
                {
                    var prefix = authKind switch
                    {
                        "github-copilot" => "copilot:",
                        "kimi-code" => "kimi:",
                        "xai-subscription" => "xai:",
                        "meta-subscription" => "meta:",
                        "chatgpt-subscription" => "chatgpt:",
                        _ => string.Empty,
                    };
                    if (prefix.Length > 0 && existingSecretRefs.Contains(prefix + id))
                    {
                        hasSecret = true;
                    }
                }

                var isDefault = !string.IsNullOrWhiteSpace(defaultId) &&
                                string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (entry.TryGetProperty("headers", out var headersEl) && headersEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in headersEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prop.Name))
                        {
                            headers[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        }
                    }
                }

                var acpArgs = new List<string>();
                if (entry.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var arg in argsEl.EnumerateArray())
                    {
                        if (arg.ValueKind == JsonValueKind.String && arg.GetString() is { } text)
                        {
                            acpArgs.Add(text);
                        }
                    }
                }

                var acpEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                if (entry.TryGetProperty("environment", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in envEl.EnumerateObject())
                    {
                        acpEnv[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? string.Empty : string.Empty;
                    }
                }

                var ttl = (ReadString(entry, "promptCacheTtl") ?? string.Empty).ToLowerInvariant() switch
                {
                    "5m" => "5m",
                    "1h" => "1h",
                    _ => "auto",
                };

                var maxOut = entry.TryGetProperty("maxOutputTokens", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number &&
                             maxEl.TryGetInt32(out var maxVal) && maxVal > 0
                    ? (int?)maxVal
                    : null;

                var sendCacheKey = !(entry.TryGetProperty("sendPromptCacheKey", out var sendEl) &&
                                     sendEl.ValueKind == JsonValueKind.False);

                var nativeCompaction = entry.TryGetProperty("compaction", out var compEl) &&
                                       compEl.ValueKind == JsonValueKind.Object &&
                                       string.Equals(ReadString(compEl, "type"), "native", StringComparison.OrdinalIgnoreCase);

                list.Add(new ForgeEditableProvider(
                    Id: id,
                    Name: name,
                    Protocol: protocol,
                    BaseUrl: baseUrl,
                    DefaultModel: defaultModel,
                    Thinking: thinking,
                    SecretRef: secretRef,
                    HasStoredSecret: hasSecret,
                    ApiKeyEnv: apiKeyEnv,
                    IsDefault: isDefault,
                    CacheTtl: ttl,
                    MaxOutputTokens: maxOut,
                    CustomHeaders: FormatHeaderLines(headers),
                    IsAcp: isAcp,
                    AcpCommand: ReadString(entry, "command") ?? string.Empty,
                    AcpArgs: FormatArgumentLine(acpArgs),
                    VertexProject: ReadString(entry, "project") ?? string.Empty,
                    VertexLocation: ReadString(entry, "location") ?? string.Empty,
                    PresetId: presetId,
                    AuthKind: authKind,
                    SendPromptCacheKey: sendCacheKey,
                    NativeCompaction: nativeCompaction,
                    AcpEnvironment: FormatEnvLines(acpEnv),
                    AcpDataDir: ReadString(entry, "dataDir") ?? string.Empty,
                    AcpAgent: ReadString(entry, "agent") ?? string.Empty,
                    AcpAgentVersion: ReadString(entry, "agentVersion") ?? string.Empty,
                    Models: [.. models],
                    ModelMeta: ParseModelMeta(entry)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("providers", "reading provider definitions failed: " + ex.Message, ex);
        }

        return list;
    }

    public static string? GetProviderSettingsProblem(string settingsPath, string? dataDirectory)
    {
        var secretProblem = GetSecretStoreProblem(dataDirectory);
        if (secretProblem is not null)
        {
            return secretProblem;
        }

        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return Loc.Instance["providers.store.settingsMissing"];
        }

        try
        {
            using var stream = File.OpenRead(settingsPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Loc.Instance["providers.store.sectionMissing"];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return string.Format(Loc.Instance["providers.store.settingsUnreadable"], ex.Message);
        }

        return ListEditableProviders(settingsPath, dataDirectory ?? string.Empty).Count == 0
            ? Loc.Instance["providers.store.sectionMissing"]
            : null;
    }

    private static string? GetSecretStoreProblem(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return null;
        }

        const string unreadable = "provider-secrets.json is unreadable";
        var secretsPath = Path.Combine(dataDirectory, SecretsFileName);
        if (!File.Exists(secretsPath))
        {
            return null;
        }

        byte[]? key = null;
        try
        {
            var keyPath = Path.Combine(dataDirectory, KeyFileName);
            if (File.Exists(keyPath))
            {
                key = File.ReadAllBytes(keyPath);
                if (key.Length != KeyLength)
                {
                    return unreadable;
                }
            }

            using var stream = File.OpenRead(secretsPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return unreadable;
            }

            if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (entries.ValueKind != JsonValueKind.Object)
            {
                return unreadable;
            }

            if (key is null)
            {
                return entries.EnumerateObject().Any() ? unreadable : null;
            }

            using var aes = new AesGcm(key, TagLength);
            foreach (var prop in entries.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    return unreadable;
                }

                if (!TryReadBase64Field(prop.Value, "nonce", out var nonceB64) ||
                    !TryReadBase64Field(prop.Value, "tag", out var tagB64) ||
                    !TryReadBase64Field(prop.Value, "data", out var dataB64))
                {
                    return unreadable;
                }

                if (nonceB64 is null || tagB64 is null || dataB64 is null)
                {
                    continue;
                }

                var nonce = Convert.FromBase64String(nonceB64);
                var tag = Convert.FromBase64String(tagB64);
                var ciphertext = Convert.FromBase64String(dataB64);
                if (nonce.Length != NonceLength || tag.Length != TagLength)
                {
                    return unreadable;
                }

                var plaintext = new byte[ciphertext.Length];
                try
                {
                    aes.Decrypt(nonce, ciphertext, tag, plaintext);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException or ArgumentException)
        {
            return unreadable;
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        return null;
    }

    private static bool TryReadBase64Field(JsonElement obj, string propName, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = el.GetString();
        return true;
    }

    public static List<(string Id, string Name)> ListRemovedProviders(string settingsPath)
    {
        var list = new List<(string Id, string Name)>();
        if (string.IsNullOrWhiteSpace(settingsPath) || !File.Exists(settingsPath))
        {
            return list;
        }

        try
        {
            using var stream = File.OpenRead(settingsPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("providers", out var providers) ||
                providers.ValueKind != JsonValueKind.Object ||
                !providers.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("auth", out var auth) ||
                    auth.ValueKind != JsonValueKind.Object ||
                    !string.Equals(ReadString(auth, "kind"), "claude-subscription", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var id = ReadString(entry, "id") ?? ReadString(entry, "preset") ?? "provider";
                var name = ReadString(entry, "name");
                list.Add((id, string.IsNullOrWhiteSpace(name) ? "Claude subscription" : name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ForgeLog.Warn("providers", "reading removed providers failed: " + ex.Message, ex);
        }

        return list;
    }

    private static Dictionary<string, ForgeModelMetaOverride>? ParseModelMeta(JsonElement entry)
    {
        if (!entry.TryGetProperty("modelMeta", out var metaEl) || metaEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, ForgeModelMetaOverride>? result = null;
        foreach (var prop in metaEl.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(prop.Name))
            {
                continue;
            }

            var obj = prop.Value;
            int? context = obj.TryGetProperty("contextWindow", out var ctxEl) && ctxEl.ValueKind == JsonValueKind.Number &&
                           ctxEl.TryGetInt32(out var ctx) && ctx > 0
                ? ctx
                : null;
            int? maxOutput = obj.TryGetProperty("maxOutputTokens", out var maxEl) && maxEl.ValueKind == JsonValueKind.Number &&
                             maxEl.TryGetInt32(out var max) && max > 0
                ? max
                : null;
            bool? systemUpdates = obj.TryGetProperty("systemUpdates", out var sysEl) &&
                                  sysEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? sysEl.GetBoolean()
                : null;
            double? input = ReadNumber(obj, "input");
            double? output = ReadNumber(obj, "output");
            double? cacheRead = ReadNumber(obj, "cacheRead");
            double? cacheWrite = ReadNumber(obj, "cacheWrite");
            bool? compaction = null;
            if (obj.TryGetProperty("compaction", out var compEl) && compEl.ValueKind == JsonValueKind.Object)
            {
                compaction = ReadString(compEl, "type")?.Trim().ToLowerInvariant() switch
                {
                    "native" => true,
                    "summary" => false,
                    _ => null,
                };
            }

            var entryMeta = new ForgeModelMetaOverride(context, maxOutput, systemUpdates, input, output, cacheRead, cacheWrite, compaction);
            if (entryMeta.IsEmpty)
            {
                continue;
            }

            result ??= new Dictionary<string, ForgeModelMetaOverride>(StringComparer.Ordinal);
            result[prop.Name.Trim()] = entryMeta;
        }

        return result;
    }

    private static double? ReadNumber(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value)
            ? value
            : null;

    private static JsonObject? BuildModelMetaNode(Dictionary<string, ForgeModelMetaOverride>? meta)
    {
        if (meta is null || meta.Count == 0)
        {
            return null;
        }

        var result = new JsonObject();
        foreach (var (modelId, entry) in meta)
        {
            if (string.IsNullOrWhiteSpace(modelId) || entry.IsEmpty)
            {
                continue;
            }

            var obj = new JsonObject();
            if (entry.CompactionNative is { } native)
            {
                obj["compaction"] = new JsonObject { ["type"] = native ? "native" : "summary" };
            }

            if (entry.ContextWindow is > 0)
            {
                obj["contextWindow"] = entry.ContextWindow.Value;
            }

            if (entry.MaxOutputTokens is > 0)
            {
                obj["maxOutputTokens"] = entry.MaxOutputTokens.Value;
            }

            if (entry.SystemUpdates is { } systemUpdates)
            {
                obj["systemUpdates"] = systemUpdates;
            }

            if (entry.Input is { } input)
            {
                obj["input"] = input;
            }

            if (entry.Output is { } output)
            {
                obj["output"] = output;
            }

            if (entry.CacheRead is { } cacheRead)
            {
                obj["cacheRead"] = cacheRead;
            }

            if (entry.CacheWrite is { } cacheWrite)
            {
                obj["cacheWrite"] = cacheWrite;
            }

            result[modelId.Trim()] = obj;
        }

        return result.Count == 0 ? null : result;
    }

    private static string FormatHeaderLines(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var pair in headers)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(pair.Key).Append(": ").Append(pair.Value);
        }

        return sb.ToString();
    }

    private static string FormatArgumentLine(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            var arg = args[i];
            if (arg.Length == 0 || arg.IndexOfAny([' ', '\t', '"', '\'']) < 0)
            {
                sb.Append(arg);
            }
            else
            {
                sb.Append('"').Append(arg.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }
        }

        return sb.ToString();
    }

    private static string FormatEnvLines(IReadOnlyDictionary<string, string> env)
    {
        if (env.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var pair in env)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(pair.Key).Append('=').Append(pair.Value);
        }

        return sb.ToString();
    }

    public static bool TryParseHeaderLines(string? text, out Dictionary<string, string> headers, out int badLine)
    {
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        badLine = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var number = 0;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            number++;
            var line = raw.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var name = colon > 0 ? line[..colon].Trim() : ReadOnlySpan<char>.Empty;
            var value = colon > 0 ? line[(colon + 1)..].Trim() : ReadOnlySpan<char>.Empty;
            if (name.IsEmpty || value.IsEmpty)
            {
                badLine = number;
                headers.Clear();
                return false;
            }

            foreach (var ch in name)
            {
                if (char.IsWhiteSpace(ch))
                {
                    badLine = number;
                    headers.Clear();
                    return false;
                }
            }

            headers[name.ToString()] = value.ToString();
        }

        return true;
    }

    private static List<string> ParseArgumentLine(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var current = new StringBuilder();
        var quoted = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted != '\0')
            {
                if (ch == quoted)
                {
                    quoted = '\0';
                }
                else if (ch == '\\' && quoted == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    current.Append(ch);
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quoted = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static JsonObject ParseEnvLines(string? text)
    {
        var obj = new JsonObject();
        if (string.IsNullOrWhiteSpace(text))
        {
            return obj;
        }

        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = raw[..eq].Trim();
            if (key.Length > 0)
            {
                obj[key] = raw[(eq + 1)..].Trim();
            }
        }

        return obj;
    }

    public static (bool Ok, string Message) SaveProvider(
        string settingsPath,
        string dataDirectory,
        ForgeEditableProvider provider,
        string? newApiKey,
        bool setAsDefault)
    {
        if (string.IsNullOrWhiteSpace(provider.Id))
        {
            return (false, Loc.Instance["backend.settings.providerIdRequired"]);
        }

        var cleanId = provider.Id.Trim();
        var cleanName = string.IsNullOrWhiteSpace(provider.Name) ? cleanId : provider.Name.Trim();
        var protocol = CanonicalProtocolToken(provider.Protocol, ProviderPresets.FindOrDefault(provider.PresetId).Protocol);
        var isAcp = provider.IsAcp || string.Equals(protocol, "acp", StringComparison.Ordinal);
        if (isAcp)
        {
            protocol = "acp";
        }

        var presetId = !string.IsNullOrWhiteSpace(provider.PresetId)
            ? provider.PresetId.Trim()
            : ProviderPresets.Find(provider.Id) is { } match ? match.Id : ProviderPresets.CustomId;
        var cleanBaseUrl = (provider.BaseUrl ?? string.Empty).Trim();
        var cleanModel = (provider.DefaultModel ?? string.Empty).Trim();
        var cleanThinking = string.IsNullOrWhiteSpace(provider.Thinking) ? "off" : provider.Thinking.Trim().ToLowerInvariant();
        var secretRef = string.IsNullOrWhiteSpace(provider.SecretRef) ? "provider:" + cleanId : provider.SecretRef.Trim();
        var authKind = string.IsNullOrWhiteSpace(provider.AuthKind) ? "api-key" : provider.AuthKind.Trim().ToLowerInvariant();
        var subscription = SubscriptionAuthKinds.Contains(authKind);

        try
        {
            Dictionary<string, string> headers = [];
            if (!isAcp && !TryParseHeaderLines(provider.CustomHeaders, out headers, out var badHeaderLine))
            {
                return (false, Loc.Instance.Format("backend.settings.customHeaderInvalid", badHeaderLine.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            var root = LoadOrCreateRootObject(settingsPath);
            var providersObj = GetOrCreateObject(root, "providers");
            if (providersObj["items"] is not JsonArray itemsArr)
            {
                itemsArr = [];
                providersObj["items"] = itemsArr;
            }

            JsonObject? existingObj = null;
            for (var i = 0; i < itemsArr.Count; i++)
            {
                if (itemsArr[i] is JsonObject obj &&
                    string.Equals(obj["id"]?.GetValue<string>(), cleanId, StringComparison.OrdinalIgnoreCase))
                {
                    existingObj = obj;
                    break;
                }
            }

            var oldAcpLaunch = AcpLaunchSignature(existingObj);
            if (existingObj is null)
            {
                existingObj = new JsonObject();
                itemsArr.Add((JsonNode)existingObj);
            }

            providersObj["version"] = 1;
            existingObj["id"] = cleanId;
            existingObj["preset"] = presetId;
            existingObj["name"] = cleanName;
            existingObj["protocol"] = protocol;
            if (cleanBaseUrl.Length > 0)
            {
                existingObj["baseUrl"] = cleanBaseUrl;
            }
            else
            {
                existingObj.Remove("baseUrl");
            }

            SetOrRemoveString(existingObj, "project", provider.VertexProject);
            SetOrRemoveString(existingObj, "location", provider.VertexLocation);

            var models = new List<string>();
            if (provider.Models is { Length: > 0 })
            {
                foreach (var model in provider.Models)
                {
                    if (model?.Trim() is { Length: > 0 } m && !models.Contains(m, StringComparer.Ordinal))
                    {
                        models.Add(m);
                    }
                }
            }
            else if (existingObj["models"] is JsonArray existingModels)
            {
                foreach (var node in existingModels)
                {
                    if (node is JsonValue v && v.TryGetValue<string>(out var m) && !string.IsNullOrWhiteSpace(m) && !models.Contains(m, StringComparer.Ordinal))
                    {
                        models.Add(m);
                    }
                }
            }

            if (cleanModel.Length > 0)
            {
                existingObj["defaultModel"] = cleanModel;
                if (!models.Contains(cleanModel, StringComparer.Ordinal))
                {
                    models.Insert(0, cleanModel);
                }
            }
            else
            {
                existingObj.Remove("defaultModel");
            }

            if (models.Count > 0)
            {
                existingObj["models"] = ToJsonArray([.. models]);
            }

            existingObj["thinking"] = cleanThinking;
            if (provider.MaxOutputTokens is > 0)
            {
                existingObj["maxOutputTokens"] = provider.MaxOutputTokens.Value;
            }
            else
            {
                existingObj.Remove("maxOutputTokens");
            }

            if (provider.SendPromptCacheKey)
            {
                existingObj.Remove("sendPromptCacheKey");
            }
            else
            {
                existingObj["sendPromptCacheKey"] = false;
            }

            if (provider.CacheTtl is "5m" or "1h")
            {
                existingObj["promptCacheTtl"] = provider.CacheTtl;
            }
            else
            {
                existingObj.Remove("promptCacheTtl");
            }

            if (provider.NativeCompaction)
            {
                existingObj["compaction"] = new JsonObject { ["type"] = "native" };
            }
            else
            {
                existingObj.Remove("compaction");
            }

            if (!isAcp && BuildModelMetaNode(provider.ModelMeta) is { } modelMetaNode)
            {
                existingObj["modelMeta"] = modelMetaNode;
            }
            else
            {
                existingObj.Remove("modelMeta");
            }

            // A save rewrites the whole provider list in the old store; entries the app no longer connects are dropped.
            for (var i = itemsArr.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(itemsArr[i], existingObj))
                {
                    continue;
                }

                if (itemsArr[i] is JsonObject candidate &&
                    candidate["auth"] is JsonObject candidateAuth &&
                    string.Equals(candidateAuth["kind"]?.GetValue<string>(), "claude-subscription", StringComparison.OrdinalIgnoreCase))
                {
                    itemsArr.RemoveAt(i);
                }
            }

            root.Remove("claudeWire");

            if (!isAcp && headers.Count > 0)
            {
                var headerObj = new JsonObject();
                foreach (var pair in headers)
                {
                    headerObj[pair.Key] = pair.Value;
                }

                existingObj["headers"] = headerObj;
            }
            else
            {
                existingObj.Remove("headers");
            }

            existingObj.Remove("apiKey");

            if (isAcp)
            {
                var authObj = GetOrCreateObject(existingObj, "auth");
                authObj["kind"] = "none";
                authObj.Remove("secretRef");
                authObj.Remove("envVar");
                SetOrRemoveString(existingObj, "command", provider.AcpCommand);
                var args = ParseArgumentLine(provider.AcpArgs);
                if (args.Count > 0)
                {
                    existingObj["arguments"] = ToJsonArray([.. args]);
                }
                else
                {
                    existingObj.Remove("arguments");
                }

                var envObj = ParseEnvLines(provider.AcpEnvironment);
                if (envObj.Count > 0)
                {
                    existingObj["environment"] = envObj;
                }
                else
                {
                    existingObj.Remove("environment");
                }

                SetOrRemoveString(existingObj, "dataDir", provider.AcpDataDir);
                SetOrRemoveString(existingObj, "agent", provider.AcpAgent);
                SetOrRemoveString(existingObj, "agentVersion", provider.AcpAgentVersion);
            }
            else
            {
                existingObj.Remove("command");
                existingObj.Remove("arguments");
                existingObj.Remove("environment");
                existingObj.Remove("dataDir");
                existingObj.Remove("agent");
                existingObj.Remove("agentVersion");
                var authObj = GetOrCreateObject(existingObj, "auth");
                if (subscription)
                {
                    authObj["kind"] = authKind;
                    authObj.Remove("apiKey");
                }
                else
                {
                    authObj["kind"] = "api-key";
                    authObj["secretRef"] = secretRef;
                    authObj.Remove("apiKey");
                    SetOrRemoveString(authObj, "envVar", provider.ApiKeyEnv);
                    SetOrRemoveString(existingObj, "apiKeyEnv", provider.ApiKeyEnv);
                }
            }

            var currentDefault = providersObj["defaultId"]?.GetValue<string>();
            var hasValidDefault = !string.IsNullOrWhiteSpace(currentDefault) && itemsArr.Any(node =>
                node is JsonObject obj && string.Equals(obj["id"]?.GetValue<string>(), currentDefault, StringComparison.OrdinalIgnoreCase));
            if (setAsDefault || !hasValidDefault)
            {
                providersObj["defaultId"] = cleanId;
            }

            root.Remove("provider");
            WriteRootObject(settingsPath, root);
            var newAcpLaunch = AcpLaunchSignature(existingObj);
            if (oldAcpLaunch is not null && !string.Equals(oldAcpLaunch, newAcpLaunch, StringComparison.Ordinal))
            {
                ForgeProviderProbe.ClearCachedAcpSurface(dataDirectory, cleanId);
            }

            if (!string.IsNullOrWhiteSpace(newApiKey))
            {
                var secretRes = UpsertEncryptedSecret(dataDirectory, secretRef, newApiKey.Trim());
                if (!secretRes.Ok)
                {
                    return secretRes;
                }
            }

            return (true, Loc.Instance.Format("backend.settings.providerSaved", cleanName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            return (false, Loc.Instance.Format("backend.settings.saveProviderFailed", ex.Message));
        }
    }

    public static (bool Ok, string Message) SetDefaultProvider(string settingsPath, string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return (false, Loc.Instance["backend.settings.providerIdRequired"]);
        }

        try
        {
            var root = LoadOrCreateRootObject(settingsPath);
            var providersObj = GetOrCreateObject(root, "providers");
            if (providersObj["items"] is JsonArray itemsArr)
            {
                for (var i = itemsArr.Count - 1; i >= 0; i--)
                {
                    if (itemsArr[i] is JsonObject candidate &&
                        candidate["auth"] is JsonObject candidateAuth &&
                        string.Equals(candidateAuth["kind"]?.GetValue<string>(), "claude-subscription", StringComparison.OrdinalIgnoreCase))
                    {
                        itemsArr.RemoveAt(i);
                    }
                }
            }

            root.Remove("claudeWire");
            providersObj["defaultId"] = providerId.Trim();
            WriteRootObject(settingsPath, root);
            return (true, Loc.Instance.Format("backend.settings.defaultProviderSet", providerId.Trim()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, Loc.Instance.Format("backend.settings.updateDefaultProviderFailed", ex.Message));
        }
    }

    public static (bool Ok, string Message) DeleteProvider(string settingsPath, string dataDirectory, string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return (false, Loc.Instance["backend.settings.providerIdRequired"]);
        }

        try
        {
            var root = LoadOrCreateRootObject(settingsPath);
            if (root["providers"] is not JsonObject providersObj || providersObj["items"] is not JsonArray itemsArr)
            {
                return (false, Loc.Instance["backend.settings.providerListMissing"]);
            }

            string? removedSecretRef = null;
            var removed = false;
            var removedAcp = false;
            for (var i = itemsArr.Count - 1; i >= 0; i--)
            {
                if (itemsArr[i] is JsonObject obj &&
                    string.Equals(obj["id"]?.GetValue<string>(), providerId, StringComparison.OrdinalIgnoreCase))
                {
                    if (obj["auth"] is JsonObject authObj)
                    {
                        removedSecretRef = authObj["secretRef"]?.GetValue<string>();
                    }

                    removedAcp |= AcpLaunchSignature(obj) is not null;
                    itemsArr.RemoveAt(i);
                    removed = true;
                }
            }

            if (!removed)
            {
                return (false, Loc.Instance.Format("backend.settings.providerNotFound", providerId));
            }

            for (var i = itemsArr.Count - 1; i >= 0; i--)
            {
                if (itemsArr[i] is JsonObject candidate &&
                    candidate["auth"] is JsonObject candidateAuth &&
                    string.Equals(candidateAuth["kind"]?.GetValue<string>(), "claude-subscription", StringComparison.OrdinalIgnoreCase))
                {
                    itemsArr.RemoveAt(i);
                }
            }

            root.Remove("claudeWire");
            var currentDefault = providersObj["defaultId"]?.GetValue<string>();
            if (string.Equals(currentDefault, providerId, StringComparison.OrdinalIgnoreCase))
            {
                string? nextDefault = null;
                if (itemsArr.Count > 0 && itemsArr[0] is JsonObject firstObj)
                {
                    nextDefault = firstObj["id"]?.GetValue<string>();
                }

                if (nextDefault is not null)
                {
                    providersObj["defaultId"] = nextDefault;
                }
                else
                {
                    providersObj.Remove("defaultId");
                }
            }

            WriteRootObject(settingsPath, root);
            if (removedAcp)
            {
                ForgeProviderProbe.ClearCachedAcpSurface(dataDirectory, providerId);
            }

            if (!string.IsNullOrWhiteSpace(removedSecretRef))
            {
                RemoveEncryptedSecret(dataDirectory, removedSecretRef);
            }

            return (true, Loc.Instance.Format("backend.settings.providerDeleted", providerId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, Loc.Instance.Format("backend.settings.deleteProviderFailed", ex.Message));
        }
    }

    private static HashSet<string> ReadSecretRefKeys(string dataDirectory)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return keys;
        }

        var secretsPath = Path.Combine(dataDirectory, SecretsFileName);
        if (!File.Exists(secretsPath))
        {
            return keys;
        }

        try
        {
            using var stream = File.OpenRead(secretsPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in entries.EnumerateObject())
                {
                    keys.Add(prop.Name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return keys;
    }

    internal static (bool Ok, string Message) UpsertEncryptedSecret(string dataDirectory, string secretRef, string secretValue)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return (false, Loc.Instance["backend.settings.dataDirEmptySecret"]);
        }

        Directory.CreateDirectory(dataDirectory);
        var secretsPath = Path.Combine(dataDirectory, SecretsFileName);
        var keyPath = Path.Combine(dataDirectory, KeyFileName);

        byte[]? key = null;
        byte[]? plaintext = null;
        try
        {
            key = LoadOrCreateKey(keyPath);

            // Preserve all existing encrypted entries untouched; only replace/add secretRef.
            JsonObject entriesObj;
            if (File.Exists(secretsPath))
            {
                var existingBytes = File.ReadAllBytes(secretsPath);
                if (ParseJsonObject(existingBytes) is not { } rootNode ||
                    rootNode["entries"] is not JsonObject parsedEntries)
                {
                    return (false, Loc.Instance["backend.settings.secretsCorrupt"]);
                }

                entriesObj = parsedEntries;
            }
            else
            {
                entriesObj = new JsonObject();
            }

            var nonce = RandomNumberGenerator.GetBytes(NonceLength);
            plaintext = Encoding.UTF8.GetBytes(secretValue);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagLength];

            using (var aes = new AesGcm(key, TagLength))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag);
            }

            entriesObj[secretRef] = new JsonObject
            {
                ["nonce"] = Convert.ToBase64String(nonce),
                ["tag"] = Convert.ToBase64String(tag),
                ["data"] = Convert.ToBase64String(ciphertext),
            };

            WriteSecretsEnvelope(secretsPath, entriesObj);
            return (true, Loc.Instance["backend.settings.secretSaved"]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException or FormatException)
        {
            return (false, Loc.Instance.Format("backend.settings.writeSecretFailed", ex.Message));
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    internal static void RemoveEncryptedSecret(string dataDirectory, string secretRef)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return;
        }

        var secretsPath = Path.Combine(dataDirectory, SecretsFileName);
        if (!File.Exists(secretsPath))
        {
            return;
        }

        try
        {
            var existingBytes = File.ReadAllBytes(secretsPath);
            if (ParseJsonObject(existingBytes) is { } rootNode &&
                rootNode["entries"] is JsonObject entriesObj &&
                entriesObj.Remove(secretRef))
            {
                WriteSecretsEnvelope(secretsPath, entriesObj);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    private static byte[] LoadOrCreateKey(string keyPath)
    {
        if (File.Exists(keyPath))
        {
            var existing = File.ReadAllBytes(keyPath);
            if (existing.Length != KeyLength)
            {
                CryptographicOperations.ZeroMemory(existing);
                throw new FormatException(Path.GetFileName(keyPath) + " must be 32 bytes.");
            }

            return existing;
        }

        var created = RandomNumberGenerator.GetBytes(KeyLength);
        AtomicFile.WriteAllBytes(keyPath, created);
        RestrictToOwner(keyPath);
        return created;
    }

    private static void WriteSecretsEnvelope(string secretsPath, JsonObject entriesObj)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, IndentedWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WritePropertyName("entries");
            entriesObj.WriteTo(writer);
            writer.WriteEndObject();
        }

        AtomicFile.WriteAllBytes(secretsPath, ms.ToArray());
        RestrictToOwner(secretsPath);
        InvalidateSettingsCaches();
    }

    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static JsonObject LoadOrCreateRootObject(string settingsPath)
    {
        var dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(settingsPath))
        {
            return new JsonObject();
        }

        var bytes = File.ReadAllBytes(settingsPath);
        JsonObject? parsed;
        try
        {
            parsed = ParseJsonObject(bytes);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new JsonException(Loc.Instance["backend.settings.invalidJsonFile"], ex);
        }

        if (parsed is null)
        {
            throw new JsonException(Loc.Instance["backend.settings.notJsonObject"]);
        }

        return parsed;
    }

    /// <summary>
    /// Preferences keep the old PreferencesStore behavior: an unreadable settings.json is backed up once to
    /// <c>settings.json.bak</c> before the preferences section is written into a fresh document.
    /// </summary>
    private static JsonObject LoadPreferencesRootObject(string settingsPath)
    {
        var dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (!File.Exists(settingsPath))
        {
            return new JsonObject();
        }

        var bytes = File.ReadAllBytes(settingsPath);
        if (bytes.Length == 0)
        {
            return new JsonObject();
        }

        JsonObject? parsed;
        try
        {
            parsed = ParseJsonObject(bytes);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            parsed = null;
        }

        if (parsed is null)
        {
            AtomicFile.WriteAllBytes(settingsPath + ".bak", bytes);
            return new JsonObject();
        }

        return parsed;
    }

    private static JsonObject? ParseJsonObject(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        return JsonNode.Parse(span) as JsonObject;
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static void WriteRootObject(string settingsPath, JsonObject root)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, IndentedWriterOptions))
        {
            root.WriteTo(writer);
        }

        ms.WriteByte((byte)'\n');
        AtomicFile.WriteAllBytes(settingsPath, ms.ToArray());
        InvalidateSettingsCaches();
    }

    private static string? ReadString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
        {
            var val = el.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }

        return null;
    }

    private static string? AcpLaunchSignature(JsonObject? obj)
    {
        if (obj is null)
        {
            return null;
        }

        var protocol = ReadString(obj, "protocol") ?? ReadString(obj, "kind");
        if (!string.Equals(protocol, "acp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var sb = new StringBuilder();
        AppendSignaturePart(sb, ReadString(obj, "command"));
        if (obj["arguments"] is JsonArray args)
        {
            sb.Append("argc=").Append(args.Count).Append(';');
            foreach (var node in args)
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var arg) && !string.IsNullOrWhiteSpace(arg))
                {
                    AppendSignaturePart(sb, arg);
                }
            }
        }
        else
        {
            sb.Append("argc=0;");
        }

        if (obj["environment"] is JsonObject env)
        {
            var sorted = new List<(string Key, string Value)>(env.Count);
            foreach (var pair in env)
            {
                sorted.Add((pair.Key, pair.Value is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty));
            }

            sorted.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));
            sb.Append("envc=").Append(sorted.Count).Append(';');
            foreach (var (key, value) in sorted)
            {
                AppendSignaturePart(sb, key);
                AppendSignaturePart(sb, value);
            }
        }
        else
        {
            sb.Append("envc=0;");
        }

        AppendSignaturePart(sb, ReadString(obj, "dataDir"));
        AppendSignaturePart(sb, ReadString(obj, "agent"));
        AppendSignaturePart(sb, ReadString(obj, "agentVersion"));
        return sb.ToString();
    }

    private static void AppendSignaturePart(StringBuilder sb, string? value)
    {
        if (value is null)
        {
            sb.Append("-1:");
            return;
        }

        sb.Append(value.Length).Append(':').Append(value).Append(';');
    }

    private static string? ReadString(JsonObject obj, string propName)
    {
        if (obj.TryGetPropertyValue(propName, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        return null;
    }
}
