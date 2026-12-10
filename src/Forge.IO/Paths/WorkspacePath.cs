using Forge.Abstractions;

namespace Forge.IO;

/// <summary>A requested path resolved outside the workspace root, or a path the platform refuses to parse.</summary>
public sealed class WorkspacePathException(string message) : Exception(message)
{
}

/// <summary>
/// Path identity for everything that is bounded by a workspace: one spelling of a path, one answer to "is this inside
/// the workspace", and a resolution that follows the links of every component that already exists so a junction or a
/// symlinked directory cannot be used to step outside the root.
/// <para>Resolution is not a sandbox: a caller that can create links and race the check can still escape (TOCTOU), and
/// the OS permissions of the process still apply. It stops the accidental and the obvious escape, nothing more.</para>
/// </summary>
public static class WorkspacePath
{
    /// <summary>How two spellings of the same path are compared on this platform.</summary>
    public static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>How two spellings of the same path are compared on this platform, as a comparer value.</summary>
    public static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Absolute path with a trailing separator removed; no link is resolved.</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        return Path.TrimEndingDirectorySeparator(full) is { Length: > 0 } trimmed ? trimmed : full;
    }

    /// <summary>A workspace-relative path in the form the walker and the matchers use: forward slashes, no <c>./</c>.</summary>
    public static string NormalizeRelative(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var value = relativePath.Replace('\\', '/');
        while (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        return value;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> itself or below it, without resolving links.</summary>
    public static bool IsUnder(string path, string root)
    {
        var normalizedPath = Normalize(path);
        var normalizedRoot = Normalize(root);
        if (!normalizedPath.StartsWith(normalizedRoot, Comparison))
        {
            return false;
        }

        return normalizedPath.Length == normalizedRoot.Length
            || normalizedPath[normalizedRoot.Length] is '/' or '\\';
    }

    /// <summary>
    /// Resolves the links of every existing component of <paramref name="path"/> and returns the resulting real path.
    /// Components that do not exist yet are appended unchanged, so a not-yet-created file still yields the directory it
    /// would really land in.
    /// </summary>
    public static string ResolveRealPath(string path)
    {
        var full = Normalize(path);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        return ResolveBelow(root, full[root.Length..]);
    }

    /// <summary>Resolves the components of <paramref name="relative"/> one by one below <paramref name="start"/>, which the caller has already resolved.</summary>
    private static string ResolveBelow(string start, string relative)
    {
        var segments = relative.Split(['/', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],StringSplitOptions.RemoveEmptyEntries);
        var current = start;
        for (var index = 0; index < segments.Length; index++)
        {
            var candidate = Path.Combine(current, segments[index]);
            if (!TryAttributes(candidate, index < segments.Length - 1, out var attributes))
            {
                // Nothing below a missing component can be a link, so the rest is appended verbatim: a path that does not
                // exist yet still resolves to where it would really land, not to its deepest existing ancestor.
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

    /// <summary>
    /// True when both spellings name the same path. The normalized spellings are compared first; when they differ, the
    /// links of every existing component are resolved too (macOS <c>/tmp</c> and <c>/var</c> are links).
    /// </summary>
    public static bool SamePath(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), Comparison)
        || string.Equals(ResolveRealPath(left), ResolveRealPath(right), Comparison);

    /// <summary>
    /// Resolves <paramref name="requested"/> (absolute, or relative to <paramref name="root"/>) to a real path that is
    /// inside or equal to <paramref name="root"/>.
    /// </summary>
    /// <exception cref="WorkspacePathException">The path resolved outside the root, or the path cannot be parsed.</exception>
    public static string Resolve(string root, string requested) => Resolve(root, requested, rootIsReal: false);

    /// <summary>
    /// <see cref="Resolve(string, string)"/> for a root the caller already resolved (the file tools'
    /// <c>Root(context)</c>): the root's components are not walked again, and a path lexically below it only has the
    /// components under the root resolved. A path that is not below the root is resolved in full.
    /// </summary>
    /// <param name="allowOutside">
    /// Resolve links but drop the containment requirement: set by a tool for the one call the user allowed across the workspace
    /// boundary (<see cref="Forge.Abstractions.ToolContext.OutOfWorkspaceAllowed"/>). Everything else keeps the workspace as the bound.
    /// </param>
    public static string Resolve(string root, string requested, bool rootIsReal, bool allowOutside = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);
        requested = ExpandHome(requested);

        string realRoot;
        string real;
        try
        {
            realRoot = rootIsReal ? Normalize(root) : ResolveRealPath(root);
            var combined = Normalize(Path.IsPathRooted(requested) ? requested : Path.Combine(root, requested));
            real = rootIsReal && IsUnder(combined, realRoot)
                ? ResolveBelow(realRoot, combined[realRoot.Length..])
                : ResolveRealPath(combined);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspacePathException($"'{requested}' is not a usable path: {exception.Message}");
        }

        if (!allowOutside && !string.Equals(real, realRoot, Comparison) && !IsUnder(real, realRoot))
        {
            throw new WorkspacePathException(
                $"'{requested}' resolves to '{real}', which is outside the workspace '{realRoot}'.");
        }

        return real;
    }

    /// <summary>
    /// <see cref="Resolve(string, string)"/> for a **read**: the workspace is not a bound here. Inside it the path goes through
    /// <see cref="Resolve(string, string)"/>, so a read records the same key an <c>edit</c> later checks; outside it is taken as given
    /// (links resolved). Reading cannot change anything, and a write in that place still refuses or asks.
    /// </summary>
    public static string ResolveReadable(string root, string requested)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);
        requested = ExpandHome(requested);
        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(requested) ? requested : Path.Combine(root, requested));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspacePathException($"'{requested}' is not a usable path: {exception.Message}");
        }

        if (!IsUnder(full, root))
        {
            return ResolveRealPath(full);
        }

        try
        {
            return Resolve(root, requested);
        }
        catch (WorkspacePathException)
        {
            // A link inside the workspace that points outside it: a read follows it, because the workspace is not a bound for
            // reads. A write through the same link still refuses (it goes through Resolve alone).
            return ResolveRealPath(full);
        }
    }

    /// <summary>
    /// Expands a leading <c>~</c> (<c>~</c>, <c>~/…</c>, <c>~\…</c>) through <see cref="HomePath"/>; a path that does not start
    /// with <c>~</c> is returned unchanged. The home directory is normally outside the workspace, so what it names is then judged
    /// like any other path: reads stay open, writes ask unless the call was allowed across the boundary. An unsupported form
    /// (<c>~user</c>) or a host without a home directory is an error rather than a literal <c>~</c> directory.
    /// </summary>
    internal static string ExpandHome(string requested)
    {
        try
        {
            return HomePath.Expand(requested);
        }
        catch (ArgumentException exception)
        {
            throw new WorkspacePathException(exception.Message);
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> (already resolved by the caller) is the user's home directory itself. The comparison
    /// resolves the home's own links too, so a home reached through a symlinked ancestor (<c>/home</c> → <c>/var/home</c> on
    /// some systems) is still recognized - the guard in <see cref="FileOps"/> must not miss it.
    /// </summary>
    internal static bool IsHomeDirectory(string path) =>
        HomePath.Directory is { } home
        && (string.Equals(path, Normalize(home), Comparison) || string.Equals(path, ResolveRealPath(home), Comparison));

    /// <summary>The workspace-relative form of <paramref name="path"/>, with forward slashes; empty for the root itself.</summary>
    public static string RelativeTo(string root, string path)
    {
        var normalizedRoot = Normalize(root);
        var normalized = Normalize(path);
        if (string.Equals(normalized, normalizedRoot, Comparison))
        {
            return string.Empty;
        }

        if (!IsUnder(normalized, normalizedRoot))
        {
            throw new WorkspacePathException($"'{path}' is outside the workspace '{root}'.");
        }

        return NormalizeRelative(normalized[(normalizedRoot.Length + 1)..]);
    }

    /// <summary>
    /// One directory-entry read answers both "does it exist" and "is it a link": the attributes come from a single query,
    /// where <c>File.Exists</c> + <c>Directory.Exists</c> + the link probe were up to four. A missing entry (or a path the
    /// platform cannot read) is reported as absent, which is what the existence checks said.
    /// </summary>
    private static bool TryAttributes(string path, bool likelyDirectory, out FileAttributes attributes)
    {
        // Exists never throws, and it fills the cached data Attributes reads, so a hit costs one query. Only the guess at the
        // kind (inner components are directories) decides which probe goes first; the other is the fallback.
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
