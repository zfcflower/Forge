using System.Runtime.InteropServices;

namespace Forge.App.Prerequisites;

/// <summary>A runtime root the host can be launched through.</summary>
internal sealed record RuntimeHit(string Root, string MuxerPath, Version Version);

/// <summary>
/// Finds a .NET runtime the JIT side can run on: <b>major 11 or higher</b>, this machine's architecture, and a complete
/// shared framework. File-system only — nothing here starts a process, so the probe stays cheap at startup and testable
/// against a temp tree.
/// <para>The version choice mirrors what <c>RollForward=Major</c> does at run time (see the three JIT csproj files):
/// prefer the highest 11.x; when no 11.x exists, the next higher major's highest patch. If the probe and the runtime
/// policy disagreed, startup would report a healthy environment and then fail in the host handshake.</para>
/// </summary>
internal static class RuntimeLocator
{
    /// <summary>The major the JIT side targets. Higher majors are accepted through the roll-forward policy.</summary>
    public const int MinimumMajor = 11;

    private static readonly string[] SharedFramework = ["shared", "Microsoft.NETCore.App"];

    /// <summary>Checks one root; null when it holds no usable runtime.</summary>
    public static RuntimeHit? Inspect(string root, Architecture architecture)
    {
        var muxer = MuxerIn(root);
        if (muxer is null)
        {
            return null;
        }

        // The muxer decides the architecture of everything started through it, so a mismatch disqualifies the whole root
        // rather than just one version.
        if (!ExecutableArchitecture.RunsHere(muxer, architecture))
        {
            return null;
        }

        var fxr = Path.Combine(root, "host", "fxr");
        if (!HasVersionDirectory(fxr))
        {
            return null;
        }

        var shared = Path.Combine(root, SharedFramework[0], SharedFramework[1]);
        var versions = InstalledVersions(shared);
        return Best(versions) is { } best ? new RuntimeHit(root, muxer, best) : null;
    }

    /// <summary>Version directories under a shared-framework folder, parsed; unreadable or unparseable names are skipped.</summary>
    public static IReadOnlyList<Version> InstalledVersions(string sharedFrameworkDirectory)
    {
        string[] directories;
        try
        {
            // Exists-then-enumerate is a race (a directory can vanish, a share can drop); a failed enumeration yields what
            // was read rather than failing the whole probe.
            if (!Directory.Exists(sharedFrameworkDirectory))
            {
                return [];
            }

            directories = Directory.GetDirectories(sharedFrameworkDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var versions = new List<Version>(4);
        foreach (var directory in directories)
        {
            if (Version.TryParse(Path.GetFileName(directory), out var version) && version.Major >= MinimumMajor)
            {
                versions.Add(Normalize(version));
            }
        }

        versions.Sort();
        return versions;
    }

    /// <summary>The version the policy picks out of <paramref name="installed"/>: the highest 11.x, else the next major above 11 and its highest patch.</summary>
    public static Version? Best(IEnumerable<Version> installed)
    {
        Version? best11 = null;
        Version? nextMajor = null;
        foreach (var version in installed)
        {
            if (version.Major < MinimumMajor)
            {
                continue;
            }

            if (version.Major == MinimumMajor)
            {
                if (best11 is null || version > best11)
                {
                    best11 = version;
                }

                continue;
            }

            if (nextMajor is null || version.Major < nextMajor.Major ||
                (version.Major == nextMajor.Major && version > nextMajor))
            {
                nextMajor = version;
            }
        }

        return best11 ?? nextMajor;
    }

    /// <summary>The muxer in a root (<c>dotnet</c> or <c>dotnet.exe</c>), or null.</summary>
    public static string? MuxerIn(string root)
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var candidate = Path.Combine(root, name);
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }

    /// <summary>Drops build metadata a directory name never carries, so <c>Version</c> comparisons stay meaningful.</summary>
    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static bool HasVersionDirectory(string directory)
    {
        try
        {
            return Directory.Exists(directory) &&
                Directory.EnumerateDirectories(directory).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
