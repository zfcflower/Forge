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
/// agent's permissions, model, its depth and the user-session flag (the same call the next model request makes). It has no
/// baseline: the old window never projected per agent, it read the host's registry.</para>
/// </summary>
internal static class InspectorScenarios
{
    /// <summary>The default cap (<see cref="AgentOptions.MaxSubAgentDepth"/>), which decides whether the agent may still spawn.</summary>
    private static readonly int DepthLimit = new AgentOptions().MaxSubAgentDepth;

    private static readonly ModelSettings SelectionModel = new("bench-model");

    public static IEnumerable<BenchScenario> Create(Fixtures fixtures)
    {
        _ = fixtures;
        yield return ToolSize();
        yield return Selection("root", permissions: null, depth: 0);
        yield return Selection("agent", BuiltInAgents.Scout.Permissions, depth: 1);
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

    /// <summary>One agent's projection out of the host's registry: permissions, model, depth and the root-only tools.</summary>
    private static BenchScenario Selection(string label, ToolPermissions? permissions, int depth) =>
        new(
            $"inspector.selection.{label}",
            "inspector",
            Heavy: false,
            PrepareAsync: _ =>
            {
                var registry = PublishedRegistry();
                var canSpawn = depth == 0 && depth < DepthLimit;
                var isRoot = depth == 0;
                var selected = registry.Select(permissions, SelectionModel, canSpawn, isRoot);
                return Task.FromResult(new BenchCase
                {
                    Warmup = 2_000,
                    Iterations = 20_000,
                    Note = $"{label}: {selected.Tools.Count} offered + {selected.Scripted.Count} in scripts out of {ToolNames.Length}, per refresh",
                    Run = _ =>
                    {
                        var answer = registry.Select(permissions, SelectionModel, canSpawn, isRoot);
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
        "read", "grep", "find", "ls", "edit", "write", "patch", "copy", "move", "delete", "shell",
        "git_log", "git_status", "git_diff", "git_commit", "git_push", "review_comments",
        "web_search", "web_fetch", "spec_search", "spec_get", "spec_validate", "skill", "todo", "ask_user", "set_title",
        "read_artifact", "session_read", "session_search", "run_code",
        "spawn_agent", "subagent", "message_session",
        "extension",
        "gh__pr", "gh__ci", "files__read", "db__query",
    ];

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

    /// <summary>The published registry of a session whose scripts can run; placement is decided per agent by the selector.</summary>
    private static ToolRegistry PublishedRegistry() => new(Tools(), preserveOrder: true);

    private sealed class BenchTool(ToolDefinition definition) : ITool
    {
        public ToolDefinition Definition { get; } = definition;

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
