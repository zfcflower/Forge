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

        Read the diff, surrounding code, and owning specs. Report correctness bugs, broken contracts, missed call sites, unhandled failure/cancellation, and missing tests — ordered most severe first, each with `path:line` and a concrete fix. Do not edit files.
        """,
        [],
        ArgumentHint: "[paths or focus]");

    public static BuiltInPromptTemplate Explain { get; } = new(
        PromptTemplateKind.Command,
        "explain",
        "explain",
        "Explain how a piece of the codebase works.",
        """
        Explain how this works in this repository: $ARGUMENTS

        Read the relevant code first. Cover entry points, data flow, and key invariants, citing `path:line`. Do not edit files.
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

        Follow the applicable workflow if one applies; otherwise follow repository test conventions, cover main paths, edge cases, and failure/cancellation paths, run the tests, and report exact results.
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

        Follow the applicable workflow if one applies; otherwise reproduce or locate the failure first, fix the root cause minimally, and verify it.
        """,
        [],
        ArgumentHint: "<error, failing test or symptom>");

    public static IReadOnlyList<BuiltInPromptTemplate> All { get; } = [Review, Explain, Tests, Fix];
}
