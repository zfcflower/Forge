namespace Forge.App.Cushty.Speech;

/// <summary>
/// Watches a mono 16-bit PCM stream for a stretch of continuous silence. It counts samples and reads no clock, so the
/// duration it applies is exact and a test can make thirty seconds happen in a loop instead of in thirty seconds.
/// </summary>
internal sealed class SilenceDetector
{
    /// <summary>
    /// Peak amplitude, as a fraction of full scale, below which audio counts as silence: a microphone that is muted, gone
    /// or hearing only its own noise floor never reaches 1% of full scale.
    /// </summary>
    public const float SilenceThreshold = 0.01f;

    /// <summary>How long the stream has to stay under <see cref="SilenceThreshold"/> before it reports.</summary>
    public const double DefaultSilenceSeconds = 30;

    private readonly int _durationSamples;
    private readonly int _peakThreshold;
    private bool _reported;

    /// <summary>Creates a detector over a stream of <paramref name="sampleRate"/> hertz mono 16-bit PCM.</summary>
    /// <param name="sampleRate">Samples per second of the stream that will be fed in.</param>
    /// <param name="silenceSeconds">How long continuous silence has to last before it reports.</param>
    /// <param name="threshold">Peak amplitude, as a fraction of full scale, under which a sample counts as silent.</param>
    public SilenceDetector(int sampleRate, double silenceSeconds = DefaultSilenceSeconds, float threshold = SilenceThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(silenceSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threshold);

        _durationSamples = (int)Math.Round(sampleRate * silenceSeconds);
        _peakThreshold = Math.Clamp((int)MathF.Floor(threshold * short.MaxValue), 0, short.MaxValue);
    }

    /// <summary>Samples of unbroken silence counted since the last frame that carried voice.</summary>
    public int SilentSamples { get; private set; }

    /// <summary>Whether the frame fed in last was silent; false before the first frame.</summary>
    public bool IsSilent { get; private set; }

    /// <summary>
    /// Feeds one frame of mono 16-bit PCM and returns true on the frame that completes the configured duration of
    /// silence - once per stretch: more silence after that reports nothing until a frame carries voice again, which
    /// resets the count.
    /// </summary>
    /// <param name="monoPcm16">The frame's samples.</param>
    public bool Process(ReadOnlySpan<short> monoPcm16)
    {
        var silent = true;
        foreach (var sample in monoPcm16)
        {
            if (Math.Abs((int)sample) > _peakThreshold)
            {
                silent = false;
                break;
            }
        }

        IsSilent = silent;
        if (!silent)
        {
            SilentSamples = 0;
            _reported = false;
            return false;
        }

        SilentSamples = (int)Math.Min((long)SilentSamples + monoPcm16.Length, int.MaxValue);
        if (_reported || SilentSamples < _durationSamples)
        {
            return false;
        }

        _reported = true;
        return true;
    }
}
