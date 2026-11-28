namespace Forge.App.Tests;

/// <summary>
/// A clock the test advances itself, so an adapter's measured stream span is an exact number instead of a window the wall
/// clock has to land in.<para>
/// The adapters read <see cref="TimeProvider.GetTimestamp"/> in their stream loop; a stream that advances this clock once
/// per frame therefore measures a span of whole steps, whatever the machine is doing. Nothing sleeps to make it true.</para>
/// </summary>
internal sealed class ManualTimeProvider(TimeSpan step) : TimeProvider
{
    private long timestamp;

    /// <summary>One tick per <see cref="TimeSpan"/> tick: a step of 10 ms is 100 000 of them.</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public TimeSpan Step => step;

    public override long GetTimestamp() => Interlocked.Read(ref timestamp);

    /// <summary>Moves the clock one step forward, which is what serving one server-sent frame does.</summary>
    public void Advance() => Interlocked.Add(ref timestamp, step.Ticks);
}
