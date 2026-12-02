using System.Runtime.InteropServices;
using Forge.App.Localization;
using Forge.IO;

namespace Forge.App.Prerequisites;

/// <summary>
/// Everything the probe may look at, passed in so the probe itself never reads <see cref="Environment"/>: tests build a
/// temporary tree and assert the whole report. <see cref="RuntimeRoots"/> and <see cref="GitDirectories"/> are ordered by
/// the caller — first hit wins.
/// </summary>
internal sealed record ProbeInputs(
    Architecture Architecture,
    string PathValue,
    IReadOnlyList<string> RuntimeRoots,
    IReadOnlyList<string> GitDirectories,
    // The PATH as the process found it, before git adoption: "not on PATH" describes the user's system, not the process
    // after the app fixed it, so the row does not silently turn green once adoption ran.
    string OriginalPathValue,
    bool JitReady,
    LocText JitDetail,
    string? PowerShellPath,
    string? GitHubCliPath,
    bool? CjkFontReady,
    Func<string, string?> ReadGitVersion,
    // Whether the UI language is drawn with CJK glyphs: only then is a missing CJK font something the user has to act on.
    bool CjkFontsMatter = true);

/// <summary>Turns the environment into <see cref="EnvironmentReport"/>: what was found, where, and whether the app can use it as-is.</summary>
internal static class EnvironmentProbe
{
    /// <summary>Probes one environment. Pure with respect to the process: every input arrives through <paramref name="inputs"/>.</summary>
    public static EnvironmentReport Probe(ProbeInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var items = new List<PrerequisiteItem>(6)
        {
            new(
                PrerequisiteKind.ExtensionHostComponents,
                PrerequisiteLevel.Blocking,
                inputs.JitReady ? PrerequisiteState.Ready : PrerequisiteState.Unusable,
                null,
                null,
                [],
                inputs.JitDetail),
        };

        var searched = new List<string>(inputs.RuntimeRoots.Count);
        var hits = new List<RuntimeHit>(2);
        foreach (var root in inputs.RuntimeRoots)
        {
            searched.Add(root);
            if (RuntimeLocator.Inspect(root, inputs.Architecture) is { } hit)
            {
                hits.Add(hit);
            }
        }

        var runtime = Best(hits);

        // The host is launched through the resolved muxer's full path, so where the runtime sits relative to PATH changes
        // nothing: a hit is ready (a deps/ runtime is never on PATH and must not keep the row "not ready" forever).
        items.Add(new PrerequisiteItem(
            PrerequisiteKind.DotNetRuntime,
            PrerequisiteLevel.Blocking,
            runtime is null ? PrerequisiteState.NotInstalled : PrerequisiteState.Ready,
            runtime?.Version.ToString(3),
            runtime?.MuxerPath,
            searched));

        var git = GitLocator.Locate(inputs.GitDirectories, inputs.ReadGitVersion, out var gitState);
        var gitAdopted = git is not null && gitState == PrerequisiteState.Ready && !GitLocator.OnPath(git.Directory, inputs.OriginalPathValue);
        items.Add(new PrerequisiteItem(
            PrerequisiteKind.Git,
            PrerequisiteLevel.Blocking,
            gitAdopted ? PrerequisiteState.NotOnPath : gitState,
            git?.Version.ToString(3),
            git?.Executable,
            [.. inputs.GitDirectories]));

        items.Add(Simple(PrerequisiteKind.PowerShell, PrerequisiteLevel.Recommended, inputs.PowerShellPath));
        items.Add(Simple(PrerequisiteKind.GitHubCli, PrerequisiteLevel.Optional, inputs.GitHubCliPath));
        items.Add(new PrerequisiteItem(
            PrerequisiteKind.CjkFonts,
            inputs.CjkFontsMatter ? PrerequisiteLevel.Recommended : PrerequisiteLevel.Optional,
            inputs.CjkFontReady switch
            {
                true => PrerequisiteState.Ready,
                false => PrerequisiteState.NotInstalled,
                null => PrerequisiteState.Unknown,
            },
            null,
            null,
            []));

        return new EnvironmentReport(items, runtime?.MuxerPath, gitAdopted ? git!.Directory : null);
    }

    /// <summary>
    /// Reads the live environment into <see cref="ProbeInputs"/>. Runs on a background thread: it touches the registry,
    /// a few dozen directories and (through <paramref name="readGitVersion"/>) one short-lived git process, never the UI
    /// thread and never a network path.
    /// </summary>
    public static ProbeInputs Collect(
        string dataRoot,
        bool jitReady,
        LocText jitDetail,
        bool? cjkFontReady = null,
        Func<string, string?>? readGitVersion = null,
        string? originalPathValue = null,
        bool cjkFontsMatter = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        // A GUI process on macOS inherits a four-entry PATH; /etc/paths.d (where the .NET installer registers itself) and
        // Homebrew are not in it. Complete it before anything reads PATH, so the probe and every child process agree.
        ProcessPath.EnsureMacEntries();
        var architecture = RuntimeInformation.ProcessArchitecture;
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return new ProbeInputs(
            architecture,
            pathValue,
            RuntimeRoots(dataRoot, architecture),
            GitDirectories(dataRoot, pathValue),
            originalPathValue ?? pathValue,
            jitReady,
            jitDetail,
            ShellResolver.FindExecutable("pwsh") ?? ProgramFilesPowerShell(),
            ShellResolver.FindExecutable("gh"),
            cjkFontReady,
            readGitVersion ?? GitLocator.RunVersion,
            cjkFontsMatter);
    }

    /// <summary>The runtime roots in priority order: explicit env vars, PATH, installer registration, well-known directories, then <c>deps/</c>.</summary>
    public static IReadOnlyList<string> RuntimeRoots(string dataRoot, Architecture architecture)
    {
        var arch = architecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };

        var roots = new List<string>(10);
        // The arch suffix is lowercase because that is the name the .NET host itself reads ("DOTNET_ROOT_x64"); Windows
        // compares environment names case-insensitively, macOS and Linux do not.
        AddRoot(roots, Environment.GetEnvironmentVariable("DOTNET_ROOT_" + arch));
        AddRoot(roots, Environment.GetEnvironmentVariable("DOTNET_ROOT"));

        if (ShellResolver.FindExecutable("dotnet") is { } muxer)
        {
            AddRoot(roots, Path.GetDirectoryName(ResolveTarget(muxer)));
        }

        foreach (var root in RegisteredRoots(arch))
        {
            AddRoot(roots, root);
        }

        if (OperatingSystem.IsWindows())
        {
            AddRoot(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"));
        }
        else
        {
            AddRoot(roots, "/usr/local/share/dotnet");
            AddRoot(roots, "/usr/share/dotnet");
            AddRoot(roots, "/usr/lib/dotnet");
            AddRoot(roots, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"));
        }

        foreach (var directory in EnumerateVersionDirectories(Path.Combine(dataRoot, "deps", "dotnet")))
        {
            AddRoot(roots, directory);
        }

        return roots;
        void AddRoot(List<string> list, string? root)
        {
            // An unreadable or malformed source is simply absent: an environment variable or registry value someone else
            // wrote must not take the whole report down.
            if (TryFullPath(root) is not { } full)
            {
                return;
            }

            if (!list.Contains(full, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                list.Add(full);
            }
        }
    }

    /// <summary>The git directories in priority order: the inherited PATH, the per-platform install locations, then <c>deps/</c>.</summary>
    public static IReadOnlyList<string> GitDirectories(string dataRoot, string pathValue)
    {
        var directories = new List<string>(16);
        foreach (var entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Add(entry.Trim('"'));
        }

        if (OperatingSystem.IsWindows())
        {
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd"));
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            // /usr/bin/git is a stub that pops the Command Line Tools installer; only trust it when the tools are installed.
            if (File.Exists("/Library/Developer/CommandLineTools/usr/bin/git") ||
                File.Exists("/Applications/Xcode.app/Contents/Developer/usr/bin/git"))
            {
                Add("/usr/bin");
            }

            Add("/opt/homebrew/bin");
            Add("/usr/local/bin");
        }
        else
        {
            Add("/usr/local/bin");
            Add("/usr/bin");
        }

        foreach (var directory in EnumerateVersionDirectories(Path.Combine(dataRoot, "deps", "git")))
        {
            Add(Path.Combine(directory, "cmd"));
            Add(directory);
        }

        return directories;
        void Add(string directory)
        {
            if (TryFullPath(directory) is not { } full)
            {
                return;
            }

            if (!directories.Contains(full, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                directories.Add(full);
            }
        }
    }

    /// <summary>
    /// Picks across roots the way <see cref="RuntimeLocator.Best"/> picks across versions: an 11.x root always beats a
    /// higher major, and between roots of the same major the higher version wins. A first-hit search would let the order
    /// of installation (or <c>deps/</c>'s recency) decide, not the policy.
    /// </summary>
    private static RuntimeHit? Best(List<RuntimeHit> hits)
    {
        RuntimeHit? best = null;
        foreach (var hit in hits)
        {
            var best11 = best is { } current && current.Version.Major == RuntimeLocator.MinimumMajor;
            var hit11 = hit.Version.Major == RuntimeLocator.MinimumMajor;
            if (best is null ||
                (hit11 && !best11) ||
                (hit11 == best11 && (hit11 ? hit.Version > best.Version
                                            : hit.Version.Major < best.Version.Major ||
                                              (hit.Version.Major == best.Version.Major && hit.Version > best.Version))))
            {
                best = hit;
            }
        }

        return best;
    }

    /// <summary>A trimmed absolute path, or null when the text is empty or not a legal path on this machine.</summary>
    private static string? TryFullPath(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(text.Trim().Trim('"'));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static PrerequisiteItem Simple(PrerequisiteKind kind, PrerequisiteLevel level, string? path) =>
        path is { Length: > 0 }
            ? new PrerequisiteItem(kind, level, PrerequisiteState.Ready, null, path, [])
            : new PrerequisiteItem(kind, level, PrerequisiteState.NotInstalled, null, null, []);

    private static string? ProgramFilesPowerShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>Where the .NET installers record their root, newest mechanism first; unreadable sources are simply absent.</summary>
    private static IEnumerable<string> RegisteredRoots(string arch)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                foreach (var key in new[]
                {
                    $@"SOFTWARE\dotnet\Setup\InstalledVersions\{arch}",
                    $@"SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\{arch}",
                })
                {
                    if (ReadRegistryString(hive, key, "InstallLocation") is { } location)
                    {
                        yield return location;
                    }
                }
            }

            yield break;
        }

        foreach (var file in new[] { "/etc/dotnet/install_location_" + arch, "/etc/dotnet/install_location" })
        {
            if (ReadFirstLine(file) is { } location)
            {
                yield return location;
            }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadRegistryString(Microsoft.Win32.RegistryKey hive, string key, string name)
    {
        try
        {
            using var opened = hive.OpenSubKey(key);
            return opened?.GetValue(name) as string;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static string? ReadFirstLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Version directories under <c>deps/</c>, newest first; missing or unreadable means none.</summary>
    private static IEnumerable<string> EnumerateVersionDirectories(string directory)
    {
        string[] children;
        try
        {
            if (!Directory.Exists(directory))
            {
                return [];
            }

            children = Directory.GetDirectories(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        Array.Sort(children, static (left, right) =>
        {
            var leftVersion = Version.TryParse(Path.GetFileName(left), out var a) ? a : new Version(0, 0);
            var rightVersion = Version.TryParse(Path.GetFileName(right), out var b) ? b : new Version(0, 0);
            return rightVersion.CompareTo(leftVersion);
        });
        return children;
    }

    /// <summary>The real file a symlinked executable points at, so a Unix <c>/usr/local/bin/dotnet</c> link resolves to its root.</summary>
    private static string ResolveTarget(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }
}
