using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent row is named from the task it was handed plus its kind; sub-agent sessions do not run the automatic title
/// request the root session gets.
/// </summary>
public sealed class SubAgentNamingTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_task_derived_name_moves_every_readout_of_the_child()
    {
        var agent = Agent();
        Assert.Equal("梳理登录跳转 · Worker", agent.DisplayName);
        Assert.Equal("梳理登录跳转 · Worker", agent.TabTitle);
        Assert.Equal("梳理登录跳转 · Worker", agent.BreadcrumbName);
        Assert.Equal("梳理登录跳转 · Worker", agent.HistoryName);

        // The tree reads the same name off the snapshot the tab hands it.
        Assert.Equal("梳理登录跳转 · Worker", SessionWorkspaceViewModel.SnapshotOf(agent).Name);
    }

    [Fact]
    public void A_stored_child_row_is_named_from_its_task_and_kind()
    {
        const string WorkerKind = "Worker";
        var legacy = StoredChild(WorkerKind, "legacy model name", SessionTitleSource.Agent);
        var unnamed = StoredChild(WorkerKind, "Worker: task", titleSource: null);

        var rows = ProjectTreeViewModel.PlanStoredAgents(
            new[] { legacy, unnamed }.ToLookup(child => child.ParentSessionId!),
            "root",
            "root",
            []);

        Assert.Equal("task · Worker", rows[0].Title);
        Assert.Equal("task · Worker", rows[1].Title);
        Assert.All(rows, row => Assert.Equal(TreeNodeKind.SubAgent, row.Kind));
    }

    private static SubAgentViewModel Agent() => new(
        "session",
        "Worker-1",
        "child-session",
        "Worker",
        "梳理登录跳转",
        "child-model",
        stopRequested: null);

    private static SessionInfo StoredChild(string kind, string title, string? titleSource) => new(
        "child-session",
        @"C:\nowhere",
        title,
        At)
    {
        ProjectId = "project",
        ParentSessionId = "root",
        AgentKind = kind,
        Task = "task",
        TitleSource = titleSource,
    };
}
