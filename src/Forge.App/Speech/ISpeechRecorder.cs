using Forge.Core.Speech;

namespace Forge.App.Speech;

/// <summary>
/// The microphone side of speech input: start capture, watch the level and the silence, stop for a WAV. One recorder
/// owns one recording at a time; the controller creates it, runs it, and disposes it.
/// </summary>
internal interface ISpeechRecorder : IDisposable
{
    /// <summary>
    /// The peak level of the captured audio, from 0 to 1, raised once per captured frame (a few tens of milliseconds)
    /// while recording. Raised on the audio thread, never the UI thread.
    /// </summary>
    event Action<float>? LevelChanged;

    /// <summary>
    /// Raised once when the recording has carried nothing but silence for thirty seconds, so the controller can stop
    /// waiting for a speaker who is not there.
    /// </summary>
    event Action? SilenceDetected;

    /// <summary>Starts capturing from <paramref name="deviceId"/>, or the system default when it is null or unknown.</summary>
    /// <param name="deviceId">A device id from <see cref="SoundFlowSpeechRecorder.Devices"/>.</param>
    /// <exception cref="SpeechRecordingException">
    /// The device is gone, the platform denied microphone access, or the audio engine failed to start.
    /// </exception>
    Task StartAsync(string? deviceId);

    /// <summary>
    /// Stops capturing and returns the recording as 16 kHz mono 16-bit PCM in a WAV container. A recording that was
    /// stopped before any audio arrived still returns a valid WAV of zero samples - the controller decides what an empty
    /// recording means.
    /// </summary>
    Task<SpeechAudio> StopAsync();

    /// <summary>Stops capturing and throws the audio away. Safe to call when nothing is recording.</summary>
    void Abort();
}