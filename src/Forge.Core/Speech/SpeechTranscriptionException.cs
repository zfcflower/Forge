namespace Forge.Core.Speech;

/// <summary>
/// A speech provider request that produced no transcription. <see cref="Retryable"/> carries the same judgement the chat
/// providers use: a throttled or failing server is worth another attempt, a refused or malformed one is not.
/// </summary>
public sealed class SpeechTranscriptionException(string message, bool retryable, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Whether repeating the same request can succeed.</summary>
    public bool Retryable { get; } = retryable;
}
