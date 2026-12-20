using Forge.Abstractions.Logging;

namespace Forge.TerminalHost;

/// <summary>
/// Records what the host could not clean up - a native containment kill that failed, a process tree not verified as
/// gone, a shutdown that outlived its window - and logs every entry through <see cref="ForgeLog"/> immediately.
/// <see cref="TerminalHostService.DisposeAsync"/> fails instead of returning quietly when anything is here.
/// </summary>
internal sealed class TerminalCleanupTracker
{
    private readonly Lock sync = new();

    private readonly List<string> failures = [];

    internal bool HasFailures
    {
        get
        {
            lock (sync)
            {
                return failures.Count > 0;
            }
        }
    }

    internal void Record(string problem)
    {
        if (string.IsNullOrWhiteSpace(problem))
        {
            return;
        }

        lock (sync)
        {
            failures.Add(problem);
        }

        ForgeLog.Error("terminal.cleanup", problem);
    }

    internal void Record(string what, Exception exception)
    {
        lock (sync)
        {
            failures.Add($"{what}: {exception.Message}");
        }

        ForgeLog.Error("terminal.cleanup", what, exception);
    }

    internal string Describe()
    {
        lock (sync)
        {
            return string.Join("; ", failures);
        }
    }
}
