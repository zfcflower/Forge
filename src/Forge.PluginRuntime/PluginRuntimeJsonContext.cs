using System.Text.Json.Serialization;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

/// <summary>Pointer to one immutable installed version directory under <c>&lt;plugins&gt;/&lt;id&gt;/versions/</c>.</summary>
internal sealed record PluginVersionPointer
{
    public string Version { get; init; } = string.Empty;

    public string SourceHash { get; init; } = string.Empty;

    public string AssemblySha256 { get; init; } = string.Empty;

    public string DependencyHash { get; init; } = string.Empty;

    public string SdkVersion { get; init; } = string.Empty;

    public string Directory { get; init; } = string.Empty;
}

/// <summary>Durable state of one installed plugin: the active version and the user's enabled switch.</summary>
internal sealed record PluginRuntimeState
{
    public int SchemaVersion { get; init; } = 1;

    public string PluginId { get; init; } = string.Empty;

    /// <summary>The user's switch; a state file written before the switch existed reads as enabled.</summary>
    public bool Enabled { get; init; } = true;

    public PluginVersionPointer? Active { get; init; }
}

/// <summary>Metadata stored beside every installed package: the hashes and declarations the runtime verifies.</summary>
internal sealed record PluginPackageMetadata
{
    public int SchemaVersion { get; init; } = 1;

    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string SourceHash { get; init; } = string.Empty;

    public string AssemblySha256 { get; init; } = string.Empty;

    public string DependencyHash { get; init; } = string.Empty;

    public string SdkVersion { get; init; } = string.Empty;

    public bool IsPrebuilt { get; init; }

    public PluginDependencySpec[] Dependencies { get; init; } = [];

    public WorkerPermissionSpec[] Permissions { get; init; } = [];

    public WorkerDiagnostic[] Diagnostics { get; init; } = [];

    public DateTimeOffset CreatedAt { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true)]
[JsonSerializable(typeof(PluginRuntimeState))]
[JsonSerializable(typeof(PluginPackageMetadata))]
[JsonSerializable(typeof(PluginDependencySpec))]
[JsonSerializable(typeof(WorkerPermissionSpec))]
[JsonSerializable(typeof(WorkerDiagnostic))]
internal sealed partial class PluginRuntimeJsonContext : JsonSerializerContext;
