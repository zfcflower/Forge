namespace Forge.Core.Speech;

/// <summary>The wire protocol a speech provider speaks.</summary>
public enum SpeechProtocol
{
    /// <summary><c>POST /audio/transcriptions</c>: the WAV travels as one multipart file part.</summary>
    OpenAiTranscriptions,

    /// <summary><c>POST /chat/completions</c>: the WAV travels as a base64 <c>input_audio</c> content part.</summary>
    OpenAiChatAudio,
}
