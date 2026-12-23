using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Providers;
using Forge.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A provider request that finally fails leaves one line under the <c>provider</c> area, so a failed turn can be explained
/// from the app log alone. The transcript shows the error and the database keeps the turn row, but before this the log —
/// the one place every failure lands — said nothing about a stream that died mid-answer. Retries announce themselves
/// through <see cref="RetryWait"/>, so the line belongs to the give-up only, and a caller's own cancellation is not a
/// provider failure at all.
/// </summary>
[Collection(ForgeLogCollection.Name)]
public sealed class ProviderFailureLogTests
{
    private static readonly ChatRequest Request = new("system", [], [ChatMessage.User("hi")], new ModelSettings("model"));

    private const string Truncated =
        "gw: response stream ended before the turn completed (after 2.0s, 1.0s since last chunk, 9 bytes).";

    [Fact]
    public async Task A_request_that_gives_up_logs_its_failure_once_after_the_last_attempt()
    {
        var inner = new TruncatingProvider();
        var provider = Pipeline(inner);
        var captured = new ProviderLines();

        using (ForgeLog.Use(captured))
        {
            var failure = await Assert.ThrowsAsync<ProviderException>(
                () => DrainAsync(provider, TestContext.Current.CancellationToken));
            Assert.Equal(Truncated, failure.Message);
        }

        // Three attempts, one line: the two retries were already announced as RetryWait events.
        Assert.Equal(3, inner.Calls);
        Assert.Equal([Truncated], captured.Lines);
    }

    [Fact]
    public async Task A_cancelled_request_is_not_logged_as_a_provider_failure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new HangingProvider(started);
        var provider = Pipeline(inner);
        var captured = new ProviderLines();

        using var cts = new CancellationTokenSource();
        using (ForgeLog.Use(captured))
        {
            var drain = DrainAsync(provider, cts.Token);
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain);
        }

        Assert.Equal(1, inner.Calls);
        Assert.Empty(captured.Lines);
    }

    private static RetryingChatProvider Pipeline(IChatProvider inner) => new(
        inner,
        rateLimiter: null,
        delayAsync: (_, _) => ValueTask.CompletedTask,
        jitter: static ceiling => ceiling);

    private static async Task DrainAsync(IChatProvider provider, CancellationToken ct = default)
    {
        await foreach (var _ in provider.StreamAsync(Request, ct))
        {
        }
    }

    /// <summary>An endpoint whose stream ends without a terminal event: retryable, with nothing yielded yet.</summary>
    private sealed class TruncatingProvider : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            Calls++;
            yield return Truncate();
        }

        private static ChatStreamEvent Truncate() =>
            throw new ProviderException(ProviderFailureLogTests.Truncated, retryable: true);
    }

    /// <summary>An endpoint that produced output and then waits, so the caller's cancellation is the one that ends it.</summary>
    private sealed class HangingProvider(TaskCompletionSource started) : IChatProvider
    {
        public int Calls { get; private set; }

        public string Id => "gw";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Calls++;
            yield return new TextDelta("hi");
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private sealed class ProviderLines : ILoggerFactory
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ProviderLogger(categoryName, Lines);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class ProviderLogger(string category, List<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => category == "provider" && logLevel == LogLevel.Warning;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    lines.Add(formatter(state, exception));
                }
            }
        }
    }
}
