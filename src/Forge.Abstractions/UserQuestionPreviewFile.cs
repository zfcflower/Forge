namespace Forge.Abstractions;

/// <summary>
/// Resolves the workspace file an <c>ask_user_question</c> preview names. Containment uses the platform's path comparison
/// and resolves every existing symlink, junction or other reparse point first, so a link inside the workspace cannot be
/// used to show a file outside it. The same check runs in the tool (before a card exists) and in the card (before reading
/// a markdown preview).
/// </summary>
internal static class UserQuestionPreviewFile
{
    /// <summary>Returns the real file path inside <paramref name="workspace"/> or throws why it is unusable.</summary>
    public static string Resolve(string workspace, string path)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(path))
        {
            throw new IOException("path is empty");
        }

        var root = Normalize(Path.GetFullPath(workspace));
        string combined;
        try
        {
            combined = Normalize(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new IOException("path is not usable: " + exception.Message, exception);
        }

        if (!IsUnder(combined, root))
        {
            throw new IOException("path is outside the workspace");
        }

        var realRoot = ResolveRealPath(root);
        var real = ResolveRealPath(combined);
        if (!IsUnder(real, realRoot))
        {
            throw new IOException("path is outside the workspace");
        }

        if (Directory.Exists(real))
        {
            throw new IOException("path is not a file");
        }

        if (!File.Exists(real))
        {
            throw new FileNotFoundException("file not found");
        }

        return real;
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return trimmed.Length > 0 ? trimmed : full;
    }

    private static bool IsUnder(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(root, comparison))
        {
            return false;
        }

        return path.Length == root.Length
            || path[root.Length] is '/' or '\\'
            || Path.EndsInDirectorySeparator(root);
    }

    /// <summary>Resolves every existing component's link target, appending components that do not exist yet.</summary>
    private static string ResolveRealPath(string path)
    {
        var full = Normalize(path);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var segments = full[root.Length..].Split(['/', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var index = 0; index < segments.Length; index++)
        {
            var candidate = Path.Combine(current, segments[index]);
            if (!TryAttributes(candidate, index < segments.Length - 1, out var attributes))
            {
                for (; index < segments.Length; index++)
                {
                    current = Path.Combine(current, segments[index]);
                }

                break;
            }

            current = candidate;
            if ((attributes & FileAttributes.ReparsePoint) != 0 && ResolveLinkTarget(candidate) is { } target)
            {
                current = target;
            }
        }

        return Normalize(current);
    }

    private static bool TryAttributes(string path, bool likelyDirectory, out FileAttributes attributes)
    {
        FileSystemInfo first = likelyDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!first.Exists)
        {
            first = likelyDirectory ? new FileInfo(path) : new DirectoryInfo(path);
            if (!first.Exists)
            {
                attributes = default;
                return false;
            }
        }

        attributes = first.Attributes;
        return true;
    }

    private static string? ResolveLinkTarget(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                return null;
            }

            return info.ResolveLinkTarget(returnFinalTarget: true) is { } target ? Normalize(target.FullName) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
