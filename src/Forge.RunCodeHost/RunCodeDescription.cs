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
    /// <summary>Tools a script can never call, whatever the agent holds (nesting and exclusive interactive UI).</summary>
    public static readonly string[] NeverCallable =
    [
        "run_code",
        "ask_user_question",
    ];

    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(1600);
        text.Append("Run a C# 15/.NET 11 top-level script in an isolated sandbox (`await`/`var`/`return`; last expression is the result; no direct file/network/process/reflection APIs — the `System.IO`/`Net`/`Diagnostics`/`Reflection`/`Xml`/`Data`/`Security`/`Microsoft.*` namespaces and `Environment`/`Console`/`Thread`/unsafe/`#r`/`#load` are blocked; LINQ, collections, `System.Text.Json`, `Regex`, `Uri`, `Path` string helpers, local types are available).\n")
            .Append("Prefer `run_code` for the work it fits: any question needing more than one tool answer — chains, loops, filters, parallel fan-outs, cross-file aggregates — is one script, and a tool in the Script catalog below carries its schema here rather than in a direct definition to save context (it stays callable directly by name too). Call a direct tool directly when a single call answers the whole question — a one-call script only adds compile overhead. `Tools.Names` is the authoritative runtime list for this agent. Full API/landmines/recipes: skill `codemode`; standalone programs: skill `csharp-file-apps`.\n\n")
            .Append("Async API (`await` required — `Tools.CallAsync` for built-ins, `Tools.CallExternalAsync` for MCP/plugin tools, `Tools.WhenAll` for batches):\n")
            .Append("- Built-in tools MUST use their request object: `Tools.CallAsync(new <PascalCase>Request(...))`. Request type = PascalCase(tool) + `Request`; constructor parameters = that tool's schema property names in schema order (`Tools.Describe(name)` is that schema; all signatures: skill `codemode`), required ones first with no default, optional ones after with theirs. Those parameters are camelCase and a request's properties are PascalCase, so `new GrepRequest(pattern: \"x\", path: \"src\")` and `new GrepRequest { Pattern = \"x\", Path = \"src\" }` both compile. C# types: `string`/`string?`, `int?`, `bool`/`bool?` (where unset differs from false), `IReadOnlyList<string>?`, `IReadOnlyDictionary<string, …>?` (`spec_edit`), nested request structs named after tool + field (`todo_write`: `TodoWriteGroupRequest` of `TodoWriteItemRequest`s; `spawn_agent`'s `review`: `SpawnReviewRequest`; full list: skill `codemode` Helper structs), `StringOrArray` for `string|string[]` (`copy`/`move`/`delete`/`spec_search` take `string`, `string[]`, or `List<string>`); e.g. `new ReadRequest(\"a.cs\", offset: 1, limit: 50)`, `new CopyRequest([\"a.txt\", \"b.txt\"], \"out/\")`. Whether a tool is callable is checked at call time, not when the script compiles.\n")
            .Append("- MCP server tools and plugin tools have no request object — call them by name with `Tools.CallExternalAsync(\"name\", new { arg = 1 })` (omit args for `{}`); argument names come from `Tools.Describe(name)` — never assume a casing. Never call a built-in this way: every built-in has a `<X>Request` for `Tools.CallAsync`.\n")
            .Append("- Both call verbs return `ValueTask<ToolResult>`; a tool failure is `IsSuccess == false` with `Error` set (only cancellation/budget throws): `(await Tools.CallAsync(...)).ValueOrThrow()` or `(await Tools.CallExternalAsync(...)).ValueOrThrow()`, or inspect `IsSuccess`/`Value`/`Error`.\n")
            .Append("- `await Tools.WhenAll(ValueTask<ToolResult>…)`: parallel batch of the `ValueTask<ToolResult>` values `Tools.CallAsync`/`Tools.CallExternalAsync` return, e.g. `await Tools.WhenAll(Tools.CallAsync(new ReadRequest(\"a.cs\")), Tools.CallAsync(new GrepRequest(\"x\")))`; returns `IReadOnlyList<ToolResult>` in input order, a failed item stays its own `ToolResult`.\n")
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
            .Append("Boundaries: a run that calls tools ends with a `[--- calls N total ... ---]` ledger, and a call that changed files carries a `[--- changed N files ---]` list; no nesting (`run_code`), interactive question (`ask_user_question`), MCP tool search, or extension authoring.\n");
        return text.ToString();
    }

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
}
