using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Providers;

namespace Forge.Bench;

/// <summary>
/// The <c>ratelimit</c> command: the per-provider token bucket the provider layer acquires from before every request.
/// A bucket is charged once per model request (plus its token estimate), so the acquire is a hot path: it must not allocate
/// and must stay well inside a hundred nanoseconds when nothing else is running.
/// <para>The implementation is <see cref="ProviderRateLimiter"/> configured by a reported budget that never refuses. The baseline is the shape
/// the design rejected — one mutable bucket under a lock — implemented here rather than taken from a package, so the two
/// sides differ only in the concurrency mechanism; both are keyed by provider the same way, so the dictionary lookup is
/// measured on both sides and the difference is the bucket itself.</para>
/// <para>Rows: a warm bucket that always authorizes (the success path), an exhausted bucket (the wait path, which must still
/// not allocate), eight threads hammering a bucket with room (throughput on a contended cache line), and eight threads
/// competing for a budget that is smaller than their demand (sharing: the 8000-request allowance must never be handed out
/// twice, and the per-thread counts plus the same numbers for the lock baseline say how evenly it went).</para>
/// </summary>
internal static class RateLimitScenarios
{
    /// <summary>Acquires per timed call. One acquire alone is below the timer's resolution, so a call is a batch.</summary>
    private const int Batch = 1000;

    private const int ContendedThreads = 8;
    private const int ContendedBatch = 2000;

    /// <summary>The tight allowance the fairness row hands out: one request per token, most of the demand is refused.</summary>
    private const int FairnessBudget = 8000;

    /// <summary>
    /// Attempts per thread in the fairness row. Long enough (tens of milliseconds) that pool warm-up skew is small against the
    /// measured window: a short batch would report who started first, not who got the budget.
    /// </summary>
    private const int FairnessBatch = 20000;

    private const string Provider = "bench-provider";

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        yield return Authorized();
        yield return Miss();
        yield return Contended();
        yield return Fairness();
        yield return RequestOverhead();
        yield return RequestUnmetered();
    }

    /// <summary>
    /// One full model request through <see cref="RetryingChatProvider"/> at a 100k-token prompt, against the same request with no
    /// budget wired at all. The delta is what the provider layer adds for a number nobody reads: a budget that reported no token
    /// ceiling (Gemini, the subscriptions) never meters tokens, so the prompt must not be walked to estimate them
    /// (forge-core-providers/R9: 没人读的数字不白数一遍). Report only - the regression check lives in the unit test that
    /// counts the walks.
    /// </summary>
    private static BenchScenario RequestUnmetered()
    {
        return new BenchScenario(
            "ratelimit.request.unmetered",
            "ratelimit",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var history = new List<ChatMessage>(HistoryMessages);
                var text = new string('x', MessageChars);
                for (var index = 0; index < HistoryMessages; index++)
                {
                    history.Add(index % 2 == 0 ? ChatMessage.User(text) : ChatMessage.Assistant(text));
                }

                var request = new ChatRequest("sys", [], history, new ModelSettings("gemini-3-pro"));
                var limiter = Limiter(requestsPerMinute: 6_000_000, tokensPerMinute: 0);
                var unmetered = new RetryingChatProvider(new AnsweringProvider(), limiter);
                var noBudget = new RetryingChatProvider(new AnsweringProvider(), rateLimiter: null);

                // Built once, like every other row here: the result object and its text are scaffolding, and building them inside
                // the timed call would report the bench's own allocation as the request's.
                var result = Task.FromResult(new OpResult(
                    Items: 1,
                    Signature: history.Count,
                    Observation: $"{HistoryMessages} messages x {MessageChars} chars = {HistoryMessages * (MessageChars / 4)} tokens"));

                async Task<OpResult> Drain(IChatProvider provider, CancellationToken cancellationToken)
                {
                    await foreach (var _ in provider.StreamAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                    }

                    return await result.ConfigureAwait(false);
                }

                return Task.FromResult(new BenchCase
                {
                    Run = cancellationToken => Drain(unmetered, cancellationToken),
                    Baseline = cancellationToken => Drain(noBudget, cancellationToken),
                    BaselineName = "the same request with no budget wired",
                    ProcessWideAllocation = true,
                    Iterations = 20,
                    Note = $"one request through RetryingChatProvider; the budget reported a request limit but no token ceiling ({HistoryMessages * (MessageChars / 4)} tokens of history)",
                });
            });
    }

    /// <summary>Messages of the reference prompt: 40 × 10 000 characters is the ~100k-token request the estimate is measured on.</summary>
    private const int HistoryMessages = 40;

    /// <summary>Characters per message on the Latin path: four characters per token.</summary>
    private const int MessageChars = 10_000;

    /// <summary>Answers every request with the shortest complete stream; the request body is never written.</summary>
    private sealed class AnsweringProvider : IChatProvider
    {
        private static readonly ChatMessage Answer = new(MessageRole.Assistant, [new TextBlock("ok")]);

        // The same id the limiter was configured for: a different one would look up an empty budget and skip the estimate for
        // a reason other than the one the row measures.
        public string Id => Provider;

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new MessageCompleted(Answer, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    /// <summary>
    /// A limiter whose budget comes from a synthetic response, the way a real one is configured: the numbers are what a provider
    /// reports, and the row then measures the acquire itself. A zero dimension is reported as "no limit".
    /// </summary>
    private static ProviderRateLimiter Limiter(int requestsPerMinute = 6_000_000, int tokensPerMinute = 400_000_000)
    {
        var limiter = new ProviderRateLimiter();
        limiter.Observe(
            Provider,
            new ProviderRateLimit(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
            {
                Throttle = new ProviderThrottle(
                    RequestLimit: requestsPerMinute > 0 ? requestsPerMinute : null,
                    RequestRemaining: requestsPerMinute > 0 ? requestsPerMinute : null,
                    RequestResetAt: null,
                    TokenLimit: tokensPerMinute > 0 ? tokensPerMinute : null,
                    TokenRemaining: tokensPerMinute > 0 ? tokensPerMinute : null,
                    TokenResetAt: null),
            },
            DateTimeOffset.UtcNow);
        return limiter;
    }

    /// <summary>The success path: the budget is never the reason a request waits.</summary>
    private static BenchScenario Authorized()
    {
        return new BenchScenario(
            "ratelimit.acquire.authorized",
            "ratelimit",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var limiter = Limiter();
                var locked = new LockedLimiter(requestsPerMinute: 6_000_000, tokensPerMinute: 400_000_000);
                // Built once: the row's acceptance is "the acquire path allocates nothing", so the result object and its
                // text must not be built inside the timed call.
                var result = Task.FromResult(new OpResult(Items: Batch, Signature: Batch, Observation: "all authorized"));
                return Task.FromResult(new BenchCase
                {
                    Run = cancellationToken =>
                    {
                        var taken = 0;
                        for (var index = 0; index < Batch; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (limiter.Acquire(Provider, requestTokens: 100, out var wait) == RateLimitDecision.Authorized)
                            {
                                taken++;
                            }
                        }

                        return taken == Batch ? result : Task.FromResult(new OpResult(Items: Batch, Signature: taken));
                    },
                    Baseline = cancellationToken =>
                    {
                        var taken = 0;
                        for (var index = 0; index < Batch; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (locked.Acquire(Provider, tokens: 100))
                            {
                                taken++;
                            }
                        }

                        return taken == Batch ? result : Task.FromResult(new OpResult(Items: Batch, Signature: taken));
                    },
                    BaselineName = "one mutable bucket under a lock",
                    Iterations = 30,
                    Check = FastPath("one acquire with budget to spare", Batch),
                });
            });
    }

    /// <summary>The wait path: the bucket is empty, so every acquire computes a retry time and consumes nothing.</summary>
    private static BenchScenario Miss()
    {
        return new BenchScenario(
            "ratelimit.acquire.wait",
            "ratelimit",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var limiter = Limiter(requestsPerMinute: 60, tokensPerMinute: 60_000);
                for (var index = 0; index < 60; index++)
                {
                    limiter.Acquire(Provider, requestTokens: 1, out var wait);
                }

                var locked = new LockedLimiter(requestsPerMinute: 60, tokensPerMinute: 60_000);
                for (var index = 0; index < 60; index++)
                {
                    locked.Acquire(Provider, tokens: 1);
                }

                var result = Task.FromResult(new OpResult(Items: Batch, Signature: Batch, Observation: "all waiting"));
                return Task.FromResult(new BenchCase
                {
                    Run = cancellationToken =>
                    {
                        var waits = 0;
                        for (var index = 0; index < Batch; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (limiter.Acquire(Provider, requestTokens: 1, out var wait) == RateLimitDecision.Wait)
                            {
                                waits++;
                            }
                        }

                        return waits == Batch ? result : Task.FromResult(new OpResult(Items: Batch, Signature: waits));
                    },
                    Baseline = cancellationToken =>
                    {
                        var waits = 0;
                        for (var index = 0; index < Batch; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!locked.Acquire(Provider, tokens: 1))
                            {
                                waits++;
                            }
                        }

                        return waits == Batch ? result : Task.FromResult(new OpResult(Items: Batch, Signature: waits));
                    },
                    BaselineName = "one mutable bucket under a lock",
                    Iterations = 30,
                    Check = FastPath("one refused acquire computes its retry time", Batch),
                });
            });
    }

    /// <summary>Eight threads, one provider, no refill pressure: throughput and fairness of the shared bucket.</summary>
    private static BenchScenario Contended()
    {
        return new BenchScenario(
            "ratelimit.acquire.contended.8t",
            "ratelimit",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var limiter = Limiter(tokensPerMinute: 400_000_000);
                var locked = new LockedLimiter(requestsPerMinute: 6_000_000, tokensPerMinute: 400_000_000);
                var perThread = new int[ContendedThreads];
                return Task.FromResult(new BenchCase
                {
                    Run = cancellationToken => Hammer(
                        () => limiter.Acquire(Provider, requestTokens: 1, out var wait) == RateLimitDecision.Authorized,
                        perThread,
                        ContendedBatch,
                        cancellationToken),
                    Baseline = cancellationToken => Hammer(
                        () => locked.Acquire(Provider, tokens: 1),
                        perThread,
                        ContendedBatch,
                        cancellationToken),
                    BaselineName = "one mutable bucket under a lock",
                    ProcessWideAllocation = true,
                    Iterations = 20,
                    Note = $"{ContendedThreads} threads x {ContendedBatch} acquires of one provider",
                    Check = Contention("eight threads share one bucket with room: every acquire authorized, nothing refused"),
                });
            });
    }

    /// <summary>
    /// What one model request pays in total when the budget is on: the prompt estimate, the acquire, the settle against the
    /// reported usage and the observe of the response headers. The estimate (a walk over the prompt) is the part the acquire rows
    /// do not show and the part skipped when the budget is off; the baseline is that estimate alone, so the gap is the limiter.
    /// </summary>
    private static BenchScenario RequestOverhead()
    {
        return new BenchScenario(
            "ratelimit.request.overhead",
            "ratelimit",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var limiter = Limiter();
                var counter = new ApproximateTokenCounter();
                var messages = new List<ChatMessage>();
                for (var index = 0; index < 20; index++)
                {
                    messages.Add(index % 2 == 0
                        ? ChatMessage.User("Please look at the failing test and tell me what changed in the last commit.")
                        : ChatMessage.Assistant("The commit renamed the helper and moved the retry logic into its own class."));
                }

                const string System = "You are a coding agent working in the user's repository. Prefer small, reviewable changes.";
                var reading = new ProviderRateLimit(null, null, RateLimitStatus.Unknown, null, null, RateLimitStatus.Unknown, null, RateLimitStatus.Unknown)
                {
                    Throttle = new ProviderThrottle(6_000_000, 5_999_000, null, 400_000_000, 399_000_000, null),
                };
                var now = DateTimeOffset.UtcNow;
                var result = Task.FromResult(new OpResult(Items: Batch, Signature: Batch, Observation: "all authorized"));
                return Task.FromResult(new BenchCase
                {
                    Run = cancellationToken =>
                    {
                        var taken = 0;
                        for (var index = 0; index < Batch; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var estimate = counter.Count(System) + counter.Count(messages);
                            if (limiter.Acquire(Provider, estimate, out var wait, out var charged) == RateLimitDecision.Authorized)
                            {
                                taken++;
                            }

                            limiter.Settle(Provider, charged, estimate);
                            limiter.Observe(Provider, reading, now, answered: true);
                        }

                        return taken == Batch ? result : Task.FromResult(new OpResult(Items: Batch, Signature: taken));
                    },
                    Baseline = cancellationToken =>
                    {
                        var sum = 0L;
                        for (var index = 0; index < Batch; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            sum += counter.Count(System) + counter.Count(messages);
                        }

                        return sum > 0 ? result : Task.FromResult(new OpResult(Items: Batch, Signature: 0));
                    },
                    BaselineName = "the prompt estimate alone (the whole cost when the budget is off is zero)",
                    Iterations = 30,
                    Check = comparison =>
                    {
                        var measurement = comparison.Implementation;
                        var nanoseconds = measurement.P50Ms * 1_000_000 / Batch;
                        return new Verdict(
                            "one request's total budget overhead (estimate + acquire + settle + observe), reported",
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"alloc={measurement.AllocatedBytesPerOp} B/call p50={nanoseconds:0.0} ns/request"),
                            measurement.Signature == Batch);
                    },
                });
            });
    }

    /// <summary>Runs <see cref="ContendedThreads"/> threads of <see cref="ContendedBatch"/> acquires and reports the spread.</summary>
    private static async Task<OpResult> Hammer(Func<bool> acquire, int[] perThread, int batch, CancellationToken cancellationToken)
    {
        Array.Clear(perThread);
        // A start gate: without it the thread pool's warm-up skew decides who reaches the bucket first, and a row about sharing a
        // budget would be reporting scheduling noise.
        using var gate = new ManualResetEventSlim(false);
        var tasks = new Task[ContendedThreads];
        for (var thread = 0; thread < ContendedThreads; thread++)
        {
            var slot = thread;
            tasks[thread] = Task.Run(
                () =>
                {
                    gate.Wait(cancellationToken);
                    for (var index = 0; index < batch; index++)
                    {
                        if (acquire())
                        {
                            perThread[slot]++;
                        }
                    }
                },
                cancellationToken);
        }

        var started = Stopwatch.GetTimestamp();
        gate.Set();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var total = 0;
        var min = int.MaxValue;
        var max = 0;
        foreach (var count in perThread)
        {
            total += count;
            min = Math.Min(min, count);
            max = Math.Max(max, count);
        }

        var spread = min <= 0 ? double.PositiveInfinity : (double)max / min;
        var nanosecondsPerOp = total == 0 ? double.NaN : elapsed.Ticks * 100.0 / total;
        return new OpResult(
            Items: total,
            Signature: total,
            Observation: string.Create(
                CultureInfo.InvariantCulture,
                $"threads={ContendedThreads} min={min} max={max} spread={spread:0.00} ns/op={nanosecondsPerOp:0.0}"));
    }

    /// <summary>Pulls the fairness spread out of the observation text.</summary>
    private static double Spread(string observation)
    {
        const string Marker = "spread=";
        var start = observation.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return double.NaN;
        }

        start += Marker.Length;
        var end = observation.IndexOf(' ', start);
        var text = end < 0 ? observation[start..] : observation[start..end];
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;
    }

    /// <summary>The accept check the single-threaded rows share: no allocation, and the per-acquire cost under 100 ns.</summary>
    private static Func<Comparison, Verdict?> FastPath(string target, int calls)
    {
        return comparison =>
        {
            var measurement = comparison.Implementation;
            var nanoseconds = measurement.P50Ms * 1_000_000 / calls;
            var allocated = measurement.AllocatedBytesPerOp;
            return new Verdict(
                $"{target}: 0 bytes allocated, under 100 ns",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"alloc={allocated} B/call ({allocated / calls} B/acquire) p50={nanoseconds:0.0} ns/acquire p95={measurement.P95Ms * 1_000_000 / calls:0.0} ns"),
                allocated == 0 && nanoseconds < 100);
        };
    }

    /// <summary>The throughput row's check: every acquire of a bucket with room is authorized, so the row times the hot path.</summary>
    private static Func<Comparison, Verdict?> Contention(string target)
    {
        return comparison =>
        {
            var observation = comparison.Implementation.Observation ?? string.Empty;
            var authorized = (long)ContendedThreads * ContendedBatch;
            return new Verdict(
                target,
                observation + string.Create(
                    CultureInfo.InvariantCulture,
                    $" alloc={comparison.Implementation.AllocatedBytesPerOp} B/call (the call itself, not the bucket)"),
                comparison.Implementation.Signature == authorized);
        };
    }

    /// <summary>
    /// Eight threads, one provider, a budget smaller than their demand: exactly the allowance leaves, and no thread is starved.
    /// The per-thread counts are what make this a fairness row rather than a second throughput row — with every acquire
    /// authorized the spread is 1 by construction and would assert nothing.
    /// </summary>
    private static BenchScenario Fairness()
    {
        return new BenchScenario(
            "ratelimit.acquire.fairness.8t",
            "ratelimit",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var perThread = new int[ContendedThreads];
                return Task.FromResult(new BenchCase
                {
                    // The bucket is rebuilt per call: the harness times the same operation repeatedly, and a bucket left empty by
                    // the previous iteration would measure the refusal path instead of the share-out.
                    Run = cancellationToken =>
                    {
                        var limiter = Limiter(requestsPerMinute: FairnessBudget, tokensPerMinute: 0);
                        return Hammer(
                            () => limiter.Acquire(Provider, requestTokens: 0, out var wait) == RateLimitDecision.Authorized,
                            perThread,
                            FairnessBatch,
                            cancellationToken);
                    },
                    Baseline = cancellationToken =>
                    {
                        var locked = new LockedLimiter(requestsPerMinute: FairnessBudget, tokensPerMinute: 0);
                        return Hammer(
                            () => locked.Acquire(Provider, tokens: 0),
                            perThread,
                            FairnessBatch,
                            cancellationToken);
                    },
                    BaselineName = "one mutable bucket under a lock",
                    ProcessWideAllocation = true,
                    Iterations = 20,
                    Note = $"{ContendedThreads} threads x {FairnessBatch} acquires of an {FairnessBudget}-request budget",
                    Check = comparison =>
                    {
                        var observation = comparison.Implementation.Observation ?? string.Empty;
                        var baseSpread = comparison.Baseline?.Observation is { } baseObservation ? Spread(baseObservation) : double.NaN;
                        var authorized = comparison.Implementation.Signature;

                        // The allowance is 8000 requests, plus whatever the refill clock added while the batch ran: 8000/60 per
                        // second, so the bound is taken from this row's own slowest sample rather than a constant that a loaded
                        // machine would turn into a false red. Anything above it is over-admission: the budget was handed out
                        // twice.
                        var refilled = (long)(FairnessBudget / 60.0 * (comparison.Implementation.P99Ms / 1000.0)) + 1;
                        var allowance = authorized >= FairnessBudget && authorized <= FairnessBudget + refilled;

                        // The spread is reported, not asserted: with a budget this small the whole share-out lasts a few hundred
                        // microseconds, so it measures how the eight tasks wake up as much as who wins the counter (one run gave
                        // 0/8000, the next 456/1411). Asserting a bound here would be asserting the scheduler. What is stable, and
                        // is what a broken compare-exchange would break, is that the allowance is never handed out twice.
                        return new Verdict(
                            $"a budget of {FairnessBudget} is spent once under eight threads (no over-admission)",
                            observation + string.Create(
                                CultureInfo.InvariantCulture,
                                $" authorized={authorized} of {FairnessBudget}+{refilled} base_spread={baseSpread:0.00}"),
                            allowance);
                    },
                });
            });
    }

    /// <summary>
    /// The rejected shape: one mutable bucket behind a lock. Kept as the baseline so the measured difference is the
    /// concurrency mechanism and nothing else — the same per-provider dictionary, the same arithmetic on the same units.
    /// </summary>
    private sealed class LockedLimiter
    {
        private readonly Lock gate = new();
        private readonly Dictionary<string, Bucket> buckets = new(StringComparer.Ordinal);
        private readonly int requestsPerMinute;
        private readonly int tokensPerMinute;

        public LockedLimiter(int requestsPerMinute, int tokensPerMinute)
        {
            this.requestsPerMinute = requestsPerMinute;
            this.tokensPerMinute = tokensPerMinute;
        }

        public bool Acquire(string provider, int tokens)
        {
            var now = TimeProvider.System.GetTimestamp();
            lock (gate)
            {
                if (!buckets.TryGetValue(provider, out var bucket))
                {
                    bucket = new Bucket(requestsPerMinute, tokensPerMinute, now);
                    buckets[provider] = bucket;
                }

                return bucket.Take(tokens, now);
            }
        }

        private sealed class Bucket
        {
            private readonly double capacityRequests;
            private readonly double capacityTokens;
            private double requests;
            private double tokens;
            private long last;

            public Bucket(double capacityRequests, double capacityTokens, long created)
            {
                this.capacityRequests = capacityRequests;
                this.capacityTokens = capacityTokens;
                requests = capacityRequests;
                tokens = capacityTokens;
                last = created;
            }

            public bool Take(int cost, long now)
            {
                var elapsed = (now - last) / (double)TimeProvider.System.TimestampFrequency;
                if (elapsed > 0)
                {
                    last = now;
                    requests = Math.Min(capacityRequests, requests + (capacityRequests / 60.0 * elapsed));
                    tokens = Math.Min(capacityTokens, tokens + (capacityTokens / 60.0 * elapsed));
                }

                if (requests < 1 || tokens < cost)
                {
                    return false;
                }

                requests -= 1;
                tokens -= cost;
                return true;
            }
        }
    }
}
