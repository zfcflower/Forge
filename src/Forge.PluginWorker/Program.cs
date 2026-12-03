using Forge.Abstractions;
using Forge.Abstractions.Logging;

namespace Forge.PluginWorker;

/// <summary>Entry point of the JIT-side worker executable.</summary>
public static class Program
{
    private const int FatalError = 1;
    private const int UsageError = 2;

    public static async Task<int> Main(string[] args)
    {
        if (!WorkerOptions.TryParse(args, out var options, out var error))
        {
            await Console.Error.WriteLineAsync(error).ConfigureAwait(false);
            return UsageError;
        }

        // The worker logs into the host's state directory: one incident is four files side by side, named by role.
        using var logging = ForgeLogStart.Start("worker", HostDataDirectory.Resolve(options.DataDirectory));
        ForgeLogStart.CaptureCrashes(logging);

        try
        {
            return await new WorkerServer(options).RunAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(
                $"forge-plugin-worker: {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            ForgeLog.Error("worker.run", "the worker stopped on an unhandled exception", ex);
            return FatalError;
        }
    }
}
