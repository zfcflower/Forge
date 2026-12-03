---
id: forge-script-runtime
type: module-design
title: Forge.ScriptRuntime
parent: forge-architecture
depends-on: [forge-plugin-sdk]
---

# Forge.ScriptRuntime

`run_code` 的脚本执行面、运行回路与产物校验。只依赖 SDK、BCL 与 MessagePack(线格式):不含 Roslyn、不含 Ipc、不含 P/Invoke,因此 Host(JIT)、编译服务与一次性执行器可共同引用它,而执行器部署闭包不会带进编译器。

## Rules

- **R1** 只依赖 SDK、BCL 与 MessagePack:不含 Roslyn、Ipc 与 P/Invoke,执行器部署闭包因此不带编译器。(manual)
- **R2** 每次运行重建 facade、log、globals 与令牌,工具名集合只来自本次 `ScriptRunSettings.Tools`。(manual)
- **R3** 预算结束只结束等待:宽限窗口内自行收尾按普通错误返回,窗口外仍在跑按放弃返回并置 `RequiresTermination`,文案明确“未停止、已被放弃”。(manual)
- **R4** 产物校验逐项拒绝后不装载:长度、SHA-256、globals MVID、运行时 major.minor、契约版本(逐字相等)与入口名形状任一不符即抛 `ScriptArtifactException`。(manual)
- **R5** 结果与日志共用同一 `MaxResultChars` 传输上界,不另设更小的日志上限——进入对话的长度只由 agent loop 的转存决定。
- **R6** 内置工具的一行调用只是以该工具自己的参数名转发,未给的可选参数不发送;能否调用仍只由本次声明决定。

## 责任

- **脚本可见表面。** `ScriptGlobals`(`Tools`/`Log`/`Cancellation`)、`ToolsFacade`(`Call`/`Call<T>`/`CallJson`/`CallJson<T>` 以及 的 `List`/`Describe(name)` 是实例方法;`Json`/`Json<T>` 也是实例助手(脚本经 `ScriptGlobals.Tools` 这个实例属性调 `Tools.Json<T>(…)`,static 会编不过,CA1822 就地压制);`ToolsFacade` 实现 `IDisposable`,由 `ScriptHarness` 在一次运行结束后释放——被放弃(仍存活)的脚本除外,与它的令牌源同规则),、`ToolCallException`。类型仍在 `Forge.Scripting` 命名空间,脚本源码与旧引擎兼容;`ScriptGlobals` 不 `sealed`,编译出的脚本类型从它派生,`Log`/`Tools`/`Cancellation` 是脚本自己的成员(与旧 Roslyn 提交类同形)。`List`/`Describe` 只读本次运行的 `ToolDeclaration`、不发 IPC,是主程序提示不再逐工具列 schema 的另一半。**内置工具的一行调用**:`ScriptGlobals` 带固定的 `Read`/`Edit`/`Write`/`Copy`/`Move`/`Delete`/`Ls`/`Find`/`Grep`/`Sh`/`WebFetch`/`WebSearch`,各自只是以该工具自己的参数名调 `Tools.CallJson`(未给的可选参数不发送),返回工具原文;`Read`/`Grep` 收齐该工具 schema 的全部标量参数,**顺序与 schema 一致、名字是其 camelCase**(`read` 的数组参数 `paths` 只经 `Tools.Call`)——模型照它熟悉的 schema 写调用,子集或换序的封装在真实会话里每次都是一个编译失败回合;它们是固定源码、不按声明生成,所以不进编译缓存键、不移诊断行号、`run_code` 描述字节稳定;能否调用仍只由本次声明决定(不在 `List` 里就抛 `ToolCallException`)。存在理由:单点操作在脚本里写成一行,不比直接调用的 JSON 更长。
- **运行回路。** `ScriptHarness.RunAsync(entry, host, settings, ct)`:每次运行新建 facade/log/令牌,在 `Task.Run` 上启动入口委托,`WaitAsync(runToken)` 收口预算,1 s 宽限后仍未停下即判“被放弃”并置 `RequiresTermination=true`;脚本返回 `Task` 时在同一预算下等待并解包 `Result`;结果按 `MaxResultChars` 截断,日志附在结果之后、与结果共用同一 `MaxResultChars` 传输上界——不另设更小的日志上限:进入对话的长度由 agent loop 的转存(预览 + artifact)统一约束,日志与返回值一样可完整读回,不会在模型够不着的地方被截掉。
- **产物校验。** `ScriptArtifact`:格式版本、`MaxAssemblyBytes`(8 MiB)、`MaxLoadFrameBytes`(映像 + 描述 + 帧开销上界,用于证明仍低于 Ipc 16 MiB 帧)、`EnsureImageWithinBounds`、`ValidateDescriptor`/`Validate`(长度、SHA-256、globals 程序集 MVID、运行时 major.minor、契约版本(必须与运行中的 `ScriptArtifact.ContractVersion` 逐字相等)、入口名形状,任一不符即抛 `ScriptArtifactException` 且不装载)、`GlobalsMvid`/`RuntimeVersion`/`Sha256`。
- **执行器协议形状。** `ScriptExecutorProtocol`(`executor.load`/`executor.run`/`executor.stop`)、`ScriptArtifactLoadRequest`(原始 PE 字节 + 描述)、`ScriptRunRequest` 均为 MessagePack 类型;内层工具调用复用 SDK 的 `ExtensionProtocol.HostToolCall` → `HostToolResult`(宿主侧再映射到自己的 `HostToolCallRequest` 线类型,那属 `Forge.Ipc.Protocol`,不是本模块依赖)。

## 边界

- 不编译、不装载程序集、不做反射 Emit 或动态代码生成(结果解包仅用单处 `GetProperty("Result")` 读 `Task<T>.Result`):入口委托由调用方交给本模块(编译器在同一进程内装载,或执行器用 `AssemblyLoadContext.LoadFromStream` 装载)。
- 不解析工具、不评估审批、不截断主程序结果:每次调用只经传入的 `IHostFacade` 离开进程,拒绝(`IsError`)以可捕获的 `ToolCallException` 呈现;`run_code` 自身永久拒绝(`Denied=true`)。
- 不是沙箱:内存与 CPU 无法在进程内限制,空转靠上层杀进程收尾;`RequiresTermination` 是“必须终止承载进程”的通知,不是能力边界。
- 预算由调用方给,本模块只消费:`TimeoutMilliseconds` 是本次 `executor.run` 的剩余毫秒预算;Host 的总 deadline 已扣除排队、编译、启动与装载,本模块不再次扣除这些时间。**它是硬杀安全网,不是产品预算**:主程序发来的是「脚本预算 + 审批等待宽容(10 分钟)」,真正按运行时间计的是主程序侧(`RunBudget`),本模块的 `CancelAfter` 只防一个逃出主程序控制的 run——所以一张卡等了几分钟不会让这里先杀脚本。

## 关键决策

- **放弃而非停止。** 预算结束只结束**等待**,不结束脚本线程:宽限窗口内自行收尾的按普通错误结果返回(文案“已停止”),窗口外仍在运行的按放弃返回并置 `RequiresTermination`,文案明确“未停止、已被放弃、执行器进程必须终止”。放弃的运行有意保留线程与令牌源,免得其后回调撞上已释放对象。
- **每次运行重建能力。** facade、log、globals、令牌逐次新建,工具名集合只来自本次 `ScriptRunSettings.Tools`,所以同一进程里的两次运行不会互相继承工具、日志或调用能力(一次性执行器进程本身也不复用)。
- **探针式结果格式化。** `ScriptOutput` 依次处理 JSON 元素/节点、字符串原样、布尔小写、`char`,最后退回 `JsonSerializer`;异常描述过滤框架帧,优先显示 `script.csx` 行号的脚本帧(最多 4 帧),没有脚本帧时才显示 2 帧。

## 验证约定

测试须经真实 Host 与一次性执行器覆盖值、日志、JSON、内层工具、错误、诊断、截断与运行期校验;失控循环只在可整体回收的子进程里跑,断言 `RequiresTermination`、`abandoned`、`must be terminated` 与预算秒数,不断言宿主能在进程内停下一个不合作的循环。
