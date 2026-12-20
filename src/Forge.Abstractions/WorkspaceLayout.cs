namespace Forge.Abstractions;

/// <summary>
/// The workspace folders the product owns by convention: <c>.forge/</c> holds configuration a repository commits
/// (<c>AGENTS.md</c>, <c>mcp.json</c>, prompt templates), and <c>.forge/context/</c> holds what an agent
/// produces <em>for the user</em> rather than for the codebase - reports, mockups, exported data, drafts - so it must not be
/// committed. A <c>.gitignore</c> inside the context folder carries <see cref="IgnoreEverything"/>, which keeps that one
/// subtree out of git without touching the repository's own ignore file.
/// <para>The paths here are the strings the prompt shows the model, so they are written with <c>/</c> and must stay stable:
/// changing one changes the system prompt, which invalidates every session's cached prefix once.</para>
/// </summary>
public static class WorkspaceLayout
{
    private const string ContextFolderName = "context";

    /// <summary>The configuration directory (tracked by git).</summary>
    public const string ForgeDirectory = ".forge";

    /// <summary>Where deliverables go; ignored by git through its own <c>.gitignore</c>.</summary>
    public const string ContextDirectory = ForgeDirectory + "/" + ContextFolderName;

    /// <summary>Written deliverables: reports, reviews, long notes.</summary>
    public const string ReportsFolder = "reports";

    /// <summary>HTML mockups and images.</summary>
    public const string MockupsFolder = "mockups";

    /// <summary>Exported data and log slices.</summary>
    public const string DataFolder = "data";

    /// <summary>Copies of the files the user attached.</summary>
    public const string AttachmentsFolder = "attachments";

    /// <summary>Drafts and intermediate renders: the only folder whose contents are safe to throw away.</summary>
    public const string ScratchFolder = "_work";

    /// <summary>The context folder's subfolders, in the order the prompt lists them.</summary>
    public static IReadOnlyList<string> ContextFolders { get; } =
        [ReportsFolder, MockupsFolder, DataFolder, AttachmentsFolder, ScratchFolder];

    /// <summary>The ignore file seeded inside the context folder; its content is <see cref="IgnoreEverything"/>.</summary>
    public const string IgnoreFileName = ".gitignore";

    /// <summary>What the seeded ignore file contains: everything below it, nothing else in the repository.</summary>
    public const string IgnoreEverything = "*";

    /// <summary>The context folder's path below a workspace, in the segments the file system wants.</summary>
    public static string ContextPath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, ForgeDirectory, ContextFolderName);

    /// <summary>
    /// One session's own temporary folder: <c>&lt;workspace&gt;/.forge/context/_work/&lt;sessionId&gt;</c>. It is the workspace's
    /// answer to the OS temp folder - the shell tool points the child's <c>TMPDIR</c>/<c>TMP</c>/<c>TEMP</c> at it, so what a
    /// compiler, a package manager or <c>mktemp</c> writes there is readable by the agent, and gone when the session is. The
    /// context folder's seeded <c>.gitignore</c> already covers it.
    /// </summary>
    public static string SessionScratchPath(string workspaceRoot, string sessionId) =>
        Path.Combine(workspaceRoot, ForgeDirectory, ContextFolderName, ScratchFolder, sessionId);

    /// <summary>
    /// The path the prompt shows for one subfolder (<c>.forge/context/reports</c>): always <c>/</c>-separated, because it is
    /// text the model reads and copies into tool calls, not a platform path.
    /// </summary>
    public static string PromptPath(string folder) => ContextDirectory + "/" + folder;
}
