namespace Forge.Core.Speech;

/// <summary>One recording as the adapters send it: WAV container bytes and the format they were captured in.</summary>
public sealed record SpeechAudio(byte[] Wav, int SampleRate, int Channels);
