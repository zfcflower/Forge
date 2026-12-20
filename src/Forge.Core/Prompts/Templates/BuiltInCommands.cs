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
        "Review this branch's changes (or the given paths) and report material findings.",
        """
        Review this branch's changes over the default branch (including uncommitted edits), or only the specified scope: $ARGUMENTS

        Read the diff (`git_diff`), surrounding code and callers (`read`/`find_references`), and owning specs (`spec_get`, if available). Report correctness bugs, broken contracts, missed call sites, unhandled failure/cancellation, and missing tests — ordered most severe first, each with `path:line`, a concrete failure scenario, and a concrete fix (or state cleanly if none). Do not edit files.
        """,
        [],
        ArgumentHint: "[paths or focus]");

    public static BuiltInPromptTemplate Explain { get; } = new(
        PromptTemplateKind.Command,
        "explain",
        "explain",
        "Explain how a piece of the codebase works.",
        """
        Explain directly (read-only, no workflow required) how this works in this repository: $ARGUMENTS

        Inspect the relevant code first (`file_outline`/`find_symbol`/`read`). Cover entry points, data flow, and key invariants, citing `path:line`. Do not edit files.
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

        When workflow routing is active, route via `choosing-a-workflow` (typically `hardening-tests` for module test hardening, or direct for a single targeted test); otherwise follow repository test conventions directly. Cover main paths, edge cases, and failure/cancellation paths, run the narrowed test command, and report exact commands and results.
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
