using System.ComponentModel;
using System.Diagnostics;
using System.Text;

using Forge.Abstractions.Logging;

namespace Forge.HostClient;

/// <summary>The Extension Host process this client started, plus a bounded tail of its output for failure
/// reporting. Process-tree killing is best effort: a host that ignores the protocol still gets terminated.</summary>
internal sealed class HostProcess : IAsyncDisposable
{
    private const int TailLimit = 4000;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Process process;
    private readonly Lock gate = new();
    private readonly StringBuilder tail = new();
    private readonly List<Task> readers = [];
    private int disposed;

    private HostProcess(Process process) => this.process = process;

    public int ProcessId => process.Id;

    /// <summary>Exit code captured after the process left; null while it is still running or when the code is unavailable.</summary>
    public int? ExitCode { get; private set; }

    public bool HasExited
    {
        get
        {
            try
            {
                return process.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
                return true;
            }
        }
    }

    /// <summary>Launches <c>RuntimePath HostExecutablePath HostArguments --pipe &lt;name&gt; [--plugins ..] [--data ..]</c>.</summary>
    public static HostProcess Start(HostConnection connection, ExtensionHostClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(connection.HostExecutablePath))
        {
            throw new ArgumentException("A host executable path is required to start the host.", nameof(connection));
        }

        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
        };

        // A Forge that dies without unwinding (a crash, Task Manager, kill -9) must not leave the host behind: the OS
        // reclaims it, and on Windows the host's own kill-on-close job then takes its whole tree with it. macOS has no
        // parent-death equivalent, so a crash there still leaves it running - the reason this is not a blanket rule.
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            info.KillOnParentExit = true;
        }

        // Resolved per start rather than once: a runtime installed while the app runs becomes usable on the next host
        // restart, without restarting Forge (the startup probe hands this delegate over).
        var runtime = connection.ResolveRuntimePath?.Invoke() ?? connection.RuntimePath;
        if (string.IsNullOrWhiteSpace(runtime))
        {
            info.FileName = connection.HostExecutablePath;
        }
        else
        {
            info.FileName = runtime;
            info.ArgumentList.Add(connection.HostExecutablePath);
        }

        foreach (var (name, value) in connection.Environment)
        {
            info.Environment[name] = value;
        }

        foreach (var argument in connection.HostArguments)
        {
            info.ArgumentList.Add(argument);
        }

        // The host launches the plugin worker and the script executor from .dll files; telling it the runtime explicitly
        // keeps them on the same one instead of re-resolving "dotnet" through PATH.
        if (!string.IsNullOrWhiteSpace(runtime))
        {
            info.ArgumentList.Add("--dotnet");
            info.ArgumentList.Add(runtime);
        }

        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(connection.PipeName);
        if (options.PluginsDirectory is { Length: > 0 } plugins)
        {
            info.ArgumentList.Add("--plugins");
            info.ArgumentList.Add(plugins);
        }

        if (options.DataDirectory is { Length: > 0 } data)
        {
            info.ArgumentList.Add("--data");
            info.ArgumentList.Add(data);
        }

        var process = new Process { StartInfo = info };
        var host = new HostProcess(process);
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException(
                    $"The Extension Host process could not be started: '{info.FileName}'.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            process.Dispose();
            throw new InvalidOperationException(
                $"The Extension Host process could not be started: '{info.FileName}'. {ex.Message}", ex);
        }

        host.StartDraining();
        return host;
    }

    /// <summary>The last output of the host, for failure messages.</summary>
    public string OutputTail()
    {
        lock (gate)
        {
            return tail.ToString().Trim();
        }
    }

    /// <summary>What the host process was doing when a caller gave up on it, for failure messages: a process that
    /// is still running means the start was slow, one that exited means it died before it could answer.</summary>
    public string DescribeState()
    {
        try
        {
            return process.HasExited
                ? $"exited with code {process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : $"is still running as process {process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return "is no longer running, and its exit code is unavailable";
        }
    }

    /// <summary>Ends the process tree: kill when it is still running, then wait for it and its output readers. A host
    /// that acknowledged <c>host.stop</c> first gets <paramref name="grace"/> to run its own shutdown and exit, and its
    /// tree is killed only when it does not.</summary>
    public async Task TerminateAsync(TimeSpan grace, bool waitForSelfExit)
    {
        try
        {
            var bound = grace > TimeSpan.Zero ? grace : TimeSpan.FromSeconds(5);
            if (waitForSelfExit && !HasExited)
            {
                using var selfExit = new CancellationTokenSource(bound);
                try
                {
                    await process.WaitForExitAsync(selfExit.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
                {
                    // The grace bound elapsed without a self-exit; the kill below takes over.
                }
            }

            if (!HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or AggregateException)
                {
                    // The process died between the check and the kill; CaptureExitCode below records how it ended.
                }
            }

            using var timeout = new CancellationTokenSource(bound);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
            {
                // The bounded wait after the kill elapsed; CaptureExitCode below still records how the process ended.
            }
        }
        finally
        {
            CaptureExitCode();
            await AwaitReadersAsync().ConfigureAwait(false);
        }
    }

    private void CaptureExitCode()
    {
        try
        {
            if (process.HasExited)
            {
                ExitCode = process.ExitCode;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // The process is already gone; there is no exit code left to capture.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        CaptureExitCode();
        await AwaitReadersAsync().ConfigureAwait(false);
        // Process.Dispose leaves the streams the readers used open, and on Windows their overlapped pipe handles root
        // themselves once read, so they would never be finalized: they are closed here.
        process.StandardOutput.Dispose();
        process.StandardError.Dispose();
        process.Dispose();
    }

    private async Task AwaitReadersAsync()
    {
        Task[] pending;
        lock (gate)
        {
            pending = [.. readers];
        }

        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(DrainTimeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The drain bound elapsed; the stream close that follows ends the readers either way, and the tail above
            // already carries every line that was read.
        }
    }

    private void StartDraining()
    {
        var stdout = process.StandardOutput;
        var stderr = process.StandardError;
        lock (gate)
        {
            readers.Add(Task.Run(() => DrainAsync(stdout, toLog: false)));
            readers.Add(Task.Run(() => DrainAsync(stderr, toLog: true)));
        }
    }

    private async Task DrainAsync(StreamReader reader, bool toLog)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                Append(line);
                // The host speaks to the main program over its pipe, so its standard error is only ever the thing it could
                // not say there: a plugin worker that died, a state directory it could not use, a line in its own log.
                // Standard output is not: it is drained for the tail and never logged on its own.
                if (toLog)
                {
                    ForgeLog.Warn("host", line);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The pipe ends with the child; the tail above already carries every line that was read.
        }
    }

    private void Append(string line)
    {
        lock (gate)
        {
            if (tail.Length + line.Length + 1 > TailLimit)
            {
                var keepFrom = Math.Max(0, tail.Length - (TailLimit / 2));
                tail.Remove(0, keepFrom);
            }

            tail.Append(line).Append('\n');
        }
    }
}
