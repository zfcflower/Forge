namespace Forge.RunCodeHost;

/// <summary>
/// The wall-clock budget of one <c>run_code</c> script: the time the script actually runs. Waiting for the user to answer
/// an approval card does not count, but the forgiveness is bounded per run: once <see cref="ApprovalWaitCap"/> of waiting
/// has been spent, further waits count like running time, so a forgotten card still ends the run.
/// <para>
/// This is the one deadline that decides the run. The worker is handed <c>budget + ApprovalWaitCap</c> as a safety net that
/// can only fire if this one failed to.
/// </para>
/// </summary>
public sealed class RunBudget : IDisposable
{
    /// <summary>How much waiting one run is forgiven in total; it is also the margin the downstream timers add.</summary>
    public static readonly TimeSpan ApprovalWaitCap = TimeSpan.FromMinutes(10);

    private readonly CancellationTokenSource deadline;
    private readonly TimeProvider time;
    private readonly TimeSpan budget;
    private readonly TimeSpan approvalWaitCap;
    private readonly Lock gate = new();
    private ITimer? timer;
    private int waits;
    private bool clockStopped;
    private long waitStarted;
    private TimeSpan elapsed;
    private long startedAt;
    private TimeSpan forgiven;
    private bool disposed;

    public RunBudget(
        TimeSpan budget,
        CancellationToken lifetime,
        TimeSpan? approvalWaitCap = null,
        TimeProvider? timeProvider = null)
    {
        this.budget = budget > TimeSpan.Zero ? budget : TimeSpan.FromMilliseconds(1);
        this.approvalWaitCap = approvalWaitCap is { } cap && cap > TimeSpan.Zero ? cap : ApprovalWaitCap;
        time = timeProvider ?? TimeProvider.System;
        deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        startedAt = time.GetTimestamp();
        Arm(this.budget);
    }

    /// <summary>The token a request runs under; cancelled by the budget, the run or disposal.</summary>
    public CancellationToken Token
    {
        get
        {
            lock (gate)
            {
                return deadline.Token;
            }
        }
    }

    /// <summary>
    /// How much waiting this run has spent its forgiveness on so far, the wait in progress included: the deadline can fire
    /// inside a wait, and the timeout message has to say how much of the run was waiting.
    /// </summary>
    public TimeSpan Waited
    {
        get
        {
            lock (gate)
            {
                return clockStopped ? forgiven + time.GetElapsedTime(waitStarted) : forgiven;
            }
        }
    }

    /// <summary>True once the budget itself ran out or the linked lifetime ended.</summary>
    public bool IsExpired => deadline.IsCancellationRequested;

    /// <summary>Stops the clock while the user is being asked; the wait is bounded by what is left of the forgiveness.</summary>
    public void Pause()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            waits++;
            var left = approvalWaitCap - forgiven;
            if (clockStopped || left <= TimeSpan.Zero)
            {
                return;
            }

            clockStopped = true;
            elapsed += time.GetElapsedTime(startedAt);
            waitStarted = time.GetTimestamp();
            Arm(left);
        }
    }

    /// <summary>Restarts the clock once the last waiting call ended, and re-arms the deadline with what is left of it.</summary>
    public void Resume()
    {
        lock (gate)
        {
            if (disposed || waits == 0)
            {
                return;
            }

            waits--;
            if (!clockStopped || waits > 0)
            {
                return;
            }

            clockStopped = false;
            forgiven += time.GetElapsedTime(waitStarted);
            startedAt = time.GetTimestamp();
            Arm(Remaining());
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (!clockStopped)
            {
                elapsed += time.GetElapsedTime(startedAt);
            }

            timer?.Dispose();
            deadline.Dispose();
        }
    }

    /// <summary>What is left of the budget; never zero, because a zero deadline would mean "cancel now".</summary>
    private TimeSpan Remaining()
    {
        var left = budget - Elapsed();
        return left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1);
    }

    /// <summary>The running time so far: the stretches that already ended, plus the one in progress when there is one.</summary>
    private TimeSpan Elapsed() => clockStopped ? elapsed : elapsed + time.GetElapsedTime(startedAt);

    private void Arm(TimeSpan delay)
    {
        timer?.Dispose();
        timer = time.CreateTimer(static state => ((RunBudget)state!).Expire(), this, delay, Timeout.InfiniteTimeSpan);
    }

    private void Expire()
    {
        try
        {
            deadline.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed while the timer was already firing: there is no budget left to expire.
        }
        catch (AggregateException)
        {
            // A callback someone registered on the token threw. The token is cancelled either way.
        }
    }
}
