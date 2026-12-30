using System.Net;
using Forge.Abstractions;
using Forge.Core.Net;
using Forge.Core.Tools.Web;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// The shell's web tools: <c>web_fetch</c>, always registered, and <c>web_search</c>, registered only while a usable
/// backend exists. Settings are read live on every call, keys come from the encrypted secret sidecar under the same
/// references the settings page writes (<c>web.&lt;backend&gt;.apiKey</c>), and both clients go through the shared
/// <see cref="ForgeNetworkRuntime"/> stack so proxy/DNS changes apply without a restart.
/// </summary>
internal sealed class ForgeWebTools : IDisposable
{
    private readonly string _settingsPath;
    private readonly string _dataDirectory;
    private readonly NetworkStack _network;
    private readonly HttpClient _http;
    private readonly HttpClient _searchHttp;
    private readonly ITool[] _fetchOnly;
    private readonly ITool[] _withSearch;

    public ForgeWebTools(string settingsPath, string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        _settingsPath = settingsPath;
        _dataDirectory = dataDirectory ?? string.Empty;
        _network = ForgeNetworkRuntime.Stack;
        _http = new HttpClient(_network.CreateHandler(new NetworkHandlerOptions
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            AddressFilter = address => CurrentSettings().AllowPrivateNetwork || !WebFetchTool.IsPrivate(address),
        }))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        try
        {
            _searchHttp = new HttpClient(_network.CreateHandler(new NetworkHandlerOptions
            {
                AutomaticDecompression = DecompressionMethods.All,
            }))
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
        catch
        {
            _http.Dispose();
            throw;
        }

        var fetchOptions = new WebFetchOptions
        {
            AllowPrivateNetwork = () => CurrentSettings().AllowPrivateNetwork,
            ConnectsDirectly = _network.ConnectsDirectly,
        };
        var fetch = new WebFetchTool(
            _http,
            (host, ct) => _network.ResolveAsync(host, ct).AsTask(),
            fetchOptions);
        var search = new WebSearchTool(() => CreateBackend(CurrentSettings()));
        _fetchOnly = [fetch];
        _withSearch = [fetch, search];
    }

    private ForgeWebSearchSettings CurrentSettings() =>
        ForgeSettingsStore.LoadWebSearchSettings(_settingsPath, _dataDirectory);

    public bool SearchAvailable() => CreateBackend(CurrentSettings()) is not null;

    /// <summary>The tools in force right now: <c>web_fetch</c> always, <c>web_search</c> while a backend is configured.</summary>
    public IReadOnlyList<ITool> CreateTools() => SearchAvailable() ? _withSearch : _fetchOnly;

    private IWebSearchBackend? CreateBackend(ForgeWebSearchSettings settings)
    {
        var backend = (settings.SearchBackend ?? string.Empty).Trim().ToLowerInvariant();
        if (backend.Length == 0)
        {
            return null;
        }

        var key = ResolveKey(backend);
        return backend switch
        {
            "brave" when key is not null => new BraveSearchBackend(_searchHttp, key),
            "tavily" when key is not null => new TavilySearchBackend(_searchHttp, key),
            "deepseek" when key is not null => new DeepSeekSearchBackend(_searchHttp, key),
            "exa" => new ExaSearchBackend(_searchHttp, string.IsNullOrWhiteSpace(key) ? null : key),
            "searxng" when IsSearxngUrl(settings.SearxngUrl) => new SearxngSearchBackend(_searchHttp, settings.SearxngUrl),
            _ => null,
        };
    }

    private string? ResolveKey(string backend)
    {
        var secretRef = ForgeSettingsStore.WebSearchSecretRef(backend);
        if (secretRef.Length > 0 && !string.IsNullOrWhiteSpace(_dataDirectory))
        {
            var secrets = ForgeProviderConfigReader.ReadEncryptedSecrets(_dataDirectory);
            if (secrets.TryGetValue(secretRef, out var stored) && !string.IsNullOrWhiteSpace(stored))
            {
                return stored;
            }
        }

        if (!string.Equals(backend, "deepseek", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var model in ForgeProviderConfigReader.Load(_settingsPath, _dataDirectory).Models)
        {
            if (string.IsNullOrWhiteSpace(model.ApiKey))
            {
                continue;
            }

            if (Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out var uri) &&
                (uri.Host.Equals("deepseek.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Host.EndsWith(".deepseek.com", StringComparison.OrdinalIgnoreCase)))
            {
                return model.ApiKey;
            }
        }

        return null;
    }

    private static bool IsSearxngUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    public void Dispose()
    {
        _http.Dispose();
        if (!ReferenceEquals(_searchHttp, _http))
        {
            _searchHttp.Dispose();
        }
    }
}
