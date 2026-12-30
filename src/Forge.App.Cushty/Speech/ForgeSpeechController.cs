using System.Buffers.Binary;
using Forge.Core.Speech;

namespace Forge.App.Cushty.Speech;

internal enum ForgeSpeechState
{
    Idle = 0,
    Recording = 1,
    Transcribing = 2,
    Error = 3,
}

internal sealed record ForgeSpeechConfigResult(
    SpeechProviderConfig? Config,
    string? MicrophoneDevice,
    string? Problem);

/// <summary>
/// Wraps mono 16-bit PCM samples in a canonical 44-byte RIFF/WAVE header, matching <c>Forge.App.Speech.WavEncoder</c>.
/// </summary>
internal static class ForgeWavEncoder
{
    public const int HeaderSize = 44;
    private const short PcmFormat = 1;
    private const short Channels = 1;
    private const short BitsPerSample = 16;
    private const short BlockAlign = Channels * (BitsPerSample / 8);

    public static byte[] Encode(ReadOnlySpan<byte> pcm16Mono, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        var dataLength = pcm16Mono.Length & ~1;
        var wav = new byte[HeaderSize + dataLength];
        var header = wav.AsSpan(0, HeaderSize);

        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + dataLength);
        "WAVE"u8.CopyTo(header[8..]);
        "fmt "u8.CopyTo(header[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], PcmFormat);
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], Channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], sampleRate * BlockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], BlockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], BitsPerSample);
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], dataLength);

        pcm16Mono[..dataLength].CopyTo(wav.AsSpan(HeaderSize));
        return wav;
    }
}

/// <summary>
/// Full speech-input state machine matching <c>Forge.App.Speech.SpeechInputController</c>:
/// <list type="bullet">
/// <item><c>Alt+M</c> (<see cref="Toggle"/>): starts recording when Idle/Error, stops and transcribes when Recording.</item>
/// <item><c>Alt+N</c> (<see cref="Cancel"/>): aborts recording or cancels in-flight transcription and returns to Idle.</item>
/// </list>
/// </summary>
internal sealed class ForgeSpeechController : IDisposable
{
    public const string NotConfiguredMessage = "尚未配置语音提供商，请在设置中配置语音接口、模型与 API Key。";

    private readonly Func<ForgeSpeechConfigResult> _configProvider;
    private readonly HttpClient _httpClient;
    private readonly Action<Action> _postToUi;

    private SoundFlowSpeechRecorder? _recorder;
    private Action<float>? _levelHandler;
    private Action? _silenceHandler;
    private CancellationTokenSource? _transcribeCts;
    private volatile int _generation;
    private volatile bool _disposed;

    public ForgeSpeechController(
        Func<ForgeSpeechConfigResult> configProvider,
        HttpClient httpClient,
        Action<Action> postToUi)
    {
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _postToUi = postToUi ?? throw new ArgumentNullException(nameof(postToUi));
    }

    public ForgeSpeechState State { get; private set; } = ForgeSpeechState.Idle;
    public string? ErrorMessage { get; private set; }
    public float Level { get; private set; }

    public event Action? StateChanged;
    public event Action<string>? TranscriptionCompleted;

    public void Toggle()
    {
        if (_disposed)
        {
            return;
        }

        switch (State)
        {
            case ForgeSpeechState.Idle:
            case ForgeSpeechState.Error:
                StartRecording();
                break;
            case ForgeSpeechState.Recording:
                StopAndTranscribe();
                break;
            case ForgeSpeechState.Transcribing:
                // Ignore toggle while transcription is in flight (Alt+N cancels).
                break;
        }
    }

    public void Cancel()
    {
        if (_disposed || State == ForgeSpeechState.Idle)
        {
            return;
        }

        _generation++;
        AbortAndReleaseRecorder();
        CancelTranscription();
        Publish(_generation, ForgeSpeechState.Idle, null, 0f);
    }

    private void StartRecording()
    {
        var id = ++_generation;

        ForgeSpeechConfigResult cfgResult;
        try
        {
            cfgResult = _configProvider();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Publish(id, ForgeSpeechState.Error, ex.Message, 0f);
            return;
        }

        if (cfgResult.Config is null)
        {
            Publish(id, ForgeSpeechState.Error, cfgResult.Problem ?? NotConfiguredMessage, 0f);
            return;
        }

        var recorder = new SoundFlowSpeechRecorder();
        Action<float> onLevel = level => _postToUi(() =>
        {
            if (!_disposed && id == _generation && State == ForgeSpeechState.Recording && ReferenceEquals(_recorder, recorder))
            {
                Level = level;
            }
        });
        Action onSilence = () => _postToUi(() =>
        {
            if (!_disposed && id == _generation && State == ForgeSpeechState.Recording && ReferenceEquals(_recorder, recorder))
            {
                StopAndTranscribe();
            }
        });

        _recorder = recorder;
        _levelHandler = onLevel;
        _silenceHandler = onSilence;
        recorder.LevelChanged += onLevel;
        recorder.SilenceDetected += onSilence;

        // Publish Recording immediately (matching Forge.App SpeechInputController) so Cancel/Toggle during device open works.
        Publish(id, ForgeSpeechState.Recording, null, 0f);

        var micDevice = cfgResult.MicrophoneDevice;
        _ = Task.Run(() =>
        {
            if (_disposed || id != _generation)
            {
                recorder.Dispose();
                return;
            }

            try
            {
                recorder.Start(micDevice);
                if (_disposed || id != _generation)
                {
                    recorder.Abort();
                    recorder.Dispose();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _postToUi(() =>
                {
                    if (ReferenceEquals(_recorder, recorder))
                    {
                        UnsubscribeRecorder(recorder);
                        _recorder = null;
                    }

                    recorder.Dispose();
                    if (!_disposed && id == _generation)
                    {
                        Publish(id, ForgeSpeechState.Error, ex.Message, 0f);
                    }
                });
            }
        });
    }

    private void StopAndTranscribe()
    {
        var current = _recorder;
        if (current is null)
        {
            return;
        }

        var id = _generation;
        UnsubscribeRecorder(current);
        _recorder = null;

        CancelTranscription();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _transcribeCts = cts;
        Publish(id, ForgeSpeechState.Transcribing, null, 0f);

        _ = Task.Run(async () =>
        {
            try
            {
                SpeechAudio audio;
                try
                {
                    audio = current.Stop();
                }
                finally
                {
                    current.Dispose();
                }

                if (_disposed || id != _generation || token.IsCancellationRequested)
                {
                    return;
                }

                if (audio.Wav.Length <= ForgeWavEncoder.HeaderSize)
                {
                    _postToUi(() => Publish(id, ForgeSpeechState.Idle, null, 0f));
                    return;
                }

                var cfgResult = _configProvider();
                if (cfgResult.Config is null)
                {
                    _postToUi(() => Publish(id, ForgeSpeechState.Error, cfgResult.Problem ?? NotConfiguredMessage, 0f));
                    return;
                }

                var transcriber = SpeechTranscribers.Create(cfgResult.Config, _httpClient);
                var text = await transcriber.TranscribeAsync(audio, token).ConfigureAwait(false);

                _postToUi(() =>
                {
                    if (_disposed || id != _generation)
                    {
                        return;
                    }

                    Publish(id, ForgeSpeechState.Idle, null, 0f);
                    var trimmed = text?.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                    {
                        TranscriptionCompleted?.Invoke(trimmed);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                _postToUi(() =>
                {
                    if (!_disposed && id == _generation)
                    {
                        Publish(id, ForgeSpeechState.Idle, null, 0f);
                    }
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _postToUi(() =>
                {
                    if (!_disposed && id == _generation)
                    {
                        Publish(id, ForgeSpeechState.Error, ex.Message, 0f);
                    }
                });
            }
            finally
            {
                Interlocked.CompareExchange(ref _transcribeCts, null, cts);
                cts.Dispose();
            }
        });
    }

    private void Publish(int id, ForgeSpeechState state, string? error, float level)
    {
        if (_disposed || id != _generation)
        {
            return;
        }

        State = state;
        ErrorMessage = error;
        Level = level;
        StateChanged?.Invoke();
    }

    private void UnsubscribeRecorder(SoundFlowSpeechRecorder current)
    {
        if (_levelHandler is not null)
        {
            current.LevelChanged -= _levelHandler;
            _levelHandler = null;
        }

        if (_silenceHandler is not null)
        {
            current.SilenceDetected -= _silenceHandler;
            _silenceHandler = null;
        }
    }

    private void AbortAndReleaseRecorder()
    {
        var current = _recorder;
        _recorder = null;
        if (current is not null)
        {
            UnsubscribeRecorder(current);
            _ = Task.Run(() =>
            {
                try
                {
                    current.Abort();
                }
                finally
                {
                    current.Dispose();
                }
            });
        }
    }

    private void CancelTranscription()
    {
        // Only cancel here; the running Task's finally block owns Dispose() so cts.Token never races Dispose().
        var cts = Interlocked.Exchange(ref _transcribeCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _generation++;
        AbortAndReleaseRecorder();
        CancelTranscription();
    }
}
