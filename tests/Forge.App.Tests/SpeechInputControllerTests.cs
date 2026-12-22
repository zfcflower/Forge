using Forge.App.Speech;
using Forge.Core.Speech;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The speech input state machine: a toggle records, stops and transcribes into the focused field exactly once, a cancel
/// throws the take away without inserting anything, and a take that failed or was cancelled cannot revive itself from a
/// late event or a late transcription result. The microphone and the provider are fakes the test drives by hand, so every
/// state transition is deterministic and the assertions name the exact inserted text and the exact error.
/// </summary>
public sealed class SpeechInputControllerTests
{
    private static readonly string[] HelloWorld = ["hello world"];
    private static readonly string[] Done = ["done"];
    private static readonly string[] Dictated = ["dictated"];
    private static readonly SpeechProviderConfig Provider = new(
        SpeechProtocol.OpenAiTranscriptions,
        "https://speech.example/v1",
        "test-key",
        "whisper-1");

    [Fact]
    public async Task Toggle_records_then_transcribes_and_inserts_the_trimmed_text_once()
    {
        using var rig = new Rig((_, _) => Task.FromResult("  hello world \n"));
        rig.Microphone = "Studio Mic";

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Recording, rig.Controller.State);
        Assert.Equal(1, rig.Recorder.Starts);
        Assert.Equal("Studio Mic", rig.Recorder.DeviceId);

        rig.Recorder.RaiseLevel(0.25f);
        Assert.Equal(0.25f, rig.Controller.Level);

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(0f, rig.Controller.Level);
        Assert.Equal(HelloWorld, rig.Inserted);
        Assert.Equal(1, rig.Transcriber.Calls);
        Assert.Equal(1, rig.Recorder.Stops);
        Assert.True(rig.Recorder.Disposed);
    }

    [Fact]
    public async Task Toggle_while_transcribing_is_ignored()
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig((_, _) => answer.Task);

        await rig.Controller.ToggleAsync();
        var transcribing = rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Transcribing, rig.Controller.State);
        await rig.Controller.ToggleAsync();

        Assert.Equal(1, rig.Recorder.Stops);
        Assert.Equal(1, rig.Transcriber.Calls);

        answer.SetResult("done");
        await transcribing;

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(Done, rig.Inserted);
    }

    [Fact]
    public async Task Cancel_while_recording_aborts_and_inserts_nothing()
    {
        using var rig = new Rig((_, _) => Task.FromResult("never transcribed"));
        await rig.Controller.ToggleAsync();

        rig.Controller.Cancel();

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(1, rig.Recorder.Aborts);
        Assert.True(rig.Recorder.Disposed);
        Assert.Equal(0, rig.Transcriber.Calls);
        Assert.Empty(rig.Inserted);

        rig.Recorder.RaiseLevel(0.9f);
        Assert.Equal(0f, rig.Controller.Level);
    }

    [Fact]
    public async Task Cancel_while_transcribing_cancels_the_request_and_inserts_nothing()
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig(async (_, ct) =>
        {
            await answer.Task.WaitAsync(ct);
            return "late";
        });

        await rig.Controller.ToggleAsync();
        var transcribing = rig.Controller.ToggleAsync();
        Assert.Equal(SpeechInputState.Transcribing, rig.Controller.State);

        rig.Controller.Cancel();

        Assert.True(rig.Transcriber.Token.IsCancellationRequested);
        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);

        await transcribing;
        Assert.Empty(rig.Inserted);
        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
    }

    [Fact]
    public async Task A_late_result_of_a_cancelled_request_is_ignored()
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig((_, _) => answer.Task);

        await rig.Controller.ToggleAsync();
        var transcribing = rig.Controller.ToggleAsync();
        rig.Controller.Cancel();

        answer.SetResult("late text");
        await transcribing;

        Assert.Empty(rig.Inserted);
        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
    }

    [Fact]
    public async Task A_header_only_recording_inserts_nothing_and_returns_to_idle()
    {
        using var rig = new Rig((_, _) => Task.FromResult("never transcribed"));
        await rig.Controller.ToggleAsync();
        rig.Recorder.Audio = Recording(pcmBytes: 0);

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(0, rig.Transcriber.Calls);
        Assert.Empty(rig.Inserted);
    }

    [Fact]
    public async Task A_missing_provider_enters_error_without_opening_the_microphone_and_the_next_toggle_retries()
    {
        using var rig = new Rig((_, _) => Task.FromResult("hello"));
        rig.Config = null;

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Error, rig.Controller.State);
        Assert.Equal(SpeechInputController.NotConfiguredMessage, rig.Controller.ErrorText);
        Assert.Empty(rig.Recorders);

        rig.Config = Provider;
        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Recording, rig.Controller.State);
        Assert.Null(rig.Controller.ErrorText);
        Assert.Equal(1, rig.Recorder.Starts);
    }

    [Fact]
    public async Task A_transcription_failure_sets_error_cancel_clears_it_and_the_next_toggle_retries()
    {
        using var rig = new Rig((_, _) => throw new SpeechTranscriptionException("quota exhausted", retryable: true));

        await rig.Controller.ToggleAsync();
        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Error, rig.Controller.State);
        Assert.Equal("quota exhausted", rig.Controller.ErrorText);
        Assert.Empty(rig.Inserted);

        rig.Controller.Cancel();

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Null(rig.Controller.ErrorText);

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Recording, rig.Controller.State);
        Assert.Equal(2, rig.Recorders.Count);
        Assert.Equal(1, rig.Recorder.Starts);
    }

    [Fact]
    public async Task A_recording_with_a_pcm_payload_that_transcribes_to_whitespace_inserts_nothing()
    {
        using var rig = new Rig((_, _) => Task.FromResult(" \n\t "));
        await rig.Controller.ToggleAsync();
        rig.Recorder.Audio = Recording(pcmBytes: 64);

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(1, rig.Transcriber.Calls);
        Assert.Empty(rig.Inserted);
    }

    [Fact]
    public async Task Silence_detected_stops_and_transcribes_once()
    {
        using var rig = new Rig((_, _) => Task.FromResult("dictated"));
        await rig.Controller.ToggleAsync();

        rig.Recorder.RaiseSilence();
        rig.Recorder.RaiseSilence();

        Assert.Equal(1, rig.Recorder.Stops);
        Assert.Equal(1, rig.Transcriber.Calls);
        Assert.Equal(Dictated, rig.Inserted);
        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
    }

    [Fact]
    public async Task Dispose_while_recording_aborts_the_microphone()
    {
        using var rig = new Rig((_, _) => Task.FromResult("never transcribed"));
        await rig.Controller.ToggleAsync();

        rig.Controller.Dispose();

        Assert.Equal(1, rig.Recorder.Aborts);
        Assert.True(rig.Recorder.Disposed);
        Assert.Empty(rig.Inserted);
    }

    [Fact]
    public async Task A_start_failure_reports_the_error_and_releases_the_recorder()
    {
        var failing = true;
        using var rig = new Rig((_, _) => Task.FromResult("never"));
        rig.ConfigureRecorder = recorder => recorder.OnStart = _ =>
            failing ? throw new SpeechRecordingException("no microphone") : Task.CompletedTask;

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Error, rig.Controller.State);
        Assert.Equal("no microphone", rig.Controller.ErrorText);
        Assert.True(rig.Recorder.Disposed);

        failing = false;
        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Recording, rig.Controller.State);
        Assert.Equal(2, rig.Recorders.Count);
    }

    [Fact]
    public async Task Cancel_during_a_slow_start_aborts_the_take_and_ignores_the_late_start()
    {
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var rig = new Rig((_, _) => Task.FromResult("never"));
        rig.ConfigureRecorder = recorder => recorder.OnStart = _ => start.Task;

        var toggling = rig.Controller.ToggleAsync();
        Assert.Equal(SpeechInputState.Recording, rig.Controller.State);

        rig.Controller.Cancel();

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(1, rig.Recorder.Aborts);
        Assert.True(rig.Recorder.Disposed);

        start.SetResult(true);
        await toggling;

        Assert.Equal(SpeechInputState.Idle, rig.Controller.State);
        Assert.Equal(0, rig.Transcriber.Calls);
        Assert.Empty(rig.Inserted);
    }

    [Fact]
    public async Task A_configuration_failure_reports_an_error_without_starting_a_recorder()
    {
        using var rig = new Rig((_, _) => Task.FromResult("never"));
        rig.ConfigFailure = new InvalidOperationException("secret store unreadable");

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Error, rig.Controller.State);
        Assert.Equal("secret store unreadable", rig.Controller.ErrorText);
        Assert.Empty(rig.Recorders);
    }

    [Fact]
    public async Task A_configuration_failure_at_stop_reports_an_error_and_releases_the_take()
    {
        using var rig = new Rig((_, _) => Task.FromResult("never"));
        await rig.Controller.ToggleAsync();
        rig.ConfigFailure = new InvalidOperationException("secret store unreadable");

        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Error, rig.Controller.State);
        Assert.Equal("secret store unreadable", rig.Controller.ErrorText);
        Assert.Equal(0, rig.Transcriber.Calls);
        Assert.True(rig.Recorder.Disposed);
    }

    [Fact]
    public async Task An_insert_failure_reports_the_error()
    {
        using var rig = new Rig((_, _) => Task.FromResult("text"));
        rig.InsertFailure = new InvalidOperationException("no target");

        await rig.Controller.ToggleAsync();
        await rig.Controller.ToggleAsync();

        Assert.Equal(SpeechInputState.Error, rig.Controller.State);
        Assert.Equal("no target", rig.Controller.ErrorText);
    }

    [Fact]
    public async Task Dispose_while_transcribing_cancels_the_request_and_inserts_nothing()
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig((_, _) => answer.Task);
        await rig.Controller.ToggleAsync();
        var transcribing = rig.Controller.ToggleAsync();
        Assert.Equal(SpeechInputState.Transcribing, rig.Controller.State);

        rig.Controller.Dispose();

        Assert.True(rig.Transcriber.Token.IsCancellationRequested);
        answer.SetResult("late");
        await transcribing;

        Assert.Empty(rig.Inserted);
        rig.Dispose();
    }

    /// <summary>A microphone take: 16 kHz mono 16-bit PCM in a WAV container; zero bytes is the header-only recording.</summary>
    private static SpeechAudio Recording(int pcmBytes) =>
        new(WavEncoder.Encode(new byte[pcmBytes], 16_000), 16_000, 1);

    /// <summary>
    /// One controller over a fake microphone and a scripted transcriber. The controller's UI posting runs inline, so each
    /// toggle finishes its synchronous work before returning; recorders, the inserted text and the transcriber token are
    /// what the tests observe.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private readonly HttpClient http = new();
        private readonly List<FakeRecorder> recorders = [];

        public Rig(Func<SpeechAudio, CancellationToken, Task<string>> transcribe)
        {
            Transcriber = new FakeTranscriber(transcribe);
            Controller = new SpeechInputController(
                () =>
                {
                    var recorder = new FakeRecorder();
                    ConfigureRecorder?.Invoke(recorder);
                    recorders.Add(recorder);
                    return recorder;
                },
                () =>
                {
                    if (ConfigFailure is not null)
                    {
                        throw ConfigFailure;
                    }

                    return Config;
                },
                () => Microphone,
                (_, _) => Transcriber,
                http,
                text =>
                {
                    if (InsertFailure is not null)
                    {
                        throw InsertFailure;
                    }

                    Inserted.Add(text);
                },
                action => action());
        }

        public SpeechProviderConfig? Config { get; set; } = Provider;

        public Exception? ConfigFailure { get; set; }

        public Exception? InsertFailure { get; set; }

        public Action<FakeRecorder>? ConfigureRecorder { get; set; }

        public string? Microphone { get; set; }

        public FakeTranscriber Transcriber { get; }

        public SpeechInputController Controller { get; }

        public List<string> Inserted { get; } = [];

        public IReadOnlyList<FakeRecorder> Recorders => recorders;

        public FakeRecorder Recorder => recorders[^1];

        public void Dispose()
        {
            Controller.Dispose();
            http.Dispose();
        }
    }

    private sealed class FakeRecorder : ISpeechRecorder
    {
        public SpeechAudio Audio { get; set; } = Recording(pcmBytes: 4);

        public Func<string?, Task>? OnStart { get; set; }

        public string? DeviceId { get; private set; }

        public int Starts { get; private set; }

        public int Stops { get; private set; }

        public int Aborts { get; private set; }

        public bool Disposed { get; private set; }

        public event Action<float>? LevelChanged;

        public event Action? SilenceDetected;

        public Task StartAsync(string? deviceId)
        {
            Starts++;
            DeviceId = deviceId;
            return OnStart is null ? Task.CompletedTask : OnStart(deviceId);
        }

        public Task<SpeechAudio> StopAsync()
        {
            Stops++;
            return Task.FromResult(Audio);
        }

        public void Abort() => Aborts++;

        public void Dispose() => Disposed = true;

        public void RaiseLevel(float level) => LevelChanged?.Invoke(level);

        public void RaiseSilence() => SilenceDetected?.Invoke();
    }

    private sealed class FakeTranscriber(Func<SpeechAudio, CancellationToken, Task<string>> transcribe) : ISpeechTranscriber
    {
        public int Calls { get; private set; }

        public CancellationToken Token { get; private set; }

        public Task<string> TranscribeAsync(SpeechAudio audio, CancellationToken ct)
        {
            Calls++;
            Token = ct;
            return transcribe(audio, ct);
        }
    }
}
