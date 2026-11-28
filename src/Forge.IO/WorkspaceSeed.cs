using Forge.Abstractions;

namespace Forge.IO;

/// <summary>
/// Creates the artifacts tree under a workspace (<c>.forge/context/</c> plus its subfolders and its
/// <c>.gitignore</c>), so the folder the prompt tells the model to write into exists before the first write.
/// </summary>
/// <remarks>
/// Best effort by design: a read-only checkout, a path occupied by a file, or a denied write leaves the workspace as it
/// was and answers false - a session must never fail over a folder it can also do without (the write that needed it fails
/// on its own, with the tool's own message). Idempotent: an existing <c>.gitignore</c> is never rewritten, so a user who
/// added an exception to it keeps it.
/// </remarks>
public static class WorkspaceSeed
{
    /// <summary>True when the tree exists after the call; false when the workspace refused it.</summary>
    public static bool EnsureArtifacts(string? workspaceRoot)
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
            foreach (var folder in WorkspaceLayout.ContextFolders)
            {
                Directory.CreateDirectory(Path.Combine(context, folder));
            }

            var ignore = Path.Combine(context, WorkspaceLayout.IgnoreFileName);
            if (!File.Exists(ignore))
            {
                File.WriteAllText(ignore, WorkspaceLayout.IgnoreEverything + "\n");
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
