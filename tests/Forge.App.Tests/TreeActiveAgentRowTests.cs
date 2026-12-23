using Forge.App.Localization;
using Forge.App.ViewModels;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// A sub-agent's agent id is unique inside its own session only - every session's scheduler numbers its agents per kind from
/// 1, so the first Worker of every session is <c>Worker-1</c>. The tree's active mark is therefore addressed by the pair
/// (session, agent id): marking one row must leave another session's same-id row on its outline glyph.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TreeActiveAgentRowTests
{
    [Fact]
    public Task Marking_a_sub_agent_row_leaves_the_same_agent_id_of_another_session_unlit() => SharedUi.RunAsync(async () =>
    {
        var root = TempDirectories.Create("forge-tree-active-agent-");
        try
        {
            var first = ProjectTreeHarness.Session(root, 0);
            var second = ProjectTreeHarness.Session(root, 1);
            using var tree = await ProjectTreeHarness.CreateAsync(root, [first, second], _ => Agents());
            var workerOfFirst = SubAgentRow(tree, first.Id);
            var workerOfSecond = SubAgentRow(tree, second.Id);
            Assert.Equal("Worker-1", workerOfFirst.AgentId);
            Assert.Equal(workerOfFirst.AgentId, workerOfSecond.AgentId);
            Assert.Equal(TreeIcons.ChatLock, workerOfFirst.Icon);

            tree.SetActiveAgent(second.Id, "Worker-1");
            Assert.True(workerOfSecond.IsActiveAgent, "the row whose tab is on screen");
            Assert.Equal(TreeIcons.ChatLockFilled, workerOfSecond.Icon);
            Assert.False(workerOfFirst.IsActiveAgent, "another session's same-id row must stay unlit");
            Assert.Equal(TreeIcons.ChatLock, workerOfFirst.Icon);

            // Picking the other session's row moves the one mark instead of lighting a second row.
            tree.SetActiveAgent(first.Id, "Worker-1");
            Assert.True(workerOfFirst.IsActiveAgent);
            Assert.Equal(TreeIcons.ChatLockFilled, workerOfFirst.Icon);
            Assert.False(workerOfSecond.IsActiveAgent);
            Assert.Equal(TreeIcons.ChatLock, workerOfSecond.Icon);

            // A session switch drops the mark: the bottom group keeps its tab, but no row of the tree claims to be current.
            tree.SetActiveSession(second.Id);
            Assert.False(workerOfFirst.IsActiveAgent);
            Assert.False(workerOfSecond.IsActiveAgent);
            Assert.Equal(TreeIcons.ChatLock, workerOfSecond.Icon);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    });

    /// <summary>One session's agents: the session's own main agent with one finished sub-agent under it.</summary>
    private static IReadOnlyList<AgentNodeSnapshot> Agents() =>
    [
        new("root", null, "root", string.Empty, IsLive: false, IsMain: true),
        new("Worker-1", "root", "Worker-1", SessionStrings.SubagentCompleted, IsLive: false, IsMain: false),
    ];

    /// <summary>The single sub-agent row hanging under one session's row.</summary>
    private static TreeNodeViewModel SubAgentRow(ProjectTreeViewModel tree, string sessionId)
    {
        var pending = new Stack<TreeNodeViewModel>(tree.Sections);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node.Kind == TreeNodeKind.Session && node.SessionId == sessionId)
            {
                return Assert.Single(node.Children);
            }

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        throw new InvalidOperationException($"no session row for {sessionId}");
    }
}
