using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forge.App.Composition;
using Forge.App.Providers;
using Forge.Core.Speech;
using Forge.IO;

namespace Forge.App.Speech;

/// <summary>The speech page's own settings, before they become a <see cref="SpeechProviderConfig"/>.</summary>
internal sealed record SpeechSettings(
    SpeechProtocol Protocol,
    string BaseUrl,
    string Model,
    string? Language,
    string? MicrophoneDevice);

/// <summary>
/// The <c>speech</c> section of <c>settings.json</c> and the API key behind it. Follows the file rules of
/// <see cref="ProviderStore"/>: the file is read as a node tree and only the <c>speech</c> node is replaced, so other
/// sections and unknown fields survive; writes take <see cref="SettingsFileMutex"/> and are atomic; a file that is not a
/// JSON object is refused rather than overwritten. The key never enters <c>settings.json</c>: it lives in
/// <see cref="ProviderSecretStore"/> under <see cref="SecretReference"/>, and an omitted or empty key on save leaves the
/// stored one untouched.
/// </summary>
internal sealed class SpeechSettingsStore
{
    /// <summary>The reference the speech API key is stored under in <see cref="ProviderSecretStore"/>.</summary>
    public const string SecretReference = "speech";

    private const string SectionName = "speech";
    private const string TranscriptionsProtocol = "openai-transcriptions";
    private const string ChatAudioProtocol = "openai-chat-audio";

    private readonly string settingsPath;
    private readonly ProviderSecretStore secrets;
    private string? problem;

    public SpeechSettingsStore(string settingsPath, ProviderSecretStore secrets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        ArgumentNullException.ThrowIfNull(secrets);
        this.settingsPath = settingsPath;
        this.secrets = secrets;
    }

    /// <summary>
    /// Why <c>settings.json</c> or its <c>speech</c> section could not be read, or <c>null</c> when they are fine or the
    /// section is simply absent.
    /// </summary>
    public string? Problem => Volatile.Read(ref problem);

    /// <summary>
    /// The stored speech settings, or <c>null</c> when there is no <c>speech</c> section or it is unusable (a damaged file,
    /// a non-object section, an unrecognised protocol or a field of the wrong type, each named in <see cref="Problem"/>).
    /// Never throws for file problems.
    /// </summary>
    public SpeechSettings? Load()
    {
        Volatile.Write(ref problem, null);
        if (!File.Exists(settingsPath))
        {
            return null;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(File.ReadAllText(settingsPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Unusable("settings.json is unreadable: " + exception.Message);
        }

        if (parsed is not JsonObject root)
        {
            return Unusable("settings.json must be a JSON object");
        }

        if (!root.TryGetPropertyValue(SectionName, out var node) || node is null)
        {
            return null;
        }

        if (node is not JsonObject section)
        {
            return Unusable("settings.json: the speech section is not an object");
        }

        if (!TryReadString(section, "protocol", out var protocolText))
        {
            return Unusable("settings.json: speech.protocol is not a string");
        }

        var protocol = protocolText?.Trim().ToLowerInvariant() switch
        {
            TranscriptionsProtocol => SpeechProtocol.OpenAiTranscriptions,
            ChatAudioProtocol => SpeechProtocol.OpenAiChatAudio,
            _ => (SpeechProtocol?)null,
        };
        if (protocol is null)
        {
            return Unusable($"settings.json: speech.protocol '{protocolText}' is not a recognised speech protocol");
        }

        if (!TryReadString(section, "baseUrl", out var baseUrl))
        {
            return Unusable("settings.json: speech.baseUrl is not a string");
        }

        if (!TryReadString(section, "model", out var model))
        {
            return Unusable("settings.json: speech.model is not a string");
        }

        if (!TryReadString(section, "language", out var language))
        {
            return Unusable("settings.json: speech.language is not a string");
        }

        if (!TryReadString(section, "microphoneDevice", out var microphone))
        {
            return Unusable("settings.json: speech.microphoneDevice is not a string");
        }

        return new SpeechSettings(
            protocol.Value,
            Clean(baseUrl) ?? string.Empty,
            Clean(model) ?? string.Empty,
            Clean(language),
            Clean(microphone));
    }

    /// <summary>
    /// Writes the <c>speech</c> section, preserving every other section and unknown field of <c>settings.json</c>. Empty
    /// fields are omitted, and a config whose fields are all empty removes the <c>speech</c> section (nothing else is ever
    /// removed). A non-empty <paramref name="apiKey"/> is stored in the secret store; <c>null</c> or an empty string leaves
    /// the stored key untouched. Throws <see cref="InvalidOperationException"/> when the file is not a JSON object.
    /// </summary>
    public void Save(SpeechSettings settings, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var baseUrl = Clean(settings.BaseUrl);
        var model = Clean(settings.Model);
        var language = Clean(settings.Language);
        var microphone = Clean(settings.MicrophoneDevice);

        // The key goes first: an unreadable secret store must fail the save before the section is written, so the file
        // never ends up holding a new endpoint with the old or a missing key. A key stored under a reference the next
        // write replaces is harmless; the reverse (settings pointing at a key that was never stored) is not.
        var trimmedKey = Clean(apiKey);
        if (trimmedKey is not null)
        {
            secrets.Set(SecretReference, trimmedKey);
        }

        using (SettingsFileMutex.Acquire(settingsPath))
        {
            var root = ProviderStore.ReadRootForEdit(settingsPath);
            if (baseUrl is null && model is null && language is null && microphone is null)
            {
                root.Remove(SectionName);
            }
            else
            {
                // Reuse the stored node so fields this build does not model inside the speech section survive a save,
                // like they do in every other section of the file.
                if (root[SectionName] is not JsonObject section)
                {
                    section = [];
                    root[SectionName] = section;
                }

                section["protocol"] = settings.Protocol == SpeechProtocol.OpenAiChatAudio ? ChatAudioProtocol : TranscriptionsProtocol;
                SetOrRemove(section, "baseUrl", baseUrl);
                SetOrRemove(section, "model", model);
                SetOrRemove(section, "language", language);
                SetOrRemove(section, "microphoneDevice", microphone);
            }

            var json = root.ToJsonString(SettingsJson.Indented);
            AtomicFile.WriteAllBytes(settingsPath, Encoding.UTF8.GetBytes(json));
        }

        Volatile.Write(ref problem, null);
    }

    /// <summary>The stored speech API key, or <c>null</c> when none is stored.</summary>
    public string? LoadApiKey() => secrets.Get(SecretReference);

    /// <summary>
    /// The endpoint configuration the transcriber factory takes: the loaded settings plus the stored key, or <c>null</c>
    /// while the base URL, the model or the key is missing.
    /// </summary>
    public SpeechProviderConfig? ToProviderConfig()
    {
        var settings = Load();
        if (settings is null)
        {
            return null;
        }

        var apiKey = LoadApiKey();
        if (string.IsNullOrWhiteSpace(settings.BaseUrl)
            || string.IsNullOrWhiteSpace(settings.Model)
            || string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        return new SpeechProviderConfig(settings.Protocol, settings.BaseUrl, apiKey, settings.Model, settings.Language);
    }

    private SpeechSettings? Unusable(string reason)
    {
        Volatile.Write(ref problem, reason);
        return null;
    }

    /// <summary>Reads one optional string field; <c>false</c> when the field exists but is neither a string nor null.</summary>
    private static bool TryReadString(JsonObject section, string field, out string? value)
    {
        value = null;
        if (!section.TryGetPropertyValue(field, out var node) || node is null)
        {
            return true;
        }

        if (node is JsonValue json && json.TryGetValue<string>(out var text))
        {
            value = text;
            return true;
        }

        return false;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void SetOrRemove(JsonObject section, string field, string? value)
    {
        if (value is null)
        {
            section.Remove(field);
        }
        else
        {
            section[field] = value;
        }
    }
}
