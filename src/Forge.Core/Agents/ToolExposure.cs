using System.Collections.Frozen;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// OpenCode's tool exposure policy, in one place: permission action mapping, the direct-only (<c>codemode: false</c>)
/// set, model hiding (<c>modelTools</c>: GPT edits with patch) and the session-layer permission rules layered after an
/// agent's own rules (harness pointers and root conversation tools stay reachable whatever a policy says; subagent tools
/// disappear at the depth limit; root-only tools disappear for children).
/// </summary>
public static class ToolExposure
{
    /// <summary>Tools that stay direct calls whenever they are held; everything else defaults into the script catalog.</summary>
    private static readonly FrozenSet<string> DirectOnly = FrozenSet.Create(
        StringComparer.Ordinal,
        [
            // The harness loop writes calls to these pointers and handles directly; they must never be hidden behind a script.
            "run_code", "session_read", "session_search", "cancel",
            // Root/user conversation and delegation tools (OpenCode: codemode: false).
            "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary",
            "ask_user_question", "skill", "spawn_agent", "subagent", "message_session",
            // Forge-specific direct contracts.
            "extension", "git_diff", "git_commit", "mcp_tool_search",
            // The verification tool is direct-only and mode-independent.
            VerificationToolNames.VerifySpecs,
            // The direct tools of a Code Mode request, matching OpenCode's built-ins, plus the five language-server
            // (code-intelligence) tools and the lightweight read-only orientation/history/spec lookups: one call answers one
            // question, and a script-only placement kept them out of the tool list where the model chooses its tools at all.
            "read", "write", "edit", "patch", "ls", "find", "grep", "shell", "web_fetch", "web_search",
            "repo_map", "git_status", "git_log", "spec_get",
            .. CodeToolNames.All,
        ]);

    /// <summary>Whether <paramref name="toolName"/> defaults into the script catalog once <c>run_code</c> is held.</summary>
    public static bool IsScriptable(string toolName)
    {
        if (DirectOnly.Contains(toolName))
        {
            return false;
        }

        // Unknown/external/plugin/MCP tools default to Code Mode, as OpenCode's defaultCodeMode (codemode !== false) does.
        return true;
    }

    /// <summary>Whether <paramref name="toolName"/> is hidden outright by model policy for this request.</summary>
    public static bool IsModelHidden(string toolName, ModelSettings? model)
    {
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
    /// appended to the <c>run_code</c> definition. Built-in tools sort before external (MCP/plugin) tools, each segment sorted
    /// by name, and cut at a 6,000-character budget so external tools can never crowd built-ins out of the catalog; tools past
    /// the budget are still named in the closing line and stay reachable through the script's
    /// <c>Tools.Names</c>/<c>Tools.Describe</c>. Each line states the tool's parameter shape (<see cref="ParameterShape"/>)
    /// — including short enum value lists — so the request constructor does not have to be guessed or fetched.
    /// </summary>
    public static string BuildScriptCatalog(IReadOnlyList<ITool> scripted, IReadOnlySet<string>? externalNames = null)
    {
        if (scripted.Count == 0)
        {
            return string.Empty;
        }

        const int BudgetChars = 6_000;
        var ordered = new ITool[scripted.Count];
        for (var index = 0; index < ordered.Length; index++)
        {
            ordered[index] = scripted[index];
        }

        Array.Sort(ordered, (left, right) =>
        {
            var leftExternal = IsExternal(left.Definition.Name, externalNames);
            var rightExternal = IsExternal(right.Definition.Name, externalNames);
            if (leftExternal != rightExternal)
            {
                return leftExternal ? 1 : -1;
            }

            return string.CompareOrdinal(left.Definition.Name, right.Definition.Name);
        });
        var builder = new System.Text.StringBuilder(512)
            .Append("Script catalog (call built-ins with `Tools.CallAsync(new <Tool>Request(...))` and MCP/plugin tools with `Tools.CallExternalAsync(name, args)`; after a tool name, the parenthesised names are its schema properties, required first with `?` on optional ones and `: a|b` for short enum sets - a built-in request constructor takes them in that order, an MCP/plugin call passes them by name; `Tools.Describe(name)` returns the full schema; `Tools.Names` is authoritative):\n");
        var used = 0;
        var listed = 0;
        foreach (var tool in ordered)
        {
            var name = tool.Definition.Name;
            var summary = FirstLine(tool.Definition.Description);
            var shape = ParameterShape(tool.Definition.InputSchemaJson);
            var line = "- " + name + shape + (summary.Length == 0 ? "\n" : ": " + summary + "\n");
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
            builder.Append(OmittedNames(ordered, listed));
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// The closing line of a cut catalog: every tool whose line did not fit, named, so a workspace with many MCP tools never
    /// drops the alphabetically later built-ins from the catalog entirely (they used to stay reachable only through
    /// <c>Tools.Names</c>). The name list is bounded on its own, so a cut catalog stays near the budget it was cut at.
    /// </summary>
    private static string OmittedNames(ITool[] ordered, int listed)
    {
        const int NamesBudgetChars = 600;
        var builder = new System.Text.StringBuilder(128).Append("- Also callable (`Tools.Describe(name)` has the schema): ");
        var used = builder.Length;
        for (var index = listed; index < ordered.Length; index++)
        {
            var name = ordered[index].Definition.Name;
            var cost = name.Length + (index == listed ? 0 : 2);
            if (used + cost > NamesBudgetChars)
            {
                builder.Append(index == listed ? "…" : ", …");
                break;
            }

            if (index != listed)
            {
                builder.Append(", ");
            }

            builder.Append(name);
            used += cost;
        }

        return builder.Append('\n').ToString();
    }

    private static bool IsExternal(string name, IReadOnlySet<string>? externalNames) =>
        !string.Equals(name, "mcp_resource", StringComparison.Ordinal)
        && ((externalNames is not null && externalNames.Contains(name))
            || name.Contains("__", StringComparison.Ordinal));

    /// <summary>
    /// The top-level parameters of a tool's own input schema as <c>(required, optional?)</c> in schema order, required
    /// ones first, appending <c>: a|b</c> for short string enums (2..6 entries, joined length ≤ 60): the exact argument
    /// list its script request constructor takes. A schema without top-level properties (no arguments, or an opaque MCP
    /// schema) yields nothing rather than a guess.
    /// </summary>
    private static string ParameterShape(string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(schemaJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            var requiredNames = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var requiredArray) && requiredArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in requiredArray.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                    {
                        requiredNames.Add(name);
                    }
                }
            }

            var required = new List<string>();
            var optional = new List<string>();
            foreach (var property in properties.EnumerateObject())
            {
                var enumSuffix = EnumSuffix(property.Value);
                if (requiredNames.Contains(property.Name))
                {
                    required.Add(property.Name + enumSuffix);
                }
                else
                {
                    optional.Add(property.Name + "?" + enumSuffix);
                }
            }

            if (required.Count == 0 && optional.Count == 0)
            {
                return string.Empty;
            }

            return "(" + string.Join(", ", required.Concat(optional)) + ")";
        }
        catch (JsonException)
        {
            // A tool whose schema is not valid JSON has nothing to state; the call itself reports the real failure.
            return string.Empty;
        }
    }

    private static string EnumSuffix(JsonElement propertySchema)
    {
        if (propertySchema.ValueKind != JsonValueKind.Object
            || !propertySchema.TryGetProperty("enum", out var values)
            || values.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var count = values.GetArrayLength();
        if (count is < 2 or > 6)
        {
            return string.Empty;
        }

        var items = new string[count];
        var length = count - 1; // '|' separators
        for (var i = 0; i < count; i++)
        {
            var item = values[i];
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } text)
            {
                return string.Empty;
            }

            length += text.Length;
            if (length > 60)
            {
                return string.Empty;
            }

            items[i] = text;
        }

        return ": " + string.Join('|', items);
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

        if (isRoot)
        {
            rules.Add(Allow("todo_list"));
            rules.Add(Allow("todo_add"));
            rules.Add(Allow("todo_update"));
            rules.Add(Allow("todo_promote"));
            rules.Add(Allow("todo_remove"));
            rules.Add(Allow("todo_write"));
            rules.Add(Allow("todo_plan_summary"));
            rules.Add(Allow("ask_user_question"));
            rules.Add(Allow("git_commit"));
            rules.Add(Allow("review_comments"));
            rules.Add(Allow("review_comment_resolve"));
            rules.Add(Allow("message_session"));
        }
        else
        {
            rules.Add(Deny("extension"));
            rules.Add(Deny("message_session"));
            rules.Add(Deny("ask_user_question"));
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
