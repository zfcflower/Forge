namespace Forge.Worker.Contracts;

public sealed record WorkerPermissionSpec
{
    public int Kind { get; init; }

    public string? Scope { get; init; }
}

public sealed record PluginToolManifest
{
    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string InputSchemaJson { get; init; } = "{}";

    public int SideEffect { get; init; }

    public string MethodName { get; init; } = string.Empty;

    public string ArgTypeName { get; init; } = string.Empty;
}

public sealed record PluginCommandManifest
{
    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string MethodName { get; init; } = string.Empty;
}

public sealed record PluginManifest
{
    public int SchemaVersion { get; init; } = 1;

    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string EntryTypeName { get; init; } = string.Empty;

    public string AssemblySha256 { get; init; } = string.Empty;

    public IReadOnlyList<PluginToolManifest> Tools { get; init; } = [];

    public IReadOnlyList<PluginCommandManifest> Commands { get; init; } = [];

    public IReadOnlyList<WorkerPermissionSpec> Permissions { get; init; } = [];
}

public sealed record WorkerDiagnostic
{
    public string Severity { get; init; } = "Error";

    public string Code { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public int Line { get; init; }

    public int Column { get; init; }
}

public sealed record CompilePluginRequest
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public IReadOnlyList<WorkerPermissionSpec> Permissions { get; init; } = [];
}

public sealed record CompilePluginResponse
{
    public bool Success { get; init; }

    public string? ErrorText { get; init; }

    public IReadOnlyList<WorkerDiagnostic> Diagnostics { get; init; } = [];

    public PluginManifest? Manifest { get; init; }

    public byte[]? Assembly { get; init; }
}

public sealed record LoadPluginRequest
{
    public PluginManifest Manifest { get; init; } = new();

    public byte[] Assembly { get; init; } = [];
}

public sealed record LoadPluginResponse
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;
}

public sealed record ExecutePluginToolRequest
{
    public string ToolName { get; init; } = string.Empty;

    public string ArgumentsJson { get; init; } = "{}";

    public WorkerCallContext Context { get; init; } = new();

    public int TimeoutMilliseconds { get; init; } = 120_000;
}

public sealed record ExecutePluginToolResponse
{
    public string Content { get; init; } = string.Empty;

    public bool IsError { get; init; }

    /// <summary>True when the plugin call was abandoned at its deadline and this worker process must be discarded.</summary>
    public bool RequiresTermination { get; init; }
}

public sealed record ExecutePluginCommandRequest
{
    public string CommandName { get; init; } = string.Empty;

    public string Arguments { get; init; } = string.Empty;

    public WorkerCallContext Context { get; init; } = new();

    public int TimeoutMilliseconds { get; init; } = 120_000;
}

public sealed record ExecutePluginCommandResponse
{
    public string Output { get; init; } = string.Empty;

    public string? PromptToSend { get; init; }

    public bool IsError { get; init; }

    /// <summary>True when the plugin command was abandoned at its deadline and this worker process must be discarded.</summary>
    public bool RequiresTermination { get; init; }
}
