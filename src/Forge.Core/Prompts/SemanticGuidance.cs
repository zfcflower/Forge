namespace Forge.Core.Prompts;

/// <summary>
/// Semantic (language-server) tool routing, appended to the role of a root that holds the code-intelligence tools
/// (a workspace with a language server). Kept out of <see cref="BuiltInPrompts.System"/> for the same reason as
/// <see cref="BuiltInPrompts.Delegation"/>: the shared layer is composed before the tool set is known and must not
/// promise tools an agent does not hold. Model-spawned sub-agents carry their own per-kind bullets instead.
/// </summary>
public static class SemanticGuidance
{
    /// <summary>The stable text <c>AgentHost</c> appends to a root's role while it holds any code-intelligence tool.</summary>
    public const string Prompt =
        """
        Semantic code lookups (language server):
        - Before reading a long or unfamiliar file whole → call `file_symbols` first (returns outline + exact line numbers for targeted `read`).
        - Finding a declaration by name → `find_symbol` instead of `grep`.
        - Tracing callers or impact before changing a signature/contract → `find_references` (a text sweep misses aliases/overloads and pollutes with comments/strings); its `path`/`line` come from `file_symbols`, `find_symbol` or a `grep` hit, and `column` alone picks the identifier.
        - Use directly for one-off lookups, or chain inside `run_code` (e.g. `find_symbol` → `find_references` → parallel `read`). Fall back to `grep`/`read` when a server returns empty or is unavailable.
        """;
}
