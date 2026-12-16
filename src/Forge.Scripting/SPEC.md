---
id: forge-scripting
type: module-design
title: Forge.Scripting
parent: forge-architecture
depends-on: [forge-script-runtime]
---

# Forge.Scripting

Extension Host 的动态 C# 插件编译/缓存/加载层,以及 `run_code` 的编译服务:Roslyn 编译、源码哈希缓存、版本化产物、可卸载 AssemblyLoadContext、脚本白名单与产物发射。JIT 侧项目(不 AOT),只依赖 BCL + Roslyn + `Forge.Plugin.Sdk` + `Forge.ScriptRuntime`。脚本只在一次性执行器里装载运行(执行面与运行回路见 `forge-script-runtime`),执行器不引用本模块。

## Rules

- **R1** 编译与执行分离:本模块只编译,脚本只在一次性执行器里装载运行,执行器不引用本模块。(manual)
- **R2** `SourceHash` 始终由编译器从归一化源码算出;`ExpectedSourceHash` 只做校验,不符即以 `FORGE0004` 失败,结果里的 `SourceHash` 仍是计算值。(manual)
- **R3** `CacheKey` 含源码、期望哈希、程序集名、契约版本、编译设置与引用集(按条数与长度分帧);同一键的并发编译单飞,最后一个等待者取消才取消,取消的编译不入缓存。(manual)
- **R4** 脚本表面 = 白名单 + 语义检查:`#r`/`#load`/`unsafe`/`typeof`/指针在编译前由语法扫描拒绝。(manual)
- **R5** 已验证镜像模式只从内存装载托管依赖,不探测插件目录、不读 `.deps.json`;本地库在该模式下根本不装载。(manual)
- **R6** 编译产出可装载 PE(`Embedded PDB`、deterministic),入口 `ForgeScriptEntry`,诊断行列与 `script.csx` 一致,并附编译实际读到的那行源码与指向列的 `^`。
- **R7** 禁用命名空间与受限类型由语义遍历拒绝,违规带 `line N, column M` 与 R6 的源码行附注。
- **R8** 顶层类型/委托声明(`record`/`class`/`struct`/`interface`/`enum`/`delegate`)可写在脚本任意顶层位置,由包装器按原 `#line` 坐标提升进 `ForgeScriptEntry`,且同受语义安全遍历约束。
- **R9** 对同步成员(`Tools.Names`/`Tools.Describe`/`ParseJson`/`Log`/`ValueOrThrow`/`Cancellation.ThrowIfCancellationRequested`)误加 `await` 或加 `Async` 后缀或把 `Names` 当方法调用时,编译错误附定向修正提示。

## 边界

- 插件编译:插件是普通类库(`IPlugin` 入口),不用 CSharpScript;不提供插件发现、注册、manifest 读取(属 ExtensionHost)。
- 脚本编译服务:公开入口 `ScriptCodeCompiler.CompileAsync(code, options, ct) → ScriptCompilation`(可装载 PE 映像 + `ScriptArtifactDescriptor`),Host 持有**唯一**实例,即唯一缓存所有者。脚本可见表面在 `Forge.ScriptRuntime`;内层工具调用只经传入的 `IHostFacade` 离开进程,工具解析、审批、会话/调用链绑定与结果截断全由主程序决定。
- 插件不做语法白名单/安全分析:权限由 `forge-approval` 审批与 Worker 进程隔离承担,ALC 只负责加载与卸载。脚本侧相反:保留白名单 + 语义检查。

## 关键决策

**两级哈希。** `SourceHash` 由编译器从归一化源码(LF、去 BOM、去单尾换行)计算,供审批,调用方无法设置或替换;需要携带已知/已批准哈希时用独立字段 `ExpectedSourceHash`。`CacheKey` = 归一化源码摘要 + `ExpectedSourceHash`(有无与取值)+ 程序集名 + 契约版本 + 编译设置(含 `Usings` 的 null 与空列表之别)+ 引用集(含无法解析的引用),列表按条数与长度分帧,避免 `[System, P]` 与 `[System]` + 引用 `P` 撞键;期望哈希计入 key,使校验失败的结果不会顶替合法请求的缓存条目。同请求 → 同字节镜像。

**版本化产物。** `<base>/<pluginId>/<version>/`,原子写,已存在版本绝不覆盖;防路径穿越。

**可卸载 ALC。** 共享集只有 TPA、`Forge.Plugin.Sdk` 与显式配置的共享程序集;宿主任意已加载(非 TPA)程序集不因"已加载"而被共享,因此插件自带的同名依赖仍绑定插件目录里的副本。路径模式下插件依赖经 `AssemblyDependencyResolver` + 平铺目录探测;`BeginUnload` 与 `WaitForCollectionAsync` 分离,弱引用确认回收,并且只在已卸载上下文的依赖文件句柄确实释放后才返回 `true`。

**已验证镜像模式。** `PluginLoadContext.FromVerifiedImages` 接受"程序集简单名 → 已验证字节":所有托管依赖只从内存 `LoadFromStream`,不探测插件目录、不读 `.deps.json`、不回退路径,因此依赖在任意时刻首次被解析都只可能是被校验过的那份字节;非共享且未提供的依赖以 `FileNotFoundException` 指名失败。**本地库在该模式下根本不装载**:`LoadUnmanagedDll` 不返回零(返回零等于交回默认探测),而是抛 `DllNotFoundException` 指名该库。集合里的镜像必须是托管程序集(`ManagedImage`:`PEReader` 的 `HasMetadata` 且有 assembly manifest),空名、重名或 `null` 字节同属调用方错误;字节与上下文同生命周期,卸载时集合引用被清空。默认的按路径解析仍保留给既有调用方。

**本地二进制识别。** `ManagedImage.ReadNativeBinaryFormat` 只看文件头而与扩展名无关,返回 ELF、Mach-O(四种 magic)、Mach-O fat/fat64 或无 CLI 头的 PE,数据文件返回 `null`。Worker 在装载前用它拒收本地二进制。

**脚本表面 = 白名单 + 语义检查。** `ScriptSurface` 固定引用集(BCL 子集 + `Forge.ScriptRuntime` + `Forge.Plugin.Sdk` + `Forge.Scripting`)与导入(`System.Collections.Concurrent`、`Forge.Scripting.Tools` 等,SurfaceVersion v5),`AllowUnsafe=false`、无元数据/源解析器(普通 `CSharpCompilation`)、文件路径固定 `script.csx`。`using` 指令与限定名前缀里的命名空间名不授予任何访问(访问只能经类型与成员绑定,那些照旧逐个检查),所以 `System.IO` 只放行 `Path` 的纯字符串成员,`File`/`Directory`/`Path.GetFullPath` 仍按禁用 API 拒绝;`System.Diagnostics` 仅放行 `Stopwatch` 的单调计时成员,`Process`/`Debugger`/`StackTrace` 等仍按禁用 API 拒绝。导入表含 `System.IO` 与 `System.Text.Json.Nodes`、引用集含 `System.Private.Uri`,所以 `Path.Combine`/`JsonNode.Parse`/`new Uri(...)` 不用再手写 `using` 或全名:禁的是绑定到的成员,不是命名空间(`File`/`Directory` 照旧拒,`Uri` 只有解析,不发布任何 I/O 成员)。本程序集仍被引用(使其余类型可被点名,从而能被语义遍历拒绝),`Forge.Scripting` 命名空间只允许 `ScriptGlobals`/`ToolsFacade`/`ToolCallException`(请求结构体与 `ToolResult` 位于 `Forge.Scripting.Tools`,与 SDK 的同名 `ToolResult` 并存;包装器头部固定注入 `using ToolResult = global::Forge.Scripting.Tools.ToolResult;` 消歧)。诊断与违规都带 `line N, column M`,条数与字符数有界,并在其下附编译实际读到的那行源码与指向该列的 `^`(行内 Tab 按一个空格,所以列号与脱字符在同一坐标上);启用调试信息使运行时栈出现 `script.csx:line N`。这不是进程隔离:内存不限,CPU 空转靠 Host 终止一次性执行器进程收拾。

**按请求重建能力。** 缓存只驻留编译产物与固定编译表面:不缓存工具元数据、facade、审批结果或调用上下文。缓存键 = 编译表面指纹(版本 + 导入 + 引用路径 + 三个自有程序集 MVID)+ 源码 + 全部 `CodeExecutionOptions`,因此换选项不会命中上一次的错误文本;失败编译同样入 LRU。工具元数据不进缓存键(脚本按名调用),每次运行按本次 `Tools` 重建 `ToolsFacade`,上一请求的工具名在下一请求里即未知。每次运行的 globals/log/facade/令牌各自独立。

**单飞与取消隔离。** 同一缓存键的并发 `CompileAsync` 共享同一次编译(脚本与插件编译器都如此);每个调用者的取消只让它自己立刻抛 `OperationCanceledException`,共享编译只在最后一个等待者取消后才取消,取消的编译不写入缓存。

**脚本编译产出可装载产物。** 用 `CSharpCompilation` + `Emit(Embedded PDB, deterministic)` 发出 PE 映像,而不是 `CSharpScript` 提交/委托。

- **入口形态。** `ScriptSourceBuilder` 生成唯一入口类型 `ForgeScriptEntry : ScriptGlobals`(私有构造从传入的 globals 初始化 `Tools`/`Log`/`Cancellation`)、`static Task<object?> Run(ScriptGlobals, CancellationToken)` 与 `async Task<object?> RunScriptAsync()`;脚本正文落在后者的方法体里,前面加 `#line <脚本行> "script.csx"`,因此诊断行列与栈帧都与脚本自己的坐标一致。脚本自带的 `using` 指令被提升到文件头,正文用补偿的 `#line` 保持原有行号;**只提升解析无诊断的指令**——文件首行的 `using var x = …;` 是语句而 Roslyn 在文件开头会先把 `using` 读成指令,提升它会把一条语句搬到文件作用域并让脚本报两条指向包装器的语法错,所以遇到第一条带诊断的 `using` 就停下,从这里起全部留在方法体里。顶层类型与委托声明(`record`/`class`/`struct`/`interface`/`enum`/`delegate`)可出现在脚本任意顶层位置,包装器把它们提升为 `ForgeScriptEntry` 的嵌套类型并按原行列加 `#line`,同时在方法体里以等长空白(保留换行)占位以保持其余语句与末尾表达式的偏移与行号不变。
- **语义等价。** 顶层语句、顶层 `await`、`return`、末尾表达式(改写为 `return (object?)…`,忽略尾部的类型声明)、返回 `Task` 由运行回路解包。末尾表达式的判定**只看语义模型给出的类型**:第一次编译把末尾语句表达式当作语句编出语义模型,`GetTypeInfo(...).Type` 非 `void` 即改写成 `return (object?)(…)` 再编一次,只有真正的 `void` 或 **ref-like 类型**(`IsRefLikeType`)才保持语句并让脚本结果为 `null`——旧引擎对这两类同样返回 `null`。
- **已知差异。** 末尾非 void 语句表达式被改写后,该行的诊断**列**会偏移 17 个字符,行号不受影响。
- **产物描述。** `AssemblyName`/`SourceHash`/`CacheKey`/`ContractVersion`/`RuntimeVersion`/`EntryPointType`/`EntryPointMethod`/`GlobalsMvid`/`PeSha256`/`PeLength` 随映像一起产出。

**内层调用。** `Tools.CallAsync(name, args?)` 只把参数对象(序列化成 JSON 对象)交给 `IHostFacade.CallToolAsync`——脚本里没有“把参数写成 JSON 字符串”的入口(`CallAsync(name, "…")` 的字符串就是字符串,不再当 JSON 解析;手写转义实测浪费回合);按 `request.Tools` 拒绝未知工具并列出可用名(排除 `run_code`),`run_code` 自身永久拒绝(不递归),两者都返回 `IsSuccess=false` 的 `ToolResult`(不抛)。主程序的拒绝以 `IsError` 结果文本返回成失败的 `ToolResult`;每次运行一个 `SemaphoreSlim` 限并发,内层结果按 `MaxInnerResultChars` 截断。反射解码/序列化只在此 JIT 进程内。

**运行期校验。** 每个 `CodeExecutionOptions`、超时(>0)、`request.Tools`(不能为 null,允许空列表供纯计算脚本使用;名字非空、副作用枚举已定义)在入口校验,非法即抛(宿主/调用方配置错误);空脚本与超长脚本以错误结果返回而不抛。模型可见的 `run_code` 描述由主程序代理维护(见 `forge-host-client`),脚本引擎不维护另一份。

## 验证约定

并发以门闩验证实际同时进入与上限,运行期取消必须等脚本进入工具门面后再触发;编译可能很慢,不能用短定时器推断脚本已经启动。无公开的缓存命中观测点,只能以同源码更换工具集/选项后的可见行为验证能力隔离,不以耗时猜测缓存命中。失控脚本只在可整体回收的测试子进程执行;模块初始化器中的子进程入口须先在当前线程预热门面调用路径。

## 未决

- 根任务完成不证明脚本全部工作结束:未等待的异步任务可在成功结果之后继续执行,所以进程**不复用**是唯一正确的处置,由 `forge-extension-host` 的一次性执行器负责杀树。
- 失败的编译保留在缓存。插件编译缓存(`CompilationCache`)在 refresh 替换/移除、revoke、disable、delete 与 commit 成功等生命周期路径按 `PluginEntry.CacheKey` 被 `Evict`;正确性仍由缓存键身份兜底。脚本侧 `ScriptCodeCompiler` 缓存没有接 `Clear`:其表面指纹在宿主进程内是进程级常量,依赖变化不可能让脚本缓存条目失效,LRU 也已按 `CompilationCacheCapacity` 有界。
- 脚本白名单与禁用名单的条目未经实战校准(尤其 `System.Type` 允许成员、`Regex` 回溯型 CPU 炸弹);`Path` 的拆分/拼接成员与 `System.Diagnostics.Stopwatch` 已按实际用法校准。
- 内存与 CPU 无法在进程内限制;失控脚本只能整进程终止,1 秒宽限是常量而非按调用配置。
