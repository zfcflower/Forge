namespace Forge.Core.Prompts;

/// <summary>
/// Semantic (language-server) tool routing, appended to the role of a root that holds the five code-intelligence tools
/// (a workspace with a language server). Kept out of <see cref="BuiltInPrompts.System"/> for the same reason as
/// <see cref="BuiltInPrompts.Delegation"/>: the shared layer is composed before the tool set is known and must not
/// promise tools an agent does not hold. Model-spawned sub-agents carry their own per-kind bullets instead.
/// </summary>
public static class SemanticGuidance
{
    /// <summary>The stable text <c>AgentHost</c> appends to a root's role while it holds <c>file_symbols</c>.</summary>
    public const string Prompt =
        """
        Semantic code lookups (language server):
        - Prefer the semantic tools over `grep` or reading a file whole for structural questions: `file_symbols` maps a file's symbols without reading it, `find_symbol` finds declarations by name, `symbol_info` gives a symbol's type, signature and docs, `find_definition` finds where a symbol is declared, and `find_references` lists every semantic use (a text sweep cannot exclude same-named members of other types, comments or string literals).
        - They are direct tools and stay callable inside `run_code`. When one comes back empty or cannot resolve the symbol, fall back to `grep`/`read`.
        """;
}
