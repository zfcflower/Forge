#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class RemovalStrings
{
    /// <summary>The OS trash's name: Recycle Bin on Windows, Trash elsewhere.</summary>
    public static string TrashName => Loc.Instance[
        OperatingSystem.IsWindows() ? Keys.LifecycleTrashWindows : OperatingSystem.IsMacOS() ? Keys.LifecycleTrashMac : Keys.LifecycleTrashLinux];

    /// <summary>What a session removal deletes, and what it leaves alone (the branch and the workspace).</summary>
    public static string SessionRemoveBody => LifecycleRemoveSessionBody(TrashName);

    public static string WorkspaceTrash(string directory) => LifecycleRemoveWorkspaceTrash(directory, TrashName);

    public static string UnmergedForks(IEnumerable<string> branches) =>
        LifecycleRemoveUnmergedForks(string.Join(", ", branches));

    public static string TrashFailed(string reason) => LifecycleRemoveTrashFailed(TrashName, reason);

    public static string ReasonsGrew(IReadOnlyList<string> reasons) =>
        LifecycleRemoveReasonsGrew(string.Join("\n", reasons.Select(static r => "• " + r)));

}