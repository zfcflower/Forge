namespace Forge.Acp;

/// <summary>
/// Locates a command on the process PATH. Windows searches PATHEXT executables (<c>.exe</c>, <c>.cmd</c>, <c>.bat</c>,
/// <c>.com</c>) before the extensionless POSIX shim npm installs beside them; a process start cannot execute that shim.
/// </summary>
public static class AcpExecutable
{
    private static readonly string[] WindowsExtensions = [".exe", ".cmd", ".bat", ".com", string.Empty];
    private static readonly string[] PosixExtensions = [string.Empty];

    /// <summary>The first existing executable named <paramref name="command"/> on the current process PATH, or null.</summary>
    public static string? LocateOnPath(string command) =>
        LocateOnPath(
            command,
            Environment.GetEnvironmentVariable("PATH") ?? string.Empty,
            OperatingSystem.IsWindows() ? WindowsExtensions : PosixExtensions,
            File.Exists);

    internal static string? LocateOnPath(
        string command,
        string? path,
        IReadOnlyList<string> extensions,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        ArgumentNullException.ThrowIfNull(fileExists);
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var name = command.Trim();
        if (Path.IsPathRooted(name)
            || name.Contains(Path.DirectorySeparatorChar)
            || name.Contains(Path.AltDirectorySeparatorChar))
        {
            return Probe(name, extensions, fileExists);
        }

        foreach (var directory in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (Probe(Path.Combine(trimmed, name), extensions, fileExists) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string? Probe(string candidate, IReadOnlyList<string> extensions, Func<string, bool> fileExists)
    {
        foreach (var extension in extensions)
        {
            var path = candidate + extension;
            if (fileExists(path))
            {
                return path;
            }
        }

        return null;
    }
}
