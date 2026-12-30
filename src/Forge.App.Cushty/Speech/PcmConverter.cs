namespace Forge.App.Cushty.Speech;

/// <summary>
/// Turns what the capture device hands over - interleaved 32-bit float at the device's rate and channel count - into
/// the mono 16 kHz 16-bit PCM the speech providers take: channels averaged, the stream resampled by linear
/// interpolation, each sample scaled to <see cref="short"/>. The resampler keeps its place in the stream between frames,
/// so a recording split into small frames converts exactly as one long buffer would.
/// </summary>
internal sealed class PcmConverter
{
    /// <summary>The sample rate every speech provider is fed at.</summary>
    public const int TargetSampleRate = 16000;

    private readonly int _channels;
    private readonly double _sourceSamplesPerTargetSample;
    private readonly int _samplesPerFrame;
    private double _phase = 1.0;
    private float _previous;

    /// <summary>Creates a converter for a stream of <paramref name="sourceSampleRate"/> hertz, interleaved across <paramref name="sourceChannels"/>.</summary>
    /// <param name="sourceSampleRate">Sample rate of the frames that will be fed in.</param>
    /// <param name="sourceChannels">Channels per frame in the frames that will be fed in.</param>
    public PcmConverter(int sourceSampleRate, int sourceChannels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceChannels);

        _channels = sourceChannels;
        _sourceSamplesPerTargetSample = sourceSampleRate / (double)TargetSampleRate;
        _samplesPerFrame = (int)Math.Ceiling(1 / _sourceSamplesPerTargetSample) + 1;
    }

    /// <summary>
    /// Averages each frame's channels into one mono sample. Returns the number of frames, which is the length of the
    /// slice of <paramref name="mono"/> that was written.
    /// </summary>
    /// <param name="interleaved">The captured samples, channels interleaved.</param>
    /// <param name="channels">Channels per frame in <paramref name="interleaved"/>.</param>
    /// <param name="mono">Receives one sample per frame.</param>
    public static int Downmix(ReadOnlySpan<float> interleaved, int channels, Span<float> mono)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);

        var frames = interleaved.Length / channels;
        if (mono.Length < frames)
        {
            throw new ArgumentException("The destination must hold one sample per frame.", nameof(mono));
        }

        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            for (var channel = 0; channel < channels; channel++)
            {
                sum += interleaved[(frame * channels) + channel];
            }

            mono[frame] = sum / channels;
        }

        return frames;
    }

    /// <summary>
    /// The room <see cref="Resample"/> needs in its destination for <paramref name="sourceFrames"/> mono samples; also
    /// enough for <see cref="Flush"/>.
    /// </summary>
    /// <param name="sourceFrames">Mono samples about to be resampled.</param>
    public int MaxOutputFor(int sourceFrames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceFrames);
        return (sourceFrames + 1) * _samplesPerFrame;
    }

    /// <summary>
    /// Resamples mono samples to <see cref="TargetSampleRate"/> and appends them to <paramref name="destination"/>.
    /// Returns how many samples were written.
    /// </summary>
    /// <param name="mono">Mono samples at the converter's source rate.</param>
    /// <param name="destination">Room for <see cref="MaxOutputFor"/> of <paramref name="mono"/>'s length samples.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is smaller than <see cref="MaxOutputFor"/> asks for.</exception>
    public int Resample(ReadOnlySpan<float> mono, Span<short> destination)
    {
        var capacity = MaxOutputFor(mono.Length);
        if (destination.Length < capacity)
        {
            throw new ArgumentException($"Resampling {mono.Length} samples needs room for {capacity}.", nameof(destination));
        }

        var written = 0;
        foreach (var sample in mono)
        {
            while (_phase < 1.0)
            {
                destination[written++] = ToPcm16(_previous + ((sample - _previous) * (float)_phase));
                _phase += _sourceSamplesPerTargetSample;
            }

            _phase -= 1.0;
            _previous = sample;
        }

        return written;
    }

    /// <summary>
    /// Empties what the stream still holds at its end: the samples that fell between the last captured frame and the
    /// next one, held at the last value. Returns how many samples were written.
    /// </summary>
    /// <param name="destination">Room for <see cref="MaxOutputFor"/> of zero samples.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is smaller than <see cref="MaxOutputFor"/> asks for.</exception>
    public int Flush(Span<short> destination)
    {
        var pending = 0;
        for (var phase = _phase; phase < 1.0; phase += _sourceSamplesPerTargetSample)
        {
            pending++;
        }

        if (destination.Length < pending)
        {
            throw new ArgumentException($"Flushing the stream needs room for {pending} samples.", nameof(destination));
        }

        destination[..pending].Fill(ToPcm16(_previous));
        _phase += pending * _sourceSamplesPerTargetSample;
        return pending;
    }

    private static short ToPcm16(float sample) =>
        (short)Math.Clamp(MathF.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
}
