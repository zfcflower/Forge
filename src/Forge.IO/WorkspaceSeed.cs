using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO;

/// <summary>
/// Creates the artifacts tree under a workspace (<c>.forge/context/</c> plus its subfolders and its
/// <c>.gitignore</c>), so the folder the prompt tells the model to write into exists and stays git-ignored.
/// </summary>
/// <remarks>
/// Best effort by design: a read-only checkout, a path occupied by a file, or a denied write leaves the workspace as it
/// was and answers false - a session must never fail over a folder it can also do without (the write that needed it fails
/// on its own, with the tool's own message). Idempotent: an existing <c>.gitignore</c> is never rewritten, so a user who
/// added an exception to it keeps it.
/// </remarks>
public static class WorkspaceSeed
{
    /// <summary>
    /// Ensures <c>.forge/context/.gitignore</c> exists with <c>*</c> without pre-creating empty artifact subfolders.
    /// Returns true when the ignore file is in place; false when the workspace refused it.
    /// </summary>
    public static bool EnsureContextIgnore(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return false;
        }

        try
        {
            var root = Path.GetFullPath(workspaceRoot);
            var context = WorkspaceLayout.ContextPath(root);
            if (File.Exists(context))
            {
                // A file where the folder belongs: seeding cannot fix that, and deleting it is not ours to decide.
                return false;
            }

            Directory.CreateDirectory(context);
            var ignore = Path.Combine(context, WorkspaceLayout.IgnoreFileName);
            if (!File.Exists(ignore))
            {
                try
                {
                    using var stream = new FileStream(ignore, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(WorkspaceLayout.IgnoreEverything + "\n"));
                }
                catch (IOException) when (File.Exists(ignore))
                {
                    // Another concurrent writer created the ignore file first; keep it untouched.
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Ensures <c>.forge/context/.gitignore</c> when <paramref name="targetPath"/> falls inside <c>.forge/context/</c>.</summary>
    public static bool EnsureContextIgnoreForPath(string? workspaceRoot, string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        try
        {
            var root = WorkspacePath.ResolveRealPath(Path.GetFullPath(workspaceRoot));
            var context = WorkspaceLayout.ContextPath(root);
            var resolvedTarget = WorkspacePath.ResolveRealPath(Path.GetFullPath(targetPath));
            return WorkspacePath.IsUnder(resolvedTarget, context) && EnsureContextIgnore(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True when the full artifacts tree exists after the call; false when the workspace refused it.</summary>
    public static bool EnsureArtifacts(string? workspaceRoot)
    {
        if (!EnsureContextIgnore(workspaceRoot))
        {
            return false;
        }

        try
        {
            var context = WorkspaceLayout.ContextPath(Path.GetFullPath(workspaceRoot!));
            foreach (var folder in WorkspaceLayout.ContextFolders)
            {
                Directory.CreateDirectory(Path.Combine(context, folder));
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            // A workspace that cannot hold the folder is not a broken session: the prompt's rule still stands, and the write
            // that needs the folder reports its own failure.
            return false;
        }
    }
}
