using Forge.App.Logging;
using Forge.Core.Speech;
using ZLogger;

namespace Forge.App.Speech;

/// <summary>Where one take of speech input currently is.</summary>
internal enum SpeechInputState
{
    /// <summary>Nothing is being recorded or transcribed.</summary>
    Idle,

    /// <summary>The microphone is open and the take is being captured.</summary>
    Recording,

    /// <summary>The take ended and its text is being produced.</summary>
    Transcribing,

    /// <summary>The last take failed; <see cref="SpeechInputController.ErrorText"/> says why.</summary>
    Error,
}

/// <summary>
/// The speech input state machine: one recording at a time, one transcription at a time, and the trimmed transcription
/// inserted once through <c>insertText</c>.
/// <para>
/// The class is UI-thread affine: <see cref="ToggleAsync"/>, <see cref="Cancel"/> and <see cref="Dispose"/> are called on
/// the UI thread, and every observable change - the state, the level, the error text and <see cref="Changed"/> - is
/// applied inside <c>postToUi</c>, because the recorder raises <see cref="ISpeechRecorder.LevelChanged"/> and
/// <see cref="ISpeechRecorder.SilenceDetected"/> on its audio thread. Every recording carries a generation number, so an
/// event or a transcription result that arrives after the take it belonged to was cancelled, stopped or disposed is
/// dropped instead of reviving it.
/// </para>
/// </summary>
internal sealed class SpeechInputController : IDisposable
{
    /// <summary>The error a start reports while no speech provider is configured in <c>settings.json</c>.</summary>
    internal const string NotConfiguredMessage = "Speech provider is not configured.";

    private readonly Func<ISpeechRecorder> recorderFactory;
    private readonly Func<SpeechProviderConfig?> configProvider;
    private readonly Func<string?> microphoneDeviceProvider;
    private readonly Func<SpeechProviderConfig, HttpClient, ISpeechTranscriber> transcriberFactory;
    private readonly HttpClient http;
    private readonly Action<string> insertText;
    private readonly Action<Action> postToUi;

    private ISpeechRecorder? recorder;
    private Action<float>? levelChanged;
    private Action? silenceDetected;
    private Task? startTask;
    private CancellationTokenSource? transcription;
    private SpeechInputState state = SpeechInputState.Idle;
    private float level;
    private string? errorText;
    private int generation;
    private bool disposed;

    public SpeechInputController(
        Func<ISpeechRecorder> recorderFactory,
        Func<SpeechProviderConfig?> configProvider,
        Func<string?> microphoneDeviceProvider,
        Func<SpeechProviderConfig, HttpClient, ISpeechTranscriber> transcriberFactory,
        HttpClient http,
        Action<string> insertText,
        Action<Action> postToUi)
    {
        this.recorderFactory = recorderFactory ?? throw new ArgumentNullException(nameof(recorderFactory));
        this.configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        this.microphoneDeviceProvider = microphoneDeviceProvider ?? throw new ArgumentNullException(nameof(microphoneDeviceProvider));
        this.transcriberFactory = transcriberFactory ?? throw new ArgumentNullException(nameof(transcriberFactory));
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.insertText = insertText ?? throw new ArgumentNullException(nameof(insertText));
        this.postToUi = postToUi ?? throw new ArgumentNullException(nameof(postToUi));
    }

    /// <summary>The state of the current take.</summary>
    public SpeechInputState State => state;

    /// <summary>The last peak level of the current recording, 0 to 1; 0 while nothing is recording.</summary>
    public float Level => level;

    /// <summary>Why the last take failed while <see cref="State"/> is <see cref="SpeechInputState.Error"/>, otherwise null.</summary>
    public string? ErrorText => errorText;

    /// <summary>Raised, through <c>postToUi</c>, after every observable change.</summary>
    public event Action? Changed;

    /// <summary>
    /// The one toggle: Idle and Error start a recording, Recording stops it and transcribes it, and Transcribing does
    /// nothing - a press while a transcription runs is not queued behind it.
    /// </summary>
    public async Task ToggleAsync()
    {
        if (disposed)
        {
            return;
        }

        switch (state)
        {
            case SpeechInputState.Recording:
                await StopAndTranscribeAsync().ConfigureAwait(true);
                break;
            case SpeechInputState.Transcribing:
                break;
            default:
                await StartRecordingAsync().ConfigureAwait(true);
                break;
        }
    }

    /// <summary>
    /// Cancels the current take: a recording is aborted and its audio thrown away, a transcription is cancelled and inserts
    /// nothing, and an error returns to <see cref="SpeechInputState.Idle"/>. Safe to call in any state; text that was
    /// already inserted is never touched.
    /// </summary>
    public void Cancel()
    {
        if (disposed)
        {
            return;
        }

        switch (state)
        {
            case SpeechInputState.Recording:
            {
                var id = ++generation;
                AbortAndReleaseRecorder();
                Publish(id, SpeechInputState.Idle, null, 0f);
                break;
            }
            case SpeechInputState.Transcribing:
            {
                var id = ++generation;
                CancelTranscription();
                Publish(id, SpeechInputState.Idle, null, 0f);
                break;
            }
            case SpeechInputState.Error:
            {
                Publish(++generation, SpeechInputState.Idle, null, 0f);
                break;
            }
        }
    }

    /// <summary>Stops any recording and cancels any in-flight transcription.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        generation++;
        AbortAndReleaseRecorder();
        CancelTranscription();
    }

    /// <summary>
    /// Opens the microphone and enters <see cref="SpeechInputState.Recording"/>. Without a configured provider the
    /// recorder is never created: the take fails with <see cref="NotConfiguredMessage"/> and the next toggle tries again.
    /// </summary>
    private async Task StartRecordingAsync()
    {
        var id = ++generation;

        SpeechProviderConfig? config;
        try
        {
            config = configProvider();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"reading the speech provider configuration failed: {exception.Message}");
            Publish(id, SpeechInputState.Error, exception.Message, 0f);
            return;
        }

        if (config is null)
        {
            Publish(id, SpeechInputState.Error, NotConfiguredMessage, 0f);
            return;
        }

        ISpeechRecorder created;
        string? device;
        try
        {
            created = recorderFactory();
            device = microphoneDeviceProvider();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"creating the speech recorder failed: {exception.Message}");
            Publish(id, SpeechInputState.Error, exception.Message, 0f);
            return;
        }

        var onLevel = new Action<float>(value => postToUi(() => OnLevel(id, value)));
        var onSilence = new Action(() => postToUi(() => OnSilence(id)));
        recorder = created;
        levelChanged = onLevel;
        silenceDetected = onSilence;
        created.LevelChanged += onLevel;
        created.SilenceDetected += onSilence;

        // Recording becomes observable before the microphone finishes opening: a Cancel (or a second toggle) arriving
        // while a slow device opens then hits the Recording state instead of falling into the idle no-op.
        Publish(id, SpeechInputState.Recording, null, 0f);

        Task? starting = null;
        try
        {
            starting = created.StartAsync(device);
            startTask = starting;
            await starting.ConfigureAwait(true);
        }
        catch (SpeechRecordingException exception)
        {
            if (id == generation)
            {
                FailStart(created, id, exception.Message);
            }

            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"starting the speech recording failed: {exception.Message}");
            if (id == generation)
            {
                FailStart(created, id, exception.Message);
            }

            return;
        }
        finally
        {
            if (starting is not null && ReferenceEquals(startTask, starting))
            {
                startTask = null;
            }
        }

        if (disposed || id != generation)
        {
            // Cancelled while the microphone was opening: Cancel already aborted and released the recorder.
            return;
        }
    }

    /// <summary>
    /// Stops the running recorder and turns its audio into text. Silence detection arrives here through the same path as
    /// the toggle, so a take that stops itself behaves exactly like one the user stopped. The recorder is released as
    /// soon as it has produced the WAV, and an empty recording (nothing but the WAV header) inserts nothing.
    /// </summary>
    private async Task StopAndTranscribeAsync()
    {
        var current = recorder;
        if (current is null)
        {
            return;
        }

        if (startTask is { } pending)
        {
            try
            {
                await pending.ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The start failure is published by StartRecordingAsync; nothing was captured here.
                return;
            }
        }

        if (disposed || !ReferenceEquals(recorder, current))
        {
            // Cancelled while the microphone was opening: the recorder was already released.
            return;
        }

        var id = generation;
        recorder = null;
        Unsubscribe(current);

        SpeechAudio audio;
        try
        {
            audio = await current.StopAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DisposeRecorder(current);
            AppLogs.Speech.ZLogError($"stopping the speech recording failed: {exception.Message}");
            Publish(id, SpeechInputState.Error, exception.Message, 0f);
            return;
        }

        DisposeRecorder(current);

        if (disposed || id != generation)
        {
            // Cancelled while the recorder was stopping: the audio is discarded and nothing is inserted.
            return;
        }

        if (audio.Wav.Length <= WavEncoder.HeaderSize)
        {
            Publish(id, SpeechInputState.Idle, null, 0f);
            return;
        }

        SpeechProviderConfig? config;
        try
        {
            config = configProvider();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"reading the speech provider configuration failed: {exception.Message}");
            Publish(id, SpeechInputState.Error, exception.Message, 0f);
            return;
        }

        if (config is null)
        {
            Publish(id, SpeechInputState.Error, NotConfiguredMessage, 0f);
            return;
        }

        var cts = new CancellationTokenSource();
        transcription = cts;
        Publish(id, SpeechInputState.Transcribing, null, 0f);

        string text;
        try
        {
            var transcriber = transcriberFactory(config, http);
            text = await transcriber.TranscribeAsync(audio, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancel (or Dispose) ended the request; both already left Idle behind and nothing is inserted.
            return;
        }
        catch (SpeechTranscriptionException exception)
        {
            if (id == generation)
            {
                Publish(id, SpeechInputState.Error, exception.Message, 0f);
            }

            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"speech transcription failed: {exception.Message}");
            if (id == generation)
            {
                Publish(id, SpeechInputState.Error, exception.Message, 0f);
            }

            return;
        }
        finally
        {
            if (ReferenceEquals(transcription, cts))
            {
                transcription = null;
            }

            cts.Dispose();
        }

        if (disposed || id != generation)
        {
            // The request was cancelled and answered late: its result is ignored.
            return;
        }

        var trimmed = text.Trim();
        if (trimmed.Length > 0)
        {
            try
            {
                insertText(trimmed);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Speech.ZLogError($"inserting the speech transcription failed: {exception.Message}");
                Publish(id, SpeechInputState.Error, exception.Message, 0f);
                return;
            }
        }

        Publish(id, SpeechInputState.Idle, null, 0f);
    }

    /// <summary>The level of one captured frame, applied on the UI thread while its take is still the current one.</summary>
    private void OnLevel(int id, float value)
    {
        if (disposed || id != generation || recorder is null)
        {
            return;
        }

        level = Math.Clamp(value, 0f, 1f);
        Changed?.Invoke();
    }

    /// <summary>
    /// The microphone has heard nothing but silence for the recorder's window: the take stops and transcribes itself,
    /// exactly like a second toggle.
    /// </summary>
    private void OnSilence(int id)
    {
        if (disposed || id != generation || recorder is null)
        {
            return;
        }

        _ = ObserveTakeAsync(StopAndTranscribeAsync());
    }

    /// <summary>
    /// Watches the fire-and-forget take a silence stop starts: anything that still escapes the controller is logged and
    /// turned into the error state, so the UI cannot stay stuck in Recording with no microphone behind it.
    /// </summary>
    private async Task ObserveTakeAsync(Task take)
    {
        try
        {
            await take.ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogError($"the speech take stopped by silence failed: {exception.Message}");
            Publish(generation, SpeechInputState.Error, exception.Message, 0f);
        }
    }

    /// <summary>
    /// Applies one observable change on the UI thread. A change from a take that has since been superseded, cancelled or
    /// disposed is dropped: the generation check runs inside the posted action as well, because the action may run after
    /// the cancel that invalidated it.
    /// </summary>
    private void Publish(int id, SpeechInputState next, string? error, float nextLevel)
    {
        if (disposed || id != generation)
        {
            return;
        }

        state = next;
        errorText = error;
        level = nextLevel;
        postToUi(() =>
        {
            if (disposed || id != generation)
            {
                return;
            }

            Changed?.Invoke();
        });
    }

    private void FailStart(ISpeechRecorder created, int id, string message)
    {
        if (ReferenceEquals(recorder, created))
        {
            recorder = null;
            Unsubscribe(created);
        }

        DisposeRecorder(created);
        Publish(id, SpeechInputState.Error, message, 0f);
    }

    /// <summary>Aborts the recording in progress (the audio is thrown away) and releases its recorder.</summary>
    private void AbortAndReleaseRecorder()
    {
        var current = recorder;
        recorder = null;
        if (current is null)
        {
            return;
        }

        Unsubscribe(current);
        try
        {
            current.Abort();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogWarning($"aborting the speech recording failed: {exception.Message}");
        }

        DisposeRecorder(current);
    }

    /// <summary>Cancels the in-flight request; the awaiting transcription disposes its token source when it unwinds.</summary>
    private void CancelTranscription()
    {
        var pending = transcription;
        transcription = null;
        if (pending is null)
        {
            return;
        }

        try
        {
            pending.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The request had already finished and released its token source.
        }
    }

    private void Unsubscribe(ISpeechRecorder current)
    {
        if (levelChanged is not null)
        {
            current.LevelChanged -= levelChanged;
        }

        if (silenceDetected is not null)
        {
            current.SilenceDetected -= silenceDetected;
        }

        levelChanged = null;
        silenceDetected = null;
    }

    private static void DisposeRecorder(ISpeechRecorder current)
    {
        try
        {
            current.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogWarning($"releasing the speech recorder failed: {exception.Message}");
        }
    }
}
