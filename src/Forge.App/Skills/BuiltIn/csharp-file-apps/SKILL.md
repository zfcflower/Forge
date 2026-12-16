---
name: csharp-file-apps
description: >-
  Use for throwaway local programs instead of python/node/complex shell scripts (data conversion, bulk file rewrites,
  Roslyn refactors, driving CLIs, huge/binary files) via one-file C# + `dotnet run --file`. Not for single
  reads/searches, tool-orchestration scripts (use `codemode`), or plain project build/test.
---

# One-file C# apps (`dotnet run --file`)

Throwaway programs are C# — never python, node, or multi-line shell scripts. A one-file C# app provides full .NET access (files, processes, JSON, regex, parallelism, Roslyn) as a full-.NET execution layer alongside `run_code`.

| Need | Use |
|---|---|
| Read, list, search, targeted edit | Built-in tools (direct for single calls; `run_code` for chains/batches or script-only tools) |
| Compute across tool results | `run_code` (skill `codemode`) |
| Heavy machine work (bulk rewrites, data conversion, Roslyn, CLI scripting) | One-file C# app run with `dotnet run --file <path>` (via `shell` or `ShellRequest` in `run_code`) |
| Project build, tests, git, package manager | Direct `shell` (use `ShellRequest` inside `run_code` only when the output drives the next step) |

File apps cannot call Forge tools directly: have `run_code` write inputs to `.forge/context/_work/scripts/<name>.in.json`, run the app, and parse its JSON stdout via `ParseJson<T>(output)`.

## Rules

1. **Write under `.forge/context/_work/scripts/<name>.cs` using `write`** (git-ignored, skipped by SDK globs; `shell` refuses OS temp folders).
2. **Start every script with:**
   ```csharp
   #:property PublishAot=false
   #:property TreatWarningsAsErrors=false
   ```
   File apps default to AOT (breaking reflection-based `JsonSerializer`) and inherit workspace `Directory.Build.props` (`TreatWarningsAsErrors`, `Nullable`, etc.). Override other inherited properties the same way if needed (e.g., `#:property Nullable=disable`).
3. **Always pass `--file`**: `dotnet run --file .forge/context/_work/scripts/<name>.cs -- <args>`. Without `--file`, a `.csproj` in the working directory hijacks `dotnet run`.
4. **Verify SDK ≥ 10 once**: `dotnet --version` in the workspace must be 10+ (`global.json` may pin older). If unavailable, use built-in tools if sufficient or report missing .NET 10+ SDK — never fall back to python or node.
5. **State side effects before running**: running apps are unrestricted (paths, processes, network) and only prompt for approval if the command line names an out-of-workspace path. State in 1–2 lines what the script reads, writes, deletes, and calls; if the user declines approval, stop and ask.
6. **Prefer BCL over NuGet**: if using `#:package Name@1.2.3`, name the package and version before running.
7. **Fail visibly & print only the answer**: return non-zero on failure (`return 1;`). Changed workspace files are reported automatically as a `[--- changed N files ---]` block. Do not print secrets or whole files.
8. **Clean up**: delete one-off scripts after use; keep reusable ones and report their path.

## Directives

Place before all code (`#:property Name=Value`, no spaces/quotes). Directive paths are relative to the `.cs` file; runtime paths are relative to the workspace root:

```csharp
#:package Humanizer@2.14.1
#:sdk Microsoft.NET.Sdk.Web
#:project ../../../../src/Lib/Lib.csproj
```

## Recipes

**Reshape JSON data:**
```csharp
#:property PublishAot=false
#:property TreatWarningsAsErrors=false
using System.Text.Json;
using System.Text.Json.Nodes;

var rows = JsonNode.Parse(File.ReadAllText("data/in.json"))!.AsArray();
var kept = rows
    .Where(r => (int)r!["score"]! >= 50)
    .Select(r => new { id = (string)r!["id"]!, score = (int)r!["score"]! })
    .ToList();
File.WriteAllText("data/out.json", JsonSerializer.Serialize(kept, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"kept {kept.Count} of {rows.Count}");
```

**Rewrite many files (only write when changed):**
```csharp
#:property PublishAot=false
#:property TreatWarningsAsErrors=false
using System.Text.RegularExpressions;

var changed = 0;
foreach (var path in Directory.EnumerateFiles("src", "*.cs", SearchOption.AllDirectories))
{
    var text = File.ReadAllText(path);
    var next = Regex.Replace(text, @"\bOldName\b", "NewName");
    if (next == text) continue;
    File.WriteAllText(path, next);
    changed++;
}
Console.WriteLine($"{changed} files changed");
```

**HTTP call (top-level `await`):**
```csharp
#:property PublishAot=false
#:property TreatWarningsAsErrors=false

using var http = new HttpClient();
var json = await http.GetStringAsync("https://api.example.com/items");
Console.WriteLine(json.Length);
```

**Semantic rename (Roslyn — skips strings/comments):**
```csharp
#:property PublishAot=false
#:property TreatWarningsAsErrors=false
#:package Microsoft.CodeAnalysis.CSharp@5.12.0
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

var (from, to) = (args[0], args[1]);
var changed = 0;
foreach (var path in Directory.EnumerateFiles("src", "*.cs", SearchOption.AllDirectories))
{
    var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
    var hits = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == from).ToList();
    if (hits.Count == 0) continue;
    var next = root.ReplaceTokens(hits, (_, t) => SyntaxFactory.Identifier(t.LeadingTrivia, to, t.TrailingTrivia));
    File.WriteAllText(path, next.ToFullString());
    Console.WriteLine($"{path}: {hits.Count}");
    changed++;
}
Console.WriteLine($"{changed} files changed");
```
Run: `dotnet run --file .forge/context/_work/scripts/rename.cs -- OldName NewName`, then build. Narrow `hits` by enclosing type/file if the identifier is not unique.

## Landmines

- First compile or `#:package` restore takes longer; warm compiles take ~1 s and unchanged scripts run from cache.
- `shell` serializes non-trivial commands per workspace — always set `timeoutSeconds` for long scripts.
