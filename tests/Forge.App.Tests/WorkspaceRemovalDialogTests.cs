using Forge.App.Lifecycle;
using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The remove-workspace dialog: one switch, off by default, and it cannot be turned on where the removal plan refused the
/// branch. The dialog only renders the plan's answer, so these are the values the shell reads back.
/// </summary>
public sealed class WorkspaceRemovalDialogTests
{
    [Fact]
    public void The_branch_switch_starts_off_and_carries_the_user_s_answer_back()
    {
        var model = new WorkspaceRemovalDialogViewModel(
            new WorkspaceRemovalDialogRequest("message", "Remove", new WorkspaceBranchDeletion("forge/session-1", null)));

        Assert.True(model.HasBranch);
        Assert.True(model.BranchEnabled);
        Assert.False(model.HasBranchReason);
        Assert.False(model.DeleteBranch);
        Assert.False(model.ToChoice().DeleteBranch);

        model.DeleteBranch = true;

        Assert.True(model.ToChoice().DeleteBranch);
    }

    [Fact]
    public void A_branch_the_plan_refused_cannot_be_switched_on_and_shows_the_reason()
    {
        var reason = RemovalStrings.BranchDefault("main");
        var model = new WorkspaceRemovalDialogViewModel(
            new WorkspaceRemovalDialogRequest("message", "Remove", new WorkspaceBranchDeletion("main", reason)));

        Assert.False(model.BranchEnabled);
        Assert.True(model.HasBranchReason);
        Assert.Equal(reason, model.BranchReason);

        // A bound value cannot force it on either: the answer stays "keep the branch".
        model.DeleteBranch = true;
        Assert.False(model.ToChoice().DeleteBranch);
    }

    [Fact]
    public void A_workspace_without_a_branch_shows_no_switch()
    {
        var model = new WorkspaceRemovalDialogViewModel(
            new WorkspaceRemovalDialogRequest("message", "Remove", BranchDeletion: null));

        Assert.False(model.HasBranch);
        Assert.False(model.HasBranchReason);
        Assert.False(model.ToChoice().DeleteBranch);
    }
}
