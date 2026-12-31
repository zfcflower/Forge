using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using CushtyUI.Hosting;
using CushtyUI.Imaging;
using Forge.Abstractions;
using Forge.App.Backend;
using Forge.App.Models;
using Forge.App.UI.Controls;
using Forge.App.UI.Prototype;
using Forge.Core.Agents;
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
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly FieldInfo ImageSourceByIdField =
        typeof(ImageSource).GetField("ById", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    private static int ImageSourceRegistryCount() =>
        ((IDictionary)ImageSourceByIdField.GetValue(null)!).Count;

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
            }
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
            var (firstWeak, secondKeyPresent, hostByKeyCount) = SwitchModelHost(backend, paths.WorkspaceDirectory);

            ForceFullGc();

            Assert.False(firstWeak.IsAlive, "Previous model's idle AgentHost remained rooted after model switch.");
            Assert.True(secondKeyPresent);
            Assert.Equal(1, hostByKeyCount);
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
                RunAndFinalizeLiveTurn(app);

            ForceFullGc();

            Assert.False(turnWeak.IsAlive, "ForgeLiveTurnState remained pinned after FinalizeLiveTurn.");
            Assert.Equal(0, argsAfterStart);
            Assert.Equal(0, argsAfterPersist);
            Assert.True(needsStoreLoadAfterPersist);
            Assert.Contains("notes.txt", targetSummary, StringComparison.Ordinal);

            metaRow.RefreshLocalizedText();
            Assert.NotEmpty(metaRow.TurnHeaderMeta);
            Assert.NotEqual("0 steps", metaRow.TurnHeaderMeta);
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

            var before = ImageSourceRegistryCount();
            ExerciseImageLifecycles(app);
            var after = ImageSourceRegistryCount();

            Assert.Equal(before, after);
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

            var type = typeof(ForgeWorkbenchPrototypeApp);
            var activeField = type.GetField("_activeLiveSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var uiStatesField = type.GetField("_sessionUiStates", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var buffersField = type.GetField("_sessionEventBuffers", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var capture = type.GetMethod("CaptureActiveSessionUiState", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var processEntry = type.GetMethod("ProcessBackendSessionEntry", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var stampedType = type.GetNestedType("StampedAgentEvent", BindingFlags.NonPublic)!;

            var parked = new SessionInfo("parked-overflow", paths.WorkspaceDirectory, "Parked", DateTimeOffset.UtcNow);
            var other = new SessionInfo("other-active", paths.WorkspaceDirectory, "Other", DateTimeOffset.UtcNow);
            activeField.SetValue(app, parked);
            capture.Invoke(app, [parked.Id]);
            activeField.SetValue(app, other);

            var largePayload = new string('X', 600 * 1024);
            var model = TestModel();
            for (var i = 0; i < 6; i++)
            {
                var ev = new AgentToolFinished("root", new ToolCall($"c{i}", "shell", "{}"), new ToolResult(largePayload, false));
                var stamped = Activator.CreateInstance(stampedType)!;
                stampedType.GetProperty("SessionId")!.SetValue(stamped, parked.Id);
                stampedType.GetProperty("Event")!.SetValue(stamped, ev);
                stampedType.GetProperty("SessionOwned")!.SetValue(stamped, true);
                stampedType.GetProperty("Model")!.SetValue(stamped, model);
                stampedType.GetProperty("TurnGeneration")!.SetValue(stamped, 0L);
                processEntry.Invoke(app, [stamped, false]);
            }

            var buffers = (IDictionary)buffersField.GetValue(app)!;
            var buffer = buffers[parked.Id]!;
            var overflowed = (bool)buffer.GetType().GetField("Overflowed")!.GetValue(buffer)!;
            var entries = (IList)buffer.GetType().GetField("Entries")!.GetValue(buffer)!;
            var totalBytes = (int)buffer.GetType().GetField("TotalEventBytes")!.GetValue(buffer)!;

            Assert.True(overflowed);
            Assert.Empty(entries);
            Assert.Equal(0, totalBytes);
            Assert.True(((IDictionary)uiStatesField.GetValue(app)!).Contains(parked.Id));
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
                    DateTimeOffset.UtcNow)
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> BuildOpenAndCloseHosts(ForgeBackendService backend, string workspaceDir, int count)
    {
        var hostByKeyField = typeof(ForgeBackendService).GetField("_hostByKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hostBySessionField = typeof(ForgeBackendService).GetField("_hostBySession", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var buildHost = typeof(ForgeBackendService).GetMethod("BuildAgentHost", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hostByKey = (IDictionary)hostByKeyField.GetValue(backend)!;
        var hostBySession = (IDictionary)hostBySessionField.GetValue(backend)!;
        var model = TestModel();

        var weaks = new List<WeakReference>(count);
        for (var i = 0; i < count; i++)
        {
            var sid = $"sess-{i}";
            var key = $"{sid}|{model.ProviderId}|{model.ModelId}|{workspaceDir}";
            var host = (AgentHost)buildHost.Invoke(backend, [key, model, workspaceDir, sid, false])!;
            hostByKey[key] = host;
            hostBySession[sid] = host;
            backend.MarkSessionOpenInUi(sid);
            weaks.Add(new WeakReference(host));
            backend.MarkSessionClosedInUi(sid);
        }

        return weaks;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference FirstWeak, bool SecondKeyPresent, int HostByKeyCount) SwitchModelHost(
        ForgeBackendService backend,
        string workspaceDir)
    {
        var getOrCreate = typeof(ForgeBackendService).GetMethod("GetOrCreateSessionHost", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hostByKeyField = typeof(ForgeBackendService).GetField("_hostByKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var hostByKey = (IDictionary)hostByKeyField.GetValue(backend)!;

        const string sid = "model-switch-session";
        var modelA = TestModel("p1", "model-a");
        var modelB = TestModel("p1", "model-b");
        var keyA = $"{sid}|{modelA.ProviderId}|{modelA.ModelId}|{workspaceDir}";
        var keyB = $"{sid}|{modelB.ProviderId}|{modelB.ModelId}|{workspaceDir}";

        var hostA = (AgentHost)getOrCreate.Invoke(backend, [sid, keyA, modelA, workspaceDir, false])!;
        var firstWeak = new WeakReference(hostA);
        hostA = null!;

        _ = (AgentHost)getOrCreate.Invoke(backend, [sid, keyB, modelB, workspaceDir, false])!;
        return (firstWeak, hostByKey.Contains(keyB), hostByKey.Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference TurnWeak, ForgeTranscriptItem MetaRow, int ArgsAfterStart, int ArgsAfterPersist, bool NeedsStoreLoadAfterPersist, string TargetSummary)
        RunAndFinalizeLiveTurn(ForgeWorkbenchPrototypeApp app)
    {
        var type = typeof(ForgeWorkbenchPrototypeApp);
        var activeField = type.GetField("_activeLiveSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var liveTurnField = type.GetField("_liveTurn", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var startLiveTurn = type.GetMethod("StartLiveTurn", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handleEvent = type.GetMethod("HandleLiveAgentEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var finalizeTurn = type.GetMethod("FinalizeLiveTurn", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var session = new SessionInfo("live-turn-mem", Path.GetTempPath(), "Mem", DateTimeOffset.UtcNow);
        activeField.SetValue(app, session);
        startLiveTurn.Invoke(app, [session.Id, TestModel(), "write notes", null, null, null, null]);

        var turn = liveTurnField.GetValue(app)!;
        var turnWeak = new WeakReference(turn);
        var metaRow = (ForgeTranscriptItem)turn.GetType().GetProperty("MetaRow")!.GetValue(turn)!;
        var argsJson = "{\"path\":\"notes.txt\",\"content\":\"" + new string('A', 64 * 1024) + "\"}";
        var call = new ToolCall("tc1", "write", argsJson);

        handleEvent.Invoke(app, [new AgentAssistantPersisted("root", 2, 0), session.Id]);
        handleEvent.Invoke(app, [new AgentToolStarted("root", call) { MessageSeq = 2 }, session.Id]);

        var allSteps = (IList)turn.GetType().GetField("AllSteps", BindingFlags.Instance | BindingFlags.Public)!.GetValue(turn)!;
        var stepItem = (ForgeStepItem)allSteps[0]!.GetType().GetProperty("Item")!.GetValue(allSteps[0])!;
        var argsAfterStart = stepItem.ArgumentsText?.Length ?? 0;

        handleEvent.Invoke(app, [new AgentToolFinished("root", call, new ToolResult(new string('B', 32 * 1024), false)), session.Id]);
        handleEvent.Invoke(app, [new AgentToolPersisted("root", "tc1", 3), session.Id]);

        var argsAfterPersist = stepItem.ArgumentsText?.Length ?? 0;
        var needsLoad = stepItem.NeedsStoreLoad;
        var summary = stepItem.TargetSummary;

        finalizeTurn.Invoke(app, [turn, ForgeTurnStatus.Completed, "done", null, null]);
        return (turnWeak, metaRow, argsAfterStart, argsAfterPersist, needsLoad, summary);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExerciseImageLifecycles(ForgeWorkbenchPrototypeApp app)
    {
        var type = typeof(ForgeWorkbenchPrototypeApp);
        var attachmentsField = type.GetField("_attachments", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var takeAtts = type.GetMethod("TakeComposerAttachments", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var applyClean = type.GetMethod("ApplyTranscriptRowsClean", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1. Sending composer attachments with keepThumbnails: false disposes thumbnails.
        var attList = (IList)attachmentsField.GetValue(app)!;
        attList.Add(new ForgeComposerAttachment(
            "a1", "x.png", "Image", ForgeIcons.Image, IsImage: true,
            Thumbnail: ImageSource.FromEncoded(OnePixelPng),
            Caption: "10 B", Tooltip: "x.png",
            Block: new ImageBlock("image/png", Convert.ToBase64String(OnePixelPng)),
            MediaType: "image/png"));
        takeAtts.Invoke(app, [false]);

        // 2. Reloading transcript disposes decoded row images before clearing.
        var imgAtt = new ForgeMessageAttachment
        {
            Id = "row-img",
            IsImage = true,
            Name = "x.png",
            MediaType = "image/png",
            Base64Data = Convert.ToBase64String(OnePixelPng),
        };
        _ = imgAtt.GetImage();
        applyClean.Invoke(app, [new List<ForgeTranscriptItem> { new() { Id = "u1", Kind = ForgeTranscriptRowKind.UserMessage, Text = "hi", Attachments = [imgAtt] } }, null, false, false]);
        applyClean.Invoke(app, [new List<ForgeTranscriptItem>(), null, false, false]);
    }
}
