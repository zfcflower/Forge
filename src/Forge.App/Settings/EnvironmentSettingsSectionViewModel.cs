using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using Forge.App.Localization;
using Forge.App.Preferences;
using Forge.App.Prerequisites;
using Forge.App.ViewModels;

namespace Forge.App.Settings;

/// <summary>
/// The <c>environment</c> settings section: one row per prerequisite the app needs, in the order the probe reports them, and
/// the two things a user can do about a missing one — install it into the data root (no elevation, no PATH edit, no restart)
/// or open the official download page. A download is always confirmed first, shows its progress, and can be cancelled;
/// removing an installed tree stops the extension host first, because Windows will not delete files it is running.
/// </summary>
internal sealed class EnvironmentSettingsSectionViewModel : NotifyingObject, IDisposable, IReloadableSettingsSection
{
    private const string RuntimeDownloadUrl = "https://dotnet.microsoft.com/download/dotnet/11.0";

    private const string GitDownloadUrl = "https://git-scm.com/downloads";

    private const string PowerShellDownloadUrl = "https://github.com/PowerShell/PowerShell/releases";

    private const string GitHubCliDownloadUrl = "https://cli.github.com/";

    private const string PackageDownloadUrl = "https://github.com/zfcflower/Forge/releases/latest";

    private readonly PrerequisiteService service;
    private readonly string installDirectory;
    private readonly int uiThread = Environment.CurrentManagedThreadId;
    private CancellationTokenSource? installCancellation;
    private PendingInstall? pending;
    private bool disposed;
    private bool isInstalling;
    private string installStatus = string.Empty;
    private double progressPercent;

    public EnvironmentSettingsSectionViewModel(PrerequisiteService service, string installDirectory)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        this.service = service;
        this.installDirectory = installDirectory;
        RecheckCommand = new AsyncRelayCommand(_ => service.Refresh());
        ConfirmInstallCommand = new AsyncRelayCommand(InstallAsync, () => !isInstalling);
        DismissInstallCommand = new RelayCommand(() => SetPending(null), () => !isInstalling);
        CancelInstallCommand = new RelayCommand(CancelInstall, () => isInstalling);
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        service.Changed += OnReport;
        Rebuild(service.Current);
    }

    /// <summary>The rows in report order; empty until the first probe lands.</summary>
    public ObservableCollection<EnvironmentRowViewModel> Rows { get; } = [];

    /// <summary>The dependency trees that are currently installed under the data root.</summary>
    public ObservableCollection<InstalledDependencyViewModel> Dependencies { get; } = [];

    /// <summary>
    /// Where this installation keeps its files, plus the services the shell found and any problem reading them: the block
    /// that used to be the <c>paths</c> section. It is filled by the settings page when the section is shown, because the
    /// values come from the composition, not from the probe.
    /// </summary>
    public ObservableCollection<SettingLine> Paths { get; } = [];

    /// <summary>False in the first-run wizard, which shows this page's dependency rows only.</summary>
    public bool HasPaths => Paths.Count > 0;

    /// <summary>Replaces the path rows; the settings page calls this right before it shows the section.</summary>
    /// <param name="lines">The label/value rows, in display order.</param>
    public void ReplacePaths(IReadOnlyList<SettingLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        Paths.Clear();
        foreach (var line in lines)
        {
            Paths.Add(line);
        }

        OnPropertyChanged(nameof(HasPaths));
    }

    public AsyncRelayCommand RecheckCommand { get; }

    public AsyncRelayCommand ConfirmInstallCommand { get; }

    public RelayCommand DismissInstallCommand { get; }

    public RelayCommand CancelInstallCommand { get; }

    public string Title => EnvironmentStrings.EnvironmentSettingsTitle;

    public string Hint => EnvironmentStrings.EnvironmentSettingsHint;

    public string RecheckText => EnvironmentStrings.EnvironmentActionRecheck;

    public string CleanupTitle => EnvironmentStrings.EnvironmentCleanupTitle;

    public string CleanupEmptyText => EnvironmentStrings.EnvironmentCleanupEmpty;

    public bool HasDependencies => Dependencies.Count > 0;

    /// <summary>True when nothing blocking or recommended is missing.</summary>
    public bool IsReady => service.Current.Items.Count > 0 && !service.Current.HasProblems;

    public bool HasRows => Rows.Count > 0;

    public string ReadyText => EnvironmentStrings.EnvironmentSettingsReady;

    public string EmptyText => EnvironmentStrings.EnvironmentSettingsEmpty;

    /// <summary>True while the confirmation card for a download is shown.</summary>
    public bool HasPendingInstall => pending is not null;

    public string PendingTitle => pending is { } value ? value.Title : string.Empty;

    public string PendingUrl => pending is { } value ? value.Url : string.Empty;

    public string PendingTarget => pending is { } value ? EnvironmentStrings.EnvironmentInstallTarget(value.Target) : string.Empty;

    public string PendingSize => pending is { SizeBytes: > 0 } value
        ? EnvironmentStrings.EnvironmentInstallSize(TextFormat.Number(value.SizeBytes / (1024 * 1024)))
        : string.Empty;

    public string InstallText => EnvironmentStrings.EnvironmentInstallStart;

    public string ConfirmText => EnvironmentStrings.EnvironmentInstallConfirm;

    public string DismissText => EnvironmentStrings.EnvironmentInstallCancel;

    public string CancelText => EnvironmentStrings.EnvironmentInstallCancelDownload;

    public bool IsInstalling
    {
        get => isInstalling;
        private set
        {
            if (Set(ref isInstalling, value))
            {
                ConfirmInstallCommand.NotifyCanExecuteChanged();
                DismissInstallCommand.NotifyCanExecuteChanged();
                CancelInstallCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanStartInstall));
            }
        }
    }

    public bool CanStartInstall => !isInstalling;

    /// <summary>One line under the confirm card: preparing, the percentage, verifying, done — or the failure reason.</summary>
    public string InstallStatus
    {
        get => installStatus;
        private set => Set(ref installStatus, value);
    }

    /// <summary>0–100 while a payload is downloading.</summary>
    public double ProgressPercent
    {
        get => progressPercent;
        private set => Set(ref progressPercent, value);
    }

    public void Reload()
    {
        ReloadDependencies();
        _ = service.Refresh();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        installCancellation?.Cancel();
        installCancellation?.Dispose();
        service.Changed -= OnReport;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private void OnReport(EnvironmentReport report)
    {
        if (disposed)
        {
            return;
        }

        // The probe finishes on a pool thread; the rows are UI state and the section may already be gone.
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed)
            {
                Rebuild(report);
            }
        });
    }

    private void Rebuild(EnvironmentReport report)
    {
        Rows.Clear();
        foreach (var item in report.Items)
        {
            Rows.Add(new EnvironmentRowViewModel(
                item,
                installDirectory,
                DownloadUrlFor(item.Kind),
                Open,
                ShowInFolder,
                CanInstall(item.Kind) ? () => BeginInstall(item.Kind) : null));
        }

        ReloadDependencies();
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(HasPendingInstall));
    }

    private void ReloadDependencies()
    {
        Dependencies.Clear();
        foreach (var installed in service.Installed)
        {
            Dependencies.Add(new InstalledDependencyViewModel(installed, RemoveAsync));
        }

        OnPropertyChanged(nameof(HasDependencies));
    }

    private static bool CanInstall(PrerequisiteKind kind) =>
        kind is PrerequisiteKind.DotNetRuntime or PrerequisiteKind.Git;

    private void BeginInstall(PrerequisiteKind kind)
    {
        SetPending(new PendingInstall(
            kind,
            NameOf(kind),
            string.Empty,
            service.InstallDirectory(kind),
            0));
        InstallStatus = EnvironmentStrings.EnvironmentInstallPreparing;
        _ = FillPendingAsync(kind);
    }

    /// <summary>
    /// Puts the payload's own address and size on the confirmation card before anything is downloaded (the catalog read is
    /// cached for the run, so the confirmed install reuses it).
    /// </summary>
    private async Task FillPendingAsync(PrerequisiteKind kind)
    {
        var entry = EntryFor(await service.CatalogAsync(CancellationToken.None).ConfigureAwait(true), kind);
        if (disposed || isInstalling || pending is not { } current || current.Kind != kind)
        {
            return;
        }

        if (entry is null)
        {
            InstallStatus = EnvironmentStrings.EnvironmentInstallNoPayload;
            return;
        }

        SetPending(current with { Url = entry.Url, SizeBytes = entry.SizeBytes });
        InstallStatus = string.Empty;
    }

    private static DependencyEntry? EntryFor(DependencyCatalog catalog, PrerequisiteKind kind) =>
        kind == PrerequisiteKind.DotNetRuntime
            ? catalog.Runtime(DependencyInstaller.Rid)
            : catalog.Tool("git", DependencyInstaller.Rid);

    /// <summary>The confirmed action: install what the catalog offers, then let the re-probe publish the new state.</summary>
    private async Task InstallAsync(CancellationToken ct)
    {
        if (pending is not { } request || isInstalling)
        {
            return;
        }

        IsInstalling = true;
        ProgressPercent = 0;
        installCancellation?.Dispose();
        installCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = installCancellation.Token;
        try
        {
            if (EntryFor(await service.CatalogAsync(token).ConfigureAwait(true), request.Kind) is null)
            {
                InstallStatus = EnvironmentStrings.EnvironmentInstallNoPayload;
                return;
            }

            InstallStatus = EnvironmentStrings.EnvironmentInstallDownloading("0%");
            var progress = new Progress<PayloadProgress>(value =>
            {
                if (value.Total is > 0 and var total)
                {
                    ProgressPercent = Math.Min(100, value.Bytes * 100.0 / total);
                    InstallStatus = EnvironmentStrings.EnvironmentInstallDownloading(TextFormat.Number((long)ProgressPercent) + "%");
                }
            });

            await service.InstallAsync(request.Kind, payload => ((IProgress<PayloadProgress>)progress).Report(payload), token)
                .ConfigureAwait(true);
            ProgressPercent = 100;
            InstallStatus = EnvironmentStrings.EnvironmentInstallDone;
            SetPending(null);
        }
        catch (OperationCanceledException)
        {
            InstallStatus = EnvironmentStrings.EnvironmentInstallCancelled;
        }
        catch (PayloadFetchException exception)
        {
            InstallStatus = EnvironmentStrings.EnvironmentInstallFailed(Describe(exception));
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException)
        {
            // InvalidDataException: the archive (or the manifest's version) was refused by the extraction guards.
            InstallStatus = EnvironmentStrings.EnvironmentInstallFailed(exception.Message);
        }
        finally
        {
            IsInstalling = false;
            ReloadDependencies();
        }
    }

    /// <summary>
    /// Only requests the cancellation: the running install leaves <see cref="IsInstalling"/> in its own <c>finally</c>, so a
    /// second install cannot start while the first is still unwinding (and disposing its token source under it).
    /// </summary>
    private void CancelInstall() => installCancellation?.Cancel();

    private async Task RemoveAsync(InstalledDependencyViewModel installed)
    {
        // The service stops the extension host around a runtime removal; a tree still in use is refused whole and reported.
        try
        {
            await service.RemoveAsync(installed.Model, CancellationToken.None).ConfigureAwait(true);
            InstallStatus = EnvironmentStrings.EnvironmentCleanupDone(TextFormat.Number((installed.Model.Bytes) / (1024 * 1024)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            InstallStatus = EnvironmentStrings.EnvironmentCleanupFailed(exception.Message);
        }
        finally
        {
            ReloadDependencies();
        }
    }

    private static string Describe(PayloadFetchException exception) => exception.Failure switch
    {
        PayloadFailure.Http => EnvironmentStrings.EnvironmentInstallHttp(exception.StatusCode),
        PayloadFailure.TooLarge => EnvironmentStrings.EnvironmentInstallTooLarge,
        PayloadFailure.Empty => EnvironmentStrings.EnvironmentInstallEmpty,
        PayloadFailure.SizeMismatch => EnvironmentStrings.EnvironmentInstallSizeMismatch,
        PayloadFailure.HashMismatch => EnvironmentStrings.EnvironmentInstallHashMismatch,
        _ => exception.Message,
    };

    private void SetPending(PendingInstall? value)
    {
        pending = value;
        OnPropertyChanged(nameof(HasPendingInstall));
        OnPropertyChanged(nameof(PendingTitle));
        OnPropertyChanged(nameof(PendingUrl));
        OnPropertyChanged(nameof(PendingTarget));
        OnPropertyChanged(nameof(PendingSize));
    }

    private static string NameOf(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetRuntime => EnvironmentStrings.EnvironmentItemRuntime,
        PrerequisiteKind.Git => EnvironmentStrings.EnvironmentItemGit,
        _ => EnvironmentStrings.EnvironmentItemJit,
    };

    private static string? DownloadUrlFor(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetRuntime => RuntimeDownloadUrl,
        PrerequisiteKind.Git => GitDownloadUrl,
        PrerequisiteKind.PowerShell => PowerShellDownloadUrl,
        PrerequisiteKind.GitHubCli => GitHubCliDownloadUrl,
        PrerequisiteKind.ExtensionHostComponents => PackageDownloadUrl,
        _ => null,
    };

    /// <summary>Opens a URL or a directory with the shell; the same call the app uses for its other external links.</summary>
    private static void Open(string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true,
            });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // A machine without a browser or a desktop session simply does not open the page; the row keeps its text.
        }
    }

    private void ShowInFolder(string directory)
    {
        if (Directory.Exists(directory))
        {
            Open(directory);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (disposed || Environment.CurrentManagedThreadId != uiThread)
        {
            return;
        }

        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(RecheckText));
        OnPropertyChanged(nameof(ReadyText));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(CleanupTitle));
        OnPropertyChanged(nameof(CleanupEmptyText));
        OnPropertyChanged(nameof(InstallText));
        OnPropertyChanged(nameof(ConfirmText));
        OnPropertyChanged(nameof(DismissText));
        OnPropertyChanged(nameof(CancelText));
        Rebuild(service.Current);
    }

    private sealed record PendingInstall(PrerequisiteKind Kind, string Title, string Url, string Target, long SizeBytes);
}

/// <summary>One prerequisite as the section shows it: the finding, what it costs, and the buttons that are actually useful for it.</summary>
internal sealed class EnvironmentRowViewModel
{
    public EnvironmentRowViewModel(
        PrerequisiteItem item,
        string installDirectory,
        string? downloadUrl,
        Action<string> open,
        Action<string> showInFolder,
        Action? install)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(showInFolder);

        IsReady = item.State == PrerequisiteState.Ready;
        IsBlocking = item.Level == PrerequisiteLevel.Blocking && !IsReady;
        Title = NameOf(item.Kind);
        StateText = StateOf(item.State);
        LevelText = LevelOf(item.Level);
        Impact = ImpactOf(item.Kind);
        Required = item.Kind switch
        {
            PrerequisiteKind.DotNetRuntime => EnvironmentStrings.EnvironmentSettingsRequired("11.0+"),
            PrerequisiteKind.Git => EnvironmentStrings.EnvironmentSettingsRequired("2.25+"),
            _ => string.Empty,
        };

        var detail = new List<string>(3);
        if (!item.Detail.IsEmpty)
        {
            detail.Add(item.Detail.Resolve());
        }

        if (item.Path is { Length: > 0 } path)
        {
            detail.Add(EnvironmentStrings.EnvironmentSettingsUsing((item.Version is { Length: > 0 } version ? version + " · " : string.Empty) + path));
        }
        else if (item.Version is { Length: > 0 } onlyVersion)
        {
            detail.Add(EnvironmentStrings.EnvironmentSettingsUsing(onlyVersion));
        }

        if (!IsReady && item.Searched.Count > 0)
        {
            var shown = item.Searched.Take(4).ToList();
            var text = string.Join(" · ", shown);
            if (item.Searched.Count > shown.Count)
            {
                text += " · …";
            }

            detail.Add(EnvironmentStrings.EnvironmentSettingsSearched(text));
        }

        Detail = string.Join(Environment.NewLine, detail);

        InstallCommand = install is null ? null : new RelayCommand(install);
        DownloadCommand = downloadUrl is { Length: > 0 } url ? new RelayCommand(() => open(url)) : null;
        OpenFolderCommand = item.Kind == PrerequisiteKind.ExtensionHostComponents
            ? new RelayCommand(() => showInFolder(installDirectory))
            : null;
    }

    public string Title { get; }

    public string StateText { get; }

    public string LevelText { get; }

    public string Required { get; }

    public string Impact { get; }

    public string Detail { get; }

    public bool IsReady { get; }

    public bool IsBlocking { get; }

    public bool HasRequired => Required.Length > 0;

    public bool HasDetail => Detail.Length > 0;

    public string InstallText => EnvironmentStrings.EnvironmentInstallStart;

    public string DownloadText => EnvironmentStrings.EnvironmentActionDownload;

    public string OpenFolderText => EnvironmentStrings.EnvironmentActionOpenFolder;

    public RelayCommand? InstallCommand { get; }

    public RelayCommand? DownloadCommand { get; }

    public RelayCommand? OpenFolderCommand { get; }

    public bool HasInstall => InstallCommand is not null && !IsReady;

    public bool HasDownload => DownloadCommand is not null;

    public bool HasOpenFolder => OpenFolderCommand is not null;

    private static string NameOf(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.ExtensionHostComponents => EnvironmentStrings.EnvironmentItemJit,
        PrerequisiteKind.DotNetRuntime => EnvironmentStrings.EnvironmentItemRuntime,
        PrerequisiteKind.Git => EnvironmentStrings.EnvironmentItemGit,
        PrerequisiteKind.PowerShell => EnvironmentStrings.EnvironmentItemPwsh,
        PrerequisiteKind.GitHubCli => EnvironmentStrings.EnvironmentItemGh,
        _ => EnvironmentStrings.EnvironmentItemFonts,
    };

    private static string StateOf(PrerequisiteState state) => state switch
    {
        PrerequisiteState.Ready => EnvironmentStrings.EnvironmentStateReady,
        PrerequisiteState.NotOnPath => EnvironmentStrings.EnvironmentStateNotOnPath,
        PrerequisiteState.TooOld => EnvironmentStrings.EnvironmentStateTooOld,
        PrerequisiteState.Unusable => EnvironmentStrings.EnvironmentStateUnusable,
        PrerequisiteState.Unknown => EnvironmentStrings.EnvironmentStateUnknown,
        _ => EnvironmentStrings.EnvironmentStateNotInstalled,
    };

    private static string LevelOf(PrerequisiteLevel level) => level switch
    {
        PrerequisiteLevel.Blocking => EnvironmentStrings.EnvironmentLevelBlocking,
        PrerequisiteLevel.Recommended => EnvironmentStrings.EnvironmentLevelRecommended,
        _ => EnvironmentStrings.EnvironmentLevelOptional,
    };

    private static string ImpactOf(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.ExtensionHostComponents => EnvironmentStrings.EnvironmentImpactJit,
        PrerequisiteKind.DotNetRuntime => EnvironmentStrings.EnvironmentImpactRuntime,
        PrerequisiteKind.Git => EnvironmentStrings.EnvironmentImpactGit,
        PrerequisiteKind.PowerShell => EnvironmentStrings.EnvironmentImpactPwsh,
        PrerequisiteKind.GitHubCli => EnvironmentStrings.EnvironmentImpactGh,
        _ => EnvironmentStrings.EnvironmentImpactFonts,
    };
}

/// <summary>One installed tree in the cleanup list.</summary>
internal sealed class InstalledDependencyViewModel
{
    public InstalledDependencyViewModel(InstalledDependency model, Func<InstalledDependencyViewModel, Task> remove)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(remove);
        Model = model;
        Caption = model.Label + " " + model.Version;
        SizeText = EnvironmentStrings.EnvironmentCleanupSize(TextFormat.Number(model.Bytes / (1024 * 1024)));
        RemoveCommand = new AsyncRelayCommand(_ => remove(this));
    }

    public InstalledDependency Model { get; }

    public string Caption { get; }

    public string SizeText { get; }

    public string RemoveText => EnvironmentStrings.EnvironmentCleanupRemove;

    public AsyncRelayCommand RemoveCommand { get; }
}
