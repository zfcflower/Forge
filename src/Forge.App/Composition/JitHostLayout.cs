using Forge.App.Localization;

namespace Forge.App.Composition;

/// <summary>
/// The JIT-side executables the extension host needs: itself, the plugin worker it spawns and the single-use script
/// executor. Located by an explicit directory first (<c>FORGE_JIT_DIR</c>), then the published layout (<c>jit/</c> next to
/// the app), then the sibling build layout under the repository root - so the AOT app never hard-codes a machine path.
/// </summary>
internal sealed record JitHostLayout(string HostPath, string WorkerPath, string ExecutorPath)
{
    public const string DirectoryVariable = "FORGE_JIT_DIR";

    private const string HostAssembly = "Forge.ExtensionHost";

    private const string WorkerAssembly = "Forge.PluginWorker";

    private const string ExecutorAssembly = "Forge.ScriptExecutor";

    private const string TargetFramework = "net11.0";

    private const string PublishedDirectory = "jit";

    private const int ProbeDepth = 8;

    private static readonly string[] Configurations =
#if DEBUG
        ["Debug", "Release"];
#else
        ["Release", "Debug"];
#endif

    /// <summary>Resolves the layout, or returns null with the sentence (as a key) explaining what was searched.</summary>
    public static JitHostLayout? Locate(out LocText problem)
    {
        var host = Resolve(HostAssembly);
        if (host is null)
        {
            problem = ShellStrings.DiagJitHostMissingText(HostAssembly, DirectoryVariable);
            return null;
        }

        var worker = Resolve(WorkerAssembly);
        if (worker is null)
        {
            problem = ShellStrings.DiagJitComponentMissingText(WorkerAssembly, DirectoryVariable);
            return null;
        }

        var executor = Resolve(ExecutorAssembly);
        if (executor is null)
        {
            problem = ShellStrings.DiagJitComponentMissingText(ExecutorAssembly, DirectoryVariable);
            return null;
        }

        problem = default;
        return new JitHostLayout(host, worker, executor);
    }

    private static string? Resolve(string assemblyName)
    {
        var fileName = assemblyName + ".dll";
        foreach (var directory in CandidateDirectories(assemblyName))
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateDirectories(string assemblyName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configured = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var full = Path.GetFullPath(configured);
            if (seen.Add(full))
            {
                yield return full;
            }
        }

        // A published app carries the JIT side in its own jit/ subdirectory (Forge.App.csproj, PublishJitComponents).
        yield return Path.Combine(AppContext.BaseDirectory, PublishedDirectory);

        // Only an app started with FORGE_RUN=1 runs the isolated build: its host lives under artifacts/run/<project>/, and
        // that copy is preferred over src/*/bin, which a build may be writing at the same time. A normal build keeps using
        // src/*/bin and never picks up a stale isolated build.
        var isolated = string.Equals(Environment.GetEnvironmentVariable("FORGE_RUN"), "1", StringComparison.Ordinal);

        var start = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; start is not null && depth < ProbeDepth; depth++, start = start.Parent)
        {
            yield return start.FullName;
            foreach (var configuration in Configurations)
            {
                foreach (var candidate in
                    new[]
                    {
                        isolated
                            ? Path.Combine(start.FullName, "artifacts", "run", assemblyName, configuration, TargetFramework)
                            : Path.Combine(start.FullName, "src", assemblyName, "bin", configuration, TargetFramework),
                        isolated
                            ? Path.Combine(start.FullName, "src", assemblyName, "bin", configuration, TargetFramework)
                            : Path.Combine(start.FullName, "artifacts", "run", assemblyName, configuration, TargetFramework),
                        Path.Combine(start.FullName, "artifacts", "publish", assemblyName, configuration),
                        Path.Combine(start.FullName, "publish", assemblyName, configuration),
                    })
                {
                    if (seen.Add(candidate))
                    {
                        yield return candidate;
                    }
                }
            }
        }
    }
}
