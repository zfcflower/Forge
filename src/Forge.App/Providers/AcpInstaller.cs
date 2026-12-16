using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Forge.Acp.Registry;
using Forge.App.Prerequisites;
using Forge.App.Services;

namespace Forge.App.Providers;

/// <summary>The marker an installed ACP agent writes beside its files (forge-app-settings R6): id, version, executable and integrity.</summary>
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

/// <summary>What one install produced: where the executable landed and which arguments start it.</summary>
internal sealed record AcpInstallResult(string Command, IReadOnlyList<string> Arguments, string? Version);

/// <summary>One agent already unpacked under the data root, as its marker records it.</summary>
internal sealed record AcpInstalledAgent(string Id, string Version, string Platform, AcpInstallMarker Marker, string Directory);

/// <summary>
/// Installs and updates ACP registry agents under <c>&lt;data root&gt;/acp/agents/&lt;id&gt;/&lt;version&gt;/&lt;platform&gt;</c>.
/// <para>Everything it leans on already exists and is reused rather than re-implemented (forge-app-settings R6): the download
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

    /// <summary>The registry client over this installation's cache path.</summary>
    public AcpRegistryClient CreateRegistryClient(TimeProvider? time = null) =>
        new(http, RegistryCachePath, time);

    /// <summary>
    /// Installs (or replaces) one registry entry for <paramref name="platform"/> and returns the command to store in the
    /// provider. A failed download, a checksum mismatch or a broken archive removes the staging tree and leaves any earlier
    /// installed version untouched.
    /// </summary>
    public async Task<AcpInstallResult> InstallAsync(
        AcpRegistryEntry entry,
        string platform,
        Action<AcpInstallProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);

        var distribution = entry.Distribution;
        switch (distribution.Kind)
        {
            case AcpInstallKind.Npx:
            case AcpInstallKind.Uvx:
                if (LocateOnPath(distribution.Command!) is null)
                {
                    throw new AcpInstallException(
                        $"{distribution.Command} was not found on PATH; install {(distribution.Kind == AcpInstallKind.Npx ? "Node.js" : "uv")} and try again.");
                }

                return new AcpInstallResult(distribution.Command!, distribution.Arguments, entry.Version);

            case AcpInstallKind.Binary:
                var target = distribution.Target
                    ?? throw new AcpInstallException($"The registry entry '{entry.Id}' has no binary for {platform}.");
                if (string.IsNullOrWhiteSpace(target.Url))
                {
                    throw new AcpInstallException($"The registry entry '{entry.Id}' has no download URL for {platform}.");
                }

                if (target.Sha256.Length != 64)
                {
                    // Only corruption is guarded against, and that guard is the checksum: an entry without one is refused
                    // rather than run unverified (forge-app-settings R6).
                    throw new AcpInstallException($"The registry entry '{entry.Id}' carries no SHA-256 for {platform}; refusing an unverified download.");
                }

                return await InstallBinaryAsync(entry, target, platform, progress, ct).ConfigureAwait(false);

            default:
                throw new AcpInstallException($"The registry entry '{entry.Id}' has no distribution for {platform}.");
        }
    }

    private async Task<AcpInstallResult> InstallBinaryAsync(
        AcpRegistryEntry entry,
        AcpBinaryTarget target,
        string platform,
        Action<AcpInstallProgress>? progress,
        CancellationToken ct)
    {
        if (target.Command.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(target.Command))
        {
            throw new AcpInstallException($"The registry entry '{entry.Id}' names an executable outside its archive.");
        }

        Directory.CreateDirectory(StagingDirectory);
        var staging = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var archive = Path.Combine(staging, "agent.zip");
            var payload = new DependencyEntry(entry.Version, target.Url, target.Sha256, 0, []);
            try
            {
                await PayloadFetcher.FetchAsync(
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
            try
            {
                UpdatePackages.Extract(archive, extracted);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new AcpInstallException($"The archive for '{entry.Id}' could not be unpacked: {exception.Message}");
            }

            var executable = ResolveExecutable(extracted, target.Command, entry.Id);
            var installDirectory = Path.Combine(AgentsDirectory, SafeSegment(entry.Id), SafeSegment(string.IsNullOrWhiteSpace(entry.Version) ? "0" : entry.Version), SafeSegment(platform));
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
                    Size = new FileInfo(archive).Length,
                    Sha256 = target.Sha256,
                    InstalledAt = DateTimeOffset.UtcNow,
                };
                File.WriteAllText(
                    Path.Combine(installDirectory, "forge-acp.json"),
                    JsonSerializer.Serialize(marker, AcpInstallJsonContext.Default.AcpInstallMarker));
                movedAside = false;
                return new AcpInstallResult(command, target.Arguments, entry.Version);
            }
            catch
            {
                if (movedAside)
                {
                    // A failed replace puts the earlier tree back: nothing half-installed stays reachable and the version it
                    // promised to leave untouched is still on disk (forge-app-settings R6).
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
    private static string ResolveExecutable(string tree, string named, string id)
    {
        if (!string.IsNullOrWhiteSpace(named))
        {
            var candidate = Path.Combine(tree, named);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            throw new AcpInstallException($"The archive for '{id}' does not contain the executable '{named}'.");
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

    /// <summary>Every installed agent whose marker still points at a file that exists.</summary>
    public IReadOnlyList<AcpInstalledAgent> Installed()
    {
        var agents = new List<AcpInstalledAgent>();
        if (!Directory.Exists(AgentsDirectory))
        {
            return agents;
        }

        foreach (var markerPath in Directory.EnumerateFiles(AgentsDirectory, "forge-acp.json", SearchOption.AllDirectories))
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

    /// <summary>The newest installed marker of one registry id for this platform, or null when it is not installed.</summary>
    public AcpInstalledAgent? InstalledOf(string id, string platform) =>
        Installed()
            .Where(agent => string.Equals(agent.Id, id, StringComparison.Ordinal) && string.Equals(agent.Platform, platform, StringComparison.Ordinal))
            .OrderByDescending(static agent => agent.Marker.InstalledAt)
            .FirstOrDefault();

    /// <summary>Caches one agent's icon, bounded in size; returns the cached path or null when it was not fetched.</summary>
    public async Task<string?> FetchIconAsync(string id, string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return null;
        }

        var directory = IconsDirectory;
        Directory.CreateDirectory(directory);
        var extension = Path.GetExtension(new Uri(url).AbsolutePath);
        if (extension.Length is 0 or > 8)
        {
            extension = ".png";
        }

        var path = Path.Combine(directory, SafeSegment(id) + extension);
        if (File.Exists(path))
        {
            return path;
        }

        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is > MaxIconBytes)
            {
                return null;
            }

            // Bounded while streaming: the cap is enforced as bytes arrive rather than after buffering, so an oversized or
            // mislabelled body is refused before it can grow in memory.
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[MaxIconBytes + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                var chunk = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (chunk == 0)
                {
                    break;
                }

                read += chunk;
            }

            if (read == 0 || read > MaxIconBytes)
            {
                return null;
            }

            await File.WriteAllBytesAsync(path, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            return path;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>The first executable named <paramref name="command"/> on PATH, or null.</summary>
    internal static string? LocateOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        if (Path.IsPathRooted(command) && File.Exists(command))
        {
            return command;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var extensions = OperatingSystem.IsWindows() ? new[] { string.Empty, ".cmd", ".exe", ".bat" } : new[] { string.Empty };
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim(), command + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string SafeSegment(string value)
    {
        var cleaned = new string([.. value.Where(static c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_')]);
        return cleaned.Length == 0 ? "agent" : cleaned;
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
