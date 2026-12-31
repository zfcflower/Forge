using System.Collections.Frozen;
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
    private static readonly FrozenSet<string> NeverCallable =
        ScriptToolBoundary.NeverCallable.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Callable tools of a live registry, ordinal-sorted by name. Every <see cref="RunCodeTool"/> is dropped by type before
    /// any <c>Definition</c> is read; tools named on the never-callable boundary (<c>run_code</c> included) are dropped
    /// afterwards by name.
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
            if (NeverCallable.Contains(definition.Name))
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
            if (!IsHeld(definition.Name, held))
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
    /// inner call: the caller holds the tool and it is not on the never-callable boundary. Fail closed when it holds
    /// nothing to compare with.
    /// </summary>
    public static bool IsHeld(string name, IToolRegistry? held) =>
        !NeverCallable.Contains(name) && held is not null && held.TryGet(name, out _);
}

/// <summary>
/// Builds <c>run_code</c>'s base description: the script surface and the enforced budgets. Tool schemas are not inlined; a
/// script reads the callable names and schemas through <c>Tools.Names</c> and <c>Tools.Describe</c>. The base text depends
/// only on the budgets, so it stays byte-identical while the tool set changes.
/// </summary>
public static class RunCodeDescription
{
    public static string Build(RunCodeProxyOptions options, CodeExecutionOptions execution)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(execution);
        var text = new StringBuilder(1600);
        text.Append("Run a C# 15/.NET 11 top-level script in an isolated sandbox (`await`/`var`/`return`; last expression is the result; no direct file/network/process/reflection/env/console/thread/unsafe/`#r`/`#load` APIs; LINQ, collections, `System.Text.Json`, `Regex`, `Uri`, `Path` string helpers, top-level types available).\n")
            .Append("Use for multi-call chains/loops/filters/parallel fan-outs/aggregates and Script catalog tools (callable directly by name too); call direct tools directly for single calls. `Tools.Names` is authoritative. Full API/landmines/recipes: skill `codemode` when `skill` is in your tools; otherwise `Tools.Describe(name)` plus compile-error `Correct structure:` hints cover the top-level requests. Standalone apps: skill `csharp-file-apps` when available.\n\n")
            .Append("Async API (`await` required — `Tools.CallAsync` for built-ins, `Tools.CallExternalAsync` for MCP/plugin tools, `Tools.WhenAll` for batches):\n")
            .Append("- Built-ins MUST use `Tools.CallAsync(new <PascalCase>Request(...))` (type = PascalCase(tool) + `Request`; ctor params = schema properties in order, required first, camelCase; properties are PascalCase — e.g. `new ReadRequest(\"a.cs\", offset: 1, limit: 50)` or `new GrepRequest { Pattern = \"x\" }`). Nested structs (`TodoWriteGroupRequest`/`TodoWriteItemRequest`, `SpawnReviewRequest`) and full signatures: skill `codemode`; `bool?` unset ≠ false, `IReadOnlyDictionary<string, …>?` (`spec_edit`), `StringOrArray` (`copy`/`move`/`delete`/`spec_search` accept `string`, `string[]`, or `List<string>`). Callability is checked at call time, not compile time.\n")
            .Append("- MCP/plugin tools (never built-ins): `Tools.CallExternalAsync(\"name\", new { arg = 1 })` (omit args for `{}`); check `Tools.Describe(name)` for arg names — never assume a casing.\n")
            .Append("- Both return `ValueTask<ToolResult>`; a failed call comes back as a result with `IsSuccess == false` and `Error` — the call itself throws only on cancellation/budget. `(await Tools.CallAsync(...)).ValueOrThrow()` / `(await Tools.CallExternalAsync(...)).ValueOrThrow()` returns the text or throws `ToolCallException` on failure, aborting the whole script; for fault-tolerant batches check `IsSuccess`/`Value`/`Error` on each item instead.\n")
            .Append("- `await Tools.WhenAll(ValueTask<ToolResult>…)`: parallel batch returning `IReadOnlyList<ToolResult>` in order (failed items stay `IsSuccess == false`), e.g. `await Tools.WhenAll(Tools.CallAsync(new ReadRequest(\"a.cs\")), Tools.CallAsync(new GrepRequest(\"x\")))`.\n")
            .Append("\nSync helpers (no `await`): `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)` (`ToolCallException` if unknown), `ParseJson<T>(s)`/`JsonElement ParseJson(s)`, `void Log(value)`/`Log(result)`, `Cancellation.ThrowIfCancellationRequested()`.\n")
            .Append("\nLimits: timeout ")
            .Append(Seconds(options.DefaultTimeout))
            .Append("s default / ")
            .Append(Seconds(options.MaxTimeout))
            .Append("s max (approval-card waits pause the timeout, up to ")
            .Append(Seconds(RunBudget.ApprovalWaitCap))
            .Append(" s per run); ")
            .Append(execution.MaxConcurrentToolCalls.ToString(CultureInfo.InvariantCulture))
            .Append(" concurrent calls; inner results cut at ")
            .Append(execution.MaxInnerResultBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" UTF-8 bytes (+ note); script output hard transport cap ")
            .Append(execution.MaxResultBytes.ToString(CultureInfo.InvariantCulture))
            .Append(" bytes (incl. note). Long scripts: pass `background: true` (returns immediately with a job id; the result arrives later as `<background-result>` — do not poll).\n")
            .Append("Tool-calling runs end with `[--- calls N total ... ---]` (and `[--- changed 1 file ---]` / `[--- changed N files ---]` when files change). Never callable: `")
            .Append(string.Join("`, `", ScriptToolBoundary.NeverCallable))
            .Append("`.\n");
        return text.ToString();
    }

    private static string Seconds(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
}
