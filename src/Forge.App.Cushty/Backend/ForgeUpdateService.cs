using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Forge.Core.Storage;
using Forge.Logging;

using Forge.App.Localization;

namespace Forge.App.Cushty.Backend;

internal readonly record struct ForgeUpdateDownloadProgress(long BytesRead, long? TotalBytes);

internal enum ForgeUpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    SkippedDevBuild,
    Failed,
}

internal sealed record ForgeUpdateOffer(string Version, string ReleasedAt, string Notes, string PackagePath, long SizeBytes);

internal sealed record ForgeUpdateInstallOutcome(bool Started, LocText Message);

internal sealed record ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus Status, ForgeUpdateOffer? Offer, LocText Message);

/// <summary>
/// Mirror of <c>Forge.App.Services.UpdateService</c> for the Cushty settings window: manifest check, staging under
/// <c>&lt;data&gt;/updates/&lt;version&gt;/</c>, automatic schedule pump, and install-and-restart through the ported applier.
/// </summary>
internal sealed class ForgeUpdateService : IDisposable
{
    private const string LastCheckStateKey = "updates.lastCheck";
    private const int LastCheckStateVersion = 1;
    private const string StatusUpToDate = "up-to-date";
    private const string StatusAvailable = "available";
    private const string StatusDevBuild = "dev-build";
    private static readonly TimeSpan DefaultAutoCheckPeriod = TimeSpan.FromHours(1);
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(30);
    private const long MaxDownloadBytes = 2L * 1024 * 1024 * 1024;
    private const int BufferSize = 64 * 1024;

    private readonly HttpClient http;
    private readonly string dataDir;
    private readonly string updatesRoot;
    private readonly string currentVersion;
    private readonly Func<string> manifestUrl;
    private readonly Func<string> channel;
    private readonly Func<string> checkFrequency;
    private readonly string rid = RuntimeInformation.RuntimeIdentifier;
    private readonly TimeProvider time = TimeProvider.System;
    private readonly TimeSpan autoCheckPeriod = DefaultAutoCheckPeriod;
    private readonly string installDirectory;
    private readonly Lock gate = new();
    private readonly SemaphoreSlim checkGate = new(1, 1);
    private string? stagedPackagePath;
    private ForgeUpdateOffer? stagedOffer;
    private CancellationTokenSource? autoCts;
    private Task? autoLoop;
    private int started;
    private int disposed;

    public ForgeUpdateService(
        string dataDir,
        string currentVersion,
        Func<string> manifestUrl,
        Func<string> channel,
        Func<string> checkFrequency,
        HttpMessageHandler? handler = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        this.dataDir = dataDir;
        updatesRoot = Path.GetFullPath(Path.Combine(dataDir, "updates"));
        this.currentVersion = currentVersion;
        this.manifestUrl = manifestUrl;
        this.channel = channel;
        this.checkFrequency = checkFrequency;
        http = handler is null
            ? new HttpClient(ForgeNetworkRuntime.Stack.CreateHandler(new Forge.Abstractions.NetworkHandlerOptions
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            }), disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        http.Timeout = Timeout.InfiniteTimeSpan;
        installDirectory = UpdateApplyPaths.TrimSeparator(AppContext.BaseDirectory);
    }

    public string CurrentVersion => currentVersion;

    public string? StagedPackagePath
    {
        get
        {
            lock (gate)
            {
                return stagedPackagePath;
            }
        }
    }

    public ForgeUpdateOffer? StagedOffer
    {
        get
        {
            lock (gate)
            {
                return stagedOffer;
            }
        }
    }

    public void Start()
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(dataDir))
        {
            return;
        }

        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            return;
        }

        autoCts = new CancellationTokenSource();
        autoLoop = Task.Run(() => AutoCheckLoopAsync(autoCts.Token));
    }

    public async Task<ForgeUpdateCheckOutcome> CheckForUpdateAsync(
        bool manual,
        CancellationToken ct,
        Action<ForgeUpdateDownloadProgress>? progress = null)
    {
        if (!await checkGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.checkBusy"));
        }

        try
        {
            return await CheckAndRecordAsync(manual, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            checkGate.Release();
        }
    }

    private async Task<ForgeUpdateCheckOutcome> CheckAndRecordAsync(
        bool manual,
        Action<ForgeUpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (!manual && UpdateVersion.IsDevBuild(currentVersion))
        {
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.SkippedDevBuild,
                null,
                new LocText("updates.result.devBuild", [currentVersion]));
        }

        var url = manifestUrl().Trim();
        if (url.Length == 0)
        {
            return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.manifestUrlEmpty"));
        }

        if (!IsUsableManifestUrl(url))
        {
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.Failed,
                null,
                new LocText("updates.error.manifestUrlInvalid", [url]));
        }

        ForgeUpdateCheckOutcome outcome;
        try
        {
            outcome = await CheckAsync(url, channel(), currentVersion, progress, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsUnusableAddress(exception))
        {
            outcome = new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.Failed,
                null,
                new LocText("updates.error.manifestUrlInvalid", [url]));
        }

        await RecordCheckAsync(outcome, ct).ConfigureAwait(false);
        return outcome;
    }

    private static bool IsUsableManifestUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsUnusableAddress(Exception exception) =>
        exception is InvalidOperationException or UriFormatException or NotSupportedException;

    public async Task RunAutoCheckIfDueAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(dataDir))
        {
            return;
        }

        if (!await checkGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var lastCheck = await ReadLastCheckAsync(ct).ConfigureAwait(false);
            if (!UpdateSchedule.ShouldCheck(checkFrequency(), lastCheck?.CheckedAt, lastCheck?.Status, time.GetUtcNow()))
            {
                return;
            }

            await CheckAndRecordAsync(manual: false, progress: null, ct).ConfigureAwait(false);
        }
        finally
        {
            checkGate.Release();
        }
    }

    public void OpenDownloadLocation()
    {
        string? path;
        lock (gate)
        {
            path = stagedPackagePath;
        }

        var target = string.IsNullOrEmpty(path) ? updatesRoot : path;
        var directory = Directory.Exists(target) ? target : Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + directory + "\"", UseShellExecute = true }
            : OperatingSystem.IsMacOS()
                ? new ProcessStartInfo { FileName = "open", Arguments = "\"" + directory + "\"", UseShellExecute = true }
                : new ProcessStartInfo { FileName = "xdg-open", Arguments = "\"" + directory + "\"", UseShellExecute = true };
        try
        {
            using var process = Process.Start(start);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            ForgeLog.Warn("updates", "opening the download location failed: " + exception.Message);
        }
    }

    public async Task<DateTimeOffset?> GetLastCheckAsync(CancellationToken ct)
    {
        var last = await ReadLastCheckAsync(ct).ConfigureAwait(false);
        return last?.CheckedAt;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        autoCts?.Cancel();
        autoCts?.Dispose();
        autoCts = null;
        autoLoop = null;
        http.Dispose();
    }

    private async Task<ForgeUpdateCheckOutcome> CheckAsync(
        string url,
        string channelToken,
        string current,
        Action<ForgeUpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        UpdateManifest? manifest;
        using (var request = new HttpRequestMessage(HttpMethod.Get, url))
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(ManifestTimeout);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.manifestTimeout"));
            }
            catch (HttpRequestException exception)
            {
                return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.network", [exception.Message]));
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    return new ForgeUpdateCheckOutcome(
                        ForgeUpdateCheckStatus.Failed,
                        null,
                        new LocText("updates.error.manifestHttp", [((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)]));
                }

                byte[]? payload;
                try
                {
                    payload = await ReadBoundedAsync(response.Content, UpdateManifestParser.MaxBytes, deadline.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.manifestTimeout"));
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException)
                {
                    return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.network", [exception.Message]));
                }

                if (payload is null)
                {
                    return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, new LocText("updates.error.manifestTooLarge"));
                }

                if (!UpdateManifestParser.TryParse(payload, out manifest, out var parseError))
                {
                    return new ForgeUpdateCheckOutcome(
                        ForgeUpdateCheckStatus.Failed,
                        null,
                        new LocText("updates.error.badManifest", [parseError ?? string.Empty]));
                }
            }
        }

        var selected = manifest.Channel(channelToken);
        if (selected is null)
        {
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.UpToDate,
                null,
                new LocText("updates.result.channelMissing", [channelToken]));
        }

        var comparison = UpdateVersion.Compare(current, selected.Version);
        if (comparison is null)
        {
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.Failed,
                null,
                new LocText("updates.error.badVersion", [selected.Version]));
        }

        if (comparison.Value <= 0)
        {
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.UpToDate,
                null,
                new LocText("updates.result.upToDate", [current]));
        }

        if (selected.Package(rid) is not { } package)
        {
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.Failed,
                null,
                new LocText("updates.error.noPackage", [selected.Version, rid]));
        }

        try
        {
            var offer = await DownloadAndStageAsync(selected, package, progress, ct).ConfigureAwait(false);
            return new ForgeUpdateCheckOutcome(
                ForgeUpdateCheckStatus.UpdateAvailable,
                offer,
                new LocText("updates.result.available", [offer.Version, TextFormat.Number(offer.SizeBytes)]));
        }
        catch (ForgeUpdateFailureException failure)
        {
            return new ForgeUpdateCheckOutcome(ForgeUpdateCheckStatus.Failed, null, failure.Text);
        }
    }

    private async Task<ForgeUpdateOffer> DownloadAndStageAsync(
        UpdateChannel channel,
        UpdatePackage package,
        Action<ForgeUpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        var versionDirectory = VersionDirectory(channel.Version);
        var targetDirectory = Path.Combine(updatesRoot, versionDirectory);
        var fileName = FileNameFromUrl(package.Url, channel.Version, rid);
        var targetPath = Path.Combine(targetDirectory, fileName);
        var tempPath = targetPath + ".tmp";

        using var request = new HttpRequestMessage(HttpMethod.Get, package.Url);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DownloadTimeout);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ForgeUpdateFailureException(new LocText("updates.error.downloadTimeout"));
        }
        catch (HttpRequestException exception)
        {
            throw new ForgeUpdateFailureException(new LocText("updates.error.network", [exception.Message]));
        }

        var downloadedBytes = 0L;
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new ForgeUpdateFailureException(
                    new LocText("updates.error.downloadHttp", [((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)]));
            }

            var declared = response.Content.Headers.ContentLength;
            if (declared is { } length && package.SizeBytes > 0 && length > package.SizeBytes)
            {
                throw new ForgeUpdateFailureException(
                    new LocText("updates.error.downloadTooLarge", [TextFormat.Number(package.SizeBytes)]));
            }

            Directory.CreateDirectory(targetDirectory);
            ClearStaleTempFiles(targetDirectory);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                await using var source = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await using var destination = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    BufferSize,
                    useAsync: true);
                var buffer = new byte[BufferSize];
                while (true)
                {
                    var read = await source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    downloadedBytes += read;
                    if (downloadedBytes > MaxDownloadBytes)
                    {
                        throw new ForgeUpdateFailureException(
                            new LocText("updates.error.downloadTooLarge", [TextFormat.Number(MaxDownloadBytes)]));
                    }

                    if (package.SizeBytes > 0 && downloadedBytes > package.SizeBytes)
                    {
                        throw new ForgeUpdateFailureException(
                            new LocText("updates.error.downloadTooLarge", [TextFormat.Number(package.SizeBytes)]));
                    }

                    hash.AppendData(buffer.AsSpan(0, read));
                    await destination.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                    progress?.Invoke(new ForgeUpdateDownloadProgress(
                        downloadedBytes,
                        declared ?? (package.SizeBytes > 0 ? package.SizeBytes : null)));
                }

                await destination.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryDelete(tempPath);
                throw new ForgeUpdateFailureException(new LocText("updates.error.downloadTimeout"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
                                              or InvalidOperationException or NotSupportedException)
            {
                TryDelete(tempPath);
                throw new ForgeUpdateFailureException(new LocText("updates.error.downloadFailed", [exception.Message]));
            }
            catch
            {
                TryDelete(tempPath);
                throw;
            }

            if (package.SizeBytes > 0 && downloadedBytes != package.SizeBytes)
            {
                TryDelete(tempPath);
                throw new ForgeUpdateFailureException(
                    new LocText("updates.error.sizeMismatch", [TextFormat.Number(downloadedBytes), TextFormat.Number(package.SizeBytes)]));
            }

            if (downloadedBytes == 0)
            {
                TryDelete(tempPath);
                throw new ForgeUpdateFailureException(new LocText("updates.error.emptyPackage"));
            }

            var actualHash = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (!string.Equals(actualHash, package.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(tempPath);
                throw new ForgeUpdateFailureException(new LocText("updates.error.hashMismatch"));
            }

            ClearStagingExcept(targetDirectory);
            File.Move(tempPath, targetPath, overwrite: true);
        }

        var offer = new ForgeUpdateOffer(channel.Version, channel.ReleasedAt, channel.Notes, targetPath, downloadedBytes);
        lock (gate)
        {
            stagedPackagePath = targetPath;
            stagedOffer = offer;
        }

        return offer;
    }

    public async Task<ForgeUpdateInstallOutcome> InstallAndRestartAsync(CancellationToken ct)
    {
        var offer = StagedOffer;
        if (offer is null)
        {
            return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorNothingStaged"));
        }

        if (!UpdateApplyPaths.TryVersionToken(offer.Version, out var version))
        {
            return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorVersion", [offer.Version]));
        }

        if (!await checkGate.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
        {
            return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorBusy"));
        }

        try
        {
            offer = StagedOffer;
            if (offer is null || !string.Equals(offer.Version, version, StringComparison.Ordinal))
            {
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorNothingStaged"));
            }

            if (!File.Exists(offer.PackagePath))
            {
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorPackageMissing", [offer.PackagePath]));
            }

            var payload = UpdateApplyPaths.PayloadDirectory(Path.GetDirectoryName(offer.PackagePath)!);
            try
            {
                await Task.Run(() =>
                {
                    if (Directory.Exists(payload))
                    {
                        Directory.Delete(payload, recursive: true);
                    }

                    UpdatePackages.Extract(offer.PackagePath, payload);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ForgeLog.Warn("updates", "unpacking '" + offer.PackagePath + "' failed: " + exception.Message);
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorUnpack", [exception.Message]));
            }

            var executable = UpdateApplyPaths.AppExecutable(payload);
            if (!File.Exists(executable))
            {
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorNoExecutable", [UpdateApplyPaths.AppExecutableName]));
            }

            var request = new UpdateApplyRequest(Environment.ProcessId, installDirectory, payload, version);
            if (!UpdateApplyRequest.TryParse(request.ToArguments(), DataRoot, out var validated, out var refusal))
            {
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorRefused", [refusal ?? string.Empty]));
            }

            var start = UpdateApplierHost.CreateStartInfo(DataRoot, validated!.StagingDirectory, validated.ToArguments(), out var error);
            if (start is null)
            {
                ForgeLog.Warn("updates", "preparing the update applier from '" + validated.StagingDirectory + "' failed: " + error);
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorStart", [executable]));
            }

            try
            {
                using var process = Process.Start(start);
                if (process is null)
                {
                    return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorStart", [executable]));
                }

                ForgeLog.Info("updates", "started the update applier '" + start.FileName + "' (pid " + process.Id.ToString(CultureInfo.InvariantCulture) + ")");
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                ForgeLog.Warn("updates", "starting the update applier '" + start.FileName + "' failed: " + exception.Message);
                return new ForgeUpdateInstallOutcome(false, new LocText("updates.install.errorStart", [executable]));
            }

            return new ForgeUpdateInstallOutcome(true, new LocText("updates.install.started", [version]));
        }
        finally
        {
            checkGate.Release();
        }
    }

    private string DataRoot => Path.GetDirectoryName(updatesRoot) ?? updatesRoot;

    private void ClearStagingExcept(string keepDirectory)
    {
        Directory.CreateDirectory(updatesRoot);
        foreach (var child in Directory.GetDirectories(updatesRoot))
        {
            if (string.Equals(child, keepDirectory, StringComparison.Ordinal))
            {
                continue;
            }

            if (Path.GetFileName(child).StartsWith(UpdateApplyPaths.ApplierPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            TryDeleteDirectory(child);
        }
    }

    private static void ClearStaleTempFiles(string directory)
    {
        foreach (var file in Directory.GetFiles(directory))
        {
            if (file.EndsWith(".tmp", StringComparison.Ordinal))
            {
                TryDelete(file);
            }
        }
    }

    private static string VersionDirectory(string version)
    {
        if (version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ForgeUpdateFailureException(new LocText("updates.error.badVersion", [version]));
        }

        return version;
    }

    private static string FileNameFromUrl(string url, string version, string rid)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var name = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return "Forge-" + version + "-" + rid;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("updates", "staging cleanup failed for '" + path + "': " + exception.Message);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("updates", "staging cleanup failed for '" + path + "': " + exception.Message);
        }
    }

    private async Task RecordCheckAsync(ForgeUpdateCheckOutcome outcome, CancellationToken ct)
    {
        if (outcome.Status == ForgeUpdateCheckStatus.SkippedDevBuild || string.IsNullOrWhiteSpace(dataDir))
        {
            return;
        }

        try
        {
            using var store = new SqliteUiStateStore(dataDir);
            var json = "{\"checkedAt\":\"" + time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture) +
                       "\",\"status\":\"" + StatusToken(outcome.Status) + "\",\"offeredVersion\":" +
                       (outcome.Offer is { } offer ? "\"" + JsonEscape(offer.Version) + "\"" : "null") + "}";
            await store.PutAsync(LastCheckStateKey, LastCheckStateVersion, json, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("updates", "recording the last update check failed: " + exception.Message);
        }
    }

    private readonly record struct LastCheck(DateTimeOffset CheckedAt, string? Status);

    private async Task<LastCheck?> ReadLastCheckAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return null;
        }

        try
        {
            using var store = new SqliteUiStateStore(dataDir);
            var entry = await store.GetAsync(LastCheckStateKey, ct).ConfigureAwait(false);
            if (entry is null)
            {
                return null;
            }

            using var document = System.Text.Json.JsonDocument.Parse(entry.Json);
            if (!document.RootElement.TryGetProperty("checkedAt", out var checkedAt) ||
                checkedAt.ValueKind != System.Text.Json.JsonValueKind.String ||
                !DateTimeOffset.TryParse(
                    checkedAt.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var parsed))
            {
                return null;
            }

            var status = document.RootElement.TryGetProperty("status", out var statusElement) &&
                         statusElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? statusElement.GetString()
                : null;
            return new LastCheck(parsed, status);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("updates", "reading the last update check failed: " + exception.Message);
            return null;
        }
    }

    private static string StatusToken(ForgeUpdateCheckStatus status) => status switch
    {
        ForgeUpdateCheckStatus.UpToDate => StatusUpToDate,
        ForgeUpdateCheckStatus.UpdateAvailable => StatusAvailable,
        ForgeUpdateCheckStatus.SkippedDevBuild => StatusDevBuild,
        _ => UpdateSchedule.FailedStatus,
    };

    private static string JsonEscape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    private async Task AutoCheckLoopAsync(CancellationToken ct)
    {
        if (!await PumpTickAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        using var timer = new PeriodicTimer(autoCheckPeriod);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!await PumpTickAsync(ct).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> PumpTickAsync(CancellationToken ct)
    {
        try
        {
            await RunAutoCheckIfDueAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ForgeLog.Warn("updates", "the automatic update check failed: " + exception.Message);
            return true;
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var capacity = 0;
        if (content.Headers.ContentLength is { } declared)
        {
            if (declared > maxBytes)
            {
                return null;
            }

            if (declared > 0)
            {
                capacity = (int)Math.Min(declared, Math.Min(maxBytes, int.MaxValue));
            }
        }

        using var output = new MemoryStream(capacity);
        var buffer = new byte[BufferSize];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToArray();
            }

            if (output.Length + read > maxBytes)
            {
                return null;
            }

            output.Write(buffer, 0, read);
        }
    }

    private sealed class ForgeUpdateFailureException(LocText text) : Exception(text.Resolve())
    {
        public LocText Text { get; } = text;
    }
}
