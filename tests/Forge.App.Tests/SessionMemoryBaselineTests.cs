using System.Reflection;
using System.Runtime.CompilerServices;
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

public sealed class SessionMemoryBaselineTests(ITestOutputHelper output)
{
    private static readonly FieldInfo ImageSourceByIdField =
        typeof(ImageSource).GetField("ById", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

    private static int GetImageSourceRegistryCount()
    {
        var dict = ImageSourceByIdField.GetValue(null) as System.Collections.IDictionary;
        return dict?.Count ?? -1;
    }

    private static long ForceGcAndGetTotalMemory()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(true);
    }

    [Fact]
    public async Task MeasureBaseline()
    {
        var tempRoot = TempDirectories.Create("forge-mem-baseline-");
        try
        {
            var dataDir = Path.Combine(tempRoot, "data");
            var workspaceDir = Path.Combine(tempRoot, "ws");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(workspaceDir);

            // 1. Backend host retention across closed sessions
            var generalDir = Path.Combine(tempRoot, "general");
            Directory.CreateDirectory(generalDir);
            var paths = new ForgeAppPaths(dataDir, workspaceDir, generalDir, Path.Combine(dataDir, "settings.json"));
            using (var backend = new ForgeBackendService(paths))
            {
                var hostByKeyField = typeof(ForgeBackendService).GetField("_hostByKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var hostBySessionField = typeof(ForgeBackendService).GetField("_hostBySession", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var buildHostMethod = typeof(ForgeBackendService).GetMethod("BuildAgentHost", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var hostByKey = (System.Collections.IDictionary)hostByKeyField.GetValue(backend)!;
                var hostBySession = (System.Collections.IDictionary)hostBySessionField.GetValue(backend)!;

                var model = new ForgeConfiguredModel(
                    "p1", "Provider", "openai", "https://example.invalid", "m1", "Model", "key",
                    ApiKeyEnv: null, ThinkingEffort.Medium, ContextWindowTokens: 128000, IsConfigured: true);

                var memBeforeHosts = ForceGcAndGetTotalMemory();
                var weakHosts = CreateAndCloseHosts(backend, buildHostMethod, hostByKey, hostBySession, model, workspaceDir, 5);
                var memAfterCloseHosts = ForceGcAndGetTotalMemory();
                var aliveAfterClose = weakHosts.Count(w => w.IsAlive);
                output.WriteLine($"[1.HostRetention] AliveAfterClose={aliveAfterClose}/{weakHosts.Count}, RetainedDeltaBytes={memAfterCloseHosts - memBeforeHosts:N0}");
            }

            // 2. Live turn state + tool args + ImageSource + 10 reloads
            var sessionStorePath = Path.Combine(dataDir, "reload-data");
            var reloadWs = Path.Combine(tempRoot, "reload-ws");
            Directory.CreateDirectory(sessionStorePath);
            Directory.CreateDirectory(reloadWs);

            // Build a 1x1 PNG byte array
            byte[] pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            var largeImgBase64 = Convert.ToBase64String(pngBytes.Concat(new byte[32 * 1024]).ToArray());
            var largeArgs = "{\"content\":\"" + new string('A', 64 * 1024) + "\"}";
            var largeOutput = new string('B', 64 * 1024);

            string seededSessionId;
            await using (var store = new SqliteSessionStore(sessionStorePath))
            {
                var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(reloadWs, "reload test"), CancellationToken.None);
                seededSessionId = session.Id;
                for (var i = 0; i < 20; i++)
                {
                    await store.AppendAsync(session.Id, new ChatMessage(MessageRole.User, [new TextBlock($"msg {i}"), new ImageBlock("image/png", largeImgBase64) { Name = $"img{i}.png" }]), null, CancellationToken.None);
                    await store.AppendAsync(session.Id, new ChatMessage(MessageRole.Assistant, [new ThinkingBlock(new string('T', 8192)), new ToolCallBlock($"c{i}", "write", largeArgs)]), null, CancellationToken.None);
                    await store.AppendAsync(session.Id, new ChatMessage(MessageRole.Tool, [new ToolResultBlock($"c{i}", largeOutput)]), null, CancellationToken.None);
                }

                await store.DisposeAsync();
            }

            var reloadPaths = new ForgeAppPaths(sessionStorePath, reloadWs, generalDir, Path.Combine(sessionStorePath, "settings.json"));
            using (var reloadBackend = new ForgeBackendService(reloadPaths))
            {
                var memBeforeLoads = ForceGcAndGetTotalMemory();
                var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                var retainedRows = 0;
                long retainedAttachmentChars = 0;
                for (var r = 0; r < 5; r++)
                {
                    var pageLoad = await reloadBackend.LoadSessionPageAsync(seededSessionId, long.MaxValue, 100, null, ct: TestContext.Current.CancellationToken);
                    var rows = ForgeTranscriptMapper.MapMessages(pageLoad.Page.Messages, pageLoad.Compactions, pageLoad.LatestCompletedCompactionSeq, pageLoad.Metrics, turnsBefore: pageLoad.Page.TurnsBefore);
                    retainedRows = rows.Count;
                    retainedAttachmentChars = rows
                        .SelectMany(x => x.Attachments ?? [])
                        .Sum(a => (long)(a.Base64Data?.Length ?? 0) + (a.SourceBlock is ImageBlock ib ? ib.Data.Length : 0));
                }

                var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
                var memAfterLoads = ForceGcAndGetTotalMemory();
                output.WriteLine($"[2.ReloadPage] Rows={retainedRows}, AllocPer5Loads={allocAfter - allocBefore:N0}, RetainedAttachmentCharsLastLoad={retainedAttachmentChars:N0}, MemDelta={memAfterLoads - memBeforeLoads:N0}");
            }

            // 3. UI prototype live turn + args + image leak check
            using var app = new ForgeWorkbenchPrototypeApp(sessionStorePath, reloadWs);
            using var host = new CushtyUI.Hosting.HeadlessHost(app, new CushtyUI.Hosting.HeadlessOptions { Render = false });
            var imgCountBefore = GetImageSourceRegistryCount();
            var (turnWeak, metaRow, argsRetained, imgCountAfterReloads, allocLive) = RunLiveTurnAndReloadProbe(app, largeArgs, largeOutput, pngBytes);
            ForceGcAndGetTotalMemory();
            output.WriteLine($"[3.LiveTranscript] LiveTurnAliveAfterFinalize={turnWeak.IsAlive}, ArgsCharsRetainedAfterPersist={argsRetained}, ImgRegistryDelta={imgCountAfterReloads - imgCountBefore}, AllocBytes={allocLive:N0}");
            GC.KeepAlive(metaRow);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TempDirectories.Delete(tempRoot);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> CreateAndCloseHosts(
        ForgeBackendService backend,
        MethodInfo buildHostMethod,
        System.Collections.IDictionary hostByKey,
        System.Collections.IDictionary hostBySession,
        ForgeConfiguredModel model,
        string workspaceDir,
        int count)
    {
        var weaks = new List<WeakReference>(count);
        for (var i = 0; i < count; i++)
        {
            var sid = $"sess-{i}";
            var key = $"{sid}|{model.ProviderId}|{model.ModelId}|{workspaceDir}";
            var host = (AgentHost)buildHostMethod.Invoke(backend, [key, model, workspaceDir, sid, false])!;
            hostByKey[key] = host;
            hostBySession[sid] = host;
            backend.MarkSessionOpenInUi(sid);
            weaks.Add(new WeakReference(host));
            backend.MarkSessionClosedInUi(sid);
        }

        return weaks;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference TurnWeak, object MetaRow, int ArgsCharsRetained, int ImgRegistryAfter, long AllocBytes) RunLiveTurnAndReloadProbe(
        ForgeWorkbenchPrototypeApp app,
        string largeArgs,
        string largeOutput,
        byte[] pngBytes)
    {
        var type = typeof(ForgeWorkbenchPrototypeApp);
        var model = new ForgeConfiguredModel(
            "p1", "Provider", "openai", "https://example.invalid", "m1", "Model", "key",
            ApiKeyEnv: null, ThinkingEffort.Medium, ContextWindowTokens: 128000, IsConfigured: true);

        var activeField = type.GetField("_activeLiveSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var liveTurnField = type.GetField("_liveTurn", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var itemsField = type.GetField("_transcriptItems", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var attachmentsField = type.GetField("_attachments", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var startLiveTurn = type.GetMethod("StartLiveTurn", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handleEvent = type.GetMethod("HandleLiveAgentEvent", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var finalizeTurn = type.GetMethod("FinalizeLiveTurn", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var applyClean = type.GetMethod("ApplyTranscriptRowsClean", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var takeAtts = type.GetMethod("TakeComposerAttachments", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var session = new SessionInfo("probe-s1", Path.GetTempPath(), "Probe", DateTimeOffset.UtcNow);
        activeField.SetValue(app, session);

        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        startLiveTurn.Invoke(app, [session.Id, model, "hello", null, null, null, null]);
        var turn = liveTurnField.GetValue(app)!;
        var turnWeak = new WeakReference(turn);
        var metaRow = turn.GetType().GetProperty("MetaRow")!.GetValue(turn)!;

        var call = new ToolCall("tc1", "write", largeArgs);
        handleEvent.Invoke(app, [new AgentAssistantPersisted("root", 2, 0), session.Id]);
        handleEvent.Invoke(app, [new AgentToolStarted("root", call) { MessageSeq = 2 }, session.Id]);
        handleEvent.Invoke(app, [new AgentToolFinished("root", call, new ToolResult(largeOutput, false)), session.Id]);
        handleEvent.Invoke(app, [new AgentToolPersisted("root", "tc1", 3), session.Id]);

        var allStepsField = turn.GetType().GetField("AllSteps", BindingFlags.Instance | BindingFlags.Public)!;
        var allSteps = (System.Collections.IList)allStepsField.GetValue(turn)!;
        var stepItem = allSteps[0]!.GetType().GetProperty("Item")!.GetValue(allSteps[0]) as ForgeStepItem;
        var argsRetained = stepItem?.ArgumentsText?.Length ?? 0;

        finalizeTurn.Invoke(app, [turn, ForgeTurnStatus.Completed, "done", null, null]);
        turn = null!;
        GC.KeepAlive(metaRow);

        // Image leak via TakeComposerAttachments(false) + ApplyTranscriptRowsClean
        var attList = (System.Collections.IList)attachmentsField.GetValue(app)!;
        var thumb = ImageSource.FromEncoded(pngBytes);
        attList.Add(new ForgeComposerAttachment(
            "a1",
            "x.png",
            "Image",
            ForgeIcons.Image,
            IsImage: true,
            Thumbnail: thumb,
            Caption: "10 B",
            Tooltip: "x.png",
            Block: new ImageBlock("image/png", Convert.ToBase64String(pngBytes)),
            MediaType: "image/png"));
        takeAtts.Invoke(app, [false]);

        var rows = new List<ForgeTranscriptItem>();
        for (var r = 0; r < 5; r++)
        {
            var imgAtt = new ForgeMessageAttachment
            {
                Id = $"img_{r}",
                IsImage = true,
                Name = "x.png",
                MediaType = "image/png",
                Base64Data = Convert.ToBase64String(pngBytes),
            };
            _ = imgAtt.GetImage();
            rows.Clear();
            rows.Add(new ForgeTranscriptItem
            {
                Id = $"u_{r}",
                Kind = ForgeTranscriptRowKind.UserMessage,
                Text = "hi",
                Attachments = [imgAtt],
            });
            applyClean.Invoke(app, [rows, null, false, true]);
        }

        // One final clear
        applyClean.Invoke(app, [new List<ForgeTranscriptItem>(), null, false, true]);
        var allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        return (turnWeak, metaRow, argsRetained, GetImageSourceRegistryCount(), allocAfter - allocBefore);
    }
}
