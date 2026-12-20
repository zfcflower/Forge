using System.Collections.Concurrent;
using Forge.Approval;
using Forge.WorkerHost;

namespace Forge.PluginRuntime;

/// <summary>
/// NativeAOT control plane for declarative plugins: compiles and stages source through the compile worker, records
/// explicit approvals in <see cref="ApprovalStore"/>, swaps immutable version directories atomically, and lazily starts
/// one plugin worker per plugin on first tool or command call.
/// </summary>
public sealed partial class PluginRuntimeService : IAsyncDisposable
{
    /// <summary>SDK contract version folded into every approval fingerprint.</summary>
    public const string SdkVersion = "forge.declarative-plugin/1";

    /// <summary>Maximum source size in UTF-16 chars, matching the declarative compiler limit.</summary>
    public const int MaxSourceChars = 1_048_576;

    /// <summary>Maximum source size in UTF-8 bytes on disk.</summary>
    public const int MaxSourceBytes = 4 * 1024 * 1024;

    /// <summary>Maximum compiled or packaged assembly size.</summary>
    public const int MaxAssemblyBytes = 4 * 1024 * 1024;

    /// <summary>Maximum serialized manifest or metadata file size.</summary>
    public const int MaxManifestBytes = 512 * 1024;

    /// <summary>Maximum combined size of a prebuilt package directory.</summary>
    public const int MaxPackageBytes = 16 * 1024 * 1024;

    /// <summary>Timeout used when an invocation does not specify a smaller one.</summary>
    public const int DefaultTimeoutMilliseconds = 120_000;

    /// <summary>Largest timeout accepted for one plugin invocation.</summary>
    public const int MaxTimeoutMilliseconds = 1_200_000;

    public const string ManifestFileName = "manifest.json";

    public const string MetadataFileName = "metadata.json";

    public const string AssemblyFileName = "plugin.dll";

    public const string SourceFileName = "source.cs";

    private const string StateFileName = "state.json";

    private const string PendingDirectoryName = ".pending";

    private const string VersionsDirectoryName = "versions";

    private const int HostDeadlineGraceMilliseconds = 2_000;

    private readonly string pluginsRoot;
    private readonly string pendingRoot;
    private readonly ApprovalStore approvals;
    private readonly PluginWorkerSupervisor supervisor;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly ConcurrentDictionary<string, PluginExecutionGate> pluginGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<PackageCacheKey, VerifiedPackageCacheEntry> verifiedPackages = new();
    private int disposed;

    public PluginRuntimeService(PluginRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.PluginsDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLiveWorkers, 1);

        PluginsDirectory = Path.GetFullPath(options.PluginsDirectory);
        DataDirectory = Path.GetFullPath(options.DataDirectory);
        pluginsRoot = PluginsDirectory;
        pendingRoot = Path.Combine(pluginsRoot, PendingDirectoryName);
        Directory.CreateDirectory(pluginsRoot);
        Directory.CreateDirectory(DataDirectory);

        var workerPath = ResolveWorkerPath(options.WorkerExecutablePath);
        var store = new ApprovalStore(DataDirectory);
        try
        {
            supervisor = new PluginWorkerSupervisor(workerPath, DataDirectory, options.MaxLiveWorkers, options.WorkerIdleTimeout);
            approvals = store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public string PluginsDirectory { get; }

    public string DataDirectory { get; }

    /// <summary>Stops every plugin worker process and releases the approval database.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await supervisor.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            approvals.Dispose();
            mutationGate.Dispose();
            pluginGates.Clear();
            verifiedPackages.Clear();
        }
    }

    private static string ResolveWorkerPath(string? configured)
    {
        var candidate = string.IsNullOrWhiteSpace(configured)
            ? WorkerHostOptions.Locate()
            : Path.GetFullPath(configured.Trim());
        if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
        {
            var detail = string.IsNullOrWhiteSpace(configured)
                ? "set FORGE_CLR_WORKER_PATH or build Forge.ClrWorker"
                : $"'{configured}' does not exist";
            throw new PluginRuntimeException("worker_missing", $"The plugin worker executable was not found ({detail}).");
        }

        return candidate;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

    private PluginExecutionGate GetPluginGate(string pluginId) =>
        pluginGates.GetOrAdd(pluginId, static _ => new PluginExecutionGate());

    private static string RequirePluginId(string? value)
    {
        if (value is null || !PluginNames.IsSafeSegment(value))
        {
            throw new PluginRuntimeException(
                "invalid_request",
                $"'{value}' is not a usable plugin id: use 1-{PluginNames.MaxSegmentLength} characters with no path separators, "
                + "no '..' and no invalid file-name characters.");
        }

        return value;
    }

    private static string RequireVersion(string? value)
    {
        if (value is null || !PluginNames.IsSafeSegment(value))
        {
            throw new PluginRuntimeException(
                "invalid_request",
                $"'{value}' is not a usable plugin version: use 1-{PluginNames.MaxSegmentLength} characters with no path separators, "
                + "no '..' and no invalid file-name characters.");
        }

        return value;
    }

    private void RequireNotBlocked(string pluginId, string version)
    {
        if (approvals.Get(pluginId, version) is not { Status: PluginStatus.Disabled or PluginStatus.Uninstalled } record)
        {
            return;
        }

        throw new PluginRuntimeException(
            "plugin_blocked",
            $"Plugin '{pluginId}' {version} is {record.Status.ToString().ToLowerInvariant()} and stays blocked; use a new version number.");
    }
}
