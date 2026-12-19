using Forge.Abstractions;

namespace Forge.App.Services;

/// <summary>
/// The one rule for "this session produced that artifact": a file under a worktree's <c>.forge/context</c> is the session's
/// when one of its assistant replies names <c>.forge/context/&lt;relative&gt;</c> (a case-insensitive substring - the model
/// writes the location inside a sentence). The artifacts panel's "this session" view and the session-removal cleanup both read
/// this rule, so the panel and what gets removed cannot disagree.
/// </summary>
internal static class WorkspaceArtifacts
{
    /// <summary>The text a reply must contain for <paramref name="relative"/> (relative to the context folder, '/'-separated).</summary>
    public static string ContextKey(string relative) => WorkspaceLayout.ContextDirectory + "/" + relative;

    /// <summary>Whether <paramref name="repliesText"/> points at the file at <paramref name="relative"/>.</summary>
    public static bool IsNamed(string repliesText, string relative) =>
        repliesText.Length > 0
        && relative.Length > 0
        && repliesText.Contains(ContextKey(relative), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether any reply in <paramref name="replies"/> points at <paramref name="relative"/>, without joining them into one string.</summary>
    public static bool IsNamed(IReadOnlyList<string> replies, string relative)
    {
        if (replies.Count == 0 || relative.Length == 0)
        {
            return false;
        }

        var key = ContextKey(relative);
        for (var i = 0; i < replies.Count; i++)
        {
            if (replies[i].Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Every file under <paramref name="contextDirectory"/>, relative to it and '/'-separated, sorted ordinal.</summary>
    public static IReadOnlyList<string> Files(string contextDirectory)
    {
        if (!Directory.Exists(contextDirectory))
        {
            return [];
        }

        try
        {
            var root = Path.GetFullPath(contextDirectory);
            var files = new List<string>();
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (relative.Length > 0 && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal))
                {
                    files.Add(relative);
                }
            }

            files.Sort(StringComparer.Ordinal);
            return files;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder lists no files: the caller treats it as empty, it does not fail the panel or the cleanup.
            return [];
        }
    }

    /// <summary>The files of the context folder the joined replies name.</summary>
    public static IReadOnlyList<string> NamedFiles(string contextDirectory, string repliesText)
    {
        if (repliesText.Length == 0)
        {
            return [];
        }

        var named = new List<string>();
        foreach (var file in Files(contextDirectory))
        {
            if (IsNamed(repliesText, file))
            {
                named.Add(file);
            }
        }

        return named;
    }
}
