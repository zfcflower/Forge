---
name: codemode
description: >-
  Use whenever you call a tool you hold but are not offered directly (edit, write, bash, grep, MCP tools...) — those live
  inside run_code, one line each — and whenever the next step depends on what the previous call returned: an
  inventory, a count, a grouping, a drift check, a fan-out, several edits followed by the build that checks them. Only
  the answer reaches the conversation. A program of your own (many files, converted data, a semantic refactoring) is a
  one-file C# app run from the script (skill csharp-file-apps).
  If `run_code` is not in your tool list, this skill does not apply.
---

# CodeMode: the orchestration layer

`run_code` runs one C# script in a separate process and returns its value once. It is where the work tools live when
you are not offered them directly, and the only entry that can put **control flow between tool calls**: loop, branch,
and compute the next argument from the previous result. Independent calls you are offered directly already run in
parallel in one message; a script saves turns when the *shape* of the remaining work depends on what came back.

## Two layers

| You need | Use |
|---|---|
| one read, one search, one edit | a one-line call in a script: `await Edit(path, oldText, newText)` (or the direct tool, when you are offered it) |
| a chain: search → read what it found → edit → build | one script, the calls in order, return only what decides the next step |
| a fact computed across many files | one script that reads everything and returns the few lines that answer |
| your own program on the machine: many files rewritten, data converted, a semantic refactoring with Roslyn | a one-file C# app (skill `csharp-file-apps`), run from the script with `await Sh("dotnet run --file <path>")` |

The script itself cannot open files, start processes or open connections — every effect goes through a tool call, and
each call is approval-checked exactly like a direct one.

## When a script is the right tool

| Shape | What it looks like |
|---|---|
| Enumerate, then compute | every implementation of an interface with its side effect, grouped and sorted; a count per module |
| Join across files | which spec numbers no longer match the constants they describe; every caller of a changed member plus the tests that name it |
| Data-dependent fan-out | a search returns `path:line`; read *that* offset in each file and return only the matching signature |
| Edit, then verify | three edits, then `await Sh("dotnet build src/X")`, returning only the errors |
| Orchestrate non-file tools | three MCP tools and a web fetch, intersected on one field, twenty lines back |

## The surface

Callable inside a script: **only tools your own agent holds *and* that belong to the script surface** — the file and
shell tools, web, the git read tools except `git_diff`, MCP and plugin tools. A sub-agent holds less than the root, so the same
script can see fewer tools there. Never callable, whatever the agent holds: `run_code`, `read_artifact`, `read_history`,
`read_context`, `search_history`, `search_context`, `pin_context`, `ask_user`, `todo`, `set_title`, `skill`, `models`, `spawn_agent`,
`subagent_steer`, `subagent_followup`, `subagent_stop`, `message_session` and `request_review` (the harness's own tools);
the spec tools (call those directly); `git_diff` and the git write tools; every pull-request tool; the extension authoring
tools. `Tools.List()` is the authority — a name outside it throws.
When the script made any call, the result ends with a `[calls]` ledger: each call and how it ended
(`ok`/`failed`/`denied`/`refused`, up to 50 lines with the rest counted), so you can see what already landed before a failure.

API: one-line built-ins `Read(path, offset?, limit?, maxBytes?, pattern?, context?, maxChars?)`, `Edit(path, oldText, newText, replaceAll?)`,
`Write(path, content, append?)`, `Copy`/`Move(from, to, overwrite?)`, `Delete(path, recursive?)`, `Ls(path?, depth?)`,
`Find(pattern, path?, depth?, limit?)`, `Grep(pattern, path?, glob?, regex?, caseSensitive?, context?, limit?, filesOnly?, maxPerFile?, totalChars?)`
(each one-line call follows its tool's schema: same order, camelCase names; array arguments only through `Tools.Call`),
`Sh(command, timeoutSeconds?, workdir?)`, `WebFetch(url, maxChars?)`,
`WebSearch(query, count?)` — each `await`ed, each returns the tool's text; any other tool through
`await Tools.Call("name", new { … })`, its arguments from `Tools.Describe("name")`; `Tools.Json<T>(text)`, `Log(value)`.
Multi-line text goes in a raw string `"""…"""`. Limits (defaults; `run_code`'s own description carries the live
numbers): 60 s (600 s at most), 8 inner calls in flight, 20 000 characters per inner result; a long result — `Log` output included — is kept whole as an artifact up to the transport bound (head and
tail inline, `read_artifact` for the rest), so there is no reason to split one question into small scripts.

## Landmines

- `Read`'s `offset` is a 1-based line, never negative; `Grep` is literal unless `regex: true`, and its output is capped.
- Prefer `Read`/`Grep`/`Find`/`Ls`/`Edit`/`Write`/`WebFetch` over their shell equivalents in `Sh`: bounded output, and
  their calls are what the harness records (a whole-file `Write` needs a `Read` first). The shell forms still run.

- A whole-file `Write` over an existing file needs a read of that file first — in this script or as the agent — like
  the direct tool; prefer `Edit`.
- A failed or denied call throws `ToolCallException`; catch it when the rest of the script can go on.
- Shell commands that are not trivially cheap run one at a time per workspace: two `Sh` calls in `Task.WhenAll` queue.
- A `read` line is `N→text`, so an anchored pattern starts after the arrow, and one file is enough to try it on. The
  prefixes are not file content: `Read`'s text cannot be fed back to `Write` — change files with `Edit`.
- `System.IO` is refused except the pure `Path.*` string helpers: `File`, `Directory` and `Path.GetFullPath` do not exist here.
- One scan computes every metric at once; a second pass over the same files pays the whole read again.

## Recipes

**Inventory** — one line per item, each carrying `path:line`:

```csharp
var hits = await Grep(": ITool", path: "src", glob: "*.cs");
var at = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .Select(m => (Path: m.Groups[1].Value, Line: int.Parse(m.Groups[2].Value)))
    .DistinctBy(x => (x.Path, x.Line));
var rows = new List<string>();
foreach (var (path, line) in at)
{
    var slice = await Read(path, offset: line, limit: 60);
    var side = Regex.Match(slice, @"ToolSideEffect\.(\w+)");
    rows.Add($"{path}:{line} {(side.Success ? side.Groups[1].Value : "?")}");
}

return string.Join('\n', rows.OrderBy(row => row, StringComparer.Ordinal));
```

**Edit, then verify** — the build decides what comes back:

```csharp
await Edit("src/Retry.cs", "maxAttempts: 3", "maxAttempts: 5");
await Edit("tests/RetryTests.cs", "Assert.Equal(3, policy.MaxAttempts);", "Assert.Equal(5, policy.MaxAttempts);");
var build = await Sh("dotnet build src/Retry");
return build.Contains("0 Error", StringComparison.Ordinal) ? "built" : build;
```

**Fan-out with a computed offset** — the case no typed call can express:

```csharp
var hits = await Grep("ApprovalRequest", path: "src", glob: "*.cs");
var per = Regex.Matches(hits, @"^([^\r\n:]+):(\d+):", RegexOptions.Multiline)
    .GroupBy(m => m.Groups[1].Value)
    .Take(8)
    .Select(group => (Path: group.Key, Offset: Math.Max(1, int.Parse(group.First().Groups[2].Value) - 4)));
var excerpts = await Task.WhenAll(per.Select(x => Read(x.Path, offset: x.Offset, limit: 20)));
return string.Join("\n---\n", excerpts);
```

## Rules that keep the answer usable

1. **Always return `path:line` next to a conclusion.** A summary without a location cannot be checked, so the caller
   reads everything again and the script saved nothing.
2. **Return the smallest thing that answers the question.** The script may read everything; the conversation pays for
   what comes back.
3. **Keep it short.** A compile or runtime error loses the whole script, so prefer a straight loop over clever generics and
   split the work instead of nesting it.
4. **Say what you left out** (`… N more not returned`), the way the file tools do.
5. **One script per question, not per file.** Gather everything the next decision needs — every file you will read
   next, every search — in one script (`Task.WhenAll` for independent reads). A script that reads one file is a
   request per file, and every request re-sends the whole context.
6. **An experiment is one run.** When only a build or a test run can answer (a runtime probe), write every hypothesis
   you have as its own check in one probe and run it once: each build-and-run costs minutes and a request. Keep probe
   code under `.forge/context/_work/` (git-ignored); one that has to sit in the project to compile is deleted as soon
   as it has answered — never leave a probe behind in a tracked test folder.
