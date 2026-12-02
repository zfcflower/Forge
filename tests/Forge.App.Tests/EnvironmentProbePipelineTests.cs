using Forge.App.Prerequisites;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The rules that only show up under concurrency: the CJK answer arrives after the first probe, refreshes must not publish
/// out of order, and a probe that throws must leave the previous report standing instead of breaking the pipeline. The probe
/// is injected, so each test controls exactly when it runs and what it returns.
/// </summary>
public sealed class EnvironmentProbePipelineTests
{
    private static readonly EnvironmentReport ReportA = Report("a");
    private static readonly EnvironmentReport ReportB = Report("b");

    [Fact]
    public async Task A_font_answer_given_while_the_first_probe_runs_reaches_the_next_probe()
    {
        var seen = new List<bool?>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new EnvironmentProbePipeline(async cjk =>
        {
            bool isFirst;
            lock (seen)
            {
                seen.Add(cjk);
                isFirst = seen.Count == 1;
            }

            if (isFirst)
            {
                firstEntered.TrySetResult();
                await release.Task;
            }

            return ReportA;
        });

        var first = pipeline.Refresh();
        await firstEntered.Task;

        // The UI thread learns the answer while the first probe is still running.
        var second = pipeline.Refresh(cjkFontReady: true);
        release.TrySetResult();
        await Task.WhenAll(first, second);

        Assert.Equal([null, true], seen);
    }

    [Fact]
    public async Task A_font_answer_survives_probes_that_do_not_pass_it_again()
    {
        var seen = new List<bool?>();
        var pipeline = new EnvironmentProbePipeline(cjk =>
        {
            lock (seen)
            {
                seen.Add(cjk);
            }

            return Task.FromResult(ReportA);
        });

        await pipeline.Refresh(cjkFontReady: false);
        await pipeline.Refresh();

        Assert.Equal([false, false], seen);
    }

    [Fact]
    public async Task A_failing_probe_keeps_the_previous_report_and_the_pipeline_keeps_working()
    {
        var calls = 0;
        var pipeline = new EnvironmentProbePipeline(_ => ++calls == 1
            ? Task.FromResult(ReportA)
            : Task.FromException<EnvironmentReport>(new IOException("boom")));

        await pipeline.Refresh();
        var failed = await pipeline.Refresh();

        Assert.Equal(ReportA, pipeline.Current);
        Assert.Same(ReportA, failed);
    }

    [Fact]
    public async Task Reports_are_published_in_the_order_the_probes_ran()
    {
        var published = new List<EnvironmentReport>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pipeline = new EnvironmentProbePipeline(async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstEntered.TrySetResult();
                await release.Task;
                return ReportA;
            }

            return ReportB;
        });
        pipeline.Published += report =>
        {
            lock (published)
            {
                published.Add(report);
            }
        };

        var first = pipeline.Refresh();
        await firstEntered.Task;
        var second = pipeline.Refresh();
        release.TrySetResult();
        await Task.WhenAll(first, second);

        Assert.Equal([ReportA, ReportB], published);
        Assert.Same(ReportB, pipeline.Current);
    }

    private static EnvironmentReport Report(string marker) => new(
        [new PrerequisiteItem(PrerequisiteKind.Git, PrerequisiteLevel.Blocking, PrerequisiteState.Ready, marker, marker, [])],
        null,
        null);
}
