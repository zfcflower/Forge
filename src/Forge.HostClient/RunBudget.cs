using System.Diagnostics;

namespace Forge.HostClient;

/// <summary>
/// The wall-clock budget of one <c>run_code</c> script: the time the script actually runs. Waiting for the user to answer
/// an approval card does not count - the script was not running while a card sat in the queue, and a card nobody clicked
/// used to kill the whole run - but a wait is not free either: an abandoned run still ends after
/// <see cref="ApprovalWaitCap"/>, so a forgotten card cannot hold a run forever.
/// <para>Threading: pausing and resuming happen on whichever thread handles the host call; the timer is re-armed on the
/// same cancellation source, which is thread safe.</para>
/// </summary>
internal sealed class RunBudget : IDisposable
{
    /// <summary>Longest single approval wait the budget pauses for; beyond it the run ends like any other timeout.</summary>
    internal static readonly TimeSpan ApprovalWaitCap = TimeSpan.FromMinutes(10);

    private readonly CancellationTokenSource deadline;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TimeSpan budget;
    private readonly TimeSpan approvalWaitCap;
    private readonly Lock gate = new();
    private bool paused;
    private bool disposed;

    /// <param name="budget">How long the script may run.</param>
    /// <param name="lifetime">The run's own token: cancelling it ends the budget with it.</param>
    /// <param name="approvalWaitCap">Longest pause one wait may take; the production value unless a test says otherwise.</param>
    internal RunBudget(TimeSpan budget, CancellationToken lifetime, TimeSpan? approvalWaitCap = null)
    {
        this.budget = budget > TimeSpan.Zero ? budget : TimeSpan.FromMilliseconds(1);
        this.approvalWaitCap = approvalWaitCap is { } cap && cap > TimeSpan.Zero ? cap : ApprovalWaitCap;
        deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        deadline.CancelAfter(this.budget);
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

    /// <summary>True once the budget itself ran out (as opposed to the run or the caller cancelling).</summary>
    internal bool IsExpired => deadline.IsCancellationRequested;

    /// <summary>Stops the clock while the user is being asked; the wait is capped at <see cref="ApprovalWaitCap"/>.</summary>
    internal void Pause()
    {
        lock (gate)
        {
            if (disposed || paused)
            {
                return;
            }

            paused = true;
            clock.Stop();
            deadline.CancelAfter(approvalWaitCap);
        }
    }

    /// <summary>Restarts the clock and re-arms the deadline with what is left of the budget.</summary>
    internal void Resume()
    {
        lock (gate)
        {
            if (disposed || !paused)
            {
                return;
            }

            paused = false;
            clock.Start();
            deadline.CancelAfter(Remaining());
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
            clock.Stop();
            deadline.Dispose();
        }
    }

    /// <summary>What is left of the budget; never zero, because a zero deadline would mean "cancel now".</summary>
    private TimeSpan Remaining()
    {
        var left = budget - clock.Elapsed;
        return left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1);
    }
}
