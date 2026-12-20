using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ZLogger;
using ZLogger.Providers;

namespace Forge.Logging;

/// <summary>
/// Installs the shared log file for one process: <c>&lt;data root&gt;/logs/forge-&lt;role&gt;-&lt;date&gt;_&lt;pid&gt;_&lt;n&gt;.log</c>, a plain-text
/// line per event, identical folding of repeated lines, the <see cref="Trace"/> bridge and the startup banner. Every
/// process that runs product code calls this (or <see cref="StartDeferred"/> for a short-lived worker) once before
/// doing anything else; the libraries only depend on <see cref="ForgeLog"/>, so the writer lives in exactly one place.
/// <para>An unwritable log directory must never stop the product from starting: <see cref="Start"/> returns a no-op
/// handle and the process runs without a file, which is also what a test host gets when it installs its own factory.</para>
/// </summary>
public static class ForgeLogStart
{
    /// <summary>Overrides the minimum level (<c>Trace</c>/<c>Debug</c>/<c>Information</c>/<c>Warning</c>/<c>Error</c>).</summary>
    public const string LevelVariable = "FORGE_LOG_LEVEL";

    public const string LogsDirectoryName = "logs";
    public const string LogExtension = ".log";
    public const int RollSizeKilobytes = 10 * 1024;

    /// <summary>How long a log file is kept; pruned in the background at startup.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

    /// <summary>Identical lines (same category, level and text) inside this window are folded into one line.</summary>
    internal static readonly TimeSpan DedupeWindow = TimeSpan.FromMinutes(1);

    public const string StartupCategory = "startup";
    public const string CrashCategory = "crash";
    public const string TraceCategory = "trace";

    /// <summary>
    /// Configures the file sink for this process and installs it in <see cref="ForgeLog"/>. <paramref name="role"/> names
    /// the process (<c>app</c>, <c>host</c>, <c>worker</c>, <c>executor</c>) and is part of the file name, so one incident
    /// is four files side by side in the same directory. Disposing the result flushes what was folded, removes the
    /// <see cref="Trace"/> bridge and closes the file.
    /// </summary>
    public static IDisposable Start(string role, string dataRoot, string? workspace = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var level = ParseLevel(Environment.GetEnvironmentVariable(LevelVariable));
        var factory = TryCreateFactory(role, dataRoot, level);
        if (factory is null)
        {
            return ForgeLog.NoOpDisposable.Instance;
        }

        var installed = ForgeLog.Use(factory);
        var bridge = new TraceBridge();
        Trace.Listeners.Add(bridge);
        WriteBanner(factory, role, dataRoot, workspace, level);
        StartPrune(Path.Combine(dataRoot, LogsDirectoryName));
        return new Teardown(factory, installed, bridge);
    }

    /// <summary>
    /// Installs the same rolling-file sink as <see cref="Start"/> but creates it only when a logger is first requested
    /// (the first log write, scope or level check). Short-lived workers that never touch logging do not open a file,
    /// create a log directory or start the retention thread; the first logger (including a crash report) still
    /// initializes the real sink, writes the banner first and flushes on disposal.
    /// </summary>
    public static IDisposable StartDeferred(string role, string dataRoot, string? workspace = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var factory = new DeferredLoggerFactory(role, dataRoot, workspace);
        var installed = ForgeLog.Use(factory);
        var bridge = new TraceBridge();
        Trace.Listeners.Add(bridge);
        return new Teardown(factory, installed, bridge);
    }

    private static ILoggerFactory? TryCreateFactory(string role, string dataRoot, LogLevel level)
    {
        var directory = Path.Combine(dataRoot, LogsDirectoryName);
        try
        {
            var file = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(level)
                .AddZLoggerRollingFile(options =>
                {
                    var processId = Environment.ProcessId;
                    options.FilePathSelector = (openedAt, sequence) => Path.Combine(directory, FileName(role, openedAt, sequence, processId));
                    options.RollingInterval = RollingInterval.Day;
                    options.RollingSizeKB = RollSizeKilobytes;
                    // The snapshot of open scopes that carries a session id to the formatter (see ConfigureFormatter). The
                    // state is pooled, so a line without a scope pays one queue round trip and no allocation; a line inside a
                    // ForgeLog.Scope additionally pays one small string for its session column — the column is the only per-line
                    // cost the feature has.
                    options.IncludeScopes = true;
                    options.UsePlainTextFormatter(ConfigureFormatter);
                }));
            return new DeduplicatingLoggerFactory(file, DedupeWindow, TimeProvider.System);
        }
        catch (Exception)
        {
            // An unwritable data root (a file named "logs", ACLs, a locked file) must not stop the process from starting:
            // run without a log file rather than without a window.
            return null;
        }
    }

    /// <summary>
    /// Logs unhandled exceptions as Critical and, when the process is going down, disposes <paramref name="logging"/> so
    /// the buffered lines (and the crash itself) reach the file. Unobserved task exceptions are Warnings, each with the
    /// exception itself — its inner exceptions and stacks are the only record of what the task that nobody awaited did.
    /// </summary>
    public static void CaptureCrashes(IDisposable logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                ForgeLog.Critical(CrashCategory, $"unhandled exception (terminating: {args.IsTerminating})", exception);
            }
            else
            {
                ForgeLog.Critical(CrashCategory, $"unhandled non-exception object (terminating: {args.IsTerminating})");
            }

            if (args.IsTerminating)
            {
                logging.Dispose();
            }
        };
        TaskScheduler.UnobservedTaskException += static (_, args) => ReportUnobservedTaskException(args.Exception);
    }

    /// <summary>
    /// The one line an unobserved task exception gets. The exception goes in whole: it is an <see cref="AggregateException"/>
    /// whose message alone says nothing, and its inner exceptions are what name the faulted task's own code.
    /// </summary>
    internal static void ReportUnobservedTaskException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ForgeLog.Warn(CrashCategory, "unobserved task exception", exception);
    }

    /// <summary>Parses <c>FORGE_LOG_LEVEL</c>; anything other than the five documented names (case-insensitive) is Information.</summary>
    public static LogLevel ParseLevel(string? value)
    {
        if (value is not null)
        {
            var text = value.Trim();
            if (text.Equals("Trace", StringComparison.OrdinalIgnoreCase))
            {
                return LogLevel.Trace;
            }

            if (text.Equals("Debug", StringComparison.OrdinalIgnoreCase))
            {
                return LogLevel.Debug;
            }

            if (text.Equals("Warning", StringComparison.OrdinalIgnoreCase))
            {
                return LogLevel.Warning;
            }

            if (text.Equals("Error", StringComparison.OrdinalIgnoreCase))
            {
                return LogLevel.Error;
            }
        }

        return LogLevel.Information;
    }

    /// <summary>
    /// <c>forge-&lt;role&gt;-yyyyMMdd_pid_seq.log</c>; the date is the local day the file was opened. The pid is in the name
    /// because a role is not a process: several plugin workers and up to <c>--script-workers</c> executors run at once, and
    /// two of them sharing one file would interleave their lines or lose one side's writes entirely.
    /// </summary>
    public static string FileName(string role, DateTimeOffset openedAt, int sequence, int processId)
        => $"forge-{role}-{openedAt.ToLocalTime():yyyyMMdd}_{processId}_{sequence}{LogExtension}";

    /// <summary>
    /// Deletes <c>*.log</c> files in <paramref name="directory"/> last written before <paramref name="now"/> minus
    /// <paramref name="maxAge"/>. Other files and every failure are left alone. Returns the number of files deleted.
    /// </summary>
    public static int PruneOldLogs(string directory, DateTime now, TimeSpan maxAge)
    {
        var deleted = 0;
        try
        {
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            var cutoff = now - maxAge;
            foreach (var path in Directory.EnumerateFiles(directory, "*" + LogExtension, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTime(path) < cutoff)
                    {
                        File.Delete(path);
                        deleted++;
                    }
                }
                catch (Exception)
                {
                    // In use or read-only: it goes on the next start.
                }
            }
        }
        catch (Exception)
        {
            // Retention is best effort and must not hurt startup.
        }

        return deleted;
    }

    /// <summary>
    /// One line naming the build and the environment it runs in — the first thing anyone reading a log wants and the one
    /// thing no other line carries. It follows <c>FORGE_LOG_LEVEL</c> like every other line, so a process started at
    /// Warning has no banner by design.
    /// </summary>
    private static void WriteBanner(ILoggerFactory factory, string role, string dataRoot, string? workspace, LogLevel level)
    {
        try
        {
            var logger = factory.CreateLogger(StartupCategory);
            if (!logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            var message = string.Create(
                CultureInfo.InvariantCulture,
                $"forge {Version()} role={role} pid={Environment.ProcessId} data={dataRoot} workspace={workspace ?? "-"} " +
                $"level={level} runtime={Environment.Version} os={RuntimeInformation.OSDescription}");
            logger.Log(LogLevel.Information, default, message, null, static (text, _) => text);
        }
        catch (Exception)
        {
            // The banner is diagnostics: a sink or formatter failure must never stop the process from starting.
        }
    }

    /// <summary>
    /// The build's own version string. The informational version is the one the build declares (`Directory.Build.props`'s
    /// <c>&lt;Version&gt;</c>, overridden by the release pipeline with the tag's version, or with <c>0.0.0-ci.&lt;run&gt;</c> on a
    /// development build), and it is what a log has to name for a report to be traced back to a build: the assembly version
    /// repeats the same triplet for every build and identifies none. The attribute is assembly-level, so it survives
    /// trimming without keeping anything alive.
    /// </summary>
    private static string Version()
    {
        var assembly = typeof(ForgeLog).Assembly;
        var informational = assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString() ?? "unknown"
            : informational;
    }

    private static void StartPrune(string directory)
    {
        var thread = new Thread(() => PruneOldLogs(directory, DateTime.Now, Retention))
        {
            IsBackground = true,
            Name = "forge-log-retention",
        };
        thread.Start();
    }

    // "2026-11-13 10:16:19.123 INF session=abc renderer message": ZLogger writes the stamp, level and category as UTF-8 straight
    // into its buffer, so a line costs no string. A line written inside a ForgeLog.Scope carries the session as a column
    // between the level and the category — the one place the id belongs, instead of some call sites' habit of putting
    // session=<id> in the message; a line without a scope renders exactly the old header, byte for byte. Scopes nest; the
    // innermost session wins. Exceptions use ZLogger's default (the full text on the following lines).
    private static void ConfigureFormatter(ZLogger.Formatters.PlainTextZLoggerFormatter formatter)
        => formatter.SetPrefixFormatter(
            $"{0:local-longdate} {1:short} {2} ",
            static (in MessageTemplate template, in LogInfo info) =>
            {
                if (SessionOf(in info) is { } session)
                {
                    // One small string per in-scope line only; the category alone still renders straight from its UTF-8.
                    template.Format(info.Timestamp, info.LogLevel, $"{ForgeLog.SessionScopeKey}={session} {info.Category}");
                    return;
                }

                template.Format(info.Timestamp, info.LogLevel, info.Category);
            });

    /// <summary>
    /// The session id a line's scopes carry, or null when they carry none. The snapshot lists scopes outermost first, so the
    /// innermost <see cref="ForgeLog.SessionScopeKey"/> wins — the session the closest turn named, and the outer one again
    /// once that inner scope is disposed.
    /// </summary>
    private static string? SessionOf(in LogInfo info)
    {
        if (info.ScopeState is not { IsEmpty: false } scopes)
        {
            return null;
        }

        string? session = null;
        foreach (var (key, value) in scopes.Properties)
        {
            if (key == ForgeLog.SessionScopeKey && value is string id)
            {
                session = id;
            }
        }

        return session;
    }

    /// <summary>
    /// The factory installed by <see cref="StartDeferred"/>: before the first logger request it creates no sink,
    /// directory or retention thread; the first request builds the real rolling-file factory, writes the banner and then
    /// uses the logger. Every transition happens under the lock, and a re-entrant request during initialization gets a
    /// null logger rather than creating a second sink.
    /// </summary>
    private sealed class DeferredLoggerFactory(string role, string dataRoot, string? workspace) : ILoggerFactory
    {
        private const int PhaseUninitialized = 0;
        private const int PhaseInitializing = 1;
        private const int PhaseReady = 2;

        private readonly Lock gate = new();
        private ILoggerFactory? inner;
        private int phase;
        private int disposed;

        public ILogger CreateLogger(string categoryName)
        {
            ArgumentNullException.ThrowIfNull(categoryName);
            if (Volatile.Read(ref phase) == PhaseReady)
            {
                try
                {
                    return Volatile.Read(ref inner)!.CreateLogger(categoryName);
                }
                catch (ObjectDisposedException)
                {
                    return NullLogger.Instance;
                }
            }

            lock (gate)
            {
                return ResolveLocked().CreateLogger(categoryName);
            }
        }

        public void AddProvider(ILoggerProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            lock (gate)
            {
                ResolveLocked().AddProvider(provider);
            }
        }

        private ILoggerFactory ResolveLocked()
        {
            if (Volatile.Read(ref phase) == PhaseReady)
            {
                return Volatile.Read(ref inner)!;
            }

            if (Volatile.Read(ref phase) == PhaseInitializing)
            {
                return NullLoggerFactory.Instance;
            }

            if (Volatile.Read(ref disposed) != 0)
            {
                return PublishLocked(NullLoggerFactory.Instance);
            }

            Volatile.Write(ref phase, PhaseInitializing);
            ILoggerFactory? created = null;
            try
            {
                var level = ParseLevel(Environment.GetEnvironmentVariable(LevelVariable));
                created = TryCreateFactory(role, dataRoot, level);
                if (created is null)
                {
                    return PublishLocked(NullLoggerFactory.Instance);
                }

                WriteBanner(created, role, dataRoot, workspace, level);
                StartPrune(Path.Combine(dataRoot, LogsDirectoryName));
                var resolved = created;
                created = null;
                return PublishLocked(resolved);
            }
            catch (Exception)
            {
                // A logging sink must never make its caller fail; dispose a partially created sink and degrade to no-op.
                created?.Dispose();
                return PublishLocked(NullLoggerFactory.Instance);
            }
        }

        private ILoggerFactory PublishLocked(ILoggerFactory factory)
        {
            Volatile.Write(ref inner, factory);
            Volatile.Write(ref phase, PhaseReady);
            return factory;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            ILoggerFactory? current;
            lock (gate)
            {
                current = Volatile.Read(ref inner);
                Volatile.Write(ref inner, NullLoggerFactory.Instance);
                Volatile.Write(ref phase, PhaseReady);
            }

            if (current is not null && !ReferenceEquals(current, NullLoggerFactory.Instance))
            {
                current.Dispose();
            }
        }
    }

    private sealed class Teardown(ILoggerFactory factory, IDisposable installed, TraceBridge bridge) : IDisposable
    {
        private int disposed;

        // Runs from the process's own using and possibly from the crash handler; only the first call tears down, and the
        // factory is flushed (folded duplicates written out) before it closes the file.
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            bridge.Drain();
            Trace.Listeners.Remove(bridge);
            installed.Dispose();
            factory.Dispose();
        }
    }
}
