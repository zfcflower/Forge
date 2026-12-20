using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Forge.Logging;

/// <summary>
/// Folds identical lines: the same category, level and text inside <see cref="window"/> is written once, and the next
/// write of that line carries the count it stands for. One renderer warning repeated per row and a connection that
/// retries a hundred times a minute both stop filling the file, and neither disappears — the count says how loud it was.
/// <para>The folding is done on the way in, so a filtered level costs nothing, and the file itself keeps every distinct
/// line in order. Lines that differ in any character (a session id, a path), or that carry a different exception, are
/// distinct and are all kept.</para>
/// </summary>
internal sealed class DeduplicatingLoggerFactory(ILoggerFactory inner, TimeSpan window, TimeProvider time) : ILoggerFactory
{
    private const int MaxKeys = 512;

    private readonly Lock gate = new();
    private readonly Dictionary<Key, Counted> seen = new(OrdinalKeyComparer.Instance);
    private readonly Dictionary<string, (ILogger Inner, Folding Wrapper)> loggers = new(StringComparer.Ordinal);
    private readonly long windowTicks = ComputeWindowTicks(window, time.TimestampFrequency);
    private long nextSweep = time.GetTimestamp();
    private int disposed;

    public ILogger CreateLogger(string categoryName)
    {
        lock (gate)
        {
            if (loggers.TryGetValue(categoryName, out var existing))
            {
                return existing.Wrapper;
            }

            var logger = inner.CreateLogger(categoryName);
            var wrapper = new Folding(logger, this, categoryName);
            loggers[categoryName] = (logger, wrapper);
            return wrapper;
        }
    }

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Flush();
        inner.Dispose();
    }

    /// <summary>
    /// Whether this line should reach the file; when it should, <paramref name="folded"/> is how many identical lines were
    /// dropped since the previous write of it. Callers that are turned away write nothing at all.
    /// </summary>
    internal bool Admit(string category, LogLevel level, string text, out int folded)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            folded = 0;
            return false;
        }

        if (windowTicks <= 0)
        {
            folded = 0;
            return true;
        }

        var key = new Key(category, level, text);
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                folded = 0;
                return false;
            }

            var now = time.GetTimestamp();
            if (now >= nextSweep)
            {
                Sweep(now);
                nextSweep = now + windowTicks;
            }

            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(seen, key, out var exists);
            if (exists && now - entry.LastWrite < windowTicks)
            {
                entry.Folded++;
                folded = 0;
                return false;
            }

            folded = exists ? entry.Folded : 0;
            entry = new Counted(now);
            if (seen.Count > MaxKeys)
            {
                Prune(now);
            }

            return true;
        }
    }

    /// <summary>Writes what was folded and not yet reported; the counts would otherwise die with the process.</summary>
    private void Flush()
    {
        List<(ILogger Logger, LogLevel Level, string Text, int Folded)> pending = [];
        lock (gate)
        {
            foreach (var (key, counted) in seen)
            {
                if (counted.Folded > 0 && loggers.TryGetValue(key.Category, out var entry))
                {
                    pending.Add((entry.Inner, key.Level, key.Text, counted.Folded));
                }
            }

            seen.Clear();
        }

        foreach (var (logger, level, text, folded) in pending)
        {
            // The inner logger only: this goes around Admit, or the summary line would fold itself.
            try
            {
                if (logger.IsEnabled(level))
                {
                    logger.Log(level, default, $"{text} (x{folded + 1})", null, static (state, _) => state);
                }
            }
            catch (Exception)
            {
                // A broken provider at shutdown has nobody left to tell.
            }
        }
    }

    /// <summary>
    /// Forgets expired lines that were never repeated. Without a pending fold count they are indistinguishable from a
    /// fresh key, so dropping them changes no output and stops quiet, one-off lines from keeping their text alive until
    /// the table overflows.
    /// </summary>
    private void Sweep(long now)
    {
        foreach (var (key, counted) in seen)
        {
            if (counted.Folded == 0 && now - counted.LastWrite >= windowTicks)
            {
                seen.Remove(key);
            }
        }
    }

    private void Prune(long now)
    {
        foreach (var (key, counted) in seen)
        {
            if (now - counted.LastWrite >= windowTicks)
            {
                seen.Remove(key);
            }
        }

        if (seen.Count > MaxKeys)
        {
            // Nothing expired (a burst of distinct lines): drop the window rather than grow without bound. The lines
            // themselves were written; only their fold counts are forgotten.
            seen.Clear();
        }
    }

    private static long ComputeWindowTicks(TimeSpan window, long frequency)
    {
        if (window <= TimeSpan.Zero || frequency <= 0)
        {
            return 0;
        }

        var ticks = window.TotalSeconds * frequency;
        return ticks >= long.MaxValue ? long.MaxValue : (long)ticks;
    }

    private readonly record struct Key(string Category, LogLevel Level, string Text);

    private sealed class OrdinalKeyComparer : IEqualityComparer<Key>
    {
        public static readonly OrdinalKeyComparer Instance = new();

        public bool Equals(Key x, Key y) =>
            x.Level == y.Level
            && string.Equals(x.Category, y.Category, StringComparison.Ordinal)
            && string.Equals(x.Text, y.Text, StringComparison.Ordinal);

        public int GetHashCode(Key obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.Category),
                obj.Level,
                StringComparer.Ordinal.GetHashCode(obj.Text));
    }

    private struct Counted(long lastWrite)
    {
        public long LastWrite = lastWrite;

        public int Folded;
    }

    private sealed class Folding(ILogger inner, DeduplicatingLoggerFactory owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }

            string text;
            try
            {
                text = formatter(state, exception);
            }
            catch (Exception)
            {
                // A formatter that throws must not cost the line: the state's own text is the fallback.
                text = state?.ToString() ?? string.Empty;
            }

            // A line carrying an exception is never folded: two different failures reported under the same area are two
            // different findings, and a type+message identity cannot tell them apart (every NullReferenceException has the
            // same message), so the second stack would be dropped exactly when a bug storm makes stacks matter most. The
            // floods this class exists for - a renderer warning, a retry - carry no exception.
            var folded = 0;
            if (exception is null && !owner.Admit(category, logLevel, text, out folded))
            {
                return;
            }

            if (folded > 0)
            {
                text = $"{text} (x{folded + 1})";
            }

            inner.Log(logLevel, eventId, text, exception, static (value, _) => value);
        }
    }
}
