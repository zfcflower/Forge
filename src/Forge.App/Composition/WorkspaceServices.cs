using Forge.IO;
using Forge.IO.Tools;
using Forge.Workspace;

namespace Forge.App.Composition;

/// <summary>
/// Workspace-layer services: Git, worktrees, the spec graph and review comments. Construction is cheap and does no I/O;
/// the spec graph is only scanned when someone asks for it.
/// </summary>
internal sealed class WorkspaceServices : IDisposable
{
    private WorkspaceServices(
        string workspaceRoot,
        GitCli git,
        WorktreeManager worktrees,
        SpecGraph specs,
        ReviewStore reviews)
    {
        WorkspaceRoot = workspaceRoot;
        Git = git;
        Worktrees = worktrees;
        Specs = specs;
        Reviews = reviews;
    }

    public string WorkspaceRoot { get; }

    public GitCli Git { get; }

    public WorktreeManager Worktrees { get; }

    public SpecGraph Specs { get; }

    public ReviewStore Reviews { get; }

    /// <param name="toolOptions">
    /// The user's file-tool preferences: the spec graph walks with the same “ignored directories” list the file and
    /// search tools use (plus the workspace's own <c>.gitignore</c>), so “what is not part of the project” has one answer.
    /// </param>
    public static WorkspaceServices Create(AppPaths paths, ToolOptions toolOptions)
    {
        ArgumentNullException.ThrowIfNull(toolOptions);
        var git = new GitCli();
        var root = paths.WorkspaceDirectory;
        return new WorkspaceServices(
            root,
            git,
            new WorktreeManager(git),
            new SpecGraph(root, new SpecGraphOptions { PathFilter = new SearchFilter(root, toolOptions.IgnoredDirectories) }),
            new ReviewStore(Path.Combine(paths.UserDataDirectory, "reviews")));
    }

    /// <summary>
    /// Git runs one child process per call and waits for it and the spec graph holds an in-memory index, so neither has
    /// a teardown at this layer. The review store's gate is the one thing here a Dispose releases; its pooled SQLite
    /// connections stay the process pool's to clear (the forge.db stores do that during their own teardown,
    /// <see cref="AppComposition.DisposeAsync"/>).
    /// </summary>
    public void Dispose()
    {
        Reviews.Dispose();
    }
}
