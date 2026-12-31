using Forge.App.UI.Prototype;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent is named from the task it was handed plus its kind, not by its category alone: the tree row, bottom tab,
/// transcript breadcrumb and history menu all read this one name.
/// </summary>
public sealed class SubAgentNamingTests
{
    [Fact]
    public void A_subagent_is_named_from_its_task_and_kind()
    {
        var sub = Sub("Worker", "梳理登录跳转", "Worker-1", "child-session");

        Assert.Equal("梳理登录跳转 · Worker", sub.DisplayName);
    }

    [Fact]
    public void A_subagent_with_nothing_named_in_its_task_falls_back_to_the_agent_id()
    {
        var sub = Sub("Worker", "app.cs", "Worker-1", "child-session");

        Assert.Equal("Worker-1", sub.DisplayName);
    }

    private static ForgeLiveSubAgent Sub(string kind, string task, string agentId, string childSessionId) => new()
    {
        ParentSessionId = "root-session",
        AgentId = agentId,
        ChildSessionId = childSessionId,
        Kind = kind,
        Task = task,
    };
}
