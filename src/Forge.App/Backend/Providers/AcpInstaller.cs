using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forge.Acp;
using Forge.Acp.Registry;
using Forge.App.Backend.Prerequisites;
using Forge.App.Backend.Updates;

namespace Forge.App.Backend.Providers;

/// <summary>The marker an installed ACP agent writes beside its files: id, version, executable and integrity.</summary>
internal sealed class AcpInstallMarker
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("arguments")]
    public List<string>? Arguments { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("installedAt")]
    public DateTimeOffset InstalledAt { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AcpInstallMarker))]
internal sealed partial class AcpInstallJsonContext : JsonSerializerContext
{
}

/// <summary>Progress of one ACP installation: the stage (fetch/extract/verify) and the bytes of the archive so far.</summary>
internal sealed record AcpInstallProgress(string Stage, long Bytes, long? Total);

/// <summary>What one install produced: where the executable landed, which arguments start it and the environment it declared.</summary>
internal sealed record AcpInstallResult(
    string Command,
    IReadOnlyList<string> Arguments,
    string? Version,
    IReadOnlyDictionary<string, string?> Environment);

/// <summary>One agent already unpacked under the data root, as its marker records it.</summary>
internal sealed record AcpInstalledAgent(string Id, string Version, string Platform, AcpInstallMarker Marker, string Directory);

/// <summary>
/// Installs and updates ACP registry agents under <c>&lt;data root&gt;/acp/agents/&lt;id&gt;/&lt;version&gt;/&lt;platform&gt;</c>.
/// <para>Everything it leans on already exists and is reused rather than re-implemented: the download
/// is <see cref="PayloadFetcher"/> (streaming, SHA-256 while downloading, size cap, cancellation), the unpacking is
/// <see cref="UpdatePackages.Extract(string, string)"/> (no absolute paths, no <c>..</c>, no links or devices, entry/size/ratio
/// bounds), and staging plus one atomic rename is the same pattern <see cref="DependencyInstaller"/> uses. A <c>npx</c> or
/// <c>uvx</c> entry downloads nothing: it only answers the runner command, and says so when the runner is missing.
/// </para>
/// </summary>
internal sealed class AcpInstaller
{
    private readonly HttpClient http;
    private readonly string root;
    private AcpRegistryClient? registryClient;

    /// <param name="http">The HTTP client the download runs on (a plain client: <see cref="PayloadFetcher"/> owns every guard).</param>
    /// <param name="userDataDirectory">The app's data root; the tree lives under <c>acp/</c>.</param>
    public AcpInstaller(HttpClient http, string userDataDirectory)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataDirectory);
        this.http = http;
        root = Path.Combine(Path.GetFullPath(userDataDirectory), "acp");
    }

    /// <summary>Where the cached registry document lives (the registry client keeps it fresh for six hours).</summary>
    public string RegistryCachePath => Path.Combine(root, "registry.json");

    /// <summary>Where agent icons are cached (bounded by <see cref="MaxIconBytes"/>).</summary>
    public string IconsDirectory => Path.Combine(root, "icons");

    /// <summary>The largest icon this app caches; a larger body is ignored.</summary>
    public const long MaxIconBytes = 512 * 1024;

    private string AgentsDirectory => Path.Combine(root, "agents");

    private string StagingDirectory => Path.Combine(root, ".staging");

    /// <summary>Shared registry client preserving in-memory cache and ETag across dialog opens.</summary>
    public AcpRegistryClient RegistryClient =>
        Volatile.Read(ref registryClient)
        ?? Interlocked.CompareExchange(ref registryClient, new AcpRegistryClient(http, RegistryCachePath), null)
        ?? registryClient!;

    /// <summary>Creates a fresh registry client over this installation's cache path (for tests with custom clocks).</summary>
    public AcpRegistryClient CreateRegistryClient(TimeProvider? time = null) =>
        new(http, RegistryCachePath, time);

    /// <summary>
    /// Installs (or replaces) one registry entry for <paramref name="platform"/> and returns the command to store in the
    /// provider. A verified binary is preferred; a runner (<c>npx</c>/<c>uvx</c>) is used next when its executable is on
    /// PATH; an unverified binary is only installed when <paramref name="allowUnverified"/> explicitly confirms it. A failed
    /// download, a checksum mismatch or a broken archive removes the staging tree and leaves any earlier installed version
    /// untouched.
    /// </summary>
    public async Task<AcpInstallResult> InstallAsync(
        AcpRegistryEntry entry,
        string platform,
        bool allowUnverified,
        Action<AcpInstallProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);

        var distribution = entry.Distribution;
        if (distribution.Binary is { IsVerified: true } verified)
        {
            // A verified archive this build cannot unpack still falls back to an available runner rather than blocking sign-in.
            if (!string.IsNullOrWhiteSpace(verified.Url)
                && !TryPayloadSuffix(UrlPath(verified.Url), out _)
                && distribution.Runner is { } fallback
                && LocateOnPath(fallback.Command) is { } fallbackPath)
            {
                return new AcpInstallResult(fallbackPath, fallback.Arguments, entry.Version, fallback.Environment);
            }

            return await InstallBinaryAsync(entry, verified, platform, progress, ct).ConfigureAwait(false);
        }

        if (distribution.Runner is { } runner && LocateOnPath(runner.Command) is { } runnerPath)
        {
            return new AcpInstallResult(runnerPath, runner.Arguments, entry.Version, runner.Environment);
        }

        if (distribution.Binary is { } binary)
        {
            if (!allowUnverified)
            {
                // Only corruption is guarded against, and that guard is the checksum: an entry without one is refused
                // rather than run unverified unless the caller explicitly confirmed it.
                var runnerNote = distribution.Runner is { } unavailable
                    ? $" and {unavailable.Command} was not found on PATH"
                    : string.Empty;
                throw new AcpInstallException(
                    $"The registry entry '{entry.Id}' carries no SHA-256 for {platform}{runnerNote}; refusing an unverified download.");
            }

            return await InstallBinaryAsync(entry, binary, platform, progress, ct).ConfigureAwait(false);
        }

        if (distribution.Runner is { } missing)
        {
            throw new AcpInstallException(
                $"{missing.Command} was not found on PATH; install {(missing.Kind == AcpInstallKind.Npx ? "Node.js" : "uv")} and try again.");
        }

        throw new AcpInstallException($"The registry entry '{entry.Id}' has no distribution for {platform}.");
    }

    private async Task<AcpInstallResult> InstallBinaryAsync(
        AcpRegistryEntry entry,
        AcpBinaryTarget target,
        string platform,
        Action<AcpInstallProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target.Url))
        {
            throw new AcpInstallException($"The registry entry '{entry.Id}' has no download URL for {platform}.");
        }

        var relativeCommand = string.IsNullOrWhiteSpace(target.Command)
            ? null
            : NormalizeRelative(target.Command, entry.Id);
        var urlPath = UrlPath(target.Url);
        var suffix = PayloadSuffix(urlPath, entry.Id);

        Directory.CreateDirectory(StagingDirectory);
        var staging = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var archive = Path.Combine(staging, suffix.Length == 0 ? "download" : "download" + suffix);
            var payload = new DependencyEntry(
                entry.Version,
                target.Url,
                target.IsVerified ? target.Sha256 : string.Empty,
                0,
                []);
            long size;
            try
            {
                size = await PayloadFetcher.FetchAsync(
                        http,
                        payload,
                        archive,
                        p => progress?.Invoke(new AcpInstallProgress("download", p.Bytes, p.Total)),
                        ct)
                    .ConfigureAwait(false);
            }
            catch (PayloadFetchException exception)
            {
                throw new AcpInstallException(exception.Failure switch
                {
                    PayloadFailure.HashMismatch => $"The downloaded archive for '{entry.Id}' failed its SHA-256 check.",
                    PayloadFailure.Http => $"Downloading '{entry.Id}' failed with HTTP {exception.StatusCode}.",
                    PayloadFailure.TooLarge => $"The archive for '{entry.Id}' is larger than the installer accepts.",
                    PayloadFailure.Empty => $"The archive for '{entry.Id}' was empty.",
                    _ => $"Downloading '{entry.Id}' failed: {exception.Message}",
                });
            }

            progress?.Invoke(new AcpInstallProgress("extract", 0, null));
            var extracted = Path.Combine(staging, "tree");
            Directory.CreateDirectory(extracted);
            string? stagedExecutable = null;
            try
            {
                switch (suffix)
                {
                    case "":
                        stagedExecutable = StageRawExecutable(archive, extracted, relativeCommand ?? FileNameOf(urlPath, stripGzip: false, entry.Id), entry.Id);
                        break;
                    case ".gz":
                        stagedExecutable = StageGzipExecutable(archive, extracted, relativeCommand ?? FileNameOf(urlPath, stripGzip: true, entry.Id), entry.Id);
                        break;
                    default:
                        UpdatePackages.Extract(archive, extracted);
                        break;
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new AcpInstallException($"The archive for '{entry.Id}' could not be unpacked: {exception.Message}");
            }

            var executable = stagedExecutable ?? ResolveExecutable(extracted, relativeCommand, entry.Id);
            EnsureExecutable(executable);
            var agentsRoot = Path.GetFullPath(AgentsDirectory);
            var installDirectory = Path.GetFullPath(Path.Combine(
                agentsRoot,
                SafeSegment(entry.Id),
                SafeSegment(string.IsNullOrWhiteSpace(entry.Version) ? "0" : entry.Version),
                SafeSegment(platform)));
            if (!UpdateApplyPaths.IsStrictlyInside(installDirectory, agentsRoot))
            {
                throw new AcpInstallException($"The registry entry '{entry.Id}' would be installed outside the ACP agents folder.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(installDirectory)!);
            var replaced = Path.Combine(staging, "replaced");
            var movedAside = false;
            try
            {
                if (Directory.Exists(installDirectory))
                {
                    // An earlier tree for the same version goes aside rather than away first, so the new one replaces it in
                    // one rename (the pattern DependencyInstaller uses for its own target).
                    Directory.Move(installDirectory, replaced);
                    movedAside = true;
                }

                progress?.Invoke(new AcpInstallProgress("install", 0, null));
                Directory.Move(extracted, installDirectory);
                var command = Path.Combine(installDirectory, Path.GetRelativePath(extracted, executable));
                var marker = new AcpInstallMarker
                {
                    Id = entry.Id,
                    Version = entry.Version,
                    Platform = platform,
                    Command = command,
                    Arguments = [.. target.Arguments],
                    Size = size,
                    Sha256 = target.IsVerified ? target.Sha256 : string.Empty,
                    InstalledAt = DateTimeOffset.UtcNow,
                };
                File.WriteAllText(
                    Path.Combine(installDirectory, "forge-acp.json"),
                    JsonSerializer.Serialize(marker, AcpInstallJsonContext.Default.AcpInstallMarker));
                movedAside = false;
                return new AcpInstallResult(command, target.Arguments, entry.Version, target.Environment);
            }
            catch
            {
                if (movedAside)
                {
                    // A failed replace puts the earlier tree back: nothing half-installed stays reachable and the version it
                    // promised to leave untouched is still on disk.
                    TryDelete(installDirectory);
                    if (Directory.Exists(replaced))
                    {
                        Directory.Move(replaced, installDirectory);
                    }
                }

                throw;
            }
        }
        finally
        {
            TryDelete(staging);
        }
    }

    /// <summary>The executable the entry names inside the unpacked tree, or the sole candidate when it names none.</summary>
    private static string ResolveExecutable(string tree, string? relativeCommand, string id)
    {
        if (!string.IsNullOrWhiteSpace(relativeCommand))
        {
            var candidate = TargetPath(tree, relativeCommand, id);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            throw new AcpInstallException($"The archive for '{id}' does not contain the executable '{relativeCommand}'.");
        }

        var executables = Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories)
            .Where(static path => OperatingSystem.IsWindows()
                ? path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                : !Path.HasExtension(path))
            .Take(2)
            .ToList();
        if (executables.Count == 1)
        {
            return executables[0];
        }

        throw new AcpInstallException($"The registry entry '{id}' names no executable and its archive holds no single one.");
    }

    /// <summary>True when this installer can unpack the archive URL (or treat it as a raw executable).</summary>
    internal static bool SupportsPayloadUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && TryPayloadSuffix(UrlPath(url), out _);

    /// <summary>
    /// True when installing this entry needs the user's explicit confirmation: its binary carries no valid SHA-256 and no
    /// runner on PATH can be used instead.
    /// </summary>
    internal static bool RequiresUnverifiedConfirmation(AcpRegistryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Distribution.Binary is { IsVerified: false }
            && (entry.Distribution.Runner is not { } runner || LocateOnPath(runner.Command) is null);
    }

    private static string PayloadSuffix(string urlPath, string id)
    {
        if (TryPayloadSuffix(urlPath, out var suffix))
        {
            return suffix;
        }

        throw new AcpInstallException(
            $"The archive for '{id}' ('{Path.GetFileName(urlPath)}') uses an unsupported format; only .zip, .tar.gz, .tgz, .gz and raw executables can be installed.");
    }

    private static bool TryPayloadSuffix(string urlPath, out string suffix)
    {
        if (urlPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            suffix = ".tar.gz";
            return true;
        }

        if (urlPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            suffix = ".tgz";
            return true;
        }

        if (urlPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            suffix = ".zip";
            return true;
        }

        if (urlPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            suffix = ".gz";
            return true;
        }

        if (urlPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(urlPath).Length == 0)
        {
            suffix = string.Empty;
            return true;
        }

        suffix = string.Empty;
        return false;
    }

    private static string UrlPath(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return Uri.UnescapeDataString(uri.AbsolutePath);
        }

        var end = url.IndexOf('?');
        var fragment = url.IndexOf('#');
        if (fragment >= 0 && (end < 0 || fragment < end))
        {
            end = fragment;
        }

        return end >= 0 ? url[..end] : url;
    }

    private static string FileNameOf(string urlPath, bool stripGzip, string id)
    {
        var name = Path.GetFileName(urlPath);
        if (stripGzip && name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3];
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "agent";
        }

        return NormalizeRelative(name, id);
    }

    private static string NormalizeRelative(string command, string id)
    {
        var relative = command.Trim().Replace('\\', '/');
        while (relative.StartsWith("./", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        if (relative.Length == 0
            || relative.StartsWith('/')
            || Path.IsPathRooted(relative)
            || (relative.Length > 1 && relative[1] == ':'))
        {
            throw new AcpInstallException($"The registry entry '{id}' names an executable outside its archive.");
        }

        foreach (var segment in relative.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new AcpInstallException($"The registry entry '{id}' names an executable outside its archive.");
            }
        }

        return relative;
    }

    private static string TargetPath(string root, string relative, string id)
    {
        var fullRoot = Path.GetFullPath(root);
        var target = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!UpdateApplyPaths.IsStrictlyInside(target, fullRoot))
        {
            throw new AcpInstallException($"The registry entry '{id}' names an executable outside its archive.");
        }

        return target;
    }

    private static string StageRawExecutable(string archive, string tree, string relative, string id)
    {
        var destination = TargetPath(tree, relative, id);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(archive, destination);
        return destination;
    }

    private static string StageGzipExecutable(string archive, string tree, string relative, string id)
    {
        var destination = TargetPath(tree, relative, id);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var compressed = new FileInfo(archive).Length;
        var limit = Math.Min(UpdatePackages.MaxEntryBytes, compressed * UpdatePackages.MaxCompressionRatio);
        using var input = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long total = 0;
            while (true)
            {
                var read = gzip.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > limit)
                {
                    throw new InvalidDataException("the compressed executable expands past the extraction limit.");
                }

                output.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return destination;
    }

    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var mode = File.GetUnixFileMode(path);
        if ((mode & UnixFileMode.UserExecute) == 0)
        {
            File.SetUnixFileMode(path, mode | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Every installed agent whose marker still points at a file that exists (bounded to the 3-level layout).</summary>
    public IReadOnlyList<AcpInstalledAgent> Installed()
    {
        var agents = new List<AcpInstalledAgent>();
        if (!Directory.Exists(AgentsDirectory))
        {
            return agents;
        }

        foreach (var markerPath in EnumerateMarkers(AgentsDirectory))
        {
            AcpInstallMarker? marker;
            try
            {
                marker = JsonSerializer.Deserialize(File.ReadAllText(markerPath), AcpInstallJsonContext.Default.AcpInstallMarker);
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                continue;
            }

            if (marker is null
                || string.IsNullOrWhiteSpace(marker.Id)
                || string.IsNullOrWhiteSpace(marker.Version)
                || string.IsNullOrWhiteSpace(marker.Platform)
                || string.IsNullOrWhiteSpace(marker.Command)
                || !File.Exists(marker.Command))
            {
                continue;
            }

            var directory = Path.GetDirectoryName(markerPath) ?? AgentsDirectory;
            agents.Add(new AcpInstalledAgent(marker.Id!, marker.Version!, marker.Platform!, marker, directory));
        }

        return agents;
    }

    private static IEnumerable<string> EnumerateMarkers(string agentsDirectory)
    {
        IEnumerable<string> idDirs;
        try
        {
            idDirs = Directory.EnumerateDirectories(agentsDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var idDir in idDirs)
        {
            IEnumerable<string> versionDirs;
            try
            {
                versionDirs = Directory.EnumerateDirectories(idDir);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var versionDir in versionDirs)
            {
                IEnumerable<string> platformDirs;
                try
                {
                    platformDirs = Directory.EnumerateDirectories(versionDir);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var platformDir in platformDirs)
                {
                    var marker = Path.Combine(platformDir, "forge-acp.json");
                    if (File.Exists(marker))
                    {
                        yield return marker;
                    }
                }
            }
        }
    }

    /// <summary>The newest installed marker of one registry id for this platform, or null when it is not installed.</summary>
    public AcpInstalledAgent? InstalledOf(string id, string platform) =>
        Installed()
            .Where(agent => string.Equals(agent.Id, id, StringComparison.Ordinal) && string.Equals(agent.Platform, platform, StringComparison.Ordinal))
            .OrderByDescending(static agent => agent.Marker.InstalledAt)
            .FirstOrDefault();

    /// <summary>Caches one agent's icon from its HTTPS registry URL, bounded in size and time; returns the cached path or null.</summary>
    public async Task<string?> FetchIconAsync(string id, string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var iconUri)
            || !string.Equals(iconUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var directory = IconsDirectory;
        Directory.CreateDirectory(directory);
        var extension = Path.GetExtension(iconUri.AbsolutePath);
        if (extension.Length is 0 or > 8)
        {
            extension = ".png";
        }

        var path = Path.Combine(directory, SafeSegment(id) + extension);
        if (File.Exists(path))
        {
            return path;
        }

        string? temporary = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await http
                .GetAsync(iconUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode
                || !string.Equals(response.RequestMessage?.RequestUri?.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentLength is > MaxIconBytes)
            {
                return null;
            }

            // Stream directly to disk through a small pooled buffer so icon fetches never allocate on the LOH.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var pooled = ArrayPool<byte>.Shared.Rent(16 * 1024);
            long total = 0;
            try
            {
                await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                {
                    while (true)
                    {
                        var chunk = await stream.ReadAsync(pooled.AsMemory(0, 16 * 1024), timeout.Token).ConfigureAwait(false);
                        if (chunk == 0)
                        {
                            break;
                        }

                        total += chunk;
                        if (total > MaxIconBytes)
                        {
                            return null;
                        }

                        await output.WriteAsync(pooled.AsMemory(0, chunk), timeout.Token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooled);
            }

            if (total == 0)
            {
                return null;
            }

            File.Move(temporary, path, overwrite: true);
            temporary = null;
            return path;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or NotSupportedException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (temporary is not null)
            {
                TryDeleteFile(temporary);
            }
        }
    }

    /// <summary>The first executable named <paramref name="command"/> on PATH, or null.</summary>
    internal static string? LocateOnPath(string command) => AcpExecutable.LocateOnPath(command);

    private static string SafeSegment(string value)
    {
        var cleaned = new string([.. value.Where(static c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_')]).Trim('.');
        return cleaned.Length == 0 ? "agent" : cleaned;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An icon cache temp file is safe to leave for a later fetch to overwrite.
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Staging leftovers are collected by the next attempt; nothing is served from there.
        }
    }
}

/// <summary>An ACP installation could not be done; the message says why, in words a settings row can show as is.</summary>
internal sealed class AcpInstallException(string message) : Exception(message);
