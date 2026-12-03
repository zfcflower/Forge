using Forge.HostClient;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The script budget a <c>run_code</c> call runs under: waiting for the user to answer an approval card is not the script
/// running, so it must not spend the script's allowance - which is what used to kill a run whose card nobody clicked.
/// </summary>
public sealed class RunBudgetTests
{
    [Fact]
    public async Task A_paused_budget_outlives_its_wall_clock_budget_and_resumes_with_what_was_left()
    {
        using var budget = new RunBudget(TimeSpan.FromMilliseconds(300), CancellationToken.None, TimeSpan.FromMinutes(10));
        var token = budget.Token;

        budget.Pause();
        await Task.Delay(TimeSpan.FromMilliseconds(700), TestContext.Current.CancellationToken);
        Assert.False(token.IsCancellationRequested);

        budget.Resume();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Task.Delay(Timeout.InfiniteTimeSpan, token));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public async Task A_wait_past_the_cap_still_ends_the_run()
    {
        using var budget = new RunBudget(TimeSpan.FromSeconds(30), CancellationToken.None, TimeSpan.FromMilliseconds(150));
        var token = budget.Token;

        budget.Pause();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Task.Delay(Timeout.InfiniteTimeSpan, token));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public async Task A_budget_never_revives_a_run_that_ended()
    {
        using var lifetime = new CancellationTokenSource();
        using var budget = new RunBudget(TimeSpan.FromSeconds(30), lifetime.Token);
        var token = budget.Token;

        budget.Pause();
        await lifetime.CancelAsync();

        Assert.ThrowsAny<OperationCanceledException>(() => budget.Token.ThrowIfCancellationRequested());
        budget.Resume();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Task.Delay(Timeout.InfiniteTimeSpan, token));
    }
}
