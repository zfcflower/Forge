using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>An open tab against the stored row: every row is an independent main session, only its Active status changes the shape.</summary>
public sealed class SessionRoleRulesTests
{
    private static SessionInfo Row(string id, SessionStatus status = SessionStatus.Active) =>
        new(id, "/repo/worktree-a", id, DateTimeOffset.UnixEpoch) { Status = status };

    [Fact]
    public void A_live_view_of_an_active_row_keeps_its_view() =>
        Assert.Equal(SessionRoleAction.Keep, SessionRoleRules.ActionFor(Row("main"), viewIsReadOnly: false));

    [Fact]
    public void A_live_view_of_a_row_that_left_Active_is_turned_read_only() =>
        Assert.Equal(SessionRoleAction.ReadOnly, SessionRoleRules.ActionFor(Row("main", SessionStatus.Archived), viewIsReadOnly: false));

    [Fact]
    public void A_history_view_of_an_inactive_row_keeps_its_view() =>
        Assert.Equal(SessionRoleAction.Keep, SessionRoleRules.ActionFor(Row("old", SessionStatus.Deleted), viewIsReadOnly: true));

    [Fact]
    public void A_history_view_of_a_row_that_is_Active_now_is_rebuilt() =>
        Assert.Equal(SessionRoleAction.Rebuild, SessionRoleRules.ActionFor(Row("restored"), viewIsReadOnly: true));
}
