using System.Collections.Frozen;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.RunCodeHost;

namespace Forge.App.Agents;

/// <summary>
/// Which of a session's tools a <c>run_code</c> script may call. Every held tool is callable so a script can batch calls and
/// reach the script catalog; only the hard technical/security boundaries (<see cref="RunCodeDescription.NeverCallable"/>,
/// <c>mcp_tool_search</c>, and <c>extension</c>) stay out. Plugin tools whose name is reserved by a built-in or approval
/// rule are left out of the script surface, so an inner call's approval and execution are about the same tool. Every inner
/// call still goes through the session approval path; the held registry intersection in
/// <c>RunCodeToolSurface.Declarations</c> is the per-agent boundary.
/// </summary>
internal static class CodeModeTools
{
    /// <summary>Tools a script never calls, whatever the agent holds (nesting, interactive card, MCP search fallback, extension authoring).</summary>
    private static readonly FrozenSet<string> NotCallable = FrozenSet.Create(
        StringComparer.Ordinal,
        [.. RunCodeDescription.NeverCallable, "mcp_tool_search", "extension"]);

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
