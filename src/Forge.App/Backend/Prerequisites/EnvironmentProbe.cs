using Forge.IO;

namespace Forge.App.Backend.Prerequisites;

/// <summary>
/// Everything the probe may look at, passed in so the probe itself never reads <see cref="Environment"/>: tests build a
/// temporary tree and assert the whole report. <see cref="GitDirectories"/> is ordered by the caller - first hit wins.
/// </summary>
internal sealed record ProbeInputs(
    IReadOnlyList<string> GitDirectories,
    // The PATH as the process found it, before git adoption: "not on path" describes the user's system, not the process
    // after the app fixed it, so the row does not silently turn green once adoption ran.
    string OriginalPathValue,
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

        var items = new List<PrerequisiteItem>(4);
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

        return new EnvironmentReport(items, gitAdopted ? git!.Directory : null);
    }

    /// <summary>
    /// Reads the live environment into <see cref="ProbeInputs"/>. Runs on a background thread: it touches a few dozen
    /// directories and (through <paramref name="readGitVersion"/>) one short-lived git process, never the UI thread and
    /// never a network path.
    /// </summary>
    public static ProbeInputs Collect(
        string dataRoot,
        bool? cjkFontReady = null,
        Func<string, string?>? readGitVersion = null,
        string? originalPathValue = null,
        bool cjkFontsMatter = true,
        string? configuredGitHubCli = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        // A GUI process on macOS inherits a four-entry PATH; /etc/paths.d and Homebrew are not in it. Complete it before
        // anything reads PATH, so the probe and every child process agree.
        ProcessPath.EnsureMacEntries();
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        // A gh the user pointed the settings at is the one the git surfaces run, so the probe has to look at it before
        // falling back to PATH.
        var configuredGh = TryFullPath(configuredGitHubCli);
        return new ProbeInputs(
            GitDirectories(dataRoot, pathValue),
            originalPathValue ?? pathValue,
            ShellResolver.FindExecutable("pwsh") ?? ProgramFilesPowerShell(),
            configuredGh is { Length: > 0 } && File.Exists(configuredGh) ? configuredGh : ShellResolver.FindExecutable("gh"),
            cjkFontReady,
            readGitVersion ?? GitLocator.RunVersion,
            cjkFontsMatter);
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
}
