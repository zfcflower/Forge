using System.Globalization;
using System.Text;
using Forge.Abstractions;
using Forge.Worker.Contracts;
using CodeExecutionOptions = Forge.Plugin.Sdk.CodeExecutionOptions;

namespace Forge.RunCodeHost;

/// <summary>One callable tool as the script sees it: the four definition fields, read exactly once.</summary>
public readonly record struct RunCodeToolEntry(
    string Name, string Description, string SchemaJson, ToolSideEffect SideEffect);

/// <summary>
/// The single derivation of the callable tool surface: one <see cref="Snapshot"/> result is what the script declarations are
/// built from, so the declaration cannot disagree with itself about which tools are callable or which definition content was
/// read. The description has no tool content at all - its fingerprint is the budgets alone.
/// </summary>
public static class RunCodeToolSurface
{
    /// <summary>
    /// Callable tools of a live registry, ordinal-sorted by name. Every <see cref="RunCodeTool"/> is dropped by type before
    /// any <c>Definition</c> is read; tools merely named <c>run_code</c> are dropped afterwards by name.
    /// </summary>
    public static List<RunCodeToolEntry> Snapshot(IReadOnlyList<ITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var entries = new List<RunCodeToolEntry>(tools.Count);
        foreach (var tool in tools)
        {
            if (tool is RunCodeTool)
            {
                continue;
            }

            var definition = tool.Definition;
            if (string.Equals(definition.Name, RunCodeTool.Name, StringComparison.Ordinal))
            {
                continue;
            }

            entries.Add(new RunCodeToolEntry(
                definition.Name,
                definition.Description ?? string.Empty,
                string.IsNullOrWhiteSpace(definition.InputSchemaJson) ? "{}" : definition.InputSchemaJson,
                tool.SideEffect));
        }

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return entries;
    }

    /// <summary>Hash of the budgets the description states; the callable tool names are deliberately not in it.</summary>
    public static int Fingerprint(TimeSpan defaultTimeout, TimeSpan maxTimeout, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var hash = new HashCode();
        hash.Add(defaultTimeout);
        hash.Add(maxTimeout);
        hash.Add(execution.MaxConcurrentToolCalls);
        hash.Add(execution.MaxInnerResultBytes);
        hash.Add(execution.MaxResultBytes);
        return hash.ToHashCode();
    }

    /// <summary>
    /// What one run may call, as the script worker is told it. A script may call only tools its own agent holds
    /// (<see cref="ToolContext.Tools"/>); where the caller is not an agent loop (<c>Tools</c> is null) the answer is empty.
    /// </summary>
    public static WorkerToolDeclaration[] Declarations(List<RunCodeToolEntry> surface, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(context);
        var held = context.Tools;
        var countable = 0;
        foreach (var entry in surface)
        {
            if (Callable(entry, held))
            {
                countable++;
            }
        }

        var declarations = new WorkerToolDeclaration[countable];
        var index = 0;
        foreach (var entry in surface)
        {
            if (!Callable(entry, held))
            {
                continue;
            }

            declarations[index++] = new WorkerToolDeclaration
            {
                Name = entry.Name,
                Description = entry.Description,
                InputSchemaJson = entry.SchemaJson,
                SideEffect = entry.SideEffect switch
                {
                    ToolSideEffect.ReadOnly => 0,
                    ToolSideEffect.Write => 1,
                    _ => 2,
                },
            };
        }

        return declarations;
    }

    /// <summary>
    /// Single-pass variant for the hot path: builds the ordinal-sorted declarations directly from a live registry
    /// without allocating or sorting an intermediate <see cref="RunCodeToolEntry"/> list.
    /// </summary>
    public static WorkerToolDeclaration[] Declarations(IReadOnlyList<ITool> tools, ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(context);
        var held = context.Tools;
        if (held is null || tools.Count == 0)
        {
            return [];
        }

        var buffer = new List<WorkerToolDeclaration>(tools.Count);
        foreach (var tool in tools)
        {
            if (tool is RunCodeTool)
            {
                continue;
            }

            var definition = tool.Definition;
            if (string.Equals(definition.Name, RunCodeTool.Name, StringComparison.Ordinal) ||
                !IsHeld(definition.Name, held))
            {
                continue;
            }

            buffer.Add(new WorkerToolDeclaration
            {
                Name = definition.Name,
                Description = definition.Description ?? string.Empty,
                InputSchemaJson = string.IsNullOrWhiteSpace(definition.InputSchemaJson) ? "{}" : definition.InputSchemaJson,
                SideEffect = tool.SideEffect switch
                {
                    ToolSideEffect.ReadOnly => 0,
                    ToolSideEffect.Write => 1,
                    _ => 2,
                },
            });
        }

        if (buffer.Count == 0)
        {
            return [];
        }

        var declarations = buffer.ToArray();
        Array.Sort(declarations, static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return declarations;
    }

    private static bool Callable(RunCodeToolEntry entry, IToolRegistry? held) => IsHeld(entry.Name, held);

    /// <summary>
    /// The one rule both passes use - the declarations the script is told about and the control plane's resolution of each
    /// inner call: the caller holds the tool. Fail closed when it holds nothing to compare with.
    /// </summary>
    public static bool IsHeld(string name, IToolRegistry? held) =>
        held is not null && held.TryGet(name, out _);
}

/// <summary>
/// Builds <c>run_code</c>'s base description: the script surface and the enforced budgets. Tool schemas are not inlined; a
/// script reads the callable names and schemas through <c>Tools.Names</c> and <c>Tools.Describe</c>. The base text depends
/// only on the budgets, so it stays byte-identical while the tool set changes.
/// </summary>
public static class RunCodeDescription
{
    /// <summary>Tools a script can never call, whatever the agent holds.</summary>
    public static readonly string[] NeverCallable =
    [
        "run_code", "session_read", "session_search",
        "ask_user", "todo", "set_title", "skill", "spawn_agent",
        "subagent", "message_session", "wait", "cancel",
    ];

    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(1280);
        text.Append("Run a C# 15/.NET 11 top-level script (`await`/`var`/`return`; last expression is the result) in an isolated sandbox: no direct file/network/process/reflection/`Environment`/`Console`/`Thread`/unsafe/`#r`/`#load`; supports LINQ, collections, `System.Text.Json`, `Regex`, `Path`/`Uri` and local types.\n")
            .Append("Use for multi-call chains (loops, filtering, aggregates, edit-then-build) or for tools not offered directly (`spec_*`, `repo_map`, code-intelligence, `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, `copy`/`move`/`delete`, `models`, MCP, plugins, review comments); direct tools (`read`, `write`, `edit`, `shell`, `grep`, `find`, `ls`, `web_fetch`, `web_search`, `patch`, `git_diff`) can still be called inside a script for chains. Call `Tools.Names` first when unsure what this agent holds. Full API, landmines and recipes: skill `codemode`; standalone programs: skill `csharp-file-apps`.\n\n")
            .Append("Async API (must `await`; only `Tools.CallAsync` and `Tools.WhenAll` need `await`):\n")
            .Append("- `Tools.CallAsync(new <PascalCase>Request(...))`: built-in tools; request type = PascalCase(tool) + `Request`, constructor args = schema names in order (`ReadRequest(\"a.cs\", offset: 1, limit: 50)`; `copy`/`move`/`delete` take `string`, `string[]`, or `List<string>`); callability is checked at call time (`Tools.Names` is authoritative).\n")
            .Append("- `Tools.CallAsync(\"name\", new { arg = 1 })`: dynamic/MCP/plugin calls (omit args for `{}`); argument names from `Tools.Describe(name)` — never assume a casing.\n")
            .Append("- Both return `ValueTask<ToolResult>`; tool failures come back as a `ToolResult` with `IsSuccess == false` and `Error` set (only cancellation/budget throws): `(await Tools.CallAsync(...)).ValueOrThrow()`, or inspect `IsSuccess`/`Value`/`Error` (`Value ?? fallback`).\n")
            .Append("- `await Tools.WhenAll(calls)`: parallel batch; starts every call, keeps input order, failed items stay their own `ToolResult`.\n")
            .Append("\nSync helpers (no `await`, no `Async` suffix): `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)` (`ToolCallException` if unknown), `ParseJson<T>(s)`/`JsonElement ParseJson(s)`, `void Log(value)`/`Log(result)`, `Cancellation.ThrowIfCancellationRequested()`.\n")
            .Append("\nLimits: timeout ")
            .Append(Seconds(options.DefaultTimeout))
            .Append("s default / ")
            .Append(Seconds(options.MaxTimeout))
            .Append("s max; ")
            .Append(execution.MaxConcurrentToolCalls.ToString(CultureInfo.InvariantCulture))
            .Append(" concurrent calls; inner results cut at ")
            .Append(execution.MaxInnerResultBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" UTF-8 bytes before the truncation note; script output hard transport cap ")
            .Append(execution.MaxResultBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" bytes including its note (larger results are truncated before returning).\n")
            .Append("Boundaries: appends `[--- calls N total ... ---]`/`[--- changed N files ---]`; no nesting; excludes harness tools, `mcp_tool_search`, `git_diff`, `git_commit` and extension-authoring tools.\n");
        return text.ToString();
    }

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
}
