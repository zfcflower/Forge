---
name: authoring-extensions
description: >-
  Use before calling `extension` with `action: "stage"` to author or update a Forge C# worker plugin:
  single-file C# source structure, `[Plugin]`/`[PluginTool]`/`[PluginCommand]` attributes,
  supported parameter types, and `context.Host.CallToolAsync` bridge rules.
---

# Authoring Forge Extensions (C# Worker Plugins)

Before calling `extension` with `action: "stage"`, prepare the plugin source to match the compiler and SDK rules below.

## Required shape

- `kind` is `"plugin"`.
- `files` contains **exactly one** `.cs` source file (for example `plugin.cs`) and **never** `manifest.json`.
- The source is one C# compilation against fixed framework/BCL assemblies plus `Forge.Plugin.Sdk` (no NuGet references are resolved at compile time).
- Add the required imports:
  - `using System.Threading;`
  - `using System.Threading.Tasks;`
  - `using Forge.Plugin.Sdk;`
  - Add `using System.Text.Json;` for host tool arguments and `using System.Text.Json.Serialization;` for `[JsonPropertyName]`/`[JsonIgnore]`.

## Plugin class

- Declare **exactly one** top-level `public`, non-abstract, non-generic class marked `[Plugin]` with a public parameterless constructor.

## Tools (`[PluginTool]`)

- Each tool is a `public` (instance or static), non-generic method marked:
  `[PluginTool("name", "description", SideEffect = ToolSideEffect.ReadOnly)]` (`Write` or `Execute`; default `Execute`)
- Signature:
  `Task<PluginToolResult> MethodName(TArgs args, PluginToolContext context, CancellationToken ct)`
- Return: `new PluginToolResult(content, IsError: false)`.
- Tool names must be unique among tools.

### `TArgs` contract

- Top-level `public`, non-abstract, non-generic class or record with at least one public property.
- Schema names are camelCase (`[JsonPropertyName("...")]` overrides; `[JsonIgnore]` skips a property; `[PluginParameter("...")]` sets its description).
- Non-nullable properties are required; `?` / `Nullable<T>` properties are optional.
- Supported property types:
  - `string`, `bool`
  - `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`
  - `float`, `double`, `decimal`
  - Single-dimensional arrays and `List<T>` / `IList<T>` / `IReadOnlyList<T>` / `ICollection<T>` / `IReadOnlyCollection<T>` / `IEnumerable<T>` of supported types
  - Top-level public classes/records declared in the same file (max depth 6, 64 properties per type; recursive types are rejected)
- **Not supported**: enums, dictionaries, tuples, and other BCL types.

## Commands (`[PluginCommand]`)

- Each command is a `public` (instance or static), non-generic method marked:
  `[PluginCommand("name", "description")]`
- Signature:
  `Task<PluginCommandResult> MethodName(string arguments, PluginToolContext context, CancellationToken ct)`
- Return: `new PluginCommandResult(output, PromptToSend: null, IsError: false)`.
- Command names must be unique among commands.

## Calling host tools

Inside a tool or command, call main-program tools with:

```csharp
var result = await context.Host.CallToolAsync(
    "tool_name",
    JsonSerializer.SerializeToElement(new { ... }),
    ct);
```

- Returns `HostToolResult` with `Content` and `IsError`.
- Each call is permission-checked and approved like a direct call.
- `context` exposes `RunId`, `SessionId`, and `WorkingDirectory`.
