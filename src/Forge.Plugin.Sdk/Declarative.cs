using System.Text.Json;

namespace Forge.Plugin.Sdk;

/// <summary>Marks the single public plugin class in a declarative plugin assembly.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PluginAttribute : Attribute
{
    public string? DisplayName { get; set; }

    public string? Description { get; set; }
}

/// <summary>Marks a tool method. The JSON Schema of its first parameter type is generated at compile time.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class PluginToolAttribute(string name, string description = "") : Attribute
{
    public string Name { get; } = name;

    public string Description { get; } = description;

    public ToolSideEffect SideEffect { get; set; } = ToolSideEffect.Execute;
}

/// <summary>Marks an executable command method.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class PluginCommandAttribute(string name, string description = "") : Attribute
{
    public string Name { get; } = name;

    public string Description { get; } = description;
}

/// <summary>Adds a description to a tool argument property.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class PluginParameterAttribute(string description) : Attribute
{
    public string Description { get; } = description;
}

/// <summary>Execution context handed to a declarative plugin tool or command.</summary>
public sealed class PluginToolContext
{
    public PluginToolContext(string runId, string sessionId, string workingDirectory, IHostFacade host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(host);
        RunId = runId;
        SessionId = sessionId;
        WorkingDirectory = workingDirectory;
        Host = host;
    }

    public string RunId { get; }

    public string SessionId { get; }

    public string WorkingDirectory { get; }

    public IHostFacade Host { get; }
}

public sealed record PluginToolResult(string Content, bool IsError = false);

public sealed record PluginCommandResult(string Output, string? PromptToSend = null, bool IsError = false);

/// <summary>Serialization settings the plugin worker uses to deserialize tool arguments.</summary>
public static class PluginJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}
