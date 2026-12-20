using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Providers;
using Forge.Core.Providers;
using ZLogger;

namespace Forge.App.Settings;

/// <summary>
/// The ACP catalog dialog: the registry's agents with install/update and progress, a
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
    private readonly TextBox search = new() { PlaceholderText = ProviderStrings.ProvidersAcpSearchPlaceholder };
    private readonly TextBox name = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderName };
    private readonly TextBox command = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderCommand };
    private readonly TextBox arguments = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderArguments };
    private readonly TextBox environment = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderEnvironment, AcceptsReturn = true, Height = 60 };
    private readonly TextBox dataDirectory = new() { PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderDataDir };
    private readonly Button updateAll = new() { Content = ProviderStrings.ProvidersAcpUpdateAll, IsVisible = false };
    private readonly CancellationTokenSource closed = new();
    private readonly Dictionary<string, AcpProbeResult> signInStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpLocalCommand?> localCommands = new(StringComparer.Ordinal);
    private readonly HashSet<string> confirmingUnverified = new(StringComparer.Ordinal);
    private IReadOnlyList<AcpRegistryEntry> entries = [];
    private IReadOnlyList<AcpInstalledAgent> installedAgents = [];
    private bool actionBusy;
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
        stack.Children.Add(search);
        search.TextChanged += (_, _) => RenderRegistryRows();
        stack.Children.Add(registryRows);

        var manual = new Expander
        {
            Header = ProviderStrings.ProvidersAcpAddByCommand,
            IsExpanded = false,
        };
        var manualStack = new StackPanel { Spacing = 8 };
        manualStack.Children.Add(name);
        manualStack.Children.Add(command);
        manualStack.Children.Add(arguments);
        manualStack.Children.Add(environment);
        manualStack.Children.Add(dataDirectory);
        var manualButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        manualButtons.Children.Add(ActionButton(ProviderStrings.ProvidersAcpAddProvider, AddManualAsync, primary: true));
        manualStack.Children.Add(manualButtons);
        manual.Content = manualStack;
        stack.Children.Add(manual);

        var connectedHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        connectedHeader.Children.Add(Header(ProviderStrings.ProvidersAcpConnected));
        updateAll.Click += async (_, _) => await UpdateAllAsync();
        Grid.SetColumn(updateAll, 1);
        connectedHeader.Children.Add(updateAll);
        stack.Children.Add(connectedHeader);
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
        // The token source stays undisposed: an in-flight install, probe or icon read may still hold its token after
        // the window closes, and disposing it here would turn that cancellation into ObjectDisposedException.
        closed.Cancel();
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

    private bool TryBeginAction()
    {
        if (disposed || actionBusy)
        {
            return false;
        }

        actionBusy = true;
        return true;
    }

    private void EndAction() => actionBusy = false;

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
        if (disposed)
        {
            return;
        }

        confirmingUnverified.Clear();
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

        if (disposed)
        {
            return;
        }

        installedAgents = page.Services.AcpInstaller.Installed();
        localCommands.Clear();
        foreach (var entry in entries)
        {
            localCommands[entry.Id] = AcpLocalCommands.Detect(entry);
        }

        RenderRegistryRows();

        providerRows.Children.Clear();
        var connected = page.Services.Catalog.Providers.Where(static provider => provider.Protocol == ProviderProtocol.Acp).ToList();
        var connectedIds = connected.Select(static provider => provider.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in signInStates.Keys.Where(id => !connectedIds.Contains(id)).ToList())
        {
            signInStates.Remove(stale);
        }

        if (connected.Count == 0)
        {
            providerRows.Children.Add(new TextBlock { Text = ProviderStrings.ProvidersAcpConnectedEmpty, Classes = { "caption" } });
        }

        foreach (var provider in connected)
        {
            var providerBlock = new StackPanel { Spacing = 4 };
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
            providerBlock.Children.Add(row);
            if (signInStates.TryGetValue(provider.Id, out var probe) && probe.LoginRequired && probe.AuthMethods.Count > 0)
            {
                var methods = new StackPanel { Spacing = 6, Margin = new Thickness(16, 0, 0, 0) };
                foreach (var method in probe.AuthMethods)
                {
                    methods.Children.Add(AuthMethodView(provider, method));
                }

                providerBlock.Children.Add(methods);
            }

            providerRows.Children.Add(providerBlock);
        }

        updateAll.IsVisible = HasOutdatedProviders();
    }

    private void RenderRegistryRows()
    {
        confirmingUnverified.Clear();
        registryRows.Children.Clear();
        if (entries.Count == 0)
        {
            registryRows.Children.Add(new TextBlock { Text = ProviderStrings.ProvidersAcpEmpty, Classes = { "caption" } });
            return;
        }

        var query = (search.Text ?? string.Empty).Trim();
        var filtered = query.Length == 0 ? entries : [.. entries.Where(entry => MatchesSearch(entry, query))];
        if (filtered.Count == 0)
        {
            registryRows.Children.Add(new TextBlock { Text = ProviderStrings.ProvidersAcpNoMatches, Classes = { "caption" } });
            return;
        }

        foreach (var entry in filtered)
        {
            registryRows.Children.Add(BuildRegistryRow(entry));
        }
    }

    private static bool MatchesSearch(AcpRegistryEntry entry, string query)
    {
        var haystack = $"{entry.Name}\n{entry.Id}\n{entry.Description}";
        foreach (var token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private Control BuildRegistryRow(AcpRegistryEntry entry)
    {
        var state = RegistryStateOf(entry);
        var local = state.Connected ? null : localCommands.GetValueOrDefault(entry.Id);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        var icon = new Image { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        if (!string.IsNullOrWhiteSpace(entry.IconUrl))
        {
            _ = LoadIconAsync(icon, entry, closed.Token);
        }

        var installedVersion = state.InstalledVersion ?? ProviderStrings.ProvidersAcpVersionUnknown;
        var stateText = !state.Connected
            ? ProviderStrings.ProvidersAcpNotInstalled
            : state.UpdateAvailable
                ? ProviderStrings.ProvidersAcpUpdateAvailable(installedVersion, entry.Version)
                : ProviderStrings.ProvidersAcpInstalled(installedVersion);
        var label = new StackPanel { Spacing = 2 };
        label.Children.Add(new TextBlock { Text = $"{entry.Name} · {entry.Version}" });
        label.Children.Add(new TextBlock { Text = $"{entry.Description} [{stateText}]", TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
        label.Children.Add(new TextBlock { Text = DistributionCaption(entry), TextWrapping = TextWrapping.Wrap, Classes = { "caption" } });
        if (local is not null)
        {
            label.Children.Add(new TextBlock
            {
                Text = ProviderStrings.ProvidersAcpDetected(local.Command),
                TextWrapping = TextWrapping.Wrap,
                Classes = { "caption" },
            });
        }

        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (!state.Connected)
        {
            var install = new Button { Content = ProviderStrings.ProvidersAcpInstall };
            install.Classes.Add("primary");
            install.Click += async (_, _) => await InstallFromButtonAsync(entry, install);
            actions.Children.Add(install);
        }
        else
        {
            if (state.UpdateAvailable)
            {
                var update = new Button { Content = ProviderStrings.ProvidersAcpUpdate };
                update.Classes.Add("primary");
                update.Click += async (_, _) => await InstallFromButtonAsync(entry, update);
                actions.Children.Add(update);
            }

            var addAnother = new Button { Content = ProviderStrings.ProvidersAcpAddAnother };
            addAnother.Click += async (_, _) => await AddAnotherFromButtonAsync(entry, addAnother);
            actions.Children.Add(addAnother);
        }

        if (local is not null)
        {
            actions.Children.Add(ActionButton(ProviderStrings.ProvidersAcpUseLocal, () => UseLocalAsync(entry, local)));
        }

        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);
        return row;
    }

    private RegistryState RegistryStateOf(AcpRegistryEntry entry)
    {
        var instances = page.Services.Catalog.Providers
            .Where(provider => provider.Protocol == ProviderProtocol.Acp
                && string.Equals(provider.Definition.Acp?.AgentId, entry.Id, StringComparison.Ordinal))
            .ToList();
        var platform = AcpRegistryDocument.PlatformOf();
        var marker = installedAgents
            .Where(agent => string.Equals(agent.Id, entry.Id, StringComparison.Ordinal)
                && string.Equals(agent.Platform, platform, StringComparison.Ordinal))
            .OrderByDescending(static agent => agent.Marker.InstalledAt)
            .FirstOrDefault();
        string? newest = null;
        foreach (var version in instances.Select(provider => provider.Definition.Acp?.AgentVersion).Append(marker?.Version))
        {
            if (!string.IsNullOrWhiteSpace(version) && (newest is null || AcpRegistryDocument.IsNewerVersion(version, newest)))
            {
                newest = version;
            }
        }

        var connected = instances.Count > 0 || marker is not null;
        return new RegistryState(
            connected,
            newest,
            connected && AcpRegistryDocument.IsNewerVersion(entry.Version, newest));
    }

    private static string DistributionCaption(AcpRegistryEntry entry)
    {
        var distribution = entry.Distribution;
        var runnerAvailable = distribution.Runner is { } runner && AcpInstaller.LocateOnPath(runner.Command) is not null;
        if (distribution.Binary is { IsVerified: true } verified)
        {
            if (AcpInstaller.SupportsPayloadUrl(verified.Url))
            {
                return ProviderStrings.ProvidersAcpDistBinary;
            }

            return runnerAvailable
                ? RunnerKindText(distribution.Runner!.Kind)
                : ProviderStrings.ProvidersAcpDistBinary + " · " + ProviderStrings.ProvidersAcpDistUnsupported;
        }

        if (distribution.Binary is not null)
        {
            if (runnerAvailable)
            {
                return RunnerKindText(distribution.Runner!.Kind);
            }

            var parts = new List<string>(3)
            {
                ProviderStrings.ProvidersAcpDistBinary,
                ProviderStrings.ProvidersAcpDistNoSha,
            };
            if (distribution.Runner is { } missing)
            {
                parts.Add(ProviderStrings.ProvidersAcpDistRunnerMissing(missing.Command));
            }

            return string.Join(" · ", parts);
        }

        if (distribution.Runner is { } runnerOnly)
        {
            return runnerAvailable
                ? RunnerKindText(runnerOnly.Kind)
                : RunnerKindText(runnerOnly.Kind) + " · " + ProviderStrings.ProvidersAcpDistRunnerMissing(runnerOnly.Command);
        }

        return ProviderStrings.ProvidersAcpDistNoTarget;
    }

    private static string RunnerKindText(AcpInstallKind kind) => kind switch
    {
        AcpInstallKind.Npx => ProviderStrings.ProvidersAcpDistNpx,
        AcpInstallKind.Uvx => ProviderStrings.ProvidersAcpDistUvx,
        AcpInstallKind.Binary => ProviderStrings.ProvidersAcpDistBinary,
        _ => ProviderStrings.ProvidersAcpDistNone,
    };

    private bool HasOutdatedProviders() => entries.Any(HasOutdatedInstance);

    private sealed record RegistryState(bool Connected, string? InstalledVersion, bool UpdateAvailable);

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
            if (ct.IsCancellationRequested || !icon.IsAttachedToVisualTree())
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

    private async Task InstallFromButtonAsync(AcpRegistryEntry entry, Button button)
    {
        if (disposed || actionBusy)
        {
            return;
        }

        var requiresConfirmation = AcpInstaller.RequiresUnverifiedConfirmation(entry);
        if (requiresConfirmation && confirmingUnverified.Add(entry.Id))
        {
            button.Content = ProviderStrings.ProvidersAcpConfirmUnverified;
            Show(ProviderStrings.ProvidersAcpConfirmUnverifiedHint(entry.Name));
            return;
        }

        confirmingUnverified.Remove(entry.Id);
        await InstallAsync(entry, allowUnverified: requiresConfirmation);
    }

    private async Task InstallAsync(AcpRegistryEntry entry, bool allowUnverified)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            Show(ProviderStrings.ProvidersAcpInstalling(entry.Name, entry.Version));
            var provider = await page.Services.InstallAcpAgentAsync(
                entry,
                allowUnverified,
                progress: update => ShowProgress(StageText(update.Stage), update.Total is > 0 ? 100.0 * update.Bytes / update.Total.Value : null),
                cancellationToken: closed.Token);
            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            if (provider is { } connected && !disposed)
            {
                Show(ProviderStrings.ProvidersAcpInstalledProbing(entry.Name, entry.Version));
                await ProbeCoreAsync(connected);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while the install was running.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            Show(ProviderStrings.ProvidersAcpFailure(entry.Name, exception.Message));
        }
        finally
        {
            ShowProgress(null, null);
            EndAction();
        }
    }

    private async Task AddAnotherFromButtonAsync(AcpRegistryEntry entry, Button button)
    {
        if (disposed || actionBusy)
        {
            return;
        }

        var key = entry.Id + ":add";
        var requiresConfirmation = AcpInstaller.RequiresUnverifiedConfirmation(entry);
        if (requiresConfirmation && confirmingUnverified.Add(key))
        {
            button.Content = ProviderStrings.ProvidersAcpConfirmUnverified;
            Show(ProviderStrings.ProvidersAcpConfirmUnverifiedHint(entry.Name));
            return;
        }

        confirmingUnverified.Remove(key);
        await AddAnotherAsync(entry, allowUnverified: requiresConfirmation);
    }

    private async Task AddAnotherAsync(AcpRegistryEntry entry, bool allowUnverified)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            Show(ProviderStrings.ProvidersAcpAddingAnother(entry.Name));
            var provider = await page.Services.AddAcpAgentAccountAsync(
                entry,
                allowUnverified,
                progress: update => ShowProgress(StageText(update.Stage), update.Total is > 0 ? 100.0 * update.Bytes / update.Total.Value : null),
                cancellationToken: closed.Token);
            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            if (provider is { } connected && !disposed)
            {
                Show(ProviderStrings.ProvidersAcpAddedAnotherProbing(entry.Name, entry.Version));
                await ProbeCoreAsync(connected);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while the account was being added.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            Show(ProviderStrings.ProvidersAcpFailure(entry.Name, exception.Message));
        }
        finally
        {
            ShowProgress(null, null);
            EndAction();
        }
    }

    private async Task UseLocalAsync(AcpRegistryEntry entry, AcpLocalCommand local)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            Show(ProviderStrings.ProvidersAcpUsingLocal(entry.Name));
            var provider = await page.Services.AddLocalAcpAgentAsync(entry, local, closed.Token);
            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            if (provider is { } connected && !disposed)
            {
                Show(ProviderStrings.ProvidersAcpInstalledProbing(entry.Name, entry.Version));
                await ProbeCoreAsync(connected);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while the local provider was being added.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            Show(ProviderStrings.ProvidersAcpFailure(entry.Name, exception.Message));
        }
        finally
        {
            ShowProgress(null, null);
            EndAction();
        }
    }

    private bool HasOutdatedInstance(AcpRegistryEntry entry) =>
        page.Services.Catalog.Providers.Any(provider =>
            provider.Protocol == ProviderProtocol.Acp
            && string.Equals(provider.Definition.Acp?.AgentId, entry.Id, StringComparison.Ordinal)
            && AcpRegistryDocument.IsNewerVersion(entry.Version, provider.Definition.Acp?.AgentVersion));

    private async Task UpdateAllAsync()
    {
        if (!TryBeginAction())
        {
            return;
        }

        var ct = closed.Token;
        try
        {
            var outdated = entries.Where(HasOutdatedInstance).ToList();
            if (outdated.Count == 0)
            {
                await RefreshAsync();
                return;
            }

            try
            {
                var updated = 0;
                var skipped = new List<string>();
                foreach (var entry in outdated)
                {
                    if (disposed)
                    {
                        return;
                    }

                    if (AcpInstaller.RequiresUnverifiedConfirmation(entry))
                    {
                        skipped.Add(entry.Name);
                        continue;
                    }

                    Show(ProviderStrings.ProvidersAcpUpdating(entry.Name, entry.Version));
                    await page.Services.InstallAcpAgentAsync(
                        entry,
                        allowUnverified: false,
                        progress: update => ShowProgress(StageText(update.Stage), update.Total is > 0 ? 100.0 * update.Bytes / update.Total.Value : null),
                        cancellationToken: ct);
                    updated++;
                }

                if (disposed)
                {
                    return;
                }

                await RefreshAsync();
                Show(skipped.Count > 0
                    ? ProviderStrings.ProvidersAcpUpdateAllSkipped(TextFormat.Number(updated), string.Join(", ", skipped))
                    : ProviderStrings.ProvidersAcpUpdateAllDone(TextFormat.Number(updated)));
            }
            catch (OperationCanceledException)
            {
                // The dialog closed during an update.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (disposed)
                {
                    return;
                }

                await RefreshAsync();
                Show(ProviderStrings.ProvidersAcpUpdateAllFailed(exception.Message));
            }
            finally
            {
                ShowProgress(null, null);
            }
        }
        finally
        {
            EndAction();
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
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            var commandText = (command.Text ?? string.Empty).Trim();
            if (commandText.Length == 0)
            {
                Show(ProviderStrings.ProvidersAcpCommandRequired);
                return;
            }

            var executable = AcpInstaller.LocateOnPath(commandText) ?? commandText;
            var displayName = string.IsNullOrWhiteSpace(name.Text) ? commandText : name.Text;
            var definition = AcpDefinitions.New(page.Services.Catalog.Providers, displayName)
                with
                {
                    Acp = new Forge.Abstractions.AcpProviderConfig(
                        executable,
                        AcpDefinitions.ParseArguments(arguments.Text ?? string.Empty),
                        AcpDefinitions.ParseEnvironment(environment.Text ?? string.Empty),
                        string.IsNullOrWhiteSpace(dataDirectory.Text) ? null : dataDirectory.Text!.Trim(),
                        null,
                        null),
                };
            if (!await page.SaveAsync(definition, cancellationToken: closed.Token))
            {
                if (!disposed)
                {
                    Show(ProviderStrings.ProvidersAcpSaveFailed(page.Problem ?? ProviderStrings.ProvidersStoreSaveFailedText().Resolve()));
                }

                return;
            }

            if (disposed)
            {
                return;
            }

            await RefreshAsync();
            if (page.Services.Catalog.Find(definition.Id) is { } connected && !disposed)
            {
                Show(ProviderStrings.ProvidersAcpSavedProbing);
                await ProbeCoreAsync(connected);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while the provider was being saved.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!disposed)
            {
                Show(ProviderStrings.ProvidersAcpSaveFailed(exception.Message));
            }
        }
        finally
        {
            EndAction();
        }
    }

    private async Task RemoveAsync(ConnectedProvider provider)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            if (!await page.SaveAsync(edited: null, removedId: provider.Id, cancellationToken: closed.Token))
            {
                if (!disposed)
                {
                    Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, page.Problem ?? ProviderStrings.ProvidersStoreSaveFailedText().Resolve()));
                }

                return;
            }

            await RefreshAsync();
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while the provider was being removed.
        }
        finally
        {
            EndAction();
        }
    }

    private async Task ProbeAsync(ConnectedProvider provider)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            await ProbeCoreAsync(provider);
        }
        finally
        {
            EndAction();
        }
    }

    private async Task ProbeCoreAsync(ConnectedProvider provider)
    {
        if (disposed)
        {
            return;
        }

        try
        {
            var result = await page.Services.ProbeAcpProviderAsync(provider, closed.Token);
            if (disposed)
            {
                return;
            }

            if (result.LoginRequired && result.AuthMethods.Count > 0)
            {
                signInStates[provider.Id] = result;
            }
            else
            {
                signInStates.Remove(provider.Id);
            }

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
            if (disposed)
            {
                return;
            }

            signInStates.Remove(provider.Id);
            await RefreshAsync();
            Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, exception.Message));
        }
    }

    private async Task ProbeProviderAsync(string providerId)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            if (page.Services.Catalog.Find(providerId) is { } current)
            {
                await ProbeCoreAsync(current);
            }
        }
        finally
        {
            EndAction();
        }
    }

    private Control AuthMethodView(ConnectedProvider provider, AcpAuthMethod method) => method.Kind switch
    {
        AcpAuthMethodKind.Agent => AgentAuthView(provider, method),
        AcpAuthMethodKind.Terminal => TerminalAuthView(provider, method),
        _ => EnvironmentAuthView(provider, method),
    };

    private Control AgentAuthView(ConnectedProvider provider, AcpAuthMethod method)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(MethodDescription(method));
        stack.Children.Add(ActionButton(ProviderStrings.ProvidersAcpSignIn, () => SignInAsync(provider, method)));
        return stack;
    }

    private Control TerminalAuthView(ConnectedProvider provider, AcpAuthMethod method)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(MethodDescription(method));
        stack.Children.Add(ActionButton(ProviderStrings.ProvidersAcpRunInTerminal, () => RunTerminalAsync(provider, method)));
        return stack;
    }

    private Control EnvironmentAuthView(ConnectedProvider provider, AcpAuthMethod method)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(MethodDescription(method));
        if (!string.IsNullOrWhiteSpace(method.Link))
        {
            stack.Children.Add(ActionButton(method.Link, () => OpenLinkAsync(method.Link)));
        }

        var inputs = new List<(AcpAuthVariable Variable, TextBox Box)>(method.Variables.Count);
        foreach (var variable in method.Variables)
        {
            stack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(variable.Label) ? variable.Name : $"{variable.Label} ({variable.Name})",
                TextWrapping = TextWrapping.Wrap,
                Classes = { "caption" },
            });
            var box = new TextBox { PlaceholderText = variable.Name };
            if (variable.Secret)
            {
                box.PasswordChar = '•';
            }

            stack.Children.Add(box);
            inputs.Add((variable, box));
        }

        stack.Children.Add(ActionButton(ProviderStrings.ProvidersAcpSaveCredentials, () => SaveEnvironmentAsync(provider, inputs)));
        return stack;
    }

    private Task OpenLinkAsync(string link)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = link,
                UseShellExecute = true,
            });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Show(ProviderStrings.ProvidersAcpFailure(link, exception.Message));
        }

        return Task.CompletedTask;
    }

    private static TextBlock MethodDescription(AcpAuthMethod method) => new()
    {
        Text = string.IsNullOrWhiteSpace(method.Description) ? method.Name : $"{method.Name} — {method.Description}",
        TextWrapping = TextWrapping.Wrap,
        Classes = { "caption" },
    };

    private async Task SignInAsync(ConnectedProvider provider, AcpAuthMethod method)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            Show(ProviderStrings.ProvidersAcpSigningIn(provider.DisplayName));
            await page.Services.AuthenticateAcpAgentAsync(provider, method.Id, closed.Token);
            if (disposed)
            {
                return;
            }

            if (page.Services.Catalog.Find(provider.Id) is { } current)
            {
                await ProbeCoreAsync(current);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed during the sign-in request.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!disposed)
            {
                Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, exception.Message));
            }
        }
        finally
        {
            EndAction();
        }
    }

    private Task RunTerminalAsync(ConnectedProvider provider, AcpAuthMethod method)
    {
        if (!TryBeginAction())
        {
            return Task.CompletedTask;
        }

        try
        {
            var command = page.Services.AcpTerminalSignInCommand(provider, method);
            if (page.Services.RunInTerminal is { } run
                && run(command.Program, command.Environment, () => _ = ProbeProviderAsync(provider.Id)))
            {
                Show(ProviderStrings.ProvidersAcpTerminalStarted(provider.DisplayName));
            }
            else
            {
                var message = ProviderStrings.ProvidersAcpTerminalCommand(FormatCommandLine(command.Program));
                if (command.DisplayEnvironment.Count > 0)
                {
                    message += " " + ProviderStrings.ProvidersAcpTerminalEnvironment(FormatEnvironment(command.DisplayEnvironment));
                }

                Show(message);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!disposed)
            {
                Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, exception.Message));
            }
        }
        finally
        {
            EndAction();
        }

        return Task.CompletedTask;
    }

    private async Task SaveEnvironmentAsync(
        ConnectedProvider provider,
        IReadOnlyList<(AcpAuthVariable Variable, TextBox Box)> inputs)
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (variable, box) in inputs)
            {
                var value = box.Text ?? string.Empty;
                if (value.Length == 0)
                {
                    if (variable.Optional)
                    {
                        continue;
                    }

                    Show(ProviderStrings.ProvidersAcpAuthValueRequired(variable.Label ?? variable.Name));
                    return;
                }

                values[variable.Name] = value;
            }

            if (values.Count == 0)
            {
                var name = inputs.Count > 0 ? inputs[0].Variable.Label ?? inputs[0].Variable.Name : provider.DisplayName;
                Show(ProviderStrings.ProvidersAcpAuthValueRequired(name));
                return;
            }

            Show(ProviderStrings.ProvidersAcpSavingCredentials(provider.DisplayName));
            await page.Services.SaveAcpEnvironmentValuesAsync(provider, values, closed.Token);
            if (disposed)
            {
                return;
            }

            if (page.Services.Catalog.Find(provider.Id) is { } current)
            {
                await ProbeCoreAsync(current);
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while the values were being saved.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!disposed)
            {
                Show(ProviderStrings.ProvidersAcpFailure(provider.DisplayName, exception.Message));
            }
        }
        finally
        {
            EndAction();
        }
    }

    private static string FormatCommandLine(IReadOnlyList<string> program) =>
        string.Join(
            ' ',
            program.Select(static part =>
                part.Any(char.IsWhiteSpace) || part.Contains('"')
                    ? "\"" + part.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
                    : part));

    private static string FormatEnvironment(IReadOnlyDictionary<string, string> environment) =>
        string.Join(' ', environment.Select(static pair =>
            $"{pair.Key}={Quote(pair.Value)}"));

    private static string Quote(string value) =>
        value.Any(char.IsWhiteSpace) || value.Contains('"')
            ? "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : value;
}
