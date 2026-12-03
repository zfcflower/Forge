using Forge.HostClient;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The script budget a <c>run_code</c> call runs under: waiting for the user to answer an approval card is not the script
/// running, so it must not spend the script's allowance - which is what used to kill a run whose card nobody clicked.
/// The budget is handed a clock the test moves, so these cases prove the accounting instead of waiting for it.
/// </summary>
public sealed class RunBudgetTests
{
    // forge-host-client/R5
    [Fact]
    public void A_paused_budget_outlives_its_budget_and_resumes_with_what_was_left()
    {
        var clock = new Scheduler();
        using var budget = new RunBudget(TimeSpan.FromMilliseconds(300), CancellationToken.None, TimeSpan.FromMinutes(10), clock);
        var token = budget.Token;

        budget.Pause();
        clock.Advance(TimeSpan.FromMilliseconds(700));
        Assert.False(token.IsCancellationRequested);

        budget.Resume();
        Assert.False(budget.IsExpired);

        clock.Advance(TimeSpan.FromMilliseconds(300));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public void A_wait_past_the_cap_still_ends_the_run()
    {
        var clock = new Scheduler();
        using var budget = new RunBudget(TimeSpan.FromSeconds(30), CancellationToken.None, TimeSpan.FromMilliseconds(150), clock);

        budget.Pause();
        clock.Advance(TimeSpan.FromMilliseconds(149));
        Assert.False(budget.IsExpired);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public void A_budget_never_revives_a_run_that_ended()
    {
        var clock = new Scheduler();
        using var lifetime = new CancellationTokenSource();
        using var budget = new RunBudget(TimeSpan.FromSeconds(30), lifetime.Token, timeProvider: clock);
        var token = budget.Token;

        budget.Pause();
        lifetime.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => budget.Token.ThrowIfCancellationRequested());
        budget.Resume();
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public void A_wait_in_progress_counts_toward_the_report()
    {
        // The deadline can fire inside a wait (the forgiveness runs out mid-card). The timeout message still has to say how
        // much of the run was waiting, so what a wait in progress has cost counts before it ends.
        var clock = new Scheduler();
        using var budget = new RunBudget(TimeSpan.FromSeconds(30), CancellationToken.None, TimeSpan.FromMinutes(10), clock);

        Assert.Equal(TimeSpan.Zero, budget.Waited);

        budget.Pause();
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(TimeSpan.FromMinutes(2), budget.Waited);

        budget.Resume();
        Assert.Equal(TimeSpan.FromMinutes(2), budget.Waited);

        budget.Pause();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(3), budget.Waited);
    }

    /// <summary>
    /// A clock no time passes on unless the test moves it, and timers that fire when it does — the budget's whole
    /// contract is about elapsed time, and a real clock would make these cases measure the machine instead.
    /// </summary>
    private sealed class Scheduler : TimeProvider
    {
        private readonly List<ArmedTimer> timers = [];
        private long now;

        /// <summary>One tick per <see cref="TimeSpan"/> tick, so a timestamp difference is the duration itself.</summary>
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new ArmedTimer(this, callback, state, now + dueTime.Ticks);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            now += by.Ticks;
            foreach (var timer in timers.ToArray())
            {
                timer.FireIfDue();
            }
        }

        private sealed class ArmedTimer(Scheduler owner, TimerCallback callback, object? state, long dueAt) : ITimer
        {
            private bool armed = true;

            public void FireIfDue()
            {
                if (!armed || owner.now < dueAt)
                {
                    return;
                }

                armed = false;
                owner.timers.Remove(this);
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) =>
                throw new NotSupportedException("the budget arms a replacement timer instead of moving one");

            public void Dispose()
            {
                armed = false;
                owner.timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
