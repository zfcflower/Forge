using System.IO.Pipelines;
using Forge.App.ViewModels;
using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// When a language server starts and when it leaves: a preview tab waits for the user, a pinned tab starts on activation,
/// an external disk change starts nothing, a failed start backs off instead of retrying per request, an unavailable session
/// without documents leaves the pool on the next sweep, and two spellings of one workspace share a session.
/// </summary>
[Collection("forge-app-ui")]
public sealed class LanguageSessionLifecycleTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(20);
    private readonly string root = Directory.CreateTempSubdirectory("forge-lsp-lifecycle-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public Task A_pinned_tab_starts_on_activation_but_a_preview_tab_waits_for_the_user() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "preview.js");
        await File.WriteAllTextAsync(file, "let a;", ct);
        var registry = await JavaScriptRegistryAsync(ct);
        await using var pool = CreatePool(registry, new ScriptedProcess(new ScriptedServer()));

        var pinned = FileDocumentViewModel.Create(sessions: pool);
        pinned.Workspace = root;
        await pinned.LoadAsync(file, ct);
        Assert.Equal(0, pool.SessionCount);

        var started = new TaskCompletionSource<LanguageSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.SessionStarted += (_, session) => started.TrySetResult(session);
        pinned.BeginEditorLsp();
        var pinnedSession = await started.Task.WaitAsync(HangGuard, ct);
        Assert.Equal(LanguageSessionState.Running, pinnedSession.State);
        await pinned.ReleaseDocumentAsync();
        await pool.CloseWorkspaceAsync(root);
        Assert.Equal(0, pool.SessionCount);

        var preview = FileDocumentViewModel.Create(sessions: pool);
        preview.Workspace = root;
        preview.IsPreviewTab = true;
        var pins = 0;
        preview.PinPreviewTabRequested += (_, _) => pins++;
        await preview.LoadAsync(file, ct);
        preview.BeginEditorLsp();
        Assert.Equal(0, pool.SessionCount);

        // Hover is passive: resting the pointer on a symbol is not a request that brings a server up.
        Assert.Null(await preview.RequestHoverAsync(0, ct));
        Assert.Equal(0, pool.SessionCount);

        // The first real edit starts the server and turns the preview tab into a pinned one.
        preview.EditorMirror!.Document.Insert(0, "// ");
        await preview.LspOpening.WaitAsync(HangGuard, ct);
        Assert.Equal(1, pool.SessionCount);
        Assert.False(preview.IsPreviewTab);
        Assert.Equal(1, pins);
        await preview.ReleaseDocumentAsync();
    });

    [Fact]
    public Task Explicit_semantic_action_starts_and_pins_a_preview_tab() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "symbols.js");
        await File.WriteAllTextAsync(file, "let a;", ct);
        var registry = await JavaScriptRegistryAsync(ct);
        await using var pool = CreatePool(registry, new ScriptedProcess(new ScriptedServer()));

        var preview = FileDocumentViewModel.Create(sessions: pool);
        preview.Workspace = root;
        preview.IsPreviewTab = true;
        var pins = 0;
        preview.PinPreviewTabRequested += (_, _) => pins++;
        await preview.LoadAsync(file, ct);

        var symbols = await preview.RequestWorkspaceSymbolsAsync("w", ct);

        Assert.NotNull(symbols);
        Assert.Equal(1, pool.SessionCount);
        Assert.False(preview.IsPreviewTab);
        Assert.Equal(1, pins);
        await preview.ReleaseDocumentAsync();
    });

    [Fact]
    public Task External_disk_change_does_not_start_a_preview_tabs_server() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "external.js");
        await File.WriteAllTextAsync(file, "let a;", ct);
        var registry = await JavaScriptRegistryAsync(ct);
        await using var pool = CreatePool(registry, new ScriptedProcess(new ScriptedServer()));

        var preview = FileDocumentViewModel.Create(sessions: pool);
        preview.Workspace = root;
        preview.IsPreviewTab = true;
        var pins = 0;
        preview.PinPreviewTabRequested += (_, _) => pins++;
        await preview.LoadAsync(file, ct);

        await File.WriteAllTextAsync(file, "let b;", ct);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        await preview.CheckExternalChangeAsync(ct);

        Assert.Equal("let b;", preview.EditorDocument!.Snapshot.GetText());
        Assert.Equal(0, pool.SessionCount);
        Assert.True(preview.IsPreviewTab);
        Assert.Equal(0, pins);
        await preview.ReleaseDocumentAsync();
    });

    [Fact]
    public async Task A_failed_start_is_not_retried_until_the_workspace_close_clears_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = await JavaScriptRegistryAsync(ct);
        var language = registry.GetById("javascript")!;
        var calls = 0;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (launch, _) =>
            {
                calls++;
                return new MissingProcess(launch);
            },
        });

        Assert.Null(await pool.GetSessionAsync(language, root, ct));
        Assert.Equal(1, calls);

        // The failure is cooling down: a second request answers null without launching again.
        Assert.Null(await pool.GetSessionAsync(language, root, ct));
        Assert.Equal(1, calls);

        await pool.CloseWorkspaceAsync(root);
        Assert.Null(await pool.GetSessionAsync(language, root, ct));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task An_unavailable_session_without_documents_leaves_the_pool_on_the_next_sweep()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "unavailable.js");
        await File.WriteAllTextAsync(file, "let a;", ct);
        var registry = await JavaScriptRegistryAsync(ct);
        var process = new ScriptedProcess(new ScriptedServer());
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) => process,
        });

        var document = new TextDocument("let a;", file);
        var session = await pool.OpenDocumentAsync(root, document, ct);
        Assert.NotNull(session);
        Assert.Equal(LanguageSessionState.Running, session!.State);

        // The server can no longer be started: the next request marks the session unavailable instead of retrying forever.
        process.FailStart = true;
        await Assert.ThrowsAsync<LanguageServerNotFoundException>(() => session.RestartAsync(ct));
        Assert.Null(await session.RequestDocumentSymbolsAsync(document, ct));
        Assert.Equal(LanguageSessionState.Unavailable, session.State);

        await pool.CloseDocumentAsync(root, document, ct);
        await pool.SweepIdleSessionsAsync(ct);

        Assert.Equal(0, pool.SessionCount);
        Assert.Equal(LanguageSessionState.Disposed, session.State);
    }

    [Fact]
    public async Task Two_spellings_of_one_workspace_share_one_session()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var registry = await JavaScriptRegistryAsync(ct);
        var language = registry.GetById("javascript")!;
        var calls = 0;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) =>
            {
                calls++;
                return new ScriptedProcess(new ScriptedServer());
            },
        });

        var first = await pool.GetSessionAsync(language, root, ct);
        var second = await pool.GetSessionAsync(language, Path.Combine(root, "sub", ".."), ct);
        var third = await pool.GetSessionAsync(language, root + Path.DirectorySeparatorChar, ct);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_linked_spelling_of_a_workspace_reuses_the_session_of_the_real_directory()
    {
        var ct = TestContext.Current.CancellationToken;
        var real = Path.Combine(root, "real");
        var link = Path.Combine(root, "link");
        Directory.CreateDirectory(real);
        if (!TryCreateDirectoryLink(link, real))
        {
            // The platform refused to create a link (Windows without the privilege): there is nothing to compare here.
            return;
        }

        var registry = await JavaScriptRegistryAsync(ct);
        var language = registry.GetById("javascript")!;
        var calls = 0;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) =>
            {
                calls++;
                return new ScriptedProcess(new ScriptedServer());
            },
        });

        var first = await pool.GetSessionAsync(language, real, ct);
        var second = await pool.GetSessionAsync(language, link, ct);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public Task A_failed_initial_start_shows_the_stopped_banner() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(root, "failed-start.js");
        await File.WriteAllTextAsync(file, "let a;", ct);
        var config = Path.Combine(root, "languages.json");
        await File.WriteAllTextAsync(config, """{"javascript":{"extensions":[".js"],"server":{"command":"dotnet"}}}""", ct);
        var registry = await LanguageRegistry.LoadAsync(null, config, ct);
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (launch, _) => new MissingProcess(launch),
        });
        var model = FileDocumentViewModel.Create(sessions: pool);
        model.Workspace = root;
        await model.LoadAsync(file, ct);
        Assert.False(model.HasLspBanner);

        model.StartEditorLsp();
        await model.LspOpening.WaitAsync(HangGuard, ct);

        Assert.True(model.HasLspBanner);
        Assert.Contains("dotnet", model.LspBanner);
        await model.ReleaseDocumentAsync();
    });

    [Fact]
    public async Task Cancelling_a_start_does_not_poison_the_next_attempt()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = await JavaScriptRegistryAsync(ct);
        var language = registry.GetById("javascript")!;
        var silent = new SilentProcess();
        var calls = 0;
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) =>
            {
                calls++;
                return calls == 1 ? silent : new ScriptedProcess(new ScriptedServer());
            },
        });

        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var start = pool.GetSessionAsync(language, root, startCts.Token);
        startCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.True(silent.Stops > 0);
        Assert.Equal(0, pool.SessionCount);

        // No backoff was recorded for the cancelled attempt: the very next request starts a session.
        var started = await pool.GetSessionAsync(language, root, ct);
        Assert.NotNull(started);
        Assert.Equal(LanguageSessionState.Running, started!.State);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_recycling_session_keeps_closing_and_opening_documents()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = await JavaScriptRegistryAsync(ct);
        var process = new GatedStopProcess();
        await using var pool = new LanguageSessionPool(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) => process,
        });

        var first = new TextDocument("let a;", Path.Combine(root, "first.js"));
        var second = new TextDocument("let b;", Path.Combine(root, "second.js"));
        var session = await pool.OpenDocumentAsync(root, first, ct);
        Assert.NotNull(session);

        var recycling = session!.RecycleAsync(ct);
        await process.Entered.WaitAsync(HangGuard, ct);

        var closing = pool.CloseDocumentAsync(root, first, ct);
        Assert.Empty(session.OpenDocuments);

        var opening = pool.OpenDocumentAsync(root, second, ct);
        Assert.False(opening.IsCompleted);

        process.Release();
        await closing.AsTask().WaitAsync(HangGuard, ct);
        Assert.True(await recycling.WaitAsync(HangGuard, ct));
        var reopened = await opening.WaitAsync(HangGuard, ct);
        Assert.Same(session, reopened);
        Assert.Same(second, Assert.Single(session.OpenDocuments));
    }

    private static LanguageSessionPool CreatePool(LanguageRegistry registry, ScriptedProcess process) =>
        new(registry, new LanguageSessionPoolOptions
        {
            SweepInterval = TimeSpan.Zero,
            ProcessFactory = (_, _) => process,
        });

    private async Task<LanguageRegistry> JavaScriptRegistryAsync(CancellationToken ct)
    {
        var config = Path.Combine(root, "languages.json");
        await File.WriteAllTextAsync(config, """{"javascript":{"extensions":[".js"],"server":{"command":"js-ls"}}}""", ct);
        return await LanguageRegistry.LoadAsync(null, config, ct);
    }

    /// <summary>A process whose first stop waits on a gate, so a test can close and open documents while the recycle is mid-flight.</summary>
    private sealed class GatedStopProcess() : LanguageServerProcess(new LanguageServerLaunch("scripted"))
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool running;
        private int stops;

        public Task Entered => entered.Task;

        public override bool IsRunning => running;

        public void Release() => gate.TrySetResult();

        public override ProcessStreams Start()
        {
            running = true;
            return new ScriptedServer().Connect();
        }

        public override async ValueTask StopAsync(CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref stops) == 1)
            {
                entered.TrySetResult();
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            running = false;
        }
    }

    /// <summary>A process that starts but never answers the initialize handshake.</summary>
    private sealed class SilentProcess() : LanguageServerProcess(new LanguageServerLaunch("scripted"))
    {
        private readonly Pipe toServer = new();
        private readonly Pipe toClient = new();
        private bool running;

        public int Stops { get; private set; }

        public override bool IsRunning => running;

        public override ProcessStreams Start()
        {
            running = true;
            return new ProcessStreams(toServer.Writer.AsStream(), toClient.Reader.AsStream());
        }

        public override ValueTask StopAsync(CancellationToken ct = default)
        {
            Stops++;
            running = false;
            return ValueTask.CompletedTask;
        }
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
