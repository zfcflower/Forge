using Forge.Abstractions;
using Forge.App.Backend;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The shared-worktree reminder is one line per session: once a session has been told about other sessions in its working
/// tree, later changes in who is running there never append another system update, and a resumed session that already
/// carries the reminder in its history stays silent.
/// </summary>
public sealed class WorktreeActivityTests
{
    private static string NewKey() => "worktree-" + Guid.NewGuid().ToString("n");

    private static string NewSession() => "session-" + Guid.NewGuid().ToString("n");

    [Fact]
    public void A_session_is_reminded_only_once_however_other_sessions_change()
    {
        var key = NewKey();
        var first = NewSession();
        var second = NewSession();
        var third = NewSession();
        try
        {
            WorktreeActivity.Enter(key, first, "First session");
            WorktreeActivity.Enter(key, second, "Second session");
            WorktreeActivity.Enter(key, third, "Third session");
            var notice = WorktreeActivity.Notice(key, first);

            Assert.NotNull(notice);
            Assert.Contains("2 other sessions", notice, StringComparison.Ordinal);

            WorktreeActivity.Enter(key, second, "Second session renamed");
            WorktreeActivity.Leave(key, third);

            Assert.Equal(notice, WorktreeActivity.Notice(key, first));
        }
        finally
        {
            WorktreeActivity.Leave(key, first);
            WorktreeActivity.Leave(key, second);
            WorktreeActivity.Leave(key, third);
        }
    }

    [Fact]
    public void A_session_first_alone_is_still_reminded_once_when_another_appears()
    {
        var key = NewKey();
        var solo = NewSession();
        var other = NewSession();
        try
        {
            WorktreeActivity.Enter(key, solo, "Solo session");
            Assert.Null(WorktreeActivity.Notice(key, solo));

            WorktreeActivity.Enter(key, other, "Other session");
            var notice = WorktreeActivity.Notice(key, solo);
            Assert.NotNull(notice);
            Assert.Contains("another session ('Other session')", notice, StringComparison.Ordinal);

            WorktreeActivity.Enter(key, other, "Other session renamed");
            Assert.Equal(notice, WorktreeActivity.Notice(key, solo));
        }
        finally
        {
            WorktreeActivity.Leave(key, solo);
            WorktreeActivity.Leave(key, other);
        }
    }

    [Fact]
    public void A_resumed_session_whose_history_carries_the_reminder_does_not_get_another()
    {
        var key = NewKey();
        var other = NewSession();
        var resumed = NewSession();
        var withdrawn = NewSession();
        try
        {
            WorktreeActivity.Enter(key, other, "Other session");
            const string stored = "workspace: another session ('Earlier') is active in this worktree";
            WorktreeActivity.SeedFromHistory(
                resumed,
                [ChatMessage.User("hello"), ChatMessage.SystemUpdate(stored, SystemUpdateSources.DynamicContext)]);
            Assert.Equal(stored, WorktreeActivity.Notice(key, resumed));

            WorktreeActivity.SeedFromHistory(
                withdrawn,
                [ChatMessage.SystemUpdate(string.Empty, SystemUpdateSources.DynamicContextWithdrawn)]);
            var notice = WorktreeActivity.Notice(key, withdrawn);
            Assert.NotNull(notice);
            Assert.Contains("another session ('Other session')", notice, StringComparison.Ordinal);
            WorktreeActivity.Enter(key, other, "Other session renamed again");
            Assert.Equal(notice, WorktreeActivity.Notice(key, withdrawn));
        }
        finally
        {
            WorktreeActivity.Leave(key, other);
        }
    }
}
