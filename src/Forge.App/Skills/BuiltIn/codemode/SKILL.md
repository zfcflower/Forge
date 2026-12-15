---
name: codemode
description: >-
  Use when one `run_code` script replaces multi-step tool chains (loops, filtering, aggregates, fan-outs,
  edit-then-build) or calls script-only tools (`web_search`, `git_fetch`, MCP, plugins). Keep isolated direct calls
  direct; use `csharp-file-apps` for standalone programs. Requires `run_code`.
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

Callable: **only tools your agent holds AND on the script surface** (file/shell tools, `repo_map`, code-intelligence tools `file_outline`/`find_symbol`/`hover`/`goto_definition`/`find_references`, spec tools `spec_get`/`spec_graph`/`spec_validate`, web, read-only git except `git_diff`, MCP, and plugin tools). `Tools.Names` is authoritative — calling anything outside it throws (or returns `IsSuccess == false` on `Tools.Call(in request)` / `Tools.TryCall`).

Never callable inside `run_code` (always call directly if held):
- Harness tools: `run_code`, `read_artifact`, `read_session`, `search_session`, `ask_user`, `todo`, `set_title`, `skill`, `models`, `spawn_agent`, `subagent_steer`, `subagent_followup`, `subagent_stop`, `message_session`
- `mcp_tool_search`, `git_diff`, git write tools, the review-comment tools, and extension authoring tools.

See `run_code`'s tool description for live limits and the full helper / `*Request` list. Quick notes:
- **Default for single / fail-fast built-ins (one-line helpers — matches direct tool schemas verbatim)**: `string hits = await Grep(pattern: "ITool", path: "src");` returns `Task<string>` — the tool's plain text directly as `string` (**no `.Content` property**; throws `ToolCallException` on error). Available for all 24 built-in tools (`Read`, `Edit`, `Write`, `Copy`, `Move`, `Delete`, `Ls`, `Find`, `Grep`, `Shell`, `RepoMap`, `WebFetch`, `WebSearch`, `GitStatus`, `GitLog`, `GitFetch`, `FileOutline`, `FindSymbol`, `Hover`, `GotoDefinition`, `FindReferences`, `SpecGet`, `SpecGraph`, `SpecValidate`). `Copy`/`Move`/`Delete` accept either a single `string` or `string[]`/`List<string>`. For parallel batches prefer `Tools.Call(new <Tool>Request(...))` + `Tools.WhenAll` so one failure never drops surviving results (`Tools.WhenAll` also accepts `Task<string>` when fail-fast is intentional).
- **Dynamic / MCP / Plugin tools**: `var schema = Tools.Describe("tool_name");` (**sync, no `await`**) inspects schema/args; `await Tools.Call("name", new { ... })` returns `Task<string>` (throws on failure; `Call<T>` for JSON results only — never use `<T>` on plain-text built-ins); `await Tools.TryCall("name", new { ... })` returns non-throwing `ValueTask<ToolResult<string>>` (`TryCall<T>` for JSON); `var dto = ParseJson<MyDto>(text);` (**sync, no `await`**) parses JSON.
- **Default for parallel built-in batches (non-throwing, keeps survivors)**: `ValueTask<ToolResult<string>>` via `var res = await Tools.Call(new ReadRequest("a.cs", offset: 1, limit: 50));` checks parameter names/types at compile time, validates bounds locally with zero allocation, and returns `ToolResult<string>` (`IsSuccess`, `Value`, `Error`) without throwing. Fan out with `await Tools.WhenAll(paths.Select(p => Tools.Call(new ReadRequest(p))))` (or `Tools.WhenAll(Tools.Call(new ReadRequest(...)), Tools.Call(new GrepRequest(...)))`) → `ToolResult<string>[]` (`ValueTask` works with `Tools.WhenAll`, never `Task.WhenAll`).
- **Sync helpers (plain values — never `await`)**: `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)`, `T ParseJson<T>(s)` / `JsonElement ParseJson(s)`, `void Log(x)`, `void Cancellation.ThrowIfCancellationRequested()` — e.g. `var names = Tools.Names; var schema = Tools.Describe("name"); var obj = ParseJson<MyType>(raw); Log(obj);`.
- **Top-level types**: `record`, `class`, `struct`, `interface`, `enum`, and `delegate` declarations are supported at top level in scripts (lifted into the script entry type), alongside tuples and anonymous types.
- `Log(x)` appends one output block: a header fact naming it and then x. The header is `[--- log 3 · call #2: grep src ---]` when x is a tool result (the call number is the one the ledger prints) and `[--- log 3 · expression: hits.Count ---]` otherwise. Log the call (or a variable named after it) when two similar results must stay apart. The body follows one rule for every type: a `ToolResult<string>` prints the tool's text, another `ToolResult<T>` prints `ok: <value>`, and a failure prints `Error: <reason>` — never a structure dump. A logged sequence is read only up to a fixed item cap and the block then says `first N items · more not read` — `Log(huge)` never shows all of it, so log a count or `Take(n)`; the returned value is never cut this way. A script that returns nothing writes no `[--- result ---]` line at all — the logged blocks are the whole result.
- Any run that invokes tools ends with a `[--- calls N total · M failed ---]` ledger and one `#k name · outcome · subject — detail` line per call: the calls that did not succeed come first (`failed`/`denied`/`refused`), then the successful ones, up to 50 lines, and the header gives the numbers that did not succeed. A call cut off by the run ending is listed too - it may have half-run.

## Landmines

- `Read` returns the file's own text — no line numbers, no tool-written file-info line; a cut answer ends with a `[--- next: read {"path":"…","offset":N} ---]` fact and, when a line itself was cut, `line N truncated at col K` in the same fact.
- Whole-file `Write` over an existing file requires a prior `Read` (in this script or earlier); prefer `Edit`.
- Throwing helpers (`Read`, `Grep`, `Tools.Call(name, ...)`) throw `ToolCallException` on failure/denial and abort a `Task.WhenAll` batch, dropping sibling results unless caught individually; prefer `Tools.Call(new <Tool>Request(...))` or `Tools.TryCall(...)` with `Tools.WhenAll` for parallel batches (any blocks already passed to `Log` still arrive on throw).
- Non-trivial `Shell` commands serialize per workspace (`Tools.WhenAll` queues them).
- Only pure `System.IO.Path` string helpers exist (`File`, `Directory`, `Path.GetFullPath` are blocked at compile time).
- A compile error shows the line the compiler saw and a `^` under its column, so a pattern that mixes quotes and backslashes needs no guessing: a JSON value is already decoded by the time the script sees it, so write the C# literal that matches the intended string (a raw string `"""…"""` for a pattern with both `"` and `\`).
- Long results (including `Log`) spill whole to an artifact (`read_artifact` reads the rest) — do not split one question into tiny scripts.

## Recipes

**Parallel by default (fault-tolerant batch)** — start every call, then await as one batch with `Tools.Call(new <Tool>Request(...))` + `Tools.WhenAll`; answer `i` belongs to input `i`, and one missing/failed item keeps all survivors (`await` inside `foreach` is one round trip per item):
```csharp
var paths = new[] { "src/Forge.IO/SPEC.md", "src/Forge.Core/SPEC.md", "missing.md" };
var results = await Tools.WhenAll(paths.Select(p => Tools.Call(new ReadRequest(p))));
return string.Join('\n', results.Select((r, i) =>
    r.IsSuccess ? $"{paths[i]}: {r.Value!.AsSpan().Count('\n')} lines" : $"{paths[i]}: ERR {r.Error}"));
```

**Inventory with `path:line`** — sort what has to be ordered, fan out only what is independent, parse spans not strings:
```csharp
var hits = await Grep(": ITool", path: "src", glob: "*.cs");
var at = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .Select(m => (Path: m.Groups[1].Value, Line: int.Parse(m.Groups[2].Value.AsSpan())))
    .DistinctBy(x => (x.Path, x.Line))
    .OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Line)
    .ToArray();
var slices = await Tools.WhenAll(at.Select(x => Tools.Call(new ReadRequest(x.Path, offset: x.Line, limit: 60))));
return string.Join('\n', at.Select((x, i) =>
{
    if (!slices[i].IsSuccess) return $"{x.Path}:{x.Line} ERR: {slices[i].Error}";
    var side = Regex.Match(slices[i].Value!, @"ToolSideEffect\.(\w+)");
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
var excerpts = await Tools.WhenAll(per.Select(x => Tools.Call(new ReadRequest(x.Path, offset: x.Offset, limit: 20))));
return string.Join("\n---\n", excerpts.Select((r, i) =>
    r.IsSuccess ? $"{per[i].Path}:{per[i].Offset}\n{r.Value}" : $"{per[i].Path}:{per[i].Offset} ERR: {r.Error}"));
```

**Discover & call a dynamic/MCP/plugin tool (sync helpers have no `await`):**
```csharp
var names = Tools.Names.Where(n => n.StartsWith("github__", StringComparison.Ordinal)).ToArray();
var schema = Tools.Describe(names[0]);
var raw = await Tools.Call(names[0], new { owner = "org", repo = "app" });
var data = ParseJson(raw);
return data.GetProperty("default_branch").GetString();
```

## Rules for usable results

1. **Always include `path:line`** next to every finding so callers can verify without re-reading.
2. **Return the minimal answer** and note omissions (`… N more not returned`).
3. **One script per question, not per file** — overlap independent calls with `Tools.Call(new <Tool>Request(...))` + `Tools.WhenAll` (avoid `Task.WhenAll` on batches so one failure never discards siblings), and compute all metrics in one scan.
4. **Keep scripts simple** — any compile/runtime error aborts the whole script.
5. **Batch runtime probes** into one run; keep probe scratch under `.forge/context/_work/<session-id>/` and never leave probe files in the workspace.
