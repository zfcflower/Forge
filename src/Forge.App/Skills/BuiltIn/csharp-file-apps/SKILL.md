---
name: csharp-file-apps
description: >-
  Use when a task needs a throwaway program of your own, the jobs where you would reach for python, node or a long shell
  script: reshape or convert data (JSON, CSV, logs), generate or rewrite many files, drive other command-line tools, or parse
  a file too large or binary for read. Write a one-file C# app and run it with `dotnet run --file`. Not for reading or searching (read, grep), not for a
  fact computed from the results of many tool calls (that is `run_code`, skill codemode), and not for the project's own build
  or tests.
---

# One-file C# apps for throwaway work

A throwaway program is C#, never python, node or a multi-line shell script. A one-file C# app has the whole .NET library: files, processes, JSON,
regex, parallelism, Roslyn. It is the execution layer under `run_code`, the orchestration layer: the script makes the tool
calls and decides, the app does the heavy work on the machine. Use the table:

| You need | Use |
|---|---|
| read, list, search, edit files | the tools — in `run_code` when you are not offered them directly (skill `codemode`) |
| a fact computed from the results of many tool calls | `run_code` (skill `codemode`) |
| your own work on the machine: transform data, generate or rewrite many files, a semantic C# refactoring, run other CLIs | a one-file C# app (this skill), run through `bash` — or from a script: `await Sh("dotnet run --file <path>")` |
| the project's build, tests, git, package manager | `bash` directly (or `Sh` in a script) |

The file app cannot call your other tools: let the script make the calls, hand the app what it needs as a JSON file
(`.forge/context/_work/scripts/<name>.in.json`), and have the app print only JSON to stdout so the script reads it back
with `Tools.Json<T>(output)`. Each app run's changes land on disk directly — say what it will touch before you run it.

## Rules

1. **Write the file with `write`**, not through shell quoting: `.forge/context/_work/scripts/<name>.cs`. That is git-ignored
   scratch, and the SDK's default globs skip dot directories, so a project above it does not compile it. `bash` refuses to
   write or run in temp folders.
2. **Start every file with these two lines**, then the code:
   ```csharp
   #:property PublishAot=false
   #:property TreatWarningsAsErrors=false
   ```
   File apps are AOT-compatible by default, and `JsonSerializer.Serialize(new { a = 1 })` then throws "Reflection-based
   serialization has been disabled". They also inherit the workspace's `Directory.Build.props` (`Nullable`,
   `TreatWarningsAsErrors`, `LangVersion`, target framework), so one nullable warning in a throwaway script would otherwise
   fail the build; if it still fails on an inherited setting, override that property the same way (`ImplicitUsings=enable`, `Nullable=disable`).
3. **Run it with `--file`**: `dotnet run --file .forge/context/_work/scripts/<name>.cs`, arguments after `--`. Without
   `--file`, a `.csproj` in the working directory makes dotnet run the project and treat your file as an argument.
4. **Check the SDK once**: `dotnet --version` run in the workspace must print 10 or higher (`global.json` can pin an older one). If it
   does not, use the typed tools if they are enough; otherwise tell the user the .NET SDK 10+ is missing. Do not fall back to
   python or node.
5. **A run is not asked about unless its command line names a path outside the workspace.** A running app is not
   restricted: any path, any process, the network. So say in one or two lines what the script reads, writes, deletes and
   calls before you run it, do nothing the task did not ask for, and if the user declines a card, stop and ask instead of
   doing the same work another way.
6. **Prefer the library to packages.** `#:package Name@1.2.3` downloads from NuGet: name the package and version in your
   message before the run.
7. **Fail visibly.** Return a non-zero exit code on failure (`return 1;`). The files the run changed are listed after its
   output for you (`[changed]`, read from the working tree), so the app does not need to print them.
8. **Print only the answer.** Output is bounded; a script exists so that the conversation pays for the result, not the scan.
9. **Remove the script when it was one-off**; keep it and say where when the user may run it again.

## Directives

`#:property Name=Value` sets any MSBuild property (no spaces, no quotes). The other directives go before any code too:

```csharp
#:package Humanizer@2.14.1
#:sdk Microsoft.NET.Sdk.Web
#:project ../../../../src/Lib/Lib.csproj
```

Directive paths are relative to the script file, not to the workspace root.

## Recipes

**Reshape data**: read, transform, write one result, print the count:

```csharp
#:property PublishAot=false
#:property TreatWarningsAsErrors=false
using System.Text.Json;
using System.Text.Json.Nodes;

var kept = rows.Where(r => (int)r!["score"]! >= 50).Select(r => new { id = (string)r!["id"]!, score = (int)r!["score"]! }).ToList();
var kept = rows.Where(r => (int)r!["score"]! >= 50).Select(r => new { id = (string)r!["id"]!, score = (int)r!["score"]! });
File.WriteAllText("data/out.json", JsonSerializer.Serialize(kept, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"kept {kept.Count} of {rows.Count}");
```

**Rewrite many files**: change only what differs, print the count (the changed paths come back as `[changed]`):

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

**Call an API**: top-level `await` works:

```csharp
#:property PublishAot=false
#:property TreatWarningsAsErrors=false

using var http = new HttpClient();
var json = await http.GetStringAsync("https://api.example.com/items");
Console.WriteLine(json.Length);
```

**Semantic rename (Roslyn)**: rename an identifier only where the C# syntax says it is that identifier — never inside a
string, a comment or a longer name, which a regex cannot tell apart:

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
    var text = File.ReadAllText(path);
    var root = CSharpSyntaxTree.ParseText(text).GetRoot();
    var hits = root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == from).ToList();
    if (hits.Count == 0) continue;
    var next = root.ReplaceTokens(hits, (_, t) => SyntaxFactory.Identifier(t.LeadingTrivia, to, t.TrailingTrivia));
    File.WriteAllText(path, next.ToFullString());
    Console.WriteLine($"{path}: {hits.Count}");
    changed++;
}
Console.WriteLine($"{changed} files changed");
```

Run it with the names after `--`: `dotnet run --file .forge/context/_work/scripts/rename.cs -- OldName NewName`, then
build. It renames every identifier with that text (two unrelated members of one name included): narrow `hits` by the
enclosing type or file when the name is not unique.

## Landmines

- A new script takes about a second to compile when warm; the first run on a machine and any `#:package` restore take longer.
  An unchanged script reruns from cache.
- `bash` runs one non-trivial command per workspace at a time, so a long script holds the workspace: set `timeout_seconds`.
- Runtime paths are relative to the workspace root, the directory `bash` starts in; directive paths are not.
- Do not print secrets or whole files; print the lines that answer the question.
