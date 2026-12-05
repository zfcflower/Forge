using Forge.App.Lifecycle;
using Forge.App.Localization;

namespace Forge.App.ViewModels;

/// <summary>What the remove-workspace dialog shows: the composed message, the confirm button's label and the branch switch.</summary>
internal sealed record WorkspaceRemovalDialogRequest(
    string Message,
    string ConfirmLabel,
    WorkspaceBranchDeletion? BranchDeletion);

/// <summary>The user's answer: whether the switch was on. A cancelled or closed dialog yields null and nothing is removed.</summary>
internal sealed record WorkspaceRemovalChoice(bool DeleteBranch);

/// <summary>
/// The remove-workspace confirmation (7.3): the message the shell composed (directory, what is deleted, guard reasons) and one
/// switch - "delete the local branch as well", OFF by default and greyed out with its reason when the branch must not be deleted
/// (unmerged work, the default branch, a check that could not answer). The dialog only renders; the answer travels back as a
/// <see cref="WorkspaceRemovalChoice"/> and the shell runs the removal afterwards.
/// </summary>
internal sealed class WorkspaceRemovalDialogViewModel : ObservableObject
{
    public WorkspaceRemovalDialogViewModel(WorkspaceRemovalDialogRequest request)
    {
        Request = request;
    }

    public WorkspaceRemovalDialogRequest Request { get; }

    public string Title => RemovalStrings.LifecycleRemoveWorkspaceTitle;

    public string Message => Request.Message;

    public string ConfirmLabel => Request.ConfirmLabel;

    /// <summary>Whether the switch is shown at all: a workspace on a detached HEAD has no branch to delete.</summary>
    public bool HasBranch => Request.BranchDeletion is not null;

    /// <summary>The switch's label, naming the branch it would delete.</summary>
    public string BranchLabel => Request.BranchDeletion is { } branch ? RemovalStrings.BranchOption(branch.Branch) : string.Empty;

    /// <summary>Off (and unclickable) when the plan refused the branch; the reason goes right under the switch.</summary>
    public bool BranchEnabled => Request.BranchDeletion is { Allowed: true };

    /// <summary>Why the switch cannot be turned on, or null when it can.</summary>
    public string? BranchReason => Request.BranchDeletion?.BlockedReason;

    public bool HasBranchReason => BranchReason is { Length: > 0 };

    /// <summary>The switch, off at first: deleting the branch is the one step here that the trash cannot undo.</summary>
    public bool DeleteBranch
    {
        get;
        set => Set(ref field, value && BranchEnabled);
    }

    public WorkspaceRemovalChoice ToChoice() => new(DeleteBranch);
}
