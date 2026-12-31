using System.Text;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Registry;
using Forge.App.Backend.Providers;

namespace Forge.App.Backend;

/// <summary>
/// ACP registry, installer and probe access for the settings window: the same installer and probe the previous
/// settings dialog used, over this window's data directory.
/// </summary>
internal sealed class ForgeAcpService : IDisposable
{
    private readonly HttpClient http;
    private readonly string dataDirectory;

    public ForgeAcpService(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        this.dataDirectory = dataDirectory;
        var handler = ForgeNetworkRuntime.Stack.CreateHandler(new NetworkHandlerOptions
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        Installer = new AcpInstaller(http, dataDirectory);
    }

    public AcpInstaller Installer { get; }

    public void Dispose() => http.Dispose();

    public Task<AcpRegistryIndex> LoadRegistryAsync(bool forceRefresh, CancellationToken ct) =>
        Installer.RegistryClient.ReadAsync(null, ct, forceRefresh);

    public async Task<AcpProbeResult> ProbeAsync(ForgeEditableProvider provider, CancellationToken ct)
    {
        var config = BuildConfig(provider);
        var result = await AcpProbe.RunAsync(provider.Id, config, WorkingDirectory(), string.Empty, pool: null, ct)
            .ConfigureAwait(true);
        if (result.Ok)
        {
            ForgeProviderProbe.WriteCachedAcpSurface(dataDirectory, provider.Id, result.Models, result.Config);
        }

        return result;
    }

    public async Task AuthenticateAgentAsync(ForgeEditableProvider provider, string methodId, CancellationToken ct)
    {
        var config = BuildConfig(provider);
        var options = BuildHostOptions(provider, config);
        await using var host = new AcpHost(options);
        await host.AuthenticateAsync(methodId, ct).ConfigureAwait(true);
    }

    public (IReadOnlyList<string> Program, IReadOnlyDictionary<string, string> Environment, IReadOnlyDictionary<string, string> DisplayEnvironment)
        BuildTerminalCommand(ForgeEditableProvider provider, AcpAuthMethod method)
    {
        var config = BuildConfig(provider);
        var program = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(method.Command))
        {
            program.Add(method.Command);
            program.AddRange(method.Arguments);
        }
        else
        {
            program.Add(config.Command);
            program.AddRange(RunnerPackageArguments(config.Command, config.Arguments));
            program.AddRange(method.Arguments);
        }

        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in config.Environment)
        {
            if (value is not null)
            {
                environment[name] = value;
            }
        }

        var display = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in AcpHost.DataDirectoryEnvironment(config.DataDirectory, config.AgentId, config.Command))
        {
            if (value is null)
            {
                environment.Remove(name);
                continue;
            }

            environment[name] = value;
            display[name] = value;
        }

        foreach (var (name, value) in method.Environment)
        {
            environment[name] = value;
            display[name] = value;
        }

        return (program, environment, display);
    }

    private AcpProviderConfig BuildConfig(ForgeEditableProvider provider)
    {
        var environment = ParseEnvironment(provider.AcpEnvironment);
        var secrets = ForgeProviderConfigReader.ReadEncryptedSecrets(dataDirectory);
        var resolved = AcpEnvironment.Resolve(
            environment,
            provider.Id,
            reference => secrets.TryGetValue(reference, out var value) ? value : null);
        return new AcpProviderConfig(
            provider.AcpCommand,
            ParseArguments(provider.AcpArgs),
            resolved,
            string.IsNullOrWhiteSpace(provider.AcpDataDir) ? null : provider.AcpDataDir.Trim(),
            string.IsNullOrWhiteSpace(provider.AcpAgent) ? null : provider.AcpAgent.Trim(),
            string.IsNullOrWhiteSpace(provider.AcpAgentVersion) ? null : provider.AcpAgentVersion.Trim());
    }

    private AcpHostOptions BuildHostOptions(ForgeEditableProvider provider, AcpProviderConfig config) => new()
    {
        ProviderId = provider.Id,
        Command = config.Command,
        Arguments = config.Arguments,
        Environment = config.Environment,
        DataDirectory = config.DataDirectory,
        AgentId = config.AgentId,
        AgentVersion = config.AgentVersion,
        ClientVersion = string.Empty,
        HostWorkingDirectory = WorkingDirectory(),
    };

    private string WorkingDirectory()
    {
        var workingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(workingDirectory) ? dataDirectory : workingDirectory;
    }

    private static IReadOnlyList<string> RunnerPackageArguments(string command, IReadOnlyList<string> arguments)
    {
        var runner = Path.GetFileNameWithoutExtension(command.Trim());
        if (string.Equals(runner, "npx", StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Count == 0)
            {
                return [];
            }

            return arguments.Count > 1 && string.Equals(arguments[0], "--yes", StringComparison.Ordinal)
                ? [arguments[0], arguments[1]]
                : [arguments[0]];
        }

        if (string.Equals(runner, "uvx", StringComparison.OrdinalIgnoreCase))
        {
            return arguments.Count > 0 ? [arguments[0]] : [];
        }

        return [];
    }

    public static Dictionary<string, string?> ParseEnvironment(string? text)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var raw in (text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            var equals = line.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            environment[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }

        return environment;
    }

    public static List<string> ParseArguments(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var current = new StringBuilder();
        var quoted = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted != '\0')
            {
                if (ch == quoted)
                {
                    quoted = '\0';
                }
                else if (ch == '\\' && quoted == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    current.Append(ch);
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quoted = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    public static string FormatArguments(IReadOnlyList<string> arguments)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            var argument = arguments[i];
            if (argument.Length == 0 || argument.IndexOfAny([' ', '\t', '"']) >= 0)
            {
                builder.Append('"').Append(argument.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                builder.Append(argument);
            }
        }

        return builder.ToString();
    }

    public static Dictionary<string, string?> CopyRegistryEnvironment(IReadOnlyDictionary<string, string?>? environment)
    {
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (environment is null)
        {
            return copy;
        }

        foreach (var (name, value) in environment)
        {
            if (!AcpEnvironment.HasPlaceholder(value))
            {
                copy[name] = value;
            }
        }

        return copy;
    }

    public static string FormatEnvironment(IReadOnlyDictionary<string, string?> environment)
    {
        var lines = new List<string>(environment.Count);
        foreach (var (name, value) in environment)
        {
            if (value is not null)
            {
                lines.Add(name + "=" + value);
            }
        }

        return string.Join("\n", lines);
    }

    public static Dictionary<string, string?> MergeEnvironment(
        IReadOnlyDictionary<string, string?> registry,
        string? existingText)
    {
        var merged = CopyRegistryEnvironment(registry);
        if (!string.IsNullOrWhiteSpace(existingText))
        {
            foreach (var (name, value) in ParseEnvironment(existingText))
            {
                merged[name] = value;
            }
        }

        return merged;
    }

    public static (bool Ok, string Message) SaveProbedModels(
        string settingsPath,
        string dataDirectory,
        ForgeEditableProvider provider,
        IReadOnlyList<string> models)
    {
        if (models.Count == 0)
        {
            return (true, string.Empty);
        }

        var preferred = models.Contains(provider.DefaultModel, StringComparer.Ordinal)
            ? provider.DefaultModel
            : models[0];
        var updated = provider with { Models = [.. models], DefaultModel = preferred };
        return ForgeSettingsStore.SaveProvider(
            settingsPath,
            dataDirectory,
            updated,
            newApiKey: null,
            setAsDefault: updated.IsDefault);
    }
}
