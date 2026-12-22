using System.Buffers.Binary;
using System.Text;
using Forge.App.Speech;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The pure half of speech capture: the WAV header a provider reads, the silence count that ends a recording nobody is
/// speaking into, and the conversion from what the sound card hands over to the mono 16 kHz PCM a provider expects.
/// None of it needs a microphone, so the numbers are exact rather than plausible - a header field one byte off or a
/// resampler that drifts is what a provider rejects or mishears.
/// </summary>
public sealed class SpeechRecorderTests
{
    private const int Rate = 16000;

    [Fact]
    public void A_wav_header_is_the_canonical_44_byte_riff_layout()
    {
        byte[] samples = [0x01, 0x00, 0x02, 0x00];

        var wav = WavEncoder.Encode(samples, Rate);

        Assert.Equal(48, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4))); // the chunk size counts what follows it
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(16)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(20))); // WAVE_FORMAT_PCM
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(22))); // one channel
        Assert.Equal(Rate, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(Rate * 2, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(28))); // bytes per second of playback
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(32))); // bytes per frame
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        Assert.Equal(samples, wav[44..]);
    }

    [Fact]
    public void An_empty_recording_still_encodes_a_valid_44_byte_wav()
    {
        var wav = WavEncoder.Encode([], 8000);

        Assert.Equal(44, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal(8000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(28)));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
    }

    [Fact]
    public void Half_a_sample_or_a_zero_rate_is_refused()
    {
        Assert.Throws<ArgumentException>(() => WavEncoder.Encode([0x01], Rate));
        Assert.Throws<ArgumentOutOfRangeException>(() => WavEncoder.Encode([], 0));
    }

    [Fact]
    public void Loud_frames_are_never_silent_and_never_report()
    {
        var detector = new SilenceDetector(Rate);
        var loud = new short[Rate];
        Array.Fill(loud, (short)400);

        for (var second = 0; second < 60; second++)
        {
            Assert.False(detector.Process(loud));
            Assert.False(detector.IsSilent);
        }

        Assert.Equal(0, detector.SilentSamples);
    }

    [Fact]
    public void The_documented_threshold_is_where_a_frame_turns_from_silent_to_audible()
    {
        var detector = new SilenceDetector(Rate);
        var frame = new short[16];

        // 327 is 0.01 x Int16.MaxValue rounded down: the loudest sample still under SilenceThreshold.
        Array.Fill(frame, (short)327);
        Assert.False(detector.Process(frame));
        Assert.True(detector.IsSilent);
        Assert.Equal(16, detector.SilentSamples);

        // One step louder, in one sample out of sixteen, is a voice and not a noise floor.
        Array.Fill(frame, (short)0);
        frame[9] = 328;
        Assert.False(detector.Process(frame));
        Assert.False(detector.IsSilent);
        Assert.Equal(0, detector.SilentSamples);
    }

    [Fact]
    public void Thirty_seconds_of_silence_reports_on_the_sample_that_completes_it_and_only_once()
    {
        var detector = new SilenceDetector(Rate);
        var second = new short[Rate];

        for (var elapsed = 0; elapsed < 29; elapsed++)
        {
            Assert.False(detector.Process(second));
        }

        // One sample short of the boundary: still waiting, and the count is what it says.
        Assert.False(detector.Process(second.AsSpan(0, Rate - 1)));
        Assert.Equal(479_999, detector.SilentSamples);
        Assert.True(detector.IsSilent);

        Assert.True(detector.Process(second.AsSpan(0, 1)));
        Assert.Equal(480_000, detector.SilentSamples);

        // Silence that keeps going is the same silence: the controller is told once, not every frame.
        for (var elapsed = 0; elapsed < 5; elapsed++)
        {
            Assert.False(detector.Process(second));
        }
    }

    [Fact]
    public void A_loud_frame_after_29_seconds_of_silence_restarts_the_count()
    {
        var detector = new SilenceDetector(Rate);
        var silent = new short[Rate];
        var loud = new short[Rate];
        Array.Fill(loud, (short)328);

        for (var elapsed = 0; elapsed < 29; elapsed++)
        {
            Assert.False(detector.Process(silent));
        }

        Assert.False(detector.Process(loud));
        Assert.False(detector.IsSilent);
        Assert.Equal(0, detector.SilentSamples);

        // The whole thirty seconds has to be silent again - the 29 that came before the word do not count.
        for (var elapsed = 0; elapsed < 29; elapsed++)
        {
            Assert.False(detector.Process(silent));
        }

        Assert.True(detector.Process(silent));
    }

    [Fact]
    public void The_stretch_is_counted_in_samples_of_the_stream_it_was_given()
    {
        var detector = new SilenceDetector(8000, silenceSeconds: 2);
        var silent = new short[8000];

        Assert.False(detector.Process(silent));
        Assert.True(detector.Process(silent));
        Assert.False(detector.Process(silent));
    }

    [Fact]
    public void A_mono_stream_already_at_16_khz_comes_out_as_the_same_samples_in_int16()
    {
        var converter = new PcmConverter(Rate, 1);

        var pcm = Convert(converter, [0f, 0.25f, -0.25f, 1f], channels: 1);

        Assert.Equal<short[]>([0, 8192, -8192, 32767], pcm);
    }

    [Fact]
    public void Channels_are_averaged_into_one()
    {
        var mono = new float[2];

        var frames = PcmConverter.Downmix([1f, 0f, -1f, -1f], channels: 2, mono);

        Assert.Equal(2, frames);
        Assert.Equal(0.5f, mono[0]);
        Assert.Equal(-1f, mono[1]);
    }

    [Fact]
    public void Forty_eight_kilohertz_stereo_becomes_sixteen_kilohertz_mono_one_sample_in_three()
    {
        var converter = new PcmConverter(48000, 2);
        var frames = 48;
        var interleaved = new float[frames * 2];
        for (var frame = 0; frame < frames; frame++)
        {
            interleaved[frame * 2] = frame / 64f;
            interleaved[(frame * 2) + 1] = frame / 64f;
        }

        var pcm = Convert(converter, interleaved, channels: 2);

        // 48 frames at 48 kHz are 16 at 16 kHz, taken at source frames 0, 3, 6 ... 45 - a third of the rate, one sample
        // in three. Each carries the mono average of its two channels at frame/64 full scale, so the k-th sample is
        // round(k * 3 / 64 * 32767): the step is 1535.953125 and half of it lands either side of the rounding point.
        Assert.Equal(16, pcm.Length);
        Assert.Equal<short[]>(
            [0, 1536, 3072, 4608, 6144, 7680, 9216, 10752, 12288, 13824, 15360, 16895, 18431, 19967, 21503, 23039],
            pcm);
    }

    [Fact]
    public void Resampling_split_across_calls_produces_the_same_samples_as_one_buffer()
    {
        const int frames = 480;
        var interleaved = new float[frames * 2];
        for (var frame = 0; frame < frames; frame++)
        {
            interleaved[frame * 2] = MathF.Sin(frame * 0.05f);
            interleaved[(frame * 2) + 1] = MathF.Cos(frame * 0.05f);
        }

        var whole = Convert(new PcmConverter(48000, 2), interleaved, 2);

        var split = new PcmConverter(48000, 2);
        var mono = new float[frames];
        Assert.Equal(frames, PcmConverter.Downmix(interleaved, 2, mono));
        var pcm = new short[split.MaxOutputFor(frames) + 8];
        var written = 0;
        var half = frames / 2;
        written += split.Resample(mono.AsSpan(0, half), pcm.AsSpan(written));
        written += split.Resample(mono.AsSpan(half), pcm.AsSpan(written));
        written += split.Flush(pcm.AsSpan(written));

        Assert.Equal(whole, pcm[..written]);
    }

    [Fact]
    public async Task Stopping_a_recorder_that_never_started_returns_a_valid_empty_wav()
    {
        using var recorder = new SoundFlowSpeechRecorder();

        var audio = await recorder.StopAsync();

        Assert.Equal(16_000, audio.SampleRate);
        Assert.Equal(1, audio.Channels);
        Assert.Equal(WavEncoder.HeaderSize, audio.Wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(audio.Wav, 0, 4));
    }

    [Fact]
    public void Aborting_and_disposing_a_recorder_that_never_started_is_harmless()
    {
        var recorder = new SoundFlowSpeechRecorder();

        var failure = Record.Exception(() =>
        {
            recorder.Abort();
            recorder.Dispose();
            recorder.Dispose();
        });

        Assert.Null(failure);
    }

    /// <summary>Feeds <paramref name="interleaved"/> through a whole stream - downmix, resample and the end-of-stream
    /// flush - the way the recorder does frame by frame.</summary>
    private static short[] Convert(PcmConverter converter, float[] interleaved, int channels)
    {
        var mono = new float[interleaved.Length / channels];
        var frames = PcmConverter.Downmix(interleaved, channels, mono);
        Assert.Equal(interleaved.Length / channels, frames);

        var pcm = new short[converter.MaxOutputFor(frames) + 8];
        var written = converter.Resample(mono, pcm);
        written += converter.Flush(pcm.AsSpan(written));
        return pcm[..written];
    }
}