using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Forge.Logging;

/// <summary>
/// The one logging implementation the whole product shares: every process installs a sink once (<see cref="Start"/>),
/// every library writes through <see cref="Create"/>-derived loggers or the plain <see cref="Info"/>/<see cref="Warn"/>/
/// <see cref="Error"/> helpers, and <see cref="Report"/> is the escape hatch for a failure caught inside a <c>catch</c>.
/// <para>The factory defaults to <see cref="NullLoggerFactory"/> so a test host or a tool writes nothing until someone
/// installs a sink; a logger obtained before that still reaches the right sink afterwards, because it resolves the
/// factory at call time. Nothing here throws: a logging failure must never change the caller's outcome.</para>
/// <para>A turn that knows its session wraps itself in <see cref="Scope"/>, and every line the flow writes — the loop, its
/// tools, a failure reported out of a <c>catch</c> — then carries that session as a column, with no per-call-site habit
/// left to keep the id in the message.</para>
/// </summary>
public static class ForgeLog
{
    private const int MaxCachedAreaLoggers = 512;

    private static readonly Lock Gate = new();
    private static readonly ConcurrentDictionary<string, ILogger> AreaLoggers = new(StringComparer.Ordinal);
    private static int cachedAreaLoggerCount;
    private static ILoggerFactory current = NullLoggerFactory.Instance;

    /// <summary>The category of the logger <see cref="Scope"/> pushes through; no line is ever written under it.</summary>
    private const string ScopeCategory = "diagnostics.scope";

    /// <summary>Pushes session scopes into whichever factory is installed at call time, exactly like a write does.</summary>
    private static readonly ILogger SessionScopes = Create(ScopeCategory);

    /// <summary>The factory installed right now; tests capture lines by installing their own through <see cref="Use"/>.</summary>
    public static ILoggerFactory Current => Volatile.Read(ref current);

    /// <summary>A logger for <paramref name="category"/> that follows whichever factory is installed at call time.</summary>
    public static ILogger Create(string category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        return new ForwardingLogger(category);
    }

    public static void Info(string area, string message) => Write(LogLevel.Information, area, message, null);

    public static void Debug(string area, string message) => Write(LogLevel.Debug, area, message, null);

    /// <summary>
    /// Whether <paramref name="area"/> accepts <paramref name="level"/>; a broken logging factory or disposed sink is
    /// treated as disabled, so logging never changes whether a request runs.
    /// </summary>
    public static bool IsEnabled(LogLevel level, string area)
    {
        var category = string.IsNullOrWhiteSpace(area) ? InvalidArea : area;
        try
        {
            return GetOrCreateAreaLogger(category).IsEnabled(level);
        }
        catch (Exception)
        {
            // Mirror Write: logging must never change the caller's outcome.
            return false;
        }
    }

    public static void Warn(string area, string message) => Write(LogLevel.Warning, area, message, null);

    /// <summary>
    /// Warns about <paramref name="error"/> with the same shape as <see cref="Error"/>: for a failure nobody in this flow can
    /// handle but nobody may lose either — an unobserved task exception, whose owner is already gone and whose stack is the only
    /// thing that can still point at the code that let it happen.
    /// </summary>
    public static void Warn(string area, string message, Exception error) => Write(LogLevel.Warning, area, message, error);

    public static void Error(string area, string message, Exception? error = null) => Write(LogLevel.Error, area, message, error);

    /// <summary>For a failure that ends the process — an unhandled exception — so the level alone says how bad it is.</summary>
    public static void Critical(string area, string message, Exception? error = null) => Write(LogLevel.Critical, area, message, error);

    /// <summary>
    /// Reports <paramref name="error"/> under <paramref name="area"/> — a stable, greppable operation id such as
    /// <c>mcp.start</c>, never a formatted sentence. Nothing here is validated by throwing: a blank area becomes
    /// <c>diagnostics.invalid</c>, because the call site is inside a <c>catch</c> and has no way to recover from a guard
    /// that fired there.
    /// </summary>
    public static void Report(string area, Exception error)
        => Write(LogLevel.Error, area, area, error);

    /// <summary>
    /// Installs <paramref name="factory"/> until the returned scope is disposed, then restores the previous one. The
    /// caller keeps ownership of the factory and disposes it after the scope.
    /// </summary>
    public static IDisposable Use(ILoggerFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ILoggerFactory previous;
        lock (Gate)
        {
            previous = current;
            Volatile.Write(ref current, factory);
        }

        return new Restore(factory, previous);
    }

    /// <summary>
    /// The scope key <see cref="Scope"/> pushes its session id under; the writer (<see cref="ForgeLogStart"/>) reads the same
    /// name when it renders the session column, so key and renderer cannot drift apart.
    /// </summary>
    public const string SessionScopeKey = "session";

    /// <summary>
    /// Marks every line this async flow logs — across awaits, from worker threads, out of the agent loop and its tools — as
    /// belonging to the session <paramref name="sessionId"/>: the writer renders it as a <c>session=&lt;id&gt;</c> column between the
    /// level and the category, and only when one is set, so a line written outside any scope stays byte for byte what it
    /// always was. The context is <see cref="AsyncLocal"/> flow, not a property of a thread: a scope opened on the UI thread
    /// travels into a <c>Task.Run</c> the turn starts, and it does not leak into an unrelated turn that begins later on the
    /// same pooled thread.
    /// <para>Dispose the handle in the flow that opened it — the <c>using</c> a turn's own body gives it. Scopes nest safely:
    /// the innermost wins (a nested <c>Scope("child")</c> hides an outer <c>Scope("parent")</c> until it is disposed), and both
    /// stay on the stack, so disposing the inner one falls back to the outer rather than to none. A scope belongs to the
    /// factory installed when it was opened; a later <see cref="Use"/> does not carry it into the new factory's lines.
    /// A blank id is the one thing that throws (<see cref="ArgumentException"/>): the id is caller-supplied and an
    /// empty column would be worse than a loud mistake. Everything else is swallowed - a factory whose <c>BeginScope</c>
    /// fails yields a no-op handle and the lines carry no session.</para>
    /// </summary>
    public static IDisposable Scope(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        try
        {
            // The push reaches whichever factory is installed at call time and lands on the scope stack that factory's own
            // loggers snapshot at write time, so any logger — not the one that pushed — sees it on the lines it writes.
            return SessionScopes.BeginScope(new KeyValuePair<string, object?>(SessionScopeKey, sessionId)) ?? NoOpDisposable.Instance;
        }
        catch (Exception)
        {
            // The same never-throws contract as Write: a broken factory must not turn a scope open into a caller failure.
            return NoOpDisposable.Instance;
        }
    }

    /// <summary>The category a blank area collapses to; named here because the contract names it.</summary>
    public const string InvalidArea = "diagnostics.invalid";

    private static void Write(LogLevel level, string area, string message, Exception? error)
    {
        var category = string.IsNullOrWhiteSpace(area) ? InvalidArea : area;
        try
        {
            var logger = GetOrCreateAreaLogger(category);
            if (!logger.IsEnabled(level))
            {
                return;
            }

            logger.Log(level, default, message, error, static (text, _) => text);
        }
        catch (Exception)
        {
            // A disposed factory, a broken sink, a formatter that threw: none of it may turn into an exception on a
            // caller that was already reporting a failure.
        }
    }

    private static ILogger GetOrCreateAreaLogger(string category)
    {
        if (AreaLoggers.TryGetValue(category, out var cached))
        {
            return cached;
        }

        if (Volatile.Read(ref cachedAreaLoggerCount) < MaxCachedAreaLoggers)
        {
            var created = new ForwardingLogger(category);
            if (AreaLoggers.TryAdd(category, created))
            {
                Interlocked.Increment(ref cachedAreaLoggerCount);
                return created;
            }

            if (AreaLoggers.TryGetValue(category, out cached))
            {
                return cached;
            }
        }

        return Current.CreateLogger(category);
    }

    private sealed class Restore(ILoggerFactory installed, ILoggerFactory previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            lock (Gate)
            {
                // Only undo our own installation; a nested scope that already replaced it restores in its own order.
                if (ReferenceEquals(Current, installed))
                {
                    Volatile.Write(ref current, previous);
                }
            }
        }
    }

    /// <summary>A shared no-op handle for disabled logging sinks and degraded scopes.</summary>
    internal sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class ForwardingLogger(string category) : ILogger
    {
        private Binding? binding;

        private ILogger Inner()
        {
            var factory = Current;
            var cached = Volatile.Read(ref binding);
            if (cached is not null && ReferenceEquals(cached.Factory, factory))
            {
                return cached.Logger;
            }

            ILogger logger;
            try
            {
                logger = factory.CreateLogger(category);
            }
            catch (ObjectDisposedException)
            {
                // The factory was disposed at shutdown between reading Current and creating the logger.
                return NullLogger.Instance;
            }

            var created = new Binding(factory, logger);
            Interlocked.CompareExchange(ref binding, created, cached);
            return created.Logger;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            try
            {
                return Inner().BeginScope(state);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            try
            {
                return Inner().IsEnabled(logLevel);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                Inner().Log(logLevel, eventId, state, exception, formatter);
            }
            catch (ObjectDisposedException)
            {
                // A factory disposed at shutdown while a background task still logs: drop the line.
            }
        }

        private sealed record Binding(ILoggerFactory Factory, ILogger Logger);
    }
}
