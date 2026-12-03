namespace Forge.HostClient;

/// <summary>
/// The wall-clock budget of one <c>run_code</c> script: the time the script actually runs. Waiting for the user to answer
/// an approval card does not count - the script was not running while a card sat in the queue, and a card nobody clicked
/// used to kill the whole run - but the forgiveness is bounded per run: once <see cref="ApprovalWaitCap"/> of waiting has
/// been spent, further waits count like running time, so a forgotten card still ends the run.
/// <para>This is the one deadline that decides the run. The Extension Host and the script harness are handed
/// <c>budget + ApprovalWaitCap</c> instead, so their timers are a safety net that can only fire if this one failed to
/// (see forge-host-client "run_code").</para>
/// <para>Threading: several inner calls of one script can wait at once, so waits are counted; the clock stops at the first
/// and starts again only when the last one ends. Pausing and resuming happen on whichever thread handles the host call;
/// the timer is re-armed on the same cancellation source, which is thread safe.</para>
/// </summary>
internal sealed class RunBudget : IDisposable
{
    /// <summary>How much waiting one run is forgiven in total; it is also the margin the downstream timers add.</summary>
    internal static readonly TimeSpan ApprovalWaitCap = TimeSpan.FromMinutes(10);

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

    /// <param name="budget">How long the script may run.</param>
    /// <param name="lifetime">The run's own token: cancelling it ends the budget with it.</param>
    /// <param name="approvalWaitCap">How much waiting this run is forgiven; the production value unless a test says otherwise.</param>
    /// <param name="timeProvider">
    /// The clock and the timer behind the deadline. The production clock unless a test hands in a clock it moves itself:
    /// the budget is a duration, and a test that had to wait it out for real would be measuring the machine instead.
    /// </param>
    internal RunBudget(TimeSpan budget, CancellationToken lifetime, TimeSpan? approvalWaitCap = null, TimeProvider? timeProvider = null)
    {
        this.budget = budget > TimeSpan.Zero ? budget : TimeSpan.FromMilliseconds(1);
        this.approvalWaitCap = approvalWaitCap is { } cap && cap > TimeSpan.Zero ? cap : ApprovalWaitCap;
        time = timeProvider ?? TimeProvider.System;
        deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        startedAt = time.GetTimestamp();
        Arm(this.budget);
    }

    /// <summary>The token a request runs under; cancelled by the budget, the run or disposal.</summary>
    internal CancellationToken Token
    {
        get
        {
            lock (gate)
            {
                return deadline.Token;
            }
        }
    }

    /// <summary>The budget the caller asked for, for the timeout message.</summary>
    internal TimeSpan Duration => budget;

    /// <summary>
    /// How much waiting this run has spent its forgiveness on so far, the wait in progress included: the deadline can fire
    /// inside a wait, and the timeout message has to say how much of the run was waiting rather than only the waits that had
    /// already ended.
    /// </summary>
    internal TimeSpan Waited
    {
        get
        {
            lock (gate)
            {
                return clockStopped ? forgiven + time.GetElapsedTime(waitStarted) : forgiven;
            }
        }
    }

    /// <summary>
    /// True once the budget itself ran out. The deadline is linked to the run's lifetime, so this is also true when the
    /// run (or the turn) was cancelled; the one consumer checks its own token first.
    /// </summary>
    internal bool IsExpired => deadline.IsCancellationRequested;

    /// <summary>Stops the clock while the user is being asked; the wait is bounded by what is left of the forgiveness.</summary>
    internal void Pause()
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
    internal void Resume()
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

    /// <summary>
    /// (Re)arms the deadline on the provider's clock. Disposing the previous timer is what makes this a re-arm rather
    /// than a second deadline, and it is also why a paused run forgives time up to the cap and a resumed one gets its
    /// remainder back.
    /// </summary>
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
            // A callback someone registered on the token threw. The token is cancelled either way, which is the only
            // thing this timer exists to do.
        }
    }
}
