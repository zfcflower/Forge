namespace Forge.App.Tests;

/// <summary>
/// A clock the test advances itself, so an adapter's measured stream span is an exact number instead of a window the wall
/// clock has to land in.<para>
/// The adapters read <see cref="TimeProvider.GetTimestamp"/> in their stream loop; a stream that advances this clock once
/// per frame therefore measures a span of whole steps, whatever the machine is doing. Nothing sleeps to make it true.</para>
/// <para>Timers are one-shot and fire only when the test moves the clock, which is what lets a case prove a bounded wait
/// (a shutdown budget, a retry deadline) without spending the wall clock time it bounds.</para>
/// </summary>
internal sealed class ManualTimeProvider(TimeSpan step, DateTimeOffset? origin = null) : TimeProvider
{
    private readonly DateTimeOffset origin = origin ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly List<ArmedTimer> timers = [];
    private readonly List<TaskCompletionSource> waiters = [];
    private long timestamp;
    private int armedTimers;

    /// <summary>One tick per <see cref="TimeSpan"/> tick: a step of 10 ms is 100 000 of them.</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public TimeSpan Step => step;

    public override DateTimeOffset GetUtcNow() => origin.AddTicks(Interlocked.Read(ref timestamp));

    public override long GetTimestamp() => Interlocked.Read(ref timestamp);

    /// <summary>Moves the clock one step forward, which is what serving one server-sent frame does.</summary>
    public void Advance() => Advance(step);

    /// <summary>Moves the clock by <paramref name="by"/> and fires every timer that has come due, on the calling thread.</summary>
    public void Advance(TimeSpan by)
    {
        var now = Interlocked.Add(ref timestamp, by.Ticks);
        ArmedTimer[] due;
        lock (timers)
        {
            due = [.. timers.Where(timer => timer.IsDue(now))];
            foreach (var timer in due)
            {
                _ = timers.Remove(timer);
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    /// <summary>
    /// Settles once a timer has been armed since the last call: what a case awaits before moving the clock, so it never has
    /// to poll for the other side to reach its wait. Ten seconds is a failure bound, not a delay.
    /// </summary>
    public Task WaitForTimerAsync(CancellationToken cancellationToken)
    {
        lock (timers)
        {
            if (armedTimers > 0)
            {
                armedTimers--;
                return Task.CompletedTask;
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add(waiter);
            return waiter.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    /// <summary>How many timers are still armed; what proves no retry is scheduled after the retry budget ran out.</summary>
    public int ArmedTimerCount
    {
        get
        {
            lock (timers)
            {
                return timers.Count;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan && period != TimeSpan.Zero)
        {
            throw new NotSupportedException("this clock fires one-shot timers only");
        }

        var due = dueTime == Timeout.InfiniteTimeSpan
            ? long.MaxValue
            : Interlocked.Read(ref timestamp) + dueTime.Ticks;
        var timer = new ArmedTimer(this, callback, state, due);
        lock (timers)
        {
            timers.Add(timer);
            if (waiters.Count > 0)
            {
                var waiter = waiters[0];
                waiters.RemoveAt(0);
                waiter.SetResult();
            }
            else
            {
                armedTimers++;
            }
        }

        return timer;
    }

    private sealed class ArmedTimer(ManualTimeProvider owner, TimerCallback callback, object? state, long dueAt) : ITimer
    {
        private int armed = 1;

        public bool IsDue(long now) => Volatile.Read(ref armed) != 0 && now >= dueAt;

        public void Fire()
        {
            if (Interlocked.Exchange(ref armed, 0) != 0)
            {
                callback(state);
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) =>
            throw new NotSupportedException("this clock arms a replacement timer instead of moving one");

        public void Dispose()
        {
            Volatile.Write(ref armed, 0);
            lock (owner.timers)
            {
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
