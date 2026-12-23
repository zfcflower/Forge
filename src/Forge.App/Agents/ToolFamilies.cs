using System.Collections.Frozen;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Tools;
using Forge.Mcp;

namespace Forge.App.Agents;

/// <summary>
/// What kind of step a segment of the duration bar stands for. The bar draws one colour family per value, so a reader can
/// tell a read from a script at a glance; the family says <em>what ran</em>, never how it went (a failure only reddens the
/// 1px edge).
/// </summary>
internal enum StepFamily
{
    Thinking,
    Script,
    Files,
    Retrieval,
    Edit,
    Delete,
    Execute,
    Web,
    Git,
    Session,
    Agents,
    Extensions,
    Other,
}

/// <summary>
/// The name and provider-kind → family table the bar and the drawer's step list colour a step by. It distinguishes tool
/// action kinds (read/inspect, search/retrieval, edit/write, delete, execute, script, web, git, session, agents, extensions)
/// so a reader can tell an edit from a read or shell command at a glance. Everything else — an unknown plugin or MCP tool
/// with no kind — is <see cref="StepFamily.Other"/>.
/// <para>
/// The table is static because a replayed transcript has only the name and optional kind the messages kept, while the
/// catalog needs the composition's services to describe itself. <c>ToolCatalogTests</c> walks both and fails when one gains
/// a tool the other does not know, so the two cannot drift apart silently.
/// </para>
/// </summary>
internal static class ToolFamilies
{
    private static readonly FrozenDictionary<string, StepFamily> Table = new Dictionary<string, StepFamily>(StringComparer.Ordinal)
    {
        // Read / inspect file and repository structure tools.
        ["read"] = StepFamily.Files,
        ["ls"] = StepFamily.Files,
        ["repo_map"] = StepFamily.Files,
        [CodeToolNames.FileSymbols] = StepFamily.Files,
        [CodeToolNames.SymbolInfo] = StepFamily.Files,

        // Search, symbol lookup, session past, and specs.
        ["find"] = StepFamily.Retrieval,
        ["grep"] = StepFamily.Retrieval,
        [CodeToolNames.FindSymbol] = StepFamily.Retrieval,
        [CodeToolNames.FindDefinition] = StepFamily.Retrieval,
        [CodeToolNames.FindReferences] = StepFamily.Retrieval,
        ["session_search"] = StepFamily.Retrieval,
        ["session_read"] = StepFamily.Retrieval,
        ["spec_get"] = StepFamily.Retrieval,
        ["spec_graph"] = StepFamily.Retrieval,
        ["spec_search"] = StepFamily.Retrieval,
        ["spec_validate"] = StepFamily.Retrieval,
        [VerificationToolNames.VerifySpecs] = StepFamily.Retrieval,
        [McpResourceTool.Name] = StepFamily.Retrieval,

        // Mutations: write, edit, patch, copy, move, and spec edits.
        ["write"] = StepFamily.Edit,
        ["edit"] = StepFamily.Edit,
        ["patch"] = StepFamily.Edit,
        ["copy"] = StepFamily.Edit,
        ["move"] = StepFamily.Edit,
        ["spec_edit"] = StepFamily.Edit,

        ["delete"] = StepFamily.Delete,

        ["shell"] = StepFamily.Execute,

        ["web_fetch"] = StepFamily.Web,
        ["web_search"] = StepFamily.Web,

        ["git_status"] = StepFamily.Git,
        ["git_log"] = StepFamily.Git,
        ["git_diff"] = StepFamily.Git,
        ["git_fetch"] = StepFamily.Git,
        ["git_branch"] = StepFamily.Git,
        ["git_sync"] = StepFamily.Git,
        ["git_commit"] = StepFamily.Git,

        // The turn's own bookkeeping: the plan, the question, a loaded skill, a message to another session.
        [TodoListTool.Name] = StepFamily.Session,
        [TodoAddTool.Name] = StepFamily.Session,
        [TodoUpdateTool.Name] = StepFamily.Session,
        [TodoPromoteTool.Name] = StepFamily.Session,
        [TodoRemoveTool.Name] = StepFamily.Session,
        [TodoWriteTool.Name] = StepFamily.Session,
        [TodoPlanSummaryTool.Name] = StepFamily.Session,
        [ToolCatalog.AskUser] = StepFamily.Session,
        ["skill"] = StepFamily.Session,
        [SessionReplies.ToolName] = StepFamily.Session,
        [CancelTool.Name] = StepFamily.Session,

        // Delegation and the tools a parent answers with.
        ["spawn_agent"] = StepFamily.Agents,
        [SubAgentControlTool.Name] = StepFamily.Agents,
        ["models"] = StepFamily.Agents,
        ["review_comments"] = StepFamily.Agents,
        ["review_comment_resolve"] = StepFamily.Agents,

        [ExtensionToolNames.Extension] = StepFamily.Extensions,

        [ToolCatalog.RunCode] = StepFamily.Script,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The family a tool's segments wear by name alone; an unknown name is <see cref="StepFamily.Other"/>.</summary>
    public static StepFamily Of(string name) => Of(name, null);

    /// <summary>
    /// The family a tool's segments wear: prefers the provider-reported action <paramref name="toolKind"/> (e.g. ACP
    /// <c>read</c>, <c>search</c>, <c>edit</c>, <c>delete</c>, <c>execute</c>, <c>fetch</c>) when recognized, then falls back
    /// to <paramref name="name"/>.
    /// </summary>
    public static StepFamily Of(string name, string? toolKind)
    {
        if (!string.IsNullOrEmpty(toolKind) && FromKind(toolKind) is { } byKind)
        {
            return byKind;
        }

        return name.Length > 0 && Table.TryGetValue(name, out var family) ? family : StepFamily.Other;
    }

    private static StepFamily? FromKind(string toolKind)
    {
        if (toolKind.Equals("think", StringComparison.OrdinalIgnoreCase)) return StepFamily.Thinking;
        if (toolKind.Equals("read", StringComparison.OrdinalIgnoreCase)) return StepFamily.Files;
        if (toolKind.Equals("search", StringComparison.OrdinalIgnoreCase)) return StepFamily.Retrieval;
        if (toolKind.Equals("edit", StringComparison.OrdinalIgnoreCase)
            || toolKind.Equals("move", StringComparison.OrdinalIgnoreCase)) return StepFamily.Edit;
        if (toolKind.Equals("delete", StringComparison.OrdinalIgnoreCase)) return StepFamily.Delete;
        if (toolKind.Equals("execute", StringComparison.OrdinalIgnoreCase)) return StepFamily.Execute;
        if (toolKind.Equals("fetch", StringComparison.OrdinalIgnoreCase)) return StepFamily.Web;
        if (toolKind.Equals("switch_mode", StringComparison.OrdinalIgnoreCase)) return StepFamily.Session;
        return null;
    }

    /// <summary>The whole table, for the guard that holds it against the catalog.</summary>
    internal static IReadOnlyDictionary<string, StepFamily> Known => Table;
}
