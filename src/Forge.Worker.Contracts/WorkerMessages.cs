using System.Text.Json;
using System.Text.Json.Serialization;

namespace Forge.Worker.Contracts;

/// <summary>One wire header. <see cref="Kind"/> is <c>request</c>, <c>response</c> or <c>error</c>; the JSON payload travels separately.</summary>
public sealed record WorkerEnvelope
{
    public string Kind { get; init; } = WorkerProtocol.KindRequest;

    public string Type { get; init; } = string.Empty;

    public long Id { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }
}

/// <summary>First request from a worker: identifies the protocol, contract hash and role.</summary>
public sealed record WorkerHelloRequest
{
    public string ProtocolVersion { get; init; } = string.Empty;

    public string ContractHash { get; init; } = string.Empty;

    public string Mode { get; init; } = WorkerProtocol.ModeScript;

    public int ProcessId { get; init; }

    public string RuntimeVersion { get; init; } = string.Empty;
}

public sealed record WorkerHelloResponse
{
    public bool Accepted { get; init; }

    public string? Reason { get; init; }
}

/// <summary>Run-bound context handed to a single-use script worker.</summary>
public sealed record WorkerCallContext
{
    public string RunId { get; init; } = string.Empty;

    public string SessionId { get; init; } = string.Empty;

    public string WorkingDirectory { get; init; } = string.Empty;

    public int Depth { get; init; }

    public IReadOnlyList<string> PluginChain { get; init; } = [];

    public string? RootRunId { get; init; }
}

/// <summary>One tool declaration of the callable script surface.</summary>
public sealed record WorkerToolDeclaration
{
    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string InputSchemaJson { get; init; } = "{}";

    /// <summary>Mirrors <c>ToolSideEffect</c>: 0 read-only, 1 write, 2 execute.</summary>
    public int SideEffect { get; init; }
}

/// <summary>Trusted script execution limits supplied by the control plane.</summary>
public sealed record WorkerExecutionOptions
{
    public int MaxConcurrentToolCalls { get; init; } = 8;

    public int MaxScriptBytes { get; init; } = 100_000;

    public int MaxResultBytes { get; init; } = 1_000_000;

    public int MaxInnerResultBytes { get; init; } = 32_000;

    public int MaxDiagnosticBytes { get; init; } = 4_000;

    public int MaxDiagnosticCount { get; init; } = 12;

    public int CompilationCacheCapacity { get; init; } = 64;
}

public sealed record ExecuteScriptRequest
{
    /// <summary>Compiled script image produced by the persistent compile worker.</summary>
    public byte[] Image { get; init; } = [];

    public ScriptDescriptor Descriptor { get; init; } = new();

    public WorkerCallContext Context { get; init; } = new();

    /// <summary>Hard safety deadline in milliseconds; the control plane kills the whole process tree at its own deadline.</summary>
    public int TimeoutMilliseconds { get; init; } = 60_000;

    public IReadOnlyList<WorkerToolDeclaration> Tools { get; init; } = [];

    public WorkerExecutionOptions Options { get; init; } = new();
}

/// <summary>Wire form of the script artifact descriptor; the script worker rebuilds and validates the runtime type.</summary>
public sealed record ScriptDescriptor
{
    public string AssemblyName { get; init; } = string.Empty;

    public string SourceHash { get; init; } = string.Empty;

    public string CacheKey { get; init; } = string.Empty;

    public string ContractVersion { get; init; } = string.Empty;

    public string RuntimeVersion { get; init; } = string.Empty;

    public string EntryPointType { get; init; } = string.Empty;

    public string EntryPointMethod { get; init; } = string.Empty;

    public string GlobalsMvid { get; init; } = string.Empty;

    public string PeSha256 { get; init; } = string.Empty;

    public int PeLength { get; init; }
}

public sealed record CompileScriptRequest
{
    public string Code { get; init; } = string.Empty;

    public WorkerExecutionOptions Options { get; init; } = new();
}

public sealed record CompileScriptResponse
{
    public bool Ok { get; init; }

    public byte[]? Image { get; init; }

    public ScriptDescriptor? Descriptor { get; init; }

    public string? Error { get; init; }
}

public sealed record ExecuteScriptResponse
{
    public string Content { get; init; } = string.Empty;

    public bool IsError { get; init; }

    public bool RequiresTermination { get; init; }
}

/// <summary>Wire form of <c>host.tool_call</c>: arguments are embedded as the raw JSON value, never string-escaped.</summary>
public sealed record ToolCallPayload
{
    public string RunId { get; init; } = string.Empty;

    public string ToolName { get; init; } = string.Empty;

    public JsonElement Arguments { get; init; }
}

/// <summary>One inner tool call from a worker as the host callbacks receive it; arguments are JSON text.</summary>
public sealed record ToolCallRequest
{
    public string RunId { get; init; } = string.Empty;

    public string ToolName { get; init; } = string.Empty;

    public string ArgumentsJson { get; init; } = "{}";
}

public sealed record ToolCallResponse
{
    public string Content { get; init; } = string.Empty;

    public bool IsError { get; init; }

    public int Index { get; init; }
}
