using Forge.Abstractions;
using Forge.Core.Tools.Web;
using Forge.IO.Tools;
using Forge.Mcp;
using Forge.Workspace;

namespace Forge.App.Agents;

/// <summary>
/// Which of a session's tools a <c>run_code</c> script may call (wave W14). Kept apart from
/// <see cref="SessionRuntime.CollectExternalTools"/> — which is the only caller — so the rule is readable and testable
/// without an extension host: the caller hands in the four sources it collected, and this decides.
/// <para>
/// Built-in tools: the file and shell tools (reads, <c>write</c>, <c>edit</c>, <c>copy</c>/<c>move</c>/<c>delete</c>,
/// <c>shell</c>), <c>repo_map</c>, the five code-intelligence tools, the spec tools, the web tools and the read-only git
/// tools except <c>git_diff</c>. Every inner call goes through <c>SessionToolCallRouter.ApproveAsync</c> like a direct one,
/// so the surface is no approval bypass. Not candidates: the git write tools, the extension authoring tools, and the
/// harness's own tools (the retrieval tools, <c>ask_user</c>, <c>todo</c>, <c>set_title</c>, <c>skill</c>, <c>models</c>,
/// <c>spawn_agent</c> and its controls, <c>message_session</c>), which stay direct calls.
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
    /// The ten file and shell tools of <see cref="FileTools.All"/>: a script may call every one its agent holds.
    /// <c>copy</c>, <c>move</c> and <c>delete</c> remain dedicated tools for their path boundary and version ledger, but
    /// stay script-only by default while <c>run_code</c> is active.
    /// </summary>
    internal static readonly string[] FileAndShellTools =
    [
        "read", "write", "edit", "ls", "find", "grep", "copy", "move", "delete", "shell",
    ];

    /// <summary>
    /// The reads that end the step in one call: the answer is the product, not an index to read again. <c>web_search</c>
    /// stays script-only (a snippet list is a chain head) and so does <c>git_fetch</c> (it moves the remote, which no turn
    /// reaches for in passing).
    /// </summary>
    internal static readonly string[] TerminalReads = [WebFetchTool.Name, GitTools.StatusName, GitTools.LogName];

    /// <summary>
    /// The direct surface that needs nothing from the session: the ordinary file and shell tools (<c>copy</c>, <c>move</c>
    /// and <c>delete</c> stay script-only by default), <see cref="TerminalReads"/>, <c>repo_map</c> and
    /// <see cref="CodeToolNames.All"/>. One call ends one question; a script earns its place on several calls or on a
    /// chain, so an index, a fan-out and a remote write are what stays inside a script. They stay callable from a script
    /// too: placement is about what the model is offered, not about what it may reach.
    /// </summary>
    internal static readonly string[] AlwaysDirectCore =
    [
        "read", "write", "edit", "ls", "find", "grep", "shell",
        .. TerminalReads, RepoMapTool.Name, .. CodeToolNames.All,
    ];

    /// <summary>The spec tools that end a single lookup or write; the graph, search and validation tools stay script-only.</summary>
    private static readonly string[] AlwaysDirectSpecTools = ["spec_get", "spec_edit"];

    /// <summary>
    /// Whether a tool is offered directly even to an agent holding <c>run_code</c>: <see cref="AlwaysDirectCore"/> plus the
    /// direct spec tools this session provides (<c>spec_get</c>, <c>spec_edit</c>). Spec reads that navigate or validate
    /// stay script-only like the other chain tools, but exist only while the session has specs, so the caller supplies them.
    /// </summary>
    internal static bool IsAlwaysDirect(string name, IReadOnlyList<ITool> specTools)
    {
        if (Array.IndexOf(AlwaysDirectCore, name) >= 0)
        {
            return true;
        }

        if (Array.IndexOf(AlwaysDirectSpecTools, name) < 0)
        {
            return false;
        }

        for (var index = 0; index < specTools.Count; index++)
        {
            if (string.Equals(specTools[index].Definition.Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
    /// <summary>
    /// The script-facing candidates, in source order and without duplicate names (the registry keys by name, so the first
    /// registration of a name wins: plugin tools, then file, repo_map, code-intelligence, spec, web, git and MCP tools).
    /// That is the opposite of the session's own registry, where a later registration of a name replaces an earlier one and
    /// Core built-ins come before plugins; <paramref name="reservedNames"/> is what keeps the two from disagreeing about a name.
    /// </summary>
    internal static List<ITool> Collect(
        IReadOnlyList<ITool> pluginTools,
        IReadOnlyList<ITool> fileTools,
        IReadOnlyList<ITool> webTools,
        IReadOnlyList<ITool> gitTools,
        IReadOnlyList<ITool> mcpTools,
        IReadOnlySet<string>? reservedNames = null,
        ITool? repoMap = null,
        IReadOnlyList<ITool>? codeTools = null,
        IReadOnlyList<ITool>? specTools = null)
    {
        ArgumentNullException.ThrowIfNull(pluginTools);
        ArgumentNullException.ThrowIfNull(fileTools);
        ArgumentNullException.ThrowIfNull(webTools);
        ArgumentNullException.ThrowIfNull(gitTools);
        ArgumentNullException.ThrowIfNull(mcpTools);

        var extra = (repoMap is null ? 0 : 1) + (codeTools?.Count ?? 0) + (specTools?.Count ?? 0);
        var candidates = new List<ITool>(pluginTools.Count + fileTools.Count + webTools.Count + gitTools.Count + mcpTools.Count + extra);
        var names = new HashSet<string>(candidates.Capacity, StringComparer.Ordinal);
        foreach (var tool in pluginTools)
        {
            if (reservedNames is null || !reservedNames.Contains(tool.Definition.Name))
            {
                Add(candidates, names, tool);
            }
        }

        AppendAll(candidates, names, fileTools);
        if (repoMap is not null)
        {
            Add(candidates, names, repoMap);
        }

        if (codeTools is not null)
        {
            AppendAll(candidates, names, codeTools);
        }

        if (specTools is not null)
        {
            AppendAll(candidates, names, specTools);
        }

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

    /// <summary>
    /// <c>git_diff</c> stays out of the script surface: a diff has to arrive in the conversation as a tool result, whereas a
    /// script running under the same session id would hand the model only whatever summary it printed.
    /// </summary>
    private static bool IsScriptCallableGitTool(ITool tool) =>
        tool.SideEffect == ToolSideEffect.ReadOnly
        && !string.Equals(tool.Definition.Name, GitTools.DiffName, StringComparison.Ordinal);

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
