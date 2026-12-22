using System.Collections.Frozen;
using Forge.Abstractions;
using Forge.Core.Agents;

namespace Forge.App.Agents;

/// <summary>
/// Which of a session's tools a <c>run_code</c> script may call. Every non-harness workspace tool is callable so a script
/// can batch direct calls (read/grep/edit/shell) and reach the script catalog; only harness tools, the script itself,
/// delegation/question/interaction tools and explicitly excluded file tools stay out. Plugin tools whose name is reserved
/// by a built-in or approval rule are left out of the script surface, so an inner call's approval and execution are about
/// the same tool. Every inner call still goes through the session approval path; the held registry intersection in
/// <c>RunCodeToolSurface.Declarations</c> is the per-agent boundary.
/// </summary>
internal static class CodeModeTools
{
    /// <summary>Tools a script never calls, whatever the agent holds (OpenCode's harness tools plus Forge's direct contracts).</summary>
    private static readonly FrozenSet<string> NotCallable = FrozenSet.Create(
        StringComparer.Ordinal,
        [
            "run_code", "session_read", "session_search",
            "ask_user_question", "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary",
            "skill", "spawn_agent",
            "subagent", "message_session", "cancel",
            "mcp_tool_search", "git_diff", "git_commit", "extension",
        ]);

    internal static List<ITool> Collect(
        IReadOnlyList<ITool> tools,
        IReadOnlyList<ITool>? pluginTools = null,
        IReadOnlySet<string>? reservedNames = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        HashSet<ITool>? plugins = pluginTools is { Count: > 0 }
            ? new HashSet<ITool>(pluginTools, System.Collections.Generic.ReferenceEqualityComparer.Instance)
            : null;
        var candidates = new List<ITool>(tools.Count);
        var names = new HashSet<string>(tools.Count, StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            var name = tool.Definition.Name;
            if (NotCallable.Contains(name))
            {
                continue;
            }

            if (plugins is not null && plugins.Contains(tool)
                && reservedNames is not null && reservedNames.Contains(name))
            {
                continue;
            }

            if (names.Add(name))
            {
                candidates.Add(tool);
            }
        }

        return candidates;
    }
}
