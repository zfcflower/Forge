using System.Text.Json;

namespace Forge.Acp.Protocol;

/// <summary>How one authentication method is completed.</summary>
public enum AcpAuthMethodKind
{
    /// <summary>The client calls <c>authenticate</c> with the method id; the agent handles the flow.</summary>
    Agent,

    /// <summary>The user runs a command in a terminal; the agent's CLI stores the credentials in its own home.</summary>
    Terminal,

    /// <summary>The user supplies environment values for the agent process; Forge keeps them in its encrypted secret store.</summary>
    Environment,
}

/// <summary>One environment variable an <see cref="AcpAuthMethodKind.Environment"/> method asks for.</summary>
/// <param name="Name">The environment variable name.</param>
/// <param name="Label">The agent's label for the variable, or null when it gave none.</param>
/// <param name="Secret">True when the value should be entered as a secret.</param>
/// <param name="Optional">True when the value may be left empty.</param>
public sealed record AcpAuthVariable(string Name, string? Label, bool Secret, bool Optional);

/// <summary>One sign-in method an ACP agent reported in its <c>initialize</c> response.</summary>
/// <param name="Id">The method id passed to <c>authenticate</c>.</param>
/// <param name="Name">The display name.</param>
/// <param name="Description">The agent's description, or empty.</param>
/// <param name="Kind">How the sign-in is completed.</param>
/// <param name="Variables">The declared variables for an environment method; empty otherwise.</param>
/// <param name="Link">An HTTPS link to the variables page, or null.</param>
/// <param name="Command">An explicit terminal-auth command from <c>_meta.terminal-auth</c>, or null to use the provider executable.</param>
/// <param name="Arguments">Extra arguments for the terminal command.</param>
/// <param name="Environment">Environment overrides for the terminal command.</param>
public sealed record AcpAuthMethod(
    string Id,
    string Name,
    string Description,
    AcpAuthMethodKind Kind,
    IReadOnlyList<AcpAuthVariable> Variables,
    string? Link,
    string? Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>Parses the <c>authMethods</c> array of an ACP <c>initialize</c> response.</summary>
internal static class AcpAuth
{
    public static IReadOnlyList<AcpAuthMethod> ParseMethods(JsonElement initializeResult)
    {
        if (initializeResult.ValueKind != JsonValueKind.Object
            || !initializeResult.TryGetProperty("authMethods", out var methods)
            || methods.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var parsed = new List<AcpAuthMethod>(4);
        foreach (var item in methods.EnumerateArray())
        {
            if (ParseMethod(item) is { } method)
            {
                parsed.Add(method);
            }
        }

        return parsed;
    }

    private static AcpAuthMethod? ParseMethod(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = Trimmed(AcpJson.GetString(element, "id"));
        if (id is null)
        {
            return null;
        }

        var type = "agent";
        if (element.TryGetProperty("type", out var typeElement))
        {
            if (typeElement.ValueKind == JsonValueKind.String)
            {
                type = (typeElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            }
            else if (typeElement.ValueKind != JsonValueKind.Null)
            {
                return null;
            }
        }

        if (type.Length == 0)
        {
            return null;
        }

        var description = AcpJson.GetString(element, "description") ?? string.Empty;
        var declaredName = Trimmed(AcpJson.GetString(element, "name"));
        var name = declaredName ?? id;
        if (type is "agent" or "terminal" && TryTerminalMeta(element, out var terminal))
        {
            var metaName = Trimmed(AcpJson.GetString(terminal, "label"));
            var command = Trimmed(AcpJson.GetString(terminal, "command"))!;
            var arguments = terminal.TryGetProperty("args", out var metaArgs) && metaArgs.ValueKind == JsonValueKind.Array
                ? Strings(metaArgs)
                : Strings(element, "args");
            return new AcpAuthMethod(
                id,
                declaredName ?? metaName ?? id,
                description,
                AcpAuthMethodKind.Terminal,
                [],
                null,
                command,
                arguments,
                Map(element, "env"));
        }

        switch (type)
        {
            case "agent":
                return new AcpAuthMethod(id, name, description, AcpAuthMethodKind.Agent, [], null, null, [], EmptyMap());
            case "terminal":
                return new AcpAuthMethod(
                    id,
                    name,
                    description,
                    AcpAuthMethodKind.Terminal,
                    [],
                    null,
                    null,
                    Strings(element, "args"),
                    Map(element, "env"));
            case "env_var":
                var variables = Variables(element);
                if (variables.Count == 0)
                {
                    return null;
                }

                return new AcpAuthMethod(
                    id,
                    name,
                    description,
                    AcpAuthMethodKind.Environment,
                    variables,
                    HttpsLink(AcpJson.GetString(element, "link")),
                    null,
                    [],
                    EmptyMap());
            default:
                return null;
        }
    }

    private static bool TryTerminalMeta(JsonElement element, out JsonElement terminal)
    {
        terminal = default;
        return element.TryGetProperty("_meta", out var meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("terminal-auth", out terminal)
            && terminal.ValueKind == JsonValueKind.Object
            && Trimmed(AcpJson.GetString(terminal, "command")) is not null;
    }

    private static List<AcpAuthVariable> Variables(JsonElement element)
    {
        var variables = new List<AcpAuthVariable>(2);
        if (element.TryGetProperty("vars", out var vars) && vars.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in vars.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = Trimmed(AcpJson.GetString(item, "name"));
                if (name is null)
                {
                    continue;
                }

                // ACP's env_var variables are secrets unless the agent explicitly marks them otherwise.
                var secret = !item.TryGetProperty("secret", out var secretMark) || secretMark.ValueKind != JsonValueKind.False;
                variables.Add(new AcpAuthVariable(
                    name,
                    Trimmed(AcpJson.GetString(item, "label")),
                    secret,
                    AcpJson.GetBoolean(item, "optional")));
            }
        }

        if (variables.Count == 0 && Trimmed(AcpJson.GetString(element, "varName")) is { } legacy)
        {
            variables.Add(new AcpAuthVariable(legacy, null, true, false));
        }

        return variables;
    }

    private static IReadOnlyList<string> Strings(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Array
            ? Strings(value)
            : [];

    private static List<string> Strings(JsonElement array)
    {
        var values = new List<string>(4);
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value)
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static IReadOnlyDictionary<string, string> Map(JsonElement element, string name)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var map)
            || map.ValueKind != JsonValueKind.Object)
        {
            return values;
        }

        foreach (var property in map.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } value)
            {
                values[property.Name] = value;
            }
        }

        return values;
    }

    private static IReadOnlyDictionary<string, string> EmptyMap() => new Dictionary<string, string>(StringComparer.Ordinal);

    private static string? HttpsLink(string? value) =>
        Trimmed(value) is { } link
        && Uri.TryCreate(link, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? link
            : null;

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
