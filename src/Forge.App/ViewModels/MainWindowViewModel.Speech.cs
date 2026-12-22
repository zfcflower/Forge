using Avalonia.Threading;
using Forge.App.Logging;
using Forge.App.Speech;
using Forge.Core.Providers;
using Forge.Core.Speech;
using ZLogger;

namespace Forge.App.ViewModels;

/// <summary>
/// The shell's speech input: the settings store over <c>settings.json</c>, the one <see cref="SpeechInputController"/> the
/// window toggles, the tracker that remembers the focused text field and the view model the window's control binds to.
/// The controller is built from the composition's existing members only - the settings path, the secret store and the
/// network stack - so speech input needs no composition root of its own.
/// </summary>
internal sealed partial class MainWindowViewModel
{
    private readonly SpeechTextTargetTracker speechTracker = new();
    private SpeechInputController? speechController;
    private HttpClient? speechHttp;

    /// <summary>The speech input surface the window binds to (<c>{Binding Speech}</c>).</summary>
    public SpeechInputViewModel Speech { get; private set; } = null!;

    /// <summary>Toggles speech input (start, stop-and-transcribe); the window key binding and the speech control run it.</summary>
    public AsyncRelayCommand ToggleSpeechCommand { get; private set; } = null!;

    /// <summary>Cancels the current take; the window key binding and the speech control run it.</summary>
    public RelayCommand CancelSpeechCommand { get; private set; } = null!;

    /// <summary>Called once from the constructor, before the window binds its speech control.</summary>
    private void InitializeSpeech()
    {
        if (composition.Network is not { } network)
        {
            throw new InvalidOperationException("speech input requires the composed network stack");
        }

        // The speech request goes out through the one network stack (resolver, proxy, certificates), like every provider.
        var http = ProviderHttpClient.Create(network);
        speechHttp = http;
        // The settings file is re-read on every toggle, so a change saved on the speech page applies without a restart.
        var settings = new SpeechSettingsStore(composition.Paths.SettingsPath, composition.Providers.Secrets);
        var controller = new SpeechInputController(
            () => new SoundFlowSpeechRecorder(),
            () => settings.ToProviderConfig(),
            () => settings.Load()?.MicrophoneDevice,
            SpeechTranscribers.Create,
            http,
            text => speechTracker.TryInsert(text),
            action => Dispatcher.UIThread.Post(action));
        speechController = controller;
        ToggleSpeechCommand = new AsyncRelayCommand(
            _ => controller.ToggleAsync(),
            onError: exception => AppLogs.Speech.ZLogError($"speech input failed: {exception.Message}"));
        CancelSpeechCommand = new RelayCommand(controller.Cancel);
        Speech = new SpeechInputViewModel(
            controller,
            ToggleSpeechCommand,
            CancelSpeechCommand,
            action => Dispatcher.UIThread.Post(action));
    }

    /// <summary>
    /// Attaches the speech edit target to the shell window; the window calls this once it has opened, so a transcription
    /// lands in the field the user last focused there.
    /// </summary>
    internal void AttachSpeechWindow(Avalonia.Controls.Window window) => speechTracker.Attach(window);

    /// <summary>Ends any recording, cancels any transcription and releases the speech view model and HTTP client.</summary>
    private void DisposeSpeech()
    {
        if (speechController is not { } controller)
        {
            return;
        }

        Speech.Dispose();
        controller.Dispose();
        speechController = null;
        speechHttp?.Dispose();
        speechHttp = null;
    }
}
