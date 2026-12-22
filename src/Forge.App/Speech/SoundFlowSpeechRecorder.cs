using System.Buffers;
using System.Buffers.Binary;
using Forge.App.Logging;
using Forge.Core.Speech;
using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Structs;
using ZLogger;

namespace Forge.App.Speech;

/// <summary>
/// Records a microphone through SoundFlow's MiniAudio engine for speech input.
/// <para>
/// The capture device is opened at 48 kHz stereo 32-bit float - what desktop audio stacks offer natively, so miniaudio
/// has the least to convert - and <see cref="PcmConverter"/> turns every captured frame into the mono 16 kHz 16-bit PCM
/// the providers take. Frames arrive on miniaudio's audio thread, and the level and the silence count are read from
/// those samples rather than from a clock.
/// </para>
/// </summary>
internal sealed class SoundFlowSpeechRecorder : ISpeechRecorder
{
    /// <summary>
    /// What the capture device is asked for. miniaudio converts whatever the hardware really runs at into this format,
    /// so the recording still works when a device refuses it; the conversion to 16 kHz mono happens in
    /// <see cref="PcmConverter"/> either way.
    /// </summary>
    private static readonly AudioFormat CaptureFormat = new()
    {
        SampleRate = 48000,
        Channels = 2,
        Format = SampleFormat.F32,
        Layout = ChannelLayout.Stereo,
    };

    private readonly object _gate = new();

    private MiniAudioEngine? _engine;
    private AudioCaptureDevice? _device;
    private AudioProcessCallback? _audioProcessed;
    private PcmConverter? _converter;
    private SilenceDetector? _silence;
    private ArrayBufferWriter<byte>? _pcm;
    private float[] _monoScratch = [];
    private short[] _pcmScratch = [];
    private int _channels;
    private bool _recording;
    private bool _disposed;

    /// <inheritdoc />
    public event Action<float>? LevelChanged;

    /// <inheritdoc />
    public event Action? SilenceDetected;

    /// <summary>
    /// The microphones this machine exposes. Empty when the platform offers none; a failure to ask is logged and also
    /// reads as empty, so the settings list can always be drawn.
    /// </summary>
    public static IReadOnlyList<SpeechInputDevice> Devices()
    {
        try
        {
            using var engine = new MiniAudioEngine();
            return [.. engine.CaptureDevices.Select(static device => new SpeechInputDevice(device.Name, device.Name))];
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogWarning($"could not enumerate capture devices: {exception.Message}");
            return [];
        }
    }

    /// <inheritdoc />
    public Task StartAsync(string? deviceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A second start replaces the first: the abandoned take is discarded, never mixed into the new one.
        EndSession(collect: false);

        MiniAudioEngine engine;
        try
        {
            engine = new MiniAudioEngine();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new SpeechRecordingException("The audio engine could not be started.", exception);
        }

        AudioCaptureDevice device;
        try
        {
            device = engine.InitializeCaptureDevice(SelectDevice(engine, deviceId), CaptureFormat);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Release(engine);
            throw new SpeechRecordingException(
                deviceId is null ? "The microphone could not be opened." : $"The microphone '{deviceId}' could not be opened.",
                exception);
        }

        // SoundFlow's callback takes a writable span; the recorder only reads it, so the handler takes a read-only one and
        // this delegate is the one adapter between the two - kept so the same instance can be unsubscribed again.
        AudioProcessCallback audioProcessed = (samples, capability) => OnAudioProcessed(samples, capability);

        lock (_gate)
        {
            _engine = engine;
            _device = device;
            _audioProcessed = audioProcessed;
            _channels = device.Format.Channels;
            _converter = new PcmConverter(device.Format.SampleRate, _channels);
            _silence = new SilenceDetector(PcmConverter.TargetSampleRate);
            _pcm = new ArrayBufferWriter<byte>();
            _pcmScratch = new short[_converter.MaxOutputFor(0)];
            _recording = true;
        }

        device.OnAudioProcessed += audioProcessed;
        try
        {
            device.Start();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            EndSession(collect: false);
            throw new SpeechRecordingException("The microphone could not be started.", exception);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<SpeechAudio> StopAsync()
    {
        var pcm = EndSession();
        var wav = WavEncoder.Encode(pcm, PcmConverter.TargetSampleRate);
        return Task.FromResult(new SpeechAudio(wav, PcmConverter.TargetSampleRate, 1));
    }

    /// <inheritdoc />
    public void Abort() => EndSession(collect: false);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        EndSession(collect: false);
    }

    /// <summary>
    /// Takes one captured frame from miniaudio's audio thread: turns the interleaved float samples into mono 16 kHz
    /// 16-bit PCM, appends them to the take, and drives the level and the silence count. The samples are copied before
    /// this returns - the buffer belongs to miniaudio and is reused.
    /// </summary>
    private void OnAudioProcessed(ReadOnlySpan<float> samples, Capability capability)
    {
        var level = 0f;
        var silent = false;

        try
        {
            lock (_gate)
            {
                if (!_recording)
                {
                    return;
                }

                var frames = samples.Length / _channels;
                if (frames == 0)
                {
                    return;
                }

                EnsureScratch(frames);
                var mono = PcmConverter.Downmix(samples, _channels, _monoScratch);
                var written = _converter!.Resample(_monoScratch.AsSpan(0, mono), _pcmScratch);
                var pcm = _pcmScratch.AsSpan(0, written);
                Append(_pcm!, pcm);
                level = Peak(pcm);
                silent = _silence!.Process(pcm);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An exception escaping into miniaudio's callback would take the audio thread down; the frame is dropped and
            // logged, and the take keeps the frames around it.
            AppLogs.Speech.ZLogError($"dropped a captured audio frame: {exception.Message}");
            return;
        }

        // Raised outside the lock: a subscriber is free to stop the recording from its handler.
        Notify(level, silent);
    }

    /// <summary>
    /// Ends the take and returns its mono 16-bit PCM - empty when nothing was recording or when
    /// <paramref name="collect"/> is false and the audio is being thrown away. The resampler's tail is flushed while the
    /// stream is still ours, and the engine is released after the lock is dropped: miniaudio's stop waits for the
    /// callback in flight, so releasing it while holding the lock the callback takes would wait for a thread that is
    /// waiting for the lock.
    /// </summary>
    private byte[] EndSession(bool collect = true)
    {
        byte[] pcm;
        AudioCaptureDevice? device;
        AudioProcessCallback? audioProcessed;
        MiniAudioEngine? engine;

        lock (_gate)
        {
            _recording = false;
            device = _device;
            audioProcessed = _audioProcessed;
            engine = _engine;
            _device = null;
            _audioProcessed = null;
            _engine = null;

            if (_converter is not null && _pcm is not null)
            {
                var capacity = _converter.MaxOutputFor(0);
                if (_pcmScratch.Length < capacity)
                {
                    _pcmScratch = new short[capacity];
                }

                Append(_pcm, _pcmScratch.AsSpan(0, _converter.Flush(_pcmScratch)));
            }

            pcm = collect ? _pcm?.WrittenSpan.ToArray() ?? [] : [];
            _converter = null;
            _silence = null;
            _pcm = null;
        }

        if (device is not null && audioProcessed is not null)
        {
            device.OnAudioProcessed -= audioProcessed;
        }

        // One engine owns the one device it opened, and disposing it stops and uninitialises that device.
        if (engine is not null)
        {
            Release(engine);
        }

        return pcm;
    }

    private void EnsureScratch(int frames)
    {
        if (_monoScratch.Length < frames)
        {
            _monoScratch = new float[frames];
        }

        var capacity = _converter!.MaxOutputFor(frames);
        if (_pcmScratch.Length < capacity)
        {
            _pcmScratch = new short[capacity];
        }
    }

    private void Notify(float level, bool silence)
    {
        if (LevelChanged is { } levelChanged)
        {
            try
            {
                levelChanged(level);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Speech.ZLogWarning($"a speech level subscriber failed: {exception.Message}");
            }
        }

        if (silence && SilenceDetected is { } silenceDetected)
        {
            try
            {
                silenceDetected();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Speech.ZLogWarning($"a speech silence subscriber failed: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// The device <paramref name="deviceId"/> names, or null for the system default. An id the machine no longer
    /// offers - the microphone was unplugged after the list was drawn - records from the default instead of failing.
    /// </summary>
    private static SoundFlow.Structs.DeviceInfo? SelectDevice(MiniAudioEngine engine, string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        foreach (var device in engine.CaptureDevices)
        {
            if (string.Equals(device.Name, deviceId, StringComparison.Ordinal))
            {
                return device;
            }
        }

        return null;
    }

    private static void Release(MiniAudioEngine engine)
    {
        try
        {
            engine.Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Speech.ZLogWarning($"releasing the audio engine failed: {exception.Message}");
        }
    }

    private static void Append(ArrayBufferWriter<byte> destination, ReadOnlySpan<short> pcm)
    {
        if (pcm.IsEmpty)
        {
            return;
        }

        var bytes = destination.GetSpan(pcm.Length * 2);
        for (var index = 0; index < pcm.Length; index++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes[(2 * index)..], pcm[index]);
        }

        destination.Advance(pcm.Length * 2);
    }

    /// <summary>The frame's peak as a fraction of full scale, 0 to 1.</summary>
    private static float Peak(ReadOnlySpan<short> pcm)
    {
        var peak = 0;
        foreach (var sample in pcm)
        {
            var magnitude = Math.Abs((int)sample);
            if (magnitude > peak)
            {
                peak = magnitude;
            }
        }

        return peak / 32768f;
    }
}