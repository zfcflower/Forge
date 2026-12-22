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
- **Direct** (offered as direct calls; also callable inside `run_code` for chains/batches, except the never-callable set below): the ordinary file and shell tools (`read`, `write`, `edit`, `patch`, `ls`, `find`, `grep`, `shell`), `web_fetch`, `web_search`, the harness tools, root conversation tools, `verify_specs`, `git_diff`, `git_commit`, `extension`, and `mcp_tool_search`. Which form of a tool is held depends on the session: `edit`/`write` normally, `patch` on GPT-5+ models (see "Built-in request reference"); `extension` and `mcp_tool_search` only where the agent holds them (`mcp_tool_search` only while a configured MCP cap keeps tools out of the tool list). Keep a single isolated call direct.
- **Script-only when `run_code` is active**: `copy`, `move`, `delete`, `repo_map`, the 5 code-intelligence tools (`file_outline`, `find_symbol`, `hover`, `goto_definition`, `find_references`), all spec tools (`spec_get`, `spec_graph`, `spec_search`, `spec_edit`, `spec_validate`), `git_status`, `git_log`, `git_fetch`, `git_branch`, `git_sync`, `models`, MCP tools, plugin tools, and review-comment tools.

## Layer choice

| Need | Use |
|---|---|
| Single isolated call to a direct tool (`read`, `write`, `edit`, `patch`, `shell`, `grep`, `find`, `ls`, `web_fetch`, `web_search`, `git_diff`) | The direct tool; a one-call script only adds a compile |
| `copy`, `move`, `delete`, `repo_map`, code-intelligence, spec tools, `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, `models`, review comments | `run_code` (script-only when `run_code` is active) |
| MCP or plugin tool | One-line `run_code` (`(await Tools.CallExternalAsync("name", new { … })).ValueOrThrow()`) — no direct form unless settings expose it |
| Dependent chain (search → read hits → edit → build) | One `run_code` script returning only what decides the next step |
| Fact computed across many files | One `run_code` script returning the compact answer with `path:line` |
| Standalone machine work (bulk rewrites, data transforms, Roslyn, external CLIs) | One-file C# app (skill `csharp-file-apps`) via `(await Tools.CallAsync(new ShellRequest("dotnet run --file <path>"))).ValueOrThrow()` |

Scripts have no direct filesystem, process, or network APIs — every effect goes through inner tool calls, each approval-checked identically to a direct call.

## Script surface

Callable: **only tools your agent holds AND on the script surface** — every tool your agent holds except the never-callable set below (harness tools, `run_code`, `mcp_tool_search`, `git_diff`, `git_commit`, `extension`); the direct-only tools stay callable inside a script for chains and batches. `Tools.Names` is authoritative — calling anything outside it returns `IsSuccess == false` (`Describe` on it throws).

Never callable inside `run_code` (always call directly if held):
- Harness tools: `run_code`, `session_read`, `session_search`, `ask_user_question`, `todo_list`, `todo_add`, `todo_update`, `todo_promote`, `todo_remove`, `todo_write`, `todo_plan_summary`, `skill`, `spawn_agent`, `subagent`, `message_session`, `cancel`
- `mcp_tool_search` (when held), `git_diff`, `git_commit`, and the `extension` tool (when held).

See `run_code`'s tool description for live limits. Quick notes:
- **Two call verbs — `Tools.CallAsync(new <PascalCase>Request(...))` for every built-in, `Tools.CallExternalAsync("name", new { ... })` for MCP and plugin tools** (the only tools without a request object). Both return `ValueTask<ToolResult>`; tool failures never throw — they come back as a `ToolResult` with `IsSuccess == false` and `Error` set (only cancellation / budget throws). **A `ToolResult` has exactly four members**: `IsSuccess` (bool), `Value` (the tool's text on success, null on failure), `Error` (the failure reason, non-null on failure), `ValueOrThrow()` (returns `Value`, or throws `ToolCallException` on failure) — read the text through `Value` or `ValueOrThrow()`, write `Value ?? fallback` when a default is wanted, and parse JSON text with `ParseJson<T>`.
- **Built-in tools — MUST use `Tools.CallAsync` with the request object** (strongly typed, compile-checked, validated locally, no hand-written JSON): `Tools.CallAsync(new <PascalCase>Request(...))`, never `CallExternalAsync` with `name` + anonymous object. The request type is `PascalCase(tool name) + "Request"` (`read` → `ReadRequest`, `spec_get` → `SpecGetRequest`, `patch` → `PatchRequest`), and its constructor parameters are that tool's schema property names in schema order — `Tools.Describe("read")` is the exact schema, and `## Built-in request reference` below lists every signature. Required parameters come first with no default, optional ones after with theirs: `new ReadRequest("a.cs", offset: 1, limit: 50)`. C# types: `string` / `string?`, `int?`, `bool` (`bool?` where "not given" differs from false, e.g. `grep`'s `caseSensitive`, `git_sync`'s `setUpstream`), `IReadOnlyList<string>?`, and `StringOrArray` for a `string|string[]` parameter (`copy`/`move`/`delete` take `string`, `string[]`, or `List<string>`). Every built-in has one — 34 request types (file/shell 11, `repo_map`, `web_fetch`/`web_search`, `git_status`/`git_log`/`git_fetch`/`git_branch`/`git_sync`, the 5 code-intelligence tools, the 5 spec tools, `models`, `verify_specs`, `contract_change`, `review_comments`, `review_comment_resolve`).
- **MCP and plugin tools — the only tools without a request object, called with `Tools.CallExternalAsync`**: `var schema = Tools.Describe("tool_name");` (**sync, no `await`**) inspects the schema and argument names — never assume a casing; `(await Tools.CallExternalAsync("name", new { arg = 1 })).ValueOrThrow()` calls it (omit args for `{}`); JSON results via `var dto = ParseJson<MyDto>(raw);` (**sync, no `await`**). Every built-in also refuses an argument its schema does not declare (`Unknown property 'x'; allowed properties: …`), so a misspelled optional parameter fails instead of silently taking its default.
- **Parallel batches**: `await Tools.WhenAll(calls)` where every call is a `ValueTask<ToolResult>` from `Tools.CallAsync` or `Tools.CallExternalAsync` — `var res = await Tools.WhenAll(paths.Select(p => Tools.CallAsync(new ReadRequest(p))));` returns `IReadOnlyList<ToolResult>` (`res.Count`, `res[i]` belongs to input `i`), and a failed item stays as its own `ToolResult` instead of dropping siblings (`ValueTask` works with `Tools.WhenAll`, never `Task.WhenAll` on tool calls). Start every call before awaiting the batch; `await` inside `foreach` is serial.
- **Sync members (plain values — never `await`, no `Async`/`Sync` suffix)**: `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)`, `T ParseJson<T>(s)` / `JsonElement ParseJson(s)`, `void Log(value)` / `void Log(ToolResult result)`, `ValueOrThrow`, `Cancellation.ThrowIfCancellationRequested()`.
- **Top-level types**: `record`, `class`, `struct`, `interface`, `enum`, and `delegate` declarations are supported at top level in scripts (lifted into the script entry type), alongside tuples and anonymous types.
- `Log(x)` appends one output block: a header fact naming it and then x. The header is `[--- log 3 · call #2: grep src ---]` when x is a `ToolResult` a numbered call returned (or the very string `r.Value` a numbered call returned — not a copy or concatenation) and `[--- log 3 · expression: hits.Count ---]` otherwise. Log the result (or a variable named after the call) when two similar results must stay apart. The body of a `ToolResult` is the tool's text on success and `Error: <reason>` on failure — never a structure dump. A logged sequence is read only up to a fixed item cap and the block then says `first N items · more not read` — `Log(huge)` never shows all of it, so log a count or `Take(n)`; the returned value is never cut this way. A script that returns nothing writes no `[--- result ---]` line at all — the logged blocks are the whole result.
- Any run that invokes tools ends with a `[--- calls N total · M failed ---]` ledger and one `#k name · outcome · subject — detail` line per call: the calls that did not succeed come first (`failed`/`denied`/`refused`), then the successful ones, up to 50 lines, and the header gives the numbers that did not succeed. A call cut off by the run ending is listed too - it may have half-run.

## Built-in request reference

Every built-in tool's request struct, in tool-name order: the constructor is the tool's schema property names in schema order, required
ones without a default. (A test keeps this table and the compiled structs in step — a new or renamed parameter fails until this table moves.)

It is the full set of compiled structs, not this session's toolset: `patch` and `edit`/`write` are model-alternative — a GPT-5-class
model holds only `patch`, every other model holds only `edit`/`write` — so check `Tools.Names`, or the available-here list in the
"not available to this agent" error, before writing one of those three.

| tool | request | constructor (schema order) |
|---|---|---|
| `copy` | `CopyRequest` | `StringOrArray from, string to, bool overwrite = false` |
| `delete` | `DeleteRequest` | `StringOrArray path, bool recursive = false, bool includeIgnored = false` |
| `edit` | `EditRequest` | `string path, string oldString, string newString, bool replaceAll = false` |
| `file_outline` | `FileOutlineRequest` | `string path` |
| `find` | `FindRequest` | `string? glob = null, string? path = null, int? depth = null, int? totalBytes = null, bool includeIgnored = false` |
| `find_references` | `FindReferencesRequest` | `string path, int line, string symbol, int? column = null` |
| `find_symbol` | `FindSymbolRequest` | `string query, string? language = null` |
| `git_branch` | `GitBranchRequest` | `string operation, string? name = null, string? startPoint = null, string? upstream = null, bool force = false` |
| `git_fetch` | `GitFetchRequest` | `string? remote = null` |
| `git_log` | `GitLogRequest` | `string? revision = null, IReadOnlyList<string>? paths = null, bool patch = false, int? limit = null` |
| `git_status` | `GitStatusRequest` | none |
| `git_sync` | `GitSyncRequest` | `string operation, string? onto = null, string? remote = null, bool? setUpstream = null, bool forceWithLease = false` |
| `goto_definition` | `GotoDefinitionRequest` | `string path, int line, string symbol, int? column = null` |
| `grep` | `GrepRequest` | `string pattern, string? path = null, string? glob = null, bool regex = false, bool? caseSensitive = null, int? context = null, int? limit = null, bool filesOnly = false, int? totalBytes = null, bool includeIgnored = false` |
| `hover` | `HoverRequest` | `string path, int line, string symbol, int? column = null` |
| `ls` | `LsRequest` | `string? path = null, int? totalBytes = null, bool includeIgnored = false` |
| `models` | `ModelsRequest` | `string? provider = null, string? model = null` |
| `move` | `MoveRequest` | `StringOrArray from, string to, bool overwrite = false` |
| `patch` | `PatchRequest` | `string patchText` |
| `read` | `ReadRequest` | `string path, int? offset = null, int? limit = null, int? column = null` |
| `repo_map` | `RepoMapRequest` | `string? path = null, int? depth = null` |
| `review_comment_resolve` | `ReviewCommentResolveRequest` | `int commentId, string verdict, string? note = null` |
| `review_comments` | `ReviewCommentsRequest` | `bool all = false` |
| `shell` | `ShellRequest` | `string command, int? timeoutSeconds = null, string? workdir = null, bool background = false` |
| `spec_edit` | `SpecEditRequest` | `string action, string? id = null, string? path = null, string? type = null, string? title = null, string? status = null, string? parent = null, IReadOnlyList<string>? dependsOn = null, IReadOnlyList<string>? references = null, IReadOnlyList<string>? implements = null, IReadOnlyList<string>? tags = null, IReadOnlyDictionary<string, string>? set = null, IReadOnlyList<string>? remove = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? addList = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? removeList = null` |
| `spec_get` | `SpecGetRequest` | `string? id = null, string? path = null, string? section = null` |
| `spec_graph` | `SpecGraphRequest` | `string id, string? direction = null, string? edge = null, int? depth = null` |
| `spec_search` | `SpecSearchRequest` | `StringOrArray? query = null, string? pattern = null, bool? regex = null, bool? ignoreCase = null, string? type = null, string? tag = null, string? parent = null, string? dependsOn = null, int? limit = null, int? offset = null` |
| `spec_validate` | `SpecValidateRequest` | none |
| `verify_specs` | `VerifySpecsRequest` | `string? action = null, IReadOnlyList<string>? rules = null, string? seed = null` |
| `web_fetch` | `WebFetchRequest` | `string url, int? maxBytes = null` |
| `web_search` | `WebSearchRequest` | `string query, int? limit = null` |
| `write` | `WriteRequest` | `string path, string content, bool append = false` |

## Landmines

- **`await` needs parentheses before `.ValueOrThrow()`**: write `(await Tools.CallAsync(...)).ValueOrThrow()` or split it (`var r = await Tools.CallAsync(...); r.ValueOrThrow();`); the same applies to `Tools.CallExternalAsync(...)`. `await Tools.CallAsync(...).ValueOrThrow()` does not compile, and `ValueOrThrow()` is sync — never `await` it alone. Same for `.Value`.
- **The call verbs are `Tools.CallAsync` (built-ins) and `Tools.CallExternalAsync` (MCP/plugin)** (`Tools.WhenAll` has no `Async` suffix, matching `Task.WhenAll`). Neither throws on tool failure — they return `IsSuccess == false` with `Error` (only cancellation/budget throws); call `.ValueOrThrow()` to throw `ToolCallException`. Sync `Tools.Describe` (unavailable/unknown name) and `ParseJson` (invalid JSON) throw `ToolCallException` directly.
- `read` returns the file's own text — no line numbers, no tool-written file-info line; a cut answer ends with a `[--- next: read {"path":"…","offset":N} ---]` fact and, when a line itself was cut, `line N truncated at col K` in the same fact.
- Whole-file `write` over an existing file requires a prior `read` (in this script or earlier); prefer `edit`.
- `.ValueOrThrow()` / `Describe(...)` throw `ToolCallException`, which ends the whole script (earlier `Log` blocks still arrive); for fault-tolerant batches await bare `Tools.WhenAll(...)` and inspect each `IsSuccess`.
- Non-trivial `shell` commands serialize per workspace (`Tools.WhenAll` queues them).
- Only pure `System.IO.Path` string helpers exist (`File`, `Directory`, `Path.GetFullPath` are blocked at compile time).
- A compile error shows the line the compiler saw and a `^` under its column, so a pattern that mixes quotes and backslashes needs no guessing: a JSON value is already decoded by the time the script sees it, so write the C# literal that matches the intended string (a raw string `"""…"""` for a pattern with both `"` and `\`).
- Long results (including `Log`) are saved to a retained file whose path the cut note names (read the rest from that file) — do not split one question into tiny scripts.

## Recipes

**Parallel by default (fault-tolerant batch)** — start every call, then await them as one batch with `Tools.CallAsync(new <Tool>Request(...))` (or `Tools.CallExternalAsync(...)` for MCP/plugin tools) + `Tools.WhenAll`; answer `i` belongs to input `i`, and one missing/failed item keeps all survivors (`await` inside `foreach` is one round trip per item):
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

**Discover & call an MCP/plugin tool (sync helpers have no `await`):**
```csharp
var names = Tools.Names.Where(n => n.StartsWith("github__", StringComparison.Ordinal)).ToArray();
var schema = Tools.Describe(names[0]);
var raw = (await Tools.CallExternalAsync(names[0], new { owner = "org", repo = "app" })).ValueOrThrow();
var data = ParseJson(raw);
return data.GetProperty("default_branch").GetString();
```

## Rules for usable results

1. **Always include `path:line`** next to every finding so callers can verify without re-reading.
2. **Return the minimal answer** and note omissions (`… N more not returned`).
3. **One script per question, not per file** — overlap independent calls with `Tools.CallAsync(new <Tool>Request(...))` / `Tools.CallExternalAsync(...)` + `Tools.WhenAll` (avoid `Task.WhenAll` on batches so one failure never discards siblings), and compute all metrics in one scan.
4. **Keep scripts simple** — any compile/runtime error aborts the whole script.
5. **Batch runtime probes** into one run; keep probe scratch under `.forge/context/_work/<session-id>/` and never leave probe files in the workspace.
