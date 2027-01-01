using Forge.Abstractions;

namespace Forge.Core.Prompts.Templates;

/// <summary>
/// The slash commands Forge ships. Each is an ordinary command template: the user can override one by saving a
/// same-id file under <c>~/.forge/commands</c> or <c>&lt;workspace&gt;/.forge/commands</c>, or extend it with
/// <c>mode: append</c>. Bodies use <c>$ARGUMENTS</c> (see <see cref="CommandExpander"/>).
/// </summary>
public static class BuiltInCommands
{
    public static BuiltInPromptTemplate Review { get; } = new(
        PromptTemplateKind.Command,
        "review",
        "review",
        "Review a branch, commit, range, steps or paths and report material findings.",
        """
        Review this scope and report material findings: $ARGUMENTS

        Start the review through the review pipeline with `spawn_agent` (kind "Reviewer"; `task` states what the change is supposed to do, taken from the user's message or the plan):
        - no scope given → omit `review` (the branch and uncommitted tree against the default branch)
        - `<ref>` → `review: {"commit": "<ref>"}` (one commit against its parent)
        - `<from>..<to>` → `review: {"base": "<from>", "to": "<to>"}` (`to` need not be HEAD)
        - `base=<ref>` → `review: {"base": "<ref>"}` (the branch against that ref)
        - `uncommitted` → `review: {"uncommitted": true}` (only the working tree)
        - step ids from `todo_list` → `review: {"steps": ["<id>"]}` (their changes; no step ledger)
        - paths or focus named → add `review: {"paths": [...]}` / `review: {"focus": "..."}` alongside the scope

        Do not review the diff yourself in prose: the Reviewer returns a structured verdict and findings in the review panel. When its `<background-result>` arrives, verify each finding's claimed code path and failure scenario against the code before presenting it; report the verdict, each finding with whether your check confirms or disproves it (with concrete evidence), and the next action it states, to the user in substance. This command is read-only: do not edit files or call review_comment_resolve yourself; the user decides what to act on.
        """,
        [],
        ArgumentHint: "[<commit> | <from>..<to> | base=<ref> | steps=<ids> | uncommitted | paths or focus]");

    public static BuiltInPromptTemplate Explain { get; } = new(
        PromptTemplateKind.Command,
        "explain",
        "explain",
        "Explain how a piece of the codebase works.",
        """
        Explain directly (read-only, no workflow required) how this works in this repository: $ARGUMENTS

        Inspect the relevant code first (`file_symbols`/`find_symbol`/`read`). Cover entry points, data flow, and key invariants, citing `path:line`. Do not edit files.
        """,
        [],
        ArgumentHint: "<file, symbol or feature>");

    public static BuiltInPromptTemplate Tests { get; } = new(
        PromptTemplateKind.Command,
        "tests",
        "tests",
        "Write or extend tests for the given code.",
        """
        Write tests for: $ARGUMENTS

        Follow the repository's test conventions directly. Cover main paths, edge cases, and failure/cancellation paths, run the narrowed test command, and report exact commands and results.
        """,
        [],
        ArgumentHint: "<file, symbol or behaviour>");

    public static BuiltInPromptTemplate Fix { get; } = new(
        PromptTemplateKind.Command,
        "fix",
        "fix",
        "Diagnose a problem, fix the root cause and verify it.",
        """
        Diagnose and fix: $ARGUMENTS

        When workflow routing is active, route via `choosing-a-workflow` (typically `brainstorming` bug-fix fast path for product behavior fixes); otherwise reproduce or locate the failure first, fix the root cause minimally, add a regression test, verify it, and report exact results.
        """,
        [],
        ArgumentHint: "<error, failing test or symptom>");

    public static BuiltInPromptTemplate Restate { get; } = new(
        PromptTemplateKind.Command,
        "restate",
        "restate",
        "Restate the user's goals and the problem they are trying to solve in your own words.",
        """
        Restate in your own words what you think the user's goals are and what problem they're trying to solve.
        """,
        []);

    public static IReadOnlyList<BuiltInPromptTemplate> All { get; } = [Review, Explain, Tests, Fix, Restate];
}
