using System.Text;

namespace Forge.App.Backend.Prerequisites;

/// <summary>
/// Mutates <b>this process's</b> PATH only. That is deliberate: every child the app starts (the CLR worker, terminals,
/// the <c>shell</c> tool's shell, MCP servers) inherits it, so a git found outside PATH starts working without editing the
/// user's environment, without elevation and without a restart. The cost is that already-running terminals keep the old
/// value, which the settings page says where it matters.
/// </summary>
internal static class ProcessPath
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Puts <paramref name="directory"/> in front of the process PATH unless it is already there. Returns true when it changed.</summary>
    public static bool Prepend(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        var current = Environment.GetEnvironmentVariable("PATH");
        if (GitLocator.OnPath(directory, current))
        {
            return false;
        }

        var combined = string.IsNullOrEmpty(current)
            ? directory
            : directory + Path.PathSeparator + current;
        Environment.SetEnvironmentVariable("PATH", combined);
        return true;
    }

    /// <summary>
    /// macOS only: a GUI process started from Finder/Dock gets <c>/usr/bin:/bin:/usr/sbin:/sbin</c>, so <c>/etc/paths.d</c>
    /// entries (the .NET installer writes one) and Homebrew's bin never resolve. Reads <c>/etc/paths</c> and
    /// <c>/etc/paths.d/*</c> — the same files <c>path_helper</c> reads — and appends what is missing, after the inherited
    /// entries so nothing the user set is reordered. A no-op everywhere else.
    /// </summary>
    public static void EnsureMacEntries()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var appended = new StringBuilder(current);
        foreach (var directory in MacEntries())
        {
            if (GitLocator.OnPath(directory, appended.ToString()))
            {
                continue;
            }

            if (appended.Length > 0)
            {
                appended.Append(Path.PathSeparator);
            }

            appended.Append(directory);
        }

        if (appended.Length != current.Length)
        {
            Environment.SetEnvironmentVariable("PATH", appended.ToString());
        }
    }

    /// <summary>The directories <c>path_helper</c> would add, in its order: <c>/etc/paths</c>, then <c>/etc/paths.d/*</c> sorted by name.</summary>
    public static IReadOnlyList<string> MacEntries()
    {
        var entries = new List<string>(8);
        ReadLines("/etc/paths", entries);

        try
        {
            if (Directory.Exists("/etc/paths.d"))
            {
                var files = Directory.GetFiles("/etc/paths.d");
                Array.Sort(files, StringComparer.Ordinal);
                foreach (var file in files)
                {
                    ReadLines(file, entries);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // /etc/paths.d unreadable is one fewer entry, not a failed completion.
        }

        return entries;
    }

    private static void ReadLines(string path, List<string> entries)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                if (!entries.Any(entry => string.Equals(entry, trimmed, PathComparison)))
                {
                    entries.Add(trimmed);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable paths file is simply one fewer entry: the inherited PATH still works.
        }
    }
}
