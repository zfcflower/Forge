using Forge.App.Localization;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.Prerequisites;

/// <summary>
/// Owns the environment report the app works from: runs the probe off the UI thread at startup, adopts a git found
/// outside PATH onto this process's PATH, and answers the runtime every extension-host start needs.
/// <para>It also owns L1 — downloading a prerequisite into the data root — because the report, the adoption and the
/// install are one story: after an install the report is re-probed and the new tree is what the app resolves from.</para>
/// </summary>
internal sealed class PrerequisiteService : IDisposable
{
    /// <summary>How long a host start waits for the startup probe before falling back to plain <c>dotnet</c>.</summary>
    private static readonly TimeSpan ProbeWait = TimeSpan.FromSeconds(5);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string dataRoot;
    private readonly bool jitReady;
    private readonly LocText jitDetail;
    private readonly DependencyInstaller installer;
    private readonly HttpClient catalogHttp;

    /// <summary>
    /// The PATH this process started with, captured <b>after</b> the macOS completion and <b>before</b> any git adoption:
    /// "found, not on PATH" describes the user's system, not what the app patched into its own environment, so a later
    /// report must keep saying it (and the second probe runs seconds after the first, when adoption has already happened).
    /// </summary>
    private readonly string originalPathValue;

    private readonly EnvironmentProbePipeline pipeline;
    private readonly object catalogGate = new();

    private Task<DependencyCatalog>? catalog;
    private (Func<Task> Stop, Action Start)? host;

    /// <summary>The deps/ git tree whose credential manager <see cref="Forge.Workspace.GitCli.CredentialHelper"/> names.</summary>
    private volatile string? helperTree;

    private PrerequisiteService(
        string dataRoot,
        bool jitReady,
        LocText jitDetail,
        DependencyInstaller installer,
        HttpClient catalogHttp)
    {
        this.dataRoot = dataRoot;
        this.jitReady = jitReady;
        this.jitDetail = jitDetail;
        this.installer = installer;
        this.catalogHttp = catalogHttp;
        ProcessPath.EnsureMacEntries();
        originalPathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        pipeline = new EnvironmentProbePipeline(cjk => Task.Run(() => ProbeOnce(cjk)));
        pipeline.Published += OnPublished;

        // The font row's level follows the UI language, so a language switch is a new report.
        Loc.Instance.LanguageChanged += OnLanguageChanged;
    }

    /// <summary>Raised on a pool thread after every refresh that produced a report.</summary>
    public event Action<EnvironmentReport>? Changed;

    private void OnLanguageChanged(object? sender, EventArgs e) => _ = Refresh();

    private int disposed;

    /// <summary>The last report; <see cref="EnvironmentReport.Empty"/> until the first probe lands.</summary>
    public EnvironmentReport Current => pipeline.Current;

    /// <summary>Where an install of <paramref name="kind"/> lands, under the data root (the confirmation card shows it).</summary>
    public string InstallDirectory(PrerequisiteKind kind) =>
        kind == PrerequisiteKind.DotNetRuntime ? installer.DotNetDirectory : installer.GitDirectory;

    /// <summary>What is installed under <c>deps/</c> right now.</summary>
    public IReadOnlyList<InstalledDependency> Installed => installer.List();

    /// <summary>
    /// Builds the service and starts the first probe in the background; nothing here touches the UI thread.
    /// <paramref name="restartHost"/> may be attached later (<see cref="AttachHost"/>) once the supervisor exists.
    /// </summary>
    public static PrerequisiteService Start(
        string dataRoot,
        bool jitReady,
        LocText jitDetail,
        DependencyInstaller installer,
        HttpClient catalogHttp)
    {
        var service = new PrerequisiteService(dataRoot, jitReady, jitDetail, installer, catalogHttp);
        _ = service.Refresh();
        return service;
    }

    /// <summary>
    /// The extension host's stop and start, set once the supervisor exists: a runtime install restarts the host on the new
    /// runtime, a runtime removal stops it first. Absent when the app has no host (no <c>jit/</c>).
    /// </summary>
    public void AttachHost(Func<Task> stop, Action start) => host = (stop, start);

    /// <summary>Re-probes and publishes; a font answer given here is remembered for every later probe.</summary>
    public Task Refresh(bool? cjkFontReady = null) => pipeline.Refresh(cjkFontReady);

    /// <summary>
    /// The payload catalog: snapshot overridden by the remote manifest, read once per run and cached. The cached read is not
    /// tied to the first caller's token — a cancelled first install would otherwise pin the snapshot for the whole run —
    /// and <paramref name="ct"/> only stops this caller's wait.
    /// </summary>
    public Task<DependencyCatalog> CatalogAsync(CancellationToken ct)
    {
        lock (catalogGate)
        {
            return (catalog ??= DependencySource.LoadAsync(catalogHttp, CancellationToken.None)).WaitAsync(ct);
        }
    }

    /// <summary>
    /// The composition root's teardown edge. <see cref="Loc.Instance"/> outlives the graph, so a service that kept its
    /// language handler would stay rooted (with the installer it holds) after the composition is gone — the same rule
    /// the settings sections follow. The installer's own gate is closed by <see cref="DependencyInstaller.Dispose"/>;
    /// the <c>catalogHttp</c> client is not this service's to dispose (its creator hands the same client to the
    /// installer's fetches), and the process exit that follows the composition teardown releases it.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        installer.Dispose();
    }

    /// <summary>
    /// Installs one prerequisite into the data root. Throws <see cref="PayloadFetchException"/> when the download or the
    /// payload is bad, and <see cref="InvalidOperationException"/> when there is no installable payload for this machine.
    /// </summary>
    public async Task InstallAsync(
        PrerequisiteKind kind,
        Action<PayloadProgress>? progress,
        CancellationToken ct)
    {
        var catalogNow = await CatalogAsync(ct).ConfigureAwait(false);
        var rid = DependencyInstaller.Rid;
        var (dependency, entry) = kind switch
        {
            PrerequisiteKind.DotNetRuntime => (DependencyKind.DotNetRuntime, catalogNow.Runtime(rid)),
            PrerequisiteKind.Git => (DependencyKind.Git, catalogNow.Tool("git", rid)),
            _ => throw new InvalidOperationException("this prerequisite cannot be installed"),
        };

        if (entry is null)
        {
            throw new InvalidOperationException("no installable payload for " + rid);
        }

        var directory = await installer.InstallAsync(dependency, entry, progress, ct).ConfigureAwait(false);

        // What was installed has to be what the app then uses, without an app restart.
        if (dependency == DependencyKind.Git)
        {
            var gitDirectory = Directory.Exists(Path.Combine(directory, "cmd"))
                ? Path.Combine(directory, "cmd")
                : directory;
            ProcessPath.Prepend(gitDirectory);
            AdoptCredentialHelper(gitDirectory);
            await Refresh().ConfigureAwait(false);
            return;
        }

        // The report first, the restart second: the host start resolves its runtime from the current report, so restarting
        // before the re-probe published would launch through the old answer (no runtime) again.
        await Refresh().ConfigureAwait(false);
        if (host is { } attached)
        {
            await attached.Stop().ConfigureAwait(false);
            attached.Start();
        }
    }

    /// <summary>
    /// Removes an installed tree so the next use can install it again. A runtime is removed with the extension host stopped
    /// (Windows will not rename a tree whose image is running) and the host is started again afterwards on whatever the new
    /// report resolves; a tree that still refuses to go is reported by the exception, not hidden.
    /// </summary>
    public async Task<long> RemoveAsync(InstalledDependency installed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ct.ThrowIfCancellationRequested();
        var restart = installed.Kind == DependencyKind.DotNetRuntime ? host : null;
        if (restart is not null)
        {
            await restart.Value.Stop().ConfigureAwait(false);
        }

        try
        {
            var freed = installer.Remove(installed.Kind, installed.Version);
            if (installed.Kind == DependencyKind.Git &&
                helperTree is { } tree &&
                string.Equals(Path.GetFullPath(tree), Path.GetFullPath(installed.Directory), PathComparison))
            {
                // The helper lived in the removed tree; every git call would otherwise name a missing program.
                helperTree = null;
                Forge.Workspace.GitCli.CredentialHelper = null;
            }

            return freed;
        }
        finally
        {
            await Refresh().ConfigureAwait(false);
            restart?.Start();
        }
    }

    /// <summary>
    /// The muxer the extension host should be launched through: the probe's answer when it has one, otherwise plain
    /// <c>dotnet</c> so the host start reports its own failure instead of the app inventing a path.
    /// </summary>
    public string ResolveRuntimeMuxer()
    {
        try
        {
            var pending = pipeline.Pending;
            if (!pending.IsCompleted)
            {
                pending.Wait(ProbeWait);
            }
        }
        catch (Exception exception) when (exception is AggregateException or OperationCanceledException)
        {
            // A probe that failed is not a reason to fail the start: the fallback lets the host report the real problem
            // (missing runtime, broken pipe) in its own words.
            AppLogs.Shell.ZLogWarning($"the environment probe did not finish: {exception.GetBaseException().Message}");
        }

        return pipeline.Current.RuntimeMuxer ?? "dotnet";
    }

    private void OnPublished(EnvironmentReport report)
    {
        if (report.GitDirectory is { Length: > 0 } directory)
        {
            ProcessPath.Prepend(directory);
            AdoptCredentialHelper(directory);
        }

        Changed?.Invoke(report);
    }

    /// <summary>
    /// A git the app installed carries Git Credential Manager in its exec path; point git at it through
    /// <c>-c credential.helper=manager</c> without touching the user's global configuration. Git finds
    /// <c>git-credential-manager</c> there by name, so no absolute path — and no shell quoting of one — is involved. A
    /// machine-provided git keeps its own helper. <paramref name="gitDirectory"/> is the directory git was resolved from
    /// (<c>&lt;version&gt;/cmd</c> or the version root).
    /// </summary>
    private void AdoptCredentialHelper(string gitDirectory)
    {
        var relative = Path.GetRelativePath(installer.GitDirectory, gitDirectory);
        if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal) || relative == ".")
        {
            return;
        }

        var tree = Path.Combine(
            installer.GitDirectory,
            relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0]);
        var helper = Path.Combine(
            DependencyInstaller.GitExecDirectory(tree),
            OperatingSystem.IsWindows() ? "git-credential-manager.exe" : "git-credential-manager");
        if (File.Exists(helper))
        {
            helperTree = tree;
            Forge.Workspace.GitCli.CredentialHelper = "manager";
        }
    }

    /// <summary>Chinese, Japanese and Korean UIs draw CJK glyphs; every other language only meets them in content.</summary>
    private static bool UsesCjkGlyphs(string languageTag) =>
        languageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ||
        languageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ||
        languageTag.StartsWith("ko", StringComparison.OrdinalIgnoreCase);

    private EnvironmentReport ProbeOnce(bool? cjk)
    {
        try
        {
            return EnvironmentProbe.Probe(EnvironmentProbe.Collect(
                dataRoot,
                jitReady,
                jitDetail,
                cjk,
                originalPathValue: originalPathValue,
                cjkFontsMatter: UsesCjkGlyphs(Loc.Instance.Language.Tag)));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The pipeline keeps the previous report; this only says why the new one did not arrive.
            AppLogs.Shell.ZLogWarning($"the environment probe failed: {exception.Message}");
            throw;
        }
    }
}
