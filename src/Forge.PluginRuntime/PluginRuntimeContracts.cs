using Forge.Approval;
using Forge.Worker.Contracts;

namespace Forge.PluginRuntime;

/// <summary>Configuration of <see cref="PluginRuntimeService"/>: the plugin root, the host data directory and worker limits.</summary>
public sealed record PluginRuntimeOptions
{
    /// <summary>Directory holding installed plugin packages, staged drafts and runtime state.</summary>
    public required string PluginsDirectory { get; init; }

    /// <summary>Host state directory shared with <see cref="ApprovalStore"/> and the plugin worker processes.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Explicit <c>Forge.ClrWorker</c> path; when null, <see cref="Forge.WorkerHost.WorkerHostOptions.Locate"/> resolves it.</summary>
    public string? WorkerExecutablePath { get; init; }

    /// <summary>Maximum number of live plugin worker processes before idle eviction.</summary>
    public int MaxLiveWorkers { get; init; } = 4;

    /// <summary>Idle lifetime of a plugin worker process; the supervisor default applies when null.</summary>
    public TimeSpan? WorkerIdleTimeout { get; init; }
}

/// <summary>One declared dependency of a plugin package, folded into the approval fingerprint.</summary>
public sealed record PluginDependencySpec
{
    public string Name { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;
}

/// <summary>Source compilation request for a declarative plugin.</summary>
public sealed record PluginStageRequest
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public IReadOnlyList<WorkerPermissionSpec> Permissions { get; init; } = [];

    public IReadOnlyList<PluginDependencySpec> Dependencies { get; init; } = [];
}

/// <summary>A compiled and staged plugin draft together with the hashes an approval is recorded against.</summary>
public sealed record StagedPlugin
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string SourceHash { get; init; } = string.Empty;

    public string AssemblySha256 { get; init; } = string.Empty;

    public string DependencyHash { get; init; } = string.Empty;

    public string SdkVersion { get; init; } = string.Empty;

    public bool IsPrebuilt { get; init; }

    public PluginManifest Manifest { get; init; } = new();

    public IReadOnlyList<WorkerPermissionSpec> Permissions { get; init; } = [];

    public IReadOnlyList<PluginDependencySpec> Dependencies { get; init; } = [];

    public IReadOnlyList<WorkerDiagnostic> Diagnostics { get; init; } = [];

    public DateTimeOffset StagedAt { get; init; }
}

/// <summary>Result of compiling or staging a plugin; a failed compile reports diagnostics instead of throwing.</summary>
public sealed record PluginStageResult
{
    public bool Success { get; init; }

    public string? ErrorText { get; init; }

    public IReadOnlyList<WorkerDiagnostic> Diagnostics { get; init; } = [];

    public StagedPlugin? Staged { get; init; }
}

/// <summary>The hashes the user was shown and explicitly approves; commit refuses if the staged bytes differ.</summary>
public sealed record PluginCommitRequest
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string SourceHash { get; init; } = string.Empty;

    public string AssemblySha256 { get; init; } = string.Empty;

    public string DependencyHash { get; init; } = string.Empty;

    public string SdkVersion { get; init; } = string.Empty;
}

/// <summary>One installed plugin version with its persisted approval status and verified package metadata.</summary>
public sealed record InstalledPlugin
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public PluginStatus Status { get; init; }

    public bool IsRunnable { get; init; }

    /// <summary>Reason the plugin cannot run; null when the recorded approval covers the installed bytes.</summary>
    public string? StatusReason { get; init; }

    public PluginManifest Manifest { get; init; } = new();

    public string SourceHash { get; init; } = string.Empty;

    public string AssemblySha256 { get; init; } = string.Empty;

    public string DependencyHash { get; init; } = string.Empty;

    public string SdkVersion { get; init; } = string.Empty;

    public IReadOnlyList<WorkerPermissionSpec> Permissions { get; init; } = [];

    public IReadOnlyList<PluginDependencySpec> Dependencies { get; init; } = [];

    public IReadOnlyList<string> ToolNames { get; init; } = [];

    public IReadOnlyList<string> CommandNames { get; init; } = [];
}

/// <summary>One callable tool of a runnable plugin, ordered by <c>(PluginId, ToolName)</c> ordinal.</summary>
public sealed record PluginToolDescriptor
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public PluginToolManifest Tool { get; init; } = new();
}

/// <summary>One verified snapshot of installed plugins: their runnable tools and count metadata.</summary>
public sealed record PluginCatalogSnapshot
{
    public IReadOnlyList<PluginToolDescriptor> Tools { get; init; } = [];

    public int PluginCount { get; init; }

    public int CommandCount { get; init; }
}

/// <summary>A control-plane refusal or failure with a stable <see cref="Code"/> for callers and diagnostics.</summary>
public sealed class PluginRuntimeException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
