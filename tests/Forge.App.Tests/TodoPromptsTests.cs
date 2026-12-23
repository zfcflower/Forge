using Forge.App.Localization;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The TODO panel's hand-off prompt is the only turn the agent gets for a queued item: it must name the tools that exist
/// (todo_list / todo_promote / todo_add / todo_update) and never the removed single <c>todo</c> tool.
/// </summary>
public sealed class TodoPromptsTests
{
    [Fact]
    public void WorkItemPrompt_names_the_seven_tool_family_and_no_removed_todo_call()
    {
        var prompt = TodoPrompts.WorkItemPrompt("Fix login redirect", "t_123");

        Assert.Equal(
            "The user queued a todo item: \"Fix login redirect\" (id `t_123`).\n"
            + "Read the plan with `todo_list`, then promote this item with `todo_promote` (if loose) and add its steps with `todo_add` (via `run_code` when active); complete the work and mark each step `done` with `todo_update` including its summary and verification.",
            prompt);
        Assert.DoesNotContain("`todo`", prompt, StringComparison.Ordinal);
    }
}
