using System.Collections.Frozen;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Tools;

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
    Web,
    Git,
    Session,
    Agents,
    Extensions,
    Other,
}

/// <summary>
/// The name → family table the bar and the drawer's step list colour a step by. It mirrors the groups
/// <see cref="ToolCatalog.Describe"/> publishes for the <c>tools</c> page, at the granularity of a segment, with two
/// deliberate differences: a reasoning stretch is its own family (it is not a tool), and <c>run_code</c> is its own as well
/// even though the catalog files it under extensions — it is the script layer over every other tool, so it must not wear a
/// group's colour. Everything else — a plugin's tool, an MCP server's, a name this build does not know — is
/// <see cref="StepFamily.Other"/>.
/// <para>
/// The table is static because a replayed transcript has only the name the messages kept, while the catalog needs the
/// composition's services to describe itself. <c>ToolCatalogTests</c> walks both and fails when one gains a tool the other
/// does not know, so the two cannot drift apart silently.
/// </para>
/// </summary>
internal static class ToolFamilies
{
    private static readonly FrozenDictionary<string, StepFamily> Table = new Dictionary<string, StepFamily>(StringComparer.Ordinal)
    {
        // The file and shell tools, the repository map, and the five code-intelligence tools the catalog files under files.
        ["read"] = StepFamily.Files,
        ["write"] = StepFamily.Files,
        ["edit"] = StepFamily.Files,
        ["patch"] = StepFamily.Files,
        ["ls"] = StepFamily.Files,
        ["find"] = StepFamily.Files,
        ["grep"] = StepFamily.Files,
        ["copy"] = StepFamily.Files,
        ["move"] = StepFamily.Files,
        ["delete"] = StepFamily.Files,
        ["shell"] = StepFamily.Files,
        ["repo_map"] = StepFamily.Files,
        [CodeToolNames.FileOutline] = StepFamily.Files,
        [CodeToolNames.FindSymbol] = StepFamily.Files,
        [CodeToolNames.Hover] = StepFamily.Files,
        [CodeToolNames.GotoDefinition] = StepFamily.Files,
        [CodeToolNames.FindReferences] = StepFamily.Files,

        // A session's own past, and the specs that answer for it.
        ["session_search"] = StepFamily.Retrieval,
        ["session_read"] = StepFamily.Retrieval,
        ["spec_get"] = StepFamily.Retrieval,
        ["spec_graph"] = StepFamily.Retrieval,
        ["spec_search"] = StepFamily.Retrieval,
        ["spec_validate"] = StepFamily.Retrieval,
        ["spec_edit"] = StepFamily.Retrieval,
        [VerificationToolNames.VerifySpecs] = StepFamily.Retrieval,
        [VerificationToolNames.ContractChange] = StepFamily.Retrieval,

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
        [WaitTool.Name] = StepFamily.Session,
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

    /// <summary>The family a tool's segments wear; an unknown name is <see cref="StepFamily.Other"/>, never a guess.</summary>
    public static StepFamily Of(string name) =>
        name.Length > 0 && Table.TryGetValue(name, out var family) ? family : StepFamily.Other;

    /// <summary>The whole table, for the guard that holds it against the catalog.</summary>
    internal static IReadOnlyDictionary<string, StepFamily> Known => Table;
}
