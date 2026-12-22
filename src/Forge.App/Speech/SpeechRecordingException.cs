namespace Forge.App.Speech;

/// <summary>
/// A recording could not start: the platform exposes no such microphone, the OS refused access to it, or the audio
/// engine itself failed to come up. The message is what the controller shows instead of a level meter; the inner
/// exception is the engine's own failure, kept for the log.
/// </summary>
internal sealed class SpeechRecordingException : Exception
{
    /// <summary>Wraps the failure that stopped the recording from starting.</summary>
    /// <param name="message">What failed, in words a user can read.</param>
    /// <param name="inner">The failure behind it, when there was one.</param>
    public SpeechRecordingException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}