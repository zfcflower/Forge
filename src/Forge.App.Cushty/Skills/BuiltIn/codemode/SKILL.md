---
name: codemode
description: >-
  Use `run_code` for the scenarios it fits: one C# script over any tool you hold replaces
  multi-step chains (loops, filtering, aggregation, parallel fan-out, edit-then-build), and the
  Script-catalog tools (`copy`, `move`, `delete`,
  `spec_get`/`spec_graph`/`spec_search`/`spec_edit`/`spec_validate`/`verify_specs`,
  `todo_add`/`todo_promote`/`todo_remove`, `git_fetch`/`git_branch`/`git_sync`, `models`,
  `mcp_resource`, MCP, plugins) carry their schema only there. A single call that answers the
  question goes to the direct tool. Standalone programs: `csharp-file-apps`. Requires `run_code`.
---

# CodeMode (`run_code`)

`run_code` executes one C# script in an isolated process and returns its final value once. Scripts have **no direct filesystem, process, or network APIs** — all effects go through inner tool calls, each approval-checked identically to a direct call.

## When to use `run_code`

| Need | Use |
|---|---|
| Any **Script-catalog** tool (below) | `run_code` — its schema lives in the catalog rather than in a direct definition (a direct call by name still resolves) |
| Anything needing more than one tool answer (a chain such as search → read hits → edit → build, a loop, a filter, a parallel fan-out, a cross-file aggregate) | Prefer `run_code`: one script returning only the compact result |
| One isolated call to a direct tool (`read`, `write`, `edit`, `patch`, `shell`, `grep`, `find`, `ls`, `repo_map`, `git_status`, `git_log`, `git_diff`, `git_commit`, `web_fetch`, `web_search`, `todo_list`, `review_comments`, `review_comment_resolve`, `file_symbols`, `find_symbol`, `find_references`) that answers the question by itself | The direct tool (a one-call script only adds compile overhead) |
| Standalone heavy work (bulk rewrites, data transforms, Roslyn, external CLIs) | One-file C# app (`csharp-file-apps`) via `shell` (`dotnet run --file <path>`) |

## Tool availability

A tool is callable inside `run_code` **only if your agent holds it AND it is on the script surface**. `Tools.Names` is the authoritative runtime list for the current session.

- **Direct & scriptable** (call directly for a single call; call in `run_code` for chains/batches — your choice): `read`, `write`/`edit` (standard models) or `patch` (GPT-5-class models), `ls`, `find`, `grep`, `shell`, `repo_map`, `git_status`, `git_log`, `git_diff`, `git_commit`, `web_fetch`, `web_search`, `todo_list`, `todo_update`, `todo_write`, `todo_plan_summary`, `review_comments`, `review_comment_resolve`, `session_read`, `session_search`, `skill`, `spawn_agent`, `subagent`, `message_session`, `cancel`, and code-intelligence (`file_symbols`, `find_symbol`, `find_references`).
- **Script-catalog** (schema listed in `run_code`'s Script catalog instead of a direct definition; prefer `run_code`, and a direct call by name still resolves): `copy`, `move`, `delete`, `spec_get`, `spec_graph`, `spec_search`, `spec_edit`, `spec_validate`, `verify_specs`, `todo_add`, `todo_promote`, `todo_remove`, `git_fetch`, `git_branch`, `git_sync`, `models`, `mcp_resource`, MCP tools, and plugin tools.
- **Not callable inside `run_code`** (technical/security boundaries only): `run_code`, `ask_user_question`, `mcp_tool_search`, and `extension`.

## Script API

- **Built-in tools — MUST use typed request structs**:
  `ValueTask<ToolResult> Tools.CallAsync(new <PascalCase>Request(...))`
  Never call built-in tools via `CallExternalAsync`. Request names are `PascalCase(tool_name) + "Request"` (`spec_get` → `SpecGetRequest`); constructor parameters follow schema order (required first, optional with defaults after). Constructor parameters are camelCase and request properties are PascalCase, so both `new GrepRequest(pattern: "x")` and `new GrepRequest { Pattern = "x" }` compile. A schema property the tool does not define fails rather than defaulting. Supported parameter types include `string`/`string?`, `int?`, `bool`/`bool?`, `IReadOnlyList<string>?`, and `StringOrArray` (`string`, `string[]`, or `List<string>`).
- **MCP & plugin tools — use dynamic calls**:
  `ValueTask<ToolResult> Tools.CallExternalAsync("name", new { arg = 1 })` (omit the second arg for `{}`). Always inspect `Tools.Describe("name")` before assuming argument names or casing.
- **`ToolResult` has 4 members**:
  `IsSuccess` (`bool`), `Value` (`string?`, null on failure), `Error` (`string?`, non-null on failure), and `ValueOrThrow()` (returns `Value` or throws `ToolCallException`). Tool failures **never throw** from `CallAsync`/`CallExternalAsync` (only cancellation or budget limits throw).
- **Parallel batches**:
  `await Tools.WhenAll(calls)` (no `Async` suffix) takes `ValueTask<ToolResult>` calls and returns `IReadOnlyList<ToolResult>` aligned 1:1 with the inputs. A failed item stays `IsSuccess == false` without aborting siblings. Start all calls before awaiting; never use `Task.WhenAll` on tool calls and never `await` inside `foreach` for independent calls.
- **Sync members (NEVER `await`)**:
  `IReadOnlyList<string> Tools.Names`, `string Tools.Describe(name)` (throws `ToolCallException` if unknown/unavailable), `T ParseJson<T>(s)` / `JsonElement ParseJson(s)` (throws `ToolCallException` on invalid JSON), `void Log(value)` / `void Log(ToolResult)`, `r.ValueOrThrow()`, `Cancellation.ThrowIfCancellationRequested()`.
- **Top-level types**: `record`, `class`, `struct`, `interface`, `enum`, and `delegate` declarations are allowed at top level, alongside tuples and anonymous types.

## Landmines

- **Argument errors print the structure**: a rejected argument answers with the request type and a `Correct structure: GrepRequest(…)` line (left out for a request with no parameters) — copy that signature, and the `did you mean` in the sentence names the parameter actually meant. A `new <Tool>Request(…)` the compiler rejects (wrong positional type, unknown named parameter, wrong argument count, missing required parameter) gets the same `Correct structure:` line appended to the compile error, left out the same way for a request with no parameters.
- **Parenthesize `await` before `.ValueOrThrow()` or `.Value`**: write `(await Tools.CallAsync(...)).ValueOrThrow()`, never `await Tools.CallAsync(...).ValueOrThrow()` (compile error). Same for `CallExternalAsync`.
- **Exception scope**: `.ValueOrThrow()` and `Tools.Describe()` throw `ToolCallException`, aborting the entire script (prior `Log` output still returns). For fault-tolerant batches, await `Tools.WhenAll(...)` and check each `r.IsSuccess`.
- **No direct host APIs**: `System.IO`/`Net`/`Diagnostics`/`Reflection`/`Xml`/`Data`/`Security`/`Microsoft.*` namespaces and `Environment`/`Console`/`Thread`/`unsafe`/`#r`/`#load` are blocked at compile time; only pure `System.IO.Path` string helpers are available.
- **`read` and `write` semantics**: `read` returns raw file text (no line numbers); truncated output ends with `[--- next: read {"path":"…","offset":N} ---]`. Overwriting an existing file with `write` requires a prior `read`; prefer `edit` (or `patch`).
- **Backgrounding is `run_code`'s own parameter**: pass `background: true` to `run_code` for a long script; an inner `ShellRequest(..., background: true)` fails (`Background shell jobs are not available in this context`).
- **`shell` serialization**: non-trivial `shell` calls serialize per workspace even inside `Tools.WhenAll`, and a backgrounded one holds that place until it finishes — start no second build or test in the same workspace meanwhile.
- **`Log` and large outputs**: `Log(result)` logs clean text (or `Error: ...`), but logging a collection truncates at a fixed item cap (`first N items · more not read`) — log counts or `.Take(n)`, or return the value directly (return values are not item-capped). Void scripts return their logged blocks. Oversized outputs spill to a retained file whose path appears in the truncation note — read from that file instead of splitting into tiny scripts.
- **String escaping**: scripts receive already-decoded text; use C# raw string literals `"""…"""` for patterns mixing `"` and `\`.

## Built-in request reference

Full set of compiled request structs (in tool-name order; constructor args match schema order, required parameters have no default). Because `patch` and `edit`/`write` are model-alternative (`patch` on GPT-5-class models; `edit`/`write` on others), check `Tools.Names` before using one of those three.

| tool | request | constructor (schema order) |
|---|---|---|
| `cancel` | `CancelRequest` | `IReadOnlyList<string> ids` |
| `copy` | `CopyRequest` | `StringOrArray from, string to, bool overwrite = false` |
| `delete` | `DeleteRequest` | `StringOrArray path, bool recursive = false, bool includeIgnored = false` |
| `edit` | `EditRequest` | `string path, string oldString, string newString, bool replaceAll = false` |
| `file_symbols` | `FileSymbolsRequest` | `string path` |
| `find` | `FindRequest` | `string? glob = null, string? path = null, int? depth = null, int? totalBytes = null, bool includeIgnored = false` |
| `find_references` | `FindReferencesRequest` | `string path, int line, string? symbol = null, int? column = null` |
| `find_symbol` | `FindSymbolRequest` | `string query, string? language = null` |
| `git_branch` | `GitBranchRequest` | `string operation, string? name = null, string? startPoint = null, string? upstream = null, bool force = false` |
| `git_commit` | `GitCommitRequest` | `string subject, string? body = null` |
| `git_diff` | `GitDiffRequest` | `string? @base = null, string? to = null, string? commit = null, bool uncommitted = false, IReadOnlyList<string>? paths = null, bool statOnly = false` |
| `git_fetch` | `GitFetchRequest` | `string? remote = null` |
| `git_log` | `GitLogRequest` | `string? revision = null, IReadOnlyList<string>? paths = null, bool patch = false, int? limit = null` |
| `git_status` | `GitStatusRequest` | none |
| `git_sync` | `GitSyncRequest` | `string operation, string? onto = null, string? remote = null, bool? setUpstream = null, bool forceWithLease = false, string? tag = null` |
| `grep` | `GrepRequest` | `string pattern, string? path = null, string? glob = null, bool regex = false, bool? caseSensitive = null, int? context = null, int? limit = null, bool filesOnly = false, int? totalBytes = null, bool includeIgnored = false` |
| `ls` | `LsRequest` | `string? path = null, int? totalBytes = null, bool includeIgnored = false` |
| `mcp_resource` | `McpResourceRequest` | `string action, string? server = null, string? uri = null` |
| `message_session` | `MessageSessionRequest` | `string target, string message` |
| `models` | `ModelsRequest` | `string? provider = null, string? model = null` |
| `move` | `MoveRequest` | `StringOrArray from, string to, bool overwrite = false` |
| `patch` | `PatchRequest` | `string patchText` |
| `read` | `ReadRequest` | `string path, int? offset = null, int? limit = null, int? column = null` |
| `repo_map` | `RepoMapRequest` | `string? path = null, int? depth = null` |
| `review_comment_resolve` | `ReviewCommentResolveRequest` | `int commentId, string verdict, string? note = null` |
| `review_comments` | `ReviewCommentsRequest` | `bool all = false` |
| `session_read` | `SessionReadRequest` | `string? sessionID = null, string? messageID = null, string? direction = null, int? limit = null, bool full = false` |
| `session_search` | `SessionSearchRequest` | `string? query = null, string? scope = null, string? sessionID = null, string? directory = null, bool? subagents = null, int? limit = null, int? offset = null` |
| `shell` | `ShellRequest` | `string command, int? timeoutSeconds = null, string? workdir = null, bool background = false` |
| `skill` | `SkillRequest` | `string name` |
| `spawn_agent` | `SpawnAgentRequest` | `string kind, string task, string? resumeId = null, bool fresh = false, string? model = null, string? provider = null, string? thinking = null, SpawnReviewRequest? review = null` |
| `spec_edit` | `SpecEditRequest` | `string action, string? id = null, string? path = null, string? type = null, string? title = null, string? status = null, string? parent = null, IReadOnlyList<string>? dependsOn = null, IReadOnlyList<string>? references = null, IReadOnlyList<string>? implements = null, IReadOnlyList<string>? tags = null, IReadOnlyDictionary<string, string>? set = null, IReadOnlyList<string>? remove = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? addList = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? removeList = null` |
| `spec_get` | `SpecGetRequest` | `string? id = null, string? path = null, string? section = null` |
| `spec_graph` | `SpecGraphRequest` | `string id, string? direction = null, string? edge = null, int? depth = null` |
| `spec_search` | `SpecSearchRequest` | `StringOrArray? query = null, string? pattern = null, bool? regex = null, bool? ignoreCase = null, string? type = null, string? tag = null, string? parent = null, string? dependsOn = null, int? limit = null, int? offset = null` |
| `spec_validate` | `SpecValidateRequest` | none |
| `subagent` | `SubagentRequest` | `string action, string? agentId = null, string? instruction = null, string? reason = null` |
| `todo_add` | `TodoAddRequest` | `string title, string? group = null, string? after = null, string? note = null` |
| `todo_list` | `TodoListRequest` | `string? status = null, int? offset = null` |
| `todo_plan_summary` | `TodoPlanSummaryRequest` | `string summary` |
| `todo_promote` | `TodoPromoteRequest` | `string id, string? title = null` |
| `todo_remove` | `TodoRemoveRequest` | `string id` |
| `todo_update` | `TodoUpdateRequest` | `string id, string? status = null, string? title = null, string? note = null, string? summary = null, string? verification = null, string? commitSubject = null` |
| `todo_write` | `TodoWriteRequest` | `IReadOnlyList<TodoWriteGroupRequest> groups` |
| `verify_specs` | `VerifySpecsRequest` | `string? action = null, IReadOnlyList<string>? rules = null, string? seed = null` |
| `web_fetch` | `WebFetchRequest` | `string url, int? maxBytes = null` |
| `web_search` | `WebSearchRequest` | `string query, int? limit = null` |
| `write` | `WriteRequest` | `string path, string content, bool append = false` |

Helper structs: `TodoWriteGroupRequest(string title, IReadOnlyList<TodoWriteItemRequest> todos)`, `TodoWriteItemRequest(string title, string? status = null, string? note = null)`, `SpawnReviewRequest(string? @base = null, string? to = null, string? commit = null, bool uncommitted = false, IReadOnlyList<string>? steps = null, IReadOnlyList<string>? paths = null, string? focus = null, string? stepId = null)` (in C#, write `@base` when naming the `base` parameter).

## Recipes

**Search + parallel fault-tolerant fan-out (`path:line`):**
```csharp
var hits = (await Tools.CallAsync(new GrepRequest(pattern: ": ITool", path: "src", glob: "*.cs"))).ValueOrThrow();
var targets = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .Select(m => (Path: m.Groups[1].Value, Line: int.Parse(m.Groups[2].Value.AsSpan())))
    .DistinctBy(x => (x.Path, x.Line))
    .OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Line)
    .ToArray();

var reads = await Tools.WhenAll(targets.Select(x => Tools.CallAsync(new ReadRequest(x.Path, offset: x.Line, limit: 40))));
return string.Join('\n', targets.Select((x, i) =>
{
    if (!reads[i].IsSuccess) return $"{x.Path}:{x.Line} ERR: {reads[i].Error}";
    var m = Regex.Match(reads[i].Value!, @"ToolSideEffect\.(\w+)");
    return $"{x.Path}:{x.Line} {(m.Success ? m.Groups[1].Value : "?")}";
}));
```

**Edit then verify:**
```csharp
(await Tools.CallAsync(new EditRequest("src/Retry.cs", "maxAttempts: 3", "maxAttempts: 5"))).ValueOrThrow();
(await Tools.CallAsync(new EditRequest("tests/RetryTests.cs", "Assert.Equal(3, policy.MaxAttempts);", "Assert.Equal(5, policy.MaxAttempts);"))).ValueOrThrow();
var build = (await Tools.CallAsync(new ShellRequest("dotnet build src/Retry"))).ValueOrThrow();
return build.Contains("0 Error", StringComparison.Ordinal) ? "built" : build;
```

**Semantic trace (`find_symbol` → `find_references` → parallel `read`):**
```csharp
var decl = (await Tools.CallAsync(new FindSymbolRequest("ToolExposure"))).ValueOrThrow();
var hit = Regex.Match(decl, @"^(.+?):(\d+):\d+", RegexOptions.Multiline);
if (!hit.Success) return decl;
var refs = (await Tools.CallAsync(new FindReferencesRequest(hit.Groups[1].Value, int.Parse(hit.Groups[2].Value), "ToolExposure"))).ValueOrThrow();
var locs = Regex.Matches(refs, @"^(.+?):(\d+):\d+", RegexOptions.Multiline)
    .Select(m => (Path: m.Groups[1].Value, Line: int.Parse(m.Groups[2].Value)))
    .DistinctBy(x => x.Path).Take(10).ToArray();
var reads = await Tools.WhenAll(locs.Select(x => Tools.CallAsync(new ReadRequest(x.Path, offset: Math.Max(1, x.Line - 3), limit: 12))));
return string.Join("\n---\n", locs.Select((x, i) => reads[i].IsSuccess ? $"{x.Path}:{x.Line}\n{reads[i].Value}" : $"{x.Path}:{x.Line} ERR: {reads[i].Error}"));
```

**Batch resolve review comments:**
```csharp
var resolved = new (int Id, string Verdict, string Note)[] { (12, "apply", "Fixed null check."), (15, "push_back", "The spec (spec-1) requires this order, so the current line is intentional.") };
var results = await Tools.WhenAll(resolved.Select(c => Tools.CallAsync(new ReviewCommentResolveRequest(c.Id, c.Verdict, c.Note))));
return string.Join('\n', resolved.Select((c, i) => $"#{c.Id}: {(results[i].IsSuccess ? "ok" : results[i].Error)}"));
```

**Promote a loose TODO and add its steps:**
```csharp
(await Tools.CallAsync(new TodoPromoteRequest("t_123", title: "Fix redirect"))).ValueOrThrow();
var added = await Tools.WhenAll(
    Tools.CallAsync(new TodoAddRequest("Locate redirect bug", group: "Fix redirect")),
    Tools.CallAsync(new TodoAddRequest("Add regression test", group: "Fix redirect")));
return string.Join('\n', added.Select(r => r.ValueOrThrow()));
```

**Discover & call an MCP/plugin tool (sync helpers take no `await`):**
```csharp
// Step 1 (if tool name/schema unknown): inspect first
// return string.Join('\n', Tools.Names.Where(n => n.StartsWith("github__", StringComparison.Ordinal)));
// return Tools.Describe("github__get_repo");

// Step 2 (once schema is known): call and parse JSON
var raw = (await Tools.CallExternalAsync("github__get_repo", new { owner = "org", repo = "app" })).ValueOrThrow();
return ParseJson(raw).GetProperty("default_branch").GetString();
```

## Output & hygiene rules

1. **Attach `path:line`** to every code finding so callers can verify without re-reading.
2. **Return only the minimal answer** needed for the next step, noting omissions (`… N more not returned`).
3. **One script per question, not per file** — overlap independent calls with `Tools.WhenAll` and compute all metrics in one pass.
4. **Keep scripts simple** — any compile or runtime error aborts the whole run.
5. **Batch runtime probes** into one run; place scratch files under `.forge/context/_work/<session-id>/` and never leave probe files in the workspace.