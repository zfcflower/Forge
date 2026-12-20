using System.Diagnostics.CodeAnalysis;

namespace Forge.TerminalHost;

/// <summary>
/// The service's shutdown fence. Stopping is made irrevocable exactly once; starts check it under the registry
/// lock so a terminal created after the disposal snapshot is refused, and in-flight listener callbacks are
/// cancelled through <see cref="Token"/> so a shutdown does not wait out their send window.
/// </summary>
[SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token is linked into listener callbacks that may outlive the shutdown window: Begin cancels it once, irrevocably, and the source is timer-less, so nothing is left that a Dispose would release.")]
internal sealed class TerminalStopSignal
{
    private readonly CancellationTokenSource source = new();

    private int stopping;

    internal CancellationToken Token => source.Token;

    internal bool IsStopping => Volatile.Read(ref stopping) != 0;

    internal void Begin()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0)
        {
            return;
        }

        source.Cancel();
    }
}
