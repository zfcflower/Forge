using System.Runtime.CompilerServices;
using CushtyUI.Hosting;
using CushtyUI.Imaging;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Prototype;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Regression tests guarding against memory leaks and unbounded retention during running sessions,
/// session close/model-switch, and transcript reload.
/// </summary>
public sealed class SessionMemoryLeakTests
{
    private static readonly DateTimeOffset FixedTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static void ForceFullGc()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static ForgeConfiguredModel TestModel(string providerId = "p1", string modelId = "m1") => new(
        providerId, "Provider", "openai", "https://example.invalid", modelId, "Model", "key",
        ApiKeyEnv: null, ThinkingEffort.Medium, ContextWindowTokens: 128000, IsConfigured: true);

    private static ForgeAppPaths CreatePaths(string tempRoot, string dataName = "data", string wsName = "ws")
    {
        var dataDir = Path.Combine(tempRoot, dataName);
        var wsDir = Path.Combine(tempRoot, wsName);
        var generalDir = Path.Combine(tempRoot, "general");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(wsDir);
        Directory.CreateDirectory(generalDir);
        return new ForgeAppPaths(dataDir, wsDir, generalDir, Path.Combine(dataDir, "settings.json"));
    }

    [Fact]
    public void Closing_session_in_ui_unregisters_tool_router_and_releases_host()
    {
        var tempRoot = TempDirectories.Create("forge-mem-close-host-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var backend = new ForgeBackendService(paths);
            var weakHosts = BuildOpenAndCloseHosts(backend, paths.WorkspaceDirectory, count: 4);

            ForceFullGc();

            for (var i = 0; i < weakHosts.Count; i++)
            {
                Assert.False(weakHosts[i].IsAlive, $"Closed session host #{i} remained rooted after GC.");
                Assert.False(backend.IsToolRouterRegisteredForTest($"sess-{i}"), $"Closed session #{i} remained registered in tool router.");
            }

            Assert.Equal(0, backend.CachedHostCountForTest);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Switching_models_within_session_disposes_and_releases_previous_idle_host()
    {
        var tempRoot = TempDirectories.Create("forge-mem-model-switch-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var backend = new ForgeBackendService(paths);
            const string sid = "model-switch-session";
            var modelA = TestModel("p1", "model-a");
            var modelB = TestModel("p1", "model-b");

            var firstWeak = backend.AcquireSessionHostForTest(sid, modelA, paths.WorkspaceDirectory);
            _ = backend.AcquireSessionHostForTest(sid, modelB, paths.WorkspaceDirectory);

            ForceFullGc();

            Assert.False(firstWeak.IsAlive, "Previous model's idle AgentHost remained rooted after model switch.");
            Assert.True(backend.HasCachedHostForTest(sid, modelB, paths.WorkspaceDirectory));
            Assert.Equal(1, backend.CachedHostCountForTest);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Reloaded_persisted_attachments_do_not_retain_base64_or_source_block()
    {
        var tempRoot = TempDirectories.Create("forge-mem-lazy-att-");
        try
        {
            var paths = CreatePaths(tempRoot);
            var ct = TestContext.Current.CancellationToken;
            var payload = Convert.ToBase64String(OnePixelPng.Concat(new byte[16 * 1024]).ToArray());

            string sessionId;
            await using (var store = new SqliteSessionStore(paths.UserDataDirectory))
            {
                var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(paths.WorkspaceDirectory, "lazy"), ct);
                sessionId = session.Id;
                await store.AppendAsync(
                    sessionId,
                    new ChatMessage(MessageRole.User, [new TextBlock("see file"), new ImageBlock("image/png", payload) { Name = "pic.png" }]),
                    null,
                    ct);
                await store.AppendAsync(
                    sessionId,
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "view", "{}")]),
                    null,
                    ct);
                await store.AppendAsync(
                    sessionId,
                    new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", [new TextBlock("ok"), new ImageBlock("image/png", payload) { Name = "tool.png" }])]),
                    null,
                    ct);
                await store.DisposeAsync();
            }

            using var backend = new ForgeBackendService(paths);
            var pageLoad = await backend.LoadSessionPageAsync(sessionId, long.MaxValue, 50, null, ct: ct);
            var rows = ForgeTranscriptMapper.MapMessages(
                pageLoad.Page.Messages,
                pageLoad.Compactions,
                pageLoad.LatestCompletedCompactionSeq,
                pageLoad.Metrics,
                turnsBefore: pageLoad.Page.TurnsBefore);

            var userRow = Assert.Single(rows, static r => r.Kind == ForgeTranscriptRowKind.UserMessage);
            var userAtt = Assert.Single(userRow.Attachments!);
            Assert.Null(userAtt.Base64Data);
            Assert.Null(userAtt.SourceBlock);
            Assert.True(userAtt.MessageSeq > 0);
            Assert.True(userAtt.NeedsImageReload);

            var stageRow = Assert.Single(rows, static r => r.Kind == ForgeTranscriptRowKind.TurnProcess);
            var toolImg = Assert.Single(stageRow.Steps![0].Images!);
            Assert.Null(toolImg.Base64Data);
            Assert.Null(toolImg.SourceBlock);
            Assert.Equal("c1", toolImg.ToolCallId);
            Assert.True(toolImg.NeedsImageReload);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Finalize_live_turn_detaches_turn_state_and_keeps_localized_meta_refresh()
    {
        var tempRoot = TempDirectories.Create("forge-mem-live-turn-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });

            var (turnWeak, metaRow, argsAfterStart, argsAfterPersist, needsStoreLoadAfterPersist, targetSummary) =
                app.RunAndFinalizeLiveTurnForTest(TestModel(), paths.WorkspaceDirectory);

            ForceFullGc();

            Assert.False(turnWeak.IsAlive, "ForgeLiveTurnState remained pinned after FinalizeLiveTurn.");
            Assert.Equal(0, argsAfterStart);
            Assert.Equal(0, argsAfterPersist);
            Assert.True(needsStoreLoadAfterPersist);
            Assert.Contains("notes.txt", targetSummary, StringComparison.Ordinal);

            metaRow.RefreshLocalizedText();
            var refreshedMeta = Assert.IsType<ForgeTurnMetaRefresh>(metaRow.RefreshState);
            Assert.Equal(1, refreshedMeta.StepCount);
            Assert.Equal(1, refreshedMeta.StageCount);
            Assert.Equal(1, refreshedMeta.ToolCount);
            var expectedHeaderMeta = ForgeTranscriptLocalization.TurnMetaText(
                metaRow.RoundLabel,
                metaRow.GapLabel,
                metaRow.Timestamp,
                totalSteps: 1,
                stageCount: 1,
                totalTools: 1,
                totalElapsedSec: refreshedMeta.ElapsedTotal);
            Assert.Equal(expectedHeaderMeta, metaRow.TurnHeaderMeta);
            GC.KeepAlive(metaRow);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Clearing_transcript_and_sending_composer_attachments_disposes_images()
    {
        var tempRoot = TempDirectories.Create("forge-mem-images-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });

            var (composerThumb, rowImage) = app.ExerciseAttachmentImageLifecycleForTest(OnePixelPng);

            Assert.True(composerThumb.IsDisposed);
            Assert.Null(ImageSource.Find(composerThumb.Id));
            Assert.True(rowImage.IsDisposed);
            Assert.Null(ImageSource.Find(rowImage.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Overflowed_session_event_buffer_drops_non_critical_entries_immediately()
    {
        var tempRoot = TempDirectories.Create("forge-mem-buffer-overflow-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });

            var (overflowed, entryCount, totalEventBytes, parkedStateKept) =
                app.ExerciseParkedBufferOverflowForTest(TestModel(), paths.WorkspaceDirectory);

            Assert.True(overflowed);
            Assert.Equal(0, entryCount);
            Assert.Equal(0, totalEventBytes);
            Assert.True(parkedStateKept);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public async Task Sqlite_get_last_seq_and_compaction_summaries_omit_native_json()
    {
        var tempRoot = TempDirectories.Create("forge-mem-sqlite-helpers-");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            await using var store = new SqliteSessionStore(tempRoot);
            var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(tempRoot, "s"), ct);
            Assert.Equal(0, await store.GetLastSeqAsync(session.Id, ct));

            var seq1 = await store.AppendAsync(session.Id, ChatMessage.User("hello"), null, ct);
            var seq2 = await store.AppendAsync(session.Id, ChatMessage.Assistant("world"), null, ct);
            Assert.Equal(seq2, await store.GetLastSeqAsync(session.Id, ct));

            var compSeq = await store.AppendCompactionAsync(
                session.Id,
                new CompactionRecord(
                    session.Id,
                    0,
                    CompactionStatus.Completed,
                    CompactionReason.Auto,
                    "summary text",
                    "p",
                    "m",
                    seq1,
                    null,
                    null,
                    null,
                    FixedTimestamp)
                {
                    NativeJson = "[{\"type\":\"compaction\",\"encrypted_content\":\"huge\"}]",
                },
                ct);

            var summaries = await store.GetCompactionSummariesAsync(session.Id, 1, compSeq + 1, ct);
            var row = Assert.Single(summaries);
            Assert.Equal("summary text", row.Summary);
            Assert.Null(row.NativeJson);
            Assert.Equal(compSeq, await store.GetLatestCompletedCompactionSeqAsync(session.Id, ct));

            Assert.True(await store.DeleteTurnAsync(session.Id, compSeq, 1, ct));
            Assert.Equal(seq2, await store.GetLastSeqAsync(session.Id, ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Missing_lazy_attachment_image_stops_retrying_until_released()
    {
        var att = new ForgeMessageAttachment
        {
            Id = "missing-img",
            IsImage = true,
            Name = "missing.png",
            MediaType = "image/png",
            MessageSeq = 7,
            BlockIndex = 0,
        };

        Assert.True(att.NeedsImageReload);
        att.SetLoadedImage(null);
        Assert.False(att.NeedsImageReload);

        att.ReleaseImage();
        Assert.True(att.NeedsImageReload);
    }

    [Fact]
    public void Model_switch_does_not_dispose_leased_host_until_idle()
    {
        var tempRoot = TempDirectories.Create("forge-mem-leased-switch-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var backend = new ForgeBackendService(paths);
            const string sid = "leased-model-switch";
            var modelA = TestModel("p1", "model-a");
            var modelB = TestModel("p1", "model-b");

            var (firstWeak, activeCountWhileLeased) = SwitchModelWhileFirstLeased(backend, sid, modelA, modelB, paths.WorkspaceDirectory);
            ForceFullGc();

            Assert.Equal(2, activeCountWhileLeased);
            Assert.True(firstWeak.IsAlive, "Leased host for model A must not be disposed while in use.");

            // After lease release, switching to model A again and then model B should evict and collect model A.
            _ = backend.AcquireSessionHostForTest(sid, modelA, paths.WorkspaceDirectory);
            _ = backend.AcquireSessionHostForTest(sid, modelB, paths.WorkspaceDirectory);
            ForceFullGc();

            Assert.False(firstWeak.IsAlive, "Idle host for model A should be disposed once its lease is released.");
            Assert.Equal(1, backend.CachedHostCountForTest);
            Assert.True(backend.HasCachedHostForTest(sid, modelB, paths.WorkspaceDirectory));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [Fact]
    public void Live_tool_persisted_binds_image_seq_and_releases_base64()
    {
        var tempRoot = TempDirectories.Create("forge-mem-live-tool-img-");
        try
        {
            var paths = CreatePaths(tempRoot);
            using var app = new ForgeWorkbenchPrototypeApp(paths.UserDataDirectory, paths.WorkspaceDirectory);
            using var host = new HeadlessHost(app, new HeadlessOptions { Render = false });

            var image = app.RunLiveToolImagePersistForTest(TestModel(), paths.WorkspaceDirectory, OnePixelPng);

            Assert.Equal(42, image.MessageSeq);
            Assert.Equal("tc-img", image.ToolCallId);
            Assert.Null(image.Base64Data);
            Assert.Null(image.SourceBlock);
            Assert.True(image.NeedsImageReload);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference FirstWeak, int HostCountWhileLeased) SwitchModelWhileFirstLeased(
        ForgeBackendService backend,
        string sid,
        ForgeConfiguredModel modelA,
        ForgeConfiguredModel modelB,
        string workspaceDir)
    {
        using var leaseA = backend.LeaseSessionHostForTest(sid, modelA, workspaceDir);
        var firstWeak = backend.AcquireSessionHostForTest(sid, modelA, workspaceDir);
        _ = backend.AcquireSessionHostForTest(sid, modelB, workspaceDir);
        return (firstWeak, backend.CachedHostCountForTest);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> BuildOpenAndCloseHosts(ForgeBackendService backend, string workspaceDir, int count)
    {
        var model = TestModel();
        var weaks = new List<WeakReference>(count);
        for (var i = 0; i < count; i++)
        {
            var sid = $"sess-{i}";
            var weak = backend.AcquireSessionHostForTest(sid, model, workspaceDir);
            backend.MarkSessionOpenInUi(sid);
            weaks.Add(weak);
            backend.MarkSessionClosedInUi(sid);
        }

        return weaks;
    }
}
