namespace Forge.App.Speech;

/// <summary>
/// One microphone the platform offers, as the speech settings list it. <paramref name="Id"/> is whatever the platform
/// calls the device - here the capture endpoint's name - and is handed back to <see cref="ISpeechRecorder.StartAsync"/>
/// so a later recording picks the same device again.
/// </summary>
/// <param name="Id">The value that selects this device again.</param>
/// <param name="Name">The label shown to the user.</param>
internal sealed record SpeechInputDevice(string Id, string Name);