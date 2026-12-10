using Forge.Abstractions;
using Forge.Mcp;
using Forge.Workspace;

namespace Forge.App.Agents;

/// <summary>
/// Which of a session's tools a <c>run_code</c> script may call (wave W14). Kept apart from
/// <see cref="SessionRuntime.CollectExternalTools"/> — which is the only caller — so the rule is readable and testable
/// without an extension host: the caller hands in the four sources it collected, and this decides.
/// <para>
/// Built-in tools: the file and shell tools (reads, <c>write</c>, <c>edit</c>, <c>copy</c>/<c>move</c>/<c>delete</c>,
/// <c>shell</c>), the web tools and the read-only git tools except <c>git_diff</c>. Every inner call goes through
/// <c>SessionToolCallRouter.ApproveAsync</c> like a direct one, so the surface is no approval bypass. Not candidates: the git
/// write tools, every pull-request tool, the extension authoring tools, and the harness's own tools (the retrieval tools,
/// <c>ask_user</c>, <c>todo</c>, <c>set_title</c>, <c>skill</c>, <c>models</c>, <c>spawn_agent</c> and its controls,
/// <c>message_session</c>, <c>request_review</c>, the spec tools), which stay direct calls.
/// </para>
/// <para>
/// The plugin tools are taken wholesale, write and execute ones included, which is the behaviour scripts already had: a
/// plugin declares the surface its callers may use. A
/// plugin tool whose name is <i>reserved</i> (a Core built-in, a name the approval policy has a rule for, or the name of
/// another session tool) is dropped: the approval and the execution of one inner call must be about the same tool.
/// </para>
/// </summary>
internal static class CodeModeTools
{
    /// <summary>
    /// The workspace tools every agent sees directly, whether or not it holds <c>run_code</c>: the ten file and shell tools of
    /// <see cref="FileTools.All"/>. A single <c>edit</c>, <c>grep</c> or one command is the ordinary step of a turn, so it must
    /// not cost a script compile and a C# literal - a script earns its place on several calls, not on one. They stay callable
    /// from a script too: placement is about what the model is offered, not about what it may reach.
    /// </summary>
    internal static readonly string[] AlwaysDirect =
    [
        "read", "write", "edit", "ls", "find", "grep", "copy", "move", "delete", "shell",
    ];

    /// <summary>Whether a tool is offered directly even to an agent holding <c>run_code</c> (see <see cref="AlwaysDirect"/>).</summary>
    internal static bool IsAlwaysDirect(string name) => Array.IndexOf(AlwaysDirect, name) >= 0;
    /// <summary>
    /// The script-facing candidates, in source order and without duplicate names (the registry keys by name, so the first
    /// registration of a name wins: plugin tools, then file, web and MCP tools). That is the opposite of the session's own
    /// registry, where a later registration of a name replaces an earlier one and Core built-ins come before plugins;
    /// <paramref name="reservedNames"/> is what keeps the two from disagreeing about a name.
    /// </summary>
    internal static List<ITool> Collect(
        IReadOnlyList<ITool> pluginTools,
        IReadOnlyList<ITool> fileTools,
        IReadOnlyList<ITool> webTools,
        IReadOnlyList<ITool> gitTools,
        IReadOnlyList<ITool> mcpTools,
        IReadOnlySet<string>? reservedNames = null)
    {
        ArgumentNullException.ThrowIfNull(pluginTools);
        ArgumentNullException.ThrowIfNull(fileTools);
        ArgumentNullException.ThrowIfNull(webTools);
        ArgumentNullException.ThrowIfNull(gitTools);
        ArgumentNullException.ThrowIfNull(mcpTools);

        var candidates = new List<ITool>(pluginTools.Count + fileTools.Count + webTools.Count + gitTools.Count + mcpTools.Count);
        var names = new HashSet<string>(candidates.Capacity, StringComparer.Ordinal);
        foreach (var tool in pluginTools)
        {
            if (reservedNames is null || !reservedNames.Contains(tool.Definition.Name))
            {
                Add(candidates, names, tool);
            }
        }

        AppendAll(candidates, names, fileTools);
        AppendAll(candidates, names, webTools);
        foreach (var tool in gitTools)
        {
            if (IsScriptCallableGitTool(tool))
            {
                Add(candidates, names, tool);
            }
        }

        AppendAll(candidates, names, mcpTools);
        return candidates;
    }

    private static bool IsScriptCallableGitTool(ITool tool) =>
        tool.SideEffect == ToolSideEffect.ReadOnly && !CreditsConversationReview(tool);

    /// <summary>
    /// A tool whose direct call credits the conversation's review ledger (<see cref="GitReviewLedger"/>): <c>git_diff</c>
    /// proves the conversation saw the full diff at HEAD for the pull-request gate, whereas a script running under the same
    /// session id could read it and hand back only a summary.
    /// </summary>
    private static bool CreditsConversationReview(ITool tool) =>
        string.Equals(tool.Definition.Name, GitTools.DiffName, StringComparison.Ordinal);

    private static void AppendAll(List<ITool> into, HashSet<string> names, IReadOnlyList<ITool> tools)
    {
        foreach (var tool in tools)
        {
            Add(into, names, tool);
        }
    }

    private static void Add(List<ITool> into, HashSet<string> names, ITool tool)
    {
        if (names.Add(tool.Definition.Name))
        {
            into.Add(tool);
        }
    }
}
