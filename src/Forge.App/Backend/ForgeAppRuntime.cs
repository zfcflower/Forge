using System.Globalization;
using System.Net;
using Forge.Abstractions;
using Forge.App.Backend.Prerequisites;
using Forge.Logging;
using Forge.Mcp;
using Forge.PluginRuntime;

using Forge.App.Localization;

namespace Forge.App.Backend;

/// <summary>
/// App-lifetime services shared by the main workbench and the settings window, mirroring the ownership the previous
/// The app shell needs: one plugin runtime, one MCP server manager, one prerequisite
/// service, and one update checker. The workbench backend owns this instance and starts the startup probes and
/// update pump as soon as the live app is constructed; the settings window borrows the same services without
/// taking ownership of them.
/// </summary>
internal sealed class ForgeAppRuntime : IDisposable
{
    private readonly ForgeAppPaths _paths;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _mcpLifetime = new();
    private ForgePreferencesSnapshot _preferences;
    private McpServerManager? _mcpManager;
    private HttpClient? _sharedHttp;
    private PluginRuntimeService? _pluginRuntime;
    private Forge.WorkerHost.CompileWorkerPool? _compileWorkers;
    private bool _pluginRuntimeInitialized;
    private LocText _pluginUnavailable;
    private PrerequisiteService? _prerequisiteService;
    private ForgeUpdateService? _updateService;
    private ForgeAutomationRuntime? _automationRuntime;
    private int _disposed;

    public ForgeAppRuntime(ForgeAppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _preferences = ForgeSettingsStore.LoadPreferencesSnapshot(paths.SettingsPath);
    }

    public ForgeAppPaths Paths => _paths;

    /// <summary>The running automation runtime's config revision; zero while it has not been created.</summary>
    public long AutomationConfigRevision
    {
        get
        {
            lock (_gate)
            {
                return _automationRuntime?.ConfigRevision ?? 0;
            }
        }
    }

    public event Action? McpChanged;

    public ForgePreferencesSnapshot CurrentPreferences => Volatile.Read(ref _preferences);

    public LocText PluginUnavailable
    {
        get
        {
            lock (_gate)
            {
                return _pluginUnavailable;
            }
        }
    }

    public void UpdatePreferences(ForgePreferencesSnapshot preferences) =>
        Volatile.Write(ref _preferences, preferences ?? throw new ArgumentNullException(nameof(preferences)));

    /// <summary>
    /// Main-app startup: locate the CLR worker/plugin runtime, start the environment probe, start the automatic
    /// update pump, and bring up the configured MCP servers in the background. Expected service failures are
    /// recorded for the settings page rather than preventing the window from opening.
    /// </summary>
    public void StartAtAppStartup()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (HasInstalledPlugins())
        {
            EnsurePluginRuntime();
        }

        var config = LoadMcpConfigSafe(NormalizeWorkspace(_paths.WorkspaceDirectory));
        if (config.Servers.Count > 0)
        {
            McpServerManager? manager;
            lock (_gate)
            {
                manager = _mcpManager ?? CreateMcpManagerLocked(config, NormalizeWorkspace(_paths.WorkspaceDirectory));
            }

            StartMcpServersInBackground(manager);
        }
    }

    /// <summary>
    /// The automation scheduler is app-lifetime: closing the settings window must not stop scheduled automations or
    /// their reminders, the same ownership the composition root gives its automation engine. The workbench starts it
    /// once its initial session list is loaded, so catch-up and resumed runs can find the live session views.
    /// </summary>
    public void StartAutomationScheduler()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var automation = EnsureAutomationRuntime();
        _ = StartAutomationSchedulerSafeAsync(automation);
    }

    /// <summary>
    /// The one automation runtime of this app: the workbench starts it at startup, the settings window edits its
    /// definitions and runs them through the same instance.
    /// </summary>
    public ForgeAutomationRuntime EnsureAutomationRuntime()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _automationRuntime ??= new ForgeAutomationRuntime(
                _paths.UserDataDirectory,
                _paths.SettingsPath,
                _paths.WorkspaceDirectory,
                ForgeNotificationCenter.Current);
        }
    }

    /// <summary>Stops the app-lifetime automation scheduler before the backend's stores are torn down.</summary>
    internal void DisposeAutomationRuntime()
    {
        ForgeAutomationRuntime? automation;
        lock (_gate)
        {
            automation = _automationRuntime;
            _automationRuntime = null;
        }

        if (automation is null)
        {
            return;
        }

        try
        {
            Task.Run(async () => await automation.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("automation", "disposing the shared automation runtime failed: " + ex.Message, ex);
        }
    }

    private static async Task StartAutomationSchedulerSafeAsync(ForgeAutomationRuntime runtime)
    {
        try
        {
            await runtime.StartSchedulerAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("automation", "the automation scheduler could not start: " + exception.Message, exception);
        }
    }

    private bool HasInstalledPlugins()
    {
        if (string.IsNullOrWhiteSpace(_paths.UserDataDirectory))
        {
            return false;
        }

        var pluginsDir = Path.Combine(_paths.UserDataDirectory, "extension-host", "plugins");
        try
        {
            return Directory.Exists(pluginsDir) && Directory.EnumerateFileSystemEntries(pluginsDir).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static McpConfig LoadMcpConfigSafe(string? workspace)
    {
        try
        {
            return McpConfigLoader.Load(workspace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("mcp", "loading mcp.json at startup failed: " + ex.Message, ex);
            return McpConfig.Empty;
        }
    }

    private HttpClient GetOrCreateSharedHttpClientLocked()
    {
        if (_sharedHttp is not null)
        {
            return _sharedHttp;
        }

        _sharedHttp = new HttpClient(
            ForgeNetworkRuntime.Stack.CreateHandler(new NetworkHandlerOptions
            {
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            }),
            disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return _sharedHttp;
    }

    public PluginRuntimeService? EnsurePluginRuntime()
    {
        lock (_gate)
        {
            if (_pluginRuntimeInitialized)
            {
                return _pluginRuntime;
            }

            _pluginRuntimeInitialized = true;
            ExtensionRepositoryService.ClearInstallTempRoot();
            if (string.IsNullOrWhiteSpace(_paths.UserDataDirectory))
            {
                _pluginUnavailable = new LocText("extensions.settings.noHost");
                return null;
            }

            string? workerPath;
            try
            {
                workerPath = Forge.WorkerHost.WorkerHostOptions.Locate();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                _pluginUnavailable = new LocText("backend.runtime.clrWorkerMissing", [ex.Message]);
                return null;
            }

            if (workerPath is null)
            {
                _pluginUnavailable = new LocText("extensions.settings.noHost");
                return null;
            }

            try
            {
                var hostData = Path.Combine(_paths.UserDataDirectory, "extension-host");
                var compileWorkers = GetOrCreateCompileWorkersLocked(workerPath);
                _pluginRuntime = new PluginRuntimeService(new PluginRuntimeOptions
                {
                    PluginsDirectory = Path.Combine(hostData, "plugins"),
                    DataDirectory = hostData,
                    WorkerExecutablePath = workerPath,
                    CompileWorkers = compileWorkers,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException or PluginRuntimeException)
            {
                _pluginUnavailable = new LocText("backend.runtime.clrWorkerMissing", [ex.Message]);
            }

            return _pluginRuntime;
        }
    }

    /// <summary>
    /// The one compile-mode worker pool of this app, shared by script compilation and plugin compilation. Null when the
    /// worker executable cannot be located; each supervisor then falls back to its own pool.
    /// </summary>
    public Forge.WorkerHost.CompileWorkerPool? GetOrCreateCompileWorkers(string? executablePath = null)
    {
        lock (_gate)
        {
            return GetOrCreateCompileWorkersLocked(executablePath);
        }
    }

    private Forge.WorkerHost.CompileWorkerPool? GetOrCreateCompileWorkersLocked(string? executablePath)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(_paths.UserDataDirectory))
        {
            return null;
        }

        if (_compileWorkers is not null)
        {
            return _compileWorkers;
        }

        try
        {
            var path = string.IsNullOrWhiteSpace(executablePath)
                ? Forge.WorkerHost.WorkerHostOptions.Locate()
                : executablePath;
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            _compileWorkers = new Forge.WorkerHost.CompileWorkerPool(
                path,
                Path.Combine(_paths.UserDataDirectory, "extension-host"));
            return _compileWorkers;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or System.Security.SecurityException or InvalidDataException)
        {
            ForgeLog.Warn("worker.compile", $"the shared compile worker pool is unavailable: {ex.Message}", ex);
            return null;
        }
    }

    public bool TryGetMcpManager(out McpServerManager manager)
    {
        lock (_gate)
        {
            if (_mcpManager is { } existing)
            {
                manager = existing;
                return true;
            }
        }

        manager = null!;
        return false;
    }

    public McpServerManager? EnsureMcpManager()
    {
        lock (_gate)
        {
            if (_mcpManager is not null)
            {
                return _mcpManager;
            }

            var workspace = NormalizeWorkspace(_paths.WorkspaceDirectory);
            var config = LoadMcpConfigSafe(workspace);
            return CreateMcpManagerLocked(config, workspace);
        }
    }

    public McpServerManager? GetOrCreateMcpManager(McpConfig config, string? workspaceDirectory)
    {
        lock (_gate)
        {
            if (_mcpManager is not null)
            {
                return _mcpManager;
            }

            return CreateMcpManagerLocked(config, NormalizeWorkspace(workspaceDirectory));
        }
    }

    public void StartMcpServersInBackground(McpServerManager? manager)
    {
        if (manager is null || manager.ServerNames.Count == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var token = _mcpLifetime.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await manager.StartAllAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("mcp", "starting MCP servers in the background failed: " + ex.Message, ex);
            }
        });
    }

    public PrerequisiteService EnsurePrerequisites()
    {
        lock (_gate)
        {
            if (_prerequisiteService is not null)
            {
                return _prerequisiteService;
            }

            var http = GetOrCreateSharedHttpClientLocked();
            var installer = new DependencyInstaller(http, _paths.UserDataDirectory);
            var service = PrerequisiteService.Start(
                _paths.UserDataDirectory,
                installer,
                http,
                () => UiUsesCjkGlyphs(CurrentPreferences.Language),
                () => CurrentPreferences.GitGhPath);
            _prerequisiteService = service;
            return service;
        }
    }

    public ForgeUpdateService EnsureUpdateService(bool startPump)
    {
        lock (_gate)
        {
            if (_updateService is null)
            {
                var version = ForgeSettingsStore.CurrentAppVersion();
                _updateService = new ForgeUpdateService(
                    _paths.UserDataDirectory,
                    version,
                    () => CurrentPreferences.UpdatesManifestUrl,
                    () => CurrentPreferences.UpdatesChannel,
                    () => CurrentPreferences.UpdatesCheckFrequency);
            }

            if (startPump)
            {
                _updateService.Start();
            }

            return _updateService;
        }
    }

    internal static IReadOnlyList<McpRoot> McpRootsFor(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return [];
        }

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
            var name = Path.GetFileName(full);
            return [new McpRoot(new Uri(full).AbsoluteUri, string.IsNullOrEmpty(name) ? null : name)];
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or NotSupportedException)
        {
            return [];
        }
    }

    private static string? NormalizeWorkspace(string? workspace) =>
        string.IsNullOrWhiteSpace(workspace) ? null : workspace;

    private static bool UiUsesCjkGlyphs(string language)
    {
        var normalized = (language ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.StartsWith("en", StringComparison.Ordinal) || normalized == "english")
        {
            return false;
        }

        if (normalized.StartsWith("zh", StringComparison.Ordinal) || normalized == "chinese")
        {
            return true;
        }

        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || CultureInfo.InstalledUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
    }

    private McpServerManager CreateMcpManagerLocked(McpConfig config, string? workspace)
    {
        var http = GetOrCreateSharedHttpClientLocked();
        var tokenStore = new ForgeMcpTokenStore(_paths.UserDataDirectory);
        var oauthUi = new ForgeMcpOAuthUi();
        var manager = new McpServerManager(config, () =>
        {
            var preferences = CurrentPreferences;
            return new McpServerManagerOptions
            {
                HttpClient = http,
                TokenStore = tokenStore,
                OAuthUi = oauthUi,
                DefaultWorkingDirectory = workspace,
                RequestTimeout = TimeSpan.FromSeconds(preferences.McpRequestTimeoutSeconds),
                InitialReconnectDelay = TimeSpan.FromSeconds(preferences.McpReconnectInitialDelaySeconds),
                StderrCapacityChars = McpServerManagerOptions.StderrCapacityForLines(preferences.McpStderrTailLines),
                Roots = McpRootsFor(workspace),
            };
        });
        manager.StateChanged += state =>
        {
            McpChanged?.Invoke();
            if (state is { Enabled: true, Status: McpServerStatus.Failed })
            {
                var detail = state.NeedsSignIn
                    ? Loc.Instance["settings.mcp.row.needsSignIn"]
                    : state.LastError ?? string.Empty;
                ForgeNotificationCenter.Current.Notify(
                    ForgeNotificationLevel.Warning,
                    new LocText("notifications.title.mcpFailed"),
                    LocText.Literal(state.Name + " · " + detail),
                    "mcp:" + state.Name);
            }
        };
        manager.ToolsChanged += () => McpChanged?.Invoke();
        _mcpManager = manager;
        McpChanged?.Invoke();
        return manager;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        McpServerManager? manager;
        HttpClient? sharedHttp;
        PluginRuntimeService? plugins;
        Forge.WorkerHost.CompileWorkerPool? compileWorkers;
        PrerequisiteService? prerequisites;
        ForgeUpdateService? updates;
        lock (_gate)
        {
            manager = _mcpManager;
            sharedHttp = _sharedHttp;
            plugins = _pluginRuntime;
            compileWorkers = _compileWorkers;
            prerequisites = _prerequisiteService;
            updates = _updateService;
            _mcpManager = null;
            _sharedHttp = null;
            _pluginRuntime = null;
            _compileWorkers = null;
            _prerequisiteService = null;
            _updateService = null;
        }

        _mcpLifetime.Cancel();
        DisposeAutomationRuntime();
        if (manager is not null)
        {
            try
            {
                Task.Run(async () => await manager.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("mcp", "disposing the shared MCP manager failed: " + ex.Message, ex);
            }
        }

        _mcpLifetime.Dispose();
        if (plugins is not null)
        {
            try
            {
                Task.Run(async () => await plugins.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("extensions", "disposing the shared plugin runtime failed: " + ex.Message, ex);
            }
        }

        if (compileWorkers is not null)
        {
            try
            {
                Task.Run(async () => await compileWorkers.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ForgeLog.Warn("worker.compile", "disposing the shared compile worker pool failed: " + ex.Message, ex);
            }
        }

        prerequisites?.Dispose();
        updates?.Dispose();
        sharedHttp?.Dispose();
    }
}
