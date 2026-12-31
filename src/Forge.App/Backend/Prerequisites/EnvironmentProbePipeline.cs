namespace Forge.App.Backend.Prerequisites;

/// <summary>
/// Serializes environment probes and publishes their reports. Every refresh chains behind the previous one, so a slow probe
/// cannot publish a stale report over a newer one, and the last CJK answer is remembered: the UI font layer answers
/// only on the UI thread, which is always after the first probe.
/// <para>The probe itself is injected, so the ordering rules have deterministic tests; <see cref="PrerequisiteService"/> owns
/// the production instance (real probe + PATH adoption).</para>
/// </summary>
internal sealed class EnvironmentProbePipeline
{
    private readonly Func<bool?, Task<EnvironmentReport>> probe;
    private readonly object gate = new();
    private Task<EnvironmentReport> tail;
    private bool? cjkFontReady;

    private volatile EnvironmentReport report = EnvironmentReport.Empty;

    public EnvironmentProbePipeline(Func<bool?, Task<EnvironmentReport>> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        this.probe = probe;
        tail = Task.FromResult(EnvironmentReport.Empty);
    }

    /// <summary>The last published report; empty until the first probe lands.</summary>
    public EnvironmentReport Current => report;

    /// <summary>The refresh currently running or queued; completed when the latest probe (and its publication) is done.</summary>
    public Task Pending => tail;

    /// <summary>Raised after a report is published, on whichever thread the probe finished on.</summary>
    public event Action<EnvironmentReport>? Published;

    /// <summary>
    /// Queues a probe behind the ones already running. A non-null <paramref name="cjkFontReady"/> is remembered and reused by
    /// every later probe — dropping it would leave the font row "not checked" forever.
    /// </summary>
    public Task<EnvironmentReport> Refresh(bool? cjkFontReady = null)
    {
        Task<EnvironmentReport> next;
        lock (gate)
        {
            if (cjkFontReady is { } answer)
            {
                this.cjkFontReady = answer;
            }

            var answerForThisProbe = this.cjkFontReady;
            next = tail.ContinueWith(
                    _ => RunAsync(answerForThisProbe),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
            tail = next;
        }

        return next;
    }

    private async Task<EnvironmentReport> RunAsync(bool? cjk)
    {
        EnvironmentReport result;
        try
        {
            result = await probe(cjk).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The pipeline survives a bad probe: the previous report stays in force and the caller can try again.
            return report;
        }

        report = result;
        Published?.Invoke(result);
        return result;
    }
}
