#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ProjectStrings
{
    /// <summary>The collapsible history group of a worktree, with its archived session count.</summary>
    public static string HistoryTitle(long count) => ProjectHistory(TextFormat.Number(count));

    // ---------------------------------------------------------------- accessors: default session titles

    /// <summary>A new general-chat session's title, in the language current at creation; the stored title is user data afterwards.</summary>
    public static string GeneralSessionTitle() =>
        ProjectSessionTitleGeneral(TextFormat.ShortStamp(DateTimeOffset.Now));

    /// <summary>A new worktree session's title, in the language current at creation; the stored title is user data afterwards.</summary>
    public static string WorktreeSessionTitle() =>
        ProjectSessionTitleWorktree(TextFormat.ShortStamp(DateTimeOffset.Now));

    // ---------------------------------------------------------------- accessors: failures and empty states

    /// <summary>The status line after the general workspace failed to register; the message is not translated.</summary>
    public static LocText GeneralWorkspaceFailed(string message) =>
        ProjectGeneralWorkspaceFailedText(LocText.Literal(message));

    /// <summary>The status line after the tree failed to read; the message is not translated.</summary>
    public static LocText TreeFailed(string message) => ProjectTreeFailedText(LocText.Literal(message));

}