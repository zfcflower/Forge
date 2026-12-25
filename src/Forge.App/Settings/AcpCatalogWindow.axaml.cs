using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Localization;
using Forge.App.Logging;
using Forge.App.Providers;
using Forge.Core.Providers;
using ZLogger;

namespace Forge.App.Settings;

/// <summary>
/// The ACP catalog dialog: popular registry agents with install/update and progress, a
/// hand-filled command form, and 「测试/刷新模型」 for every ACP provider already connected. It owns its controls directly -
/// the catalog is a list of actions, not a bound form - and every action goes through <see cref="ProviderServices"/> so
/// the same installer, probe and save path the settings page uses runs here.
/// </summary>
internal sealed partial class AcpCatalogWindow : Window, IDisposable
{
    private readonly ProvidersSettingsViewModel page;
    private readonly CancellationTokenSource closed = new();
    private readonly Dictionary<string, AcpProbeResult> signInStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpLocalCommand?> localCommands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> runnerAvailability = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ConnectedProvider>> providersByAgentId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpInstalledAgent> installedByAgentId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bitmap> iconCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> inFlightIcons = new(StringComparer.Ordinal);
    private readonly HashSet<string> failedIcons = new(StringComparer.Ordinal);
    private readonly HashSet<string> confirmingUnverified = new(StringComparer.Ordinal);
    private IReadOnlyList<AcpRegistryEntry> entries = [];
    private bool actionBusy;
    private bool disposed;

    public AcpCatalogWindow(ProvidersSettingsViewModel page)
    {
        ArgumentNullException.ThrowIfNull(page);
        this.page = page;

        InitializeComponent();

        Title = ProviderStrings.ProvidersAcpTitle;
        IntroText.Text = ProviderStrings.ProvidersAcpIntro;
        RegistrySectionTitle.Text = ProviderStrings.ProvidersAcpTitle;
        ConnectedSectionTitle.Text = ProviderStrings.ProvidersAcpConnected;
        ToolTip.SetTip(RefreshButton, ProviderStrings.ProvidersSectionRefresh);
        Avalonia.Automation.AutomationProperties.SetName(RefreshButton, ProviderStrings.ProvidersSectionRefresh);
        SearchBox.PlaceholderText = ProviderStrings.ProvidersAcpSearchPlaceholder;
        Avalonia.Automation.AutomationProperties.SetName(SearchBox, ProviderStrings.ProvidersAcpSearchPlaceholder);
        ManualExpander.Header = ProviderStrings.ProvidersAcpAddByCommand;
        NameBox.PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderName;
        CommandBox.PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderCommand;
        ArgumentsBox.PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderArguments;
        EnvironmentBox.PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderEnvironment;
        DataDirectoryBox.PlaceholderText = ProviderStrings.ProvidersAcpPlaceholderDataDir;
        AddManualButton.Content = ProviderStrings.ProvidersAcpAddProvider;
        UpdateAllButton.Content = ProviderStrings.ProvidersAcpUpdateAll;
        CloseButton.Content = ProviderStrings.ProvidersAcpClose;

        SearchBox.TextChanged += (_, _) => RenderRegistryRows();
        RefreshButton.Click += async (_, _) => await ForceRefreshAsync();
        AddManualButton.Click += async (_, _) => await AddManualAsync();
        UpdateAllButton.Click += async (_, _) => await UpdateAllAsync();
        CloseButton.Click += (_, _) => Close();
        Opened += async (_, _) => await RefreshAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    /// <summary>Cancels whatever the dialog started (registry read, install, probe, icon fetch) and releases cached icons.</summary>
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
        foreach (var bitmap in iconCache.Values)
        {
            bitmap.Dispose();
        }

        iconCache.Clear();
        GC.SuppressFinalize(this);
    }

    private static Button ActionButton(string text, Func<Task> action, string? styleClass = null, bool danger = false)
    {
        var button = new Button { Content = text };
        if (styleClass is not null)
        {
            button.Classes.Add(styleClass);
        }

        if (danger)
        {
            button.Bind(ForegroundProperty, button.GetResourceObservable("StatusErrorBrush"));
        }

        button.Click += async (_, _) => await action();
        return button;
    }

    private static Border MakeDivider() => new() { Classes = { "group-divider" } };

    private static Border MakeBadge(string text, string? toneClass = null)
    {
        var badge = new Border { Classes = { "group-badge" }, VerticalAlignment = VerticalAlignment.Center };
        if (toneClass is not null)
        {
            badge.Classes.Add(toneClass);
        }

        badge.Child = new TextBlock { Text = text, Classes = { "group-badge-text" } };
        return badge;
    }

    private static Border MakeEmptyState(string text) => new()
    {
        Classes = { "acp-empty-state" },
        Child = new TextBlock { Text = text, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap },
    };

    private static string MonogramOf(string name)
    {
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                return char.ToUpperInvariant(ch).ToString();
            }
        }

        return "A";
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

    private void Show(string message) => Dispatcher.UIThread.Post(() =>
    {
        if (disposed)
        {
            return;
        }

        StatusText.Text = message;
    });

    /// <summary>Shows or hides the install progress: a stage sentence and, while the total is known, a percentage bar.</summary>
    private void ShowProgress(string? stage, double? percent) => Dispatcher.UIThread.Post(() =>
    {
        if (disposed)
        {
            return;
        }

        ProgressBarControl.IsVisible = stage is not null;
        ProgressStageText.IsVisible = stage is not null;
        ProgressStageText.Text = stage ?? string.Empty;
        ProgressBarControl.IsIndeterminate = percent is null;
        if (percent is { } value)
        {
            ProgressBarControl.Value = Math.Clamp(value, 0, 100);
        }
    });

    private async Task ForceRefreshAsync()
    {
        if (!TryBeginAction())
        {
            return;
        }

        try
        {
            AcpExecutable.ClearCache();
            failedIcons.Clear();
            await RefreshAsync(forceRefresh: true);
        }
        finally
        {
            EndAction();
        }
    }

    private async Task RefreshAsync(bool forceRefresh = false)
    {
        if (disposed)
        {
            return;
        }

        confirmingUnverified.Clear();
        var ct = closed.Token;
        IReadOnlyList<AcpRegistryEntry> rawEntries;
        AcpRegistryIndex? loadedIndex = null;
        string? loadFailure = null;
        try
        {
            loadedIndex = await page.Services.LoadAcpRegistryAsync(null, forceRefresh, ct);
            rawEntries = loadedIndex.Entries;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            rawEntries = [];
            loadFailure = exception.Message;
        }

        if (disposed)
        {
            return;
        }

        var connected = page.Services.Catalog.Providers
            .Where(static provider => provider.Protocol == ProviderProtocol.Acp)
            .ToList();

        // Precompute installed markers, local binaries, and runner PATH availability once per refresh so search filtering stays O(1).
        var snapshot = BuildDiscoverySnapshot(rawEntries, connected);

        entries = snapshot.CuratedEntries;
        providersByAgentId.Clear();
        foreach (var pair in snapshot.ProvidersByAgentId)
        {
            providersByAgentId[pair.Key] = pair.Value;
        }

        installedByAgentId.Clear();
        foreach (var pair in snapshot.InstalledByAgentId)
        {
            installedByAgentId[pair.Key] = pair.Value;
        }

        localCommands.Clear();
        foreach (var pair in snapshot.LocalCommands)
        {
            localCommands[pair.Key] = pair.Value;
        }

        runnerAvailability.Clear();
        foreach (var pair in snapshot.RunnerAvailability)
        {
            runnerAvailability[pair.Key] = pair.Value;
        }

        if (loadedIndex is not null)
        {
            Show(loadedIndex.Stale
                ? ProviderStrings.ProvidersAcpRegistryStale(loadedIndex.ReadAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture))
                : ProviderStrings.ProvidersAcpRegistry(
                    TextFormat.Number(entries.Count),
                    loadedIndex.ReadAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture)));
        }
        else if (loadFailure is not null)
        {
            Show(ProviderStrings.ProvidersAcpRegistryFailed(loadFailure));
        }

        RegistryCountBadge.IsVisible = entries.Count > 0;
        RegistryCountText.Text = TextFormat.Number(entries.Count);

        RenderRegistryRows();
        RenderConnectedProviders(connected);
        UpdateAllButton.IsVisible = HasOutdatedProviders();
    }

    private DiscoverySnapshot BuildDiscoverySnapshot(
        IReadOnlyList<AcpRegistryEntry> rawEntries,
        IReadOnlyList<ConnectedProvider> connected)
    {
        var installed = page.Services.AcpInstaller.Installed();
        var platform = AcpRegistryDocument.PlatformOf();

        var installedMap = new Dictionary<string, AcpInstalledAgent>(StringComparer.Ordinal);
        foreach (var agent in installed)
        {
            if (!string.Equals(agent.Platform, platform, StringComparison.Ordinal))
            {
                continue;
            }

            if (!installedMap.TryGetValue(agent.Id, out var current)
                || agent.Marker.InstalledAt > current.Marker.InstalledAt)
            {
                installedMap[agent.Id] = agent;
            }
        }

        var providerMap = new Dictionary<string, List<ConnectedProvider>>(StringComparer.Ordinal);
        var alwaysInclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in connected)
        {
            if (provider.Definition.Acp?.AgentId is { Length: > 0 } agentId)
            {
                alwaysInclude.Add(agentId);
                if (!providerMap.TryGetValue(agentId, out var list))
                {
                    list = [];
                    providerMap[agentId] = list;
                }

                list.Add(provider);
            }
        }

        foreach (var installedId in installedMap.Keys)
        {
            alwaysInclude.Add(installedId);
        }

        var curated = AcpPopularAgents.Curate(rawEntries, alwaysInclude);

        var locals = new Dictionary<string, AcpLocalCommand?>(curated.Count, StringComparer.Ordinal);
        var runners = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in curated)
        {
            locals[entry.Id] = AcpLocalCommands.Detect(entry);
            if (entry.Distribution.Runner is { Command.Length: > 0 } runner
                && !runners.ContainsKey(runner.Command))
            {
                runners[runner.Command] = AcpInstaller.LocateOnPath(runner.Command) is not null;
            }
        }

        return new DiscoverySnapshot(curated, providerMap, installedMap, locals, runners);
    }

    private void RenderConnectedProviders(IReadOnlyList<ConnectedProvider> connected)
    {
        ProviderRows.Children.Clear();
        var connectedIds = connected.Select(static provider => provider.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in signInStates.Keys.Where(id => !connectedIds.Contains(id)).ToList())
        {
            signInStates.Remove(stale);
        }

        if (connected.Count == 0)
        {
            ProviderRows.Children.Add(MakeEmptyState(ProviderStrings.ProvidersAcpConnectedEmpty));
            return;
        }

        for (var i = 0; i < connected.Count; i++)
        {
            if (i > 0)
            {
                ProviderRows.Children.Add(MakeDivider());
            }

            ProviderRows.Children.Add(BuildConnectedProviderRow(connected[i]));
        }
    }

    private Control BuildConnectedProviderRow(ConnectedProvider provider)
    {
        var providerBlock = new StackPanel { Spacing = 4 };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        var models = provider.Models.Count == 0
            ? ProviderStrings.ProvidersAcpUnprobed
            : ProviderStrings.ProvidersAcpModels(TextFormat.Number(provider.Models.Count));
        var detail = provider.Status.Detail.Resolve();
        var line = string.Equals(models, detail, StringComparison.Ordinal)
            || detail.Contains(models, StringComparison.Ordinal)
            ? $"{provider.DisplayName}（{provider.Id}）· {detail}"
            : ProviderStrings.ProvidersAcpProviderLine(provider.DisplayName, provider.Id, models, detail);
        row.Children.Add(new TextBlock
        {
            Text = line,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var test = ActionButton(ProviderStrings.ProvidersAcpTestRefresh, () => ProbeAsync(provider), styleClass: "outline");
        Grid.SetColumn(test, 1);
        row.Children.Add(test);

        var remove = ActionButton(ProviderStrings.ProvidersAcpRemove, () => RemoveAsync(provider), styleClass: "flat", danger: true);
        Grid.SetColumn(remove, 2);
        row.Children.Add(remove);
        providerBlock.Children.Add(row);

        if (signInStates.TryGetValue(provider.Id, out var probe) && probe.LoginRequired && probe.AuthMethods.Count > 0)
        {
            var methods = new StackPanel { Spacing = 8 };
            foreach (var method in probe.AuthMethods)
            {
                methods.Children.Add(AuthMethodView(provider, method));
            }

            providerBlock.Children.Add(new Border
            {
                Classes = { "acp-auth-panel" },
                Child = methods,
            });
        }

        return new Border
        {
            Classes = { "group-row" },
            Child = providerBlock,
        };
    }

    private void RenderRegistryRows()
    {
        confirmingUnverified.Clear();
        RegistryRows.Children.Clear();
        if (entries.Count == 0)
        {
            RegistryRows.Children.Add(MakeEmptyState(ProviderStrings.ProvidersAcpEmpty));
            return;
        }

        var query = (SearchBox.Text ?? string.Empty).Trim();
        var filtered = query.Length == 0 ? entries : [.. entries.Where(entry => MatchesSearch(entry, query))];
        if (filtered.Count == 0)
        {
            RegistryRows.Children.Add(MakeEmptyState(ProviderStrings.ProvidersAcpNoMatches));
            return;
        }

        for (var i = 0; i < filtered.Count; i++)
        {
            if (i > 0)
            {
                RegistryRows.Children.Add(MakeDivider());
            }

            RegistryRows.Children.Add(BuildRegistryRow(filtered[i]));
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
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };

        var iconBox = new Border { Classes = { "acp-icon-box" } };
        var iconHost = new Grid();
        var monogram = new TextBlock { Text = MonogramOf(entry.Name), Classes = { "acp-monogram" } };
        var icon = new Image { Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        iconHost.Children.Add(monogram);
        iconHost.Children.Add(icon);
        iconBox.Child = iconHost;
        row.Children.Add(iconBox);

        if (iconCache.TryGetValue(entry.Id, out var cachedIcon))
        {
            icon.Source = cachedIcon;
            monogram.IsVisible = false;
        }
        else if (!string.IsNullOrWhiteSpace(entry.IconUrl))
        {
            _ = LoadIconAsync(icon, monogram, entry, closed.Token);
        }

        var installedVersion = state.InstalledVersion ?? ProviderStrings.ProvidersAcpVersionUnknown;
        var stateText = !state.Connected
            ? ProviderStrings.ProvidersAcpNotInstalled
            : state.UpdateAvailable
                ? ProviderStrings.ProvidersAcpUpdateAvailable(installedVersion, entry.Version)
                : ProviderStrings.ProvidersAcpInstalled(installedVersion);
        var stateTone = !state.Connected
            ? null
            : state.UpdateAvailable
                ? "warning"
                : "success";

        var label = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

        var titleLine = new WrapPanel { Orientation = Orientation.Horizontal };
        titleLine.Children.Add(new TextBlock
        {
            Text = $"{entry.Name} · {entry.Version}",
            Classes = { "group-row-title" },
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        titleLine.Children.Add(MakeBadge(stateText, stateTone));
        label.Children.Add(titleLine);

        if (!string.IsNullOrWhiteSpace(entry.Description))
        {
            label.Children.Add(new TextBlock
            {
                Text = entry.Description,
                TextWrapping = TextWrapping.Wrap,
                Classes = { "group-row-description" },
            });
        }

        var metaPills = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var (distText, distTone) = DistributionMeta(entry);
        var distBadge = MakeBadge(distText, distTone);
        distBadge.Margin = new Thickness(0, 0, 6, 2);
        metaPills.Children.Add(distBadge);
        if (local is not null)
        {
            var localBadge = MakeBadge(ProviderStrings.ProvidersAcpDetected(local.Command), "accent");
            localBadge.Margin = new Thickness(0, 0, 6, 2);
            metaPills.Children.Add(localBadge);
        }

        label.Children.Add(metaPills);

        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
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
            addAnother.Classes.Add("outline");
            addAnother.Click += async (_, _) => await AddAnotherFromButtonAsync(entry, addAnother);
            actions.Children.Add(addAnother);
        }

        if (local is not null)
        {
            actions.Children.Add(ActionButton(ProviderStrings.ProvidersAcpUseLocal, () => UseLocalAsync(entry, local), styleClass: "outline"));
        }

        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);

        return new Border
        {
            Classes = { "group-row" },
            Child = row,
        };
    }

    private RegistryState RegistryStateOf(AcpRegistryEntry entry)
    {
        providersByAgentId.TryGetValue(entry.Id, out var instances);
        installedByAgentId.TryGetValue(entry.Id, out var marker);

        string? newest = null;
        if (instances is not null)
        {
            foreach (var provider in instances)
            {
                var version = provider.Definition.Acp?.AgentVersion;
                if (!string.IsNullOrWhiteSpace(version) && (newest is null || AcpRegistryDocument.IsNewerVersion(version, newest)))
                {
                    newest = version;
                }
            }
        }

        if (marker is not null
            && !string.IsNullOrWhiteSpace(marker.Version)
            && (newest is null || AcpRegistryDocument.IsNewerVersion(marker.Version, newest)))
        {
            newest = marker.Version;
        }

        var connected = (instances is { Count: > 0 }) || marker is not null;
        return new RegistryState(
            connected,
            newest,
            connected && AcpRegistryDocument.IsNewerVersion(entry.Version, newest));
    }

    private (string Text, string? Tone) DistributionMeta(AcpRegistryEntry entry)
    {
        var distribution = entry.Distribution;
        var runnerAvailable = distribution.Runner is { Command.Length: > 0 } runner
            && runnerAvailability.GetValueOrDefault(runner.Command);
        if (distribution.Binary is { IsVerified: true } verified)
        {
            if (AcpInstaller.SupportsPayloadUrl(verified.Url))
            {
                return (ProviderStrings.ProvidersAcpDistBinary, "info");
            }

            return runnerAvailable
                ? (RunnerKindText(distribution.Runner!.Kind), "info")
                : (ProviderStrings.ProvidersAcpDistBinary + " · " + ProviderStrings.ProvidersAcpDistUnsupported, "warning");
        }

        if (distribution.Binary is not null)
        {
            if (runnerAvailable)
            {
                return (RunnerKindText(distribution.Runner!.Kind), "info");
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

            return (string.Join(" · ", parts), "warning");
        }

        if (distribution.Runner is { } runnerOnly)
        {
            return runnerAvailable
                ? (RunnerKindText(runnerOnly.Kind), "info")
                : (RunnerKindText(runnerOnly.Kind) + " · " + ProviderStrings.ProvidersAcpDistRunnerMissing(runnerOnly.Command), "warning");
        }

        return (ProviderStrings.ProvidersAcpDistNoTarget, "danger");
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

    private sealed record DiscoverySnapshot(
        IReadOnlyList<AcpRegistryEntry> CuratedEntries,
        Dictionary<string, List<ConnectedProvider>> ProvidersByAgentId,
        Dictionary<string, AcpInstalledAgent> InstalledByAgentId,
        Dictionary<string, AcpLocalCommand?> LocalCommands,
        Dictionary<string, bool> RunnerAvailability);

    /// <summary>Fetches one registry icon through the installer's bounded cache and caches the decoded bitmap for the window's lifetime.</summary>
    private async Task LoadIconAsync(Image icon, TextBlock monogram, AcpRegistryEntry entry, CancellationToken ct)
    {
        if (failedIcons.Contains(entry.Id) || !inFlightIcons.Add(entry.Id))
        {
            return;
        }

        try
        {
            var path = await page.Services.AcpInstaller.FetchIconAsync(entry.Id, entry.IconUrl, ct).ConfigureAwait(true);
            if (path is null)
            {
                failedIcons.Add(entry.Id);
                return;
            }

            if (disposed || ct.IsCancellationRequested)
            {
                return;
            }

            if (iconCache.TryGetValue(entry.Id, out var existing))
            {
                if (icon.IsAttachedToVisualTree())
                {
                    icon.Source = existing;
                    monogram.IsVisible = false;
                }

                return;
            }

            var bitmap = await Task.Run(
                () =>
                {
                    using var stream = File.OpenRead(path);
                    return new Bitmap(stream);
                },
                ct).ConfigureAwait(true);

            if (disposed || ct.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }

            if (!iconCache.TryAdd(entry.Id, bitmap))
            {
                bitmap.Dispose();
                bitmap = iconCache[entry.Id];
            }

            if (icon.IsAttachedToVisualTree())
            {
                icon.Source = bitmap;
                monogram.IsVisible = false;
            }
        }
        catch (OperationCanceledException)
        {
            // The dialog closed while its icon was loading; nothing to show.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            failedIcons.Add(entry.Id);
            AppLogs.Providers.ZLogWarning($"ACP icon for {entry.Id} could not be shown: {exception.Message}");
        }
        finally
        {
            inFlightIcons.Remove(entry.Id);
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
        providersByAgentId.TryGetValue(entry.Id, out var instances)
        && instances.Any(provider => AcpRegistryDocument.IsNewerVersion(entry.Version, provider.Definition.Acp?.AgentVersion));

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
            var commandText = (CommandBox.Text ?? string.Empty).Trim();
            if (commandText.Length == 0)
            {
                Show(ProviderStrings.ProvidersAcpCommandRequired);
                return;
            }

            var executable = AcpInstaller.LocateOnPath(commandText) ?? commandText;
            var displayName = string.IsNullOrWhiteSpace(NameBox.Text) ? commandText : NameBox.Text;
            var definition = AcpDefinitions.New(page.Services.Catalog.Providers, displayName)
                with
                {
                    Acp = new Forge.Abstractions.AcpProviderConfig(
                        executable,
                        AcpDefinitions.ParseArguments(ArgumentsBox.Text ?? string.Empty),
                        AcpDefinitions.ParseEnvironment(EnvironmentBox.Text ?? string.Empty),
                        string.IsNullOrWhiteSpace(DataDirectoryBox.Text) ? null : DataDirectoryBox.Text!.Trim(),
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
                var status = ProviderStrings.ProvidersAcpProbed(provider.DisplayName, TextFormat.Number(result.Models.Count));
                if (result.LoginRequired)
                {
                    status += " " + ProviderStrings.ProvidersAcpLoginHint;
                }

                Show(status);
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
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(MethodDescription(method));
        var button = ActionButton(ProviderStrings.ProvidersAcpSignIn, () => SignInAsync(provider, method), styleClass: "primary");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        stack.Children.Add(button);
        return stack;
    }

    private Control TerminalAuthView(ConnectedProvider provider, AcpAuthMethod method)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(MethodDescription(method));
        var button = ActionButton(ProviderStrings.ProvidersAcpRunInTerminal, () => RunTerminalAsync(provider, method), styleClass: "outline");
        button.HorizontalAlignment = HorizontalAlignment.Left;
        stack.Children.Add(button);
        return stack;
    }

    private Control EnvironmentAuthView(ConnectedProvider provider, AcpAuthMethod method)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(MethodDescription(method));
        if (!string.IsNullOrWhiteSpace(method.Link))
        {
            var linkButton = ActionButton(method.Link, () => OpenLinkAsync(method.Link), styleClass: "ghost");
            linkButton.HorizontalAlignment = HorizontalAlignment.Left;
            stack.Children.Add(linkButton);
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

        var saveButton = ActionButton(ProviderStrings.ProvidersAcpSaveCredentials, () => SaveEnvironmentAsync(provider, inputs), styleClass: "primary");
        saveButton.HorizontalAlignment = HorizontalAlignment.Left;
        stack.Children.Add(saveButton);
        return stack;
    }

    private Task OpenLinkAsync(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Task.CompletedTask;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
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
                && run(command.Program, command.Environment, () =>
                {
                    page.Services.InvalidateAcpHost(provider.Id);
                    _ = ProbeProviderAsync(provider.Id);
                }))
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
