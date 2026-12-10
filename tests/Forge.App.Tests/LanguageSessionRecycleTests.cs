using Forge.Editor.Languages;
using Forge.Editor.Lsp;
using Forge.Editor.Text;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The high-water rule of the session pool: a language server that has grown past the configured private memory while nobody is
/// asking it anything is replaced by a fresh process, and its open documents are handed to that process the way a crash
/// recovery does. Roslyn keeps what it analyzed and has no cap of its own, so without this a long editing session carries a
/// gigabyte until the app exits.
/// </summary>
public sealed class LanguageSessionRecycleTests : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(20);

    private readonly string root = Directory.CreateTempSubdirectory("forge-lsp-recycle-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // forge-editor/R7
    [Fact]
    public async Task A_quiet_session_past_the_high_water_gets_a_new_process_and_its_documents_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var process = new RecyclingProcess(800);
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, Options(process, TimeSpan.Zero));

        var document = new TextDocument("class C {}", Path.Combine(root, "a.cs"));
        await OpenAsync(pool, document, ct);
        var first = Assert.Single(process.Servers);
        await first.Received("textDocument/didOpen").WaitAsync(HangGuard, ct);
        Assert.Single(pool.Sessions);

        await pool.RecycleBloatedSessionsAsync(ct);

        Assert.Equal(2, process.Servers.Count);
        var second = process.Servers[1];
        var reopened = await second.Received("textDocument/didOpen").WaitAsync(HangGuard, ct);
        Assert.Contains("a.cs", reopened.GetProperty("textDocument").GetProperty("uri").GetString(), StringComparison.Ordinal);
        Assert.Single(pool.Sessions);
    }

    [Fact]
    public async Task A_server_below_the_high_water_is_left_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var process = new RecyclingProcess(100);
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, Options(process, TimeSpan.Zero));

        await OpenAsync(pool, new TextDocument("class C {}", Path.Combine(root, "b.cs")), ct);

        await pool.RecycleBloatedSessionsAsync(ct);

        Assert.Single(process.Servers);
    }

    [Fact]
    public async Task A_server_that_was_just_asked_something_is_not_recycled()
    {
        var ct = TestContext.Current.CancellationToken;
        var process = new RecyclingProcess(800);
        // Every session in this test was used a moment ago, which is what "quiet" is measured against.
        await using var pool = new LanguageSessionPool(LanguageRegistry.Default, Options(process, TimeSpan.FromHours(1)));

        await OpenAsync(pool, new TextDocument("class C {}", Path.Combine(root, "c.cs")), ct);

        await pool.RecycleBloatedSessionsAsync(ct);

        Assert.Single(process.Servers);
    }

    private async Task OpenAsync(LanguageSessionPool pool, TextDocument document, CancellationToken ct)
    {
        var session = await pool.OpenDocumentAsync(root, document, ct);
        Assert.NotNull(session);
        Assert.Equal(LanguageSessionState.Running, session!.State);
    }

    /// <summary>The options every test here uses: the high-water rule on, the idle sweep's own timer out of the way.</summary>
    private static LanguageSessionPoolOptions Options(RecyclingProcess process, TimeSpan quiet) => new()
    {
        ProcessFactory = (_, _) => process,
        HighWaterBytes = 700L * 1024 * 1024,
        RecycleQuiet = quiet,
        IdleTimeout = TimeSpan.Zero,
        SweepInterval = TimeSpan.Zero,
    };

    /// <summary>A process that starts a fresh scripted server every time, so a recycle is visible as a second server.</summary>
    private sealed class RecyclingProcess(long megabytes) : LanguageServerProcess(new LanguageServerLaunch("scripted"))
    {
        private bool running;

        public List<ScriptedServer> Servers { get; } = [];

        public override bool IsRunning => running;

        internal override long PrivateBytes => megabytes * 1024 * 1024;

        public override ProcessStreams Start()
        {
            var server = new ScriptedServer();
            Servers.Add(server);
            running = true;
            return server.Connect();
        }

        /// <summary>A restart is a start at once: the test does not wait for the backoff delay.</summary>
        public override Task<ProcessStreams> RestartAsync(CancellationToken ct = default) => Task.FromResult(Start());

        public override ValueTask StopAsync(CancellationToken ct = default)
        {
            running = false;
            return ValueTask.CompletedTask;
        }
    }
}
