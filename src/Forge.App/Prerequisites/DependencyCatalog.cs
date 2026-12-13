using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge.App.Prerequisites;

/// <summary>One installable payload from <c>deps.json</c> (or the snapshot built into the app).</summary>
internal sealed record DependencyEntry(
    string Version,
    string Url,
    string Sha256,
    long SizeBytes,
    /// <summary>Extra payloads installed into the same tree (the git case: Git Credential Manager).</summary>
    IReadOnlyList<DependencyEntry> Extra)
{
    public bool IsUsable => Version.Length > 0 && Url.Length > 0 && Sha256.Length == 64;
}

/// <summary>
/// The payload catalog: what can be installed for this machine, keyed by RID. It comes from the snapshot built into the app
/// (so the first release can install before any release tag exists) and is overridden per entry by the remote
/// <c>deps.json</c> when that is reachable.
/// </summary>
internal sealed record DependencyCatalog(
    IReadOnlyDictionary<string, DependencyEntry> Runtimes,
    IReadOnlyDictionary<string, DependencyEntry> Tools)
{
    public static DependencyCatalog Empty { get; } = new(
        new Dictionary<string, DependencyEntry>(0, StringComparer.Ordinal),
        new Dictionary<string, DependencyEntry>(0, StringComparer.Ordinal));

    /// <summary>Parses schema 1; a malformed entry is dropped, a malformed document yields null.</summary>
    public static DependencyCatalog? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 1024 * 1024)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out var schema) ||
                !schema.TryGetInt32(out var version) ||
                version != 1)
            {
                return null;
            }

            return new DependencyCatalog(ReadMap(root, "runtimes"), ReadMap(root, "tools"));
        }
        catch (JsonException)
        {
            // Null is this parser's answer for "not a catalog", and the caller decides what that means: the embedded snapshot
            // logs a warning (a build defect), a remote manifest is ignored so the snapshot stays in force (see the class).
            return null;
        }
    }

    /// <summary>The remote catalog on top of the snapshot: matching keys are replaced, missing ones stay.</summary>
    public DependencyCatalog Over(DependencyCatalog overlay)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        return new DependencyCatalog(Merge(Runtimes, overlay.Runtimes), Merge(Tools, overlay.Tools));
    }

    public DependencyEntry? Runtime(string rid) => Runtimes.TryGetValue(rid, out var entry) && entry.IsUsable ? entry : null;

    /// <summary>The git payload for <paramref name="rid"/>; <paramref name="key"/> is <c>git</c> or <c>git-credential-manager</c>.</summary>
    public DependencyEntry? Tool(string key, string rid) =>
        Tools.TryGetValue(key + ":" + rid, out var entry) && entry.IsUsable ? entry : null;

    private static Dictionary<string, DependencyEntry> Merge(
        IReadOnlyDictionary<string, DependencyEntry> baseline,
        IReadOnlyDictionary<string, DependencyEntry> overlay)
    {
        var merged = new Dictionary<string, DependencyEntry>(baseline, StringComparer.Ordinal);
        foreach (var (key, entry) in overlay)
        {
            merged[key] = entry;
        }

        return merged;
    }

    private static IReadOnlyDictionary<string, DependencyEntry> ReadMap(JsonElement root, string name)
    {
        var map = new Dictionary<string, DependencyEntry>(StringComparer.Ordinal);
        if (!root.TryGetProperty(name, out var section) || section.ValueKind != JsonValueKind.Object)
        {
            return map;
        }

        foreach (var property in section.EnumerateObject())
        {
            if (ReadEntry(property.Value) is { } entry)
            {
                map[property.Name] = entry;
            }
        }

        return map;
    }

    private static DependencyEntry? ReadEntry(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var version = Text(element, "version") ?? string.Empty;
        var url = Text(element, "url") ?? string.Empty;
        var sha = Text(element, "sha256") ?? string.Empty;
        if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
        {
            return null;
        }

        if (sha.Length > 0 && (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit)))
        {
            return null;
        }

        long size = 0;
        if (element.TryGetProperty("sizeBytes", out var sizeElement) && sizeElement.ValueKind == JsonValueKind.Number)
        {
            _ = sizeElement.TryGetInt64(out size);
        }

        var extra = new List<DependencyEntry>(1);
        if (element.TryGetProperty("extra", out var extraElement) && extraElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in extraElement.EnumerateArray())
            {
                if (ReadEntry(item) is { } nested && nested.IsUsable)
                {
                    extra.Add(nested);
                }
            }
        }

        return new DependencyEntry(version, url, sha, Math.Max(0, size), extra);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
