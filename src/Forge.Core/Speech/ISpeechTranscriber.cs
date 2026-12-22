namespace Forge.Core.Speech;

/// <summary>Turns one recording into text.</summary>
public interface ISpeechTranscriber
{
    /// <summary>
    /// Sends <paramref name="audio"/> and returns the transcribed text verbatim. Throws
    /// <see cref="SpeechTranscriptionException"/> when no text was produced and lets a cancellation of
    /// <paramref name="ct"/> propagate.
    /// </summary>
    Task<string> TranscribeAsync(SpeechAudio audio, CancellationToken ct);
}
