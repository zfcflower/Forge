using System.Collections.Concurrent;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>What the local budget says about one request, so the caller knows whether to send, wait, or go anyway.</summary>
public enum RateLimitDecision
{
    /// <summary>There is room; the request may leave and the budget has been charged for it.</summary>
    Authorized,

    /// <summary>There is no room yet, and the caller was told how long is missing (or that it is unbounded).</summary>
    Wait,

    /// <summary>One request is larger than the whole budget, so no wait would make room. The request is sent anyway.</summary>
    ExceedsCapacity,

    /// <summary>The bucket is empty and adds nothing back (a window with no reset time). Waiting would never end.</summary>
    NeverRefills,

    /// <summary>
    /// The budget meters tokens and was given no cost for this request, so it cannot price it. Nothing was charged and no
    /// request slot was taken: estimate the prompt and ask again.
    /// </summary>
    Estimate,
}

/// <summary>
/// The per-provider request and token budget every model request is acquired from before it leaves, plus the spacing of
/// automated resumes. One instance serves the whole process (<see cref="Shared"/>); a caller may build its own with its own
/// <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a budget at all.</b> Providers throttle per account per minute, and Forge can spend a minute's worth of requests in
/// seconds: a fan-out of sub-agents, an automation retrying a refused window, a session resumed while another is still
/// running. Being refused costs a round trip and, on some providers, a cooldown that starts over. Waiting a few hundred
/// milliseconds locally is cheaper than being told to wait by the server, and it is the difference between "slow" and
/// "stopped".
/// </para>
/// <para>
/// <b>The wire is the policy.</b> There is nothing to configure: a provider that reports its own limits (<c>x-ratelimit-*</c>,
/// Anthropic's <c>anthropic-ratelimit-requests-*</c>/<c>-tokens-*</c>, already parsed into <see cref="ProviderThrottle"/>) is
/// telling us the truth about the account — tier, plan, and what other clients of the same key already spent — and
/// <see cref="Observe"/> adopts those numbers (ceiling, remaining, reset). A provider that reports nothing is not limited
/// locally at all: inventing a number would pace traffic the server never asked to have paced.
/// </para>
/// <para>
/// <b>One budget per provider, not one for the process.</b> Two providers are two accounts and two throttle windows; sharing a
/// budget between them would make one slow provider hold up an unrelated one, and would hide a per-account rejection behind a
/// global number.
/// </para>
/// <para>
/// <b>What a refusal is not.</b> A spent <em>quota</em> (hours, days) is not this layer's business: it is classified by
/// <see cref="ProviderQuota"/> and waited on by the automation flow. This layer only knows about minute-scale budgets, and when
/// it does hold a request it reports the wait — it never sleeps behind the caller's back.
/// </para>
/// </remarks>
public sealed class ProviderRateLimiter
{
    /// <summary>The process-wide limiter every provider of the shell is acquired from.</summary>
    public static ProviderRateLimiter Shared { get; } = new();

    /// <summary>
    /// The ladder that paces automated resumes of a provider that has reported no limit: the first waits 30 s after the
    /// previous resume, the next 20 s, and from the third on 10 s. A provider that reports a minute limit is spaced by that
    /// number instead (one request out of its own budget); a reported limit is never forgotten, so such a provider never
    /// consults the ladder again.
    /// </summary>
    private static readonly TimeSpan[] AutomationLadder =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(10),
    ];

    private readonly ConcurrentDictionary<string, ProviderBuckets> buckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AutomationSlot> automationSlots = new(StringComparer.Ordinal);
    private readonly TimeProvider time;

    /// <param name="time">The clock; a caller may supply one it can move instead of waiting in real time.</param>
    public ProviderRateLimiter(TimeProvider? time = null) => this.time = time ?? TimeProvider.System;

    /// <summary>
    /// Asks permission for one request of <paramref name="requestTokens"/> estimated tokens. On
    /// <see cref="RateLimitDecision.Authorized"/> the budget has been charged; the caller reports the real token count back
    /// through <see cref="Settle"/> when the answer arrives. Any other decision charges nothing.
    /// </summary>
    public RateLimitDecision Acquire(string providerId, int requestTokens, out TimeSpan retryAfter) =>
        Acquire(providerId, requestTokens, out retryAfter, out _);

    /// <summary>
    /// <see cref="Acquire(string, int, out TimeSpan)"/> that also says how many tokens it actually took out of the token
    /// bucket. That number - not the estimate - is what <see cref="Settle"/> reconciles: a request that skipped the token
    /// dimension (disabled, no ceiling, over capacity, refused) took nothing, and settling it as if it had would hand credit
    /// back that was never taken or charge the bucket for a request it did not meter.
    /// </summary>
    public RateLimitDecision Acquire(string providerId, int requestTokens, out TimeSpan retryAfter, out int chargedTokens)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        retryAfter = TimeSpan.Zero;
        chargedTokens = 0;
        // The hold is read first and the clock only when one was ever set: an unheld request pays a field read, not a
        // platform counter call.
        var entry = Entry(providerId);
        var hold = entry.Hold.Remaining();
        if (hold > TimeSpan.Zero)
        {
            retryAfter = hold;
            return RateLimitDecision.Wait;
        }

        // The ceilings are the ones this provider reported: a dimension it never reported is not metered at all.
        var requestsPerMinute = Volatile.Read(ref entry.ReportedRequests);
        var tokensPerMinute = Volatile.Read(ref entry.ReportedTokens);

        // A budget that meters tokens cannot price a request it was handed no cost for, and authorizing it would be the one
        // way a request leaves without the account being charged for the prompt it sends. Asked before the request slot, so
        // the question itself consumes nothing.
        if (tokensPerMinute > 0 && requestTokens <= 0)
        {
            return RateLimitDecision.Estimate;
        }

        if (requestsPerMinute > 0)
        {
            var request = entry.Requests.Take(1, out retryAfter);
            if (request != RateLimitDecision.Authorized)
            {
                return request;
            }
        }

        // Unmetered: the provider reported no token ceiling, so this dimension was never charged and no figure is needed.
        if (tokensPerMinute <= 0)
        {
            return RateLimitDecision.Authorized;
        }

        var tokens = entry.Tokens.Take(requestTokens, out retryAfter);
        if (tokens == RateLimitDecision.Authorized)
        {
            chargedTokens = requestTokens;
            return tokens;
        }

        if (tokens == RateLimitDecision.ExceedsCapacity)
        {
            return tokens;
        }

        // The request slot is handed back: holding it while waiting for tokens would make the wait longer and would charge
        // the caller for a request that never left.
        entry.Requests.Adjust(1);
        return tokens;
    }

    /// <summary>
    /// Reconciles the charge with what the answer actually cost: <paramref name="actualTokens"/> replaces
    /// <paramref name="chargedTokens"/>, so a long prompt that was undercounted is paid for and an overcount is handed back.
    /// </summary>
    /// <param name="providerId">Which budget was charged.</param>
    /// <param name="chargedTokens">What <see cref="Acquire(string, int, out TimeSpan, out int)"/> reported taking; zero settles nothing.</param>
    /// <param name="actualTokens">What the provider says the request cost.</param>
    public void Settle(string providerId, int chargedTokens, int actualTokens)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        if (chargedTokens <= 0 || chargedTokens == actualTokens || !buckets.TryGetValue(providerId, out var entry))
        {
            return;
        }

        entry.Tokens.Adjust((double)chargedTokens - actualTokens);
    }

    /// <summary>
    /// Adopts what a response said about the account's minute-scale limits: the ceiling, what is left and when the window
    /// resets. Called with whatever a response carried, including the failure path — a 429's headers are the only place the
    /// real constraint is visible.
    /// </summary>
    /// <param name="providerId">Which budget to calibrate.</param>
    /// <param name="reading">The parsing of the response headers; null (no such headers) leaves the budget alone.</param>
    /// <param name="now">The instant the response was read, used to turn a reset time into a hold.</param>
    /// <param name="answered">
    /// True when the reading came with an accepted answer. A rejected spending window in it then sets no hold: the answer
    /// itself proves the account took the request (an overage allowance can keep it going past a spent window), and a hold
    /// would stall the next turn for nothing. A refusal (false, the default) is what a hold is for.
    /// </param>
    public void Observe(string providerId, ProviderRateLimit? reading, DateTimeOffset now, bool answered = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);
        if (reading is null)
        {
            return;
        }

        var entry = Entry(providerId);
        var hold = default(DateTimeOffset?);
        var sawRemaining = false;
        if (reading.Throttle is { } throttle)
        {
            Calibrate(entry.Requests, ref entry.ReportedRequests, throttle.RequestLimit, throttle.RequestRemaining, throttle.RequestResetAt, now, ref hold, ref sawRemaining);
            Calibrate(entry.Tokens, ref entry.ReportedTokens, throttle.TokenLimit, throttle.TokenRemaining, throttle.TokenResetAt, now, ref hold, ref sawRemaining);
        }

        // A rejected spending window is not this layer's to wait out, but its reset is a floor: nothing this account sends
        // can succeed before it, so the hold keeps the retry loop from burning its attempts on refusals.
        if (!answered && reading.IsRejected && reading.ResetAt is { } reset)
        {
            hold = hold is { } current && current > reset ? current : reset;
        }

        // Decided once for the whole reading: a dimension with room must not lift the hold a dimension without room just set,
        // which is what an unconditional release inside Calibrate would do (requests are read before tokens).
        if (hold is { } until)
        {
            entry.Hold.Set(until, now);
        }
        else if (sawRemaining)
        {
            entry.Hold.Release();
        }
    }

    /// <summary>
    /// Reserves the provider's next slot for an automated resume and returns how long the caller must wait for it. The spacing
    /// is derived, never configured: a provider that reported a minute limit is spaced by one request out of that budget, and
    /// one that reported nothing walks <see cref="AutomationLadder"/> (30 → 20 → 10 s) so a fleet of resumes still does not
    /// arrive in the same instant.
    /// </summary>
    /// <remarks>
    /// A reservation, not a rate: each call moves the provider's next free moment one gap further, so three resumes reserved
    /// in the same instant are spaced 0, gap and 2×gap. A token bucket would answer "gap from now" every time and would let a
    /// burst of waiting runs all fire together the moment the first wait expired.
    /// </remarks>
    public TimeSpan ReserveAutomationSlot(string providerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerId);

        // The counters are already there for the request budget, so the derivation costs one more field read on a path that
        // runs a handful of times an hour.
        var reported = Volatile.Read(ref Entry(providerId).ReportedRequests);
        var slot = automationSlots.GetOrAdd(providerId, CreateSlot);
        if (reported > 0)
        {
            // One request out of the provider's own budget: 600/min is a hundred milliseconds, 10/min is six seconds.
            return slot.Reserve(TimeSpan.FromSeconds(Math.Clamp(60.0 / reported, 1, 60)));
        }

        return slot.ReserveFromLadder(AutomationLadder);
    }

    /// <summary>Where one provider's two budgets and its hold live.</summary>
    private ProviderBuckets Entry(string providerId)
    {
        // Read before write: GetOrAdd's factory would allocate on every request, which is exactly what "0 bytes per acquire"
        // rules out. Both buckets start unlimited and are configured by the first response that reports a limit.
        return buckets.TryGetValue(providerId, out var existing)
            ? existing
            : buckets.GetOrAdd(providerId, static (_, owner) => new ProviderBuckets(owner), this);
    }

    private AutomationSlot CreateSlot(string _) => new(time);

    /// <summary>Adopts one reported limit, its remaining count and its reset; reports any hold the reading implies.</summary>
    private static void Calibrate(
        RateLimitBucket bucket,
        ref int reportedLimit,
        int? limit,
        int? remaining,
        DateTimeOffset? resetAt,
        DateTimeOffset now,
        ref DateTimeOffset? hold,
        ref bool sawRemaining)
    {
        if (limit is null && remaining is null)
        {
            return;
        }

        // The reported limit becomes the bucket's ceiling and its per-second refill: it is assumed to be a per-minute budget,
        // which is what the header family means on the providers that send it. A remaining count without a limit still tells
        // us what is left right now.
        if (limit is { } ceiling && ceiling > 0)
        {
            Volatile.Write(ref reportedLimit, ceiling);
            bucket.Configure(ceiling, ceiling / 60.0);
        }

        if (remaining is { } left)
        {
            bucket.SetRemaining(left);
            sawRemaining = true;
        }

        if (remaining is 0 && resetAt is { } reset && reset > now)
        {
            // Nothing is left and the provider named the moment it comes back: waiting until then is exact, while trickling
            // one request per refill would just be refused again.
            hold = hold is { } current && current > reset ? current : reset;
        }
    }

    /// <summary>
    /// A "nothing leaves before this moment" marker. Holds come from a spending window, which covers requests and tokens
    /// alike, so they live beside the two buckets rather than inside one of them.
    /// </summary>
    private sealed class Hold(TimeProvider time)
    {
        /// <summary>The longest a single reading can hold a provider.</summary>
        public static readonly TimeSpan MaxHold = TimeSpan.FromHours(1);

        private long until;

        public TimeSpan Remaining()
        {
            var stamp = Volatile.Read(ref until);
            if (stamp <= 0)
            {
                return TimeSpan.Zero;
            }

            var now = time.GetTimestamp();
            if (stamp <= now)
            {
                // The hold is over: clear the stamp once instead of leaving a positive value behind that makes every later
                // request read the clock again ("no hold, no clock read" is a promise the fast path is measured on).
                Interlocked.CompareExchange(ref until, 0, stamp);
                return TimeSpan.Zero;
            }

            return TimeSpan.FromSeconds((stamp - now) / (double)time.TimestampFrequency);
        }

        public void Set(DateTimeOffset reset, DateTimeOffset now)
        {
            var delay = reset - now;
            if (delay <= TimeSpan.Zero)
            {
                return;
            }

            // Capped: a reset far in the future (a misread header, a weekly window) must not park the provider for days with no
            // way out. After the cap the next request goes out and the server decides again; a later reading that reports room
            // left also releases it.
            if (delay > MaxHold)
            {
                delay = MaxHold;
            }

            var stamp = time.GetTimestamp() + (long)(delay.TotalSeconds * time.TimestampFrequency);
            while (true)
            {
                var current = Volatile.Read(ref until);
                if (current >= stamp || Interlocked.CompareExchange(ref until, stamp, current) == current)
                {
                    return;
                }
            }
        }

        public void Release() => Volatile.Write(ref until, 0);
    }

    /// <summary>One provider's two budgets and its hold.</summary>
    private sealed class ProviderBuckets
    {
        /// <summary>What the provider last reported as its per-minute request limit; 0 means it never did.</summary>
        public int ReportedRequests;

        /// <summary>The same for tokens.</summary>
        public int ReportedTokens;

        public ProviderBuckets(ProviderRateLimiter owner)
        {
            // 0 = no limit: a provider nothing has been heard from is not paced locally.
            Requests = new RateLimitBucket(owner.time, 0, 0);
            Tokens = new RateLimitBucket(owner.time, 0, 0);
            Hold = new Hold(owner.time);
        }

        public RateLimitBucket Requests { get; }

        public RateLimitBucket Tokens { get; }

        public Hold Hold { get; }
    }

    /// <summary>
    /// One provider's automation spacing: the next moment a resume may fire. Compare-exchange on a single timestamp keeps it
    /// lock-free; the read-then-swap retries only when two resumes are reserved at the same instant.
    /// </summary>
    private sealed class AutomationSlot(TimeProvider time)
    {
        private long next;
        private int ladder;

        /// <summary>The next fallback gap: 30 s, 20 s, then 10 s for every resume after that.</summary>
        public TimeSpan ReserveFromLadder(TimeSpan[] steps) =>
            Reserve(steps[Math.Min(Interlocked.Increment(ref ladder) - 1, steps.Length - 1)]);

        public TimeSpan Reserve(TimeSpan gap)
        {
            var now = time.GetTimestamp();
            var step = (long)(gap.TotalSeconds * time.TimestampFrequency);
            while (true)
            {
                var current = Volatile.Read(ref next);
                var slot = current > now ? current : now;
                if (Interlocked.CompareExchange(ref next, slot + step, current) == current)
                {
                    return TimeSpan.FromSeconds((slot - now) / (double)time.TimestampFrequency);
                }
            }
        }
    }
}
