using Forge.Abstractions;
using Forge.Core.Providers;

namespace Forge.App.Providers;

/// <summary>Builds ACP provider definitions for the settings page (forge-app-settings R7).</summary>
internal static class AcpDefinitions
{
    /// <summary>A fresh definition with no FORGE credential, no HTTP fields and an empty model list (「已安装，未探测」).</summary>
    public static ProviderDefinition New(IReadOnlyList<ConnectedProvider> providers, string displayName, string idBase = "acp")
    {
        ArgumentNullException.ThrowIfNull(providers);
        var candidate = string.IsNullOrWhiteSpace(idBase) ? "acp" : idBase.Trim().ToLowerInvariant();
        var id = candidate;
        for (var index = 2; providers.Any(provider => string.Equals(provider.Id, id, StringComparison.Ordinal)); index++)
        {
            id = candidate + "-" + index;
        }

        return new ProviderDefinition
        {
            Id = id,
            PresetId = ProviderPresets.CustomId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "ACP agent" : displayName.Trim(),
            Protocol = ProviderProtocol.Acp,
            BaseUrl = string.Empty,
            CredentialKind = ProviderCredentialKind.None,
            Models = [],
            DefaultModel = string.Empty,
            Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
            Acp = AcpProviderConfig.Empty,
        };
    }

    /// <summary>Parses "KEY=VALUE" lines (one per line) into the child environment; a value without '=' is ignored.</summary>
    public static Dictionary<string, string?> ParseEnvironment(string text)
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

    /// <summary>Parses an argument line into separate arguments (quotes group words, so a path with spaces survives).</summary>
    public static List<string> ParseArguments(string text)
    {
        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = '\0';
        foreach (var character in text ?? string.Empty)
        {
            if (quoted != '\0')
            {
                if (character == quoted)
                {
                    quoted = '\0';
                }
                else
                {
                    current.Append(character);
                }

                continue;
            }

            if (character is '"' or '\'')
            {
                quoted = character;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            arguments.Add(current.ToString());
        }

        return arguments;
    }
}
