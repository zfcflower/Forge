using Forge.App.Workbench;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent's agent id is unique inside its own session only - every session numbers its agents per kind from 1 - so the
/// bottom group's tab id carries the session too. Without it the second session's dock of the same agent id found the first
/// session's tab by id and rebound its content instead of docking a tab of its own.
/// </summary>
public sealed class SubAgentTabIdTests
{
    [Fact]
    public void Two_sessions_dock_their_same_id_sub_agents_as_two_tabs_of_their_own()
    {
        using var layout = new WorkbenchLayout(new object(), new object(), new object(), new object(), new object(), new object());
        var firstSessionContent = new object();
        var secondSessionContent = new object();

        var first = layout.OpenTab(
            layout.BottomTabs,
            WorkbenchIds.SubAgentTab("session-1", "Worker-1"),
            TabKind.SubAgent,
            firstSessionContent,
            "Worker-1");
        var second = layout.OpenTab(
            layout.BottomTabs,
            WorkbenchIds.SubAgentTab("session-2", "Worker-1"),
            TabKind.SubAgent,
            secondSessionContent,
            "Worker-1");

        Assert.Equal(2, layout.BottomTabs.Tabs.Count);
        Assert.Same(firstSessionContent, first.Content);
        Assert.Same(secondSessionContent, second.Content);
        Assert.Same(second, layout.BottomTabs.ActiveTab);
    }
}
