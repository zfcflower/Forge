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
        "ask_user_question", "todo_list", "todo_add", "todo_update", "todo_promote", "todo_remove", "todo_write", "todo_plan_summary",
        "skill", "spawn_agent",
        "subagent", "message_session", "cancel",
    ];

    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(1600);
        text.Append("Run a C# 15/.NET 11 top-level script in an isolated sandbox (`await`/`var`/`return`; last expression is the result; no direct file/network/process/reflection APIs — `Environment`/`Console`/`Thread`/unsafe/`#r`/`#load` are blocked; LINQ, collections, `System.Text.Json`, `Regex`, `Path`/`Uri`, local types).\n")
            .Append("Use for multi-call chains and for tools not offered directly (e.g. `spec_graph`/`spec_search`/`spec_edit`/`spec_validate`, `git_fetch`/`git_branch`/`git_sync`, `copy`/`move`/`delete`, `models`, `review_comments`/`review_comment_resolve`, `mcp_resource`, MCP, plugins); the direct file, web, orientation/history (`repo_map`/`git_status`/`git_log`/`spec_get`), code-intelligence and verification tools stay callable inside a script too. Call `Tools.Names` first when unsure what this agent holds. Full API/landmines/recipes: skill `codemode`; standalone programs: skill `csharp-file-apps`.\n\n")
            .Append("Async API (`await` required — `Tools.CallAsync` for built-ins, `Tools.CallExternalAsync` for MCP/plugin tools, `Tools.WhenAll` for batches):\n")
            .Append("- Built-in tools MUST use their request object: `Tools.CallAsync(new <PascalCase>Request(...))`. Request type = PascalCase(tool) + `Request`; constructor parameters = that tool's schema property names in schema order (`Tools.Describe(name)` is that schema; all signatures: skill `codemode`), required ones first with no default, optional ones after with theirs. C# types: `string`/`string?`, `int?`, `bool`/`bool?` (where unset differs from false), `IReadOnlyList<string>?`, `StringOrArray` for `string|string[]` (`copy`/`move`/`delete` take `string`, `string[]`, or `List<string>`); e.g. `new ReadRequest(\"a.cs\", offset: 1, limit: 50)`, `new CopyRequest([\"a.txt\", \"b.txt\"], \"out/\")`. Whether a tool is callable is checked at call time, not when the script compiles.\n")
            .Append("- MCP server tools and plugin tools have no request object — call them by name with `Tools.CallExternalAsync(\"name\", new { arg = 1 })` (omit args for `{}`); argument names come from `Tools.Describe(name)` — never assume a casing. Never call a built-in this way: every built-in has a `<X>Request` for `Tools.CallAsync`.\n")
            .Append("- Both call verbs return `ValueTask<ToolResult>`; a tool failure is `IsSuccess == false` with `Error` set (only cancellation/budget throws): `(await Tools.CallAsync(...)).ValueOrThrow()` or `(await Tools.CallExternalAsync(...)).ValueOrThrow()`, or inspect `IsSuccess`/`Value`/`Error`.\n")
            .Append("- `await Tools.WhenAll(calls)`: parallel batch of calls from either verb; returns `IReadOnlyList<ToolResult>` in input order, a failed item stays its own `ToolResult`.\n")
            .Append("\nSync helpers (no `await`): `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)` (`ToolCallException` if unknown), `ParseJson<T>(s)`/`JsonElement ParseJson(s)`, `void Log(value)`/`Log(result)`, `Cancellation.ThrowIfCancellationRequested()`.\n")
            .Append("\nLimits: timeout ")
            .Append(Seconds(options.DefaultTimeout))
            .Append("s default / ")
            .Append(Seconds(options.MaxTimeout))
            .Append("s max; ")
            .Append(execution.MaxConcurrentToolCalls.ToString(CultureInfo.InvariantCulture))
            .Append(" concurrent calls; inner results cut at ")
            .Append(execution.MaxInnerResultBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" UTF-8 bytes, the truncation note added beyond that; script output hard transport cap ")
            .Append(execution.MaxResultBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" bytes including its note (larger results are truncated before returning).\n")
            .Append("Long scripts: pass `background: true` to return at once and get the result later as a `<background-result>`; do not poll for it.\n")
            .Append("Boundaries: a run that calls tools ends with a `[--- calls N total ... ---]` ledger, and a call that changed files carries a `[--- changed N files ---]` list; no nesting (a script cannot call `run_code`); excludes harness and conversation tools, `git_diff`, `git_commit`, MCP tool search and extension authoring.\n");
        return text.ToString();
    }

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
}
