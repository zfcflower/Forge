using Forge.App.UI.Prototype;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent is named by the id Core issued for it (its kind plus that kind's number), not from the task it was handed:
/// the tree row, bottom tab, dock header, transcript card and history menu all read this one name.
/// </summary>
public sealed class SubAgentNamingTests
{
    [Fact]
    public void A_subagent_is_named_by_the_id_core_issued()
    {
        var sub = Sub("Worker", "梳理登录跳转", "Worker-1", "child-session");

        Assert.Equal("Worker-1", sub.DisplayName);
    }

    [Fact]
    public void A_subagent_without_an_id_of_its_own_is_named_by_its_kind()
    {
        var sub = Sub("Reviewer", "go over the change", "child-session", "child-session");

        Assert.Equal("Reviewer", sub.DisplayName);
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
