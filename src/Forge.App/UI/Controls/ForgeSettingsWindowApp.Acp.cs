using System.Globalization;
using CushtyUI;
using CushtyUI.Imaging;
using CushtyUI.Platform;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Backend;
using Forge.App.Backend.Providers;
using Forge.App.Models;
using Forge.Core.Providers;

using Forge.App.Localization;

namespace Forge.App.UI.Controls;

internal sealed partial class ForgeSettingsWindowApp
{
    private sealed class AcpRegistryRowView
    {
        public required AcpRegistryEntry Entry { get; init; }
        public string Title = string.Empty;
        public string Description = string.Empty;
        public string StateText = string.Empty;
        public ForgeTone StateTone;
        public string DistText = string.Empty;
        public ForgeTone DistTone;
        public string LocalText = string.Empty;
        public string Monogram = "A";
        public ImageSource? Icon;
        public bool Connected;
        public bool UpdateAvailable;
        public bool RequiresConfirmation;
    }

    private sealed class AcpEnvInputView
    {
        public required AcpAuthVariable Variable { get; init; }
        public required TextEditor Editor { get; init; }
        public string Label = string.Empty;
    }

    private sealed class AcpAuthActionView
    {
        public int ActionIndex;
        public string ProviderId = string.Empty;
        public string ProviderName = string.Empty;
        public required AcpAuthMethod Method { get; init; }
        public string Description = string.Empty;
        public string ButtonText = string.Empty;
        public string Link = string.Empty;
        public readonly List<AcpEnvInputView> Inputs = [];
    }

    private sealed class AcpConnectedRowView
    {
        public string ProviderId = string.Empty;
        public string Line = string.Empty;
        public readonly List<AcpAuthActionView> AuthActions = [];
    }

    private ForgeAcpService? _acpService;
    private CancellationTokenSource? _acpCts;
    private bool _acpPanelOpen;
    private bool _acpRegistryLoading;
    private bool _acpActionBusy;
    private string _acpStatus = string.Empty;
    private string _acpRegistryInfo = string.Empty;
    private string _acpRegistryCountText = string.Empty;
    private string _acpEmptyText = Loc.Instance["providers.acp.empty"];
    private string _acpSearch = string.Empty;
    private string _acpConfirmUnverifiedKey = string.Empty;
    private string _acpStage = string.Empty;
    private int _acpProgressPercent = -1;
    private int _acpPendingPercent = -1;
    private bool _acpManualOpen;
    private readonly TextEditor _acpSearchEditor = new() { Multiline = false };
    private readonly TextEditor _acpManualNameEditor = new() { Multiline = false };
    private readonly TextEditor _acpManualCommandEditor = new() { Multiline = false };
    private readonly TextEditor _acpManualArgsEditor = new() { Multiline = false };
    private readonly TextEditor _acpManualEnvEditor = new() { Multiline = true };
    private readonly TextEditor _acpManualDataDirEditor = new() { Multiline = false };
    private IReadOnlyList<AcpRegistryEntry> _acpCuratedEntries = [];
    private readonly List<AcpRegistryEntry> _acpFilteredEntries = [];
    private readonly List<AcpRegistryRowView> _acpRegistryRows = [];
    private readonly List<AcpConnectedRowView> _acpConnectedRows = [];
    private readonly List<AcpAuthActionView> _acpAuthActions = [];
    private readonly Dictionary<string, AcpProbeResult> _acpProbeResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImageSource> _acpIcons = new(StringComparer.Ordinal);
    private readonly HashSet<string> _acpIconFailed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _acpIconLoading = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextEditor> _acpEnvEditors = new(StringComparer.Ordinal);
    private readonly List<AcpRegistryEntry> _acpOutdatedEntries = [];
    private bool _acpHasOutdated;

    private ForgeAcpService EnsureAcpService()
    {
        if (_acpService is null)
        {
            _acpService = new ForgeAcpService(DataDir);
        }

        return _acpService;
    }

    private CancellationToken AcpToken()
    {
        _acpCts ??= new CancellationTokenSource();
        return _acpCts.Token;
    }

    private void DisposeAcpCatalog()
    {
        CloseAcpCatalogWindowOnly();
        var cts = _acpCts;
        _acpCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        foreach (var image in _acpIcons.Values)
        {
            image.Dispose();
        }

        _acpIcons.Clear();
        _acpIconLoading.Clear();
        _acpIconFailed.Clear();
        _acpEnvEditors.Clear();
        _acpService?.Dispose();
        _acpService = null;
    }

    [Command]
    private void ToggleAcpCatalogPanel()
    {
        if (_acpPanelOpen)
        {
            CloseAcpCatalogState();
            CloseAcpCatalogWindowOnly();
            return;
        }

        OpenAcpCatalogState();
        if (_host is not null && TryOpenAcpCatalogWindow())
        {
            return;
        }

        Invalidate();
    }

    private void OpenAcpCatalogState()
    {
        _acpPanelOpen = true;
        _acpConfirmUnverifiedKey = string.Empty;
        _acpStatus = string.Empty;
        _acpRegistryInfo = string.Empty;
        _acpStage = string.Empty;
        _acpProgressPercent = -1;
        _acpPendingPercent = -1;
        _acpManualOpen = false;
        _acpProbeResults.Clear();
        _acpIconFailed.Clear();
        _acpSearch = string.Empty;
        _acpSearchEditor.SetText(string.Empty);
        _ = RefreshAcpCatalogAsync(forceRefresh: false);
    }

    private void CloseAcpCatalogState()
    {
        _acpPanelOpen = false;
        _acpConfirmUnverifiedKey = string.Empty;
        _acpEnvEditors.Clear();
        var cts = _acpCts;
        _acpCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    [Command]
    private async void RefreshAcpCatalog()
    {
        await RefreshAcpCatalogCoreAsync().ConfigureAwait(true);
    }

    private async Task RefreshAcpCatalogCoreAsync()
    {
        if (_acpActionBusy || _acpRegistryLoading)
        {
            return;
        }

        AcpExecutable.ClearCache();
        _acpConfirmUnverifiedKey = string.Empty;
        _acpIconFailed.Clear();
        await RefreshAcpCatalogAsync(forceRefresh: true).ConfigureAwait(true);
    }

    [Command]
    private void AcpSearchChanged()
    {
        _acpSearch = _acpSearchEditor.Text.ToString().Trim();
        _acpConfirmUnverifiedKey = string.Empty;
        RebuildAcpView();
    }

    private void RefreshAcpLocalizedCaches()
    {
        _acpRegistryCountText = _acpCuratedEntries.Count > 0 ? TextFormat.Number(_acpCuratedEntries.Count) : string.Empty;
        _acpEmptyText = _acpCuratedEntries.Count == 0
            ? Loc.Instance["providers.acp.empty"]
            : Loc.Instance["providers.acp.noMatches"];
    }

    [Command]
    private void ToggleAcpManual() => _acpManualOpen = !_acpManualOpen;

    [Command]
    private void ApplyAcpProgress()
    {
        var percent = Volatile.Read(ref _acpPendingPercent);
        if (percent >= 0)
        {
            _acpProgressPercent = percent;
        }

        InvalidateAcpCatalogView();
    }

    private async Task RefreshAcpCatalogAsync(bool forceRefresh)
    {
        if (_acpRegistryLoading)
        {
            return;
        }

        _acpRegistryLoading = true;
        var ct = AcpToken();
        AcpRegistryIndex? index = null;
        string? failure = null;
        try
        {
            if (string.IsNullOrWhiteSpace(DataDir))
            {
                failure = Loc.Instance["backend.settings.dataDirRequired"];
            }
            else
            {
                index = await EnsureAcpService().LoadRegistryAsync(forceRefresh, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = ex.Message;
        }
        finally
        {
            _acpRegistryLoading = false;
        }

        if (!_acpPanelOpen)
        {
            return;
        }

        var rawEntries = index?.Entries ?? [];
        var connected = CurrentAcpProviders();
        var alwaysInclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in connected)
        {
            if (!string.IsNullOrWhiteSpace(provider.AcpAgent))
            {
                alwaysInclude.Add(provider.AcpAgent);
            }
        }

        if (!string.IsNullOrWhiteSpace(DataDir))
        {
            foreach (var installed in EnsureAcpService().Installer.Installed())
            {
                alwaysInclude.Add(installed.Id);
            }
        }

        _acpCuratedEntries = AcpPopularAgents.Curate(rawEntries, alwaysInclude);
        _acpRegistryInfo = index is not null
            ? index.Stale
                ? Loc.Instance.Format("providers.acp.registryStale", index.ReadAt.ToString("u", CultureInfo.InvariantCulture))
                : Loc.Instance.Format(
                    "providers.acp.registry",
                    TextFormat.Number(index.Entries.Count),
                    index.ReadAt.ToString("u", CultureInfo.InvariantCulture))
            : failure is not null
                ? Loc.Instance.Format("providers.acp.registryFailed", failure)
                : string.Empty;
        _acpStatus = _acpRegistryInfo;
        RebuildAcpView();
        InvalidateAcpCatalogView();
    }

    private IReadOnlyList<ForgeEditableProvider> CurrentProviders() =>
        _host is not null ? _host.EditableProviders : ForgeSettingsStore.ListEditableProviders(SettingsPath, DataDir);

    private List<ForgeEditableProvider> CurrentAcpProviders()
    {
        var result = new List<ForgeEditableProvider>();
        foreach (var provider in CurrentProviders())
        {
            if (provider.IsAcp || string.Equals(provider.Protocol, "acp", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(provider);
            }
        }

        return result;
    }

    private static bool AcpMatchesSearch(AcpRegistryEntry entry, string query)
    {
        if (query.Length == 0)
        {
            return true;
        }

        var haystack = entry.Name + "\n" + entry.Id + "\n" + entry.Description;
        foreach (var token in query.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void RebuildAcpView()
    {
        _acpFilteredEntries.Clear();
        foreach (var entry in _acpCuratedEntries)
        {
            if (AcpMatchesSearch(entry, _acpSearch))
            {
                _acpFilteredEntries.Add(entry);
            }
        }

        _acpRegistryRows.Clear();
        _acpConnectedRows.Clear();
        _acpAuthActions.Clear();
        _acpOutdatedEntries.Clear();
        _acpEmptyText = _acpCuratedEntries.Count == 0
            ? Loc.Instance["providers.acp.empty"]
            : Loc.Instance["providers.acp.noMatches"];
        _acpRegistryCountText = _acpCuratedEntries.Count > 0 ? TextFormat.Number(_acpCuratedEntries.Count) : string.Empty;

        var connected = CurrentAcpProviders();
        var connectedIds = new HashSet<string>(connected.Select(static p => p.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var staleId in _acpProbeResults.Keys.Where(id => !connectedIds.Contains(id)).ToList())
        {
            _acpProbeResults.Remove(staleId);
        }

        var platform = AcpRegistryDocument.PlatformOf();
        var installedById = new Dictionary<string, AcpInstalledAgent>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(DataDir))
        {
            foreach (var agent in EnsureAcpService().Installer.Installed())
            {
                if (!string.Equals(agent.Platform, platform, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!installedById.TryGetValue(agent.Id, out var current) ||
                    agent.Marker.InstalledAt > current.Marker.InstalledAt)
                {
                    installedById[agent.Id] = agent;
                }
            }
        }

        var providersByAgent = new Dictionary<string, List<ForgeEditableProvider>>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in connected)
        {
            if (!string.IsNullOrWhiteSpace(provider.AcpAgent))
            {
                if (!providersByAgent.TryGetValue(provider.AcpAgent, out var list))
                {
                    list = [];
                    providersByAgent[provider.AcpAgent] = list;
                }

                list.Add(provider);
            }
        }

        foreach (var entry in _acpFilteredEntries)
        {
            providersByAgent.TryGetValue(entry.Id, out var instances);
            installedById.TryGetValue(entry.Id, out var marker);
            string? newest = null;
            if (instances is not null)
            {
                foreach (var provider in instances)
                {
                    var version = provider.AcpAgentVersion;
                    if (!string.IsNullOrWhiteSpace(version) &&
                        (newest is null || AcpRegistryDocument.IsNewerVersion(version, newest)))
                    {
                        newest = version;
                    }
                }
            }

            if (marker is not null &&
                !string.IsNullOrWhiteSpace(marker.Version) &&
                (newest is null || AcpRegistryDocument.IsNewerVersion(marker.Version, newest)))
            {
                newest = marker.Version;
            }

            var isConnected = instances is { Count: > 0 } || marker is not null;
            var updateAvailable = isConnected && AcpRegistryDocument.IsNewerVersion(entry.Version, newest);
            var installedVersion = string.IsNullOrWhiteSpace(newest) ? Loc.Instance["session.strip.quota.overage.unknown"] : newest;
            _acpIcons.TryGetValue(entry.Id, out var icon);
            EnsureAcpIcon(entry);
            var row = new AcpRegistryRowView
            {
                Entry = entry,
                Title = entry.Name + " · " + entry.Version,
                Description = entry.Description ?? string.Empty,
                Monogram = AcpMonogramOf(entry.Name),
                Icon = icon,
                Connected = isConnected,
                UpdateAvailable = updateAvailable,
                RequiresConfirmation = AcpInstaller.RequiresUnverifiedConfirmation(entry),
                StateText = !isConnected
                    ? Loc.Instance["providers.acp.notInstalled"]
                    : updateAvailable
                        ? Loc.Instance.Format("providers.acp.updateAvailable", installedVersion, entry.Version)
                        : Loc.Instance.Format("providers.acp.installed", installedVersion),
                StateTone = !isConnected ? ForgeTone.Neutral : updateAvailable ? ForgeTone.Warning : ForgeTone.Success,
            };
            BuildAcpDistributionMeta(entry, out var distText, out var distTone);
            row.DistText = distText;
            row.DistTone = distTone;
            if (!isConnected)
            {
                var local = AcpLocalCommands.Detect(entry);
                if (local is not null)
                {
                    row.LocalText = Loc.Instance.Format("providers.acp.detected", local.Command);
                }
            }

            _acpRegistryRows.Add(row);
        }

        for (var i = 0; i < _acpCuratedEntries.Count; i++)
        {
            var curated = _acpCuratedEntries[i];
            if (IsAcpEntryOutdated(curated, providersByAgent, installedById))
            {
                _acpOutdatedEntries.Add(curated);
            }
        }

        _acpHasOutdated = _acpOutdatedEntries.Count > 0;

        for (var i = 0; i < connected.Count; i++)
        {
            var provider = connected[i];
            var models = ForgeProviderProbe.EffectiveModels(DataDir, provider).Count;
            var modelsLabel = models == 0
                ? Loc.Instance["providers.acp.unprobed"]
                : Loc.Instance.Format("providers.acp.models", TextFormat.Number(models));
            var detail = models == 0
                ? Loc.Instance["providers.status.acpUnprobed"]
                : Loc.Instance.Format("providers.status.acp", TextFormat.Number(models));
            var line = string.Equals(modelsLabel, detail, StringComparison.Ordinal) || detail.Contains(modelsLabel, StringComparison.Ordinal)
                ? provider.Name + "（" + provider.Id + "）· " + detail
                : Loc.Instance.Format("providers.acp.providerLine", provider.Name, provider.Id, modelsLabel, detail);
            var row = new AcpConnectedRowView { ProviderId = provider.Id, Line = line };
            if (_acpProbeResults.TryGetValue(provider.Id, out var probe) &&
                probe.LoginRequired && probe.AuthMethods.Count > 0)
            {
                foreach (var method in probe.AuthMethods)
                {
                    var action = new AcpAuthActionView
                    {
                        ActionIndex = _acpAuthActions.Count,
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        Method = method,
                        Description = string.IsNullOrWhiteSpace(method.Description)
                            ? method.Name
                            : method.Name + " · " + method.Description,
                        Link = method.Link ?? string.Empty,
                        ButtonText = method.Kind switch
                        {
                            AcpAuthMethodKind.Agent => Loc.Instance["settings.mcp.row.signIn"],
                            AcpAuthMethodKind.Terminal => Loc.Instance["providers.acp.runInTerminal"],
                            _ => Loc.Instance["automations.settings.editor.save"],
                        },
                    };
                    if (method.Kind == AcpAuthMethodKind.Environment)
                    {
                        foreach (var variable in method.Variables)
                        {
                            action.Inputs.Add(new AcpEnvInputView
                            {
                                Variable = variable,
                                Editor = AcpEnvEditorFor(provider.Id, variable.Name),
                                Label = string.IsNullOrWhiteSpace(variable.Label) ? variable.Name : variable.Label + " (" + variable.Name + ")",
                            });
                        }
                    }

                    _acpAuthActions.Add(action);
                    row.AuthActions.Add(action);
                }
            }

            _acpConnectedRows.Add(row);
        }
    }

    private static bool IsAcpEntryOutdated(
        AcpRegistryEntry entry,
        Dictionary<string, List<ForgeEditableProvider>> providersByAgent,
        Dictionary<string, AcpInstalledAgent> installedById)
    {
        string? newest = null;
        if (providersByAgent.TryGetValue(entry.Id, out var instances))
        {
            foreach (var provider in instances)
            {
                var version = provider.AcpAgentVersion;
                if (!string.IsNullOrWhiteSpace(version) && (newest is null || AcpRegistryDocument.IsNewerVersion(version, newest)))
                {
                    newest = version;
                }
            }
        }

        if (installedById.TryGetValue(entry.Id, out var marker) &&
            !string.IsNullOrWhiteSpace(marker.Version) &&
            (newest is null || AcpRegistryDocument.IsNewerVersion(marker.Version, newest)))
        {
            newest = marker.Version;
        }

        var connected = providersByAgent.ContainsKey(entry.Id) || installedById.ContainsKey(entry.Id);
        return connected && AcpRegistryDocument.IsNewerVersion(entry.Version, newest);
    }

    private TextEditor AcpEnvEditorFor(string providerId, string variableName)
    {
        var key = providerId + "\u001f" + variableName;
        if (!_acpEnvEditors.TryGetValue(key, out var editor))
        {
            editor = new TextEditor { Multiline = false };
            _acpEnvEditors[key] = editor;
        }

        return editor;
    }

    private static string AcpMonogramOf(string? name)
    {
        if (!string.IsNullOrEmpty(name))
        {
            foreach (var ch in name)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    return char.ToUpperInvariant(ch).ToString();
                }
            }
        }

        return "A";
    }

    private void EnsureAcpIcon(AcpRegistryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.IconUrl) ||
            _acpIcons.ContainsKey(entry.Id) ||
            _acpIconFailed.Contains(entry.Id) ||
            !_acpIconLoading.Add(entry.Id))
        {
            return;
        }

        _ = LoadAcpIconAsync(entry);
    }

    private async Task LoadAcpIconAsync(AcpRegistryEntry entry)
    {
        try
        {
            var path = await EnsureAcpService()
                .Installer
                .FetchIconAsync(entry.Id, entry.IconUrl, AcpToken())
                .ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(path))
            {
                _acpIconFailed.Add(entry.Id);
                return;
            }

            var image = ImageSource.Load(path);
            if (image is null)
            {
                _acpIconFailed.Add(entry.Id);
                return;
            }

            _acpIcons[entry.Id] = image;
            if (_acpPanelOpen)
            {
                RebuildAcpView();
                InvalidateAcpCatalogView();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _acpIconFailed.Add(entry.Id);
            Forge.Logging.ForgeLog.Warn("providers", "loading the ACP icon for " + entry.Id + " failed: " + ex.Message, ex);
        }
        finally
        {
            _acpIconLoading.Remove(entry.Id);
        }
    }

    private static void BuildAcpDistributionMeta(AcpRegistryEntry entry, out string text, out ForgeTone tone)
    {
        var distribution = entry.Distribution;
        var runnerAvailable = distribution.Runner is { Command.Length: > 0 } runner &&
                              AcpInstaller.LocateOnPath(runner.Command) is not null;
        if (distribution.Binary is { IsVerified: true } verified)
        {
            if (AcpInstaller.SupportsPayloadUrl(verified.Url))
            {
                text = Loc.Instance["providers.acp.distBinary"];
                tone = ForgeTone.Info;
                return;
            }

            if (runnerAvailable)
            {
                text = RunnerKindText(distribution.Runner!.Kind);
                tone = ForgeTone.Info;
                return;
            }

            text = Loc.Instance["providers.acp.distBinary"] + " · " + Loc.Instance["providers.acp.distUnsupported"];
            tone = ForgeTone.Warning;
            return;
        }

        if (distribution.Binary is not null)
        {
            if (runnerAvailable)
            {
                text = RunnerKindText(distribution.Runner!.Kind);
                tone = ForgeTone.Info;
                return;
            }

            var parts = new List<string>(3) { Loc.Instance["providers.acp.distBinary"], Loc.Instance["providers.acp.distNoSha"] };
            if (distribution.Runner is { } missing)
            {
                parts.Add(Loc.Instance.Format("providers.acp.distRunnerMissing", missing.Command));
            }

            text = string.Join(" · ", parts);
            tone = ForgeTone.Warning;
            return;
        }

        if (distribution.Runner is { } runnerOnly)
        {
            if (runnerAvailable)
            {
                text = RunnerKindText(runnerOnly.Kind);
                tone = ForgeTone.Info;
            }
            else
            {
                text = RunnerKindText(runnerOnly.Kind) + " · " +
                       Loc.Instance.Format("providers.acp.distRunnerMissing", runnerOnly.Command);
                tone = ForgeTone.Warning;
            }

            return;
        }

        text = Loc.Instance["providers.acp.distNoTarget"];
        tone = ForgeTone.Error;
    }

    private static string RunnerKindText(AcpInstallKind kind) => kind switch
    {
        AcpInstallKind.Npx => Loc.Instance["providers.acp.distNpx"],
        AcpInstallKind.Uvx => Loc.Instance["providers.acp.distUvx"],
        AcpInstallKind.Binary => Loc.Instance["providers.acp.distBinary"],
        _ => Loc.Instance["providers.acp.distNone"],
    };

    [Command]
    private async void AcpInstallEntry(int index)
    {
        await AcpInstallEntryAsync(index).ConfigureAwait(true);
    }

    private async Task AcpInstallEntryAsync(int index)
    {
        if (index < 0 || index >= _acpRegistryRows.Count || _acpActionBusy)
        {
            return;
        }

        var row = _acpRegistryRows[index];
        if (row.RequiresConfirmation && !string.Equals(_acpConfirmUnverifiedKey, row.Entry.Id, StringComparison.Ordinal))
        {
            _acpConfirmUnverifiedKey = row.Entry.Id;
            _acpStatus = Loc.Instance.Format("providers.acp.confirmUnverifiedHint", row.Entry.Name);
            return;
        }

        _acpConfirmUnverifiedKey = string.Empty;
        await InstallAcpRegistryEntryAsync(row.Entry, allowUnverified: row.RequiresConfirmation, addAnother: false).ConfigureAwait(true);
    }

    [Command]
    private async void AcpAddAnother(int index)
    {
        await AcpAddAnotherAsync(index).ConfigureAwait(true);
    }

    private async Task AcpAddAnotherAsync(int index)
    {
        if (index < 0 || index >= _acpRegistryRows.Count || _acpActionBusy)
        {
            return;
        }

        var row = _acpRegistryRows[index];
        var key = row.Entry.Id + ":add";
        if (row.RequiresConfirmation && !string.Equals(_acpConfirmUnverifiedKey, key, StringComparison.Ordinal))
        {
            _acpConfirmUnverifiedKey = key;
            _acpStatus = Loc.Instance.Format("providers.acp.confirmUnverifiedHint", row.Entry.Name);
            return;
        }

        _acpConfirmUnverifiedKey = string.Empty;
        await InstallAcpRegistryEntryAsync(row.Entry, allowUnverified: row.RequiresConfirmation, addAnother: true).ConfigureAwait(true);
    }

    [Command]
    private async void AcpUpdateAll()
    {
        await AcpUpdateAllAsync().ConfigureAwait(true);
    }

    private async Task AcpUpdateAllAsync()
    {
        if (_acpActionBusy || !_acpHasOutdated)
        {
            return;
        }

        var outdated = new List<AcpRegistryEntry>(_acpOutdatedEntries);
        if (outdated.Count == 0)
        {
            return;
        }

        _acpActionBusy = true;
        _acpConfirmUnverifiedKey = string.Empty;
        var updated = 0;
        List<string>? skipped = null;
        try
        {
            for (var i = 0; i < outdated.Count; i++)
            {
                if (!_acpPanelOpen)
                {
                    return;
                }

                var entry = outdated[i];
                if (AcpInstaller.RequiresUnverifiedConfirmation(entry))
                {
                    (skipped ??= []).Add(entry.Name);
                    continue;
                }

                await InstallAcpRegistryEntryAsync(entry, allowUnverified: false, addAnother: false, keepBusy: true).ConfigureAwait(true);
                updated++;
            }

            if (!_acpPanelOpen)
            {
                return;
            }

            _acpStatus = skipped is { Count: > 0 }
                ? Loc.Instance.Format("providers.acp.updateAllSkipped", TextFormat.Number(updated), string.Join(", ", skipped))
                : Loc.Instance.Format("providers.acp.updateAllDone", TextFormat.Number(updated));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_acpPanelOpen)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.updateAllFailed", ex.Message);
            }
        }
        finally
        {
            _acpActionBusy = false;
        }
    }

    [Command]
    private async void AcpUseLocal(int index)
    {
        await AcpUseLocalAsync(index).ConfigureAwait(true);
    }

    private async Task AcpUseLocalAsync(int index)
    {
        if (index < 0 || index >= _acpRegistryRows.Count || _acpActionBusy)
        {
            return;
        }

        var entry = _acpRegistryRows[index].Entry;
        var local = AcpLocalCommands.Detect(entry);
        if (local is null || !CanPersist)
        {
            return;
        }

        _acpActionBusy = true;
        _acpConfirmUnverifiedKey = string.Empty;
        try
        {
            _acpStatus = Loc.Instance.Format("providers.acp.usingLocal", entry.Name);
            var providers = CurrentProviders();
            var baseName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name.Trim();
            var displayName = UniqueAcpDisplayName(providers, AcpProviderIdentity.Name(baseName));
            var provider = BuildNewAcpProvider(
                UniqueAcpProviderId(providers, AcpProviderIdentity.Id(baseName)),
                displayName,
                local.Command,
                local.Arguments,
                AcpLocalCommandsEnvironment(local),
                dataDirectory: string.Empty,
                entry.Id,
                entry.Version,
                isDefault: providers.Count == 0);
            var res = ForgeSettingsStore.SaveProvider(SettingsPath, DataDir, provider, newApiKey: null, setAsDefault: provider.IsDefault);
            if (!res.Ok)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, res.Message);
                return;
            }

            _host?.OnSettingsRefreshRequested();
            RecalculateProviderModelStats();
            RebuildAcpView();
            _acpStatus = Loc.Instance.Format("providers.acp.installedProbing", entry.Name, entry.Version);
            await ProbeAcpProviderAsync(provider, AcpToken()).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_acpPanelOpen)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, ex.Message);
            }
        }
        finally
        {
            _acpActionBusy = false;
        }
    }

    private static IReadOnlyDictionary<string, string?> AcpLocalCommandsEnvironment(AcpLocalCommand local) =>
        ForgeAcpService.CopyRegistryEnvironment(local.Environment);

    private string UniqueAcpProviderId(IReadOnlyList<ForgeEditableProvider> providers, string baseId)
    {
        var candidate = baseId;
        for (var suffix = 2; ; suffix++)
        {
            var taken = false;
            for (var i = 0; i < providers.Count; i++)
            {
                if (string.Equals(providers[i].Id, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    taken = true;
                    break;
                }
            }

            if (!taken && !string.IsNullOrWhiteSpace(DataDir))
            {
                var accountDirectory = Path.Combine(DataDir, "acp", "accounts", candidate);
                taken = Directory.Exists(accountDirectory) || File.Exists(accountDirectory);
            }

            if (!taken)
            {
                return candidate;
            }

            candidate = baseId + "-" + suffix.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string UniqueAcpDisplayName(IReadOnlyList<ForgeEditableProvider> providers, string baseName)
    {
        var candidate = baseName;
        for (var suffix = 2; ; suffix++)
        {
            var taken = false;
            for (var i = 0; i < providers.Count; i++)
            {
                if (string.Equals(providers[i].Name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    taken = true;
                    break;
                }
            }

            if (!taken)
            {
                return candidate;
            }

            candidate = baseName + " " + suffix.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static ForgeEditableProvider BuildNewAcpProvider(
        string id,
        string name,
        string command,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string?> environment,
        string dataDirectory,
        string? agentId,
        string? agentVersion,
        bool isDefault) =>
        new(
            Id: id,
            Name: name,
            Protocol: "acp",
            BaseUrl: string.Empty,
            DefaultModel: string.Empty,
            Thinking: "off",
            SecretRef: null,
            HasStoredSecret: false,
            ApiKeyEnv: null,
            IsDefault: isDefault,
            CacheTtl: "auto",
            CustomHeaders: string.Empty,
            IsAcp: true,
            AcpCommand: command,
            AcpArgs: ForgeAcpService.FormatArguments(arguments),
            VertexProject: string.Empty,
            VertexLocation: string.Empty,
            PresetId: ProviderPresets.CustomId,
            AuthKind: "none",
            SendPromptCacheKey: true,
            NativeCompaction: false,
            AcpEnvironment: ForgeAcpService.FormatEnvironment(environment),
            AcpDataDir: dataDirectory,
            AcpAgent: agentId ?? string.Empty,
            AcpAgentVersion: agentVersion ?? string.Empty,
            Models: []);

    private async Task InstallAcpRegistryEntryAsync(AcpRegistryEntry entry, bool allowUnverified, bool addAnother, bool keepBusy = false)
    {
        if (!CanPersist || string.IsNullOrWhiteSpace(DataDir))
        {
            _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, Loc.Instance["providers.store.saveFailed"]);
            return;
        }

        _acpActionBusy = true;
        _acpStage = string.Empty;
        _acpProgressPercent = -1;
        _acpPendingPercent = -1;
        try
        {
            _acpStatus = addAnother
                ? Loc.Instance.Format("providers.acp.addingAnother", entry.Name)
                : Loc.Instance.Format("providers.acp.installing", entry.Name, entry.Version);
            var installer = EnsureAcpService().Installer;
            var platform = AcpRegistryDocument.PlatformOf();
            AcpInstallResult installed;
            var reusable = addAnother ? installer.InstalledOf(entry.Id, platform) : null;
            if (addAnother && reusable is not null && string.Equals(reusable.Version, entry.Version, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(reusable.Marker.Command) && File.Exists(reusable.Marker.Command))
            {
                var binary = entry.Distribution.Binary!;
                IReadOnlyList<string> arguments = reusable.Marker.Arguments is { } saved ? saved : binary.Arguments;
                installed = new AcpInstallResult(reusable.Marker.Command!, arguments, reusable.Version, binary.Environment);
            }
            else
            {
                installed = await installer
                    .InstallAsync(entry, platform, allowUnverified, OnAcpInstallProgress, AcpToken())
                    .ConfigureAwait(true);
            }

            if (!_acpPanelOpen)
            {
                return;
            }

            var ct = AcpToken();
            var providers = CurrentProviders();
            ForgeEditableProvider? provider;
            if (addAnother)
            {
                var baseName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name.Trim();
                var displayName = UniqueAcpDisplayName(providers, AcpProviderIdentity.Name(baseName));
                var accountId = UniqueAcpProviderId(providers, AcpProviderIdentity.Id(baseName));
                var accountDirectory = Path.Combine(DataDir, "acp", "accounts", accountId);
                Directory.CreateDirectory(accountDirectory);
                provider = BuildNewAcpProvider(
                    accountId,
                    displayName,
                    installed.Command,
                    installed.Arguments,
                    ForgeAcpService.CopyRegistryEnvironment(installed.Environment),
                    accountDirectory,
                    entry.Id,
                    installed.Version ?? entry.Version,
                    isDefault: providers.Count == 0);
                var res = ForgeSettingsStore.SaveProvider(SettingsPath, DataDir, provider, newApiKey: null, setAsDefault: provider.IsDefault);
                if (!res.Ok)
                {
                    _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, res.Message);
                    return;
                }
            }
            else
            {
                var existing = new List<ForgeEditableProvider>();
                foreach (var candidate in providers)
                {
                    if (string.Equals(candidate.AcpAgent, entry.Id, StringComparison.Ordinal))
                    {
                        existing.Add(candidate);
                    }
                }

                if (existing.Count == 0)
                {
                    var baseName = string.IsNullOrWhiteSpace(entry.Name) ? entry.Id : entry.Name.Trim();
                    provider = BuildNewAcpProvider(
                        UniqueAcpProviderId(providers, AcpProviderIdentity.Id(baseName)),
                        UniqueAcpDisplayName(providers, AcpProviderIdentity.Name(baseName)),
                        installed.Command,
                        installed.Arguments,
                        ForgeAcpService.CopyRegistryEnvironment(installed.Environment),
                        string.Empty,
                        entry.Id,
                        installed.Version ?? entry.Version,
                        isDefault: providers.Count == 0);
                    var res = ForgeSettingsStore.SaveProvider(SettingsPath, DataDir, provider, newApiKey: null, setAsDefault: provider.IsDefault);
                    if (!res.Ok)
                    {
                        _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, res.Message);
                        return;
                    }
                }
                else
                {
                    provider = null;
                    foreach (var previous in existing)
                    {
                        var merged = ForgeAcpService.MergeEnvironment(installed.Environment, previous.AcpEnvironment);
                        var updated = previous with
                        {
                            IsAcp = true,
                            Protocol = "acp",
                            AuthKind = "none",
                            AcpCommand = installed.Command,
                            AcpArgs = ForgeAcpService.FormatArguments(installed.Arguments),
                            AcpEnvironment = ForgeAcpService.FormatEnvironment(merged),
                            AcpAgent = entry.Id,
                            AcpAgentVersion = installed.Version ?? entry.Version,
                        };
                        var res = ForgeSettingsStore.SaveProvider(SettingsPath, DataDir, updated, newApiKey: null, setAsDefault: updated.IsDefault);
                        if (!res.Ok)
                        {
                            _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, res.Message);
                            return;
                        }

                        provider ??= updated;
                    }
                }
            }

            _host?.OnSettingsRefreshRequested();
            RecalculateProviderModelStats();
            RebuildAcpView();
            _acpStatus = addAnother
                ? Loc.Instance.Format("providers.acp.addedAnotherProbing", entry.Name, entry.Version)
                : Loc.Instance.Format("providers.acp.installedProbing", entry.Name, entry.Version);
            if (provider is not null)
            {
                await ProbeAcpProviderAsync(provider, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_acpPanelOpen)
            {
                await RefreshAcpCatalogAsync(forceRefresh: false).ConfigureAwait(true);
                _acpStatus = Loc.Instance.Format("providers.acp.failure", entry.Name, ex.Message);
            }
        }
        finally
        {
            _acpStage = string.Empty;
            _acpProgressPercent = -1;
            _acpPendingPercent = -1;
            if (!keepBusy)
            {
                _acpActionBusy = false;
            }
        }
    }

    private void OnAcpInstallProgress(AcpInstallProgress progress)
    {
        var stage = progress.Stage switch
        {
            "download" => Loc.Instance["providers.acp.stageDownload"],
            "extract" => Loc.Instance["providers.acp.stageExtract"],
            _ => Loc.Instance["providers.acp.stageInstall"],
        };
        var percent = progress.Total is > 0 ? (int)Math.Min(100L, progress.Bytes * 100L / progress.Total.Value) : -1;
        _acpStage = stage;
        if (percent != Volatile.Read(ref _acpPendingPercent))
        {
            Volatile.Write(ref _acpPendingPercent, percent);
            Post(ApplyAcpProgressCommand);
        }
    }

    [Command]
    private async void AddAcpManual()
    {
        await AddAcpManualAsync().ConfigureAwait(true);
    }

    private async Task AddAcpManualAsync()
    {
        if (_acpActionBusy)
        {
            return;
        }

        _acpActionBusy = true;
        try
        {
            var commandText = _acpManualCommandEditor.Text.ToString().Trim();
            if (commandText.Length == 0)
            {
                _acpStatus = Loc.Instance["providers.acp.commandRequired"];
                return;
            }

            if (!CanPersist)
            {
                _acpStatus = Loc.Instance["providers.store.saveFailed"];
                return;
            }

            var executable = AcpInstaller.LocateOnPath(commandText) ?? commandText;
            var nameText = _acpManualNameEditor.Text.ToString().Trim();
            var baseName = nameText.Length == 0 ? commandText : nameText;
            var providers = CurrentProviders();
            var provider = BuildNewAcpProvider(
                UniqueAcpProviderId(providers, AcpProviderIdentity.Id(baseName)),
                UniqueAcpDisplayName(providers, AcpProviderIdentity.Name(baseName)),
                executable,
                ForgeAcpService.ParseArguments(_acpManualArgsEditor.Text.ToString()),
                ForgeAcpService.ParseEnvironment(_acpManualEnvEditor.Text.ToString()),
                _acpManualDataDirEditor.Text.ToString().Trim(),
                agentId: null,
                agentVersion: null,
                isDefault: providers.Count == 0);
            var res = ForgeSettingsStore.SaveProvider(SettingsPath, DataDir, provider, newApiKey: null, setAsDefault: provider.IsDefault);
            if (!res.Ok)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.saveFailed", res.Message);
                return;
            }

            _host?.OnSettingsRefreshRequested();
            RecalculateProviderModelStats();
            _acpManualOpen = false;
            RebuildAcpView();
            _acpStatus = Loc.Instance["providers.acp.savedProbing"];
            await ProbeAcpProviderAsync(provider, AcpToken()).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_acpPanelOpen)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.saveFailed", ex.Message);
            }
        }
        finally
        {
            _acpActionBusy = false;
        }
    }

    [Command]
    private async void AcpProbeConnected(int index)
    {
        await AcpProbeConnectedAsync(index).ConfigureAwait(true);
    }

    private async Task AcpProbeConnectedAsync(int index)
    {
        if (index < 0 || index >= _acpConnectedRows.Count || _acpActionBusy)
        {
            return;
        }

        var providerId = _acpConnectedRows[index].ProviderId;
        var provider = FindEditableProvider(providerId);
        if (provider is null)
        {
            return;
        }

        _acpActionBusy = true;
        try
        {
            await ProbeAcpProviderAsync(provider, AcpToken()).ConfigureAwait(true);
        }
        finally
        {
            _acpActionBusy = false;
        }
    }

    [Command]
    private void AcpRemoveConnected(int index)
    {
        if (index < 0 || index >= _acpConnectedRows.Count || !CanPersist)
        {
            return;
        }

        var providerId = _acpConnectedRows[index].ProviderId;
        var providerName = FindEditableProvider(providerId)?.Name ?? providerId;
        var res = ForgeSettingsStore.DeleteProvider(SettingsPath, DataDir, providerId);
        if (!res.Ok)
        {
            _acpStatus = Loc.Instance.Format("providers.acp.failure", providerName, res.Message);
            return;
        }

        _acpProbeResults.Remove(providerId);
        _host?.OnSettingsRefreshRequested();
        RefreshRemovedProviders();
        RecalculateProviderModelStats();
        RebuildAcpView();
    }

    private async Task ProbeAcpProviderAsync(ForgeEditableProvider provider, CancellationToken ct)
    {
        try
        {
            var result = await EnsureAcpService().ProbeAsync(provider, ct).ConfigureAwait(true);
            if (!_acpPanelOpen)
            {
                return;
            }

            if (result.LoginRequired && result.AuthMethods.Count > 0)
            {
                _acpProbeResults[provider.Id] = result;
            }
            else
            {
                _acpProbeResults.Remove(provider.Id);
            }

            if (result.Ok && result.Models.Count > 0)
            {
                var save = ForgeAcpService.SaveProbedModels(SettingsPath, DataDir, provider, result.Models);
                if (!save.Ok)
                {
                    _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, save.Message);
                    RebuildAcpView();
                    return;
                }

                _host?.OnSettingsRefreshRequested();
                RecalculateProviderModelStats();
            }

            RebuildAcpView();
            if (result.Ok)
            {
                var status = Loc.Instance.Format("providers.acp.probed", provider.Name, TextFormat.Number(result.Models.Count));
                if (result.LoginRequired)
                {
                    status += " " + Loc.Instance["providers.acp.loginHint"];
                }

                _acpStatus = status;
            }
            else
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, result.Error ?? string.Empty) +
                             (result.LoginRequired ? " " + Loc.Instance["providers.acp.loginHint"] : string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            if (_acpPanelOpen)
            {
                _acpProbeResults.Remove(provider.Id);
                RebuildAcpView();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_acpPanelOpen)
            {
                _acpProbeResults.Remove(provider.Id);
                RebuildAcpView();
                _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, ex.Message);
            }
        }
    }

    [Command]
    private async void AcpAuthAction(int actionIndex)
    {
        await AcpAuthActionAsync(actionIndex).ConfigureAwait(true);
    }

    private async Task AcpAuthActionAsync(int actionIndex)
    {
        if (actionIndex < 0 || actionIndex >= _acpAuthActions.Count || _acpActionBusy)
        {
            return;
        }

        var action = _acpAuthActions[actionIndex];
        var provider = FindEditableProvider(action.ProviderId);
        if (provider is null)
        {
            return;
        }

        if (action.Method.Kind == AcpAuthMethodKind.Environment)
        {
            await SaveAcpEnvironmentAsync(provider, action, AcpToken()).ConfigureAwait(true);
            return;
        }

        _acpActionBusy = true;
        try
        {
            if (action.Method.Kind == AcpAuthMethodKind.Agent)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.signingIn", provider.Name);
                await EnsureAcpService().AuthenticateAgentAsync(provider, action.Method.Id, AcpToken()).ConfigureAwait(true);
                _host?.OnSettingsRefreshRequested();
                await ProbeAcpProviderAsync(provider, AcpToken()).ConfigureAwait(true);
            }
            else
            {
                var command = EnsureAcpService().BuildTerminalCommand(provider, action.Method);
                var providerId = provider.Id;
                if (_host is IForgeSettingsShellHost shell &&
                    shell.RunInTerminal(command.Program, command.Environment, () => Post(ProbeAcpAfterTerminalCommand(providerId))))
                {
                    _acpStatus = Loc.Instance.Format("providers.acp.terminalStarted", provider.Name);
                }
                else
                {
                    var program = string.Join(' ', command.Program.Select(QuoteAcpArgument));
                    var message = Loc.Instance.Format("providers.acp.terminalCommand", program);
                    if (command.DisplayEnvironment.Count > 0)
                    {
                        message += " " + Loc.Instance.Format(
                            "providers.acp.terminalEnvironment",
                            string.Join(' ', command.DisplayEnvironment.Select(pair => pair.Key + "=" + QuoteAcpArgument(pair.Value))));
                    }

                    _acpStatus = message;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_acpPanelOpen)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, ex.Message);
            }
        }
        finally
        {
            _acpActionBusy = false;
        }
    }

    [Command]
    private async void ProbeAcpAfterTerminal(string providerId)
    {
        var provider = FindEditableProvider(providerId);
        if (provider is null)
        {
            return;
        }

        await ProbeAcpProviderAsync(provider, AcpToken()).ConfigureAwait(true);
        InvalidateAcpCatalogView();
    }

    [Command]
    private void AcpOpenAuthLink(int actionIndex)
    {
        if (actionIndex < 0 || actionIndex >= _acpAuthActions.Count)
        {
            return;
        }

        var action = _acpAuthActions[actionIndex];
        if (!string.IsNullOrWhiteSpace(action.Link))
        {
            OpenExternalUrl(action.Link);
        }
    }

    private async Task SaveAcpEnvironmentAsync(ForgeEditableProvider provider, AcpAuthActionView action, CancellationToken ct)
    {
        if (_acpActionBusy)
        {
            return;
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in action.Inputs)
        {
            var name = input.Variable.Name;
            if (!AcpEnvironment.IsValidVariableName(name))
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, Loc.Instance["validation.environmentVariable"]);
                return;
            }

            var value = input.Editor.Text.ToString();
            if (value.Length == 0)
            {
                if (input.Variable.Optional)
                {
                    continue;
                }

                var requiredLabel = string.IsNullOrWhiteSpace(input.Variable.Label) ? input.Variable.Name : input.Variable.Label;
                _acpStatus = Loc.Instance.Format("providers.acp.authValueRequired", requiredLabel);
                return;
            }

            if (string.IsNullOrWhiteSpace(value) || value.Contains('\r') || value.Contains('\n') || value.Contains('\0'))
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, Loc.Instance["validation.required"]);
                return;
            }

            values[name] = value;
        }

        if (values.Count == 0)
        {
            var first = action.Inputs.Count > 0 ? action.Inputs[0].Variable : null;
            var name = first is not null && !string.IsNullOrWhiteSpace(first.Label) ? first.Label : first?.Name ?? provider.Name;
            _acpStatus = Loc.Instance.Format("providers.acp.authValueRequired", name);
            return;
        }

        _acpActionBusy = true;
        try
        {
            _acpStatus = Loc.Instance.Format("providers.acp.savingCredentials", provider.Name);
            foreach (var (name, value) in values)
            {
                var res = ForgeSettingsStore.UpsertEncryptedSecret(DataDir, AcpEnvironment.Reference(provider.Id, name), value);
                if (!res.Ok)
                {
                    _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, res.Message);
                    return;
                }
            }

            var environment = ForgeAcpService.ParseEnvironment(provider.AcpEnvironment);
            foreach (var name in values.Keys)
            {
                environment[name] = AcpEnvironment.Placeholder(provider.Id, name);
            }

            var updated = provider with { AcpEnvironment = ForgeAcpService.FormatEnvironment(environment) };
            var save = ForgeSettingsStore.SaveProvider(SettingsPath, DataDir, updated, newApiKey: null, setAsDefault: updated.IsDefault);
            if (!save.Ok)
            {
                _acpStatus = Loc.Instance.Format("providers.acp.failure", provider.Name, save.Message);
                return;
            }

            _host?.OnSettingsRefreshRequested();
            await ProbeAcpProviderAsync(updated, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _acpActionBusy = false;
        }
    }

    private static string QuoteAcpArgument(string value) =>
        string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace) || value.Contains('"')
            ? "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : value;
}
