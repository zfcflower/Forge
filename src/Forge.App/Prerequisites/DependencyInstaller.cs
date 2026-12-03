using System.Runtime.InteropServices;
using Forge.App.Services;

namespace Forge.App.Prerequisites;

/// <summary>The two things the app can install for itself.</summary>
internal enum DependencyKind
{
    DotNetRuntime,
    Git,
}

/// <summary>One dependency tree already under the data root, as the cleanup list shows it.</summary>
internal sealed record InstalledDependency(DependencyKind Kind, string Version, string Directory, long Bytes, DateTimeOffset InstalledAt)
{
    public string Label => Kind == DependencyKind.DotNetRuntime ? "dotnet" : "git";
}

/// <summary>
/// L1: download a payload into <c>&lt;data root&gt;/deps/&lt;kind&gt;/&lt;version&gt;</c> and make sure it is usable before it becomes
/// visible. Everything happens inside the data root, so replacing the install directory on update never touches it, and no
/// system directory, PATH entry or administrator right is involved.
/// <para>Extraction is guarded twice: every entry goes through <see cref="UpdatePackages.Extract(string, string)"/> (no
/// absolute paths, no <c>..</c>, no links or devices, size bounds) and the tree is verified after extraction (the muxer and
/// shared framework for a runtime, <c>cmd/git</c> for git) before one rename makes it visible. A failed download or
/// extraction leaves no half-installed tree.</para>
/// </summary>
internal sealed class DependencyInstaller : IDisposable
{
    private readonly HttpClient http;
    private readonly string dataRoot;
    private readonly SemaphoreSlim gate = new(1, 1);
    private int disposed;
    /// <summary>Installs between entry and exit, so <see cref="Dispose"/> never pulls the gate out from under one.</summary>
    private int active;

    public DependencyInstaller(HttpClient http, string dataRoot)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        this.http = http;
        this.dataRoot = Path.GetFullPath(dataRoot);
    }

    /// <summary>
    /// The composition root's teardown edge (through <see cref="PrerequisiteService.Dispose"/>). The gate is closed only
    /// when no install is inside it — it is waited on asynchronously only, so one an install still holds releases
    /// nothing — and the <c>http</c> client is not the installer's to dispose (its creator shares it with the catalog
    /// fetch). An install that arrives after is refused through the <see cref="IOException"/> channel that already
    /// reports every other install failure, not by an ObjectDisposedException.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref active) == 0)
        {
            gate.Dispose();
        }
    }

    /// <summary>The RID used to pick payloads and to check the runtime tree; the app's own RID is the right one.</summary>
    public static string Rid => RuntimeInformation.RuntimeIdentifier;

    public string DotNetDirectory => Path.Combine(dataRoot, "deps", "dotnet");

    public string GitDirectory => Path.Combine(dataRoot, "deps", "git");

    /// <summary>Downloads, half-extracted trees and removed trees awaiting deletion; never resolved from.</summary>
    private string StagingDirectory => Path.Combine(dataRoot, "deps", ".staging");

    private string HomeOf(DependencyKind kind) => kind == DependencyKind.DotNetRuntime ? DotNetDirectory : GitDirectory;

    /// <summary>Installs the payload and returns the directory the prerequisite resolves from.</summary>
    public async Task<string> InstallAsync(
        DependencyKind kind,
        DependencyEntry entry,
        Action<PayloadProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Interlocked.Increment(ref active);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                throw new IOException("the installer is gone with the app that owned it");
            }

            // The active count is taken before the disposed check and Dispose reads it after setting its own flag, so
            // an install that passed the check is always inside the count a concurrent Dispose sees: the gate is only
            // ever closed while nothing can still be waiting on or releasing it.
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var home = HomeOf(kind);
                var target = Path.Combine(home, SafeVersion(entry.Version));
                if (IsUsable(kind, target))
                {
                    return target;
                }

                // Leftovers of an earlier run (a crash mid-download, a tree that could not be deleted) go first; the gate makes
                // this the only install, so nothing under .staging is in use.
                TryDelete(StagingDirectory);
                var staging = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    var archive = Path.Combine(staging, "payload" + ArchiveSuffix(entry.Url));
                    _ = await PayloadFetcher.FetchAsync(http, entry, archive, progress, ct).ConfigureAwait(false);

                    // The update package's extractor: no absolute paths, no `..`, no links or devices, size/count/ratio bounds,
                    // Unix modes kept (a muxer without its execute bit is not a runtime).
                    var tree = Path.Combine(staging, "tree");
                    UpdatePackages.Extract(archive, tree);
                    foreach (var extra in entry.Extra)
                    {
                        var extraArchive = Path.Combine(staging, "extra" + ArchiveSuffix(extra.Url));
                        _ = await PayloadFetcher.FetchAsync(http, extra, extraArchive, progress: null, ct).ConfigureAwait(false);
                        UpdatePackages.Extract(extraArchive, ExtraDirectory(kind, tree));
                    }

                    if (!IsUsable(kind, tree))
                    {
                        throw new PayloadFetchException(PayloadFailure.Empty, 0, null, "the payload does not contain the expected files");
                    }

                    Directory.CreateDirectory(home);
                    if (Directory.Exists(target))
                    {
                        // A tree that failed verification earlier: move it out of the way (atomically) rather than leaving both.
                        Directory.Move(target, Path.Combine(staging, "replaced"));
                    }

                    Directory.Move(tree, target);
                    return target;
                }
                finally
                {
                    TryDelete(staging);
                }
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref active);
        }
    }

    /// <summary>
    /// Where git's exec path is in a MinGit tree. Git resolves <c>credential.helper=manager</c> to the dashed program
    /// <c>git-credential-manager</c> and looks here first, so a helper unpacked here needs no absolute path and no shell.
    /// </summary>
    public static string GitExecDirectory(string tree) => Path.Combine(tree, "mingw64", "libexec", "git-core");

    /// <summary>Where an extra payload lands: git's extras (Git Credential Manager) go into its exec path.</summary>
    private static string ExtraDirectory(DependencyKind kind, string tree) =>
        kind == DependencyKind.Git ? GitExecDirectory(tree) : tree;

    /// <summary>What is installed, one entry per version directory — the cleanup list.</summary>
    public IReadOnlyList<InstalledDependency> List()
    {
        var installed = new List<InstalledDependency>(4);
        Collect(DependencyKind.DotNetRuntime, DotNetDirectory, installed);
        Collect(DependencyKind.Git, GitDirectory, installed);
        return installed;
    }

    /// <summary>
    /// Removes one tree and returns the bytes freed. The tree is first renamed out of <c>deps/&lt;kind&gt;</c> — one atomic step
    /// that Windows refuses while any file inside is in use — so a tree is either still whole where the probe looks, or gone
    /// from it; a recursive delete in place would leave a half-deleted runtime that still looks installed. Throws
    /// <see cref="IOException"/>/<see cref="UnauthorizedAccessException"/> when the rename is refused.
    /// </summary>
    public long Remove(DependencyKind kind, string version)
    {
        var directory = Path.Combine(HomeOf(kind), SafeVersion(version));
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var bytes = SizeOf(directory);
        var trash = Path.Combine(StagingDirectory, "removed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(StagingDirectory);
        Directory.Move(directory, trash);

        // What cannot be deleted now (a file still mapped on Unix is fine; Windows refused the rename above instead) is
        // swept with .staging on the next install.
        TryDelete(trash);
        return bytes;
    }

    /// <summary>True when the tree already holds what the prerequisite needs.</summary>
    public static bool IsUsable(DependencyKind kind, string directory)
    {
        try
        {
            if (kind == DependencyKind.Git)
            {
                return File.Exists(Path.Combine(directory, "cmd", OperatingSystem.IsWindows() ? "git.exe" : "git")) ||
                    File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? "git.exe" : "git"));
            }

            var muxer = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var shared = Path.Combine(directory, "shared", "Microsoft.NETCore.App");
            return File.Exists(muxer) &&
                Directory.Exists(Path.Combine(directory, "host", "fxr")) &&
                Directory.Exists(shared) &&
                Directory.EnumerateDirectories(shared).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The version as one directory name under <c>deps/&lt;kind&gt;</c>. The version comes from a downloaded manifest, so it is
    /// refused rather than repaired when it could name anything else: empty, <c>.</c>/<c>..</c> (the kind directory or the
    /// whole <c>deps/</c>), a hidden name (<c>.staging</c>), or a separator.
    /// </summary>
    private static string SafeVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.StartsWith('.') ||
            version.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("the version '" + version + "' is not a directory name.");
        }

        return version;
    }

    private static string ArchiveSuffix(string url) =>
        url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";

    private static void Collect(DependencyKind kind, string home, List<InstalledDependency> installed)
    {
        if (!Directory.Exists(home))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(home))
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith('.') || !IsUsable(kind, directory))
            {
                continue;
            }

            installed.Add(new InstalledDependency(
                kind,
                name,
                directory,
                SizeOf(directory),
                Directory.GetLastWriteTimeUtc(directory)));
        }
    }

    private static long SizeOf(string directory)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A file that vanished mid-walk simply contributes nothing.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable tree reports the bytes counted so far.
        }

        return total;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Leftovers under .staging are removed on the next install; never fail the operation on it.
        }
    }
}
