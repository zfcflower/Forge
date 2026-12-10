using Forge.Abstractions;

namespace Forge.IO.Paths;

/// <summary>
/// The system's temporary folders, as far as a write or a delete has to care: a file put there is gone when the process is,
/// and no user ever opens it. The five destroying tools refuse such a target (see <c>WriteTool</c> and <c>DeleteTool</c>),
/// which is the one case where a permanent loss is cheap to prevent and the reason for it can be stated in one sentence.
/// </summary>
/// <remarks>
/// Only reads the environment and asks the runtime; it never creates anything, so it is safe to call on the request path.
/// The comparisons are ordinal and case-insensitive on Windows, where the file system is.
/// <para>Callers: every built-in tool that writes or deletes (<c>write</c>, <c>edit</c>, the destination of
/// <c>copy</c>/<c>move</c>, each path of <c>delete</c>) asks about the path it resolved, and <c>shell</c> asks
/// <see cref="TemporaryCommand"/> about the command text - where naming the <c>TMPDIR</c>/<c>TEMP</c> variables is not a temp
/// path at all, because <c>shell</c> points them at the session's scratch folder inside the workspace. That is the whole
/// enforcement: a workspace that itself lives under a temp folder stands the guard down, and a shell command that reaches temp
/// without naming it (a bare <c>mktemp</c>, a language runtime's own scratch files) is out of reach - unless the runtime
/// honours the redirected variables, which is most of them.</para>
/// </remarks>
internal static class TemporaryFolders
{
    private static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly string[] Roots = Discover();

    /// <summary>
    /// Whether <paramref name="path"/> is inside a temporary folder while <paramref name="workspaceRoot"/> is not: a workspace
    /// that itself lives under a temp folder (an automation run) must keep working normally.
    /// </summary>
    internal static bool Swallows(string path, string workspaceRoot) =>
        !string.IsNullOrEmpty(path) && !Inside(workspaceRoot, path) && Contains(path);

    /// <summary>Whether <paramref name="path"/> is inside one of the temporary roots, whoever owns it.</summary>
    internal static bool Contains(string path)
    {
        foreach (var root in Roots)
        {
            if (Inside(root, path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the workspace itself lives under a temporary root (an automation run): the guard then stands down.</summary>
    internal static bool IsWorkspace(string workspaceRoot) => Contains(workspaceRoot);

    /// <summary>
    /// What every tool answers when it refuses one of these paths: the reason, the destination that works, and that the reply
    /// is where the user finds it. One text for all of them, so no tool teaches a different habit.
    /// </summary>
    internal static string Refusal(string tool, string shown) =>
        $"{tool}: '{shown}' is in a temporary folder, where files disappear and the user never sees them. "
        + $"Use {WorkspaceLayout.ContextDirectory}/{WorkspaceLayout.ScratchFolder}/ inside the workspace instead "
        + $"(its path is what the user opens), and keep deliverables under {WorkspaceLayout.ContextDirectory}/.";

    /// <summary>The temporary roots in force, for tests and for the message the tool writes.</summary>
    internal static IReadOnlyList<string> Current => Roots;

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or lies below it.</summary>
    private static bool Inside(string root, string path)
    {
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(root);
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (path.Length == trimmed.Length)
        {
            return string.Equals(path, trimmed, Comparison);
        }

        return path.Length > trimmed.Length
               && path.StartsWith(trimmed, Comparison)
               && (path[trimmed.Length] == Path.DirectorySeparatorChar
                   || path[trimmed.Length] == Path.AltDirectorySeparatorChar);
    }

    private static string[] Discover()
    {
        var found = new List<string>();
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                if (full.Length == 0)
                {
                    return;
                }

                // The resolved form is the one a write is compared against: a tool resolves the target before it asks, and
                // on macOS the temp root is a link (/var -> /private/var) whose two spellings only meet once resolved. The
                // ambient form stays listed because a command text is matched against what the caller typed.
                var real = Path.TrimEndingDirectorySeparator(WorkspacePath.ResolveRealPath(full));
                var roots = real == full ? new[] { full } : new[] { full, real };
                foreach (var root in roots)
                {
                    if (!found.Contains(root, StringComparer.Ordinal))
                    {
                        found.Add(root);
                    }
                }
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException
                                                  or PathTooLongException)
            {
                // A malformed variable is not a temp root; ignore it rather than failing the write it guards.
            }
        }

        Add(Path.GetTempPath());
        Add(Environment.GetEnvironmentVariable("TMPDIR"));
        Add(Environment.GetEnvironmentVariable("TEMP"));
        Add(Environment.GetEnvironmentVariable("TMP"));
        if (!OperatingSystem.IsWindows())
        {
            Add("/tmp");
            Add("/var/tmp");
        }

        return [.. found];
    }
}
