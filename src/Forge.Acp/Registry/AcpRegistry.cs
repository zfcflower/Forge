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
/// <param name="Platform">The target this distribution is for: <c>windows-x64</c>, <c>linux-x64</c>, <c>macos-arm64</c>, …</param>
/// <param name="Url">Where the archive is downloaded from.</param>
/// <param name="Sha256">The archive's SHA-256, hex; empty when the registry gave none (then nothing is verified).</param>
/// <param name="Command">The executable inside the unpacked archive to run.</param>
/// <param name="Arguments">Arguments the agent is started with.</param>
public sealed record AcpBinaryTarget(string Platform, string Url, string Sha256, string Command, IReadOnlyList<string> Arguments);

/// <summary>What a registry entry offers: a per-platform archive, or a runner command (<c>npx</c>/<c>uvx</c>).</summary>
/// <param name="Kind">Which distribution applies on this machine.</param>
/// <param name="Target">The chosen binary target, when <paramref name="Kind"/> is <see cref="AcpInstallKind.Binary"/>.</param>
/// <param name="Command">The runner (<c>npx</c>/<c>uvx</c>) when the entry is runner-distributed.</param>
/// <param name="Arguments">The arguments the runner is given (<c>["--yes", "pkg"]</c>).</param>
public sealed record AcpDistribution(
    AcpInstallKind Kind,
    AcpBinaryTarget? Target,
    string? Command,
    IReadOnlyList<string> Arguments);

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
    public static IReadOnlyList<AcpRegistryEntry> Parse(string json, string platform)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return [];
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
                return [];
            }

            var entries = new List<AcpRegistryEntry>(16);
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

                entries.Add(new AcpRegistryEntry(
                    id,
                    Text(element, "name") ?? Text(element, "title") ?? id,
                    Text(element, "description") ?? string.Empty,
                    Text(element, "version") ?? string.Empty,
                    Text(element, "icon") ?? Text(element, "iconUrl") ?? Text(element, "icon_url"),
                    ParseDistribution(element, platform)));
            }

            return entries;
        }
    }

    /// <summary>The registry's platform key for this machine (<c>windows-x64</c>, <c>linux-arm64</c>, <c>macos-arm64</c>).</summary>
    public static string PlatformOf()
    {
        var os = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";
        return os + "-" + (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            _ => "x64",
        });
    }

    private static AcpDistribution ParseDistribution(JsonElement entry, string platform)
    {
        var none = new AcpDistribution(AcpInstallKind.None, null, null, []);
        if (!entry.TryGetProperty("distribution", out var distribution) || distribution.ValueKind != JsonValueKind.Object)
        {
            return none;
        }

        if (distribution.TryGetProperty("binary", out var binary) && binary.ValueKind == JsonValueKind.Object)
        {
            var target = ParseTarget(binary, platform);
            if (target is not null)
            {
                return new AcpDistribution(AcpInstallKind.Binary, target, null, []);
            }
        }

        if (distribution.TryGetProperty("npx", out var npx) && npx.ValueKind == JsonValueKind.Object)
        {
            var package = Text(npx, "package") ?? Text(npx, "name");
            if (!string.IsNullOrWhiteSpace(package))
            {
                var arguments = new List<string> { "--yes" };
                var declared = Arguments(npx, "args");
                if (declared.Count == 0)
                {
                    arguments.Add(package);
                }
                else
                {
                    arguments.AddRange(declared);
                }

                return new AcpDistribution(AcpInstallKind.Npx, null, "npx", arguments);
            }
        }

        if (distribution.TryGetProperty("uvx", out var uvx) && uvx.ValueKind == JsonValueKind.Object)
        {
            var package = Text(uvx, "package") ?? Text(uvx, "name");
            if (!string.IsNullOrWhiteSpace(package))
            {
                var arguments = new List<string>();
                arguments.AddRange(Arguments(uvx, "args"));
                if (arguments.Count == 0)
                {
                    arguments.Add(package);
                }

                return new AcpDistribution(AcpInstallKind.Uvx, null, "uvx", arguments);
            }
        }

        return none;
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
        else if (binary.TryGetProperty("url", out _))
        {
            target = binary;
        }
        else
        {
            return null;
        }

        var url = Text(target, "url") ?? Text(target, "downloadUrl");
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var command = Text(target, "cmd") ?? Text(target, "command") ?? Text(target, "executable") ?? string.Empty;
        return new AcpBinaryTarget(platform, url, (Text(target, "sha256") ?? string.Empty).ToLowerInvariant(), command, Arguments(target, "args"));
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

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>
/// Reads the ACP registry with the trust boundary the dependency installer already has: the list is a convenience, and what
/// protects the machine is the downloaded archive's SHA-256 against the registry's own value - a tampered source is not
/// defended against (forge-app-settings R6).
/// </summary>
public sealed class AcpRegistryClient
{
    /// <summary>How long a fetched registry copy answers before another fetch is attempted.</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    private readonly HttpClient http;
    private readonly string cachePath;
    private readonly TimeProvider time;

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
    public const string DefaultSourceUrl = "https://raw.githubusercontent.com/agentclientprotocol/registry/main/registry.json";

    /// <summary>
    /// Reads the registry: the cached copy while it is younger than <see cref="CacheLifetime"/>, otherwise a fetch whose
    /// answer replaces the cache; when the fetch fails the cached copy answers (flagged <see cref="AcpRegistryIndex.Stale"/>),
    /// and when there is none the result is an empty list.
    /// </summary>
    public async Task<AcpRegistryIndex> ReadAsync(string? sourceUrl, CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(sourceUrl) ? DefaultSourceUrl : sourceUrl.Trim();
        var cached = ReadCache();
        if (cached is { } fresh && time.GetUtcNow() - fresh.ReadAt < CacheLifetime)
        {
            return new AcpRegistryIndex(AcpRegistryDocument.Parse(fresh.Json, AcpRegistryDocument.PlatformOf()), Stale: false, fresh.ReadAt);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var json = await http.GetStringAsync(url, timeout.Token).ConfigureAwait(false);
            WriteCache(json);
            var now = time.GetUtcNow();
            return new AcpRegistryIndex(AcpRegistryDocument.Parse(json, AcpRegistryDocument.PlatformOf()), Stale: false, now);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            if (cached is { } stale)
            {
                return new AcpRegistryIndex(AcpRegistryDocument.Parse(stale.Json, AcpRegistryDocument.PlatformOf()), Stale: true, stale.ReadAt);
            }

            return new AcpRegistryIndex([], Stale: true, time.GetUtcNow());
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
        try
        {
            var directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(cachePath, json);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The cache is an optimisation; the fetched answer still stands for this call.
        }
    }
}
