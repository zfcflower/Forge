using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.IO;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App;

/// <summary>
/// Application entry: builds the composition root, hands the graph to the root view model and owns the shutdown order.
/// The window closes first, then the graph is torn down asynchronously (worker child processes are killed and waited
/// for), and only then does the desktop lifetime shut down.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "App is the process-lifetime Avalonia Application object; neither Avalonia nor this app ever disposes an Application. The instance lock it owns is released by ShutdownAsync's own finally (and by process death when the graceful shutdown never runs), so an IDisposable here would have no caller and add nothing to that path.")]
public partial class App : Application
{
    private AppComposition? composition;

    /// <summary>The single-instance lock on the data root (6.4), held for the life of the process and released last.</summary>
    private IDisposable? instanceLock;
    private MainWindowViewModel? viewModel;
    private LocalApiServer? localApi;
    private bool shutdownFinished;

    public override void Initialize()
    {
        Views.ToolTipText.Install();
        Views.TrimmedTextToolTip.Install();
        Views.NumberField.Install();
        Views.ToolTipPlacement.Install();
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // One Forge per data root, decided before forge.db is opened: a second instance would race the first on
            // the database and on every workspace. No hand-over to the running instance and no IPC (section 9).
            var dataRoot = AppPaths.Create().UserDataDirectory;
            instanceLock = SingleInstanceLock.TryAcquire(dataRoot);
            if (instanceLock is null)
            {
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = AlreadyRunningWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            composition = AppComposition.Create();
            viewModel = new MainWindowViewModel(composition) { ShowProviderPromptOnStartup = true };
            var window = new MainWindow { DataContext = viewModel };
            viewModel.SettingsOwner = () => window;
            StartLocalApi();
            // The system's own opener, for what FORGE cannot render (an attachment's PDF, audio or video): a leaf of the
            // transcript has no window to reach a TopLevel from, so the shell installs the one entry that has one.
            SystemFileOpener.Handler = path => _ = LinkLauncher.OpenWithSystemAsync(window, path);
            desktop.MainWindow = window;
            // Wave W10c: the install confirmation is written once the main window is actually up — that is the proof the
            // applier's watchdog is waiting for — and a finished swap's backup is cleaned at the same point.
            window.Opened += OnMainWindowOpened;
            window.Deactivated += OnMainWindowDeactivated;
            desktop.ShutdownRequested += OnShutdownRequested;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void StartLocalApi()
    {
        if (viewModel is null)
        {
            return;
        }

        var port = 0;
        var configured = Environment.GetEnvironmentVariable(LocalApiServer.PortVariable);
        if (!string.IsNullOrWhiteSpace(configured)
            && (!int.TryParse(configured, out port) || port is < 0 or > 65535))
        {
            AppLogs.Shell.ZLogWarning($"local API ignored invalid {LocalApiServer.PortVariable}='{configured}'");
            port = 0;
        }

        var dataRoot = AppPaths.Create().UserDataDirectory;
        string token;
        try
        {
            token = LocalApiToken.LoadOrCreate(dataRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AppLogs.Shell.ZLogWarning($"local API not started: token file could not be prepared: {exception.Message}");
            return;
        }

        LocalApiServer? server = null;
        try
        {
            var options = LocalApiServerOptions.FromEnvironment(port, dataRoot);
            server = new LocalApiServer(viewModel, token, options);
            server.Start();
            localApi = server;
            var tls = server.TlsFingerprint is { } fingerprint ? $"; tls sha256: {fingerprint}" : string.Empty;
            AppLogs.Shell.ZLogInformation(
                $"local API listening on {server.BaseUri}{tls}; bearer token file: {LocalApiToken.PathFor(dataRoot)}");
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            server?.Dispose();
            AppLogs.Shell.ZLogWarning($"local API not started: {exception.Message}");
        }
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (shutdownFinished)
        {
            return;
        }

        e.Cancel = true;
        _ = ShutdownAsync(sender as IClassicDesktopStyleApplicationLifetime);
    }

    /// <summary>
    /// Wave W10c's app side, once per start: confirm the update this process was started for, then clean up the backups of
    /// earlier ones. It runs on the thread pool — removing the previous version's directory is file work the window must not
    /// wait for — and the confirmation itself is one small file, so the applier's 60 second window is never at risk.
    /// </summary>
    private static void OnMainWindowOpened(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.Opened -= OnMainWindowOpened;
        }

        var dataRoot = AppPaths.Create().UserDataDirectory;
        var args = Environment.GetCommandLineArgs();
        HeapReadout.Row("startup");
        _ = Task.Run(() => UpdateApplyStartup.RunAfterMainWindowShown(dataRoot, args));
    }

    /// <summary>
    /// The user switched away: the one moment a stop-the-world pause costs nothing. The row is what tells a real session
    /// whether this is where the heap should be settled (a compaction's threshold is read off these rows).
    /// </summary>
    private void OnMainWindowDeactivated(object? sender, EventArgs e)
    {
        viewModel?.RelieveMemoryOnDeactivation();
        HeapReadout.Row("window-deactivated");
        HeapSettle.OnQuietMoment("window-deactivated");
    }

    private async Task ShutdownAsync(IClassicDesktopStyleApplicationLifetime? lifetime)
    {
        shutdownFinished = true;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;

        try
        {
            localApi?.Dispose();
            localApi = null;
            viewModel?.Dispose();
            HeapReadout.Row("shutdown");
            if (composition is not null)
            {
                await composition.DisposeAsync().ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            AppLogs.Shell.ZLogError(exception, $"shutdown failed");
        }
        finally
        {
            instanceLock?.Dispose();
            instanceLock = null;
            Dispatcher.UIThread.Post(() => lifetime?.Shutdown());
        }
    }

    /// <summary>The whole UI of a second instance: one line and an OK button; closing it ends the process.</summary>
    private static Window AlreadyRunningWindow()
    {
        var ok = DialogFrame.Action(ShellStrings.DialogOk);

        // There is nothing to cancel: the close box ends the notice exactly like the button does.
        ok.IsCancel = true;
        var window = DialogFrame.Create(
            LifecycleStrings.LifecycleAlreadyRunningTitle,
            460,
            new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = LifecycleStrings.LifecycleAlreadyRunningMessage, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                },
            },
            DialogFrame.Row(ok),
            WindowStartupLocation.CenterScreen);
        ok.Click += (_, _) => window.Close();
        return window;
    }

    /// <summary>
    /// Nothing can be awaited from <see cref="AppDomain.ProcessExit"/>; this is the bounded fallback that keeps a worker
    /// child from outliving the window when the process is torn down without a shutdown request.
    /// </summary>
    private void OnProcessExit(object? sender, EventArgs e) => composition?.Abort();
}
