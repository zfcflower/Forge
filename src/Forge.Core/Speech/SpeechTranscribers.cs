namespace Forge.Core.Speech;

/// <summary>Builds the transcriber for the protocol a speech provider is configured with.</summary>
public static class SpeechTranscribers
{
    public static ISpeechTranscriber Create(SpeechProviderConfig config, HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(http);

        return config.Protocol switch
        {
            SpeechProtocol.OpenAiTranscriptions => new OpenAiTranscriptionsTranscriber(config, http),
            SpeechProtocol.OpenAiChatAudio => new OpenAiChatAudioTranscriber(config, http),
            _ => throw new SpeechTranscriptionException(
                $"unknown speech provider protocol '{config.Protocol}'; expected '{SpeechProtocol.OpenAiTranscriptions}' or '{SpeechProtocol.OpenAiChatAudio}'",
                retryable: false),
        };
    }
}
