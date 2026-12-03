using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Xunit;

namespace Forge.App.Tests;

[CollectionDefinition("forge-app-ui", DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The xunit collection-definition convention names these classes after the collection they define; the suffix is the framework's vocabulary, not a type hierarchy.")]
public sealed class ForgeAppUiCollection : ICollectionFixture<SharedHeadlessFixture>;

// One headless session for the whole test process, owned by the forge-app-ui collection fixture.
//
// A second session is a second Application on a second UI thread; controls that outlive their own session are then
// notified from the other session's thread and throw VerifyAccess. Every UI test therefore uses this session, and the
// collection serialises them onto its one thread.
internal static class SharedUi
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(120);
    private static HeadlessUnitTestSession? session;

    /// <summary>The test whose body outlived the budget: it still holds the one UI thread, so no later UI test can run.</summary>
    private static string? wedgedBy;

    public static HeadlessUnitTestSession Session =>
        session ?? throw new InvalidOperationException(
            "The shared headless session is only available inside the forge-app-ui collection; mark the test class [Collection(\"forge-app-ui\")].");

    /// <summary>
    /// Runs <paramref name="body"/> on the shared UI thread under a 120 s budget. The budget is kept here and never handed
    /// to <c>Dispatch</c>: when that token fires, Avalonia blocks the UI thread on the unfinished body, and the test, every
    /// UI test after it and the session's shutdown then hang without a word until the CI job is cancelled.
    /// </summary>
    internal static async Task RunAsync(Func<Task> body)
    {
        if (wedgedBy is not null)
        {
            throw new InvalidOperationException($"the shared UI thread is still held by {wedgedBy}, which ran past {Budget}");
        }

        var run = Session.Dispatch(
            async () =>
            {
                await body();
                return 0;
            },
            CancellationToken.None);
        try
        {
            await run.WaitAsync(Budget);
        }
        catch (TimeoutException)
        {
            wedgedBy = TestContext.Current.Test?.TestDisplayName ?? "a UI test";
            throw;
        }
    }

    /// <summary>Lays <paramref name="window"/> out and ticks the headless renderer <paramref name="passes"/> times, then drains the queue.</summary>
    internal static void Settle(Window window, int passes = 3)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// The chain from <paramref name="visual"/> up to its window with the two flags that decide whether a hit test may enter
    /// it. A click that lands nowhere is either a clip or a hit-test switch somewhere on this chain.
    /// </summary>
    internal static string Chain(Visual visual) =>
        string.Join(
            " < ",
            visual.GetVisualAncestors().Take(10).Select(ancestor =>
                $"{ancestor.GetType().Name}({ancestor.Bounds}, visible {ancestor.IsVisible}, "
                + $"hit {(ancestor as InputElement)?.IsHitTestVisible}, clips {ancestor.ClipToBounds})"));

    internal static void Start() => session = HeadlessUnitTestSession.StartNew(typeof(App));

    /// <summary>
    /// Stops the session and waits for its dispatcher thread to finish. Must be awaited, never blocked on: xunit v3
    /// disposes the collection fixture on a thread its own synchronization context owns, and blocking there deadlocks
    /// the session's shutdown (the tests all pass, then the process never exits). A wedged session is left as it is: its
    /// thread never finishes, and being a pool thread it does not keep the process alive.
    /// </summary>
    internal static async ValueTask StopAsync()
    {
        var current = session;
        session = null;
        if (current is not null && wedgedBy is null)
        {
            await current.DisposeAsync();
        }
    }
}

public sealed class SharedHeadlessFixture : IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        SharedUi.Start();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => SharedUi.StopAsync();
}
