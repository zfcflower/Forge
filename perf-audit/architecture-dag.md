# Forge 解决方案架构依赖图（L0–L3 DAG）与并发矩阵

> 审计范围：`D:\FORGE\forge\Forge.slnx`（.NET 11.0 / C# 15 / `TreatWarningsAsErrors=true` / `InvariantGlobalization=true`）
> **排除项（只读参考，不列入优化队列）**：`Forge.Abstractions`、`Forge.Logging`
> **在研优化范围**：其余 **20 个 `src/` 项目**（合计 1,073 个 `.cs` 文件，393,517 行代码）

## 1. L0–L3 项目分层与依赖矩阵

| 层级 | 项目 | 文件数 | 行数 | AOT / TFM | 内部 ProjectReference | 外部 PackageReference | 优化状态 / 并发策略 |
| :--- | :--- | ---: | ---: | :--- | :--- | :--- | :--- |
| **L0** | ~~`Forge.Abstractions`~~ | 43 | 7,225 | `IsAotCompatible=true` | 无 | 无 | **排除（只读参考）** |
| **L0** | ~~`Forge.Logging`~~ | 4 | 1,208 | `IsAotCompatible=true` | 无 | `Microsoft.Extensions.Logging`, `ZLogger` | **排除（只读参考）** |
| **L0** | `Forge.Script.Contracts` | 2 | 275 | `IsAotCompatible=true` | 无 | 无 | **L0 独占**（被 RunCodeHost / Plugin.Sdk / Scripting / ScriptRuntime / ClrWorker 引用） |
| **L0** | `Forge.Worker.Contracts` | 6 | 1,753 | `IsAotCompatible=true` | 无 | 无 | **L0 独占**（被 WorkerHost / PluginRuntime / RunCodeHost / ClrWorker / App 引用） |
| **L0** | `Forge.Approval` | 9 | 1,316 | `IsAotCompatible=true` | 无 | `Microsoft.Data.Sqlite` | 可与非依赖 L1/L2 并行（仅 PluginRuntime / App 引用） |
| **L0** | `Forge.Localization.Generator` | 8 | 1,508 | `netstandard2.0` / `AOT=false` | 无 | `Microsoft.CodeAnalysis.CSharp` | 编译期 Source Generator，可独立并行 |
| **L1** | `Forge.IO` | 60 | 16,851 | `IsAotCompatible=true` | Abstractions, Logging | `System.IO.Hashing` | **L1 底座独占**（被 Editor / Workspace / Verification / Bench 引用） |
| **L1** | `Forge.Plugin.Sdk` | 2 | 91 | `IsAotCompatible=true` | Script.Contracts | 无 | 公共插件契约（Strict API 边界，严禁破坏签名） |
| **L1** | `Forge.WorkerHost` | 4 | 2,853 | `IsAotCompatible=true` | Worker.Contracts, Abstractions, Logging | 无 | L1 进程宿主（被 PluginRuntime / RunCodeHost / App 引用） |
| **L1** | `Forge.TerminalHost` | 8 | 2,641 | `IsAotCompatible=true` | Abstractions, Logging | 无 | 独立宿主，可与非依赖库并发 |
| **L1** | `Forge.Acp` | 15 | 4,578 | `IsAotCompatible=true` | Abstractions, Logging | 无 | 独立协议库，可并发 |
| **L1** | `Forge.Mcp` | 24 | 7,416 | `IsAotCompatible=true` | Abstractions, Logging | 无 | 独立协议库，可并发 |
| **L2** | `Forge.Core` | 147 | 59,024 | `IsAotCompatible=true` | Abstractions, Logging | `Microsoft.Data.Sqlite` | 核心引擎，与 Editor/Workspace/Mcp/Acp 互不依赖，可并发 |
| **L2** | `Forge.Editor` | 102 | 61,968 | `IsAotCompatible=true` | IO | 无 | 独立编辑器引擎，与 Core/Workspace/Mcp/Acp 互不依赖，可并发 |
| **L2** | `Forge.Workspace` | 61 | 19,130 | `IsAotCompatible=true` | Abstractions, Logging, IO | `Microsoft.Data.Sqlite` | 仅被 Verification / App 引用，与 Core/Editor/Mcp/Acp 可并发 |
| **L2** | `Forge.Verification` | 11 | 3,964 | `IsAotCompatible=true` | Abstractions, Logging, IO, Workspace | 无 | 依赖 Workspace，不可与 Workspace 并发 |
| **L2** | `Forge.PluginRuntime` | 8 | 3,132 | `IsAotCompatible=true` | WorkerHost, Worker.Contracts, Abstractions, Logging, Approval | 无 | 与 RunCodeHost / Core / Workspace 互不依赖，可并发 |
| **L2** | `Forge.RunCodeHost` | 10 | 1,989 | `IsAotCompatible=true` | WorkerHost, Worker.Contracts, Abstractions, Logging, Script.Contracts | 无 | 与 PluginRuntime / Core / Workspace 互不依赖，可并发 |
| **L2** | `Forge.ScriptRuntime` | 6 | 3,367 | JIT | Abstractions, Plugin.Sdk, Script.Contracts | 无 | 被 Scripting / ClrWorker 引用 |
| **L2** | `Forge.Scripting` | 9 | 1,928 | JIT | Plugin.Sdk, Script.Contracts, ScriptRuntime | `Microsoft.CodeAnalysis.CSharp` | 依赖 ScriptRuntime，仅被 ClrWorker 引用 |
| **L3** | `Forge.ClrWorker` | 6 | 1,880 | Exe (JIT) | Worker.Contracts, Abstractions, Logging, Plugin.Sdk, Script.Contracts, Scripting, ScriptRuntime | 无 | 独立子进程入口，与 Forge.App 可并发 |
| **L3** | `Forge.App` | 669 | 206,657 | WinExe (`PublishAot=true`) | 除 Plugin.Sdk/Scripting/ScriptRuntime/ClrWorker 外全部 src 项目 | Avalonia, AvaloniaEdit, ZLogger, ZLinq 等 | 顶层桌面宿主，依赖所有 AOT 子库 |

## 2. 依赖拓扑简图（DAG）

```text
L0: [Forge.Abstractions (排除)] [Forge.Logging (排除)] [Forge.Script.Contracts] [Forge.Worker.Contracts] [Forge.Approval] [Forge.Localization.Generator]
         │                             │                      │                        │                      │
L1: [Forge.IO]  [Forge.Acp] [Forge.Mcp] [Forge.TerminalHost] [Forge.Plugin.Sdk]  [Forge.WorkerHost]
       │   │                                                        │                │        │
L2: [Forge.Editor] [Forge.Workspace] [Forge.Core]             [Forge.ScriptRuntime] [Forge.PluginRuntime] [Forge.RunCodeHost]
                         │                                          │
                  [Forge.Verification]                       [Forge.Scripting]
                                                                    │
L3: ───────────────────────────► [Forge.App (PublishAot)]    [Forge.ClrWorker (JIT Exe)]
```

## 3. 跨项目高频边界与重复实现分布

1. **三处完全同签名的文本字节截断实现（DRY 收敛候选）**：
   - `src/Forge.App/Agents/PluginToolCatalog.cs:614` (`private static string Truncate(string text, int maxBytes, string what)`)
   - `src/Forge.RunCodeHost/TextBounds.cs:15` (`public static string Truncate(string text, int maxBytes, string what)`)
   - `src/Forge.ScriptRuntime/ScriptOutput.cs:237` (`public static string Truncate(string text, int maxBytes, string what)`)
2. **多处重复的 `NormalizePath` 逻辑**：
   - `src/Forge.IO/Search/RipgrepBackend.cs:431`
   - `src/Forge.Core/Agents/AgentLoop.cs:1640`
   - `src/Forge.App/Git/ReviewFindingSeam.cs:209`
3. **跨层高频热点边界**：
   - `Forge.Workspace`（`SpecSearch.cs` / `UnifiedDiffParser.cs` / `SpecTools.cs`）：LINQ/Split/正则分配密集，当前无独立 Benchmark 守护。
   - `Forge.Core`（`ModelCatalogFetcher` / `ModelCatalogParser` / `Provider` 请求与 SSE 流 / `AgentLoop.Compaction.cs` / `SqliteSessionStore.SessionSearch.cs`）：单次目录刷新分配 8.70 MB，请求序列化 1.36 MB，SSE 1000 事件 265 KB。
   - `Forge.Editor` + `Forge.App`（`EditorPreview` 打开 64KiB C# 文件 59.96 ms、分配 9.55–11.42 MB；`TextSearch.cs` / `CompiledRegex.cs` 动态正则；`SessionWorkspace.cs` 6,380 行、`Panels.cs` 5,000 行等巨型类）。
   - `Forge.IO`（`GrepEngine` 10k 文件耗时 ~1037 ms / 分配 5.42 MB；`FileWalk` 10k 文件分配 3.46 MB）。
4. **安全并发分组示例（Phase 2 无编译依赖冲突对）**：
   - `Forge.Workspace` ∥ `Forge.Core`
   - `Forge.Editor` ∥ `Forge.Mcp` 或 `Forge.Acp`
   - `Forge.PluginRuntime` ∥ `Forge.RunCodeHost`
   - `Forge.TerminalHost` ∥ `Forge.Approval`
   - `Forge.IO`、`Forge.Worker.Contracts`、`Forge.Script.Contracts`、`Forge.WorkerHost` 涉及上游多项目依赖，建议**独占批次**执行。
