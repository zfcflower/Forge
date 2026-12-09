# FORGE 全面 C# Code Mode 计划（定稿，已按独立评审修订）

## 实施状态（2026-12-02）

| 项 | 状态 | 说明 |
|---|---|---|
| 0 发布打包 | ✅ | `PublishJitComponents`：可移植发布进 `<publish>/jit` 并删除他平台 `runtimes/`（win-x64 22 MiB）；本机启动发布产物，Host 从 `jit/` 拉起；CI 断言三组件存在。三平台待 CI 首跑。 |
| T 测试宿主 | ✅ | `tests/.../FakeExtensionHost.cs`（进程内命名管道，驱动真实 `ExtensionHostClient`）。 |
| 1 基线度量 | ✅ | `tools/Forge.Eval` 无头评测器；opencode-go/deepseek-v4.1-flash（high），10 任务 × 2 形态 × 3 次，60/60 成功（`artifacts/eval/20261202-005847`、T10 复测 `20261202-010933`）。结论见下「评测结果」。 |
| B 账本与证据回流 | ✅ | `RunLedger`、`ToolContext.InnerCalls`、`AgentInnerToolFinished`、证据/无进展/`inner_calls` 日志；内层 bash 实时尾部接到 run_code 行。内层调用不在转录里单独成行，而在展开的 `run_code` 行里逐条列出（运行中按结束顺序，结束后解析 `[calls]`/`[changed]`）。 |
| C 结果转存 | ✅ | 删用户旋钮与 `IBoundedOutputTool`；SDK `MaxResultChars` 改为 1,000,000 传输护栏（未退役 Key）。 |
| S 短调用面 | ✅ | `ScriptGlobals` 固定包装 12 个。 |
| P 审批 | ✅ | 单文件应用按命令行判边界；后果写入 forge-io SPEC。 |
| 3 全面 Code Mode | ✅ | `ExternalTools.ScriptOnly` → `ToolRegistry.Select` 按 Agent 放置、`IsScriptOnly`、指路错误；每 run 读取账本 `ScriptFileVersions`；宿主状态重发布、MCP 就绪时不设上限。 |
| c 技能分工 | ✅ | `codemode` 重写；`csharp-file-apps` 加 Roslyn 语法级重命名配方（本机实跑验证）。 |
| X 执行层接线 | ✅ | 约定写进技能；命令改动入证据：`IWorkingTreeChanges`（git status + 长度/写入时间），在 `bash` 与含 `Sh` 的脚本前后各取一次快照，差异计入回合的 writes；实测一次快照 p50 34 ms。另加扫描规则：一个脚本读超过 10 个文件时读取不计入证据。 |
| W 快路径 | ❎ 不做 | 单点小改输出 token 全面/直出 = 0.99×，低于 1.1× 准入线；微基准：run_code 每个内层调用 +≈1.5 µs / +≈370 B，相对模型请求可忽略。 |

## 评测结果（2026-12-02，全面 Code Mode ÷ 全部直出）

| 类别 | 输入 token | 输出 token | 请求数 | 耗时 |
|---|---|---|---|---|
| 单点改动 T1–T4 | 0.86× | 0.99× | 1.04× | 1.03× |
| 跨文件 T5–T6 | 0.72× | 0.72× | 0.84× | 0.89× |
| 搜索 T7–T8 | 0.72× | 0.79× | 0.90× | 0.85× |
| 改后构建 T9 | 0.95× | 1.09× | 1.00× | 1.06× |
| 重活 T10（修复后复测，中位数） | 0.57× | 1.05× | 0.77× | 0.96× |

- 工具定义 25,051 → 19,260 字符（−23%）。除 T10 外合计：输入 −20%、输出 −14%、请求 −5%。
- 首轮 T10 退化（输出 2.24×、耗时 1.86×）：`bash` 只在脚本里提供后，它描述里“一次性程序写成单文件 C# 应用”的指引不再出现在提示词中，模型改用 grep 硬扛 20 000 字符的内层结果上限。已把指引移进 `run_code` 描述，复测恢复。**教训：工具移进脚本面时，它描述里承载的行为指引要同步搬到 `run_code` 描述或技能里。**
- 评测任务显式限定范围：克隆仓库带本仓 AGENTS.md，高推理档模型会把一行改动扩成补测试/文档/基准，噪声远大于工具面差异。
- **提示词修订后复测全面形态（`artifacts/eval/20261202-014118`，30/30）**：`run_code` 描述补上被移进脚本面的内置工具规则（`read` 的 offset、`grep` 的上限、`edit` 精确匹配、`bash` 拒绝的命令），`Grep`/`Read` 一行调用补参数。除 T10 外对全部直出：输入 −30%、输出 −23%、请求 −18%、耗时 −25%；T10 输出 1,773 vs 直出 4,133；`Tools.Describe` 19 → 0 次、`Tools.Call` 59 → 2 次。
- **缓存命中率“略降”的原因**（用户实测 98% → 约 84–97%）：① 提示词与工具定义变了，新前缀第一次请求是冷的（DeepSeek 按前缀缓存，下一会话起恢复）；② 每次请求的前缀从约 18k 降到约 7.6k token、工具从 51 个降到 16 个，每次新增的未命中尾巴（几百 token）在更小的分母里占比更高——命中率百分比降了，未命中的绝对 token 并没有增加。应看“每请求未命中 token”，不看百分比。
- 局限：单一模型、单一仓库、每格 3 次；token 未折算美元（目录里没有该模型价格）。

## 目标形态

```
模型
 ├─ run_code（C# 编排层：循环/分支/并行；只把结果交回对话）
 │    ├─ 只在脚本内提供：ls/find/grep/edit/write/copy/move/delete/bash/web/MCP/插件/git 读类（除 git_diff）
 │    └─ Sh → dotnet run --file（C# 执行层：批量改文件、Roslyn 语义重构、数据处理）
 └─ 顶层提供（脚本内也可调，按持有）：
    read（看图/PDF，且读路径留在 AOT 主程序）、ask_user、todo、set_title、skill、models、spec_*、
    read_artifact/read_history/read_context、spawn_agent 及子 Agent 控制、message_session、request_review、
    git_diff、pr_create、git/PR 写类、extension_*
```

**“提供”与“持有”分离**：持有 = 白名单 ∩ 用户开关，`ToolRegistry`/`TryGet`/`ToolContext.Tools`/插件与工作流的 `router.Resolve` 全部不变；
只在 Core 的 `Definitions`（发给模型的工具定义）上加一层过滤——Agent 持有 `run_code` 且 Host 就绪时，“只在脚本内提供”的工具不发给模型。
不复用 `hidden`（`ToolRegistry.Select` 原样传递 `hidden`、不套白名单，会放大权限）。

## 不变量（每阶段验收都要过，破坏任何一条即回退该阶段）

1. **`All` 档语义不变**；`Workspace` 档只按 P 改一处（见 P 的后果说明）。
2. **持有不放大**：脚本声明与主程序 `RunCodeToolSurface.IsHeld` 两处复查；插件/工作流回调仍按 `AgentHost.Tools` 解析且不嵌套 `run_code`（architecture.md）。
3. **闸门不动**：`PlanApproval`、步骤门禁、`request_review`、`pr_create` 三道闸门；`git_diff` 不进脚本面（`GitReviewLedger` 按 `SessionId` 记，内层调用会继承，脚本只回摘要就能假满足）。
4. **防覆盖不退化**：脚本内 `write` 与直连一样受“先读后整写”检查（今天 `host.tool_call` 传 `FileVersions = null`，见 3）。
5. **证据与界面不退化**：`TurnLedgerEvidence` 的改动/读取文件、无进展判停、`LogTurnToolUsage`、bash 实时输出与转录里的工具行，对脚本内调用同样成立（见 B）。
6. **读不依赖 JIT Host**（`.thinkrail/context/TASK-codemode-adoption.md` 已记的用户决定）：`read` 永远顶层、由 AOT 主程序执行。
7. **回退即现状**：Host 未就绪（`HostClient` 为空、启动中、崩溃）时工具定义与今天逐字节一致，含 `McpToolExposure` 上限与 `mcp_tool_search`。
8. **现有工作流不变**：五份编排技能与 `writing-specs` 主路径照常走通；四个内置 Agent 职责不变。
9. **直调已移走的工具给指路错误**：仅在 `AgentLoop` 处理模型发起的调用时返回“在 run_code 内调用：`await Edit(...)`”；不注册桩工具（否则工作流也会命中）。

## 执行顺序

```
阶段0 基础：0 发布打包 → T 测试宿主 → 1 旧形态基线（含工作流回归集）
阶段1 前置：B 调用账本与证据回流 → C 结果转存 → S 内置短调用面
阶段2 收面：P 审批 → 3 全面 Code Mode → c 技能分工重写 → X 执行层接线
阶段3 条件项：W 直通快路径（仅当阶段 2 后数据显示脚本开销显著）
每阶段结束：不变量回归 + 基线对比；不达标停在该阶段
```

已删除（评审结论，代码更少）：G 脚本内检索（`Tools.List()`/`Describe` + LINQ 已够）、4 跨调用状态（`.forge/context/_work` 下的文件已提供持久化）、A 后台脚本（与 architecture.md“调用结束即终止并回收进程树”冲突；后台需求用 `spawn_agent` 派 Worker + `run_code` 覆盖）。
高风险项（P、3）按 AGENTS §2，测试设计与实现评审用独立会话。

---

## 0. JIT 组件随发布分发
- **改动**：`Forge.ExtensionHost`/`Forge.PluginWorker`/`Forge.ScriptExecutor` 随 `dotnet publish src/Forge.App -c Release` 进约定子目录，**依赖用户机 .NET 运行时**（与 architecture.md 一致，不自包含）；`src/Forge.App/Composition/JitHostLayout.cs` 按该布局定位；更新包同带。
- **验收**：CI 冒烟启动发布产物，日志出现 `codemode host=ready run_code=registered`；`Docs/13` §13.7、`Docs/14` 改为现状。

## T. 测试宿主
- **目标**：B、3、X 的端到端测试能确定性地跑（Docs/14：ExtensionHost 启动无测试宿主；`RunCodeSurfaceTests` 只测内存替身）。
- **改动**：在 `tests/` 提供进程内的假 Host 管道（实现 `IIpcPeer` 两端），能注入脚本的内层调用序列、超时与异常；不起真实进程、不依赖时间。
- **验收**：用它重写一条现有 run_code 路径测试并稳定通过。

## 1. 旧形态基线
- **改动**：不加产品代码；复用 `SessionWorkspace.LogTurnToolUsage` 与会话指标行，分析脚本放 scratch（指标，不是仓内测试）。
- **任务集**：10 个本仓真实任务（单点小改 ≥4、跨文件改动、搜索后过滤、改→构建→测试、重活两类），今天的形态各 3 次；阶段 2 完成后同口径跑新形态对比。
- **工作流回归集**：每份编排技能一条端到端主路径（含计划审批、步骤门禁、`request_review`、`pr_create` 闸门），用 T 与现有测试接缝落成仓内测试。
- **准入线（阶段 2 后对比）**：成功率不降；总成本下降；单点小改输出 token ≤ 直接调用 1.1 倍；工作流回归集全过。

## B. 调用账本与证据回流
- **改动**：
  1. 主程序侧按 `runId` 记录内层调用（`ExtensionHostClient` 的 `host.tool_call` 处），任何结束方式都在结果尾部附 `[calls] name · ok|denied|failed · 摘要（写类给路径）`；被拒沿用 `ToolCallException(denied:true)`，描述写明可 try/catch。
  2. 账本回流：内层 `edit/write/read/spec_get` 进 `TurnLedgerEvidence` 的改动/读取文件；内层 `grep/find/ls` 计入无进展判定；`LogTurnToolUsage` 增加 `inner_calls`。
  3. 内层调用事件流：转录显示内层工具行（含 edit 的 diff），内层 `bash` 恢复 `Progress` 实时输出。
- **SPEC**：`Forge.HostClient/SPEC.md` 结果形状（删“全有或全无”）、`Forge.Core/SPEC.md` 证据来源、`Forge.App/SPEC.md` 转录。
- **测试（用 T）**：写第 2 个文件后抛异常 / 超时 → 账本列出已完成调用；脚本内 edit 后回合的 `ChangedFiles` 含该路径。

## C. 超长结果转存
- **改动**：删 `run_code` 自身返回上限（`IBoundedOutputTool` 标记、`MaxResultChars` 旋钮），交给 `AgentLoop` 现有 16k 转存 + `read_artifact`；单次内部结果上限保留。SDK 对应 MessagePack `Key` 退役不复用；持久化偏好 `codeScriptResultChars` 删除并忽略旧值；同时更正 `Forge.HostClient/SPEC.md` 中“子 Agent 调不到 `read_artifact`”的过期句子（`ToolRegistry.Select` 总带 `HarnessRetrievalTools`）。
- **测试**：返回 60k 字符 → 预览 + 收据，`read_artifact` 取回全文逐字一致。

## S. 内置短调用面
- **改动**：只为**固定的内置工具**提供手写强类型包装（`Read/Edit/Write/Copy/Move/Delete/Ls/Find/Grep/Sh/WebFetch/WebSearch`），作为 `Forge.ScriptRuntime` 脚本表面的一部分随编译表面固定——不按声明生成源码，因此不改编译缓存键、不偏移诊断行号、不需要标识符映射；签名是固定文本，写进 `run_code` 描述仍字节稳定。MCP/插件继续用 `Tools.Call` + `Describe`。写/执行类包装默认回短确认（`ok · path · +3/-1`），diff 走 B 的事件流进 UI；描述示例以单行为主，多行文本用 `"""…"""`。
- **SPEC**：`Forge.ScriptRuntime/SPEC.md` 脚本表面。
- **测试**：`await Edit(...)` 与直接 `edit` 的文件改动逐字一致；包装对缺省参数的序列化与 schema 一致。

## P. 审批（用户决定的放宽）
- **现状已满足**：工作区内不问；只读（含工作区外读、网络）不问；`All` 档全放行。“范围解析不出的 bash”今天已只剩畸形 JSON，无需改动。
- **唯一改动（`Workspace` 档）**：单文件应用运行（`BashPolicy.RunsFileApp`）不再逐次询问。命令里显式出现工作区外路径、以及 `write/edit/copy/move/delete` 显式指向工作区外，仍询问。
- **后果（写明，不掩盖）**：单文件应用能做用户能做的任何事，所以对**同时持有 `write` 与 `bash` 的 Agent**（根与 Worker），`Workspace` 档在这一点上等同 `All`；工作区外写入与网络访问不会出现在工作树指纹或 X 的改动入账里，兜底只剩持有层（Explorer/Planner/Reviewer 不持有 `bash`）。
- **SPEC**：`Forge.IO/SPEC.md` 的 `BashPolicy` 条款、`Forge.Core/SPEC.md` 的 `DefaultApprovalPolicy` 契约、`Forge.App/SPEC.md` 权限模型。
- **测试**：两档 × {工作区内写、工作区外显式写、工作区外 bash 显式路径、单文件应用、扩展删除} 的决策表逐格断言。

## 3. 全面 Code Mode（收面）
- **改动**：
  1. **提供过滤在 Core**：`Definitions` 层按“持有 `run_code` ∧ Host 就绪”过滤“只在脚本内提供”的工具；`TryGet`、`ToolContext.Tools`、`router.Resolve` 不变。
  2. **就绪定义与重发布**：就绪 = `HostClient` 非空且连接已建立；就绪、断开、崩溃各触发一次工具定义重发布。每次切换会使固定段之后的提示词缓存失效，只发生在启动就绪与崩溃时，SPEC 写明。
  3. **脚本面纳入**写/执行类、全部 MCP（含写类）、git 读类（除 `git_diff`）；就绪时 MCP 不发顶层定义，未就绪时回到今天的 `McpToolExposure` + `mcp_tool_search`（二者保留）。
  4. **每运行读取账本**：`host.tool_call` 不再传 `FileVersions = null`，改为每 run 一份账本——以调用方 Agent 的读取记录为种子，记录脚本内的读取，结束时只把写入戳回写给 Agent。
  5. 审批复用 W14b run 级折叠；脚本内 `bash` 超时计入脚本预算；`ExecutionGate` 工作区串行写入描述。
  6. 可见工具名单旋钮保留原义（收窄脚本面）；名单外的持有工具改为顶层提供，不丢工具；已存的值无需迁移。
  7. 不变量 9 的指路错误。
- **SPEC/提示词同步**：推翻 `Forge.App/SPEC.md`“排除写/执行类”与 `Forge.Core/SPEC.md`“子 Agent 的脚本只能调只读工具”条款并写明新理由；`BuiltInAgents` 提示词、`run_code` 描述、`Forge.Mcp/SPEC.md`、`Forge.IO/SPEC.md`（`FileVersions` 在脚本内的语义）、`Docs/11` 一起改。
- **测试（用 T）**：Host 就绪/未就绪 × 持有/不持有 `run_code` 的工具定义快照（未就绪与今天逐字节一致）；脚本内整写未读文件被拒；脚本内先读后写通过；用户拒第二次 edit → 账本 1 ok/1 denied/1 ok 且文件一致；Explorer 脚本调 `edit` 被拒；Reviewer 脚本调 `web_fetch` 被拒；工作流以已移走的工具名回调仍成功；工作流回归集全过。

## c. 技能分工重写
- **改动**：`codemode` 与 `csharp-file-apps` 改为“编排层 / 执行层”分工；`csharp-file-apps` 加 Roslyn 语义重构配方（`#:package Microsoft.CodeAnalysis…` + `#:project`），保留“需 .NET SDK 10+”的检查；五份编排技能与 `writing-specs` 中点名工具处按新提供方式核对。
- **验收**：重活类基线任务用语义重构配方后编译通过；工作流回归集全过。

## X. 执行层接线
- **改动**：
  1. 约定：脚本经 `await Sh("dotnet run --file …")` 运行单文件应用；输入写 `.forge/context/_work/scripts/<name>.in.json`，stdout 只输出 JSON、stderr 为日志，脚本用 `Tools.Json<T>` 解析。不新增 `App` 包装。
  2. 改动入账：**每个脚本一对**工作树快照（开始/结束），用 tree diff 得出路径并入 B 账本；仓库外或非 git 工作区不入账并在结果里注明。快照开销按 AGENTS §6 实测后再定是否默认开启。
  3. 排队与时限写明：`ExecutionGate` 串行；应用运行计入脚本预算；长任务交给 Worker 子 Agent。
- **测试（用 T）**：脚本内应用改两个文件 → 账本列出这两个路径；应用 stdout 非 JSON → 脚本得到明确错误。

## W. 直通快路径（条件项）
- **触发条件**：阶段 2 后的基线数据显示单点小改的 wall-clock 或成本因执行器开销显著上升。
- **代价**：Host 的 `code.execute` 返回新形状（调用清单而非结果），属 IPC 变更；需重新实现 C# 参数绑定语义以保证与慢路径逐字一致。
- **基准**：`tools/Forge.Bench` 测快/慢路径与直接 `edit` 的耗时与分配。

---

## 每阶段完工清单（AGENTS §8 摘要）
构建通过 · 测试按 AGENTS.md §4 的命令执行 · 新测试过 test-anti-patterns 无 Critical/High · 不变量回归与工作流回归集全过 · SPEC 同步 · 基线对比附前后数据 · 收工清理。
