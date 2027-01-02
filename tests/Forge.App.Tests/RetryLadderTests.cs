using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Providers;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The retry ladder: which failures are worth how many attempts, how long the waits between them are, and what the caller
/// is told before each one. Pinned because the numbers are the difference between riding out an endpoint that is shedding
/// load — or a gateway that dropped a connection and takes seconds to come back — and giving up inside its recovery
/// window: every retryable failure walks the same five-attempt ladder, and nothing else in the code would notice it
/// shrinking back to a couple of sub-second waits.
/// </summary>
public sealed class RetryLadderTests
{
    private static readonly ChatRequest Request = new("system", [], [ChatMessage.User("hi")], new ModelSettings("model"));

    [Fact]
    public async Task An_overloaded_429_walks_the_whole_overload_ladder()
    {
        var inner = new RefusingProvider(429, "The inference service is overloaded. Please try again later.");
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(5, inner.Calls);
        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20)],
            harness.Delays);

        // One event per retry, before the wait it describes, and it names the attempt that is about to be sent.
        Assert.Equal([2, 3, 4, 5], harness.Waits.Select(static wait => wait.Attempt));
        Assert.All(harness.Waits, static wait => Assert.Equal(5, wait.Total));
        Assert.All(harness.Waits, static wait => Assert.Equal(RetryReason.Overloaded, wait.Reason));
    }

    [Fact]
    public async Task A_rate_limited_429_says_so_instead_of_claiming_overload()
    {
        // Same ladder (the account's minute budget and the endpoint's load are one problem to the retry layer), different word:
        // the transcript has to say "rate limited" or the user reads the wrong cause.
        var inner = new RefusingProvider(429, "Rate limit reached for requests per min: limit 20, used 20.");
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(5, inner.Calls);
        Assert.All(harness.Waits, static wait => Assert.Equal(RetryReason.RateLimited, wait.Reason));
    }

    [Fact]
    public async Task A_server_failure_walks_the_ladder()
    {
        // A worker restarting behind a 5xx is the same problem to the retry layer as a gateway shedding load: it takes
        // seconds to come back, so a half-second of backoff would only spend the attempts.
        var inner = new RefusingProvider(503, "upstream unavailable");
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(5, inner.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20)], harness.Delays);
        Assert.All(harness.Waits, static wait => Assert.Equal(RetryReason.Server, wait.Reason));
    }

    [Fact]
    public async Task A_retry_after_inside_the_budget_beats_the_ladder()
    {
        // The server's own number is the only one that is not a guess: 10 seconds, not the 1-second first step of the ladder.
        var inner = new RefusingProvider(429, "slow down", TimeSpan.FromSeconds(10));
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(TimeSpan.FromSeconds(10), harness.Delays[0]);
        Assert.Equal(2, harness.Waits[0].Attempt);
    }

    [Fact]
    public async Task A_dropped_connection_walks_the_ladder_and_says_transport()
    {
        // A gateway that closed an HTTP/2 connection before answering is often the same gateway a few seconds later: this
        // is the failure that used to get two sub-second waits and then give up while the gateway was still coming back.
        var inner = new DroppingProvider();
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<HttpRequestException>(() => harness.DrainAsync());

        Assert.Equal(5, inner.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(20)], harness.Delays);
        Assert.All(harness.Waits, static wait => Assert.Equal(RetryReason.Transport, wait.Reason));
    }

    [Fact]
    public async Task A_silent_header_phase_is_not_paid_for_twice()
    {
        // The one failure that answers nothing: the provider's idle window already bounded the whole request's silence, so a
        // retry would only buy a second full window for the same nothing. It ends the request on the first attempt - the
        // dropped connection above, which answers something, keeps its ladder.
        var inner = new SilentProvider();
        var harness = new Harness(inner);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.True(failure.HeaderTimeout);
        Assert.Equal(1, inner.Calls);
        Assert.Empty(harness.Delays);
        Assert.Empty(harness.Waits);
    }

    [Fact]
    public async Task A_retry_after_longer_than_one_request_may_sleep_is_not_slept_through()
    {
        // 90 seconds is under the quota threshold (five minutes), so this is the shape that used to freeze a turn for a
        // minute and a half: the request gives up at once, keeps the server's own delay on the failure, and the turn says so.
        var inner = new RefusingProvider(429, "slow down", TimeSpan.FromSeconds(90));
        var harness = new Harness(inner);

        var failure = await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(1, inner.Calls);
        Assert.Empty(harness.Delays);
        Assert.Empty(harness.Waits);
        Assert.True(ProviderErrors.TryGetRetryAfter(failure, out var retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(90), retryAfter);
    }

    [Fact]
    public async Task A_quota_429_is_never_retried()
    {
        var inner = new RefusingProvider(429, "You exceeded your current quota, please check your plan.");
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(1, inner.Calls);
        Assert.Empty(harness.Waits);
    }

    [Fact]
    public async Task A_per_minute_429_that_quotes_the_quota_sentence_is_rate_limited_and_retried()
    {
        // Gemini's paid-tier TPM refusal: the visible sentence reuses OpenAI's quota wording and says only "retry in 27.8s";
        // the per-minute window is named in the body's quotaId, and the wait in retryDelay. It used to be read as a spent
        // quota and killed the child agent after one attempt, losing 25 steps of review work.
        var inner = new RefusingProvider(
            429,
            "You exceeded your current quota, please check your plan and billing details. Quota exceeded for metric: "
            + "generativelanguage.googleapis.com/generate_content_paid_tier_input_token_count, limit: 2000000, model: "
            + "gemini-2.5-pro\nPlease retry in 27.8s.",
            TimeSpan.FromSeconds(27.8),
            """{"error":{"details":[{"quotaId":"GenerateContentPaidTierInputTokensPerModelPerMinute"}, {"retryDelay":"27.8s"}]}}""");
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        // 27.8 s each: two waits fit the 60 s budget, the third would not, so the request gives up loudly after three attempts.
        Assert.Equal(3, inner.Calls);
        Assert.Equal([TimeSpan.FromSeconds(27.8), TimeSpan.FromSeconds(27.8)], harness.Delays);
        Assert.All(harness.Waits, static wait => Assert.Equal(RetryReason.RateLimited, wait.Reason));
    }

    [Fact]
    public async Task A_short_stated_wait_vetoes_quota_wording_without_any_rate_phrase()
    {
        // "Quota exceeded" with a 20 s Retry-After and no rate vocabulary at all: the server has already said when to come back,
        // so this is a window that refills, not a spent balance.
        var inner = new RefusingProvider(429, "Quota exceeded for this endpoint.", TimeSpan.FromSeconds(20));
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(4, inner.Calls);
        Assert.Equal([TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20)], harness.Delays);
    }

    [Fact]
    public async Task A_spent_balance_code_outranks_a_short_stated_wait()
    {
        // A code that says the account is out of money is not made a rate limit by a gateway's 20 s Retry-After: the automation
        // flow still has to see the quota and wait for the real reset.
        var inner = new RefusingProvider(
            429,
            "insufficient_quota: You exceeded your current quota.",
            TimeSpan.FromSeconds(20));
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(1, inner.Calls);
        Assert.Empty(harness.Waits);
    }

    [Fact]
    public async Task A_server_that_says_do_not_retry_is_obeyed_even_on_a_5xx()
    {
        // `x-should-retry: false` on a 500 is the endpoint telling us the second attempt is wasted too; the status alone would
        // have spent the whole ladder on it.
        var inner = new RefusingProvider(500, "internal error", shouldRetry: false);
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(1, inner.Calls);
        Assert.Empty(harness.Waits);
    }

    [Fact]
    public async Task A_server_that_says_retry_is_obeyed_on_a_status_that_is_usually_final()
    {
        // An early 400 from a gateway that asks to be retried: the status is not in the retryable set, the header is.
        var inner = new RefusingProvider(400, "worker restarted", shouldRetry: true);
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(5, inner.Calls);
        Assert.Equal(4, harness.Waits.Count);
    }

    [Fact]
    public async Task A_mid_stream_drop_retries_with_reset_partial_and_succeeds()
    {
        var inner = new MidStreamDropThenSucceedProvider(dropsBeforeSuccess: 1);
        var harness = new Harness(inner);

        var events = await harness.CollectAllAsync();

        Assert.Equal(2, inner.Calls);
        var wait = Assert.Single(harness.Waits);
        Assert.True(wait.ResetPartial);
        Assert.Equal(2, wait.Attempt);
        Assert.Equal(5, wait.Total);
        Assert.Equal(RetryReason.Transport, wait.Reason);
        Assert.Contains(events, static e => e is MessageCompleted);
    }

    [Fact]
    public async Task Mid_stream_retries_stop_after_two_retries()
    {
        var inner = new MidStreamDropThenSucceedProvider(dropsBeforeSuccess: 5);
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        // 1 initial attempt + 2 mid-stream retries = 3 total attempts.
        Assert.Equal(3, inner.Calls);
        Assert.Equal(2, harness.Waits.Count);
        Assert.All(harness.Waits, static w => Assert.True(w.ResetPartial));
    }

    [Fact]
    public async Task A_stream_that_already_completed_is_never_retried_on_trailing_error()
    {
        var inner = new ErrorAfterCompleteProvider();
        var harness = new Harness(inner);

        await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

        Assert.Equal(1, inner.Calls);
        Assert.Empty(harness.Waits);
    }

    [Fact]
    public async Task Permanent_transport_failures_fail_immediately_without_retrying()
    {
        var failures = new Exception[]
        {
            new HttpRequestException(HttpRequestError.UserAuthenticationError, "proxy auth rejected"),
            new HttpRequestException(HttpRequestError.SecureConnectionError, "tls", new System.Security.Authentication.AuthenticationException("bad cert")),
            new HttpRequestException("blocked", new Forge.Core.Net.NetworkAddressRefusedException("internal.local", System.Net.IPAddress.Loopback)),
        };

        foreach (var ex in failures)
        {
            var handler = new FakeSse.Handler(_ => throw ex);
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var inner = new OpenAiCompatibleProvider(
                new ProviderConfig("gw", "openai-compatible", "https://api.example/v1", "k"),
                http);
            var harness = new Harness(inner);

            var thrown = await Assert.ThrowsAsync<ProviderException>(() => harness.DrainAsync());

            Assert.False(thrown.Retryable);
            Assert.Equal(1, handler.Attempts);
            Assert.Empty(harness.Waits);
        }
    }

    /// <summary>One request, an always-refusing endpoint, and a delay that records instead of sleeping.</summary>
    private sealed class Harness(IChatProvider inner)
    {
        public List<TimeSpan> Delays { get; } = [];

        public List<RetryWait> Waits { get; } = [];

        public async Task DrainAsync() => _ = await CollectAllAsync();

        public async Task<List<ChatStreamEvent>> CollectAllAsync()
        {
            var events = new List<ChatStreamEvent>();
            var provider = new RetryingChatProvider(
                inner,
                rateLimiter: null,
                delayAsync: (delay, _) =>
                {
                    Delays.Add(delay);
                    return ValueTask.CompletedTask;
                },
                jitter: static ceiling => ceiling);

            await foreach (var chunk in provider.StreamAsync(Request, CancellationToken.None))
            {
                events.Add(chunk);
                if (chunk is RetryWait wait)
                {
                    Waits.Add(wait);
                }
            }

            return events;
        }
    }

    private sealed class MidStreamDropThenSucceedProvider(int dropsBeforeSuccess) : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            var attempt = ++Calls;
            yield return new TextDelta($"partial-{attempt}");
            if (attempt <= dropsBeforeSuccess)
            {
                throw new ProviderException("gw: response stream failed (after 1.0s, 0.0s since last chunk, 42 bytes, HTTP/2): dropped", retryable: true);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock($"partial-{attempt}")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class ErrorAfterCompleteProvider : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Calls++;
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
            throw new ProviderException("gw: trailing stream error", retryable: true);
        }
    }

    /// <summary>An endpoint whose connection dies before anything arrives: no status code, so the reason is transport.</summary>
    private sealed class DroppingProvider : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Calls++;
            yield return Drop();
        }

        private static ChatStreamEvent Drop() => throw new HttpRequestException("The connection was reset by the peer.");
    }

    /// <summary>
    /// An endpoint that never sends a byte back: the provider reports that as a header-phase timeout, the one failure the retry
    /// layer must not buy again with another full window.
    /// </summary>
    private sealed class SilentProvider : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Calls++;
            yield return Silence();
        }

        private static ChatStreamEvent Silence() =>
            throw new ProviderException("gw: request timed out.", retryable: true) { HeaderTimeout = true };
    }

    /// <summary>An endpoint that rejects every attempt before it produces anything: the only shape the retry layer owns.</summary>
    private sealed class RefusingProvider(
        int statusCode,
        string body,
        TimeSpan? retryAfter = null,
        string? rawBody = null,
        bool? shouldRetry = null) : IChatProvider
    {        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Calls++;

            // Yielded from a call that only throws: an iterator needs a yield it can reach, and the attempt still has to fail
            // before producing anything.
            yield return Refuse();
        }

        private ChatStreamEvent Refuse()
        {
            var failure = new ProviderException($"gw returned {statusCode}: {body}", retryable: true, statusCode);
            if (retryAfter is { } delay)
            {
                failure.Data[ProviderErrors.RetryAfterKey] = delay;
            }

            if (rawBody is { } raw)
            {
                failure.Data[ProviderErrors.ErrorBodyKey] = raw;
            }

            if (shouldRetry is { } verdict)
            {
                failure.Data[ProviderErrors.ShouldRetryKey] = verdict;
            }

            throw failure;
        }
    }
}
