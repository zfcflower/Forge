using Forge.Abstractions;
using Forge.IO.Paths;

namespace Forge.IO;

/// <summary>
/// One session's temporary folder (<see cref="Abstractions.WorkspaceLayout.SessionScratchPath(string, string)"/>): created
/// when it is first needed and deleted when its session is released, so a command's temporary files live inside the
/// workspace — readable by the agent, out of git through the context folder's own ignore file, and reclaimed instead of
/// accumulating in the OS temp folder.
/// </summary>
/// <remarks>
/// Best effort by design, exactly like <see cref="WorkspaceSeed"/>: a read-only checkout, a path occupied by a file or a
/// denied write answers <c>false</c> instead of throwing, and the caller carries on without the folder (a command that
/// needed it fails on its own, with its own message). Idempotent both ways: creating an existing directory and deleting an
/// absent one are successes.
/// </remarks>
public static class SessionScratch
{
    /// <summary>True when the folder exists after the call; false when the file system refused to create it.</summary>
    public static bool Ensure(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var scratchParent = Path.GetDirectoryName(full);
            var contextDir = scratchParent is not null ? Path.GetDirectoryName(scratchParent) : null;
            var forgeDir = contextDir is not null ? Path.GetDirectoryName(contextDir) : null;
            var workspaceRoot = forgeDir is not null ? Path.GetDirectoryName(forgeDir) : null;
            if (workspaceRoot is not null
                && string.Equals(Path.GetFileName(scratchParent), WorkspaceLayout.ScratchFolder, WorkspacePath.Comparison)
                && string.Equals(contextDir, WorkspaceLayout.ContextPath(workspaceRoot), WorkspacePath.Comparison))
            {
                WorkspaceSeed.EnsureContextIgnore(workspaceRoot);
            }

            Directory.CreateDirectory(full);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the folder is gone after the call; false when it could not be removed — a child process still holds a file
    /// in it, or the file system refused. Nothing is thrown: the leftovers are the housekeeping automation's business.
    /// </summary>
    public static bool Remove(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(directory))
            {
                return true;
            }

            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            return false;
        }
    }
}
