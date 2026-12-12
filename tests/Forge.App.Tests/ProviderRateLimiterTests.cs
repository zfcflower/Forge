using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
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

    // forge-core-providers/R9
    [Fact]
    public void A_budget_that_meters_tokens_asks_for_a_figure_it_was_not_given()
    {
        var limiter = new ProviderRateLimiter();
        limiter.Observe("gemini", Throttle(requestLimit: 1, tokenLimit: 1_000), Now);

        // No cost and a token ceiling: the budget cannot price the request, so the answer is "estimate it", not "send it".
        Assert.Equal(RateLimitDecision.Estimate, limiter.Acquire("gemini", 0, out _));

        // Asking costs nothing: the single request slot and the whole token budget are still there, which is what makes the
        // caller's retry with a figure exactly one charge rather than a charge on top of an unanswered one.
        Assert.Equal(RateLimitDecision.Authorized, limiter.Acquire("gemini", 400, out _));
        Assert.Equal(RateLimitDecision.Wait, limiter.Acquire("gemini", 400, out _));
    }

    // forge-core-providers/R9
    [Fact]
    public void A_budget_that_reported_no_token_ceiling_prices_nothing()
    {
        var limiter = new ProviderRateLimiter();
        limiter.Observe("gemini", Throttle(requestLimit: 10, tokenLimit: null), Now);

        // The token dimension was never reported, so it is not metered: a cost of zero is simply a request that costs no
        // tokens, and asking for an estimate here would be the walk R9 rules out.
        Assert.Equal(RateLimitDecision.Authorized, limiter.Acquire("gemini", 0, out _));
    }

    // forge-core-providers/R9
    [Fact]
    public async Task A_budget_that_cannot_meter_tokens_never_walks_the_prompt()
    {
        var request = new ChatRequest(
            "system prompt",
            [new ToolDefinition("read", "reads a file", "{}")],
            [ChatMessage.User("look at the failing test"), ChatMessage.Assistant("I will")],
            new ModelSettings("gemini-3"));

        // A provider that reported a request ceiling and nothing about tokens: the token dimension is never charged, so the
        // walk over the prompt - the largest structure a turn holds - must not happen at all.
        var unmeteredLimiter = new ProviderRateLimiter();
        unmeteredLimiter.Observe("gemini", Throttle(requestLimit: 10, tokenLimit: null), Now);
        var unmetered = new CountingCounter();
        await DrainAsync(new RetryingChatProvider(new AnsweringProvider(), unmeteredLimiter, tokenCounter: unmetered), request);
        Assert.Equal(0, unmetered.TextWalks);
        Assert.Equal(0, unmetered.MessageWalks);

        // The same request once the provider reported a token ceiling: the prompt is walked, once, so the zero above is the
        // ceiling's absence and not a counter that was never called. How many strings one estimate costs belongs to the
        // counter, not to this test - the "at most once per request" half lives in the retry test below, where there are three
        // attempts to tell one estimate from two.
        var meteredLimiter = new ProviderRateLimiter();
        meteredLimiter.Observe("gemini", Throttle(requestLimit: 10, tokenLimit: 1_000_000), Now);
        var metered = new CountingCounter();
        await DrainAsync(new RetryingChatProvider(new AnsweringProvider(), meteredLimiter, tokenCounter: metered), request);
        Assert.Equal(1, metered.MessageWalks);
        Assert.True(metered.TextWalks > 0, "a metered budget walks the prompt");
    }

    // forge-core-providers/R9
    [Fact]
    public async Task A_ceiling_first_reported_by_a_refused_attempt_meters_the_retry()
    {
        var request = new ChatRequest(
            "system prompt",
            [new ToolDefinition("read", "reads a file", "{}")],
            [ChatMessage.User("look at the failing test"), ChatMessage.Assistant("I will")],
            new ModelSettings("gemini-3"));

        // An account on its first request: nothing reported yet, so the first attempt is not metered. Its refusal is the first
        // place the token ceiling appears - and from there the request is metered like any other, which is the only way the
        // retry pays for the prompt it re-sends instead of taking a free request out of the account's budget. Two refusals, so
        // two attempts run with the ceiling already known: that is what makes a second estimate visible.
        var limiter = new ProviderRateLimiter();
        var counter = new CountingCounter();
        var inner = new ThrottledTwiceProvider();
        var provider = new RetryingChatProvider(
            inner,
            limiter,
            delayAsync: static (_, _) => ValueTask.CompletedTask,
            tokenCounter: counter);

        await DrainAsync(provider, request);

        Assert.Equal(3, inner.Calls);

        // The ceiling that showed up on the first refusal is the budget's answer from then on, and a budget that meters tokens
        // will not price a request it was given no figure for: that question is what the two later attempts had to answer.
        Assert.Equal(RateLimitDecision.Estimate, limiter.Acquire(ThrottledTwiceProvider.ProviderId, 0, out _));

        // Three attempts, two of them metered, one estimate: not zero (the retried request would then leave unmetered, which is
        // the refund bug) and not two (each attempt after the first would walk a prompt the request already measured). The walk
        // over the messages is the one call every estimate makes, so its count is the whole of this half of R9; how many
        // strings an estimate then costs belongs to the counter and is not asserted here, where a refactor would misreport it.
        Assert.Equal(1, counter.MessageWalks);
    }

    // forge-core-providers/R9
    [Fact]
    public async Task A_ceiling_reported_while_waiting_for_a_window_meters_that_attempt()
    {
        var request = new ChatRequest(
            "system prompt",
            [new ToolDefinition("read", "reads a file", "{}")],
            [ChatMessage.User("look at the failing test"), ChatMessage.Assistant("I will")],
            new ModelSettings("gemini-3"));

        // The provider is held by a spent window and has reported no token ceiling, so the first acquire is a wait. The hold is
        // lifted while this request sits in that wait - another answer reported both room and a token ceiling - which is the one
        // moment where reading the budget's meters decision once per attempt differs from reading it before every acquire.
        var clock = new ManualTimeProvider(TimeSpan.FromSeconds(1));
        var limiter = new ProviderRateLimiter(clock);
        var now = clock.GetUtcNow();
        limiter.Observe("gemini", Rejected(resetAt: now.AddSeconds(10)), now);
        Assert.Equal(RateLimitDecision.Wait, limiter.Acquire("gemini", 0, out var holdFor));
        Assert.Equal(TimeSpan.FromSeconds(10), holdFor);
        var counter = new CountingCounter();
        var provider = new RetryingChatProvider(
            new AnsweringProvider(),
            limiter,
            delayAsync: (_, _) =>
            {
                limiter.Observe("gemini", Throttle(requestLimit: 10, tokenLimit: 1_000_000), clock.GetUtcNow());
                return ValueTask.CompletedTask;
            },
            timeProvider: clock,
            tokenCounter: counter);

        await DrainAsync(provider, request);

        // The attempt that leaves after the wait is metered: a decision remembered from before the wait would have reserved
        // zero here and taken a request out of the account without charging it, leaving the prompt unestimated.
        Assert.Equal(1, counter.MessageWalks);
    }

    /// <summary>A spending window the server refuses, resetting at <paramref name="resetAt"/>: the budget holds until then.</summary>
    private static ProviderRateLimit Rejected(DateTimeOffset resetAt) =>
        new(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
        {
            FiveHour = RateLimitStatus.Rejected,
            FiveHourResetAt = resetAt,
        };

    private static ProviderRateLimit Throttle(int? requestLimit, int? tokenLimit) =>
        new(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
        {
            Throttle = new ProviderThrottle(
                RequestLimit: requestLimit,
                RequestRemaining: requestLimit,
                RequestResetAt: null,
                TokenLimit: tokenLimit,
                TokenRemaining: tokenLimit,
                TokenResetAt: null),
        };

    private static async Task DrainAsync(IChatProvider provider, ChatRequest request)
    {
        await foreach (var _ in provider.StreamAsync(request, CancellationToken.None))
        {
        }
    }

    /// <summary>Counts the prompt walks the provider layer asks for; the numbers it returns are irrelevant to the contract.</summary>
    private sealed class CountingCounter : ITokenCounter
    {
        public int MessageWalks { get; private set; }

        public int TextWalks { get; private set; }

        public int Count(IReadOnlyList<ChatMessage> messages)
        {
            MessageWalks++;
            return messages.Count * 10;
        }

        public int Count(string text)
        {
            TextWalks++;
            return text.Length / 4;
        }
    }

    /// <summary>The shortest complete stream: the request is answered, so nothing the retry layer owns happens.</summary>
    private sealed class AnsweringProvider : IChatProvider
    {
        private static readonly ChatMessage Answer = new(MessageRole.Assistant, [new TextBlock("ok")]);

        public string Id => "gemini";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new MessageCompleted(Answer, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    /// <summary>
    /// Refuses the first two requests - the first carries the very first report of the token ceiling - then answers. Two
    /// refusals are what put two metered attempts behind one request, so a second token estimate would show.
    /// </summary>
    private sealed class ThrottledTwiceProvider : IChatProvider
    {
        public const string ProviderId = "gemini";

        private static readonly ChatMessage Answer = new(MessageRole.Assistant, [new TextBlock("ok")]);

        private int calls;

        public string Id => ProviderId;

        /// <summary>How many times a request reached the endpoint, so a test can tell one attempt from two.</summary>
        public int Calls => Volatile.Read(ref calls);

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            if (Interlocked.Increment(ref calls) <= 2)
            {
                throw new ProviderException($"{ProviderId} returned 503: upstream unavailable", retryable: true, statusCode: 503)
                {
                    RateLimit = Throttle(requestLimit: 10, tokenLimit: 1_000_000),
                };
            }

            yield return new MessageCompleted(Answer, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    /// <summary>Timestamp arithmetic rounds to the clock's frequency, so a stored instant comes back within a tick budget.</summary>
    private static void AssertClose(TimeSpan expected, TimeSpan actual)
    {
        Assert.InRange(actual, expected - TimeSpan.FromMilliseconds(100), expected + TimeSpan.FromMilliseconds(100));
    }
}
