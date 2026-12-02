using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Agents;
using Forge.Core.Prompts;

namespace Forge.Bench;

/// <summary>
/// What one refresh of the resource window costs now that it describes a single agent instead of the whole host.
/// <para><c>inspector.toolsize</c> sizes every tool definition of a session. The baseline is what the window did before: build
/// <c>name + description + schema</c> as one string and count that. The implementation counts the three pieces as one text,
/// which is the same answer without the string - so the row's value is the allocation the refresh path no longer makes.
/// <c>inspector.selection</c> is the per-agent projection the window runs on every refresh: <c>ToolRegistry.Select</c> with the
/// agent's allow-list, its depth and the user-session flag (the same call the next model request makes). It has no baseline:
/// the old window never projected per agent, it read the host's registry.</para>
/// </summary>
internal static class InspectorScenarios
{
    /// <summary>The default cap (<see cref="AgentOptions.MaxSubAgentDepth"/>), which decides whether the agent may still spawn.</summary>
    private static readonly int DepthLimit = new AgentOptions().MaxSubAgentDepth;

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        _ = fixtures;
        yield return ToolSize();
        yield return Selection("root", allowList: null, depth: 0, isUserSession: false);
        yield return Selection("agent", BuiltInAgents.Scout.ToolNames, depth: SubAgentScheduler.UserSessionDepth, isUserSession: true);
    }

    /// <summary>Sizing one refresh's worth of tool definitions, with the old join as the baseline.</summary>
    private static BenchScenario ToolSize() =>
        new(
            "inspector.toolsize",
            "inspector",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var definitions = Definitions();
                var chars = 0;
                foreach (var definition in definitions)
                {
                    chars += UsageSize.OfTool(definition).Chars;
                }

                return Task.FromResult(new BenchCase
                {
                    Warmup = 2_000,
                    Iterations = 20_000,
                    Note = $"{definitions.Length} definitions, {chars} characters per refresh; both halves pay the row's ~96 B/op for Task.FromResult, so the delta is the joined definition string the old sizing built",
                    Run = _ =>
                    {
                        var total = default(UsageSize);
                        foreach (var definition in definitions)
                        {
                            total += UsageSize.OfTool(definition);
                        }

                        return Task.FromResult(new OpResult(Items: definitions.Length, Signature: total.Chars + total.Tokens));
                    },
                    Baseline = _ =>
                    {
                        var total = default(UsageSize);
                        foreach (var definition in definitions)
                        {
                            total += UsageSize.Of(string.Concat(definition.Name, definition.Description, definition.InputSchemaJson));
                        }

                        return Task.FromResult(new OpResult(Items: definitions.Length, Signature: total.Chars + total.Tokens));
                    },
                    BaselineName = "join the definition, then count it (the old sizing)",
                    Check = comparison =>
                    {
                        var same = comparison.Implementation.Signature == comparison.Baseline!.Signature;
                        var leaner = comparison.Implementation.AllocatedBytesPerOp < comparison.Baseline.AllocatedBytesPerOp;
                        return new Verdict(
                            "one refresh sizes the same definitions with less allocation",
                            $"same total={same}, {comparison.Implementation.AllocatedBytesPerOp} B/op vs {comparison.Baseline.AllocatedBytesPerOp} B/op",
                            same && leaner);
                    },
                });
            });

    /// <summary>One agent's projection out of the host's registry: allow-list, depth and the user-session rules.</summary>
    private static BenchScenario Selection(string label, IReadOnlyList<string>? allowList, int depth, bool isUserSession) =>
        new(
            $"inspector.selection.{label}",
            "inspector",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var registry = PublishedRegistry();
                var selected = registry.Select(
                    allowList,
                    depth < DepthLimit,
                    SubAgentTools.Names,
                    depth == 0,
                    depth == 0 || isUserSession,
                    isUserSession);
                return Task.FromResult(new BenchCase
                {
                    Warmup = 2_000,
                    Iterations = 20_000,
                    Note = $"{label}: {selected.Tools.Count} offered + {selected.Scripted.Count} in scripts out of {ToolNames.Length}, per refresh",
                    Run = _ =>
                    {
                        var answer = registry.Select(
                            allowList,
                            depth < DepthLimit,
                            SubAgentTools.Names,
                            depth == 0,
                            depth == 0 || isUserSession,
                            isUserSession);
                        return Task.FromResult(new OpResult(Items: answer.Tools.Count, Signature: answer.Definitions.Count));
                    },
                });
            });

    /// <summary>
    /// The tools of a session in the shape this build really registers: Core's own, the extension authoring group, four plugin
    /// tools and five MCP ones. The names matter - they are what an agent kind's allow-list is written against.
    /// </summary>
    private static readonly string[] ToolNames =
    [
        "read", "grep", "find", "ls", "edit", "write", "copy", "move", "delete", "bash",
        "git_log", "git_status", "git_diff", "git_commit", "git_push", "pr_create", "pr_status", "pr_screenshots",
        "web_search", "web_fetch", "spec_search", "spec_get", "spec_validate", "skill", "todo", "ask_user", "set_title",
        "read_artifact", "read_history", "read_context", "run_code",
        "spawn_agent", "subagent_steer", "subagent_follow_up", "subagent_stop", "message_session",
        "extension_list", "extension_create", "extension_update", "extension_disable", "extension_delete",
        "gh__pr", "gh__ci", "files__read", "db__query",
    ];

    /// <summary>
    /// What the model still sees directly while scripts run: the tool that reads images and PDFs, the script tool itself, the
    /// checklist and question tools, the retrieval tools the loop writes into its own context, and the session tools. Everything
    /// else is reached inside <c>run_code</c> - the state a real host publishes (<c>ExternalTools.ScriptOnly</c>).
    /// </summary>
    private static readonly HashSet<string> DirectOnes = new(StringComparer.Ordinal)
    {
        "read", "run_code", "todo", "ask_user", "set_title", "skill",
        "read_artifact", "read_history", "read_context",
        "spawn_agent", "subagent_steer", "subagent_follow_up", "subagent_stop", "message_session",
    };

    /// <summary>Definitions of a realistic shape: a Latin description, a long schema and a few CJK names in the mix.</summary>
    private static ToolDefinition[] Definitions()
    {
        var definitions = new ToolDefinition[ToolNames.Length];
        var latin = new string('a', 560);
        var schema = """{"type":"object","properties":{"path":{"type":"string","description":"the file to read"},"limit":{"type":"integer"}}}""";
        for (var index = 0; index < definitions.Length; index++)
        {
            definitions[index] = new ToolDefinition(
                ToolNames[index],
                index % 5 == 0 ? $"读取文件并返回内容（第 {index} 个工具）。{latin}" : $"{latin} number {index}",
                index % 3 == 0 ? $"{{\"type\":\"object\",\"properties\":{{\"路径{index}\":{{\"type\":\"string\"}}}}}}" : schema);
        }

        return definitions;
    }

    private static ITool[] Tools()
    {
        var definitions = Definitions();
        var tools = new ITool[definitions.Length];
        for (var index = 0; index < definitions.Length; index++)
        {
            tools[index] = new BenchTool(definitions[index]);
        }

        return tools;
    }

    /// <summary>The published registry of a session whose scripts can run: every tool except the direct ones is script-only.</summary>
    private static ToolRegistry PublishedRegistry()
    {
        var scriptOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in ToolNames)
        {
            if (!DirectOnes.Contains(name))
            {
                scriptOnly.Add(name);
            }
        }

        return new ToolRegistry(Tools(), preserveOrder: true).WithScriptOnly(scriptOnly);
    }

    private sealed class BenchTool(ToolDefinition definition) : ITool
    {
        public ToolDefinition Definition { get; } = definition;

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
