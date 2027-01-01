using Forge.Worker.Contracts;
using Forge.WorkerHost;

namespace Forge.PluginRuntime;

/// <summary>Configuration of <see cref="PluginRuntimeService"/>: the plugin root, the host data directory and worker limits.</summary>
public sealed record PluginRuntimeOptions
{
    /// <summary>Directory holding installed plugin packages and runtime state.</summary>
    public required string PluginsDirectory { get; init; }

    /// <summary>Host state directory shared with the plugin worker processes.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Explicit <c>Forge.ClrWorker</c> path; when null, <see cref="Forge.WorkerHost.WorkerHostOptions.Locate"/> resolves it.</summary>
    public string? WorkerExecutablePath { get; init; }

    /// <summary>Maximum number of live plugin worker processes before idle eviction.</summary>
    public int MaxLiveWorkers { get; init; } = 4;

    /// <summary>Idle lifetime of a plugin worker process; the supervisor default applies when null.</summary>
    public TimeSpan? WorkerIdleTimeout { get; init; }

    /// <summary>Optional compile worker pool shared with the app's script runtime, so one Roslyn process serves both.</summary>
    public CompileWorkerPool? CompileWorkers { get; init; }
}

/// <summary>One declared dependency of a plugin package.</summary>
public sealed record PluginDependencySpec
{
    public string Name { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;
}

/// <summary>Source installation request for a declarative plugin.</summary>
public sealed record PluginInstallRequest
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public IReadOnlyList<WorkerPermissionSpec> Permissions { get; init; } = [];

    public IReadOnlyList<PluginDependencySpec> Dependencies { get; init; } = [];
}

/// <summary>A verified plugin package together with the hashes recorded against it.</summary>
public sealed record PluginPackage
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

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Result of installing a plugin from source or from a package; a failed compile reports diagnostics instead of throwing.</summary>
public sealed record PluginInstallResult
{
    public bool Success { get; init; }

    public string? ErrorText { get; init; }

    public IReadOnlyList<WorkerDiagnostic> Diagnostics { get; init; } = [];

    public InstalledPlugin? Installed { get; init; }
}

/// <summary>One installed plugin with its enabled switch and the verified package metadata.</summary>
public sealed record InstalledPlugin
{
    public string PluginId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    /// <summary>The user's switch: a disabled plugin keeps its files but registers no tool or command.</summary>
    public bool Enabled { get; init; }

    /// <summary>Why the installed bytes cannot be loaded; null when they verify. Independent of <see cref="Enabled"/>.</summary>
    public string? Problem { get; init; }

    /// <summary>True when the plugin is switched on and its installed bytes verify.</summary>
    public bool IsRunnable => Enabled && Problem is null;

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
