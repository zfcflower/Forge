namespace Forge.Core.Speech;

/// <summary>
/// What a speech adapter needs to reach one endpoint: the protocol, the base URL both endpoints hang under, the model id
/// and the optional API key (sent as a bearer token when set). <see cref="Language"/> pins recognition to one language and
/// is omitted from the request when unset.
/// </summary>
public sealed record SpeechProviderConfig(
    SpeechProtocol Protocol,
    string BaseUrl,
    string? ApiKey,
    string Model,
    string? Language = null);
