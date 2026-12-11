using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The local budget has no settings: it is whatever the provider reported, and a provider that reported nothing is not paced
/// at all (forge-core-providers「按提供商限速」). The automation spacing is derived the same way — one request out of the
/// provider's own minute budget, or the 30 → 20 → 10 s ladder while it has said nothing. Pinned because both are the whole
/// point of removing the manual numbers: inventing one would silently change how fast every turn may leave.
/// </summary>
public sealed class ProviderRateLimiterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_provider_that_reported_nothing_is_not_paced()
    {
        var limiter = new ProviderRateLimiter();

        // No reading, no ceiling: fifty requests leave back to back, which is what "the wire is the policy" means.
        for (var index = 0; index < 50; index++)
        {
            Assert.Equal(RateLimitDecision.Authorized, limiter.Acquire("gemini", 250_000, out _));
        }
    }

    [Fact]
    public void A_reported_minute_limit_becomes_the_local_budget()
    {
        var limiter = new ProviderRateLimiter();
        limiter.Observe("gw", new ProviderRateLimit(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
        {
            Throttle = new ProviderThrottle(RequestLimit: 2, RequestRemaining: 1, RequestResetAt: Now.AddMinutes(1), TokenLimit: null, TokenRemaining: null, TokenResetAt: null),
        }, Now);

        // The first response reported "one of two left": the local budget starts from there, so one request passes and the
        // next is told to wait — the same answer the server would give, one round trip earlier.
        Assert.Equal(RateLimitDecision.Authorized, limiter.Acquire("gw", 0, out _));
        Assert.Equal(RateLimitDecision.Wait, limiter.Acquire("gw", 0, out var wait));
        Assert.True(wait > TimeSpan.Zero, "a bucket with a refill rate has a real wait");
    }

    [Fact]
    public void A_rejected_window_holds_the_provider_until_it_resets()
    {
        var limiter = new ProviderRateLimiter();
        var reset = Now.AddMinutes(30);
        limiter.Observe(
            "anthropic",
            new ProviderRateLimit(1, reset, RateLimitStatus.Rejected, null, null, RateLimitStatus.Unknown, RateLimitWindow.FiveHour, RateLimitStatus.Allowed),
            Now);

        // Nothing this account sends can succeed before the window comes back, so the budget itself says "wait until then".
        Assert.Equal(RateLimitDecision.Wait, limiter.Acquire("anthropic", 0, out var wait));
        AssertClose(reset - Now, wait);
    }

    [Fact]
    public void Automated_resumes_are_spaced_by_the_reported_budget_or_the_ladder()
    {
        var limiter = new ProviderRateLimiter();

        // Nothing reported: each reservation lands one gap after the previous one — 30 s, then 20 s, then 10 s for every
        // resume after that. The returned wait is the slot itself, so the *differences* are the spacing.
        var silent = new List<TimeSpan>();
        for (var index = 0; index < 5; index++)
        {
            silent.Add(limiter.ReserveAutomationSlot("silent"));
        }

        Assert.Equal(TimeSpan.Zero, silent[0]);
        AssertClose(TimeSpan.FromSeconds(30), silent[1] - silent[0]);
        AssertClose(TimeSpan.FromSeconds(20), silent[2] - silent[1]);
        AssertClose(TimeSpan.FromSeconds(10), silent[3] - silent[2]);
        AssertClose(TimeSpan.FromSeconds(10), silent[4] - silent[3]);

        // A provider that reported 10 requests a minute is spaced by one of them: six seconds.
        limiter.Observe("reported", new ProviderRateLimit(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
        {
            Throttle = new ProviderThrottle(RequestLimit: 10, RequestRemaining: 10, RequestResetAt: null, TokenLimit: null, TokenRemaining: null, TokenResetAt: null),
        }, Now);
        var reported = limiter.ReserveAutomationSlot("reported");
        var next = limiter.ReserveAutomationSlot("reported");
        Assert.Equal(TimeSpan.Zero, reported);
        AssertClose(TimeSpan.FromSeconds(6), next - reported);
    }

    [Fact]
    public void A_reported_limit_takes_over_the_spacing_and_a_room_left_reading_releases_the_hold()
    {
        var limiter = new ProviderRateLimiter();
        var reset = Now.AddMinutes(40);

        // A rejected window parks the provider until it comes back.
        limiter.Observe(
            "gw",
            new ProviderRateLimit(1, reset, RateLimitStatus.Rejected, null, null, RateLimitStatus.Unknown, RateLimitWindow.FiveHour, RateLimitStatus.Allowed),
            Now);
        Assert.Equal(RateLimitDecision.Wait, limiter.Acquire("gw", 0, out _));

        // Walking the ladder first, so the reset below is observable: 30 s into the ladder, then the signal arrives.
        limiter.ReserveAutomationSlot("gw");
        var second = limiter.ReserveAutomationSlot("gw");
        AssertClose(TimeSpan.FromSeconds(30), second);

        // The next reading says the account has room again: the hold is gone — a request is authorized again, which is the
        // only observable thing about it — and the spacing becomes one request out of the reported budget.
        limiter.Observe("gw", new ProviderRateLimit(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
        {
            Throttle = new ProviderThrottle(RequestLimit: 20, RequestRemaining: 18, RequestResetAt: null, TokenLimit: null, TokenRemaining: null, TokenResetAt: null),
        }, Now);
        Assert.Equal(RateLimitDecision.Authorized, limiter.Acquire("gw", 0, out _));

        var afterSignal = limiter.ReserveAutomationSlot("gw");
        var spaced = limiter.ReserveAutomationSlot("gw");
        AssertClose(TimeSpan.FromSeconds(3), spaced - afterSignal);
    }

    /// <summary>Timestamp arithmetic rounds to the clock's frequency, so a stored instant comes back within a tick budget.</summary>
    private static void AssertClose(TimeSpan expected, TimeSpan actual)
    {
        Assert.InRange(actual, expected - TimeSpan.FromMilliseconds(100), expected + TimeSpan.FromMilliseconds(100));
    }
}
