using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Forge.Acp.Registry;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Providers;
using Forge.Core.Providers;
using ZLogger;

namespace Forge.App.Settings;

/// <summary>
/// The ACP catalog dialog (forge-app-settings R6/R7/R9): the registry's agents with install/update and progress, a
/// hand-filled command form, and 「测试/刷新模型」 for every ACP provider already connected. It owns its controls directly -
/// the catalog is a list of actions, not a bound form - and every action goes through <see cref="ProviderServices"/> so
/// the same installer, probe and save path the settings page uses runs here.
/// </summary>
internal sealed class AcpCatalogWindow : Window, IDisposable
{
    private readonly ProvidersSettingsViewModel page;
    private readonly StackPanel registryRows = new() { Spacing = 6 };
    private readonly StackPanel providerRows = new() { Spacing = 6 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Height = 6, IsVisible = false };
    private readonly TextBlock progressStage = new() { Classes = { "caption" }, IsVisible = false };
    private readonly TextBox name = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderName };
    private readonly TextBox command = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderCommand };
    private readonly TextBox arguments = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderArguments };
    private readonly TextBox environment = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderEnvironment, AcceptsReturn = true, Height = 60 };
    private readonly TextBox dataDirectory = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderDataDir };
    private readonly CancellationTokenSource closed = new();
    private IReadOnlyList<AcpRegistryEntry> entries = [];
    private bool disposed;

    public AcpCatalogWindow(ProvidersSettingsViewModel page)
    {
        ArgumentNullException.ThrowIfNull(page);
        this.page = page;
        Title = ProviderStrings.ProvidersAcpTitle;
        Width = 720;
        Height = 640;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(16) };
        stack.Children.Add(Header(ProviderStrings.ProvidersAcpTitle));
        stack.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = ProviderStrings.ProvidersAcpIntro,
            Classes = { "caption" },
        });
        stack.Children.Add(registryRows);
        stack.Children.Add(Header(ProviderStrings.ProvidersAcpAddByCommand));
        stack.Children.Add(name);
        stack.Children.Add(command);
        stack.Children.Add(arguments);
        stack.Children.Add(environment);
        stack.Children.Add(dataDirectory);
        var manualButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        manualButtons.Children.Add(ActionButton(ProviderStrings.ProvidersAcpAddProvider, AddManualAsync, primary: true));
        stack.Children.Add(manualButtons);
        stack.Children.Add(Header(ProviderStrings.ProvidersAcpConnected));
        stack.Children.Add(providerRows);
        stack.Children.Add(progress);
        stack.Children.Add(progressStage);
        stack.Children.Add(status);
        var close = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var closeButton = new Button { Content = ProviderStrings.ProvidersAcpClose };
        closeButton.Click += (_, _) => Close();
        close.Children.Add(closeButton);
        stack.Children.Add(close);

        Content = new ScrollViewer { Content = stack };
        Opened += async (_, _) => await RefreshAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    /// <summary>Cancels whatever the dialog started (registry read, install, probe, icon fetch): nothing outlives the window.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        closed.Cancel();
        closed.Dispose();
        GC.SuppressFinalize(this);
    }

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static Button ActionButton(string text, Func<Task> action, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary)
        {
            button.Classes.Add("primary");
        }

        button.Click += async (_, _) => await action();
        return button;
    }

    private void Show(string message) => Dispatcher.UIThread.Post(() => status.Text = message);

    /// <summary>Shows or hides the install progress: a stage sentence and, while the total is known, a percentage bar.</summary>
    private void ShowProgress(string? stage, double? percent) => Dispatcher.UIThread.Post(() =>
    {
        progress.IsVisible = stage is not null;
        progressStage.IsVisible = stage is not null;
        progressStage.Text = stage ?? string.Empty;
        progress.IsIndeterminate = percent is null;
        if (percent is { } value)
        {
            progress.Value = Math.Clamp(value, 0, 100);
        }
    });

    private async Task RefreshAsync()
    {
        var ct = closed.Token;
        try
        {
            var index = await page.Services.LoadAcpRegistryAsync(null, ct);
            entries = index.Entries;
            Show(index.Stale
                ? ProviderStrings.ProvidersAcpRegistryStale(index.ReadAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture))
                : ProviderStrings.ProvidersAcpRegistry(
                    TextFormat.Number(entries.Count),
                    index.ReadAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            entries = [];
            Show(ProviderStrings.ProvidersAcpRegistryFailed(exception.Message));
        }

        registryRows.Children.Clear();
        if (entries.Count == 0)
        {
            registryRows.Children.Add(new TextBlock { Text = ProviderStrings.ProvidersAcpEmpty, Classes = { "caption" } });
        }

        foreach (var entry in entries)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
            var installedOf = page.Services.AcpInstaller.InstalledOf(entry.Id, AcpRegistryDocument.PlatformOf());
            var state = installedOf is null
                ? ProviderStrings.ProvidersAcpNotInstalled
                : string.Equals(installedOf.Version, entry.Version, StringComparison.Ordinal)
                    ? ProviderStrings.ProvidersAcpInstalled(installedOf.Version)
                    : ProviderStrings.ProvidersAcpUpdateAvailable(installedOf.Version, entry.Version);
            var icon = new Image { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(icon);
            if (!string.IsNullOrWhiteSpace(entry.IconUrl))
            {
                _ = LoadIconAsync(icon, entry, ct);
            }

            var label = new StackPanel { Spacing = 2 };
            label.Children.Add(new TextBlock { Text = $"{entry.Name} · {entry.Version}" });
            label.Children.Add(new TextBlock { Text = $"{entry.Description} [{state}]", TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var install = ActionButton(installedOf is null ? ProviderStrings.ProvidersAcpInstall : ProviderStrings.ProvidersAcpUpdate, () => InstallAsync(entry), primary: installedOf is null);
            Grid.SetColumn(install, 2);
            row.Children.Add(install);
            registryRows.Children.Add(row);
        }

        providerRows.Children.Clear();
        var connected = page.Services.Catalog.Providers.Where(static provider => provider.Protocol == ProviderProtocol.Acp).ToList();
        if (connected.Count == 0)
        {
            providerRows.Children.Add(new TextBlock { Text = ProviderStrings.ProvidersAcpConnectedEmpty, Classes = { "caption" } });
        }

        foreach (var provider in connected)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            var models = provider.Models.Count == 0
                ? ProviderStrings.ProvidersAcpUnprobed
                : ProviderStrings.ProvidersAcpModels(TextFormat.Number(provider.Models.Count));
            row.Children.Add(new TextBlock
            {
                Text = ProviderStrings.ProvidersAcpProviderLine(provider.DisplayName, provider.Id, models, provider.Status.Detail.Resolve()),
                TextWrapping = TextWrapping.Wrap,
            });
            var test = ActionButton(ProviderStrings.ProvidersAcpTestRefresh, () => ProbeAsync(provider));
            Grid.SetColumn(test, 1);
            row.Children.Add(test);
            var remove = ActionButton(ProviderStrings.ProvidersAcpRemove, () => RemoveAsync(provider));
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
            providerRows.Children.Add(row);
        }
    }

    /// <summary>Fetches one registry icon through the installer's bounded cache and shows it; a failed or unreadable icon is only logged.</summary>
    private async Task LoadIconAsync(Image icon, AcpRegistryEntry entry, CancellationToken ct)
    {
        try
        {
            var path = await page.Services.AcpInstaller.FetchIconAsync(entry.Id, entry.IconUrl, ct).ConfigureAwait(true);
            if (path is null)
            {
                return;
            }

            await using var stream = File.OpenRead(path);
            var bitmap = new Bitmap(stream);
            if (ct.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }

            icon.Source = bitmap;
            icon.Unloaded += (_, _) => bitmap.Dispose();
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while its icon was loading; nothing to show.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            AppLogs.Providers.ZLogWarning($"ACP icon for {entry.Id} could not be shown: {exception.Message}");
        }
    }

    private async Task InstallAsync(AcpRegistryEntry entry)
    {
        try
        {
            Show(ProviderStrings.ProvidersAcpInstalling(entry.Name, entry.Version));
            var provider = await page.Services.InstallAcpAgentAsync(
                entry,
                progress: update => ShowProgress(StageText(update.Stage), update.Total is > 0 ? 100.0 * update.Bytes / update.Total.Value : null));
            await RefreshAsync();
            if (provider is { } connected)
            {
                Show(ProviderStrings.ProvidersAcpInstalledProbing(entry.Name, entry.Version));
                await ProbeAsync(connected);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Show(ProviderStrings.ProvidersAcpFailure(entry.Name, exception.Message));
            await RefreshAsync();
        }
        finally
        {
            ShowProgress(null, null);
        }
    }

    private static string StageText(string stage) => stage switch
    {
        "download" => ProviderStrings.ProvidersAcpStageDownload,
        "extract" => ProviderStrings.ProvidersAcpStageExtract,
        _ => ProviderStrings.ProvidersAcpStageInstall,
    };

    private async Task AddManualAsync()
    {
        var commandText = (command.Text ?? string.Empty).Trim();
        if (commandText.Length == 0)
        {
            Show(ProviderStrings.ProvidersAcpCommandRequired);
            return;
        }

        try
        {
            var definition = AcpDefinitions.New(page.Services.Catalog.Providers, name.Text ?? commandText, commandText)
                with
                {
                    Acp = new Forge.Abstractions.AcpProviderConfig(
                        commandText,
                        AcpDefinitions.ParseArguments(arguments.Text ?? string.Empty),
                        AcpDefinitions.ParseEnvironment(environment.Text ?? string.Empty),
                        string.IsNullOrWhiteSpace(dataDirectory.Text) ? null : dataDirectory.Text!.Trim(),
                        null,
                        null),
                };
            await page.SaveAsync(definition);
            await RefreshAsync();
            if (page.Services.Catalog.Find(definition.Id) is { } connected)
            {
                Show(ProviderStrings.ProvidersAcpSavedProbing);
                await ProbeAsync(connected);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Show(ProviderStrings.ProvidersAcpSaveFailed(exception.Message));
        }
    }

    private async Task RemoveAsync(ConnectedProvider provider)
    {
        await page.SaveAsync(edited: null, removedId: provider.Id);
        await RefreshAsync();
    }

    private async Task ProbeAsync(ConnectedProvider provider)
    {
        try
        {
            var result = await page.Services.ProbeAcpProviderAsync(provider, closed.Token);
            await RefreshAsync();
            if (result.Ok)
            {
                Show(ProviderStrings.ProvidersAcpProbed(provider.DisplayName, TextFormat.Number(result.Models.Count)));
                return;
            }

            var hint = result.LoginRequired ? " " + ProviderStrings.ProvidersAcpLoginHint : string.Empty;
            Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, result.Error) + hint);
        }
        catch (OperationCanceledException)
        {
            // The dialog closed during the probe; the agent channel is disposed with it.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, exception.Message));
        }
    }
}
