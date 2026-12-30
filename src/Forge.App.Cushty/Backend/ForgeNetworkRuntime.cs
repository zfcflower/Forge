using Forge.Abstractions;
using Forge.Core.Net;
using Forge.Core.Providers;

namespace Forge.App.Cushty.Backend;

/// <summary>
/// The process-wide network stack shared by the Cushty workbench backend, settings window and its HTTP helpers. Clients
/// created through it swap their connection pool when the settings page applies new DNS or proxy settings, so a change
/// reaches every outbound connection without rebuilding services.
/// </summary>
internal static class ForgeNetworkRuntime
{
    private static readonly Lock Gate = new();
    private static NetworkStack? _stack;
    private static string _settingsPath = string.Empty;

    public static NetworkStack Stack
    {
        get
        {
            lock (Gate)
            {
                if (_stack is null)
                {
                    var paths = ForgeAppPaths.Create();
                    _stack = new NetworkStack(ForgeSettingsStore.LoadNetworkSettings(paths.SettingsPath).ToCore());
                    _settingsPath = paths.SettingsPath;
                }

                return _stack;
            }
        }
    }

    public static void Initialize(string settingsPath)
    {
        if (string.IsNullOrWhiteSpace(settingsPath))
        {
            return;
        }

        lock (Gate)
        {
            var settings = ForgeSettingsStore.LoadNetworkSettings(settingsPath).ToCore();
            if (_stack is null)
            {
                _stack = new NetworkStack(settings);
            }
            else
            {
                _stack.Apply(settings);
            }

            _settingsPath = settingsPath;
        }
    }

    public static void Apply(ForgeNetworkSettings settings) => Stack.Apply(settings.ToCore());

    public static HttpClient CreateStreamingClient() => ProviderHttpClient.Create(Stack);

    public static HttpClient CreateMetadataClient() => ProviderHttpClient.CreateCompressed(Stack);
}
