using System.Runtime.InteropServices;
using Forge.Abstractions.Logging;

namespace Forge.ExtensionHost;

/// <summary>
/// Entry point of the extension host: a resident, JIT-side process that the main program starts and talks to over a
/// named pipe. Exit codes: 0 when <c>host.stop</c> or a closed main-program pipe ends the run, 2 for an unusable command
/// line, 1 when the pipe could not be opened.
/// </summary>
public static class Program
{
    public const string Usage =
        """
        forge-extension-host --pipe <name> [--plugins <dir>] [--data <dir>] [--dotnet <path>] [--worker <path>] [--tool-timeout <seconds>] [--concurrency <n>] [--script-workers <n>]
          --pipe <name>           named pipe the main program connects to (required)
          --plugins <dir>         directory with one sub-directory per plugin (default <data>/plugins)
          --data <dir>            host state directory, holds the approval database approvals.db (default %LOCALAPPDATA%/Forge/extension-host)
          --dotnet <path>         runtime used to launch a worker that is a .dll (default: the dotnet that runs the host); never passed on to the worker
          --worker <path>         Forge.PluginWorker.dll/.exe (default: $FORGE_PLUGIN_WORKER, then next to the host)
          --tool-timeout <s>      per-call deadline before the worker process tree is killed (default 120)
          --concurrency <n>       in-flight calls per worker (default 4)
          --script-workers <n>    script workers the host schedules, one script each (default 4, 1-16)
        """;

    public static async Task<int> Main(string[] args)
    {
        HostOptions options;
        try
        {
            options = HostOptions.Parse(args);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            Console.Error.WriteLine($"forge-extension-host: {exception.Message}");
            Console.Error.WriteLine(Usage);
            return 2;
        }

        // The shared log file first: everything below — a missing worker, an unusable state directory, a plugin that
        // fails to load — is worth a line in <data>/logs/forge-host-*.log, and the crash handler needs the sink too.
        using var logging = ForgeLogStart.Start("host", options.DataDirectory);
        ForgeLogStart.CaptureCrashes(logging);

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        using var termination = RegisterTermination(cancellation);

        if (options.WorkerPath is null)
        {
            var warning =
                "no plugin worker was found; approved plugins cannot run until --worker or " +
                $"{HostOptions.WorkerEnvironmentVariable} points at {HostOptions.WorkerExecutableName}.dll/.exe.";
            Console.Error.WriteLine($"forge-extension-host: {warning}");
            ForgeLog.Warn("host.start", warning);
        }

        ExtensionHost host;
        try
        {
            host = new ExtensionHost(options);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"forge-extension-host: the host state in '{options.DataDirectory}' is unusable: {exception.Message}");
            ForgeLog.Error("host.start", $"the host state in '{options.DataDirectory}' is unusable", exception);
            return 1;
        }

        var exitCode = 0;
        try
        {
            exitCode = await host.RunAsync(cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            // DisposeAsync reports a shutdown it could not verify by throwing. The exit code stays the observable result:
            // a host that already returned a failure keeps it, and a host that looked clean but failed to verify its
            // cleanup exits non-zero instead of pretending the stop was clean.
            try
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
            catch (HostOperationException exception) when (string.Equals(exception.Code, "host_shutdown_failed", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("forge-extension-host: " + exception.Message);
                exitCode = 1;
            }
        }

        return exitCode;
    }

    private static PosixSignalRegistration? RegisterTermination(CancellationTokenSource cancellation)
    {
        try
        {
            return PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                cancellation.Cancel();
            });
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
