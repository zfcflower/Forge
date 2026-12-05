namespace Forge.App.Localization;

internal static partial class RemovalStrings
{
    /// <summary>The OS trash's name: Recycle Bin on Windows, Trash elsewhere.</summary>
    public static string TrashName => Loc.Instance[
        OperatingSystem.IsWindows() ? Keys.LifecycleTrashWindows : OperatingSystem.IsMacOS() ? Keys.LifecycleTrashMac : Keys.LifecycleTrashLinux];

    /// <summary>What a session removal deletes, and what it leaves alone (the branch and the workspace).</summary>
    public static string SessionRemoveBody => LifecycleRemoveSessionBody(TrashName);

    public static string WorkspaceTrash(string directory) => LifecycleRemoveWorkspaceTrash(directory, TrashName);

    /// <summary>The "delete the local branch as well" switch: its label carries the branch it would delete.</summary>
    public static string BranchOption(string branch) => LifecycleRemoveBranchOption(branch);

    /// <summary>Why that switch is greyed out: unmerged work, the default branch, or a check that could not answer.</summary>
    public static string BranchUnmerged => LifecycleRemoveBranchUnmerged;

    public static string BranchDefault(string branch) => LifecycleRemoveBranchDefault(branch);

    public static string BranchUnverifiable(string reason) => LifecycleRemoveBranchUnverifiable(reason);

    /// <summary>The branch stayed after the workspace went (whatever git said), never a rollback of the removal.</summary>
    public static string BranchFailed(string branch, string reason) => LifecycleRemoveBranchFailed(branch, reason);

    public static string UnmergedForks(IEnumerable<string> branches) =>
        LifecycleRemoveUnmergedForks(string.Join(", ", branches));

    public static string TrashFailed(string reason) => LifecycleRemoveTrashFailed(TrashName, reason);

    public static string ReasonsGrew(IReadOnlyList<string> reasons) =>
        LifecycleRemoveReasonsGrew(string.Join("\n", reasons.Select(static r => "• " + r)));

}