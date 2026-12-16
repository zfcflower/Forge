---
id: forge-architecture
type: architecture-design
title: Forge 架构
parent: forge-goal
depends-on: [forge-goal]
---

# Forge 架构

系统拓扑、分层边界与跨模块决策。产品目标见 `forge-goal`;模块契约见各自的 SPEC。标注"(未确认)"的为推断。

## 分层与依赖方向

解决方案按层拆为多个项目,依赖只能自上而下,下层不得引用上层。

| 项目 | 职责 |
|---|---|
| `Forge.Abstractions` | 主程序内部共享契约(工具、审批、存储、提示词、Agent 事件),以及**全产品唯一一套日志实现**(`ForgeLog` 门面 + `ForgeLogStart` 写入器);零项目依赖,但带 `Microsoft.Extensions.Logging` + `ZLogger` |
| `Forge.IO` | 文件与进程原语 + Agent 的十个文件/搜索/shell `ITool`,以及 Antigravity 的 ACP 委托通道与 `antigravity` 工具(内化自 CodeAlta,BSD-2);只依赖 BCL 与 `Abstractions` |
| `Forge.Acp` | 外部 ACP agent 的协议内核、ACP 目录读取与会话适配(循环拥有型供应商);只依赖 BCL 与 `Abstractions` |
| `Forge.Ipc` | 命名管道 + 4 字节长度前缀 MessagePack 帧的传输、帧编解码、请求关联、协议版本;AOT 兼容 |
| `Forge.Ipc.Protocol` | 宿主内部各操作的类型化负载(插件执行、Worker、`host.tool_call`、终端);依赖 `Ipc`、`Plugin.Sdk`,不属插件 SDK |
| `Forge.Plugin.Sdk` | 供插件源码引用的稳定 SDK 与契约,独立版本化,不依赖 Core |
| `Forge.Approval` | 用户插件的源码哈希审批引擎:纯逻辑求值 + SQLite 持久化;AOT 兼容 |
| `Forge.Core` | Agent 循环、会话、模型提供商、SubAgent 调度与提示词缓存、提示词三层合成、网络栈、自动化引擎 |
| `Forge.Workspace` | Git 与 Worktree、规格图(spec-graph)读写、评审意见存储 |
| `Forge.Mcp` | MCP 客户端与服务器管理 |
| `Forge.Editor` | 文本缓冲、LSP 客户端(含语义 token)、TextMate 着色、补全、Diff 模型;不含 UI |
| `Forge.Workflows` | 声明式工作流引擎(L0):JSON 步骤、`after` 依赖、并行、JSON 路径映射;工具调用经 `IHostFacade`,不持注册表、不审批、不落盘 |
| `Forge.Scripting`(JIT) | Roslyn 编译/源码哈希缓存/版本化产物/可卸载 AssemblyLoadContext,以及 `run_code` 常驻编译服务;不执行脚本 |
| `Forge.ScriptRuntime` | 脚本执行面、运行回路与产物校验;只依赖 SDK、BCL 与 `Abstractions`(标记词汇),不含 Roslyn,供 Host、编译服务与一次性执行器共同引用 |
| `Forge.ScriptExecutor`(JIT) | `run_code` 的一次性执行器:每次调用一个全新进程,装载一个已验证产物、运行一次,随后被 Host 杀掉并等待整棵进程树 |
| `Forge.ExtensionHost`(JIT) | 常驻进程:插件发现与注册、生命周期、审批把关、编译服务、声明式工作流执行、Worker 与执行器管理、进程归属、交互终端 PTY |
| `Forge.PluginWorker`(JIT) | 独立进程:加载并执行一个动态 C# 插件,可被整体终止 |
| `Forge.HostClient`(AOT) | 主程序侧的 `ExtensionHostClient`:启动/连接 Host、`ITool` 代理、`host.tool_call` 回传(审批在主程序)、Host 崩溃保留工具快照 |
| `Forge.App` | Avalonia 桌面 UI 与组合根;唯一知道所有主程序项目的层 |
| `Forge.Localization.Generator` | 构建期分析器:把 `Localization/*.resx` 编成文案稠密表;`ReferenceOutputAssembly=false`,不进任何产物 |

主程序侧(Native AOT)依赖闭包:`Abstractions`、`IO`、`Acp`、`Ipc`、`Ipc.Protocol`、`Plugin.Sdk`、`Approval` ← `Core`、`Workspace`、`Mcp`、`Editor`、`HostClient` ← `App`。JIT 侧:`Plugin.Sdk`、`Ipc`、`Ipc.Protocol`、`ScriptRuntime` ← `Scripting` ← `ExtensionHost`(另引用 `Workflows`、`Approval`);`PluginWorker` 引用 `Scripting`;`ScriptExecutor` 引用 `ScriptRuntime`(不引用 `Scripting`,部署闭包不含 Roslyn)。**四个入口进程(App / ExtensionHost / PluginWorker / ScriptExecutor)都引用 `Abstractions`**,唯一理由是日志与带外标记词汇(`HarnessMarkers`,BCL-only);`Abstractions` 因此带上那两个包,它们本来就在两侧闭包里,不新增第三方。主程序不引用 Roslyn;`ExtensionHost` 不引用 `Core`。主程序对这三个 JIT 侧入口进程的引用只管构建顺序,因此 `Forge.App.csproj` 关掉了 `ValidateExecutableReferencesMatchSelfContained`(NETSDK1150),真正的闭包不变量由契约测试 `The_app_closure_carries_no_jit_side_executable` 机械把守。

## 诊断与吞异常

捕获了就必须留下痕迹,**全产品只有一套日志实现**:`Forge.Abstractions` 的 `ForgeLog`(`Create`/`Info`/`Warn`/`Error`/`Report`/`Use`/`Scope`)是唯一门面,`ForgeLogStart.Start(role, dataRoot, workspace)` 是唯一写入器。四个进程各调一次(角色 `app`/`host`/`worker`/`executor`),各写一个文件:App 在 `<数据根>/logs/`,Host 与它拉起的 Worker/执行器在 `<数据根>/extension-host/logs/`;文件名 `forge-<role>-<yyyyMMdd>_<pid>_<序号>.log` 带 pid,因为一个角色可能同跑多个进程。

- 一行一条 `本地时间(毫秒) 级别缩写 [session=<id>] 类别 消息`,异常按 ZLogger 默认格式接在后面(本地调试带 `file:line`,发布产物不带 `.pdb` 就没有行号)。
- **`session=<id>` 是写入器渲染的一列**:`ForgeLog.Scope(sessionId)` 包住一段异步流(`SessionRuntime` 把根回合、Agent 会话回合与后台子 Agent 各包一层),这段流里写的每一行都在级别与类别之间带上它;无作用域的行逐字节不变。机制是 `AsyncLocal`(MEL 作用域栈),跨 `await` 跟随执行上下文,嵌套时最内层胜。成本是每行一次池化快照(ZLogger `IncludeScopes`),有作用域时另多一个短串;稳态不做按行分配,但尚未在 `tools/Forge.Bench` 实测,所以不写"零分配"。
- 类别就是领域名(`mcp.start`、`usage`、`worktree`、`host`),不是自由文本。
- **同类别+同级别+同文本+同异常在 1 分钟内只写一行,下一次出现时带 `(xN)`**;一分钟内互异行超过 512 条时只丢折叠计数、行照写。折叠键不含 `session` 列,所以跨程序集失败的那三处调用点(`agent.routing`、`session.touch`、`todo.commit-result`)仍把 `session=<id>` 写进消息,让去重按会话分开(这些行在回合作用域里会同时带 `session` 列,两处 id 同值)。
- 启动时写一行横幅:`forge <版本> role=<角色> pid=… data=<数据根> workspace=… level=… runtime=… os=…`(级别高于 Information 时按设计没有横幅)。
- 保留期 14 天、按天滚动、单文件 10 MB;日志目录不可写时整个写入器退化成空操作,进程照常启动。

门面永不抛、永不入队、永不重试,参数也不靠抛错校验:空白 `area` 折成 `diagnostics.invalid` 照常上报——调用点就在 `catch` 里,守卫一抛就把"吞掉的错误"变成了"抛出的错误"。`Trace` 由 `ForgeLogStart` 的桥接接管(每个进程都装),历史调用点不会因为换了实现而失声。

`catch (Exception)` / 裸 `catch` 的空 body 一律不允许:要么收窄成具体异常类型,要么调 `ForgeLog.Report`,要么在 body 里写一行说明这一种吞为什么不需要回报(清理/关闭路径、事件订阅者隔离、或另有失败通道)。该禁令由 `tests/Forge.App.Tests/SpecContractTests.cs` 对**整个 `src/`**(`bin/`、`obj/` 除外)机械检查。

不引用 `Forge.Abstractions` 的三个程序集(`Forge.Ipc`、`Forge.Editor`、`Forge.Approval`,依赖闭包是刻意的)走 `System.Diagnostics.Trace`:桥接每进程都装,消息开头的 `[tag]` 就是类别,`TraceWarning`/`TraceError` 映射为 Warning/Error,零新增依赖。判据与门面同一条:会掩盖用户可见失败的空 catch 必须报一条,清理/隔离/取消路径只写注释不报。

## 静态分析

`Directory.Build.props` 同时开 `TreatWarningsAsErrors` 与 `AnalysisMode=Recommended`:整个解决方案对 Recommended 规则集零警告是入仓门槛,静态分析例行执行、不留给 CI 兜底。例外全部集中在 `.editorconfig` 并写明理由:CA1716(VB 关键字不得为方法名:`Stop`/`Resume`/`call`/`step`/`error` 是域词汇)与 CA1707(测试方法名刻意用下划线句子式命名)按规则关闭;CA1859 只降为 suggestion,它是纯性能提示,遵守它会翻转大量公共签名而无行为收益;App 视图模型层的 CA1822 在 50 个指定文件内降为 suggestion,因为 Avalonia 的 `{Binding}` 只能绑定实例属性,改成 static 会静默清空 UI 而构建不报错。与契约词汇冲突的个别命名(CA1711 的 `NetworkStack`/`INetworkStack`、CA1720 的 LSP `SymbolKind.String`)与 CA5351(Anthropic 会话 uuid 用 MD5 派生标识,非安全原语)在各自站点用带理由的 `[SuppressMessage]` 压制。

## 带外标记

**工具输出与请求尾部里的 harness 元数据只有两种形状**(`Forge.Abstractions.HarnessMarkers`,唯一渲染点):

- **事实** `[--- <内容> ---]`:轻量、边界性、只描述结果本身——截断与省略、分页与落盘引导、批次与流的分块头、执行账本。独占一行,内容不再换行,前后各有一个换行;省略信息写进内容(`12 more not listed`),裸 `…` 不留在标记外。`Fact(content)` 与 `FactJoin(parts…)`(以 ` · ` 连接)是全部构造入口。
- **提醒** `<system-reminder><内容></system-reminder>`:高优先级指令或状态——行为约束、拦截与拒绝、文件被外部改动、异步子 Agent 回执。只放这些;普通截断与普通退出码塞进提醒会稀释唯一需要服从的形状。

正文(文件原文、命令 stdout/stderr、脚本返回值、MCP 文本)逐字节不变,唯一例外是不可信文本里的 `<system-reminder>` 被 `Defuse` 转义成 `&lt;…&gt;`:工具结果的转义发生在一个入口(`AgentLoop` 收到工具结果时),harness 自己的提醒在其后追加,因此不会被自己转义;回执不是工具结果、不过这个入口,所以 `SessionReplies` 自己对目标写的正文(报告的每个字、停止/失败原因、目标用 `set_title` 设的名字)做同一次转义,再拼 harness 的头行。工具自身句子里的括注(`replaced 1 occurrence (line 5)`)是工具正文,不是标记。系统提示词向模型声明这两种形状的含义;各模块 SPEC 只引用本节,不复制形状。**退出码是事实不是判词**:一次命令以非零码结束仍是成功的工具调用,`exit <code>` 写在事实里,`failed` 只留给工具自身失败。

## 关键决策

**性能第一。** 与 `forge-goal` 一致的最高约束,冲突时优先:UI 线程只做渲染与输入,LSP、着色、Git、文件扫描一律后台线程,结果经不可变快照回到 UI;列表(会话、文件树、消息、Diff)使用 Avalonia 虚拟化,Diff 与编辑器增量渲染;Agent 流式输出按渲染帧批量合并,每帧最多更新一次 UI(已确认)。

**一个工作区同一时刻一个活动根会话。** 每个会话绑定一个 Git Worktree,会话的工具调用、文件读写和终端的工作目录均限定在其中;一个工作区同一时刻至多一个活动根会话(存储层唯一索引强制),旧会话可被接手、归档后进历史。独立的并行分支工作用分叉工作区。**Agent 会话(设计见 forge-core「Agent 会话」):** 用户可在活动根会话下手动增加用户驱动的子会话,共用根会话的目录;它们从属于根会话(根的忙判定含它们、根离开 `Active` 即随之只读、删除级联),不参与占用索引;**只有根会话能改 git 状态**(Agent 会话可选的 Agent 种类不得持有 git 写工具,由 `ShellPolicy` 按工具面机械保证)。同一目录内并发写的保护是 `edit` 的精确匹配与 `write` 的覆盖前版本比对(见 forge-io「`write` 覆盖检查」),不是文件锁。

**文件与命令能力留在进程内。** Agent 读写、列目录、找文件、搜内容全部由 `Forge.IO` 的原生实现完成,不启动外部进程;只有真需要外部程序时才创建子进程(ripgrep 只做加速,不是前提)。工具面固定为十个,与内置 Agent 的白名单同源;`shell` 先用 Direct(参数向量、不经 shell),只有出现 shell 语法时才走平台解释器。所有工具都有按字节的输出上限、超时、取消与路径校验:写工具限定在工作区内,只读 `read` 还允许工作区外的绝对路径;超限只截断结果而不会停止读取子进程管道。(已确认)

**Native AOT 主程序(已确认要求;可行性已由 Stage 0 实测确认)。** 主程序不可变、Native AOT 发布;不在其中使用 Roslyn 动态编译或 `AssemblyLoadContext` 加载插件。主程序侧全部项目已开启 `IsAotCompatible` 且 AOT 分析器 0 警告;Workspace 的 JSON 输出走反射无关的 `JsonPayload`,持久化类型走 `WorkspaceJsonContext` 源生成。

- **体积按实测记录,不给估算。** 当前基线(win-x64,.NET 11 / Avalonia 12.2.0 + Svg.Skia 5.2.5):`Forge.App.exe` **79.12 MiB**,发布目录去掉 `.pdb` 后 **100.26 MiB**;`25.3 MiB` 是 Stage 0 可行性探针(只含一个最小 Avalonia 窗口)的数,不是产品基线。早先记录、mstat 逐项归因与复现命令都在 `Docs/13` §13.7,本文不复制。
- **构建开关。** `OptimizationPreference=Size` 与 `StackTraceSupport=false` 都能减小体积,但都不建议默认开:前者牺牲速度,后者丢掉插件与 Agent 链路最需要的托管堆栈。实测值见同节。
- 启动延迟:headless 对话 81-84 ms、GUI 到窗口句柄 166 ms 来自 Stage 0 探针,产品化后未重测。
- **不做 ILLink substitution**(理由见 `Docs/13` §13.7):本仓依赖闭包里没有同形的替换链条。
- **风险。** Avalonia 与 Microsoft.Data.Sqlite/SQLitePCLRaw 未声明 AOT 兼容,靠实测背书,CI 的三 OS 测试矩阵负责冒烟(AOT `publish` 冒烟目前只在 Windows 上接线);原生库不能静态链接,"单文件"不成立;Linux/macOS 发布未在本机验证(需 CI)。只有核心依赖确实无法解决时才重新评估放弃 AOT。

**扩展点统一为契约,执行在进程外。** 工具、命令、提示词、Agent、工作流经 `Forge.Plugin.Sdk` 注册,由 `ExtensionHost` 通过 IPC 向主程序报告;主程序侧以代理 `ITool` 暴露。模型提供商内置,仅在设置中配置,不开放插件注册;分两类:四种 HTTP 协议的内置模型供应商,与循环拥有型外部 agent 供应商(ACP,见 `forge-acp`)。

**循环拥有型外部 agent 供应商(ACP)。** 模型供应商还内置一类 `acp`(协议与会话见 `forge-acp`):agent 跑自己的循环与工具,FORGE 只管转录、权限判断、界面显示与会话续接。不向它提供 FORGE 工具、不注入 FORGE 系统提示与工具定义;会话里没有 FORGE 工具/spec 图/评审闸门/压缩/费用刻度,费用与上下文只按它报的算。下载的第三方 agent 以用户权限运行(无 OS 沙箱),agent 自己的权限预设可能先于 FORGE 放行。委托工具 `antigravity` 保留,是另一条路径。

**插件 UI 为声明式。** 插件不能返回进程内控件,改由 IPC 返回 UI Schema(第一阶段 Form、Table、Markdown、Text、Button、Status)。当前仅定义并传递 `UiSchema`,App 尚未注册或渲染插件面板。

**三种扩展形态,不混为一套。** Markdown 技能描述 Agent 行为与知识;声明式 Workflow(JSON,第一阶段只含顺序、并行、JSON 路径映射)组合已有工具,每一步直接调用底层工具,不嵌套 `run_code`;C# 插件实现新逻辑。保存下来的 `run_code` 脚本也可作为持久化扩展。

**Extension Host 与 Worker。** `ExtensionHost` 是常驻的普通 .NET JIT 进程,需要 **.NET 11 或更高**运行时(`net11.0`;`PluginWorker` 每插件一个、`ScriptExecutor` 每次调用一个,都由 Host 用同一运行时拉起,主程序本身不需要运行时)。把 CoreCLR 托管进 AOT 进程不成立:`nethost`/`hostfxr` 的托管 API 只支持 framework-dependent 部署,CLR 也不能与 NativeAOT 运行时同进程共存——进程外 JIT 是 AOT 不可变边界的前提。**运行时的来源与版本(用户批准)**:用户自装,或由应用按需安装到数据根 `deps/dotnet/<版本>/`(`deps/git/<版本>/` 同理),**不随包分发**;应用启动探测后以显式 `RuntimePath`(并同时把同一路径作为 `--dotnet` 传给 Host)拉起。接受 11 或更高 major(11.x 优先),由三个 JIT csproj 的 `RollForward=Major` 与 Host 子进程的 `DOTNET_ROLL_FORWARD=Major` 共同保证;修复动作只改本进程环境(必要时把 git 目录前插到进程 PATH),不写系统 PATH/注册表、不要求管理员、不要求重启(已开的终端除外)。自检结论在 `Docs/13` §13.9 与 `src/Forge.App/SPEC.md`「环境自检与依赖解析」。新创建与已批准的 C# 插件默认都在独立 `PluginWorker` 进程执行;共享 Host 仅为高信任低风险插件的可选性能优化。批准只代表允许执行,不代表可进入共享进程。`AssemblyLoadContext` 只负责加载卸载,不提供隔离。取消令牌无法停止不合作的代码,必要时终止整个 Worker(含进程树)。

**审批与哈希。** 新插件默认未批准,展示源码差异与权限需求,用户批准后才可启用。每个插件记录 SourceHash、ApprovedHash、DependencyHash、SDKVersion 等;重启只恢复哈希匹配的已批准版本;源码或依赖变化使批准失效;不能通过改 manifest 或缓存状态绕过。插件调用主程序能力一律经 IPC,由主程序的权限引擎判断、审批与审计。

**IPC。** 主程序↔Host、Host↔Worker 都用 `NamedPipeServerStream`/`ClientStream`(Linux/macOS 上是 Unix 域套接字)。帧体 = `IpcHeader`(`Version`、`Id`(0=通知)、`Operation`、`IsResponse`、`Error`)+ 至多一个 MessagePack 负载;协议版本 2,有最大帧长,支持并发、取消、超时与断连处理;版本不匹配拒绝该帧并提示、连接保持可用。`PluginId` 属上层消息语义、不在通用帧头;批量调用尚无契约面。帧格式与请求生命周期见 `forge-ipc`。交互终端的字节流(`terminal.*`)也走主管道:输出按每终端 1 MiB 确认窗口流控,窗口满时 Host 停读 PTY,不丢输出。

**可靠性。** Worker 支持超时、进程树清理、并发上限、崩溃自动恢复(在途请求明确失败、重启后重新注册工具);Windows 可设 Job Object 内存与进程数上限,其他平台不承诺。Host 崩溃时主程序检测退出、失败在途请求、重启 Host、恢复已批准插件并重新注册工具。进程隔离不是安全沙箱:同一操作系统账户下插件仍可访问该账户可访问的文件与网络;OS 级沙箱不在早期阶段承诺。

**提示词三层。** 系统提示词 → 全局 Agent → 项目 Agent,逐层叠加。系统提示词本身是一个可覆盖的内置槽位;命令、Agent 与其它内置提示词统一为"内置 → `~/.forge` → 项目 `.forge`"三层(替换或追加),细节见 `forge-core-providers`「提示词模板」。

**SubAgent 与缓存。** 相同目的的 SubAgent 共享稳定的提示词前缀以命中提示词缓存;动态内容作为请求末尾的一条临时 user 消息,不进历史与存储。内置 Scout、Worker、Plan、Reviewer,每种可单独设置模型与思考强度;同类型实例可按 id 续跑。只有根会话与用户驱动 Agent 会话的顶层 Agent 能派生一层子 Agent（无孙级）、同时活跃的 Agent 数按整棵树计数(默认 4),父 Agent 等待子 Agent 结果时交还名额;均由 `forge-core` 强制。

**codemode。** 模型输出一段 C# 脚本,脚本可并行调用已注册工具,只把最终结果一次返回模型。架构是**常驻编译服务缓存编译产物 + 一次性 JIT 执行器**:编译服务不执行脚本;每次调用取得从未执行过脚本的执行器,成功、失败、取消或超时都终止并等待其归属进程树退出后才完成调用。不得复用已执行过脚本的进程,也不以静态状态/线程/句柄污染检测决定是否复用。主程序仍保持 Native AOT,只持有 `run_code` 代理工具;工具调用经 IPC 回到主程序审批、限流和截断。产物只经内存管道交付并从已验证字节装载;执行器部署闭包不得含 Roslyn。可选的预启动执行器池只能提供 Take,不能 Return 已用执行器,是否采用须由分段实测决定。一次性进程提供状态与生命周期隔离,不提供文件/网络权限沙箱。

**原生进程归属边界。** P/Invoke 只允许位于 JIT Host 的一个内部类(`Forge.ExtensionHost.WorkerProcessOwnership`,含 PTY 的 `.Pty.cs`),负责平台分支、原生句柄与进程树归属;Native AOT 主程序、执行器和插件 Worker 不含 P/Invoke。

- **Windows。** 每执行器一个独立 Job Object,启用 `KILL_ON_JOB_CLOSE`,以 Job 终止为主清理机制。
- **Linux/macOS。** 进程组由 Host 侧 `posix_spawn` + `POSIX_SPAWN_SETPGROUP(0)` 建立:组在 spawn 系统调用内原子创建,子进程执行第一条指令前就已是组长,因此不存在事后 `setpgid` 那个(实测必然 `EACCES` 的)窗口,`kill(-pgid)` 恒有效。收割循环是必需的(BCL 不收割非自己启动的子进程,僵尸会让 `HasExited` 永远为假),顺序为 `waitid(WNOWAIT)` 观察退出 → `kill(-pgid)` 趁 pid 未被释放时扫组 → `waitpid` 释放 pid。
- **验证状态。** Linux 已在 WSL2 上验证;macOS 的 `pipe`+`fcntl`(无 `pipe2`)、`WNOWAIT` 常量与 `siginfo` 偏移分支**完全未验证**,须由 CI 的 macOS runner 确认,不得据此声称 macOS 已支持。细节见 `forge-extension-host`。
- **不是硬边界。** 进程组不防逃逸:后代自己 `setsid`/`setpgid` 即可脱离,POSIX 也没有 KILL_ON_JOB_CLOSE 的等价物——Host 被强杀时 Worker 只靠管道断开自行退出,其残留后代不被清理,因此不得宣称与 Windows Job 等价。操作系统权限沙箱及 CPU/内存/活动进程限制须另行确认威胁模型。
- **主程序拉起的子进程按父进程寿命回收。** Host、语言服务器、MCP stdio 服务器都用 `ProcessStartInfo.KillOnParentExit` 启动(Windows Job、Linux `PR_SET_PDEATHSIG`,由 `OperatingSystem.IsWindows() || IsLinux()` 守卫),所以 Forge 崩溃、被任务管理器结束或 `kill -9` 时不留下孤儿。macOS 无等价机制,不加此标志(仓库不声明支持 macOS)。这只是崩溃兜底:Linux 的 `PR_SET_PDEATHSIG` 只作用于直接子进程,Host 被强杀时其 Worker 仍按上一条逃逸。必须活过主程序的进程(更新应用器)不得开启。

**评审。** 评审意见属于工作区,按行/块锚定到 Diff;支持草稿批量发送和单条发送。评审方式可配置为 Reviewer SubAgent 一次评审或人工逐行评审。

**动态工作流。** 工作流以 Markdown 技能文件定义(frontmatter + 步骤文本,`SKILL.md` 形态),由 Agent 阅读并执行;用户与插件均可提供,由路由工作流按任务类型选择。不引入新语法,也不提供 C# 状态机形态(已确认)。

没有全局开关:要不要走编排由输入条的编排 chip 逐条决定(自动 / 直接执行 / 某个工作流)。

**编排的约束力:关键 gate 机械,其余提示。** 路由、头脑风暴、计划都是提示引导(Agent 可以不遵守,这是技能范式的固有代价);一个节点由代码强制:改了代码的 TODO 步骤要标 done,必须先有 `spawn_agent(kind: "Reviewer")` 对这一步的 approve 结论与真实 `verification`(见 forge-core「步骤完成门禁」)。步骤门禁与自动修复由 `preferences.reviewToolEnabled`、`preferences.stepReviewRequired`、`preferences.reviewAutoFix`/`reviewAutoFixMaxRounds` 分别控制;没有 `workflowGatesEnabled` 这个总开关:读到旧文件里的 `false` 迁移为 `stepReviewRequired=false`。产品**不认任何仓库特定的测试收据文件**:`forge-test.ps1`/`artifacts/testruns/` 是本仓的开发约定,不是产品能力,通用仓库没有它;证据来源是 Core 声明的窄接口,项目要接真收据源时实现它,不改契约。

## 开源代码内化

agent-framework、MCP、编辑器/Git 及其他成熟三方包,均只取有用源码并改命名空间内化;署名按许可证要求保留,不要求则不保留(见 `forge-goal`)。

**NuGet 引用规则:** 仅针对 Forge 主程序的开发。官方 .NET 库(`Microsoft.*`、`System.*`)一律在白名单内,无需逐个批准;三方库以**包**为单位批准,下表列的是已批准的包与使用约束,新增任何三方包仍须先经用户同意。**批准的是包、不是版本:下表「当前版本」只是写作时的基线,可以浮动、直接取最新可用版**,不逐个钉死;浮动不免验收:仍须服从 Native AOT(本地 `publish` 0 警告 + CI 三平台 AOT 冒烟)与依赖方向约束。主版本被 SPEC 钉住的(如 `forge-ipc` 的 MessagePack-CSharp v4 线格式,故记作 `4.0.0`)只允许在同一主版本内浮动,跨主版本属改 SPEC;某个包确实不能跟着走的(如生成器里的 Roslyn 受 SDK 自带编译器上限约束),在该行写明理由钉住。

| 库 | 当前版本 | 用在 | 约束 |
|---|---|---|---|
| Avalonia、Avalonia.Desktop、Avalonia.Themes.Fluent | 12.2.1 | `Forge.App` | UI;12.2 是功能版(Fluent2 主题为独立包、未引入),仍用 `FluentTheme`;字体一律取自系统 |
| Avalonia.AvaloniaEdit、AvaloniaEdit.TextMate(含其传递的 TextMateSharp 语法包) | 12.0.0 | `Forge.App` | 编辑器与 diff |
| Microsoft.Data.Sqlite | `[11.0.1]`(钉死) | 会话存储 | 含原生二进制,AOT 靠实测背书。钉死而非浮动:它在三个项目里各自声明,浮动时各项目独立解析成 11.0.0/11.0.1 两种版本,`Forge.ExtensionHost` 的输出带低了的那份,加载引用高版本的 `Forge.Approval` 就 `Could not load file or assembly`——锁文件之间的一致性没有守卫,只能靠钉死消除 |
| Microsoft.CodeAnalysis.CSharp(.Scripting) | 5.* | `ExtensionHost`、`PluginWorker` 等 JIT 侧 | 不进入主程序 |
| Microsoft.CodeAnalysis.CSharp | 5.12.0(固定) | `Forge.Localization.Generator` | 只作分析器用(`PrivateAssets=all`);版本钉在 SDK 自带编译器不高于的那一档 |
| Microsoft.Extensions.Logging | 11.* | `Forge.Abstractions`(唯一引用点)、`Forge.App` | 日志抽象;写入器与门面都在 `Abstractions` |
| ZLogger | 2.6.2 | `Forge.Abstractions`(唯一引用点)、`Forge.App` | 诊断日志输出端,见「诊断与吞异常」 |
| ZLinq | 1.6.1 | `Forge.App` | 只用在实测有分配的热路径,不启用 DropInGenerator |
| MessagePack | 4.0.0 | `Forge.Ipc`、`Forge.Ipc.Protocol`、`Forge.Plugin.Sdk`、`Forge.ScriptRuntime` | IPC 线格式,只用源生成格式化器,见 `forge-ipc` |
| Mermaider | 0.19.0(发布;用户当日选择直接取最新) | `Forge.App` 渲染层 | 有条件批准、已落地:仅用于把 ```mermaid 块本地解析、布局并输出 SVG;不引 JS、不联网;图类型白名单可配 |
| Svg.Skia | 5.2.5 | `Forge.App` 渲染层 | 有条件批准、已落地;AOT 验证口径(用户接受):Windows 本地 `publish` AOT 0 警告 + CI 三平台 AOT `publish` 冒烟为门(只断言产物存在),CI 测试矩阵里的真实渲染用例为运行时验证。它把 SkiaSharp 抬到 4.148.0、HarfBuzzSharp 抬到 14.2.0:Avalonia.Skia 12.2.x 的程序集引用仍是 SkiaSharp 3.119.0.0,运行时按更高版本统一绑定。实测:AOT `publish` 0 警告、570 例全绿、`transcript.guard.panel-fields` 起真实窗口渲染通过(win-x64);**Linux 与 WebAssembly 的原生资产仍解析到旧版,Linux 桌面渲染未验证**。`Forge.App.csproj` 不显式引用 SkiaSharp(由 Avalonia.Skia 传递)。**传递依赖(用户追认:批准根包即批准其传递闭包)**:Mermaider → Sugiyama 0.18.0、Microsoft.Extensions.ObjectPool 11.0.0;Svg.Skia → ExCSS 4.3.1、ShimSkiaSharp / Svg.Model / Svg.Custom / Svg.Animation / Svg.SceneGraph 5.2.3、SkiaSharp 4.148.0 与 HarfBuzzSharp 14.2.0。仅用于 Mermaider 输出的 SVG 解析成 `SKPicture`(矢量回放,不栅格化) |
| Avalonia.Headless | 12.2.1 | `tests/Forge.App.Tests` | 仅测试;入仓门槛见 `AGENTS.md` §4 |
| xunit.v3 | 4.0.3 | `tests/Forge.App.Tests` | 仅测试;xunit 2.9.3 已被 NuGet 标为弃用,迁到 xunit.v3 + Microsoft.Testing.Platform:测试项目 `OutputType=Exe`,不再引 `Microsoft.NET.Test.Sdk` 与 `xunit.runner.visualstudio`(SDK 11 上 MTP 拒绝 VSTest),`global.json` 钉 `test.runner` |

**可重复性由 lock 文件兜底。** 版本允许浮动,所以每个项目提交 `packages.lock.json`(`RestorePackagesWithLockFile`),CI 用 `--locked-mode` 还原:AOT 作业与测试作业拿到同一批包,升级是一次会进 diff 的显式还原。没有引入中央包管理(CPM):版本仍写在各自 csproj 里,lock 只钉"实际解析到什么"。

**插件的 NuGet 依赖不受上述白名单限制,由使用者控制(已确认)。** 默认只用 BCL 与 Plugin SDK;新增依赖须经用户审批并计入 DependencyHash;支持离线 NuGet 缓存;编译缓存键包含 SDK、Contracts、依赖与编译配置版本。

**编辑器依赖(已确认)。** 语言范围以 AvaloniaEdit 着色方案实际支持的语法为准;语法支持不等于内置 LSP 服务器,服务器安装与配置仍须明确呈现。现有 `Forge.Editor` 的无 UI 服务不能因替换控件而直接删除;须先验证 LSP、编码保存、着色、Diff 等能力迁移无损。

已核对的库缺口(12.0.0,以源码为准):该版本**没有多光标**(只有单 `Caret` 与 `RectangleSelection` 列选择),行尾符生成器被注释、`ShowTabs` 无读取者,`TextEditor.Load/Save(string)` 未实现。因此多光标按用户确认改用矩形列选择,`¶`/`→` 两个字形由 `Forge.App` 自己的零长度行内元素绘制,保存仍走 `Forge.Editor.TextFileCodec`。这些补位都在上层实现,不扩大库依赖。

## 编辑器着色

两层:本地 TextMate 语法立即给出关键字、字符串、注释等词法颜色;LSP 的 `semanticTokens` 返回后叠加覆盖标识符类别颜色。服务器未启动、崩溃或不支持语义 token 时只剩词法层,不影响编辑。主文件编辑器使用 `AvaloniaEdit.TextMate`;`Forge.Editor` 的自有 TextMate 分词器保留给语言服务/预览等无 UI 调用方,其 500 ms 搜索预算与重试策略不适用于主文件编辑器。不使用 tree-sitter(无需为三平台分发原生库)。TextMate 语法与兼容 Oniguruma 的正则引擎参考 Passenger 的做法,内化其源码(MIT,保留署名)。
