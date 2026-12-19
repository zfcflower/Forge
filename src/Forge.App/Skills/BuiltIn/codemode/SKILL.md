---
name: codemode
description: >-
  Use when one `run_code` script replaces multi-step tool chains (loops, filtering, aggregates, fan-outs,
  edit-then-build) or calls tools not offered directly (`copy`, `move`, `delete`, `spec_*`, `repo_map`, code-intelligence,
  `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, `models`, MCP, plugins). Keep single calls to direct tools direct;
  use `csharp-file-apps` for standalone programs. Requires `run_code`.
---

# CodeMode (`run_code`)

`run_code` runs one C# script in a separate process and returns its final value once. Use it for **control flow across dependent tool calls** (loops, branches, filtering, aggregation) and for **tools not offered directly** (`copy`, `move`, `delete`, `spec_*`, `repo_map`, code-intelligence, `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, `models`, MCP, plugins, review comments).

Placement rule (OpenCode's `codemode` default: every tool is in the script catalog unless it opts out as direct-only):
- **Direct** (also callable inside `run_code` for chains/batches): the ordinary file and shell tools (`read`, `write`, `edit`, `patch`, `ls`, `find`, `grep`, `shell`), `web_fetch`, `web_search`, the harness tools, root conversation tools, `git_diff`, `git_commit`, `extension`, and `mcp_tool_search`. Keep a single isolated call direct.
- **Script-only when `run_code` is active**: `copy`, `move`, `delete`, `repo_map`, the 5 code-intelligence tools (`file_outline`, `find_symbol`, `hover`, `goto_definition`, `find_references`), all spec tools (`spec_get`, `spec_graph`, `spec_search`, `spec_edit`, `spec_validate`), `git_status`, `git_log`, `git_fetch`, `git_branch`, `git_sync`, `models`, MCP tools, plugin tools, and review-comment tools. OpenCode's `full_codemode` flag additionally moves `read`/`write`/`edit`/`patch`/`shell`/`web_search` into the script catalog and hides `find`/`grep`/`web_fetch`.

## Layer choice

| Need | Use |
|---|---|
| Single isolated call to a direct tool (`read`, `write`, `edit`, `patch`, `shell`, `grep`, `find`, `ls`, `web_fetch`, `web_search`, `git_diff`) | The direct tool; a one-call script only adds a compile |
| `copy`, `move`, `delete`, `repo_map`, code-intelligence, spec tools, `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, `models`, review comments | `run_code` (script-only when `run_code` is active) |
| MCP or plugin tool | One-line `run_code` (`(await Tools.CallAsync("name", new { … })).ValueOrThrow()`) — no direct form unless settings expose it |
| Dependent chain (search → read hits → edit → build) | One `run_code` script returning only what decides the next step |
| Fact computed across many files | One `run_code` script returning the compact answer with `path:line` |
| Standalone machine work (bulk rewrites, data transforms, Roslyn, external CLIs) | One-file C# app (skill `csharp-file-apps`) via `(await Tools.CallAsync(new ShellRequest("dotnet run --file <path>"))).ValueOrThrow()` |

Scripts have no direct filesystem, process, or network APIs — every effect goes through inner tool calls, each approval-checked identically to a direct call.

## Script surface

Callable: **only tools your agent holds AND on the script surface** (every workspace tool except the never-callable set below: file/shell writers and direct tools for chains, `repo_map`, code-intelligence, spec tools, web, git reads and branch/sync/fetch except `git_diff`/`git_commit`, `models`, review comments, MCP, and plugin tools). `Tools.Names` is authoritative — calling anything outside it returns `IsSuccess == false` (`Describe` on it throws).

Never callable inside `run_code` (always call directly if held):
- Harness tools: `run_code`, `read_artifact`, `session_read`, `session_search`, `ask_user`, `todo`, `set_title`, `skill`, `spawn_agent`, `subagent`, `message_session`, `wait`, `cancel`
- `mcp_tool_search`, `git_diff`, `git_commit`, and the `extension` tool.

See `run_code`'s tool description for live limits. Quick notes:
- **One call verb — `Tools.CallAsync`** (two overloads: a typed request, or `name` + args object). It returns `ValueTask<ToolResult>`; tool failures never throw — they come back as a `ToolResult` with `IsSuccess == false` and `Error` set (only cancellation / budget throws). **A `ToolResult` has exactly four members**: `IsSuccess` (bool), `Value` (the tool's text on success, null on failure), `Error` (the failure reason, non-null on failure), `ValueOrThrow()` (returns `Value`, or throws `ToolCallException` on failure) — read the text through `Value` or `ValueOrThrow()`, write `Value ?? fallback` when a default is wanted, and parse JSON text with `ParseJson<T>`.
- **Built-in tools (27) — strongly typed, compile-checked, validated locally, no hand-written JSON**: `Tools.CallAsync(new <PascalCase>Request(...))`. The request type is `PascalCase(tool name) + "Request"` (`read` → `ReadRequest`, `spec_get` → `SpecGetRequest`, `patch` → `PatchRequest`), and its constructor parameters are that tool's schema property names in schema order — `Tools.Describe("read")` is the exact schema; e.g. `new ReadRequest("a.cs", offset: 1, limit: 50)`. `CopyRequest`/`MoveRequest`/`DeleteRequest` take `string` or `string[]`/`List<string>` for the paths. Requests exist for all 27 built-ins (file/shell 11, `repo_map`, `web_fetch`/`web_search`, `git_status`/`git_log`/`git_fetch`, the 5 code-intelligence tools, `spec_get`/`spec_graph`/`spec_search`/`spec_edit`/`spec_validate`).
- **Dynamic / MCP / Plugin tools**: `var schema = Tools.Describe("tool_name");` (**sync, no `await`**) inspects the schema/args; `(await Tools.CallAsync("name", new { ... })).ValueOrThrow()` calls it (omit args for `{}`); JSON results via `var dto = ParseJson<MyDto>(raw);` (**sync, no `await`**).
- **Parallel batches**: `await Tools.WhenAll(calls)` where every call is a `ValueTask<ToolResult>` from `Tools.CallAsync` (typed or dynamic) — `var res = await Tools.WhenAll(paths.Select(p => Tools.CallAsync(new ReadRequest(p))));` returns `ToolResult[]`, `res[i]` belongs to input `i`, and a failed item stays as its own `ToolResult` instead of dropping siblings (`ValueTask` works with `Tools.WhenAll`, never `Task.WhenAll` on tool calls). Start every call before awaiting the batch; `await` inside `foreach` is serial.
- **Sync members (plain values — never `await`, no `Async`/`Sync` suffix)**: `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)`, `T ParseJson<T>(s)` / `JsonElement ParseJson(s)`, `void Log(value)` / `void Log(ToolResult result)`, `ValueOrThrow`, `Cancellation.ThrowIfCancellationRequested()`.
- **Top-level types**: `record`, `class`, `struct`, `interface`, `enum`, and `delegate` declarations are supported at top level in scripts (lifted into the script entry type), alongside tuples and anonymous types.
- `Log(x)` appends one output block: a header fact naming it and then x. The header is `[--- log 3 · call #2: grep src ---]` when x is a `ToolResult` a numbered call returned (or the very string `r.Value` a numbered call returned — not a copy or concatenation) and `[--- log 3 · expression: hits.Count ---]` otherwise. Log the result (or a variable named after the call) when two similar results must stay apart. The body of a `ToolResult` is the tool's text on success and `Error: <reason>` on failure — never a structure dump. A logged sequence is read only up to a fixed item cap and the block then says `first N items · more not read` — `Log(huge)` never shows all of it, so log a count or `Take(n)`; the returned value is never cut this way. A script that returns nothing writes no `[--- result ---]` line at all — the logged blocks are the whole result.
- Any run that invokes tools ends with a `[--- calls N total · M failed ---]` ledger and one `#k name · outcome · subject — detail` line per call: the calls that did not succeed come first (`failed`/`denied`/`refused`), then the successful ones, up to 50 lines, and the header gives the numbers that did not succeed. A call cut off by the run ending is listed too - it may have half-run.

## Landmines

- **`await` needs parentheses before `.ValueOrThrow()`**: write `(await Tools.CallAsync(...)).ValueOrThrow()` or split it (`var r = await Tools.CallAsync(...); r.ValueOrThrow();`). `await Tools.CallAsync(...).ValueOrThrow()` does not compile, and `ValueOrThrow()` is sync — never `await` it alone. Same for `(await Tools.CallAsync(...)).Value`.
- **The only call verb is `Tools.CallAsync`** (`Tools.WhenAll` has no `Async` suffix, matching `Task.WhenAll`). `Tools.CallAsync` never throws on tool failure — it returns `IsSuccess == false` with `Error` (only cancellation/budget throws); call `.ValueOrThrow()` to throw `ToolCallException`. Sync `Tools.Describe` (unavailable/unknown name) and `ParseJson` (invalid JSON) throw `ToolCallException` directly.
- `read` returns the file's own text — no line numbers, no tool-written file-info line; a cut answer ends with a `[--- next: read {"path":"…","offset":N} ---]` fact and, when a line itself was cut, `line N truncated at col K` in the same fact.
- Whole-file `write` over an existing file requires a prior `read` (in this script or earlier); prefer `edit`.
- `.ValueOrThrow()` / `Describe(...)` throw `ToolCallException`, which ends the whole script (earlier `Log` blocks still arrive); for fault-tolerant batches await bare `Tools.WhenAll(...)` and inspect each `IsSuccess`.
- Non-trivial `shell` commands serialize per workspace (`Tools.WhenAll` queues them).
- Only pure `System.IO.Path` string helpers exist (`File`, `Directory`, `Path.GetFullPath` are blocked at compile time).
- A compile error shows the line the compiler saw and a `^` under its column, so a pattern that mixes quotes and backslashes needs no guessing: a JSON value is already decoded by the time the script sees it, so write the C# literal that matches the intended string (a raw string `"""…"""` for a pattern with both `"` and `\`).
- Long results (including `Log`) spill whole to an artifact (`read_artifact` reads the rest) — do not split one question into tiny scripts.

## Recipes

**Parallel by default (fault-tolerant batch)** — start every call, then await them as one batch with `Tools.CallAsync(new <Tool>Request(...))` + `Tools.WhenAll`; answer `i` belongs to input `i`, and one missing/failed item keeps all survivors (`await` inside `foreach` is one round trip per item):
```csharp
var paths = new[] { "src/Forge.IO/SPEC.md", "src/Forge.Core/SPEC.md", "missing.md" };
var results = await Tools.WhenAll(paths.Select(p => Tools.CallAsync(new ReadRequest(p))));
return string.Join('\n', results.Select((r, i) =>
    r.IsSuccess ? $"{paths[i]}: {r.Value!.AsSpan().Count('\n')} lines" : $"{paths[i]}: ERR {r.Error}"));
```

**Inventory with `path:line`** — sort what has to be ordered, fan out only what is independent, parse spans not strings:
```csharp
var hits = (await Tools.CallAsync(new GrepRequest(pattern: ": ITool", path: "src", glob: "*.cs"))).ValueOrThrow();
var at = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .Select(m => (Path: m.Groups[1].Value, Line: int.Parse(m.Groups[2].Value.AsSpan())))
    .DistinctBy(x => (x.Path, x.Line))
    .OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Line)
    .ToArray();
var slices = await Tools.WhenAll(at.Select(x => Tools.CallAsync(new ReadRequest(x.Path, offset: x.Line, limit: 60))));
return string.Join('\n', at.Select((x, i) =>
{
    if (!slices[i].IsSuccess) return $"{x.Path}:{x.Line} ERR: {slices[i].Error}";
    var side = Regex.Match(slices[i].Value!, @"ToolSideEffect\.(\w+)");
    return $"{x.Path}:{x.Line} {(side.Success ? side.Groups[1].Value : "?")}";
}));
```

**Edit then verify:**
```csharp
(await Tools.CallAsync(new EditRequest("src/Retry.cs", "maxAttempts: 3", "maxAttempts: 5"))).ValueOrThrow();
(await Tools.CallAsync(new EditRequest("tests/RetryTests.cs", "Assert.Equal(3, policy.MaxAttempts);", "Assert.Equal(5, policy.MaxAttempts);"))).ValueOrThrow();
var build = (await Tools.CallAsync(new ShellRequest("dotnet build src/Retry"))).ValueOrThrow();
return build.Contains("0 Error", StringComparison.Ordinal) ? "built" : build;
```

**Computed-offset fan-out** — the offsets come from one call, the reads are independent, so they go out as one batch:
```csharp
var hits = (await Tools.CallAsync(new GrepRequest(pattern: "ApprovalRequest", path: "src", glob: "*.cs"))).ValueOrThrow();
var per = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .GroupBy(m => m.Groups[1].Value)
    .Take(8)
    .Select(g => (Path: g.Key, Offset: Math.Max(1, int.Parse(g.First().Groups[2].Value.AsSpan()) - 4)))
    .ToArray();
var excerpts = await Tools.WhenAll(per.Select(x => Tools.CallAsync(new ReadRequest(x.Path, offset: x.Offset, limit: 20))));
return string.Join("\n---\n", excerpts.Select((r, i) =>
    r.IsSuccess ? $"{per[i].Path}:{per[i].Offset}\n{r.Value}" : $"{per[i].Path}:{per[i].Offset} ERR {r.Error}"));
```

**Discover & call a dynamic/MCP/plugin tool (sync helpers have no `await`):**
```csharp
var names = Tools.Names.Where(n => n.StartsWith("github__", StringComparison.Ordinal)).ToArray();
var schema = Tools.Describe(names[0]);
var raw = (await Tools.CallAsync(names[0], new { owner = "org", repo = "app" })).ValueOrThrow();
var data = ParseJson(raw);
return data.GetProperty("default_branch").GetString();
```

## Rules for usable results

1. **Always include `path:line`** next to every finding so callers can verify without re-reading.
2. **Return the minimal answer** and note omissions (`… N more not returned`).
3. **One script per question, not per file** — overlap independent calls with `Tools.CallAsync(new <Tool>Request(...))` + `Tools.WhenAll` (avoid `Task.WhenAll` on batches so one failure never discards siblings), and compute all metrics in one scan.
4. **Keep scripts simple** — any compile/runtime error aborts the whole script.
5. **Batch runtime probes** into one run; keep probe scratch under `.forge/context/_work/<session-id>/` and never leave probe files in the workspace.
