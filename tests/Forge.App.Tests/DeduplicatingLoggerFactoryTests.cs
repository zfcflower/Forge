using System.Runtime.CompilerServices;
using Forge.Abstractions.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The folding window is a bounded cache, not a history: repeated lines keep their count until the next write, while a
/// line that was only seen once must not keep its text alive past the window. The cap still drops fold counts on a burst
/// of distinct lines rather than dropping the lines themselves.
/// </summary>
public sealed class DeduplicatingLoggerFactoryTests
{
    [Fact]
    public void Repeated_lines_are_folded_until_the_window_ends_and_the_next_write_carries_the_count()
    {
        var clock = new ManualTimeProvider();
        var recording = new RecordingLoggerFactory();
        using var factory = new DeduplicatingLoggerFactory(recording, TimeSpan.FromMinutes(1), clock);
        var logger = factory.CreateLogger("renderer");

        Log(logger, "same line");
        Log(logger, "same line");
        clock.Advance(TimeSpan.FromMinutes(1));
        Log(logger, "same line");

        Assert.Equal(["same line", "same line (x2)"], recording.Lines);
    }

    [Fact]
    public void An_unrepeated_line_releases_its_text_after_the_window()
    {
        var clock = new ManualTimeProvider();
        var factory = new DeduplicatingLoggerFactory(new DiscardingLoggerFactory(), TimeSpan.FromMinutes(1), clock);
        using (factory)
        {
            var logger = factory.CreateLogger("renderer");
            var tracked = LogUnretained(logger);

            Collect();
            Assert.True(tracked.IsAlive, "the folding window must still hold a distinct line until it expires");

            clock.Advance(TimeSpan.FromMinutes(1));
            Log(logger, "next line");

            Collect();
            Assert.False(tracked.IsAlive, "an expired line with no folded count must not keep its text alive");
        }
    }

    [Fact]
    public void More_than_512_distinct_lines_forget_fold_counts_but_every_line_is_written()
    {
        var clock = new ManualTimeProvider();
        var recording = new RecordingLoggerFactory();
        using var factory = new DeduplicatingLoggerFactory(recording, TimeSpan.FromMinutes(1), clock);
        var logger = factory.CreateLogger("renderer");

        Log(logger, "repeated");
        Log(logger, "repeated");
        for (var i = 0; i < 512; i++)
        {
            Log(logger, $"distinct {i}");
        }

        Log(logger, "repeated");

        Assert.Equal(514, recording.Lines.Count);
        Assert.Equal("repeated", recording.Lines[0]);
        Assert.Equal("distinct 511", recording.Lines[512]);
        Assert.Equal("repeated", recording.Lines[^1]);
    }

    [Fact]
    public async Task Concurrent_writes_of_one_line_are_folded_into_one_count()
    {
        var recording = new RecordingLoggerFactory();
        var factory = new DeduplicatingLoggerFactory(recording, TimeSpan.FromHours(1), TimeProvider.System);
        using (factory)
        {
            var logger = factory.CreateLogger("renderer");
            var cancellation = TestContext.Current.CancellationToken;
            var workers = new Task[8];
            for (var worker = 0; worker < workers.Length; worker++)
            {
                workers[worker] = Task.Run(() =>
                {
                    for (var i = 0; i < 100; i++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        Log(logger, "storm");
                    }
                }, cancellation);
            }

            await Task.WhenAll(workers);
        }

        Assert.Equal(["storm", "storm (x800)"], recording.Lines);
    }

    private static void Log(ILogger logger, string text)
        => logger.Log(LogLevel.Warning, default, text, exception: null, static (value, _) => value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LogUnretained(ILogger logger)
    {
        var text = string.Concat(new string('x', 4096), " tail");
        Log(logger, text);
        return new WeakReference(text);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => timestamp;

        public void Advance(TimeSpan by) => timestamp += (long)by.TotalMilliseconds;
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(RecordingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines)
                {
                    owner.Lines.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class DiscardingLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new DiscardingLogger();

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class DiscardingLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
            }
        }
    }
}
