using System.Net;
using System.Net.Http.Headers;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// Parameters for one retry policy: the backoff ladder, the total sleep budget (<see cref="Timeout.InfiniteTimeSpan"/> for
/// unbounded), the maximum <c>Retry-After</c> accepted, and the uniform jitter multiplier range <c>[JitterMinFactor, JitterMaxFactor]</c>.
/// </summary>
public readonly record struct RetryProfile(
    TimeSpan[] Delays,
    TimeSpan MaxTotalWait,
    TimeSpan MaxRetryAfter,
    double JitterMinFactor,
    double JitterMaxFactor)
{
    public int MaxAttempts => Delays.Length + 1;
}

/// <summary>
/// Shared retry profiles, zero-allocation backoff math, and a thin non-streaming HTTP retry helper for provider/metadata calls.
/// Streaming chat retries (<see cref="RetryingChatProvider"/>) and hook-driven compaction retries keep their own loops so they
/// preserve <c>IAsyncEnumerable</c> yielding, rate-limiter accounting, and hook semantics without extra allocations.
/// </summary>
public static class ProviderRetry
{
    /// <summary>Interactive streaming chat ladder: 1s, 3s, 8s, 20s (5 attempts), 60s total budget, 5m Retry-After cap.</summary>
    public static readonly RetryProfile Interactive = new(
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20)],
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5),
        0.25,
        1.0);

    /// <summary>Background compaction ladder: 2s, 4s, 8s, 10s, unbounded budget (capped by retry count), 15m Retry-After floor cap.</summary>
    public static readonly RetryProfile Compaction = new(
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(10)],
        Timeout.InfiniteTimeSpan,
        TimeSpan.FromMinutes(15),
        0.8,
        1.2);

    /// <summary>Lightweight non-streaming metadata fetches (<c>/models</c>, model catalog): 500ms, 1.5s (3 attempts), 10s budget.</summary>
    public static readonly RetryProfile HttpMetadata = new(
        [TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500)],
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(5),
        0.5,
        1.0);

    /// <summary>OAuth token refresh ladder: 1s, 2s, 4s (4 attempts), 15s budget.</summary>
    public static readonly RetryProfile AuthRefresh = new(
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(10),
        0.5,
        1.0);

    public static TimeSpan StepDelay(ReadOnlySpan<TimeSpan> delays, int retryIndex) =>
        delays[Math.Min(retryIndex, delays.Length - 1)];

    public static TimeSpan Jitter(TimeSpan baseDelay, double minFactor, double maxFactor) =>
        baseDelay <= TimeSpan.Zero
            ? TimeSpan.Zero
            : baseDelay * (minFactor + Random.Shared.NextDouble() * (maxFactor - minFactor));

    /// <summary>
    /// Computes the next wait for a budgeted retry loop (honouring <c>Retry-After</c> over the ladder) and returns false when
    /// sleeping it would exceed <see cref="RetryProfile.MaxTotalWait"/>.
    /// </summary>
    public static bool TryComputeBudgetedDelay(
        in RetryProfile profile,
        int retryIndex,
        Exception failure,
        TimeSpan slept,
        Func<TimeSpan, TimeSpan>? jitterOverride,
        TimeSpan maxRetryAfterOverride,
        out TimeSpan delay)
    {
        if (failure is ProviderException provider
            && ProviderErrors.TryGetRetryAfter(provider, out var retryAfter)
            && retryAfter > TimeSpan.Zero)
        {
            delay = retryAfter > maxRetryAfterOverride ? maxRetryAfterOverride : retryAfter;
            return profile.MaxTotalWait == Timeout.InfiniteTimeSpan || delay <= profile.MaxTotalWait - slept;
        }

        var ceiling = StepDelay(profile.Delays, retryIndex);
        delay = jitterOverride is not null
            ? jitterOverride(ceiling)
            : Jitter(ceiling, profile.JitterMinFactor, profile.JitterMaxFactor);
        return profile.MaxTotalWait == Timeout.InfiniteTimeSpan || delay <= profile.MaxTotalWait - slept;
    }

    /// <summary>
    /// Computes a jittered delay using <c>Retry-After</c> as a floor (capped at <see cref="RetryProfile.MaxRetryAfter"/>)
    /// when the failure is not an exhausted quota.
    /// </summary>
    public static TimeSpan ComputeFloorDelay(in RetryProfile profile, int retryIndex, Exception failure, bool isQuota)
    {
        var delayMs = Jitter(StepDelay(profile.Delays, retryIndex), profile.JitterMinFactor, profile.JitterMaxFactor).TotalMilliseconds;
        if (!isQuota
            && failure is ProviderException provider
            && ProviderErrors.TryGetRetryAfter(provider, out var retryAfter)
            && retryAfter > TimeSpan.Zero)
        {
            delayMs = Math.Max(delayMs, Math.Min(retryAfter.TotalMilliseconds, profile.MaxRetryAfter.TotalMilliseconds));
        }

        return TimeSpan.FromMilliseconds(Math.Ceiling(delayMs));
    }

    /// <summary>Computes a capped, jittered exponential backoff delay (<c>baseDelay * 2^retryIndex</c>).</summary>
    public static TimeSpan ComputeExponentialDelay(
        TimeSpan baseDelay,
        int retryIndex,
        TimeSpan maxDelay,
        double minFactor,
        double maxFactor)
    {
        var ceilingMs = Math.Min(baseDelay.TotalMilliseconds * Math.Pow(2, retryIndex), maxDelay.TotalMilliseconds);
        var jitteredMs = Jitter(TimeSpan.FromMilliseconds(ceilingMs), minFactor, maxFactor).TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Min(Math.Ceiling(jitteredMs), maxDelay.TotalMilliseconds));
    }

    /// <summary>
    /// Sends a non-streaming HTTP request with bounded retries for transient transport failures and retryable HTTP statuses
    /// (408/429/5xx, overridden by <c>x-should-retry</c>). Returns the first non-retryable or final response to the caller.
    /// </summary>
    public static async Task<HttpResponseMessage> SendHttpAsync(
        HttpClient http,
        Func<HttpRequestMessage> createRequest,
        RetryProfile profile,
        CancellationToken ct,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(createRequest);

        var clock = time ?? TimeProvider.System;
        var slept = TimeSpan.Zero;

        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var message = createRequest();
            HttpResponseMessage response;
            try
            {
                response = await http
                    .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                if (attempt >= profile.Delays.Length
                    || !ProviderErrors.IsRetryableTransportFailure(ex)
                    || ct.IsCancellationRequested)
                {
                    throw;
                }

                var delay = Jitter(StepDelay(profile.Delays, attempt), profile.JitterMinFactor, profile.JitterMaxFactor);
                if (profile.MaxTotalWait != Timeout.InfiniteTimeSpan && slept + delay > profile.MaxTotalWait)
                {
                    throw;
                }

                await Task.Delay(delay, clock, ct).ConfigureAwait(false);
                slept += delay;
                continue;
            }

            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified)
            {
                return response;
            }

            var shouldRetry = ProviderErrors.ReadShouldRetry(response.Headers);
            var retryable = shouldRetry ?? ProviderErrors.IsRetryableStatus((int)response.StatusCode);
            if (!retryable || attempt >= profile.Delays.Length)
            {
                return response;
            }

            TimeSpan wait;
            if (ReadRetryAfter(response.Headers.RetryAfter, clock) is { } retryAfter && retryAfter > TimeSpan.Zero)
            {
                if (retryAfter > profile.MaxRetryAfter)
                {
                    return response;
                }

                wait = retryAfter;
            }
            else
            {
                wait = Jitter(StepDelay(profile.Delays, attempt), profile.JitterMinFactor, profile.JitterMaxFactor);
            }

            if (profile.MaxTotalWait != Timeout.InfiniteTimeSpan && slept + wait > profile.MaxTotalWait)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(wait, clock, ct).ConfigureAwait(false);
            slept += wait;
        }
    }

    private static TimeSpan? ReadRetryAfter(RetryConditionHeaderValue? header, TimeProvider clock)
    {
        if (header?.Delta is { } delta && delta >= TimeSpan.Zero)
        {
            return delta;
        }

        if (header?.Date is { } date)
        {
            var wait = date - clock.GetUtcNow();
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        return null;
    }
}
