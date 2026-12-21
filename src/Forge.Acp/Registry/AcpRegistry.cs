using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Forge.Acp.Registry;

/// <summary>How an ACP registry entry is distributed for a platform.</summary>
public enum AcpInstallKind
{
    /// <summary>A standalone executable archive for this platform (downloaded and unpacked into the data directory).</summary>
    Binary,

    /// <summary>An npm package run through <c>npx</c> (the first start fetches it).</summary>
    Npx,

    /// <summary>A Python package run through <c>uvx</c>.</summary>
    Uvx,

    /// <summary>Nothing this build can install.</summary>
    None,
}

/// <summary>One platform's binary distribution of a registry entry.</summary>
/// <param name="Platform">The registry target this distribution is for: <c>windows-x86_64</c>, <c>linux-x86_64</c>, <c>darwin-aarch64</c>, …</param>
/// <param name="Url">Where the archive or executable is downloaded from.</param>
/// <param name="Sha256">The download's SHA-256, 64 hexadecimal digits; empty or malformed when the registry gave none (then nothing is verified).</param>
/// <param name="Command">The executable inside the unpacked tree (or the raw download itself) to run.</param>
/// <param name="Arguments">Arguments the agent is started with.</param>
/// <param name="Environment">Environment variables the distribution declares for the agent process.</param>
public sealed record AcpBinaryTarget(
    string Platform,
    string Url,
    string Sha256,
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment)
{
    /// <summary>True when the registry supplied a 64-digit hexadecimal SHA-256; an unverified binary needs explicit confirmation.</summary>
    public bool IsVerified => Sha256.Length == 64 && Sha256.All(static digit => char.IsAsciiHexDigit(digit));
}

/// <summary>One runner distribution of a registry entry: an <c>npx</c> or <c>uvx</c> command.</summary>
/// <param name="Kind"><see cref="AcpInstallKind.Npx"/> or <see cref="AcpInstallKind.Uvx"/>.</param>
/// <param name="Command">The runner executable (<c>npx</c> or <c>uvx</c>).</param>
/// <param name="Arguments">The runner arguments in order, package included (<c>["--yes", "pkg", …]</c> or <c>["pkg", …]</c>).</param>
/// <param name="Environment">Environment variables the distribution declares for the agent process.</param>
public sealed record AcpRunnerTarget(
    AcpInstallKind Kind,
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> Environment);

/// <summary>What a registry entry offers on this machine: a binary target, a runner, or both.</summary>
/// <param name="Binary">The platform's binary target, when the registry lists one.</param>
/// <param name="Runner">The <c>npx</c>/<c>uvx</c> alternative, when the registry lists one.</param>
public sealed record AcpDistribution(AcpBinaryTarget? Binary, AcpRunnerTarget? Runner)
{
    /// <summary>
    /// The installation method the registry prefers on this machine: a verified binary first, otherwise the runner, and an
    /// unverified binary only when nothing else is offered. The installer still checks runner availability on <c>PATH</c>.
    /// </summary>
    public AcpInstallKind Kind =>
        Binary is { IsVerified: true } ? AcpInstallKind.Binary
        : Runner?.Kind ?? (Binary is not null ? AcpInstallKind.Binary : AcpInstallKind.None);
}

/// <summary>One agent the ACP registry lists: what it is, which version, and how it installs here.</summary>
/// <param name="Id">The stable registry id (<c>claude-acp</c>, <c>gemini</c>, …).</param>
/// <param name="Name">The display name.</param>
/// <param name="Description">One line about what the agent is.</param>
/// <param name="Version">The version the registry currently ships.</param>
/// <param name="IconUrl">Where its icon is fetched from, or null.</param>
/// <param name="Distribution">How it installs on this machine.</param>
public sealed record AcpRegistryEntry(
    string Id,
    string Name,
    string Description,
    string Version,
    string? IconUrl,
    AcpDistribution Distribution);

/// <summary>The parsed registry: its entries plus whether the answer came from the cached copy because the fetch failed.</summary>
public sealed record AcpRegistryIndex(IReadOnlyList<AcpRegistryEntry> Entries, bool Stale, DateTimeOffset ReadAt);

/// <summary>
/// The ACP registry document. The shape is read tolerantly - a field a newer registry adds is not an error, and an entry that
/// cannot name a distribution for this machine is kept without one (<see cref="AcpInstallKind.None"/>) so the window can say
/// why it cannot be installed instead of hiding it.
/// </summary>
public static class AcpRegistryDocument
{
    /// <summary>Parses a registry document for <paramref name="platform"/> (see <see cref="PlatformOf"/>).</summary>
    public static IReadOnlyList<AcpRegistryEntry> Parse(string json, string platform) =>
        TryParse(json, platform, out var entries) ? entries : [];

    /// <summary>
    /// Parses a registry document and reports whether its JSON and top-level shape are a registry at all. A malformed or
    /// unrelated HTTP 200 body is <see langword="false"/> instead of looking like an empty registry.
    /// </summary>
    public static bool TryParse(string json, string platform, out IReadOnlyList<AcpRegistryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);
        entries = [];

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            JsonElement list;
            if (root.ValueKind == JsonValueKind.Array)
            {
                list = root;
            }
            else if (root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("agents", out var agents)
                     && agents.ValueKind == JsonValueKind.Array)
            {
                list = agents;
            }
            else if (root.ValueKind == JsonValueKind.Object
                     && root.TryGetProperty("items", out var items)
                     && items.ValueKind == JsonValueKind.Array)
            {
                list = items;
            }
            else
            {
                return false;
            }

            var parsed = new List<AcpRegistryEntry>(16);
            foreach (var element in list.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = Text(element, "id") ?? Text(element, "agentId") ?? Text(element, "slug");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                parsed.Add(new AcpRegistryEntry(
                    id,
                    Text(element, "name") ?? Text(element, "title") ?? id,
                    Text(element, "description") ?? string.Empty,
                    Text(element, "version") ?? string.Empty,
                    Text(element, "icon") ?? Text(element, "iconUrl") ?? Text(element, "icon_url"),
                    ParseDistribution(element, platform)));
            }

            entries = parsed;
            return true;
        }
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is strictly newer than <paramref name="installed"/>: numeric
    /// <c>major.minor.patch</c> cores are compared first, then pre-release suffixes (a release is newer than a pre-release of
    /// the same core), and non-numeric versions fall back to an ordinal comparison. The relation is antisymmetric.
    /// </summary>
    public static bool IsNewerVersion(string? candidate, string? installed)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(installed))
        {
            return true;
        }

        return CompareVersions(NormalizeVersion(candidate), NormalizeVersion(installed)) > 0;
    }

    private static int CompareVersions(string candidate, string installed)
    {
        if (string.Equals(candidate, installed, StringComparison.Ordinal))
        {
            return 0;
        }

        if (TryReadVersionCore(candidate, out var candidateCore, out var candidateSuffix)
            && TryReadVersionCore(installed, out var installedCore, out var installedSuffix))
        {
            var compared = candidateCore.CompareTo(installedCore);
            if (compared != 0)
            {
                return compared;
            }

            if (candidateSuffix.Length == 0 && installedSuffix.Length == 0)
            {
                return 0;
            }

            if (candidateSuffix.Length == 0)
            {
                return 1;
            }

            if (installedSuffix.Length == 0)
            {
                return -1;
            }

            return string.CompareOrdinal(candidateSuffix, installedSuffix);
        }

        return string.CompareOrdinal(candidate, installed);
    }

    private static string NormalizeVersion(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length > 1 && trimmed[0] is 'v' or 'V' ? trimmed[1..] : trimmed;
    }

    private static bool TryReadVersionCore(string value, out Version version, out string suffix)
    {
        version = new Version(0, 0, 0);
        suffix = string.Empty;
        var end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] == '.'))
        {
            end++;
        }

        if (end == 0)
        {
            return false;
        }

        var core = value[..end];
        if (core.EndsWith('.'))
        {
            return false;
        }

        var parts = core.Split('.');
        if (parts.Length > 3)
        {
            return false;
        }

        var numbers = new int[3];
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index].Length == 0
                || !int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[index]))
            {
                return false;
            }
        }

        version = new Version(numbers[0], numbers[1], numbers[2]);
        suffix = value[end..];
        return true;
    }

    /// <summary>The registry's platform key for this machine (<c>windows-x86_64</c>, <c>linux-aarch64</c>, <c>darwin-aarch64</c>, …).</summary>
    public static string PlatformOf() =>
        PlatformOf(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), RuntimeInformation.OSArchitecture, RuntimeInformation.RuntimeIdentifier);

    internal static string PlatformOf(bool isWindows, bool isMacOS, Architecture architecture, string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(runtimeIdentifier);
        var os = isWindows ? "windows"
            : isMacOS ? "darwin"
            : "linux";
        var arch = architecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.Arm64 => "aarch64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            _ => "unknown",
        };
        var musl = !isWindows && !isMacOS && runtimeIdentifier.Contains("musl", StringComparison.OrdinalIgnoreCase);
        return os + "-" + arch + (musl ? "-musl" : string.Empty);
    }

    private static AcpDistribution ParseDistribution(JsonElement entry, string platform)
    {
        if (!entry.TryGetProperty("distribution", out var distribution) || distribution.ValueKind != JsonValueKind.Object)
        {
            return new AcpDistribution(null, null);
        }

        var binary = distribution.TryGetProperty("binary", out var binaryElement) && binaryElement.ValueKind == JsonValueKind.Object
            ? ParseTarget(binaryElement, platform)
            : null;
        return new AcpDistribution(binary, ParseRunner(distribution));
    }

    private static AcpRunnerTarget? ParseRunner(JsonElement distribution)
    {
        if (distribution.TryGetProperty("npx", out var npx) && npx.ValueKind == JsonValueKind.Object)
        {
            var package = Text(npx, "package") ?? Text(npx, "name");
            if (!string.IsNullOrWhiteSpace(package))
            {
                var arguments = new List<string> { "--yes", package };
                arguments.AddRange(Arguments(npx, "args"));
                return new AcpRunnerTarget(AcpInstallKind.Npx, "npx", arguments, Variables(npx, "env"));
            }
        }

        if (distribution.TryGetProperty("uvx", out var uvx) && uvx.ValueKind == JsonValueKind.Object)
        {
            var package = Text(uvx, "package") ?? Text(uvx, "name");
            if (!string.IsNullOrWhiteSpace(package))
            {
                var arguments = new List<string> { package };
                arguments.AddRange(Arguments(uvx, "args"));
                return new AcpRunnerTarget(AcpInstallKind.Uvx, "uvx", arguments, Variables(uvx, "env"));
            }
        }

        return null;
    }

    private static AcpBinaryTarget? ParseTarget(JsonElement binary, string platform)
    {
        // Two shapes are accepted: a map of platform → target, or a single object carrying its own "platform" key (or none,
        // which applies to every platform).
        JsonElement target;
        if (binary.TryGetProperty(platform, out var exact) && exact.ValueKind == JsonValueKind.Object)
        {
            target = exact;
        }
        else if (binary.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Object)
        {
            if (!targets.TryGetProperty(platform, out exact) || exact.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            target = exact;
        }
        else if (Text(binary, "platform") is { Length: > 0 } declared)
        {
            if (!string.Equals(declared, platform, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            target = binary;
        }
        else if (binary.TryGetProperty("archive", out _) || binary.TryGetProperty("url", out _) || binary.TryGetProperty("downloadUrl", out _))
        {
            target = binary;
        }
        else
        {
            return null;
        }

        var url = Text(target, "archive") ?? Text(target, "url") ?? Text(target, "downloadUrl");
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var command = Text(target, "cmd") ?? Text(target, "command") ?? Text(target, "executable") ?? string.Empty;
        return new AcpBinaryTarget(
            platform,
            url,
            (Text(target, "sha256") ?? string.Empty).Trim().ToLowerInvariant(),
            command,
            Arguments(target, "args"),
            Variables(target, "env"));
    }

    private static IReadOnlyList<string> Arguments(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var args)
            || args.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var values = new List<string>(4);
        foreach (var item in args.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static IReadOnlyDictionary<string, string?> Variables(JsonElement element, string name)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var variables)
            || variables.ValueKind != JsonValueKind.Object)
        {
            return values;
        }

        foreach (var property in variables.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                values[property.Name] = property.Value.GetString();
            }
            else if (property.Value.ValueKind == JsonValueKind.Null)
            {
                values[property.Name] = null;
            }
        }

        return values;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>
/// Curated list of popular mainstream ACP coding agents shown in the catalog window, ordered by popularity.
/// </summary>
public static class AcpPopularAgents
{
    private static readonly string[] OrderedIds =
    [
        "claude-acp",
        "codex-acp",
        "gemini",
        "antigravity-acp",
        "github-copilot-cli",
        "cursor",
        "opencode",
        "qwen-code",
        "cline",
        "kimi-code",
    ];

    private static readonly Dictionary<string, int> RankById = BuildRankMap();

    private static Dictionary<string, int> BuildRankMap()
    {
        var map = new Dictionary<string, int>(OrderedIds.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < OrderedIds.Length; i++)
        {
            map[OrderedIds[i]] = i;
        }

        return map;
    }

    /// <summary>True when <paramref name="agentId"/> is in the curated popular ACP agent list.</summary>
    public static bool IsPopular(string? agentId) =>
        !string.IsNullOrWhiteSpace(agentId) && RankById.ContainsKey(agentId);

    /// <summary>
    /// Filters <paramref name="entries"/> to the curated popular agents (plus any already-connected agent ids),
    /// sorted by popularity rank. When a custom registry has zero overlap with the curated set, all entries are kept.
    /// </summary>
    public static IReadOnlyList<AcpRegistryEntry> Curate(
        IReadOnlyList<AcpRegistryEntry> entries,
        IReadOnlySet<string>? alwaysInclude = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return entries;
        }

        var matched = new List<AcpRegistryEntry>(Math.Min(entries.Count, OrderedIds.Length + 4));
        var anyPopular = false;
        foreach (var entry in entries)
        {
            var isPopular = RankById.ContainsKey(entry.Id);
            if (isPopular)
            {
                anyPopular = true;
            }

            if (isPopular || (alwaysInclude is not null && alwaysInclude.Contains(entry.Id)))
            {
                matched.Add(entry);
            }
        }

        if (!anyPopular)
        {
            return entries;
        }

        matched.Sort(static (left, right) =>
        {
            var leftRank = RankById.TryGetValue(left.Id, out var lr) ? lr : int.MaxValue;
            var rightRank = RankById.TryGetValue(right.Id, out var rr) ? rr : int.MaxValue;
            var byRank = leftRank.CompareTo(rightRank);
            return byRank != 0 ? byRank : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });
        return matched;
    }
}

/// <summary>
/// Reads the ACP registry with the trust boundary the dependency installer already has: the list is a convenience, and what
/// protects the machine is the downloaded archive's SHA-256 against the registry's own value - a tampered source is not
/// defended against.
/// </summary>
public sealed class AcpRegistryClient
{
    /// <summary>How long a fetched registry copy answers before another fetch is attempted.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    private readonly HttpClient http;
    private readonly string cachePath;
    private readonly TimeProvider time;
    private readonly Lock gate = new();

    private string? memoryUrl;
    private string? memoryETag;
    private AcpRegistryIndex? memoryIndex;
    private DateTimeOffset memoryDiskStamp;
    private Task<AcpRegistryIndex>? inFlight;
    private string? inFlightUrl;

    /// <param name="http">The HTTP client (a plain one: the registry is a small JSON document).</param>
    /// <param name="cachePath">Where the last successful document is kept so an offline start still lists the agents.</param>
    /// <param name="time">The clock the cache lifetime is measured with.</param>
    public AcpRegistryClient(HttpClient http, string cachePath, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(cachePath);
        this.http = http;
        this.cachePath = cachePath;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>The registry document the product reads by default.</summary>
    public const string DefaultSourceUrl = "https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json";

    /// <summary>
    /// Reads the registry: the cached copy while it is younger than <see cref="CacheLifetime"/>, otherwise a fetch whose
    /// answer replaces the cache; when the fetch fails the cached copy answers (flagged <see cref="AcpRegistryIndex.Stale"/>),
    /// and when there is none the result is an empty list.
    /// </summary>
    public Task<AcpRegistryIndex> ReadAsync(string? sourceUrl, CancellationToken ct, bool forceRefresh = false)
    {
        ct.ThrowIfCancellationRequested();
        var url = string.IsNullOrWhiteSpace(sourceUrl) ? DefaultSourceUrl : sourceUrl.Trim();
        var platform = AcpRegistryDocument.PlatformOf();
        var diskStamp = GetDiskWriteTimeUtc();

        Task<AcpRegistryIndex> task;
        lock (gate)
        {
            if (!forceRefresh
                && memoryIndex is { Stale: false } inMemory
                && string.Equals(memoryUrl, url, StringComparison.Ordinal)
                && diskStamp == memoryDiskStamp
                && time.GetUtcNow() - inMemory.ReadAt < CacheLifetime)
            {
                return Task.FromResult(inMemory);
            }

            if (!forceRefresh
                && inFlight is { IsCompleted: false } existing
                && string.Equals(inFlightUrl, url, StringComparison.Ordinal))
            {
                task = existing;
            }
            else
            {
                task = StartFetchLocked(url, platform, forceRefresh);
            }
        }

        return task.WaitAsync(ct);
    }

    private Task<AcpRegistryIndex> StartFetchLocked(string url, string platform, bool forceRefresh)
    {
        var task = ReadCoreAsync(url, platform, forceRefresh);
        inFlight = task;
        inFlightUrl = url;
        _ = task.ContinueWith(
            (completed, state) =>
            {
                var self = (AcpRegistryClient)state!;
                lock (self.gate)
                {
                    if (ReferenceEquals(self.inFlight, completed))
                    {
                        self.inFlight = null;
                        self.inFlightUrl = null;
                    }
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private async Task<AcpRegistryIndex> ReadCoreAsync(string url, string platform, bool forceRefresh)
    {
        var cached = ReadCache();
        string? etag;
        AcpRegistryIndex? priorIndex;
        lock (gate)
        {
            var sameUrl = string.Equals(memoryUrl, url, StringComparison.Ordinal);
            etag = sameUrl ? memoryETag : null;
            priorIndex = sameUrl ? memoryIndex : null;
        }

        if (!forceRefresh
            && cached is { } fresh
            && time.GetUtcNow() - fresh.ReadAt < CacheLifetime
            && AcpRegistryDocument.TryParse(fresh.Json, platform, out var freshEntries))
        {
            var result = new AcpRegistryIndex(freshEntries, Stale: false, fresh.ReadAt);
            Remember(url, etag, result, GetDiskWriteTimeUtc());
            return result;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!forceRefresh && !string.IsNullOrEmpty(etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotModified && priorIndex is not null)
            {
                var refreshed = priorIndex with { Stale = false, ReadAt = time.GetUtcNow() };
                TouchCache();
                Remember(url, etag, refreshed, GetDiskWriteTimeUtc());
                return refreshed;
            }

            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!AcpRegistryDocument.TryParse(json, platform, out var entries))
            {
                throw new InvalidDataException("The ACP registry answer is not a registry document.");
            }

            var newETag = response.Headers.ETag?.Tag;
            WriteCache(json);
            var fetched = new AcpRegistryIndex(entries, Stale: false, time.GetUtcNow());
            Remember(url, newETag, fetched, GetDiskWriteTimeUtc());
            return fetched;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (cached is { } stale && AcpRegistryDocument.TryParse(stale.Json, platform, out var staleEntries))
            {
                return new AcpRegistryIndex(staleEntries, Stale: true, stale.ReadAt);
            }

            return new AcpRegistryIndex([], Stale: true, time.GetUtcNow());
        }
    }

    private void Remember(string url, string? etag, AcpRegistryIndex index, DateTimeOffset diskStamp)
    {
        lock (gate)
        {
            memoryUrl = url;
            memoryETag = etag;
            memoryIndex = index;
            memoryDiskStamp = diskStamp;
        }
    }

    private DateTimeOffset GetDiskWriteTimeUtc()
    {
        try
        {
            return File.Exists(cachePath) ? File.GetLastWriteTimeUtc(cachePath) : DateTimeOffset.MinValue;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private void TouchCache()
    {
        try
        {
            if (File.Exists(cachePath))
            {
                File.SetLastWriteTimeUtc(cachePath, time.GetUtcNow().UtcDateTime);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Extending the cache timestamp is best-effort.
        }
    }

    private (string Json, DateTimeOffset ReadAt)? ReadCache()
    {
        try
        {
            if (!File.Exists(cachePath))
            {
                return null;
            }

            var json = File.ReadAllText(cachePath);
            return string.IsNullOrWhiteSpace(json) ? null : (json, File.GetLastWriteTimeUtc(cachePath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteCache(string json)
    {
        var temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(temporary, json);
            File.Move(temporary, cachePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The cache is an optimisation; the fetched answer still stands for this call.
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // A stale temp file is harmless and overwritten/ignored on later reads.
            }
        }
    }
}
