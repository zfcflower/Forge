using Forge.Workspace;

namespace Forge.App.Cushty.Backend;

internal sealed partial class ForgeBackendService
{
    private sealed record ForgeGitRepoScope(string Root, string Prefix);

    private static StringComparison GitScopeComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private async Task<ForgeGitRepoScope?> ResolveGitRepoScopeAsync(string workingDirectory, CancellationToken ct)
    {
        var root = await _git.GetRepositoryRootAsync(workingDirectory, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var relative = Path.GetRelativePath(root, workingDirectory).Replace(Path.DirectorySeparatorChar, '/').Replace('\\', '/');
        if (relative is "." or "")
        {
            return new ForgeGitRepoScope(root, string.Empty);
        }

        return new ForgeGitRepoScope(root, relative.TrimEnd('/') + "/");
    }

    /// <summary>
    /// Turns a repository-relative path into the session-relative path the panels show, or returns false when the path is
    /// outside the session's directory and therefore another tree's row.
    /// </summary>
    private static bool TryStripGitScopePath(string path, string prefix, out string relative)
    {
        var normalized = path.Replace('\\', '/');
        if (prefix.Length == 0)
        {
            relative = normalized;
            return normalized.Length > 0;
        }

        if (normalized.StartsWith(prefix, GitScopeComparison))
        {
            relative = normalized[prefix.Length..];
            return relative.Length > 0;
        }

        relative = string.Empty;
        return false;
    }

    private static string StripGitScopePathIfPresent(string path, string prefix)
    {
        var normalized = path.Replace('\\', '/');
        return prefix.Length > 0 && normalized.StartsWith(prefix, GitScopeComparison)
            ? normalized[prefix.Length..]
            : normalized;
    }

    private static IReadOnlyList<GitStatusEntry> FilterAndStripGitEntries(
        IReadOnlyList<GitStatusEntry> entries,
        string prefix)
    {
        if (entries.Count == 0 || prefix.Length == 0)
        {
            return entries;
        }

        var result = new List<GitStatusEntry>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!TryStripGitScopePath(entry.Path, prefix, out var relative))
            {
                continue;
            }

            var original = entry.OriginalPath is { Length: > 0 } oldPath
                ? StripGitScopePathIfPresent(oldPath, prefix)
                : null;
            result.Add(entry with { Path = relative, OriginalPath = original });
        }

        return result;
    }

    private static IReadOnlyList<string> StripGitScopePaths(IReadOnlyList<string> paths, string prefix)
    {
        if (paths.Count == 0 || prefix.Length == 0)
        {
            return paths;
        }

        var result = new List<string>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            if (TryStripGitScopePath(paths[i], prefix, out var relative))
            {
                result.Add(relative);
            }
        }

        return result;
    }
}
