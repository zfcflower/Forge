using System.Collections.Frozen;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// OpenCode's tool exposure policy, in one place: permission action mapping, the direct-only (<c>codemode: false</c>)
/// set, model/feature hiding (<c>modelTools</c>: GPT edits with patch, full Code Mode hides glob/grep/webfetch) and the
/// session-layer permission rules layered after an agent's own rules (harness pointers and root conversation tools stay
/// reachable whatever a policy says; subagent tools disappear at the depth limit; root-only tools disappear for children).
/// </summary>
public static class ToolExposure
{
    /// <summary>Tools that stay direct calls whenever they are held; everything else defaults into the script catalog.</summary>
    private static readonly FrozenSet<string> DirectOnly = FrozenSet.Create(
        StringComparer.Ordinal,
        [
            // The harness loop writes calls to these pointers and handles directly; they must never be hidden behind a script.
            "run_code", "read_artifact", "session_read", "session_search", "wait", "cancel", "set_title",
            // Root/user conversation and delegation tools (OpenCode: codemode: false).
            "todo", "ask_user", "skill", "spawn_agent", "subagent", "message_session",
            // Forge-specific direct contracts.
            "extension", "git_diff", "git_commit", "mcp_tool_search",
            // The direct tools of a normal (non-full) Code Mode request, matching OpenCode's built-ins.
            "read", "write", "edit", "patch", "ls", "find", "grep", "shell", "web_fetch", "web_search",
        ]);

    /// <summary>Tools OpenCode moves into Code Mode when the experimental full_codemode flag is on.</summary>
    private static readonly FrozenSet<string> FullCodeModeCodemode = FrozenSet.Create(
        StringComparer.Ordinal,
        ["read", "write", "edit", "patch", "shell", "web_search"]);

    /// <summary>Tools <c>modelTools</c> hides when full Code Mode is on (they only add noise beside shell/fetch).</summary>
    private static readonly FrozenSet<string> FullCodeModeHidden = FrozenSet.Create(
        StringComparer.Ordinal,
        ["find", "grep", "web_fetch"]);

    /// <summary>Whether <paramref name="toolName"/> defaults into the script catalog once <c>run_code</c> is held.</summary>
    public static bool IsScriptable(string toolName, bool fullCodeMode)
    {
        if (DirectOnly.Contains(toolName))
        {
            if (fullCodeMode && FullCodeModeCodemode.Contains(toolName))
            {
                return true;
            }

            return false;
        }

        // Unknown/external/plugin/MCP tools default to Code Mode, as OpenCode's defaultCodeMode (codemode !== false) does.
        return true;
    }

    /// <summary>Whether <paramref name="toolName"/> is hidden outright by model/feature policy for this request.</summary>
    public static bool IsModelHidden(string toolName, ModelSettings? model, bool fullCodeMode)
    {
        if (fullCodeMode && FullCodeModeHidden.Contains(toolName))
        {
            return true;
        }

        if (model is null)
        {
            return false;
        }

        return toolName switch
        {
            "edit" or "write" => UsesPatch(model),
            "patch" => !UsesPatch(model),
            _ => false,
        };
    }

    /// <summary>
    /// OpenCode's <c>usesPatch</c>: GPT-5+ models edit with <c>patch</c>; every other model edits with edit/write.
    /// </summary>
    public static bool UsesPatch(ModelSettings? model)
    {
        if (model is null || string.IsNullOrWhiteSpace(model.Model))
        {
            return false;
        }

        var id = model.Model.ToLowerInvariant();
        return id.Contains("gpt-", StringComparison.Ordinal)
               && !id.Contains("oss", StringComparison.Ordinal)
               && !id.Contains("gpt-4", StringComparison.Ordinal);
    }

    /// <summary>
    /// OpenCode's Code Mode catalog: a compact, budgeted list of the tools this request holds only inside <c>run_code</c>,
    /// appended to the <c>execute</c> definition. Sorted by name and cut at a 4,000-character budget approximating
    /// OpenCode's 2,000-token catalog; tools past the budget stay reachable through the script's
    /// <c>Tools.Names</c>/<c>Tools.Describe</c>.
    /// </summary>
    public static string BuildScriptCatalog(IReadOnlyList<ITool> scripted)
    {
        if (scripted.Count == 0)
        {
            return string.Empty;
        }

        const int BudgetChars = 4_000;
        var ordered = new ITool[scripted.Count];
        for (var index = 0; index < ordered.Length; index++)
        {
            ordered[index] = scripted[index];
        }

        Array.Sort(ordered, static (left, right) =>
            string.CompareOrdinal(left.Definition.Name, right.Definition.Name));
        var builder = new System.Text.StringBuilder(512)
            .Append("Script catalog (call through `Tools.CallAsync`; `Tools.Describe(name)` returns the full schema; `Tools.Names` is authoritative):\n");
        var used = 0;
        var listed = 0;
        foreach (var tool in ordered)
        {
            var name = tool.Definition.Name;
            var summary = FirstLine(tool.Definition.Description);
            var line = "- " + name + (summary.Length == 0 ? "\n" : ": " + summary + "\n");
            if (used + line.Length > BudgetChars)
            {
                break;
            }

            builder.Append(line);
            used += line.Length;
            listed++;
        }

        if (listed < ordered.Length)
        {
            builder.Append("- More tools are callable: read `Tools.Names` inside the script.\n");
        }

        return builder.ToString().TrimEnd();
    }

    private static string FirstLine(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return string.Empty;
        }

        var text = description.Trim();
        var lineEnd = text.IndexOf('\n');
        if (lineEnd >= 0)
        {
            text = text[..lineEnd].Trim();
        }

        return text.Length <= 140 ? text : text[..140].TrimEnd() + "…";
    }

    /// <summary>
    /// Session-layer permission rules appended after the agent's own rules (OpenCode's permission layering: agent
    /// permissions first, session permissions last). Harness pointers stay reachable whatever a policy says; the
    /// root keeps its conversation and delegation tools; children lose root-only tools; a caller that cannot delegate
    /// loses the subagent action (hiding both spawn_agent and subagent).
    /// </summary>
    public static ToolPermissionRule[] SessionRules(bool canSpawn, bool isRoot)
    {
        var rules = new List<ToolPermissionRule>(
            ToolRegistry.HarnessRetrievalTools.Count + ToolRegistry.HarnessBackgroundTools.Count + 9);
        foreach (var name in ToolRegistry.HarnessRetrievalTools)
        {
            rules.Add(Allow(name));
        }

        foreach (var name in ToolRegistry.HarnessBackgroundTools)
        {
            rules.Add(Allow(name));
        }

        rules.Add(Allow("set_title"));
        if (isRoot)
        {
            rules.Add(Allow("todo"));
            rules.Add(Allow("ask_user"));
            rules.Add(Allow("git_commit"));
            rules.Add(Allow("review_comments"));
            rules.Add(Allow("review_comment_resolve"));
            rules.Add(Allow("message_session"));
        }
        else
        {
            rules.Add(Deny("extension"));
            rules.Add(Deny("message_session"));
            rules.Add(Deny("ask_user"));
            rules.Add(Deny("git_commit"));
        }

        if (canSpawn)
        {
            // The root's delegation tools ride along with any policy while spawning is possible, as Forge's tree always did.
            rules.Add(Allow("subagent"));
        }
        else
        {
            rules.Add(Deny("subagent"));
        }

        return [.. rules];

        static ToolPermissionRule Allow(string toolName) =>
            new(ToolPermissions.PermissionAction(toolName), "*", ToolPermissionEffect.Allow);

        static ToolPermissionRule Deny(string toolName) =>
            new(ToolPermissions.PermissionAction(toolName), "*", ToolPermissionEffect.Deny);
    }
}
