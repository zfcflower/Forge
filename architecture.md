---
id: forge-architecture
type: architecture-design
title: Forge 架构
parent: forge-goal
depends-on: [forge-goal]
---

# Forge 架构

系统拓扑、分层边界与跨模块决策。产品目标见 `forge-goal`。标注"(未确认)"的为推断。

## 分层与依赖方向

解决方案按层拆为多个项目,依赖只能自上而下,下层不得引用上层。

| 项目 | 职责 |
|---|---|
| `Forge.Abstractions` | 主程序内部共享契约(工具、审批、存储、提示词、Agent 事件),以及**全产品唯一一套日志实现**(`ForgeLog` 门面 + `ForgeLogStart` 写入器);零项目依赖,但带 `Microsoft.Extensions.Logging` + `ZLogger` 两个包,理由见「诊断与吞异常」 |
| `Forge.IO` | 文件与进程原语 + Agent 的文件/搜索/shell 工具:`AtomicFile`、工作区路径守卫、有界文件读写、目录遍历、`.gitignore` 匹配、grep 引擎、`ProcessRunner`、10 个 `ITool`(`read`/`write`/`edit`/`ls`/`find`/`grep`/`copy`/`move`/`delete`/`bash`);只依赖 BCL 与 `Abstractions` |
| `Forge.Ipc` | 命名管道 + 4 字节长度前缀 MessagePack 帧的传输、帧编解码、请求关联、协议版本;主程序、宿主、Worker 共用;AOT 兼容 |
| `Forge.Ipc.Protocol` | 宿主内部各操作的类型化负载(插件执行、Worker、`host.tool_call`、终端);依赖 `Ipc`、`Plugin.Sdk`,不属插件 SDK;AOT 兼容 |
| `Forge.Plugin.Sdk` | 供插件源码引用的稳定 SDK 与契约,独立版本化,不依赖 Core |
| `Forge.Approval` | 用户插件的源码哈希审批引擎:纯逻辑求值 + SQLite 持久化;AOT 兼容 |
| `Forge.Core` | Agent 循环、会话、模型提供商(OpenAI 兼容、Anthropic、Responses)、SubAgent 调度与提示词缓存、提示词三层合成、网络栈、自动化引擎 |
| `Forge.Workspace` | Git 与 Worktree、规格图(spec-graph)读写、评审意见存储。规格图扫描跳过 `.thinkrail/` 产物目录(任意深度,它是 `SpecGraphOptions.SkippedDirectories` 的缺省值;产品里所有调用点都用缺省,自建 options 可以覆盖):Agent 的工作文件写在那里,一份误带 frontmatter 的规格摘录不能因此让图校验失败 |
| `Forge.Mcp` | MCP 客户端与服务器管理 |
| `Forge.Editor` | 文本缓冲、LSP 客户端(含语义 token)、TextMate 着色、补全、Diff 模型;不含 UI |
| `Forge.Workflows` | 声明式工作流引擎(L0):JSON 步骤、`after` 依赖、并行、JSON 路径映射;工具调用经 `IHostFacade`,不持注册表、不审批、不落盘 |
| `Forge.Scripting`(JIT) | Roslyn 编译/源码哈希缓存/版本化产物/可卸载 AssemblyLoadContext,以及 `run_code` 常驻编译服务;脚本执行面在 `ScriptRuntime` |
| `Forge.ScriptRuntime` | `run_code` 的脚本执行面、运行回路与产物校验;只依赖 SDK 与 BCL,不含 Roslyn,供 Host、编译服务与一次性执行器共同引用 |
| `Forge.ScriptExecutor`(JIT) | `run_code` 的一次性执行器:每次调用一个全新进程,装载一个已验证产物、运行一次,随后被 Host 杀掉并等待整棵进程树;不编译、不缓存;另引 `Abstractions` 只为日志 |
| `Forge.ExtensionHost`(JIT) | 常驻进程:插件发现与注册、生命周期、审批把关、编译服务(经 `Scripting`)、声明式工作流执行、Worker 与执行器管理、进程归属、交互终端 PTY;另引 `Abstractions` 只为日志 |
| `Forge.PluginWorker`(JIT) | 独立进程:加载并执行一个动态 C# 插件;可被整体终止(run_code 脚本不在这里执行,走 `ScriptExecutor`);另引 `Abstractions` 只为日志 |
| `Forge.HostClient`(AOT) | 主程序侧的 `ExtensionHostClient`:启动/连接 Host、`ITool` 代理、`host.tool_call` 回传(审批在主程序)、Host 崩溃保留工具快照;只依赖 Abstractions、Ipc、Ipc.Protocol、Plugin.Sdk |
| `Forge.App` | Avalonia 桌面 UI 与组合根(含 `ExtensionHostClient`);唯一知道所有主程序项目的层 |
| `Forge.Localization.Generator` | 构建期分析器:把 `Localization/*.resx` 编成文案稠密表;`ReferenceOutputAssembly=false`,不进任何产物 |

主程序侧(Native AOT)依赖闭包:`Abstractions`、`IO`、`Ipc`、`Ipc.Protocol`、`Plugin.Sdk`、`Approval` ← `Core`、`Workspace`、`Mcp`、`Editor`、`HostClient` ← `App`。JIT 侧:`Plugin.Sdk`、`Ipc`、`Ipc.Protocol`、`ScriptRuntime` ← `Scripting` ← `ExtensionHost`(另引用 `Workflows`、`Approval`);`PluginWorker` 引用 `Scripting`;`ScriptExecutor` 引用 `ScriptRuntime`(不引用 `Scripting`,部署闭包不含 Roslyn)。**四个入口进程(App / ExtensionHost / PluginWorker / ScriptExecutor)都引用 `Abstractions`**,唯一理由是日志;`Abstractions` 因此带上 `Microsoft.Extensions.Logging` 与 `ZLogger`,两者本来就在主程序与 JIT 侧的闭包里,不新增第三方。主程序不引用 Roslyn;`ExtensionHost` 不引用 `Core`。主程序对这三个 JIT 侧入口进程的引用只管构建顺序，因此 `Forge.App.csproj` 关掉了 `ValidateExecutableReferencesMatchSelfContained`(NETSDK1150)，真正的闭包不变量改由契约测试 `The_app_closure_carries_no_jit_side_executable` 机械把守。

## 诊断与吞异常

捕获了就必须留下痕迹,**全产品只有一套日志实现**:`Forge.Abstractions` 的 `ForgeLog`(`Create`/`Info`/`Warn`/`Error`/`Report`/`Use`/`Scope`)是唯一门面,`ForgeLogStart.Start(role, dataRoot, workspace)` 是唯一写入器。四个进程各调一次(角色 `app`/`host`/`worker`/`executor`),各写一个文件:App 在 `<数据根>/logs/`,Host 与它拉起的 Worker/执行器在 `<数据根>/extension-host/logs/`(`--data` 就是那个目录);文件名 `forge-<role>-<yyyyMMdd>_<pid>_<序号>.log` 带 pid,因为一个角色不是一个进程 —— 同一个插件可以并行跑多个 Worker,`--script-workers` 默认也是 4 个执行器。

- 一行一条 `本地时间(毫秒) 级别缩写 [session=<id>] 类别 消息`,异常按 ZLogger 默认格式接在后面(本地调试带 `file:line`,发布产物不带 `.pdb` 就没有行号);
- **`session=<id>` 是写入器渲染的一列,不是调用点写在消息里的习惯**:`ForgeLog.Scope(sessionId)` 包住一段异步流(`SessionRuntime` 把根回合、Agent 会话回合与后台子 Agent 各包一层),这段流里——UI 线程、`await` 之后、Core 回路与其工具、`catch` 里的 `Report`——写的每一行都在级别和类别之间带上这一列;无作用域的行逐字节不变。机制是 `AsyncLocal`(MEL 作用域栈):跨 `await` 跟随执行上下文,不会漏到复用线程上后来开始的无关回合;嵌套安全,最内层胜(内层释放后落回外层,不是落到无)。成本:每行只多一次池化快照(ZLogger `IncludeScopes`;有作用域时另拼一个短串),稳态不做按行分配——尚未在 `tools/Forge.Bench` 实测,所以这里不写“零分配”,列不渲染);有作用域的行多一条小字符串(列本身),这是唯一的按行开销;
- 类别就是 `area`/领域名(`mcp.start`、`usage`、`worktree`、`host`),不再是自由文本;
- **同类别+同级别+同文本+同异常在 1 分钟内只写一行,下一次出现时带 `(xN)`**——一个渲染器警告刷 200 行和一个连接每分钟重试都压成一条,计数照常兑现。唯一的例外是极端情况:一分钟内互异行超过 512 条时只丢折叠计数,行本身照写。折叠键不含 `session` 列(键是消息文本,列在消息之外),所以两个会话同名失败仍会折成一行——跨程序集失败那三处调用点(`agent.routing`、`session.touch`、`todo.commit-result`)因此仍把 `session=<id>` 写进消息,让去重按会话分开;这些行在回合作用域里也会同时带上 `session` 列,两处 id 同值。)
- 启动时写一行横幅:`forge <版本> role=<角色> pid=… data=<数据根> workspace=… level=… runtime=… os=…`,这份日志是哪一版、哪个工作区写的从此可查(级别高于 Information 时按设计没有横幅);
- 保留期 14 天、按天滚动、单文件 10 MB;日志目录不可写时整个写入器退化成空操作,进程照常启动。

库不直接依赖写入器:它们调门面,MEL 与 ZLogger 只由 `Forge.Abstractions` 引用。`Trace` 仍由 `ForgeLogStart` 里的桥接接管(每个进程都装),所以历史调用点不会因为换了实现而失声。门面永不抛、永不入队、永不重试——参数也不靠抛错校验:空白 `area` 折成 `diagnostics.invalid` 照常上报,因为调用点就在 `catch` 里,守卫一抛就把“吞掉的错误”变成了“抛出的错误”。

`catch (Exception)` / 裸 `catch` 的空 body 一律不允许:要么收窄成具体异常类型,要么调 `ForgeLog.Report`,要么在 body 里写一行说明这一种吞为什么不需要回报(清理/关闭路径、事件订阅者隔离、或另有失败通道)。该禁令由 `tests/Forge.App.Tests/SpecContractTests.cs` 对**整个 `src/`**(`bin/`、`obj/` 除外)机械检查——禁令针对的是形状,不是哪个程序集。

出口不是每个项目都能用,但不引用 `Forge.Abstractions` 的那三个程序集(`Forge.Ipc`、`Forge.Editor`、`Forge.Approval`,依赖闭包是刻意的)也并非只能沉默:它们不走 `ForgeLog`,而是走 `System.Diagnostics.Trace`——`ForgeLogStart` 的桥接每个进程都装,消息开头的 `[tag]` 就是类别,`TraceWarning`/`TraceError` 映射为 Warning/Error,零新增依赖。判据与门面同一条:会掩盖用户可见失败(丢一帧、一次没送到的应答)的空 catch 必须报一条;清理/隔离/取消路径仍只写注释不报,否则关机时会刷屏。引用 `Abstractions` 的程序集照旧用 `ForgeLog.Report`,形状不变。

## 静态分析

构建在 `Directory.Build.props` 同时开 `TreatWarningsAsErrors` 与 `AnalysisMode=Recommended`:整个解决方案对 Recommended 规则集零警告是入仓门槛,静态分析例行执行、不留给 CI 兜底。例外全部集中在 `.editorconfig`,理由也写在旁边:两条会改写本仓自定词汇的命名规则按规则关闭——CA1716(VB 关键字不得为方法名:`Stop`/`Resume`/`call`/`step`/`error` 是域词汇)与 CA1707(测试方法名刻意用下划线句子式命名);CA1859 只降为 suggestion,它是纯性能提示,遵守它会翻转大量公共签名(`IReadOnlyList<T>` → `List<T>`),无行为收益。另有 App 视图模型层的 CA1822 在 50 个指定文件内降为 suggestion:Avalonia 的 `{Binding}` 只能绑定数据上下文的实例属性,把绑定面成员改成 static 会静默清空 UI 而构建不报错。与契约词汇冲突的个别命名诊断(CA1711 的 `NetworkStack`/`INetworkStack`、CA1720 的 LSP `SymbolKind.String`)与 CA5351(Anthropic 会话 uuid 用 MD5 派生标识,非安全原语)在各自站点用带理由的 `[SuppressMessage]` 压制。

## 关键决策

**性能第一。** 这是与 `forge-goal` 一致的最高约束,冲突时它优先:
- UI 线程只做渲染与输入;LSP、着色、Git、文件扫描一律后台线程,结果经不可变快照回到 UI。
- 列表(会话、文件树、消息、Diff)使用 Avalonia 虚拟化;Diff 与编辑器增量渲染,不整体重绘。
- Agent 流式输出按渲染帧批量合并,每帧最多更新一次 UI(已确认)。

**一个工作区同一时刻一个活动根会话。** 每个会话绑定一个 Git Worktree,会话的工具调用、文件读写和终端的工作目录均限定在其中;一个工作区同一时刻至多一个活动根会话(存储层唯一索引强制),旧会话可被接手、归档后进历史。独立的并行分支工作用分叉工作区。**Agent 会话(设计见 forge-core「Agent 会话」):** 用户可在活动根会话下手动增加用户驱动的子会话,共用根会话的目录;它们从属于根会话(根的忙判定含它们、根离开 `Active` 即随之只读、删除级联),不参与占用索引;**只有根会话能改 git 状态**(Agent 会话可选的 Agent 种类不得持有 git 写工具与 PR 工具,由 `BashPolicy` 按工具面机械保证)。同一目录内并发写的保护是 `edit` 的精确匹配与 `write` 的覆盖前版本比对(见 forge-io「`write` 覆盖检查」),不是文件锁。

**文件与命令能力留在进程内,不走 shell。** Agent 读写文件、列目录、找文件、搜内容全部由 `Forge.IO` 的原生实现完成,不启动外部进程;只有真正需要外部程序时才创建子进程(搜索可由可选的 ripgrep 加速,但它只做加速,不是前提)。工具面固定为 `read`/`write`/`edit`/`ls`/`find`/`grep`/`copy`/`move`/`delete`/`bash` 十个,与内置 Agent 按角色选取的白名单同源;`bash` 先用 Direct(参数向量、不经 shell),只有出现 shell 语法时才走平台解释器。所有工具都有按字节的输出上限、超时、取消与路径校验:写工具限定在工作区内,只读 `read` 还允许工作区外的绝对路径;超限只截断结果而不会停止读取子进程管道。(已确认)

**Native AOT 主程序(已确认要求;可行性已由 Stage 0 实测确认)。** 主程序不可变、Native AOT 发布;不在其中使用 Roslyn 动态编译或 `AssemblyLoadContext` 加载插件。主程序侧全部项目(`Abstractions`/`IO`/`Ipc`/`Ipc.Protocol`/`Plugin.Sdk`/`Approval`/`Core`/`Workspace`/`Mcp`/`Editor`/`HostClient`/`App`)已开启 `IsAotCompatible` 且 AOT 分析器 0 警告;Workspace 的 JSON 输出改走反射无关的 `JsonPayload`,持久化类型走 `WorkspaceJsonContext` 源生成。

- **体积按实测记录,不给估算。** 当前基线(win-x64,.NET 11 / Avalonia 12.2.0 + Svg.Skia 5.2.5):`Forge.App.exe` **79.12 MiB**,发布目录去掉 `.pdb` 后 **100.26 MiB**(含 libSkiaSharp、av_libglesv2、e_sqlite3、libHarfBuzzSharp、libonigwrap;`.pdb` 另占约 350 MiB、不随产品分发,该数字属 12.1.6 那次实测)。`25.3 MiB` 是 Stage 0 可行性探针(**只含一个最小 Avalonia 窗口**)的数,不是产品基线;早先的 49.7 / 72.92 / 75.99 MiB 记录、mstat 逐项归因(方法/类型/嵌入资源等)与复现命令都在 `Docs/13` §13.7,本文不复制。
- **构建开关。** `OptimizationPreference=Size` 与 `StackTraceSupport=false` 都能减小体积,但都不建议默认开:前者牺牲速度,后者丢掉插件与 Agent 链路最需要的托管堆栈。实测值见同节。
- 启动延迟:headless 对话 81-84ms、GUI 到窗口句柄 166ms 来自 Stage 0 探针,产品化后未重测。
- 49.7 MiB 与 72.92 MiB 之间的逐项差值未核对,不得据此宣称体积回归或优化。
- **不做 ILLink substitution**(理由与实测见 `Docs/13` §13.7):本仓依赖闭包里没有同形的替换链条。
- **风险。** Avalonia 与 Microsoft.Data.Sqlite/SQLitePCLRaw 未声明 AOT 兼容,靠实测背书,CI 的三 OS 测试矩阵(`.github/workflows/ci.yml`)负责冒烟(其中 AOT `publish` 冒烟目前只在 Windows 上接线);原生库不能静态链接,“单文件”不成立;Linux/macOS 发布未在本机验证(需 CI)。只有核心依赖确实无法解决时才重新评估放弃 AOT。

**扩展点统一为契约,执行在进程外。** 工具、命令、提示词、Agent、工作流经 `Forge.Plugin.Sdk` 注册,由 `ExtensionHost` 通过 IPC 向主程序报告;主程序侧以代理 `ITool` 暴露。模型提供商内置,仅在设置中配置,不开放插件注册。

**插件 UI 为声明式。** 插件不能返回进程内控件,改由 IPC 返回 UI Schema(第一阶段 Form、Table、Markdown、Text、Button、Status)。当前仅定义并传递 `UiSchema`,App 尚未注册或渲染插件面板。

**三种扩展形态,不混为一套。** Markdown 技能描述 Agent 行为与知识;声明式 Workflow(JSON,第一阶段只含顺序、并行、JSON 路径映射)组合已有工具,每一步直接调用底层工具,不嵌套 `run_code`;C# 插件实现新逻辑。保存下来的 run_code 脚本也可作为持久化扩展。

**Extension Host 与 Worker。** `ExtensionHost` 是常驻的普通 .NET JIT 进程,需要 **.NET 11 或更高**的运行时(`net11.0`;`PluginWorker` 每插件一个、`ScriptExecutor` 每次调用一个,都由 Host 用同一运行时拉起,主程序本身不需要运行时)。把 CoreCLR 托管进 AOT 进程这条路不成立:`nethost`/`hostfxr` 的托管 API 只支持 framework-dependent 部署,CLR 也不能与 NativeAOT 运行时同进程共存——进程外 JIT 是 AOT 不可变边界的前提。**运行时的来源与版本(用户批准)**:用户自装,或由应用按需安装到数据根 `deps/dotnet/<版本>/`(`deps/git/<版本>/` 同理),**不随包分发**;应用只在启动探测后以**显式 `RuntimePath`**(并同时把同一路径作为 `--dotnet` 传给 Host)拉起,Worker 与执行器因此复用同一份运行时。探测与滚动策略同义:接受 **11 或更高** major(11.x 优先,缺失时取更高的最低 major),由三个 JIT csproj 的 `RollForward=Major` 与 Host 子进程的 `DOTNET_ROLL_FORWARD=Major` 共同保证;所有修复动作只改**本进程**环境(必要时把 git 目录前插到进程 PATH),**不写系统 PATH/注册表、不要求管理员、不要求重启**(已开的终端除外)。自检结论在 `Docs/13` §13.9 与 `src/Forge.App/SPEC.md`「环境自检与依赖解析」。新创建和已批准的 C# 插件默认都在独立 `PluginWorker` 进程执行;共享 Host 仅为高信任低风险插件的可选性能优化。批准只代表允许执行,不代表可进入共享进程。`AssemblyLoadContext` 只负责加载卸载,不提供隔离。取消令牌无法停止不合作的代码,必要时终止整个 Worker(含进程树)。

**审批与哈希。** 新插件默认未批准,展示源码差异与权限需求,用户批准后才可启用。每个插件记录 SourceHash、ApprovedHash、DependencyHash、SDKVersion 等;重启只恢复哈希匹配的已批准版本;源码或依赖变化使批准失效;不能通过改 manifest 或缓存状态绕过。插件调用主程序能力一律经 IPC,由主程序的权限引擎判断、审批与审计。

**IPC。** 主程序↔Host、Host↔Worker 都用 `NamedPipeServerStream`/`ClientStream`(Linux/macOS 上由 Unix 域套接字实现)。帧体 = `IpcHeader`(`Version`、`Id`(0=通知)、`Operation`、`IsResponse`、`Error`)+ 至多一个 MessagePack 负载;协议版本 2,有最大帧长,支持并发、取消、超时与断连处理;版本不匹配拒绝该帧并提示、连接保持可用。`PluginId` 属上层消息语义、不在通用帧头;批量调用(batch)尚无契约面。帧格式与请求生命周期细节见 `forge-ipc`。交互终端的字节流(`terminal.*`)也走主管道:输出按每终端 1 MiB 确认窗口流控,窗口满时 Host 停读 PTY,不丢输出(协议见 `forge-extension-host`)。

**可靠性。** Worker 支持超时、进程树清理、并发上限、崩溃自动恢复(在途请求明确失败、重启后重新注册工具);Windows 可设 Job Object 内存与进程数上限,其他平台不承诺。Host 崩溃时主程序检测退出、失败在途请求、重启 Host、恢复已批准插件并重新注册工具。进程隔离不是安全沙箱:同一操作系统账户下插件仍可访问该账户可访问的文件与网络;OS 级沙箱不在早期阶段承诺。

**提示词三层。** 系统提示词 → 全局 Agent → 项目 Agent,逐层叠加,机制与 PI harness 一致。系统提示词本身是一个可覆盖的内置槽位;命令、Agent 与其它内置提示词统一为"内置 → `~/.forge` → 项目 `.forge`"三层的提示词模板(替换或追加),细节见 `src/Forge.App/SPEC.md` 的"提示词模板"。

**SubAgent 与缓存。** 相同目的的 SubAgent 共享稳定的提示词前缀以命中提示词缓存;动态内容(时间、工作区状态等)作为请求末尾的一条临时 user 消息,不进历史与存储。内置 Scout、Worker、Plan、Reviewer,每种可单独设置模型与思考强度;同类型实例可按 id 续跑。嵌套深度上限 2(根 Agent 深度 0,深度 2 的 Agent 不再派生),同时活跃的 Agent 数按整棵树计数(默认 4),父 Agent 等待子 Agent 结果时交还名额;均由 `forge-core` 强制。

**codemode。** 模型输出一段 C# 脚本,脚本可并行(`Task.WhenAll`)调用已注册工具,只把最终结果一次返回模型。已确认的执行架构是**常驻编译服务缓存编译产物 + 一次性 JIT 执行器**:编译服务不执行脚本,每次调用取得从未执行过脚本的执行器,成功、失败、取消或超时都终止并等待其归属进程树退出后才完成调用。不得复用已执行过脚本的进程,也不以静态状态/线程/句柄污染检测决定是否复用。主程序仍保持 Native AOT,只持有 `run_code` 代理工具;工具调用经 IPC 回到主程序审批、限流和截断。产物只经内存管道交付并从已验证字节装载;执行器部署依赖闭包不得含 Roslyn。可选的预启动执行器池只能提供 Take,不能 Return 已用执行器;是否采用须由分段实测决定,不是当前实现前提。一次性进程提供状态与生命周期隔离,不提供文件/网络权限沙箱。正式路径为“Host 常驻编译服务 + 每次调用一个一次性执行器”:执行过的进程不复用,调用返回前先杀并等待整棵进程树,因此不再有跨调用残留;分段测量(暖调用约 134–137 ms)与实现自测数据见 `forge-extension-host`。

**原生进程归属边界。** P/Invoke 只允许位于 JIT Host 的一个内部类,负责平台分支、原生句柄与进程树归属;Native AOT 主程序、执行器和插件 Worker 不含 P/Invoke。

- **现状。** 唯一的原生类是 `Forge.ExtensionHost.WorkerProcessOwnership`,Worker 原先自管的 `setpgid` 已随 `WorkerProcessGroup` 一起删除,执行器与主程序本来就没有。
- **Windows。** 每执行器一个独立 Job Object,启用 `KILL_ON_JOB_CLOSE`,以 Job 终止为主清理机制。
- **Linux/macOS。** 进程组改由 Host 侧 `posix_spawn` + `POSIX_SPAWN_SETPGROUP(0)` 建立:组在 spawn 系统调用内原子创建,子进程执行第一条指令前就已是自成一组的组长,因此事后 `setpgid` 那个(实测必然 `EACCES` 的)窗口不存在,`kill(-pgid)` 恒有效,执行器也自动获得自己的组。收割循环是必需的(BCL 不收割非自己启动的子进程,僵尸会让 `HasExited` 永远为假),顺序为 `waitid(WNOWAIT)` 观察退出 → `kill(-pgid)` 趁 pid 未被释放时扫组 → `waitpid` 释放 pid,以免收割放大 pid 复用窗口。
- **验证状态。** Linux 已在 WSL2 上验证(见 `forge-extension-host`);macOS 的 `pipe`+`fcntl`(无 `pipe2`)、`WNOWAIT` 常量与 `siginfo` 偏移分支**完全未验证**,须由 CI 的 macOS runner 确认,不得据此声称 macOS 已支持。
- **不是硬边界。** 进程组不防逃逸:后代自己 `setsid`/`setpgid` 即可脱离,POSIX 也没有 KILL_ON_JOB_CLOSE 的等价物——Host 被强杀时 Worker 只靠管道断开自行退出,其残留后代不被清理,因此不得宣称与 Windows Job 等价。操作系统权限沙箱及 CPU/内存/活动进程限制须另行确认威胁模型,不因进程隔离而视为已实现。
- **主程序拉起的子进程按父进程寿命回收。** Host、语言服务器、MCP stdio 服务器都用 `ProcessStartInfo.KillOnParentExit` 启动(Windows `KILL_ON_JOB_CLOSE` Job、Linux `PR_SET_PDEATHSIG`,由 `OperatingSystem.IsWindows() || IsLinux()` 守卫),所以 Forge 崩溃、被任务管理器结束或 `kill -9` 时不留下孤儿,Windows 上 Host 那个 Job 再带走它自己的 Worker/执行器/终端树。macOS 无等价机制,不加此标志(仓库不声明支持 macOS)。这只是崩溃兜底,不替代 Host 自己的作业归属:Linux 的 `PR_SET_PDEATHSIG` 只作用于直接子进程,Host 被强杀时其 Worker 仍按上一条逃逸。必须活过主程序的进程(更新应用器)不得开启。
- **PTY 同属这个类。** 交互终端(Windows ConPTY、POSIX `posix_openpt` + `posix_spawnp(SETSID)`)放在 `WorkerProcessOwnership.Pty.cs`,不新增原生类;终端 shell 在 Windows 上也进私有 Job,在 POSIX 上按会话扫树(见 `forge-extension-host`“交互终端”)。

**评审。** 评审意见属于工作区,按行/块锚定到 Diff;支持草稿批量发送和单条发送。评审方式可配置为 Reviewer SubAgent 一次评审或人工逐行评审。

**动态工作流。** 工作流以 Markdown 技能文件定义(frontmatter + 步骤文本,同 ThinkRail/PI 的 SKILL.md),由 Agent 阅读并执行;用户与插件均可提供,由路由工作流按任务类型选择(参考 choosing-a-workflow)。不引入新语法,也不提供 C# 状态机形态(已确认)。

**默认编排随产品发布,承载是嵌入式技能文件。** 产品自带五份编排技能(`choosing-a-workflow`/`brainstorming`/`todos`/`shipping-a-pr`/`hardening-tests`,范式取 ThinkRail),作为 `Forge.App` 的嵌入资源发布,启动时物化到 `<UserData>/builtin-skills/<内容哈希>/`,成为技能发现的**第四个、优先级最低**的来源——工作区与用户目录的同名技能覆盖它,所以「默认编排可改」不需要第二套机制。技能正文按设计经 `skill` 工具按名送达模型,不走 `read`:物化目录在工作区之外,但 `read` 当前允许工作区外的绝对路径,所以这不是路径守卫强制边界。路由是 **per-task** 的,索引与路由文本只注入**根 Agent 的 role 层**,不进 system 层——system 层整棵 Agent 树共享,注入它会让被派活的子 Agent 也去选工作流、访谈用户。开关 `preferences.orchestrationEnabled`(默认开)。

**编排的约束力:关键 gate 机械,其余提示。** 路由、头脑风暴、计划都是提示引导(Agent 可以不遵守,这是技能范式的固有代价);两个节点由代码强制:改了代码的 TODO 步骤要标 done,必须先有 `request_review` 的 approve 结论与真实 `verification`(见 forge-core「步骤完成门禁」);`pr_create` 要求本会话计划的分组步骤全部 done(见 forge-workspace)。步骤门禁与自动修复由 `preferences.reviewToolEnabled`、`preferences.stepReviewRequired`、`preferences.reviewAutoFix`/`reviewAutoFixMaxRounds` 分别控制;没有 `workflowGatesEnabled` 这个总开关:读到旧文件里的 `false` 迁移为 `stepReviewRequired=false`。`pr_create` 的五道闸门固定不可关。产品**不认任何仓库特定的测试收据文件**:`forge-test.ps1`/`artifacts/testruns/` 是本仓的开发约定,不是产品能力,通用仓库没有它;证据来源是 Core 声明的窄接口,项目要接真收据源时实现它,不改契约。

## 开源代码内化

agent-framework、MCP、编辑器/Git 及其他成熟三方包,均只取有用源码并改命名空间内化;署名按许可证要求保留,不要求则不保留(见 `forge-goal`)。

**NuGet 引用规则:** 仅针对 Forge 主程序的开发。官方 .NET 库(`Microsoft.*`、`System.*`,即 dotnet 组织发布的包)一律在白名单内,无需逐个批准;三方(非 dotnet 官方)库以**包**为单位批准,下表列的是已批准的包与它们的使用约束,新增任何三方包仍须先经用户同意。**批准的是包、不是版本:下表的「当前版本」只是写作时的基线,可以浮动、直接取最新可用版(如 `11.*`、`5.*`),不逐个钉死**。浮动不免验收、也跨不过既有边界:仍须服从 Native AOT(本地 `publish` 0 警告 + CI 三平台 AOT 冒烟)与依赖方向约束;主版本被 SPEC 钉住的(如 `forge-ipc` 的 MessagePack-CSharp v4 线格式,故该行记作 `4.0.0-rc.1`)只允许在同一主版本内浮动,跨主版本属改 SPEC;某个包确实不能跟着走的(如生成器里的 Roslyn 受 SDK 自带编译器上限约束),就在该行写明理由钉住。

| 库 | 当前版本 | 用在 | 约束 |
|---|---|---|---|
| Avalonia、Avalonia.Desktop、Avalonia.Themes.Fluent | 12.2.1 | `Forge.App` | UI;12.2 是功能版(Fluent2 主题为独立包、未引入),本仓仍用 `FluentTheme`;字体一律取自系统(不引 `Avalonia.Fonts.Inter`) |
| Avalonia.AvaloniaEdit、AvaloniaEdit.TextMate(含其传递的 TextMateSharp 语法包) | 12.0.0 | `Forge.App` | 编辑器与 diff |
| Microsoft.Data.Sqlite | 11.* | 会话存储 | 含原生二进制,AOT 靠实测背书 |
| Microsoft.CodeAnalysis.CSharp(.Scripting) | 5.* | `ExtensionHost`、`PluginWorker` 等 JIT 侧 | 不进入主程序 |
| Microsoft.CodeAnalysis.CSharp | 5.12.0(固定) | `Forge.Localization.Generator` | 只作分析器用(`PrivateAssets=all`);版本钉在 SDK 自带编译器不高于的那一档 |
| Microsoft.Extensions.Logging | 11.* | `Forge.Abstractions`(唯一引用点)、`Forge.App` | 日志抽象;写入器与门面都在 `Abstractions`,其它库不直接引 MEL |
| ZLogger | 2.6.2 | `Forge.Abstractions`(唯一引用点)、`Forge.App` | 诊断日志输出端:写入器在 `Forge.Abstractions`,App 沿用它,见 `architecture.md`「诊断与吞异常」 |
| ZLinq | 1.6.1 | `Forge.App` | 只用在实测有分配的热路径,不启用 DropInGenerator |
| MessagePack | 4.0.0-rc.1 | `Forge.Ipc`、`Forge.Ipc.Protocol`、`Forge.Plugin.Sdk`、`Forge.ScriptRuntime` | IPC 线格式,只用源生成格式化器,见 `forge-ipc` |
| Mermaider | 0.19.0(发布;用户当日选择直接取最新,不再等“发布满两周”) | `Forge.App` 渲染层 | 有条件批准、 已落地:仅用于把聊天/diff 里的 ```mermaid 块本地解析、布局并输出 SVG(ASCII 退路未启用);不引 JS、不联网;图类型白名单可配 |
| Svg.Skia | 5.2.5 | `Forge.App` 渲染层 | 有条件批准、 已落地;**AOT 验证口径(用户接受)**:Windows 本地 `publish` AOT 0 警告 + CI 的三平台 AOT `publish` 冒烟为门(只断言各平台产物存在,不启动产物),CI 测试矩阵(三 OS、JIT)里的真实渲染用例为运行时验证,AOT 产物里的实际渲染不单独起测试宿主。**它把 SkiaSharp 抬到 4.148.0、HarfBuzzSharp 抬到 14.2.0**:Avalonia.Skia 12.2.x 的程序集引用仍是 SkiaSharp 3.119.0.0,运行时按更高版本统一绑定。实测:AOT `publish` 0 警告、570 例全绿、`transcript.guard.panel-fields` 起真实窗口渲染通过(win-x64);**Linux/WebAssembly 的原生资产仍解析到旧版**(`SkiaSharp.NativeAssets.Linux` 3.119.4、`SkiaSharp.NativeAssets.WebAssembly` 3.119.4、`HarfBuzzSharp.NativeAssets.WebAssembly` 8.3.1.3,与 4.148.0/14.2.0 的托管程序集不同版),Linux 桌面渲染**未验证**。`Forge.App.csproj` 不显式引用 SkiaSharp(由 Avalonia.Skia 传递)。**传递依赖(用户追认批准范围:批准根包即批准其传递闭包,不单独引用、版本由还原锁定)**:Mermaider → Sugiyama 0.18.0、Microsoft.Extensions.ObjectPool 11.0.0(官方 .NET 库,白名单内);Svg.Skia → ExCSS 4.3.1、ShimSkiaSharp / Svg.Model / Svg.Custom / Svg.Animation / Svg.SceneGraph 5.2.3、SkiaSharp 4.148.0 与 HarfBuzzSharp 14.2.0(Win32/macOS/Linux 原生资产同版)。仅用于 Mermaider 输出的 SVG 解析成 `SKPicture`(矢量回放,不栅格化) |
| Avalonia.Headless | 12.2.1 | `tests/Forge.App.Tests` | 仅测试用户批准恢复测试项目,现仅有 `tests/Forge.App.Tests`;仓内 `artifacts/app-tests-run.log` 为一次失败运行,当前全量结果以新测试输出为准,入仓门槛见 `AGENTS.md` §4 |
| xunit.v3 | 4.0.3 | `tests/Forge.App.Tests` | 仅测试;xunit 2.9.3 已被 NuGet 标为弃用(Legacy,替代包 xunit.v3)迁到 xunit.v3 + Microsoft.Testing.Platform:测试项目 `OutputType=Exe`,不再引 `Microsoft.NET.Test.Sdk` 与 `xunit.runner.visualstudio`(SDK 11 上 MTP 拒绝 VSTest),`global.json` 钉 `test.runner` |

**可重复性由 lock 文件兜底。** 版本允许浮动,所以每个项目提交 `packages.lock.json`(`RestorePackagesWithLockFile`),CI 用 `--locked-mode` 还原:AOT 作业与测试作业拿到的是同一批包,升级是一次会进 diff 的显式还原。没有引入中央包管理(CPM)——版本仍写在各自 csproj 里,lock 只钉“实际解析到什么”。

**插件的 NuGet 依赖不受上述白名单限制,由使用者控制(已确认)。** 默认只用 BCL 与 Plugin SDK;新增依赖须经用户审批并计入 DependencyHash;支持离线 NuGet 缓存;编译缓存键包含 SDK、Contracts、依赖与编译配置版本。

**编辑器依赖(已确认)。** 语言范围以 AvaloniaEdit 着色方案实际支持的语法为准;语法支持不等于内置 LSP 服务器,服务器安装与配置仍须明确呈现。现有 `Forge.Editor` 的无 UI 服务不能因替换控件而直接删除;须先验证 LSP、编码保存、着色、Diff 等能力迁移无损。

已核对的库缺口(12.0.0,以源码为准,不以 README 为准):该版本**没有多光标**(只有单 `Caret` 与 `RectangleSelection` 列选择),行尾符生成器被注释、`ShowTabs` 无读取者,`TextEditor.Load/Save(string)` 未实现。因此多光标按用户确认改用矩形列选择,`¶`/`→` 两个字形由 `Forge.App` 自己的零长度行内元素绘制,保存仍走 `Forge.Editor.TextFileCodec`。这些补位都在上层实现,不扩大库依赖。

## 编辑器着色

两层:本地 TextMate 语法立即给出关键字、字符串、注释等词法颜色;LSP 的 `semanticTokens` 返回后叠加覆盖标识符类别颜色。服务器未启动、崩溃或不支持语义 token 时只剩词法层,不影响编辑。主文件编辑器使用 `AvaloniaEdit.TextMate`;`Forge.Editor` 的自有 TextMate 分词器保留给语言服务/预览等无 UI 调用方,其 500 ms 搜索预算与重试策略不适用于主文件编辑器。不使用 tree-sitter(无需为三平台分发原生库)。TextMate 语法与兼容 Oniguruma 的正则引擎参考 Passenger 的做法,内化其源码(MIT,保留署名)。
