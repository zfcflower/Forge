using System.Collections;
using Forge.Abstractions.Logging;

namespace Forge.TerminalHost;

/// <summary>
/// The host's table of running terminals: starting a shell on a fresh pseudo-terminal, relaying input, resizing,
/// answering the foreground question, stopping one terminal and killing every terminal when the host disposes.
/// <para>
/// Ordering rules: starting registers the session before it returns, so an input call that follows it always finds the
/// terminal; stopping a terminal delivers the id's exit event before its stop completes, so a caller that awaited the
/// stop knows the tree is gone; and disposal kills the terminals without invoking listener callbacks, because the host
/// it served is ending.
/// </para>
/// <para>
/// The registry lock is only ever held for dictionary work - never across an await, a spawn or a PTY call - so a stop
/// of one terminal cannot hold up a start of another.
/// </para>
/// </summary>
public sealed class TerminalHostService : IAsyncDisposable
{
    /// <summary>Concurrent terminals one host serves. Above this, a start fails with code <c>terminal_limit</c>.</summary>
    public const int MaxTerminals = 32;

    /// <summary>Largest accepted column count of one terminal.</summary>
    public const int MaxColumns = 1000;

    /// <summary>Largest accepted row count of one terminal.</summary>
    public const int MaxRows = 500;

    /// <summary>How long the shutdown gives the terminals it just killed to be verified as gone.</summary>
    private static readonly TimeSpan ShutdownWindow = TimeSpan.FromSeconds(20);

    private readonly ITerminalHostListener listener;
    private readonly TerminalCleanupTracker cleanup = new();
    private readonly TerminalStopSignal stop = new();
    private readonly Dictionary<string, TerminalSession> sessions = new(StringComparer.Ordinal);
    private readonly Lock sync = new();
    private readonly Lock disposeGate = new();
    private readonly List<Task> retiring = [];
    private int starting;
    private TaskCompletionSource? startDrained;
    private Task? disposal;

    public TerminalHostService(ITerminalHostListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        this.listener = listener;
    }

    /// <summary>
    /// Starts one terminal: validates the request, resolves the shell and the environment, creates the pseudo-terminal and
    /// registers the session. Every failure mode is reported with its own <see cref="TerminalHostException.Code"/>, and
    /// a start that fails leaves nothing running.
    /// </summary>
    public TerminalStartResult Start(TerminalStartOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.WorkingDirectory) || !Path.IsPathFullyQualified(options.WorkingDirectory))
        {
            throw new TerminalHostException(
                "invalid_request",
                "terminal.start requires workingDirectory to be an absolute path.");
        }

        if (!Directory.Exists(options.WorkingDirectory))
        {
            throw new TerminalHostException(
                "invalid_request",
                $"terminal.start requires an existing workingDirectory; '{options.WorkingDirectory}' does not exist.");
        }

        if (options.Columns is < 1 or > MaxColumns || options.Rows is < 1 or > MaxRows)
        {
            throw new TerminalHostException(
                "invalid_request",
                $"terminal.start requires columns in 1-{MaxColumns} and rows in 1-{MaxRows}.");
        }

        var (shell, arguments) = ResolveShell(options);
        var environment = BuildEnvironment(options.Environment);

        // The slot is reserved under the lock so concurrent starts cannot pass the limit together, and released in the
        // finally whether the pseudo-terminal was created or not. The spawn itself runs outside the lock.
        lock (sync)
        {
            if (stop.IsStopping)
            {
                throw new TerminalHostException("host_stopping", "The terminal host is stopping; no terminal was started.");
            }

            if (sessions.Count + starting >= MaxTerminals)
            {
                throw new TerminalHostException(
                    "terminal_limit",
                    $"The host already serves {MaxTerminals} terminals; stop one before starting another.");
            }

            starting++;
        }

        var slotReleased = false;
        try
        {
            TerminalProcessOwnership.PtyProcess process;
            try
            {
                process = TerminalProcessOwnership.StartTerminal(
                    shell,
                    arguments,
                    options.WorkingDirectory,
                    environment,
                    options.Columns,
                    options.Rows);
            }
            catch (TerminalHostException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new TerminalHostException("terminal_start_failed", $"The terminal could not be started: {exception.Message}", exception);
            }

            var id = Guid.NewGuid().ToString("N");
            TerminalSession session;
            try
            {
                session = new TerminalSession(id, process, listener, cleanup, stop, Remove);
            }
            catch (Exception exception)
            {
                var killProblem = process.KillTree();
                process.Dispose();
                if (killProblem is not null)
                {
                    cleanup.Record($"the process tree of terminal '{id}' could not be verified as stopped: {killProblem}");
                }

                throw new TerminalHostException("terminal_start_failed", $"The terminal could not be started: {exception.Message}", exception);
            }

            var refused = false;
            lock (sync)
            {
                // The shutdown fence can go up while the pseudo-terminal is being created; a terminal registered after the
                // shutdown snapshot was taken would never be killed, so it is refused and torn down here instead.
                if (stop.IsStopping)
                {
                    refused = true;

                    // Record the teardown before releasing the start slot, so a concurrent DisposeAsync that waits for the
                    // slot also waits for this refused terminal's process tree to be gone.
                    retiring.Add(session.StopAsync());
                }
                else
                {
                    sessions[id] = session;
                }

                ReleaseStartSlotLocked();
                slotReleased = true;
            }

            if (refused)
            {
                throw new TerminalHostException(
                    "host_stopping",
                    $"The terminal host is stopping; terminal '{id}' was not started.");
            }

            return new TerminalStartResult(id, session.ProcessId, shell);
        }
        finally
        {
            if (!slotReleased)
            {
                lock (sync)
                {
                    ReleaseStartSlotLocked();
                }
            }
        }
    }

    private void ReleaseStartSlotLocked()
    {
        starting--;
        if (starting == 0)
        {
            startDrained?.TrySetResult();
            startDrained = null;
        }
    }

    /// <summary>
    /// Resizes a terminal. An unknown or already exited id is success: the caller cannot tell the difference between a
    /// lost race with the exit and a terminal that was never there, and neither is worth an error.
    /// </summary>
    public void Resize(string terminalId, int columns, int rows)
    {
        if (columns is < 1 or > MaxColumns || rows is < 1 or > MaxRows)
        {
            throw new TerminalHostException(
                "invalid_request",
                $"terminal.resize requires columns in 1-{MaxColumns} and rows in 1-{MaxRows}.");
        }

        Find(terminalId)?.Resize(columns, rows);
    }

    /// <summary>True while the terminal has a foreground child; an unknown id has no foreground child.</summary>
    public bool HasForegroundChild(string terminalId) => Find(terminalId)?.HasForegroundChild() ?? false;

    /// <summary>
    /// Stops the terminal and waits after its exit event was delivered. Idempotent: a second stop of the same id, or a
    /// stop that raced the shell's own exit, awaits the same single-flight shutdown.
    /// </summary>
    public Task StopAsync(string terminalId) => Find(terminalId)?.StopAsync() ?? Task.CompletedTask;

    /// <summary>Queues input bytes for the terminal; an unknown or exited id is ignored.</summary>
    public void WriteInput(string terminalId, ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty || Find(terminalId) is not { } session)
        {
            return;
        }

        // The input queue outlives the caller's buffer, so this is the one copy the input path makes.
        _ = session.WriteInput(data.ToArray());
    }

    /// <summary>
    /// Kills every terminal the host still serves and waits for their process trees to be verified gone. Nothing is
    /// delivered to the listener while disposing, and a terminal whose tree cannot be verified within the shutdown window
    /// is recorded and logged instead of being reported as a clean stop.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Task task;
        lock (disposeGate)
        {
            if (disposal is null)
            {
                stop.Begin();
                disposal = DisposeCoreAsync();
            }

            task = disposal;
        }

        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync()
    {
        Task? startDrain;
        lock (sync)
        {
            startDrain = starting > 0
                ? (startDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                : null;
        }

        if (startDrain is not null)
        {
            try
            {
                await startDrain.WaitAsync(ShutdownWindow).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cleanup.Record(
                    $"a terminal start still in flight did not finish within the {ShutdownWindow.TotalSeconds:0} s shutdown window; "
                    + "the host cannot verify that its process tree is gone");
            }
        }

        TerminalSession[] running;
        Task[] pending;
        lock (sync)
        {
            running = [.. sessions.Values];
            sessions.Clear();
            pending = [.. retiring];
            retiring.Clear();
        }

        var stopping = new Task[running.Length + pending.Length];
        for (var index = 0; index < running.Length; index++)
        {
            stopping[index] = running[index].StopAsync();
        }

        pending.CopyTo(stopping, running.Length);

        if (stopping.Length > 0)
        {
            try
            {
                await Task.WhenAll(stopping).WaitAsync(ShutdownWindow).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cleanup.Record(
                    $"{stopping.Length} terminal(s) did not finish closing within the {ShutdownWindow.TotalSeconds:0} s shutdown "
                    + "window; the host cannot verify that their process trees are gone");
            }
        }

        if (cleanup.HasFailures)
        {
            throw new TerminalHostException(
                "host_shutdown_failed",
                "The terminal host could not verify a clean shutdown: " + cleanup.Describe());
        }
    }

    private TerminalSession? Find(string? terminalId)
    {
        if (string.IsNullOrEmpty(terminalId))
        {
            return null;
        }

        lock (sync)
        {
            return sessions.TryGetValue(terminalId, out var session) ? session : null;
        }
    }

    /// <summary>Drops a terminal whose shutdown finished, so the registry never grows past the host's live terminals.</summary>
    private void Remove(TerminalSession session)
    {
        lock (sync)
        {
            if (sessions.TryGetValue(session.Id, out var registered) && ReferenceEquals(registered, session))
            {
                sessions.Remove(session.Id);
            }
        }
    }

    /// <summary>
    /// Resolves the shell the options name, or the platform default: on Windows the first real <c>pwsh.exe</c> on the
    /// PATH, then <c>%ProgramFiles%\PowerShell\7\pwsh.exe</c>, then the shipped Windows PowerShell, then <c>%COMSPEC%</c>.
    /// Microsoft Store app execution aliases (<c>%LOCALAPPDATA%\Microsoft\WindowsApps</c>) are skipped for the default:
    /// a packaged process's children are not created inside the private job the host puts the shell in, so stop, host
    /// shutdown and the busy probe would miss them. On POSIX <c>$SHELL</c> when it names an existing file, then
    /// <c>/bin/sh</c> with <c>-l</c>. A shell the caller named is used exactly as given, including its arguments.
    /// </summary>
    private static (string Shell, IReadOnlyList<string> Arguments) ResolveShell(TerminalStartOptions options)
    {
        var arguments = options.Arguments;
        if (!string.IsNullOrWhiteSpace(options.Shell))
        {
            // A shell the caller named is used with exactly the arguments it sent; only the executable itself is resolved,
            // so "pwsh" on the PATH works as well as a full path.
            return (RequireShellFile(options.Shell), arguments ?? []);
        }

        if (OperatingSystem.IsWindows())
        {
            var shell =
                FindOnPath("pwsh.exe", skipAppExecutionAliases: true)
                ?? ExistingFile(Path.Combine(
                    Environment.GetEnvironmentVariable("ProgramFiles") ?? @"C:\Program Files",
                    "PowerShell",
                    "7",
                    "pwsh.exe"))
                ?? ExistingFile(Path.Combine(
                    Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows",
                    "System32",
                    "WindowsPowerShell",
                    "v1.0",
                    "powershell.exe"))
                ?? Environment.GetEnvironmentVariable("COMSPEC");
            if (string.IsNullOrWhiteSpace(shell))
            {
                throw new TerminalHostException(
                    "terminal_start_failed",
                    "No default shell was found: no real pwsh.exe is installed, Windows PowerShell is missing and COMSPEC is not set.");
            }

            return (RequireShellFile(shell), arguments ?? []);
        }

        var configured = Environment.GetEnvironmentVariable("SHELL");
        var posixShell = !string.IsNullOrWhiteSpace(configured) && File.Exists(configured) ? configured : "/bin/sh";
        return (RequireShellFile(posixShell), arguments ?? ["-l"]);
    }

    /// <summary>
    /// Turns a requested shell into a file this host can execute: a bare name is looked up on the PATH (the way a shell
    /// itself would look it up), and a path that does not name a file fails the start with <c>terminal_start_failed</c>
    /// instead of surfacing as an opaque CreateProcess error.
    /// </summary>
    private static string RequireShellFile(string shell)
    {
        var trimmed = shell.Trim();
        var resolved = trimmed;
        var separator = trimmed.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (separator < 0 && !Path.IsPathFullyQualified(trimmed))
        {
            resolved = FindOnPath(trimmed) ?? trimmed;
        }

        if (!File.Exists(resolved))
        {
            throw new TerminalHostException(
                "terminal_start_failed",
                $"The terminal's shell '{shell}' does not name an executable file.");
        }

        return resolved;
    }

    /// <summary>True for a file under <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c>, where Microsoft Store app execution
    /// aliases live. Decided by path only; the alias's reparse tag is not read.</summary>
    private static bool IsAppExecutionAlias(string path)
    {
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return false;
        }

        try
        {
            var aliasDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(localAppData, "Microsoft", "WindowsApps")));
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            while (directory is not null)
            {
                if (string.Equals(directory, aliasDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                directory = Path.GetDirectoryName(directory);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            ForgeLog.Warn("terminal.shell", $"path '{path}' could not be classified as a Windows app execution alias: {exception.Message}", exception);
        }

        return false;
    }

    private static string? FindOnPath(string fileName, bool skipAppExecutionAliases = false)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(directory.Trim('"'), fileName);
            }
            catch (ArgumentException exception)
            {
                ForgeLog.Warn("terminal.shell", $"PATH entry '{directory}' is not a valid directory: {exception.Message}", exception);
                continue;
            }

            if (ExistingFile(candidate) is { } found && !(skipAppExecutionAliases && IsAppExecutionAlias(found)))
            {
                return found;
            }
        }

        return null;
    }

    private static string? ExistingFile(string path) => File.Exists(path) ? path : null;

    /// <summary>
    /// The environment the shell inherits: the host's own, plus the three variables a terminal program expects, with the
    /// request's entries applied last. Names are compared the way the platform compares them - case-insensitively on
    /// Windows, ordinally on POSIX.
    /// </summary>
    private static IReadOnlyDictionary<string, string> BuildEnvironment(IReadOnlyDictionary<string, string>? overrides)
    {
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            if (variable.Key is string name && variable.Value is string value)
            {
                environment[name] = value;
            }
        }

        // Do not leak Forge's own GC tuning into user PTY shells (see forge-app Settings SPEC).
        environment.Remove("DOTNET_gcServer");
        environment.Remove("DOTNET_GCConserveMemory");

        environment["TERM"] = "xterm-256color";
        environment["COLORTERM"] = "truecolor";
        environment["TERM_PROGRAM"] = "Forge";

        if (overrides is not null)
        {
            foreach (var pair in overrides)
            {
                if (!string.IsNullOrEmpty(pair.Key))
                {
                    environment[pair.Key] = pair.Value;
                }
            }
        }

        return environment;
    }
}
