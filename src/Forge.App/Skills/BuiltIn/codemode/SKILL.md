---
name: codemode
description: >-
  Use when one script replaces several round trips - chaining data-dependent tool calls (inventories, counts,
  groupings, fan-outs, edit-then-build) or calling script-only tools (`web_search`, `git_fetch`, MCP, and plugins) -
  so only the answer enters conversation context. A call whose own answer ends the step is offered directly (file/shell
  tools, `repo_map`, code-intelligence tools, `spec_*`, `web_fetch`, `git_status`, `git_log`): do not wrap one isolated
  call in a script. For standalone machine programs (bulk rewrites, data conversion, Roslyn refactors), use
  `csharp-file-apps`. Does not apply if `run_code` is not in your tools.
---

# CodeMode (`run_code`)

`run_code` runs one C# script in a separate process and returns its final value once. Use it for **control flow across dependent tool calls** (loops, branches, filtering, aggregation) and for **script-only tools** (`web_search`, `git_fetch`, MCP, and plugin tools).

Placement rule:
- **Always direct** (and also callable inside `run_code` for chains/batches): the 10 file and shell tools (`read`, `write`, `edit`, `ls`, `find`, `grep`, `copy`, `move`, `delete`, `shell`), `repo_map`, the 5 code-intelligence tools (`file_outline`, `find_symbol`, `hover`, `goto_definition`, `find_references`), the 3 spec tools (`spec_get`, `spec_graph`, `spec_validate`), `web_fetch`, `git_status`, and `git_log`. Keep a single isolated call direct.
- **Script-only when `run_code` is active**: `web_search`, `git_fetch`, MCP tools, and plugin tools (unless explicitly exposed direct in settings).

## Layer choice

| Need | Use |
|---|---|
| Single isolated call (file/shell, `repo_map`, code-intelligence, `spec_*`, `web_fetch`, `git_status`, `git_log`) | The direct tool; a one-call script only adds a compile |
| `web_search` or `git_fetch` | `run_code` (script-only when `run_code` is active) |
| MCP or plugin tool | One-line `run_code` (`await Tools.Call("name", new { … })`) — no direct form unless settings expose it |
| Dependent chain (search → read hits → edit → build) | One `run_code` script returning only what decides the next step |
| Fact computed across many files | One `run_code` script returning the compact answer with `path:line` |
| Standalone machine work (bulk rewrites, data transforms, Roslyn, external CLIs) | One-file C# app (skill `csharp-file-apps`) via `await Shell("dotnet run --file <path>")` |

Scripts have no direct filesystem, process, or network APIs — every effect goes through inner tool calls, each approval-checked identically to a direct call.

## Script surface

Callable: **only tools your agent holds AND on the script surface** (file/shell tools, `repo_map`, code-intelligence tools `file_outline`/`find_symbol`/`hover`/`goto_definition`/`find_references`, spec tools `spec_get`/`spec_graph`/`spec_validate`, web, read-only git except `git_diff`, MCP, and plugin tools). `Tools.List()` is authoritative — calling anything outside it throws (or returns `IsSuccess == false` on `Tools.Call(in request)` / `Tools.TryCall`).

Never callable inside `run_code` (always call directly if held):
- Harness tools: `run_code`, `read_artifact`, `read_session`, `search_session`, `ask_user`, `todo`, `set_title`, `skill`, `models`, `spawn_agent`, `subagent_steer`, `subagent_followup`, `subagent_stop`, `message_session`
- `mcp_tool_search`, `git_diff`, git write tools, the review-comment tools, and extension authoring tools.

See `run_code`'s tool description for live limits and the full helper / `*Request` list. Quick notes:
- **Default for built-ins (one-line helpers — matches direct tool schemas verbatim)**: `string hits = await Grep(pattern: "ITool", path: "src");` returns `Task<string>` — the tool's plain text directly as `string` (**no `.Content` property**; throws `ToolCallException` on error). Available for all 24 built-in tools (`Read`, `Edit`, `Write`, `Copy`, `Move`, `Delete`, `Ls`, `Find`, `Grep`, `Shell`, `RepoMap`, `WebFetch`, `WebSearch`, `GitStatus`, `GitLog`, `GitFetch`, `FileOutline`, `FindSymbol`, `Hover`, `GotoDefinition`, `FindReferences`, `SpecGet`, `SpecGraph`, `SpecValidate`). `Copy`/`Move`/`Delete` accept either a single `string` or `string[]`/`List<string>`. Parallelize with `await Task.WhenAll(...)` or `await Tools.WhenAll(...)` → `string[]`.
- **Dynamic / MCP / Plugin tools**: `Tools.Describe("tool_name")` (**sync, no `await`**) inspects schema/args; `await Tools.Call("name", new { ... })` returns `Task<string>` (throws on failure; `Call<T>` for JSON results only — never use `<T>` on plain-text built-ins); `await Tools.TryCall("name", new { ... })` returns non-throwing `ValueTask<ToolResult<string>>` (`TryCall<T>` for JSON); `Tools.Json<T>(text)` (**sync, no `await`**) parses JSON.
- **Fault-tolerant built-in batch (individual failure keeps survivors)**: `ValueTask<ToolResult<string>>` via `var res = await Tools.Call(new ReadRequest("a.cs", offset: 1, limit: 50));` checks parameter names/types at compile time, validates bounds locally with zero allocation, and returns `ToolResult<string>` (`IsSuccess`, `Value`, `Error`) without throwing. Use `await Tools.WhenAll(paths.Select(p => Tools.Call(new ReadRequest(p))))` → `ToolResult<string>[]` (`ValueTask` works with `Tools.WhenAll`, never `Task.WhenAll`).
- **Sync helpers (never `await`)**: `IReadOnlyList<string> Tools.List()`, `string Tools.Describe(name)`, `T? Tools.Json<T>(s)`, `void Log(x)`, `void Cancellation.ThrowIfCancellationRequested()`.
- **Top-level types**: `record`, `class`, `struct`, `interface`, `enum`, and `delegate` declarations are supported at top level in scripts (lifted into the script entry type), alongside tuples and anonymous types.
- `Log(x)` appends one output block: a header fact naming it and then x. The header is `[--- log 3 · call #2: grep src ---]` when x is a tool result (the call number is the one the ledger prints) and `[--- log 3 · expression: hits.Count ---]` otherwise. Log the call (or a variable named after it) when two similar results must stay apart. The body follows one rule for every type: a `ToolResult<string>` prints the tool's text, another `ToolResult<T>` prints `ok: <value>`, and a failure prints `Error: <reason>` — never a structure dump. A logged sequence is read only up to a fixed item cap and the block then says `first N items · more not read` — `Log(huge)` never shows all of it, so log a count or `Take(n)`; the returned value is never cut this way. A script that returns nothing writes no `[--- result ---]` line at all — the logged blocks are the whole result.
- Any run that invokes tools ends with a `[--- calls N total · M failed ---]` ledger and one `#k name · outcome · subject — detail` line per call: the calls that did not succeed come first (`failed`/`denied`/`refused`), then the successful ones, up to 50 lines, and the header gives the numbers that did not succeed. A call cut off by the run ending is listed too - it may have half-run.

## Landmines

- `Read` returns the file's own text — no line numbers, no tool-written file-info line; a cut answer ends with a `[--- next: read {"path":"…","offset":N} ---]` fact and, when a line itself was cut, `line N truncated at col K` in the same fact.
- Whole-file `Write` over an existing file requires a prior `Read` (in this script or earlier); prefer `Edit`.
- Failed/denied inner calls throw `ToolCallException` — catch it if the script should continue. A throw ends the script, but every block already logged still arrives, and `Task.WhenAll` waits for every task first: survivors stay readable through `IsCompletedSuccessfully`.
- Non-trivial `Shell` commands serialize per workspace (`Task.WhenAll` queues them).
- Only pure `System.IO.Path` string helpers exist (`File`, `Directory`, `Path.GetFullPath` are blocked at compile time).
- A compile error shows the line the compiler saw and a `^` under its column, so a pattern that mixes quotes and backslashes needs no guessing: a JSON value is already decoded by the time the script sees it, so write the C# literal that matches the intended string (a raw string `"""…"""` for a pattern with both `"` and `\`).
- Long results (including `Log`) spill whole to an artifact (`read_artifact` reads the rest) — do not split one question into tiny scripts.

## Recipes

**Fault-tolerant parallel batch** — `Tools.Call(in request)` + `Tools.WhenAll(...)` keep surviving results when some files fail or are missing:
```csharp
record Slice(string Path, int Lines);
var paths = new[] { "src/Forge.IO/SPEC.md", "src/Forge.Core/SPEC.md", "missing.md" };
var results = await Tools.WhenAll(paths.Select(p => Tools.Call(new ReadRequest(p))));
var ok = results
    .Select((r, i) => r.IsSuccess ? new Slice(paths[i], r.Value!.AsSpan().Count('\n')) : null)
    .Where(x => x is not null);
return ok;
```

**Parallel by default** — independent calls go out together; `await` inside a `foreach` is one round trip per item:
```csharp
// Start every call, then await them as one batch. Answer i belongs to input i.
var paths = new[] { "src/Forge.IO/SPEC.md", "src/Forge.Core/SPEC.md", "src/Forge.App/SPEC.md" };
var texts = await Task.WhenAll(paths.Select(p => Read(path: p)));
return string.Join('\n', texts.Select((t, i) => $"{paths[i]}: {t.AsSpan().Count('\n')} lines"));
```

**Inventory with `path:line`** — sort what has to be ordered, fan out only what is independent, parse spans not strings:
```csharp
var hits = await Grep(": ITool", path: "src", glob: "*.cs");
var at = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .Select(m => (Path: m.Groups[1].Value, Line: int.Parse(m.Groups[2].Value.AsSpan())))
    .DistinctBy(x => (x.Path, x.Line))
    .OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Line)
    .ToArray();
var slices = await Task.WhenAll(at.Select(x => Read(x.Path, offset: x.Line, limit: 60)));
return string.Join('\n', at.Select((x, i) =>
{
    var side = Regex.Match(slices[i], @"ToolSideEffect\.(\w+)");
    return $"{x.Path}:{x.Line} {(side.Success ? side.Groups[1].Value : "?")}";
}));
```

**Edit then verify:**
```csharp
await Edit("src/Retry.cs", "maxAttempts: 3", "maxAttempts: 5");
await Edit("tests/RetryTests.cs", "Assert.Equal(3, policy.MaxAttempts);", "Assert.Equal(5, policy.MaxAttempts);");
var build = await Shell("dotnet build src/Retry");
return build.Contains("0 Error", StringComparison.Ordinal) ? "built" : build;
```

**Computed-offset fan-out** — the offsets come from one call, the reads are independent, so they go out as one batch:
```csharp
var hits = await Grep("ApprovalRequest", path: "src", glob: "*.cs");
var per = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .GroupBy(m => m.Groups[1].Value)
    .Take(8)
    .Select(g => (Path: g.Key, Offset: Math.Max(1, int.Parse(g.First().Groups[2].Value.AsSpan()) - 4)))
    .ToArray();
var excerpts = await Task.WhenAll(per.Select(x => Read(x.Path, offset: x.Offset, limit: 20)));
return string.Join("\n---\n", excerpts);
```

## Rules for usable results

1. **Always include `path:line`** next to every finding so callers can verify without re-reading.
2. **Return the minimal answer** and note omissions (`… N more not returned`).
3. **One script per question, not per file** — overlap independent reads with `Task.WhenAll`, and compute all metrics in one scan.
4. **Keep scripts simple** — any compile/runtime error aborts the whole script.
5. **Batch runtime probes** into one run; keep probe scratch under `.forge/context/_work/<session-id>/` and never leave probe files in the workspace.
