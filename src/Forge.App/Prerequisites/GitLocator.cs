using System.Diagnostics;
using System.Globalization;

namespace Forge.App.Prerequisites;

/// <summary>A git the probe accepted: its directory (what the process PATH adopts) and the executable it resolved.</summary>
internal sealed record GitHit(string Directory, string Executable, Version Version);

/// <summary>
/// Finds git and reads its version. The floor is 2.25 because that is the newest command the workspace layer relies on
/// (<c>sparse-checkout set --cone</c>); <c>switch</c>/<c>restore</c> need 2.23. Anything older is reported as too old
/// rather than used, so the failure lands in the report instead of in the middle of a worktree action.
/// </summary>
internal static class GitLocator
{
    /// <summary>The oldest git the app's command set runs on.</summary>
    public static readonly Version MinimumVersion = new(2, 25);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Resolves git from an ordered list of directories. <paramref name="readVersion"/> receives the executable path and
    /// returns <c>git --version</c>'s first line (tests inject a fake; production runs the real thing).
    /// </summary>
    public static GitHit? Locate(IEnumerable<string> directories, Func<string, string?> readVersion, out PrerequisiteState state)
    {
        ArgumentNullException.ThrowIfNull(directories);
        ArgumentNullException.ThrowIfNull(readVersion);

        state = PrerequisiteState.NotInstalled;
        Version? newestTooOld = null;
        string? tooOldExecutable = null;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            var executable = ExecutableIn(directory);
            if (executable is null)
            {
                continue;
            }

            var text = readVersion(executable);
            if (ParseVersion(text) is not { } version)
            {
                // A shim that would not answer (macOS's /usr/bin/git pops the CLT installer) is not a usable git.
                continue;
            }

            if (version >= MinimumVersion)
            {
                state = PrerequisiteState.Ready;
                return new GitHit(Path.GetFullPath(directory), executable, version);
            }

            if (newestTooOld is null || version > newestTooOld)
            {
                newestTooOld = version;
                tooOldExecutable = executable;
            }
        }

        if (newestTooOld is not null)
        {
            state = PrerequisiteState.TooOld;
            return new GitHit(
                Path.GetDirectoryName(tooOldExecutable!) ?? string.Empty,
                tooOldExecutable!,
                newestTooOld);
        }

        return null;
    }

    /// <summary>Runs <c>git --version</c> with a short timeout; the first line, or null when it could not run at all.</summary>
    public static string? RunVersion(string executable)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            if (!process.Start())
            {
                return null;
            }

            // The read is raced against the same budget: a shim that starts and then neither writes nor exits would
            // otherwise block the probe pipeline forever.
            // Disposed here, not by the process: Process.Dispose leaves a stream the caller has read open, and its overlapped
            // pipe handle would then never be finalized.
            using var stdoutPipe = process.StandardOutput;
            var line = stdoutPipe.ReadLineAsync();
            if (!line.Wait(1500))
            {
                Kill(process);
                return null;
            }

            if (!process.WaitForExit(500))
            {
                Kill(process);
            }

            return line.Result;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone; nothing to clean up.
        }
    }

    /// <summary>Parses <c>git version 2.25.1.windows.1</c> (and <c>2.56.1</c>) into 2.25.1 / 2.56.1.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        const string Prefix = "git version ";
        var span = text.AsSpan().Trim();
        if (span.StartsWith(Prefix, StringComparison.Ordinal))
        {
            span = span[Prefix.Length..];
        }

        var end = span.IndexOfAny(" \t\r\n".AsSpan());
        if (end >= 0)
        {
            span = span[..end];
        }

        var parts = span.ToString().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return null;
        }

        var build = 0;
        if (parts.Length > 2)
        {
            _ = int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out build);
        }

        return new Version(major, minor, build);
    }

    /// <summary>The <c>git</c>/<c>git.exe</c> inside a directory, or null.</summary>
    public static string? ExecutableIn(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "git.exe" : "git");
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }

    /// <summary>True when <paramref name="directory"/> already appears on the given PATH value, so adoption does not reorder a user's own PATH.</summary>
    public static bool OnPath(string directory, string? pathValue)
    {
        if (string.IsNullOrEmpty(pathValue))
        {
            return false;
        }

        var normalized = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var trimmed = entry.Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length > 0 && string.Equals(trimmed, normalized, PathComparison))
            {
                return true;
            }
        }

        return false;
    }
}
