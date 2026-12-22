using System.Collections.Concurrent;

namespace Forge.Acp;

/// <summary>
/// Locates a command on the process PATH (plus common user tool directories that GUI launches often omit).
/// Windows searches PATHEXT executables (<c>.exe</c>, <c>.cmd</c>, <c>.bat</c>, <c>.com</c>) before the extensionless
/// POSIX shim npm installs beside them; a process start cannot execute that shim.
/// </summary>
public static class AcpExecutable
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(15);
    private static readonly string[] DefaultWindowsExtensions = [".exe", ".cmd", ".bat", ".com", string.Empty];
    private static readonly string[] PosixExtensions = [string.Empty];

    private static readonly ConcurrentDictionary<(string PathKey, string Command), CacheEntry> Cache = new();

    private readonly record struct CacheEntry(string? Resolved, long ExpiresAtTicks);

    /// <summary>Clears the cached PATH lookup results (called on manual refresh).</summary>
    public static void ClearCache() => Cache.Clear();

    /// <summary>The first existing executable named <paramref name="command"/> on the current process PATH, or null.</summary>
    public static string? LocateOnPath(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var trimmed = command.Trim();
        var processPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var now = Environment.TickCount64;
        var key = (processPath, OperatingSystem.IsWindows() ? trimmed.ToUpperInvariant() : trimmed);
        if (Cache.TryGetValue(key, out var cached) && now < cached.ExpiresAtTicks)
        {
            return cached.Resolved;
        }

        var extensions = OperatingSystem.IsWindows() ? GetWindowsExtensions() : PosixExtensions;
        var resolved = LocateOnPath(trimmed, processPath, extensions, File.Exists);
        if (resolved is null && !HasDirectoryComponent(trimmed))
        {
            foreach (var extraDirectory in GetExtraSearchDirectories())
            {
                if (Probe(Path.Combine(extraDirectory, trimmed), extensions, File.Exists) is { } found)
                {
                    resolved = found;
                    break;
                }
            }
        }

        if (Cache.Count > 256)
        {
            Cache.Clear();
        }

        Cache[key] = new CacheEntry(resolved, now + (long)CacheLifetime.TotalMilliseconds);
        return resolved;
    }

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
        if (HasDirectoryComponent(name))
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

    private static bool HasDirectoryComponent(string name) =>
        Path.IsPathRooted(name)
        || name.Contains(Path.DirectorySeparatorChar)
        || name.Contains(Path.AltDirectorySeparatorChar);

    private static string? Probe(string candidate, IReadOnlyList<string> extensions, Func<string, bool> fileExists)
    {
        var existingExt = Path.GetExtension(candidate);
        if (existingExt.Length > 0)
        {
            foreach (var extension in extensions)
            {
                if (extension.Length > 0 && string.Equals(existingExt, extension, StringComparison.OrdinalIgnoreCase))
                {
                    return fileExists(candidate) ? candidate : null;
                }
            }
        }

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

    private static readonly string[] LaunchableWindowsExtensions = [".exe", ".cmd", ".bat", ".com"];

    private static IReadOnlyList<string> GetWindowsExtensions()
    {
        var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathExt))
        {
            return DefaultWindowsExtensions;
        }

        var list = new List<string>(5);
        foreach (var part in pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ext = part.StartsWith('.') ? part.ToLowerInvariant() : "." + part.ToLowerInvariant();
            if (Array.IndexOf(LaunchableWindowsExtensions, ext) >= 0 && !list.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(ext);
            }
        }

        if (list.Count == 0)
        {
            return DefaultWindowsExtensions;
        }

        list.Add(string.Empty);
        return list;
    }

    private static IEnumerable<string> GetExtraSearchDirectories()
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string?[] candidates =
            [
                string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "npm"),
                string.IsNullOrEmpty(localAppData) ? null : Path.Combine(localAppData, "pnpm"),
                string.IsNullOrEmpty(localAppData) ? null : Path.Combine(localAppData, "agy", "bin"),
                string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".local", "bin"),
                string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".cargo", "bin"),
                string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".bun", "bin"),
                string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, "scoop", "shims"),
            ];
            foreach (var dir in candidates)
            {
                if (!string.IsNullOrEmpty(dir) && seen.Add(dir) && Directory.Exists(dir))
                {
                    yield return dir;
                }
            }
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string?[] candidates =
            [
                string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "bin"),
                string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".cargo", "bin"),
                string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".npm-global", "bin"),
                string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".bun", "bin"),
                "/opt/homebrew/bin",
                "/usr/local/bin",
            ];
            foreach (var dir in candidates)
            {
                if (!string.IsNullOrEmpty(dir) && seen.Add(dir) && Directory.Exists(dir))
                {
                    yield return dir;
                }
            }
        }
    }
}
