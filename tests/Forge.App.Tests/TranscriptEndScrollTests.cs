using CushtyUI.Hosting;
using CushtyUI.Platform;
using Forge.App.Backend;
using Forge.App.UI.Prototype;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

public sealed class TranscriptEndScrollTests
{
    private const int ShortPromptRows = 8;

    private static ForgeAppPaths CreatePaths(string tempRoot)
    {
        var dataDir = Path.Combine(tempRoot, "data");
        var wsDir = Path.Combine(tempRoot, "ws");
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(generalDir);
        return new ForgeAppPaths(dataDir, Path.Combine(dataDir, "settings.json"), wsDir, generalDir);
    }

    // The window reads the stored session list and the session on screen on background threads: a read landing after
    // the transcript is seeded would replace it.
    private static async Task WaitForWindowLoadsAsync(ForgeWorkbenchPrototypeApp app, HeadlessHost host, CancellationToken ct)
    {
        await app.WaitForInitialBackendLoadAsync().WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(true);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((!app.IsBackendLoadedForTest || app.HasPendingBackgroundLoadsForTest) && DateTime.UtcNow < deadline)
        {
            host.Advance(0.016);
            host.Pump();
            await Task.Delay(10, ct).ConfigureAwait(true);
        }

        Assert.True(
            app.IsBackendLoadedForTest && !app.HasPendingBackgroundLoadsForTest,
            "Expected the window's session reads to settle before the transcript is seeded");
    }

    // A seeded transcript whose newest answer is taller than the transcript view: the shape a chat is in when its last
    // message is longer than a screen.
    private static async Task WithTallLastAnswerAsync(Action<ForgeWorkbenchPrototypeApp, HeadlessHost> run)
    {
        var tempRoot = TempDirectories.Create("forge-transcript-end-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions
            {
                Width = 1200,
                Height = 800,
                MinWidth = 900,
                MinHeight = 560,
                Frame = WindowFrame.Custom,
                Language = "zh-CN",
            });
            await WaitForWindowLoadsAsync(app, host, ct);

            app.SeedTallLastAnswerForScrollTest(shortRows: ShortPromptRows, paragraphs: 60);
            host.Settle();
            Assert.Equal(ShortPromptRows + 1, app.TranscriptCount);
            run(app, host);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    private static void AssertAtTheEnd(ForgeWorkbenchPrototypeApp app, string when)
    {
        var range = app.TranscriptScrollRangeYForTest;
        var offset = app.TranscriptScrollYForTest;
        Assert.True(
            range > 0f && offset >= range - 1f,
            $"Expected the transcript at its very end {when} [offset={offset}, range={range}]");
        Assert.True(
            app.IsTranscriptAtEnd,
            $"Expected the transcript to read as at its end {when} [offset={offset}, range={range}]");
    }

    [Fact]
    public async Task GoingToTheLatestOfATallAnswerStopsAtTheTranscriptsEnd()
    {
        await WithTallLastAnswerAsync((app, host) =>
        {
            app.ScrollToTopForTest();
            host.Settle();
            Assert.False(app.IsTranscriptAtEnd);

            app.JumpToLatestForTest();
            host.Settle();

            // The view's top row is the last answer itself: it is taller than the transcript view, which is what made
            // asking for it as a row stop at its top instead of at the end.
            Assert.Equal(app.TranscriptCount - 1, app.TranscriptTopRowForTest);
            AssertAtTheEnd(app, "after going to the latest");

            var range = app.TranscriptScrollRangeYForTest;
            app.AppendTallAnswerRowForScrollTest(paragraphs: 20);
            host.Settle();
            Assert.True(app.TranscriptScrollRangeYForTest > range, "Expected the appended answer to lengthen the transcript");
            AssertAtTheEnd(app, "after a new answer landed at the end");
        });
    }

    [Fact]
    public async Task AnAnswerGrowingAtTheEndLeavesTheViewAtTheEnd()
    {
        await WithTallLastAnswerAsync((app, host) =>
        {
            AssertAtTheEnd(app, "before the answer grows");

            var range = app.TranscriptScrollRangeYForTest;
            app.GrowLastAnswerRowForScrollTest(paragraphs: 20);
            host.Settle();
            Assert.True(app.TranscriptScrollRangeYForTest > range, "Expected the grown answer to lengthen the transcript");
            AssertAtTheEnd(app, "the answer grew at the end");
        });
    }
}
