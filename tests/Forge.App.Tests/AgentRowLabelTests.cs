using Forge.Abstractions;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The agent rows under a session: each one is named from the task it was handed plus its kind, bounded to one tab label -
/// never the whole prompt, which would turn into a tall block of text instead of a line. A historical model-written name
/// still wins, and a row with no usable task falls back to the kind or the id.
/// </summary>
public sealed class AgentRowLabelTests
{
    private const string LongTask =
        "Read-only review of a just-implemented fix.\n\n## Background\nThe colour resolver fell back to the wrong token.";

    [Fact]
    public void A_live_agent_row_is_named_from_its_task_and_kind_within_one_line()
    {
        var agent = new SubAgentViewModel(
            "root-session", "Reviewer-3", "child-session", "Reviewer", LongTask, "test-model", stopRequested: null);

        var row = Assert.Single(ProjectTreeViewModel.PlanAgents([SessionWorkspaceViewModel.SnapshotOf(agent)], "root-session"));

        Assert.Equal("Read-only · Reviewer", row.Title);
        Assert.DoesNotContain("Background", row.Title, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', row.Title);
    }

    [Fact]
    public void A_stored_agent_row_derives_its_label_from_task_and_kind_not_the_raw_prompt()
    {
        var children = new[]
        {
            Child("reviewer-session", agentKind: "Reviewer"),
            Child("no-kind-session", agentKind: null),
        }.ToLookup(child => child.ParentSessionId!);

        var rows = ProjectTreeViewModel.PlanStoredAgents(children, "root-session", "root-session", running: []);

        Assert.Equal(["Read-only · Reviewer", "Read-only review of a"], rows.Select(row => row.Title));
        Assert.All(rows, row =>
        {
            Assert.DoesNotContain("Background", row.Title, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', row.Title);
        });
    }

    /// <summary>A stored child row as the store keeps it: a long task, and a title built from the front of that task.</summary>
    private static SessionInfo Child(string id, string? agentKind) =>
        new(id, "/workspace", "Reviewer: " + LongTask, DateTimeOffset.UnixEpoch)
        {
            ParentSessionId = "root-session",
            AgentKind = agentKind,
            Task = LongTask,
        };
}
