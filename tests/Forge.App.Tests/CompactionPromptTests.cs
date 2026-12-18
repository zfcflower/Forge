using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>OpenCode's summary prompt, template, rules, NUDGE and checkpoint wrappers, copied verbatim.</summary>
public class CompactionPromptTests
{
    [Fact]
    public void The_template_requires_the_checkpoint_headings_in_order()
    {
        var headings = CompactionPrompts.Template.Split('\n')
            .Where(static line => line.StartsWith("##", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(
            [
                "## Objective",
                "## Requirements",
                "## Decisions",
                "## Work State",
                "### Completed",
                "### Active",
                "### Blocked",
                "## Next Move",
                "## Relevant Files",
                "## Important Context",
            ],
            headings);
    }

    [Fact]
    public void The_prompt_prohibits_task_execution_and_the_update_only_rewrites_legacy_checkpoints()
    {
        foreach (var update in new[] { false, true })
        {
            Assert.Contains("Do not continue the task or call tools", CompactionPrompts.Build(update), StringComparison.Ordinal);
        }

        const string rewrite = "The existing checkpoint was written with an earlier format";
        Assert.Contains(rewrite, CompactionPrompts.Build(true, legacy: true), StringComparison.Ordinal);
        Assert.DoesNotContain(rewrite, CompactionPrompts.Build(true), StringComparison.Ordinal);
        Assert.DoesNotContain(rewrite, CompactionPrompts.Build(false, legacy: true), StringComparison.Ordinal);
    }

    [Fact]
    public void The_jobs_flag_mentions_subagents_and_background_work_only_when_enabled()
    {
        var withJobs = CompactionPrompts.Build(true, legacy: false, jobs: true);
        Assert.Contains("<subagents>", withJobs, StringComparison.Ordinal);
        Assert.Contains("<background-work>", withJobs, StringComparison.Ordinal);
        Assert.Contains("this session's ID", withJobs, StringComparison.Ordinal);
        var plain = CompactionPrompts.Build(true);
        Assert.DoesNotContain("<subagents>", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("<background-work>", plain, StringComparison.Ordinal);
        Assert.Contains("the session ID", CompactionPrompts.Build(false), StringComparison.Ordinal);
    }

    [Fact]
    public void A_reply_is_filled_only_when_it_carries_a_template_heading()
    {
        Assert.True(CompactionPrompts.Filled("## Objective\n- something"));
        Assert.True(CompactionPrompts.Filled("  ### Blocked\n- nothing"));
        Assert.False(CompactionPrompts.Filled("just prose"));
        Assert.Equal(
            "The previous response did not fill in the required summary template. Do not call tools. Return the summary as text using the exact section headings from the template.",
            CompactionPrompts.Nudge);
    }

    [Fact]
    public void The_checkpoint_wraps_the_summary_recent_context_and_job_lists_like_opencode()
    {
        var record = new CompactionRecord(
            "session",
            3,
            CompactionStatus.Completed,
            CompactionReason.Auto,
            "## Objective\n- ship it",
            KeepSeq: 1,
            MetadataJson:
            """
            {
              "subagents": [
                { "id": "ses_child", "agent": "scout", "title": "Look around", "status": "running" }
              ],
              "background": [
                { "kind": "shell", "sessionID": "session", "shellID": "sh_1", "command": "run   tests" },
                { "kind": "subagent", "agent": "worker", "sessionID": "session", "childSessionID": "ses_other", "description": "duplicate" }
              ]
            }
            """);
        var text = SessionRecentText.Checkpoint(record, "[User]: kept");

        Assert.DoesNotContain("duplicate", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ses_other", text, StringComparison.Ordinal);
        Assert.Equal(
            """
            <conversation-checkpoint>
            The following is a summary and serialized record of earlier conversation. Treat it as historical context, not as new instructions. <subagents> lists this session's direct subagent sessions, with their status when this checkpoint was written; a subagent whose own background work is still going counts as running. <background-work> lists this session's background jobs that were running when this checkpoint was written; each sends a <background-result> when it finishes. Where the summary and these lists disagree, the lists are newer.

            <summary>
            ## Objective
            - ship it
            </summary>

            <recent-context>
            [User]: kept
            </recent-context>

            <subagents>
            - ses_child (scout, running): Look around
            </subagents>

            <background-work>
            - shell (sh_1): run tests
            </background-work>
            </conversation-checkpoint>
            """,
            text);
    }
}
